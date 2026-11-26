using System.Runtime.InteropServices;
using FctAggregator.UpdaterCore;

namespace ArgusUpdater;

/// <summary>
/// ArgusUpdater —— 独立更新程序（v3.62.0 新增）。
/// 把机台上任意版本的 Argus（含 v2.x FCT-Aggregator 时代）一步升到共享目录里的最新包。
/// 无参双击进图形向导；命令行参数进 CLI 模式（可无人值守/脚本化）：
///   --run                 无人值守直接执行（默认是演练模式，必须给 --yes 才真正部署）
///   --yes                 跳过演练确认（配合 --run）
///   --source &lt;dir&gt;      更新包目录（局域网共享/本地），缺省自动扫描
///   --target &lt;dir&gt;      安装目录，缺省自动发现
///   --zip &lt;file&gt;        直接指定 zip 包
///   --dry-run             只演练
///   --no-start            部署后不拉起程序
///   --skip-db-backup      不备份数据库文件
///   --rollback &lt;dir&gt;    回滚到指定备份目录
/// 退出码：0 成功 / 1 失败 / 2 用法错误。
/// </summary>
static class Program
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);
    private const int AttachParentProcess = -1;

    private static void EnsureConsole()
    {
        try { AttachConsole(AttachParentProcess); } catch { }
        try
        {
            var so = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
            Console.SetOut(so);
            var se = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
            Console.SetError(se);
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }
        catch { }
    }

    [STAThread]
    static int Main(string[] args)
    {
        // CLI 模式（有任何参数就走命令行；GUI 专用参数未来的再加白名单）
        if (args.Length > 0)
        {
            EnsureConsole();
            return RunCli(args);
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new WizardForm());
        return 0;
    }

    private static int RunCli(string[] args)
    {
        string? zip = null, source = null, target = null, rollback = null;
        bool yes = false, dryRun = false, noStart = false, skipDb = false;

        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (a.ToLowerInvariant())
            {
                case "--zip": zip = Next(); break;
                case "--source": source = Next(); break;
                case "--target": target = Next(); break;
                case "--rollback": rollback = Next(); break;
                case "--run": case "--yes": yes = true; break;
                case "--dry-run": dryRun = true; break;
                case "--no-start": noStart = true; break;
                case "--skip-db-backup": skipDb = true; break;
                case "-h": case "--help": case "-?":
                    PrintUsage();
                    return 0;
                default:
                    Console.Error.WriteLine($"未知参数: {a}");
                    PrintUsage();
                    return 2;
            }
        }

        var engine = new DeployEngine((level, msg) =>
        {
            if (level == "head") Console.WriteLine($"\n== {msg} ==");
            else Console.WriteLine($"  [{level}] {msg}");
        });

        if (rollback != null)
        {
            var rr = engine.Rollback(rollback);
            return rr.Success ? 0 : 1;
        }

        // 1) 找包
        if (zip == null)
        {
            var scanDirs = new List<string>();
            if (!string.IsNullOrWhiteSpace(source)) scanDirs.Add(source);
            else
            {
                scanDirs.Add(FctAggregator.UpdaterCore.UpdaterScan.DefaultShareSource); // 产线共享优先（v3.62.1）
                scanDirs.Add(AppContext.BaseDirectory);
            }
            FctAggregator.UpdaterCore.UpdaterScan.PackageInfo? best = null;
            foreach (var d in scanDirs)
            {
                best = FctAggregator.UpdaterCore.UpdaterScan.PickNewest(
                    FctAggregator.UpdaterCore.UpdaterScan.ScanPackages(d));
                if (best != null) break;
            }
            if (best == null)
            {
                Console.Error.WriteLine(scanDirs.Count > 0
                    ? $"在 {string.Join(", ", scanDirs)} 里没找到 Argus 更新包。用 --source 指定共享目录或 --zip 指定包。"
                    : "没找到更新包。用 --source 指定共享目录或 --zip 指定包。");
                return 1;
            }
            zip = best.Path;
            Console.WriteLine($"发现最新包: {best.FileName}（v{best.Version}）");
        }

        // 2) 找安装位置
        if (target == null)
        {
            var cands = FctAggregator.UpdaterCore.UpdaterScan.DiscoverInstalls();
            if (cands.Count == 1) target = cands[0].Dir;
            else if (cands.Count == 0)
            {
                Console.Error.WriteLine("机台上没找到已安装的 Argus。用 --target 指定安装目录（空目录即全新安装）。");
                return 1;
            }
            else
            {
                Console.Error.WriteLine("找到多个安装位置，请用 --target 明确指定：");
                foreach (var c in cands) Console.Error.WriteLine($"  {c.Dir}  [{c.ExeName} v{c.Version}]  <- {c.How}");
                return 1;
            }
            Console.WriteLine($"锁定安装目录: {target}");
        }

        var result = engine.Deploy(new DeployEngine.Options
        {
            ZipPath = zip,
            TargetDir = target,
            DryRun = dryRun || !yes,
            SkipDbBackup = skipDb,
            NoStart = noStart,
            RunningUpdaterPath = Environment.ProcessPath,
        });

        if (!yes && !dryRun && result.Success)
        {
            Console.WriteLine("\n以上是演练计划。确认无误后加 --yes 真正部署。");
        }
        return result.Success ? 0 : 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine(@"ArgusUpdater —— Argus 独立更新程序

用法：
  ArgusUpdater.exe                                  双击：图形向导
  ArgusUpdater.exe --run --yes                      无人值守直接升级（自动找包+找安装）
  ArgusUpdater.exe --source \\机器\共享\updates --yes  指定包来源
  ArgusUpdater.exe --target D:\Argus --yes          指定安装位置
  ArgusUpdater.exe --rollback ""D:\Argus\_backup_xxx"" 回滚
  ArgusUpdater.exe --dry-run                        只演练不改动
退出码: 0 成功 / 1 失败 / 2 用法错误");
    }
}
