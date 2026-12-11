using Microsoft.Playwright;
using QTP.Common;
using QTP.Plugins;
using SMAd.Models;

namespace SMAd.LandingPolicy
{
    public sealed class OmegawatchesStrategy : ILandingPageStrategy
    {
        private const string MobileMenu = "omega-header button[data-role='toggle-main-menu']";
        private const string ActiveMenuLevel = "omega-header [role='dialog'][data-state='open'] > div[aria-hidden='false']";
        private const string FooterSections = "button[data-qa-id^='accordion-menu-footer-button-trigger-']:visible:enabled";
        private const string VisibleLinks = "a[href]:is(:not([target]), [target=''], [target='_self' i]):not([download]):not([aria-disabled='true']):visible";
        private const int MenuTimeout = 6500;
        private const int NavigationTimeout = 35000;
        private static readonly string[] ContentPaths =
        [
            "/watches", "/watchfinder", "/suggestions", "/gifts", "/planet-omega",
            "/masterchronometer", "/customer-service", "/store",
            "/terms-of-use", "/privacy-policy", "/conditions-of-sale"
        ];

        private readonly SMAdTask _owner;

        public OmegawatchesStrategy(SMAdTask owner)
        {
            _owner = owner;
        }

 
        private static Uri? GetOmegaUri(string url)
        {
            return Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && uri.IsDefaultPort
                && string.IsNullOrEmpty(uri.UserInfo)
                && (uri.Host == "www.omegawatches.cn" || uri.Host == "omegawatches.cn")
                ? uri
                : null;
        }

        //https://www.omegawatches.cn/watches/constellation/constellation/catalog?filter_suggestion=11871

        private static bool IsOmegaUrl(string url) => GetOmegaUri(url) != null;

        public bool CanHandle(string url) => IsOmegaUrl(url);

        public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var page = ctx.Page;
            if (page == null || page.IsClosed || GetOmegaUri(page.Url) is not { } landing)
                return FlowControl.Continue;

            try
            {
                if (ctx.CdpSession is not { } cdp)
                    return FlowControl.Continue;

                Func<Task<bool>>[] routes =
                [
                    () => TryOpenFromMenuAsync(page, cdp, landing, token),
                    () => TryOpenFromBodyAsync(page, cdp, landing, token),
                    () => TryOpenFromFooterAsync(page, cdp, landing, token)
                ];
                Random.Shared.Shuffle(routes);

                foreach (var route in routes)
                {
                    token.ThrowIfCancellationRequested();
                    if (page.IsClosed || !MatchesPage(page.Url, landing) || await route())
                        break;
                }
            }
            catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
            {
                token.ThrowIfCancellationRequested();
                _owner.LogWriteLine($"欧米茄页面未确认跳转：{ex.Message.Split('\n')[0]}");
            }

            return FlowControl.Continue;
        }

        private async Task<bool> TryOpenFromMenuAsync(IPage page, ICDPSession cdp, Uri landing, CancellationToken token)
        {
            var toggle = page.Locator(MobileMenu);
            try
            {
                await toggle.WaitForAsync(new() { Timeout = MenuTimeout });
            }
            catch (TimeoutException)
            {
                token.ThrowIfCancellationRequested();
                return false;
            }

            var level = page.Locator(ActiveMenuLevel);
            if (await toggle.GetAttributeAsync("aria-expanded") != "true"
                && !await TapControlAsync(page, cdp, toggle, landing, token))
            {
                return false;
            }

            var collections = level.Locator("[data-slot='mobile-menu-category-tree-level']");
            if (await collections.IsVisibleAsync())
                return await TryFollowLinkAsync(page, cdp, collections.Locator(VisibleLinks), landing, "左上角菜单", token);

            var categories = level.Locator("[data-slot='mobile-menu-category-level']");
            var watches = level.GetByRole(AriaRole.Button, new() { Name = "腕表", Exact = true });
            if (!await categories.IsVisibleAsync() && !await TapControlAsync(page, cdp, watches, landing, token))
                return false;

            await categories.WaitForAsync(new() { Timeout = MenuTimeout });
            var series = (await categories.GetByRole(AriaRole.Button).Filter(new() { Visible = true }).AllAsync()).ToArray();
            if (series.Length == 0)
                return await TryFollowLinkAsync(page, cdp, categories.Locator(VisibleLinks), landing, "左上角菜单", token);

            var choice = series[Random.Shared.Next(series.Length)];
            if (!await TapControlAsync(page, cdp, choice, landing, token))
                return false;

            await collections.WaitForAsync(new() { Timeout = MenuTimeout });
            return await TryFollowLinkAsync(page, cdp, collections.Locator(VisibleLinks), landing, "左上角菜单", token);
        }

