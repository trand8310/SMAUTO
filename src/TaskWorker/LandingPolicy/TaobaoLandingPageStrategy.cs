using Microsoft.Playwright;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy;

/// <summary>
/// 淘宝 / 天猫落地页策略：区分爱淘宝领券推荐页(uland)、搜索/会场列表页与商品详情页，
/// 先清“打开淘宝APP/领券弹窗”，再按对应电商节奏浏览、偶发安全微交互，并在当前视口选择安全候选点击。
/// </summary>
public sealed class TaobaoLandingPageStrategy : ILandingPageStrategy
{
    private const string OverlayCloseSelector =
        ".smartbanner-close, .close-btn, .modal-close, .dialog-close, [class*='openApp'] [class*='close'], [class*='callApp'] [class*='close'], [class*='download'] [class*='close']";

    private const string CategoryOrSortTabSelector =
        ".category-item, .nav-item, .sort-item, [class*='tab-bar'] [class*='item'], [class*='filter'] [class*='item']";

    private const string DetailTabSelector =
        ".detail-tab, .mui-tab-item, [class*='detail-nav'] [class*='tab'], [class*='rate'] [class*='tab']";

    public enum TaobaoPageKind { UlandFeed, SearchOrChannel, ProductDetail, AuthOrBlocked }

    public bool CanHandle(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        var host = uri.Host.ToLowerInvariant();
        return host == "taobao.com" || host.EndsWith(".taobao.com", StringComparison.Ordinal)
            || host == "tmall.com" || host.EndsWith(".tmall.com", StringComparison.Ordinal);
    }

    public static TaobaoPageKind ClassifyUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return TaobaoPageKind.SearchOrChannel;
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.ToLowerInvariant();
        if (host == "login.m.taobao.com" || host == "havanalogin.taobao.com" || host == "login.taobao.com")
            return TaobaoPageKind.AuthOrBlocked;
        if (host == "uland.taobao.com")
            return TaobaoPageKind.UlandFeed;
        if (host == "detail.m.tmall.com" || host == "item.taobao.com"
            || (host == "h5.m.taobao.com" && (path.Contains("/detail") || path.Contains("/awp/core/detail"))))
            return TaobaoPageKind.ProductDetail;
        return TaobaoPageKind.SearchOrChannel;
    }

    public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = ctx.Page;
        if (page == null || page.IsClosed || !CanHandle(page.Url)) return FlowControl.Continue;
        var initialUrl = page.Url;
        var kind = ClassifyUrl(initialUrl);
        if (kind == TaobaoPageKind.AuthOrBlocked)
        {
            ctx.Operator.Log("淘宝: 识别为登录/验证页，跳过操作交由后续流程处理");
            return FlowControl.Continue;
        }

        await LandingPageInteractionHelper.TryDismissOverlayAsync(ctx, "淘宝", OverlayCloseSelector, token);
        if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl)
            return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = budget.Token;
        try
        {
            if (kind == TaobaoPageKind.ProductDetail)
            {
                ctx.Operator.Log("淘宝: 识别为商品详情页，执行详情慢读与安全标签查看");
                if (!await ViewportLandingInteraction.BrowseAsync(ctx, "淘宝详情", token, LandingBrowseProfile.ProductDetail))
                    return FlowControl.Continue;
                await LandingPageInteractionHelper.TryTapSafeInPageControlAsync(
                    ctx, "淘宝详情", DetailTabSelector, "详情/评价标签", token, chancePercent: 35);
                return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;
            }

            var profile = kind == TaobaoPageKind.UlandFeed
                ? LandingBrowseProfile.TaobaoFeed
                : LandingBrowseProfile.B2BList;
            if (!await ViewportLandingInteraction.BrowseAsync(ctx, "淘宝", token, profile))
                return FlowControl.Continue;

            // 爱淘宝或搜索页偶发切换类目/排序 Tab，让不同会话路径更具变化
            await LandingPageInteractionHelper.TryTapSafeInPageControlAsync(
                ctx, "淘宝", CategoryOrSortTabSelector, "类目/排序切换", token, chancePercent: 30);
            if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || LandingPageInteractionHelper.IsAuthOrChallengeUrl(page.Url))
                return FlowControl.Continue;

            budget.CancelAfter(5000);
            var selector = kind == TaobaoPageKind.UlandFeed
                ? "a[class^='link'],a[href*='item.taobao'],a[href*='detail.m.tmall'],div[class*='item-card'] a,div[class*='offer'] a"
                : "a[class^='link'],a[href*='detail.m.tmall'],a[href*='item.taobao'],a[href*='awp/core/detail'],[class*='item-card'] a,[class*='product'] a";
            var offers = page.Locator(selector);
            var candidates = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                offers, excludeDownload: true, excludeLoginAndAppWake: true, token: ct);

            if (candidates.Length > 0)
            {
                var index = candidates[Random.Shared.Next(candidates.Length)];
                ct.ThrowIfCancellationRequested();
                if (page.IsClosed || !ReferenceEquals(ctx.Page, page)) return FlowControl.Continue;
                ctx.Operator.Log($"淘宝({kind}): 当前视口安全商品候选={candidates.Length}，随机选择[{index}]，直接触屏点击");
                budget.CancelAfter(Timeout.Infinite);
                var click = await ctx.Operator.ClickAsync(offers.Nth(index), token);
                ctx.Operator.Log($"淘宝: 候选[{index}]点击结果={click.Outcome}, 原因={click.Reason}");
                if (click.Downloaded || ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
                if (click.Navigated && !LandingPageInteractionHelper.IsAuthOrChallengeUrl(ctx.Page?.Url))
                {
                    await LandingPageInteractionHelper.TryDismissOverlayAsync(ctx, "淘宝二跳", OverlayCloseSelector, token);
                }
                return FlowControl.Continue;
            }

            // 视口内结构化商品选择器未命中时，使用中心安全可点击元素兜底（排除下载/唤端/登录）
            var handles = await CenterClickableFinder.FindCandidatesAsync(
                page, cancellationToken: ct, excludeDownloadLinks: true);
            try
            {
                if (handles.Count > 0)
                {
                    var pick = handles[Random.Shared.Next(handles.Count)];
                    ct.ThrowIfCancellationRequested();
                    if (page.IsClosed || !ReferenceEquals(ctx.Page, page)) return FlowControl.Continue;
                    ctx.Operator.Log($"淘宝({kind}): 中心区域安全候选={handles.Count}，随机直接触屏点击");
                    budget.CancelAfter(Timeout.Infinite);
                    var click = await ctx.Operator.ClickAsync(pick, token);
                    ctx.Operator.Log($"淘宝: 中心候选点击结果={click.Outcome}, 原因={click.Reason}");
                    if (click.Downloaded || ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
                }
                else
                {
                    ctx.Operator.Log($"淘宝({kind}): 当前视口无可点击安全商品，继续停留阅读");
                }
            }
            finally
            {
                foreach (var h in handles)
                {
                    try { await h.DisposeAsync(); } catch { }
                }
            }

            return FlowControl.Continue;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            ctx.Operator.Log("淘宝: 目标筛选预算耗尽，继续停留流程");
            return FlowControl.Continue;
        }
    }
}
