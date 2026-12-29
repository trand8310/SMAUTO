using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using TaskWorker.Browser;
using TaskWorker.LandingPolicy;
using TaskWorker.Models;
using TaskWorker.PageActions;

namespace TaskWorker
{
    // 保留原有对外方法，以及回归和诊断工具通过反射访问的入口。
    public sealed partial class TaskWorkerService
    {
        public static string BuildJsMemoryInfoArgument(int deviceMemoryGb, int seed)
            => ChromiumArgsBuilder.BuildJsMemoryInfoArgument(deviceMemoryGb, seed);
        public static string FormatQuotedSwitch(string switchName, string value)
            => ChromiumArgsBuilder.FormatQuotedSwitch(switchName, value);
        public static string? ResolveFingerprintAssetsDir(string? baseDirectory = null)
            => ChromiumArgsBuilder.ResolveFingerprintAssetsDir(baseDirectory, treatAsBaseDirectory: !string.IsNullOrWhiteSpace(baseDirectory));
        public Task<bool> IsElementPartiallyVisibleAsync(ILocator locator, double minVisibleHeight = 24)
            => PageOperator.IsElementPartiallyVisibleAsync(locator, minVisibleHeight);
        public static Task<bool> IsElementInViewportAsync(ILocator locator) => PageOperator.IsElementInViewportAsync(locator);
        public static Task<List<ILocator>> GetVisibleElementsAsync(ILocator locator) => PageOperator.GetVisibleElementsAsync(locator);
        public Task BrowseForAsync(WorkerRunContext ctx, int minTimes = 3, int maxTimes = 8, CancellationToken token = default)
            => ctx.Operator.BrowseAsync(minTimes, maxTimes, token);
        public Task BrowseForAsync(WorkerRunContext ctx, TimeSpan duration, CancellationToken token = default)
            => ctx.Operator.BrowseAsync(duration, token);
        public Task BrowseTimesAsync(WorkerRunContext ctx, int minTimes = 2, int maxTimes = 5, CancellationToken token = default)
            => ctx.Operator.BrowseAsync(minTimes, maxTimes, token);
        public Task<ClickResult> ClickAndDetectNavigationAsync(WorkerRunContext ctx, ILocator element, CancellationToken token)
            => ctx.Operator.ClickAsync(element, token);
        public Task<ClickResult> ClickAndDetectNavigationAsync(WorkerRunContext ctx, IElementHandle element, CancellationToken token)
            => ctx.Operator.ClickAsync(element, token);
        public Task<ClickResult> TryRandomViewportClickableClickAsync(WorkerRunContext ctx, CancellationToken token)
            => ctx.Operator.TryRandomLinkClickAsync("a[href]:visible", token);
        public Task<ClickResult> TryRandomLinkClickAsync(WorkerRunContext ctx, string selector, CancellationToken token)
            => ctx.Operator.TryRandomLinkClickAsync(selector, token);
        public void ProcessingPageElementTask(WorkerRunContext ctx, CancellationToken token) => AliOverlayGuard.Start(ctx, token);
        public Task TryHandle1688RecommendWordsAsync(WorkerRunContext ctx, CancellationToken token)
            => _recommendations.TryHandle1688RecommendWordsAsync(ctx, token);
        public Task<ILocator?> ResolveOfferItemsAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(ctx.Page == null ? null : OfferTargetResolver.Resolve(ctx.Page));
        }

        private TaskConfig BuildTaskConfig(string id, JObject args, CancellationTokenSource cts)
            => TaskConfig.Parse(_appSettings, id, args, cts);
        private List<string> BuildChromiumArgs(TaskConfig config, out string proxyServer)
            => ChromiumArgsBuilder.Build(config, out proxyServer);
        private Task<bool> RunMainFlowAsync(WorkerRunContext ctx, CancellationToken token)
            => _worker.RunMainFlowAsync(ctx, token);
        private bool CompleteSuccess(WorkerRunContext ctx) => _worker.CompleteSuccess(ctx);
        private Task<FlowControl> ExecuteTaskSleepPhaseAsync(WorkerRunContext ctx, CancellationToken token)
            => _stay.ExecuteTaskSleepPhaseAsync(ctx, token);
        private Task<FlowControl> HandleLandingPageAsync(WorkerRunContext ctx, CancellationToken token)
            => _search.HandleLandingPageAsync(ctx, token);
        private void HandleRequestFailure(WorkerRunContext ctx, IRequest request) => ctx.Pages.HandleRequestFailure(ctx, request);
        private void HandleDocumentResponse(WorkerRunContext ctx, IResponse response) => ctx.Pages.HandleDocumentResponse(ctx, response);
        private Task AttachLifecycleEventsAsync(WorkerRunContext ctx, CancellationToken token) => ctx.Pages.AttachLifecycleEventsAsync(ctx, token);
        private Task ConfigureContextAsync(WorkerRunContext ctx, CancellationToken token) => ctx.Pages.ConfigureContextAsync(ctx, token);
        private Task ActivatePageAsync(WorkerRunContext ctx, IPage page, CancellationToken token) => ctx.Pages.ActivatePageAsync(ctx, page, token);
        private Task InitPageAsync(WorkerRunContext ctx, IPage page, CancellationToken token) => ctx.Pages.InitPageAsync(ctx, page, token);
    }
}
