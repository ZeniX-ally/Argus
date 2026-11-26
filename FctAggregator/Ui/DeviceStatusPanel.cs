using System.Drawing.Drawing2D;

namespace FctAggregator;

public class DeviceStatusPanel : Panel
{
    private readonly AppConfig _cfg;
    private readonly System.Windows.Forms.Timer _timer;
    private FileSystemWatcher? _iniWatch;
    private string _watchPath = "";
    private volatile bool _busy;
    private volatile bool _pending;
    private FctIniData _data = new();

    private readonly PageHeader _header = new();
    private readonly InfoList _info = new() { Dock = DockStyle.Fill };
    private readonly TableLayoutPanel _grid;
    private readonly Label _empty;
    private int _layoutSig;
    private int _lastMinute = -1;

    /// <summary>设备卡固定行高（两行式：灯 + 名称 + 状态 / 端口）。</summary>
    public const int CardRowHeight = 72;

    /// <summary>
    /// 布局：页头一句现状（掉几路 / 全部在线）+ 重新探测；左侧设备卡网格（掉线排最前），右侧 FCT.ini 信息清单。
    /// 原来的三张 KPI 卡和底部挤成一行的型号/版本文字合并进页头和右侧清单。
    /// </summary>
    public DeviceStatusPanel(AppConfig cfg)
    {
        _cfg = cfg;
        DoubleBuffered = true;
        BackColor = Theme.Bg;
        Padding = new Padding(16, 8, 16, 16);

        _header.Headline = "正在探测设备…";
        var btn = _header.AddAction(Theme.MakeButton("重新探测", 96));
        btn.Click += (_, _) => Kick(forceIni: true);
        var tip = new ToolTip { ShowAlways = true };
        tip.SetToolTip(btn, "在线 = Windows 枚举到该 COM。插拔走设备变更消息，最多再等 0.2 秒轮询。");

        _grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, BackColor = Theme.Surface, AutoScroll = true,
            Padding = new Padding(0), Margin = new Padding(0),
        };
        _grid.Resize += (_, _) => RelayoutGrid();
        _empty = new Label
        {
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            Font = Theme.Body, ForeColor = Theme.TextFaint, BackColor = Theme.Surface,
            Text = "FCT.ini 里没有登记 COM / USB 设备",
        };

