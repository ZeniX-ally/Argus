using System.Xml;
using System.Windows.Forms;
using System.Drawing.Drawing2D;
using FctAggregator;

namespace FctFailRanker;

/// <summary>
/// 测试报告窗口（v3.60.0 重构：左摘要 + 右明细）。
/// 左栏固定：SN、结论（PASS / FAIL 大字）、机台 / 时间 / 总耗时、这台当日第几次（可打开上一次），
/// 每个失败项一张卡——测量值、限值刻度条（落在哪、偏了多少）、本月次数、较上一次。
/// 右栏分页：全部测项（默认只看失败附近，可切全部）/ 章节耗时（条形 + 对照上次）/ 原始 XML。
/// 数据加载（重复次数、同台上次对照、章节）沿用原实现。
/// </summary>
public class XmlViewerForm : AppForm
{
    private const string IgnoredHint = "不计入不良";
    // IgnoredFailSteps 单一来源已收敛至 FctAggregator.FailedTestExtractor（阶段3C 共享内核）
    /// <summary>「只看失败附近」时每个失败项前后各保留几行。</summary>
    public const int NearRows = 2;

    private readonly string _path;
    private readonly ReportData _data;
    private readonly Database? _db;
    /// <summary>本记录各测项的判责行（test_name 小写 → 行）。null = 没查过/库里没有（v3.65.0）。</summary>
    private readonly Dictionary<string, Database.VerdictRow>? _verdicts;
    private readonly Dictionary<string, int> _monthCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<FailItemDetail>> _recent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _itemShift = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<XmlParser.ReportChapter> _priorChapters = new();
    private UnitRetest.Place _place = new();

    private DataGridView _report = null!;
    private Segmented _rowMode = null!;
    private NavBar _tabs = null!;
    private Panel[] _tabPages = null!;
    private TextBox? _raw;
    private Control _tabActions = null!;

    public bool IsPass => _data.PanelStatus.Equals("Passed", StringComparison.OrdinalIgnoreCase);
    public int FailCount => _data.FailCount;
    public int ReportRowCount => _report.Rows.Count;

    public XmlViewerForm(string path, Database? db = null)
    {
        _path = path;
        _db = db;
        _data = Parse(path);
        _verdicts = LoadVerdicts();
        LoadRepeatContext();
        LoadUnitContext();

        Text = "测试报告 — " + Path.GetFileName(path);
        // 同 MainForm：工作区是设备像素，AutoScale 会再乘一次缩放系数，必须先折算回逻辑像素
        var uiScale = UiScreenFit.AutoScaleFactor(this);
        var wa = UiScreenFit.LogicalWorkArea(
            (Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800)).Size, uiScale);
        ClientSize = new Size(Math.Min(1280, Math.Max(900, wa.Width - 80)), Math.Min(820, Math.Max(620, wa.Height - 80)));
        MinimumSize = new Size(Math.Min(900, wa.Width), Math.Min(560, wa.Height));
        StartPosition = FormStartPosition.CenterParent;
        Font = Theme.Body;
        BackColor = Theme.Bg;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        try
        {
            var ico = Path.Combine(AppContext.BaseDirectory, "app_icon.ico");
            if (File.Exists(ico)) Icon = new Icon(ico);
        }
        catch { }

