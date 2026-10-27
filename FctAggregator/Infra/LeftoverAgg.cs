using Microsoft.Win32;

namespace FctAggregator;

/// <summary>v3.31 已删聚合/无头服务。现场若 09-03 装过 sc 服务或防火墙规则，开机探测并告警，不自动删除。</summary>
public static class LeftoverAgg
{
    public static readonly string[] ServiceNames =
    {
        "ArgusAgg", "ArgusAggWeb", "ArgusHeadless", "ArgusAggService",
    };

    public const string FirewallRule = "ArgusAggWeb";

    public static List<string> Probe()
    {
        var hits = new List<string>();
        foreach (var name in ServiceNames)
        {
            var st = QueryService(name);
            if (st != null)
                hits.Add($"Windows 服务 {name} 状态={st}");
        }
        if (FirewallRuleExists(FirewallRule))
            hits.Add($"防火墙规则 {FirewallRule} 仍在");
        try
        {
            var cfgPath = Path.Combine(AppConfig.BaseDir, "config.json");
            if (File.Exists(cfgPath))
            {
                var t = File.ReadAllText(cfgPath);
                if (t.Contains("\"agg_", StringComparison.Ordinal) || t.Contains("agg_enabled", StringComparison.Ordinal))
                    hits.Add("config.json 仍含 agg_* 键（应用更新器白名单合并可丢掉）");
                if (t.Contains("parsers_path", StringComparison.Ordinal) && t.Contains("HookSpool", StringComparison.OrdinalIgnoreCase))
                    hits.Add("config.json parsers_path 指向 HookSpool（会劫持 P_/F_ 解析）");
            }
        }
        catch { }
        return hits;
    }

    public static void LogAtStartup()
    {
        var hits = Probe();
        if (hits.Count == 0)
        {
            Logger.Info("[残留] 未发现聚合 Windows 服务 / ArgusAggWeb 防火墙规则");
            return;
        }
        Logger.Warning("[残留] 发现聚合时代遗留（v3.31 起无头服务已删除，可 sc stop+delete / 删防火墙规则）：");
        foreach (var h in hits)
            Logger.Warning("  " + h);
    }

    /// <summary>服务不存在返回 null；存在返回启动类型文本（AUTO/DEMAND/DISABLED/INSTALLED）。
    /// 门禁加固：改读 SCM 注册表（HKLM\SYSTEM\CurrentControlSet\Services\&lt;name&gt;），不再起 sc.exe 进程——
    /// 探测目标只是「聚合时代的服务是否还装着」，注册表足以回答；运行态（RUNNING/STOPPED）不在注册表里，不再展示。</summary>
    public static string? QueryService(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
            if (key == null) return null;
            return key.GetValue("Start") switch
            {
                int s when s == 2 => "AUTO",
                int s when s == 3 => "DEMAND",
                int s when s == 4 => "DISABLED",
                _ => "INSTALLED",
            };
        }
        catch { return null; }
    }

    /// <summary>防火墙规则是否存在。门禁加固：直接读防火墙规则的注册表存储
    /// （HKLM\...\FirewallPolicy\FirewallRules——规则名即值名、值数据内含 Name|字段），不再起 netsh 进程。</summary>
    public static bool FirewallRuleExists(string ruleName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules");
            if (key == null) return false;
            foreach (var valueName in key.GetValueNames())
            {
                if (valueName.Contains(ruleName, StringComparison.OrdinalIgnoreCase)) return true;
                if (key.GetValue(valueName) is string data && data.Contains(ruleName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch { return false; }
    }
}
