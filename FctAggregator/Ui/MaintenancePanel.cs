namespace FctAggregator;

/// <summary>收件箱里的一行：未确认的待办，或一条维修记录。</summary>
public sealed class InboxEntry
{
    public TodoItem? Todo;
    public MaintenanceRecord? Record;
    public string Title => Todo?.Title ?? Record?.FailItem ?? "";
}

/// <summary>
/// 待办 / 维修（v3.60.0 重构为收件箱）：左侧按状态筛选的列表（待确认 / 待办 / 持续跟踪 / 已完成 / 未知问题），
/// 右侧选中项详情——状态步骤条（点一下改状态）、关键信息、最近几次 FAIL（可开报告）、主操作。
/// 原四列拖拽看板的全部操作都还在：确认、改状态、编辑、删除、右键菜单；改状态仍弹同一个维修记录对话框填写。
/// </summary>
public class MaintenancePanel : Panel
{
    private readonly Engine _engine;
    private readonly PageHeader _header = new();
    private ComboBox _range = null!;
    private DateTime? _customFrom, _customTo;
    private bool _customRange;

    /// <summary>筛选：0 = 待确认（未确认的待办），其余对应 MaintenanceMeta.Statuses 的「待办 / 持续跟踪 / 已完成 / 未知问题」。</summary>
    private readonly Segmented _filter = new(new[] { "待确认", "待办", "持续跟踪", "已完成", "未知问题" });
    private static readonly string[] FilterStatus = { "", "open", "in_progress", "resolved", "unknown" };

    private ListBox _list = null!;
    private Label _listEmpty = null!;
    private Panel _detail = null!;
    private Label _detailEmpty = null!;
    private Label _title = null!, _titleHint = null!;
    private Segmented _steps = null!;
    private bool _stepsSuppress;
    private InfoList _info = null!;
    private DataGridView _recent = null!;
    private Label _recentLabel = null!;
    private Button _btnPrimary = null!, _btnSecondary = null!;

    private MaintenanceBoard.BoardSnapshot _snap = new();
    private volatile bool _refreshBusy;
    private int _refreshGen;
    private int _recentGen;

    public MaintenancePanel(Engine engine)
    {
        _engine = engine;
        BuildUi();
    }

    public int PendingTodoCount { get; private set; }
    public int OpenMaintenanceCount { get; private set; }
    public IReadOnlyList<InboxEntry> Entries => _list.Items.Cast<InboxEntry>().ToList();
    public int FilterIndex => _filter.Selected;

