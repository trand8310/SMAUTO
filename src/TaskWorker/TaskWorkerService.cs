using QTP;
using HumanTouchP3.Input;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using QTP.Common.Infrastructure;
using QTP.Common.Models;
using QTP.Common;
using TaskWorker.Browser;
using TaskWorker.Diagnostics;
using TaskWorker.LandingPolicy;
using TaskWorker.Models;
using TaskWorker.Workflow;

namespace TaskWorker
{
    public sealed partial class TaskWorkerService : QTPServiceBase
    {
        static TaskWorkerService()
        {
            // 注册实测校准的小米 23117RK66C（Android 16）触控特征：显式 radiusX/Y=0, rotationAngle=0, force=1.0
            TouchDeviceProfiles.RegisterModelProfile(new TouchDeviceProfile
            {
                ProfileId = "calibrated-xiaomi-23117rk66c",
                Brand = "Xiaomi",
                Model = "23117RK66C",
                Source = TouchDeviceProfileSource.Calibrated,
                ContactStyle = TouchContactStyle.AndroidZeroAreaFixedForce,
                MaxTouchPoints = 5,
                SupportsForce = true,
                SupportsTouchArea = false,
                SupportsRotationAngle = false,
                ForceScale = 1.0,
            }, overwrite: true);
        }

        public static uint GetStableHash(string s)
        {
            unchecked
            {
                uint hash = 2166136261;
                foreach (char c in s)
                {
                    hash = (hash ^ c) * 16777619;
                }
                return hash;
            }
        }
        public static QTPPlugin GetInfo()
        {
            return new QTPPlugin()
            {
                ClassName = typeof(TaskWorkerService).FullName!,
                Name = typeof(TaskWorkerService).Assembly.GetName().Name!,
                FileName = typeof(TaskWorkerService).Assembly.GetName().Name + ".dll",
            };
        }
        public override string Title => "神马搜索";

        private readonly WorkerBrowser _browser;
        public string? ActualBrowserVersion => _browser.ActualVersion;
        private readonly AliRecommendations _recommendations;
        private readonly StayPageHandler _stay;
        private readonly SearchPageHandler _search;
        private readonly VisitWorkflow _worker;

        public void SetExecutionPlaywrightProvider(IPlaywrightProvider provider)
            => _browser.ExecutionProvider = provider ?? throw new ArgumentNullException(nameof(provider));

        public TaskWorkerService(
            IPlaywrightProvider playwrightProvider,
            TaskStatsAggregator aggregator, ChromiumSessionManager manager, AdeHelper adeHelper, ChineseNameGenerator nameGenerator, AppSettings appSettings, BrowserRuntimeManager? browserRuntime = null) : base(appSettings)
        {

            _browser = new(playwrightProvider, manager, appSettings, browserRuntime, message => LogWriteLine(message));
            _recommendations = new(appSettings, aggregator);
            _stay = new(new(appSettings, aggregator, adeHelper), new(adeHelper, nameGenerator), new());
            _search = new(this, aggregator);
            _worker = new(this, new(this, aggregator, adeHelper), _search, _stay);
        }

        public override async Task<(bool, bool, int)> ExecuteWorkerAsync(string uniqueId, JObject taskArgs, CancellationToken token)
            => (await ExecuteWorkerWithResultAsync(uniqueId, taskArgs, token)).ToLegacyTuple();

        private static WorkerExecutionResult BuildWorkerResult(
            WorkerRunContext? ctx, bool success = false, bool canceled = false, string? fallbackReason = null)
        {
            string? reason = null;
            if (ctx?.ProxyFailed == true) success = false;
            if (!success)
            {
                reason = canceled ? fallbackReason ?? "任务已取消"
                    : ctx?.ProxyFailed == true ? ctx.ProxyFailedReason ?? "代理异常"
                    : ctx?.PageCrashed == true ? ctx.LastFailureReason ?? "页面崩溃"
                    : ctx?.LastFailureReason;
                if (string.IsNullOrWhiteSpace(reason)) reason = fallbackReason ?? "业务流程未完成";
            }
            return new WorkerExecutionResult(
                canceled ? WorkerExecutionStatus.Canceled
                    : success ? WorkerExecutionStatus.Succeeded : WorkerExecutionStatus.Failed,
                ctx?.PageTriggerClick == true || ctx?.CompletedClickPvs > 0, ctx?.PageAdsCount ?? 0, reason)
            {
                CompletedPvs = ctx?.CompletedPvs ?? 0,
                ActionLogPath = ctx?.ActionLogPath,
                ClickRequested = ctx?.ClickRequested ?? false,
                CompletedClickPvs = ctx?.CompletedClickPvs ?? 0,
                AdPages = ctx?.AdPages ?? 0,
                NoAdPages = ctx?.NoAdPages ?? 0,
                AdClickFailedPages = ctx?.AdClickFailedPages ?? 0,
                ProxyFailure = ctx?.ProxyFailure
            };
        }

