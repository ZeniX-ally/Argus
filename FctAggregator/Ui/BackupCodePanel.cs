namespace FctAggregator;

/// <summary>备份页：测试程序（C:\FTS）的压缩备份记录与手动/自动备份。
/// 「Seq 代码管理」（变更监控 + 基线对比）已于 v3.40.0 整块移除。</summary>
public sealed class BackupCodePanel : Panel
{
    private readonly Engine _engine;
    private readonly PageHeader _header = new();
    private DataGridView _backupList = null!;
    private readonly Label _emptyBackup = new()
    {
        Dock = DockStyle.Fill, Visible = false, AutoSize = false, TextAlign = ContentAlignment.MiddleCenter,
        Font = Theme.Body, ForeColor = Theme.TextFaint, BackColor = Theme.Surface,
        Text = "还没有备份记录。点右上角「立即备份」做第一次备份。",
    };
    private Button _btnBackup = null!;
    private TextBox _txtSource = null!;
    private TextBox _txtBackupDir = null!;
    private bool _busy;
    private volatile bool _refreshBusy;
    private int _refreshGen;

    public BackupCodePanel(Engine engine)
    {
        _engine = engine;
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;
        Padding = new Padding(16, 8, 16, 16);
        BuildUi();
        Refresh2();
    }

    /// <summary>
    /// 布局：页头一句「最近一次备份在什么时候」+ 自动策略说明，右侧 打开备份目录 / 立即备份（主操作）；
    /// 左侧备份记录表，右侧目录设置（标签在上、输入框在下，保存按钮跟在设置下面）。
    /// </summary>
    private void BuildUi()
    {
        _header.Headline = "正在加载备份记录…";
        var btnOpen = _header.AddAction(Theme.MakeButton("打开备份目录", 112));
        btnOpen.Click += (_, _) => OpenBackupDir();
        _btnBackup = _header.AddAction(Theme.MakeButton("立即备份", 96, primary: true));
        _btnBackup.Click += (_, _) => StartBackup();

        _backupList = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToResizeRows = false,
            RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, Font = Theme.Body,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
        };
        void Col(string key, string head, int width, bool fill = false)
        {
            _backupList.Columns.Add(key, head);
            var c = _backupList.Columns[key]!;
            c.Width = width;
            c.SortMode = DataGridViewColumnSortMode.NotSortable;
            if (fill) { c.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill; c.MinimumWidth = 160; }
        }
        Col("time", "时间", 150);
        Col("trigger", "方式", 60);
        Col("size", "大小", 84);
        Col("files", "文件数", 70);
        Col("state", "状态", 70);
        Col("path", "路径", 300, fill: true);
        Theme.Apply(_backupList, isPageRoot: false);

