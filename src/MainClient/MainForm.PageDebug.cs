using System.Diagnostics;
using MainClient.UiTask;
using TaskWorker.Diagnostics;

namespace MainClient;

public partial class MainForm
{
    private CancellationTokenSource? _pageDebugCancellation;

    private readonly ComboBox _debugKernel = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };

    private void RefreshDebugKernels()
    {
        var selected = _debugKernel.Text;
        var installed = _kernelCatalog.List(_appSettings, []).Where(v => _kernelCatalog.Stamp(v) != null).ToArray();
        _debugKernel.Items.Clear();
        _debugKernel.Items.AddRange(installed);
        _debugKernel.SelectedItem = installed.Contains(selected) ? selected : _appSettings.KernelVersion;
        if (installed.Length > 0 && _debugKernel.SelectedIndex < 0) _debugKernel.SelectedIndex = 0;
    }

    private void AddPageDebugTab()
    {
        var tab = new TabPage("页面调试") { UseVisualStyleBackColor = true, Padding = new Padding(14) };
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5, AutoScroll = true };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 4; i++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        tab.Controls.Add(grid);
        tabControl1.TabPages.Add(tab);

        static Label Caption(string text) => new() { Text = text, AutoSize = true,
            Anchor = AnchorStyles.Left, Margin = new Padding(4, 8, 12, 8) };
        static ComboBox Choices(params string[] values)
        {
            var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
            box.Items.AddRange(values);
            box.SelectedIndex = 0;
            return box;
        }
        static FlowLayoutPanel Row(params Control[] items)
        {
            var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
            row.Controls.AddRange(items);
            return row;
        }

        var mode = Choices("仅匹配策略", "仅打开地址", "单站策略（本地）", "完整流程（本地）");
        var site = Choices("爱采购", "1688");
        var url = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "https://", Text = "https://b2b.baidu.com/" };
        var hold = new NumericUpDown { Minimum = 0, Maximum = 600, Value = 30, Width = 100 };
        var show = new CheckBox { Text = "显示浏览器", Checked = true, AutoSize = true, Anchor = AnchorStyles.Left };
        var detail = new CheckBox { Text = "触屏详细日志", AutoSize = true, Anchor = AnchorStyles.Left };
        var run = new Button { Text = "匹配策略", AutoSize = true };
        var stop = new Button { Text = "停止调试", AutoSize = true, Enabled = false };
        var folder = new Button { Text = "打开日志目录", AutoSize = true };
        var hint = Caption("");
        var output = new RichTextBox { ReadOnly = true, DetectUrls = false, Dock = DockStyle.Fill,
            BackColor = SystemColors.Window, BorderStyle = BorderStyle.FixedSingle };
        grid.Controls.Add(Caption("调试方式"), 0, 0);
        grid.Controls.Add(Row(mode, Caption("模拟站点"), site, Caption("调试内核"), _debugKernel), 1, 0);
        tab.Enter += (_, _) => { if (_pageDebugCancellation == null) RefreshDebugKernels(); };
        grid.Controls.Add(Caption("页面地址"), 0, 1);
        grid.Controls.Add(url, 1, 1);
        grid.Controls.Add(Caption("结束后保留"), 0, 2);
        grid.Controls.Add(Row(hold, Caption("秒"), show, detail, run, stop, folder), 1, 2);
        grid.Controls.Add(hint, 0, 3);
        grid.SetColumnSpan(hint, 2);
        grid.Controls.Add(output, 0, 4);
        grid.SetColumnSpan(output, 2);

        void UpdateControls()
        {
            bool idle = _pageDebugCancellation == null;
            mode.Enabled = run.Enabled = idle;
            site.Enabled = idle && mode.SelectedIndex >= 2;
            url.Enabled = idle && mode.SelectedIndex < 2;
            show.Enabled = hold.Enabled = _debugKernel.Enabled = idle && mode.SelectedIndex > 0;
            stop.Enabled = !idle;
            run.Text = mode.SelectedIndex == 0 ? "匹配策略" : "启动调试";
            hint.Text = mode.SelectedIndex switch
            {
                0 => "仅按地址判断策略，不启动浏览器，不发起请求。",
                1 => "直连打开所填地址，不执行站点策略。请勿输入含凭据的链接。",
                _ => "使用本地模拟页面，忽略地址栏。调试使用独立的 Android 样本，不计入任务统计。"
            };
        }
        void Write(string message)
        {
            if (IsDisposed || Disposing) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(Write), message);
                return;
            }
            if (!detail.Checked && message.Contains(":Touch ", StringComparison.Ordinal)) return;
            if (output.TextLength > 200000) output.Clear();
            output.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
            output.ScrollToCaret();
        }

        mode.SelectedIndexChanged += (_, _) => UpdateControls();
        stop.Click += (_, _) => { stop.Enabled = false; _pageDebugCancellation?.Cancel(); };
        folder.Click += (_, _) =>
        {
            try
            {
                var path = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "logs")).FullName;
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex) { Write(ex.Message); }
        };
        run.Click += async (_, _) =>
        {
            output.Clear();
            try
            {
                if (mode.SelectedIndex == 0)
                {
                    Write($"匹配策略  {_taskWorkerExecutor.MatchStrategy(url.Text.Trim())}");
                    return;
                }

                if (!_runnerTransition.Wait(0)) { Write("任务正在启动或停止，请稍后重试。"); return; }
                try
                {
                    if (_closingStarted || _uiRunner?.State is RunnerState.Running or RunnerState.Stopping)
                    { Write("请先停止正式任务，再启动页面调试。"); return; }
                    var kernel = _debugKernel.Text;
                    if (_kernelCatalog.Stamp(kernel) == null)
                    { Write("请先在版本管理中安装内核，再选择调试内核。"); return; }

                    var request = new PageDebugRequest((PageDebugMode)(mode.SelectedIndex - 1),
                        url.Text.Trim(), (SampleSite)site.SelectedIndex, kernel, (int)hold.Value, show.Checked);
                    using var cancellation = new CancellationTokenSource();
                    _pageDebugCancellation = cancellation;
                    btnStartStop.Enabled = false;
                    UpdateControls();
                    Write($"内核 {kernel}，浏览器总时限 {_appSettings.IpTtl} 秒（含保留时间）。");
                    _browserRuntime.BeginRun(new(1, 1));
                    var result = await Task.Run(() => _taskWorkerExecutor.DebugAsync(request, Write, cancellation.Token));
                    Write($"调试结束  {result.Status}  {result.BrowserStopKind}  {result.FailureReason}");
                    if (result.ActionLogPath != null && File.Exists(result.ActionLogPath)) Write(result.ActionLogPath);
                }
                finally
                {
                    if (_pageDebugCancellation != null)
                    {
                        _pageDebugCancellation = null;
                        btnStartStop.Enabled = !_closingStarted;
                        UpdateControls();
                    }
                    _runnerTransition.Release();
                }
            }
            catch (OperationCanceledException) { Write("调试已取消。"); }
            catch (Exception ex) { Write($"调试失败  {ex.Message}"); }
        };
        UpdateControls();
    }
}
