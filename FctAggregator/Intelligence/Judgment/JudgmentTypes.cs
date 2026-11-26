namespace FctAggregator.Judgment;

/// <summary>
/// 判责类型（v3.63.0 判责内核）。设计见 docs/superpowers/specs/2026-11-26-judgment-pipeline-design.md：
/// 每条 FAIL 自动判定 疑似机台/疑似产品/不确定/中止，附置信度与证据链，随复测自我纠正。
/// </summary>
public enum VerdictKind
{
    /// <summary>证据不足或互相抵消——宁可不确定，绝不瞎判。</summary>
    Uncertain = 0,
    /// <summary>疑似机台/治具/测量链问题（误测方向）。</summary>
    Machine = 1,
    /// <summary>疑似产品真实不良。</summary>
    Product = 2,
    /// <summary>中止类记录（UUT Status Err 等），不参与判责计分。</summary>
    Aborted = 3,
}

/// <summary>一条证据：方向 + 权重 + 给工程师看的说明原文。weight 恒为正，方向决定它记进哪一边。</summary>
public sealed record Evidence(string Code, VerdictDirection Direction, double Weight, string Text)
{
    public static Evidence Machine(string code, double weight, string text) => new(code, VerdictDirection.Machine, weight, text);
    public static Evidence Product(string code, double weight, string text) => new(code, VerdictDirection.Product, weight, text);
}

public enum VerdictDirection { Machine, Product }

/// <summary>判定产物：结论 + 置信度 + 双边得分 + 证据链。evidence 按权重降序，展示时从上到下读。</summary>
public sealed class Verdict
{
    public VerdictKind Kind = VerdictKind.Uncertain;
    public double Confidence;
    public double ScoreMachine;
    public double ScoreProduct;
    public List<Evidence> Evidence = new();
    /// <summary>是否有「等待复测」类开放证据——复判调度据此决定要不要跟着新记录重判。</summary>
    public bool AwaitingRetest;

    public string SummaryText() => Kind switch
    {
        VerdictKind.Machine => "疑似机台",
        VerdictKind.Product => "疑似产品",
        VerdictKind.Aborted => "中止",
        _ => "不确定",
    };
}
