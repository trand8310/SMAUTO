using Microsoft.Playwright;
using QTP.Common;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy;

/// <summary>
/// 叮咚聚合下载落地页（cdn.aabcx.cn/dingdong/.../landing.html）域名策略。
/// 该站是 JS 渲染的 APP 推广落地页（参数含 jbp_pkg/package/template_id），页面渲染前后 DOM 差异大，
/// 通用内容分类在跳转瞬间容易误判为普通内容页而只滑两次就结束。这里按域名固定走下载落地页动作：
/// 等待首屏 JS 渲染 → 按通用下载节奏阅读 → 严格尊重 NotTriggerDownload → 视口内找到主下载 CTA 才随机单次点击。
/// SPA 首屏无文本时保持静态阅读，不空滑、不重放点击。
/// </summary>
public sealed class AabcxLandingPageStrategy : ILandingPageStrategy
{
    public const int DownloadClickChancePercent = 70;

    public static bool IsLandingUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        if (host != "cdn.aabcx.cn" && !host.EndsWith(".aabcx.cn", StringComparison.Ordinal)) return false;
        var path = uri.AbsolutePath.ToLowerInvariant();
        return path.Contains("/dingdong/") || path.Contains("landing");
    }

    public bool CanHandle(string url) => IsLandingUrl(url);

    public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = ctx.Page;
        if (page == null || page.IsClosed || !CanHandle(page.Url)) return FlowControl.Continue;
        var initialUrl = page.Url;

        // SPA（rrweb + landing bundle）先给首屏脚本渲染时间，再采样分类与下载按钮。
        await Task.Delay(CommonHelper.RandomRange(1400, 2400), token);
        if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl) return FlowControl.Continue;

        var inspect = await AppDownloadLandingClassifier.InspectPageAsync(page, token);
        ctx.Operator.Log($"Aabcx(叮咚聚合): 首屏分类={inspect.Category} ({inspect.Reason}), NotTriggerDownload={ctx.Config.NotTriggerDownload}");
        var profile = inspect.Category switch
        {
            LandingPageCategory.GameAppDownload => LandingBrowseProfile.GameDownload,
            LandingPageCategory.FinanceAppDownload => LandingBrowseProfile.FinanceDownload,
            _ => LandingBrowseProfile.GeneralAppDownload
        };

        if (!await ViewportLandingInteraction.BrowseAsync(ctx, "Aabcx下载落地页", token, profile))
            return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;
        if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
        if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl) return FlowControl.Continue;

        if (ctx.Config.NotTriggerDownload)
        {
            ctx.Operator.Log("Aabcx(叮咚聚合): 已开启禁止触发下载(NotTriggerDownload=true)，只保持自然阅读");
            return FlowControl.Continue;
        }
        if (Random.Shared.Next(100) >= DownloadClickChancePercent)
        {
            ctx.Operator.Log("Aabcx(叮咚聚合): 本次只阅读不点击下载");
            return FlowControl.Continue;
        }

        var pause = TimeSpan.FromMilliseconds(Random.Shared.Next(800, 1600));
        await Task.Delay(pause, token);
        ctx.human.Session.RecordObserve(pause);
        if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl) return FlowControl.Continue;

        // SPA 初始分类可能为 GeneralContent，但下载 CTA 定位不依赖分类；统一按通用下载页评分查找。
        var cta = await AppDownloadLandingClassifier.FindVisibleDownloadCtaAsync(page, LandingPageCategory.GeneralAppDownload, token);
        if (cta == null)
        {
            ctx.Operator.Log("Aabcx(叮咚聚合): 当前视口未找到未被遮挡的主下载按钮，继续停留阅读");
            return FlowControl.Continue;
        }

        try
        {
            ctx.Operator.Log("Aabcx(叮咚聚合): 定位到当前视口主下载按钮，执行真实触屏点击");
            var click = await ctx.Operator.ClickAsync(cta, token);
            ctx.Operator.Log($"Aabcx(叮咚聚合): 主下载按钮点击结果={click.Outcome}, 原因={click.Reason}");
            if (click.Downloaded || ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
        }
        finally
        {
            try { await cta.DisposeAsync(); } catch { }
        }

        return FlowControl.Continue;
    }
}
