using FctAggregator;
using FctAggregator.UpdaterCore;

namespace ArgusUpdater;

/// <summary>
/// 更新向导主窗（v3.62.0 新增）：特斯拉工业风单页布局——
/// 顶部包来源（共享目录/本地）与扫描结果，中部安装位置候选列表，底部日志与「开始更新」。
/// 全部扫描/部署都在后台线程，UI 只收日志回调。
/// </summary>
public sealed class WizardForm : AppForm
{
    private readonly TextBox _txtSource;
    private readonly Label _lblPackage;
    private readonly ListBox _lstInstalls;
    private readonly Button _btnScanPkg, _btnBrowseSource, _btnScanInstall, _btnBrowseInstall, _btnUpdate;
    private readonly TextBox _log;
    private readonly ProgressBar _progress;
    private readonly CheckBox _chkCleanLegacy;

    private UpdaterScan.PackageInfo? _package;
    private readonly List<UpdaterScan.InstallCandidate> _candidates = new();

    public WizardForm()
    {
        Text = "Argus 更新器";
        Size = new Size(860, 680);
        MinimumSize = new Size(760, 600);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Bg;
        Font = Theme.Body;

        var head = new Label
        {
            Text = "ARGUS UPDATER",
            Font = Theme.CachedFont(Theme.Body.FontFamily.Name, 16F, FontStyle.Bold),
            ForeColor = Theme.TextMain,
            AutoSize = true,
            Location = new Point(24, 18),
        };
        var sub = new Label
        {
            Text = "把机台上的任意版本一步升级到最新发布包",
            Font = Theme.Small,
            ForeColor = Theme.TextFaint,
            AutoSize = true,
            Location = new Point(26, 50),
        };

        // 第一区：更新包来源
        var lblSource = MkLabel("更新包位置（局域网共享文件夹，或 zip 所在目录）", 24, 86);
        _txtSource = new TextBox
        {
            Location = new Point(24, 108),
            Width = 560,
            Font = Theme.Body,
        };
        _btnBrowseSource = MkButton("浏览…", 592, 106, 90, () => BrowseDirInto(_txtSource, rescan: true));
        _btnScanPkg = MkButton("扫描包", 690, 106, 100, ScanPackages);
        _lblPackage = new Label
        {
            Location = new Point(24, 142),
            Width = 780,
            Height = 24,
            Font = Theme.BodyBold,
            ForeColor = Theme.TextSub,
            Text = "尚未扫描",
        };

        // 第二区：安装位置
        var lblInstall = MkLabel("要升级的安装位置（自动发现；不在列表里就「手动选择…」）", 24, 178);
        _lstInstalls = new ListBox
        {
            Location = new Point(24, 200),
            Size = new Size(660, 108),
            Font = Theme.CachedFont("Consolas", 9F),
            IntegralHeight = false,
        };
        _lstInstalls.SelectedIndexChanged += (_, _) => UpdateButtonState();
        _btnScanInstall = MkButton("重新扫描", 692, 200, 100, ScanInstalls);
        _btnBrowseInstall = MkButton("手动选择…", 692, 234, 100, BrowseInstall);
        _chkCleanLegacy = new CheckBox
        {
            Text = "清理 v2.x 旧程序残留",
            Location = new Point(692, 268),
            Width = 130,
            Font = Theme.Small,
            ForeColor = Theme.TextSub,
            Checked = true,
        };

        // 第三区：日志 + 进度 + 按钮
        _progress = new ProgressBar
        {
            Location = new Point(24, 322),
            Width = 768,
            Height = 6,
            Style = ProgressBarStyle.Marquee,
            Visible = false,
        };
        _log = new TextBox
        {
            Location = new Point(24, 338),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = Theme.CachedFont("Consolas", 9F),
            BackColor = Theme.ToolLogBg,
            ForeColor = Theme.ToolLogFg,
            BorderStyle = BorderStyle.None,
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
        };
        _btnUpdate = new Button
        {
            Text = "开始更新",
            Font = Theme.CachedFont(Theme.Body.FontFamily.Name, 11F, FontStyle.Bold),
            BackColor = Theme.Primary,
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Enabled = false,
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
        };
        _btnUpdate.FlatAppearance.BorderSize = 0;
        _btnUpdate.Click += (_, _) => _ = StartUpdate();

        Controls.AddRange(new Control[]
        {
            head, sub,
            lblSource, _txtSource, _btnBrowseSource, _btnScanPkg, _lblPackage,
            lblInstall, _lstInstalls, _btnScanInstall, _btnBrowseInstall, _chkCleanLegacy,
            _progress, _log, _btnUpdate,
        });

        LayoutControls();
        Resize += (_, _) => LayoutControls();
        Shown += (_, _) => InitialScan();
    }

