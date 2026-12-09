using Microsoft.Playwright;
using PlaywrightHumanInput;
using QTP.Common;
using QTP.Plugins;
using SMAd.Models;

namespace SMAd.LandingPolicy
{
    public sealed class BlancpainStrategy : ILandingPageStrategy
    {
        private const string ProductLinks = "main .node-watch .node-watch-media a[href]:is(:not([target]), [target=''], [target='_self' i]):not([download]):visible";
        private const string PageLinks = "a[href]:is(:not([target]), [target=''], [target='_self' i]):not([download]):not([aria-hidden='true']):visible";
        private const string MenuToggle = "button.burger";
        private const int MaxVerticalSwipes = 6;
        private const int MaxHorizontalSwipes = 8;
        private readonly SMAdTask _owner;

        public BlancpainStrategy(SMAdTask owner)
        {
            _owner = owner;
        }

        private static Uri? GetBlancpainUri(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo)
            && (uri.Host == "www.blancpain.cn" || uri.Host == "blancpain.cn")
                ? uri
                : null;

        public bool CanHandle(string url) => GetBlancpainUri(url) != null;

        public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var page = ctx.Page;
            if (page == null || page.IsClosed || GetBlancpainUri(page.Url) is not { } landing)
                return FlowControl.Continue;

            try
            {
                if (ctx.CdpSession is not { } cdp || ctx.human is not { } touch)
                    return FlowControl.Continue;

                Func<Task<bool>>[] routes =
                [
                    () => TryOpenProductFromBodyAsync(page, cdp, touch, landing, token),
                    () => TryOpenFromMenuAsync(page, cdp, landing, token),
                    () => TryOpenFromFooterAsync(page, cdp, landing, token)
                ];
                var menu = page.Locator(MenuToggle);
                if (await menu.IsVisibleAsync()
                    && (await menu.GetAttributeAsync("aria-label"))?.Equals("Close menu", StringComparison.OrdinalIgnoreCase) == true)
                {
                    (routes[0], routes[1]) = (routes[1], routes[0]);
                }
                else
                {
                    Random.Shared.Shuffle(routes);
                }

                foreach (var route in routes)
                {
                    token.ThrowIfCancellationRequested();
                    if (!IsCurrentPage(page, landing) || await route())
                        break;
                }
            }
            catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
            {
                token.ThrowIfCancellationRequested();
                _owner.LogWriteLine($"宝珀商品跳转未完成：{ex.Message.Split('\n')[0]}");
            }

            return FlowControl.Continue;
        }

        private async Task<bool> TryOpenProductFromBodyAsync(
            IPage page, ICDPSession cdp, HumanTouchOperator touch, Uri landing, CancellationToken token)
        {
            var cards = page.Locator(ProductLinks);
            var products = await GetDestinationsAsync(cards, landing, _ => true);
            if (products.Length == 0)
                return false;

            var selected = products[Random.Shared.Next(products.Length)];
            _owner.LogWriteLine($"宝珀落地页有{products.Length}款腕表参与随机选择，本次选中：{selected.AbsolutePath}");
            return await OpenProductAsync(page, cdp, touch, landing, selected, token);
        }

        private async Task<bool> OpenProductAsync(
            IPage page, ICDPSession cdp, HumanTouchOperator touch, Uri landing, Uri selected, CancellationToken token)
        {
            var card = await FindLinkAsync(page.Locator(ProductLinks), selected);
            if (card == null)
                return false;

            if (!IsCurrentPage(page, landing))
                return false;

            await ScrollTowardCardAsync(page, cdp, touch, card, landing, token);
            return await FollowAsync(page, cdp, card, landing, selected, "正文商品", token);
        }

        private async Task<bool> TryOpenFromMenuAsync(IPage page, ICDPSession cdp, Uri landing, CancellationToken token)
        {
            var toggle = page.Locator(MenuToggle);
            if (!await toggle.IsVisibleAsync())
                return false;

            if ((await toggle.GetAttributeAsync("aria-label"))?.Equals("Close menu", StringComparison.OrdinalIgnoreCase) != true
                && !await TapControlAsync(page, cdp, toggle, landing, token))
            {
                return false;
            }

            var collections = page.GetByRole(AriaRole.Button, new() { Name = "产品系列", Exact = true })
                .And(page.Locator("button.menu-level-0-link"));
            var group = collections.Locator("xpath=parent::li");
            var groupClass = await group.GetAttributeAsync("class", new() { Timeout = 4000 });
            if (groupClass?.Split(' ').Contains("accordion-expanded", StringComparer.Ordinal) != true
                && !await TapControlAsync(page, cdp, collections, landing, token))
            {
                return false;
            }

            var links = group.Locator("a.menu-level-1-link[href]:is(:not([target]), [target=''], [target='_self' i]):not([download]):visible");
            await links.First.WaitForAsync(new() { Timeout = 6000 });
            return await TryFollowRandomLinkAsync(page, cdp, links, landing, "左上角菜单", token);
        }

