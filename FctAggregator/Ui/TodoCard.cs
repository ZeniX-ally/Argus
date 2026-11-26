using System.Drawing.Drawing2D;

namespace FctAggregator;

public sealed class TodoCard : BoardCardBase
{
    public TodoItem Item { get; }

    public override string ColumnKey => MaintenanceMeta.DefaultStatus;

    private static readonly Font TitleFont = new("Microsoft YaHei UI", 9F, FontStyle.Bold);
    private static readonly Font BodyFont = new("Microsoft YaHei UI", 8.25F);
    private static readonly Font MetaFont = new("Microsoft YaHei UI", 8F);
    private static readonly Font TagFont = new("Microsoft YaHei UI", 7.5F, FontStyle.Bold);

    private static readonly Color Accent = Theme.Danger;

    public TodoCard(TodoItem item)
    {
        Item = item;
        Height = 88 + VariantLineCount * 16;
        Tip.SetToolTip(this, BuildTooltip());
        SetAccessibleLabel($"未确认不良 {Item.Title}（优先级 {Item.PriorityZh}，区间内 {Item.RangeCount} 次）");
        AccessibleDescription = BuildTooltip();
    }

    private int VariantLineCount =>
        Item.VariantCount <= 1 ? 0 : Math.Min(2, Item.Variants.Count);

