using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FctAggregator;

// 阶段3A：每个配置属性以 [JsonPropertyName] 显式声明写盘键名（唯一权威来源），
// Save 由特性驱动序列化 + ConfigMerge.MergeSelfWrite 保未知键合并，消灭 Load/Save/known-keys 三处手写同步。
// 注意键名非机械蛇形：AnalyzeFailItemRetentionDays → analyze_failitem_retention_days（failitem 不拆）。
// 改键名 = 现场配置静默复位，selftest 有键名快照断言防回流。
public class AppConfig
{
    [JsonPropertyName("station_id")] public string StationId { get; set; } = "";
    [JsonPropertyName("results_root")] public string ResultsRoot { get; set; } = @"D:\Results";
    [JsonPropertyName("fct_ini_path")] public string FctIniPath { get; set; } = @"C:\FTS\Apps\PEU\Cfg\FCT.ini";
    [JsonPropertyName("webhook_url")] public string WebhookUrl { get; set; } = "";
    [JsonPropertyName("skip_historical_scan")] public bool SkipHistoricalScan { get; set; } = false;
    [JsonPropertyName("log_level")] public string LogLevel { get; set; } = "INFO";
    [JsonPropertyName("desktop_notify")] public bool DesktopNotify { get; set; } = true;
    [JsonPropertyName("notify_min_interval_sec")] public int NotifyMinIntervalSec { get; set; } = 15;
    [JsonPropertyName("todo_scan_days")] public int TodoScanDays { get; set; } = 30;
    /// <summary>待办自动关闭：未确认待办连续 N 天没有新发 FAIL 自动转「已完成」（复发自动重开，v3.66.0）。
    /// 0 = 关闭自动关闭。范围 0~90。</summary>
    [JsonPropertyName("todo_auto_close_quiet_days")] public int TodoAutoCloseQuietDays { get; set; } = 7;
    [JsonPropertyName("feishu_banner_img_key")] public string FeishuBannerImgKey { get; set; } = "";
    /// <summary>按抬头颜色覆盖头图。留空则回退 <see cref="FeishuBannerImgKey"/>。</summary>
    [JsonPropertyName("feishu_banner_img_key_red")] public string FeishuBannerImgKeyRed { get; set; } = "";
    [JsonPropertyName("feishu_banner_img_key_orange")] public string FeishuBannerImgKeyOrange { get; set; } = "";
    [JsonPropertyName("feishu_banner_img_key_blue")] public string FeishuBannerImgKeyBlue { get; set; } = "";
    [JsonPropertyName("feishu_banner_img_key_green")] public string FeishuBannerImgKeyGreen { get; set; } = "";
    [JsonPropertyName("feishu_banner_img_key_yellow")] public string FeishuBannerImgKeyYellow { get; set; } = "";
    /// <summary>FAIL 告警合并：窗口内多条 FAIL 合成一张卡（治批量不良刷屏）。关闭则每条立即单独推送。</summary>
    [JsonPropertyName("feishu_fail_merge_enabled")] public bool FeishuFailMergeEnabled { get; set; } = true;
    /// <summary>合并窗口（秒）：从第一条 FAIL 入队起算的固定窗口，不因后续入队顺延。范围 10~3600。</summary>
    [JsonPropertyName("feishu_fail_merge_window_sec")] public int FeishuFailMergeWindowSec { get; set; } = 60;
    /// <summary>攒满多少条 FAIL 立即冲刷（不等窗口）。范围 1~200。</summary>
    [JsonPropertyName("feishu_fail_merge_max")] public int FeishuFailMergeMax { get; set; } = 20;
    /// <summary>待办超期未闭环告警（每天最多一张汇总卡）。</summary>
    [JsonPropertyName("feishu_todo_overdue_enabled")] public bool FeishuTodoOverdueEnabled { get; set; } = true;
    /// <summary>待办超期判定天数（未完成态停留 ≥N 天）。</summary>
    [JsonPropertyName("feishu_todo_overdue_days")] public int FeishuTodoOverdueDays { get; set; } = 3;
    /// <summary>待办超期告警的严重度门槛：critical / major / minor（含及以上）。</summary>
    [JsonPropertyName("feishu_todo_overdue_min_severity")] public string FeishuTodoOverdueMinSeverity { get; set; } = "critical";
    [JsonPropertyName("todo_spec_merge")] public bool TodoSpecMerge { get; set; } = true;
    [JsonPropertyName("parsers_path")] public string ParsersPath { get; set; } = "parsers.json";
    [JsonPropertyName("db_maintenance_hour")] public int DbMaintenanceHour { get; set; } = 3;
    /// <summary>自动存储优化（轻量巡检 + 凌晨深度清理/压缩）。</summary>
    [JsonPropertyName("db_storage_auto_optimize")] public bool DbStorageAutoOptimize { get; set; } = true;
    /// <summary>轻量巡检间隔（小时）：WAL 合并 + 过期日志清理 + 健康评分。</summary>
    [JsonPropertyName("db_storage_monitor_hours")] public int DbStorageMonitorHours { get; set; } = 4;
    /// <summary>库文件超过该大小（MB）或空洞率高时触发 VACUUM。</summary>
    [JsonPropertyName("db_vacuum_threshold_mb")] public int DbVacuumThresholdMb { get; set; } = 500;
    /// <summary>parse_failure_log 保留天数。</summary>
    [JsonPropertyName("db_parse_failure_retention_days")] public int DbParseFailureRetentionDays { get; set; } = 30;

