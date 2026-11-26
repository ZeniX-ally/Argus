namespace FctAggregator.Judgment;

/// <summary>
/// 判定呈现层纯函数（v3.65.0 判责呈现层）：同一份 fail_verdicts 数据在飞书卡 / FAIL 页 /
/// 报告窗 / 状态栏长成一个样子——文案、色调、置信度灰显、待复测后缀的唯一裁决点。
/// 不碰 UI 不碰 SQL：色调用枚举返回，各呈现面自己映射成本位颜色。
/// </summary>
public static class VerdictView
{
    /// <summary>置信度低于它一律灰显（规格：低置信在呈现层灰显——弱判定不配拥有颜色）。</summary>
    public const double GreyBelowConfidence = 0.5;

    public enum VerdictTone { Machine, Product, Neutral }

    /// <summary>色调：机台方向蓝、产品方向红、其余中性灰；置信度不足一律灰（含机台/产品）。纯函数。</summary>
    public static VerdictTone ToneOf(VerdictKind kind, double confidence)
    {
        if (confidence < GreyBelowConfidence) return VerdictTone.Neutral;
        return kind switch
        {
            VerdictKind.Machine => VerdictTone.Machine,
            VerdictKind.Product => VerdictTone.Product,
            _ => VerdictTone.Neutral,
        };
    }

    /// <summary>两字签（状态栏 / 报告卡角落等紧凑位）。</summary>
    public static string Chip(VerdictKind kind) => kind switch
    {
        VerdictKind.Machine => "机台",
        VerdictKind.Product => "产品",
        VerdictKind.Aborted => "中止",
        _ => "存疑",
    };

    /// <summary>完整标签：「疑似机台误测·88%」「疑似产品不良·待复测」「中止」「不确定·待复测」。
    /// 置信度四舍五入到整百；withConfidence=false 用于窄位。</summary>
    public static string Label(VerdictKind kind, double confidence, bool awaitingRetest, bool withConfidence = true)
    {
        var head = kind switch
        {
            VerdictKind.Machine => "疑似机台误测",
            VerdictKind.Product => "疑似产品不良",
            VerdictKind.Aborted => "中止",
            _ => "不确定",
        };
        if (withConfidence && kind is VerdictKind.Machine or VerdictKind.Product)
            head += $"·{Math.Round(confidence * 100):0}%";
        if (awaitingRetest) head += "·待复测";
        return head;
    }

    /// <summary>飞书标签色（text_tag color 字段）：机台蓝 / 产品红 / 其余灰。</summary>
    public static string FeishuToneColor(VerdictTone tone) => tone switch
    {
        VerdictTone.Machine => "blue",
        VerdictTone.Product => "red",
        _ => "grey",
    };

    /// <summary>判定字符串 → 枚举（fail_verdicts.verdict 读出）。非法值按 Uncertain。</summary>
    public static VerdictKind KindOf(string? verdict)
        => Enum.TryParse<VerdictKind>(verdict, out var k) ? k : VerdictKind.Uncertain;

    /// <summary>票数 → 方向：机台/产品严格多数出方向，平局或双零 = 不确定；双零但有中止 = 中止。
    /// v3.66.0 起 Summarize 与待办方向签共用这一条规则，避免两处各自实现漂掉。</summary>
    public static VerdictKind KindFromCounts(int machine, int product, int aborted)
    {
        if (machine == 0 && product == 0) return aborted > 0 ? VerdictKind.Aborted : VerdictKind.Uncertain;
        if (machine > product) return VerdictKind.Machine;
        if (product > machine) return VerdictKind.Product;
        return VerdictKind.Uncertain;
    }

    /// <summary>组级判定：同一测项多次发生的判定汇总（FAIL 页左行 / InfoStrip）。
    /// 机台与产品计票，严格多数出方向，平局或全不确定 = 不确定；全中止 = 中止。</summary>
    public sealed record GroupVerdict(
        VerdictKind Kind, double Confidence, bool Awaiting,
        int MachineCount, int ProductCount, int AbortedCount, int Total, string TopEvidence);

    /// <summary>汇总一组判定行（同一测项的多次发生）。TopEvidence 取胜出方向里置信度最高那行的最强证据原文，
    /// 给「为什么这么判」一个一句话答案。空组返回全零 Uncertain。</summary>
    public static GroupVerdict Summarize(IEnumerable<Database.VerdictRow> rows)
    {
        var list = rows.ToList();
        if (list.Count == 0)
            return new GroupVerdict(VerdictKind.Uncertain, 0, false, 0, 0, 0, 0, "");

        int machine = 0, product = 0, aborted = 0;
        double machineConf = 0, productConf = 0;
        foreach (var r in list)
        {
            switch (KindOf(r.Verdict))
            {
                case VerdictKind.Machine: machine++; machineConf += r.Confidence; break;
                case VerdictKind.Product: product++; productConf += r.Confidence; break;
                case VerdictKind.Aborted: aborted++; break;
            }
        }
        bool awaiting = list.Any(r => r.AwaitingRetest);

        var kind = KindFromCounts(machine, product, aborted);
        double conf = kind switch
        {
            VerdictKind.Machine => machineConf / machine,
            VerdictKind.Product => productConf / product,
            _ => 0, // 平局/全不确定/全中止没有置信度可言
        };

        // 胜出方向置信度最高的一行，取其最强证据（evidence_json 按权重降序存储）
        string topEvidence = "";
        if (kind is VerdictKind.Machine or VerdictKind.Product)
        {
            var best = list.Where(r => KindOf(r.Verdict) == kind)
                .OrderByDescending(r => r.Confidence).FirstOrDefault();
            if (best != null)
            {
                var ev = VerdictRules.DeserializeEvidence(best.EvidenceJson);
                topEvidence = ev.OrderByDescending(e => e.Weight).FirstOrDefault()?.Text ?? "";
            }
        }
        return new GroupVerdict(kind, conf, awaiting, machine, product, aborted, list.Count, topEvidence);
    }
}
