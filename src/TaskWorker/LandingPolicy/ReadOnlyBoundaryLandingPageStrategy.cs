using TaskWorker.Models;

namespace TaskWorker.LandingPolicy;

/// <summary>
/// 登录/通行证/风控验证/协议条款等边界页面的只读策略。
/// 这些页面通常由落地页候选误点或账号态失效跳转而来，任何点击（同意、关闭、验证、切换）都可能改变会话或误触第三跳，
/// 因此只做识别与停留，不派发任何触摸输入。风控验证页由 RiskChallengeGate 在策略分派前拦截，这里主要覆盖登录与协议页。
/// </summary>
public sealed class ReadOnlyBoundaryLandingPageStrategy : ILandingPageStrategy
{
    public bool CanHandle(string url)
        => LandingPageInteractionHelper.IsAuthOrChallengeUrl(url)
           || LandingPageInteractionHelper.IsLegalOrAgreementUrl(url);

    public Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = ctx.Page;
        if (page == null || page.IsClosed) return Task.FromResult(FlowControl.Continue);
        var url = page.Url;
        if (!CanHandle(url)) return Task.FromResult(FlowControl.Continue);

        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "unknown";
        var kind = LandingPageInteractionHelper.IsAuthOrChallengeUrl(url) ? "登录/验证边界页" : "协议/条款只读页";
        ctx.Operator.Log($"站点边界保护: 命中{kind}({host})，保持只读停留，不点击任何控件");
        return Task.FromResult(ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue);
    }
}
