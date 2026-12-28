using System.Reflection;
using System.Text.Json;
using Microsoft.Playwright;
using HumanTouchP3.Input;
using TaskWorker;
using TaskWorker.Models;
using QTP.Common.Infrastructure;
using QTP.Common;
using QTP.Common.Models;

int checks = 0;
if (args.Contains("--debug-page-fixtures"))
{
    await PageDebugChecks.RunBrowserAsync(args[0]);
    return;
}
if (args.Contains("--full-page-flow") || args.Contains("--live-entry-flow"))
{
    await FullPageFlowDiagnostics.RunAsync(args);
    return;
}
if (args.Contains("--startup-diagnostic"))
{
    await StartupDiagnostics.RunAsync(args);
    return;
}
void Check(bool ok, string name) { if (!ok) throw new Exception(name); Console.WriteLine($"PASS {name}"); Interlocked.Increment(ref checks); }
{
    await PageDebugChecks.RunAsync(Check);
    var classify = typeof(TaskWorker.LandingPolicy.BaiduSJHLandingPageStrategy).GetMethod("ClassifyTitle", BindingFlags.Static | BindingFlags.NonPublic)!;
    string Kind(string title) => classify.Invoke(null, new object[] { title })!.ToString()!;
    Check(Kind(" 百度健康季 ") == "HealthSeason" && Kind("百度健康季助手") == "Assistant" &&
        Kind("咨询助手") == "Assistant" && Kind("其他页面") == "Other" && Kind("") == "Other",
        "健康季精确匹配，助手标题优先，其他标题不进入健康季流程");
}
if (args.Contains("--sjh-filter"))
{
    await MovementBrowserChecks.RunAsync(args[0], Check, headed: true, filterOnly: true);
    Console.WriteLine($"All {checks} SJH filter checks passed.");
    return;
}
if (args.Contains("--device-large-messages"))
{
    await DeviceLargeMessageChecks.RunAsync(Check);
    await DeviceLargeMessageChecks.RunAsync(Check, requiredStartupResponse: true);
    Console.WriteLine($"All {checks} large CDP message checks passed.");
    return;
}
if (args.Contains("--target-controller-baseline"))
{
    await DeviceTargetFailureChecks.Run(Check, args[1]);
    return;
}
V3Checks.Run(Check);
await DeviceTargetFailureChecks.Run(Check);
await DeviceLargeMessageChecks.RunAsync(Check);
await DeviceLargeMessageChecks.RunAsync(Check, requiredStartupResponse: true);
await ProxyFailureChecks.Run(Check);
await PageActionChecks.Run(Check);
async Task Throws<T>(Func<Task> work, string name) where T : Exception
{
    try { await work(); } catch (T) { Check(true, name); return; }
    throw new Exception(name);
}
var page = Stub.Create<IPage>();
var other = Stub.Create<IPage>();
var cdp = Stub.Create<ICDPSession>();
var sent = Stub.Of(cdp);
await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => CdpTouchRuntime.InitializeAsync(page, cdp, 6)));
Check(sent.Commands.Count(x => x == "Emulation.setTouchEmulationEnabled") == 1, "并发初始化只配置一次");
await Throws<InvalidOperationException>(() => CdpTouchRuntime.InitializeAsync(other, cdp), "拒绝错误页面与会话配对");

// Slider drag participates in the same per-session input lock and rejects stale pages.
{
    var dragHuman = new HumanTouchOperator();
    using (await HumanInputCoordinator.AcquireAsync(dragHuman.Session, CancellationToken.None))
    using (var cancelDrag = new CancellationTokenSource(50))
        await Throws<OperationCanceledException>(() => TaskWorker.TouchDragHelper.DragSliderAsync(
            page, cdp, "#handle", "#track", dragHuman, cancelDrag.Token), "滑块拖动排队可取消且不绕过会话输入锁");
    dragHuman.Engine.IsActivePage = _ => false;
    Check(!await TaskWorker.TouchDragHelper.DragSliderAsync(page, cdp, "#handle", "#track", dragHuman), "页面绑定变化时拒绝滑块触摸");
    Check(sent.TouchTypes.Count == 0, "取消或失效页面未派发滑块触摸");
}

