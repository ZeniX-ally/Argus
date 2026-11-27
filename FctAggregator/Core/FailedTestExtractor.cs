namespace FctAggregator;

/// <summary>
/// XML 失败项提取共享内核（阶段3C 收敛）。
/// 三方（Core/XmlParser.Parse、Parsing/DefaultResultParser.ParseXml、modules/FailRanker/XmlScanner.ParseFile）
/// 与第四方（modules/Fetcher/Scanner.ParseXml）原本各自拷贝「平铺 Failed TEST + 忽略过滤 + 建项」逻辑，
/// 其中 IgnoredFailSteps 常量三处硬编码重复、忽略匹配大小写口径漂移（FailRanker 不敏感 / Fetcher 全等）。
/// 这里收敛为单一权威实现：
///   - IgnoredFailSteps 单一来源常量；
///   - 权威忽略语义：name.Contains(ig) 大小写敏感（Core 口径），Substring 而非全等；
///   - TryBuild / IsIgnored 纯函数，遍历代码仍归各方保留（因 DefaultResultParser 属性名走规则可配）。
/// Fetcher 保留 GROUP 叶子语义作为扩展点（捕获无 TEST 的失败 GROUP 以组名为项），不对齐平铺。
/// </summary>
public static class FailedTestExtractor
{
    /// <summary>忽略的失败步骤名（TestStand 系统/状态步骤，非真实测项）。单一来源，权威口径。</summary>
    public static readonly string[] IgnoredFailSteps = { "Get Unit Information", "UUT Status Err" };

    /// <summary>权威忽略判定：子串包含 + 大小写敏感（Core 口径）。
    /// ignored 传入 null/空等价于内置默认 IgnoredFailSteps。</summary>
    public static bool IsIgnored(string name, IEnumerable<string>? ignored = null)
    {
        var list = ignored ?? IgnoredFailSteps;
        foreach (var ig in list)
        {
            if (string.IsNullOrEmpty(ig)) continue;
            if (name.Contains(ig)) return true;
        }
        return false;
    }

    /// <summary>判定 + 过滤 + 建项 纯函数：
    /// 输入平铺读出的 (name,status,value,hilim,lolim,unit,rule) 三元组，输出 FailedTest 或 null（非失败/被忽略）。
    /// 属性缺失按空串处理，与三方原实现一致。</summary>
    public static FailedTest? TryBuild(
        string? status, string? name,
        string? value, string? hilim, string? lolim, string? unit, string? rule,
        IEnumerable<string>? ignored = null)
    {
        if (status != "Failed") return null;
        var n = name ?? "";
        if (IsIgnored(n, ignored)) return null;
        return new FailedTest
        {
            Name = n,
            Value = value ?? "",
            Hilim = hilim ?? "",
            Lolim = lolim ?? "",
            Unit = unit ?? "",
            Rule = rule ?? "",
        };
    }
}