        private async Task<bool> TryOpenFromFooterAsync(IPage page, ICDPSession cdp, Uri landing, CancellationToken token)
        {
            var footer = page.Locator("footer");
            Func<Task<bool>>[] groups =
            [
                () => TryOpenFooterGroupAsync(page, cdp, footer.Locator(".nav-toggle#block-brand"), landing, token),
                () => TryOpenFooterGroupAsync(page, cdp, footer.Locator(".nav-toggle#block-collections"), landing, token),
                () => TryOpenFooterGroupAsync(page, cdp, footer.Locator(".nav-toggle#block-services"), landing, token),
                () => TryOpenFooterGroupAsync(page, cdp, footer.Locator(".nav-toggle#block-blancpain-footer"), landing, token),
                () => TryFollowRandomLinkAsync(page, cdp, footer.Locator(PageLinks)
                    .And(footer.Locator("a[href*='/terms-use'], a[href*='/privacy-notice'], a[href*='/cookieshengming']")), landing, "页脚", token)
            ];
            Random.Shared.Shuffle(groups);

            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                if (!IsCurrentPage(page, landing))
                    return false;

                if (await group())
                    return true;
            }

            return false;
        }

        private async Task<bool> TryOpenFooterGroupAsync(
            IPage page, ICDPSession cdp, ILocator group, Uri landing, CancellationToken token)
        {
            if (!await group.IsVisibleAsync())
                return false;

            var heading = group.Locator("label.block-title");
            if (await heading.IsVisibleAsync() && !await group.Locator("input.block-checkbox").IsCheckedAsync()
                && !await TapControlAsync(page, cdp, heading, landing, token))
            {
                return false;
            }

            return await TryFollowRandomLinkAsync(page, cdp, group.Locator(PageLinks), landing, "页脚", token);
        }

        private async Task<bool> TryFollowRandomLinkAsync(
            IPage page, ICDPSession cdp, ILocator links, Uri landing, string area, CancellationToken token)
        {
            var destinations = await GetDestinationsAsync(links, landing, IsContentPage);
            if (destinations.Length == 0)
                return false;

            var selected = destinations[Random.Shared.Next(destinations.Length)];
            var link = await FindLinkAsync(links, selected);
            return link != null && await FollowAsync(page, cdp, link, landing, selected, area, token);
        }

        private async Task<bool> FollowAsync(
            IPage page, ICDPSession cdp, ILocator link, Uri landing, Uri selected, string area, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await link.ScrollIntoViewIfNeededAsync(new() { Timeout = 4000 });
            await Task.Delay(300, token);
            if (!IsCurrentPage(page, landing))
                return false;

            var href = await link.EvaluateAsync<string>("link => link.href", options: new() { Timeout = 4000 });
            if (GetBlancpainUri(href) is not { } actual || !SamePath(actual, selected))
                return false;

            if (!await TapAsync(page, cdp, link, token))
                return false;

            _owner.LogWriteLine($"宝珀已触控{area}链接：{selected.AbsolutePath}");
            await page.WaitForURLAsync(
                url => GetBlancpainUri(url) is { } current && !SamePath(current, landing),
                new() { WaitUntil = WaitUntilState.Commit, Timeout = 35000 });
            _owner.LogWriteLine($"宝珀已通过{area}完成跳转：{GetBlancpainUri(page.Url)?.AbsolutePath}");
            return true;
        }

        private static bool IsContentPage(Uri uri)
        {
            var parts = uri.AbsolutePath.Trim('/').Split('/');
            if (parts.Length < 2)
                return false;

            return parts[1] switch
            {
                "collections" or "watch-finder" or "brand" or "watchmaking-technicity"
                    or "catalog" or "press-lounge" or "sitemap" or "huanjingshuju"
                    or "terms-use" or "privacy-notice" or "cookieshengming" => true,
                "my-blancpain" => parts.Length == 3 && parts[2] == "servicing-blancpain",
                "service" => parts.Length == 3 && parts[2] == "points-sale",
                _ => false
            };
        }

        private static async Task<Uri[]> GetDestinationsAsync(ILocator links, Uri landing, Func<Uri, bool> filter)
        {
            var hrefs = await links.EvaluateAllAsync<string[]>("links => links.map(link => link.href)");
            return hrefs.Select(GetBlancpainUri)
                .OfType<Uri>()
                .Where(uri => !SamePath(uri, landing) && filter(uri))
                .DistinctBy(uri => uri.AbsolutePath.TrimEnd('/'), StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        private static async Task<ILocator?> FindLinkAsync(ILocator links, Uri selected)
        {
            var index = await links.EvaluateAllAsync<int>(
                "(links, href) => links.findIndex(link => link.href === href)", selected.AbsoluteUri);
            return index < 0 ? null : links.Nth(index);
        }

        private static async Task<bool> TapControlAsync(
            IPage page, ICDPSession cdp, ILocator locator, Uri landing, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await locator.WaitForAsync(new() { Timeout = 6000 });
            return IsCurrentPage(page, landing) && await TapAsync(page, cdp, locator, token);
        }

        private async Task ScrollTowardCardAsync(
            IPage page, ICDPSession cdp, HumanTouchOperator touch, ILocator card, Uri landing, CancellationToken token)
        {
            for (int step = 0; step < MaxVerticalSwipes && IsCurrentPage(page, landing); step++)
            {
                token.ThrowIfCancellationRequested();
                var measurements = await card.EvaluateAsync<double[]>(
                    "card => { const r = card.getBoundingClientRect(); return [innerHeight, r.top, r.bottom]; }");
                var height = measurements[0];
                var top = measurements[1];
                var bottom = measurements[2];
                var visibleHeight = Math.Min(bottom, height) - Math.Max(top, 0);
                if (step > 0 && visibleHeight >= Math.Min(150, (bottom - top) * 0.6))
                    break;

                var delta = (top + bottom) / 2 - height * 0.55;
                var intent = delta < -25 ? SwipeIntent.BackReview : SwipeIntent.Preview;
                var request = touch.RequestForIntent(intent);
                request.DistancePx = (int)Math.Clamp(Math.Abs(delta), height * 0.15, height * 0.52);
                if (await touch.Engine.SwipeAsync(page, cdp, request, token) is { } swipe)
                    _owner.LogWriteLine($"宝珀页面已滑动：{swipe.Direction}");

                await Task.Delay(350, token);
            }

            var carousel = card.Locator(
                "xpath=ancestor::ul[contains(concat(' ', normalize-space(@class), ' '), ' viewsreference-slider-carousel ')][1]");
            if (!IsCurrentPage(page, landing) || !await carousel.IsVisibleAsync())
                return;

            for (int step = 0; step < MaxHorizontalSwipes && IsCurrentPage(page, landing); step++)
            {
                token.ThrowIfCancellationRequested();
                var offset = await card.EvaluateAsync<double>(
                    """
                    card => {
                        const box = card.getBoundingClientRect();
                        const list = card.closest('.viewsreference-slider-carousel').getBoundingClientRect();
                        const center = (box.left + box.right) / 2;
                        const left = Math.max(0, list.left);
                        const right = Math.min(innerWidth, list.right);
                        return center < left + 20 || center > right - 20 ? center - (left + right) / 2 : 0;
                    }
                    """);
                if (offset == 0)
                    return;

                var previousScroll = await carousel.EvaluateAsync<double>("list => list.scrollLeft");
                var swipe = offset > 0
                    ? await touch.SwipeElementLeftAsync(page, cdp, carousel, token)
                    : await touch.SwipeElementRightAsync(page, cdp, carousel, token);
                if (swipe == null)
                    return;

                await Task.Delay(450, token);
                var currentScroll = await carousel.EvaluateAsync<double>("list => list.scrollLeft");
                if (Math.Abs(currentScroll - previousScroll) < 2)
                    return;

                _owner.LogWriteLine($"宝珀商品图集已滑动：{swipe.Direction}");
            }
        }

        private static bool IsCurrentPage(IPage page, Uri landing) =>
            !page.IsClosed && GetBlancpainUri(page.Url) is { } current && SamePath(current, landing);

        private static bool SamePath(Uri first, Uri second) =>
            first.AbsolutePath.TrimEnd('/').Equals(second.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

        private static async Task<bool> TapAsync(IPage page, ICDPSession cdp, ILocator locator, CancellationToken token)
        {
            var tapped = await CDPHelper.TouchClickVisibleLocatorAsync(page, cdp, locator, token,
                insetPercentMin: 50, insetPercentMax: 50,
                minPostDelayMs: 1000, maxPostDelayMs: 2000, useTinyMove: false);
            token.ThrowIfCancellationRequested();
            return tapped;
        }
    }
}

