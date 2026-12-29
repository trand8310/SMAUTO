using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QTP.Common;
using QTP.Common.Models;
using System.Text;

namespace TaskWorker.Diagnostics;

/// <summary>
/// 非成功执行的结构化记录：仅写日志，不影响业务流程。
/// 记录最终结果(WorkerExecutionFinished 之后)的状态、失败分类、原始原因、浏览器停止原因及广告/点击计数，
/// 便于测试后按类别统计并有针对性地完善。时间戳与文件名统一使用中国标准时间(UTC+8)。
/// </summary>
internal static class FailureDiagnosticRecorder
{
    private static readonly object FileLock = new();

    internal static void Record(string executionId, JObject? taskArgs, WorkerExecutionResult result)
    {
        if (result.Status == WorkerExecutionStatus.Succeeded) return;
        try
        {
            var args = taskArgs ?? new JObject();
            var dev = args["dev"];
            var record = new JObject
            {
                ["timestamp"] = DiagnosticClock.Timestamp,
                ["executionId"] = executionId,
                ["taskId"] = args.SelectToken("task.id")?.ToString() ?? string.Empty,
                ["taskUrl"] = args.SelectToken("task.url")?.ToString() ?? string.Empty,
                ["status"] = result.Status.ToString(),
                ["failureCategory"] = Classify(result),
                ["failureReason"] = result.FailureReason ?? string.Empty,
                ["browserStopKind"] = result.BrowserStopKind?.ToString(),
                ["proxyFailureKind"] = result.ProxyFailure?.ToString(),
                ["exitConfirmed"] = result.BrowserReclaim?.ExitConfirmed,
                ["clicked"] = result.PageTriggerClick,
                ["clickRequested"] = result.ClickRequested,
                ["ads"] = result.PageAdsCount,
                ["adPages"] = result.AdPages,
                ["noAdPages"] = result.NoAdPages,
                ["adClickFailedPages"] = result.AdClickFailedPages,
                ["completedPvs"] = result.CompletedPvs,
                ["completedClickPvs"] = result.CompletedClickPvs,
                ["totalPV"] = int.TryParse(args.SelectToken("totalPV")?.ToString(), out var totalPv) ? totalPv : (int?)null,
                ["os"] = args["os"]?.ToString(),
                ["kernelVersion"] = args.SelectToken("kernelVersion")?.ToString(),
                ["isProxyMode"] = args["isProxyMode"]?.Value<bool?>(),
                ["device"] = new JObject
                {
                    ["make"] = dev?["make"]?.ToString(),
                    ["model"] = dev?["model"]?.ToString(),
                    ["osv"] = dev?["osv"]?.ToString(),
                },
                ["actionLogPath"] = result.ActionLogPath,
            };

            var dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs", "failure-cases");
            Directory.CreateDirectory(dir);
            var filePath = Path.Combine(dir, $"failure-{DiagnosticClock.DateStamp}.jsonl");
            var line = record.ToString(Formatting.None) + Environment.NewLine;
            lock (FileLock)
            {
                File.AppendAllText(filePath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // 诊断记录失败不得影响业务执行结果。
        }
    }

    /// <summary>把原始失败原因归入可统计的类别；保留 failureReason 原文用于定位。</summary>
    internal static string Classify(WorkerExecutionResult result)
    {
        if (result.Status == WorkerExecutionStatus.Canceled) return "Canceled";
        var reason = result.FailureReason ?? string.Empty;
        if (result.ProxyFailure != null || reason.Contains("Proxy ", StringComparison.OrdinalIgnoreCase)) return "Proxy";
        if (reason.StartsWith("Login required", StringComparison.OrdinalIgnoreCase)) return "LoginBoundary";
        if (reason.Contains("verification", StringComparison.OrdinalIgnoreCase) || reason.Contains("风控", StringComparison.OrdinalIgnoreCase))
            return "VerificationGate";
        if (reason.Contains("ErrAborted", StringComparison.OrdinalIgnoreCase) || reason.Contains("net::ERR_", StringComparison.OrdinalIgnoreCase))
            return "EntryNavigationNetwork";
        if (reason.Contains("HTTP ", StringComparison.OrdinalIgnoreCase)) return "HttpError";
        if (result.BrowserStopKind is { } stop && stop != BrowserStopKind.Completed) return stop.ToString();
        return "Other";
    }
}
