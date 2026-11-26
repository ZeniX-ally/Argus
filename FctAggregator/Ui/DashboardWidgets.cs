using System.Drawing.Drawing2D;

namespace FctAggregator;

public sealed class HourlyTrendChart : Control
{
    private List<HourlyStatItem> _stats = new();
    private int _hoverHour = -1;
    private string _paintSig = "";
    private bool _hasSig;

    public int PaintGeneration { get; private set; }
    public string LastPaintSig => _paintSig;

    public HourlyTrendChart()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Theme.Surface;
    }

    public void SetData(List<HourlyStatItem>? stats)
    {
        stats ??= new List<HourlyStatItem>();
        var sig = HourlySig(stats);
        if (_hasSig && sig == _paintSig) return;
        _hasSig = true;
        _paintSig = sig;
        PaintGeneration++;
        _stats = stats;
        Invalidate();
    }

    private static string HourlySig(List<HourlyStatItem> stats)
    {
        if (stats.Count == 0) return "";
        var sb = new System.Text.StringBuilder(stats.Count * 12);
        foreach (var s in stats)
            sb.Append(s.Hour).Append(',').Append(s.Pass).Append(',').Append(s.Fail).Append(';');
        return sb.ToString();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int chartLeft = 50;
        int chartRight = Width - 50;
        int chartBottom = Height - 40;
        int chartTop = 55;

        if (e.X >= chartLeft && e.X <= chartRight && e.Y >= chartTop && e.Y <= chartBottom && _stats.Count >= 24)
        {
            float barW = (float)(chartRight - chartLeft) / 24f;
            int h = (int)((e.X - chartLeft) / barW);
            h = Math.Clamp(h, 0, 23);
            if (_hoverHour != h)
            {
                _hoverHour = h;
                Invalidate();
            }
        }
        else if (_hoverHour != -1)
        {
            _hoverHour = -1;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverHour != -1)
        {
            _hoverHour = -1;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        Theme.DrawCard(g, ClientRectangle, null);

        TextRenderer.DrawText(g, "逐小时产出", Theme.SectionTitle,
            new Rectangle(20, 12, 200, 26), Theme.TextMain,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter);

        // 图例右对齐：从右往左排，宽度按文字实测
        int legX = Width - 20;
        legX = DrawLegend(g, legX, 16, Theme.ChartAccent, "良率", line: true);
        legX = DrawLegend(g, legX, 16, Theme.ChartFail, "FAIL");
        DrawLegend(g, legX, 16, Theme.ChartPass, "PASS");

        int chartLeft = 50;
        int chartRight = Width - 50;
        int chartTop = 55;
        int chartBottom = Height - 35;
        int chartW = chartRight - chartLeft;
        int chartH = chartBottom - chartTop;

        if (chartW <= 20 || chartH <= 20) return;

        int maxTotal = 10;
        for (int h = 0; h < _stats.Count; h++)
        {
            int tot = _stats[h].Pass + _stats[h].Fail;
            if (tot > maxTotal) maxTotal = tot;
        }
        maxTotal = ((maxTotal / 10) + 1) * 10;

        using var gridPen = new Pen(Theme.ChartGrid, 1f);
        for (int i = 0; i <= 4; i++)
        {
            float y = chartBottom - (chartH * (i / 4f));
            if (i > 0) g.DrawLine(gridPen, chartLeft, y, chartRight, y);

            int val = (int)(maxTotal * (i / 4f));
            TextRenderer.DrawText(g, val.ToString(), Theme.Tiny,
                new Rectangle(4, (int)y - 8, chartLeft - 8, 16), Theme.TextFaint,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter);

            int yld = i * 25;
            TextRenderer.DrawText(g, $"{yld}%", Theme.Tiny,
                new Rectangle(chartRight + 6, (int)y - 8, 40, 16), Theme.TextFaint,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        }

        using var axisPen = new Pen(Theme.BorderHi, 1f);
        g.DrawLine(axisPen, chartLeft, chartBottom, chartRight, chartBottom);

        if (_stats.Count < 24) return;

        float slotW = (float)chartW / 24f;
        float barW = Math.Max(4f, slotW * 0.5f);

        var points = new List<PointF>();

        using var passBrush = new SolidBrush(Theme.ChartPass);
        using var failBrush = new SolidBrush(Theme.ChartFail);
        using var hoverBrush = new SolidBrush(Theme.ChartHover);

        for (int h = 0; h < 24; h++)
        {
            var item = _stats[h];
            float passN = item.Pass;
            float failN = item.Fail;
            float totalN = passN + failN;
            float cx = chartLeft + (h * slotW) + (slotW / 2f);
            float bx = cx - (barW / 2f);

            if (h == _hoverHour)
            {
                g.FillRectangle(hoverBrush, chartLeft + (h * slotW), chartTop, slotW, chartH);
            }

            if (totalN > 0)
            {
                float passH = (passN / maxTotal) * chartH;
                float failH = (failN / maxTotal) * chartH;

                if (passH > 0)
                {
                    g.FillRectangle(passBrush, bx, chartBottom - passH, barW, passH);
                }
                if (failH > 0)
                {
                    g.FillRectangle(failBrush, bx, chartBottom - passH - failH, barW, failH);
                }
            }

            if (h % 2 == 0)
            {
                TextRenderer.DrawText(g, $"{h:D2}", Theme.Tiny,
                    new Rectangle((int)(cx - 15), chartBottom + 4, 30, 16), Theme.TextFaint,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            if (totalN > 0)
            {
                float py = chartBottom - (float)(item.YieldRate / 100.0 * chartH);
                points.Add(new PointF(cx, py));
            }
        }

        if (points.Count > 1)
        {
            using var linePen = new Pen(Theme.ChartAccent, 1.6f) { LineJoin = LineJoin.Round };
            g.DrawLines(linePen, points.ToArray());
        }

        using var ptFill = new SolidBrush(Theme.ChartPointFill);
        using var ptBorder = new Pen(Theme.ChartAccent, 1.6f);
        using var lowYieldPen = new Pen(Theme.Surface, 1.5f);
        using var lowYieldFill = new SolidBrush(Theme.Danger);

        for (int h = 0; h < 24; h++)
        {
            var item = _stats[h];
            float passN = item.Pass;
            float failN = item.Fail;
            if (passN + failN <= 0) continue;

            float cx = chartLeft + (h * slotW) + (slotW / 2f);
            double yld = item.YieldRate;
            float py = chartBottom - (float)(yld / 100.0 * chartH);

            if (yld < 95.0)
            {
                g.FillEllipse(lowYieldFill, cx - 4, py - 4, 8, 8);
                g.DrawEllipse(lowYieldPen, cx - 4, py - 4, 8, 8);
            }
            else
            {
                g.FillEllipse(ptFill, cx - 3f, py - 3f, 6, 6);
                g.DrawEllipse(ptBorder, cx - 3f, py - 3f, 6, 6);
            }
        }

        if (_hoverHour >= 0 && _hoverHour < 24)
        {
            DrawHoverTooltip(g, _stats[_hoverHour], chartLeft + (_hoverHour * slotW) + (slotW / 2f), chartTop, chartH);
        }
        }
        catch (Exception ex)
        {
            Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}");
            try { TextRenderer.DrawText(e.Graphics, "（自绘异常，详见日志）", Theme.Small, ClientRectangle, Theme.TextFaint); } catch { }
        }
    }

    private void DrawHoverTooltip(Graphics g, HourlyStatItem item, float cx, int top, int height)
    {
        string title = $"{item.Hour:D2}:00 – {item.Hour:D2}:59";
        string row1 = $"产出 {item.Total}";
        string row2 = $"PASS {item.Pass}    FAIL {item.Fail}";
        string row3 = item.Total > 0 ? $"良率 {item.YieldRate:F1}%" : "良率 —";

        int tipW = 150;
        int tipH = 84;
        int tipX = (int)cx + 12;
        if (tipX + tipW > Width - 10) tipX = (int)cx - tipW - 12;
        int tipY = top + 8;

        var tipRect = new Rectangle(tipX, tipY, tipW, tipH);
        using var bgBrush = new SolidBrush(Theme.ChartTooltipBg);
        using var borderPen = new Pen(Theme.BorderHi, 1f);
        g.FillRectangle(bgBrush, tipRect);
        g.DrawRectangle(borderPen, tipRect);

        TextRenderer.DrawText(g, title, Theme.Body,
            new Rectangle(tipX + 12, tipY + 8, tipW - 24, 18), Theme.TextMain,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, row1, Theme.Small,
            new Rectangle(tipX + 12, tipY + 28, tipW - 24, 16), Theme.ChartTooltipFg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, row2, Theme.Small,
            new Rectangle(tipX + 12, tipY + 44, tipW - 24, 16), Theme.ChartTooltipFg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, row3, Theme.Body,
            new Rectangle(tipX + 12, tipY + 60, tipW - 24, 18),
            item.Total > 0 && item.YieldRate < 95.0 ? Theme.Danger : Theme.TextMain,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
    }

    /// <summary>右对齐画一个图例项，返回它左边缘（供下一项继续往左排）。line=true 画短线（折线图例）。</summary>
    private static int DrawLegend(Graphics g, int right, int y, Color c, string label, bool line = false)
    {
        int tw = TextRenderer.MeasureText(label, Theme.Small, Size.Empty, TextFormatFlags.NoPadding).Width;
        int textX = right - tw;
        TextRenderer.DrawText(g, label, Theme.Small,
            new Rectangle(textX, y, tw + 2, 18), Theme.TextFaint,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        int markX = textX - 16;
        if (line)
            using (var p = new Pen(c, 1.6f)) g.DrawLine(p, markX, y + 9, markX + 11, y + 9);
        else
            using (var b = new SolidBrush(c)) g.FillRectangle(b, markX + 2, y + 5, 8, 8);
        return markX - 18;
    }
}

public sealed class DeviceOnlinePanel : Panel
{
    private readonly Label _title = new();
    private readonly Label _head = new();
    private readonly Label _foot = new();
    private readonly Label _empty = new();
    private readonly TableLayoutPanel _grid = new();
    private int _layoutSig;
    private string _dataSig = "";

    public event Action? OpenDetails;

    public DeviceOnlinePanel()
    {
        DoubleBuffered = true;
        BackColor = Theme.Surface;
        Padding = new Padding(8, 8, 8, 8);

        var bar = new Panel { Dock = DockStyle.Top, Height = 32, BackColor = Theme.Surface, Cursor = Cursors.Hand, Padding = new Padding(12, 0, 12, 0) };
        _title.Text = "设备";
        _title.Font = Theme.SectionTitle;
        _title.ForeColor = Theme.TextMain;
        _title.AutoSize = false;
        _title.Dock = DockStyle.Left;
        _title.Width = 88;
        _title.TextAlign = ContentAlignment.MiddleLeft;
        _head.Font = Theme.Small;
        _head.ForeColor = Theme.TextFaint;
        _head.Dock = DockStyle.Fill;
        _head.TextAlign = ContentAlignment.MiddleRight;
        bar.Controls.Add(_head);
        bar.Controls.Add(_title);
        bar.Click += (_, _) => OpenDetails?.Invoke();
        _title.Click += (_, _) => OpenDetails?.Invoke();
        _head.Click += (_, _) => OpenDetails?.Invoke();

        _foot.Dock = DockStyle.Bottom;
        _foot.Height = 24;
        _foot.Padding = new Padding(12, 0, 0, 0);
        _foot.Font = Theme.Small;
        _foot.ForeColor = Theme.TextFaint;
        _foot.TextAlign = ContentAlignment.MiddleLeft;
        _foot.Cursor = Cursors.Hand;
        _foot.Click += (_, _) => OpenDetails?.Invoke();

        _grid.Dock = DockStyle.Fill;
        _grid.BackColor = Theme.Surface;
        _grid.Resize += (_, _) => RelayoutGrid();

        _empty.Dock = DockStyle.Fill;
        _empty.TextAlign = ContentAlignment.MiddleCenter;
        _empty.Font = Theme.Body;
        _empty.ForeColor = Theme.TextFaint;
        _empty.Text = "FCT.ini 未登记 COM / USB";

        Controls.Add(_grid);
        Controls.Add(_foot);
        Controls.Add(bar);
    }

    public void SetData(FctIniData data)
    {
        data ??= new FctIniData();
        var sig = Sig(data);
        if (sig == _dataSig && _grid.Controls.Count == data.Devices.Count) return;
        _dataSig = sig;

        int comOn = data.Devices.Count(d => d.Type == "com" && d.Online);
        int comOff = data.Devices.Count(d => d.Type == "com" && !d.Online);
        int usb = data.Devices.Count(d => d.Type == "usb");
        if (!data.Found)
        {
            _head.Text = "未找到 FCT.ini";
            _head.ForeColor = Theme.Danger;
            _foot.Text = "点击打开设备状态";
            SyncCards(Array.Empty<DeviceInfo>(), data.Error ?? "未找到 FCT.ini，点击打开设备状态页");
            return;
        }

        _head.ForeColor = comOff > 0 ? Theme.Danger : Theme.TextFaint;
        _head.Text = comOff > 0 ? $"{comOff} 路 COM 掉线    {comOn} 路在线" : $"COM 全部在线 {comOn} 路    USB {usb}";
        _foot.Text = data.ExtraSystemComCount > 0
            ? $"系统另有 {data.ExtraSystemComCount} 个 COM 未在 FCT.ini 登记，点击查看设备状态"
            : "点击查看设备状态";

        var list = data.Devices
            .OrderBy(d => d.Type == "com" ? 0 : 1)
            .ThenBy(d => d.Type == "com" && !d.Online ? 0 : 1)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        SyncCards(list, list.Count == 0 ? "FCT.ini 未登记 COM / USB" : null);
    }

    private static string Sig(FctIniData d)
    {
        var sb = new System.Text.StringBuilder(d.Found ? "1" : "0");
        sb.Append('|').Append(d.Error ?? "").Append('|').Append(d.ExtraSystemComCount);
        foreach (var x in d.Devices)
            sb.Append('|').Append(x.Name).Append('/').Append(x.Port).Append('/').Append(x.Type).Append('/').Append(x.Online ? '1' : '0');
        return sb.ToString();
    }

    private void SyncCards(IReadOnlyList<DeviceInfo> devs, string? emptyText)
    {
        if (devs.Count == 0)
        {
            while (_grid.Controls.Count > 0)
            {
                var last = _grid.Controls[_grid.Controls.Count - 1];
                _grid.Controls.RemoveAt(_grid.Controls.Count - 1);
                if (last != _empty) last.Dispose();
            }
            _empty.Text = emptyText ?? "FCT.ini 未登记 COM / USB";
            if (_empty.Parent != _grid) _grid.Controls.Add(_empty);
            _empty.Visible = true;
            _layoutSig = 0;
            RelayoutGrid();
            return;
        }

        if (_empty.Parent == _grid)
        {
            _grid.Controls.Remove(_empty);
            _empty.Visible = false;
        }
        while (_grid.Controls.Count > devs.Count)
        {
            var last = _grid.Controls[_grid.Controls.Count - 1];
            _grid.Controls.RemoveAt(_grid.Controls.Count - 1);
            last.Dispose();
        }
        for (int i = 0; i < devs.Count; i++)
        {
            if (i >= _grid.Controls.Count)
            {
                var card = new DeviceCard { Dock = DockStyle.Fill, Margin = new Padding(0), Compact = true };
                _grid.Controls.Add(card);
            }
            ((DeviceCard)_grid.Controls[i]).Bind(devs[i]);
        }
        _layoutSig = 0;
        RelayoutGrid();
    }

    private void RelayoutGrid()
    {
        int n = 0;
        foreach (Control c in _grid.Controls)
            if (c is DeviceCard) n++;
        if (n <= 0)
        {
            _grid.ColumnCount = 1;
            _grid.RowCount = 1;
            _grid.ColumnStyles.Clear();
            _grid.RowStyles.Clear();
            _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            return;
        }
        // 总览里是紧凑行（一行一台设备）：行高够 34px 就单列，否则才分两列
        int w = Math.Max(1, _grid.ClientSize.Width);
        int h = Math.Max(1, _grid.ClientSize.Height);
        int cols = 1;
        int rows = n;
        if (h / Math.Max(1, rows) < 34 && w >= 360)
        {
            cols = 2;
            rows = (n + 1) / 2;
        }
        int sig = n * 1000 + cols * 10 + rows + (h / Math.Max(1, rows) >= 36 ? 500000 : 0);
        if (sig == _layoutSig && _grid.ColumnCount == cols && _grid.RowCount == rows) return;
        _layoutSig = sig;

        _grid.SuspendLayout();
        _grid.ColumnCount = cols;
        // 行高固定 36px（空间够时），多出的空白留在底部——设备少时不会被拉成几块大方块。
        // 固定行时末尾加一行吸收剩余高度：TableLayoutPanel 会把多余空间塞给最后一行，否则末行被拉高。
        bool fixedRows = h / Math.Max(1, rows) >= 36;
        _grid.RowCount = fixedRows ? rows + 1 : rows;
        _grid.ColumnStyles.Clear();
        _grid.RowStyles.Clear();
        for (int c = 0; c < cols; c++)
            _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / cols));
        for (int r = 0; r < rows; r++)
            _grid.RowStyles.Add(fixedRows ? new RowStyle(SizeType.Absolute, 36) : new RowStyle(SizeType.Percent, 100f / rows));
        if (fixedRows) _grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        int i = 0;
        foreach (Control ctl in _grid.Controls)
        {
            if (ctl is not DeviceCard) continue;
            _grid.SetColumn(ctl, i % cols);
            _grid.SetRow(ctl, i / cols);
            i++;
        }
        _grid.ResumeLayout(true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
        Theme.DrawCard(e.Graphics, ClientRectangle, null);
        base.OnPaint(e);
        }
        catch (Exception ex)
        {
            Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}");
            try { TextRenderer.DrawText(e.Graphics, "（自绘异常，详见日志）", Theme.Small, ClientRectangle, Theme.TextFaint); } catch { }
        }
    }
}

