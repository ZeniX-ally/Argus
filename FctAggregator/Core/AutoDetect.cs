using System.Text.RegularExpressions;

namespace FctAggregator;

/// <summary>一项自动感知结果：值 + 来源 + 证据。Value 为空表示没识别到。</summary>
public sealed record Detection(string Key, string Label, string Value, string Source, string Evidence)
{
    public bool Found => Value.Length > 0;

    public string Describe() =>
        $"{Label}: {(Found ? Value : "(未识别)")} [{Source}]" + (Evidence.Length > 0 ? $" {Evidence}" : "");
}

/// <summary>
/// 自动感知层：机台号、结果目录、TDMS 目录、FTS 程序目录统一在这里识别。
/// 规则一律是「配置里填了且有效就用配置；否则自动识别；识别不到如实报告」——
/// 识别结果只在运行期生效，**从不回写 config.json**（手工值永远是手工值，后续设置页据此区分来源）。
/// </summary>
public static class AutoDetect
{
    public const string KeyStation = "station_id";
    public const string KeyResultsRoot = "results_root";
    public const string KeyTdmsRoot = "tdms_root";
    public const string KeyFtsRoot = "fct_program_source_root";

    public const string SrcConfig = "配置";
    public const string SrcIp = "IP 表";
    public const string SrcFileName = "结果文件名";
    public const string SrcDiskScan = "磁盘扫描";
    public const string SrcIniPath = "FCT.ini 位置";
    public const string SrcNone = "未识别";

    /// <summary>各固定盘下依次尝试的结果目录相对路径（FTS 现场默认 D:\Results）。</summary>
    public static readonly string[] ResultsRootNames = { "Results", @"FTS\Results", @"Data\Results", "TestResults" };

    /// <summary>各固定盘下依次尝试的 TDMS 目录（FTS 现场默认 D:\TDMS Log，与 fetch 工具默认值一致）。</summary>
    public static readonly string[] TdmsRootNames = { "TDMS Log", "TDMS", "TDMSLog" };

    private static readonly string[] Categories = { "Online", "Offline" };

    /// <summary>
    /// 磁盘扫描的盘符来源。默认枚举本机已就绪的固定盘；自检把它换成空集合，
    /// 防止开发机上的真实 D:\Results 被测试意外扫到。
    /// </summary>
    public static Func<IEnumerable<string>> DriveRootsProvider { get; set; } = FixedDriveRoots;

