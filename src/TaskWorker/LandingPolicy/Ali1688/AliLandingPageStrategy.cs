using QTP.Common;
using TaskWorker.Models;
using System.Text.RegularExpressions;

namespace TaskWorker.LandingPolicy
{
    /// <summary>
    ///1688落地页处理策略
    /// </summary>
    public sealed class AliLandingPageStrategy : ILandingPageStrategy
    {
        private readonly AliRecommendations _recommendations;

        internal AliLandingPageStrategy(AliRecommendations recommendations) => _recommendations = recommendations;

        private static readonly Regex UrlRegex = new Regex(
            @"^https://([a-z0-9-]+\.)*1688\.com/",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public bool CanHandle(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;

            return UrlRegex.IsMatch(url);
        }

        private const string AliOverlayCloseSelector =
            ".androidOpenModal .closeBtn, .iosOpenModal .closeIcon, .download-bar .close, [class*='openApp'] [class*='close'], [class*='open-app'] [class*='close']";

        private const string AliSafeFilterTabSelector =
            ".sort-bar [class*='item'], .filter-bar [class*='tab'], [class*='tab-bar'] [class*='tab-item'], .search-filter-tab";

        public enum AliPageKind { SearchOrP4pList, ReFeed, OfferDetail, Shop, Other }

        public static AliPageKind ClassifyUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return AliPageKind.Other;
            var host = uri.Host.ToLowerInvariant();
            var path = uri.AbsolutePath.ToLowerInvariant();
            if (host == "re.1688.com") return AliPageKind.ReFeed;
            if (path.Contains("/winport/") || path.Contains("/shop/")) return AliPageKind.Shop;
            if (host.StartsWith("detail.", StringComparison.Ordinal) || path.Contains("/offer/") || path.Contains("/detail"))
                return AliPageKind.OfferDetail;
            if (host == "m.1688.com" || host == "m.p4psearch.1688.com" || path.Contains("/page/search") || path.Contains("/list") || path.Contains("/zw/hamlet"))
                return AliPageKind.SearchOrP4pList;
            return AliPageKind.Other;
        }

        public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (ctx.Page == null || ctx.Page.IsClosed || !CanHandle(ctx.Page.Url)) return FlowControl.Continue;
            await Task.Delay(CommonHelper.RandomRange(800, 1400), token);
            if (ctx.Page == null || ctx.Page.IsClosed || !CanHandle(ctx.Page.Url)) return FlowControl.Continue;

            AliOverlayGuard.Start(ctx, token);
            await LandingPageInteractionHelper.TryDismissOverlayAsync(ctx, "1688", AliOverlayCloseSelector, token);

            var pageKind = ClassifyUrl(ctx.Page.Url);
            if (pageKind == AliPageKind.OfferDetail)
            {
                ctx.Operator.Log("1688: 已在商品详情页，按详情精读节奏浏览");
                await ViewportLandingInteraction.BrowseAsync(ctx, "1688详情", token, LandingBrowseProfile.ProductDetail);
                return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;
            }

            if (ctx.DebugSession == null && ctx.Page!.Url.Contains("m.1688.com", StringComparison.OrdinalIgnoreCase))
            {
                await _recommendations.TryHandle1688RecommendWordsAsync(ctx, token);
            }
            if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            if (ctx.Page == null || ctx.Page.IsClosed || !CanHandle(ctx.Page.Url)) return FlowControl.Continue;

            // 1688 搜索/列表页偶发点击安全排序/筛选标签，模拟 B2B 比价筛选动作
            if (pageKind == AliPageKind.SearchOrP4pList)
            {
                await LandingPageInteractionHelper.TryTapSafeInPageControlAsync(
                    ctx, "1688", AliSafeFilterTabSelector, "筛选/排序标签", token, chancePercent: 25);
                if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            }

            var browseProfile = pageKind switch
            {
                AliPageKind.ReFeed => LandingBrowseProfile.TaobaoFeed,
                AliPageKind.Shop => LandingBrowseProfile.JdList,
                _ => LandingBrowseProfile.B2BList
            };
            var primarySelector = pageKind switch
            {
                AliPageKind.ReFeed => null,
                AliPageKind.Shop => "a[href*='/offer/'],div[class^='offer-item']",
                _ => "div[class^='offer-item'],a[href*='/offer/']"
            };

