using MainClient.Browser;
using QTP.Common.Infrastructure;

namespace MainClient;

internal sealed class BrowserVersionForm : Form
{
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = true,
        BackgroundColor = SystemColors.Window, BorderStyle = BorderStyle.FixedSingle,
        AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells
    };
    private readonly ComboBox _mode = Choices(155, "固定版本", "按 User-Agent", "轮询");
    private readonly ComboBox _fallback = Choices(155, "使用默认版本", "跳过本次 UV");
    private readonly ComboBox _default = Choices(185);
    private readonly Label _hint = Caption("");
    private readonly Label _results = Caption("");
    private readonly Label _stats = Caption("");
    private readonly Button _close = ActionButton("关闭");
    private readonly AppSettings _draft;
    private readonly KernelCatalog _catalog;
    private readonly KernelStatistics _statistics;
    private readonly Dictionary<string, KernelProfile> _profiles;
    private readonly FlowLayoutPanel _options;
    private readonly FlowLayoutPanel _actions;
    private CancellationTokenSource? _busy;

    public BrowserVersionForm(AppSettings settings, KernelCatalog catalog, string[] remote, KernelStatistics statistics,
        bool running, Func<CancellationToken, Task<string[]>> fetch,
        Func<string, CancellationToken, IProgress<string>?, bool, Task> download,
        Func<CancellationToken, IProgress<string>?, Task> downloadAssets,
        Func<string, bool, CancellationToken, Task> verify, Action<KernelProfile> saveCheck, Action<AppSettings> save)
    {
        _catalog = catalog;
        _statistics = statistics;
        _draft = new AppSettings { KernelVersion = settings.KernelVersion, IsHiddenMode = settings.IsHiddenMode,
            KernelVersions = settings.KernelVersions.Select(p => p with { }).ToList() };
        _profiles = _draft.KernelVersions.Where(p => KernelCatalog.Valid(p.Version))
            .DistinctBy(p => p.Version).ToDictionary(p => p.Version);
        Text = $"浏览器版本管理    ·    {(_draft.IsHiddenMode ? "隐藏" : "窗口")}模式" + (running ? "    ·    运行中，只读" : "");
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(1000, 530);
        MinimumSize = new Size(820, 470);
        Padding = new Padding(14);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 6; ++i)
            layout.RowStyles.Add(i == 2 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        _mode.SelectedIndex = Enum.IsDefined(settings.KernelSelectionMode) ? (int)settings.KernelSelectionMode : 0;
        _fallback.SelectedIndex = settings.SkipUnmatchedKernel ? 1 : 0;
        _options = Row(Caption("选择方式"), _mode, Caption("默认版本"), _default, Caption("UA 未匹配"), _fallback);
        layout.Controls.Add(_options, 0, 0);
        layout.Controls.Add(_hint, 0, 1);
        _mode.SelectedIndexChanged += (_, _) => UpdateHint();
        _fallback.SelectedIndexChanged += (_, _) => UpdateHint();
        _default.SelectedIndexChanged += (_, _) => UpdateHint();
        _grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "启用", FillWeight = 55 });
        foreach (var title in new[] { "版本", "兼容性", "执行", "成功", "失败", "取消", "超时", "完成 PV", "成功率" })
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = title, ReadOnly = true,
                FillWeight = title == "版本" ? 175 : title is "兼容性" or "成功率" ? 95 : 75,
                SortMode = DataGridViewColumnSortMode.NotSortable });
        _grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _grid.CellValueChanged += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex == 0 && _grid.Rows[e.RowIndex].Tag is KernelProfile profile)
            {
                profile.Enabled = _grid.Rows[e.RowIndex].Cells[0].Value is true;
                UpdateHint();
            }
        };
        _grid.ReadOnly = running;
        layout.Controls.Add(_grid, 0, 2);
        layout.Controls.Add(_stats, 0, 3);
        layout.Controls.Add(_results, 0, 4);
        var refresh = ActionButton("刷新版本");
        var install = ActionButton("下载所选行");
        var assets = ActionButton("下载资产包");
        var test = ActionButton("测试所选行");
        var batch = ActionButton("测试已启用");
        var apply = ActionButton("保存配置");
        _actions = Row(refresh, install, assets, test, batch, apply);
        layout.Controls.Add(Row(_actions, _close), 0, 5);
        _options.Enabled = _actions.Enabled = !running;
        var assetsReady = KernelCatalog.HasAssets(AppContext.BaseDirectory);
        _results.Text = running
            ? "停止正式任务后可修改配置。"
            : $"按 Ctrl 或 Shift 多选行。共享资产包（assets）：{(assetsReady ? "已就绪" : "未下载")}。测试结果自动保存。";
        Populate(remote);
        var timer = new System.Windows.Forms.Timer { Interval = 1500 };
        timer.Tick += (_, _) => UpdateStats();
        if (running) timer.Start();
        Disposed += (_, _) => timer.Dispose();

        refresh.Click += async (_, _) => await RunAsync(async token =>
        {
            _results.Text = "正在刷新版本…";
            try { remote = await fetch(token); }
            finally { Populate(remote); }
            _results.Text = "已刷新本地和服务器版本。";
        });
        install.Click += async (_, _) => await RunAsync(async token =>
        {
            var rows = GetRows(false);
            var installed = rows.Select(row => ((KernelProfile)row.Tag!).Version)
                .Where(v => _catalog.Stamp(v) != null).ToHashSet();
            if (installed.Count > 0)
            {
                var mixed = installed.Count < rows.Length;
                var prompt = $"是否重新下载并覆盖以下已安装的版本？\n\n{string.Join("\n", installed)}\n\n" +
                    "检查新包后会备份旧目录。覆盖成功后，多版本模式需重新测试。";
                if (mixed) prompt += "\n选择“否”仅下载缺失版本，选择“取消”放弃全部下载。";
                var choice = MessageBox.Show(this, prompt, "确认覆盖浏览器内核",
                    mixed ? MessageBoxButtons.YesNoCancel : MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (choice != DialogResult.Yes)
                {
                    if (!mixed || choice != DialogResult.No) { _results.Text = "已取消下载。"; return; }
                    rows = rows.Where(row => !installed.Contains(((KernelProfile)row.Tag!).Version)).ToArray();
                    installed.Clear();
                }
            }
            await ProcessRowsAsync(rows, async profile =>
            {
                await download(profile.Version, token, new Progress<string>(s =>
                {
                    if (!token.IsCancellationRequested && _busy?.Token == token) _results.Text = s;
                }), installed.Contains(profile.Version));
                // 同一压缩包重复安装时，文件大小和修改时间可能完全相同。
                if (!string.IsNullOrEmpty(profile.HeadlessCheck) || !string.IsNullOrEmpty(profile.WindowedCheck))
                {
                    profile.HeadlessCheck = profile.WindowedCheck = "";
                    saveCheck(profile);
                }
            }, token, installed.Count > 0 ? "旧版本已备份，重装后请重新测试。" : "下载完成后可进行兼容性测试。");
        });
        assets.Click += async (_, _) => await RunAsync(async token =>
        {
            _results.Text = "正在下载资产包…";
            await downloadAssets(token, new Progress<string>(s =>
            {
                if (!token.IsCancellationRequested && _busy?.Token == token) _results.Text = s;
            }));
            _results.Text = "共享资产包已下载并解压到程序同级 assets 目录。";
        });
        async Task VerifyAsync(KernelProfile profile, CancellationToken token)
        {
            var version = profile.Version;
            var stamp = _catalog.Stamp(version) ?? throw new InvalidOperationException("请先下载内核。");
            var result = "!" + stamp;
            try
            {
                await verify(version, _draft.IsHiddenMode, token);
                if (stamp != _catalog.Stamp(version)) throw new InvalidOperationException("内核文件有变化，请重新测试。");
                result = stamp;
            }
            finally
            {
                if (!token.IsCancellationRequested)
                {
                    if (_draft.IsHiddenMode) profile.HeadlessCheck = result;
                    else profile.WindowedCheck = result;
                    saveCheck(profile);
                }
            }
        }
        test.Click += async (_, _) => await RunAsync(token => ProcessRowsAsync(GetRows(false), p => VerifyAsync(p, token), token));
        batch.Click += async (_, _) => await RunAsync(token => ProcessRowsAsync(GetRows(true), p => VerifyAsync(p, token), token));
        apply.Click += (_, _) =>
        {
            try
            {
                // 先保存选版偏好。只有启动正式任务时才要求存在可运行的内核。
                _grid.EndEdit();
                _draft.KernelSelectionMode = (KernelSelectionMode)_mode.SelectedIndex;
                _draft.KernelVersion = _default.Text;
                if (_draft.KernelSelectionMode == KernelSelectionMode.Fixed && !KernelCatalog.Valid(_draft.KernelVersion))
                    throw new InvalidOperationException("请选择固定内核。");
                _draft.SkipUnmatchedKernel = _fallback.SelectedIndex == 1;
                _draft.KernelVersions = _profiles.Values.Where(p => p.Enabled || p.Version == _draft.KernelVersion ||
                    !string.IsNullOrEmpty(p.HeadlessCheck) || !string.IsNullOrEmpty(p.WindowedCheck)).ToList();
                save(_draft);
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex) { _results.Text = ex.Message; }
        };
        _close.Click += (_, _) => Close();
        FormClosing += (_, e) =>
        {
            if (_busy == null) return;
            e.Cancel = true;
            _close.Enabled = false;
            _results.Text = "正在取消，等待资源回收…";
            _busy.Cancel();
        };
    }

    private void UpdateHint()
    {
        var mode = (KernelSelectionMode)_mode.SelectedIndex;
        _fallback.Enabled = mode == KernelSelectionMode.UserAgent;
        if (mode == KernelSelectionMode.Fixed)
        {
            _hint.Text = "固定使用默认版本，缺失时启动前自动下载。启用和测试状态仅约束多版本模式。";
            return;
        }

        var rule = mode == KernelSelectionMode.UserAgent
            ? "按完整版本、同主版本、最近主版本依次匹配，等距选较高版本。iOS 和无法识别的 UA 按未匹配处理。"
            : "按版本从高到低轮询。每个 UV 选择一次，所有 PV 共用。";
        var enabled = _profiles.Values.Where(p => p.Enabled).ToArray();
        var ready = enabled.Where(p => _catalog.Status(p, _draft.IsHiddenMode) == KernelStatus.Passed).ToArray();
        string status;
        if (enabled.Length == 0)
            status = "可先保存。启动前请勾选要启用的版本，再点击“测试已启用”。";
        else if (ready.Length == 0)
            status = "可先保存。启动前请点击“测试已启用”，至少一个内核需通过当前模式测试。";
        else if (mode == KernelSelectionMode.UserAgent && _fallback.SelectedIndex == 0 && !ready.Any(p => p.Version == _default.Text))
            status = "可先保存。启动前请将默认版本设为已启用且通过测试的内核，或选择“跳过本次 UV”。";
        else
            status = $"已启用 {enabled.Length} 个版本，当前模式可用 {ready.Length} 个。启动时只使用通过测试的内核。";
        _hint.Text = rule + Environment.NewLine + status;
    }

    private void Populate(string[] remote)
    {
        var selected = _default.SelectedItem as string ?? _draft.KernelVersion;
        var pending = _profiles.Values.Where(p => p.Enabled || !string.IsNullOrEmpty(p.HeadlessCheck) ||
            !string.IsNullOrEmpty(p.WindowedCheck)).Select(p => p.Version);
        var versions = _catalog.List(_draft, remote.Concat(pending).Append(selected));
        _default.Items.Clear();
        _default.Items.AddRange(versions);
        _default.SelectedItem = selected;
        if (_default.SelectedIndex < 0 && versions.Length > 0) _default.SelectedIndex = 0;
        _grid.Rows.Clear();
        foreach (var version in versions)
        {
            if (!_profiles.TryGetValue(version, out var profile))
                _profiles[version] = profile = new KernelProfile { Version = version, Enabled = version == _draft.KernelVersion };
            var row = _grid.Rows[_grid.Rows.Add(profile.Enabled, version)];
            row.Tag = profile;
            UpdateStatus(row, profile);
            if (version == _default.Text) _grid.CurrentCell = row.Cells[1];
        }
        UpdateHint();
        UpdateStats();
    }

    private void UpdateStatus(DataGridViewRow row, KernelProfile profile)
    {
        row.Cells[2].Value = _catalog.Status(profile, _draft.IsHiddenMode) switch
        {
            KernelStatus.Missing => "未安装", KernelStatus.Passed => "通过",
            KernelStatus.Failed => "失败", _ => "待测试"
        };
    }

    private void UpdateStats()
    {
        foreach (DataGridViewRow row in _grid.Rows)
        {
            var t = _statistics.Get(((KernelProfile)row.Tag!).Version);
            object[] values = [t.Total, t.Succeeded, t.Failed, t.Canceled, t.Timeouts, t.Pvs, t.SuccessRate];
            for (int i = 0; i < values.Length; i++) row.Cells[3 + i].Value = values[i];
        }
        _stats.Text = $"本次客户端运行累计，未匹配跳过 {_statistics.Skipped} 个 UV。成功率不含取消，超时单独标记。";
    }

    private DataGridViewRow[] GetRows(bool enabled)
    {
        var rows = _grid.Rows.Cast<DataGridViewRow>().Where(row =>
            enabled ? ((KernelProfile)row.Tag!).Enabled : row.Selected).ToArray();
        if (rows.Length == 0) throw new InvalidOperationException(enabled ? "请先勾选启用。" : "请先选中版本行。");
        return rows;
    }

    private async Task ProcessRowsAsync(DataGridViewRow[] rows, Func<KernelProfile, Task> action, CancellationToken token,
        string onSuccess = "测试结果自动保存。")
    {
        var failures = new List<string>();
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var profile = (KernelProfile)row.Tag!;
            _results.Text = $"正在处理 {profile.Version} …";
            try { await action(profile); }
            catch (Exception ex) when (!token.IsCancellationRequested) { failures.Add($"{profile.Version}  {ex.Message}"); }
            finally { UpdateStatus(row, profile); }
        }
        token.ThrowIfCancellationRequested();
        _results.Text = $"已处理 {rows.Length} 个版本，失败 {failures.Count} 个。" + (failures.Count == 0 ? onSuccess : "");
        if (failures.Count > 0) MessageBox.Show(this, string.Join(Environment.NewLine, failures), "未完成的版本");
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        using var cts = new CancellationTokenSource();
        _busy = cts;
        _options.Enabled = _actions.Enabled = _grid.Enabled = false;
        _close.Text = "取消操作";
        try { await action(cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { _results.Text = "操作已取消。"; }
        catch (Exception ex) { _results.Text = ex.Message; }
        finally
        {
            _busy = null;
            _close.Text = "关闭";
            _options.Enabled = _actions.Enabled = _grid.Enabled = _close.Enabled = true;
            UpdateHint();
        }
    }

    private static Label Caption(string text) => new() { Text = text, AutoSize = true,
        Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 8, 8) };
    private static Button ActionButton(string text) => new() { Text = text, AutoSize = true, Padding = new Padding(6, 3, 6, 3) };
    private static ComboBox Choices(int width, params string[] values)
    {
        var box = new ComboBox { Width = width, DropDownStyle = ComboBoxStyle.DropDownList };
        box.Items.AddRange(values);
        return box;
    }
    private static FlowLayoutPanel Row(params Control[] items)
    {
        var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
        row.Controls.AddRange(items);
        return row;
    }
}
