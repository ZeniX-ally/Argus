using System.Drawing.Drawing2D;

namespace FctAggregator;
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
