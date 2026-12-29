using System.Globalization;

namespace TaskWorker.Diagnostics;

/// <summary>
/// 诊断记录统一使用中国标准时间(UTC+8)，不依赖运行机器的操作系统时区。
/// 浏览器侧由内核启动参数 --time-zone=Asia/Shanghai 保证；诊断日志的文件名与时间戳也用北京时间，
/// 避免在东八区以外的机器上测试时出现跨日文件与时间线错位。
/// </summary>
internal static class DiagnosticClock
{
    private static readonly TimeZoneInfo China = ResolveChinaTimeZone();

    internal static DateTimeOffset Now => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, China);

    internal static string Timestamp => Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);

    internal static string DateStamp => Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private static TimeZoneInfo ResolveChinaTimeZone()
    {
        foreach (var id in new[] { "China Standard Time", "Asia/Shanghai", "Asia/Chongqing" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("China Standard Time (UTC+08:00)", TimeSpan.FromHours(8),
            "China Standard Time", "China Standard Time");
    }
}
