using System.Text;

namespace FctAggregator;

/// <summary>
/// 主窗口（v3.60.0 驾驶舱结构）：左侧常驻 <see cref="StatusRail"/>（机台 / 良率 / 计数 / 设备 / 待办 / 最新 FAIL），
/// 右侧工作区 = 顶部文字导航（实时 / FAIL / 待办 / 设备 / 工具）+ 页面。
/// 页面之间的跳转（问题卡「看明细」、状态栏点 FAIL 行）都走这里的 <see cref="RunAction"/>。
/// </summary>
public class MainForm : AppForm
{
    private static readonly string AppVersion = typeof(MainForm).Assembly.GetName().Version is { } v
        ? $"{v.Major}.{v.Minor}.{v.Build}"
        : "0.0.0";

    private readonly Engine _engine;
    private readonly AppConfig _cfg;

    private BufferedTabControl _tabs = null!;
    private NavBar _nav = null!;
    private ChipBar _chips = null!;
    private StatusRail _rail = null!;
    private Panel _progressPanel = null!;
    private Label _progressLabel = null!;
    private ThinProgress _progressBar = null!;

    private LivePage _livePage = null!;
    private FailListPanel _failPage = null!;
    private MaintenancePanel _maintPage = null!;
    private DeviceStatusPanel _devicePage = null!;
    private ToolsPanel _toolsPage = null!;
    private ToolHost _tdmsHost = null!;
    private System.Windows.Forms.Timer _timer = null!;
    private System.Windows.Forms.Timer? _autoUpdateTimer;

    private static readonly string[] PageTitles = { "实时", "FAIL", "待办", "设备", "工具" };
    private const int LivePageIndex = 0, FailPageIndex = 1, TodoPageIndex = 2, DevicePageIndex = 3, ToolsPageIndex = 4;

    private int _page = 0;

    /// <summary>当前页索引。UI 异常现场诊断用（见 UiScreenFit.DescribeActiveForm）。</summary>
    public int CurrentPageIndex => _page;

    public MainForm(Engine engine, bool debugMode = false)
    {
        _engine = engine;
        _cfg = AppConfig.Instance;
        Text = $"Argus v{AppVersion}";
        // UI-W10：AutoScaleMode.Dpi（见 Theme.ApplyDpi）会在 OnLayout 的 PerformAutoScale 里把下面这几个
        // 尺寸再乘一次缩放系数，所以工作区（**设备像素**）必须先折算回逻辑像素，否则非 100% 缩放下
        // 窗口与最小尺寸都会超出屏幕：1024×768 机台在 150% 下 MinimumSize 被撑到 1536×1080，工作区只有
        // 1024×728 —— 正好复发「右侧控件看不到」（更新日志 v3.35.x 修过一次，但当时只覆盖 100% 缩放）。
        var uiScale = UiScreenFit.AutoScaleFactor(this);
        var waPx = Screen.PrimaryScreen!.WorkingArea.Size;
        var wa = UiScreenFit.LogicalWorkArea(waPx, uiScale);
        Width = Math.Max(640, Math.Min(1408, wa.Width));
        Height = Math.Max(480, Math.Min(768, wa.Height));
        // 低分屏（1024x768 机台）下 MinimumSize 若大于工作区，会把窗口强制撑出屏幕，右侧控件看不到
        MinimumSize = new Size(Math.Min(1200, wa.Width), Math.Min(720, wa.Height));
        // 现场排查：把这几个数写进日志，Win10/Win11 的缩放差异一眼可见（见 UiScreenFit.Describe）
        Logger.Info(UiScreenFit.Describe(waPx, uiScale, new Size(Width, Height), MinimumSize, DeviceDpi));
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.Sizable;
        BackColor = Theme.Bg;
        AppIcon.Apply(this);
        Font = Theme.Body;
        KeyPreview = true;

        BuildUi();

        DesktopNotifier.Enabled = _cfg.DesktopNotify;
        DesktopNotifier.MinIntervalSeconds = _cfg.NotifyMinIntervalSec;
        DesktopNotifier.Activated += OnNotificationClicked;
        DesktopNotifier.RestoreRequested += RestoreFromTray;
        DesktopNotifier.ExitRequested += RequestExit;
        DesktopNotifier.Init();

        _timer = new System.Windows.Forms.Timer { Interval = 1000 };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Tick();
    }