// A replacement CDP session on the same page invalidates input through the old binding.
{
    var replacement = Stub.Create<ICDPSession>();
    var bindingEngine = new HumanTouchEngine { IsActiveBinding = (p, session) => ReferenceEquals(p, page) && ReferenceEquals(session, replacement) };
    Check(!await bindingEngine.TapAtAsync(page, cdp, 50, 50), "同页面 CDP 会话替换后拒绝旧会话点击");
    Check(await bindingEngine.SwipeAsync(page, cdp, new HumanTouchRequest()) == null, "同页面 CDP 会话替换后拒绝旧会话滑动");
    Check(sent.TouchTypes.Count == 0, "旧页面绑定没有派发触摸");
    bool active = true;
    bindingEngine.IsActiveBinding = (_, _) => active;
    Task<bool> pendingBindingTap;
    using (await HumanInputCoordinator.AcquireAsync(bindingEngine.Session, CancellationToken.None))
    {
        pendingBindingTap = bindingEngine.TapAtAsync(page, cdp, 50, 50);
        active = false;
    }
    Check(!await pendingBindingTap && sent.TouchTypes.Count == 0, "输入排队期间 CDP 绑定变化不会派发触摸");
}

// Queueing does not consume the tap execution budget, and remains cancellable.
{
    var diagnosticEngine = new HumanTouchEngine();
    var diagnosticTarget = Stub.Create<IElementHandle>();
    var diagnosticLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
    using (var heldInput = await HumanInputCoordinator.AcquireAsync(diagnosticEngine.Session, CancellationToken.None))
    {
        using var queueCancel = new CancellationTokenSource();
        var queued = diagnosticEngine.TapAsync(page, cdp, diagnosticTarget,
            timeout: 50, log: diagnosticLogs.Enqueue, cancellationToken: queueCancel.Token);
        await Task.Delay(150);
        Check(!queued.IsCompleted, "输入排队不消耗 Tap 执行预算");
        queueCancel.Cancel();
        await Throws<OperationCanceledException>(() => queued, "Tap 排队可被上层取消");
        using var upstreamCancellation = new CancellationTokenSource();
        upstreamCancellation.CancelAfter(50);
        await Throws<OperationCanceledException>(() => diagnosticEngine.TapAsync(page, cdp, diagnosticTarget,
            timeout: 5000, log: diagnosticLogs.Enqueue, cancellationToken: upstreamCancellation.Token),
            "Tap 上层取消仍传播取消");
        Check(sent.TouchTypes.Count == 0, "取消等待输入锁时不派发触摸");
    }
    using var releasedInput = await HumanInputCoordinator.AcquireAsync(diagnosticEngine.Session, CancellationToken.None);
    Check(true, "取消诊断后输入锁仍可正常获取");
}

// A command abandoned while in flight must never be followed by new session input.
{
    var delayedCdp = Stub.Create<ICDPSession>();
    var delayedStub = Stub.Of(delayedCdp);
    var pendingTouch = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
    delayedStub.PendingTouch = pendingTouch;
    using var cancel = new CancellationTokenSource(50);
    await Throws<OperationCanceledException>(() => new CdpTouchDispatcher().DispatchAsync(delayedCdp,
        new[] { new TouchSample { Point = new(10, 10) } }, new GesturePlan(), new(), cancel.Token),
        "未完成触摸命令取消时传播取消");
    pendingTouch.SetResult(null);
    await Throws<InvalidOperationException>(() => CdpTouchRuntime.AcquireAsync(delayedCdp),
        "迟到触摸命令的会话拒绝后续输入");
    var timeoutCdp = Stub.Create<ICDPSession>();
    var timedOutTouch = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
    Stub.Of(timeoutCdp).PendingTouch = timedOutTouch;
    await Throws<InvalidOperationException>(() => new CdpTouchDispatcher().DispatchAsync(timeoutCdp,
        new[] { new TouchSample { Point = new(10, 10) } }, new GesturePlan(), new()),
        "触摸命令超时明确报告输入状态未知");
    timedOutTouch.SetResult(null);
    await Throws<InvalidOperationException>(() => CdpTouchRuntime.AcquireAsync(timeoutCdp),
        "超时命令迟到后会话仍禁止输入");
}

