namespace FctAggregator;

public enum IssueSeverity { Critical, Warning, Info }

/// <summary>一件「需要处理」的事。Actions 的 Key 由 MainForm 解释：fail:测项 / todo / device / reprobe / diag。</summary>
public sealed record Issue(
    IssueSeverity Severity, string Kind, string Title, string Meta,
    IReadOnlyList<(string Label, string Key)> Actions, int[]? Spark = null);

/// <summary>生成问题卡所需的现场数据（纯数据，方便自检直接构造）。</summary>
public sealed class IssueInputs
{
    public string Status = "running";
    public string ResultsRootEvidence = "";
    public bool IniFound = true;
    public string IniError = "";
    public List<(DeviceInfo Device, string Duration)> OfflineDevices = new();
    public List<TopFailItem> TopFails = new();
    public Dictionary<string, int> MonthCounts = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>测项 → 今天逐小时 FAIL 次数（迷你柱用，可空）。</summary>
    public Dictionary<string, int[]> HourlyByItem = new(StringComparer.OrdinalIgnoreCase);
    public int PendingTodo;
    public string TopTodoTitle = "";
    public int TopTodoCount;
    public List<string> BaselineAlerts = new();
    public int TodayTotal;
    public double TodayYield;
}

/// <summary>
/// 问题卡规则：结果目录 → 设备掉线 → 重复 FAIL → 待确认待办 → 基线提醒 → FCT.ini；
/// 同一紧急程度内保持这个顺序，最多 6 张。没有任何问题时给一张「现在没有要处理的事」。
/// </summary>
public static class IssueBuilder
{
    public const int MaxCards = 6;
    /// <summary>今天同一测项 FAIL 达到几次算「重复」。</summary>
    public const int RepeatToday = 2;

    public static List<Issue> Build(IssueInputs x)
    {
        var list = new List<Issue>();
        if (x.Status == "error")
            list.Add(new Issue(IssueSeverity.Critical, "采集没有在跑", "结果目录未找到",
                (x.ResultsRootEvidence.Length > 0 ? x.ResultsRootEvidence + "。" : "") + "程序每 30 秒自动重探，目录出现后自动开始采集。",
                new[] { ("看诊断", "diag") }));

        if (x.OfflineDevices.Count > 0)
        {
            if (x.OfflineDevices.Count <= 2)
                foreach (var (d, dur) in x.OfflineDevices)
                    list.Add(new Issue(IssueSeverity.Critical, "设备掉线", $"{d.Name} · {d.Port}",
                        (dur.Length > 0 ? dur + "。" : "") + "Windows 枚举不到这个串口，检查线缆或设备电源。",
                        new[] { ("看设备", "device"), ("重新探测", "reprobe") }));
            else
            {
                var names = string.Join("、", x.OfflineDevices.Take(4).Select(o => o.Device.Name));
                if (x.OfflineDevices.Count > 4) names += $" 等 {x.OfflineDevices.Count} 台";
                list.Add(new Issue(IssueSeverity.Critical, "设备掉线", $"{x.OfflineDevices.Count} 路 COM 掉线",
                    names + "。多路同时掉线，先查 USB 转串口集线器或主机电源。",
                    new[] { ("看设备", "device"), ("重新探测", "reprobe") }));
            }
        }

        foreach (var f in x.TopFails)
        {
            var month = RepeatFailMonth.Lookup(x.MonthCounts, f.FailItem);
            bool repeatToday = f.Count >= RepeatToday;
            bool repeatMonth = month >= RepeatFailMonth.Threshold;
            if (!repeatToday && !repeatMonth) continue;
            var sev = f.Count >= 3 || repeatMonth ? IssueSeverity.Critical : IssueSeverity.Warning;
            var meta = $"今天 {f.Count} 次" + (month > 0 ? $"，本月 {month} 次" : "") + "。";
            if (!string.IsNullOrEmpty(f.RootCauseHint)) meta += f.RootCauseHint;
            x.HourlyByItem.TryGetValue(f.FailItem, out var spark);
            list.Add(new Issue(sev, "重复 FAIL", f.FailItem, meta,
                new[] { ("看明细", "fail:" + f.FailItem), ("去待办", "todo") }, spark));
        }

        if (x.PendingTodo > 0)
            list.Add(new Issue(IssueSeverity.Warning, "待确认", $"{x.PendingTodo} 条待办等你确认",
                x.TopTodoTitle.Length > 0 ? $"次数最多的是 {x.TopTodoTitle}（{x.TopTodoCount} 次）。确认后会建维修记录。" : "确认后会建维修记录。",
                new[] { ("去确认", "todo") }));

        foreach (var line in x.BaselineAlerts.Take(2))
            list.Add(new Issue(IssueSeverity.Warning, "良率提醒", "低于本机自学习基线", line, new[] { ("看明细", "fail:") }));

        if (!x.IniFound)
            list.Add(new Issue(IssueSeverity.Warning, "设备状态不可用", "未找到 FCT.ini",
                (x.IniError.Length > 0 ? x.IniError + "。" : "") + "设备在线检测需要 FCT.ini 里的 COM 登记。",
                new[] { ("看设备", "device") }));

        if (list.Count == 0)
            list.Add(new Issue(IssueSeverity.Info, "一切正常", "现在没有要处理的事",
                x.TodayTotal > 0 ? $"今天已测 {x.TodayTotal} 件，良率 {x.TodayYield:F1}%。有重复 FAIL 或设备掉线时会出现在这里。"
                                 : "今天还没有测试记录。有重复 FAIL 或设备掉线时会出现在这里。",
                Array.Empty<(string, string)>()));

        return list
            .Select((iss, i) => (iss, i))
            .OrderBy(t => t.iss.Severity)
            .ThenBy(t => t.i)
            .Take(MaxCards)
            .Select(t => t.iss)
            .ToList();
    }
}

