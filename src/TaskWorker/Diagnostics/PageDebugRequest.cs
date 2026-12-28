using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using TaskWorker.Models;

namespace TaskWorker.Diagnostics;

public enum PageDebugMode { Open, Strategy, FullFlow }
public enum SampleSite { BaiduB2B, Ali1688 }

/// <summary>只能由显式调试入口创建，远程任务参数不能开启调试。</summary>
public sealed record PageDebugRequest(PageDebugMode Mode, string Url, SampleSite Site, string KernelVersion,
    int HoldSeconds = 30, bool ShowBrowser = true)
{
    public static string ValidateUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) ||
            (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) || url.UserInfo.Length != 0)
            throw new ArgumentException("请输入不含账号密码的 HTTP 或 HTTPS 地址。");
        return url.AbsoluteUri;
    }

    internal JObject BuildArguments(FlowFixture? fixture)
    {
        if (!Enum.IsDefined(Mode) || !Enum.IsDefined(Site) || HoldSeconds is < 0 or > 600)
            throw new ArgumentException("无效的调试参数。");
        if (!Version.TryParse(KernelVersion, out _))
            throw new ArgumentException("请在信息页选择已安装的浏览器内核。");
        var url = Mode switch
        {
            PageDebugMode.Open => ValidateUrl(Url),
            PageDebugMode.Strategy => fixture!.LandingUrl,
            PageDebugMode.FullFlow => fixture!.EntryUrl,
            _ => throw new ArgumentOutOfRangeException()
        };
        // 独立的测试设备，不消耗正式任务的设备数据。
        var device = new JObject
        {
            ["make"] = "Xiaomi", ["model"] = "23117RK66C", ["sw"] = 1080, ["sh"] = 2400, ["dpr"] = 3,
            ["osv"] = "16", ["cpu"] = 8, ["ram"] = "8", ["storage"] = 128, ["full_version"] = KernelVersion,
            ["ua"] = $"Mozilla/5.0 (Linux; Android 16; 23117RK66C Build/TEST) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{KernelVersion} Mobile Safari/537.36"
        };
        if (!DeviceValidation.TryPrepare(device, 1, out var reason, out _)) throw new InvalidOperationException(reason);
        return new JObject
        {
            ["task"] = new JObject { ["id"] = -1, ["url"] = url, ["sleep"] = "8", ["click_rate"] = 0 },
            ["dev"] = device, ["os"] = 1, ["kernelVersion"] = KernelVersion, ["cacheName"] = "page-debug",
            ["isProxyMode"] = false, ["isHiddenMode"] = !ShowBrowser, ["incognito"] = true,
            ["pageLoadingTimeout"] = 30, ["pageloadedDelay"] = "1", ["totalPV"] = 1,
            ["processIndex"] = 0, ["notTriggerDownload"] = true, ["scaleX"] = 1, ["scaleY"] = 1
        };
    }
}

internal sealed class PageDebugSession(PageDebugRequest request)
{
    private readonly FlowFixture? _fixture = request.Mode == PageDebugMode.Open
        ? null : new FlowFixture(request.Site == SampleSite.BaiduB2B ? 0 : 1);
    internal PageDebugMode Mode => request.Mode;
    internal JObject BuildArguments() => request.BuildArguments(_fixture);

    internal async Task PrepareAsync(WorkerRunContext ctx, CancellationToken token)
    {
        if (_fixture == null) return;
        await ctx.Context!.RouteAsync("**/*", _fixture.RouteAsync).WaitAsync(token);
        ctx.Operator.Log($"本地模拟页面已启用，所有页面请求由本地响应。站点 {_fixture.Site}");
    }

    internal async Task<bool> FinishAsync(WorkerRunContext ctx, bool success, CancellationToken token)
    {
        if (_fixture != null)
        {
            ctx.Operator.Log($"本地页面请求次数  入口 {_fixture.EntryHits}  列表 {_fixture.LandingHits}  详情 {_fixture.DetailHits}");
            if (_fixture.LandingHits == 0 || _fixture.DetailHits == 0 ||
                (Mode == PageDebugMode.FullFlow && _fixture.EntryHits == 0) ||
                !ctx.ActionRecords.Any(a => a.Intent == "Navigate" && a.Succeeded &&
                    a.AfterUrl.StartsWith(_fixture.DetailUrl, StringComparison.Ordinal)))
            {
                ctx.LastFailureReason ??= "未确认本地详情页跳转";
                success = false;
            }
        }
        if (request.HoldSeconds > 0 && ctx.Page is { IsClosed: false })
        {
            ctx.Operator.Log($"保留窗口 {request.HoldSeconds} 秒，可随时停止。");
            await Task.Delay(TimeSpan.FromSeconds(request.HoldSeconds), token);
        }
        return success;
    }
}
