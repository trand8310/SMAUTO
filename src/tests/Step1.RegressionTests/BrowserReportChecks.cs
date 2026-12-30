using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using MainClient.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using QTP;
using QTP.Common;
using QTP.Common.Infrastructure;
using TaskWorker;

internal static class BrowserReportChecks
{
    private const string First = "135.0.7049.111", Second = "144.0.7559.91";

    public static async Task RunAsync(Action<bool, string> check, string[] args)
    {
        var counts = new TaskStats();
        Parallel.For(0, 1000, i => counts.Add(StateType.Start, 1, i % 2 == 0 ? First : Second));
        var snapshot = counts.SnapshotDelta();
        counts.Add(StateType.Start, 2, Second);
        counts.CommitDelta(snapshot);
        var next = counts.SnapshotDelta();
        check(snapshot.Start == 1000 && snapshot.BrowserVersions![First]["start"] == 500 &&
              next.Start == 2 && next.BrowserVersions!.Single().Key == Second,
            "并发采集按版本分组，提交快照不丢失上报期间的新增事件");

        // 独立测试进程固定主机值并拦截所有统计请求，避免对外查询公网 IP 或提交数据。
        var cache = typeof(CommonHelper).GetField("_hostCache", BindingFlags.NonPublic | BindingFlags.Static)!;
        var originalHost = cache.GetValue(null);
        var originalClient = AdeHelper.client;
        var capture = new Capture();
        using var client = new HttpClient(capture);
        try
        {
            cache.SetValue(null, "192.0.2.1");
            AdeHelper.client = client;
            var settings = new AppSettings { TaskApiUrl = "https://example.invalid", KernelVersion = "100.0.0.1", IpTtl = 60 };
            var helper = new AdeHelper(null!, settings, NullLogger<AdeHelper>.Instance,
                Options.Create(new AdeOptions { AppVersion = "test-client" }));
            await using var stats = new TaskStatsAggregator(helper, settings, NullLogger<TaskStatsAggregator>.Instance, retryCount: 0);
            await stats.StartAsync();
            stats.Enqueue(new(7, StateType.Start, 1, BrowserVersion: Second));
            stats.Enqueue(new(7, StateType.DSP, 2, BrowserVersion: Second));
            stats.Enqueue(new(7, StateType.Clickthrough, 1, BrowserVersion: First));
            stats.Enqueue(new(8, StateType.Start, 1));
            await stats.StopAsync();
            var host = capture.Host.Single();
            var task = capture.Tasks.Single(t => (int)t["id"]! == 7);
            var unknown = capture.Tasks.Single(t => (int)t["id"]! == 8);
            check((string?)host["browser"] == $"{First},{Second}" && (string?)host["version"] == "test-client" &&
                  (long?)host["metrics"]!["start"] == 2 && (long?)host["browser_versions"]![Second]!["dsp"] == 2 &&
                  (long?)host["browser_versions"]!["unknown"]!["start"] == 1,
                "主机上报实际版本和分组，客户端版本和原有指标总量保持不变");
            check((string?)task["browser"] == $"{First},{Second}" && (long?)task["browser_versions"]![First]!["click"] == 1 &&
                  task["browser_versions"]!["unknown"] == null && (string?)unknown["browser"] == "",
                "任务分组互相隔离，未取得版本时不冒用默认配置");

            capture.Reset();
            capture.RejectHost = true;
            await stats.StartAsync();
            stats.Enqueue(new(9, StateType.Start, 1, BrowserVersion: Second));
            await stats.StopAsync();
            check(!stats.GetTotalStats().SnapshotDelta().IsEmpty && stats.GetTaskStats(9)!.SnapshotDelta().IsEmpty,
                "主机上报失败时保留该批明细，不影响已提交的任务");
            capture.RejectHost = false;
            await Task.WhenAll(stats.FlushOnceAsync(), stats.FlushOnceAsync());
            check(capture.Host.Count == 2 && capture.Tasks.Count == 1 && stats.GetTotalStats().SnapshotDelta().IsEmpty &&
                  capture.Host.All(h => (string?)h["browser"] == Second && JToken.DeepEquals(h["metrics"], h["browser_versions"]![Second])),
                "并发补报只提交一次，单版本 browser 使用真实版本");

            if (args.FirstOrDefault() == "--browser-report")
            {
                if (args.Length < 2) throw new ArgumentException("请提供本机 chrome.exe 路径。");
                capture.Reset();
                await stats.StartAsync();
                await RunBrowserAsync(null, 99, stats, settings);
                var versions = await Task.WhenAll(args.Skip(1).Select((path, i) =>
                    RunBrowserAsync(Path.GetFullPath(path), 100 + i, stats, settings)));
                await stats.StopAsync();
                var failed = capture.Tasks.Single(t => (int)t["id"]! == 99);
                check((string?)failed["browser"] == "" && (int?)failed["browser_versions"]!["unknown"]!["start"] == 1,
                    "启动失败仍记一次尝试，版本不取自 UA、默认值或目录名");
                for (int i = 0; i < versions.Length; i++)
                {
                    var body = capture.Tasks.Single(t => (int)t["id"]! == 100 + i);
                    check((string?)body["browser"] == versions[i] &&
                          capture.Host.Sum(h => (int?)h["browser_versions"]?[versions[i]]?["start"] ?? 0) == versions.Count(v => v == versions[i]),
                        $"真实浏览器 {versions[i]} 经执行器、任务及主机上报，进程已回收");
                }
            }
        }
        finally
        {
            AdeHelper.client = originalClient;
            cache.SetValue(null, originalHost);
        }
    }

