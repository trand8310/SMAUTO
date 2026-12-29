using System.IO.Compression;
using QTP.Common.Infrastructure;

namespace MainClient.Browser;

internal enum KernelStatus { Missing, Untested, Passed, Failed }

internal sealed class KernelCatalog(string root)
{
    public static bool Valid(string? value) =>
        Version.TryParse(value, out var v) && v.Major > 0 && v.Revision >= 0 && v.ToString() == value;

    public string[] List(AppSettings settings, IEnumerable<string> remote)
    {
        var local = Directory.Exists(root)
            ? Directory.EnumerateDirectories(root).Select(Path.GetFileName).OfType<string>()
            : Enumerable.Empty<string>();
        return local.Concat(remote).Concat(settings.KernelVersions.Select(p => p.Version))
            .Append(settings.KernelVersion).Where(Valid).Distinct().OrderByDescending(Version.Parse).ToArray();
    }

    public string? Stamp(string version) =>
        Valid(version) ? Inspect(Path.Combine(root, version), version) : null;

    private static string? Inspect(string directory, string version)
    {
        var exe = new FileInfo(Path.Combine(directory, "chrome.exe"));
        var dll = new FileInfo(Path.Combine(directory, version, "chrome.dll"));
        if (!exe.Exists || !dll.Exists || exe.Length == 0 || dll.Length == 0) return null;
        return $"v1-{exe.Length}-{exe.LastWriteTimeUtc.Ticks}-{dll.Length}-{dll.LastWriteTimeUtc.Ticks}";
    }

    public KernelStatus Status(KernelProfile profile, bool hidden)
    {
        var stamp = Stamp(profile.Version);
        if (stamp == null) return KernelStatus.Missing;
        string check = hidden ? profile.HeadlessCheck : profile.WindowedCheck;
        if (check == stamp) return KernelStatus.Passed;
        return check == "!" + stamp ? KernelStatus.Failed : KernelStatus.Untested;
    }

    // 在同一卷解压校验后再发布。保留损坏目录，不合并新旧文件。
    public void Install(string archive, string version, CancellationToken token)
    {
        if (!Valid(version)) throw new ArgumentException("内核版本无效");
        if (Stamp(version) != null) return;
        token.ThrowIfCancellationRequested();
        var destination = Path.Combine(root, version);
        var staging = Path.Combine(root, ".install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            ZipFile.ExtractToDirectory(archive, staging);
            token.ThrowIfCancellationRequested();
            if (Inspect(staging, version) == null) throw new InvalidDataException("压缩包缺少对应版本的 chrome.exe 或 chrome.dll");
            if (Stamp(version) != null) return;
            string? backup = null;
            if (Directory.Exists(destination))
            {
                backup = destination + ".incomplete-" + Guid.NewGuid().ToString("N");
                Directory.Move(destination, backup);
            }
            try { Directory.Move(staging, destination); }
            catch
            {
                if (backup != null && !Directory.Exists(destination)) Directory.Move(backup, destination);
                throw;
            }
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }
}
