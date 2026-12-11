using System.Text.RegularExpressions;
using Microsoft.Playwright;
using PlaywrightHumanInput;
using QTP.Common;
using QTP.Plugins;
using SMAd.Models;

namespace SMAd.LandingPolicy;

public sealed class PatekStrategy : ILandingPageStrategy
{
    private const string SameTabLinks =
        "a[href]:is(:not([target]), [target=''], [target='_self' i]):not([download]):not([aria-disabled='true']):visible";
    private const string MenuButton = "button[aria-label='Open main menu']";
    private const int ActionTimeoutMs = 6000;
    private const int MenuLoadTimeoutMs = 12000;
    private const int TapReadyTimeoutMs = 9000;
    private const int MaxSwipes = 5;

    private static readonly Regex ModelNumber = new(
        @"^[0-9]{4}[a-z0-9]*(?:-[a-z0-9]+)*-[0-9]{3}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly SMAdTask _owner;

    public PatekStrategy(SMAdTask owner)
    {
        _owner = owner;
    }

    public bool CanHandle(string url) => GetPatekUri(url) != null;

    public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ctx.Page is not { IsClosed: false } page || GetPatekUri(page.Url) is not { } landing
            || ctx.CdpSession is not { } cdp)
        {
            return FlowControl.Continue;
        }

        try
        {
            _owner.LogWriteLine("百达翡丽落地页策略已启动");
            Func<Task<bool>>[] routes =
            [
                () => TryOpenFromBodyAsync(page, cdp, ctx.human, landing, token),
                () => TryOpenFromMenuAsync(page, cdp, landing, token),
                () => TryOpenFromFooterAsync(page, cdp, landing, token)
            ];
            Random.Shared.Shuffle(routes);

            foreach (var route in routes)
            {
                token.ThrowIfCancellationRequested();
                if (!IsCurrentPage(page, landing) || await route())
                    return FlowControl.Continue;
            }

            _owner.LogWriteLine("百达翡丽落地页未找到可触发跳转的链接");
        }
        catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
        {
            token.ThrowIfCancellationRequested();
            _owner.LogWriteLine($"百达翡丽页面未确认跳转：{ex.Message.Split('\n')[0]}");
        }

