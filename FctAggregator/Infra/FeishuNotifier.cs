using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FctAggregator;

/// <summary>
/// 单条 FAIL 卡的发卡时上下文（本月次数 / 这台当日第几次 / 较上一次）。全部来自本机库，查不到就留空——
/// 卡片照常发，只是少几行。构建函数本身是纯的（自检直接喂上下文）。
/// </summary>
public sealed class FailCardContext
{
    /// <summary>测项全名 → 本月失败次数（含本次）。</summary>
    public Dictionary<string, int> MonthByItem = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>测项全名 → 今天失败次数（含本次）。</summary>
    public Dictionary<string, int> TodayByItem = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>「当日第 2/3 次」；只测过一次或查不到时为空。</summary>
    public string Ordinal = "";
    /// <summary>测项全名 → 「上次 3.31（回到限内）」类对照。</summary>
    public Dictionary<string, string> PriorByItem = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>测项全名 → 判定行（v3.65.0 判责呈现层）；该记录无判定时为空字典。</summary>
    public Dictionary<string, Database.VerdictRow> VerdictByItem = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>发卡前查一次本机库（Database.Current）。任何一步失败都只是少一行，不影响发卡。</summary>
    public static FailCardContext? TryLoad(TestRecord r)
    {
        var db = Database.Current;
        if (db == null) return null;
        var ctx = new FailCardContext();
        try
        {
            var (from, to) = RepeatFailMonth.Range(DateTime.Today);
            foreach (var kv in db.CountFailDetailsByName(from, to, r.StationId ?? "")) ctx.MonthByItem[kv.Key] = kv.Value;
            var today = DateTime.Today.ToString("yyyyMMdd");
            foreach (var kv in db.CountFailDetailsByName(today, today, r.StationId ?? "")) ctx.TodayByItem[kv.Key] = kv.Value;
        }
        catch (Exception ex) { Logger.Warning($"[飞书推送] 本月次数查询失败（卡片照发）: {ex.Message}"); }

        // v3.65.0 判定：后台队列可能还没轮到这条——发卡前同步补判一次（幂等，判过重判同结果）。
        // 判责不可用时卡片照发（判定列为空），不拖累告警链路。
        try
        {
            if (db.GetRecordIdsByPaths(new[] { r.XmlPath }).TryGetValue(r.XmlPath ?? "", out var rid) && rid > 0)
            {
                var rows = db.ListVerdictsForRecord(rid);
                if (rows.Count == 0 && AppConfig.Instance.JudgeEnabled)
                {
                    Judgment.JudgePipeline.JudgeRecord(db, AppConfig.Instance, rid);
                    rows = db.ListVerdictsForRecord(rid);
                }
                foreach (var v in rows) ctx.VerdictByItem[v.TestName] = v;
            }
        }
        catch (Exception ex) { Logger.Warning($"[飞书推送] 判定查询失败（卡片照发）: {ex.Message}"); }

        if (string.IsNullOrWhiteSpace(r.Sn)) return ctx;
        try
        {
            var place = UnitRetest.Locate(db.ListUnitRuns(r.Sn), r.XmlPath ?? "");
            if (place.Found && place.CountOnDay > 1) ctx.Ordinal = UnitRetest.FormatOrdinal(place);
            var order = (r.BatchTimestamp ?? "").Replace('T', ' ');
            foreach (var t in r.FailedTests)
            {
                if (string.IsNullOrWhiteSpace(t.Name) || ctx.PriorByItem.ContainsKey(t.Name)) continue;
                var prior = db.FindPriorItem(r.Sn, t.Name, r.XmlPath ?? "", order);
                if (prior == null) continue;
                double? cur = UnitRetest.TryNum(t.Value, out var cv) ? cv : null;
                double? lo = UnitRetest.TryNum(t.Lolim, out var lv) ? lv : prior.Lo;
                double? hi = UnitRetest.TryNum(t.Hilim, out var hv) ? hv : prior.Hi;
                var text = UnitRetest.FormatItemShift(prior.ValueText, prior.Value, UnitRetest.Judge(cur, prior.Value, lo, hi));
                if (text.Length > 0) ctx.PriorByItem[t.Name] = text;
            }
        }
        catch (Exception ex) { Logger.Warning($"[飞书推送] 同台上次对照查询失败（卡片照发）: {ex.Message}"); }
        return ctx;
    }
}

/// <summary>状态变更卡的发卡时上下文：这一项本月 FAIL 次数与最近一次时间。</summary>
public sealed class StatusCardContext
{
    public int MonthFails;
    public string LastFail = "";

