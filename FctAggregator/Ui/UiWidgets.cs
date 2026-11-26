namespace FctAggregator;

public sealed class KpiCard : Control
{
    private readonly Color _accent;
    private string _value = "—";
    private string _sub = "";
    private bool _big;

    public KpiCard(string title, Color accent, bool big = true)
    {
        Text = title;
        _accent = accent;
        _big = big;
        DoubleBuffered = true;
        BackColor = Theme.Surface;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public void Set(string value, string sub = "")
    {
        if (_value == value && _sub == sub) return;
        _value = value;
        _sub = sub;
        Invalidate();
    }

    /// <summary>白卡细边：灰色小标签（前置语义色小圆点）→ 细体大数字 → 灰色说明。不再画彩色竖条。</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.DrawCard(g, ClientRectangle, null);
        const int pad = 16;

        int labelX = pad;
        if (_accent.ToArgb() != Theme.TextMain.ToArgb() && _accent.ToArgb() != Theme.Primary.ToArgb())
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var dot = new SolidBrush(_accent))
                g.FillEllipse(dot, pad, 15, 6, 6);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.Default;
            labelX = pad + 12;
        }
        TextRenderer.DrawText(g, Text, Theme.Small,
            new Rectangle(labelX, 9, Width - labelX - pad, 18), Theme.TextFaint,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        var numFont = _big ? Theme.Number : Theme.NumberSmall;
        var subH = _sub.Length > 0 ? 20 : 0;
        var availTop = 28;
        var availBot = Height - (subH > 0 ? 24 : 8);
        var availH = Math.Max(20, availBot - availTop);
        var numRect = new Rectangle(pad - 2, availTop, Width - pad * 2, availH);
        TextRenderer.DrawText(g, _value, numFont, numRect, Theme.TextMain,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPadding);

        if (_sub.Length > 0)
            TextRenderer.DrawText(g, _sub, Theme.Small,
                new Rectangle(pad, Height - 24, Width - pad * 2, 18), Theme.TextFaint,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }
}

/// <summary>
/// 顶部文字导航（替代系统 TabControl 页签）：常规体灰字，当前页黑字 + 下方 2px 黑线；
/// 角标数字（如待办数）跟在名字后面用红字。点击 / 键盘左右切换都走 <see cref="PageRequested"/>。
/// </summary>
public sealed class NavBar : Control
{
    private readonly List<string> _items = new();
    private readonly Dictionary<int, int> _badges = new();
    private int _selected;
    private int _hover = -1;
    private Rectangle[] _hit = Array.Empty<Rectangle>();

    public event Action<int>? PageRequested;

    public int Selected
    {
        get => _selected;
        set { if (_selected != value) { _selected = value; Invalidate(); } }
    }

    public NavBar(IEnumerable<string> items)
    {
        _items.AddRange(items);
        DoubleBuffered = true;
        TabStop = true;
        BackColor = Theme.Surface;
        AccessibleRole = AccessibleRole.PageTabList;
        AccessibleName = "页面导航";
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
    }

    /// <summary>设置某一页的角标数字；0 表示不显示。</summary>
    public void SetBadge(int index, int count)
    {
        var had = _badges.TryGetValue(index, out var old);
        if (count <= 0) { if (had) { _badges.Remove(index); Invalidate(); } return; }
        if (had && old == count) return;
        _badges[index] = count;
        Invalidate();
    }

    public int BadgeOf(int index) => _badges.TryGetValue(index, out var n) ? n : 0;

    private const int ItemPadX = 14;