    private void LayoutControls()
    {
        int w = ClientSize.Width;
        int h = ClientSize.Height;
        _txtSource.Width = w - 300;
        _btnBrowseSource.Left = _txtSource.Right + 8;
        _btnScanPkg.Left = _btnBrowseSource.Right + 8;
        _lblPackage.Width = w - 48;
        _lstInstalls.Width = w - 200;
        _btnScanInstall.Left = _lstInstalls.Right + 8;
        _btnBrowseInstall.Left = _lstInstalls.Right + 8;
        _chkCleanLegacy.Left = _lstInstalls.Right + 8;
        _progress.Width = w - 92;
        _log.Width = w - 48;
        _log.Height = h - 338 - 64;
        _btnUpdate.SetBounds(w - 190, h - 52, 166, 36);
    }

    private Label MkLabel(string text, int x, int y) => new()
    {
        Text = text,
        Font = Theme.Small,
        ForeColor = Theme.TextFaint,
        AutoSize = true,
        Location = new Point(x, y),
    };

    private Button MkButton(string text, int x, int y, int w, Action onClick)
    {
        var b = new Button
        {
            Text = text,
            Location = new Point(x, y),
            Size = new Size(w, 28),
            Font = Theme.Body,
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Surface,
            ForeColor = Theme.TextMain,
        };
        b.FlatAppearance.BorderColor = Theme.BorderHi;
        b.Click += (_, _) => onClick();
        return b;
    }

    private void LogLine(string level, string msg)
    {
        if (InvokeRequired) { BeginInvoke(() => LogLine(level, msg)); return; }
        var prefix = level switch
        {
            "head" => "\n══ ",
            "ok" => "  ✓ ",
            "warn" => "  ⚠ ",
            "err" => "  ✗ ",
            _ => "    ",
        };
        var suffix = level == "head" ? " ══" : "";
        _log.AppendText(prefix + msg + suffix + Environment.NewLine);
    }

    private void SetBusy(bool busy)
    {
        if (InvokeRequired) { BeginInvoke(() => SetBusy(busy)); return; }
        _progress.Visible = busy;
        foreach (var c in new Control[] { _btnScanPkg, _btnBrowseSource, _btnScanInstall, _btnBrowseInstall })
            c.Enabled = !busy;
        UpdateButtonState();
        if (busy) _btnUpdate.Enabled = false;
    }

    private void UpdateButtonState()
    {
        if (InvokeRequired) { BeginInvoke(UpdateButtonState); return; }
        if (_progress.Visible) return;
        _btnUpdate.Enabled = _package != null && (_lstInstalls.SelectedItem != null);
    }

    // ---------- 扫描 ----------

    private void InitialScan()
    {
        // 启动时：包来源默认产线共享目录（v3.62.1）；共享不可达时回落更新器自身所在目录
        // （U盘/共享直接拷过来的场景）。两边都没包就留着等用户改路径手动扫。
        var selfDir = AppContext.BaseDirectory;
        try
        {
            if (Directory.Exists(UpdaterScan.DefaultShareSource))
                _txtSource.Text = UpdaterScan.DefaultShareSource;
            else if (UpdaterScan.ScanPackages(selfDir).Count > 0)
                _txtSource.Text = selfDir;
            else
                _txtSource.Text = UpdaterScan.DefaultShareSource; // 默认仍显示共享，用户一眼知道该拷到哪
        }
        catch { _txtSource.Text = UpdaterScan.DefaultShareSource; }
        ScanInstalls();
        if (_txtSource.Text.Length > 0) ScanPackages();
    }

    private void ScanPackages()
    {
        var dir = _txtSource.Text.Trim();
        if (dir.Length == 0)
        {
            _lblPackage.Text = "请先填更新包所在目录";
            _lblPackage.ForeColor = Theme.Warning;
            return;
        }
        SetBusy(true);
        _lblPackage.Text = "扫描中…";
        _lblPackage.ForeColor = Theme.TextSub;
        Task.Run(() =>
        {
            var list = UpdaterScan.ScanPackages(dir);
            BeginInvoke(() =>
            {
                SetBusy(false);
                if (list.Count == 0)
                {
                    _package = null;
                    _lblPackage.Text = "目录里没有 Argus 更新包（Argus-v*-update.zip）";
                    _lblPackage.ForeColor = Theme.Warning;
                }
                else
                {
                    _package = list[0];
                    var kind = _package.IsUpdateZip ? "更新包" : "完整包";
                    _lblPackage.Text = $"✓ v{_package.Version}（{kind}，共扫到 {list.Count} 个包）— {_package.FileName}";
                    _lblPackage.ForeColor = Theme.Success;
                    LogLine("info", $"最新包: {_package.Path}");
                    // 发现的包比现场旧就提醒（不拦截——重复部署幂等）
                    var sel = SelectedCandidate();
                    if (sel != null && Version.TryParse(NormalizeVer(sel.Version), out var cur) && _package.Version <= cur)
                        LogLine("warn", $"注意：包版本 v{_package.Version} 不比现场 v{sel.Version} 新，属重复部署");
                }
                UpdateButtonState();
            });
        });
    }

