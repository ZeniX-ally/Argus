namespace FctAggregator.Judgment;

/// <summary>
/// 证据收集器群（v3.63.0 判责内核）。每个发射器是纯函数：输入由 JudgePipeline 一次性取好喂进来，
/// 缺数据一律不投票（返回空）——「没有证据 = 不确定」是误判识别可信度的根基。
/// 证据说明文字就是给工程师看的原文，必须能独立读懂（带时间/数值/比较对象）。
/// </summary>
public static class EvidenceCollect
{
    // ---------- 输入结构（pipeline 取数后的供给面） ----------

    /// <summary>被判定的那一行失败明细。</summary>
    public sealed class ItemInput
    {
        public string TestName = "";
        public double? Value;
        public string ValueText = "";
        public double? LoLim;
        public double? HiLim;
        public string Unit = "";
    }

    /// <summary>一条后续复测（时间序在被判记录之后）。result 为 PASS/FAIL/...；failReason 仅 FAIL 时有值。</summary>
    public sealed record LaterRun(string Result, string FailReason, string Timestamp);

    /// <summary>该项在后续记录里的最近一次取值（PASS 的测量值与 FAIL 的失败值都算）。</summary>
    public sealed record LaterItemValue(double? Value, bool OutOfLimits, string Timestamp);

    /// <summary>发射器公共输入。</summary>
    public sealed class Input
    {
        public ItemInput Item = new();
        public string Sn = "";
        public string Model = "";
        public string FixtureId = "";

        /// <summary>同 SN 全部历史（含被判条）时间升序；无 SN 或查不到时为 null——E1/P1/P4 不投票。</summary>
        public IReadOnlyList<LaterRun>? RunsAfter;
        /// <summary>同 SN 在被判条之前的总测试次数（0 = 首测）。未知为 -1。</summary>
        public int RunsBeforeCount = -1;
        /// <summary>该项最近一次后续取值；无后续记录为 null——E2/P3 不投票。</summary>
        public LaterItemValue? LaterValue;
        /// <summary>该项在被判条之前的最近一次取值（跨次趋势）；无为 null。</summary>
        public double? PriorValue;

        /// <summary>同测项在被判时刻前后 ±5 分钟窗口内 FAIL 的板数（含本板）。</summary>
        public int BatchWindowBoards;
        /// <summary>本机台上同 fixture 该项的 FAIL 次数（不含本板）；fixture 缺失为 -1。</summary>
        public int FixtureSameItemFails = -1;
        /// <summary>本机台上同 fixture 的总 FAIL 项数（不含本板）；配合上一项看「是不是就这一项挂」。fixture 缺失为 -1。</summary>
        public int FixtureTotalFails = -1;

        /// <summary>该项 PASS 学习分布（normal_models）；未学成/无模型为 null——E5 不投票。</summary>
        public double? ModelP01;
        public double? ModelP99;
        public long ModelN;
        public string ModelStatus = "";

        /// <summary>UUT Status Err / 中止类命中。</summary>
        public bool IsAbortClass;
    }

    // ---------- 限值几何（E2/E3/P2/P3 共用） ----------

    /// <summary>是否出限（含边界外；NaN/缺值按不出限）。</summary>
    public static bool IsOut(double? value, double? lo, double? hi)
    {
        if (value == null || double.IsNaN(value.Value)) return false;
        if (lo != null && value.Value < lo.Value) return true;
        if (hi != null && value.Value > hi.Value) return true;
        return false;
    }

    /// <summary>噪声带宽度：双限取量程的 1%；单限取限值量级 1%；量级为 0 时退回 1e-6。
    /// 限值全缺返回 null——E3/P2 不投票。纯函数。</summary>
    public static double? NoiseBand(double? lo, double? hi, double? value)
    {
        double scale;
        if (lo != null && hi != null && hi.Value > lo.Value) scale = hi.Value - lo.Value;
        else
        {
            var anchor = hi ?? lo ?? value;
            if (anchor == null) return null;
            scale = Math.Abs(anchor.Value);
        }
        if (scale <= 0) scale = 1e-3;
        return Math.Max(scale * 0.01, 1e-6);
    }

