namespace FctAggregator;

/// <summary>同一测项的一组失败（FAIL 页左侧列表的一行）。</summary>
public sealed class FailGroup
{
    public string Name = "";
    /// <summary>按时间倒序。</summary>
    public List<FailItemDetail> Items = new();
    public List<string> Times = new();
    public int Month;
    public double? Lo, Hi;
    public string Unit = "";
    public string LastTime => Times.Count > 0 ? Times[0] : "";

    /// <summary>偏离方向：全部低于下限 / 全部高于上限 / 有高有低；没有数值或限值时为空。</summary>
    public string Direction
    {
        get
        {
            int low = 0, high = 0, n = 0;
            foreach (var it in Items)
            {
                if (it.Value is not double v) continue;
                var lo = it.LoLim ?? Lo;
                var hi = it.HiLim ?? Hi;
                if (lo is double l && v < l) low++;
                else if (hi is double h && v > h) high++;
                else continue;
                n++;
            }
            if (n == 0) return "";
            if (low == n) return n == 1 ? "低于下限" : "全部低于下限";
            if (high == n) return n == 1 ? "高于上限" : "全部高于上限";
            return "有高有低";
        }
    }

    public string LimitText
    {
        get
        {
            var u = Unit.Length > 0 ? " " + Unit : "";
            if (Lo is double l && Hi is double h) return $"{RangeGauge.Fmt(l)} ~ {RangeGauge.Fmt(h)}{u}";
            if (Lo is double l2) return $"≥ {RangeGauge.Fmt(l2)}{u}";
            if (Hi is double h2) return $"≤ {RangeGauge.Fmt(h2)}{u}";
            var txt = Items.Select(i => i.LimitDisplay).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            return txt ?? "";
        }
    }

    public string ValueRangeText
    {
        get
        {
            var vs = Items.Where(i => i.Value.HasValue).Select(i => i.Value!.Value).ToList();
            if (vs.Count == 0) return Items.Count > 0 ? Items[0].ValueDisplay : "";
            var u = Unit.Length > 0 ? " " + Unit : "";
            return vs.Count == 1 || vs.Min() == vs.Max()
                ? RangeGauge.Fmt(vs[0]) + u
                : $"{RangeGauge.Fmt(vs.Min())} ~ {RangeGauge.Fmt(vs.Max())}{u}";
        }
    }

    /// <summary>
    /// 分组：只取时间 ≥ fromInclusive（「yyyy-MM-dd HH:mm:ss」字符串比较；null = 全部）的明细，按测项合并；
    /// 次数多的在前，同次数最近发生的在前。限值取最近一次带限值的明细。
    /// </summary>
    public static List<FailGroup> Build(IEnumerable<FailItemDetail> rows, Func<FailItemDetail, string> timeOf,
        string? fromInclusive, Dictionary<string, int>? monthCounts = null)
    {
        var groups = new Dictionary<string, FailGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            var t = timeOf(r);
            if (fromInclusive != null && string.CompareOrdinal(t, fromInclusive) < 0) continue;
            var name = string.IsNullOrWhiteSpace(r.TestName) ? "（未知测项）" : r.TestName.Trim();
            if (!groups.TryGetValue(name, out var g)) groups[name] = g = new FailGroup { Name = name };
            g.Items.Add(r);
            g.Times.Add(t);
        }
        foreach (var g in groups.Values)
        {
            var order = g.Items.Select((it, i) => (it, t: g.Times[i])).OrderByDescending(x => x.t, StringComparer.Ordinal).ToList();
            g.Items = order.Select(x => x.it).ToList();
            g.Times = order.Select(x => x.t).ToList();
            var withLim = g.Items.FirstOrDefault(i => i.LoLim.HasValue || i.HiLim.HasValue);
            g.Lo = withLim?.LoLim;
            g.Hi = withLim?.HiLim;
            g.Unit = g.Items.Select(i => i.Unit).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u)) ?? "";
            g.Month = monthCounts != null ? RepeatFailMonth.Lookup(monthCounts, g.Name) : 0;
        }
        return groups.Values
            .OrderByDescending(g => g.Items.Count)
            .ThenByDescending(g => g.LastTime, StringComparer.Ordinal)
            .ToList();
    }
}