    private string BuildTooltip()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"【未确认不良】{Item.Title}");
        sb.AppendLine($"优先级: {Item.PriorityZh}（按 fail 次数）");
        if (Item.MonthCount >= RepeatFailMonth.Threshold)
            sb.AppendLine($"本月: {Item.MonthCount} 次（达到重复故障线）");
        sb.AppendLine($"区间内: {Item.RangeCount} 次   累计: {Item.TotalCount} 次");
        if (Item.VerdictTotal > 0)
            sb.AppendLine($"判定方向（近 90 天）: {Judgment.VerdictView.Label(Item.VerdictKindOf, 1.0, false, withConfidence: false)}" +
                $"（机台 {Item.VerdictMachine} / 产品 {Item.VerdictProduct} / 不确定 {Item.VerdictUncertain} / 中止 {Item.VerdictAborted}）");
        if (Item.VariantCount > 1)
        {
            sb.AppendLine($"已合并 {Item.VariantCount} 个同类测试项：");
            foreach (var v in Item.Variants.Take(10)) sb.AppendLine($"   · {v}");
            if (Item.Variants.Count > 10) sb.AppendLine($"   …另有 {Item.Variants.Count - 10} 项");
        }
        sb.AppendLine($"首次出现: {(string.IsNullOrEmpty(Item.FirstSeen) ? "—" : Item.FirstSeen)}");
        sb.AppendLine($"最近出现: {(string.IsNullOrEmpty(Item.LastSeen) ? "—" : Item.LastSeen)}");
        if (!string.IsNullOrWhiteSpace(Item.Model)) sb.AppendLine($"型号: {Item.Model}");
        if (!string.IsNullOrWhiteSpace(Item.StationId)) sb.AppendLine($"机台: {Item.StationId}");
        sb.AppendLine();
        sb.AppendLine("单击=预览详情(含合并清单、可复制) · 双击=确认问题 · 拖到其它列=确认并置为该状态");
        sb.Append("右键=确认/置状态/删除 · 处理完拖到「已完成」它就不在了");
        return sb.ToString();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);

        // 白卡细边；左侧 3px 优先级色条是唯一的色块。「未确认」用红字，不再整圈红虚线 + 实心胶囊。
        using (var path = MaintenanceDraw.Rounded(r, 3))
        {
            using (var bg = new SolidBrush(Hover ? Theme.RowHover : Theme.Surface))
                g.FillPath(bg, path);
            using var pen = new Pen(Hover ? Theme.BorderHi : Theme.Border, 1f);
            g.DrawPath(pen, path);
        }

        var prioColor = TodoGrouping.PriorityColorOf(Item.SortCount);
        using (var bar = new SolidBrush(prioColor))
            g.FillRectangle(bar, new Rectangle(1, 4, 3, Height - 9));

        const int left = 14;

        const int tagW = 54;
        TextRenderer.DrawText(g, Item.Title, TitleFont,
            new Rectangle(left, 6, Math.Max(20, Width - left - tagW - 10), 18),
            Theme.TextMain, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        var tag = new Rectangle(Width - tagW - 8, 7, tagW, 16);
        TextRenderer.DrawText(g, "未确认", TagFont, tag, Theme.Danger,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter);

        var prio = $"优先级 {Item.PriorityZh}";
        var pw = TextRenderer.MeasureText(prio, TagFont).Width + 4;
        var pr = new Rectangle(left, 28, pw, 16);
        TextRenderer.DrawText(g, prio, TagFont, pr, Theme.TextFaint,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter);

        var counts = Item.MonthCount >= RepeatFailMonth.Threshold
            ? $"本月 {Item.MonthCount} 次"
            : Item.RangeCount == Item.TotalCount
                ? $"{Item.TotalCount} 次不良"
                : $"区间 {Item.RangeCount} 次 · 累计 {Item.TotalCount} 次";
        // v3.66.0 判定方向签：右端贴边，颜色机台蓝/产品红/其余灰。票数按近 90 天，多数派出方向。
        // 没判过（全零）不出签——不制造噪音。
        int chipReserve = 0;
        var chipText = "";
        Color chipColor = Theme.TextFaint;
        if (Item.VerdictTotal > 0)
        {
            var vk = Item.VerdictKindOf;
            chipText = $"{Judgment.VerdictView.Chip(vk)} {Math.Max(Item.VerdictMachine, Item.VerdictProduct)}/{Item.VerdictTotal}";
            if (vk is Judgment.VerdictKind.Aborted or Judgment.VerdictKind.Uncertain)
                chipText = Judgment.VerdictView.Chip(vk);
            chipColor = FailListPanel.VerdictColor(Judgment.VerdictView.ToneOf(vk, 1.0));
            chipReserve = TextRenderer.MeasureText(chipText, TagFont).Width + 6;
        }
        TextRenderer.DrawText(g, counts, BodyFont,
            new Rectangle(pr.Right + 6, 28, Math.Max(20, Width - pr.Right - 14 - chipReserve), 16),
            Theme.BrandRed, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if (chipReserve > 0)
            TextRenderer.DrawText(g, chipText, TagFont,
                new Rectangle(Width - chipReserve - 8, 28, chipReserve, 16),
                chipColor, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);

        var merged = Item.VariantCount > 1 ? $"已合并 {Item.VariantCount} 个同类项 · " : "";
        var model = string.IsNullOrWhiteSpace(Item.Model) ? "—" : Item.Model;
        var station = string.IsNullOrWhiteSpace(Item.StationId) ? "—" : Item.StationId;
        TextRenderer.DrawText(g, $"{merged}{model} · {station}", MetaFont,
            new Rectangle(left, 48, Math.Max(20, Width - left - 8), 16),
            Theme.GrayDark, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        int y = 64;
        int lines = VariantLineCount;
        for (int i = 0; i < lines; i++)
        {
            var text = "· " + Item.Variants[i];
            if (i == lines - 1 && Item.VariantCount > lines)
                text += $"   +{Item.VariantCount - lines} 项";
            TextRenderer.DrawText(g, text, MetaFont,
                new Rectangle(left + 2, y, Math.Max(20, Width - left - 10), 16),
                Theme.GrayDark, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            y += 16;
        }

        TextRenderer.DrawText(g, $"最近 {ShortTime(Item.LastSeen)}", MetaFont,
            new Rectangle(left, y + 2, Math.Max(20, Width - left - 96), 16),
            Theme.TextMuted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(g, Hover ? "单击预览" : "待确认", MetaFont,
            new Rectangle(Width - 92, y + 2, 86, 16),
            Hover ? Theme.Primary : Theme.TextFaint, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        }
        catch (Exception ex)
        {
            Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}");
            try { TextRenderer.DrawText(e.Graphics, "（自绘异常，详见日志）", Theme.Small, ClientRectangle, Theme.TextFaint); } catch { }
        }
    }

    public (string title, string subtitle, List<(string, string)> rows, string footer) BuildPreview()
    {
        var rows = new List<(string, string)>
        {
            ("状　　态:", "未确认不良（待办）"),
            ("优 先 级:", $"{Item.PriorityZh}（按 fail 次数：高≥{TodoGrouping.HighThreshold} / 中≥{TodoGrouping.MediumThreshold}）"),
            ("区间内次数:", $"{Item.RangeCount} 次"),
            ("累计次数:", $"{Item.TotalCount} 次"),
            ("本月次数:", Item.MonthCount > 0 ? $"{Item.MonthCount} 次" : "—"),
            ("判定方向:", Item.VerdictTotal > 0
                ? $"{Judgment.VerdictView.Label(Item.VerdictKindOf, 1.0, false, withConfidence: false)}（近 90 天：机台 {Item.VerdictMachine} / 产品 {Item.VerdictProduct} / 不确定 {Item.VerdictUncertain} / 中止 {Item.VerdictAborted}）"
                : "—"),
            ("合并项数:", Item.VariantCount > 1 ? $"{Item.VariantCount} 个同类测试项" : "未合并（1 项）"),
            ("首次出现:", string.IsNullOrEmpty(Item.FirstSeen) ? "—" : Item.FirstSeen),
            ("最近出现:", string.IsNullOrEmpty(Item.LastSeen) ? "—" : Item.LastSeen),
            ("型　　号:", string.IsNullOrWhiteSpace(Item.Model) ? "—" : Item.Model),
            ("机　　台:", string.IsNullOrWhiteSpace(Item.StationId) ? "—" : Item.StationId),
            ("归并键:", Item.GroupKey),
        };
        return (Item.Title,
                $"未确认不良 · 优先级{Item.PriorityZh} · {Item.SortCount} 次",
                rows,
                "双击卡片=确认问题 · 拖到其它列=确认并置为该状态 · 右键=更多操作(含删除)");
    }
}

public sealed class TodoRange
{
    public string Label { get; }
    public DateTime? From { get; }
    public DateTime? To { get; }

    public TodoRange(string label, DateTime? from, DateTime? to)
    {
        Label = label; From = from; To = to;
    }

    public override string ToString() => Label;

    public static TodoRange[] Presets(int defaultDays) => new[]
    {
        OfDays("近 7 天", 7),
        OfDays($"近 {defaultDays} 天", defaultDays),
        OfDays("近 90 天", 90),
        new TodoRange("全部（永久保留）", null, null),
        new TodoRange("自定义…", DateTime.Today, DateTime.Today),
    };

    public static TodoRange OfDays(string label, int days) =>
        new(label, DateTime.Today.AddDays(-Math.Max(0, days - 1)), DateTime.Today);
}

public class TodoRangeForm : AppForm
{
    public DateTime From => _from.Value.Date;
    public DateTime To => _to.Value.Date;

    private readonly DateTimePicker _from;
    private readonly DateTimePicker _to;

    public TodoRangeForm(DateTime? from, DateTime? to)
    {
        Text = "选择待办时间区间";
        Width = 380; Height = 200;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        ShowInTaskbar = false;
        Font = Theme.CachedFont("Microsoft YaHei UI", 9F);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Padding = new Padding(16, 12, 16, 6),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));

        _from = new DateTimePicker
        {
            Dock = DockStyle.Fill, Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd",
            Value = from ?? DateTime.Today.AddDays(-29), Margin = new Padding(3, 5, 3, 5),
        };
        _to = new DateTimePicker
        {
            Dock = DockStyle.Fill, Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd",
            Value = to ?? DateTime.Today, Margin = new Padding(3, 5, 3, 5),
        };
        layout.Controls.Add(new Label { Text = "开始:", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
        layout.Controls.Add(_from, 1, 0);
        layout.Controls.Add(new Label { Text = "结束:", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 1);
        layout.Controls.Add(_to, 1, 1);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(10, 8, 10, 8),
        };
        var ok = new Button { Text = "确定", Width = 84, Height = 28, DialogResult = DialogResult.None };
        ok.Click += (_, _) =>
        {
            if (_from.Value.Date > _to.Value.Date)
            {
                MessageBox.Show("开始日期不能晚于结束日期。", "提示");
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        };
        var cancel = new Button { Text = "取消", Width = 84, Height = 28, DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange(new Control[] { ok, cancel });
        AcceptButton = ok; CancelButton = cancel;

        var note = new Label
        {
            Dock = DockStyle.Bottom, Height = 22, Padding = new Padding(16, 0, 16, 0),
            ForeColor = Theme.TextMuted,
            Text = "只影响「待办」列的显示范围，不会删除任何待办。",
        };

        Controls.Add(layout);
        Controls.Add(note);
        Controls.Add(buttons);
    }
}