    /// <summary>每项的点击区（与绘制共用同一份布局，避免两处算法分叉）。</summary>
    public Rectangle[] ItemBounds()
    {
        var rects = new Rectangle[_items.Count];
        int x = 0;
        for (int i = 0; i < _items.Count; i++)
        {
            int w = TextRenderer.MeasureText(_items[i], Theme.Nav, Size.Empty, TextFormatFlags.NoPadding).Width;
            if (_badges.TryGetValue(i, out var n))
                w += 6 + TextRenderer.MeasureText(n.ToString(), Theme.Small, Size.Empty, TextFormatFlags.NoPadding).Width;
            rects[i] = new Rectangle(x, 0, w + ItemPadX * 2, Height);
            x += rects[i].Width;
        }
        return rects;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
            var g = e.Graphics;
            using (var bg = new SolidBrush(BackColor)) g.FillRectangle(bg, ClientRectangle);
            _hit = ItemBounds();
            for (int i = 0; i < _items.Count; i++)
            {
                var r = _hit[i];
                bool on = i == _selected;
                var color = on || i == _hover ? Theme.TextMain : Theme.TextFaint;
                int textW = TextRenderer.MeasureText(_items[i], Theme.Nav, Size.Empty, TextFormatFlags.NoPadding).Width;
                var textRect = new Rectangle(r.X + ItemPadX, 0, textW + 2, Height);
                TextRenderer.DrawText(g, _items[i], Theme.Nav, textRect, color,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                if (_badges.TryGetValue(i, out var n))
                    TextRenderer.DrawText(g, n.ToString(), Theme.Small,
                        new Rectangle(textRect.Right + 4, 0, r.Right - textRect.Right - 4, Height), Theme.Danger,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                if (on)
                    using (var line = new SolidBrush(Theme.TextMain))
                        g.FillRectangle(line, r.X + ItemPadX, Height - 2, r.Width - ItemPadX * 2, 2);
                if (on && Focused)
                    ControlPaint.DrawFocusRectangle(g, new Rectangle(r.X + 4, 8, r.Width - 8, Height - 16));
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}");
        }
    }

    private int HitIndex(Point p)
    {
        for (int i = 0; i < _hit.Length; i++)
            if (_hit[i].Contains(p)) return i;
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

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != -1) { _hover = -1; Invalidate(); }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        var i = HitIndex(e.Location);
        if (i >= 0) PageRequested?.Invoke(i);
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Left or Keys.Right || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_items.Count == 0) return;
        if (e.KeyCode == Keys.Right) { PageRequested?.Invoke((_selected + 1) % _items.Count); e.Handled = true; }
        else if (e.KeyCode == Keys.Left) { PageRequested?.Invoke((_selected - 1 + _items.Count) % _items.Count); e.Handled = true; }
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
}

/// <summary>
/// 页头：左侧一句「这一页现在怎么样」（14pt，可着色）+ 一行灰色说明，右侧操作区。
/// 直接坐在画布上（不画白底），打 SkipTag 防 Theme.Apply 把它刷成白块；里面的按钮请用 Theme.MakeButton 自带样式。
/// </summary>
public sealed class PageHeader : Panel
{
    private readonly Label _headline;
    private readonly Label _detail;
    private readonly FlowLayoutPanel _actions;

    public PageHeader()
    {
        Dock = DockStyle.Top;
        Height = 66;
        BackColor = Theme.Bg;
        Padding = new Padding(4, 4, 0, 12);
        Tag = Theme.SkipTag;
        DoubleBuffered = true;

        _actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false, FlowDirection = FlowDirection.LeftToRight,
            BackColor = Theme.Bg, Padding = new Padding(0, 10, 0, 0), Margin = new Padding(0),
        };
        _headline = new Label
        {
            Dock = DockStyle.Top, Height = 30, AutoSize = false, AutoEllipsis = true,
            Font = Theme.PageTitle, ForeColor = Theme.TextMain, BackColor = Theme.Bg,
            TextAlign = ContentAlignment.MiddleLeft,
        };
        _detail = new Label
        {
            Dock = DockStyle.Top, Height = 20, AutoSize = false, AutoEllipsis = true,
            Font = Theme.Small, ForeColor = Theme.TextFaint, BackColor = Theme.Bg,
            TextAlign = ContentAlignment.MiddleLeft,
        };
        var text = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        text.Controls.Add(_detail);
        text.Controls.Add(_headline);
        Controls.Add(text);
        Controls.Add(_actions);
    }

    public string Headline
    {
        get => _headline.Text;
        set { if (_headline.Text != value) { _headline.Text = value; _headline.AccessibleName = value; } }
    }

    public Color HeadlineColor
    {
        get => _headline.ForeColor;
        set { if (_headline.ForeColor != value) _headline.ForeColor = value; }
    }

    public string Detail
    {
        get => _detail.Text;
        set { if (_detail.Text != value) { _detail.Text = value; _detail.AccessibleName = value; } }
    }

    /// <summary>操作按左→右顺序排在右侧；最后加的在最右（放主操作）。</summary>
    public T AddAction<T>(T c) where T : Control
    {
        c.Margin = new Padding(8, c is TextBox or ComboBox ? 3 : 0, 0, 0);
        _actions.Controls.Add(c);
        return c;
    }
}

