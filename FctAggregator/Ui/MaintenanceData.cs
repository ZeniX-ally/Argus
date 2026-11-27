using System.Drawing.Drawing2D;

namespace FctAggregator;

/// <summary>看板 / 收件箱共用的数据快照（v3.60.0 起由 MaintenanceBoard 抽出的活资产，v3.66.1 随死代码清理独立成文件）。</summary>
public sealed class BoardSnapshot
{
    public List<TodoItem> Todos = new();
    public Dictionary<string, int> Counts = new();
    public Dictionary<string, List<MaintenanceRecord>> Columns = new();
    /// <summary>D5：待办查询失败标记——为 true 时待办列显示「加载失败」而非误导性的空列表。</summary>
    public bool TodoLoadFailed;
}

public static class MaintenanceData
{
    public const int PerColumnLimit = 120;

    /// <summary>
    /// 看板 / 收件箱共用的数据加载（v3.60.0 抽成静态，待办收件箱直接复用）。from/to 为 null = 默认区间（不限，按 todo_scan_days 登记）。
    /// </summary>
    public static BoardSnapshot LoadSnapshotFor(Engine engine, DateTime? from, DateTime? to)
    {
        var snap = new BoardSnapshot();
        // D5：待办加载失败时不能再静默返回空列表——空待办列会被现场误读成「没有待办」。
        // 失败标记随快照传到列头，画成可见的「加载失败」。
        try { snap.Todos = LoadTodosFor(engine, from, to); }
        catch (Exception ex)
        {
            Logger.Error($"[待办] 待办列表加载失败(标记为加载失败，不再显示为空): {ex}");
            snap.Todos = new List<TodoItem>();
            snap.TodoLoadFailed = true;
        }
        var counts = engine.Db.CountMaintenanceByStatus();
        foreach (var kv in counts)
        {
            var key = MaintenanceMeta.Normalize(kv.Key);
            snap.Counts[key] = snap.Counts.GetValueOrDefault(key) + kv.Value;
        }
        foreach (var def in MaintenanceMeta.Statuses)
        {
            var rows = engine.Db.ListMaintenance(def.Key, PerColumnLimit);
            if (def.Key == MaintenanceMeta.DoneStatus)
            {
                var legacy = engine.Db.ListMaintenance(MaintenanceMeta.LegacyClosed, PerColumnLimit);
                if (legacy.Count > 0)
                    rows = rows.Concat(legacy)
                               .OrderByDescending(m => string.IsNullOrEmpty(m.UpdatedAt) ? m.CreatedAt : m.UpdatedAt)
                               .Take(PerColumnLimit).ToList();
            }
            snap.Columns[def.Key] = rows;
        }
        return snap;
    }

    private static List<TodoItem> LoadTodosFor(Engine engine, DateTime? from, DateTime? to)
    {
        // D5：不再吞异常返空——空列表会被误读为「没有待办」；抛给 LoadSnapshot 标记「加载失败」
        engine.Db.SyncTodoItems(AppConfig.Instance.TodoScanDays, AppConfig.Instance.TodoAutoCloseQuietDays);
        var list = engine.Db.ListTodoView(from, to);
        try
        {
            var (monthFrom, monthTo) = RepeatFailMonth.Range(DateTime.Today);
            RepeatFailMonth.Apply(list, engine.Db.CountFailDetailsByName(monthFrom, monthTo));
        }
        catch (Exception ex) { Logger.Warning($"[待办] 本月失败次数标注失败: {ex.Message}"); }
        // v3.66.0 判定方向票：按近 90 天的 fail_verdicts × 全部 variants 汇总，喂给卡片方向签。
        // 查失败只丢签不丢卡——待办看板本体永远照显。
        try
        {
            var since = DateTime.Today.AddDays(-89).ToString("yyyy-MM-dd") + " 00:00:00";
            var names = list.SelectMany(t => t.Variants).Concat(list.Select(t => t.Title));
            var counts = engine.Db.VerdictSummaryByTestName(names, since);
            foreach (var t in list)
            {
                // 去重：title 常与某个 variant 同名（仅大小写/空格差异），不去重会把同一批票记两遍
                var keys = new HashSet<string>(t.Variants, StringComparer.OrdinalIgnoreCase) { t.Title };
                foreach (var v in keys)
                {
                    if (!counts.TryGetValue(v, out var c)) continue;
                    t.VerdictMachine += c.Machine;
                    t.VerdictProduct += c.Product;
                    t.VerdictAborted += c.Aborted;
                    t.VerdictUncertain += c.Uncertain;
                }
            }
        }
        catch (Exception ex) { Logger.Warning($"[待办] 判定方向票加载失败（看板照显）: {ex.Message}"); }
        return list.Count > PerColumnLimit ? list.Take(PerColumnLimit).ToList() : list;
    }
}

internal static class MaintenanceDraw
{
    internal static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        int d = radius * 2;
        if (d <= 0 || r.Width <= d || r.Height <= d) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