// Recovery is allowed only after the delayed move completes, touchCancel succeeds and the page remains healthy.
{
    async Task CheckSwipeRecovery(string scenario)
    {
        var session = Stub.Create<ICDPSession>();
        var stub = Stub.Of(session);
        stub.PendingTouchType = "touchMove";
        stub.PendingTouch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = stub.PendingTouch;
        bool binding = true;
        if (scenario == "release") stub.FailTouch = "touchCancel";
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var samplesForRecovery = new[] { new TouchSample { Point = new(10, 10) }, new TouchSample { Point = new(10, 20) } };
        using var cancel = new CancellationTokenSource();
        using var lease = await CdpTouchRuntime.AcquireAsync(session);
        var task = new CdpTouchDispatcher().DispatchWithinLeaseAsync(session, samplesForRecovery, new GesturePlan(), new(),
            cancel.Token, () => binding, _ => Task.FromResult(scenario != "health"), logs.Enqueue);
        if (scenario != "never" && scenario != "cancel")
            _ = Task.Run(async () => { await Task.Delay(scenario == "cancel-drained" ? 250 : 5200); if (scenario == "binding") binding = false; delayed.TrySetResult(null); });
        if (scenario == "cancel" || scenario == "cancel-drained")
            _ = Task.Run(async () => { await Task.Delay(scenario == "cancel-drained" ? 150 : 5200); cancel.Cancel(); });
        if (scenario == "success")
        {
            Check(!await task && !CdpTouchRuntime.IsInvalid(session), "迟到的滑动命令完成并清理触点后可安全跳过");
            Check(stub.TouchTypes.SequenceEqual(new[] { "touchStart", "touchMove", "touchCancel" }), "恢复只取消触点不重放滑动");
            Check(logs.Any(x => x.Contains("type=touchMove") && x.Contains("timeout")), "触屏超时诊断包含命令类型");
        }
        else if (scenario == "cancel")
        {
            await Throws<OperationCanceledException>(() => task, "恢复期间上游取消立即传播");
            Check(CdpTouchRuntime.IsInvalid(session), "恢复期间取消保留会话失效状态");
        }
        else if (scenario == "cancel-drained")
        {
            await Throws<OperationCanceledException>(() => task, "局部取消在安全清理后仍向上传播");
            Check(!CdpTouchRuntime.IsInvalid(session) && stub.TouchTypes.SequenceEqual(new[] { "touchStart", "touchMove", "touchCancel" }),
                "取消的滑动完成排空且清理成功后不误使会话失效");
        }
        else
        {
            await Throws<InvalidOperationException>(() => task, $"{scenario} 时滑动恢复失败");
            Check(CdpTouchRuntime.IsInvalid(session), $"{scenario} 时禁止后续输入");
        }
    }
    await Task.WhenAll(CheckSwipeRecovery("success"), CheckSwipeRecovery("health"), CheckSwipeRecovery("binding"), CheckSwipeRecovery("release"), CheckSwipeRecovery("never"), CheckSwipeRecovery("cancel"), CheckSwipeRecovery("cancel-drained"));
}

var dispatcher = new CdpTouchDispatcher();
var samples = new[] { new TouchSample { Point = new(30, 40), RadiusX = 3, RadiusY = 3, Force = .5 } };
var plan = new GesturePlan { StartHoldMs = 40 };
await Task.WhenAll(dispatcher.DispatchAsync(cdp, samples, plan, new()), dispatcher.DispatchAsync(cdp, samples, plan, new()));
Check(sent.TouchTypes.SequenceEqual(new[] { "touchStart", "touchEnd", "touchStart", "touchEnd" }), "并发手势按完整接触串行执行");
sent.TouchTypes.Clear();
{
    bool bindingActive = true;
    sent.OnTouch = type => { if (type == "touchStart") bindingActive = false; };
    await Throws<OperationCanceledException>(() => dispatcher.DispatchAsync(cdp, samples, plan, new(),
        bindingValid: () => bindingActive), "触摸期间绑定变化取消输入");
    Check(sent.TouchTypes.SequenceEqual(new[] { "touchStart", "touchCancel" }), "绑定变化后取消触点且不继续派发");
    sent.OnTouch = null;
    sent.TouchTypes.Clear();
}