/// <summary>
/// FAIL 页（v3.60.0 重构）：左侧「按测项合并」的列表（次数、最近时间、限值），右侧选中测项的详情——
/// 下限 / 上限 / 测量值范围 / 偏离方向、限值刻度条（每次测量落在哪）、每次发生的明细（双击或点「报告」打开测试报告）。
/// 时间段：今天 / 近 7 天 / 本月 / 全部（最近 2000 条 FAIL 记录）。
/// </summary>
public sealed class FailListPanel : Panel
{
    private readonly Engine _engine;
    private readonly PageHeader _header = new();
    private readonly Segmented _period = new(new[] { "今天", "近 7 天", "本月", "全部" });
    private TextBox _search = null!;
    private ListBox _list = null!;
    private Label _listEmpty = null!;
    private Label _title = null!, _titleHint = null!;
    private InfoStrip _stats = null!;
    private RangeGauge _gauge = null!;
    private DataGridView _grid = null!;
    private Button _btnLatest = null!;
    private Panel _detailBody = null!;
    private Label _detailEmpty = null!;

    /// <summary>屏幕只取最近 N 条 FAIL 记录再展开其失败项（保持"最近"语义，防大库拖慢界面）。</summary>
    private const int RecentFailRecords = 2000;

    private List<FailItemDetail> _all = new();
    private Dictionary<string, int> _monthCounts = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<long, List<Database.VerdictRow>> _verdicts = new();
    private List<FailGroup> _groups = new();
    private string? _pendingSelect;

    /// <summary>判定色调 → 工业风主题色：机台蓝 / 产品红 / 中性灰（v3.65.0）。</summary>
    internal static Color VerdictColor(Judgment.VerdictView.VerdictTone tone) => tone switch
    {
        Judgment.VerdictView.VerdictTone.Machine => Theme.Primary,
        Judgment.VerdictView.VerdictTone.Product => Theme.Danger,
        _ => Theme.TextFaint,
    };

    /// <summary>一个测项组的组级判定（左行标识 / 详情第 5 格 / 明细表列共用同一次汇总）。</summary>
    private Judgment.VerdictView.GroupVerdict GroupVerdictFor(FailGroup g)
    {
        var rows = new List<Database.VerdictRow>();
        foreach (var it in g.Items)
        {
            if (!_verdicts.TryGetValue(it.RecordId, out var list)) continue;
            foreach (var v in list)
                if (v.TestName.Equals(g.Name, StringComparison.OrdinalIgnoreCase)) rows.Add(v);
        }
        return Judgment.VerdictView.Summarize(rows);
    }

    private volatile bool _loadBusy;
    private int _loadGen;
    private readonly Dictionary<FailItemDetail, string> _dispTimeCache = new();
    private System.Windows.Forms.Timer? _searchDebounce;

    public FailListPanel(Engine engine)
    {
        _engine = engine;
        BuildUi();
    }

    public IReadOnlyList<FailGroup> Groups => _groups;
    public string? SelectedName => _list.SelectedItem is FailGroup g ? g.Name : null;

