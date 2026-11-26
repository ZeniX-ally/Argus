using System.Drawing.Drawing2D;

namespace FctAggregator;

/// <summary>
/// 分段选择（「今天 / 近 7 天 / 本月」「待确认 4 / 处理中 1 …」）：细边框连在一起的一排按钮，选中项黑底白字。
/// </summary>
public sealed class Segmented : Control
{
    private readonly List<string> _items = new();
    private readonly Dictionary<int, int> _counts = new();
    private int _selected;
    private int _hover = -1;
    private Rectangle[] _hit = Array.Empty<Rectangle>();

    public event Action<int>? SelectedChanged;

    public Segmented(IEnumerable<string> items)
    {
        _items.AddRange(items);
        DoubleBuffered = true;
        TabStop = true;
        Height = 28;
        Font = Theme.Small;
        BackColor = Theme.Surface;
        AccessibleRole = AccessibleRole.PageTabList;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
        Width = PreferredWidth();
    }

    public int Selected
    {
        get => _selected;
        set
        {
            value = Math.Clamp(value, 0, Math.Max(0, _items.Count - 1));
            if (_selected == value) return;
            _selected = value;
            Invalidate();
            SelectedChanged?.Invoke(value);
        }
    }

    public int Count => _items.Count;

    /// <summary>换字体后按新字体重新量宽度（否则用默认小字算的宽度会把最后一项截掉）。</summary>
    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        Width = PreferredWidth();
        Invalidate();
    }

    /// <summary>项名后跟一个数字（null = 不显示）。</summary>
    public void SetCount(int index, int? count)
    {
        bool changed;
        if (count == null) changed = _counts.Remove(index);
        else
        {
            changed = !_counts.TryGetValue(index, out var old) || old != count.Value;
            _counts[index] = count.Value;
        }
        if (!changed) return;
        Width = PreferredWidth();
        Invalidate();
    }

    public string LabelOf(int i) => _counts.TryGetValue(i, out var n) ? $"{_items[i]} {n}" : _items[i];

    public int PreferredWidth()
    {
        int w = 0;
        for (int i = 0; i < _items.Count; i++)
            w += TextRenderer.MeasureText(LabelOf(i), Font, Size.Empty, TextFormatFlags.NoPadding).Width + 24;
        return Math.Max(40, w + 1);
    }

    public Rectangle[] ItemBounds()
    {
        var r = new Rectangle[_items.Count];
        int x = 0;
        for (int i = 0; i < _items.Count; i++)
        {
            int w = TextRenderer.MeasureText(LabelOf(i), Font, Size.Empty, TextFormatFlags.NoPadding).Width + 24;
            r[i] = new Rectangle(x, 0, w, Height - 1);
            x += w;
        }
        return r;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
            var g = e.Graphics;
            using (var bg = new SolidBrush(Parent?.BackColor ?? Theme.Surface)) g.FillRectangle(bg, ClientRectangle);
            _hit = ItemBounds();
            using var border = new Pen(Theme.BorderHi);
            for (int i = 0; i < _hit.Length; i++)
            {
                var r = _hit[i];
                bool on = i == _selected;
                using (var fill = new SolidBrush(on ? Theme.TextMain : i == _hover ? Theme.SurfaceHi : Theme.Surface))
                    g.FillRectangle(fill, r);
                g.DrawRectangle(on ? Pens.Transparent : border, r);
                TextRenderer.DrawText(g, LabelOf(i), Font, r, on ? Color.White : Theme.TextSub,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            if (_hit.Length > 0)
            {
                var all = new Rectangle(0, 0, _hit[^1].Right, Height - 1);
                g.DrawRectangle(border, all);
                if (Focused) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(_hit[_selected], -3, -3));
            }
        }
        catch (Exception ex) { Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}"); }
    }

    private int HitIndex(Point p)
    {
        for (int i = 0; i < _hit.Length; i++) if (_hit[i].Contains(p)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var i = HitIndex(e.Location);
        if (i == _hover) return;
        _hover = i;
        Cursor = i >= 0 ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (_hover != -1) { _hover = -1; Invalidate(); } }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        var i = HitIndex(e.Location);
        if (i >= 0) Selected = i;
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Left or Keys.Right || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Right && _selected < _items.Count - 1) { Selected = _selected + 1; e.Handled = true; }
        else if (e.KeyCode == Keys.Left && _selected > 0) { Selected = _selected - 1; e.Handled = true; }
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
}