    private void BuildUi()
    {
        Padding = new Padding(16, 8, 16, 16);
        BackColor = Theme.Bg;

        _header.Headline = "正在加载待办…";
        _range = new ComboBox { Width = 120, DropDownStyle = ComboBoxStyle.DropDownList, Font = Theme.Body, AccessibleName = "待办区间" };
        _range.Items.AddRange(TodoRange.Presets(AppConfig.Instance.TodoScanDays).Cast<object>().ToArray());
        _range.SelectedIndex = 1;
        _range.SelectedIndexChanged += (_, _) => ApplyTodoRange();
        _header.AddAction(_range);
        var btnFromFail = _header.AddAction(Theme.MakeButton("从 FAIL 选择", 104));
        btnFromFail.Click += (_, _) => NewFromFailItems();
        var btnNew = _header.AddAction(Theme.MakeButton("新增记录", 92, primary: true));
        btnNew.Click += (_, _) => NewRecord();

        // ── 左：筛选 + 列表 ──
        var listCard = new SectionPanel("", 8) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, Theme.Gap, 0) };
        listCard.Content.Padding = new Padding(0, 4, 0, 4);
        var filterRow = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = Theme.Surface, Padding = new Padding(16, 6, 16, 10) };
        _filter.Location = new Point(16, 6);
        _filter.SelectedChanged += _ => FillList();
        filterRow.Controls.Add(_filter);
        _list = new ListBox
        {
            Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 64, BorderStyle = BorderStyle.None,
            BackColor = Theme.Surface, IntegralHeight = false, AccessibleName = "待办与维修记录",
        };
        _list.DrawItem += DrawEntry;
        _list.SelectedIndexChanged += (_, _) => ShowDetail(_list.SelectedItem as InboxEntry);
        _list.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            var i = _list.IndexFromPoint(e.Location);
            if (i < 0) return;
            _list.SelectedIndex = i;
            var entry = (InboxEntry)_list.Items[i];
            var menu = entry.Todo != null ? BuildTodoMenu(entry.Todo) : BuildRecordMenu(entry.Record!);
            menu.Show(_list, e.Location);
        };
        _list.DoubleClick += (_, _) => RunPrimary();
        _listEmpty = new Label
        {
            Dock = DockStyle.Fill, Visible = false, TextAlign = ContentAlignment.MiddleCenter, Font = Theme.Body,
            ForeColor = Theme.TextFaint, BackColor = Theme.Surface,
        };
        listCard.Content.Controls.Add(_list);
        listCard.Content.Controls.Add(_listEmpty);
        listCard.Content.Controls.Add(filterRow);

        // ── 右：详情 ──
        var detailCard = new SectionPanel("", 8) { Dock = DockStyle.Fill, Margin = new Padding(0) };
        detailCard.Content.Padding = new Padding(22, 6, 22, 14);
        _detail = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface };
        _detailEmpty = new Label
        {
            Dock = DockStyle.Fill, Visible = false, TextAlign = ContentAlignment.MiddleCenter, Font = Theme.Body,
            ForeColor = Theme.TextFaint, BackColor = Theme.Surface, Text = "在左侧选一条",
        };
        _title = new Label
        {
            Dock = DockStyle.Top, Height = 26, Font = Theme.CachedFont("Microsoft YaHei UI", 13F), ForeColor = Theme.TextMain,
            BackColor = Theme.Surface, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
        };
        _titleHint = new Label
        {
            Dock = DockStyle.Top, Height = 20, Font = Theme.Small, ForeColor = Theme.TextFaint, BackColor = Theme.Surface,
            AutoEllipsis = true, TextAlign = ContentAlignment.TopLeft,
        };
        var stepsRow = new Panel { Dock = DockStyle.Top, Height = 48, BackColor = Theme.Surface, Padding = new Padding(0, 8, 0, 8) };
        _steps = new Segmented(new[] { "待确认", "待办", "持续跟踪", "已完成", "未知问题" }) { Location = new Point(0, 8), Height = 32, Font = Theme.Body };
        _steps.SelectedChanged += OnStepClicked;
        stepsRow.Controls.Add(_steps);
        var stepsHint = new Label
        {
            Dock = DockStyle.Top, Height = 18, Font = Theme.Small, ForeColor = Theme.TextFaint, BackColor = Theme.Surface,
            Text = "点一个状态即可改状态（会弹出记录框，填负责人和处理措施）",
        };
        _info = new InfoList { Dock = DockStyle.Top, Height = 210 };
        _recentLabel = new Label
        {
            Dock = DockStyle.Top, Height = 30, Font = Theme.Small, ForeColor = Theme.TextFaint, BackColor = Theme.Surface,
            Text = "本月最近几次 FAIL", TextAlign = ContentAlignment.BottomLeft,
        };
        _recent = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToResizeRows = false,
            RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
            Font = Theme.Body, ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
        };
        _recent.Columns.Add("time", "时间"); _recent.Columns["time"]!.Width = 150;
        _recent.Columns.Add("value", "测量值"); _recent.Columns["value"]!.Width = 110;
        _recent.Columns.Add("sn", "SN"); _recent.Columns["sn"]!.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        var link = new DataGridViewLinkColumn
        {
            Name = "open", HeaderText = "", Text = "报告", UseColumnTextForLinkValue = true, Width = 56,
            LinkColor = Theme.Primary, ActiveLinkColor = Theme.Primary, VisitedLinkColor = Theme.Primary, LinkBehavior = LinkBehavior.HoverUnderline,
        };
        _recent.Columns.Add(link);
        foreach (DataGridViewColumn c in _recent.Columns) c.SortMode = DataGridViewColumnSortMode.NotSortable;
        _recent.CellContentClick += (_, e) => { if (e.RowIndex >= 0 && e.ColumnIndex == _recent.Columns["open"]!.Index) OpenReport(_recent.Rows[e.RowIndex].Tag as string); };
        _recent.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) OpenReport(_recent.Rows[e.RowIndex].Tag as string); };
        Theme.Apply(_recent, isPageRoot: false);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, BackColor = Theme.Surface, Padding = new Padding(0, 12, 0, 0), WrapContents = false };
        _btnPrimary = Theme.MakeButton("确认问题", 120, primary: true);
        _btnPrimary.Click += (_, _) => RunPrimary();
        _btnSecondary = Theme.MakeButton("删除", 92);
        _btnSecondary.Click += (_, _) => RunSecondary();
        _btnPrimary.Margin = new Padding(0, 0, 8, 0);
        actions.Controls.Add(_btnPrimary);
        actions.Controls.Add(_btnSecondary);

        // Dock=Top 逆序添加
        _detail.Controls.Add(_recent);
        _detail.Controls.Add(_recentLabel);
        _detail.Controls.Add(_info);
        _detail.Controls.Add(stepsHint);
        _detail.Controls.Add(stepsRow);
        _detail.Controls.Add(_titleHint);
        _detail.Controls.Add(_title);
        _detail.Controls.Add(actions);
        detailCard.Content.Controls.Add(_detail);
        detailCard.Content.Controls.Add(_detailEmpty);

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Bg,
            Tag = Theme.SkipTag, Margin = new Padding(0), Padding = new Padding(0),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 460f));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        body.Controls.Add(listCard, 0, 0);
        body.Controls.Add(detailCard, 1, 0);

        Controls.Add(body);
        Controls.Add(_header);
        ShowDetail(null);
    }

    // ───────────────────────── 数据 ─────────────────────────

    public void Refresh2()
    {
        if (_refreshBusy) return;
        _refreshBusy = true;
        int gen = ++_refreshGen;
        var from = _customRange ? _customFrom : null;
        var to = _customRange ? _customTo : null;
        Task.Run(() =>
        {
            try
            {
                var snap = MaintenanceBoard.LoadSnapshotFor(_engine, from, to);
                UiAsync.Post(this, () =>
                {
                    try
                    {
                        if (IsDisposed || gen != _refreshGen) return;
                        ApplySnapshot(snap);
                    }
                    finally { if (gen == _refreshGen) _refreshBusy = false; }
                });
            }
            catch (Exception ex)
            {
                Logger.Error($"待办页刷新失败: {ex.Message}");
                UiAsync.Post(this, () =>
                {
                    _refreshBusy = false;
                    _header.Headline = "待办加载失败";
                    _header.HeadlineColor = Theme.Danger;
                    _header.Detail = $"{ex.Message}。点「刷新」重试。";
                });
            }
        });
    }

    private void ApplySnapshot(MaintenanceBoard.BoardSnapshot snap)
    {
        _snap = snap;
        PendingTodoCount = snap.Todos.Count;
        OpenMaintenanceCount = snap.Counts.Where(kv => kv.Key != MaintenanceMeta.DoneStatus).Sum(kv => kv.Value);
        _filter.SetCount(0, snap.Todos.Count);
        for (int i = 1; i < FilterStatus.Length; i++)
            _filter.SetCount(i, snap.Counts.GetValueOrDefault(FilterStatus[i]));

        var range = _range.SelectedItem is TodoRange r ? r.Label : "";
        if (snap.TodoLoadFailed)
        {
            _header.Headline = "待办加载失败";
            _header.HeadlineColor = Theme.Danger;
            _header.Detail = "详见日志，点「刷新」重试。维修记录不受影响。";
        }
        else
        {
            _header.HeadlineColor = Theme.TextMain;
            _header.Headline = snap.Todos.Count > 0 ? $"{snap.Todos.Count} 条待办等你确认" : "没有待确认的待办";
            _header.Detail = $"待办区间 {range}      未完成维修 {OpenMaintenanceCount} 条      双击一条执行主操作，右键看全部操作";
        }
        FillList();
    }

    /// <summary>当前筛选下的条目：待确认 = 未确认待办；其余 = 对应状态的维修记录。</summary>
    public static List<InboxEntry> EntriesFor(MaintenanceBoard.BoardSnapshot snap, int filter)
    {
        if (filter <= 0) return snap.Todos.Select(t => new InboxEntry { Todo = t }).ToList();
        var key = FilterStatus[Math.Clamp(filter, 0, FilterStatus.Length - 1)];
        return (snap.Columns.GetValueOrDefault(key) ?? new List<MaintenanceRecord>())
            .Select(m => new InboxEntry { Record = m }).ToList();
    }

    private void FillList()
    {
        var keepTitle = (_list.SelectedItem as InboxEntry)?.Title;
        var keepId = (_list.SelectedItem as InboxEntry)?.Record?.Id ?? (_list.SelectedItem as InboxEntry)?.Todo?.Id;
        var entries = EntriesFor(_snap, _filter.Selected);
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var e in entries) _list.Items.Add(e);
        _list.EndUpdate();
        _list.Visible = entries.Count > 0;
        _listEmpty.Visible = entries.Count == 0;
        _listEmpty.Text = _filter.Selected == 0 ? "没有待确认的待办" : $"没有「{_filter.LabelOf(_filter.Selected).Split(' ')[0]}」的记录";
        int sel = entries.FindIndex(e => (e.Record?.Id ?? e.Todo?.Id) == keepId && e.Title == keepTitle);
        if (entries.Count > 0) _list.SelectedIndex = Math.Max(0, sel);
        else ShowDetail(null);
    }

    // ───────────────────────── 绘制列表 ─────────────────────────

    private void DrawEntry(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _list.Items.Count || _list.Items[e.Index] is not InboxEntry it) return;
        var g = e.Graphics;
        var r = e.Bounds;
        bool sel = (e.State & DrawItemState.Selected) != 0;
        using (var bg = new SolidBrush(sel ? Theme.GridSelection : Theme.Surface)) g.FillRectangle(bg, r);
        using (var sep = new Pen(Theme.Border)) g.DrawLine(sep, r.Left + 16, r.Bottom - 1, r.Right - 16, r.Bottom - 1);

        Color bar; string sub; string right;
        if (it.Todo is { } t)
        {
            bar = TodoGrouping.PriorityColorOf(t.SortCount);
            var counts = t.MonthCount >= RepeatFailMonth.Threshold ? $"本月 {t.MonthCount} 次" : $"{t.SortCount} 次不良";
            sub = $"{counts}    {Blank(t.Model)}    最近 {TimeUtil.Short(t.LastSeen)}" + (t.VariantCount > 1 ? $"    合并 {t.VariantCount} 项" : "");
            right = "未确认";
        }
        else
        {
            var m = it.Record!;
            bar = MaintenanceMeta.SeverityColorOf(m.Severity);
            var who = string.IsNullOrWhiteSpace(m.Resolver) ? "未指派" : m.Resolver;
            sub = $"{MaintenanceMeta.SeverityZhOf(m.Severity)}    {who}    {TimeUtil.Short(string.IsNullOrEmpty(m.UpdatedAt) ? m.CreatedAt : m.UpdatedAt)}";
            right = $"#{m.Id}";
        }
        using (var b = new SolidBrush(bar)) g.FillRectangle(b, r.Left, r.Top + 10, 3, r.Height - 20);
        int rw = TextRenderer.MeasureText(right, Theme.Small).Width;
        TextRenderer.DrawText(g, right, Theme.Small, new Rectangle(r.Right - 16 - rw, r.Top + 12, rw, 18),
            it.Todo != null ? Theme.Danger : Theme.TextFaint, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, it.Title, Theme.Body, new Rectangle(r.Left + 18, r.Top + 10, r.Width - 44 - rw, 22), Theme.TextMain,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, sub, Theme.Small, new Rectangle(r.Left + 18, r.Top + 34, r.Width - 34, 18), Theme.TextFaint,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private static string Blank(string? s) => string.IsNullOrWhiteSpace(s) ? "—" : s;

    // ───────────────────────── 详情 ─────────────────────────

    private void ShowDetail(InboxEntry? it)
    {
        _detail.Visible = it != null;
        _detailEmpty.Visible = it == null;
        if (it == null) return;

        _stepsSuppress = true;
        try
        {
            if (it.Todo is { } t)
            {
                _title.Text = t.Title;
                _titleHint.Text = $"首次 {TimeUtil.Short(t.FirstSeen)}    最近 {TimeUtil.Short(t.LastSeen)}    " +
                                  (t.RangeCount == t.TotalCount ? $"共 {t.TotalCount} 次" : $"区间内 {t.RangeCount} 次，累计 {t.TotalCount} 次");
                _steps.Selected = 0;
                var items = new List<(string, string, Color?)>
                {
                    ("优先级", $"{t.PriorityZh}（按不良次数）", null),
                    ("型号 / 机台", $"{Blank(t.Model)}    {Blank(t.StationId)}", null),
                };
                if (t.MonthCount > 0) items.Add(("本月", $"{t.MonthCount} 次" + (t.MonthCount >= RepeatFailMonth.Threshold ? "（重复故障）" : ""), t.MonthCount >= RepeatFailMonth.Threshold ? Theme.Danger : null));
                if (t.VariantCount > 1) items.Add(($"合并的同类项（{t.VariantCount}）", string.Join("\n", t.Variants.Take(6)) + (t.VariantCount > 6 ? $"\n…另有 {t.VariantCount - 6} 项" : ""), null));
                _info.SetItems(items);
                _btnPrimary.Text = "确认问题";
                _btnSecondary.Text = "删除此待办";
            }
            else
            {
                var m = it.Record!;
                _title.Text = m.FailItem;
                _titleHint.Text = $"#{m.Id}    记录于 {TimeUtil.Short(m.CreatedAt)}    更新 {TimeUtil.Short(string.IsNullOrEmpty(m.UpdatedAt) ? m.CreatedAt : m.UpdatedAt)}";
                var idx = Array.IndexOf(FilterStatus, MaintenanceMeta.Normalize(m.Status));
                _steps.Selected = Math.Max(1, idx);
                _info.SetItems(new (string, string, Color?)[]
                {
                    ("故障描述", Blank(m.FailReason), null),
                    ("负责人 / 严重度", $"{(string.IsNullOrWhiteSpace(m.Resolver) ? "未指派" : m.Resolver)}    {MaintenanceMeta.SeverityZhOf(m.Severity)}", null),
                    ("维修措施", Blank(m.Resolution), null),
                    ("备注", Blank(m.Notes), null),
                });
                _btnPrimary.Text = "编辑记录";
                _btnSecondary.Text = "删除";
            }
        }
        finally { _stepsSuppress = false; }
        LoadRecent(it);
    }

    /// <summary>右下「本月最近几次 FAIL」：后台查，回填时核对还是不是同一条。</summary>
    private void LoadRecent(InboxEntry it)
    {
        int gen = ++_recentGen;
        _recent.Rows.Clear();
        _recentLabel.Text = "本月最近几次 FAIL";
        var db = _engine.Db;
        Task.Run(() =>
        {
            List<FailItemDetail> rows;
            try
            {
                var (from, to) = RepeatFailMonth.Range(DateTime.Today);
                // 待办标题是合并后的短名，明细里是带编号的全名：标题 + 合并的同类项逐个查，合并后取最近 8 条
                var names = new List<string> { it.Title };
                if (it.Todo != null) names.AddRange(it.Todo.Variants);
                else if (it.Record != null && db.GetTodoByMaintenance(it.Record.Id) is { } linked) names.AddRange(linked.Variants);
                rows = names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase)
                    .SelectMany(n => db.ListRecentFailDetails(n, from, to, 8))
                    .GroupBy(f => (f.XmlPath, f.TestName)).Select(g => g.First())
                    .OrderByDescending(f => f.Ts, StringComparer.Ordinal).Take(8).ToList();
            }
            catch (Exception ex) { Logger.Warning($"[待办] 最近 FAIL 查询失败: {ex.Message}"); rows = new(); }
            UiAsync.Post(this, () =>
            {
                if (IsDisposed || gen != _recentGen) return;
                _recent.SuspendLayout();
                foreach (var f in rows)
                {
                    int i = _recent.Rows.Add(TimeUtil.Normalize(f.Ts) is { Length: > 0 } n ? n : f.Ts, f.ValueDisplay, f.Sn);
                    _recent.Rows[i].Tag = f.XmlPath;
                    if (f.Value is double v && RangeGauge.IsOut(v, f.LoLim, f.HiLim)) _recent.Rows[i].Cells["value"].Style.ForeColor = Theme.Danger;
                }
                _recent.ResumeLayout();
                _recentLabel.Text = rows.Count == 0 ? "本月没有这个测项的 FAIL 明细" : $"本月最近 {rows.Count} 次 FAIL（点「报告」看测试报告）";
            });
        });
    }

    private void OnStepClicked(int step)
    {
        if (_stepsSuppress || _list.SelectedItem is not InboxEntry it) return;
        var target = FilterStatus[step];
        // 先把步骤条拨回当前状态：真正改状态要等对话框确认，取消就什么都不变
        BeginInvoke(() =>
        {
            ShowDetail(it);
            if (target.Length == 0) return;
            if (it.Todo != null) ConfirmTodo(it.Todo, target);
            else if (MaintenanceMeta.Normalize(it.Record!.Status) != target) SetStatus(it.Record!, target);
        });
    }

    private void RunPrimary()
    {
        if (_list.SelectedItem is not InboxEntry it) return;
        if (it.Todo != null) ConfirmTodo(it.Todo, MaintenanceMeta.DefaultStatus);
        else EditRecord(it.Record!);
    }

    private void RunSecondary()
    {
        if (_list.SelectedItem is not InboxEntry it) return;
        if (it.Todo != null) DeleteTodoItem(it.Todo);
        else DeleteRecord(it.Record!);
    }

    private void OpenReport(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            MessageBox.Show($"文件不存在:\n{path}", "打开失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        using var dlg = new FctFailRanker.XmlViewerForm(path, _engine.Db);
        dlg.ShowDialog(FindForm());
    }

    /// <summary>从别的页面跳过来：切到「待确认」并选中同名待办（没有就停在列表顶部）。</summary>
    public void FocusTodo(string? title = null)
    {
        _filter.Selected = 0;
        if (string.IsNullOrEmpty(title)) return;
        for (int i = 0; i < _list.Items.Count; i++)
            if (_list.Items[i] is InboxEntry e && e.Title.Equals(title, StringComparison.OrdinalIgnoreCase)) { _list.SelectedIndex = i; break; }
    }

    // ───────────────────────── 操作（逻辑沿用原看板） ─────────────────────────

    private void ApplyTodoRange()
    {
        if (_range.SelectedItem is not TodoRange r) return;
        if (r.Label.StartsWith("自定义"))
        {
            using var dlg = new TodoRangeForm(_customFrom, _customTo);
            if (dlg.ShowDialog(this) != DialogResult.OK)
            {
                _range.SelectedIndex = 1;
                return;
            }
            _customFrom = dlg.From;
            _customTo = dlg.To;
            _customRange = true;
            Logger.Info($"[待办] 区间已设为 {_customFrom:yyyy-MM-dd} ~ {_customTo:yyyy-MM-dd}");
            Refresh2();
            return;
        }
        _customRange = r.From != null || r.To != null;
        _customFrom = r.From;
        _customTo = r.To;
        Refresh2();
    }

    private ContextMenuStrip BuildTodoMenu(TodoItem todo)
    {
        var menu = new ContextMenuStrip { Font = Font };
        menu.Items.Add(new ToolStripMenuItem(
            $"未确认不良 · 优先级{todo.PriorityZh} · {todo.SortCount} 次" +
            (todo.VariantCount > 1 ? $" · 合并 {todo.VariantCount} 项" : "")) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("确认问题（建维修记录）", null, (_, _) => ConfirmTodo(todo, MaintenanceMeta.DefaultStatus));
        foreach (var def in MaintenanceMeta.Statuses)
        {
            if (def.Key == MaintenanceMeta.DefaultStatus) continue;
            var key = def.Key;
            menu.Items.Add($"确认并置为 {def.Zh}", null, (_, _) => ConfirmTodo(todo, key));
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("删除此待办", null, (_, _) => DeleteTodoItem(todo));
        return menu;
    }

    private void DeleteTodoItem(TodoItem todo)
    {
        var msg = $"确定删除待办「{todo.Title}」？\n\n" +
                  $"该故障项累计 {todo.TotalCount} 次不良，删除后不再出现在待确认列表。\n" +
                  "若它已关联维修记录，记录本身不受影响。";
        if (MessageBox.Show(msg, "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        try
        {
            if (_engine.Db.DeleteTodo(todo.Id))
            {
                Logger.Info($"[待办] 删除待办 #{todo.Id}: {todo.Title}");
                Refresh2();
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"[待办] 删除失败: {ex.Message}");
            MessageBox.Show($"删除失败: {ex.Message}", "错误");
        }
    }

    private void ConfirmTodo(TodoItem todo, string targetStatus)
    {
        targetStatus = MaintenanceMeta.Normalize(targetStatus);
        var preset = new MaintenanceRecord
        {
            StationId = todo.StationId,
            FailItem = todo.Title,
            Severity = todo.SortCount >= TodoGrouping.HighThreshold ? "critical" : "major",
            Status = targetStatus,
        };
        using var dlg = new MaintenanceForm(_engine.ResolvedStationId, preset, null, ResolverCandidates(), _engine.Db);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var id = _engine.Db.AcknowledgeTodo(todo.Id, dlg.Result);
            foreach (var who in ResolverUtil.Split(dlg.Result.Resolver))
            {
                try { _engine.Db.AddResolver(who); } catch { }
            }
            Logger.Info($"[待办] 确认不良 -> 维修记录 #{id}（{MaintenanceMeta.ZhOf(dlg.Result.Status)}）: {todo.Title}" +
                        (todo.VariantCount > 1 ? $"（合并 {todo.VariantCount} 个同类项）" : ""));
            Refresh2();
        }
        catch (Exception ex)
        {
            Logger.Error($"[待办] 确认不良失败: {ex.Message}");
            MessageBox.Show($"创建维修记录失败: {ex.Message}", "错误");
        }
    }

    private void NewRecord()
    {
        using var dlg = new MaintenanceForm(_engine.ResolvedStationId, null, null, ResolverCandidates(), _engine.Db);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var id = _engine.Db.CreateMaintenance(dlg.Result);
            Logger.Info($"新增维修记录 #{id}: {dlg.Result.FailItem}");
            Refresh2();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"创建失败: {ex.Message}");
            Logger.Error($"新增维修记录失败: {ex.Message}");
        }
    }

    private void NewFromFailItems()
    {
        List<string> items;
        using (var picker = new FailItemPickerForm(_engine))
        {
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            items = picker.SelectedItems;
        }
        if (items.Count == 0) return;

        using var dlg = new MaintenanceForm(_engine.ResolvedStationId, null, items, ResolverCandidates(), _engine.Db);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        int ok = 0;
        var fails = new List<string>();
        try
        {
            foreach (var rec in dlg.BatchResults())
            {
                try
                {
                    var id = _engine.Db.CreateMaintenance(rec);
                    ok++;
                    Logger.Info($"新增维修记录 #{id}（来源 FAIL 故障项）: {rec.FailItem}");
                }
                catch (Exception ex)
                {
                    fails.Add($"{rec.FailItem}: {ex.Message}");
                    Logger.Error($"新增维修记录失败: {ex.Message}");
                }
            }
        }
        finally { Refresh2(); }

        if (fails.Count > 0)
            MessageBox.Show($"成功 {ok} 条，失败 {fails.Count} 条：\n" + string.Join("\n", fails.Take(5)), "提示");
        else
            MessageBox.Show($"已根据 FAIL 记录创建 {ok} 条维修记录。", "完成",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private List<string> ResolverCandidates()
    {
        try { return _engine.Db.ListResolvers(); }
        catch (Exception ex) { Logger.Warning($"读取维修人候选失败: {ex.Message}"); return new List<string>(); }
    }

    private void EditRecord(MaintenanceRecord m)
    {
        using var dlg = new MaintenanceForm(_engine.ResolvedStationId, m, null, ResolverCandidates(), _engine.Db);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            if (!_engine.Db.UpdateMaintenance(dlg.Result))
                MessageBox.Show($"记录 #{m.Id} 更新失败（可能已被删除）。", "提示");
            else
                Logger.Info($"编辑维修记录 #{m.Id}: {dlg.Result.FailItem}");
            Refresh2();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存失败: {ex.Message}");
            Logger.Error($"编辑维修记录失败: {ex.Message}");
        }
    }

    private ContextMenuStrip BuildRecordMenu(MaintenanceRecord m)
    {
        var menu = new ContextMenuStrip { Font = Font };
        menu.Items.Add(new ToolStripMenuItem($"#{m.Id}  {Ellipsis(m.FailItem, 24)}") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("编辑...", null, (_, _) => EditRecord(m));
        menu.Items.Add(new ToolStripSeparator());
        var currentKey = MaintenanceMeta.Normalize(m.Status);
        foreach (var def in MaintenanceMeta.Statuses)
        {
            var item = new ToolStripMenuItem($"标记为 {def.Zh}")
            {
                Enabled = def.Key != currentKey,
                Checked = def.Key == currentKey,
            };
            var key = def.Key;
            item.Click += (_, _) => SetStatus(m, key);
            menu.Items.Add(item);
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("删除", null, (_, _) => DeleteRecord(m));
        return menu;
    }

    private static string Ellipsis(string? s, int max)
    {
        s ??= "";
        return s.Length <= max ? s : s[..max] + "…";
    }

    private void SetStatus(MaintenanceRecord m, string status)
    {
        var edited = m.Clone();
        edited.Status = MaintenanceMeta.Normalize(status);
        using (var dlg = new MaintenanceForm(_engine.ResolvedStationId, edited, null, ResolverCandidates(), _engine.Db))
        {
            if (dlg.ShowDialog(this) == DialogResult.Cancel) return;
            edited = dlg.Result;
        }
        try
        {
            if (!_engine.Db.UpdateMaintenance(edited))
                MessageBox.Show($"记录 #{m.Id} 更新失败（可能已被删除）。", "提示");
            else
                Logger.Info($"维修记录 #{m.Id} 状态: {MaintenanceMeta.ZhOf(m.Status)} -> {MaintenanceMeta.ZhOf(edited.Status)}");
            Refresh2();
        }
        catch (Exception ex)
        {
            MessageBox.Show("状态更新失败: " + ex.Message);
            Logger.Error($"维修记录状态更新失败: {ex.Message}");
        }
    }

    private void DeleteRecord(MaintenanceRecord m)
    {
        int failCount = 0;
        try { failCount = _engine.Db.CountFailRecords(m.FailItem, m.StationId); }
        catch (Exception ex) { Logger.Warning($"查故障项 FAIL 数失败: {ex.Message}"); }

        var msg = $"确定删除维修记录 #{m.Id}（{m.FailItem}）？";
        if (failCount > 0)
            msg += $"\n\n该故障项在 FAIL 记录里还有 {failCount} 条真实不良，\n" +
                   "删掉本记录后它会以「待确认」重新出现（不良不可删除）。\n" +
                   "如果问题已解决，请改为把状态改成「已完成」。";

        if (MessageBox.Show(msg, "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        try
        {
            _engine.Db.DeleteMaintenance(m.Id);
            Logger.Info($"删除维修记录 #{m.Id}");
            Refresh2();
        }
        catch (Exception ex)
        {
            MessageBox.Show("删除失败: " + ex.Message);
            Logger.Error($"删除维修记录失败: {ex.Message}");
        }
    }
}

    public class MaintenanceForm : AppForm
    {
        public MaintenanceRecord Result { get; }

        private readonly bool _isEdit;
        private readonly List<string> _batchItems;
        private readonly List<string> _resolverPool;

        private TextBox _failItem = null!, _reason = null!;
        private TextBox _resolution = null!, _notes = null!;
        private TextBox _batchView = null!;
        private ComboBox _severity = null!, _status = null!, _resolver = null!;
        private readonly Database? _db;
        private CheckBox _mergeOne = null!;
        private DateTimePicker _date = null!;
        private Control _resolverHost = null!;

        private bool IsBatch => _batchItems.Count > 0;

        public MaintenanceForm(string stationId,
                               MaintenanceRecord? edit = null,
                               IEnumerable<string>? failItems = null,
                               IEnumerable<string>? resolvers = null,
                               Database? db = null)
        {
            _db = db;
            _isEdit = edit is { Id: > 0 };
            _batchItems = failItems?.Where(x => !string.IsNullOrWhiteSpace(x))
                                    .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
                                    .ToList() ?? new List<string>();
            _resolverPool = resolvers?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();

            Result = edit?.Clone() ?? new MaintenanceRecord { StationId = stationId, Status = MaintenanceMeta.DefaultStatus };
            if (!_isEdit && string.IsNullOrEmpty(Result.StationId)) Result.StationId = stationId;
            if (IsBatch) Result.FailItem = _batchItems[0];

        Text = _isEdit ? $"编辑维修记录 #{Result.Id}"
             : IsBatch ? $"新增维修记录（{_batchItems.Count} 个故障项）"
                       : "新增维修记录";
        Width = 470;
        Height = IsBatch ? 620 : 560;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        ShowInTaskbar = false;
        Font = Theme.CachedFont("Microsoft YaHei UI", 9F);
        BuildUi();
        LoadValues();
    }

    private void BuildUi()
    {
        int rows = IsBatch ? 9 : 8;
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(14), RowCount = rows,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < rows; i++)
        {
            bool tall = (IsBatch && i == 1) || i == 5 || i == 7;
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, tall ? 68 : 34));
        }

        var m = new Padding(3, 5, 3, 5);
        _date = new DateTimePicker
        {
            Dock = DockStyle.Fill, Format = DateTimePickerFormat.Custom,
            CustomFormat = "yyyy-MM-dd HH:mm", ShowUpDown = true, Value = DateTime.Now, Margin = m,
        };
        _failItem = new TextBox { Dock = DockStyle.Fill, Margin = m };
        _batchView = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, Margin = m,
            BackColor = Theme.ToolAltRow,
        };
        _reason = new TextBox { Dock = DockStyle.Fill, Margin = m };
        _severity = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = m };
        _severity.Items.AddRange(MaintenanceMeta.SeverityOrderZh.Cast<object>().ToArray());
        _resolver = new ComboBox
        {
            Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown, Margin = m,
            AutoCompleteMode = AutoCompleteMode.SuggestAppend,
            AutoCompleteSource = AutoCompleteSource.ListItems,
        };
        if (_resolverPool.Count > 0) _resolver.Items.AddRange(_resolverPool.Cast<object>().ToArray());
        var resolverHost = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0),
        };
        resolverHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        resolverHost.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 62));
        resolverHost.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        var btnPickWho = new Button
        {
            Dock = DockStyle.Fill, Text = "选择", Margin = new Padding(2, 5, 2, 5),
            BackColor = Theme.BrandRed, ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
        };
        btnPickWho.Click += (_, _) => PickResolvers();
        btnPickWho.Enabled = _db != null;
        var btnAddWho = new Button
        {
            Dock = DockStyle.Fill, Text = "+ 人员", Margin = new Padding(0, 5, 3, 5),
            BackColor = Theme.NearBlack, ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
        };
        btnAddWho.Click += (_, _) => ManageResolvers();
        btnAddWho.Enabled = _db != null;
        resolverHost.Controls.Add(_resolver, 0, 0);
        resolverHost.Controls.Add(btnPickWho, 1, 0);
        resolverHost.Controls.Add(btnAddWho, 2, 0);
        _resolverHost = resolverHost;

        _resolution = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, Margin = m };
        _status = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = m };
        _status.Items.AddRange(MaintenanceMeta.StatusItems());
        _notes = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, Margin = m };
        _mergeOne = new CheckBox
        {
            Dock = DockStyle.Fill, Margin = m,
            Text = $"合并为一条记录（否则建 {_batchItems.Count} 条，每个故障项一条）",
        };

        void AddRow(int r, string label, Control c)
        {
            var lbl = new Label
            {
                Text = label, Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft, AutoSize = false,
            };
            layout.Controls.Add(lbl, 0, r);
            layout.Controls.Add(c, 1, r);
        }
        AddRow(0, "记录日期 *:", _date);
        AddRow(1, IsBatch ? $"故障项目({_batchItems.Count}):" : "故障项目 *:", IsBatch ? _batchView : _failItem);
        AddRow(2, "故障描述:", _reason);
        AddRow(3, "严重程度:", _severity);
        AddRow(4, "维修人员:", _resolverHost);
        AddRow(5, "维修措施:", _resolution);
        AddRow(6, "当前状态:", _status);
        AddRow(7, "备注:", _notes);
        if (IsBatch) AddRow(8, "", _mergeOne);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(10),
        };
        var ok = new Button { Text = "保存", Width = 80, DialogResult = DialogResult.None };
        ok.Click += OnSave;
        var cancel = new Button { Text = "取消", Width = 80, DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        CancelButton = cancel;

        Controls.Add(layout);
        Controls.Add(buttons);
    }

    private void LoadValues()
    {
        _failItem.Text = Result.FailItem;
        _reason.Text = Result.FailReason;
        _resolver.Text = Result.Resolver;
        _resolution.Text = Result.Resolution;
        _notes.Text = Result.Notes;
        if (IsBatch)
            _batchView.Text = string.Join(Environment.NewLine, _batchItems.Select((x, i) => $"{i + 1}. {x}"));

        _severity.SelectedItem = MaintenanceMeta.SeverityZhOf(
            string.IsNullOrEmpty(Result.Severity) ? MaintenanceMeta.DefaultSeverity : Result.Severity);
        if (_severity.SelectedIndex < 0) _severity.SelectedIndex = 0;

        _status.SelectedItem = MaintenanceMeta.ZhOf(MaintenanceMeta.Normalize(Result.Status));
        if (_status.SelectedIndex < 0)
            _status.SelectedItem = MaintenanceMeta.ZhOf(MaintenanceMeta.DefaultStatus);

        if (!string.IsNullOrWhiteSpace(Result.CreatedAt) &&
            DateTime.TryParse(Result.CreatedAt, out var dt))
            _date.Value = dt;
    }

    private void PickResolvers()
    {
        if (_db == null) return;
        using var dlg = new ResolverPickerForm(_db, _resolver.Text);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        ReloadResolverItems(dlg.Result);
        _resolver.Text = dlg.Result;
    }

    private void ManageResolvers()
    {
        if (_db == null) return;
        var keep = _resolver.Text.Trim();
        using var dlg = new ResolverManagerForm(_db, keep);
        dlg.ShowDialog(this);
        if (!dlg.Changed) return;
        ReloadResolverItems(keep);
    }

    private void ReloadResolverItems(string keep)
    {
        if (_db == null) return;
        try
        {
            var items = _db.ListResolvers();
            _resolver.BeginUpdate();
            _resolver.Items.Clear();
            _resolver.Items.AddRange(items.Cast<object>().ToArray());
            _resolver.EndUpdate();
            var hit = items.FirstOrDefault(x => string.Equals(x, keep, StringComparison.OrdinalIgnoreCase));
            if (hit != null) _resolver.SelectedItem = hit; else _resolver.Text = keep;
        }
        catch (Exception ex) { Logger.Warning($"刷新维修人候选失败: {ex.Message}"); }
    }

    private void OnSave(object? sender, EventArgs e)
    {
        if (!IsBatch && string.IsNullOrWhiteSpace(_failItem.Text))
        {
            MessageBox.Show("故障项目为必填项。", "提示");
            return;
        }
        if (!IsBatch) Result.FailItem = _failItem.Text.Trim();
        Result.FailReason = _reason.Text.Trim();
        Result.Severity = MaintenanceMeta.SeverityKeyOf(_severity.SelectedItem?.ToString());
        Result.Resolver = ResolverUtil.Normalize(_resolver.Text);
        if (_db != null)
        {
            foreach (var who in ResolverUtil.Split(Result.Resolver))
            {
                try { if (_db.AddResolver(who)) Logger.Info($"维修人员名单自动新增: {who}"); }
                catch (Exception ex) { Logger.Warning($"自动登记维修人失败: {ex.Message}"); }
            }
        }
        Result.Resolution = _resolution.Text.Trim();
        Result.Notes = _notes.Text.Trim();
        Result.Status = MaintenanceMeta.KeyOf(_status.SelectedItem?.ToString());
        if (string.IsNullOrEmpty(Result.Status)) Result.Status = MaintenanceMeta.DefaultStatus;
        Result.CreatedAt = _date.Value.ToString("yyyy-MM-dd HH:mm:ss");
        DialogResult = DialogResult.OK;
        Close();
    }

    public List<MaintenanceRecord> BatchResults()
    {
        if (!IsBatch) return new List<MaintenanceRecord> { Result };

        if (_mergeOne.Checked)
        {
            var one = Result.Clone();
            one.FailItem = string.Join(" / ", _batchItems);
            return new List<MaintenanceRecord> { one };
        }
        return _batchItems.Select(item =>
        {
            var r = Result.Clone();
            r.Id = 0;
            r.FailItem = item;
            return r;
        }).ToList();
    }
}