        var devices = new SectionPanel("设备", 44) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, Theme.Gap, 0) };
        devices.Content.Padding = new Padding(10, 0, 10, 10);
        devices.Content.Controls.Add(_grid);
        var info = new SectionPanel("FCT.ini", 44) { Dock = DockStyle.Fill, Margin = new Padding(0) };
        info.Content.Padding = new Padding(0, 0, 0, 8);
        info.Content.Controls.Add(_info);

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Bg,
            Tag = Theme.SkipTag, Margin = new Padding(0), Padding = new Padding(0),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 340f));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        body.Controls.Add(devices, 0, 0);
        body.Controls.Add(info, 1, 0);

        Controls.Add(body);
        Controls.Add(_header);

        VisibleChanged += (_, _) => { if (Visible) Kick(false); };
        _timer = new System.Windows.Forms.Timer { Interval = 200 };
        _timer.Tick += (_, _) => { if (Visible) Kick(false); };
        _timer.Start();
        HandleCreated += (_, _) => Kick(false);
    }

    public void Refresh2() => Kick(forceIni: true);

    public void NotifyHardwareChange() => Kick(false);

    private void Kick(bool forceIni)
    {
        if (forceIni) FctIni.Invalidate();
        if (_busy) { _pending = true; return; }
        _busy = true;
        _pending = false;
        var cfgPath = _cfg.FctIniPath;
        Task.Run(() =>
        {
            FctIniData data;
            try { data = FctIni.Snapshot(cfgPath); }
            catch (Exception ex) { data = new FctIniData { Error = ex.Message, IniPath = cfgPath, ProbedAt = DateTime.Now }; }
            if (!IsHandleCreated || IsDisposed) { _busy = false; return; }
            try
            {
                BeginInvoke(() =>
                {
                    try { Apply(data); }
                    catch (Exception ex) { Logger.Warning($"[设备状态] 刷新 UI: {ex.Message}"); }
                    finally
                    {
                        _busy = false;
                        if (_pending) Kick(false);
                    }
                });
            }
            catch { _busy = false; }
        });
    }

    private void Apply(FctIniData data)
    {
        _data = data;
        DeviceUptime.Observe(data.Devices, DateTime.Now);
        // 掉线时长按分钟走：分钟变了才重画卡片（探测 200ms 一次，不能每次都重画）
        var minute = DateTime.Now.Minute;
        if (minute != _lastMinute) { _lastMinute = minute; foreach (Control c in _grid.Controls) c.Invalidate(); }
        ArmWatcher(data.Found ? data.IniPath : "");
        var probed = data.ProbedAt == default ? "尚未探测" : $"探测于 {data.ProbedAt:HH:mm:ss}";

        var (headline, bad, detail) = Summarize(data);
        _header.Headline = headline;
        _header.HeadlineColor = bad ? Theme.Danger : Theme.TextMain;
        _header.Detail = detail.Length > 0 ? $"{detail}      {probed}" : probed;
        _info.SetItems(InfoItems(data));

        SyncCards(data.Found ? SortForPage(data.Devices) : Array.Empty<DeviceInfo>());
    }

    /// <summary>页头一句话：掉线优先说，全部在线再说总数；未找到 FCT.ini 直接说。</summary>
    public static (string Headline, bool Bad, string Detail) Summarize(FctIniData data)
    {
        if (!data.Found) return ("未找到 FCT.ini", true, data.Error ?? "设备状态需要 FCT.ini 里的 COM / USB 登记");
        int on = data.Devices.Count(d => d.Type == "com" && d.Online);
        int off = data.Devices.Count(d => d.Type == "com" && !d.Online);
        int usb = data.Devices.Count(d => d.Type == "usb");
        var usbText = usb > 0 ? $"USB {usb} 台（只登记，不探在线）" : "";
        if (on + off == 0)
            return (usb > 0 ? $"登记了 {usb} 台 USB 设备" : "FCT.ini 里没有登记设备", false, usbText);
        if (off > 0)
            return ($"{off} 路 COM 掉线", true, $"{on} 路在线，共 {on + off} 路" + (usbText.Length > 0 ? $"      {usbText}" : ""));
        return ($"{on} 路 COM 全部在线", false, usbText);
    }

    /// <summary>设备页排序：掉线的 COM 在最前（要处理的先看），再在线 COM，最后 USB；同组按名称。</summary>
    public static List<DeviceInfo> SortForPage(IEnumerable<DeviceInfo> devices) =>
        devices
            .OrderBy(d => d.Type == "com" ? (d.Online ? 1 : 0) : 2)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static List<(string, string, Color?)> InfoItems(FctIniData data)
    {
        var items = new List<(string, string, Color?)>
        {
            ("文件", data.Found ? data.IniPath : (data.Error ?? "未找到"), data.Found ? null : Theme.Danger),
        };
        if (!data.Found) return items;
        items.Add(("型号", data.Models.Count > 0 ? string.Join("   ", data.Models) : "ini 里没写型号", null));
        items.Add(("软件版本", data.FwVersions.Count > 0
            ? string.Join("\n", data.FwVersions.Select(v => $"{v.Label}   {v.Version}"))
            : "ini 里没写版本", null));
        if (data.A2lFiles.Count > 0)
            items.Add(("A2L", string.Join("\n", data.A2lFiles.Select(a => a.Label)), null));
        if (data.ExtraSystemComCount > 0)
            items.Add(("未登记的 COM", $"系统另有 {data.ExtraSystemComCount} 个 COM 没在 FCT.ini 登记", Theme.Warning));
        return items;
    }

    private void SyncCards(IReadOnlyList<DeviceInfo> devs)
    {
        if (devs.Count == 0)
        {
            while (_grid.Controls.Count > 0)
            {
                var last = _grid.Controls[_grid.Controls.Count - 1];
                _grid.Controls.RemoveAt(_grid.Controls.Count - 1);
                if (last != _empty) last.Dispose();
            }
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
                var card = new DeviceCard { Dock = DockStyle.Fill, Margin = new Padding(5) };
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
        // 固定行高、按宽度定列数（每列至少 230px）：设备少时卡片不会被拉成巨块，多时出滚动条
        int w = Math.Max(1, _grid.ClientSize.Width);
        int cols = Math.Clamp(w / 230, 1, 6);
        int rows = (n + cols - 1) / cols;
        int sig = n * 100 + cols * 10 + rows;
        if (sig == _layoutSig && _grid.ColumnCount == cols && _grid.RowCount == rows) return;
        _layoutSig = sig;

        _grid.SuspendLayout();
        _grid.ColumnCount = cols;
        _grid.RowCount = rows + 1; // 末尾一行吸收剩余高度：TableLayoutPanel 会把多余空间塞给最后一行，否则末行卡片被拉高
        _grid.ColumnStyles.Clear();
        _grid.RowStyles.Clear();
        for (int c = 0; c < cols; c++)
            _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / cols));
        for (int r = 0; r < rows; r++)
            _grid.RowStyles.Add(new RowStyle(SizeType.Absolute, CardRowHeight + 10));
        _grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        int i = 0;
        foreach (Control ctl in _grid.Controls)
        {
            if (ctl is not DeviceCard) continue;
            _grid.SetColumn(ctl, i % cols);
            _grid.SetRow(ctl, i / cols);
            _grid.SetColumnSpan(ctl, 1);
            _grid.SetRowSpan(ctl, 1);
            i++;
        }
        _grid.ResumeLayout(true);
    }

    private void ArmWatcher(string iniPath)
    {
        if (string.Equals(_watchPath, iniPath, StringComparison.OrdinalIgnoreCase) && _iniWatch != null)
            return;
        try { _iniWatch?.Dispose(); } catch { }
        _iniWatch = null;
        _watchPath = iniPath ?? "";
        if (string.IsNullOrWhiteSpace(iniPath) || !File.Exists(iniPath)) return;
        try
        {
            var dir = Path.GetDirectoryName(iniPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            _iniWatch = new FileSystemWatcher(dir, Path.GetFileName(iniPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            void OnIni()
            {
                FctIni.Invalidate();
                // UI-W10：本回调在 FileSystemWatcher 的线程池线程上跑，裸 BeginInvoke 与窗口销毁竞态时
                // 会抛 InvalidOperationException——线程池线程上的未处理异常会直接结束进程（AppDomain 兜底只记日志）。
                // UiAsync.Post 已处理「已销毁 / 句柄未创建」两种情况。
                UiAsync.Post(this, () => Kick(false));
            }
            _iniWatch.Changed += (_, _) => OnIni();
            _iniWatch.Renamed += (_, _) => OnIni();
        }
        catch (Exception ex) { Logger.Warning($"[设备状态] 监视 FCT.ini 失败: {ex.Message}"); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Dispose();
            try { _iniWatch?.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}

internal sealed class DeviceCard : Control
{
    private DeviceInfo _dev = new();

    public DeviceCard()
    {
        DoubleBuffered = true;
        Dock = DockStyle.Fill;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Theme.Surface;
    }

    /// <summary>紧凑行模式（总览用）：一行「● 名称 …… 端口 状态」，行底细线分隔。</summary>
    public bool Compact { get; set; }

    public void Bind(DeviceInfo d)
    {
        if (_dev.Name == d.Name && _dev.Port == d.Port && _dev.Type == d.Type && _dev.Online == d.Online)
            return;
        _dev = new DeviceInfo { Name = d.Name, Port = d.Port, Type = d.Type, Online = d.Online };
        Invalidate();
    }

    private void PaintCompact(Graphics g, Color lamp, string st)
    {
        using (var bg = new SolidBrush(Theme.Surface)) g.FillRectangle(bg, ClientRectangle);
        using (var sep = new Pen(Theme.Border)) g.DrawLine(sep, 12, Height - 1, Width - 12, Height - 1);
        int mid = Height / 2;
        using (var b = new SolidBrush(lamp)) g.FillEllipse(b, 12, mid - 3, 6, 6);
        int stW = TextRenderer.MeasureText(st, Theme.Small).Width;
        int portW = Math.Min(TextRenderer.MeasureText(_dev.Port, Theme.Small).Width, Math.Max(40, Width / 3));
        int right = Width - 12;
        TextRenderer.DrawText(g, st, Theme.Small, new Rectangle(right - stW, 0, stW, Height),
            _dev.Online || _dev.Type == "usb" ? Theme.TextFaint : Theme.Danger,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        right -= stW + 10;
        TextRenderer.DrawText(g, _dev.Port, Theme.Small, new Rectangle(right - portW, 0, portW, Height), Theme.TextFaint,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        right -= portW + 10;
        TextRenderer.DrawText(g, string.IsNullOrEmpty(_dev.Name) ? "(未命名)" : _dev.Name, Theme.Body,
            new Rectangle(26, 0, Math.Max(20, right - 26), Height), Theme.TextMain,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    /// <summary>两行式（设备页网格）：「● 名称 …… 状态」/「端口」；掉线时卡片左侧 3px 红条。</summary>
    private void PaintTwoLine(Graphics g, Color lamp, string st, bool usb)
    {
        const int pad = 16;
        bool offline = !usb && !_dev.Online;
        if (offline && DeviceUptime.DescribeOffline(_dev, DateTime.Now) is { Length: > 0 } dur) st = dur;
        if (offline)
            using (var bar = new SolidBrush(Theme.Danger)) g.FillRectangle(bar, 0, 0, 3, Height);
        int line1 = Height / 2 - 20;
        using (var b = new SolidBrush(lamp)) g.FillEllipse(b, pad, line1 + 7, 7, 7);
        int stW = TextRenderer.MeasureText(st, Theme.Small).Width;
        TextRenderer.DrawText(g, st, Theme.Small, new Rectangle(Width - pad - stW, line1, stW, 22),
            offline ? Theme.Danger : Theme.TextFaint, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, string.IsNullOrEmpty(_dev.Name) ? "(未命名)" : _dev.Name, Theme.SectionTitle,
            new Rectangle(pad + 14, line1, Math.Max(20, Width - pad * 2 - 14 - stW - 8), 22), Theme.TextMain,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(g, _dev.Port, Theme.Small, new Rectangle(pad + 14, line1 + 24, Math.Max(20, Width - pad * 2 - 14), 18),
            Theme.TextFaint, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        bool usb = _dev.Type == "usb";
        Color lamp = usb ? Theme.LampUsb : (_dev.Online ? Theme.Success : Theme.Danger);
        string st = usb ? "USB 已登记" : (_dev.Online ? "在线" : "离线");
        if (Compact) { PaintCompact(g, lamp, st); return; }

        Theme.DrawCard(g, ClientRectangle, null);
        if (Height < 120) { PaintTwoLine(g, lamp, st, usb); return; }

        int pad = Math.Max(16, Math.Min(Width, Height) / 16);
        int lampR = Math.Clamp(Math.Min(Width, Height) / 16, 8, 14);
        var nameFont = Height >= 160 ? Theme.SectionTitle : Theme.Body;
        var portFont = Theme.Small;
        var stFont = Height >= 180 ? Theme.NumberSmall : Theme.Body;
        int nameH = Math.Max(28, lampR + 8);
        int portH = Height >= 140 ? 32 : 24;
        int stH = Height >= 180 ? 40 : 28;
        int gap = Height >= 160 ? 12 : 8;
        int blockH = nameH + gap + portH + gap + stH;
        int top = Math.Max(pad, (Height - blockH) / 2);

        using (var b = new SolidBrush(lamp))
            g.FillEllipse(b, pad, top + (nameH - lampR) / 2, lampR, lampR);

        int nameLeft = pad + lampR + 12;
        TextRenderer.DrawText(g, string.IsNullOrEmpty(_dev.Name) ? "(未命名)" : _dev.Name, nameFont,
            new Rectangle(nameLeft, top, Width - nameLeft - pad, nameH), Theme.TextMain,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        int y = top + nameH + gap;
        TextRenderer.DrawText(g, _dev.Port, portFont,
            new Rectangle(pad, y, Width - pad * 2, portH), Theme.TextFaint,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        y += portH + gap;
        // 状态文字：掉线用红，其余正文黑（颜色只留给需要处理的状态）
        TextRenderer.DrawText(g, st, stFont,
            new Rectangle(pad, y, Width - pad * 2, stH), !usb && !_dev.Online ? Theme.Danger : Theme.TextMain,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
        catch (Exception ex)
        {
            Logger.Warning($"[自绘] OnPaint 异常已兜底: {ex.Message}");
            try { TextRenderer.DrawText(e.Graphics, "（自绘异常，详见日志）", Theme.Small, ClientRectangle, Theme.TextFaint); } catch { }
        }
    }
}
