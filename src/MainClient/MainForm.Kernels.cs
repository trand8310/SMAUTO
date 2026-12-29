using MainClient.Browser;
using MainClient.UiTask;
using Microsoft.Extensions.Logging;
using QTP.Common.Infrastructure;
using TaskWorker.Diagnostics;

namespace MainClient;

public partial class MainForm
{
    private readonly KernelCatalog _kernelCatalog = new(Path.Combine(AppContext.BaseDirectory, "File", "chrome-win"));
    private readonly KernelStatistics _kernelStatistics = new();
    private string[] _remoteKernels = [];
    private KernelSelector _kernelSelector = null!;
    private CancellationTokenSource? _kernelCancellation;

    private async Task<string[]> FetchKernelsAsync(CancellationToken token)
    {
        var response = await _fileUpdater.GetBrowserVersionListAsync(_appSettings.TaskApiUrl, token);
        token.ThrowIfCancellationRequested();
        if (response is not { Success: true, Data: not null })
            throw new IOException("获取服务器版本失败，保留已有列表。");
        return response.Data.Where(KernelCatalog.Valid).Distinct().ToArray();
    }

    public async Task InitBrowserVersionListAsync()
    {
        try
        {
            var versions = await FetchKernelsAsync(CancellationToken.None);
            this.InvokeOnUiThreadIfRequired(() =>
            {
                _remoteKernels = versions;
                InitKernelVersion();
            });
        }
        catch (Exception ex) { _logger.LogWarning(ex, "获取服务器内核列表失败"); }
    }

    public void InitKernelVersion()
    {
        try
        {
            var versions = _kernelCatalog.List(_appSettings, _remoteKernels);
            if (string.IsNullOrWhiteSpace(_appSettings.KernelVersion))
                _appSettings.KernelVersion = versions.FirstOrDefault(v => _kernelCatalog.Stamp(v) != null)
                    ?? versions.FirstOrDefault() ?? "";
            comboBox_KernelVersion.Items.Clear();
            comboBox_KernelVersion.Items.AddRange(versions);
            comboBox_KernelVersion.SelectedItem = _appSettings.KernelVersion;
            UpdateKernelControls();
            button6.Text = _appSettings.KernelSelectionMode switch
            {
                KernelSelectionMode.UserAgent => "版本管理 · UA",
                KernelSelectionMode.RoundRobin => "版本管理 · 轮询",
                _ => "版本管理"
            };
            RefreshDebugKernels();
        }
        catch (Exception ex) { _logger.LogError(ex, "读取本地内核失败"); }
    }

    private bool _startingRunner;

    private void UpdateKernelControls()
    {
        var idle = !_startingRunner && _uiRunner?.State is not (RunnerState.Running or RunnerState.Stopping);
        comboBox_KernelVersion.Enabled = idle && _appSettings.KernelSelectionMode == KernelSelectionMode.Fixed;
        checkBox_IsHiddenMode.Enabled = idle;
    }

    private async Task<bool> PrepareKernelsAsync()
    {
        using var cts = new CancellationTokenSource();
        _kernelCancellation = cts;
        try
        {
            var version = _appSettings.KernelVersion;
            if (_appSettings.KernelSelectionMode == KernelSelectionMode.Fixed && _kernelCatalog.Stamp(version) == null)
            {
                if (!KernelCatalog.Valid(version)) throw new InvalidOperationException("请在版本管理中选择有效内核。");
                await DownloadBrowserAsync(version, cts.Token);
                RefreshDebugKernels();
            }
            if (_closingStarted) return false;
            _kernelSelector = new KernelSelector(_appSettings, _kernelCatalog);
            LogWriteLine($"本轮内核 {_kernelSelector}，隐藏模式={_appSettings.IsHiddenMode}");
            if (_appSettings.KernelSelectionMode != KernelSelectionMode.Fixed)
                foreach (var p in _appSettings.KernelVersions.Where(p => p.Enabled &&
                             _kernelCatalog.Status(p, _appSettings.IsHiddenMode) != KernelStatus.Passed))
                    LogWriteLine($"本轮排除未安装或未通过测试的内核 {p.Version}");
            return true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { return false; }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show(this, ex.Message, "浏览器版本");
            return false;
        }
        finally { _kernelCancellation = null; }
    }

    private async Task TestKernelAsync(string version, bool hidden, CancellationToken token)
    {
        _browserRuntime.BeginRun(new(1, 1));
        var request = new PageDebugRequest(PageDebugMode.Strategy, "", SampleSite.BaiduB2B, version, 0, !hidden);
        var result = await Task.Run(() => _taskWorkerExecutor.DebugAsync(request,
            message => _logger.LogDebug("本地内核测试 {Version} {Message}", version, message), token), token);
        token.ThrowIfCancellationRequested();
        if (!result.IsSuccess || result.BrowserReclaim?.ExitConfirmed != true)
            throw new InvalidOperationException(result.FailureReason ?? $"未通过本地跳转或退出检查 {result.BrowserStopKind}");
    }

    // 复测失败必须使旧的通过记录失效。关闭对话框只丢弃尚未保存的选择，不回滚测试结论。
    private void SaveKernelCheck(KernelProfile tested)
    {
        lock (lock_config)
        {
            var current = _appSettings.KernelVersions.FirstOrDefault(p => p.Version == tested.Version);
            if (current == null)
            {
                current = new KernelProfile { Version = tested.Version, Enabled = tested.Version == _appSettings.KernelVersion };
                _appSettings.KernelVersions.Add(current);
            }
            current.HeadlessCheck = tested.HeadlessCheck;
            current.WindowedCheck = tested.WindowedCheck;
            UserConfigService.Save("AppSettings", _appSettings);
        }
    }

    private void SaveKernels(AppSettings draft)
    {
        lock (lock_config)
        {
            var previous = (_appSettings.KernelVersion, _appSettings.KernelSelectionMode,
                _appSettings.SkipUnmatchedKernel, _appSettings.KernelVersions);
            _appSettings.KernelVersion = draft.KernelVersion;
            _appSettings.KernelSelectionMode = draft.KernelSelectionMode;
            _appSettings.SkipUnmatchedKernel = draft.SkipUnmatchedKernel;
            _appSettings.KernelVersions = draft.KernelVersions;
            try { UserConfigService.Save("AppSettings", _appSettings); }
            catch
            {
                (_appSettings.KernelVersion, _appSettings.KernelSelectionMode,
                    _appSettings.SkipUnmatchedKernel, _appSettings.KernelVersions) = previous;
                throw;
            }
        }
    }

    private void button6_Click(object sender, EventArgs e)
    {
        if (!_runnerTransition.Wait(0)) { MessageBox.Show(this, "正在调试、启动或停止，请稍后重试。"); return; }
        bool running = _uiRunner?.State is RunnerState.Running or RunnerState.Stopping;
        if (running) _runnerTransition.Release();
        try
        {
            using var dialog = new BrowserVersionForm(_appSettings, _kernelCatalog, _remoteKernels, _kernelStatistics,
                running, async token => _remoteKernels = await FetchKernelsAsync(token),
                DownloadBrowserAsync, DownloadAssetsAsync, TestKernelAsync, SaveKernelCheck, SaveKernels);
            dialog.ShowDialog(this);
            InitKernelVersion();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "浏览器版本"); }
        finally { if (!running) _runnerTransition.Release(); }
    }
}