        var records = new SectionPanel("备份记录", 44) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, Theme.Gap, 0) };
        records.Content.Padding = new Padding(8, 0, 8, 4);
        records.Content.Controls.Add(_backupList);
        records.Content.Controls.Add(_emptyBackup);

        var settings = new SectionPanel("目录", 44) { Dock = DockStyle.Fill, Margin = new Padding(0) };
        settings.Content.Padding = new Padding(20, 4, 20, 16);
        settings.Content.Controls.Add(BuildSettings());

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Bg,
            Tag = Theme.SkipTag, Margin = new Padding(0), Padding = new Padding(0),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 380f));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        body.Controls.Add(records, 0, 0);
        body.Controls.Add(settings, 1, 0);

        Controls.Add(body);
        Controls.Add(_header);
    }

    private Control BuildSettings()
    {
        var cfg = _engine.Config;
        _txtSource = NewPathBox(cfg.FctProgramSourceRoot);
        _txtBackupDir = NewPathBox(cfg.FctProgramBackupDir);

        var host = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface };
        var note = new Label
        {
            Dock = DockStyle.Top, Height = 48, AutoSize = false, Font = Theme.Small, ForeColor = Theme.TextFaint,
            BackColor = Theme.Surface, Padding = new Padding(0, 6, 0, 0),
            Text = "测试程序目录不存在时，会按 FCT.ini 的实际位置自动找到 FTS 目录。保存后写入 config.json。",
        };
        var btnSave = Theme.MakeButton("保存目录", 96);
        btnSave.Click += (_, _) => SavePaths();
        var saveRow = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = Theme.Surface, Padding = new Padding(0, 12, 0, 0) };
        btnSave.Dock = DockStyle.Left;
        saveRow.Controls.Add(btnSave);

        // Dock=Top 逆序添加：最后加的在最上面
        host.Controls.Add(note);
        host.Controls.Add(saveRow);
        host.Controls.Add(MakePathRow("备份到", _txtBackupDir, () => BrowseInto(_txtBackupDir, "选择备份输出目录")));
        host.Controls.Add(MakePathRow("测试程序目录", _txtSource, () => BrowseInto(_txtSource, "选择测试程序根目录（各机台文件夹名可不同）")));
        return host;
    }

    private static TextBox NewPathBox(string text) => new()
    {
        Text = text, Font = Theme.Body, BorderStyle = BorderStyle.FixedSingle,
        Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top,
    };

    /// <summary>一组「标签在上、输入框 + 浏览在下」。</summary>
    private static Panel MakePathRow(string label, TextBox box, Action browse)
    {
        var row = new Panel { Dock = DockStyle.Top, Height = 62, BackColor = Theme.Surface, Padding = new Padding(0, 8, 0, 0) };
        var lbl = new Label
        {
            Text = label, Dock = DockStyle.Top, Height = 22, AutoSize = false,
            ForeColor = Theme.TextFaint, Font = Theme.Small, TextAlign = ContentAlignment.MiddleLeft, BackColor = Theme.Surface,
        };
        var line = new Panel { Dock = DockStyle.Top, Height = 28, BackColor = Theme.Surface };
        var btn = Theme.MakeButton("浏览", 56);
        btn.Dock = DockStyle.Right;
        btn.Margin = new Padding(0);
        btn.Click += (_, _) => browse();
        var gap = new Panel { Dock = DockStyle.Right, Width = 6, BackColor = Theme.Surface };
        box.Dock = DockStyle.Fill;
        box.AccessibleName = label;
        line.Controls.Add(box);
        line.Controls.Add(gap);
        line.Controls.Add(btn);
        row.Controls.Add(line);
        row.Controls.Add(lbl);
        return row;
    }

    private void SetStatus(string headline, string detail, bool bad = false)
    {
        _header.Headline = headline;
        _header.HeadlineColor = bad ? Theme.Danger : Theme.TextMain;
        _header.Detail = detail;
    }

    /// <summary>实际备份源：配置目录不存在时用自动识别的 FTS 目录（与 FctProgramBackup.Run 同一套规则）。</summary>
    private static string EffectiveSource(AppConfig cfg)
    {
        var det = AutoDetect.Get(AutoDetect.KeyFtsRoot);
        return det is { Found: true } ? det.Value : cfg.FctProgramSourceRoot;
    }

    public void Refresh2()
    {
        if (_refreshBusy) return;
        _refreshBusy = true;
        int gen = ++_refreshGen;
        var cfg = _engine.Config;
        var db = _engine.Db;
        Task.Run(() =>
        {
            try
            {
                var last = db.GetLatestFctProgramBackupOk();
                var backups = db.ListFctProgramBackups(50);
                UiAsync.Post(this, () =>
                {
                    try
                    {
                        if (IsDisposed || gen != _refreshGen) return;
                        ApplyBackupUi(cfg, last, backups);
                    }
                    finally { if (gen == _refreshGen) _refreshBusy = false; }
                });
            }
            catch (Exception ex)
            {
                Logger.Warning($"[备份页] 刷新失败: {ex.Message}");
                UiAsync.Post(this, () =>
                {
                    _refreshBusy = false;
                    // D5：失败必须可见——原实现只打日志，状态永驻「正在加载备份记录…」
                    if (!IsDisposed)
                        SetStatus("备份记录加载失败", $"{ex.Message}。下方可能是上一次的数据，点顶栏「刷新」重试。", bad: true);
                });
            }
        });
    }

    private void ApplyBackupUi(AppConfig cfg, FctProgramBackupRecord? last, List<FctProgramBackupRecord> backups)
    {
        if (_txtSource != null && !_txtSource.Focused) _txtSource.Text = cfg.FctProgramSourceRoot;
        if (_txtBackupDir != null && !_txtBackupDir.Focused) _txtBackupDir.Text = cfg.FctProgramBackupDir;
        var src = EffectiveSource(cfg);
        var srcNote = string.Equals(src, cfg.FctProgramSourceRoot, StringComparison.OrdinalIgnoreCase) ? src : $"{src}（自动识别）";
        var policy = cfg.FctProgramBackupEnabled ? $"自动每月一次，磁盘保留 {cfg.FctProgramBackupKeep} 份" : "自动备份已关闭";
        SetStatus(last == null ? "还没有备份过测试程序" : $"最近一次备份  {last.CreatedAt}",
            $"{policy}      {srcNote}  →  {cfg.FctProgramBackupDir}");
        FillBackupList(backups);
    }

    private void FillBackupList(List<FctProgramBackupRecord> backups)
    {
        _backupList.SuspendLayout();
        _backupList.Rows.Clear();
        foreach (var r in backups)
        {
            var st = r.Status != "ok" ? r.Status : (r.ZipExists ? "有文件" : "已清理");
            int i = _backupList.Rows.Add(r.CreatedAt, r.Trigger == FctProgramBackup.TriggerScheduled ? "自动" : "手动",
                ByteUtil.MbGb(r.ZipBytes), r.FileCount.ToString(), st, r.ZipPath);
            var row = _backupList.Rows[i];
            row.Tag = r;
            if (r.Status != "ok") row.DefaultCellStyle.ForeColor = Theme.Danger;
            else if (!r.ZipExists) row.DefaultCellStyle.ForeColor = Theme.TextFaint;
            row.Cells[5].Style.ForeColor = r.Status != "ok" ? Theme.Danger : Theme.TextFaint;
        }
        // 空状态：表格让位给一句居中的提示（原来把提示塞进第一行第一格，被列宽截断）
        bool empty = backups.Count == 0;
        _backupList.Visible = !empty;
        _emptyBackup.Visible = empty;
        _backupList.ResumeLayout();
    }

    private void BrowseInto(TextBox box, string title)
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = title,
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        var cur = (box.Text ?? "").Trim();
        if (Directory.Exists(cur)) dlg.SelectedPath = cur;
        var owner = FindForm();
        if (dlg.ShowDialog(owner) != DialogResult.OK) return;
        box.Text = dlg.SelectedPath;
    }



    private void SavePaths()
    {
        var src = (_txtSource?.Text ?? "").Trim();
        var dest = (_txtBackupDir?.Text ?? "").Trim();
        if (src.Length == 0 || dest.Length == 0)
        {
            MessageBox.Show("程序目录与备份目录都不能为空。", "保存目录",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            src = Path.GetFullPath(src);
            dest = Path.GetFullPath(dest);
        }
        catch (Exception ex)
        {
            MessageBox.Show("路径无效: " + ex.Message, "保存目录", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var cfg = _engine.Config;
        cfg.FctProgramSourceRoot = src;
        cfg.FctProgramBackupDir = dest;
        if (!cfg.Save())
        {
            MessageBox.Show("写入 config.json 失败，请查看日志。", "保存目录",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        if (_txtSource != null) _txtSource.Text = src;
        if (_txtBackupDir != null) _txtBackupDir.Text = dest;
        Logger.Info($"[备份页] 已保存目录 源={src} 备份到={dest}");
        Refresh2();
    }

    private void StartBackup()
    {
        if (_busy) return;
        var cfg = _engine.Config;
        if (!cfg.FctProgramBackupEnabled)
        {
            MessageBox.Show("测试程序备份已关闭（fct_program_backup_enabled=false）。", "备份",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _busy = true;
        _btnBackup.Enabled = false;
        SetStatus("正在备份…", $"正在压缩 {EffectiveSource(cfg)} → {cfg.FctProgramBackupDir}，大目录可能要几分钟");
        var db = _engine.Db;
        var sid = _engine.ResolvedStationId;
        Task.Run(() =>
        {
            // 审计修复：FctProgramBackup.Run 的入口路径解析（GetFullPath）在内部 try 之外，配置留空/非法会
            // 直接抛出；这里原本没有 try/catch → 未观察的 Task 异常 + _busy 永久 true、按钮永久变灰、无提示。
            FctProgramBackupResult rep;
            try { rep = FctProgramBackup.Run(db, cfg, sid, FctProgramBackup.TriggerManual); }
            catch (Exception ex)
            {
                Logger.Error($"[FTS备份] 立即备份异常: {ex.Message}");
                UiAsync.Post(this, () =>
                {
                    _busy = false;
                    _btnBackup.Enabled = true;
                    SetStatus("备份失败", ex.Message, bad: true);
                    MessageBox.Show($"备份失败：{ex.Message}", "备份", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                });
                return;
            }
            // 走 UiAsync.Post：它已处理"窗体已销毁 / 句柄未创建"，裸 BeginInvoke 在关窗瞬间会抛 ObjectDisposedException
            UiAsync.Post(this, () =>
            {
                _busy = false;
                _btnBackup.Enabled = true;
                Refresh2();
                MessageBox.Show(rep.Message, rep.Ok ? "备份完成" : "备份失败",
                    MessageBoxButtons.OK, rep.Ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            });
        });
    }

    private void OpenBackupDir()
    {
        var dir = _engine.Config.FctProgramBackupDir;
        try
        {
            Directory.CreateDirectory(dir);
            ShellOpen.Open(dir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "打开失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

}