/// <summary>
/// 限值刻度条：一条横轴，浅蓝带 = 合格区间 [下限, 上限]，每次测量画一根竖线（超限红、合格黑），下方标下限 / 上限数值。
/// 一眼看出「偏低还是偏高、偏了多少、是不是每次都偏同一边」。
/// </summary>
public sealed class RangeGauge : Control
{
    private double? _lo, _hi;
    private List<double> _values = new();
    private int _highlight = -1;

    public RangeGauge()
    {
        DoubleBuffered = true;
        Height = 40;
        BackColor = Theme.Surface;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    /// <summary>是否在每根竖线下标出测量值（失败项卡片里只有一个值时打开）。</summary>
    public bool LabelValues { get; set; }

    public void SetData(double? lo, double? hi, IEnumerable<double> values, int highlight = -1)
    {
        _lo = lo; _hi = hi;
        _values = values.Where(v => !double.IsNaN(v) && !double.IsInfinity(v)).ToList();
        _highlight = highlight;
        Invalidate();
    }

    public static bool IsOut(double v, double? lo, double? hi) => (lo is double l && v < l) || (hi is double h && v > h);

    /// <summary>坐标范围：限值与所有测量值的最小 / 最大，两边各留 8%；只有一个点时按量级留余量。</summary>
    public static (double Min, double Max) Domain(double? lo, double? hi, IReadOnlyCollection<double> values)
    {
        var pts = new List<double>(values);
        if (lo is double l) pts.Add(l);
        if (hi is double h) pts.Add(h);
        if (pts.Count == 0) return (0, 1);
        double min = pts.Min(), max = pts.Max();
        double span = max - min;
        if (span <= 0) span = Math.Max(Math.Abs(max) * 0.2, 1);
        return (min - span * 0.08, max + span * 0.08);
    }

    public static float Map(double v, double min, double max, float left, float right)
    {
        if (max <= min) return (left + right) / 2;
        return (float)(left + (v - min) / (max - min) * (right - left));
    }

    public static string Fmt(double v) =>
        Math.Abs(v) >= 1e5 || (Math.Abs(v) < 1e-3 && v != 0) ? v.ToString("0.##E+0") : v.ToString("0.####");

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.Default;
            using (var bg = new SolidBrush(BackColor)) g.FillRectangle(bg, ClientRectangle);
            const int padX = 6;
            float left = padX, right = Width - padX;
            int axisY = 12;
            var (min, max) = Domain(_lo, _hi, _values);

            using (var track = new SolidBrush(Theme.SurfaceHi)) g.FillRectangle(track, left, axisY - 1, right - left, 3);
            if (_lo is double lo && _hi is double hi)
            {
                float x1 = Map(lo, min, max, left, right), x2 = Map(hi, min, max, left, right);
                using (var band = new SolidBrush(Theme.GaugeBand)) g.FillRectangle(band, x1, axisY - 5, Math.Max(2, x2 - x1), 11);
                using var edge = new Pen(Theme.Primary, 2);
                g.DrawLine(edge, x1, axisY - 6, x1, axisY + 6);
                g.DrawLine(edge, x2, axisY - 6, x2, axisY + 6);
                DrawLabel(g, Fmt(lo), x1, axisY + 9, Theme.TextFaint, x2 - x1 < 30 ? -1 : 0);
                if (Math.Abs(x2 - x1) > 0.5) DrawLabel(g, Fmt(hi), x2, axisY + 9, Theme.TextFaint, x2 - x1 < 30 ? 1 : 0);
            }
            else
            {
                using var edge = new Pen(Theme.Primary, 2);
                foreach (var lim in new[] { _lo, _hi })
                    if (lim is double v)
                    {
                        float x = Map(v, min, max, left, right);
                        g.DrawLine(edge, x, axisY - 6, x, axisY + 6);
                        DrawLabel(g, Fmt(v), x, axisY + 9, Theme.TextFaint, 0);
                    }
            }

            for (int i = 0; i < _values.Count; i++)
            {
                var v = _values[i];
                float x = Map(v, min, max, left, right);
                bool bad = IsOut(v, _lo, _hi);
                using var mark = new SolidBrush(bad ? Theme.Danger : Theme.TextMain);
                int w = i == _highlight ? 4 : 3;
                g.FillRectangle(mark, x - w / 2f, axisY - 9, w, 19);
                if (LabelValues && _values.Count <= 2)
                    DrawLabel(g, Fmt(v), x, axisY + 9, bad ? Theme.Danger : Theme.TextMain, 0);
            }
        }
        catch (Exception ex) { Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}"); }
    }

    private void DrawLabel(Graphics g, string text, float x, int y, Color color, int align)
    {
        var w = TextRenderer.MeasureText(text, Theme.Tiny, Size.Empty, TextFormatFlags.NoPadding).Width;
        float lx = align < 0 ? x - w - 2 : align > 0 ? x + 2 : x - w / 2f;
        lx = Math.Clamp(lx, 0, Math.Max(0, Width - w));
        TextRenderer.DrawText(g, text, Theme.Tiny, new Point((int)lx, y), color, TextFormatFlags.NoPadding);
    }
}

