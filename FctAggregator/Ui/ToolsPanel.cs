namespace FctAggregator;

/// <summary>
/// 「工具」页（v3.60.0）：备份 / 调试 / TDMS 波形 三个不常用的页面收进一处，顶部分段切换。
/// 子页面本身不变（各自带页头）；TDMS 是内嵌窗体，切走时停用、切回时再激活。
/// </summary>
public sealed class ToolsPanel : Panel
{
    private readonly Segmented _tabs = new(new[] { "测试程序备份", "诊断与维护", "TDMS 波形" });
    private readonly Control[] _pages;
    private readonly ToolHost _tdms;

    public BackupCodePanel Backup { get; }
    public DebugPanel Debug { get; }
    public int Selected => _tabs.Selected;

    public ToolsPanel(Engine engine, ToolHost tdms)
    {
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;
        _tdms = tdms;
        Backup = new BackupCodePanel(engine) { Dock = DockStyle.Fill };
        Debug = new DebugPanel(engine) { Dock = DockStyle.Fill };
        _pages = new Control[] { Backup, Debug, tdms };

        var bar = new Panel { Dock = DockStyle.Top, Height = 48, BackColor = Theme.Bg, Tag = Theme.SkipTag, Padding = new Padding(20, 14, 16, 0) };
        _tabs.Font = Theme.Body;
        _tabs.Height = 30;
        _tabs.Width = _tabs.PreferredWidth();
        _tabs.Location = new Point(20, 14);
        _tabs.SelectedChanged += ShowTab;
        bar.Controls.Add(_tabs);

        var host = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Tag = Theme.SkipTag };
        foreach (var p in _pages) { p.Dock = DockStyle.Fill; p.Visible = false; host.Controls.Add(p); }
        Theme.Apply(Backup);
        Theme.Apply(Debug);
        Controls.Add(host);
        Controls.Add(bar);
        ShowTab(0);
    }

    public void Select(int index) { if (_tabs.Selected == index) ShowTab(index); else _tabs.Selected = index; }

    private void ShowTab(int index)
    {
        for (int i = 0; i < _pages.Length; i++) _pages[i].Visible = i == index;
        if (index == 2) { _tdms.Ensure(); _tdms.ActivateTool(); }
        else _tdms.DeactivateTool();
        if (index == 0) Backup.Refresh2();
    }

    /// <summary>离开工具页时停用内嵌 TDMS（释放焦点与键盘钩子）。</summary>
    public void Deactivate() => _tdms.DeactivateTool();

    public void Activate()
    {
        if (_tabs.Selected == 2) { _tdms.Ensure(); _tdms.ActivateTool(); }
        if (_tabs.Selected == 0) Backup.Refresh2();
    }
}
