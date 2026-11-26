namespace FctAggregator;

/// <summary>Argus.exe judge [--limit N] [--only-unjudged] [--dry-run]
/// 判责回填：补判从未判过的 FAIL 记录，重判 judge_version 落后的旧判定。
/// 手工运维工具——judge_enabled 关闭也照跑（它是自动入队开关，不是判定能力开关）。
/// </summary>
public static class JudgeCli
{
    public static int Run(string[] args, string? dbPathOverride = null)
    {
        var cfg = AppConfig.Instance;
        try { Logger.SetLevel(cfg.LogLevel); } catch { }

        int limit = 5000;
        bool onlyUnjudged = false, dryRun = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--limit", StringComparison.OrdinalIgnoreCase) &&
                i + 1 < args.Length && int.TryParse(args[i + 1], out var n) && n >= 1)
                limit = Math.Min(n, 200000);
            else if (args[i].Equals("--only-unjudged", StringComparison.OrdinalIgnoreCase)) onlyUnjudged = true;
            else if (args[i].Equals("--dry-run", StringComparison.OrdinalIgnoreCase)) dryRun = true;
        }

        var sid = "";
        try { sid = AutoDetect.ResolveStationFor(cfg).Value; } catch { }
        var dbFile = dbPathOverride ?? AutoDetect.DbFileFor(Path.Combine(AppConfig.BaseDir, "data"), sid);
        if (!File.Exists(dbFile))
        {
            Console.WriteLine($"本机库不存在: {dbFile}");
            return 1;
        }

        if (!cfg.JudgeEnabled)
            Console.WriteLine("注意: judge_enabled=false——自动入队已关，手工回填仍然执行。");
        if (dryRun)
            Console.WriteLine("演练模式：只统计候选，不判定不写库。");

        var db = new Database(dbFile);
        var unjudged = db.ListUnjudgedFailRecordIds(limit);
        var stale = onlyUnjudged
            ? new List<long>()
            : db.ListStaleVerdictRecordIds(Judgment.VerdictRules.JudgeVersion, limit)
                .Where(id => !unjudged.Contains(id)).ToList();

        Console.WriteLine($"回填目标: {dbFile}");
        Console.WriteLine($"候选: 未判 {unjudged.Count} 条，规则版本落后 {stale.Count} 条（judge_version={Judgment.VerdictRules.JudgeVersion}）");
        if (dryRun) return 0;

        int records = 0, items = 0, failed = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var rid in unjudged.Concat(stale))
        {
            try
            {
                items += Judgment.JudgePipeline.JudgeRecord(db, cfg, rid);
                records++;
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"record#{rid} 判定失败: {ex.Message}");
            }
            if (records % 200 == 0 && records > 0)
                Console.WriteLine($"进度 {records}/{unjudged.Count + stale.Count}……");
        }
        sw.Stop();
        Console.WriteLine($"回填完成: 记录 {records} 条 / 判定项 {items} 条 / 失败 {failed} 条，耗时 {sw.Elapsed.TotalSeconds:F1}s");
        return failed > 0 && records == 0 ? 2 : 0;
    }
}