/// <summary>「需要处理」卡：左侧 3px 紧急程度色条、小字类别、标题、说明（两行内）、可选迷你柱、底部操作按钮。</summary>
public sealed class IssueCard : Panel
{
    public Issue Issue { get; }
    private readonly FlowLayoutPanel _actions;

    public event Action<string>? ActionRequested;

    public IssueCard(Issue issue)
    {
        Issue = issue;
        DoubleBuffered = true;
        BackColor = Theme.Surface;
        Padding = new Padding(18, 0, 14, 12);
        AccessibleName = $"{issue.Kind}：{issue.Title}";
        AccessibleDescription = issue.Meta;
        SetStyle(ControlStyles.ResizeRedraw, true);
        _actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 30, BackColor = Theme.Surface, WrapContents = false,
            Margin = new Padding(0), Padding = new Padding(0),
        };
        bool first = true;
        foreach (var (label, key) in issue.Actions)
        {
            var b = Theme.MakeButton(label, Math.Max(76, TextRenderer.MeasureText(label, Theme.Body).Width + 28), primary: first);
            b.Height = 28;
            b.Margin = new Padding(0, 0, 8, 0);
            var k = key;
            b.Click += (_, _) => ActionRequested?.Invoke(k);
            _actions.Controls.Add(b);
            first = false;
        }
        Controls.Add(_actions);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
            var g = e.Graphics;
            Theme.DrawCard(g, ClientRectangle);
            using (var bar = new SolidBrush(Theme.SeverityColor(Issue.Severity))) g.FillRectangle(bar, 0, 0, 3, Height);
            int x = 18, w = Width - 32;
            TextRenderer.DrawText(g, Issue.Kind, Theme.Small, new Rectangle(x, 14, w, 18), Theme.TextFaint,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, Issue.Title, Theme.CardTitle, new Rectangle(x, 34, w, 26), Theme.TextMain,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            int metaTop = 62;
            int metaBottom = _actions.Top - (Issue.Spark is { Length: > 0 } ? 30 : 6);
            TextRenderer.DrawText(g, Issue.Meta, Theme.Small, new Rectangle(x, metaTop, w, Math.Max(16, metaBottom - metaTop)), Theme.TextSub,
                TextFormatFlags.Left | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (Issue.Spark is { Length: > 0 } spark)
            {
                int maxV = Math.Max(1, spark.Max());
                int sx = x, sy = _actions.Top - 6;
                for (int i = 0; i < spark.Length; i++)
                {
                    int h = Math.Max(3, spark[i] * 20 / maxV);
                    using var b = new SolidBrush(spark[i] > 0 ? Theme.Danger : Theme.BorderHi);
                    g.FillRectangle(b, sx + i * 8, sy - h, 6, h);
                }
            }
        }
        catch (Exception ex) { Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}"); }
    }
}