            var click = await BrowseAndClickAsync(ctx, primarySelector, browseProfile, token);
            if (click?.Downloaded == true || ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            if (click?.Navigated == true)
            {
                if (ctx.Page!.Url.Contains("1688.com") && ctx.Page.Url.Contains("_tmd_") && ctx.Page!.Url.Contains("punish?x5secdata"))
                {
                    await Task.Delay(CommonHelper.RandomRange(2500, 3500), token);
                    if (await TouchDragHelper.WaitAllVisibleWithTextsAsync(ctx.Page!, 5000))
                    {
                        if (await TouchDragHelper.DragSliderAsync(ctx.Page!, ctx.CdpSession!, ".btn_slide", ".slidetounlock", ctx.human, token))
                        {
                            await Task.Delay(CommonHelper.RandomRange(3500, 5500), token);
                        }
                    }
                    else
                    {
                        return FlowControl.Continue;
                    }
                }

                await LandingPageInteractionHelper.TryDismissOverlayAsync(ctx, "1688二跳", AliOverlayCloseSelector, token);

                if (ctx.Page.Url.StartsWith("https://re.1688.com/", StringComparison.OrdinalIgnoreCase))
                {
                    var nextClick = await BrowseAndClickAsync(ctx, null, LandingBrowseProfile.TaobaoFeed, token);
                    if (nextClick?.Downloaded == true || ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
                }
            }

            return FlowControl.Continue;
        }

        private async Task<ClickResult?> BrowseAndClickAsync(
            WorkerRunContext ctx,
            string? selector,
            LandingBrowseProfile browseProfile,
            CancellationToken token)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            var ct = budget.Token;
            try
            {
                if (!await ViewportLandingInteraction.BrowseAsync(ctx, "1688", token, browseProfile)) return null;
                budget.CancelAfter(5000);
                var page = ctx.Page!;
                var initialUrl = page.Url;
                if (selector == null)
                {
                    // 只读扫描视口中心候选句柄（不修改 DOM 属性，过滤下载/唤端/登录）
                    var handles = await CenterClickableFinder.FindCandidatesAsync(
                        page, cancellationToken: ct, excludeDownloadLinks: true);
                    try
                    {
                        if (handles.Count > 0)
                        {
                            var pick = handles[Random.Shared.Next(handles.Count)];
                            ct.ThrowIfCancellationRequested();
                            if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl) return null;
                            ctx.Operator.Log($"1688: 中心区域只读可点候选={handles.Count}，随机选择直接触屏点击");
                            budget.CancelAfter(Timeout.Infinite);
                            var centerClick = await ctx.Operator.ClickAsync(pick, token);
                            ctx.Operator.Log($"1688: 中心候选点击结果={centerClick.Outcome}, 原因={centerClick.Reason}");
                            return centerClick;
                        }
                    }
                    finally
                    {
                        foreach (var h in handles)
                        {
                            try { await h.DisposeAsync(); } catch { }
                        }
                    }
                }
                var offers = page.Locator(selector ?? "a[href]");
                var candidates = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                    offers, excludeDownload: true, excludeLoginAndAppWake: true, token: ct);
                if (candidates.Length == 0)
                {
                    ctx.Operator.Log("1688: 当前视口没有未被遮挡的安全商品候选，继续停留流程");
                    return null;
                }
                var index = candidates[Random.Shared.Next(candidates.Length)];
                ct.ThrowIfCancellationRequested();
                if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl) return null;
                ctx.Operator.Log($"1688: 当前可点候选={candidates.Length}，随机选择[{index}]，直接触屏点击");
                budget.CancelAfter(Timeout.Infinite);
                var click = await ctx.Operator.ClickAsync(offers.Nth(index), token);
                ctx.Operator.Log($"1688: 候选[{index}]点击结果={click.Outcome}, 原因={click.Reason}");
                return click;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                ctx.Operator.Log("1688: 目标筛选预算耗尽，继续停留流程");
                return null;
            }
        }
    }

}
