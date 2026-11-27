namespace FctAggregator;

/// <summary>
/// 规格06：CPK 过程能力（纯函数）。单/双边限由 lolim/hilim 非空判定。
/// G49 FCT spec 大量测项是设定值（电源轨 5V±3%、KL30_FILT 14.4V±0.2V、NTC 仿真电阻、旋变固定角），
/// σ 相对规格带极小——这类不参与能力评级，避免「贴着限」被当成低 CPK / 逼近限。
/// </summary>
public static class CpkAnalyzer
{
    /// <summary>过程波动门槛：观测 σ 至少占规格带宽（或 |mean|）的 2%，才视为过程量。设定值通常 ≪ 1%。</summary>
    public const double MinProcessSigmaRatio = 0.02;

    public static bool HasProcessVariation(MeasureStatsRow s)
    {
        if (s == null || s.Sigma <= 0) return false;
        double window = s.Hilim.HasValue && s.Lolim.HasValue && s.Hilim.Value > s.Lolim.Value
            ? s.Hilim.Value - s.Lolim.Value
            : Math.Abs(s.Mean);
        if (window <= 0)
            window = Math.Abs(s.Hilim ?? s.Lolim ?? 0);
        if (window <= 0) return false;
        return s.Sigma / window >= MinProcessSigmaRatio;
    }

    /// <summary>过程量判定：先排除注入/通信/中断语义，再要求 σ ≥ 规格带宽 2%。</summary>
    public static bool ShouldTreatAsProcess(string? testName, MeasureStatsRow s)
    {
        if (s == null) return false;
        if (G49ProductDictionary.IsNonProcessSemantic(testName ?? s.TestName)) return false;
        return HasProcessVariation(s);
    }
}
