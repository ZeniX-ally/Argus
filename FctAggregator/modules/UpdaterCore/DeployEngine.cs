using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace FctAggregator.UpdaterCore;

/// <summary>
/// 更新器部署引擎（v3.62.0 新增）：把任意版本的 Argus 安装一步到位升到 zip 包版本。
/// 逻辑移植自 tools/deploy_update.ps1（同源同口径），但面向独立 exe：
/// 部署者自身不在被部署目录内运行（进程锁问题天然不存在）、全部步骤 C# 原生实现。
/// 步骤：校验包 → 定位安装 → 停进程 → 备份（程序文件 + config + 数据库）→ 换装 → 合并 config →
/// 清旧时代残留 → SHA256/版本双校验 → 冒烟启动。任何一步失败给出明确回滚命令。
/// </summary>
public sealed class DeployEngine
{
    public sealed class Options
    {
        public string ZipPath = "";
        public string TargetDir = "";
        /// <summary>true 时只输出计划不动文件（演练）。</summary>
        public bool DryRun;
        /// <summary>跳过 data 下 *.db 的备份（库大、机器慢时用）。</summary>
        public bool SkipDbBackup;
        /// <summary>部署完成后不冒烟启动程序。</summary>
        public bool NoStart;
        /// <summary>清理旧时代 exe/自启残留。默认 true。</summary>
        public bool CleanupLegacy = true;
        /// <summary>包内同名文件不覆盖 ArgusUpdater.exe 自己（自更新防护——运行中的更新器无法覆盖自身，跳过即可）。</summary>
        public string? RunningUpdaterPath;
    }

    public sealed class Result
    {
        public bool Success;
        public int Warnings;
        public string BackupDir = "";
        public string OldVersion = "";
        public string NewVersion = "";
        public int CopiedFiles;
        public bool SmokeStarted;
        public readonly List<string> Lines = new();
    }

    private readonly Result _r = new();
    private readonly Action<string, string> _log;

    /// <summary>log 回调：(level, message)，level ∈ info/ok/warn/err/head。</summary>
    public DeployEngine(Action<string, string>? log = null)
    {
        _log = log ?? ((level, msg) => { });
    }

    public Result LastResult => _r;

    private void Log(string level, string msg)
    {
        if (level == "warn") _r.Warnings++;
        _r.Lines.Add($"[{level}] {msg}");
        _log(level, msg);
    }

    private void Head(string t) => Log("head", t);
    private void Ok(string m) => Log("ok", m);
    private void Info(string m) => Log("info", m);
    private void Warn(string m) => Log("warn", m);

    // ---------- 主流程 ----------

