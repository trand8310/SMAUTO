using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;
using TaskWorker.Models;

namespace TaskWorker.Diagnostics;

/// <summary>
/// 风控/浏览器环境自检结果落盘到 logs/risk-diagnostics/risk-yyyyMMdd.jsonl。
/// 仅在正式任务中记录；写入失败不影响主流程，不包含代理密码等凭据。
/// </summary>
internal static class RiskDiagnosticRecorder
{
    private static readonly object FileLock = new();

    internal static void Record(WorkerRunContext ctx, RiskChallengeSnapshot snapshot, string stage)
    {
        if (ctx.DebugSession != null) return;
        try
        {
            var args = ctx.Config.TaskArgs;
            var dev = args["dev"];
            var env = snapshot.BrowserEnv;
            var record = new JObject
            {
                ["timestamp"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"),
                ["executionId"] = ctx.Config.UniqueId,
                ["taskId"] = ctx.Config.TaskId,
                ["pv"] = ctx.PvIndex,
                ["stage"] = stage,
                ["word"] = args["wordname"]?.Value<string>() ?? ctx.Config.WordName,
                ["entryUrl"] = ctx.CurrentPageUrl ?? string.Empty,
                ["pageUrl"] = snapshot.Url,
                ["host"] = TryHost(snapshot.Url),
                ["title"] = snapshot.Title,
                ["isChallenge"] = snapshot.IsChallenge,
                ["kind"] = snapshot.Kind,
                ["evidence"] = new JArray(snapshot.Evidence),
                ["riskSdks"] = new JArray(snapshot.RiskSdks),
                ["riskScripts"] = new JArray(snapshot.RiskScripts),
                ["device"] = new JObject
                {
                    ["make"] = dev?["make"]?.Value<string>(),
                    ["model"] = dev?["model"]?.Value<string>(),
                    ["osv"] = dev?["osv"]?.Value<string>(),
                    ["sw"] = ctx.Config.ScreenWidth,
                    ["sh"] = ctx.Config.ScreenHeight,
                    ["cssW"] = ctx.Config.Sw,
                    ["cssH"] = ctx.Config.Sh,
                    ["dpr"] = ctx.Config.DeviceScale,
                    ["configuredUa"] = ctx.Config.UserAgent,
                },
                ["network"] = new JObject
                {
                    ["isProxyMode"] = args["isProxyMode"]?.Value<bool?>(),
                },
                ["browserEnv"] = env,
            };
            var dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs", "risk-diagnostics");
            Directory.CreateDirectory(dir);
            var filePath = Path.Combine(dir, $"risk-{DateTime.Now:yyyyMMdd}.jsonl");
            var line = record.ToString(Formatting.None) + Environment.NewLine;
            lock (FileLock)
            {
                File.AppendAllText(filePath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // 诊断记录失败不得影响业务。
        }
    }

    private static string TryHost(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;
}