        public override Task<WorkerExecutionResult> ExecuteWorkerWithResultAsync(string uniqueId, JObject taskArgs, CancellationToken token)
            => ExecuteAsync(uniqueId, taskArgs, null, token);

        public string MatchStrategy(string url)
            => LandingPageStrategyDispatcher.CreateDefault(_recommendations)
                .Resolve(PageDebugRequest.ValidateUrl(url))?.GetType().Name ?? "未匹配";

        public Task<WorkerExecutionResult> DebugPageAsync(string uniqueId, PageDebugRequest request, CancellationToken token)
        {
            var debug = new PageDebugSession(request);
            return ExecuteAsync(uniqueId, debug.BuildArguments(), debug, token);
        }

        private async Task<WorkerExecutionResult> ExecuteAsync(string uniqueId, JObject taskArgs,
            PageDebugSession? debug, CancellationToken token)
        {
            _browser.ResetResult();
            var result = await ExecuteWorkerCoreAsync(uniqueId, taskArgs, debug, token);
            var finalResult = result with
            {
                BrowserReclaim = _browser.Reclaim,
                BrowserStopKind = _browser.Reclaim?.Reason ?? _browser.Failure,
                Status = _browser.Reclaim?.ExitConfirmed == false ? WorkerExecutionStatus.Failed : result.Status,
                FailureReason = _browser.Reclaim?.ExitConfirmed == false ? result.FailureReason ?? "Browser process exit not confirmed" : result.FailureReason
            };
            // 非成功执行（失败/取消）写入结构化记录，便于测试后按原因分类、针对性完善。
            if (finalResult.Status != WorkerExecutionStatus.Succeeded)
                FailureDiagnosticRecorder.Record(uniqueId, taskArgs, finalResult);
            BrowserLifecycleLog.Write(uniqueId, "worker.result", "TaskWorkerService.ExecuteWorkerWithResultAsync", "执行已结束，记录最终业务结果与关闭原因",
                new
                {
                    status = finalResult.Status.ToString(),
                    finalResult.FailureReason,
                    finalResult.CompletedPvs,
                    finalResult.CompletedClickPvs,
                    finalResult.ClickRequested,
                    reason = finalResult.BrowserStopKind?.ToString(),
                    finalResult.ActionLogPath,
                    exitConfirmed = finalResult.BrowserReclaim?.ExitConfirmed
                });
            return finalResult;
        }
        private async Task<WorkerExecutionResult> ExecuteWorkerCoreAsync(string uniqueId, JObject taskArgs, PageDebugSession? debug, CancellationToken token)
        {
            WorkerRunContext? ctx = null;
            bool flowSucceeded = false;
            var executionClock = System.Diagnostics.Stopwatch.StartNew();
            var stage = "configuration";
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            BrowserLifecycleLog.Write(uniqueId, "worker.begin", "TaskWorkerService.ExecuteWorkerCoreAsync", "开始本次独立执行",
                new
                {
                    taskId = taskArgs.SelectToken("task.id")?.ToString(),
                    kernel = taskArgs.SelectToken("kernelVersion")?.ToString(),
                    headless = taskArgs.SelectToken("isHiddenMode")?.ToString(),
                    proxy = taskArgs.SelectToken("isProxyMode")?.ToString()
                });

            try
            {
                var config = TaskConfig.Parse(_appSettings, uniqueId, taskArgs, linkedCts);

                ctx = new WorkerRunContext(config, message => LogWriteLine(message))
                {
                    DebugSession = debug,
                    LandingDispatcher = LandingPageStrategyDispatcher.CreateDefault(_recommendations)
                };
                LogWriteLine($"{this.Title}:ExecuteWorker:Start");

                stage = "browser launch and CDP connection";
                ctx.RecordStage(stage);
                IBrowser? browser;
                try { browser = await _browser.StartAsync(ctx, linkedCts.Token); }
                finally
                {
                    // 每次尝试仍统计一次。连接失败时版本未知，调试不产生正式统计。
                    if (debug == null) QTPExecuteStart(config.TaskId);
                }
                if (browser == null)
                {
                    if (ctx.ProxyFailed)
                    {
                        LogWriteLine($"{this.Title}:ExecuteWorker:浏览器/CDP建立失败，疑似代理异常: {ctx.ProxyFailedReason}");
                    }
                    else
                    {
                        LogWriteLine($"{this.Title}:ExecuteWorker:浏览器启动或CDP连接失败");
                    }

                    return BuildWorkerResult(ctx, fallbackReason: "浏览器启动或 CDP 连接失败");
                }

                ctx.Browser = browser;

                if (!ctx.Browser.IsConnected)
                {
                    ctx.LastFailureReason = "Browser.IsConnected == false";
                    LogWriteLine($"{this.Title}:ExecuteWorker:Browser未连接: {ctx.ProxyFailedReason}");
                    return BuildWorkerResult(ctx);
                }

                if (ctx.Browser.Contexts == null || ctx.Browser.Contexts.Count == 0)
                {
                    ctx.LastFailureReason = "Browser.Contexts.Count == 0";
                    LogWriteLine($"{this.Title}:ExecuteWorker:Browser无可用Context: {ctx.ProxyFailedReason}");
                    return BuildWorkerResult(ctx);
                }

                ctx.Context = ctx.Browser.Contexts[0];
                ctx.CdpManager = new CDPSessionManager(ctx.Context);

                stage = "page and device initialization";
                ctx.RecordStage(stage);
                await ctx.Pages.AttachLifecycleEventsAsync(ctx, linkedCts.Token);
                await ctx.Pages.ConfigureContextAsync(ctx, linkedCts.Token);

                if (ctx.ProxyFailed)
                {
                    LogWriteLine($"{this.Title}:ExecuteWorker:初始化阶段已判定代理异常: {ctx.ProxyFailedReason}");
                    return BuildWorkerResult(ctx);
                }

                if (ctx.PageCrashed)
                {
                    LogWriteLine($"{this.Title}:ExecuteWorker:初始化阶段页面崩溃: {ctx.LastFailureReason}");
                    return BuildWorkerResult(ctx);
                }

                stage = "page visit";
                ctx.RecordStage(stage);
                if (debug != null) await debug.PrepareAsync(ctx, linkedCts.Token);
                var ok = await _worker.RunMainFlowAsync(ctx, linkedCts.Token);
                if (debug != null) ok = await debug.FinishAsync(ctx, ok, linkedCts.Token);
                if (!ok)
                {
                    if (ctx.ProxyFailed)
                    {
                        LogWriteLine($"{this.Title}:ExecuteWorker:任务失败，代理异常: {ctx.ProxyFailedReason}");
                    }
                    else if (ctx.PageCrashed)
                    {
                        LogWriteLine($"{this.Title}:ExecuteWorker:任务失败，页面崩溃: {ctx.LastFailureReason}");
                    }
                    else if (!string.IsNullOrWhiteSpace(ctx.LastFailureReason))
                    {
                        LogWriteLine($"{this.Title}:ExecuteWorker:任务失败: {ctx.LastFailureReason}");
                    }
                }
                flowSucceeded = ok;
                return BuildWorkerResult(ctx, success: ok);
            }
            catch (OperationCanceledException ex)
            {
                RecordExecutionException(uniqueId, ctx, stage, ex, token.IsCancellationRequested);
                if (token.IsCancellationRequested)
                    return BuildWorkerResult(ctx, canceled: true);
                if (ctx != null && ex is BrowserStartupCanceledException)
                    ctx.LastFailureReason = ex.Message;

                if (ctx?.ProxyFailed == true)
                {
                    LogWriteLine($"{this.Title}:ExecuteWorker:Canceled(代理异常): {ctx.ProxyFailedReason}");
                    return BuildWorkerResult(ctx);
                }

                if (ctx?.PageCrashed == true)
                {
                    LogWriteLine($"{this.Title}:ExecuteWorker:Canceled(页面崩溃): {ctx.LastFailureReason}");
                    return BuildWorkerResult(ctx);
                }

                if (ctx != null && !string.IsNullOrWhiteSpace(ctx.LastFailureReason))
                {
                    LogWriteLine($"{this.Title}:ExecuteWorker:Canceled: {ctx.LastFailureReason}");
                    return BuildWorkerResult(ctx);
                }

                LogWriteLine($"{this.Title}:ExecuteWorker:Canceled");
                return BuildWorkerResult(ctx, fallbackReason: "执行被内部取消");
            }
            catch (PlaywrightException ex)
            {
                RecordExecutionException(uniqueId, ctx, stage, ex, token.IsCancellationRequested);
                if (!token.IsCancellationRequested && ctx?.BrowserSession is { } failedSession)
                    await failedSession.CheckDriverAfterFailureAsync().ConfigureAwait(false);
                if (ctx != null && BrowserFailureClassifier.Classify(ex) == BrowserStopKind.OperationTimedOut)
                    ctx.BrowserFailureKind = BrowserStopKind.OperationTimedOut;
                if (ctx != null)
                    ctx.LastFailureReason = ex.Message;

                if (ctx?.ProxyFailed == true)
                {
                    LogWriteLine($"{this.Title}:ExecuteWorker:PlaywrightException(代理异常): {ctx.ProxyFailedReason}");
                    return BuildWorkerResult(ctx);
                }

                if (ctx?.PageCrashed == true)
                {
                    LogWriteLine($"{this.Title}:ExecuteWorker:PlaywrightException(页面崩溃): {ctx.LastFailureReason}");
                    return BuildWorkerResult(ctx);
                }

                LogWriteLine($"{this.Title}:ExecuteWorker:PlaywrightException: {ex}");
                return BuildWorkerResult(ctx, fallbackReason: ex.Message);
            }
            catch (Exception ex)
            {
                RecordExecutionException(uniqueId, ctx, stage, ex, token.IsCancellationRequested);
                if (stage == "configuration" || (stage == "browser launch and CDP connection" && ex is InvalidCastException or FormatException or ArgumentException))
                    DeviceValidation.LogDevice(ctx?.Config.TaskId ?? 0, 0, $"设备或启动参数异常: {ex.GetType().Name}", taskArgs["dev"], uniqueId);
                if (ctx != null && ex is BrowserFailureException failure) ctx.BrowserFailureKind = failure.Kind;
                if (ctx != null && BrowserFailureClassifier.Classify(ex) == BrowserStopKind.OperationTimedOut)
                    ctx.BrowserFailureKind = BrowserStopKind.OperationTimedOut;
                if (ctx != null)
                    ctx.LastFailureReason = ex.Message;

                if (ctx?.ProxyFailed == true)
                {
                    LogWriteLine($"{this.Title}:ExecuteWorker:异常(代理异常): {ctx.ProxyFailedReason}");
                    return BuildWorkerResult(ctx);
                }

                if (ctx?.PageCrashed == true)
                {
                    LogWriteLine($"{this.Title}:ExecuteWorker:异常(页面崩溃): {ctx.LastFailureReason}");
                    return BuildWorkerResult(ctx);
                }

                LogWriteLine(ex.ToString());
                return BuildWorkerResult(ctx, fallbackReason: ex.Message);
            }
            finally
            {
                // Record the end reason before cancelling the internal cleanup token.
                var endKind = token.IsCancellationRequested ? BrowserStopKind.Canceled
                    : !flowSucceeded ? ctx?.BrowserFailureKind ??
                        (stage == "page visit" ? BrowserStopKind.ExecutionFailed : BrowserStopKind.StartupFailed)
                        : BrowserStopKind.Completed;
                LogWriteLine($"Browser execution ending: executionId={uniqueId}, stage={stage}, elapsed={executionClock.ElapsedMilliseconds}ms, " +
                    $"reason={ctx?.BrowserSession?.StopKind ?? endKind}, detail={ctx?.LastFailureReason ?? _browser.Failure?.ToString()}");
                BrowserLifecycleLog.Write(uniqueId, "worker.ending", "TaskWorkerService.ExecuteWorkerCoreAsync.finally", BrowserLifecycleLog.Explain(ctx?.BrowserSession?.StopKind ?? endKind),
                    new
                    {
                        stage = ctx?.LifecycleStage ?? stage,
                        elapsedMs = executionClock.ElapsedMilliseconds,
                        reason = (ctx?.BrowserSession?.StopKind ?? endKind).ToString(),
                        detail = ctx?.BrowserSession?.StopReason ?? ctx?.LastFailureReason ?? _browser.Failure?.ToString(),
                        flowSucceeded,
                        callerCanceled = token.IsCancellationRequested,
                        executionCanceled = linkedCts.IsCancellationRequested,
                        leaseCanceled = ctx?.BrowserSession?.Token.IsCancellationRequested,
                        pv = ctx?.PvIndex,
                        url = ctx?.Page?.Url,
                        ctx?.CompletedPvs,
                        ctx?.CompletedClickPvs,
                        process = BrowserLifecycleLog.Snapshot(ctx?.BrowserSession?.ProcessSession)
                    });
                ctx?.BrowserSession?.RequestStop(endKind, ctx.LastFailureReason ?? (flowSucceeded ? "Page flow completed" : "Page flow did not complete"), "TaskWorkerService.finally");
                try
                {
                    if (!linkedCts.IsCancellationRequested)
                        linkedCts.Cancel();
                }
                catch
                {
                }

                await _browser.ReleaseAsync(ctx);
            }
        }
        private static void RecordExecutionException(string id, WorkerRunContext? ctx, string stage, Exception error, bool callerCanceled)
            => BrowserLifecycleLog.Write(id, "worker.exception", "TaskWorkerService.ExecuteWorkerCoreAsync", "执行异常；保留原始异常和取消来源",
                new
                {
                    stage = ctx?.LifecycleStage ?? stage,
                    callerCanceled,
                    leaseReason = ctx?.BrowserSession?.StopKind?.ToString(),
                    ctx?.LastFailureReason,
                    error = error.ToString(),
                    pv = ctx?.PvIndex,
                    url = ctx?.Page?.Url
                });
    }
}