    public static IEnumerable<string> FixedDriveRoots()
    {
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); } catch { yield break; }
        foreach (var d in drives)
        {
            bool ok;
            try { ok = d.DriveType == DriveType.Fixed && d.IsReady; } catch { ok = false; }
            if (ok) yield return d.RootDirectory.FullName;
        }
    }

    // ───────────────────────── 当前感知快照（供日志 / 状态栏 / 后续设置页读取） ─────────────────────────

    private static readonly object _lock = new();
    private static readonly Dictionary<string, Detection> _current = new(StringComparer.Ordinal);

    public static void Publish(Detection d)
    {
        lock (_lock) _current[d.Key] = d;
    }

    public static Detection? Get(string key)
    {
        lock (_lock) return _current.TryGetValue(key, out var d) ? d : null;
    }

    public static IReadOnlyList<Detection> Snapshot()
    {
        var order = new[] { KeyStation, KeyResultsRoot, KeyTdmsRoot, KeyFtsRoot };
        lock (_lock)
            return _current.Values
                .OrderBy(d => Array.IndexOf(order, d.Key) is var i && i < 0 ? int.MaxValue : i)
                .ToList();
    }

    public static void ResetSnapshot()
    {
        lock (_lock) _current.Clear();
    }

    // ───────────────────────── 结果目录 ─────────────────────────

    /// <summary>目录长得像 FCT 结果根：Online/Offline 下至少有一个 E+7 位数字的型号目录。</summary>
    public static bool LooksLikeResultsRoot(string dir, out int models, out DateTime latest)
    {
        models = 0;
        latest = DateTime.MinValue;
        try
        {
            if (!Directory.Exists(dir)) return false;
            foreach (var cat in Categories)
            {
                var catDir = Path.Combine(dir, cat);
                if (!Directory.Exists(catDir)) continue;
                foreach (var m in Directory.EnumerateDirectories(catDir))
                {
                    if (!StationDetector.IsValidModel(Path.GetFileName(m))) continue;
                    models++;
                    try
                    {
                        var t = Directory.GetLastWriteTime(m);
                        if (t > latest) latest = t;
                    }
                    catch { }
                }
            }
        }
        catch { return false; }
        return models > 0;
    }

    /// <summary>
    /// 结果目录：配置的目录存在就用它（即使里面暂时没有型号目录——新机台第一片还没测）；
    /// 不存在则在各固定盘按 <see cref="ResultsRootNames"/> 找「长得像结果根」的目录，多个命中取最近有写入的。
    /// </summary>
    public static Detection ResolveResultsRoot(string? configured, IEnumerable<string>? driveRoots = null)
    {
        var cfg = (configured ?? "").Trim();
        if (cfg.Length > 0 && Directory.Exists(cfg))
        {
            var evidence = LooksLikeResultsRoot(cfg, out var n, out _)
                ? $"{n} 个型号目录"
                : "目录存在，暂未见 Online/Offline 型号目录";
            return new Detection(KeyResultsRoot, "结果目录", cfg, SrcConfig, evidence);
        }

        string? best = null;
        int bestModels = 0;
        var bestTime = DateTime.MinValue;
        var tried = new List<string>();
        foreach (var drive in SafeDrives(driveRoots))
            foreach (var name in ResultsRootNames)
            {
                var p = Path.Combine(drive, name);
                tried.Add(p);
                if (!LooksLikeResultsRoot(p, out var n, out var t)) continue;
                if (best == null || t > bestTime) { best = p; bestModels = n; bestTime = t; }
            }

        var why = cfg.Length == 0 ? "配置为空" : $"配置的 {cfg} 不存在";
        if (best != null)
            return new Detection(KeyResultsRoot, "结果目录", best, SrcDiskScan, $"{why}；找到 {bestModels} 个型号目录");
        return new Detection(KeyResultsRoot, "结果目录", "", SrcNone,
            $"{why}；已试 {tried.Count} 个候选，未找到 Online/Offline 型号目录");
    }

    // ───────────────────────── 机台号 ─────────────────────────

    private static readonly Regex FileStationRe =
        new(@"(?:^|_)(FCT\d{1,2})(?=_)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>从 FTS 结果文件名取机台号：P_Fts_PEU_G49_FCT2_{SN}_... → FCT2。</summary>
    public static string? StationFromFileName(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        var m = FileStationRe.Match(Path.GetFileName(fileName));
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    /// <summary>
    /// 文件名投票：票数够、且最多的那个占比够才采信。结果目录里混有别台拷过来的文件很常见，
    /// 宁可识别不到也不要识别错——机台号决定库文件名和告警归属。
    /// </summary>
    public static Detection VoteStation(IEnumerable<string> fileNames, int minVotes = 5, double minShare = 0.8)
    {
        var votes = new Dictionary<string, int>(StringComparer.Ordinal);
        int total = 0;
        foreach (var f in fileNames)
        {
            var st = StationFromFileName(f);
            if (st == null) continue;
            total++;
            votes[st] = votes.TryGetValue(st, out var c) ? c + 1 : 1;
        }
        if (total == 0)
            return new Detection(KeyStation, "机台号", "", SrcNone, "结果文件名里没有 FCTn 字样");
        var top = votes.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First();
        var share = (double)top.Value / total;
        var tally = string.Join(" ", votes.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}×{kv.Value}"));
        if (top.Value >= minVotes && share >= minShare)
            return new Detection(KeyStation, "机台号", top.Key, SrcFileName, $"近期 {total} 个结果文件：{tally}");
        return new Detection(KeyStation, "机台号", "", SrcNone, $"近期结果文件不够一致（{tally}），不采信");
    }

    /// <summary>取最近日期目录里的结果文件名（每型号最近 2 个日期目录，总数封顶），只读文件名不读内容。</summary>
    public static List<string> RecentResultFileNames(string root, int max = 60)
    {
        var dated = new List<(string Date, string Name)>();
        try
        {
            foreach (var cat in Categories)
            {
                var catDir = Path.Combine(root, cat);
                if (!Directory.Exists(catDir)) continue;
                foreach (var modelDir in Directory.EnumerateDirectories(catDir))
                {
                    if (!StationDetector.IsValidModel(Path.GetFileName(modelDir))) continue;
                    var dates = Directory.EnumerateDirectories(modelDir)
                        .Select(Path.GetFileName)
                        .Where(n => n != null && n.Length == 8 && n.All(char.IsDigit))
                        .OrderByDescending(n => n, StringComparer.Ordinal)
                        .Take(2);
                    foreach (var date in dates)
                    {
                        int n = 0;
                        foreach (var f in Directory.EnumerateFiles(Path.Combine(modelDir, date!), "*.xml"))
                        {
                            dated.Add((date!, Path.GetFileName(f)));
                            if (++n >= max) break;
                        }
                    }
                }
            }
        }
        catch { }
        return dated
            .OrderByDescending(x => x.Date, StringComparer.Ordinal)
            .ThenByDescending(x => x.Name, StringComparer.Ordinal)
            .Take(max)
            .Select(x => x.Name)
            .ToList();
    }

    /// <summary>机台号：配置 → IP 表 → 结果文件名投票。resultsRoot 是惰性的，前两步命中就不碰磁盘。</summary>
    public static Detection ResolveStation(string? configured, Func<string?>? ipDetect, Func<string?>? resultsRoot)
    {
        var cfg = (configured ?? "").Trim();
        if (cfg.Length > 0)
            return new Detection(KeyStation, "机台号", cfg, SrcConfig, "");

        string? ip = null;
        try { ip = ipDetect?.Invoke(); } catch { }
        if (!string.IsNullOrEmpty(ip))
            return new Detection(KeyStation, "机台号", ip, SrcIp, "");

        string? root = null;
        try { root = resultsRoot?.Invoke(); } catch { }
        if (string.IsNullOrEmpty(root))
            return new Detection(KeyStation, "机台号", "", SrcNone, "IP 不在机台表里，结果目录也没找到");
        var vote = VoteStation(RecentResultFileNames(root));
        return vote.Found ? vote : vote with { Evidence = "IP 不在机台表里；" + vote.Evidence };
    }

    /// <summary>主程序 / CLI 共用：按当前配置走完整机台号识别。</summary>
    public static Detection ResolveStationFor(AppConfig cfg) =>
        ResolveStation(cfg.StationId, StationDetector.DetectStation,
            () => ResolveResultsRoot(cfg.ResultsRoot).Value);

    /// <summary>
    /// 本机库文件：有 {机台}.db 用它；没有但有 fct.db（之前没识别出机台号时建的库）就沿用 fct.db，
    /// 免得机台号一识别出来历史数据就「消失」；都没有才新建 {机台}.db。
    /// </summary>
    public static string DbFileFor(string dataDir, string? stationId)
    {
        var legacy = Path.Combine(dataDir, "fct.db");
        if (string.IsNullOrWhiteSpace(stationId)) return legacy;
        var own = Path.Combine(dataDir, stationId.Trim() + ".db");
        if (File.Exists(own)) return own;
        if (File.Exists(legacy)) return legacy;
        return own;
    }

    // ───────────────────────── TDMS 目录 ─────────────────────────

    /// <summary>TDMS 目录：配置非空就用配置；否则在各固定盘找 FTS 默认的 TDMS 目录（只识别上报，不自动开启特征采集）。</summary>
    public static Detection ResolveTdmsRoot(string? configured, IEnumerable<string>? driveRoots = null)
    {
        var cfg = (configured ?? "").Trim();
        if (cfg.Length > 0)
            return new Detection(KeyTdmsRoot, "TDMS 目录", cfg, SrcConfig,
                Directory.Exists(cfg) ? "" : "目录不存在");

        foreach (var drive in SafeDrives(driveRoots))
            foreach (var name in TdmsRootNames)
            {
                var p = Path.Combine(drive, name);
                try
                {
                    if (!Directory.Exists(p)) continue;
                    var layout = Categories.Any(c => Directory.Exists(Path.Combine(p, c)));
                    return new Detection(KeyTdmsRoot, "TDMS 目录", p, SrcDiskScan,
                        layout ? "含 Online/Offline 子目录" : "目录存在");
                }
                catch { }
            }
        return new Detection(KeyTdmsRoot, "TDMS 目录", "", SrcNone, "各盘未找到 TDMS Log 目录");
    }

    // ───────────────────────── FTS 程序目录 ─────────────────────────

    /// <summary>从 FCT.ini 路径往上找名为 FTS 的祖先目录：C:\FTS\Apps\PEU\Cfg\FCT.ini → C:\FTS。</summary>
    public static string? FtsRootFromIni(string? iniPath)
    {
        if (string.IsNullOrWhiteSpace(iniPath)) return null;
        try
        {
            var dir = new FileInfo(iniPath).Directory;
            while (dir != null)
            {
                if (string.Equals(dir.Name, "FTS", StringComparison.OrdinalIgnoreCase)) return dir.FullName;
                dir = dir.Parent;
            }
        }
        catch { }
        return null;
    }

    /// <summary>FTS 程序目录（测试程序备份的源）：配置的存在就用；否则按实际找到的 FCT.ini 位置反推。</summary>
    public static Detection ResolveFtsRoot(string? configured, string? foundIniPath)
    {
        var cfg = (configured ?? "").Trim();
        if (cfg.Length > 0 && Directory.Exists(cfg))
            return new Detection(KeyFtsRoot, "FTS 程序目录", cfg, SrcConfig, "");
        var why = cfg.Length == 0 ? "配置为空" : $"配置的 {cfg} 不存在";
        var fromIni = FtsRootFromIni(foundIniPath);
        if (fromIni != null && Directory.Exists(fromIni))
            return new Detection(KeyFtsRoot, "FTS 程序目录", fromIni, SrcIniPath, $"{why}；FCT.ini 在 {foundIniPath}");
        return new Detection(KeyFtsRoot, "FTS 程序目录", "", SrcNone, why);
    }

    private static IEnumerable<string> SafeDrives(IEnumerable<string>? driveRoots)
    {
        IEnumerable<string> src;
        try { src = (driveRoots ?? DriveRootsProvider()).ToList(); }
        catch { src = Array.Empty<string>(); }
        return src;
    }
}
