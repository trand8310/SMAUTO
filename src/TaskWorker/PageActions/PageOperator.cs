using HumanTouchP3.Input;
using Microsoft.Playwright;
using QTP.Common;
using TaskWorker.Models;

namespace TaskWorker.PageActions
{
    public sealed class PageOperator
    {
        private readonly WorkerRunContext _ctx;
        private readonly Action<string> _log;
        internal PageOperator(WorkerRunContext ctx, Action<string> log)
        {
            _ctx = ctx;
            _log = log;
        }

        // 始终从同一个绑定取得页面和会话，禁止跨弹窗缓存旧页面。
        private WorkerRunContext.PageBinding Binding =>
            _ctx.ActivePage is { Page.IsClosed: false } b ? b : throw new PlaywrightException("Active page closed");
        private CancellationToken Lifetime => _ctx.Config.LinkedCts.Token;
        public IPage Page => Binding.Page;
        public ILocator Locator(string selector) => Page.Locator(selector);
        public void Log(string message) => _log(message);
        internal PageActionExecutor Actions => _ctx.Actions ??
            Interlocked.CompareExchange(ref _ctx.Actions, new(_ctx, Log), null) ?? _ctx.Actions!;
        public Task<bool> OptionalAsync(string name, Func<Task> work, CancellationToken token)
            => OptionalPageOperation.RunAsync(_ctx, name, work, token, Log);

        public Task DelayAsync(int minMs, int maxMs) => Task.Delay(CommonHelper.RandomRange(minMs, maxMs), Lifetime);
        public Task<bool> IsVisibleAsync(ILocator target) => target.IsVisibleAsync().WaitAsync(Lifetime);
        public Task WaitForAsync(ILocator target, int timeoutMs = 5000)
            => target.WaitForAsync(new() { Timeout = timeoutMs }).WaitAsync(Lifetime);

        public Task BrowseAsync(int minTimes = 3, int maxTimes = 8) => BrowseAsync(minTimes, maxTimes, Lifetime);
        public Task BrowseAsync(int minTimes, int maxTimes, CancellationToken token)
            => OptionalAsync("Browse", () =>
            {
                var b = Binding;
                return _ctx.human.BrowseTimesAsync(b.Page, b.Session, minTimes, maxTimes, cancellationToken: token);
            }, token);

        public Task BrowseAsync(TimeSpan duration, CancellationToken token)
            => OptionalAsync("Browse", () =>
            {
                var b = Binding;
                return _ctx.human.BrowseForAsync(b.Page, b.Session, duration, cancellationToken: token);
            }, token);

        public Task<HumanSwipeTrace?> SwipeAsync(SwipeIntent intent = SwipeIntent.Reading) => SwipeAsync(intent, Lifetime);
        public Task<HumanSwipeTrace?> SwipeAsync(SwipeIntent intent, CancellationToken token)
        {
            var b = Binding;
            return _ctx.human.SwipeByIntentAsync(b.Page, b.Session, intent, token);
        }

        public Task<TargetMovementResult> MoveToAsync(ILocator target, int maxSwipes = 10)
            => MoveToAsync(target, maxSwipes, Lifetime);
        public Task<TargetMovementResult> MoveToAsync(ILocator target, int maxSwipes, CancellationToken token)
        {
            var b = Binding;
            return _ctx.human.MoveToTargetAsync(b.Page, b.Session, target, maxSwipes, token);
        }

        public Task InputAsync(ILocator target, string text) => InputAsync(target, text, Lifetime);
        public Task InputAsync(ILocator target, string text, CancellationToken token)
            => WorkerTouch.ReplaceTextAsync(Page, target, text, token);

        internal ClickResult? LastClick { get; private set; }
        public Task<ClickResult> ClickAsync(ILocator target) => ClickAsync(target, Lifetime);
        public async Task<ClickResult> ClickAsync(ILocator target, CancellationToken token, Action<IPage>? navigationObserved = null, int timeoutMs = 10000)
            => LastClick = await Actions.ExecuteAsync("Navigate", (b, ct) => _ctx.human.Engine.TapAsync(b.Page, b.Session, target,
                cancellationToken: ct), ActivateAsync, token, timeoutMs: timeoutMs, navigationObserved: navigationObserved);

