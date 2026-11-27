namespace FctAggregator;

/// <summary>状态栏要显示的全部数据（纯数据，MainForm 每秒组装一次）。</summary>
public sealed class RailData
{
    public string Station = "";
    public string StatusText = "";
    public Color StatusColor = Theme.Success;
    public int Total, Pass, Fail, Interrupted;
    public double Yield;
    public int YesterdayPass, YesterdayFail;
    public double? LastHourYield;
    public int DevicesOnline, DevicesTotal;
    public bool IniFound = true;
    public string FirstOfflineText = "";
    public int PendingTodo;
    public double? TaktAvg;
    public List<LiveFailAlert> LatestFails = new();
    /// <summary>v3.65.0 判定签：record_id →（两字签，色调）。没判过的行没有条目（不显示，不制造噪音）。</summary>
    public Dictionary<long, (string Text, Judgment.VerdictView.VerdictTone Tone)> VerdictChips = new();
    public string FootRoot = "", FootDb = "", FootVersion = "";

    /// <summary>低良率阈值（%），主视觉/状态栏共用口径。</summary>
    public const double LowYieldThreshold = 95.0;

    public bool HasToday => Pass + Fail > 0;
    public bool YieldLow => HasToday && Yield < LowYieldThreshold;

    /// <summary>「比昨天 低 1.2%」类对照；昨天没数据或今天没数据返回空。</summary>
    public string CompareYesterday()
    {
        if (!HasToday || YesterdayPass + YesterdayFail == 0) return "";
        var y = StatsUtil.YieldPct(YesterdayPass, YesterdayFail);
        var d = Yield - y;
        if (Math.Abs(d) < 0.05) return "与昨天持平";
        return d > 0 ? $"比昨天高 {d:F1}%" : $"比昨天低 {-d:F1}%";
    }

    /// <summary>最近一个有产出的小时的良率（「上一小时」）；没有返回 null。</summary>
    public static double? LastHour(IEnumerable<HourlyStatItem> hourly, int nowHour)
    {
        foreach (var h in hourly.Where(h => h.Hour <= nowHour).OrderByDescending(h => h.Hour))
            if (h.Total > 0) return h.YieldRate;
        return null;
    }
}

/// <summary>
/// 左侧常驻状态栏（驾驶舱）：机台与采集状态 → 今日良率（全窗最大的数字）与对照 → 总测试 / FAIL / 中断 →
/// 设备 / 待办 / 节拍三行（可点）→ 最新 FAIL（可点开报告）→ 结果目录与版本。切到任何页面都在。
/// 全部自绘，命中区与绘制共用同一份布局。
/// </summary>
public sealed class StatusRail : Control
{
    public const int RailWidth = 292;
    private const int PadX = 22;

    private RailData _d = new();
    private readonly List<(Rectangle Rect, string Key, LiveFailAlert? Fail)> _hits = new();
    private int _hover = -1;
    private readonly ToolTip _tip = new() { AutoPopDelay = 15000, InitialDelay = 400 };

    /// <summary>点了某一行：device / todo / live / fail（附带那条 FAIL）。</summary>
    public event Action<string, LiveFailAlert?>? RowClicked;

    public RailData Data => _d;