    public Result Deploy(Options opt)
    {
        _r.Success = false;
        string stage = "";
        try
        {
            Head("1. 校验更新包");
            if (string.IsNullOrWhiteSpace(opt.ZipPath) || !File.Exists(opt.ZipPath))
                throw new InvalidOperationException($"更新包不存在: {opt.ZipPath}");
            var zip = Path.GetFullPath(opt.ZipPath);
            Info($"包文件: {zip}（{new FileInfo(zip).Length / 1024} KB）");
            Info($"SHA256: {Sha256(zip)}");

            stage = Path.Combine(Path.GetTempPath(), "argus_upd_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(stage);
            try
            {
                ZipFile.ExtractToDirectory(zip, stage);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"解压失败: {ex.Message}");
            }
            if (!File.Exists(Path.Combine(stage, "Argus.exe")))
                throw new InvalidOperationException("包内没有 Argus.exe，这不是 Argus 的更新包");
            var newVer = ReadFileVersion(Path.Combine(stage, "Argus.exe"));
            _r.NewVersion = newVer;
            Ok($"包内版本 = {newVer}");

            ValidatePackage(stage);

            var pkgFiles = Directory.GetFiles(stage, "*", SearchOption.TopDirectoryOnly)
                .Select(f => Path.GetFileName(f)).Where(n => !string.IsNullOrEmpty(n)).Cast<string>().ToList();
            Info($"包内 {pkgFiles.Count} 个顶层文件待部署");

            Head("2. 确认安装位置");
            if (string.IsNullOrWhiteSpace(opt.TargetDir))
                throw new InvalidOperationException("未指定安装位置");
            var dest = UpdaterScan.NormalizeDir(opt.TargetDir);
            bool freshInstall = !UpdaterScan.LooksLikeInstall(dest);
            if (freshInstall && Directory.Exists(dest) && Directory.GetFiles(dest).Length > 0)
                Warn($"{dest} 里既没有 Argus 也不是空目录——将作为全新安装写入，请确认选对了位置");
            if (freshInstall) Info("全新安装（该目录原本没有 Argus）");
            Directory.CreateDirectory(dest);

            var curExeNew = Path.Combine(dest, "Argus.exe");
            var curExeOld = Path.Combine(dest, "FCT-Aggregator.exe");
            string oldVer = "(未知)";
            if (File.Exists(curExeNew)) oldVer = ReadFileVersion(curExeNew);
            else if (File.Exists(curExeOld)) oldVer = ReadFileVersion(curExeOld);
            _r.OldVersion = oldVer;
            Info($"现场版本: {oldVer}  →  升级到: {newVer}");

            Head("3. 部署计划");
            var willOverwrite = new List<string>();
            var willAdd = new List<string>();
            foreach (var n in pkgFiles)
            {
                if (n.Equals("config.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(Path.Combine(dest, n))) willOverwrite.Add(n);
                else willAdd.Add(n);
            }
            Info($"覆盖同名文件 {willOverwrite.Count} 个" + (willAdd.Count > 0 ? $"，新增 {willAdd.Count} 个" : ""));

            var legacyHits = FindLegacyExe(dest);
            var lnkHits = FindLegacyShortcuts();
            foreach (var le in legacyHits) Info($"旧程序残留: {le} v{ReadFileVersion(le)}");
            foreach (var l in lnkHits) Info($"旧自启残留: {l}");

            if (!CheckDotNetDesktopRuntime())
                Warn("本机未检测到 .NET 8 Desktop Runtime——新版 Argus 需要它才能运行（启动.bat 走 dotnet 宿主）。请先安装运行时再启动程序");

            if (opt.DryRun)
            {
                Info("演练模式：以上全部为计划，未改动任何文件");
                _r.Success = true;
                return _r;
            }

            Head("4. 结束运行中的程序");
            StopArgusProcesses(dest);

            Head("5. 备份");
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var backupDir = Path.Combine(dest, "_backup_" + stamp);
            _r.BackupDir = backupDir;
            Directory.CreateDirectory(Path.Combine(backupDir, "program"));
            File.WriteAllText(Path.Combine(backupDir, "restore-manifest.txt"), dest + "\n", Encoding.UTF8);
            int bk = 0;
            foreach (var n in willOverwrite)
            {
                try { File.Copy(Path.Combine(dest, n), Path.Combine(backupDir, "program", n), true); bk++; }
                catch { }
            }
            foreach (var le in legacyHits)
            {
                try { File.Copy(le, Path.Combine(backupDir, "program", Path.GetFileName(le)), true); bk++; }
                catch { }
            }
            var siteCfgPath = Path.Combine(dest, "config.json");
            if (File.Exists(siteCfgPath))
                try { File.Copy(siteCfgPath, Path.Combine(backupDir, "config.json"), true); } catch { }
            // runtimes 树整体备份（ps1 漏了它：换装后旧运行时丢失就回滚不了）
            var rtSrc = Path.Combine(dest, "runtimes");
            if (Directory.Exists(rtSrc))
                try { CopyDir(rtSrc, Path.Combine(backupDir, "program", "runtimes")); } catch { }
            Ok($"已备份 {bk} 个程序文件到 {backupDir}\\program");

            if (!opt.SkipDbBackup && Directory.Exists(Path.Combine(dest, "data")))
            {
                var dbs = Directory.GetFiles(Path.Combine(dest, "data"), "*.db");
                if (dbs.Length > 0)
                {
                    Directory.CreateDirectory(Path.Combine(backupDir, "data"));
                    long mb = 0;
                    foreach (var d in dbs)
                    {
                        try { File.Copy(d, Path.Combine(backupDir, "data", Path.GetFileName(d)), true); mb += new FileInfo(d).Length; }
                        catch (Exception ex) { Warn($"数据库 {Path.GetFileName(d)} 备份失败（升级继续，配置不受影响）: {ex.Message}"); }
                    }
                    if (mb > 0) Ok($"已备份数据库 {dbs.Length} 个（{mb / 1024 / 1024} MB）");
                }
            }

            Head("6. 换装程序文件");
            int copied = 0;
            var failed = new List<string>();
            foreach (var n in pkgFiles)
            {
                if (n.Equals("config.json", StringComparison.OrdinalIgnoreCase)) continue;
                var dstFile = Path.Combine(dest, n);
                // 自更新防护：运行中的更新器自己就在包内同名文件位置——跳过即可，它已是较新版本
                if (opt.RunningUpdaterPath != null
                    && string.Equals(Path.GetFullPath(dstFile), Path.GetFullPath(opt.RunningUpdaterPath), StringComparison.OrdinalIgnoreCase))
                {
                    Info($"跳过 {n}（正在运行的更新器自身）");
                    continue;
                }
                if (CopyWithKillRetry(Path.Combine(stage, n), dstFile)) copied++;
                else failed.Add(n);
            }
            foreach (var dirName in new[] { "runtimes", "public" })
            {
                var srcTree = Path.Combine(stage, dirName);
                if (!Directory.Exists(srcTree)) continue;
                if (!CopyTreeWithKillRetry(srcTree, Path.Combine(dest, dirName)))
                    failed.Add(dirName + "\\");
            }
            if (failed.Count > 0)
            {
                Log("err", $"以下文件被占用未能覆盖，升级未完成: {string.Join(", ", failed)}");
                Log("err", "请完全退出 Argus（含右下角托盘）后重跑（幂等续跑）；回滚命令见下");
                Log("err", $"回滚: ArgusUpdater.exe --rollback \"{backupDir}\"");
                return _r;
            }
            _r.CopiedFiles = copied;
            Ok($"已覆盖 {copied} 个程序文件 + 运行时资源树");

            Head("7. 合并 config.json");
            MergeSiteConfig(Path.Combine(stage, "config.json"), siteCfgPath, backupDir);

            Head("8. 清理旧时代残留");
            if (opt.CleanupLegacy)
            {
                foreach (var le in legacyHits)
                {
                    try { File.Delete(le); Ok($"已删除旧程序 {Path.GetFileName(le)}（备份在 {backupDir}\\program，可回滚）"); }
                    catch (Exception ex) { Warn($"删除 {Path.GetFileName(le)} 失败: {ex.Message}"); }
                }
                foreach (var l in lnkHits)
                {
                    try { File.Delete(l); Ok($"已删除旧自启快捷方式 {Path.GetFileName(l)}——请进程序【设置】重新勾选「开机自启」"); }
                    catch (Exception ex) { Warn($"删除 {Path.GetFileName(l)} 失败: {ex.Message}"); }
                }
            }

            Head("9. 校验");
            var verNow = File.Exists(curExeNew) ? ReadFileVersion(curExeNew) : "(缺失)";
            if (verNow.StartsWith("(") || newVer.StartsWith("("))
                Info($"版本号不可比对（包 {newVer} / 现场 {verNow}），以 SHA256 校验为准");
            else if (VersionEquals(verNow, newVer)) Ok($"程序版本已更新: {oldVer} → {verNow}");
            else Warn($"版本号异常: 期望 {newVer}，实际 {verNow}");

            int hashBad = 0;
            foreach (var n in pkgFiles)
            {
                if (n.Equals("config.json", StringComparison.OrdinalIgnoreCase)) continue;
                var a = Path.Combine(stage, n);
                var b = Path.Combine(dest, n);
                if (!File.Exists(b)) continue;
                if (!string.Equals(Sha256(a), Sha256(b), StringComparison.OrdinalIgnoreCase)) hashBad++;
            }
            if (hashBad == 0) Ok("包内程序文件与机台副本 SHA256 全部一致");
            else Warn($"{hashBad} 个文件校验不一致，请重跑或回滚");

            if (Directory.Exists(Path.Combine(stage, "runtimes")) && !Directory.Exists(Path.Combine(dest, "runtimes")))
                Warn("runtimes 运行时树缺失——新版启动可能报依赖找不到");

            if (!opt.NoStart)
            {
                Head("10. 冒烟启动");
                _r.SmokeStarted = SmokeStart(dest);
            }

            _r.Success = true;
            Head(_r.Warnings == 0 ? $"部署完成：{oldVer} → {newVer}" : $"部署完成，但有 {_r.Warnings} 个警告");
            Info($"回滚命令（如需）: ArgusUpdater.exe --rollback \"{backupDir}\"");
            return _r;
        }
        catch (Exception ex)
        {
            Log("err", ex.Message);
            if (!string.IsNullOrEmpty(_r.BackupDir))
                Log("err", $"回滚命令: ArgusUpdater.exe --rollback \"{_r.BackupDir}\"");
            return _r;
        }
        finally
        {
            try { if (stage.Length > 0 && Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
        }
    }

    // ---------- 回滚 ----------

    /// <summary>回滚：把备份目录里的程序文件与 config.json 拷回原安装目录。data 升级时从未被改，不动。</summary>
    public Result Rollback(string backupDir)
    {
        _r.Success = false;
        try
        {
            Head("回滚模式");
            if (!Directory.Exists(backupDir))
                throw new InvalidOperationException($"备份目录不存在: {backupDir}");
            var manifest = Path.Combine(backupDir, "restore-manifest.txt");
            if (!File.Exists(manifest))
                throw new InvalidOperationException("备份目录里没有 restore-manifest.txt，不是本工具生成的备份");
            var dest = File.ReadLines(manifest).FirstOrDefault()?.Trim() ?? "";
            if (dest.Length == 0 || !Directory.Exists(dest))
                throw new InvalidOperationException($"原安装目录已不存在: {dest}");
            Info($"备份目录: {backupDir}");
            Info($"恢复目标: {dest}");

            StopArgusProcesses(dest);

            int n = 0;
            var progDir = Path.Combine(backupDir, "program");
            foreach (var f in Directory.GetFiles(progDir, "*", SearchOption.TopDirectoryOnly))
            {
                File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), true);
                n++;
            }
            var rtBak = Path.Combine(progDir, "runtimes");
            if (Directory.Exists(rtBak)) CopyDir(rtBak, Path.Combine(dest, "runtimes"));
            var cfgBak = Path.Combine(backupDir, "config.json");
            if (File.Exists(cfgBak)) File.Copy(cfgBak, Path.Combine(dest, "config.json"), true);
            Ok($"已恢复 {n} 个程序文件 + config.json");
            Info("注意：data\\ 升级时从未被改动，无需恢复");
            _r.Success = true;
            return _r;
        }
        catch (Exception ex)
        {
            Log("err", ex.Message);
            return _r;
        }
    }

    // ---------- 包校验（纯逻辑，供自测） ----------

    /// <summary>校验已解压的包目录：不得含 data/logs 目录、不得含 *.db（与 ps1 同口径的硬中止）。抛异常即拒绝部署。</summary>
    public void ValidatePackage(string stage)
    {
        foreach (var sub in new[] { "data", "logs" })
            if (Directory.Exists(Path.Combine(stage, sub)))
                throw new InvalidOperationException($"包内含 {sub}\\ 目录，可能覆盖现场数据，已中止");
        foreach (var f in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(f);
            if (ext.Equals(".db", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".sqlite", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".sqlite3", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"包内含数据库文件 {Path.GetFileName(f)}，会污染现场数据，已中止");
        }
        Ok("包校验通过：无 data\\ / logs\\ / *.db");
    }

    /// <summary>合并现场 config：双方都有的键保留现场值，模板没有的现场键仅留 auto_start/fts，
    /// 其余（聚合时代遗留键）丢弃——与 UpdateChecker.MergeConfigJson 完全同一份实现。</summary>
    private void MergeSiteConfig(string pkgCfg, string siteCfg, string backupDir)
    {
        if (!File.Exists(pkgCfg)) { Warn("包里没有 config.json——现场若缺该文件，将用程序默认配置启动"); return; }
        try
        {
            var pkgJson = File.ReadAllText(pkgCfg);
            var siteJson = File.Exists(siteCfg) ? File.ReadAllText(siteCfg) : "{}";
            var merged = UpdateChecker.MergeConfigJson(pkgJson, siteJson);
            File.WriteAllText(siteCfg, merged, Encoding.UTF8);
            Ok("config.json 已按交集合并：模板键保留现场值，auto_start/fts 现场独有键保留，其余遗留键丢弃");
        }
        catch (Exception ex)
        {
            Warn($"config.json 合并失败（{ex.Message}），原文件保留未动——原文件备份在 {backupDir}\\config.json");
        }
    }

    /// <summary>把包内模板写进空目录/新装机的 config。供自测断言合并行为。</summary>
    public static string MergeConfigForTest(string pkgJson, string siteJson)
        => UpdateChecker.MergeConfigJson(pkgJson, siteJson);

    // ---------- 进程处理 ----------

    /// <summary>结束目标目录下全部 Argus 实例：原生 exe 按路径匹配 + dotnet 宿主按命令行匹配
    /// （dotnet 宿主走 powershell 一次 WMI 查询，只在确实需要时调用）。</summary>
    public void StopArgusProcesses(string dest)
    {
        var victims = new HashSet<int>();
        foreach (var p in UpdaterScan.FindArgusProcesses())
        {
            if (!string.IsNullOrEmpty(p.ExePath))
            {
                try
                {
                    var pd = Path.GetDirectoryName(p.ExePath);
                    if (pd != null && UpdaterScan.SameDir(pd, dest)) victims.Add(p.Pid);
                }
                catch { }
            }
        }
        foreach (var pid in FindDotnetArgusPids(dest)) victims.Add(pid);

        foreach (var pid in victims)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (pid == Environment.ProcessId) continue; // 永远不会发生（更新器不在目标目录跑），防御
                Info($"结束 {p.ProcessName} (PID {pid})...");
                try { p.CloseMainWindow(); } catch { }
                if (!p.WaitForExit(5000))
                {
                    try { p.Kill(true); } catch { }
                    p.WaitForExit(3000);
                }
            }
            catch (ArgumentException) { }
            catch (Exception ex) { Warn($"结束进程 PID {pid} 失败: {ex.Message}"); }
        }
        if (victims.Count > 0)
        {
            Thread.Sleep(1500);
            Ok("程序已全部退出");
        }
        else Info("目标目录没有正在运行的程序");
    }

    /// <summary>找命令行指向目标目录 Argus.dll/exe 的 dotnet 宿主 PID。经 powershell 查一次 WMI——
    /// 不引 System.Management 包（仓库红线：禁止新第三方依赖）。查询失败返回空，宁可漏杀不可误杀。</summary>
    private static List<int> FindDotnetArgusPids(string dest)
    {
        var list = new List<int>();
        try
        {
            // 全程只用单引号（外层一对双引号包裹脚本）——powershell.exe 对命令行内嵌 \" 的解析在
            // 不同版本间行为不一致，单引号方案不依赖它
            var psi = new ProcessStartInfo
            {
                FileName = "powershell",
                Arguments = "-NoProfile -Command \"Get-CimInstance Win32_Process | Where-Object Name -eq 'dotnet.exe' | ForEach-Object { $_.ProcessId.ToString() + '|' + $_.CommandLine }\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return list;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(10000)) { try { p.Kill(); } catch { } return list; }
            var destPat = UpdaterScan.NormalizeDir(dest);
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var bar = line.IndexOf('|');
                if (bar <= 0) continue;
                if (!int.TryParse(line[..bar], out var pid)) continue;
                var cl = line[(bar + 1)..];
                if (cl.IndexOf("Argus.dll", StringComparison.OrdinalIgnoreCase) < 0
                    && cl.IndexOf("Argus.exe", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (cl.IndexOf(destPat, StringComparison.OrdinalIgnoreCase) >= 0)
                    list.Add(pid);
            }
        }
        catch { }
        return list;
    }

    /// <summary>文件被占用时的兜底：再杀一遍目标目录进程后重试，最多 3 次（与 ps1 Copy-FileRetry 同思路）。</summary>
    private bool CopyWithKillRetry(string src, string dst)
    {
        for (int i = 1; i <= 3; i++)
        {
            try
            {
                File.Copy(src, dst, true);
                return true;
            }
            catch (IOException)
            {
                var dir = Path.GetDirectoryName(dst);
                if (dir != null) StopArgusProcesses(dir);
                if (i < 3) Thread.Sleep(1000);
            }
            catch (UnauthorizedAccessException)
            {
                var dir = Path.GetDirectoryName(dst);
                if (dir != null) StopArgusProcesses(dir);
                if (i < 3) Thread.Sleep(1000);
            }
        }
        return false;
    }

    private bool CopyTreeWithKillRetry(string srcTree, string dstTree)
    {
        for (int i = 1; i <= 3; i++)
        {
            try
            {
                CopyDir(srcTree, dstTree);
                return true;
            }
            catch (IOException) { StopArgusProcesses(dstTree); if (i < 3) Thread.Sleep(1000); }
            catch (UnauthorizedAccessException) { StopArgusProcesses(dstTree); if (i < 3) Thread.Sleep(1000); }
        }
        return false;
    }

    // ---------- 工具 ----------

    /// <summary>冒烟启动：有启动.bat 走它（dotnet 宿主，与开机自启同路径），否则直起 Argus.exe。
    /// 返回是否成功拉起（进程未立即退出即视为拉起）。</summary>
    private bool SmokeStart(string dest)
    {
        try
        {
            var bat = Path.Combine(dest, "启动.bat");
            var exe = Path.Combine(dest, "Argus.exe");
            ProcessStartInfo psi;
            if (File.Exists(bat))
                psi = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{bat}\"",
                    UseShellExecute = true,
                    WorkingDirectory = dest,
                };
            else if (File.Exists(exe))
                psi = new ProcessStartInfo { FileName = exe, UseShellExecute = true, WorkingDirectory = dest };
            else { Warn("目录里既没有启动.bat也没有 Argus.exe，无法冒烟启动"); return false; }

            Process.Start(psi);
            Ok("程序已拉起（请人工确认标题栏版本号）");
            return true;
        }
        catch (Exception ex)
        {
            Warn($"冒烟启动失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>本机是否装了 .NET 8 Desktop Runtime（启动.bat 的 dotnet 宿主需要它）。
    /// dotnet 不一定在 PATH（2026-11 实测：开发机 SDK 装了但用户 PATH 没有），先按名称找、
    /// 找不到回落 Program Files 的固定路径。检测失败按 false 报 warning，不阻塞。</summary>
    public static bool CheckDotNetDesktopRuntime()
    {
        var candidates = new List<string> { "dotnet" };
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(pf)) candidates.Add(Path.Combine(pf, "dotnet", "dotnet.exe"));
        foreach (var exe in candidates)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "--list-runtimes",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var p = Process.Start(psi);
                if (p == null) continue;
                var output = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(8000)) { try { p.Kill(); } catch { } continue; }
                // 8 或更高主版本都能跑 net8.0 应用（.NET 默认按 Minor 滚版本，主版本不变；
                // 实测机台以 8.x 为准——有更高版本时 8.x 通常也在，故只判 8 即可覆盖现场）
                if (output.IndexOf("Microsoft.WindowsDesktop.App 8.", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            catch { }
        }
        return false;
    }

    public static string Sha256(string path)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var s = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(s));
    }

    public static string ReadFileVersion(string path)
    {
        try { return FileVersionInfo.GetVersionInfo(path).FileVersion ?? "(无版本信息)"; }
        catch { return "(未知)"; }
    }

    /// <summary>版本文本等价比较：FileVersion 恒四段，包标注可能三段——按段补齐后比。纯函数供自测。</summary>
    public static bool VersionEquals(string a, string b)
    {
        static Version? Parse(string s)
        {
            s = (s ?? "").Trim();
            if (s.Length == 0 || s.StartsWith("(")) return null;
            var parts = s.Split('.');
            if (parts.Length < 2) return null;
            var nums = new int[4];
            for (int i = 0; i < Math.Min(parts.Length, 4); i++)
                if (!int.TryParse(parts[i], out nums[i])) return null;
            return new Version(nums[0], nums[1], nums[2], nums[3]);
        }
        var va = Parse(a);
        var vb = Parse(b);
        if (va == null || vb == null) return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        return va.Equals(vb);
    }

    private static void CopyDir(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var dir in Directory.EnumerateDirectories(src, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dest, Path.GetRelativePath(src, dir)));
        foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
            File.Copy(f, Path.Combine(dest, Path.GetRelativePath(src, f)), true);
    }

    private static List<string> FindLegacyExe(string dest)
    {
        var list = new List<string>();
        foreach (var n in UpdaterScan.LegacyExeNames)
        {
            var p = Path.Combine(dest, n);
            if (File.Exists(p)) list.Add(p);
        }
        return list;
    }

    /// <summary>开机自启目录注入点：默认真实系统目录，自测替换为临时目录——否则测试会误删开发机的真实自启项。</summary>
    public static Func<IEnumerable<string>> StartupDirsProvider = UpdaterScan.StartupDirs;

    /// <summary>开机自启里的旧快捷方式：目标是 FCT-Aggregator.exe 或 Argus.exe 的 .lnk 都算残留
    /// （新自启由程序设置页重建，ps1 同口径）。</summary>
    public static List<string> FindLegacyShortcuts()
    {
        var hits = new List<string>();
        var lnkFiles = new List<string>();
        foreach (var sd in StartupDirsProvider())
        {
            if (!Directory.Exists(sd)) continue;
            try { lnkFiles.AddRange(Directory.GetFiles(sd, "*.lnk")); }
            catch { }
        }
        foreach (var kv in UpdaterScan.ResolveLnkTargets(lnkFiles))
        {
            try
            {
                var name = Path.GetFileName(kv.Value);
                if (name.Equals("FCT-Aggregator.exe", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Argus.exe", StringComparison.OrdinalIgnoreCase))
                    hits.Add(kv.Key);
            }
            catch { }
        }
        return hits;
    }
}
