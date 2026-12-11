using System.Text.RegularExpressions;
using Microsoft.Playwright;
using QTP.Common;
using QTP.Plugins;

namespace SMAd;

internal static class CookieConsentMonitor
{
    private const int MinConfirmDelayMs = 3000;
    private const int MaxConfirmDelayMs = 5000;

    private const string BannerSelectors =
        "omega-cookies, #klaro-cookie-notice, #klaro, .klaro, " +
        "#onetrust-banner-sdk, #onetrust-pc-sdk, #CybotCookiebotDialog, " +
        ".cky-consent-container, #didomi-popup, #cookie-banner, [data-cookie-banner], [data-testid='cookie-banner']";

    private const string AcceptSelectors =
        "#onetrust-accept-btn-handler, #CybotCookiebotDialogBodyLevelButtonLevelOptinAllowAll, " +
        ".cky-btn-accept, #didomi-notice-agree-button";

    private static readonly Regex CookieDialogNames = new(
        @"^Cookies?\s*(?:声明|设置|偏好(?:设置)?|政策|Consent|Settings|Preferences|Notice|Statement|Policy)$",
        RegexOptions.IgnoreCase);

    private static readonly Regex AcceptNames = new(
        @"^(?:全部同意|同意全部|全部接受|接受全部|全部允许|允许全部|(?:同意|接受|允许)所有(?:的?\s*Cookies?)?|Accept(?:\s+(?:all(?:\s+cookies?)?|cookies?))?|Allow all(?:\s+cookies?)?|Agree to all(?:\s+cookies?)?)$",
        RegexOptions.IgnoreCase);

    public static async Task MonitorAsync(
        IBrowserContext context, CDPSessionManager sessions, Action<string> log, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(600));

        try
        {
            do
            {
                token.ThrowIfCancellationRequested();
                foreach (var page in Snapshot(() => context.Pages))
                {
                    token.ThrowIfCancellationRequested();
                    if (page.IsClosed)
                        continue;

                    foreach (var frame in Snapshot(() => page.Frames))
                        await CheckFrameAsync(page, frame, sessions, log, token);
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

    private static T[] Snapshot<T>(Func<IReadOnlyList<T>> read)
    {
        try
        {
            return read().ToArray();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // Playwright 可能正添加或移除页面、框架，下次扫描再读取。
            return [];
        }
    }

    private static async Task CheckFrameAsync(
        IPage page, IFrame frame, CDPSessionManager sessions, Action<string> log, CancellationToken token)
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
            var scheduleId = Guid.NewGuid().ToString("N");
            var scheduled = await button.EvaluateAsync<bool>(
                """
                (button, id) => {
                    const key = Symbol.for('smauto.cookieConsentSchedules');
                    const schedules = globalThis[key] ??= new WeakMap();
                    if (!button.isConnected || schedules.has(button)
                        || button.matches(':disabled, [aria-disabled="true"]') || !button.getClientRects().length) {
                        return false;
                    }
                    schedules.set(button, id);
                    return true;
                }
                """,
                scheduleId, new() { Timeout = 700 });
            if (scheduled)
                _ = ConfirmAfterDelayAsync(page, frame, button, scheduleId, sessions, log, token);
        }
        catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
        {
            // 标签页或 iframe 可能在查找按钮时跳转或关闭。
        }
    }

    private static async Task ConfirmAfterDelayAsync(
        IPage page, IFrame frame, ILocator button, string scheduleId, CDPSessionManager sessions,
        Action<string> log, CancellationToken token)
    {
        try
        {
            await Task.Delay(Random.Shared.Next(MinConfirmDelayMs, MaxConfirmDelayMs + 1), token);
            if (page.IsClosed || frame.IsDetached || !await button.IsVisibleAsync())
                return;

            await using var element = await button.ElementHandleAsync(new() { Timeout = 700 });
            var isScheduledButton = await element.EvaluateAsync<bool>(
                """
                (button, id) => globalThis[Symbol.for('smauto.cookieConsentSchedules')]?.get(button) === id
                    && button.isConnected && !button.matches(':disabled, [aria-disabled="true"]')
                """,
                scheduleId);
            if (!isScheduledButton || page.IsClosed || frame.IsDetached)
                return;

            var cdpSession = await sessions.GetOrCreateSessionAsync(page);
            token.ThrowIfCancellationRequested();
            if (await CDPHelper.MouseClickAsync(page, cdpSession, element, timeout: 1800)
                && Uri.TryCreate(page.Url, UriKind.Absolute, out var uri))
            {
                log($"已点击 Cookie 同意按钮：{uri.Host}");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is TimeoutException or PlaywrightException
            || ex is InvalidOperationException && (page.IsClosed || frame.IsDetached || token.IsCancellationRequested))
        {
            // 等待期间，页面或弹窗可能已经离开。
        }
        catch (Exception ex)
        {
            log($"Cookie 延时确认结束：{ex.Message.Split('\n')[0]}");
        }
    }

    private static ILocator GetAcceptButton(IFrame frame)
    {
        var banner = frame.Locator(BannerSelectors)
            .Or(frame.GetByRole(AriaRole.Dialog, new() { NameRegex = CookieDialogNames }));
        return banner.GetByRole(AriaRole.Button, new() { NameRegex = AcceptNames })
            .Or(banner.Locator(AcceptSelectors))
            .Filter(new() { Visible = true })
            .First;
    }
}