    /// <summary>FCT 测试程序根目录（默认 C:\FTS）。</summary>
    [JsonPropertyName("fct_program_source_root")] public string FctProgramSourceRoot { get; set; } = @"C:\FTS";
    /// <summary>测试程序压缩包输出目录（默认 D:\backup）。</summary>
    [JsonPropertyName("fct_program_backup_dir")] public string FctProgramBackupDir { get; set; } = @"D:\backup";
    [JsonPropertyName("fct_program_backup_enabled")] public bool FctProgramBackupEnabled { get; set; } = true;
    /// <summary>磁盘上保留的 zip 份数（数据库记录永久保留）。</summary>
    [JsonPropertyName("fct_program_backup_keep")] public int FctProgramBackupKeep { get; set; } = 10;

    [JsonPropertyName("update_dir")] public string UpdateDir { get; set; } = "data/updates";
    /// <summary>只读更新源（共享文件夹/UNC 盘）。空 = v3.64.0 起默认产线共享（UpdaterScan.DefaultShareSource），
    /// 存量机台升级后自动接入共享热更；非空用配的值。本机 update_dir 恒为兜底扫描源，暂存/备份仍落本机。
    /// 想彻底关闭自动更新用 auto_update=false（总开关），不要靠清空本键。</summary>
    [JsonPropertyName("update_source")] public string UpdateSource { get; set; } = "";
    [JsonPropertyName("auto_update")] public bool AutoUpdate { get; set; } = true;

