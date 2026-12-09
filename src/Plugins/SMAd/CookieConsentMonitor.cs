using System.Text.RegularExpressions;
using Microsoft.Playwright;
using QTP.Common;

namespace SMAd;

internal static class CookieConsentMonitor
{
    private const string BannerSelectors =
        "omega-cookies, #klaro-cookie-notice, #klaro, .klaro, " +
        "#onetrust-banner-sdk, #onetrust-pc-sdk, #CybotCookiebotDialog, " +
        ".cky-consent-container, #didomi-popup, #cookie-banner, [data-cookie-banner], [data-testid='cookie-banner']";

    private const string AcceptSelectors =
        "#onetrust-accept-btn-handler, #CybotCookiebotDialogBodyLevelButtonLevelOptinAllowAll, " +
        ".cky-btn-accept, #didomi-notice-agree-button";

    private static readonly Regex AcceptNames = new(
        @"^(?:全部同意|同意全部|全部接受|接受全部|全部允许|允许全部|(?:同意|接受|允许)所有(?:的?\s*Cookies?)?|Accept(?:\s+(?:all(?:\s+cookies?)?|cookies?))?|Allow all(?:\s+cookies?)?|Agree to all(?:\s+cookies?)?)$",
        RegexOptions.IgnoreCase);

    public static async Task MonitorAsync(IBrowserContext context, Action<string> log, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(600));

        try
        {
            do
            {
                token.ThrowIfCancellationRequested();
                foreach (var page in context.Pages)
                {
                    token.ThrowIfCancellationRequested();
                    if (page.IsClosed)
                        continue;

                    foreach (var frame in page.Frames)
                        await CheckFrameAsync(page, frame, log, token);
                }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                log($"Cookie 监听任务结束：{ex.Message.Split('\n')[0]}");
        }
    }

    private static async Task CheckFrameAsync(IPage page, IFrame frame, Action<string> log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (page.IsClosed || frame.IsDetached)
            return;

        try
        {
            var button = GetAcceptButton(frame);
            if (!await button.IsVisibleAsync())
                return;

            token.ThrowIfCancellationRequested();

            //CDPHelper.MouseClickAsync(page,cdpSession)

 


            var clicked = await button.EvaluateAsync<bool>(
                """
                button => {
                    const key = Symbol.for('smauto.cookieConsentHandled');
                    const handled = globalThis[key] ??= new WeakSet();
                    if (!button.isConnected || handled.has(button) || typeof button.click !== 'function'
                        || button.matches(':disabled, [aria-disabled="true"]') || !button.getClientRects().length) {
                        return false;
                    }
                    handled.add(button);
                    button.click();
                    return true;
                }
                """,
                options: new() { Timeout = 700 });
            if (clicked && Uri.TryCreate(page.Url, UriKind.Absolute, out var uri))
                log($"已点击 Cookie 同意按钮：{uri.Host}");
        }
        catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
        {
            // 标签页或 iframe 可能在查找按钮时跳转或关闭。
        }
    }

    private static ILocator GetAcceptButton(IFrame frame)
    {
        var banner = frame.Locator(BannerSelectors);
        return banner.GetByRole(AriaRole.Button, new() { NameRegex = AcceptNames })
            .Or(banner.Locator(AcceptSelectors))
            .Filter(new() { Visible = true })
            .First;
    }
}