/// <summary>
/// 键值清单：灰色小字键名，下面是正文值（自动换行），条目之间细线分隔。用于「FCT.ini 信息」「备份设置」这类说明块。
/// </summary>
public sealed class InfoList : Control
{
    private List<(string Key, string Value, Color? Color)> _items = new();
    private const int PadX = 20, KeyH = 18, GapY = 12;

    public InfoList()
    {
        DoubleBuffered = true;
        BackColor = Theme.Surface;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public IReadOnlyList<(string Key, string Value, Color? Color)> Items => _items;

    public void SetItems(IEnumerable<(string Key, string Value, Color? Color)> items)
    {
        var list = items.ToList();
        if (list.SequenceEqual(_items)) return;
        _items = list;
        AccessibleDescription = string.Join("；", _items.Select(i => $"{i.Key}：{i.Value}"));
        Invalidate();
    }

    private const TextFormatFlags ValueFlags = TextFormatFlags.Left | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
            var g = e.Graphics;
            using (var bg = new SolidBrush(BackColor)) g.FillRectangle(bg, ClientRectangle);
            int w = Math.Max(40, Width - PadX * 2);
            int y = 8;
            using var sep = new Pen(Theme.Border);
            for (int i = 0; i < _items.Count; i++)
            {
                var (key, value, color) = _items[i];
                if (i > 0) { g.DrawLine(sep, PadX, y, Width - PadX, y); y += GapY; }
                TextRenderer.DrawText(g, key, Theme.Small, new Rectangle(PadX, y, w, KeyH), Theme.TextFaint,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                y += KeyH + 2;
                var v = string.IsNullOrWhiteSpace(value) ? "—" : value;
                var h = TextRenderer.MeasureText(g, v, Theme.Body, new Size(w, int.MaxValue), ValueFlags).Height;
                TextRenderer.DrawText(g, v, Theme.Body, new Rectangle(PadX, y, w, h), color ?? Theme.TextMain, ValueFlags);
                y += h + GapY;
                if (y > Height) break;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}");
        }
    }
}

/// <summary>细进度条（3px）：确定进度画主蓝填充；不确定（扫描中）只画浅轨道，不做动画。</summary>
public sealed class ThinProgress : Control
{
    private int _max = 1, _value;
    private bool _indeterminate = true;

    public ThinProgress()
    {
        DoubleBuffered = true;
        Height = 3;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public void SetIndeterminate()
    {
        if (_indeterminate) return;
        _indeterminate = true;
        Invalidate();
    }

    public void SetProgress(int value, int max)
    {
        max = Math.Max(1, max);
        value = Math.Clamp(value, 0, max);
        if (!_indeterminate && _max == max && _value == value) return;
        _indeterminate = false; _max = max; _value = value;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using (var track = new SolidBrush(Theme.Border)) g.FillRectangle(track, ClientRectangle);
        if (_indeterminate) return;
        int w = (int)((long)Width * _value / _max);
        using var fill = new SolidBrush(Theme.Primary);
        g.FillRectangle(fill, 0, 0, w, Height);
    }
}

public sealed class ChipBar : Control
{
    private List<(string text, Color color)> _chips = new();

    public ChipBar()
    {
        DoubleBuffered = true;
        BackColor = Theme.Surface;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public void SetChips(List<(string text, Color color)> chips)
    {
        if (_chips.Count == chips.Count)
        {
            bool same = true;
            for (int i = 0; i < chips.Count; i++)
                if (_chips[i].text != chips[i].text || _chips[i].color != chips[i].color) { same = false; break; }
            if (same) return;
        }
        _chips = chips;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using (var b = new SolidBrush(BackColor)) g.FillRectangle(b, ClientRectangle);
        int x = Width - 4;
        var y = (Height - 22) / 2;
        for (int i = _chips.Count - 1; i >= 0; i--)
        {
            var (text, color) = _chips[i];
            var w = TextRenderer.MeasureText(text, Theme.Small).Width + 20;
            x -= w + 6;
            if (x < 0) break;
            Theme.DrawChip(g, new Point(x, y), text, color);
        }
    }
}

public sealed class ToolHost : Panel
{
    private readonly Func<Form> _factory;
    private readonly string _label;
    private Label? _error;

