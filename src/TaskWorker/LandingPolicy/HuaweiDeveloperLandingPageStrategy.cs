using Microsoft.Playwright;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy;

/// <summary>
/// 华为开发者联盟（developer.huawei.com）活动/专题落地页策略。
/// 该域名常见于百度爱采购二跳的官方营销专题（如“鸿蒙应用开发者激励计划”），页面为长图文官网页：
/// 只按官方专题节奏慢读主视觉、权益与活动规则，不追加页面候选点击，避免从官方活动页继续外跳、
/// 误触“立即报名/登录/下载”等改变账号或安装状态的控件。下载由页面自身证书/下载事件判断，不在此处伪造。
/// </summary>
public sealed class HuaweiDeveloperLandingPageStrategy : ILandingPageStrategy
{
    public static bool IsDeveloperHost(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        return host == "developer.huawei.com" || host.EndsWith(".developer.huawei.com", StringComparison.Ordinal);
    }

    public bool CanHandle(string url) => IsDeveloperHost(url);

    public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = ctx.Page;
        if (page == null || page.IsClosed || !CanHandle(page.Url)) return FlowControl.Continue;

        ctx.Operator.Log("华为开发者联盟: 官方活动/激励专题页，按品牌活动节奏阅读，不追加站内外点击");
        var browse = await ViewportLandingInteraction.BrowseAsync(ctx, "华为开发者", token, LandingBrowseProfile.BrandActivity);
        if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
        if (!browse)
        {
            ctx.Operator.Log("华为开发者联盟: 浏览未完成，保持停留流程");
        }
        return FlowControl.Continue;
    }
}