        private async Task<bool> TryOpenFromBodyAsync(IPage page, ICDPSession cdp, Uri landing, CancellationToken token)
        {
            var main = page.Locator("main");
            if (await TryFollowLinkAsync(page, cdp, main.Locator(VisibleLinks), landing, "正文", token))
                return true;

            var materialButtons = main.Locator(".swiper-slide-active button.ow-mod_45-slide-btn[data-slide]:visible:enabled");
            var withLinks = await materialButtons.EvaluateAllAsync<int[]>(
                """
                buttons => buttons.flatMap((button, index) =>
                    document.getElementById(button.dataset.slide)?.querySelector("a[href*='/suggestions/']") ? [index] : [])
                """);
            if (withLinks.Length == 0)
                return false;

            var material = materialButtons.Nth(withLinks[Random.Shared.Next(withLinks.Length)]);
            if (!await TapControlAsync(page, cdp, material, landing, token))
                return false;

            var materialLinks = page.Locator(".ow-slider-popin__item.swiper-slide-active").Locator(VisibleLinks);
            await materialLinks.First.WaitForAsync(new() { Timeout = MenuTimeout });
            return await TryFollowLinkAsync(page, cdp, materialLinks, landing, "正文·材质", token);
        }

        private async Task<bool> TryOpenFromFooterAsync(IPage page, ICDPSession cdp, Uri landing, CancellationToken token)
        {
            var footer = page.Locator("omega-footer, footer");
            if (await TryFollowLinkAsync(page, cdp, footer.Locator(VisibleLinks), landing, "页脚", token))
                return true;

            var sections = (await footer.Locator(FooterSections).AllAsync()).ToArray();
            Random.Shared.Shuffle(sections);

            foreach (var section in sections)
            {
                token.ThrowIfCancellationRequested();
                if (page.IsClosed || !MatchesPage(page.Url, landing))
                    return false;

                var label = (await section.InnerTextAsync(new() { Timeout = MenuTimeout })).Trim();
                if (string.IsNullOrWhiteSpace(label))
                    continue;

                if (await section.GetAttributeAsync("aria-expanded") != "true"
                    && !await TapControlAsync(page, cdp, section, landing, token))
                {
                    continue;
                }

                var panel = footer.GetByRole(AriaRole.Region, new() { Name = label, Exact = true });
                await panel.WaitForAsync(new() { Timeout = MenuTimeout });
                if (await TryFollowLinkAsync(page, cdp, panel.Locator(VisibleLinks), landing, $"页脚·{label}", token))
                    return true;
            }

            return false;
        }

        private async Task<bool> TryFollowLinkAsync(
            IPage page, ICDPSession cdp, ILocator links, Uri landing, string area, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (page.IsClosed || !MatchesPage(page.Url, landing))
                return false;

            var hrefs = await links.EvaluateAllAsync<string[]>("links => links.map(link => link.href)");
            var destinations = hrefs.Select(GetOmegaUri)
                .OfType<Uri>()
                .Where(uri => !SamePath(uri, landing) && IsContentPath(uri))
                .DistinctBy(uri => uri.AbsolutePath.TrimEnd('/'), StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Random.Shared.Shuffle(destinations);

            foreach (var destination in destinations)
            {
                var link = await FindLinkAsync(links, destination);
                if (link == null || !await TapControlAsync(page, cdp, link, landing, token))
                    continue;

                await page.WaitForURLAsync(
                    url => GetOmegaUri(url) is { } current && !SamePath(current, landing),
                    new() { Timeout = NavigationTimeout, WaitUntil = WaitUntilState.Commit });
                _owner.LogWriteLine($"欧米茄已通过{area}完成一次跳转：{GetOmegaUri(page.Url)?.AbsolutePath}");
                return true;
            }

            return false;
        }

        private static bool IsContentPath(Uri uri)
        {
            var path = uri.AbsolutePath.TrimEnd('/');
            if (path.StartsWith("/watch-omega-", StringComparison.OrdinalIgnoreCase))
                return true;

            if (path.StartsWith("/store/", StringComparison.OrdinalIgnoreCase))
                return false;

            return ContentPaths.Any(prefix => path.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase));
        }

        private static bool MatchesPage(string url, Uri target) =>
            GetOmegaUri(url) is { } current && SamePath(current, target);

        private static bool SamePath(Uri first, Uri second) =>
            first.AbsolutePath.TrimEnd('/').Equals(second.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

        private static async Task<bool> TapControlAsync(
            IPage page, ICDPSession cdp, ILocator control, Uri landing, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await control.WaitForAsync(new() { Timeout = MenuTimeout });
            if (page.IsClosed || !MatchesPage(page.Url, landing))
                return false;

            return await TapVisibleAsync(page, cdp, control, token);
        }

        private static async Task<bool> TapVisibleAsync(
            IPage page, ICDPSession cdp, ILocator locator, CancellationToken token)
        {
            var tapped = await CDPHelper.TouchClickVisibleLocatorAsync(page, cdp, locator, token,
                insetPercentMin: 50, insetPercentMax: 50,
                minPostDelayMs: 1000, maxPostDelayMs: 2000, useTinyMove: false);
            token.ThrowIfCancellationRequested();
            return tapped;
        }

        private static async Task<ILocator?> FindLinkAsync(ILocator links, Uri target)
        {
            var index = await links.EvaluateAllAsync<int>(
                """
                (links, [origin, path]) => links.findIndex(link => {
                    const url = new URL(link.href);
                    return url.origin === origin && url.pathname.replace(/\/$/, '').toLowerCase() === path;
                })
                """,
                new[] { target.GetLeftPart(UriPartial.Authority), target.AbsolutePath.TrimEnd('/').ToLowerInvariant() });
            return index < 0 ? null : links.Nth(index);
        }
    }
}