    private void BuildUi()
    {
        Padding = new Padding(16, 8, 16, 16);
        BackColor = Theme.Bg;

        _header.Headline = "正在加载 FAIL 记录…";
        _search = new TextBox
        {
            Width = 240, PlaceholderText = "搜索测项 / SN / 型号",
            Font = Theme.Body, BorderStyle = BorderStyle.FixedSingle, AccessibleName = "搜索 FAIL 记录",
        };
        _searchDebounce = UiAsync.Debounce(_search, 250, Rebuild);
        _search.TextChanged += (_, _) => { _searchDebounce?.Stop(); _searchDebounce?.Start(); };
        _header.AddAction(_search);
        _header.AddAction(_period).Margin = new Padding(12, 3, 0, 0);
        _period.SelectedChanged += _ => Rebuild();

        // ── 左：测项列表 ──
        _list = new ListBox
        {
            Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 62, BorderStyle = BorderStyle.None,
            BackColor = Theme.Surface, IntegralHeight = false, AccessibleName = "失败测项",
        };
        _list.DrawItem += DrawGroupItem;
        _list.SelectedIndexChanged += (_, _) => ShowDetail(_list.SelectedItem as FailGroup);
        _listEmpty = new Label
        {
            Dock = DockStyle.Fill, Visible = false, TextAlign = ContentAlignment.MiddleCenter, Font = Theme.Body,
            ForeColor = Theme.TextFaint, BackColor = Theme.Surface,
        };
        var listCard = new SectionPanel("", 8) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, Theme.Gap, 0) };
        listCard.Content.Padding = new Padding(0, 0, 0, 4);
        listCard.Content.Controls.Add(_list);
        listCard.Content.Controls.Add(_listEmpty);

        // ── 右：详情 ──
        var detailCard = new SectionPanel("", 8) { Dock = DockStyle.Fill, Margin = new Padding(0) };
        detailCard.Content.Padding = new Padding(22, 6, 22, 8);
        _detailBody = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface };
        _detailEmpty = new Label
        {
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Font = Theme.Body,
            ForeColor = Theme.TextFaint, BackColor = Theme.Surface, Text = "在左侧选一个测项", Visible = false,
        };

        var titleRow = new Panel { Dock = DockStyle.Top, Height = 40, BackColor = Theme.Surface };
        _btnLatest = Theme.MakeButton("打开最近一次报告", 140, primary: true);
        _btnLatest.Dock = DockStyle.Right;
        _btnLatest.Click += (_, _) => { if (_list.SelectedItem is FailGroup g && g.Items.Count > 0) OpenXml(g.Items[0].XmlPath); };
        var btnHost = new Panel { Dock = DockStyle.Right, Width = 150, BackColor = Theme.Surface, Padding = new Padding(10, 4, 0, 4) };
        btnHost.Controls.Add(_btnLatest);
        _title = new Label
        {
            Dock = DockStyle.Top, Height = 24, Font = Theme.CachedFont("Microsoft YaHei UI", 13F), ForeColor = Theme.TextMain,
            BackColor = Theme.Surface, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
        };
        _titleHint = new Label
        {
            Dock = DockStyle.Top, Height = 16, Font = Theme.Small, ForeColor = Theme.TextFaint, BackColor = Theme.Surface,
            AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
        };
        var titleText = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface };
        titleText.Controls.Add(_titleHint);
        titleText.Controls.Add(_title);
        titleRow.Controls.Add(titleText);
        titleRow.Controls.Add(btnHost);

        _stats = new InfoStrip { Dock = DockStyle.Top, Height = 62 };
        var gaugeLabel = new Label
        {
            Dock = DockStyle.Top, Height = 22, Font = Theme.Small, ForeColor = Theme.TextFaint, BackColor = Theme.Surface,
            Text = "每次测量落在限值的位置（浅蓝带 = 合格区间，红线 = 超限）", TextAlign = ContentAlignment.BottomLeft,
        };
        _gauge = new RangeGauge { Dock = DockStyle.Top, Height = 44 };

        _grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToResizeRows = false,
            RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
            Font = Theme.Body, ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
        };
        void Col(string key, string head, int width, bool fill = false)
        {
            _grid.Columns.Add(key, head);
            var c = _grid.Columns[key]!;
            c.Width = width;
            c.SortMode = DataGridViewColumnSortMode.NotSortable;
            if (fill) { c.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill; c.MinimumWidth = 120; }
        }
        Col("time", "时间", 128);
        Col("value", "测量值", 100);
        Col("limit", "限值", 110);
        Col("verdict", "判定", 110);
        Col("sn", "SN", 200, fill: true);
        Col("model", "型号", 84);
        var link = new DataGridViewLinkColumn
        {
            Name = "open", HeaderText = "", Text = "报告", UseColumnTextForLinkValue = true, Width = 56,
            LinkColor = Theme.Primary, ActiveLinkColor = Theme.Primary, VisitedLinkColor = Theme.Primary,
            LinkBehavior = LinkBehavior.HoverUnderline, SortMode = DataGridViewColumnSortMode.NotSortable,
        };
        _grid.Columns.Add(link);
        _grid.Columns["value"]!.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0 && _grid.Rows[e.RowIndex].Tag is string p) OpenXml(p); };
        _grid.CellContentClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex == _grid.Columns["open"]!.Index && _grid.Rows[e.RowIndex].Tag is string p) OpenXml(p);
        };
        _grid.SelectionChanged += (_, _) => HighlightSelected();
        Theme.Apply(_grid, isPageRoot: false);
        var gridLabel = new Label
        {
            Dock = DockStyle.Top, Height = 30, Font = Theme.Small, ForeColor = Theme.TextFaint, BackColor = Theme.Surface,
            Text = "每次发生（双击一行打开测试报告）", TextAlign = ContentAlignment.BottomLeft,
        };

        // Dock=Top 逆序添加
        _detailBody.Controls.Add(_grid);
        _detailBody.Controls.Add(gridLabel);
        _detailBody.Controls.Add(_gauge);
        _detailBody.Controls.Add(gaugeLabel);
        _detailBody.Controls.Add(_stats);
        _detailBody.Controls.Add(titleRow);
        detailCard.Content.Controls.Add(_detailBody);
        detailCard.Content.Controls.Add(_detailEmpty);

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Bg,
            Tag = Theme.SkipTag, Margin = new Padding(0), Padding = new Padding(0),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 420f));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        body.Controls.Add(listCard, 0, 0);
        body.Controls.Add(detailCard, 1, 0);

        Controls.Add(body);
        Controls.Add(_header);
        ShowDetail(null);
    }

    /// <summary>从别的页面跳过来看某个测项：今天有就停在「今天」，否则切到「全部」。</summary>
    public void FocusItem(string testName)
    {
        _pendingSelect = string.IsNullOrWhiteSpace(testName) ? null : testName;
        if (_pendingSelect == null) return;
        if (_all.Count > 0) ApplyPendingSelect();
    }

    private void ApplyPendingSelect()
    {
        if (_pendingSelect == null) return;
        var name = _pendingSelect;
        if (!_groups.Any(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) && _period.Selected != 3)
            _period.Selected = 3; // 触发 Rebuild
        for (int i = 0; i < _list.Items.Count; i++)
            if (_list.Items[i] is FailGroup g && g.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                _list.SelectedIndex = i;
                break;
            }
        _pendingSelect = null;
    }

    public void Refresh2()
    {
        if (_loadBusy) return;
        _loadBusy = true;
        int gen = ++_loadGen;
        var sid = _engine.ResolvedStationId;
        var db = _engine.Db;
        Task.Run(() =>
        {
            List<FailItemDetail> rows;
            Dictionary<string, int> monthCounts;
            Dictionary<long, List<Database.VerdictRow>> verdicts;
            try
            {
                rows = db.QueryFailItemDetails(sid, recentRecords: RecentFailRecords);
                var (from, to) = RepeatFailMonth.Range(DateTime.Today);
                monthCounts = db.CountFailDetailsByName(from, to, sid);
                try { verdicts = db.ListVerdictsForRecords(rows.Select(r => r.RecordId)); }
                catch (Exception ex) { Logger.Warning($"FAIL 页判定加载失败（界面照显）: {ex.Message}"); verdicts = new(); }
            }
            catch (Exception ex)
            {
                Logger.Error($"FAIL 记录加载失败: {ex.Message}");
                UiAsync.Post(this, () =>
                {
                    try
                    {
                        if (IsDisposed) return;
                        _header.Headline = "FAIL 记录加载失败";
                        _header.HeadlineColor = Theme.Danger;
                        _header.Detail = $"{ex.Message}。下方显示的仍是上一次的数据，点「刷新」重试。";
                    }
                    catch { }
                    finally { _loadBusy = false; }
                });
                return;
            }
            UiAsync.Post(this, () =>
            {
                try
                {
                    if (IsDisposed || gen != _loadGen) return;
                    _all = rows;
                    _monthCounts = monthCounts;
                    _verdicts = verdicts;
                    _dispTimeCache.Clear();
                    Rebuild();
                    ApplyPendingSelect();
                }
                catch (Exception ex) { Logger.Error($"FAIL 记录刷新回写失败: {ex.Message}"); }
                finally { _loadBusy = false; }
            });
        });
    }

    private string DisplayTime(FailItemDetail f)
    {
        if (_dispTimeCache.TryGetValue(f, out var cached)) return cached;
        var fnTime = TimeUtil.ExtractFileNameTime(f.XmlPath);
        var t = fnTime.Length > 0 ? fnTime : (TimeUtil.Normalize(f.Ts) is { Length: > 0 } n ? n : f.Ts);
        _dispTimeCache[f] = t;
        return t;
    }

    /// <summary>时间段起点：今天 / 近 7 天 / 本月 / 全部（null）。</summary>
    public static string? PeriodStart(int period, DateTime today) => period switch
    {
        0 => today.ToString("yyyy-MM-dd") + " 00:00:00",
        1 => today.AddDays(-6).ToString("yyyy-MM-dd") + " 00:00:00",
        2 => new DateTime(today.Year, today.Month, 1).ToString("yyyy-MM-dd") + " 00:00:00",
        _ => null,
    };

    private static readonly string[] PeriodZh = { "今天", "近 7 天", "本月", "最近 2000 条记录里" };

    private void Rebuild()
    {
        var keep = SelectedName;
        var keys = _search.Text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool Hit(string s) => keys.All(k => (s ?? "").Contains(k, StringComparison.OrdinalIgnoreCase));
        var src = keys.Length == 0 ? _all : _all.Where(f => Hit(f.TestName) || Hit(f.Sn) || Hit(f.Model)).ToList();
        _groups = FailGroup.Build(src, DisplayTime, PeriodStart(_period.Selected, DateTime.Today), _monthCounts);

        int total = _groups.Sum(g => g.Items.Count);
        _header.HeadlineColor = Theme.TextMain;
        var when = PeriodZh[_period.Selected];
        _header.Headline = total == 0
            ? (keys.Length > 0 ? "没有找到匹配的失败项" : $"{when}没有 FAIL")
            : $"{when} {total:N0} 个失败项，{_groups.Count} 个测项";
        _header.Detail = keys.Length > 0
            ? $"搜索「{string.Join(" ", keys)}」。清空搜索框看全部。"
            : "按测项合并，次数多的在前。选中一个测项看每次测量落在限值的哪里。";

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var g in _groups) _list.Items.Add(g);
        _list.EndUpdate();
        _listEmpty.Visible = _groups.Count == 0;
        _list.Visible = _groups.Count > 0;
        _listEmpty.Text = keys.Length > 0 ? "没有匹配的测项" : $"{when}没有 FAIL，可以切到「全部」看更早的记录";

        int sel = keep == null ? 0 : _groups.FindIndex(g => g.Name.Equals(keep, StringComparison.OrdinalIgnoreCase));
        if (_groups.Count > 0) _list.SelectedIndex = Math.Max(0, sel);
        else ShowDetail(null);
    }

    private void DrawGroupItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _list.Items.Count || _list.Items[e.Index] is not FailGroup g) return;
        var gfx = e.Graphics;
        bool sel = (e.State & DrawItemState.Selected) != 0;
        var r = e.Bounds;
        using (var bg = new SolidBrush(sel ? Theme.GridSelection : Theme.Surface)) gfx.FillRectangle(bg, r);
        using (var sep = new Pen(Theme.Border)) gfx.DrawLine(sep, r.Left + 16, r.Bottom - 1, r.Right - 16, r.Bottom - 1);
        if (sel) using (var bar = new SolidBrush(Theme.Primary)) gfx.FillRectangle(bar, r.Left, r.Top, 3, r.Height);

        var countText = g.Items.Count.ToString();
        var countFont = Theme.CachedFont(Theme.NumberFamily, 18F);
        int cw = Math.Max(40, TextRenderer.MeasureText(countText, countFont).Width);
        bool hot = g.Items.Count >= 3 || g.Month >= RepeatFailMonth.Threshold;
        TextRenderer.DrawText(gfx, countText, countFont, new Rectangle(r.Right - 16 - cw, r.Top, cw, r.Height),
            hot ? Theme.Danger : Theme.TextMain, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        int textW = r.Width - 32 - cw - 8;
        TextRenderer.DrawText(gfx, g.Name, Theme.Body, new Rectangle(r.Left + 16, r.Top + 10, textW, 22), Theme.TextMain,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        var sub = $"最近 {FailListPanelTime.Short(g.LastTime, DateTime.Today)}" +
                  (g.LimitText.Length > 0 ? $"    限值 {g.LimitText}" : "") +
                  (g.Month > 0 ? $"    本月 {g.Month} 次" : "");
        TextRenderer.DrawText(gfx, sub, Theme.Small, new Rectangle(r.Left + 16, r.Top + 33, textW, 18), Theme.TextFaint,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        // v3.65.0 判定签跟在统计文字后面：机台蓝 / 产品红 / 低置信灰（与详情格同一份汇总）
        var gv = GroupVerdictFor(g);
        if (gv.Total > 0 && gv.Kind != Judgment.VerdictKind.Uncertain)
        {
            var chip = Judgment.VerdictView.Chip(gv.Kind) + (gv.Awaiting ? "…" : "");
            int subW = Math.Min(textW, TextRenderer.MeasureText(gfx, sub, Theme.Small).Width + 10);
            int chipX = r.Left + 16 + subW;
            if (chipX + 40 < r.Right - 16 - cw)
                TextRenderer.DrawText(gfx, chip, Theme.Small, new Rectangle(chipX, r.Top + 33, 60, 18),
                    VerdictColor(Judgment.VerdictView.ToneOf(gv.Kind, gv.Confidence)),
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    private void ShowDetail(FailGroup? g)
    {
        _detailBody.Visible = g != null;
        _detailEmpty.Visible = g == null;
        if (g == null) return;

        _title.Text = g.Name;
        var gv = GroupVerdictFor(g);
        _titleHint.Text = $"{PeriodZh[_period.Selected]} {g.Items.Count} 次" + (g.Month > 0 ? $"    本月 {g.Month} 次" : "")
            + (gv.TopEvidence.Length > 0 ? $"    依据：{gv.TopEvidence}" : "");
        var dir = g.Direction;
        _stats.SetItems(new (string, string, Color?)[]
        {
            ("限值", g.LimitText.Length > 0 ? g.LimitText : "—", null),
            ("测量值", g.ValueRangeText.Length > 0 ? g.ValueRangeText : "—", dir.Length > 0 ? Theme.Danger : null),
            ("偏离方向", dir.Length > 0 ? dir : "—", null),
            ("最近", FailListPanelTime.Short(g.LastTime, DateTime.Today), null),
            // v3.65.0 第 5 格：组级判定（多数派），没判过的老记录显示「—」不制造噪音
            ("判定", gv.Total > 0 ? Judgment.VerdictView.Label(gv.Kind, gv.Confidence, gv.Awaiting) : "—",
                gv.Total > 0 ? VerdictColor(Judgment.VerdictView.ToneOf(gv.Kind, gv.Confidence)) : (Color?)null),
        });
        _gauge.SetData(g.Lo, g.Hi, g.Items.Where(i => i.Value.HasValue).Select(i => i.Value!.Value));

        _grid.SuspendLayout();
        _grid.Rows.Clear();
        for (int i = 0; i < g.Items.Count; i++)
        {
            var it = g.Items[i];
            // v3.65.0 行级判定：同一记录的同名测项判定行取置信度最高那条；没判过留空
            Database.VerdictRow? best = null;
            if (_verdicts.TryGetValue(it.RecordId, out var vlist))
                foreach (var vv in vlist)
                    if (vv.TestName.Equals(g.Name, StringComparison.OrdinalIgnoreCase) && (best == null || vv.Confidence > best.Confidence))
                        best = vv;
            var vKind = best == null ? Judgment.VerdictKind.Uncertain : Judgment.VerdictView.KindOf(best.Verdict);
            var verdictText = best == null ? "" : Judgment.VerdictView.Label(vKind, best.Confidence, best.AwaitingRetest, withConfidence: false);
            int ri = _grid.Rows.Add(FailListPanelTime.Short(g.Times[i], DateTime.Today), it.ValueDisplay, it.LimitDisplay,
                verdictText, it.Sn, it.Model);
            var row = _grid.Rows[ri];
            row.Tag = it.XmlPath;
            row.Cells["time"].Style.ForeColor = Theme.TextFaint;
            row.Cells["limit"].Style.ForeColor = Theme.TextFaint;
            row.Cells["sn"].Style.ForeColor = Theme.TextSub;
            if (it.Value is double v && RangeGauge.IsOut(v, it.LoLim ?? g.Lo, it.HiLim ?? g.Hi))
                row.Cells["value"].Style.ForeColor = Theme.Danger;
            if (best != null)
            {
                row.Cells["verdict"].Style.ForeColor = VerdictColor(Judgment.VerdictView.ToneOf(vKind, best.Confidence));
                var evidence = Judgment.VerdictRules.DeserializeEvidence(best.EvidenceJson);
                if (evidence.Count > 0)
                    row.Cells["verdict"].ToolTipText = "依据：" + string.Join("；", evidence.Take(3).Select(e => e.Text));
            }
            if (!it.HasDetail) row.DefaultCellStyle.ForeColor = Theme.TextFaint;
        }
        _grid.ResumeLayout();
        _btnLatest.Enabled = g.Items.Count > 0 && File.Exists(g.Items[0].XmlPath);
    }

    /// <summary>表格选中一行时，刻度条上把那一次加粗。</summary>
    private void HighlightSelected()
    {
        if (_list.SelectedItem is not FailGroup g || _grid.CurrentRow == null) return;
        var it = g.Items.ElementAtOrDefault(_grid.CurrentRow.Index);
        if (it?.Value is not double) return;
        var values = g.Items.Where(i => i.Value.HasValue).ToList();
        _gauge.SetData(g.Lo, g.Hi, values.Select(i => i.Value!.Value), values.IndexOf(it));
    }

    private void OpenXml(string path)
    {
        if (!File.Exists(path))
        {
            MessageBox.Show($"文件不存在:\n{path}", "打开失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        using var dlg = new FctFailRanker.XmlViewerForm(path, _engine.Db);
        dlg.ShowDialog(FindForm());
    }

    /// <summary>兼容旧调用：时间列缩写（见 <see cref="FailListPanelTime.Short"/>）。</summary>
    public static string ShortTime(string full, DateTime today) => FailListPanelTime.Short(full, today);
}

public static class FailListPanelTime
{
    /// <summary>当天只显示「HH:mm:ss」，当年其它天「MM-dd HH:mm:ss」，跨年保留完整日期。</summary>
    public static string Short(string full, DateTime today)
    {
        if (string.IsNullOrEmpty(full) || full.Length < 16 || full[4] != '-') return full ?? "";
        if (full.Length >= 19 && full.StartsWith(today.ToString("yyyy-MM-dd"), StringComparison.Ordinal)) return full[11..19];
        if (full.StartsWith(today.Year.ToString(), StringComparison.Ordinal) && full.Length >= 19) return full[5..19];
        return full;
    }
}

/// <summary>一排「灰色小标签 / 正文大一号值」（FAIL 详情：限值 · 测量值 · 偏离方向 · 最近），列间细竖线。</summary>
public sealed class InfoStrip : Control
{
    private List<(string Key, string Value, Color? Color)> _items = new();

    public InfoStrip()
    {
        DoubleBuffered = true;
        BackColor = Theme.Surface;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public IReadOnlyList<(string Key, string Value, Color? Color)> Items => _items;

    public void SetItems(IEnumerable<(string Key, string Value, Color? Color)> items)
    {
        _items = items.ToList();
        AccessibleDescription = string.Join("；", _items.Select(i => $"{i.Key} {i.Value}"));
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
            var g = e.Graphics;
            using (var bg = new SolidBrush(BackColor)) g.FillRectangle(bg, ClientRectangle);
            if (_items.Count == 0) return;
            int colW = Width / _items.Count;
            using var sep = new Pen(Theme.Border);
            var valueFont = Theme.CachedFont("Microsoft YaHei UI", 12F);
            for (int i = 0; i < _items.Count; i++)
            {
                int x = i * colW + (i == 0 ? 0 : 16);
                if (i > 0) g.DrawLine(sep, i * colW, 10, i * colW, Height - 10);
                TextRenderer.DrawText(g, _items[i].Key, Theme.Small, new Rectangle(x, 10, colW - 24, 18), Theme.TextFaint,
                    TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, _items[i].Value, valueFont, new Rectangle(x, 30, colW - 24, 24), _items[i].Color ?? Theme.TextMain,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
        }
        catch (Exception ex) { Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}"); }
    }
}
