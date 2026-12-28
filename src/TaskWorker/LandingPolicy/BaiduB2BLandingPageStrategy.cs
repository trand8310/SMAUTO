using TaskWorker.Models;
using Microsoft.Playwright;

namespace TaskWorker.LandingPolicy;

/// <summary>
/// 百度爱采购落地页策略：按 URL 形态区分列表/推广页、商品详情页与店铺页，
/// 先清浮层并按 B2B 节奏自然阅读，再从当前视口安全候选里直接触屏点击。
/// </summary>
public sealed class BaiduB2BLandingPageStrategy : ILandingPageStrategy
{
    private const string OverlayCloseSelector =
        ".download-close, .app-download-close, .modal-close, .close-icon, [class*='openApp'] [class*='close'], [class*='download'] [class*='close']";

    private const string SafeFilterSelector =
        ".filter-item, .sort-item, .tab-item, [class*='filter'] [class*='tag']";

    private const string DetailTabSelector =
        ".detail-tab-item, .nav-tab-item, [class*='detail-nav'] [class*='tab'], [class*='param'] [class*='tab']";

    public enum B2BPageKind { ListOrAitf, ProductDetail, Shop }

    public static B2BPageKind ClassifyUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return B2BPageKind.ListOrAitf;
        var pathAndQuery = (uri.AbsolutePath + uri.Query).ToLowerInvariant();
        if (pathAndQuery.Contains("/land") || pathAndQuery.Contains("/detail")
            || pathAndQuery.Contains("/m/product") || pathAndQuery.Contains("productid="))
            return B2BPageKind.ProductDetail;
        if (pathAndQuery.Contains("/shop") || pathAndQuery.Contains("shopid="))
            return B2BPageKind.Shop;
        return B2BPageKind.ListOrAitf;
    }

    public bool CanHandle(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && string.Equals(uri.Host, "b2b.baidu.com", StringComparison.OrdinalIgnoreCase);

    public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = ctx.Page;
        if (page == null || page.IsClosed || !CanHandle(page.Url)) return FlowControl.Continue;
        var initialUrl = page.Url;
        var pageKind = ClassifyUrl(initialUrl);

        await LandingPageInteractionHelper.TryDismissOverlayAsync(ctx, "百度爱采购", OverlayCloseSelector, token);
        if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl)
            return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = budget.Token;
        try
        {
            if (pageKind == B2BPageKind.ProductDetail)
            {
                ctx.Operator.Log("百度爱采购: 识别为商品详情页，按B2B详情节奏阅读");
                if (!await ViewportLandingInteraction.BrowseAsync(ctx, "百度爱采购详情", token, LandingBrowseProfile.ProductDetail))
                    return FlowControl.Continue;

                await LandingPageInteractionHelper.TryTapSafeInPageControlAsync(
                    ctx, "百度爱采购详情", DetailTabSelector, "参数/详情切换", token, chancePercent: 40);
                if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;

                // 详情页并非每次都跳转，约 45% 概率在视口内点选相关推荐商品
                if (Random.Shared.Next(100) >= 45)
                {
                    ctx.Operator.Log("百度爱采购详情: 本次保留在详情页深度阅读");
                    return FlowControl.Continue;
                }

                budget.CancelAfter(5000);
                var recOffers = ctx.Page!.Locator("a.product-item-link,.recommend-item a,.img-content,.list-title");
                var recCandidates = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                    recOffers, excludeDownload: true, excludeLoginAndAppWake: true, token: ct);
                if (recCandidates.Length == 0)
                    return FlowControl.Continue;
                var recIdx = recCandidates[Random.Shared.Next(recCandidates.Length)];
                budget.CancelAfter(Timeout.Infinite);
                var recClick = await ctx.Operator.ClickAsync(recOffers.Nth(recIdx), token);
                ctx.Operator.Log($"百度爱采购详情: 推荐商品[{recIdx}]点击结果={recClick.Outcome}, 原因={recClick.Reason}");
                return (recClick.Downloaded || ctx.TriggerDownloadSign > 0) ? FlowControl.EndTask : FlowControl.Continue;
            }

            var browseProfile = pageKind == B2BPageKind.Shop
                ? LandingBrowseProfile.JdList
                : LandingBrowseProfile.B2BList;
            if (!await ViewportLandingInteraction.BrowseAsync(ctx, "百度爱采购", token, browseProfile))
                return FlowControl.Continue;

            if (pageKind == B2BPageKind.ListOrAitf)
            {
                await LandingPageInteractionHelper.TryTapSafeInPageControlAsync(
                    ctx, "百度爱采购", SafeFilterSelector, "B2B筛选/分类", token, chancePercent: 28);
                if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            }

            budget.CancelAfter(5000);
            var offers = ctx.Page!.Locator(".img-content,.list-title,.content-without-title,a.product-item-link");
            if (offers == null) return FlowControl.Continue;
            var candidates = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                offers, excludeDownload: true, excludeLoginAndAppWake: true, token: ct);
            if (candidates.Length == 0)
            {
                ctx.Operator.Log("百度爱采购: 当前视口没有未被遮挡的安全商品，继续停留流程");
                return FlowControl.Continue;
            }
            var index = candidates[Random.Shared.Next(candidates.Length)];
            ctx.Operator.Log($"百度爱采购: 当前可点候选={candidates.Length}，随机选择[{index}]，直接触屏点击");
            ct.ThrowIfCancellationRequested();
            if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl)
                return FlowControl.Continue;
            budget.CancelAfter(Timeout.Infinite);
            var click = await ctx.Operator.ClickAsync(offers.Nth(index), token);
            ctx.Operator.Log($"百度爱采购: 候选[{index}]点击结果={click.Outcome}, 原因={click.Reason}");
            if (click.Downloaded || ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            return FlowControl.Continue;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            ctx.Operator.Log("百度爱采购: 目标筛选预算耗尽，继续停留流程");
            return FlowControl.Continue;
        }
    }

    internal static Task<int[]> GetVisibleCandidateIndicesAsync(ILocator offers, CancellationToken token)
        => ViewportLandingInteraction.GetVisibleCandidateIndicesAsync(offers, token);
}
