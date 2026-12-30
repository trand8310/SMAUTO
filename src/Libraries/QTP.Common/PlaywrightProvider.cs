using Microsoft.Playwright;

namespace QTP.Common;

public sealed class PlaywrightProvider : IPlaywrightProvider, IAsyncDisposable
{
    private readonly ManagedPlaywrightProvider _inner;

    public static string TempDirectory =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Temp", "Playwright");

    /// <summary>
    /// 将当前进程与 Playwright Driver 的 TEMP/TMP 隔离到程序可控目录，
    /// 避免 Windows Server RDP 会话临时目录（如 AppData\Local\Temp\1）被系统回收后
    /// 导致 ConnectOverCDPAsync 持续报 mkdtemp ENOENT。
    /// </summary>
    public static string EnsureTempDirectory()
    {
        var dir = TempDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            Environment.SetEnvironmentVariable("TEMP", dir);
            Environment.SetEnvironmentVariable("TMP", dir);
        }
        catch
        {
            // 若自定义目录创建失败，至少保底确保当前系统 TEMP 目录存在
            try { Directory.CreateDirectory(Path.GetTempPath()); } catch { }
        }
        return dir;
    }

    public PlaywrightProvider() : this(CreatePlaywrightAsync) { }
    public PlaywrightProvider(Func<Task<IPlaywright>> factory) => _inner = new(factory);
    public int ActiveLeases => _inner.ActiveLeases;
    public Task<IPlaywright> GetAsync() => GetAsync(default);
    public Task<IPlaywright> GetAsync(CancellationToken token) => _inner.GetAsync(token);

    public Task<PlaywrightLease> AcquireAsync(CancellationToken token = default)
    {
        EnsureTempDirectory();
        return _inner.AcquireAsync(token);
    }

    public void Invalidate(PlaywrightLease lease) => _inner.Invalidate(lease);
    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    private static Task<IPlaywright> CreatePlaywrightAsync()
    {
        EnsureTempDirectory();
        return Playwright.CreateAsync();
    }
}
