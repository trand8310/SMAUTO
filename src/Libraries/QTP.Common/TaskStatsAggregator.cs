using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using QTP.Common;
using QTP.Common.Infrastructure;
using Newtonsoft.Json;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace QTP
{

    #region Models

    public enum ProxyIpState
    {
        Fetched,
        Consumed
    }

    public record TaskEvent(int TaskId, StateType Type, int Count, string? Data = null, string? BrowserVersion = null);

    public record ProxyIpStatEvent(
        int TaskId,
        ProxyIpState State,
        string? Ip = null,
        int Count = 1
    );

    public record AdWord(
        [property: JsonProperty("category")] string Category,
        [property: JsonProperty("word")] string Word
    );

    public enum AdWordStatState
    {
        Extracted,
        Hit
    }

    public record AdWordStatEvent(
        string Word,
        AdWordStatState State,
        int Count = 1
    );

    public sealed class AdWordUsageStat
    {
        [property: JsonProperty("word")]
        public string Word { get; set; } = "";

        [property: JsonProperty("extract")]
        public long Extract { get; set; }

        [property: JsonProperty("hit")]
        public long Hit { get; set; }
    }

    public sealed class AdWordUsageAccumulator
    {
        public long Extract;
        public long Hit;
    }


    public sealed class AdKeywordDomain
    {
        [property: JsonProperty("keyword")]
        public string Keyword { get; set; } = "";

        [property: JsonProperty("domains")]
        public List<string> Domains { get; set; } = new();

        [property: JsonProperty("brands")]
        public List<string> Brands { get; set; } = new();
    }
    public sealed class AdKeywordDomainAccumulator
    {
        public HashSet<string> Domains = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Brands = new(StringComparer.OrdinalIgnoreCase);
    }




    public sealed class TaskStats
    {
        public long Request;
        public long Start;
        public long DSP;
        public long Clickthrough;
        public long Success;
        public long Failure;
        public long Complete;
        public long HomepageTrigger;

        // 每个任务和主机各自维护待上报增量。总数与版本明细来自同一份快照。
        private readonly Dictionary<string, Dictionary<string, long>> _pending = new();

        public double ClickRatio => DSP == 0 ? 0 : (double)Clickthrough / DSP;
        public double HomepageTriggerRatio => DSP == 0 ? 0 : (double)HomepageTrigger / DSP;

        public void Add(StateType type, int count, string? browserVersion = null)
        {
            switch (type)
            {
                case StateType.Request:
                    Interlocked.Add(ref Request, count);
                    break;

                case StateType.Start:
                    Interlocked.Add(ref Start, count);
                    break;

                case StateType.DSP:
                    Interlocked.Add(ref DSP, count);
                    break;

                case StateType.Clickthrough:
                    Interlocked.Add(ref Clickthrough, count);
                    break;

                case StateType.Success:
                    Interlocked.Add(ref Success, count);
                    break;

                case StateType.Failure:
                    Interlocked.Add(ref Failure, count);
                    break;

                case StateType.Complete:
                    Interlocked.Add(ref Complete, count);
                    break;

                case StateType.HomepageTrigger:
                    Interlocked.Add(ref HomepageTrigger, count);
                    break;
            }

            if (type is not (StateType.Start or StateType.DSP or StateType.Clickthrough) || count == 0) return;
            var version = string.IsNullOrWhiteSpace(browserVersion) ? "unknown" : browserVersion;
            var key = type.FullName();
            lock (_pending)
            {
                if (!_pending.TryGetValue(version, out var group))
                    _pending[version] = group = new(3);
                group[key] = group.GetValueOrDefault(key) + count;
            }
        }

        public TaskMetricDelta SnapshotDelta()
        {
            lock (_pending)
            {
                if (_pending.Count == 0) return default;
                var groups = new Dictionary<string, Dictionary<string, long>>(_pending.Count);
                long start = 0, dsp = 0, click = 0;
                foreach (var (version, group) in _pending)
                {
                    groups[version] = new(group);
                    start += group.GetValueOrDefault("start");
                    dsp += group.GetValueOrDefault("dsp");
                    click += group.GetValueOrDefault("click");
                }
                return new TaskMetricDelta(start, dsp, click) { BrowserVersions = groups };
            }
        }

        public void CommitDelta(TaskMetricDelta delta)
        {
            if (delta.BrowserVersions == null) return;
            lock (_pending)
            {
                // 网络请求期间可能有同版本的新事件，只扣除本次已发送的部分。
                foreach (var (version, sent) in delta.BrowserVersions)
                {
                    var group = _pending[version];
                    foreach (var (key, value) in sent)
                    {
                        group[key] -= value;
                        if (group[key] == 0) group.Remove(key);
                    }
                    if (group.Count == 0) _pending.Remove(version);
                }
            }
        }

        public Dictionary<string, long> ToMetricDictionary(TaskMetricDelta delta)
        {
            var dict = new Dictionary<string, long>(3);
            if (delta.Start > 0) dict["start"] = delta.Start;
            if (delta.Dsp > 0) dict["dsp"] = delta.Dsp;
            if (delta.Click > 0) dict["click"] = delta.Click;
            return dict;
        }
    }

    public readonly record struct TaskMetricDelta(long Start, long Dsp, long Click)
    {
        public IReadOnlyDictionary<string, Dictionary<string, long>>? BrowserVersions { get; init; }
        public bool IsEmpty => Start == 0 && Dsp == 0 && Click == 0;
    }

    public readonly record struct ProxyIpSnapshot(long Fetched, long Consumed, string[] ConsumedIps)
    {
        public bool IsEmpty => Fetched == 0 && Consumed == 0 && (ConsumedIps == null || ConsumedIps.Length == 0);
    }

    public sealed class ProxyIpStat
    {
        private long _fetched;
        private long _consumed;

        private readonly object _ipsLock = new();
        private List<string> _pendingConsumedIps = new();

        public void AddFetched(long value = 1)
        {
            if (value > 0)
                Interlocked.Add(ref _fetched, value);
        }

        public void AddConsumed(long value = 1)
        {
            if (value > 0)
                Interlocked.Add(ref _consumed, value);
        }

        public void AddConsumedIp(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip))
                return;

            lock (_ipsLock)
            {
                _pendingConsumedIps.Add(ip);
            }
        }

        public ProxyIpSnapshot Snapshot()
        {
            string[] ips;
            lock (_ipsLock)
            {
                ips = _pendingConsumedIps.ToArray();
            }

            return new ProxyIpSnapshot(
                Fetched: Interlocked.Read(ref _fetched),
                Consumed: Interlocked.Read(ref _consumed),
                ConsumedIps: ips
            );
        }

        public void Commit(ProxyIpSnapshot snapshot)
        {
            if (snapshot.IsEmpty)
                return;

            if (snapshot.Fetched > 0)
                Interlocked.Add(ref _fetched, -snapshot.Fetched);

            if (snapshot.Consumed > 0)
                Interlocked.Add(ref _consumed, -snapshot.Consumed);

            if (snapshot.ConsumedIps.Length > 0)
            {
                lock (_ipsLock)
                {
                    int removeCount = Math.Min(snapshot.ConsumedIps.Length, _pendingConsumedIps.Count);
                    if (removeCount > 0)
                        _pendingConsumedIps.RemoveRange(0, removeCount);
                }
            }
        }

        public bool IsEmpty()
        {
            lock (_ipsLock)
            {
                return Interlocked.Read(ref _fetched) == 0
                    && Interlocked.Read(ref _consumed) == 0
                    && _pendingConsumedIps.Count == 0;
            }
        }
    }

    #endregion

    public sealed class LocalHourStats
    {
        public string HourKey { get; }

        public ConcurrentDictionary<int, ConcurrentDictionary<string, long>> Tasks { get; }

        public LocalHourStats(string hourKey)
        {
            HourKey = hourKey;
            Tasks = new ConcurrentDictionary<int, ConcurrentDictionary<string, long>>(
                Environment.ProcessorCount, 32);
        }
    }

    public sealed class TaskStatsAggregator : IAsyncDisposable, IDisposable
    {
        #region Fields

        private Channel<TaskEvent> _queue;
        private Channel<ProxyIpStatEvent> _proxyIpQueue;
        /// <summary>
        /// 广告词+类别
        /// </summary>
        private Channel<AdWord> _adWordQueue;
        /// <summary>
        /// 广告词提取/命中统计
        /// </summary>
        private Channel<AdWordStatEvent> _adWordStatQueue;
        /// <summary>
        /// 广告词+域名列表
        /// </summary> 
        private Channel<AdKeywordDomain> _adKeywordDomainQueue;
        private readonly object _adKeywordDomainLock = new();
        // keyword → domains set + brands set
        private readonly Dictionary<string, AdKeywordDomainAccumulator>
          _adKeywordDomainBuffer = new(StringComparer.OrdinalIgnoreCase);



        private readonly ConcurrentDictionary<int, TaskStats> _tasks = new();
        private readonly ConcurrentDictionary<int, ProxyIpStat> _taskProxyIpStats = new();

        private readonly object _adWordLock = new();
        private List<AdWord> _adWordBuffer = new();
        private readonly object _adWordStatLock = new();
        private readonly Dictionary<string, AdWordUsageAccumulator> _adWordStatBuffer = new(StringComparer.OrdinalIgnoreCase);

        private readonly TaskStats _totalStats = new();

        public readonly record struct TaskHourKey(int TaskId, string HourKey);
        private static TaskHourKey GetClickHourKey(int taskId)
        {
            return new TaskHourKey(taskId, GetHourKey());
        }

        //private readonly ConcurrentDictionary<int, TaskStats> _taskGlobalBaseline = new();
        //private readonly ConcurrentDictionary<int, double> _taskClickRates = new();
        //private readonly ConcurrentDictionary<int, SemaphoreSlim> _baselineInitLocks = new();

        private readonly ConcurrentDictionary<TaskHourKey, TaskStats> _taskGlobalBaseline = new();
        private readonly ConcurrentDictionary<TaskHourKey, double> _taskClickRates = new();
        private readonly ConcurrentDictionary<TaskHourKey, SemaphoreSlim> _baselineInitLocks = new();

        private readonly AdeHelper _adeHelper;
        private readonly AppSettings _appSettings;
        private readonly ILogger _logger;

        private CancellationTokenSource? _runCts;
        private readonly SemaphoreSlim _flushSemaphore;
        private readonly SemaphoreSlim _flushGate = new(1, 1);
        private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

        private readonly int _retryCount;
        private readonly int _maxConcurrentRequests;

        private Task? _processQueueTask;
        private Task? _processProxyIpQueueTask;
        private Task? _processAdWordQueueTask;
        private Task? _processAdWordStatQueueTask;
        private Task? _processAdKeywordDomainQueueTask;
        private Task? _flushLoopTask;

        // 0 = new, 1 = running, 2 = stopping, 3 = stopped, 4 = disposed
        private int _state;

        #endregion

        public TaskStatsAggregator(
            AdeHelper adeHelper,
            AppSettings appSettings,
            ILogger<TaskStatsAggregator> logger,
            int maxConcurrentRequests = 5,
            int retryCount = 3)
        {
            _adeHelper = adeHelper;
            _appSettings = appSettings;
            _logger = logger;

            _retryCount = retryCount < 0 ? 0 : retryCount;
            _maxConcurrentRequests = maxConcurrentRequests <= 0 ? 5 : maxConcurrentRequests;
            _flushSemaphore = new SemaphoreSlim(_maxConcurrentRequests);

            var taskEventOptions = new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            };

            var proxyEventOptions = new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            };

            var adWordOptions = new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            };
            var adWordStatOptions = new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            };

            _queue = Channel.CreateUnbounded<TaskEvent>(taskEventOptions);
            _proxyIpQueue = Channel.CreateUnbounded<ProxyIpStatEvent>(proxyEventOptions);
            _adWordQueue = Channel.CreateUnbounded<AdWord>(adWordOptions);
            _adWordStatQueue = Channel.CreateUnbounded<AdWordStatEvent>(adWordStatOptions);

            var adKeywordDomainOptions = new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            };

            _adKeywordDomainQueue =Channel.CreateUnbounded<AdKeywordDomain>(adKeywordDomainOptions);

            _state = 0;
        }

        #region Lifecycle

        public bool IsStarted => Volatile.Read(ref _state) == 1;
        public bool IsStopping => Volatile.Read(ref _state) == 2;
        public bool IsStopped => Volatile.Read(ref _state) == 3;
        public bool IsDisposed => Volatile.Read(ref _state) == 4;

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var state = Volatile.Read(ref _state);

                if (state == 1)
                    return;

                if (state == 2)
                    throw new InvalidOperationException("TaskStatsAggregator is stopping and cannot be started.");

                if (state == 4)
                    throw new ObjectDisposedException(nameof(TaskStatsAggregator));

                if (state == 3)
                {
                    var opts = new UnboundedChannelOptions
                    {
                        SingleReader = true,
                        SingleWriter = false,
                        AllowSynchronousContinuations = false
                    };
                    _queue = Channel.CreateUnbounded<TaskEvent>(opts);
                    _proxyIpQueue = Channel.CreateUnbounded<ProxyIpStatEvent>(opts);
                    _adWordQueue = Channel.CreateUnbounded<AdWord>(opts);
                    _adWordStatQueue = Channel.CreateUnbounded<AdWordStatEvent>(opts);
                    _adKeywordDomainQueue = Channel.CreateUnbounded<AdKeywordDomain>(opts);
                }

                _runCts?.Dispose();
                _runCts = new CancellationTokenSource();

                _processQueueTask = Task.Run(() => ProcessQueueAsync(_runCts.Token));
                _processProxyIpQueueTask = Task.Run(() => ProcessProxyIpQueueAsync(_runCts.Token));
                _processAdWordQueueTask = Task.Run(() => ProcessAdWordQueueAsync(_runCts.Token));
                _processAdWordStatQueueTask = Task.Run(() => ProcessAdWordStatQueueAsync(_runCts.Token));
                _flushLoopTask = Task.Run(() => FlushLoopAsync(_runCts.Token));
                _processAdKeywordDomainQueueTask =Task.Run(() => ProcessAdKeywordDomainQueueAsync(_runCts.Token));

                Volatile.Write(ref _state, 1);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var state = Volatile.Read(ref _state);

                if (state == 0 || state == 3)
                {
                    Volatile.Write(ref _state, 3);
                    return;
                }

                if (state == 4)
                    return;

                if (state == 2)
                    return;

                Volatile.Write(ref _state, 2);

                _queue.Writer.TryComplete();
                _proxyIpQueue.Writer.TryComplete();
                _adWordQueue.Writer.TryComplete();
                _adWordStatQueue.Writer.TryComplete();
                _adKeywordDomainQueue.Writer.TryComplete();
            }
            finally
            {
                _lifecycleLock.Release();
            }

            // 先等消费线程尽量把 channel 内数据吃完
            await WaitConsumersDrainAsync().ConfigureAwait(false);

            // 再做一次停机前强制 flush
            await FlushOnceAsync(cancellationToken).ConfigureAwait(false);

            // 最后停掉周期 flush
            var cts = _runCts;
            if (cts != null)
            {
                try
                {
                    cts.Cancel();
                }
                catch
                {
                }
            }

            await WaitBackgroundTasksAsync().ConfigureAwait(false);

            cts?.Dispose();
            _runCts = null;

            Volatile.Write(ref _state, 3);
        }

        #endregion

        #region Public API

        public void Enqueue(TaskEvent ev)
        {
            if (!IsStarted)
                return;

            _queue.Writer.TryWrite(ev);
        }

        public void EnqueueProxyIpFetched(int taskId, int count = 1)
        {
            if (!IsStarted)
                return;

            _proxyIpQueue.Writer.TryWrite(new ProxyIpStatEvent(taskId, ProxyIpState.Fetched, null, count));
        }

        public void EnqueueProxyIpConsumed(int taskId, string ip, int count = 1)
        {
            if (!IsStarted)
                return;

            _proxyIpQueue.Writer.TryWrite(new ProxyIpStatEvent(taskId, ProxyIpState.Consumed, ip, count));
        }

        public void EnqueueAdWord(string category, string word)
        {
            if (!IsStarted)
                return;

            if (string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(word))
                return;

            _adWordQueue.Writer.TryWrite(new AdWord(category, word));
        }

        public void EnqueueAdWordExtracted(string word, int count = 1)
        {
            EnqueueAdWordStat(word, AdWordStatState.Extracted, count);
        }

        public void EnqueueAdWordHit(string word, int count = 1)
        {
            EnqueueAdWordStat(word, AdWordStatState.Hit, count);
        }

        private void EnqueueAdWordStat(string word, AdWordStatState state, int count)
        {
            if (!IsStarted)
                return;

            if (string.IsNullOrWhiteSpace(word) || count <= 0)
                return;

            _adWordStatQueue.Writer.TryWrite(new AdWordStatEvent(word, state, count));
        }
        public void EnqueueAdKeywordDomain(AdKeywordDomain item)
        {
            if (!IsStarted)
                return;

            if (item == null ||
                string.IsNullOrWhiteSpace(item.Keyword) ||
                item.Domains == null ||
                item.Domains.Count == 0)
                return;

            _adKeywordDomainQueue.Writer.TryWrite(item);
        }


        public TaskStats? GetTaskStats(int taskId)
            => _tasks.TryGetValue(taskId, out var stats) ? stats : null;

        public TaskStats GetTotalStats() => _totalStats;

        public bool CanHomepageTrigger(int taskId)
        {
            if (_appSettings.HompageTrigger <= 0)
                return false;
            if (_appSettings.HompageTrigger >= 100)
                return true;

            var stats = _tasks.GetOrAdd(taskId, _ => new TaskStats());
            return (stats.HomepageTriggerRatio * 100.0) < _appSettings.HompageTrigger;
        }


        public async Task<double> GetClickRatioAsync(int taskId, double taskCtr = 100)
        {
            var key = GetClickHourKey(taskId);
            await EnsureTaskBaselineAsync(taskId, taskCtr).ConfigureAwait(false);
            PruneStaleHourBaselines(key.HourKey);

            var baseline = _taskGlobalBaseline.TryGetValue(key, out var b) ? b : new TaskStats();
            var stats = _tasks.GetOrAdd(taskId, _ => new TaskStats());

            long totalDsp = baseline.DSP + stats.DSP;
            if (totalDsp <= 0)
                return 0;

            long totalClick = baseline.Clickthrough + stats.Clickthrough;
            return totalClick / (double)totalDsp;
        }


        public async Task<bool> CanClickthroughAsync(int taskId, double taskCtr = 100)
        {
            var key = GetClickHourKey(taskId);
            await EnsureTaskBaselineAsync(taskId, taskCtr).ConfigureAwait(false);
            PruneStaleHourBaselines(key.HourKey);

            var baseline = _taskGlobalBaseline.TryGetValue(key, out var b) ? b : new TaskStats();
            var stats = _tasks.GetOrAdd(taskId, _ => new TaskStats());
            var rate = _taskClickRates.TryGetValue(key, out var r) ? r : taskCtr;

            if (rate <= 0)
                return false;

            long totalDsp = baseline.DSP + stats.DSP;
            if (totalDsp <= 0)
                return true;

            long totalClick = baseline.Clickthrough + stats.Clickthrough;
            long targetClick = (long)Math.Floor(totalDsp * rate * 0.01);

            return totalClick < targetClick;
        }

        private void PruneStaleHourBaselines(string currentHourKey)
        {
            foreach (var k in _taskGlobalBaseline.Keys)
            {
                if (!string.Equals(k.HourKey, currentHourKey, StringComparison.Ordinal))
                {
                    _taskGlobalBaseline.TryRemove(k, out _);
                    _taskClickRates.TryRemove(k, out _);
                    _baselineInitLocks.TryRemove(k, out _);
                }
            }
        }


        #endregion

        #region Queue Processing

        private async Task ProcessQueueAsync(CancellationToken token)
        {
            var buffer = new List<TaskEvent>(256);

            try
            {
                while (await _queue.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (_queue.Reader.TryRead(out var ev))
                    {
                        buffer.Add(ev);

                        if (buffer.Count >= 256)
                            break;
                    }

                    foreach (var item in buffer)
                    {
                        var stats = _tasks.GetOrAdd(item.TaskId, _ => new TaskStats());

                        if (item.Type == StateType.X5Sec)
                        {
                            _logger.LogX5Sec($"x5sec ip={item.Data}");
                            continue;
                        }

                        stats.Add(item.Type, item.Count, item.BrowserVersion);
                        _totalStats.Add(item.Type, item.Count, item.BrowserVersion);
                    }

                    buffer.Clear();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ProcessQueueAsync crashed.");
            }
        }

        private async Task ProcessProxyIpQueueAsync(CancellationToken token)
        {
            try
            {
                while (await _proxyIpQueue.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (_proxyIpQueue.Reader.TryRead(out var ev))
                    {
                        var stat = _taskProxyIpStats.GetOrAdd(ev.TaskId, _ => new ProxyIpStat());

                        if (ev.State == ProxyIpState.Fetched)
                        {
                            stat.AddFetched(ev.Count);
                        }
                        else
                        {
                            stat.AddConsumed(ev.Count);
                            if (!string.IsNullOrWhiteSpace(ev.Ip))
                                stat.AddConsumedIp(ev.Ip!);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ProcessProxyIpQueueAsync crashed.");
            }
        }

        private async Task ProcessAdWordQueueAsync(CancellationToken token)
        {
            try
            {
                while (await _adWordQueue.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (_adWordQueue.Reader.TryRead(out var adWord))
                    {
                        lock (_adWordLock)
                        {
                            _adWordBuffer.Add(adWord);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ProcessAdWordQueueAsync crashed.");
            }
        }
        private async Task ProcessAdKeywordDomainQueueAsync(CancellationToken token)
        {
            try
            {
                while (await _adKeywordDomainQueue.Reader.WaitToReadAsync(token))
                {
                    while (_adKeywordDomainQueue.Reader.TryRead(out var item))
                    {
                        lock (_adKeywordDomainLock)
                        {
                            if (!_adKeywordDomainBuffer.TryGetValue(item.Keyword, out var acc))
                            {
                                acc = new AdKeywordDomainAccumulator();
                                _adKeywordDomainBuffer[item.Keyword] = acc;
                            }

                            foreach (var d in item.Domains)
                                acc.Domains.Add(d);

                            foreach (var b in item.Brands)
                                acc.Brands.Add(b);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ProcessAdKeywordDomainQueueAsync crashed.");
            }
        }
        private async Task ProcessAdWordStatQueueAsync(CancellationToken token)
        {
            try
            {
                while (await _adWordStatQueue.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (_adWordStatQueue.Reader.TryRead(out var item))
                    {
                        lock (_adWordStatLock)
                        {
                            if (!_adWordStatBuffer.TryGetValue(item.Word, out var acc))
                            {
                                acc = new AdWordUsageAccumulator();
                                _adWordStatBuffer[item.Word] = acc;
                            }

                            if (item.State == AdWordStatState.Extracted)
                                acc.Extract += item.Count;
                            else
                                acc.Hit += item.Count;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ProcessAdWordStatQueueAsync crashed.");
            }
        }


        #endregion

        #region Flush

        private async Task FlushLoopAsync(CancellationToken token)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));

            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    await FlushOnceAsync(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "FlushLoopAsync crashed.");
            }
        }

        /// <summary>
        /// 主动执行一次 flush。
        /// 停机前会调用这个方法，把当前内存里的统计尽量再推一次。
        /// </summary>
        public async Task FlushOnceAsync(CancellationToken token = default)
        {
            // 周期上报和停机上报不能同时发送同一快照。
            await _flushGate.WaitAsync(token).ConfigureAwait(false);
            try { await FlushCoreAsync(token).ConfigureAwait(false); }
            finally { _flushGate.Release(); }
        }

        private async Task FlushCoreAsync(CancellationToken token)
        {
            var flushTasks = new List<Task>(64);

            foreach (var pair in _tasks)
            {
                int taskId = pair.Key;
                TaskStats stats = pair.Value;

                var delta = stats.SnapshotDelta();
                if (delta.IsEmpty)
                    continue;

                var metrics = stats.ToMetricDictionary(delta);
                if (metrics.Count == 0)
                    continue;

                flushTasks.Add(FlushTaskStatsAsync(taskId, stats, delta, metrics, token));
            }

            foreach (var pair in _taskProxyIpStats)
            {
                int taskId = pair.Key;
                ProxyIpStat stat = pair.Value;

                var snapshot = stat.Snapshot();
                if (snapshot.IsEmpty)
                    continue;

                var metrics = new Dictionary<string, long>(2);
                if (snapshot.Fetched > 0) metrics["fetched"] = snapshot.Fetched;
                if (snapshot.Consumed > 0) metrics["consumed"] = snapshot.Consumed;

                flushTasks.Add(FlushProxyIpAsync(taskId, stat, snapshot, metrics, token));
            }

            {
                var delta = _totalStats.SnapshotDelta();
                if (!delta.IsEmpty)
                {
                    var metrics = _totalStats.ToMetricDictionary(delta);
                    if (metrics.Count > 0)
                        flushTasks.Add(FlushTotalStatsAsync(delta, metrics, token));
                }
            }

            {
                List<AdWord>? snapshot = null;
                lock (_adWordLock)
                {
                    if (_adWordBuffer.Count > 0)
                        snapshot = new List<AdWord>(_adWordBuffer);
                }

                if (snapshot != null && snapshot.Count > 0)
                {
                    flushTasks.Add(FlushAdWordsAsync(snapshot, token));
                }
            }

            {
                List<AdWordUsageStat>? snapshot = null;
                lock (_adWordStatLock)
                {
                    if (_adWordStatBuffer.Count > 0)
                    {
                        snapshot = new List<AdWordUsageStat>(_adWordStatBuffer.Count);
                        foreach (var kv in _adWordStatBuffer)
                        {
                            snapshot.Add(new AdWordUsageStat
                            {
                                Word = kv.Key,
                                Extract = kv.Value.Extract,
                                Hit = kv.Value.Hit
                            });
                        }
                    }
                }

                if (snapshot != null && snapshot.Count > 0)
                {
                    flushTasks.Add(FlushAdWordStatsAsync(snapshot, token));
                }
            }


            {
                List<AdKeywordDomain>? snapshot = null;

                lock (_adKeywordDomainLock)
                {
                    if (_adKeywordDomainBuffer.Count > 0)
                    {
                        snapshot = new List<AdKeywordDomain>(_adKeywordDomainBuffer.Count);
                        foreach (var kv in _adKeywordDomainBuffer)
                        {
                            snapshot.Add(new AdKeywordDomain
                            {
                                Keyword = kv.Key,
                                Domains = kv.Value.Domains.ToList(),
                                Brands = kv.Value.Brands.ToList()
                            });
                        }
                    }
                }

                if (snapshot != null && snapshot.Count > 0)
                {
                    flushTasks.Add(FlushAdKeywordDomainsAsync(snapshot, token));
                }
            }

            if (flushTasks.Count > 0)
                await Task.WhenAll(flushTasks).ConfigureAwait(false);
        }

        private async Task FlushTaskStatsAsync(
            int taskId,
            TaskStats stats,
            TaskMetricDelta delta,
            Dictionary<string, long> metrics,
            CancellationToken token)
        {
            await _flushSemaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await SendStatsAsync(() => _adeHelper.UpdateTaskStatusAsync(taskId, metrics, token, delta.BrowserVersions),
                    token).ConfigureAwait(false);
                stats.CommitDelta(delta);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "FlushTaskStatsAsync failed. taskId={TaskId}", taskId);
            }
            finally
            {
                _flushSemaphore.Release();
            }
        }

        private async Task FlushProxyIpAsync(
            int taskId,
            ProxyIpStat stat,
            ProxyIpSnapshot snapshot,
            Dictionary<string, long> metrics,
            CancellationToken token)
        {
            await _flushSemaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await RetryAsync(
                    () => _adeHelper.UpdateProxyIpStatAsync(
                        taskId,
                        metrics,
                        snapshot.ConsumedIps.ToList(),
                        token),
                    _retryCount,
                    token).ConfigureAwait(false);

                stat.Commit(snapshot);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "FlushProxyIpAsync failed. taskId={TaskId}", taskId);
            }
            finally
            {
                _flushSemaphore.Release();
            }
        }

        private async Task FlushTotalStatsAsync(
            TaskMetricDelta delta,
            Dictionary<string, long> metrics,
            CancellationToken token)
        {
            await _flushSemaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await SendStatsAsync(() => _adeHelper.UpdateHostStatusAsync(metrics, token, delta.BrowserVersions),
                    token).ConfigureAwait(false);
                _totalStats.CommitDelta(delta);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "FlushTotalStatsAsync failed.");
            }
            finally
            {
                _flushSemaphore.Release();
            }
        }

        private async Task FlushAdWordsAsync(List<AdWord> snapshot, CancellationToken token)
        {
            await _flushSemaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await RetryAsync(
                    () => _adeHelper.UpdateAdWordsAsync(snapshot, token),
                    _retryCount,
                    token).ConfigureAwait(false);

                lock (_adWordLock)
                {
                    int removeCount = Math.Min(snapshot.Count, _adWordBuffer.Count);
                    if (removeCount > 0)
                        _adWordBuffer.RemoveRange(0, removeCount);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "FlushAdWordsAsync failed.");
            }
            finally
            {
                _flushSemaphore.Release();
            }
        }
        private async Task FlushAdWordStatsAsync(List<AdWordUsageStat> snapshot, CancellationToken token)
        {
            await _flushSemaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await RetryAsync(
                    () => _adeHelper.UpdateAdWordStatsAsync(snapshot, token),
                    _retryCount,
                    token).ConfigureAwait(false);

                lock (_adWordStatLock)
                {
                    foreach (var item in snapshot)
                    {
                        if (!_adWordStatBuffer.TryGetValue(item.Word, out var acc))
                            continue;

                        if (item.Extract > 0)
                            acc.Extract = Math.Max(0, acc.Extract - item.Extract);

                        if (item.Hit > 0)
                            acc.Hit = Math.Max(0, acc.Hit - item.Hit);

                        if (acc.Extract == 0 && acc.Hit == 0)
                            _adWordStatBuffer.Remove(item.Word);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "FlushAdWordStatsAsync failed.");
            }
            finally
            {
                _flushSemaphore.Release();
            }
        }


        private async Task FlushAdKeywordDomainsAsync(
        List<AdKeywordDomain> snapshot,
        CancellationToken token)
        {
            await _flushSemaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await RetryAsync(
                    () => _adeHelper.AddKeywordDomainsAsync(snapshot, token),
                    _retryCount,
                    token).ConfigureAwait(false);

                lock (_adKeywordDomainLock)
                {
                    foreach (var item in snapshot)
                    {
                        if (!_adKeywordDomainBuffer.TryGetValue(item.Keyword, out var acc))
                            continue;
                        foreach (var d in item.Domains)
                            acc.Domains.Remove(d);
                        foreach (var b in item.Brands)
                            acc.Brands.Remove(b);
                        if (acc.Domains.Count == 0 && acc.Brands.Count == 0)
                            _adKeywordDomainBuffer.Remove(item.Keyword);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "FlushAdKeywordDomainsAsync failed.");
            }
            finally
            {
                _flushSemaphore.Release();
            }
        }
        #endregion

        #region Retry / Stop Helpers

        private Task SendStatsAsync(Func<Task<JToken?>> send, CancellationToken token) =>
            RetryAsync(async () =>
            {
                var response = await send().ConfigureAwait(false);
                if (response == null || response["success"] is JValue { Value: false })
                {
                    token.ThrowIfCancellationRequested();
                    throw new HttpRequestException("统计上报未成功，保留本批增量。");
                }
            }, _retryCount, token);

        private async Task RetryAsync(Func<Task> func, int retryCount, CancellationToken token)
        {
            Exception? last = null;

            for (int attempt = 0; attempt <= retryCount; attempt++)
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    await func().ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    last = ex;

                    if (attempt >= retryCount)
                        break;

                    await Task.Delay(500, token).ConfigureAwait(false);
                }
            }

            throw last ?? new InvalidOperationException("RetryAsync failed with unknown error.");
        }

        private async Task WaitConsumersDrainAsync()
        {
            var tasks = new List<Task>(3);

            if (_processQueueTask != null) tasks.Add(_processQueueTask);
            if (_processProxyIpQueueTask != null) tasks.Add(_processProxyIpQueueTask);
            if (_processAdWordQueueTask != null) tasks.Add(_processAdWordQueueTask);
            if (_processAdWordStatQueueTask != null) tasks.Add(_processAdWordStatQueueTask);
            if (_processAdKeywordDomainQueueTask != null) tasks.Add(_processAdKeywordDomainQueueTask);

            if (tasks.Count > 0)
                await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        private async Task WaitBackgroundTasksAsync()
        {
            var tasks = new List<Task>(4);

            if (_processQueueTask != null) tasks.Add(_processQueueTask);
            if (_processProxyIpQueueTask != null) tasks.Add(_processProxyIpQueueTask);
            if (_processAdWordQueueTask != null) tasks.Add(_processAdWordQueueTask);
            if (_processAdWordStatQueueTask != null) tasks.Add(_processAdWordStatQueueTask);
            if (_processAdKeywordDomainQueueTask != null) tasks.Add(_processAdKeywordDomainQueueTask);
            if (_flushLoopTask != null) tasks.Add(_flushLoopTask);

            if (tasks.Count == 0)
                return;

            foreach (var task in tasks)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            }
        }

        #endregion

        #region Baseline Init

        private async Task EnsureTaskBaselineAsync(int taskId, double taskCtr)
        {
            var key = GetClickHourKey(taskId);

            if (_taskGlobalBaseline.ContainsKey(key))
            {
                _taskClickRates[key] = taskCtr;
                return;
            }

            var gate = _baselineInitLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync().ConfigureAwait(false);

            try
            {
                if (_taskGlobalBaseline.ContainsKey(key))
                {
                    _taskClickRates[key] = taskCtr;
                    return;
                }

                var resp = await _adeHelper.GetTaskStatusAsync(taskId).ConfigureAwait(false);

                var globalStats = new TaskStats();
                if (resp != null)
                {
                    globalStats.Start = resp.SelectToken("data.start")?.Value<long>() ?? 0;
                    globalStats.DSP = resp.SelectToken("data.dsp")?.Value<long>() ?? 0;
                    globalStats.Clickthrough = resp.SelectToken("data.click")?.Value<long>() ?? 0;
                }

                _taskGlobalBaseline[key] = globalStats;
                _taskClickRates[key] = taskCtr;
            }
            finally
            {
                gate.Release();
            }
        }
        #endregion

        #region 时间缓存（UTC + 北京时间）

        private static string? _cachedHourKey;
        private static long _cachedHourTicks;

        private static readonly long HourTicks = TimeSpan.TicksPerHour;
        private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);

        private static string GetHourKey()
        {
            var utcNow = DateTime.UtcNow;
            var currentHourTicks = utcNow.Ticks / HourTicks * HourTicks;

            var cachedTicks = Volatile.Read(ref _cachedHourTicks);
            var cachedKey = Volatile.Read(ref _cachedHourKey);

            if (cachedKey != null && cachedTicks == currentHourTicks)
                return cachedKey;

            var beijingTime = new DateTime(currentHourTicks, DateTimeKind.Utc).Add(BeijingOffset);
            var newKey = beijingTime.ToString("yyyyMMddHH");

            Volatile.Write(ref _cachedHourKey, newKey);
            Volatile.Write(ref _cachedHourTicks, currentHourTicks);

            return newKey;
        }

        #endregion

        #region 本地统计

        private LocalHourStats _localStats = new LocalHourStats(GetHourKey());

        private static readonly IReadOnlyDictionary<string, long> EmptyDict =
            new Dictionary<string, long>();

        public void AddLocalMetric(int taskId, string name, long value = 1)
        {
            if (taskId == 0 || string.IsNullOrWhiteSpace(name))
                return;

            var hour = GetHourKey();

            while (true)
            {
                var current = _localStats;

                if (current.HourKey == hour)
                {
                    var taskDict = current.Tasks.GetOrAdd(taskId,
                        _ => new ConcurrentDictionary<string, long>(Environment.ProcessorCount, 16));

                    taskDict.AddOrUpdate(name, value, (_, old) => old + value);
                    return;
                }

                var newStats = new LocalHourStats(hour);

                if (Interlocked.CompareExchange(ref _localStats, newStats, current) == current)
                {
                    var taskDict = newStats.Tasks.GetOrAdd(taskId,
                        _ => new ConcurrentDictionary<string, long>(Environment.ProcessorCount, 16));

                    taskDict.AddOrUpdate(name, value, (_, old) => old + value);
                    return;
                }
            }
        }

        public IReadOnlyDictionary<string, long> GetAllLocalMetric(int taskId)
        {
            if (taskId == 0)
                return EmptyDict;

            var hour = GetHourKey();
            var stats = _localStats;

            if (stats.HourKey != hour)
                return EmptyDict;

            return stats.Tasks.TryGetValue(taskId, out var dict)
                ? dict
                : EmptyDict;
        }

        public long GetLocalMetric(int taskId, string name)
        {
            if (taskId == 0 || string.IsNullOrWhiteSpace(name))
                return 0;

            var hour = GetHourKey();
            var stats = _localStats;

            if (stats.HourKey != hour)
                return 0;

            if (!stats.Tasks.TryGetValue(taskId, out var dict))
                return 0;

            return dict.TryGetValue(name, out var value) ? value : 0;
        }

        public Dictionary<string, long> GetLocalMetrics(int taskId, params string[] names)
        {
            var result = new Dictionary<string, long>();

            if (taskId == 0 || names == null || names.Length == 0)
                return result;

            foreach (var name in names)
                result[name] = 0;

            var hour = GetHourKey();
            var stats = _localStats;

            if (stats.HourKey != hour)
                return result;

            if (!stats.Tasks.TryGetValue(taskId, out var dict))
                return result;

            foreach (var name in names)
            {
                result[name] = dict.TryGetValue(name, out var value) ? value : 0;
            }

            return result;
        }

        public double GetStatRatio(int taskId, params string[] names)
        {
            if (taskId == 0 || names == null || names.Length == 0)
                return 0;

            var hour = GetHourKey();
            var stats = _localStats;

            if (stats.HourKey != hour)
                return 0;

            if (!stats.Tasks.TryGetValue(taskId, out var dict))
                return 0;

            var set = new HashSet<string>(names);

            long total = 0;
            long part = 0;

            foreach (var kv in dict)
            {
                total += kv.Value;
                if (set.Contains(kv.Key))
                    part += kv.Value;
            }

            return total == 0 ? 0 : (double)part / total;
        }

        #endregion

        #region Dispose

        public void Dispose()
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        public async ValueTask DisposeAsync()
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _state) == 4)
                    return;
            }
            finally
            {
                _lifecycleLock.Release();
            }

            try
            {
                await StopAsync().ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _state, 4);

                _flushSemaphore.Dispose();
                _flushGate.Dispose();
                _lifecycleLock.Dispose();

                foreach (var gate in _baselineInitLocks.Values)
                    gate.Dispose();
            }
        }

        #endregion
    }
}