    private static string NormalizeVer(string v)
    {
        v = (v ?? "").Trim();
        if (v.Length == 0 || v.StartsWith("(")) return "0.0.0.0";
        return v;
    }

    private void ScanInstalls()
    {
        SetBusy(true);
        _lstInstalls.Items.Clear();
        _candidates.Clear();
        Task.Run(() =>
        {
            var found = UpdaterScan.DiscoverInstalls();
            BeginInvoke(() =>
            {
                SetBusy(false);
                _candidates.AddRange(found);
                foreach (var c in found)
                    _lstInstalls.Items.Add($"{c.Dir}    v{c.Version}    {(c.Running ? "●运行中 " : "")}〔{c.How}〕");
                if (found.Count == 0)
                    LogLine("info", "没自动发现安装位置——点「手动选择…」或确认目标后全新安装");
                if (_lstInstalls.Items.Count > 0) _lstInstalls.SelectedIndex = 0;
                UpdateButtonState();
            });
        });
    }

    private UpdaterScan.InstallCandidate? SelectedCandidate()
    {
        var i = _lstInstalls.SelectedIndex;
        return i >= 0 && i < _candidates.Count ? _candidates[i] : null;
    }

    private void BrowseDirInto(TextBox box, bool rescan)
    {
        using var d = new FolderBrowserDialog { Description = "选择更新包所在目录（局域网共享或本地）" };
        if (d.ShowDialog() == DialogResult.OK)
        {
            box.Text = d.SelectedPath;
            if (rescan) ScanPackages();
        }
    }

    private void BrowseInstall()
    {
        using var d = new FolderBrowserDialog { Description = "选择要升级的 Argus 安装目录（空目录=全新安装）" };
        if (d.ShowDialog() != DialogResult.OK) return;
        var dir = UpdaterScan.NormalizeDir(d.SelectedPath);
        // 已在列表里就选中，否则加一项
        for (int i = 0; i < _candidates.Count; i++)
        {
            if (UpdaterScan.SameDir(_candidates[i].Dir, dir))
            {
                _lstInstalls.SelectedIndex = i;
                return;
            }
        }
        var exe = File.Exists(Path.Combine(dir, "Argus.exe")) ? "Argus.exe" : "FCT-Aggregator.exe";
        string ver = "";
        try { ver = System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(dir, exe)).FileVersion ?? ""; } catch { }
        var c = new UpdaterScan.InstallCandidate(dir, File.Exists(Path.Combine(dir, exe)) ? exe : "", ver, "手动选择", false);
        _candidates.Add(c);
        _lstInstalls.Items.Add($"{c.Dir}    {(ver.Length > 0 ? "v" + ver : "全新安装")}    〔手动选择〕");
        _lstInstalls.SelectedIndex = _lstInstalls.Items.Count - 1;
    }

    // ---------- 执行 ----------

    private async Task StartUpdate()
    {
        var pkg = _package;
        var sel = SelectedCandidate();
        if (pkg == null || sel == null) return;

        if (!pkg.IsUpdateZip)
        {
            var r = MessageBox.Show(
                "选中的不是 -update 更新包而是完整包。完整包可直接部署（data/logs 仍会被跳过），要继续吗？",
                "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
        }
        if (sel.Running)
        {
            var r = MessageBox.Show(
                $"{sel.Dir} 上的 Argus 正在运行。更新会先结束它再换装，完成后自动拉起。继续？",
                "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
        }

        SetBusy(true);
        _log.Clear();
        var engine = new DeployEngine(LogLine);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await Task.Run(() => engine.Deploy(new DeployEngine.Options
        {
            ZipPath = pkg.Path,
            TargetDir = sel.Dir,
            CleanupLegacy = _chkCleanLegacy.Checked,
            RunningUpdaterPath = Environment.ProcessPath,
        }));
        sw.Stop();
        SetBusy(false);

        if (result.Success)
        {
            LogLine("head", $"全部完成，用时 {sw.Elapsed.TotalSeconds:0.#} 秒");
            MessageBox.Show(
                $"升级完成：{result.OldVersion} → {result.NewVersion}\n用时 {sw.Elapsed.TotalSeconds:0.#} 秒"
                + (result.Warnings > 0 ? $"\n有 {result.Warnings} 个警告，请回看日志" : "")
                + $"\n备份在 {result.BackupDir}",
                "更新完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else
        {
            MessageBox.Show(
                "升级未完成，请回看日志里的 ✗ 行。备份与回滚命令在日志末尾。",
                "更新失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