    private sealed class Capture : HttpMessageHandler
    {
        public readonly ConcurrentQueue<JObject> Host = new(), Tasks = new();
        public bool RejectHost;
        public void Reset() { Host.Clear(); Tasks.Clear(); }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = JObject.Parse(await request.Content!.ReadAsStringAsync(token));
            bool host = request.RequestUri!.Query.Contains("action=update_host");
            (host ? Host : Tasks).Enqueue(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(host && RejectHost ? "{\"success\":false}" : "{\"success\":true}") };
        }
    }

    // 故意让目录版本参数、设备 UA 和实际运行的二进制版本不同，连接后立即取消，不访问业务页面。
    private static async Task<string> RunBrowserAsync(string? exe, int id, TaskStatsAggregator stats, AppSettings settings)
    {
        var expected = exe == null ? null : FileVersionInfo.GetVersionInfo(exe).ProductVersion;
        await using var provider = new PlaywrightProvider();
        await using var processes = new ChromiumSessionManager();
        await using var runtime = new BrowserRuntimeManager(provider, new TestProcesses(processes, exe), new(1, 1));
        var worker = new TaskWorkerService(provider, stats, processes, null!, null!, settings, runtime);
        var executor = new TaskWorkerExecutor(() => worker, stats, processes, NullLogger<TaskWorkerExecutor>.Instance, runtime);
        var input = JObject.Parse("""
            {task:{url:'http://127.0.0.1:1/',sleep:'1'},os:1,cacheName:'version-test',kernelVersion:'101.0.0.2',
             isHiddenMode:true,incognito:true,isProxyMode:false,dev:{make:'Xiaomi',model:'test',osv:'13',sw:1080,sh:2400,
             dpr:3,cpu:8,ram:'8',storage:128,ua:'Mozilla/5.0 (Linux; Android 13) Chrome/142.0.0.0 Mobile Safari/537.36'}}
            """);
        input["task"]!["id"] = id;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var result = await executor.ExecuteAsync("report-" + Guid.NewGuid().ToString("N"), input, stop.Token, e =>
        {
            if (e.Message.StartsWith("Browser connected:")) stop.Cancel();
        }, provider);
        if (exe == null && worker.ActualBrowserVersion == null && result.Status == QTP.Common.Models.WorkerExecutionStatus.Failed)
            return "unknown";
        if (expected == null || worker.ActualBrowserVersion != expected || result.BrowserReclaim?.ExitConfirmed != true)
            throw new Exception($"expected={expected} actual={worker.ActualBrowserVersion} reason={result.FailureReason}");
        return expected;
    }

    private sealed class TestProcesses(ChromiumSessionManager inner, string? exe) : IBrowserProcessManager
    {
        public Task<ChromiumSession> StartChromium(string id, string ignored, string userDir, TimeSpan ttl,
            string arguments = "--incognito", string? proxyServer = null, TimeSpan? readyTimeout = null, CancellationToken token = default)
            => exe == null ? throw new FileNotFoundException("模拟启动失败")
                : inner.StartChromium(id, exe, userDir, ttl, arguments + " --no-proxy-server", null, readyTimeout, token);
        public Task CloseAsync(string id) => inner.CloseAsync(id);
        public bool TryGetSession(string id, out ChromiumSession? session) => inner.TryGetSession(id, out session);
    }
}