    public static StatusCardContext? TryLoad(MaintenanceRecord r)
    {
        var db = Database.Current;
        if (db == null || string.IsNullOrWhiteSpace(r.FailItem)) return null;
        try
        {
            var (from, to) = RepeatFailMonth.Range(DateTime.Today);
            var names = new List<string> { r.FailItem };
            if (db.GetTodoByMaintenance(r.Id) is { } linked) names.AddRange(linked.Variants);
            var counts = db.CountFailDetailsByName(from, to, r.StationId ?? "");
            var ctx = new StatusCardContext
            {
                MonthFails = names.Distinct(StringComparer.OrdinalIgnoreCase).Sum(n => RepeatFailMonth.Lookup(counts, n)),
            };
            var last = names.Distinct(StringComparer.OrdinalIgnoreCase)
                .SelectMany(n => db.ListRecentFailDetails(n, from, to, 1))
                .OrderByDescending(f => f.Ts, StringComparer.Ordinal).FirstOrDefault();
            if (last != null) ctx.LastFail = TimeUtil.Normalize(last.Ts) is { Length: > 0 } n2 ? n2 : last.Ts;
            return ctx;
        }
        catch (Exception ex) { Logger.Warning($"[飞书推送] 状态卡本月次数查询失败（卡片照发）: {ex.Message}"); return null; }
    }
}

/// <summary>
/// 飞书推送（v3.60.0 新版卡片：标题说结论、机台 · 型号 · 时间进副标题、失败项表格带偏差、标签只标要注意的）。
/// 4 张卡：FAIL 单条 / FAIL 批量 / 待办状态变更 / 待办超期；触发规则与发送链路不变。
/// </summary>
public static class FeishuNotifier
{
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private const int MaxRetries = 3;

    /// <summary>合并卡最多列出的失败项数（超出只给「另有 N 项未列出」，防止卡片过长被飞书折叠）。</summary>
    private const int BatchMaxItemsListed = 10;
    /// <summary>合并卡最多列出的记录明细条数。</summary>
    private const int BatchMaxRecordsListed = 10;
    /// <summary>「疑似治具 / 设备问题」：同一测项至少几片、时间跨度至多几分钟。</summary>
    public const int SuspectMinBoards = 3;
    public const int SuspectMaxMinutes = 5;

    public static Task<FeishuSendOutcome> SendFailAlert(string webhookUrl, TestRecord record)
        => PostCard(webhookUrl, BuildFailCardWith(record, FailCardContext.TryLoad(record)), record.Sn ?? "?");

