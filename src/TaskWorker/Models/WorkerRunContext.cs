using Microsoft.Playwright;
using HumanTouchP3.Input;
using TaskWorker;
using TaskWorker.LandingPolicy;

namespace TaskWorker.Models
{
    public sealed class WorkerRunContext
    {
        public WorkerRunContext(TaskConfig config, Action<string>? log = null)
        {
            Config = config;
            log ??= human.Options.Log ?? (_ => { });
            Pages = new(log);
            Operator = new(this, log);
            StartTime = DateTime.Now;
        }
        public TaskConfig Config { get; }
        internal TaskWorker.Diagnostics.PageDebugSession? DebugSession { get; init; }
        internal TaskWorker.Browser.PageLifecycle Pages { get; }
        public TaskWorker.PageActions.PageOperator Operator { get; }
        private readonly long _lifecycleStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        public string LifecycleStage { get; private set; } = "configuration";
        public void RecordStage(string stage)
        {
            LifecycleStage = stage;
            QTP.Common.BrowserLifecycleLog.Write(Config.UniqueId, "worker.stage", "TaskWorkerService", stage,
                new { taskId = Config.TaskId, pv = PvIndex, url = Page?.Url, elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(_lifecycleStarted).TotalMilliseconds });
        }
        public TaskWorker.DeviceEmulation.DeviceTargetController? DeviceTargets { get; set; }
        public TaskWorker.PageActions.PageActionExecutor? Actions;
        public readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte> PageLifecycleTasks = new();
        public readonly System.Collections.Concurrent.ConcurrentQueue<TaskWorker.PageActions.PageActionRecord> ActionRecords = new();
        public int CompletedPvs { get; set; }
        public int CompletedClickPvs { get; private set; }
        public int AdPages { get; set; }
        public int NoAdPages { get; set; }
        public int AdClickFailedPages { get; set; }
        public bool ClickRequested { get; set; }
        public bool CurrentVisitReady { get => Visit.CurrentVisitReady; set => Visit.CurrentVisitReady = value; }
        public VisitContext Visit { get; private set; } = new();
        public void CompleteCurrentVisit()
        {
            var visit = Visit;
            if (!visit.CurrentVisitReady || ProxyFailed ||
                (Page != null && PageHttpStatuses.TryGetValue(Page, out var status) && status >= 400)) return;
            if (!visit.TryComplete()) return;
            CompletedPvs++;
            if (visit.PageTriggerClick) CompletedClickPvs++;
        }
        public string ActionLogPath { get; } = Path.Combine(AppContext.BaseDirectory, "logs", "page-actions", $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.jsonl");
        private readonly object _recordSync = new();
        public void RecordAction(TaskWorker.PageActions.PageActionRecord record)
        {
            QTP.Common.BrowserLifecycleLog.Write(Config.UniqueId, "page.action_end", "PageActionExecutor", "页面动作执行结果",
                new { stage = LifecycleStage, pv = PvIndex, record.Intent, record.BeforeUrl, record.AfterUrl, record.Dispatched,
                    record.Succeeded, record.DurationMs, record.Reason, outcome = record.Outcome.ToString(), record.DestinationReadyMs,
                    record.ObservationDelayMs, record.ObservationElapsedMs });
            lock (_recordSync)
            {
                ActionRecords.Enqueue(record);
                while (ActionRecords.Count > 500) ActionRecords.TryDequeue(out _);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(ActionLogPath)!);
                    File.AppendAllText(ActionLogPath, System.Text.Json.JsonSerializer.Serialize(record) + Environment.NewLine);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        public DateTime StartTime { get; }

        public IPlaywright? Playwright { get; set; }
        public QTP.Common.BrowserRuntimeLease? BrowserSession { get; set; }
        public QTP.Common.BrowserStopKind? BrowserFailureKind { get; set; }
        public IBrowser? Browser { get; set; }
        public IBrowserContext? Context { get; set; }
        public sealed record PageBinding(IPage Page, ICDPSession Session);
        private PageBinding? _activePage;
        public PageBinding? ActivePage => Volatile.Read(ref _activePage);
        public IPage? Page => ActivePage?.Page;
        public ICDPSession? CdpSession => ActivePage?.Session;
        public void SetActivePage(IPage page, ICDPSession session)
        {
            WorkerTouch.Bind(page, session, Config.LinkedCts.Token, human);
            Volatile.Write(ref _activePage, new PageBinding(page, session));
        }
        public readonly System.Collections.Concurrent.ConcurrentDictionary<IPage, Lazy<Task>> PageInitializations = new();
        public Task? PageElementGuardTask;
        public CDPSessionManager? CdpManager { get; set; }

        public LandingPageStrategyDispatcher? LandingDispatcher { get; set; }

        public int DebugPort { get; set; }

        public int TriggerDownloadSign;
        private int _businessDownloadsEnabled;
        public bool BusinessDownloadsEnabled => Volatile.Read(ref _businessDownloadsEnabled) != 0;
        public void EnableBusinessDownloads() => Volatile.Write(ref _businessDownloadsEnabled, 1);
        public void DisableBusinessDownloads() => Volatile.Write(ref _businessDownloadsEnabled, 0);
        public int PageAdsCount { get => Visit.PageAdsCount; set => Visit.PageAdsCount = value; }
        public bool EntryAdObserved { get => Visit.EntryAdObserved; set => Visit.EntryAdObserved = value; }
        public bool PageTriggerClick { get => Visit.PageTriggerClick; set => Visit.PageTriggerClick = value; }
        // Persists across PV resets for the lifetime of this UV execution.
        public bool AdHit { get; set; }
        public bool JumpClick { get => Visit.JumpClick; set => Visit.JumpClick = value; }

        public int PagesCount { get => Visit.PagesCount; set => Visit.PagesCount = value; }
        public string CurrentPageUrl { get => Visit.CurrentPageUrl; set => Visit.CurrentPageUrl = value; }
        public int PvIndex { get; set; }

        private bool _proxyFailed;
        public bool ProxyFailed { get => Volatile.Read(ref _proxyFailed); set => Volatile.Write(ref _proxyFailed, value); }
        public string? ProxyFailedReason { get; set; }
        public QTP.Common.ProxyFailureKind? ProxyFailure { get; private set; }
        private readonly object _proxyFailureSync = new();
        public bool TryMarkProxyFailure(QTP.Common.ProxyFailureKind kind, string reason)
        {
            lock (_proxyFailureSync)
            {
                if (ProxyFailed) return false;
                ProxyFailure = kind;
                ProxyFailedReason = reason;
                LastFailureReason = reason;
                BrowserFailureKind = QTP.Common.BrowserStopKind.ProxyFailed;
                ProxyFailed = true;
                return true;
            }
        }
        public readonly System.Collections.Concurrent.ConcurrentDictionary<IPage, int> PageHttpStatuses = new();
        public bool PageCrashed { get; set; }
        public string? LastFailureReason { get; set; }

        public int PageElementGuardStarted;

        public HumanTouchOperator human { get; set; } = new();

        public void ResetPerPvState()
        {
            DisableBusinessDownloads();
            Visit = new();
            Interlocked.Exchange(ref TriggerDownloadSign, 0);
        }
    }
}
