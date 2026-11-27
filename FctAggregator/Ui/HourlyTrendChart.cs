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