        return FlowControl.Continue;
    }

    private async Task<bool> TryOpenFromBodyAsync(
        IPage page, ICDPSession cdp, HumanTouchOperator? touch, Uri landing, CancellationToken token)
    {
        var links = page.Locator("main, [role='main']").Locator(SameTabLinks);
        var products = await GetCandidatesAsync(links, landing, IsProduct);
        if (products.Length == 0)
            return false;

        var target = products[Random.Shared.Next(products.Length)];
        var link = await FindLinkAsync(links, target);
        if (link == null)
            return false;

        _owner.LogWriteLine($"百达翡丽正文有 {products.Length} 款腕表参与抽选，本次选择 {target.Segments[^1]}");
        if (touch != null)
            await SwipeTowardAsync(page, cdp, touch, link, landing, token);

        return await FollowAsync(page, cdp, link, landing, target, "正文商品", token);
    }

    private async Task<bool> TryOpenFromMenuAsync(IPage page, ICDPSession cdp, Uri landing, CancellationToken token)
    {
        var toggle = page.Locator(MenuButton).Filter(new() { Visible = true }).First;
        var menu = page.GetByRole(AriaRole.Dialog, new() { Name = "Navigation", Exact = true });

        if (!await menu.IsVisibleAsync())
        {
            if (!await toggle.IsVisibleAsync())
                return false;

            // 页面首屏可能先显示按钮，之后才加载菜单交互。
            try
            {
                await page.WaitForLoadStateAsync(LoadState.Load, new() { Timeout = MenuLoadTimeoutMs });
            }
            catch (TimeoutException)
            {
                token.ThrowIfCancellationRequested();
                return false;
            }

            if (!await TapControlAsync(page, cdp, toggle, landing, token))
                return false;
        }

        if (await WaitForVisibleAsync(menu))
        {
            var collection = menu.GetByRole(AriaRole.Button, new() { Name = "时计系列", Exact = true })
                .Or(menu.GetByRole(AriaRole.Button, new() { Name = "Collection", Exact = true }))
                .And(menu.Locator("button[aria-expanded]")).First;
            if (await collection.IsVisibleAsync() && await collection.GetAttributeAsync("aria-expanded") != "true")
                await TapControlAsync(page, cdp, collection, landing, token);

            if (IsCurrentPage(page, landing)
                && await FollowRandomAsync(page, cdp, menu.Locator(SameTabLinks), landing, IsCollection,
                    "左上角菜单", token))
            {
                return true;
            }

            var close = menu.GetByRole(AriaRole.Button, new() { Name = "Close main menu", Exact = true })
                .Filter(new() { Visible = true }).First;
            if (IsCurrentPage(page, landing) && await close.IsVisibleAsync())
                await TapControlAsync(page, cdp, close, landing, token);
        }

        _owner.LogWriteLine("百达翡丽菜单未提供可用的时计链接");
        return false;
    }

    private async Task<bool> TryOpenFromFooterAsync(IPage page, ICDPSession cdp, Uri landing, CancellationToken token)
    {
        var footer = page.Locator("footer");
        var groups = (await footer.Locator("nav button[aria-expanded]:visible:enabled").AllAsync()).ToArray();
        var standalone = footer.Locator($"{SameTabLinks}:not(nav a)");
        Random.Shared.Shuffle(groups);
        var standaloneFirst = Random.Shared.Next(groups.Length + 1) == 0;
        if (standaloneFirst && await FollowRandomAsync(page, cdp, standalone, landing, IsPublicPage, "页脚", token))
            return true;

        foreach (var button in groups)
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrentPage(page, landing))
                return false;

            if (await button.GetAttributeAsync("aria-expanded") != "true")
            {
                if (!await TapControlAsync(page, cdp, button, landing, token))
                    continue;
                if (await button.GetAttributeAsync("aria-expanded") != "true")
                    break;
            }

            var panelId = await button.GetAttributeAsync("aria-controls");
            if (string.IsNullOrEmpty(panelId)
                || !panelId.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or ':'))
            {
                continue;
            }

            var panel = footer.Locator($"[id='{panelId}']");
            if (await WaitForVisibleAsync(panel)
                && await FollowRandomAsync(page, cdp, panel.Locator(SameTabLinks), landing, IsPublicPage, "页脚", token))
            {
                return true;
            }
        }

        return !standaloneFirst && await FollowRandomAsync(page, cdp, standalone, landing, IsPublicPage, "页脚", token);
    }

    private async Task<bool> FollowRandomAsync(
        IPage page, ICDPSession cdp, ILocator links, Uri landing, Func<Uri, bool> filter,
        string area, CancellationToken token)
    {
        var candidates = await GetCandidatesAsync(links, landing, filter);
        if (candidates.Length == 0)
            return false;

        var target = candidates[Random.Shared.Next(candidates.Length)];
        var link = await FindLinkAsync(links, target);
        return link != null && await FollowAsync(page, cdp, link, landing, target, area, token);
    }

    private async Task<bool> FollowAsync(
        IPage page, ICDPSession cdp, ILocator link, Uri landing, Uri target, string area, CancellationToken token)
    {
        if (!IsCurrentPage(page, landing))
            return false;

        await link.ScrollIntoViewIfNeededAsync(new() { Timeout = ActionTimeoutMs });
        await Task.Delay(300, token);
        if (await link.EvaluateAsync<string>("link => link.href", options: new() { Timeout = ActionTimeoutMs })
            != target.AbsoluteUri || !await TapControlAsync(page, cdp, link, landing, token))
        {
            return false;
        }

        await page.WaitForURLAsync(
            url => GetPatekUri(url) is { } current && !SamePath(current, landing),
            new() { WaitUntil = WaitUntilState.Commit, Timeout = 35000 });

        var path = GetPatekUri(page.Url)?.AbsolutePath;
        _owner.LogWriteLine($"百达翡丽已通过{area}完成跳转：{Uri.UnescapeDataString(path ?? string.Empty)}");
        return true;
    }

    private async Task SwipeTowardAsync(
        IPage page, ICDPSession cdp, HumanTouchOperator touch, ILocator link, Uri landing, CancellationToken token)
    {
        for (var step = 0; step < MaxSwipes && IsCurrentPage(page, landing); step++)
        {
            token.ThrowIfCancellationRequested();
            var bounds = await link.EvaluateAsync<double[]>(
                """
                link => {
                    const rect = link.getBoundingClientRect();
                    return [innerHeight, rect.top, rect.bottom];
                }
                """, options: new() { Timeout = ActionTimeoutMs });
            var height = bounds[0];
            if (height <= 0)
                return;

            if (step > 0 && bounds[1] >= height * 0.15 && bounds[2] <= height * 0.88)
                return;

            var offset = (bounds[1] + bounds[2]) / 2 - height * 0.55;
            var intent = offset < 0 ? SwipeIntent.BackReview : SwipeIntent.Preview;
            var request = touch.RequestForIntent(intent);
            request.DistancePx = (int)Math.Clamp(Math.Abs(offset), height * 0.15, height * 0.48);
            var swipe = await touch.Engine.SwipeAsync(page, cdp, request, token);
            if (swipe == null)
                return;

            _owner.LogWriteLine($"百达翡丽正文已滑动：{swipe.Direction}");
            await Task.Delay(350, token);
        }
    }

    private static async Task<bool> TapControlAsync(
        IPage page, ICDPSession cdp, ILocator control, Uri landing, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            // 全局 Cookie 监听独立运行，等遮挡离开后再派发触控。
            await control.ScrollIntoViewIfNeededAsync(new() { Timeout = ActionTimeoutMs });
            await using var element = await control.ElementHandleAsync(new() { Timeout = ActionTimeoutMs });
            await using var ready = await page.WaitForFunctionAsync(
                """
                element => {
                    if (!element.isConnected || element.matches(':disabled, [aria-disabled="true"]'))
                        return false;
                    const rect = element.getBoundingClientRect();
                    const left = Math.max(0, rect.left);
                    const top = Math.max(0, rect.top);
                    const right = Math.min(innerWidth, rect.right);
                    const bottom = Math.min(innerHeight, rect.bottom);
                    return right - left > 2 && bottom - top > 2
                        && element.contains(document.elementFromPoint((left + right) / 2, (top + bottom) / 2));
                }
                """, element, new() { Timeout = TapReadyTimeoutMs });
        }
        catch (TimeoutException)
        {
            token.ThrowIfCancellationRequested();
            return false;
        }

        if (!IsCurrentPage(page, landing))
            return false;

        var tapped = await CDPHelper.TouchClickVisibleLocatorAsync(page, cdp, control, token,
            insetPercentMin: 50, insetPercentMax: 50,
            minPostDelayMs: 1000, maxPostDelayMs: 2000, useTinyMove: false);
        token.ThrowIfCancellationRequested();
        return tapped;
    }

    private static async Task<Uri[]> GetCandidatesAsync(ILocator links, Uri landing, Func<Uri, bool> filter)
    {
        var hrefs = await links.EvaluateAllAsync<string[]>("links => links.map(link => link.href)");
        return hrefs.Select(GetPatekUri)
            .OfType<Uri>()
            .Where(uri => !SamePath(uri, landing) && filter(uri))
            .DistinctBy(uri => uri.AbsolutePath.TrimEnd('/'), StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static async Task<ILocator?> FindLinkAsync(ILocator links, Uri target)
    {
        var index = await links.EvaluateAllAsync<int>(
            "(links, href) => links.findIndex(link => link.href === href)", target.AbsoluteUri);
        return index < 0 ? null : links.Nth(index);
    }

    private static async Task<bool> WaitForVisibleAsync(ILocator locator)
    {
        try
        {
            await locator.WaitForAsync(new() { Timeout = ActionTimeoutMs });
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static Uri? GetPatekUri(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.Host == "www.patek.com" || uri.Host == "patek.com")
            ? uri
            : null;

    private static bool IsCurrentPage(IPage page, Uri landing) =>
        !page.IsClosed && GetPatekUri(page.Url) is { } current && SamePath(current, landing);

    private static bool SamePath(Uri first, Uri second) =>
        first.AbsolutePath.TrimEnd('/').Equals(second.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static bool IsCollection(Uri uri) =>
        GetSection(uri) is "时计系列" or "collection" or "collections";

    private static bool IsProduct(Uri uri) =>
        IsCollection(uri) && uri.Segments.Length >= 5 && ModelNumber.IsMatch(uri.Segments[^1].TrimEnd('/'));

    private static bool IsPublicPage(Uri uri) =>
        IsCollection(uri) || GetSection(uri) is "制表企业" or "company" or "manufacture" or "博物馆"
            or "museum" or "术语表" or "glossary" or "法律声明" or "legal-notice" or "privacy-policy";

    private static string GetSection(Uri uri) =>
        uri.Segments.Length > 2 ? Uri.UnescapeDataString(uri.Segments[2].TrimEnd('/')) : string.Empty;
}

