using Microsoft.Playwright;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy;

/// <summary>
/// 京东落地页策略：区分大促活动会场(pro.m.jd.com)、搜索/频道列表(m.jd.com/so.m.jd.com/shop.m.jd.com)
/// 与商品详情页(item.m.jd.com)，分别执行楼层浏览、比价列表或详情精读，并严格规避“打开京东APP/登录/下载”。
/// </summary>
public sealed class JdLandingPageStrategy : ILandingPageStrategy
{
    private const string OverlayCloseSelector =
        ".m_common_tip_close, .open-app-close, .close-btn, .popup-close, [class*='openApp'] [class*='close'], [class*='download'] [class*='close'], .jd-header-icon-close";

    private const string CampaignFloorTabSelector =
        ".floor-nav-item, .tab-item, .nav-tab, [class*='anchor'] [class*='item']";

    private const string DetailTabSelector =
        ".detail_tab_item, .detail-tab-item, [class*='detail_nav'] [class*='tab'], #detailTab li, .tab_bar_item";

    public enum JdPageKind { CampaignHall, SearchOrChannel, ProductDetail, AuthOrBlocked }

    public bool CanHandle(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        var host = uri.Host.ToLowerInvariant();
        return host == "jd.com" || host.EndsWith(".jd.com", StringComparison.Ordinal);
    }

    public static JdPageKind ClassifyUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return JdPageKind.SearchOrChannel;
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.ToLowerInvariant();
        if (host == "plogin.m.jd.com" || host == "passport.jd.com" || path.Contains("/login"))
            return JdPageKind.AuthOrBlocked;
        if (host == "pro.m.jd.com" || host == "prodev.m.jd.com" || host == "h5.m.jd.com")
            return JdPageKind.CampaignHall;
        if (host == "item.m.jd.com" || path.Contains("/product/"))
            return JdPageKind.ProductDetail;
        return JdPageKind.SearchOrChannel;
    }

    public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = ctx.Page;
        if (page == null || page.IsClosed || !CanHandle(page.Url)) return FlowControl.Continue;
        var initialUrl = page.Url;
        var kind = ClassifyUrl(initialUrl);
        if (kind == JdPageKind.AuthOrBlocked)
        {
            ctx.Operator.Log("京东: 识别为登录页，跳过操作交由后续流程处理");
            return FlowControl.Continue;
        }

        await LandingPageInteractionHelper.TryDismissOverlayAsync(ctx, "京东", OverlayCloseSelector, token);
        if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl)
            return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = budget.Token;
        try
        {
            if (kind == JdPageKind.ProductDetail)
            {
                ctx.Operator.Log("京东: 识别为商品详情页，按详情精读节奏查看参数与评价");
                if (!await ViewportLandingInteraction.BrowseAsync(ctx, "京东详情", token, LandingBrowseProfile.ProductDetail))
                    return FlowControl.Continue;
                await LandingPageInteractionHelper.TryTapSafeInPageControlAsync(
                    ctx, "京东详情", DetailTabSelector, "商品/评价/详情切换", token, chancePercent: 40);
                if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;

                // 京东详情页以深度阅读为主，仅 30% 概率点击视口下方推荐商品
                if (Random.Shared.Next(100) >= 30)
                    return FlowControl.Continue;

                budget.CancelAfter(5000);
                var recItems = page.Locator(".masonryCard,.feed-product-container,a.goods,a[href*='item.m.jd.com']");
                var recCandidates = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                    recItems, excludeDownload: true, excludeLoginAndAppWake: true, token: ct);
                if (recCandidates.Length == 0) return FlowControl.Continue;
                var recIdx = recCandidates[Random.Shared.Next(recCandidates.Length)];
                budget.CancelAfter(Timeout.Infinite);
                var recClick = await ctx.Operator.ClickAsync(recItems.Nth(recIdx), token);
                ctx.Operator.Log($"京东详情: 推荐商品[{recIdx}]点击结果={recClick.Outcome}, 原因={recClick.Reason}");
                return (recClick.Downloaded || ctx.TriggerDownloadSign > 0) ? FlowControl.EndTask : FlowControl.Continue;
            }

            var browseProfile = kind == JdPageKind.CampaignHall
                ? LandingBrowseProfile.JdCampaign
                : LandingBrowseProfile.JdList;
            if (!await ViewportLandingInteraction.BrowseAsync(ctx, "京东", token, browseProfile))
                return FlowControl.Continue;

            if (kind == JdPageKind.CampaignHall)
            {
                await LandingPageInteractionHelper.TryTapSafeInPageControlAsync(
                    ctx, "京东会场", CampaignFloorTabSelector, "会场楼层切换", token, chancePercent: 32);
                if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
                if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || LandingPageInteractionHelper.IsAuthOrChallengeUrl(page.Url))
                    return FlowControl.Continue;
            }

            budget.CancelAfter(5000);
            var selector = kind == JdPageKind.CampaignHall
                ? ".masonryCard,.commodity-list .commodity-desc,.list-con .product,a.goods,.feed-product-container,a[href*='item.m.jd.com'],[class*='sku-card'],[class*='product-card']"
                : ".commodity-list .commodity-desc,.list-con .product,a.goods,.feed-product-container,.search_prolist_item,a[href*='item.m.jd.com']";
            var offers = page.Locator(selector);
            var candidates = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                offers, excludeDownload: true, excludeLoginAndAppWake: true, token: ct);

            if (candidates.Length > 0)
            {
                var index = candidates[Random.Shared.Next(candidates.Length)];
                ct.ThrowIfCancellationRequested();
                if (page.IsClosed || !ReferenceEquals(ctx.Page, page)) return FlowControl.Continue;
                ctx.Operator.Log($"京东({kind}): 当前视口安全商品候选={candidates.Length}，随机选择[{index}]，直接触屏点击");
                budget.CancelAfter(Timeout.Infinite);
                var click = await ctx.Operator.ClickAsync(offers.Nth(index), token);
                ctx.Operator.Log($"京东: 候选[{index}]点击结果={click.Outcome}, 原因={click.Reason}");
                if (click.Downloaded || ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
                if (click.Navigated && !LandingPageInteractionHelper.IsAuthOrChallengeUrl(ctx.Page?.Url))
                {
                    await LandingPageInteractionHelper.TryDismissOverlayAsync(ctx, "京东二跳", OverlayCloseSelector, token);
                }
                return FlowControl.Continue;
            }

            var handles = await CenterClickableFinder.FindCandidatesAsync(
                page, cancellationToken: ct, excludeDownloadLinks: true);
            try
            {
                if (handles.Count > 0)
                {
                    var pick = handles[Random.Shared.Next(handles.Count)];
                    ct.ThrowIfCancellationRequested();
                    if (page.IsClosed || !ReferenceEquals(ctx.Page, page)) return FlowControl.Continue;
                    ctx.Operator.Log($"京东({kind}): 中心区域安全候选={handles.Count}，随机直接触屏点击");
                    budget.CancelAfter(Timeout.Infinite);
                    var click = await ctx.Operator.ClickAsync(pick, token);
                    ctx.Operator.Log($"京东: 中心候选点击结果={click.Outcome}, 原因={click.Reason}");
                    if (click.Downloaded || ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
                }
                else
                {
                    ctx.Operator.Log($"京东({kind}): 当前视口无可点击安全商品，继续停留阅读");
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
            ctx.Operator.Log("京东: 目标筛选预算耗尽，继续停留流程");
            return FlowControl.Continue;
        }
    }
}
