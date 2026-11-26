using System.Collections.Concurrent;

namespace FctAggregator.Judgment;

/// <summary>
/// 判责编排器（v3.63.0 判责内核）：后台队列消化，采集主链零阻塞。
/// 两个入口：判新记录（Enqueue）、同 SN 复判（EnqueueRetest——新记录入库后带着旧未决项重判）。
/// 所有 SQL 都发生在 worker 线程；JudgeRecord 静态方法本身不碰队列，供 CLI 回填与自测直调。
/// </summary>
public sealed class JudgePipeline : IDisposable
{
    private readonly Database _db;
    private readonly AppConfig _cfg;
    private readonly BlockingCollection<(long RecordId, bool IsRejudge)> _queue = new();
    private readonly Thread _worker;
    private volatile bool _stopping;
    private int _enqueued;

    public JudgePipeline(Database db, AppConfig cfg)
    {
        _db = db;
        _cfg = cfg;
        _worker = new Thread(WorkLoop) { IsBackground = true, Name = "JudgePipeline" };
        _worker.Start();
    }

    /// <summary>队列深度（诊断展示用）。</summary>
    public int PendingCount => _queue.Count;
    public int TotalEnqueued => _enqueued;

    /// <summary>新入库记录入队判责。FAIL 才入；judge_enabled 关了直接忽略。</summary>
    public void Enqueue(long recordId)
    {
        if (!_cfg.JudgeEnabled || _stopping) return;
        if (recordId <= 0) return;
        try
        {
            if (_queue.TryAdd((recordId, false), millisecondsTimeout: 50))
                Interlocked.Increment(ref _enqueued);
        }
        catch (InvalidOperationException) { } // 队列已 CompleteAdding（关停中）——丢一条不致命，启动回填（EnqueueBackfill）会补
    }

    /// <summary>启动回填：补判从未判过的 FAIL + 重判规则版本落后的旧判定。
    /// 启动扫描完成后调用一次（与 SN 补账同节奏——避开扫描批写的锁竞争）。
    /// 它补三类洞：关停窗口漏入队的、judge_enabled 关掉期间入库的、判责内核升级前的存量。</summary>
    public void EnqueueBackfill()
    {
        if (!_cfg.JudgeEnabled || _stopping) return;
        try
        {
            int n = 0;
            var ids = _db.ListUnjudgedFailRecordIds();
            ids.AddRange(_db.ListStaleVerdictRecordIds(VerdictRules.JudgeVersion));
            foreach (var rid in ids.Distinct())
            {
                if (_stopping) break;
                if (_queue.TryAdd((rid, false), millisecondsTimeout: 50))
                {
                    Interlocked.Increment(ref _enqueued);
                    n++;
                }
            }
            if (n > 0) Logger.Info($"[判责] 启动回填入队 {n} 条记录");
        }
        catch (InvalidOperationException) { }
        catch (Exception ex) { Logger.Warning($"[判责] 启动回填失败（judge 命令可手工补）: {ex.Message}"); }
    }

    /// <summary>同 SN 复判入队：新记录入库后，该 SN 的未决 FAIL 记录重判（E1/P1 翻转的载体）。</summary>
    public void EnqueueRetest(string? sn)
    {
        if (!_cfg.JudgeEnabled || _stopping) return;
        sn = (sn ?? "").Trim();
        if (sn.Length == 0) return;
        try
        {
            foreach (var rid in _db.ListOpenVerdictRecordIds(sn))
                if (_queue.TryAdd((rid, true), millisecondsTimeout: 50))
                    Interlocked.Increment(ref _enqueued);
        }
        catch (InvalidOperationException) { }
        catch (Exception ex) { Logger.Warning($"[判责] 复判入队失败: {ex.Message}"); }
    }