    [JsonPropertyName("learn_baseline_enabled")] public bool LearnBaselineEnabled { get; set; } = false;
    [JsonPropertyName("learn_resource_sampling_enabled")] public bool LearnResourceSamplingEnabled { get; set; } = false;
    [JsonPropertyName("learn_priority_enabled")] public bool LearnPriorityEnabled { get; set; } = false;
    [JsonPropertyName("learn_fail_merge_enabled")] public bool LearnFailMergeEnabled { get; set; } = false;
    [JsonPropertyName("learn_fail_merge_level")] public string LearnFailMergeLevel { get; set; } = "signal";
    [JsonPropertyName("learn_baseline_window_days")] public int LearnBaselineWindowDays { get; set; } = 7;
    [JsonPropertyName("learn_baseline_sigma")] public double LearnBaselineSigma { get; set; } = 3.0;
    [JsonPropertyName("learn_baseline_min_samples")] public int LearnBaselineMinSamples { get; set; } = 30;
    [JsonPropertyName("learn_normal_enabled")] public bool LearnNormalEnabled { get; set; } = true;
    [JsonPropertyName("learn_normal_min_samples")] public int LearnNormalMinSamples { get; set; } = 30;
    [JsonPropertyName("learn_normal_stale_days")] public int LearnNormalStaleDays { get; set; } = 14;
    [JsonPropertyName("learn_normal_vote_signals")] public int LearnNormalVoteSignals { get; set; } = 3;
    [JsonPropertyName("learn_normal_event_score")] public int LearnNormalEventScore { get; set; } = 75;
    [JsonPropertyName("learn_normal_max_events_per_day")] public int LearnNormalMaxEventsPerDay { get; set; } = 10;
    [JsonPropertyName("learn_group_alert_min")] public int LearnGroupAlertMin { get; set; } = 3;
    [JsonPropertyName("learn_resource_retention_days")] public int LearnResourceRetentionDays { get; set; } = 14;

    // 规格06 多元深分析（analyze_*）
    [JsonPropertyName("analyze_collect_pass")] public bool AnalyzeCollectPass { get; set; } = true;
    [JsonPropertyName("analyze_max_file_kb")] public int AnalyzeMaxFileKb { get; set; } = 2048;
    [JsonPropertyName("analyze_max_tests_per_file")] public int AnalyzeMaxTestsPerFile { get; set; } = 1000;
    [JsonPropertyName("analyze_drift_enabled")] public bool AnalyzeDriftEnabled { get; set; } = false;
    [JsonPropertyName("analyze_cpk_enabled")] public bool AnalyzeCpkEnabled { get; set; } = false;
    [JsonPropertyName("analyze_window_days")] public int AnalyzeWindowDays { get; set; } = 7;
    [JsonPropertyName("analyze_min_samples")] public int AnalyzeMinSamples { get; set; } = 30;
    [JsonPropertyName("analyze_drift_sigma")] public double AnalyzeDriftSigma { get; set; } = 3.0;
    [JsonPropertyName("analyze_drift_warn_ratio")] public double AnalyzeDriftWarnRatio { get; set; } = 1.0;
    [JsonPropertyName("analyze_measure_retention_days")] public int AnalyzeMeasureRetentionDays { get; set; } = 90;
    [JsonPropertyName("analyze_failitem_retention_days")] public int AnalyzeFailItemRetentionDays { get; set; } = 90;
    [JsonPropertyName("analyze_tdms_enabled")] public bool AnalyzeTdmsEnabled { get; set; } = true;
    [JsonPropertyName("tdms_root")] public string TdmsRoot { get; set; } = "";
    [JsonPropertyName("analyze_tdms_max_kb")] public int AnalyzeTdmsMaxKb { get; set; } = 65536;
    [JsonPropertyName("analyze_tdms_max_channels")] public int AnalyzeTdmsMaxChannels { get; set; } = 400;
    [JsonPropertyName("analyze_fail_attr_enabled")] public bool AnalyzeFailAttrEnabled { get; set; } = true;
    [JsonPropertyName("analyze_fixture_enabled")] public bool AnalyzeFixtureEnabled { get; set; } = false;
    [JsonPropertyName("analyze_attr_min_bucket")] public int AnalyzeAttrMinBucket { get; set; } = 20;
    [JsonPropertyName("analyze_attr_dev_ratio")] public double AnalyzeAttrDevRatio { get; set; } = 1.5;
    [JsonPropertyName("analyze_effect_d")] public double AnalyzeEffectD { get; set; } = 0.8;

    // v3.63.0 判责内核（judge_*）
    [JsonPropertyName("judge_enabled")] public bool JudgeEnabled { get; set; } = true;
    /// <summary>判责权重覆盖 JSON（{"E1":4.0} 形态）；空 = 内置表。现场调权不发改版。</summary>
    [JsonPropertyName("judge_weights")] public string JudgeWeights { get; set; } = "";

