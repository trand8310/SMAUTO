using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using QTP;
using QTP.Common;
using QTP.Common.Models;
using QTP.Common.Plugins;
using TaskWorker;

namespace MainClient.Services;

/// <summary>每次执行创建独立 TaskWorker 对象，集中管理事件转发和最终资源清理。</summary>
public sealed class TaskWorkerExecutor
{
    private readonly Func<TaskWorkerService> _createTask;
    private readonly TaskStatsAggregator _aggregator;
    private readonly ChromiumSessionManager _processManager;
    private readonly BrowserRuntimeManager? _browserRuntime;
    private readonly ILogger<TaskWorkerExecutor> _logger;

    public TaskWorkerExecutor(Func<TaskWorkerService> createTask, TaskStatsAggregator aggregator,
        ChromiumSessionManager processManager, ILogger<TaskWorkerExecutor> logger, BrowserRuntimeManager? browserRuntime = null)
    {
        _createTask = createTask;
        _aggregator = aggregator;
        _processManager = processManager;
        _browserRuntime = browserRuntime;
        _logger = logger;
    }

    public string MatchStrategy(string url) => _createTask().MatchStrategy(url);

    // 调试不连接正式任务的统计和关键词事件。
    public async Task<WorkerExecutionResult> DebugAsync(TaskWorker.Diagnostics.PageDebugRequest request,
        Action<string> log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var executionId = "page-debug-" + Guid.NewGuid().ToString("N");
        await using var provider = new PlaywrightProvider();
        var worker = _createTask();
        worker.SetExecutionPlaywrightProvider(provider);
        EventHandler<PluginLogEventArgs> listener = (_, e) => log(e.Message);
        worker.OnLogEventHandler += listener;
        try
        {
            log($"调试编号 {executionId}");
            return await worker.DebugPageAsync(executionId, request, token);
        }
        finally
        {
            worker.OnLogEventHandler -= listener;
            if (_browserRuntime != null) await _browserRuntime.CloseSessionAsync(executionId);
            else await _processManager.CloseAsync(executionId);
        }
    }

    public async Task<WorkerExecutionResult> ExecuteAsync(
        string executionId, JObject args, CancellationToken token,
        Action<PluginLogEventArgs>? onLog = null, IPlaywrightProvider? playwrightProvider = null)
    {
        if (token.IsCancellationRequested)
            return new WorkerExecutionResult(WorkerExecutionStatus.Canceled, FailureReason: "任务已取消");

        IQTPService? service = null;
        EventHandler<PluginLogEventArgs> logHandler = (_, e) => onLog?.Invoke(e);
        EventHandler<TaskStateChangedEventArgs> stateHandler = (sender, e) =>
            _aggregator.Enqueue(new TaskEvent(e.Id, e.Type, e.Count, e.Data,
                (sender as TaskWorkerService)?.ActualBrowserVersion));
        EventHandler<TaskAdWordEventArgs> adWordHandler = (_, e) =>
            _aggregator.EnqueueAdWord(e.Type, e.Word);

        WorkerExecutionResult result = new(WorkerExecutionStatus.Failed, FailureReason: "Execution did not start");
        try
        {
            token.ThrowIfCancellationRequested();
            var task = _createTask();
            if (playwrightProvider != null) task.SetExecutionPlaywrightProvider(playwrightProvider);
            service = task;
            service.OnLogEventHandler += logHandler;
            service.OnStateChangedEventHandler += stateHandler;
            service.OnTaskAdWordEventHandler += adWordHandler;
            result = await service.ExecuteWorkerWithResultAsync(executionId, args, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result = new WorkerExecutionResult(WorkerExecutionStatus.Canceled, FailureReason: "任务已取消");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "TaskWorker execution failed. executionId={ExecutionId}", executionId);
            result = new WorkerExecutionResult(WorkerExecutionStatus.Failed, FailureReason: ex.Message)
                { BrowserStopKind = BrowserFailureClassifier.Classify(ex) };
        }
        finally
        {
            if (service != null)
            {
                service.OnLogEventHandler -= logHandler;
                service.OnStateChangedEventHandler -= stateHandler;
                service.OnTaskAdWordEventHandler -= adWordHandler;
            }

            // TaskWorker 先清理页面、CDP 和连接；这里兜底关闭该次执行的受管进程。
            try
            {
                if (_browserRuntime != null) await _browserRuntime.CloseSessionAsync(executionId);
                else await _processManager.CloseAsync(executionId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Close TaskWorker session failed. executionId={ExecutionId}", executionId);
                result = result with { Status = WorkerExecutionStatus.Failed, FailureReason = $"Browser cleanup failed: {ex.Message}", BrowserStopKind = BrowserStopKind.CleanupFailed };
            }

            try
            {
                if (service is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync();
                else if (service is IDisposable disposable)
                    disposable.Dispose();
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Dispose TaskWorker failed. executionId={ExecutionId}", executionId); }
        }

        _logger.Log(result.Status == WorkerExecutionStatus.Failed ? LogLevel.Warning : LogLevel.Information,
            "TaskWorker execution finished. taskId={TaskId}, executionId={ExecutionId}, status={Status}, clicked={Clicked}, ads={Ads}, reason={Reason}, browserReason={BrowserReason}, exitConfirmed={ExitConfirmed}",
            args.SelectToken("task.id")?.ToString(), executionId, result.Status,
            result.PageTriggerClick, result.PageAdsCount, result.FailureReason, result.BrowserStopKind, result.BrowserReclaim?.ExitConfirmed);
        return result;
    }
}