using (var cancel = new CancellationTokenSource())
{
    sent.OnTouch = t => { if (t == "touchStart") cancel.Cancel(); };
    await Throws<OperationCanceledException>(() => dispatcher.DispatchAsync(cdp, samples, plan, new(), cancel.Token), "按下后取消向上层传播");
    Check(sent.TouchTypes.SequenceEqual(new[] { "touchStart", "touchCancel" }), "取消后释放触点");
    sent.OnTouch = null;
    sent.TouchTypes.Clear();
    await Throws<OperationCanceledException>(() => dispatcher.DispatchAsync(cdp, samples, plan, new(), cancel.Token), "提前取消不发送输入");
    Check(sent.TouchTypes.Count == 0, "提前取消没有残留接触");
}
var failed = Stub.Create<ICDPSession>();
Stub.Of(failed).FailTouch = "touchStart";
await Throws<InvalidOperationException>(() => dispatcher.DispatchAsync(failed, samples, plan, new()), "按下失败向上层传播");
Check(Stub.Of(failed).TouchTypes.SequenceEqual(new[] { "touchStart", "touchCancel" }), "按下发送失败仍尝试清理");
var badRelease = Stub.Create<ICDPSession>();
Stub.Of(badRelease).FailTouch = "touchEnd";
await Throws<InvalidOperationException>(() => dispatcher.DispatchAsync(badRelease, samples, plan, new()), "释放触点失败不能报告执行成功");
await Throws<InvalidOperationException>(() => dispatcher.DispatchAsync(badRelease, samples, plan, new()), "释放失败的会话禁止继续输入");
var browserContext = Stub.Create<IBrowserContext>();
Stub.Of(browserContext).NewSession = () => Task.FromResult(Stub.Create<ICDPSession>());
await using (var manager = new CDPSessionManager(browserContext))
{
    var all = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => manager.GetOrCreateSessionAsync(page)));
    Check(all.All(x => ReferenceEquals(x, all[0])) && Stub.Of(browserContext).SessionCreates == 1, "同页并发共享一个会话");
    var first = all[0];
    await first.DetachAsync();
    Check(manager.Count == 0, "CDP关闭后移除缓存");
    var next = await manager.GetOrCreateSessionAsync(page);
    Check(!ReferenceEquals(first, next), "关闭后创建新会话");
    var ctx = new WorkerRunContext(new TaskConfig { LinkedCts = new() });
    ctx.SetActivePage(page, next);
    Check(ReferenceEquals(ctx.ActivePage!.Page, page) && ReferenceEquals(ctx.ActivePage.Session, next), "页面与会话整体发布");
    Stub.Of(page).Raise("Close", page);
    Check(manager.Count == 0, "页面关闭也移除对应缓存");
    await manager.DisposeAsync();
    Check(Stub.Of(next).Detaches == 1, "管理器显式分离存活会话");
    await Throws<ObjectDisposedException>(() => manager.GetOrCreateSessionAsync(page), "释放后禁止访问");
}
var pending = new TaskCompletionSource<ICDPSession>(TaskCreationOptions.RunContinuationsAsynchronously);
var delayed = Stub.Create<IBrowserContext>();
Stub.Of(delayed).NewSession = () => pending.Task;
var delayedManager = new CDPSessionManager(delayed);
var creating = delayedManager.GetOrCreateSessionAsync(other);
var disposing = delayedManager.DisposeAsync().AsTask();
Check(!disposing.IsCompleted, "释放等待正在创建的会话");
var delayedSession = Stub.Create<ICDPSession>();
pending.SetResult(delayedSession);
await disposing;
await Throws<ObjectDisposedException>(async () => await creating, "创建过程中释放不返回失效会话");
Check(Stub.Of(delayedSession).Detaches == 1, "创建完成的迟到会话也被分离");