/// <summary>
/// 「实时」页：上方逐小时产出大图，下方「需要处理」问题卡（每张带处理按钮）。
/// 计数、良率、设备、最新 FAIL 在左侧状态栏常驻，这里不重复。
/// </summary>
public sealed class LivePage : Panel
{
    private readonly HourlyTrendChart _chart = new() { Dock = DockStyle.Fill };
    private readonly Label _chartHint = new();
    private readonly TableLayoutPanel _cards;
    private readonly Label _issuesHint = new();
    private string _issueSig = "";

    public event Action<string>? ActionRequested;

    public HourlyTrendChart Chart => _chart;
    public IReadOnlyList<Issue> CurrentIssues { get; private set; } = Array.Empty<Issue>();

    public LivePage()
    {
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;
        Padding = new Padding(16);
        DoubleBuffered = true;

        // 小时图自己画白卡和标题，直接放进网格（外面再套 SectionPanel 会出双边框）
        _chart.Margin = new Padding(0);

        var issuesHead = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = Theme.Bg, Tag = Theme.SkipTag };
        var title = new Label
        {
            Text = "需要处理", Font = Theme.SectionTitle, ForeColor = Theme.TextMain, BackColor = Theme.Bg,
            AutoSize = true, Location = new Point(2, 16),
        };
        _issuesHint.Font = Theme.Small;
        _issuesHint.ForeColor = Theme.TextFaint;
        _issuesHint.BackColor = Theme.Bg;
        _issuesHint.AutoSize = true;
        _issuesHint.Location = new Point(84, 19);
        _issuesHint.Text = "按紧急程度排列，处理完会自动消失";
        issuesHead.Controls.Add(title);
        issuesHead.Controls.Add(_issuesHint);

        _cards = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, BackColor = Theme.Bg,
            Tag = Theme.SkipTag, Margin = new Padding(0), Padding = new Padding(0),
        };
        for (int i = 0; i < 3; i++) _cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        _cards.RowStyles.Add(new RowStyle(SizeType.Absolute, 156));
        _cards.RowStyles.Add(new RowStyle(SizeType.Absolute, 156));

        var issuesHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Tag = Theme.SkipTag };
        issuesHost.Controls.Add(_cards);
        issuesHost.Controls.Add(issuesHead);

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Theme.Bg,
            Tag = Theme.SkipTag, Margin = new Padding(0), Padding = new Padding(0),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 44 + 156 * 2 + Theme.Gap));
        grid.Controls.Add(_chart, 0, 0);
        grid.Controls.Add(issuesHost, 0, 1);
        Controls.Add(grid);

        // 卡片区高度随窗口：一排放不下 2 行就只放 1 行（少于 3 张卡也只占 1 行）
        Resize += (_, _) => FitCardRows(grid);
    }

    private void FitCardRows(TableLayoutPanel grid)
    {
        int n = CurrentIssues.Count;
        int rows = n > 3 && Height > 44 + 156 * 2 + 260 ? 2 : 1;
        var h = 44 + 156 * rows + (rows - 1) * Theme.Gap;
        if ((int)grid.RowStyles[1].Height != h) grid.RowStyles[1].Height = h;
    }

    public void SetIssues(List<Issue> issues)
    {
        var sig = string.Join("\u0001", issues.Select(i => $"{i.Severity}|{i.Kind}|{i.Title}|{i.Meta}|{string.Join(",", i.Spark ?? Array.Empty<int>())}"));
        if (sig == _issueSig) return;
        _issueSig = sig;
        CurrentIssues = issues;

        _cards.SuspendLayout();
        while (_cards.Controls.Count > 0)
        {
            var c = _cards.Controls[0];
            _cards.Controls.RemoveAt(0);
            c.Dispose();
        }
        for (int i = 0; i < issues.Count; i++)
        {
            var card = new IssueCard(issues[i])
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(i % 3 == 0 ? 0 : Theme.Gap / 2, i < 3 ? 0 : Theme.Gap, i % 3 == 2 ? 0 : Theme.Gap / 2, 0),
            };
            card.ActionRequested += k => ActionRequested?.Invoke(k);
            _cards.Controls.Add(card, i % 3, i / 3);
        }
        _cards.ResumeLayout(true);
        _issuesHint.Text = issues.Count == 1 && issues[0].Severity == IssueSeverity.Info
            ? "有重复 FAIL、设备掉线、待确认待办时会出现在这里"
            : $"{issues.Count} 件，按紧急程度排列，处理完会自动消失";
        if (Parent != null && Controls.Count > 0 && Controls[0] is TableLayoutPanel g) FitCardRows(g);
    }
}