    private void BuildUi()
    {
        // ── 右侧工作区：导航 + 扫描进度 + 页面 ──
        var work = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        Controls.Add(work);

        _rail = new StatusRail();
        _rail.RowClicked += (key, fail) =>
        {
            switch (key)
            {
                case "device": ShowPage(DevicePageIndex); break;
                case "todo": RunAction("todo"); break;
                case "live": ShowPage(LivePageIndex); break;
                case "fail" when fail != null: OpenReport(fail.XmlPath); break;
            }
        };
        Controls.Add(_rail);

        _tabs = new BufferedTabControl { Dock = DockStyle.Fill, HideHeaders = true, TabStop = false, Font = Theme.Body };
        work.Controls.Add(_tabs);

        _progressPanel = new Panel { Dock = DockStyle.Top, Height = 27, BackColor = Theme.Surface, Visible = false };
        _progressLabel = new Label
        {
            Dock = DockStyle.Fill, Text = "扫描准备中…", ForeColor = Theme.TextFaint, Font = Theme.Small,
            TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(20, 0, 0, 0), BackColor = Theme.Surface,
        };
        _progressBar = new ThinProgress { Dock = DockStyle.Top };
        _progressPanel.Controls.Add(_progressLabel);
        _progressPanel.Controls.Add(_progressBar);
        work.Controls.Add(_progressPanel);

        var topBar = new Panel { Dock = DockStyle.Top, Height = Theme.TopBarHeight, BackColor = Theme.Surface, Padding = new Padding(10, 0, 0, 0) };
        topBar.Paint += (_, e) =>
        {
            using var p = new Pen(Theme.Border);
            e.Graphics.DrawLine(p, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
        };
        _nav = new NavBar(PageTitles) { Dock = DockStyle.Fill };
        _nav.PageRequested += ShowPage;
        _chips = new ChipBar { Dock = DockStyle.Right, Width = 150 };
        var btnRefresh = Theme.MakeButton("刷新", 64);
        btnRefresh.Dock = DockStyle.Fill;
        btnRefresh.Margin = new Padding(0);
        btnRefresh.Click += (_, _) => RefreshCurrentPage(force: true);
        var refreshHost = new Panel { Dock = DockStyle.Right, Width = 88, BackColor = Theme.Surface, Padding = new Padding(8, 11, 16, 11) };
        refreshHost.Controls.Add(btnRefresh);
        topBar.Controls.Add(_nav);
        topBar.Controls.Add(_chips);
        topBar.Controls.Add(refreshHost);
        work.Controls.Add(topBar);

        // ── 页面 ──
        _livePage = new LivePage();
        _livePage.ActionRequested += RunAction;
        _failPage = new FailListPanel(_engine) { Dock = DockStyle.Fill };
        _maintPage = new MaintenancePanel(_engine) { Dock = DockStyle.Fill };
        _devicePage = new DeviceStatusPanel(_cfg) { Dock = DockStyle.Fill };
        _tdmsHost = new ToolHost("TDMS 波形", () => new FctTdmsViewer.MainForm()) { Dock = DockStyle.Fill };
        _toolsPage = new ToolsPanel(_engine, _tdmsHost);

        Control[] pages = { _livePage, _failPage, _maintPage, _devicePage, _toolsPage };
        for (int i = 0; i < pages.Length; i++)
        {
            var tp = new TabPage(PageTitles[i]) { Dock = DockStyle.Fill, BackColor = Theme.Bg };
            pages[i].Dock = DockStyle.Fill;
            tp.Controls.Add(pages[i]);
            if (pages[i] is not LivePage and not ToolsPanel) Theme.Apply(pages[i]);
            _tabs.TabPages.Add(tp);
        }
        _tabs.SelectedIndex = 0;
        _tabs.SelectedIndexChanged += (_, _) =>
        {
            if (_page == ToolsPageIndex) _toolsPage.Deactivate();
            _page = _tabs.SelectedIndex;
            _nav.Selected = _page;
            if (_page == ToolsPageIndex) _toolsPage.Activate();
            // 切页立刻返回；刷新下一拍再跑，避免 SelectedIndexChanged 里同步打库/扫盘卡住 UI
            BeginInvoke(() => RefreshCurrentPage());
        };

        KeyDown += OnShortcut;
    }

    private void ShowPage(int index)
    {
        if (index < 0 || index >= PageTitles.Length) return;
        CardPreviewForm.CloseCurrent();
        if (_tabs.SelectedIndex != index) _tabs.SelectedIndex = index;
        else
        {
            _page = index;
            _nav.Selected = index;
            if (index == ToolsPageIndex) _toolsPage.Activate();
            BeginInvoke(() => RefreshCurrentPage());
        }
    }

    /// <summary>问题卡 / 状态栏的动作：fail:测项、todo、device、reprobe、diag。</summary>
    private void RunAction(string key)
    {
        try
        {
            if (key.StartsWith("fail:", StringComparison.Ordinal))
            {
                ShowPage(FailPageIndex);
                _failPage.FocusItem(key[5..]);
                return;
            }
            switch (key)
            {
                case "todo":
                    ShowPage(TodoPageIndex);
                    _maintPage.FocusTodo();
                    break;
                case "device":
                    ShowPage(DevicePageIndex);
                    break;
                case "reprobe":
                    FctIni.Invalidate();
                    _devicePage.Refresh2();
                    RefreshDeviceOnline();
                    break;
                case "diag":
                    ShowPage(ToolsPageIndex);
                    _toolsPage.Select(1);
                    break;
            }
        }
        catch (Exception ex) { Logger.Warning($"页面跳转失败: {ex.Message}"); }
    }

    private void OpenReport(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            MessageBox.Show($"文件不存在:\n{path}", "打开失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        using var dlg = new FctFailRanker.XmlViewerForm(path, _engine.Db);
        dlg.ShowDialog(this);
    }

    private void RefreshCurrentPage(bool force = false)
    {
        try
        {
            switch (_page)
            {
                case LivePageIndex:
                    UpdateRail();
                    UpdateChips();
                    UpdateLive();
                    if (force) { UpdateTodoBadgeAsync(); RefreshMonthCounts(force: true); }
                    break;
                case FailPageIndex: _failPage.Refresh2(); break;
                case TodoPageIndex: _maintPage.Refresh2(); break;
                case DevicePageIndex: _devicePage.Refresh2(); break;
                case ToolsPageIndex: if (_toolsPage.Selected == 0) _toolsPage.Backup.Refresh2(); break;
            }
        }
        catch (Exception ex) { Logger.Warning($"页面刷新失败: {ex.Message}"); }
    }

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (!e.Control) return;
        int idx = e.KeyCode switch
        {
            Keys.D1 => 0, Keys.D2 => 1, Keys.D3 => 2, Keys.D4 => 3, Keys.D5 => 4,
            _ => -1,
        };
        if (idx >= 0) { ShowPage(idx); e.Handled = true; return; }
        if (e.KeyCode == Keys.R) { RefreshCurrentPage(force: true); e.Handled = true; }
    }

    private bool _forceExit;

    private void RequestExit()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(RequestExit); return; }
        _forceExit = true;
        Close();
    }

    private void HideToTray()
    {
        Hide();
        ShowInTaskbar = false;
    }

    private void RestoreFromTray()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(RestoreFromTray); return; }
        ShowInTaskbar = true;
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Show();
        Activate();
        BringToFront();
    }

    private void OnNotificationClicked()
    {
        try
        {
            if (InvokeRequired) { BeginInvoke(OnNotificationClicked); return; }
            RestoreFromTray();
            RunAction("todo");
        }
        catch (Exception ex) { Logger.Warning($"提示点击处理失败: {ex.Message}"); }
    }

    private int _tickCount = 0;
    private int _pendingTodo = 0;
    private string _topTodoTitle = "";
    private int _topTodoCount;
    private FctIniData? _lastIni;
    private Dictionary<string, int> _monthCounts = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _baselineLines = new();

    private void Tick()
    {
        _tickCount++;
        UpdateChips();
        UpdateProgress();
        UpdateRail();
        if (_page == LivePageIndex) UpdateLive();
        if (_tickCount % 3 == 1) RefreshDeviceOnline();
        if (_tickCount % 10 == 1) UpdateTodoBadgeAsync();
        if (_tickCount % 30 == 1) RefreshMonthCounts();
        if (_tickCount % 5 == 1) RefreshLiveStats();
        MaybeRefreshLearnStrip();
        AutoRefreshMaintenance();
    }

    /// <summary>看板实时性兜底：后台轻量重算数据库统计（不含磁盘扫描），跨日归零与无入库场景下 KPI 也保持与库内一致。</summary>
    private void RefreshLiveStats()
    {
        if (_engine?.Db == null) return;
        var db = _engine.Db;
        var sid = _engine.ResolvedStationId;
        Task.Run(() =>
        {
            try { CycleBackfill.Run(db, sid, DateTime.Now.ToString("yyyyMMdd"), 25); }
            catch (Exception ex) { Logger.Warning($"[节拍] 补读失败: {ex.Message}"); }
            try { AppState.RefreshDbStats(db, sid); }
            catch (Exception ex) { Logger.Warning($"[实时刷新] 统计刷新失败: {ex.Message}"); }
        });
    }

    private volatile bool _monthBusy;

    /// <summary>本月各测项失败次数（问题卡判「重复故障」用），30 秒一次。</summary>
    private void RefreshMonthCounts(bool force = false)
    {
        if (_monthBusy || _engine?.Db == null) return;
        _monthBusy = true;
        var db = _engine.Db;
        var sid = _engine.ResolvedStationId;
        Task.Run(() =>
        {
            Dictionary<string, int>? counts = null;
            try
            {
                var (from, to) = RepeatFailMonth.Range(DateTime.Today);
                counts = db.CountFailDetailsByName(from, to, sid);
            }
            catch (Exception ex) { Logger.Warning($"[实时] 本月测项次数查询失败: {ex.Message}"); }
            UiAsync.Post(this, () =>
            {
                _monthBusy = false;
                if (counts != null) _monthCounts = counts;
                if (force && _page == LivePageIndex) UpdateLive();
            });
        });
    }

    private void UpdateChips()
    {
        var s = AppState.Snapshot();
        // 顶栏右侧只在「非正常」时出声：扫描中 / 目录未找到；正常运行时状态在左侧状态栏
        var chips = new List<(string, Color)>();
        if (!s.HistoricalScanComplete && s.Status == "running") chips.Add(("历史扫描中", Theme.Warning));
        if (s.Status == "error") chips.Add(("结果目录未找到", Theme.Danger));
        _chips.SetChips(chips);
    }

    private void UpdateProgress()
    {
        var (phase, total, parsed) = AppState.GetScanProgress();
        switch (phase)
        {
            case "scanning":
                _progressPanel.Visible = true;
                _progressBar.SetIndeterminate();
                _progressLabel.Text = $"正在查找历史结果文件，已找到 {total} 个";
                break;
            case "parsing":
                _progressPanel.Visible = true;
                _progressBar.SetProgress(parsed, total);
                var pct = total > 0 ? parsed * 100.0 / total : 0;
                _progressLabel.Text = $"正在读取历史结果  {parsed:N0} / {total:N0}  {pct:F0}%";
                break;
            default:
                _progressPanel.Visible = false;
                break;
        }
    }

    /// <summary>组装左侧状态栏数据（每秒）。</summary>
    private void UpdateRail()
    {
        var s = AppState.Snapshot();
        var ini = _lastIni;
        var coms = ini?.Devices.Where(d => d.Type == "com").ToList() ?? new List<DeviceInfo>();
        var firstOff = DeviceStatusPanel.SortForPage(coms).FirstOrDefault(d => !d.Online);
        var rootNow = _engine.ResultsRoot;
        var rootDet = AutoDetect.Get(AutoDetect.KeyResultsRoot);
        var auto = rootDet is { Found: true } && rootDet.Source != AutoDetect.SrcConfig;
        var statusText = s.Status switch
        {
            "running" => s.HistoricalScanComplete ? "采集中" : "扫描历史",
            "error" => "目录未找到",
            _ => "空闲",
        };
        var fails = s.Alerts.Take(8).ToList();
        var data = new RailData
        {
            Station = string.IsNullOrEmpty(s.StationId) ? "未识别机台" : s.StationId,
            StatusText = statusText,
            StatusColor = s.Status == "running" ? (s.HistoricalScanComplete ? Theme.Success : Theme.Warning) : s.Status == "error" ? Theme.Danger : Theme.Warning,
            Total = s.TodayProductCount, Pass = s.TodayPass, Fail = s.TodayFail, Interrupted = s.TodayInterrupted,
            Yield = s.TodayYield,
            YesterdayPass = s.YesterdayPass, YesterdayFail = s.YesterdayFail,
            LastHourYield = RailData.LastHour(s.Hourly, DateTime.Now.Hour),
            DevicesOnline = coms.Count(d => d.Online), DevicesTotal = coms.Count,
            IniFound = ini?.Found ?? true,
            FirstOfflineText = firstOff == null ? "" : $"{firstOff.Name} · {firstOff.Port}　{DeviceUptime.DescribeOffline(firstOff, DateTime.Now)}",
            PendingTodo = _pendingTodo,
            TaktAvg = s.TodayTaktAvg,
            LatestFails = fails,
            VerdictChips = BuildVerdictChips(fails),
            FootRoot = "结果目录 " + (rootNow.Length > 0 ? rootNow + (auto ? "（自动识别）" : "") : "未找到"),
            FootDb = "库 " + Path.Combine("data", Path.GetFileName(_engine.Db.DbPath)),
            FootVersion = "v" + AppVersion,
        };
        _rail.SetData(data);
    }

    // ── v3.65.0 状态栏判定签：缓存按 record_id 存判定行，id 集变化或超过 60 秒后台重取 ──
    private Dictionary<long, List<Database.VerdictRow>> _verdictCache = new();
    private string _verdictIds = "";
    private volatile bool _verdictBusy;
    private DateTime _verdictAt = DateTime.MinValue;

    /// <summary>给最新 FAIL 列表逐条算两字签：先按行失败原因首项匹配，匹配不上退到全记录汇总。
    /// 组级判定与 FAIL 页同一份 Summarize；不确定的不出签（噪音）。</summary>
    private Dictionary<long, (string Text, Judgment.VerdictView.VerdictTone Tone)> BuildVerdictChips(List<LiveFailAlert> fails)
    {
        var idsKey = string.Join(",", fails.Select(f => f.Id).OrderBy(x => x));
        bool stale = (DateTime.Now - _verdictAt).TotalSeconds > 60;
        if (fails.Count > 0 && (idsKey != _verdictIds || stale)) RefreshVerdictCache(fails, idsKey);
        var chips = new Dictionary<long, (string, Judgment.VerdictView.VerdictTone)>();
        foreach (var f in fails)
        {
            if (!_verdictCache.TryGetValue(f.Id, out var rows) || rows.Count == 0) continue;
            var first = StatusRail.ShortName(f.FailReason);
            var mine = rows.Where(r => r.TestName.Equals(first, StringComparison.OrdinalIgnoreCase)).ToList();
            var gv = Judgment.VerdictView.Summarize(mine.Count > 0 ? mine : rows);
            if (gv.Total == 0 || gv.Kind == Judgment.VerdictKind.Uncertain) continue;
            chips[f.Id] = (Judgment.VerdictView.Chip(gv.Kind) + (gv.Awaiting ? "…" : ""),
                Judgment.VerdictView.ToneOf(gv.Kind, gv.Confidence));
        }
        return chips;
    }

    private void RefreshVerdictCache(List<LiveFailAlert> fails, string idsKey)
    {
        if (_verdictBusy || _engine?.Db == null) return;
        _verdictBusy = true;
        _verdictIds = idsKey;
        _verdictAt = DateTime.Now;
        var db = _engine.Db;
        var ids = fails.Select(f => f.Id).ToList();
        Task.Run(() =>
        {
            Dictionary<long, List<Database.VerdictRow>>? fresh = null;
            try { fresh = db.ListVerdictsForRecords(ids); }
            catch (Exception ex) { Logger.Warning($"[状态栏] 判定加载失败（界面照显）: {ex.Message}"); }
            UiAsync.Post(this, () =>
            {
                _verdictBusy = false;
                if (fresh != null) _verdictCache = fresh; // 整体换引用，读侧无锁
            });
        });
    }

    /// <summary>「实时」页：小时图 + 问题卡。</summary>
    private void UpdateLive()
    {
        try
        {
            var s = AppState.Snapshot();
            _livePage.Chart.SetData(s.Hourly);
            var ini = _lastIni;
            var now = DateTime.Now;
            var inputs = new IssueInputs
            {
                Status = s.Status,
                ResultsRootEvidence = AutoDetect.Get(AutoDetect.KeyResultsRoot)?.Evidence ?? "",
                IniFound = ini?.Found ?? true,
                IniError = ini?.Error ?? "",
                OfflineDevices = (ini?.Devices ?? new List<DeviceInfo>())
                    .Where(d => d.Type == "com" && !d.Online)
                    .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(d => (d, DeviceUptime.DescribeOffline(d, now))).ToList(),
                TopFails = s.TopFails,
                MonthCounts = _monthCounts,
                PendingTodo = _pendingTodo,
                TopTodoTitle = _topTodoTitle,
                TopTodoCount = _topTodoCount,
                BaselineAlerts = _baselineLines,
                TodayTotal = s.TodayProductCount,
                TodayYield = s.TodayYield,
            };
            _livePage.SetIssues(IssueBuilder.Build(inputs));
        }
        catch (Exception ex) { Logger.Warning($"实时页更新失败: {ex.Message}"); }
    }

    private volatile bool _deviceOnlineBusy = false;

    private void RefreshDeviceOnline()
    {
        // D1：FctIni.Snapshot 内含注册表+串口枚举，FCT.ini 缺失时每 15s 走 LocateIni——
        // 必须后台线程 + UiAsync.Post 回填，不能在 1s Tick 的 UI 线程跑。
        if (_deviceOnlineBusy) return;
        _deviceOnlineBusy = true;
        var cfgPath = _cfg.FctIniPath;
        Task.Run(() =>
        {
            FctIniData? data = null;
            try { data = FctIni.Snapshot(cfgPath); }
            catch (Exception ex) { Logger.Warning($"[总览] 设备在线刷新失败: {ex.Message}"); }
            if (data != null) DeviceUptime.Observe(data.Devices, DateTime.Now);
            UiAsync.Post(this, () =>
            {
                _deviceOnlineBusy = false;
                if (data == null || IsDisposed) return;
                _lastIni = data;
                UpdateRail();
            });
        });
    }

    private volatile bool _dashUpdating = false;
    private long _lastDashRun = long.MinValue; // v3.36.0 性能：基线查询 5s 节流

    private void MaybeRefreshLearnStrip()
    {
        if (!_cfg.LearnBaselineEnabled || _engine?.Db == null) return;
        if (_dashUpdating) return;
        if (Environment.TickCount64 - _lastDashRun < 5000) return;
        _dashUpdating = true;
        _lastDashRun = Environment.TickCount64;
        var db = _engine.Db;
        Task.Run(() =>
        {
            var learnLines = new List<string>();
            try
            {
                var bs = LearningEngine.GetBaselineState(db);
                if (bs?.Alerts != null)
                    foreach (var a in bs.Alerts.Take(2))
                        learnLines.Add(a.Message);
            }
            catch (Exception ex) { Logger.Warning($"[实时] 基线预警查询失败: {ex.Message}"); }
            UiAsync.Post(this, () => { _baselineLines = learnLines; _dashUpdating = false; });
        });
    }

    private volatile bool _todoBadgeBusy;

    private void UpdateTodoBadgeAsync()
    {
        if (_todoBadgeBusy || _engine?.Db == null) return;
        _todoBadgeBusy = true;
        var db = _engine.Db;
        Task.Run(() =>
        {
            try
            {
                int pending = db.CountPendingTodos();
                var top = db.ListTodoView(null, null, 1).FirstOrDefault();
                // 审计：早退必须先复位 _todoBadgeBusy——构造函数里的首次 Tick 在句柄创建前执行，
                // 原来直接 return 会让标志永久为 true，之后每 10 秒的调用都在入口被拦掉。
                if (!IsHandleCreated || IsDisposed) { _todoBadgeBusy = false; return; }
                BeginInvoke(() =>
                {
                    try
                    {
                        _pendingTodo = pending;
                        _topTodoTitle = top?.Title ?? "";
                        _topTodoCount = top?.SortCount ?? 0;
                        _nav.SetBadge(TodoPageIndex, _pendingTodo);
                        UpdateRail();
                    }
                    catch (Exception ex) { Logger.Warning($"待办角标 UI 更新失败: {ex.Message}"); }
                    finally { _todoBadgeBusy = false; }
                });
            }
            catch (Exception ex)
            {
                Logger.Warning($"待办角标刷新失败: {ex.Message}");
                _todoBadgeBusy = false;
            }
        });
    }

    private int _lastFailSeen = -1;
    private DateTime _lastMaintAutoRefresh = DateTime.MinValue;

    private void AutoRefreshMaintenance()
    {
        var fail = AppState.Snapshot().Fail;
        if (_lastFailSeen < 0) { _lastFailSeen = fail; return; }
        var stale = (DateTime.Now - _lastMaintAutoRefresh).TotalSeconds > 15;
        if (fail == _lastFailSeen && !stale) return;
        var changed = fail != _lastFailSeen;
        _lastFailSeen = fail;
        if ((DateTime.Now - _lastMaintAutoRefresh).TotalSeconds < 3) return;
        _lastMaintAutoRefresh = DateTime.Now;
        try
        {
            if (_page == TodoPageIndex) _maintPage.Refresh2();
            if (_page == FailPageIndex && changed) _failPage.Refresh2();
        }
        catch (Exception ex) { Logger.Warning($"待办 / FAIL 页自动刷新失败: {ex.Message}"); }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        BeginInvoke(() =>
        {
            try
            {
                if (_cfg.AutoUpdate) AutoUpdateCheck();
                else UpdatePromptForm.ShowIfAvailable(_engine.Db);
            }
            catch (Exception ex)
            {
                Logger.Warning($"[更新器] 检测提示失败: {ex.Message}");
            }
            if (_cfg.AutoUpdate)
            {
                _autoUpdateTimer = new System.Windows.Forms.Timer { Interval = 5 * 60 * 1000 };
                _autoUpdateTimer.Tick += (_, _) => { try { AutoUpdateCheck(); } catch (Exception ex) { Logger.Warning($"[更新器] 周期检测失败: {ex.Message}"); } };
                _autoUpdateTimer.Start();
            }
        });
    }

    private void AutoUpdateCheck()
    {
        // 审计 D3：扫描/解压/整目录复制曾在 UI 线程同步执行——data 大时窗口白屏无响应。全部移入后台线程，
        // UI 线程只做 BeginInvoke 收尾（通知/重启计时器）。
        // v3.64.0 并发闸门：UNC 不可达时扫描可能卡数秒，一轮没跑完下一轮不开，防线程池叠加。
        if (!UpdateChecker.TryBeginScan()) return;
        var db = _engine.Db;
        Task.Run(() =>
        {
            try
            {
                AutoUpdateCheckWorker(db);
            }
            finally { UpdateChecker.EndScan(); }
        });
    }

    private void AutoUpdateCheckWorker(Database db)
    {
        {
            UpdateInfo? info = null;
            try { info = UpdateChecker.Scan(db: db); }
            catch (Exception ex) { Logger.Warning($"[更新器] 扫描失败: {ex.Message}"); return; }
            if (info == null) return;
            Logger.Info($"[更新器] 无感热升级：发现新包 v{info.Version}（{Path.GetFileName(info.ZipPath)}），自动暂存中…");
            try { UpdateChecker.StageUpdate(info, db); }
            catch (Exception ex)
            {
                Logger.Warning($"[更新器] 暂存失败: {ex.Message}");
                return;
            }
            // 审计 C4：由旧进程在退出前自行换装（被本进程加载锁定的文件先改名 *.old 让位再覆盖）。
            bool committed;
            try { committed = UpdateChecker.TryCommitPending(db); }
            catch (Exception ex) { Logger.Warning($"[更新器] 提交异常: {ex.Message}"); committed = false; }
            var ver = info.Version; // 闭包内可空收窄丢失——提前取值
            UiAsync.Post(this, () =>
            {
                if (!committed)
                {
                    DesktopNotifier.NotifyRaw($"v{ver} 已暂存但安装未完成（详见日志），5 分钟后自动重试。");
                    return; // pending 保留、未标记 prompted → 下一轮检测自动重试
                }
                UpdateChecker.MarkPrompted(ver, db); // 提交成功后才标记，杜绝版本被永久静默
                DesktopNotifier.NotifyRaw($"新版本 v{ver} 已安装，Argus 将在几秒后自动重启。");
                UpdateChecker.ScheduleRestart(delaySeconds: 3);
                var t = new System.Windows.Forms.Timer { Interval = 1500 };
                t.Tick += (_, _) => { t.Stop(); t.Dispose(); RequestExit(); };
                t.Start();
            });
        }
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_DEVICECHANGE = 0x0219;
        if (m.Msg == WM_DEVICECHANGE)
        {
            _devicePage?.NotifyHardwareChange();
            if (IsHandleCreated && !IsDisposed) BeginInvoke(RefreshDeviceOnline);
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_forceExit && e.CloseReason == CloseReason.UserClosing && DesktopNotifier.TrayReady)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        DesktopNotifier.Shutdown();
        base.OnFormClosing(e);
    }
}