        var right = BuildDetail();
        var left = BuildSummary();
        Controls.Add(right);
        Controls.Add(left);
    }

    // ───────────────────────── 数据（沿用原实现） ─────────────────────────

    /// <summary>v3.65.0：按 xml_path 反查 record_id，再取该记录全部判定。失败返回 null（卡照画，不显示判定签）。</summary>
    private Dictionary<string, Database.VerdictRow>? LoadVerdicts()
    {
        if (_db == null) return null;
        try
        {
            if (!_db.GetRecordIdsByPaths(new[] { _path }).TryGetValue(_path, out var rid) || rid <= 0) return null;
            var map = new Dictionary<string, Database.VerdictRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in _db.ListVerdictsForRecord(rid))
                if (!map.TryGetValue(v.TestName, out var cur) || v.Confidence > cur.Confidence)
                    map[v.TestName] = v;
            return map.Count > 0 ? map : null;
        }
        catch (Exception ex) { Logger.Warning($"[报告] 判定加载失败（界面照显）: {ex.Message}"); return null; }
    }

    private void LoadRepeatContext()
    {
        if (_db == null) return;
        try
        {
            var (from, to) = RepeatFailMonth.Range(DateTime.Today);
            foreach (var kv in _db.CountFailDetailsByName(from, to))
                _monthCounts[kv.Key] = kv.Value;
            foreach (var t in _data.Tests)
            {
                if (!t.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrWhiteSpace(t.Name) || _recent.ContainsKey(t.Name)) continue;
                _recent[t.Name] = _db.ListRecentFailDetails(t.Name, from, to, 5);
            }
        }
        catch (Exception ex) { Logger.Warning($"[报告] 本月重复次数加载失败: {ex.Message}"); }
    }

    private void LoadUnitContext()
    {
        if (_db == null || string.IsNullOrWhiteSpace(_data.Sn)) return;
        try
        {
            var runs = _db.ListUnitRuns(_data.Sn);
            _place = UnitRetest.Locate(runs, _path);
            var order = (_data.Timestamp ?? "").Replace('T', ' ');
            foreach (var t in _data.Tests)
            {
                if (!t.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase) || IsIgnored(t.Name)) continue;
                if (string.IsNullOrWhiteSpace(t.Name) || _itemShift.ContainsKey(t.Name)) continue;
                var prior = _db.FindPriorItem(_data.Sn, t.Name, _path, order);
                if (prior == null) continue;
                var hasCur = UnitRetest.TryNum(t.Value, out var cur);
                double? lo = UnitRetest.TryNum(t.Lolim, out var loV) ? loV : prior.Lo;
                double? hi = UnitRetest.TryNum(t.Hilim, out var hiV) ? hiV : prior.Hi;
                var move = UnitRetest.Judge(hasCur ? cur : null, prior.Value, lo, hi);
                var text = UnitRetest.FormatItemShift(prior.ValueText, prior.Value, move);
                if (text.Length > 0) _itemShift[t.Name] = text;
            }
            if (_place.Previous != null && _data.Chapters.Count > 0 && File.Exists(_place.Previous.XmlPath))
            {
                var prev = XmlParser.ParseReport(_place.Previous.XmlPath);
                if (!prev.Error) _priorChapters.AddRange(prev.Chapters);
            }
        }
        catch (Exception ex) { Logger.Warning($"[报告] 同台上次对照加载失败: {ex.Message}"); }
    }

    // ───────────────────────── 左栏：摘要 + 失败项卡 ─────────────────────────

    private Control BuildSummary()
    {
        var host = new Panel { Dock = DockStyle.Left, Width = 380, BackColor = Theme.Surface };
        host.Paint += (_, e) => { using var p = new Pen(Theme.Border); e.Graphics.DrawLine(p, host.Width - 1, 0, host.Width - 1, host.Height); };

        var top = new Panel { Dock = DockStyle.Top, Height = 250, BackColor = Theme.Surface, Padding = new Padding(26, 20, 22, 12) };
        top.Paint += (_, e) => { using var p = new Pen(Theme.Border); e.Graphics.DrawLine(p, 0, top.Height - 1, top.Width, top.Height - 1); };
        var sn = new Label
        {
            Dock = DockStyle.Top, Height = 26, AutoSize = false, AutoEllipsis = true, Font = Theme.CachedFont(Theme.NumberFamily, 11.5F),
            ForeColor = Theme.TextMain, BackColor = Theme.Surface, Cursor = Cursors.IBeam, AccessibleName = "SN",
            Text = string.IsNullOrEmpty(_data.Sn) ? Path.GetFileName(_path) : _data.Sn,
        };
        var snMenu = new ContextMenuStrip();
        snMenu.Items.Add("复制 SN", null, (_, _) => TrySetClipboard(_data.Sn));
        snMenu.Items.Add("复制文件名", null, (_, _) => TrySetClipboard(Path.GetFileName(_path)));
        snMenu.Items.Add("复制完整路径", null, (_, _) => TrySetClipboard(_path));
        sn.ContextMenuStrip = snMenu;
        string verdict = IsPass ? "PASS" : (_data.PanelStatus == "" ? "UNKNOWN" : _data.PanelStatus.Equals("Failed", StringComparison.OrdinalIgnoreCase) ? "FAIL" : _data.PanelStatus.ToUpperInvariant());
        var verdictLabel = new Label
        {
            Dock = DockStyle.Top, Height = 58, AutoSize = false, Font = Theme.Verdict, Text = verdict,
            ForeColor = IsPass ? Theme.Success : Theme.Danger, BackColor = Theme.Surface, TextAlign = ContentAlignment.MiddleLeft,
            AccessibleName = "结论 " + verdict,
        };

        var kv = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, BackColor = Theme.Surface, Margin = new Padding(0), Padding = new Padding(0, 6, 0, 0),
        };
        kv.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));
        kv.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Row(string k, Control v)
        {
            int r = kv.RowCount++;
            kv.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            kv.Controls.Add(new Label { Text = k, Font = Theme.Small, ForeColor = Theme.TextFaint, BackColor = Theme.Surface, AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, r);
            v.Dock = DockStyle.Fill;
            kv.Controls.Add(v, 1, r);
        }
        Label Val(string s) => new() { Text = string.IsNullOrEmpty(s) ? "—" : s, Font = Theme.Body, ForeColor = Theme.TextMain, BackColor = Theme.Surface, AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        Row("机台", Val(_data.Tester));
        Row("时间", Val((_data.Timestamp ?? "").Replace('T', ' ').Split('.')[0]));
        Row("总耗时", Val(_data.TotalSeconds is double tot ? $"{tot:0.0} 秒" : ""));
        Row("这台", BuildPlaceRow());
        // 末尾补一行吸收剩余高度：否则最后一行被拉高，标签垂直居中、值贴顶，两者错位
        kv.RowCount++;
        kv.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        top.Controls.Add(kv);
        top.Controls.Add(verdictLabel);
        top.Controls.Add(sn);

        int ignored = _data.Tests.Count(t => t.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase) && IsIgnored(t.Name));
        int passed = _data.Tests.Count(t => t.Status.Equals("Passed", StringComparison.OrdinalIgnoreCase));
        var countLine = new Label
        {
            Dock = DockStyle.Top, Height = 40, Font = Theme.Small, ForeColor = Theme.TextFaint, BackColor = Theme.Surface,
            Padding = new Padding(26, 14, 0, 0), AutoSize = false,
            Text = (_data.FailCount > 0 ? $"{_data.FailCount} 个失败项" : "没有计入不良的失败项") +
                   $"      共 {_data.Tests.Count} 项，通过 {passed}" + (ignored > 0 ? $"，排除 {ignored}（{IgnoredHint}）" : ""),
        };

        var cards = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
            BackColor = Theme.Surface, Padding = new Padding(18, 0, 6, 12),
        };
        var fails = _data.Tests.Where(t => t.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase) && !IsIgnored(t.Name)).ToList();
        foreach (var t in fails)
        {
            Database.VerdictRow? vrow = null;
            if (_verdicts != null && _verdicts.TryGetValue(t.Name, out var vr)) vrow = vr;
            var card = new FailItemCard(t.Name, t.Value, t.Lolim, t.Hilim, t.Unit,
                RepeatFailMonth.Lookup(_monthCounts, t.Name), _itemShift.GetValueOrDefault(t.Name) ?? "", vrow)
            { Width = host.Width - 46, Margin = new Padding(0, 0, 0, 10) };
            var name = t.Name;
            card.Click += (_, _) => SelectTest(name);
            var tips = new List<string>();
            if (_recent.TryGetValue(t.Name, out var recent) && recent.Count > 0)
                tips.Add("本月最近：\n" + string.Join("\n", recent.Select(r => $"{r.Ts}   {r.Sn}   {r.ValueDisplay}")));
            if (vrow != null)
            {
                var evidence = FctAggregator.Judgment.VerdictRules.DeserializeEvidence(vrow.EvidenceJson);
                if (evidence.Count > 0)
                    tips.Add("判定依据：\n" + string.Join("\n", evidence.Take(5).Select(e => "· " + e.Text)));
            }
            if (tips.Count > 0)
                new ToolTip { AutoPopDelay = 15000 }.SetToolTip(card, string.Join("\n\n", tips));
            cards.Controls.Add(card);
        }
        if (fails.Count == 0)
            cards.Controls.Add(new Label
            {
                Text = IsPass ? "所有测项通过。" : "整体状态不是 PASS，但没有找到计入不良的失败测项，请看右侧全部测项。",
                Font = Theme.Body, ForeColor = Theme.TextFaint, BackColor = Theme.Surface, AutoSize = false,
                Width = host.Width - 60, Height = 60, Margin = new Padding(8, 4, 0, 0),
            });
        cards.Resize += (_, _) => { foreach (Control c in cards.Controls) c.Width = Math.Max(200, cards.ClientSize.Width - 24); };

        host.Controls.Add(cards);
        host.Controls.Add(countLine);
        host.Controls.Add(top);
        return host;
    }

    private Control BuildPlaceRow()
    {
        string text;
        if (string.IsNullOrWhiteSpace(_data.Sn)) text = "没有序列号，不能对照上次";
        else if (_db == null) text = "未连接记录库";
        else if (!_place.Found) text = "库里没有这台的记录";
        else if (_place.Previous == null) text = UnitRetest.FormatOrdinal(_place) + "，没有更早的测试";
        else text = UnitRetest.FormatOrdinal(_place);

        var row = new Panel { BackColor = Theme.Surface, Margin = new Padding(0) };
        var lbl = new Label { Text = text, Font = Theme.Body, ForeColor = Theme.TextMain, BackColor = Theme.Surface, AutoSize = true, Location = new Point(0, 2) };
        row.Controls.Add(lbl);
        var prevPath = _place.Previous?.XmlPath;
        if (!string.IsNullOrEmpty(prevPath) && File.Exists(prevPath))
        {
            var day = UnitRetest.DayKey(_place.Current?.Timestamp, _place.Current?.TestDate);
            var link = new LinkLabel
            {
                Text = "打开上一次 ›", AutoSize = true, Font = Theme.Body, BackColor = Theme.Surface,
                LinkColor = Theme.Primary, ActiveLinkColor = Theme.Primary, VisitedLinkColor = Theme.Primary, LinkBehavior = LinkBehavior.HoverUnderline,
            };
            new ToolTip().SetToolTip(link, UnitRetest.FormatPrevious(_place.Previous!, day));
            link.LinkClicked += (_, _) =>
            {
                try
                {
                    using var dlg = new XmlViewerForm(prevPath, _db);
                    dlg.ShowDialog(this);
                }
                catch (Exception ex) { MessageBox.Show("打开失败: " + ex.Message); }
            };
            row.Controls.Add(link);
            row.Layout += (_, _) => link.Location = new Point(lbl.Right + 10, 2);
        }
        return row;
    }

    // ───────────────────────── 右栏：分页明细 ─────────────────────────

    private Control BuildDetail()
    {
        var host = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };

        var bar = new Panel { Dock = DockStyle.Top, Height = Theme.TopBarHeight, BackColor = Theme.Surface, Padding = new Padding(8, 0, 16, 0) };
        bar.Paint += (_, e) => { using var p = new Pen(Theme.Border); e.Graphics.DrawLine(p, 0, bar.Height - 1, bar.Width, bar.Height - 1); };
        _tabs = new NavBar(new[] { "全部测项", "章节耗时", "原始 XML" }) { Dock = DockStyle.Fill };
        _tabs.PageRequested += ShowTab;

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
            BackColor = Theme.Surface, Padding = new Padding(0, 11, 0, 0),
        };
        _rowMode = new Segmented(new[] { "只看失败附近", "全部" }) { Height = 30, Font = Theme.Body, Margin = new Padding(0, 0, 8, 0) };
        _rowMode.Width = _rowMode.PreferredWidth();
        _rowMode.Selected = _data.FailCount > 0 ? 0 : 1;
        _rowMode.SelectedChanged += _ => FillReport();
        var btnCopy = Theme.MakeButton("复制全部", 88);
        btnCopy.Margin = new Padding(0, 0, 8, 0);
        btnCopy.Click += (_, _) => CopyAll();
        var btnExt = Theme.MakeButton("用默认程序打开", 126);
        btnExt.Margin = new Padding(0);
        btnExt.Click += (_, _) => OpenExternal();
        actions.Controls.Add(_rowMode);
        actions.Controls.Add(btnCopy);
        actions.Controls.Add(btnExt);
        _tabActions = _rowMode;
        bar.Controls.Add(_tabs);
        bar.Controls.Add(actions);

        // 页 0：全部测项
        _report = BuildReport();
        var p0 = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(16) };
        var card0 = new SectionPanel("", 8) { Dock = DockStyle.Fill };
        card0.Content.Padding = new Padding(8, 0, 8, 4);
        card0.Content.Controls.Add(_report);
        p0.Controls.Add(card0);

        // 页 1：章节耗时
        var p1 = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(16), Visible = false };
        var card1 = new SectionPanel(_data.TotalSeconds is double t ? $"章节耗时    共 {t:0.0} 秒" : "章节耗时", 44) { Dock = DockStyle.Fill };
        card1.Content.Padding = new Padding(8, 0, 8, 4);
        card1.Content.Controls.Add(BuildChapters());
        p1.Controls.Add(card1);

        // 页 2：原始 XML（切到时才读文件）
        var p2 = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(16), Visible = false };

        _tabPages = new[] { p0, p1, p2 };
        host.Controls.Add(p2);
        host.Controls.Add(p1);
        host.Controls.Add(p0);
        host.Controls.Add(bar);
        FillReport();
        return host;
    }

    private void ShowTab(int i)
    {
        _tabs.Selected = i;
        for (int k = 0; k < _tabPages.Length; k++) _tabPages[k].Visible = k == i;
        _tabActions.Visible = i == 0;
        if (i == 2 && _raw == null)
        {
            _raw = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                Font = Theme.CachedFont(Theme.Mono.FontFamily.Name, 9.5F), BackColor = Theme.Surface, ForeColor = Theme.TextMain,
                BorderStyle = BorderStyle.None,
            };
            try { _raw.Text = File.ReadAllText(_path); }
            catch (Exception ex) { _raw.Text = "读取失败: " + ex.Message; }
            var card = new SectionPanel("", 8) { Dock = DockStyle.Fill };
            card.Content.Padding = new Padding(16, 4, 4, 4);
            card.Content.Controls.Add(_raw);
            _tabPages[2].Controls.Add(card);
        }
    }

    /// <summary>选中某个测项（左侧失败卡点击）：切回测项页并滚到那一行。</summary>
    private void SelectTest(string name)
    {
        ShowTab(0);
        foreach (DataGridViewRow r in _report.Rows)
            if (r.Tag is TestItem t && t.Name == name)
            {
                _report.ClearSelection();
                r.Selected = true;
                _report.CurrentCell = r.Cells[1];
                _report.FirstDisplayedScrollingRowIndex = Math.Max(0, r.Index - 2);
                break;
            }
    }

    /// <summary>「只看失败附近」要保留的行号：每个失败项前后各 <see cref="NearRows"/> 行。</summary>
    public static bool[] NearMask(IReadOnlyList<bool> isFail, int around = NearRows)
    {
        var keep = new bool[isFail.Count];
        for (int i = 0; i < isFail.Count; i++)
            if (isFail[i])
                for (int k = Math.Max(0, i - around); k <= Math.Min(isFail.Count - 1, i + around); k++) keep[k] = true;
        return keep;
    }

    private DataGridView BuildReport()
    {
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
            AllowUserToResizeRows = false, RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, Font = Theme.Body,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithoutHeaderText, ShowCellToolTips = true,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
        };
        void Col(string name, string header, float weight, int min, DataGridViewContentAlignment align)
        {
            var c = new DataGridViewTextBoxColumn
            {
                Name = name, HeaderText = header, FillWeight = weight, MinimumWidth = min,
                SortMode = DataGridViewColumnSortMode.NotSortable,
            };
            c.DefaultCellStyle.Alignment = align;
            c.HeaderCell.Style.Alignment = align;
            grid.Columns.Add(c);
        }
        Col("idx", "#", 6, 40, DataGridViewContentAlignment.MiddleRight);
        Col("name", "测试项", 42, 220, DataGridViewContentAlignment.MiddleLeft);
        Col("value", "测量值", 13, 88, DataGridViewContentAlignment.MiddleRight);
        Col("lo", "下限", 10, 64, DataGridViewContentAlignment.MiddleRight);
        Col("hi", "上限", 10, 64, DataGridViewContentAlignment.MiddleRight);
        Col("unit", "单位", 6, 56, DataGridViewContentAlignment.MiddleLeft);
        Col("status", "状态", 9, 64, DataGridViewContentAlignment.MiddleLeft);
        Col("month", "本月", 9, 64, DataGridViewContentAlignment.MiddleLeft);
        Col("shift", "较上次", 15, 100, DataGridViewContentAlignment.MiddleLeft);
        Theme.Apply(grid, isPageRoot: false);

        var menu = new ContextMenuStrip();
        menu.Items.Add("复制选中行", null, (_, _) =>
        {
            if (grid.CurrentRow == null) return;
            TrySetClipboard(string.Join("\t", grid.CurrentRow.Cells.Cast<DataGridViewCell>().Select(c => c.Value?.ToString() ?? "")));
        });
        menu.Items.Add("复制全部", null, (_, _) => CopyAll());
        grid.ContextMenuStrip = menu;
        return grid;
    }

    private void FillReport()
    {
        bool near = _rowMode.Selected == 0;
        var isFail = _data.Tests.Select(t => t.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase)).ToList();
        var keep = near ? NearMask(isFail) : Enumerable.Repeat(true, isFail.Count).ToArray();

        _report.SuspendLayout();
        _report.Rows.Clear();
        int skipped = 0;
        void Fold()
        {
            if (skipped == 0) return;
            int ri = _report.Rows.Add("…", $"中间 {skipped} 项通过，已折叠（切到「全部」查看）", "", "", "", "", "", "", "");
            _report.Rows[ri].DefaultCellStyle.ForeColor = Theme.TextFaint;
            skipped = 0;
        }
        for (int i = 0; i < _data.Tests.Count; i++)
        {
            if (!keep[i]) { skipped++; continue; }
            Fold();
            var t = _data.Tests[i];
            bool fail = isFail[i];
            bool ignored = fail && IsIgnored(t.Name);
            string status = fail ? (ignored ? "排除" : "FAIL") : (string.IsNullOrEmpty(t.Status) ? "—" : t.Status.Equals("Passed", StringComparison.OrdinalIgnoreCase) ? "PASS" : t.Status.ToUpperInvariant());
            int monthN = fail ? RepeatFailMonth.Lookup(_monthCounts, t.Name) : 0;
            _itemShift.TryGetValue(t.Name, out var shift);
            int ri = _report.Rows.Add(
                (i + 1).ToString(),
                string.IsNullOrEmpty(t.Name) ? "—" : t.Name,
                string.IsNullOrEmpty(t.Value) ? "—" : t.Value,
                string.IsNullOrEmpty(t.Lolim) ? "—" : t.Lolim,
                string.IsNullOrEmpty(t.Hilim) ? "—" : t.Hilim,
                string.IsNullOrEmpty(t.Unit) ? "" : t.Unit,
                status,
                monthN > 0 ? $"{monthN} 次" : "",
                shift ?? "");
            var row = _report.Rows[ri];
            row.Tag = t;
            if (fail && !ignored)
            {
                row.DefaultCellStyle.ForeColor = Theme.Danger;
                row.DefaultCellStyle.SelectionForeColor = Theme.Danger;
            }
            else
            {
                row.Cells["idx"].Style.ForeColor = Theme.TextFaint;
                row.Cells["lo"].Style.ForeColor = Theme.TextFaint;
                row.Cells["hi"].Style.ForeColor = Theme.TextFaint;
                row.Cells["unit"].Style.ForeColor = Theme.TextFaint;
                row.Cells["status"].Style.ForeColor = ignored ? Theme.Warning : Theme.TextFaint;
                row.Cells["shift"].Style.ForeColor = Theme.TextFaint;
            }
            row.Cells["status"].ToolTipText = ignored ? IgnoredHint : status;
            row.Cells["name"].ToolTipText = t.Name;
            if (monthN > 0 && _recent.TryGetValue(t.Name, out var recent) && recent.Count > 0)
                row.Cells["month"].ToolTipText = string.Join("\n", recent.Select(r => $"{r.Ts}   {r.Sn}   {r.ValueDisplay}"));
        }
        Fold();
        _report.ResumeLayout();
    }

    private Control BuildChapters()
    {
        if (_data.Chapters.Count == 0)
            return new Label
            {
                Dock = DockStyle.Fill, Text = "这份报告没有章节耗时", TextAlign = ContentAlignment.MiddleCenter,
                Font = Theme.Body, ForeColor = Theme.TextFaint, BackColor = Theme.Surface,
            };
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToResizeRows = false,
            RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
            Font = Theme.Body, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
        };
        void Col(string name, string header, float weight, int min, DataGridViewContentAlignment align)
        {
            var c = new DataGridViewTextBoxColumn { Name = name, HeaderText = header, FillWeight = weight, MinimumWidth = min, SortMode = DataGridViewColumnSortMode.NotSortable };
            c.DefaultCellStyle.Alignment = align;
            c.HeaderCell.Style.Alignment = align;
            grid.Columns.Add(c);
        }
        Col("name", "章节", 30, 160, DataGridViewContentAlignment.MiddleLeft);
        Col("bar", "", 34, 120, DataGridViewContentAlignment.MiddleLeft);
        Col("sec", "耗时", 10, 72, DataGridViewContentAlignment.MiddleRight);
        Col("share", "占比", 9, 60, DataGridViewContentAlignment.MiddleRight);
        Col("prev", "上次", 9, 72, DataGridViewContentAlignment.MiddleRight);
        Col("delta", "差值", 9, 72, DataGridViewContentAlignment.MiddleRight);
        var max = _data.Chapters.Max(c => c.Seconds);
        foreach (var c in _data.Chapters.OrderByDescending(c => c.Seconds))
        {
            var share = XmlParser.ChapterShare(c.Seconds, _data.TotalSeconds);
            var priorSec = UnitRetest.PriorChapterSeconds(_priorChapters, c.Name);
            int ri = grid.Rows.Add(c.Name, "", $"{c.Seconds:0.0} 秒", share is double p ? $"{p:0.0}%" : "—",
                priorSec is double ps ? $"{ps:0.0} 秒" : "—", priorSec is double pd ? UnitRetest.FormatDelta(c.Seconds, pd) : "—");
            grid.Rows[ri].Tag = max > 0 ? c.Seconds / max : 0.0;
            grid.Rows[ri].Cells["prev"].Style.ForeColor = Theme.TextFaint;
        }
        // 条形列：最长的一章黑色，其余中性灰
        grid.CellPainting += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex != grid.Columns["bar"]!.Index || e.Graphics == null) return;
            e.PaintBackground(e.CellBounds, true);
            var frac = grid.Rows[e.RowIndex].Tag is double f ? f : 0;
            var r = e.CellBounds;
            int w = (int)((r.Width - 16) * frac);
            using var b = new SolidBrush(e.RowIndex == 0 ? Theme.TextMain : Theme.ChartPass);
            e.Graphics.FillRectangle(b, r.X + 8, r.Y + r.Height / 2 - 4, Math.Max(2, w), 8);
            e.Handled = true;
        };
        Theme.Apply(grid, isPageRoot: false);
        return grid;
    }

    private void CopyAll()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("#\t测试项\t测量值\t下限\t上限\t单位\t状态\t本月\t较上次");
        for (int i = 0; i < _data.Tests.Count; i++)
        {
            var t = _data.Tests[i];
            bool fail = t.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase);
            sb.AppendLine(string.Join("\t", i + 1, t.Name, t.Value, t.Lolim, t.Hilim, t.Unit, t.Status,
                fail ? RepeatFailMonth.Lookup(_monthCounts, t.Name).ToString() : "", _itemShift.GetValueOrDefault(t.Name) ?? ""));
        }
        TrySetClipboard(sb.ToString());
    }

    private static void TrySetClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); }
        catch { try { Clipboard.SetDataObject(text, true); } catch { } }
    }

    private void OpenExternal()
    {
        try { ShellOpen.Open(_path); }
        catch (Exception ex) { MessageBox.Show("打开失败: " + ex.Message); }
    }

    // UI 显示层标注（「不计入不良」）：沿用 OrdinalIgnoreCase 不敏感匹配——比解析口径宽松是为了
    // 让历史已入库的小写变体也能被正确标识，不影响采集/统计口径本身。
    private static bool IsIgnored(string name)
    {
        foreach (var ig in FctAggregator.FailedTestExtractor.IgnoredFailSteps)
            if (name.Contains(ig, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private class ReportData
    {
        public string Timestamp = "", User = "", Tester = "", PanelStatus = "", Sn = "";
        public int FailCount;
        public double? TotalSeconds;
        public List<XmlParser.ReportChapter> Chapters = new();
        public List<TestItem> Tests = new();
    }

    private class TestItem
    {
        public string Name = "", Value = "", Lolim = "", Hilim = "", Unit = "", Status = "";
    }

    private static ReportData Parse(string path)
    {
        var src = XmlParser.ParseReport(path);
        var d = new ReportData
        {
            Timestamp = src.BatchTimestamp,
            User = src.FactoryUser,
            Tester = src.Tester,
            PanelStatus = src.PanelStatus,
            Sn = src.Sn,
            TotalSeconds = src.TotalSeconds,
            Chapters = src.Chapters,
        };
        foreach (var t in src.Tests)
        {
            d.Tests.Add(new TestItem
            {
                Name = t.Name, Value = t.Value, Lolim = t.Lolim, Hilim = t.Hilim, Unit = t.Unit, Status = t.Status,
            });
            if (t.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase) && !IsIgnored(t.Name))
                d.FailCount++;
        }
        return d;
    }
}

/// <summary>报告左栏的失败项卡：名称 + 本月次数 / 大号测量值 / 限值刻度条 / 偏了多少 + 较上次。
/// v3.65.0：右上角判定签（机台蓝 / 产品红 / 低置信灰），依据进悬浮提示。</summary>
public sealed class FailItemCard : Control
{
    private readonly string _name, _valueText, _unit, _shift;
    private readonly double? _value, _lo, _hi;
    private readonly int _month;
    private readonly Database.VerdictRow? _verdict;
    private readonly RangeGauge _gauge = new() { LabelValues = false };

    public FailItemCard(string name, string value, string lo, string hi, string unit, int month, string shift,
        Database.VerdictRow? verdict = null)
    {
        _name = name; _valueText = value; _unit = unit ?? ""; _month = month; _shift = shift ?? "";
        _verdict = verdict;
        _value = UnitRetest.TryNum(value, out var v) ? v : null;
        _lo = UnitRetest.TryNum(lo, out var l) ? l : null;
        _hi = UnitRetest.TryNum(hi, out var h) ? h : null;
        Height = 140;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        BackColor = Theme.Surface;
        AccessibleName = $"失败项 {name}，测量值 {value}{_unit}，{Deviation}";
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        _gauge.SetData(_lo, _hi, _value is double x ? new[] { x } : Array.Empty<double>());
        _gauge.Bounds = new Rectangle(14, 70, Width - 28, 40);
        _gauge.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        _gauge.Click += (_, e) => OnClick(e);
        Controls.Add(_gauge);
    }

    /// <summary>「低于下限 0.70」「高于上限 0.3」；值或限值不是数字时为空。</summary>
    public string Deviation
    {
        get
        {
            if (_value is not double v) return "";
            if (_lo is double l && v < l) return $"低于下限 {RangeGauge.Fmt(l - v)}";
            if (_hi is double h && v > h) return $"高于上限 {RangeGauge.Fmt(v - h)}";
            return "";
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        _gauge.Width = Math.Max(40, Width - 28);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
            var g = e.Graphics;
            Theme.DrawCard(g, ClientRectangle);
            using (var bar = new SolidBrush(Theme.Danger)) g.FillRectangle(bar, 0, 0, 3, Height);
            var monthText = _month > 0 ? $"本月 {_month} 次" : "";
            int mw = monthText.Length > 0 ? TextRenderer.MeasureText(monthText, Theme.Small).Width : 0;
            if (mw > 0)
                TextRenderer.DrawText(g, monthText, Theme.Small, new Rectangle(Width - 14 - mw, 12, mw, 18),
                    _month >= RepeatFailMonth.Threshold ? Theme.Danger : Theme.TextFaint, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            // v3.65.0 判定签：顶行最右，月次数左移避让。低置信灰显，「待复测」带省略尾
            if (_verdict != null)
            {
                var kind = FctAggregator.Judgment.VerdictView.KindOf(_verdict.Verdict);
                var chip = FctAggregator.Judgment.VerdictView.Chip(kind) + (_verdict.AwaitingRetest ? "…" : "");
                int cw2 = TextRenderer.MeasureText(chip, Theme.Small).Width;
                int cx = Width - 14 - cw2 - (mw > 0 ? mw + 10 : 0);
                var tone = FctAggregator.Judgment.VerdictView.ToneOf(kind, _verdict.Confidence);
                var chipColor = tone switch
                {
                    FctAggregator.Judgment.VerdictView.VerdictTone.Machine => Theme.Primary,
                    FctAggregator.Judgment.VerdictView.VerdictTone.Product => Theme.Danger,
                    _ => Theme.TextFaint,
                };
                TextRenderer.DrawText(g, chip, Theme.Small, new Rectangle(cx, 12, cw2 + 4, 18), chipColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                mw += cw2 + 10;
            }
            TextRenderer.DrawText(g, _name, Theme.Body, new Rectangle(16, 12, Width - 32 - mw - 8, 18), Theme.TextMain,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            var vFont = Theme.CachedFont(Theme.NumberSemiLightFamily, 20F);
            var vText = string.IsNullOrEmpty(_valueText) ? "—" : _valueText;
            TextRenderer.DrawText(g, vText, vFont, new Point(14, 34), Theme.Danger, TextFormatFlags.NoPadding);
            if (_unit.Length > 0)
            {
                var vw = TextRenderer.MeasureText(vText, vFont, Size.Empty, TextFormatFlags.NoPadding).Width;
                TextRenderer.DrawText(g, _unit, Theme.Small, new Point(14 + vw + 4, 46), Theme.TextFaint, TextFormatFlags.NoPadding);
            }
            TextRenderer.DrawText(g, Deviation, Theme.Small, new Rectangle(16, Height - 24, Width / 2, 18), Theme.TextSub,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, _shift.Length > 0 ? _shift : "没有上一次可比", Theme.Small, new Rectangle(Width / 2, Height - 24, Width / 2 - 14, 18),
                Theme.TextFaint, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
        catch (Exception ex) { Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}"); }
    }
}
