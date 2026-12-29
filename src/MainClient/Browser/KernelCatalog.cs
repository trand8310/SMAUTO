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

    // 默认只补齐缺失版本。明确要求重装时才允许替换完整目录。
    public void Install(string archive, string version, CancellationToken token, bool replaceInstalled = false)
    {
        if (!Valid(version)) throw new ArgumentException("内核版本无效");
        if (!replaceInstalled && Stamp(version) != null) return;
        token.ThrowIfCancellationRequested();
        var destination = Path.Combine(root, version);
        var staging = Path.Combine(root, ".install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            ZipFile.ExtractToDirectory(archive, staging);
            token.ThrowIfCancellationRequested();
            if (Inspect(staging, version) == null) throw new InvalidDataException("压缩包缺少对应版本的 chrome.exe 或 chrome.dll");
            if (!replaceInstalled && Stamp(version) != null) return;
            string? backup = null;
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(destination))
            {
                var suffix = replaceInstalled ? ".backup-" : ".incomplete-";
                backup = destination + suffix + Guid.NewGuid().ToString("N");
                Directory.Move(destination, backup);
            }
            // 移走旧目录后，必须完成发布或回滚，不能在两次移动之间响应取消。
            try { Directory.Move(staging, destination); }
            catch (Exception installError)
            {
                if (backup != null)
                {
                    try { Directory.Move(backup, destination); }
                    catch (Exception rollbackError)
                    {
                        throw new IOException($"替换失败，旧版本保留在 {backup}",
                            new AggregateException(installError, rollbackError));
                    }
                }
                throw;
            }
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    public static bool HasAssets(string appBaseDir) => HasAssetPayload(Path.Combine(appBaseDir, "assets"));

    private static bool HasAssetPayload(string directory) =>
        Directory.Exists(directory) &&
        (Directory.Exists(Path.Combine(directory, "device_fonts")) ||
         Directory.Exists(Path.Combine(directory, "device_font_catalogs")) ||
         Directory.Exists(Path.Combine(directory, "webgl")));

    // 兼容 zip 根目录直接包含 device_fonts/webgl 或外层包裹 assets/ 两种打包结构，原子替换到程序同级 assets 目录。
    public void InstallAssets(string archive, string appBaseDir, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appBaseDir));
        var destination = Path.Combine(baseDir, "assets");
        var staging = Path.Combine(baseDir, ".assets-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            ZipFile.ExtractToDirectory(archive, staging);
            token.ThrowIfCancellationRequested();
            string sourceDir;
            if (HasAssetPayload(staging))
            {
                sourceDir = staging;
            }
            else if (HasAssetPayload(Path.Combine(staging, "assets")))
            {
                sourceDir = Path.Combine(staging, "assets");
            }
            else
            {
                throw new InvalidDataException("资产压缩包缺少 device_fonts、device_font_catalogs 或 webgl 目录");
            }

            string? backup = null;
            if (Directory.Exists(destination))
            {
                backup = destination + ".backup-" + Guid.NewGuid().ToString("N");
                Directory.Move(destination, backup);
            }
            try
            {
                Directory.Move(sourceDir, destination);
            }
            catch
            {
                if (backup != null && !Directory.Exists(destination)) Directory.Move(backup, destination);
                throw;
            }
            if (backup != null && Directory.Exists(backup))
            {
                try { Directory.Delete(backup, recursive: true); } catch { }
            }
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); } catch { }
            }
        }
    }
}
