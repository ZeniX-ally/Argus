using System.Diagnostics;

namespace FctAggregator;

/// <summary>用系统默认程序打开文件 / 用资源管理器打开目录。
/// 门禁收敛：全仓打开文件/目录一律经本类（替代散装的「可变路径进 FileName + UseShellExecute」模式）。
/// explorer.exe 会把整个命令行当作要打开的目标（含空格路径无需引号，Fetcher「打开输出目录」已是同款先例），
/// 文件走默认关联、目录开资源管理器窗口，与原 ShellExecute(open) 行为一致。</summary>
public static class ShellOpen
{
    public static void Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("路径为空", nameof(path));
        Process.Start("explorer.exe", path);
    }
}