    /// <summary>FAIL 告警批量推送：**单条走原卡**（孤立失败的信息量不该被摊平），多条走合并卡。</summary>
    public static Task<FeishuSendOutcome> SendFailAlertBatch(string webhookUrl, IReadOnlyList<TestRecord> records)
    {
        if (records == null || records.Count == 0) return Task.FromResult(FeishuSendOutcome.Skipped);
        if (records.Count == 1) return SendFailAlert(webhookUrl, records[0]);
        var windowSec = Math.Clamp(AppConfig.Instance.FeishuFailMergeWindowSec, 10, 3600);
        // v3.65.0：逐片判定进合并卡（按 xml_path → record_id → 判定的最强一项）。查不到就空着，卡片照发。
        Dictionary<string, Database.VerdictRow>? verdicts = null;
        try
        {
            var db = Database.Current;
            if (db != null)
            {
                var ids = db.GetRecordIdsByPaths(records.Select(r => r.XmlPath ?? ""));
                var all = db.ListVerdictsForRecords(ids.Values);
                verdicts = new Dictionary<string, Database.VerdictRow>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in records)
                {
                    if (!ids.TryGetValue(r.XmlPath ?? "", out var rid)) continue;
                    if (!all.TryGetValue(rid, out var rows) || rows.Count == 0) continue;
                    var best = rows.OrderByDescending(v => v.Confidence).First();
                    verdicts[r.XmlPath ?? ""] = best;
                }
            }
        }
        catch (Exception ex) { Logger.Warning($"[飞书推送] 批量判定查询失败（卡片照发）: {ex.Message}"); }
        return PostCard(webhookUrl, BuildFailBatchCard(records, windowSec, verdicts), $"批量 ×{records.Count}");
    }

    public static Task<FeishuSendOutcome> SendStatusChangeAlert(string webhookUrl, MaintenanceRecord rec, string fromStatus, string toStatus)
        => PostCard(webhookUrl, BuildStatusChangeCardWith(rec, fromStatus, toStatus, StatusCardContext.TryLoad(rec), DateTime.Now),
            $"#{rec.Id} {rec.FailItem}");

    private static async Task<FeishuSendOutcome> PostCard(string webhookUrl, object card, string tag)
    {
        if (string.IsNullOrWhiteSpace(webhookUrl))
            webhookUrl = AppConfig.FallbackWebhookUrl;
        if (string.IsNullOrWhiteSpace(webhookUrl))
        {
            Logger.Info($"[飞书推送] 未配置 webhook_url，跳过推送 | {tag}");
            return FeishuSendOutcome.Skipped;
        }
        if (!webhookUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            // 前缀不合法属于配置错误，重试无意义 → 返回 Skipped，避免每次启动把今日 FAIL 全量重刷一遍日志
            Logger.Error($"[飞书推送] 拒绝发送: webhook 必须 https://（当前前缀 {webhookUrl[..Math.Min(24, webhookUrl.Length)]}…）| {tag}");
            return FeishuSendOutcome.Skipped;
        }
        var payload = new { msg_type = "interactive", card };
        var json = JsonSerializer.Serialize(payload);

        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            try
            {
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(webhookUrl, content).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (resp.IsSuccessStatusCode && IsBusinessSuccess(body)) return FeishuSendOutcome.Sent;
                Logger.Warning($"飞书推送失败(尝试{attempt + 1}/{MaxRetries}): HTTP {(int)resp.StatusCode} {Summarize(body)}");
            }
            catch (Exception ex)
            {
                Logger.Warning($"飞书推送异常(尝试{attempt + 1}/{MaxRetries}): {ex.Message}");
            }
            if (attempt < MaxRetries - 1) await Task.Delay(1000 * (attempt + 1)).ConfigureAwait(false);
        }
        Logger.Error($"飞书推送最终失败: {tag}");
        return FeishuSendOutcome.Failed;
    }

    /// <summary>飞书自定义机器人 webhook 在业务失败时（签名错误 / 内容非法 / 限频）常返回
    /// HTTP 200 + 非 0 <c>code</c>。只看状态码会把失败当成功，进而 MarkFailAlerted 永久吞掉该条告警。
    /// 判定：body 为空或无法解析成对象视为成功（兼容非 JSON 应答）；否则要求 code == 0。
    /// 纯函数，供自检断言。</summary>
    public static bool IsBusinessSuccess(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return true;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return true;
            if (!doc.RootElement.TryGetProperty("code", out var code)) return true;
            return code.ValueKind switch
            {
                JsonValueKind.Number => code.TryGetInt64(out var n) && n == 0,
                JsonValueKind.String => long.TryParse(code.GetString(), out var s) && s == 0,
                _ => true,
            };
        }
        catch
        {
            return true; // 非 JSON 应答（代理页/错误页）不据此判定业务失败，仍按 HTTP 状态码处理
        }
    }

    private static string Summarize(string body)
        => string.IsNullOrWhiteSpace(body) ? "" : $"body={body[..Math.Min(160, body.Length)]}";

    // ───────────────────────── 通用小工具（纯函数，自检直接断言） ─────────────────────────

    private static readonly Regex NumberPrefix = new(@"^\s*\d+(\.\d+)+\s+", RegexOptions.Compiled);

    /// <summary>测项名拆成「短名 + 编号」：「6.4.1.2.3 Vref_3V3(DMM)」→（Vref_3V3(DMM), 6.4.1.2.3）。没有编号时编号为空。</summary>
    public static (string Short, string Code) SplitTestName(string? name)
    {
        var s = (name ?? "").Trim();
        var m = NumberPrefix.Match(s);
        return m.Success ? (s[m.Length..].Trim(), m.Value.Trim()) : (s, "");
    }

    private static string Num(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>偏差：低于下限「↓0.256」、高于上限「↑0.3」；在限内或不是数字给空。</summary>
    public static string Deviation(string? value, string? lo, string? hi)
    {
        if (!UnitRetest.TryNum(value, out var v)) return "";
        if (UnitRetest.TryNum(lo, out var l) && v < l) return "↓" + Num(l - v);
        if (UnitRetest.TryNum(hi, out var h) && v > h) return "↑" + Num(v - h);
        return "";
    }

    /// <summary>
    /// 一组测量的偏离方向：全部低于下限「全部 ↓ 低于 14.2」/ 全部高于上限「全部 ↑ 高于 14.6」/ 有高有低；
    /// 只有一个值时去掉「全部」；没有可比的数值给空。
    /// </summary>
    public static string DirectionOf(IReadOnlyCollection<FailedTest> tests)
    {
        int low = 0, high = 0;
        string loText = "", hiText = "";
        foreach (var t in tests)
        {
            if (!UnitRetest.TryNum(t.Value, out var v)) continue;
            if (UnitRetest.TryNum(t.Lolim, out var l) && v < l) { low++; loText = t.Lolim.Trim(); }
            else if (UnitRetest.TryNum(t.Hilim, out var h) && v > h) { high++; hiText = t.Hilim.Trim(); }
        }
        int n = low + high;
        if (n == 0) return "";
        var all = n > 1 ? "全部 " : "";
        if (low == n) return $"{all}↓ 低于 {loText}";
        if (high == n) return $"{all}↑ 高于 {hiText}";
        return "有高有低";
    }

    /// <summary>「1 分钟」「12 分钟」「2 小时」——批量卡的时间跨度（不足 1 分钟按 1 分钟）。</summary>
    public static string SpanText(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalMinutes < 60) return $"{Math.Max(1, (int)Math.Ceiling(span.TotalMinutes))} 分钟";
        // 「N 小时内」要往上取整（2.5 小时写 3 小时；Math.Round 是银行家舍入，会得 2）
        return $"{(int)Math.Ceiling(span.TotalHours)} 小时";
    }

    /// <summary>字符块比例条：最多 6 格，至少 1 格。</summary>
    public static string Bar(int count, int max) => new('▇', max <= 0 ? 1 : Math.Clamp((int)Math.Round(6.0 * count / max), 1, 6));

    private static DateTime? ParseTime(string? ts)
    {
        var n = TimeUtil.Normalize(ts);
        return DateTime.TryParse(n.Length > 0 ? n : ts, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    private static string Clock(string? ts, bool seconds = true)
    {
        var d = ParseTime(ts);
        return d == null ? "—" : d.Value.ToString(seconds ? "HH:mm:ss" : "HH:mm");
    }

    private static string Blank(string? s, string fallback = "—") => string.IsNullOrWhiteSpace(s) ? fallback : s.Trim();

    // ───────────────────────── ① FAIL 单条 ─────────────────────────

    /// <summary>不带库上下文的单条卡（自检 / 兼容旧调用）。</summary>
    private static object BuildFailCard(TestRecord r) => BuildFailCardWith(r, null);

    public static object BuildFailCardWith(TestRecord r, FailCardContext? ctx)
    {
        var station = Blank(r.StationId, "未知机台");
        var model = Blank(r.Model);
        var fails = r.FailedTests.Where(t => !string.IsNullOrWhiteSpace(t.Name)).ToList();

        string title;
        if (fails.Count == 0) title = $"FAIL · {Clip(r.FailReason, 30)}";
        else
        {
            var first = SplitTestName(fails[0].Name).Short;
            title = fails.Count == 1 ? $"FAIL · {first} 超限" : $"FAIL · {first} 等 {fails.Count} 项超限";
        }

        var tags = new List<(string, string)>();
        // v3.65.0 判定标签置顶——「疑似机台误测」是这张卡最值钱的一句话
        var verdictRows = fails.Count > 0 && ctx != null
            ? fails.Select(t => ctx.VerdictByItem.GetValueOrDefault(t.Name)).Where(v => v != null).Cast<Database.VerdictRow>().ToList()
            : new List<Database.VerdictRow>();
        var groupVerdict = Judgment.VerdictView.Summarize(verdictRows);
        if (groupVerdict.Total > 0)
        {
            var tone = Judgment.VerdictView.ToneOf(groupVerdict.Kind, groupVerdict.Confidence);
            tags.Insert(0, (Judgment.VerdictView.Label(groupVerdict.Kind, groupVerdict.Confidence, groupVerdict.Awaiting),
                Judgment.VerdictView.FeishuToneColor(tone)));
        }
        if (ctx != null && fails.Count > 0)
        {
            var (name, month) = fails.Select(t => (t.Name, RepeatFailMonth.Lookup(ctx.MonthByItem, t.Name)))
                .OrderByDescending(x => x.Item2).First();
            if (month >= 2)
                tags.Add(($"{SplitTestName(name).Short} 本月第 {month} 次", month >= RepeatFailMonth.Threshold ? "red" : "orange"));
        }
        if (ctx != null && ctx.Ordinal.Length > 0) tags.Add((ctx.Ordinal + "测试", "neutral"));

        var elements = new List<object>
        {
            FeishuCardV2.Kv("产品 SN", FeishuCardV2.Escape(Blank(r.Sn))),
        };

        if (fails.Count > 0)
        {
            var rows = fails.Select(t =>
            {
                var (shortName, code) = SplitTestName(t.Name);
                var unit = string.IsNullOrWhiteSpace(t.Unit) ? "" : " " + FeishuCardV2.Escape(t.Unit);
                var spec = string.IsNullOrWhiteSpace(t.Lolim) && string.IsNullOrWhiteSpace(t.Hilim)
                    ? "—" : $"{FeishuCardV2.Escape(t.Lolim)} ~ {FeishuCardV2.Escape(t.Hilim)}";
                var dev = Deviation(t.Value, t.Lolim, t.Hilim);
                var verdict = ctx?.VerdictByItem.GetValueOrDefault(t.Name);
                var verdictCell = "—";
                if (verdict != null)
                {
                    var vk = Judgment.VerdictView.KindOf(verdict.Verdict);
                    var vtone = Judgment.VerdictView.ToneOf(vk, verdict.Confidence);
                    verdictCell = FeishuCardV2.Color(
                        Judgment.VerdictView.Label(vk, verdict.Confidence, verdict.AwaitingRetest, withConfidence: false),
                        Judgment.VerdictView.FeishuToneColor(vtone));
                }
                return new Dictionary<string, string>
                {
                    ["item"] = FeishuCardV2.Escape(shortName) + (code.Length > 0 ? "\n" + FeishuCardV2.Grey(code) : ""),
                    ["value"] = string.IsNullOrWhiteSpace(t.Value) ? "—" : FeishuCardV2.Red(FeishuCardV2.Escape(t.Value) + unit),
                    ["spec"] = FeishuCardV2.Grey(spec),
                    ["dev"] = dev.Length > 0 ? FeishuCardV2.Red(dev) : "—",
                    ["verdict"] = verdictCell,
                };
            }).ToList();
            elements.Add(FeishuCardV2.Table(new[]
            {
                new FeishuCardV2.Col("item", "测项"), new FeishuCardV2.Col("value", "测量值", "right", "96px"),
                new FeishuCardV2.Col("spec", "规格", "left", "96px"), new FeishuCardV2.Col("dev", "偏差", "right", "80px"),
                new FeishuCardV2.Col("verdict", "判定", "right", "110px"),
            }, rows));
            // 证据原文一行：给「为什么这么判」一句话答案（取组级最强证据）
            if (groupVerdict.TopEvidence.Length > 0)
                elements.Add(FeishuCardV2.Md(FeishuCardV2.Grey("依据：" + FeishuCardV2.Escape(groupVerdict.TopEvidence))));
        }
        else if (!string.IsNullOrWhiteSpace(r.FailReason))
            elements.Add(FeishuCardV2.Kv("失败原因", FeishuCardV2.Escape(Clip(r.FailReason, 200))));

        if (ctx != null && fails.Count > 0)
        {
            var cells = new List<(string, string)>();
            var firstWithPrior = fails.FirstOrDefault(t => ctx.PriorByItem.ContainsKey(t.Name));
            if (firstWithPrior != null)
                cells.Add(("较上一次", $"{FeishuCardV2.Escape(SplitTestName(firstWithPrior.Name).Short)} {FeishuCardV2.Escape(ctx.PriorByItem[firstWithPrior.Name])}"));
            var today = RepeatFailMonth.Lookup(ctx.TodayByItem, fails[0].Name);
            if (today > 0) cells.Add(("今天这一项", $"第 {today} 次 FAIL"));
            if (cells.Count > 0) elements.Add(FeishuCardV2.KvRow(false, cells.ToArray()));
        }

        var file = Path.GetFileName(r.XmlPath ?? "");
        elements.Add(FeishuCardV2.Note($"{Blank(r.Category, "")}{(string.IsNullOrWhiteSpace(r.Category) ? "" : " · ")}{file}　在 Argus「FAIL」页搜 SN 可看完整报告"));

        return FeishuCardV2.Root(title, "red", elements,
            subtitle: $"{station} · {model} · {Clock(r.BatchTimestamp)}",
            bannerImgKey: AppConfig.Instance.BannerImgKeyFor("red"), tags: tags);
    }

    // ───────────────────────── ② FAIL 批量 ─────────────────────────

    /// <summary>FAIL 合并卡：一个窗口内多条 FAIL 合成一张——标题直接给判断（多久内几片、集中在哪一项），
    /// 三个大数字（片数 / 时间跨度 / 涉及测项），测项表（片数比例条 + 偏离方向），每片表（时间 / SN / 失败）。</summary>
    public static object BuildFailBatchCard(IReadOnlyList<TestRecord> recs, int windowSec,
        IReadOnlyDictionary<string, Database.VerdictRow>? verdictsByPath = null)
    {
        if (recs == null || recs.Count == 0) throw new ArgumentException("批量卡至少需要 1 条记录", nameof(recs));

        var stations = Distinct(recs.Select(r => r.StationId).Where(s => !string.IsNullOrWhiteSpace(s)));
        var models = Distinct(recs.Select(r => r.Model).Where(m => !string.IsNullOrWhiteSpace(m)));
        var station = Summarize(stations, "未知机台", "台");
        var model = Summarize(models, "—", "个");

        var times = recs.Select(r => ParseTime(r.BatchTimestamp)).Where(t => t != null).Select(t => t!.Value).OrderBy(t => t).ToList();
        var span = times.Count >= 2 ? times[^1] - times[0] : TimeSpan.Zero;
        var spanText = SpanText(span);
        var range = times.Count == 0 ? "—" : times[0].ToString("HH:mm") == times[^1].ToString("HH:mm")
            ? times[0].ToString("HH:mm") : $"{times[0]:HH:mm} – {times[^1]:HH:mm}";

        // 测项聚合：同一测项在多片板上重复失败 → 片数 + 偏离方向
        var byItem = new Dictionary<string, List<FailedTest>>(StringComparer.OrdinalIgnoreCase);
        var noDetail = 0;
        foreach (var r in recs)
        {
            if (r.FailedTests.Count == 0) { noDetail++; continue; }
            foreach (var t in r.FailedTests.Where(t => !string.IsNullOrWhiteSpace(t.Name)))
            {
                if (!byItem.TryGetValue(t.Name, out var list)) byItem[t.Name] = list = new List<FailedTest>();
                list.Add(t);
            }
        }
        var ranked = byItem.OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToList();
        var top = ranked.FirstOrDefault();
        bool concentrated = top.Value is { Count: >= 2 };
        var title = concentrated
            ? $"批量 FAIL · {spanText}内 {recs.Count} 片，集中在 {SplitTestName(top.Key).Short}"
            : $"批量 FAIL · {spanText}内 {recs.Count} 片";

        var tags = new List<(string, string)>();
        if (top.Value is { Count: >= SuspectMinBoards } && span <= TimeSpan.FromMinutes(SuspectMaxMinutes))
            tags.Add(("疑似治具 / 设备问题", "red"));
        // v3.65.0 判定统计标签：批量里几片疑似机台/几片疑似产品，一眼看清这批要不要追产品
        if (verdictsByPath is { Count: > 0 })
        {
            int vm = 0, vp = 0;
            foreach (var v in verdictsByPath.Values)
            {
                var k = Judgment.VerdictView.KindOf(v.Verdict);
                if (k == Judgment.VerdictKind.Machine) vm++;
                else if (k == Judgment.VerdictKind.Product) vp++;
            }
            if (vm > 0) tags.Insert(0, ($"{vm}/{verdictsByPath.Count} 疑似机台误测", "blue"));
            if (vp > 0) tags.Insert(vm > 0 ? 1 : 0, ($"{vp}/{verdictsByPath.Count} 疑似产品不良", "red"));
        }
        if (byItem.Count > 0) tags.Add(($"{byItem.Count} 个测项", "neutral"));
        if (stations.Count > 1) tags.Add(($"{stations.Count} 台机台", "neutral"));

        var elements = new List<object>
        {
            FeishuCardV2.KvRow(true,
                ("FAIL 片数", FeishuCardV2.Red(recs.Count.ToString())),
                ("时间跨度", spanText),
                ("涉及测项", byItem.Count.ToString())),
        };

        if (ranked.Count > 0)
        {
            elements.Add(FeishuCardV2.Md(FeishuCardV2.Grey($"哪一项在批量挂（{byItem.Count} 项）")));
            int max = ranked[0].Value.Count;
            var rows = ranked.Take(BatchMaxItemsListed).Select(kv =>
            {
                var bar = Bar(kv.Value.Count, max);
                var dir = DirectionOf(kv.Value);
                return new Dictionary<string, string>
                {
                    ["item"] = FeishuCardV2.Escape(SplitTestName(kv.Key).Short),
                    ["n"] = (kv.Value.Count >= 2 ? FeishuCardV2.Red(bar) : FeishuCardV2.Grey(bar)) + $" {kv.Value.Count}",
                    ["dir"] = dir.Length == 0 ? "—" : dir == "有高有低" ? FeishuCardV2.Color(dir, "orange") : FeishuCardV2.Red(dir),
                };
            }).ToList();
            elements.Add(FeishuCardV2.Table(new[]
            {
                new FeishuCardV2.Col("item", "测项"), new FeishuCardV2.Col("n", "片数", "left", "96px"), new FeishuCardV2.Col("dir", "偏差"),
            }, rows));
            if (ranked.Count > BatchMaxItemsListed)
                elements.Add(FeishuCardV2.Md(FeishuCardV2.Grey($"另有 {ranked.Count - BatchMaxItemsListed} 项未列出")));
        }
        if (noDetail > 0)
            elements.Add(FeishuCardV2.Md(FeishuCardV2.Grey($"{noDetail} 片没有测项明细，只有汇总失败原因")));

        elements.Add(FeishuCardV2.Md(FeishuCardV2.Grey("每一片")));
        var boards = recs.Take(BatchMaxRecordsListed).Select(r =>
        {
            var verdictCell = "—";
            if (verdictsByPath != null && verdictsByPath.TryGetValue(r.XmlPath ?? "", out var bv))
            {
                var vk = Judgment.VerdictView.KindOf(bv.Verdict);
                verdictCell = FeishuCardV2.Color(
                    Judgment.VerdictView.Label(vk, bv.Confidence, bv.AwaitingRetest, withConfidence: false),
                    Judgment.VerdictView.FeishuToneColor(Judgment.VerdictView.ToneOf(vk, bv.Confidence)));
            }
            return new Dictionary<string, string>
            {
                ["time"] = Clock(r.BatchTimestamp),
                ["sn"] = FeishuCardV2.Escape(Blank(r.Sn)) + (stations.Count > 1 ? " " + FeishuCardV2.Grey(FeishuCardV2.Escape(Blank(r.StationId))) : ""),
                ["what"] = r.FailedTests.Count > 0 ? $"{r.FailedTests.Count} 项" : FeishuCardV2.Escape(Clip(r.FailReason, 20)),
                ["verdict"] = verdictCell,
            };
        }).ToList();
        elements.Add(FeishuCardV2.Table(new[]
        {
            new FeishuCardV2.Col("time", "时间", "left", "80px"), new FeishuCardV2.Col("sn", "SN"),
            new FeishuCardV2.Col("what", "失败", "right", "80px"), new FeishuCardV2.Col("verdict", "判定", "right", "110px"),
        }, boards));
        if (recs.Count > BatchMaxRecordsListed)
            elements.Add(FeishuCardV2.Md(FeishuCardV2.Grey($"另有 {recs.Count - BatchMaxRecordsListed} 片未列出")));

        elements.Add(FeishuCardV2.Note($"{windowSec} 秒内的 {recs.Count} 条 FAIL 合并成这一张，最多列 {BatchMaxItemsListed} 项、{BatchMaxRecordsListed} 片。在 Argus「FAIL」页按测项看每次测量值。"));

        return FeishuCardV2.Root(title, "red", elements,
            subtitle: $"{station} · {model} · {range}",
            bannerImgKey: AppConfig.Instance.BannerImgKeyFor("red"), tags: tags);
    }

    /// <summary>去重保序（卡面「机台/型号」列用）。</summary>
    internal static List<string> Distinct(IEnumerable<string> values)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var v in values)
        {
            var t = (v ?? "").Trim();
            if (t.Length == 0) continue;
            if (seen.Add(t)) list.Add(t);
        }
        return list;
    }

    /// <summary>把去重后的集合压成一行：≤3 个直接列名，超过则截断并补「等 N 台/个」。</summary>
    internal static string Summarize(IReadOnlyList<string> values, string fallback, string unit)
    {
        if (values == null || values.Count == 0) return fallback;
        if (values.Count <= 3) return string.Join("/", values);
        return $"{string.Join("/", values.Take(3))} 等 {values.Count} {unit}";
    }

    /// <summary>超长文本裁剪（无测项明细的老记录只能退回 fail_reason，可能很长）。</summary>
    internal static string Clip(string? s, int max)
    {
        var t = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (t.Length == 0) return "—";
        return t.Length <= max ? t : t[..max] + "…";
    }

    // ───────────────────────── ③ 待办状态变更 ─────────────────────────

    private static object BuildStatusChangeCard(MaintenanceRecord r, string fromStatus, string toStatus)
        => BuildStatusChangeCardWith(r, fromStatus, toStatus, null, DateTime.Now);

    /// <summary>「从登记到现在」：3 小时 13 分 / 2 天 4 小时 / 25 分钟。</summary>
    public static string ElapsedText(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalMinutes < 60) return $"{Math.Max(1, (int)t.TotalMinutes)} 分钟";
        if (t.TotalHours < 24) return t.Minutes == 0 ? $"{(int)t.TotalHours} 小时" : $"{(int)t.TotalHours} 小时 {t.Minutes} 分";
        return t.Hours == 0 ? $"{(int)t.TotalDays} 天" : $"{(int)t.TotalDays} 天 {t.Hours} 小时";
    }

    private static string SeverityColor(string? sev) => sev switch
    {
        "critical" => "red",
        "major" => "orange",
        _ => "neutral",
    };

    public static object BuildStatusChangeCardWith(MaintenanceRecord r, string fromStatus, string toStatus, StatusCardContext? ctx, DateTime now)
    {
        var station = Blank(r.StationId, "未知机台");
        var model = Blank(r.EquipmentModel);
        var item = Blank(r.FailItem);
        var to = MaintenanceMeta.Normalize(toStatus);
        var toZh = MaintenanceMeta.ZhOf(to);
        var fromZh = string.IsNullOrEmpty(fromStatus) ? "新登记" : MaintenanceMeta.ZhOf(fromStatus);
        bool done = to == MaintenanceMeta.DoneStatus;

        var title = done ? $"{item} 已处理完成"
            : string.IsNullOrEmpty(fromStatus) ? $"{item} 已登记为{toZh}"
            : $"{item} 转为{toZh}";

        var tags = new List<(string, string)>
        {
            (fromZh, "neutral"), ("→", "neutral"), (toZh, done ? "green" : "blue"),
        };
        if (!done) tags.Add((MaintenanceMeta.SeverityZhOf(r.Severity), SeverityColor(r.Severity)));

        var whoCell = ("负责人", FeishuCardV2.Escape(Blank(r.Resolver, "未指派")));
        var created = ParseTime(r.CreatedAt);
        var elements = new List<object>
        {
            created != null
                ? FeishuCardV2.KvRow(false, whoCell, (done ? "处理用时" : "从登记到现在", ElapsedText(now - created.Value)))
                : FeishuCardV2.KvRow(false, whoCell),
        };
        if (!string.IsNullOrWhiteSpace(r.Resolution))
            elements.Add(FeishuCardV2.Kv("处理措施", FeishuCardV2.Escape(r.Resolution.Trim())));
        if (!string.IsNullOrWhiteSpace(r.FailReason))
            elements.Add(FeishuCardV2.Kv("故障描述", FeishuCardV2.Escape(r.FailReason.Trim())));
        if (!done && ctx is { MonthFails: > 0 })
            elements.Add(FeishuCardV2.Kv("本月这一项",
                $"FAIL {ctx.MonthFails} 次" + (ctx.LastFail.Length >= 16 ? $"，最近一次 {Clock(ctx.LastFail, seconds: false)}" : "")));

        var note = $"记录 #{r.Id}";
        if (!string.IsNullOrWhiteSpace(r.EquipmentSn)) note += $"　关联 SN {r.EquipmentSn.Trim()}";
        elements.Add(FeishuCardV2.Note(note));

        var when = ParseTime(r.UpdatedAt) ?? now;
        var template = done ? "green" : "blue";
        return FeishuCardV2.Root(title, template, elements,
            subtitle: $"{station} · {model} · {when:HH:mm}",
            bannerImgKey: AppConfig.Instance.BannerImgKeyFor(template), tags: tags);
    }

    // ───────────────────────── ④ 待办超期 ─────────────────────────

    public static Task<FeishuSendOutcome> SendTodoOverdueAlert(string webhookUrl, TodoOverduePayload p)
        => PostCard(webhookUrl, BuildTodoOverdueCard(p), $"{p.StationId} 待办超期 {p.TotalOverdue}");

    /// <summary>待办超期卡：橙色，一天最多一张。标题直接给结论，表格列故障项 / 状态 / 负责人 / 已过天数。</summary>
    public static object BuildTodoOverdueCard(TodoOverduePayload p) => BuildTodoOverdueCardAt(p, DateTime.Now);

    public static object BuildTodoOverdueCardAt(TodoOverduePayload p, DateTime now)
    {
        var sevZh = MaintenanceMeta.SeverityZhOf(p.MinSeverity);
        // 门槛是「轻微」时等于不过滤严重度，标题就不写级别
        var level = p.MinSeverity is "critical" or "major" ? sevZh : "";
        var title = $"{p.TotalOverdue} 条{level}待办超过 {p.OverdueDays} 天没处理完";

        var ages = p.Items.Select(m => DaysSinceAt(m.CreatedAt, now)).ToList();
        int unassigned = p.Items.Count(m => string.IsNullOrWhiteSpace(m.Resolver));
        var tags = new List<(string, string)>();
        var known = ages.Where(a => a >= 0).ToList();
        if (known.Count > 0) tags.Add(($"最久 {known.Max()} 天", "orange"));
        if (unassigned > 0) tags.Add(($"{unassigned} 条没人负责", "neutral"));

        var rows = p.Items.Select((m, i) =>
        {
            var age = ages[i];
            var ageText = age < 0 ? "— 天" : $"{age} 天";
            return new Dictionary<string, string>
            {
                ["item"] = FeishuCardV2.Escape(Clip(m.FailItem, 30)) + "\n" + FeishuCardV2.Grey($"#{m.Id} · {MaintenanceMeta.SeverityZhOf(m.Severity)}"),
                ["status"] = MaintenanceMeta.ZhOf(MaintenanceMeta.Normalize(m.Status)),
                ["who"] = string.IsNullOrWhiteSpace(m.Resolver) ? FeishuCardV2.Grey("未指派") : FeishuCardV2.Escape(m.Resolver.Trim()),
                ["age"] = age >= 5 ? FeishuCardV2.Red(ageText) : age >= 0 ? FeishuCardV2.Color(ageText, "orange") : ageText,
            };
        }).ToList();

        var elements = new List<object>();
        if (rows.Count > 0)
            elements.Add(FeishuCardV2.Table(new[]
            {
                new FeishuCardV2.Col("item", "故障项"), new FeishuCardV2.Col("status", "状态", "left", "80px"),
                new FeishuCardV2.Col("who", "负责人", "left", "80px"), new FeishuCardV2.Col("age", "已过", "right", "80px"),
            }, rows));
        var more = p.TotalOverdue > p.Items.Count ? $"另有 {p.TotalOverdue - p.Items.Count} 条未列出。" : "";
        elements.Add(FeishuCardV2.Note($"{more}到 Argus「待办」页处理或改状态；这张卡每天最多一次，阈值：{(level.Length > 0 ? level + "且 " : "")}≥{p.OverdueDays} 天未闭环。"));

        return FeishuCardV2.Root(title, "orange", elements,
            subtitle: $"{Blank(p.StationId, "未知机台")} · {now:MM-dd HH:mm} 每日检查",
            bannerImgKey: AppConfig.Instance.BannerImgKeyFor("orange"), tags: tags);
    }

    /// <summary>创建时间距 now 的天数；不可解析返回 -1。</summary>
    private static int DaysSinceAt(string? createdAt, DateTime now)
    {
        var d = ParseTime(createdAt);
        if (d == null) return -1;
        var days = (int)(now - d.Value).TotalDays;
        return days < 0 ? 0 : days;
    }
}