public sealed class TopFailRankPanel : Control
{
    private List<TopFailItem> _items = new();
    // UI-10：行内长测项名会被 EndEllipsis 截断，悬停列出完整名称（含原因提示）
    private static readonly ToolTip ListTip = new() { AutoPopDelay = 20000, InitialDelay = 500, ReshowDelay = 200 };
    private string _paintSig = "";
    private bool _hasSig;

    public int PaintGeneration { get; private set; }
    public string LastPaintSig => _paintSig;

    public TopFailRankPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Theme.Surface;
    }

    public void SetData(List<TopFailItem>? items)
    {
        items ??= new List<TopFailItem>();
        var sig = TopFailSig(items);
        if (_hasSig && sig == _paintSig) return;
        _hasSig = true;
        _paintSig = sig;
        PaintGeneration++;
        _items = items;
        ListTip.SetToolTip(this, BuildListTooltip());
        Invalidate();
    }

    private static string TopFailSig(List<TopFailItem> items)
    {
        if (items.Count == 0) return "";
        var sb = new System.Text.StringBuilder(items.Count * 24);
        foreach (var it in items)
            sb.Append(it.FailItem).Append('\u0001').Append(it.Count).Append('\u0001')
                .Append(it.Ratio.ToString("R")).Append('\u0001').Append(it.MainStation).Append('\u0001')
                .Append(it.RootCauseHint).Append('\u0002');
        return sb.ToString();
    }

    private string BuildListTooltip()
    {
        if (_items.Count == 0) return "";
        var sb = new System.Text.StringBuilder("当日 Top 5 故障不良项（表格内过长会截断，这里看全）：");
        int rank = 0;
        foreach (var it in _items.Take(5))
        {
            rank++;
            sb.AppendLine().Append($"{rank}. {it.FailItem} — {it.Count} 次 ({it.Ratio:F1}%)");
            if (!string.IsNullOrEmpty(it.MainStation)) sb.Append($" · 机台:{it.MainStation}");
            if (!string.IsNullOrEmpty(it.RootCauseHint)) sb.AppendLine().Append($"      ↳ {it.RootCauseHint}");
        }
        return sb.ToString();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        Theme.DrawCard(g, ClientRectangle, null);
        Theme.DrawHeading(g, "今日故障 Top 5", "按测项合并", new Rectangle(20, 12, Width - 40, 26));

        int startY = 48;
        if (_items.Count == 0)
        {
            TextRenderer.DrawText(g, "今天还没有 FAIL", Theme.Body,
                new Rectangle(20, startY, Width - 40, Math.Max(40, Height - startY - 20)), Theme.TextFaint,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        int slotH = Math.Max(40, (Height - startY - 12) / 5);
        int y = startY;
        float maxNow = 1;
        for (int k = 0; k < Math.Min(5, _items.Count); k++)
            maxNow = Math.Max(maxNow, _items[k].Count);

        for (int i = 0; i < Math.Min(5, _items.Count); i++)
        {
            var it = _items[i];
            bool hasHint = !string.IsNullOrEmpty(it.RootCauseHint);
            int rowH = hasHint ? Math.Max(slotH, 48) : slotH;
            float countNow = it.Count;

            DrawBadge(g, 20, y + 3, i + 1);

            // 单机工具：机台号每行都一样，不重复显示（悬停提示里仍有）
            string ratioText = $"{Math.Round(countNow)} 次   {it.Ratio:F1}%";
            int ratioW = TextRenderer.MeasureText(ratioText, Theme.Small).Width;

            int nameX = 44;
            int nameW = Math.Max(40, Width - nameX - 20 - ratioW - 12);
            TextRenderer.DrawText(g, it.FailItem, Theme.Body,
                new Rectangle(nameX, y + 3, nameW, 20), Theme.TextMain,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            TextRenderer.DrawText(g, ratioText, Theme.Small,
                new Rectangle(Width - 20 - ratioW, y + 3, ratioW, 20), Theme.TextFaint,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter);

            if (hasHint)
            {
                TextRenderer.DrawText(g, it.RootCauseHint, Theme.Small,
                    new Rectangle(nameX, y + 22, Width - nameX - 20, 16), Theme.Warning,
                    TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            }

            int barX = nameX;
            int barY = y + (hasHint ? 40 : 26);
            int barMaxW = Width - barX - 20;
            int barH = 3;

            using var barBg = new SolidBrush(Theme.ChartGrid);
            g.FillRectangle(barBg, barX, barY, barMaxW, barH);

            float fillW = Math.Max(4f, countNow / maxNow * barMaxW);
            Color barCol = i == 0 ? Theme.ChartBarRed : Theme.ChartBarOrange;
            using var barFill = new SolidBrush(barCol);
            g.FillRectangle(barFill, barX, barY, fillW, barH);
            y += rowH;
        }
        }
        catch (Exception ex)
        {
            Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}");
            try { TextRenderer.DrawText(e.Graphics, "（自绘异常，详见日志）", Theme.Small, ClientRectangle, Theme.TextFaint); } catch { }
        }
    }

    /// <summary>名次：数字字体的灰色数字，不再用彩色圆章。</summary>
    private static void DrawBadge(Graphics g, int x, int y, int rank)
    {
        TextRenderer.DrawText(g, rank.ToString(), RankFont,
            new Rectangle(x, y, 18, 20), rank == 1 ? Theme.TextMain : Theme.TextFaint,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    private static Font RankFont => Theme.CachedFont(Theme.NumberFamily, 11F);
}

/// <summary>总览页：自学习基线预警条（无预警时高度 0）。</summary>
public sealed class LearnAlertStrip : Control
{
    private List<string> _lines = new();

    public LearnAlertStrip()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Theme.Bg;
        Height = 0;
        Visible = false;
    }

    public void SetAlerts(IReadOnlyList<string>? lines)
    {
        _lines = lines?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList() ?? new List<string>();
        if (_lines.Count == 0)
        {
            Height = 0;
            Visible = false;
        }
        else
        {
            Height = Math.Min(80, 12 + _lines.Count * 22);
            Visible = true;
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
        if (_lines.Count == 0) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // 白底 + 左侧 3px 琥珀线：提醒，但不把整块染黄
        var rect = new Rectangle(0, 4, Width, Height - 8);
        using var bg = new SolidBrush(Theme.Surface);
        using var border = new Pen(Theme.Border);
        using var bar = new SolidBrush(Theme.Warning);
        g.FillRectangle(bg, rect);
        g.DrawRectangle(border, rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
        g.FillRectangle(bar, rect.X, rect.Y, 3, rect.Height);
        int y = rect.Y + 6;
        foreach (var line in _lines.Take(3))
        {
            TextRenderer.DrawText(g, line, Theme.Small,
                new Rectangle(rect.X + 18, y, rect.Width - 30, 20), Theme.TextMain,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            y += 22;
        }
        }
        catch (Exception ex)
        {
            Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}");
            try { TextRenderer.DrawText(e.Graphics, "（自绘异常，详见日志）", Theme.Small, ClientRectangle, Theme.TextFaint); } catch { }
        }
    }
}

public sealed class LiveAlertPanel : Control
{
    private List<LiveFailAlert> _alerts = new();
    private int _hoverIndex = -1;
    private string _paintSig = "";
    private bool _hasSig;

    public int PaintGeneration { get; private set; }
    public string LastPaintSig => _paintSig;

    /// <summary>告警行起始 Y。**绘制与命中测试必须共用这一个常量**——原先 OnPaint 写 46、
    /// OnMouseMove 写 48，悬停/点击整体偏 2px，100% 缩放下就错（与 DPI 无关）。</summary>
    private const int RowsTop = 46;

    public event Action<LiveFailAlert>? AlertClicked;

    public LiveAlertPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Theme.Surface;
    }

    public void SetData(List<LiveFailAlert>? alerts)
    {
        alerts ??= new List<LiveFailAlert>();
        var sig = AlertSig(alerts);
        if (_hasSig && sig == _paintSig) return;
        _hasSig = true;
        _paintSig = sig;
        PaintGeneration++;
        _alerts = alerts;
        Invalidate();
    }

    private static string AlertSig(List<LiveFailAlert> alerts)
    {
        if (alerts.Count == 0) return "";
        var sb = new System.Text.StringBuilder(alerts.Count * 24);
        foreach (var a in alerts)
            sb.Append(a.Id).Append('\u0001').Append(a.TimeText).Append('\u0001')
                .Append(a.Sn).Append('\u0001').Append(a.FailReason).Append('\u0002');
        return sb.ToString();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int startY = RowsTop;
        int rowH = 34;
        if (e.Y >= startY)
        {
            int idx = (e.Y - startY) / rowH;
            if (idx >= 0 && idx < _alerts.Count)
            {
                if (_hoverIndex != idx) { _hoverIndex = idx; Cursor = Cursors.Hand; Invalidate(); }
                return;
            }
        }
        if (_hoverIndex != -1) { _hoverIndex = -1; Cursor = Cursors.Default; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverIndex != -1) { _hoverIndex = -1; Cursor = Cursors.Default; Invalidate(); }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (_hoverIndex >= 0 && _hoverIndex < _alerts.Count)
        {
            AlertClicked?.Invoke(_alerts[_hoverIndex]);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        Theme.DrawCard(g, ClientRectangle, null);
        Theme.DrawHeading(g, "最新 FAIL", _alerts.Count > 0 ? $"{_alerts.Count} 条，点击查看" : null,
            new Rectangle(20, 12, Width - 40, 26));

        int startY = RowsTop;
        if (_alerts.Count == 0)
        {
            TextRenderer.DrawText(g, "今天还没有 FAIL", Theme.Body,
                new Rectangle(20, startY, Width - 40, Math.Max(40, Height - startY - 20)), Theme.TextFaint,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        int rowH = 34;
        int maxRows = (Height - startY - 8) / rowH;
        using var sepPen = new Pen(Theme.Border, 1f);
        using var dotB = new SolidBrush(Theme.Danger);

        for (int i = 0; i < Math.Min(maxRows, _alerts.Count); i++)
        {
            var a = _alerts[i];
            int y = startY + (i * rowH);
            var rowRect = new Rectangle(8, y, Width - 16, rowH);

            if (i == _hoverIndex)
                using (var rowB = new SolidBrush(Theme.ChartHover)) g.FillRectangle(rowB, rowRect);
            if (i > 0) g.DrawLine(sepPen, 20, y, Width - 20, y);

            g.FillEllipse(dotB, 20, y + rowH / 2 - 3, 6, 6);

            string timeStr = a.TimeText.Length >= 19 ? a.TimeText.Substring(11, 5) : a.TimeText;
            TextRenderer.DrawText(g, timeStr, Theme.Small,
                new Rectangle(34, y, 44, rowH), Theme.TextFaint,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            // 机台号只在与本机不同时显示（结果目录混入别台文件时才有意义）
            int x = 82;
            if (!string.IsNullOrEmpty(a.StationId) && !string.Equals(a.StationId, AppState.StationId, StringComparison.OrdinalIgnoreCase))
            {
                TextRenderer.DrawText(g, a.StationId, Theme.Small,
                    new Rectangle(x, y, 48, rowH), Theme.TextSub,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                x += 52;
            }

            // 故障项在前（黑），SN 在后（灰）：操作员先看坏在哪，再看是哪一片
            int right = Width - 20;
            int snW = Math.Min(TextRenderer.MeasureText(a.Sn ?? "", Theme.Small).Width, Math.Max(60, (right - x) / 2));
            int reasonW = Math.Max(30, right - x - snW - 12);
            TextRenderer.DrawText(g, a.FailReason, Theme.Body,
                new Rectangle(x, y, reasonW, rowH), Theme.TextMain,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, a.Sn, Theme.Small,
                new Rectangle(right - snW, y, snW, rowH), Theme.TextFaint,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
        }
        catch (Exception ex)
        {
            Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}");
            try { TextRenderer.DrawText(e.Graphics, "（自绘异常，详见日志）", Theme.Small, ClientRectangle, Theme.TextFaint); } catch { }
        }
    }
}

/// <summary>
/// 总览主视觉：左侧超大细体「今日良率」，右侧四个计数（总测试 / PASS / FAIL / 中断）以细竖线分隔，
/// 底部一行型号与节拍。良率低于 95%（与小时图低良率点同一阈值）时数字转红——全页最醒目的就是这一个数。
/// </summary>
public sealed class TodayHero : Control
{
    public const double LowYieldThreshold = 95.0;

    private string _yield = "—";
    private bool _yieldLow;
    private readonly string[] _labels = { "总测试", "PASS", "FAIL", "中断" };
    private readonly Color[] _dots = { Theme.TextMain, Theme.ChartPass, Theme.Danger, Theme.Warning };
    private readonly string[] _values = { "—", "—", "—", "—" };
    private string _modelLine = "";
    private string _taktLine = "";

    public int PaintGeneration { get; private set; }

    public TodayHero()
    {
        DoubleBuffered = true;
        BackColor = Theme.Surface;
        Height = 156;
        AccessibleRole = AccessibleRole.Grouping;
        AccessibleName = "今日产出";
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public string YieldText => _yield;
    public bool YieldLow => _yieldLow;
    public string ValueOf(int index) => _values[index];
    public string ModelLine => _modelLine;
    public string TaktLine => _taktLine;

    /// <summary>pass+fail=0 时良率显示「—」且不判低。返回是否真的有变化（无变化不重绘）。</summary>
    public bool SetData(int total, int pass, int fail, int interrupted, double yieldPct, string modelLine, string taktLine)
    {
        bool has = pass + fail > 0;
        var y = has ? $"{yieldPct:F1}%" : "—";
        var low = has && yieldPct < LowYieldThreshold;
        var vals = new[] { total.ToString("N0"), pass.ToString("N0"), fail.ToString("N0"), interrupted.ToString("N0") };
        modelLine ??= "";
        taktLine ??= "";
        if (y == _yield && low == _yieldLow && modelLine == _modelLine && taktLine == _taktLine
            && vals.SequenceEqual(_values)) return false;
        _yield = y; _yieldLow = low; _modelLine = modelLine; _taktLine = taktLine;
        Array.Copy(vals, _values, 4);
        AccessibleDescription = $"今日良率 {_yield}，总测试 {vals[0]}，PASS {vals[1]}，FAIL {vals[2]}，中断 {vals[3]}";
        PaintGeneration++;
        Invalidate();
        return true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
            var g = e.Graphics;
            Theme.DrawCard(g, ClientRectangle, null);
            const int pad = 24;
            int footY = Height - 34;

            // 左：良率
            // 标签统一在 labelY 一行；所有数字底边对齐到 valueBottom（大小数字共一条基线附近）
            const int labelY = 18;
            int valueBottom = footY - 12;
            int leftW = Math.Clamp(Width * 36 / 100, 220, 420);
            TextRenderer.DrawText(g, "今日良率", Theme.Small,
                new Rectangle(pad, labelY, leftW - pad, 18), Theme.TextFaint,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, _yield, Theme.Display,
                new Rectangle(pad - 4, labelY + 18, leftW - pad, valueBottom - labelY - 18 + 8), _yieldLow ? Theme.Danger : Theme.TextMain,
                TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);

            // 右：四个计数，等宽列，列间细竖线
            int colX = leftW;
            int colW = Math.Max(60, (Width - leftW - pad) / 4);
            using var sep = new Pen(Theme.Border);
            var oldSmooth = g.SmoothingMode;
            for (int i = 0; i < 4; i++)
            {
                int x = colX + i * colW + pad;
                g.DrawLine(sep, colX + i * colW, labelY + 2, colX + i * colW, valueBottom);
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var dot = new SolidBrush(_dots[i])) g.FillEllipse(dot, x, labelY + 6, 6, 6);
                g.SmoothingMode = oldSmooth;
                TextRenderer.DrawText(g, _labels[i], Theme.Small,
                    new Rectangle(x + 12, labelY, colW - pad - 12, 18), Theme.TextFaint,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                var valueColor = i == 2 && _values[2] != "0" && _values[2] != "—" ? Theme.Danger : Theme.TextMain;
                TextRenderer.DrawText(g, _values[i], Theme.Number,
                    new Rectangle(x - 2, labelY + 18, colW - pad, valueBottom - labelY - 18 + 2), valueColor,
                    TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            }

            // 底：型号（左）+ 节拍（右区），一条细横线隔开
            g.DrawLine(sep, pad, footY, Width - pad, footY);
            TextRenderer.DrawText(g, _modelLine, Theme.Small,
                new Rectangle(pad, footY, leftW - pad - 8, Height - footY), Theme.TextFaint,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, _taktLine, Theme.Small,
                new Rectangle(colX + pad, footY, Width - colX - pad * 2, Height - footY), Theme.TextSub,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
        catch (Exception ex)
        {
            Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}");
            try { TextRenderer.DrawText(e.Graphics, "（自绘异常，详见日志）", Theme.Small, ClientRectangle, Theme.TextFaint); } catch { }
        }
    }
}