    private static AppConfig? _instance;
    public const string FallbackWebhookUrl = "";

    public static AppConfig Instance => _instance ??= Load();

    /// <summary>飞书头图：该颜色有 key 就用它，否则用 <see cref="FeishuBannerImgKey"/>。都空则这张卡不带头图。</summary>
    public string BannerImgKeyFor(string? template)
    {
        var specific = template switch
        {
            "red" => FeishuBannerImgKeyRed,
            "orange" => FeishuBannerImgKeyOrange,
            "blue" => FeishuBannerImgKeyBlue,
            "green" => FeishuBannerImgKeyGreen,
            "yellow" => FeishuBannerImgKeyYellow,
            _ => null,
        };
        if (!string.IsNullOrWhiteSpace(specific)) return specific.Trim();
        return (FeishuBannerImgKey ?? "").Trim();
    }

    public static string BaseDir =>
        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

    /// <summary>安全读取字符串键：JSON 值不是字符串（如数字/布尔）时返回 null（保留该键默认值），
    /// 避免单个键类型错误抛异常导致整份配置静默回落默认。</summary>
    private static string? GetStringSafe(JsonElement v)
        => v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static AppConfig Load(bool allowBackupRestore = true)
    {
        var path = Path.Combine(BaseDir, "config.json");
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var cfg = new AppConfig();
                if (root.TryGetProperty("station_id", out var v)) cfg.StationId = GetStringSafe(v) ?? "";
                if (root.TryGetProperty("results_root", out v)) cfg.ResultsRoot = GetStringSafe(v) ?? cfg.ResultsRoot;
                if (root.TryGetProperty("fct_ini_path", out v)) cfg.FctIniPath = GetStringSafe(v) ?? cfg.FctIniPath;
                // 审计修复：URL 型键里唯一没做 Trim 的——前后带空格/换行（复制粘贴）时前缀校验失败，
                // 被判 Skipped 又算"已推送"，FAIL 告警永久丢失而界面仍显示"已配置"。
                if (root.TryGetProperty("webhook_url", out v)) cfg.WebhookUrl = (GetStringSafe(v) ?? "").Trim();
                if (root.TryGetProperty("skip_historical_scan", out v)) cfg.SkipHistoricalScan = v.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("log_level", out v)) cfg.LogLevel = GetStringSafe(v) ?? "INFO";
                if (root.TryGetProperty("desktop_notify", out v)) cfg.DesktopNotify = v.ValueKind != JsonValueKind.False;
                if (root.TryGetProperty("notify_min_interval_sec", out v) &&
                    v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var sec) && sec >= 0)
                    cfg.NotifyMinIntervalSec = sec;
                if (root.TryGetProperty("todo_scan_days", out v) &&
                    v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var days) && days >= 1)
                    cfg.TodoScanDays = days;
                if (root.TryGetProperty("todo_auto_close_quiet_days", out v) &&
                    v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var qd) && qd >= 0 && qd <= 90)
                    cfg.TodoAutoCloseQuietDays = qd;
                if (root.TryGetProperty("feishu_banner_img_key", out v)) cfg.FeishuBannerImgKey = (GetStringSafe(v) ?? "").Trim();
                if (root.TryGetProperty("feishu_banner_img_key_red", out v)) cfg.FeishuBannerImgKeyRed = (GetStringSafe(v) ?? "").Trim();
                if (root.TryGetProperty("feishu_banner_img_key_orange", out v)) cfg.FeishuBannerImgKeyOrange = (GetStringSafe(v) ?? "").Trim();
                if (root.TryGetProperty("feishu_banner_img_key_blue", out v)) cfg.FeishuBannerImgKeyBlue = (GetStringSafe(v) ?? "").Trim();
                if (root.TryGetProperty("feishu_banner_img_key_green", out v)) cfg.FeishuBannerImgKeyGreen = (GetStringSafe(v) ?? "").Trim();
                if (root.TryGetProperty("feishu_banner_img_key_yellow", out v)) cfg.FeishuBannerImgKeyYellow = (GetStringSafe(v) ?? "").Trim();
                if (root.TryGetProperty("feishu_fail_merge_enabled", out v))
                    cfg.FeishuFailMergeEnabled = v.ValueKind != JsonValueKind.False;
                if (root.TryGetProperty("feishu_fail_merge_window_sec", out v) &&
                    v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var fmw) && fmw >= 10 && fmw <= 3600)
                    cfg.FeishuFailMergeWindowSec = fmw;
                if (root.TryGetProperty("feishu_fail_merge_max", out v) &&
                    v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var fmm) && fmm >= 1 && fmm <= 200)
                    cfg.FeishuFailMergeMax = fmm;
                if (root.TryGetProperty("feishu_todo_overdue_enabled", out v))
                    cfg.FeishuTodoOverdueEnabled = v.ValueKind != JsonValueKind.False;
                if (root.TryGetProperty("feishu_todo_overdue_days", out v) &&
                    v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var tod) && tod >= 1)
                    cfg.FeishuTodoOverdueDays = tod;
                if (root.TryGetProperty("feishu_todo_overdue_min_severity", out v) && v.ValueKind == JsonValueKind.String)
                {
                    var sev = (GetStringSafe(v) ?? "critical").Trim().ToLowerInvariant();
                    if (sev is "critical" or "major" or "minor") cfg.FeishuTodoOverdueMinSeverity = sev;
                }
                if (root.TryGetProperty("parsers_path", out v) && v.ValueKind == JsonValueKind.String)
                    cfg.ParsersPath = GetStringSafe(v) ?? "parsers.json";
                if (root.TryGetProperty("todo_spec_merge", out v) &&
                    (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
                    cfg.TodoSpecMerge = v.GetBoolean();
                if (root.TryGetProperty("db_maintenance_hour", out v) &&
                    v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var mh) && mh >= 0 && mh <= 23)
                    cfg.DbMaintenanceHour = mh;
                if (root.TryGetProperty("db_storage_auto_optimize", out v))
                    cfg.DbStorageAutoOptimize = v.ValueKind != JsonValueKind.False;
                if (root.TryGetProperty("db_storage_monitor_hours", out v) &&
                    v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var smh) && smh >= 1 && smh <= 24)
                    cfg.DbStorageMonitorHours = smh;
                if (root.TryGetProperty("db_vacuum_threshold_mb", out v) &&
                    v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var vtm) && vtm >= 100)
                    cfg.DbVacuumThresholdMb = vtm;
                if (root.TryGetProperty("db_parse_failure_retention_days", out v) &&
                    v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var pfr) && pfr >= 7)
                    cfg.DbParseFailureRetentionDays = pfr;
                if (root.TryGetProperty("fct_program_source_root", out v) && v.ValueKind == JsonValueKind.String)
                    cfg.FctProgramSourceRoot = (GetStringSafe(v) ?? cfg.FctProgramSourceRoot).Trim();
                if (root.TryGetProperty("fct_program_backup_dir", out v) && v.ValueKind == JsonValueKind.String)
                    cfg.FctProgramBackupDir = (GetStringSafe(v) ?? cfg.FctProgramBackupDir).Trim();
                if (root.TryGetProperty("fct_program_backup_enabled", out v))
                    cfg.FctProgramBackupEnabled = v.ValueKind != JsonValueKind.False;
                if (root.TryGetProperty("fct_program_backup_keep", out v) &&
                    v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var fpk) && fpk >= 1)
                    cfg.FctProgramBackupKeep = fpk;
                if (root.TryGetProperty("auto_update", out v)) cfg.AutoUpdate = v.ValueKind != JsonValueKind.False;
                if (root.TryGetProperty("update_source", out v)) cfg.UpdateSource = (GetStringSafe(v) ?? "").Trim();
                if (root.TryGetProperty("update_dir", out v) && v.ValueKind == JsonValueKind.String)
                    cfg.UpdateDir = (GetStringSafe(v) ?? cfg.UpdateDir).Trim();
                if (root.TryGetProperty("learn_baseline_enabled", out v)) cfg.LearnBaselineEnabled = v.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("learn_resource_sampling_enabled", out v)) cfg.LearnResourceSamplingEnabled = v.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("learn_priority_enabled", out v)) cfg.LearnPriorityEnabled = v.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("learn_fail_merge_enabled", out v)) cfg.LearnFailMergeEnabled = v.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("learn_fail_merge_level", out v) && v.ValueKind == JsonValueKind.String)
                {
                    var lvl = (GetStringSafe(v) ?? "signal").Trim().ToLowerInvariant();
                    if (lvl == "off" || lvl == "signal" || lvl == "section") cfg.LearnFailMergeLevel = lvl;
                }
                if (root.TryGetProperty("learn_baseline_window_days", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var lbw) && lbw >= 1) cfg.LearnBaselineWindowDays = lbw;
                if (root.TryGetProperty("learn_baseline_sigma", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var lbs) && lbs > 0) cfg.LearnBaselineSigma = lbs;
                if (root.TryGetProperty("learn_baseline_min_samples", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var lbm) && lbm >= 1) cfg.LearnBaselineMinSamples = lbm;
                if (root.TryGetProperty("learn_normal_enabled", out v)) cfg.LearnNormalEnabled = v.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("learn_normal_min_samples", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var lnm) && lnm >= 1) cfg.LearnNormalMinSamples = lnm;
                if (root.TryGetProperty("learn_normal_stale_days", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var lns) && lns >= 1) cfg.LearnNormalStaleDays = lns;
                if (root.TryGetProperty("learn_normal_vote_signals", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var lnv) && lnv >= 1) cfg.LearnNormalVoteSignals = lnv;
                if (root.TryGetProperty("learn_normal_event_score", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var lne) && lne >= 1) cfg.LearnNormalEventScore = Math.Min(100, lne);
                if (root.TryGetProperty("learn_normal_max_events_per_day", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var lnx) && lnx >= 1) cfg.LearnNormalMaxEventsPerDay = lnx;
                if (root.TryGetProperty("learn_group_alert_min", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var lga) && lga >= 1) cfg.LearnGroupAlertMin = lga;
                if (root.TryGetProperty("learn_resource_retention_days", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var lrr) && lrr >= 1) cfg.LearnResourceRetentionDays = lrr;
                if (root.TryGetProperty("analyze_collect_pass", out v)) cfg.AnalyzeCollectPass = v.ValueKind != JsonValueKind.False;
                if (root.TryGetProperty("analyze_max_file_kb", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var amf) && amf >= 1) cfg.AnalyzeMaxFileKb = amf;
                if (root.TryGetProperty("analyze_max_tests_per_file", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var amt) && amt >= 1) cfg.AnalyzeMaxTestsPerFile = amt;
                if (root.TryGetProperty("analyze_drift_enabled", out v)) cfg.AnalyzeDriftEnabled = v.ValueKind != JsonValueKind.False;
                if (root.TryGetProperty("analyze_cpk_enabled", out v)) cfg.AnalyzeCpkEnabled = v.ValueKind != JsonValueKind.False;
                if (root.TryGetProperty("analyze_window_days", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var awd) && awd >= 1) cfg.AnalyzeWindowDays = awd;
                if (root.TryGetProperty("analyze_min_samples", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var ams) && ams >= 2) cfg.AnalyzeMinSamples = ams; // 审计 M6：下限收紧为 2（单样本 σ 无意义）
                if (root.TryGetProperty("analyze_drift_sigma", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var ads) && ads > 0) cfg.AnalyzeDriftSigma = ads;
                if (root.TryGetProperty("analyze_drift_warn_ratio", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var awr) && awr > 0) cfg.AnalyzeDriftWarnRatio = awr;
                if (root.TryGetProperty("analyze_measure_retention_days", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var amr) && amr >= 1) cfg.AnalyzeMeasureRetentionDays = amr;
                if (root.TryGetProperty("analyze_failitem_retention_days", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var afi) && afi >= 1) cfg.AnalyzeFailItemRetentionDays = afi;
                if (root.TryGetProperty("analyze_tdms_enabled", out v)) cfg.AnalyzeTdmsEnabled = v.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("tdms_root", out v)) cfg.TdmsRoot = (GetStringSafe(v) ?? "").Trim();
                if (root.TryGetProperty("analyze_tdms_max_kb", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var atk) && atk >= 1) cfg.AnalyzeTdmsMaxKb = atk;
                if (root.TryGetProperty("analyze_tdms_max_channels", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var atc) && atc >= 1) cfg.AnalyzeTdmsMaxChannels = atc;
                if (root.TryGetProperty("analyze_fail_attr_enabled", out v)) cfg.AnalyzeFailAttrEnabled = v.ValueKind != JsonValueKind.False;
                if (root.TryGetProperty("analyze_fixture_enabled", out v)) cfg.AnalyzeFixtureEnabled = v.ValueKind != JsonValueKind.False;
                if (root.TryGetProperty("analyze_attr_min_bucket", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var aam) && aam >= 1) cfg.AnalyzeAttrMinBucket = aam;
                if (root.TryGetProperty("analyze_attr_dev_ratio", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var aad) && aad > 0) cfg.AnalyzeAttrDevRatio = aad;
                if (root.TryGetProperty("analyze_effect_d", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var aed) && aed > 0) cfg.AnalyzeEffectD = aed;
                if (root.TryGetProperty("judge_enabled", out v)) cfg.JudgeEnabled = v.ValueKind != JsonValueKind.False;
                if (root.TryGetProperty("judge_weights", out v) && v.ValueKind == JsonValueKind.String) cfg.JudgeWeights = (GetStringSafe(v) ?? "").Trim();
                return cfg;
            }
            else
            {
                Logger.Warning($"config.json 未找到(使用默认配置): {path}");
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"加载 config.json 失败: {ex.Message}");
            // 审计 D2：config.json 损坏时尝试从最近备份恢复一次，避免现场配置静默丢失且无回退
            if (allowBackupRestore)
            {
                try
                {
                    var latest = ListBackups(1).FirstOrDefault();
                    if (latest != null && File.Exists(latest))
                    {
                        File.Copy(latest, path, overwrite: true);
                        Logger.Warning($"[配置] 已从最近备份恢复: {Path.GetFileName(latest)}，重新加载");
                        return Load(false);
                    }
                }
                catch (Exception rex) { Logger.Error($"[配置] 备份恢复失败: {rex.Message}"); }
            }
        }
        return new AppConfig();
    }

    /// <summary>把 loaded 的字段拷到 this，保持对象引用不变（Engine/MainForm 持 Instance）。</summary>
    public void CopyFrom(AppConfig src)
    {
        if (src == null || ReferenceEquals(src, this)) return;
        foreach (var p in typeof(AppConfig).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (!p.CanRead || !p.CanWrite) continue;
            p.SetValue(this, p.GetValue(src));
        }
    }

    /// <summary>热加载：读盘后原地写入 Instance，不 new 掉 Engine 手里的引用。</summary>
    public static bool ReloadFromDisk()
    {
        try
        {
            // 审计：Load() 内部把所有异常吞掉后 return new AppConfig()（全默认值），
            // ReloadFromDisk 无法区分"读失败"和"读成功"——任何一次瞬时读取失败
            // （文件被占用 / 磁盘抖动 / 读到半份写入）都会把运行中的 station_id / results_root /
            // webhook_url / 全部开关静默复位。这里先做一次显式预校验，不通过就保持旧值。
            var path = Path.Combine(BaseDir, "config.json");
            if (!File.Exists(path))
            {
                Logger.Warning("[配置] 热加载跳过：config.json 不存在（保持当前值）");
                return false;
            }
            try
            {
                using var probe = JsonDocument.Parse(File.ReadAllText(path));
                if (probe.RootElement.ValueKind != JsonValueKind.Object)
                    throw new JsonException("根节点不是 JSON 对象");
            }
            catch (Exception vex)
            {
                Logger.Warning($"[配置] 热加载跳过：config.json 不可读或非法 JSON（保持当前值）: {vex.Message}");
                return false;
            }

            var loaded = Load(false);
            Instance.CopyFrom(loaded);
            try { Logger.SetLevel(Instance.LogLevel); } catch { }
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warning($"[配置] 热加载失败，保持旧值: {ex.Message}");
            return false;
        }
    }

    public bool Save()
    {
        var path = Path.Combine(BaseDir, "config.json");
        try
        {
            if (File.Exists(path))
            {
                var bakDir = Path.Combine(BaseDir, "data", "config_backups");
                Directory.CreateDirectory(bakDir);
                var bak = Path.Combine(bakDir, $"config_backup_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}.json");
                File.Copy(path, bak);
                var olds = Directory.GetFiles(bakDir, "config_backup_*.json").OrderByDescending(f=>f).ToList();
                foreach (var f2 in olds.Skip(20)) try{ File.Delete(f2);}catch{}
            }
        } catch {}
        try
        {
            // 阶段3A：特性驱动序列化 + 共享底层保未知键合并，消灭 Load/Save/known-keys 三处手写同步。
            // 键名唯一权威来源 = 各属性上的 [JsonPropertyName]；未知键（Fetcher 独有键/auto_start/fts 等）原样保留。
            JsonObject? existing = null;
            if (File.Exists(path))
            {
                var node = JsonNode.Parse(File.ReadAllText(path));
                if (node is JsonObject obj) existing = obj;
                else if (node != null)
                    throw new JsonException("config.json 根节点不是 JSON 对象，拒绝覆写");
            }
            var mine = JsonSerializer.SerializeToNode(this) as JsonObject
                ?? throw new JsonException("AppConfig 序列化结果不是 JSON 对象");
            var merged = ConfigMerge.MergeSelfWrite(existing, mine);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, merged.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error($"保存 config.json 失败: {ex.Message}");
            return false;
        }

    }

    public static List<string> ListBackups(int take = 20)
    {
        try
        {
            var dir = Path.Combine(BaseDir, "data", "config_backups");
            if (!Directory.Exists(dir)) return new List<string>();
            return Directory.GetFiles(dir, "config_backup_*.json").OrderByDescending(f=>f).Take(take).ToList();
        } catch { return new List<string>(); }
    }

    public static bool Rollback(string? backupPath = null)
    {
        try
        {
            var dir = Path.Combine(BaseDir, "data", "config_backups");
            if (string.IsNullOrEmpty(backupPath))
                backupPath = Directory.GetFiles(dir, "config_backup_*.json").OrderByDescending(f=>f).FirstOrDefault();
            else
            {
                // 安全加固（审计 C3）：回滚源只允许来自 config_backups 内——一律按文件名重建路径，
                // 拦截绝对路径与 ..\ 穿越属性，防止把服务器上任意可读文件覆写为 config.json
                backupPath = Path.Combine(dir, Path.GetFileName(backupPath));
            }
            if (string.IsNullOrEmpty(backupPath) || !File.Exists(backupPath)) return false;
            var dest = Path.Combine(BaseDir, "config.json");
            File.Copy(backupPath, dest, overwrite:true);
            _instance = null;
            Logger.Info($"[配置] 已回滚到 {Path.GetFileName(backupPath)}");
            return true;
        } catch (Exception ex) { Logger.Error($"[配置] 回滚失败: {ex.Message}"); return false; }
    }
}