        public async Task<ClickResult> ClickAsync(IElementHandle target, CancellationToken token)
            => LastClick = await Actions.ExecuteAsync("Navigate", (b, ct) => _ctx.human.Engine.TapAsync(b.Page, b.Session, target,
                cancellationToken: ct), ActivateAsync, token);

        internal Task ActivateAsync(IPage page, CancellationToken token)
            => _ctx.Pages.ActivatePageAsync(_ctx, page, token);
        public static async Task<bool> IsElementPartiallyVisibleAsync(
            ILocator locator,
            double minVisibleHeight = 24)
        {
            try
            {
                if (locator == null)
                    return false;

                if (await locator.CountAsync() <= 0)
                    return false;

                if (!await locator.First.IsVisibleAsync())
                    return false;

                return await locator.First.EvaluateAsync<bool>(
                    @"(element, minVisibleHeight) => {
                        const rect = element.getBoundingClientRect();
                        const vh = window.innerHeight || document.documentElement.clientHeight || 0;
                        const vw = window.innerWidth || document.documentElement.clientWidth || 0;

                        if (!rect || rect.width <= 0 || rect.height <= 0)
                            return false;

                        const visibleTop = Math.max(rect.top, 0);
                        const visibleBottom = Math.min(rect.bottom, vh);
                        const visibleLeft = Math.max(rect.left, 0);
                        const visibleRight = Math.min(rect.right, vw);

                        const visibleHeight = visibleBottom - visibleTop;
                        const visibleWidth = visibleRight - visibleLeft;

                        return visibleHeight >= minVisibleHeight && visibleWidth > 20;
                    }",
                    minVisibleHeight);
            }
            catch
            {
                return false;
            }
        }

        public static async Task<bool> IsElementInViewportAsync(ILocator locator)
        {
            if (!await locator.IsVisibleAsync())
            {
                return false;
            }
            return await locator.EvaluateAsync<bool>(@"(element) => {
            const rect = element.getBoundingClientRect();
            return (
              rect.top >= 0 &&
              rect.left >= 0 &&
              rect.bottom <= (window.innerHeight || document.documentElement.clientHeight) &&
              rect.right <= (window.innerWidth || document.documentElement.clientWidth));
             }");
        }

        public static async Task<List<ILocator>> GetVisibleElementsAsync(ILocator locator)
        {
            var result = new List<ILocator>();

            int count = await locator.CountAsync();
            if (count == 0)
                return result;
            for (int i = 0; i < count; i++)
            {
                var el = locator.Nth(i);
                if (await IsElementInViewportAsync(el))
                {
                    result.Add(el);
                }
            }
            return result;
        }

        public async Task<ClickResult> TryRandomLinkClickAsync(string selector, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            var locators = Locator(selector);
            int count = await locators.CountAsync();

            // 避免大页面数百个链接逐一 RPC 探测：随机抽样最多 24 个候选并凑齐 6 个可见项即停
            var indices = Enumerable.Range(0, count).OrderBy(_ => Random.Shared.Next()).Take(24);
            var clickable = new List<ILocator>(6);
            foreach (var i in indices)
            {
                token.ThrowIfCancellationRequested();

                var link = locators.Nth(i);
                if (await link.IsVisibleAsync() && await link.IsEnabledAsync())
                {
                    clickable.Add(link);
                    if (clickable.Count >= 6) break;
                }
            }

            foreach (var link in clickable.Take(3))
            {
                token.ThrowIfCancellationRequested();

                var movement = await MoveToAsync(link, 10, token);

                if (!movement.Ready)
                {
                    Log($"目标未到位，跳过点击: {movement.Status}, {movement.Reason}");
                    continue;
                }

                if (!await PageOperator.IsElementPartiallyVisibleAsync(link))
                {
                    await WorkerTouch.ScrollFallbackAsync(_ctx.Page!, link, token);
                }

                await Task.Delay(CommonHelper.RandomRange(800, 1400), token);
                var result = await ClickAsync(link.First, token);
                if (result.Attempted || result.Succeeded)
                    return result;
            }
            return ClickResult.Fail("No actionable link target");
        }
    }
}