    public StatusRail()
    {
        Dock = DockStyle.Left;
        Width = RailWidth;
        DoubleBuffered = true;
        BackColor = Theme.Surface;
        AccessibleRole = AccessibleRole.Grouping;
        AccessibleName = "机台状态";
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    private string _sig = "";

    public void SetData(RailData d)
    {
        var sig = string.Join("|", d.Station, d.StatusText, d.StatusColor.ToArgb(), d.Total, d.Pass, d.Fail, d.Interrupted,
            d.Yield.ToString("F1"), d.YesterdayPass, d.YesterdayFail, d.LastHourYield?.ToString("F1"), d.DevicesOnline, d.DevicesTotal,
            d.IniFound, d.FirstOfflineText, d.PendingTodo, d.TaktAvg?.ToString("F1"), d.FootRoot, d.FootDb,
            string.Join(",", d.LatestFails.Select(f => f.Id)),
            // 判定签进签名：同一条 FAIL 判定翻转了也要重绘
            string.Join(",", d.VerdictChips.Select(kv => $"{kv.Key}:{kv.Value.Text}{(int)kv.Value.Tone}")));
        _d = d;
        if (sig == _sig) return;
        _sig = sig;
        AccessibleDescription = $"今日良率 {(d.HasToday ? d.Yield.ToString("F1") + "%" : "—")}，总测试 {d.Total}，FAIL {d.Fail}，" +
                                $"设备 {d.DevicesOnline}/{d.DevicesTotal} 在线，待办 {d.PendingTodo}";
        _tip.SetToolTip(this, $"{d.FootRoot}\n{d.FootDb}");
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var bg = new SolidBrush(Theme.Surface)) g.FillRectangle(bg, ClientRectangle);
            using var sep = new Pen(Theme.Border);
            g.DrawLine(sep, Width - 1, 0, Width - 1, Height);
            _hits.Clear();
            int w = Width - PadX * 2 - 1;

            // ── 品牌行 ──
            int y = 0;
            TextRenderer.DrawText(g, "ARGUS", Theme.Brand, new Point(PadX, 17), Theme.TextMain, TextFormatFlags.NoPadding);
            int bw = TextRenderer.MeasureText("ARGUS", Theme.Brand, Size.Empty, TextFormatFlags.NoPadding).Width;
            TextRenderer.DrawText(g, _d.Station, Theme.Body, new Point(PadX + bw + 12, 20), Theme.TextFaint, TextFormatFlags.NoPadding);
            int stW = TextRenderer.MeasureText(_d.StatusText, Theme.Small, Size.Empty, TextFormatFlags.NoPadding).Width;
            int stX = Width - PadX - stW;
            TextRenderer.DrawText(g, _d.StatusText, Theme.Small, new Point(stX, 21), Theme.TextSub, TextFormatFlags.NoPadding);
            using (var dot = new SolidBrush(_d.StatusColor)) g.FillEllipse(dot, stX - 13, 25, 7, 7);
            y = Theme.TopBarHeight;
            g.DrawLine(sep, 0, y - 1, Width, y - 1);

            // ── 良率 ──
            int secTop = y;
            y += 16;
            TextRenderer.DrawText(g, "今日良率", Theme.Small, new Point(PadX, y), Theme.TextFaint, TextFormatFlags.NoPadding);
            y += 18;
            var yieldText = _d.HasToday ? $"{_d.Yield:F1}%" : "—";
            TextRenderer.DrawText(g, yieldText, Theme.RailYield, new Rectangle(PadX - 4, y, w + 8, 70),
                _d.YieldLow ? Theme.Danger : Theme.TextMain, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            y += 72;
            var cmp = _d.CompareYesterday();
            var hourTxt = _d.LastHourYield is double lh ? $"上一小时 {lh:F1}%" : "";
            var cmpLine = string.Join("    ", new[] { cmp, hourTxt }.Where(s => s.Length > 0));
            TextRenderer.DrawText(g, cmpLine.Length > 0 ? cmpLine : "今天还没有 PASS / FAIL", Theme.Small, new Rectangle(PadX, y, w, 18),
                cmp.StartsWith("比昨天低") ? Theme.Danger : Theme.TextFaint, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            y += 30;
            int colW = w / 3;
            var counts = new (string Label, int Value, Color Color)[]
            {
                ("总测试", _d.Total, Theme.TextMain),
                ("FAIL", _d.Fail, _d.Fail > 0 ? Theme.Danger : Theme.TextMain),
                ("中断", _d.Interrupted, Theme.TextMain),
            };
            for (int i = 0; i < 3; i++)
            {
                int cx = PadX + i * colW;
                if (i > 0) g.DrawLine(sep, cx - 10, y + 2, cx - 10, y + 44);
                TextRenderer.DrawText(g, counts[i].Label, Theme.Small, new Point(cx, y), Theme.TextFaint, TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, counts[i].Value.ToString("N0"), Theme.NumberSmall, new Rectangle(cx - 2, y + 18, colW - 8, 28),
                    counts[i].Color, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            y += 60;
            AddHit(new Rectangle(0, secTop, Width, y - secTop), "live");
            g.DrawLine(sep, 0, y, Width, y);

            // ── 设备 / 待办 / 节拍 ──
            y += 8;
            var devColor = !_d.IniFound ? Theme.Warning : _d.DevicesOnline < _d.DevicesTotal ? Theme.Danger : Theme.Success;
            var devValue = !_d.IniFound ? "未找到 FCT.ini" : _d.DevicesTotal == 0 ? "未登记" : $"{_d.DevicesOnline} / {_d.DevicesTotal} 在线";
            int rowTop = y;
            y = DrawRow(g, y, devColor, "设备", devValue, _d.DevicesOnline < _d.DevicesTotal ? Theme.Danger : Theme.TextMain);
            if (_d.FirstOfflineText.Length > 0)
            {
                TextRenderer.DrawText(g, _d.FirstOfflineText, Theme.Small, new Rectangle(PadX + 15, y - 4, w - 15, 18), Theme.TextFaint,
                    TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                y += 18;
            }
            AddHit(new Rectangle(0, rowTop, Width, y - rowTop), "device");
            rowTop = y;
            y = DrawRow(g, y, _d.PendingTodo > 0 ? Theme.Warning : Theme.BorderHi, "待确认待办", _d.PendingTodo.ToString(), Theme.TextMain);
            AddHit(new Rectangle(0, rowTop, Width, y - rowTop), "todo");
            y = DrawRow(g, y, Theme.TextMain, "平均节拍", _d.TaktAvg is double t ? CycleTakt.FormatClock(t) : "—", Theme.TextMain);
            y += 6;
            g.DrawLine(sep, 0, y, Width, y);

            // ── 最新 FAIL ──
            y += 14;
            TextRenderer.DrawText(g, "最新 FAIL", Theme.Small, new Point(PadX, y), Theme.TextFaint, TextFormatFlags.NoPadding);
            y += 22;
            int footTop = Height - 52;
            if (_d.LatestFails.Count == 0)
                TextRenderer.DrawText(g, "今天还没有 FAIL", Theme.Body, new Point(PadX, y + 4), Theme.TextFaint, TextFormatFlags.NoPadding);
            int idx = 0;
            foreach (var f in _d.LatestFails)
            {
                if (y + 32 > footTop) break;
                var r = new Rectangle(0, y, Width - 1, 32);
                if (_hits.Count == _hover) using (var hb = new SolidBrush(Theme.ChartHover)) g.FillRectangle(hb, r);
                if (idx++ > 0) g.DrawLine(sep, PadX, y, Width - PadX, y);
                var time = f.TimeText.Length >= 16 ? f.TimeText.Substring(11, 5) : f.TimeText;
                TextRenderer.DrawText(g, time, Theme.Small, new Rectangle(PadX, y, 40, 32), Theme.TextFaint,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                // v3.65.0 判定签贴右缘：两行字宽被它挤窄，颜色机台蓝 / 产品红 / 低置信灰
                int chipW = 0;
                if (_d.VerdictChips.TryGetValue(f.Id, out var chip))
                    chipW = TextRenderer.MeasureText(chip.Text, Theme.Small, Size.Empty, TextFormatFlags.NoPadding).Width + 2;
                TextRenderer.DrawText(g, ShortName(f.FailReason), Theme.Body, new Rectangle(PadX + 44, y, w - 44 - chipW - 6, 32), Theme.TextMain,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                if (chipW > 0)
                    TextRenderer.DrawText(g, chip.Text, Theme.Small, new Rectangle(Width - PadX - chipW, y, chipW, 32),
                        FailListPanel.VerdictColor(chip.Tone),
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                _hits.Add((r, "fail", f));
                y += 32;
            }

            // ── 页脚 ──
            g.DrawLine(sep, 0, footTop, Width, footTop);
            TextRenderer.DrawText(g, _d.FootRoot, Theme.Small, new Rectangle(PadX, footTop + 8, w, 18), Theme.TextFaint,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, $"{_d.FootDb}    {_d.FootVersion}", Theme.Small, new Rectangle(PadX, footTop + 27, w, 18), Theme.TextFaint,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
        catch (Exception ex) { Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}"); }
    }

    /// <summary>失败原因串里只取第一个测项名（多项合并的「a; b; c」只显示 a）。</summary>
    public static string ShortName(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "—";
        var first = reason.Split(new[] { ';', '；', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? reason;
        return first;
    }

    private int DrawRow(Graphics g, int y, Color dot, string label, string value, Color valueColor)
    {
        using (var b = new SolidBrush(dot)) g.FillEllipse(b, PadX, y + 10, 7, 7);
        TextRenderer.DrawText(g, label, Theme.Body, new Point(PadX + 15, y + 5), Theme.TextMain, TextFormatFlags.NoPadding);
        var vw = TextRenderer.MeasureText(value, Theme.Body, Size.Empty, TextFormatFlags.NoPadding).Width;
        TextRenderer.DrawText(g, value, Theme.Body, new Point(Width - PadX - vw, y + 5), valueColor, TextFormatFlags.NoPadding);
        return y + 28;
    }

    private void AddHit(Rectangle r, string key) => _hits.Add((r, key, null));

    private int HitIndex(Point p)
    {
        // 后加的（更具体的）优先
        for (int i = _hits.Count - 1; i >= 0; i--) if (_hits[i].Rect.Contains(p)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var i = HitIndex(e.Location);
        Cursor = i >= 0 ? Cursors.Hand : Cursors.Default;
        if (i == _hover) return;
        _hover = i;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (_hover != -1) { _hover = -1; Invalidate(); } }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        var i = HitIndex(e.Location);
        if (i >= 0) RowClicked?.Invoke(_hits[i].Key, _hits[i].Fail);
    }

    /// <summary>自检用：当前命中区（绘制后才有）。</summary>
    public IReadOnlyList<(Rectangle Rect, string Key, LiveFailAlert? Fail)> Hits => _hits;
}
