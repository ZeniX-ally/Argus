using System.Text.Json;

namespace FctAggregator.Judgment;

/// <summary>
/// 判定合成器（v3.63.0 判责内核）：全部证据在这里汇成一句话。纯函数，唯一裁决点——
/// 任何「谁说了算」的疑问只看这一个文件。
/// 规则：E7 中止短路；机台分/产品分各自累加，差值过门槛出判定；无证据 = 不确定；
/// 置信度 = 胜出方强度归一化（证据越少置信越低，呈现层据此灰显）。
/// </summary>
public static class VerdictRules
{
    /// <summary>规则版本：调权重/加减证据 +1。fail_verdicts.judge_version 小于它即触发重判。</summary>
    public const int JudgeVersion = 1;

    /// <summary>判定门槛：双边分差达到它才出「疑似」结论，差不够即不确定。</summary>
    public const double VerdictThreshold = 3.0;

    /// <summary>置信度归一化常数：胜出方得分达到它即满分置信。</summary>
    public const double ConfidenceScale = 8.0;

    /// <summary>内置权重表（code → 权重）。发射器里的字面值与这里保持一致；config judge_weights
    /// 覆盖时以这张表为底（未覆盖的 code 保留默认）。表外 code 按发射器自带权重。</summary>
    public static readonly IReadOnlyDictionary<string, double> DefaultWeights =
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["E1"] = 5.0,  // 复测 PASS —— 误测金标准
            ["E2"] = 3.0,  // 回限内 —— 间歇接触不良
            ["E3"] = 1.5,  // 噪声带内微小出限
            ["E4"] = 2.0,  // ±5 分钟多片连挂
            ["E5"] = 2.5,  // 落在 PASS 学习分布内
            ["E6"] = 3.0,  // 治具反复挂同一项
            ["P1"] = 4.0,  // 复测仍 FAIL 同项
            ["P2"] = 2.5,  // 出限幅度明显
            ["P3"] = 2.0,  // 持续恶化
            ["P4"] = 1.0,  // 首测即挂佐证
        };

    /// <summary>合并 config 覆盖（judge_weights JSON：{"E1":4.0,...}）。非法输入静默忽略回默认。
    /// 纯函数，供自检断言。</summary>
    public static Dictionary<string, double> ResolveWeights(string? overrideJson)
    {
        var w = new Dictionary<string, double>(DefaultWeights, StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(overrideJson)) return w;
        try
        {
            using var doc = JsonDocument.Parse(overrideJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return w;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetDouble(out var v) && v >= 0 && v < 100)
                    w[p.Name] = v;
            }
        }
        catch { }
        return w;
    }

    /// <summary>证据重赋权：按权重表替换各证据权重（E7 恒 0 不受影响）。纯函数。</summary>
    public static List<Evidence> Reweight(IEnumerable<Evidence> evidence, IReadOnlyDictionary<string, double> weights)
    {
        var list = new List<Evidence>();
        foreach (var e in evidence)
        {
            var w = weights.TryGetValue(e.Code, out var v) ? v : e.Weight;
            list.Add(e with { Weight = w });
        }
        return list;
    }

    /// <summary>合成判定。awaitingRetest 由调用方从 EmitChain 带出。纯函数。</summary>
    public static Verdict Synthesize(IEnumerable<Evidence> evidence, bool awaitingRetest)
    {
        var list = evidence.OrderByDescending(e => e.Weight).ToList();
        var v = new Verdict { Evidence = list, AwaitingRetest = awaitingRetest };

        // E7 短路：中止类不参与计分
        if (list.Any(e => e.Code == "E7"))
        {
            v.Kind = VerdictKind.Aborted;
            v.Confidence = 1.0;
            return v;
        }

        foreach (var e in list)
        {
            if (e.Direction == VerdictDirection.Machine) v.ScoreMachine += e.Weight;
            else v.ScoreProduct += e.Weight;
        }

        var diff = v.ScoreMachine - v.ScoreProduct;
        double winner;
        if (diff >= VerdictThreshold)
        {
            v.Kind = VerdictKind.Machine;
            winner = v.ScoreMachine;
        }
        else if (diff <= -VerdictThreshold)
        {
            v.Kind = VerdictKind.Product;
            winner = v.ScoreProduct;
        }
        else
        {
            v.Kind = VerdictKind.Uncertain;
            winner = Math.Max(v.ScoreMachine, v.ScoreProduct);
        }

        v.Confidence = winner <= 0 ? 0 : Math.Min(1.0, winner / ConfidenceScale);
        return v;
    }

    /// <summary>序列化证据链落库（evidence_json）。宽松编码器——中文原文直接落库可读，
    /// 工程师查库/导出时看到的是「该板 14:32 复测 PASS」原文而不是转义序列。</summary>
    private static readonly JsonSerializerOptions RelaxedJson =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string SerializeEvidence(IEnumerable<Evidence> evidence)
    {
        var arr = evidence.Select(e => new
        {
            code = e.Code,
            dir = e.Direction == VerdictDirection.Machine ? "machine" : "product",
            weight = e.Weight,
            text = e.Text,
        });
        return JsonSerializer.Serialize(arr, RelaxedJson);
    }

    /// <summary>反序列化（查询展示用）。损坏返回空链。</summary>
    public static List<Evidence> DeserializeEvidence(string? json)
    {
        var list = new List<Evidence>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var code = el.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                var dir = el.TryGetProperty("dir", out var d) && d.GetString() == "machine"
                    ? VerdictDirection.Machine : VerdictDirection.Product;
                var weight = el.TryGetProperty("weight", out var w) && w.TryGetDouble(out var wv) ? wv : 0;
                var text = el.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                list.Add(new Evidence(code, dir, weight, text));
            }
        }
        catch { }
        return list;
    }
}