    private void WorkLoop()
    {
        foreach (var job in _queue.GetConsumingEnumerable())
        {
            if (_stopping) break;
            try
            {
                int n = JudgeRecord(_db, _cfg, job.RecordId);
                if (n > 0 && job.IsRejudge)
                    Logger.Info($"[判责] 复判 record#{job.RecordId}，{n} 项");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[判责] record#{job.RecordId} 判定失败（启动回填会补判）: {ex.Message}");
            }
        }
    }

    /// <summary>判一条记录的全部失败项并落库。返回判定条数。静态——worker、CLI、自测共用同一条路径。
    /// 判完同 SN 有更新时不递归触发复判（调用方责任——Engine 在 ingest 处统一 EnqueueRetest）。</summary>
    public static int JudgeRecord(Database db, AppConfig cfg, long recordId)
    {
        var info = db.GetJudgeRecordInfo(recordId);
        if (info == null) return 0;
        if (!info.Result.Equals("FAIL", StringComparison.OrdinalIgnoreCase)) return 0;

        var items = db.ListFailItemsForJudging(recordId);
        // 无明细的老记录退回 fail_reason 伪项（值/限值缺失——E2/E3/P2/P3/E5 自然不投票，链类证据仍然有效）
        if (items.Count == 0 && !string.IsNullOrWhiteSpace(info.FailReason))
            items.Add((info.FailReason, null, "", null, null, "", ""));

        if (items.Count == 0) return 0;

        var weights = VerdictRules.ResolveWeights(cfg.JudgeWeights);
        var judgedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var ord = (info.BatchTimestamp.Length > 0 ? info.BatchTimestamp : info.TestDate).Replace('T', ' ').Trim();

        // 同 SN 复测链（一次查询，全部失败项共用）
        var runs = db.ListUnitRuns(info.Sn);
        var afterRuns = BuildRunsAfter(runs, info.XmlPath);
        int beforeCount = CountRunsBefore(runs, info.XmlPath);

        bool abort = IsAbortClass(info.FailReason, info.Result);
        int judged = 0;

        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.TestName)) continue;
            var input = new EvidenceCollect.Input
            {
                Item = new EvidenceCollect.ItemInput
                {
                    TestName = item.TestName,
                    Value = item.Value,
                    ValueText = item.ValueText,
                    LoLim = item.Lo,
                    HiLim = item.Hi,
                    Unit = item.Unit,
                },
                Sn = info.Sn,
                Model = info.Model,
                FixtureId = info.FixtureId,
                RunsAfter = afterRuns,
                RunsBeforeCount = beforeCount,
                IsAbortClass = abort,
            };

            // 各证据喂数（缺数据的查询结果保持默认——发射器不投票）
            try
            {
                if (!string.IsNullOrWhiteSpace(info.Sn) && item.Value != null)
                {
                    var later = db.FindLaterItemValue(info.Sn, item.TestName, ord);
                    if (later != null)
                        input.LaterValue = new EvidenceCollect.LaterItemValue(later.Value.Value, later.Value.OutOfLimits, later.Value.Ts);
                    var prior = db.FindPriorItem(info.Sn, item.TestName, info.XmlPath, ord);
                    input.PriorValue = prior?.Value;
                }
            }
            catch { }
            try { input.BatchWindowBoards = db.CountItemFailsInWindow(item.TestName, ord, 5); }
            catch { }
            try
            {
                var (same, total) = db.FixtureFailProfile(info.FixtureId, item.TestName, recordId);
                input.FixtureSameItemFails = same;
                input.FixtureTotalFails = total;
            }
            catch { }
            try
            {
                var nm = db.GetNormalModel(NormalModelStore.SourceMeasurement, info.Model, item.TestName);
                if (nm != null)
                {
                    input.ModelP01 = nm.P01;
                    input.ModelP99 = nm.P99;
                    input.ModelN = nm.N;
                    input.ModelStatus = nm.Status;
                }
            }
            catch { }

            var chain = EvidenceCollect.EmitChain(input);
            var evidence = CollectAll(input, chain.Evidence);
            evidence = VerdictRules.Reweight(evidence, weights);
            var verdict = VerdictRules.Synthesize(evidence, chain.AwaitingRetest);

            db.UpsertVerdict(recordId, item.TestName, verdict, VerdictRules.JudgeVersion, judgedAt);
            judged++;
        }
        return judged;
    }

    /// <summary>收集一条失败项的全部证据（纯编排，无 SQL——供自测直接喂 Input 断言全链）。
    /// chainEvidence 由调用方先算（需要它的 awaiting 标志），这里只并入，不重复发射。
    /// 交互规则：E1（复测 PASS）证实本次测量不可信时，剔除测量值产品证据（P2 出限幅度、P4 首测即挂）——
    /// 一张坏表读不出产品的好坏，幅度类证据只测得出限多少，测不出是谁的错。缺这条规则，
    /// 大偏差的治具误测会永远停在「不确定」（E1 5.0 对 P2+P4 3.5 不过门槛），误判识别在主场景失声。</summary>
    public static List<Evidence> CollectAll(EvidenceCollect.Input input, IEnumerable<Evidence>? chainEvidence = null)
    {
        var list = new List<Evidence>();
        void Add(Evidence? e) { if (e != null) list.Add(e); }

        Add(EvidenceCollect.EmitAbort(input));
        if (chainEvidence != null) list.AddRange(chainEvidence);
        else foreach (var e in EvidenceCollect.EmitChain(input).Evidence) list.Add(e);
        Add(EvidenceCollect.EmitTrend(input));
        Add(EvidenceCollect.EmitMagnitude(input));
        Add(EvidenceCollect.EmitFirstRun(input));
        Add(EvidenceCollect.EmitBatchWindow(input));
        Add(EvidenceCollect.EmitInDistribution(input));
        Add(EvidenceCollect.EmitFixtureProfile(input));

        if (list.Any(e => e.Code == "E1"))
            list.RemoveAll(e => e.Code is "P2" or "P4");
        return list;
    }

    /// <summary>中止类判定：fail_reason 或面板状态含 UUT Status Err（与 v3.24.3 口径同源）。纯函数。</summary>
    public static bool IsAbortClass(string? failReason, string result)
    {
        var fr = failReason ?? "";
        if (fr.IndexOf("UUT Status Err", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (fr.IndexOf("UUT_STATUS_ERR", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    private static List<EvidenceCollect.LaterRun>? BuildRunsAfter(IReadOnlyList<UnitRun> runs, string currentXmlPath)
    {
        if (runs.Count == 0) return null;
        var place = UnitRetest.Locate(runs, currentXmlPath);
        if (!place.Found) return null;
        var at = -1;
        for (int i = 0; i < runs.Count; i++)
            if (string.Equals(runs[i].XmlPath, currentXmlPath, StringComparison.OrdinalIgnoreCase)) { at = i; break; }
        if (at < 0) return null;
        var list = new List<EvidenceCollect.LaterRun>();
        for (int i = at + 1; i < runs.Count; i++)
            list.Add(new EvidenceCollect.LaterRun(runs[i].Result ?? "", runs[i].FailReason ?? "", runs[i].Timestamp ?? ""));
        return list;
    }

    private static int CountRunsBefore(IReadOnlyList<UnitRun> runs, string currentXmlPath)
    {
        if (runs.Count == 0) return -1;
        for (int i = 0; i < runs.Count; i++)
            if (string.Equals(runs[i].XmlPath, currentXmlPath, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>关停：排空或超时后退出 worker。程序退出路径调用。</summary>
    public void Dispose()
    {
        _stopping = true;
        try { _queue.CompleteAdding(); } catch { }
        try
        {
            if (!_worker.Join(3000)) { /* 后台线程，进程退出时随它去 */ }
        }
        catch { }
        try { _queue.Dispose(); } catch { }
    }
}