var downloadPage = Stub.Create<IPage>();
var downloadContext = Stub.Create<IBrowserContext>();
Stub.Of(downloadContext).NewSession = () => Task.FromResult(Stub.Create<ICDPSession>());
await using (var manager = new CDPSessionManager(downloadContext))
using (var cancellation = new CancellationTokenSource())
{
    var ctx = new WorkerRunContext(new() { LinkedCts = cancellation, MaxTouchPoints = 5, Sw = 400, Sh = 800, DeviceScale = 1, Os = 1 }) { CdpManager = manager };
    var worker = new TaskWorkerService(null!, null!, null!, null!, null!, new AppSettings());
    var init = typeof(TaskWorkerService).GetMethod("InitPageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    Task Init() => (Task)init.Invoke(worker, new object[] { ctx, downloadPage, cancellation.Token })!;
    await Task.WhenAll(Init(), Init(), Init());
    Check(Stub.Of(downloadPage).SubscriberCount("Download") == 1, "页面重复初始化只注册一个下载监听");
    Stub.Of(downloadPage).Raise("Download", Stub.Create<IDownload>());
    Check(ctx.TriggerDownloadSign == 0, "入口就绪前下载仅诊断，不计入业务下载");
    ctx.EnableBusinessDownloads();
    Stub.Of(downloadPage).Raise("Download", Stub.Create<IDownload>());
    Check(ctx.TriggerDownloadSign == 1, "单次下载计数一次");
    Stub.Of(downloadPage).Raise("Download", Stub.Create<IDownload>());
    Check(ctx.TriggerDownloadSign == 2, "不同下载各计数一次");
    ctx.ResetPerPvState();
    Stub.Of(downloadPage).Raise("Download", Stub.Create<IDownload>());
    Check(ctx.TriggerDownloadSign == 0 && !ctx.BusinessDownloadsEnabled, "新PV重新禁用业务下载计数");
}

if (args.Length > 0)
{
    if (args.Contains("--movement")) await MovementBrowserChecks.RunAsync(args[0], Check, args.Contains("--headed"));
    else if (args.Contains("--dom-only")) await DomBrowserChecks.RunAsync(args[0], Check);
    else
    await BrowserChecks.RunAsync(args[0], Check, args.Contains("--raw-touch"));
}
Console.WriteLine($"All {checks} checks passed.");

public class Stub : DispatchProxy
{
    private int _windowWidth = 500, _windowHeight = 928;
    public List<string> Commands = new();
    public List<string> TouchTypes = new();
    public Action<string>? OnTouch;
    public string? FailTouch;
    public TaskCompletionSource<JsonElement?>? PendingTouch;
    public string PendingTouchType = "touchStart";
    public object DisplayMetrics = new { width = 400, height = 800, availWidth = 400, availHeight = 744, dpr = 1 };
    public Func<Task<ICDPSession>>? NewSession;
    public int SessionCreates, Detaches;
    private readonly Dictionary<string, Delegate?> _events = new();
    public int SubscriberCount(string name) => _events.GetValueOrDefault(name)?.GetInvocationList().Length ?? 0;
    public void Raise(string name, object value) => _events.GetValueOrDefault(name)?.DynamicInvoke(this, value);
    public static T Create<T>() where T : class => Create<T, Stub>();
    public static Stub Of(object obj) => (Stub)obj;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var name = method!.Name;
        if (name.StartsWith("add_") || name.StartsWith("remove_"))
        {
            var key = name[(name.StartsWith("add_") ? 4 : 7)..];
            _events.TryGetValue(key, out var old);
            _events[key] = name.StartsWith("add_") ? Delegate.Combine(old, (Delegate)args![0]!) : Delegate.Remove(old, (Delegate)args![0]!);
            return null;
        }
        if (name == "get_Pages") return Array.Empty<IPage>();
        if (name == "get_IsClosed") return false;
        if (name == "NewCDPSessionAsync") { SessionCreates++; return NewSession!(); }
        if (name == "DetachAsync")
        {
            Detaches++;
            if (_events.TryGetValue("Close", out var handler)) handler?.DynamicInvoke(this, this);
            return Task.CompletedTask;
        }
        if (name == "SendAsync")
        {
            string command = (string)args![0]!;
            Commands.Add(command);
            if (command == "Browser.getWindowForTarget")
                return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new { windowId = 1 }));
            if (command == "Browser.setWindowBounds")
            {
                var parameters = JsonSerializer.SerializeToElement(args[1]);
                var bounds = parameters.GetProperty("bounds");
                if (bounds.TryGetProperty("width", out var width)) _windowWidth = width.GetInt32();
                if (bounds.TryGetProperty("height", out var height)) _windowHeight = height.GetInt32();
            }
            if (command == "Browser.getWindowBounds")
                return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new { bounds = new { width = _windowWidth, height = _windowHeight } }));
            if (command == "Runtime.evaluate" && ((Dictionary<string, object>)args[1]!)["expression"].ToString()!.StartsWith("({width:screen.width"))
                return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new { result = new { value = DisplayMetrics } }));
            if (command == "Input.dispatchTouchEvent")
            {
                var type = (string)((Dictionary<string, object>)args[1]!)["type"];
                TouchTypes.Add(type); OnTouch?.Invoke(type);
                if (type == PendingTouchType && PendingTouch != null) return PendingTouch.Task;
                if (type == FailTouch) return Task.FromException<JsonElement?>(new InvalidOperationException("send failed"));
            }
            return Task.FromResult<JsonElement?>(null);
        }
        if (method.ReturnType == typeof(Task)) return Task.CompletedTask;
        if (method.ReturnType == typeof(bool)) return false;
        return null;
    }
}
