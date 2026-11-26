using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace FctAggregator.UpdaterCore;

/// <summary>
/// 更新器扫描层（v3.62.0 新增）：在共享目录里找最新的 Argus 更新包、在机台上找已安装的旧版本。
/// 纯静态/纯函数为主，不依赖 Database/AppConfig——独立更新器 exe、主程序、自测三方共用同一份源码。
/// 逻辑移植自 tools/deploy_update.ps1 的发现段，并保持同一口径。
/// </summary>
public static class UpdaterScan
{
    /// <summary>产线更新包共享目录（v3.62.1 起默认包来源）。发版后把 Releases\vX\ 里的 zip 拷进这里，
    /// 机台上的更新器不填路径直接能用。本目录在产线网上，开发机不可达属正常。</summary>
    public const string DefaultShareSource = @"\\PEU-G49-FCT1\share_folder\Argus更新套件";

    /// <summary>历史遗留 exe 名（v2.x 时代分体程序，升级时必须清理）。</summary>
    public static readonly string[] LegacyExeNames =
        { "FCT-Aggregator.exe", "FCT-FailRanker.exe", "FCT-Fetcher.exe", "FCT-TdmsViewer.exe" };

    /// <summary>一个扫描到的更新包。</summary>
    public sealed record PackageInfo(string Path, Version Version, bool IsUpdateZip)
    {
        public string FileName => System.IO.Path.GetFileName(Path);
    }

