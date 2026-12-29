using System.Text.RegularExpressions;
using QTP.Common.Infrastructure;
using QTP.Models;

namespace MainClient.Browser;

internal sealed record KernelChoice(string? Version, string Family, string? Declared, string Reason, bool Hidden)
{
    public override string ToString() => $"UA={Family}/{Declared ?? "-"} 内核={Version ?? "-"} 选版={Reason}";
}

// 每次启动创建快照，消费者只共享轮询游标。选版过程不读写全局配置。
internal sealed class KernelSelector
{
    private static readonly Regex Chrome = new(
        @"(?:^|[\s(;])Chrome/([0-9]{1,9}(?:\.[0-9]{1,9}){0,3})(?:$|[\s;)])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly KernelSelectionMode _mode;
    private readonly string _default;
    private readonly bool _skip;
    private readonly bool _hidden;
    private readonly Version[] _pool;
    private int _cursor = -1;

    public KernelSelector(AppSettings settings, KernelCatalog catalog)
    {
        _mode = settings.KernelSelectionMode;
        _default = settings.KernelVersion;
        _skip = settings.SkipUnmatchedKernel;
        _hidden = settings.IsHiddenMode;
        if (_mode == KernelSelectionMode.Fixed)
        {
            if (catalog.Stamp(_default) == null) throw new InvalidOperationException("请先安装固定内核。");
            _pool = [Version.Parse(_default)];
            return;
        }
        if (_mode is not (KernelSelectionMode.RoundRobin or KernelSelectionMode.UserAgent))
            throw new InvalidOperationException("未知的选版模式，请重新配置。");
        _pool = settings.KernelVersions.Where(p => p.Enabled && catalog.Status(p, _hidden) == KernelStatus.Passed)
            .Select(p => Version.Parse(p.Version)).Distinct().OrderDescending().ToArray();
        if (_pool.Length == 0)
            throw new InvalidOperationException($"请在版本管理中启用内核，并通过{(_hidden ? "隐藏" : "窗口")}模式兼容性测试。");
        if (_mode == KernelSelectionMode.UserAgent && !_skip && !_pool.Any(v => v.ToString() == _default))
            throw new InvalidOperationException("默认内核须已启用并通过当前模式测试，或改选未匹配时跳过。");
    }

    public override string ToString() => $"{_mode} [{string.Join(", ", _pool.AsEnumerable())}]";

    public KernelChoice Choose(OSType os, string? ua)
    {
        ua ??= "";
        bool ios = os == OSType.IOS || ua.Contains("CriOS/", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase) || ua.Contains("iPad", StringComparison.OrdinalIgnoreCase);
        var match = !ios && os is OSType.ANDROID or OSType.PC ? Chrome.Match(ua) : Match.Empty;
        var declared = match.Success ? match.Groups[1].Value : null;
        string family = ios ? "iOS" : declared == null ? "未知" :
            ua.Contains("; wv", StringComparison.OrdinalIgnoreCase) ? "WebView" : "Chrome";
        KernelChoice Result(string? version, string reason) => new(version, family, declared, reason, _hidden);

        if (_mode == KernelSelectionMode.Fixed) return Result(_default, "固定");
        if (_mode == KernelSelectionMode.RoundRobin)
            return Result(_pool[(uint)Interlocked.Increment(ref _cursor) % _pool.Length].ToString(), "轮询");
        if (declared != null)
        {
            var exact = _pool.FirstOrDefault(v => v.ToString() == declared);
            if (exact != null) return Result(declared, "完整版本");
            if (int.TryParse(declared.Split('.')[0], out int major) && major > 0)
            {
                // 候选已按版本降序排列。距离为零时取同主版本最新补丁，等距时优先较高版本。
                var nearest = _pool.MinBy(v => Math.Abs(v.Major - major))!;
                return Result(nearest.ToString(), nearest.Major == major ? "同主版本" : "最近主版本");
            }
        }
        return _skip ? Result(null, "跳过") : Result(_default, "回退默认");
    }
}