    /// <summary>出限距离 / 噪声带 的比值；不出限或无法计算返回 null。</summary>
    public static double? DeviationRatio(double? value, double? lo, double? hi)
    {
        if (value == null || !IsOut(value, lo, hi)) return null;
        var band = NoiseBand(lo, hi, value);
        if (band == null || band <= 0) return null;
        double dist = 0;
        if (lo != null && value.Value < lo.Value) dist = lo.Value - value.Value;
        if (hi != null && value.Value > hi.Value) dist = Math.Max(dist, value.Value - hi.Value);
        return dist / band.Value;
    }

    private static string FmtNum(double? v) => v == null ? "?" : v.Value.ToString("0.###");

    private static string FmtClock(string ts)
        => ts.Length >= 16 ? ts.Substring(11, 5) : ts;

    // ---------- E7 中止短路 ----------

    /// <summary>E7：UUT Status Err / 中止类记录直接短路出判，不参与计分。</summary>
    public static Evidence? EmitAbort(Input input)
        => input.IsAbortClass
            ? Evidence.Machine("E7", 0, "UUT 中止类记录，不计入判责") // Direction 无意义——合成器短路，权重恒 0
            : null;

    // ---------- E1 / P1 复测链 ----------

    public sealed record ChainResult(List<Evidence> Evidence, bool AwaitingRetest);

    /// <summary>E1/P1：同 SN 复测链。
    /// 后续有 PASS → E1 强机台（误测的最高金标准：同一块板后来过了）。
    /// 后续 FAIL 且 fail_reason 提到同一项 → P1 强产品（同一处连挂两次更像真不良）。
    /// 尚未有后续 → 等待复测（开放证据，驱动复判）。</summary>
    public static ChainResult EmitChain(Input input)
    {
        var list = new List<Evidence>();
        if (input.RunsAfter == null || string.IsNullOrWhiteSpace(input.Sn))
            return new ChainResult(list, false);

        bool laterPass = false;
        string passTs = "";
        bool laterFailSameItem = false;
        string failTs = "";
        foreach (var run in input.RunsAfter)
        {
            if (run.Result.Equals("PASS", StringComparison.OrdinalIgnoreCase) && !laterPass)
            {
                laterPass = true;
                passTs = run.Timestamp;
            }
            if (run.Result.Equals("FAIL", StringComparison.OrdinalIgnoreCase)
                && !laterFailSameItem
                && !string.IsNullOrWhiteSpace(run.FailReason)
                && run.FailReason.Contains(input.Item.TestName, StringComparison.OrdinalIgnoreCase))
            {
                laterFailSameItem = true;
                failTs = run.Timestamp;
            }
        }

        bool awaiting = input.RunsAfter.Count == 0;
        if (laterPass)
        {
            list.Add(Evidence.Machine("E1", 5.0,
                $"该板 {FmtClock(passTs)} 复测 PASS——同一块板后来过了，本次更像误测"));
            awaiting = false;
        }
        else if (laterFailSameItem)
        {
            list.Add(Evidence.Product("P1", 4.0,
                $"该板 {FmtClock(failTs)} 复测仍 FAIL 同一项——连挂两次更像真实不良"));
            awaiting = false;
        }
        return new ChainResult(list, awaiting);
    }

    // ---------- E2 / P3 数值走向 ----------

    /// <summary>E2：该项后续取值回到限内（间歇性出限 = 接触不良特征）；P3：持续出限且恶化。</summary>
    public static Evidence? EmitTrend(Input input)
    {
        var later = input.LaterValue;
        if (later == null || input.Item.Value == null) return null;
        var lo = input.Item.LoLim;
        var hi = input.Item.HiLim;
        if (lo == null && hi == null) return null;

        if (!later.OutOfLimits)
            return Evidence.Machine("E2", 3.0,
                $"该项 {FmtClock(later.Timestamp)} 取值 {FmtNum(later.Value)} 已回限内——间歇性出限是接触不良特征");

        // 持续出限：与本次比是更远还是原地踏步
        var curDist = DeviationRatio(input.Item.Value, lo, hi);
        var latDist = DeviationRatio(later.Value, lo, hi);
        if (curDist == null || latDist == null) return null;
        if (latDist > curDist * 1.2)
            return Evidence.Product("P3", 2.0,
                $"该项 {FmtClock(later.Timestamp)} 仍出限且偏差扩大到 {FmtNum(later.Value)}——持续恶化指向真实劣化");
        return null;
    }