    public Form? Embedded { get; private set; }

    public bool IsReady => Embedded != null && !Embedded.IsDisposed;

    public ToolHost(string label, Func<Form> factory)
    {
        _label = label;
        _factory = factory;
        AutoScroll = true;
        BackColor = Theme.Bg;
        Dock = DockStyle.Fill;
        Visible = false;
    }

    public bool Ensure()
    {
        if (IsReady) { ActivateTool(); return true; }

        if (Embedded != null) { try { Controls.Remove(Embedded); } catch { } Embedded = null; }
        if (_error != null) { Controls.Remove(_error); _error.Dispose(); _error = null; }

        try
        {
            var f = _factory();
            f.TopLevel = false;
            f.FormBorderStyle = FormBorderStyle.None;
            f.Dock = DockStyle.Fill;
            Theme.Apply(f);
            Controls.Add(f);
            Visible = true;
            f.Show();
            Embedded = f;
            Logger.Info($"[工具] {_label} 已内嵌（{f.MinimumSize.Width}×{f.MinimumSize.Height} 最小尺寸）");
            ActivateTool();
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error($"[工具] {_label} 内嵌失败: {ex.GetType().Name} {ex.Message}");
            _error = new Label
            {
                Dock = DockStyle.Top, Height = 80, Padding = new Padding(18, 18, 18, 0),
                ForeColor = Theme.Danger, Font = Theme.Body,
                Text = $"{_label} 加载失败：\n{ex.Message}\n\n（可先用命令行单独跑：Argus.exe 子命令）",
            };
            Controls.Add(_error);
            return false;
        }
    }

    public void ActivateTool()
    {
        if (Embedded != null) { try { Embedded.Visible = true; } catch { } }
    }

    public void DeactivateTool()
    {
        if (Embedded != null) { try { Embedded.Visible = false; } catch { } }
    }
}

public sealed class SectionPanel : Panel
{
    public Panel Content { get; }

    private readonly int _titleHeight;
    private string _hint = "";
    private readonly ToolTip _tip = new() { AutoPopDelay = 15000, InitialDelay = 500, ReshowDelay = 200 };

    public string Hint
    {
        get => _hint;
        set { if (_hint != value) { _hint = value; Invalidate(); SyncTip(); } }
    }

    private void SyncTip() =>
        // UI-10：标题/提示被 EndEllipsis 截断后，悬停可看全
        _tip.SetToolTip(this, (string.IsNullOrEmpty(_hint) ? Text : $"{Text} — {_hint}").Trim());

    public SectionPanel(string title, int titleHeight = 34)
    {
        Text = title;
        _titleHeight = string.IsNullOrEmpty(title) ? 8 : titleHeight;
        BackColor = Theme.Bg;
        DoubleBuffered = true;
        Padding = new Padding(0);
        SetStyle(ControlStyles.ResizeRedraw, true);

        Content = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Surface,
            Padding = new Padding(Theme.Gap, 2, Theme.Gap, Theme.Gap),
        };
        var head = new Panel { Dock = DockStyle.Top, Height = _titleHeight, BackColor = Theme.Surface };
        Controls.Add(Content);
        Controls.Add(head);
        head.Paint += (_, e) =>
        {
            if (string.IsNullOrEmpty(Text)) return;
            TextRenderer.DrawText(e.Graphics, Text, Theme.SectionTitle,
                new Rectangle(16, 0, head.Width - 28, head.Height), Theme.TextMain,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (_hint.Length > 0)
            {
                var tw = TextRenderer.MeasureText(Text, Theme.SectionTitle).Width;
                TextRenderer.DrawText(e.Graphics, _hint, Theme.Small,
                    new Rectangle(24 + tw, 0, head.Width - tw - 40, head.Height), Theme.TextFaint,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        };
        SyncTip();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        using (var b = new SolidBrush(Theme.Bg)) e.Graphics.FillRectangle(b, ClientRectangle);
        Theme.DrawCard(e.Graphics, ClientRectangle);
    }
}