    /// <summary>解析 zip 文件名里的版本号。兼容 Argus-v3.61.0.zip / Argus-v3.61.0-update.zip /
    /// Argus v3.61 zip 等写法；两段/三段统一补成四段，保证不同写法之间可比大小。非 Argus 包返回 null。</summary>
    public static Version? ParseZipVersion(string fileName)
    {
        if (!fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return null;
        var m = Regex.Match(fileName,
            @"^Argus[-_ ]v?(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.(\d+))?([-_ ]update)?\.zip$",
            RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        int Part(int i) => m.Groups[i].Success && m.Groups[i].Value.Length > 0 ? int.Parse(m.Groups[i].Value) : 0;
        return new Version(Part(1), Part(2), Part(3), Part(4));
    }

    public static bool IsUpdateZipName(string fileName)
        => fileName.IndexOf("update", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>递归扫描目录里的全部 Argus 包，按版本降序、同版本 update 包优先排好。
    /// 跳过热升级工作目录（staging/backup/_backup_）里的副本——那些不是发布源。目录不存在返回空。</summary>
    public static List<PackageInfo> ScanPackages(string dir)
    {
        var list = new List<PackageInfo>();
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return list;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir, "Argus*.zip", SearchOption.AllDirectories); }
        catch { return list; }
        foreach (var f in files)
        {
            if (IsInternalWorkPath(f)) continue;
            var ver = ParseZipVersion(Path.GetFileName(f));
            if (ver == null) continue;
            try { if (new FileInfo(f).Length == 0) continue; } catch { continue; }
            list.Add(new PackageInfo(f, ver, IsUpdateZipName(Path.GetFileName(f))));
        }
        list.Sort((a, b) =>
        {
            int c = b.Version.CompareTo(a.Version);
            if (c != 0) return c;
            return b.IsUpdateZip.CompareTo(a.IsUpdateZip);
        });
        return list;
    }

    /// <summary>热升级/部署的中间产物目录——扫描发布源时必须排除，否则旧备份会被当成「最新包」。</summary>
    public static bool IsInternalWorkPath(string path)
    {
        var segs = path.Replace('\\', '/').Split('/');
        foreach (var s in segs)
        {
            if (s.Equals("staging", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.Equals("backup", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.StartsWith("_backup_", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>取最新包；floor 非空时只接受比它新的版本（机台当前版本），没有更新的返回 null。</summary>
    public static PackageInfo? PickNewest(IEnumerable<PackageInfo> packages, Version? floor = null)
    {
        foreach (var p in packages) // ScanPackages 已排好序：第一个过门槛的就是答案
        {
            if (floor == null || p.Version > floor) return p;
        }
        return null;
    }

    /// <summary>规范化目录路径：全路径、去尾斜杠。比较/去重统一走它。</summary>
    public static string NormalizeDir(string dir)
    {
        try { return Path.GetFullPath(dir).TrimEnd('\\', '/'); }
        catch { return dir.TrimEnd('\\', '/'); }
    }

    public static bool SameDir(string a, string b)
        => string.Equals(NormalizeDir(a), NormalizeDir(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>一个候选安装位置。</summary>
    public sealed record InstallCandidate(string Dir, string ExeName, string Version, string How, bool Running);

    /// <summary>目录看着像 Argus 安装位置：有任一时代的 exe，且有 config.json 或 data\（与 ps1 Test-ArgusDir 同口径）。</summary>
    public static bool LooksLikeInstall(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
        var hasExe = File.Exists(Path.Combine(dir, "Argus.exe")) || File.Exists(Path.Combine(dir, "FCT-Aggregator.exe"));
        if (!hasExe) return false;
        return File.Exists(Path.Combine(dir, "config.json")) || Directory.Exists(Path.Combine(dir, "data"));
    }

    /// <summary>在机台上发现安装位置：运行中进程 → 开机自启快捷方式 → 磁盘常见位置扫描。
    /// 与 deploy_update.ps1 的发现顺序一致；去重后返回。scanDrives=false 时跳过磁盘扫描（自测用）。</summary>
    public static List<InstallCandidate> DiscoverInstalls(bool scanDrives = true)
    {
        var found = new List<InstallCandidate>();
        void Add(string? dir, string how)
        {
            if (string.IsNullOrWhiteSpace(dir) || !LooksLikeInstall(dir)) return;
            var full = NormalizeDir(dir);
            if (found.Any(x => SameDir(x.Dir, full))) return;
            var exe = File.Exists(Path.Combine(full, "Argus.exe")) ? "Argus.exe" : "FCT-Aggregator.exe";
            var ver = "";
            try { ver = FileVersionInfo.GetVersionInfo(Path.Combine(full, exe)).FileVersion ?? ""; } catch { }
            var running = IsInstallRunning(full);
            found.Add(new InstallCandidate(full, exe, ver, how, running));
        }

        foreach (var p in FindArgusProcesses())
            if (!string.IsNullOrEmpty(p.ExePath))
                try { Add(Path.GetDirectoryName(p.ExePath), $"运行中进程 {p.ProcessName} (PID {p.Pid})"); } catch { }

        var lnkFiles = new List<string>();
        foreach (var sd in StartupDirs())
        {
            if (!Directory.Exists(sd)) continue;
            try { lnkFiles.AddRange(Directory.EnumerateFiles(sd, "*.lnk")); }
            catch { }
        }
        foreach (var kv in ResolveLnkTargets(lnkFiles))
        {
            try
            {
                var t = kv.Value;
                var name = Path.GetFileName(t);
                if (name.Equals("Argus.exe", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("FCT-Aggregator.exe", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("启动.bat", StringComparison.Ordinal))
                    Add(Path.GetDirectoryName(t), $"开机自启快捷方式 {Path.GetFileName(kv.Key)}");
            }
            catch { }
        }

        if (scanDrives && found.Count == 0)
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType != DriveType.Fixed) continue;
                string root;
                try { root = d.RootDirectory.FullName; if (!d.IsReady) continue; }
                catch { continue; }
                // 根目录直放 + 第一层子目录里找（Argus / FTS / FCT 各时代习惯位置），不深扫防卡死
                if (LooksLikeInstall(root)) Add(root, $"扫描 {root}");
                string[] subs;
                try { subs = Directory.GetDirectories(root); } catch { continue; }
                foreach (var sub in subs)
                {
                    try { if (LooksLikeInstall(sub)) Add(sub, $"扫描 {sub}"); } catch { }
                }
            }
            foreach (var baseDir in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     })
            {
                if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir)) continue;
                foreach (var sub in SafeDirs(baseDir))
                    try { if (LooksLikeInstall(sub)) Add(sub, $"扫描 {sub}"); } catch { }
            }
        }

        return found;
    }

    private static IEnumerable<string> SafeDirs(string dir)
    {
        try { return Directory.GetDirectories(dir); }
        catch { return Array.Empty<string>(); }
    }

    public static IEnumerable<string> StartupDirs()
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
        if (!string.IsNullOrWhiteSpace(user)) yield return user;
        if (!string.IsNullOrWhiteSpace(common) && common != user) yield return common;
    }

    /// <summary>机台上是否有任何 Argus 实例在跑（互斥体探测——dotnet 宿主也躲不掉，因为 mutex 是程序自己创建的）。</summary>
    public static bool AnyArgusRunning()
    {
        foreach (var name in new[] { @"Global\Argus_SingleInstance", "Argus_SingleInstance" })
        {
            try
            {
                using var m = Mutex.OpenExisting(name);
                return true;
            }
            catch { }
        }
        return FindArgusProcesses().Count > 0;
    }

    public sealed record ProcInfo(int Pid, string ProcessName, string ExePath);

    /// <summary>找运行中的 Argus 实例（原生 exe 形态）。dotnet 宿主形态进程名是 dotnet，
    /// 这里认不出——部署时的杀进程走 DeployEngine 的 WMI 命令行匹配。返回列表供发现层使用。</summary>
    public static List<ProcInfo> FindArgusProcesses()
    {
        var list = new List<ProcInfo>();
        foreach (var name in new[] { "Argus", "FCT-Aggregator" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    string path = "";
                    try { path = p.MainModule?.FileName ?? ""; } catch { }
                    list.Add(new ProcInfo(p.Id, name, path));
                }
            }
        }
        return list;
    }

    /// <summary>目标安装目录是否有实例在跑（原生 exe 按路径匹配）。</summary>
    public static bool IsInstallRunning(string dir)
    {
        foreach (var p in FindArgusProcesses())
        {
            if (string.IsNullOrEmpty(p.ExePath)) continue;
            try
            {
                var pd = Path.GetDirectoryName(p.ExePath);
                if (pd != null && SameDir(pd, dir)) return true;
            }
            catch { }
        }
        return false;
    }

    // ---------- .lnk 解析 ----------
    // 实测（2026-11）：Win11 上 WScript.Shell 生成的 .lnk 把目标路径拆散存在 IDList shell item 里，
    // LinkInfo 段经常没有完整路径——二进制重建不可靠。改为经 powershell 拉起 WScript.Shell COM 解析，
    // 一次调用批量解析多个文件摊薄进程开销；解析失败返回 null，调用方忽略该快捷方式。

    /// <summary>解析单个 .lnk 的目标路径（失败返回 null）。批量场景用 <see cref="ResolveLnkTargets"/>。</summary>
    public static string? ResolveLnkTarget(string lnkPath)
    {
        var map = ResolveLnkTargets(new[] { lnkPath });
        return map.TryGetValue(lnkPath, out var t) ? t : null;
    }

    /// <summary>批量解析 .lnk 目标：一个 powershell 进程解析全部，返回「输入路径 → 目标路径」字典
    /// （解析不出来的不进字典）。脚本走 -EncodedCommand（Base64）避开一切引号转义问题。</summary>
    public static Dictionary<string, string> ResolveLnkTargets(IReadOnlyList<string> lnkPaths)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (lnkPaths.Count == 0) return result;
        try
        {
            var sb = new StringBuilder();
            // 注意：PowerShell 单引号字符串里 `t 不是转义（只有双引号里才是）——2026-11 实测整个解析因此落空；
            // 制表符用 [char]9 显式拼接。$ProgressPreference 压制「首次使用模块」等进度输出的 CLIXML 噪声。
            sb.Append("$ProgressPreference='SilentlyContinue';");
            sb.Append("$w = New-Object -ComObject WScript.Shell;");
            foreach (var p in lnkPaths)
            {
                var esc = p.Replace("'", "''");
                sb.Append("$t = $w.CreateShortcut('").Append(esc).Append("').TargetPath;");
                sb.Append("if ($t) { Write-Output ('").Append(esc).Append("' + [char]9 + $t) }");
            }
            var bytes = Encoding.Unicode.GetBytes(sb.ToString());
            var psi = new ProcessStartInfo
            {
                FileName = "powershell",
                Arguments = "-NoProfile -EncodedCommand " + Convert.ToBase64String(bytes),
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc == null) return result;
            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(15000)) { try { proc.Kill(); } catch { } return result; }
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var tab = line.IndexOf('\t');
                if (tab <= 0) continue;
                var src = line[..tab];
                var target = line[(tab + 1)..].Trim();
                if (target.Length > 0) result[src] = target;
            }
        }
        catch { }
        return result;
    }
}