    // ---------- E3 / P2 出限幅度 ----------

    /// <summary>E3：出限幅度在噪声带内（ratio ≤ 1）；P2：明显出限（ratio ≥ 3）。
    /// 之间地带不投票——边界模糊的证据宁可没有。</summary>
    public static Evidence? EmitMagnitude(Input input)
    {
        var ratio = DeviationRatio(input.Item.Value, input.Item.LoLim, input.Item.HiLim);
        if (ratio == null) return null;
        if (ratio.Value <= 1.0)
        {
            var dir = input.Item.LoLim != null && input.Item.Value < input.Item.LoLim ? "低于下限" : "高于上限";
            return Evidence.Machine("E3", 1.5,
                $"出限幅度微小（{dir} {FmtNum(input.Item.Value)}，在测量噪声带内）");
        }
        if (ratio.Value >= 3.0)
            return Evidence.Product("P2", 2.5,
                $"出限幅度明显（{FmtNum(input.Item.Value)}，偏差达噪声带 {ratio.Value:0.#} 倍）");
        return null;
    }

    // ---------- P4 首测即挂 ----------

    /// <summary>P4：全新 SN 首测即 FAIL（无复测史）且出限明显。单独权重低——它只是佐证。</summary>
    public static Evidence? EmitFirstRun(Input input)
    {
        if (input.RunsBeforeCount != 0) return null;
        var ratio = DeviationRatio(input.Item.Value, input.Item.LoLim, input.Item.HiLim);
        if (ratio == null || ratio.Value < 3.0) return null;
        return Evidence.Product("P4", 1.0, "该板首测即挂且偏差明显，无复测史佐证");
    }

    // ---------- E4 治具窗口 ----------

    /// <summary>E4：同测项在 ±5 分钟内 ≥3 片连挂（与批量 FAIL 卡的「疑似治具」同口径）。治具批量故障窗口特征。</summary>
    public static Evidence? EmitBatchWindow(Input input, int minBoards = 3)
    {
        if (input.BatchWindowBoards < minBoards) return null;
        return Evidence.Machine("E4", 2.0,
            $"同测项 ±5 分钟内 {input.BatchWindowBoards} 片连挂——治具批量故障窗口特征");
    }

    // ---------- E5 学习分布 ----------

    /// <summary>E5：值落在该项 PASS 学习分布的 [p01, p99] 内——产品端波动解释不了这个值，
    /// 但测量链漂移可以。模型未学成（n 不足 / learning 状态）不投票。</summary>
    public static Evidence? EmitInDistribution(Input input)
    {
        if (input.ModelP01 == null || input.ModelP99 == null || input.Item.Value == null) return null;
        if (!string.Equals(input.ModelStatus, "ready", StringComparison.OrdinalIgnoreCase)) return null;
        if (input.ModelP99.Value <= input.ModelP01.Value) return null;
        var v = input.Item.Value.Value;
        if (v >= input.ModelP01.Value && v <= input.ModelP99.Value)
            return Evidence.Machine("E5", 2.5,
                $"该值 {FmtNum(input.Item.Value)} 落在 PASS 学习分布 [{FmtNum(input.ModelP01)}, {FmtNum(input.ModelP99)}] 内——测量链漂移可解释");
        return null;
    }

    // ---------- E6 治具画像 ----------

    /// <summary>E6：同一 fixture 上这项反复 FAIL（≥3 次历史）且占该 fixture 全部 FAIL 的大头（≥60%）——
    /// 治具点接触问题的画像。fixture_id 缺失（-1）不投票。</summary>
    public static Evidence? EmitFixtureProfile(Input input)
    {
        if (input.FixtureSameItemFails < 3) return null;
        if (input.FixtureTotalFails <= 0) return null;
        double share = (double)input.FixtureSameItemFails / input.FixtureTotalFails;
        if (share < 0.6) return null;
        return Evidence.Machine("E6", 3.0,
            $"治具 {input.FixtureId} 上这项已挂 {input.FixtureSameItemFails} 次（占该治具全部 FAIL 的 {share * 100:0}%）——治具点接触问题画像");
    }
}
