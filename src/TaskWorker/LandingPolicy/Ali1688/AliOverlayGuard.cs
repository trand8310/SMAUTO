using Microsoft.Playwright;
using QTP.Common;
using TaskWorker.Browser;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy
{
    internal static class AliOverlayGuard
    {
        private const string AliAppDownloadModalCloseSelector = ".androidOpenModal .closeBtn, .iosOpenModal .closeIcon";
        internal static void Start(WorkerRunContext ctx, CancellationToken token)
        {
            if (Interlocked.Exchange(ref ctx.PageElementGuardStarted, 1) == 1)
                return;

            ctx.PageElementGuardTask = Task.Run(async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(CommonHelper.RandomRange(800, 1200), token);

                            var active = ctx.ActivePage;
                            var page = active?.Page;
                            var cdpSession = active?.Session;
                            if (page == null || cdpSession == null)
                                continue;

                            if (page.IsClosed)
                                continue;

                            // 只处理 1688 页面上的 App 唤端弹层。点击落地页候选后可能跳转到
                            // havanalogin.taobao.com 登录页或 terms.alicdn.com 协议页，这些页面上的
                            // “关闭”样式元素并不是询盘弹层，继续后台点击会误触登录/协议链接。
                            if (!Is1688Host(page.Url)
                                || LandingPageInteractionHelper.IsAuthOrChallengeUrl(page.Url)
                                || LandingPageInteractionHelper.IsLegalOrAgreementUrl(page.Url))
                                continue;

                            var closeBtn = page.Locator(AliAppDownloadModalCloseSelector);
                            var closeBtnCount = await closeBtn.CountAsync();
                            if (closeBtnCount <= 0)
                                continue;

                            for (var index = 0; index < closeBtnCount; index++)
                            {
                                if (token.IsCancellationRequested || page.IsClosed)
                                    break;

                                var target = closeBtn.Nth(index);
                                if (!await target.IsVisibleAsync())
                                    continue;

                                var result = await ctx.Operator.Actions.ExecuteAsync("CloseOverlay", async (b, ct) =>
                                {
                                    if (!ReferenceEquals(b, active)) return false;
                                    return await ctx.human.Engine.TapAsync(b.Page, b.Session, target, cancellationToken: ct);
                                }, null, token, (_, ct) => target.IsHiddenAsync().WaitAsync(ct), timeoutMs: 4000);
                                if (result.EffectVerified)
                                    ctx.Operator.Log($"神马搜索:ProcessingPageElementTask 已确认1688弹框关闭");
                                await Task.Delay(CommonHelper.RandomRange(300, 600), token);
                                break;
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (PlaywrightException ex) when (PageLifecycle.IsClosedPlaywrightException(ex))
                        {
                            ctx.Operator.Log($"神马搜索:ProcessingPageElementTask 页面已关闭: {ex.Message}");
                            break;
                        }
                        catch (Exception ex)
                        {
                            ctx.Operator.Log($"神马搜索:ProcessingPageElementTask异常: {ex.Message}");
                            await Task.Delay(CommonHelper.RandomRange(800, 1200), token);
                        }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref ctx.PageElementGuardStarted, 0);
                }
            }, token);
        }

        private static bool Is1688Host(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            var host = uri.Host.ToLowerInvariant();
            return host == "1688.com" || host.EndsWith(".1688.com", StringComparison.Ordinal);
        }
    }
}
