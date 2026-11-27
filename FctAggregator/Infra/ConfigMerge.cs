using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FctAggregator;

/// <summary>config.json 合并写共享底层（阶段3A）。两类语义严格分开：
/// <list type="bullet">
/// <item>自写合并 <see cref="MergeSelfWrite"/>：「内存对象写回同一文件」——保未知键，
/// 主程序（AppConfig.Save）与取数工具（Fetcher.Config.Save）共用；
/// Fetcher 独有键（output_dir/pack_files 等）靠这个语义在 AppConfig.Save 下存活。</item>
/// <item>模板合并 <see cref="MergeTemplateWithSite"/>：「升级时新模板 vs 现场谁赢」——
/// 丢弃聚合时代遗留键，权威实现仍是 <see cref="UpdateChecker.MergeConfigJson"/>（本函数即其逻辑搬家，
/// UpdateChecker 侧保持不动，两处同源同语义）。</item>
/// </list></summary>
public static class ConfigMerge
{
    /// <summary>自写合并：返回 existingRoot 的深拷贝副本，其中 myKeys 的键覆盖/新增，
    /// existingRoot 的其余键（未知键/别的工具的键）原样保留。纯函数，不改入参。</summary>
    public static JsonObject MergeSelfWrite(JsonObject? existingRoot, JsonObject myKeys)
    {
        var root = existingRoot != null
            ? (JsonObject)existingRoot.DeepClone()
            : new JsonObject();
        foreach (var kv in myKeys)
            root[kv.Key] = kv.Value?.DeepClone();
        return root;
    }

    /// <summary>模板与现场 config 合并：双方都有的键保留现场值；模板没有的现场键除
    /// <see cref="ConfigKeepSiteOnlyKeys"/> 外丢弃（聚合时代遗留键）。纯函数，SelfTest 直测。
    /// 与 <see cref="UpdateChecker.MergeConfigJson"/> 同一实现（权威在 UpdateChecker，勿分叉演进）。</summary>
    public static readonly string[] ConfigKeepSiteOnlyKeys = { "auto_start", "fts" };

    public static string MergeTemplateWithSite(string pkgJson, string siteJson)
    {
        using var pkg = JsonDocument.Parse(pkgJson);
        var site = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(siteJson))
        {
            try
            {
                using var s = JsonDocument.Parse(siteJson);
                if (s.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var p in s.RootElement.EnumerateObject())
                        site[p.Name] = p.Value.Clone();
            }
            catch { }
        }

        // 双方都有的键保留现场值（auto_update / feishu_* / learn_* / analyze_* 等调参不被模板盖掉）；
        // 模板没有的现场键仅保留 auto_start/fts（updater 消费），聚合遗留键丢弃。
        var keepSiteOnly = new HashSet<string>(ConfigKeepSiteOnlyKeys, StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            foreach (var p in pkg.RootElement.EnumerateObject())
            {
                var name = p.Name;
                used.Add(name);
                w.WritePropertyName(name);
                if (site.TryGetValue(name, out var siteVal))
                    siteVal.WriteTo(w);
                else
                    w.WriteRawValue(p.Value.GetRawText(), skipInputValidation: true);
            }
            foreach (var kv in site)
            {
                if (used.Contains(kv.Key) || !keepSiteOnly.Contains(kv.Key)) continue;
                w.WritePropertyName(kv.Key);
                kv.Value.WriteTo(w);
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
