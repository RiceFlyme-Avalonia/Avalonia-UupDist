using Microsoft.Win32;

namespace UupDist.Core;

/// <summary>
/// PowerShell 解释器解析（PE / 非 PE 分开）。
/// 非 PE：保持原行为，优先系统 Windows PowerShell 5.1（powershell.exe）。
/// PE：按 程序目录 → config → 父目录 → 程序盘根\PEtools → 程序盘根\software
///     → 系统盘根\PEtools → 系统盘根\software 顺序查找携带的 pwsh-min\pwsh.exe；
///     找不到再找系统 powershell / PATH 中的 pwsh；仍无则返回 null，由调用方走原生 WMI 或降级无操作。
/// </summary>
internal static class PwshHost
{
    /// <summary>当前是否运行在 Windows PE（MiniNT 注册表键存在即为 PE）。</summary>
    public static bool IsPe { get; } = DetectPe();

    private static bool DetectPe()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT");
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 解析可用解释器：非 PE 始终返回系统 powershell（缺失时回退命令名 "powershell"）；
    /// PE 下找不到任何解释器返回 null。
    /// </summary>
    public static string? Resolve()
    {
        if (!IsPe)
        {
            string sys = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            return File.Exists(sys) ? sys : "powershell";
        }

        foreach (string candidate in BuildPeCandidates())
        {
            if (File.Exists(candidate)) return candidate;
        }

        string sysPs = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (File.Exists(sysPs)) return sysPs;

        return TryFindOnPath("powershell.exe") ?? TryFindOnPath("pwsh.exe");
    }

    /// <summary>PE 下 pwsh-min 候选路径（按指定位置顺序；兼容基目录直接放 pwsh.exe）。</summary>
    private static IEnumerable<string> BuildPeCandidates()
    {
        string exeDir = ResolveExeDir();
        var bases = new List<string> { exeDir, Path.Combine(exeDir, "config") };

        string? parent = Directory.GetParent(exeDir)?.FullName;
        if (!string.IsNullOrEmpty(parent)) bases.Add(parent);

        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddRoot(roots, exeDir);
        AddRoot(roots, Environment.SystemDirectory);
        foreach (string root in roots)
        {
            bases.Add(Path.Combine(root, "PEtools"));
            bases.Add(Path.Combine(root, "software"));
        }

        foreach (string b in bases)
        {
            if (string.IsNullOrWhiteSpace(b)) continue;
            // 标准布局：<位置>\pwsh-min\pwsh.exe
            yield return Path.Combine(b, "pwsh-min", "pwsh.exe");
            // 兼容旧携带布局：<位置>\pwsh\pwsh.exe（如 config\pwsh）
            yield return Path.Combine(b, "pwsh", "pwsh.exe");
            // 兼容：该位置本身就是 pwsh-min 目录（pwsh.exe 直接在其下）
            yield return Path.Combine(b, "pwsh.exe");
        }
    }

    private static void AddRoot(HashSet<string> roots, string path)
    {
        try
        {
            string? root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root)) roots.Add(root);
        }
        catch { /* 非法路径忽略 */ }
    }

    private static string ResolveExeDir()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
                return Path.GetDirectoryName(Environment.ProcessPath)!;
        }
        catch { /* 取进程路径失败回退 BaseDirectory */ }
        return AppContext.BaseDirectory;
    }

    private static string? TryFindOnPath(string exe)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string full = Path.Combine(dir, exe);
                if (File.Exists(full)) return full;
            }
            catch { /* 无效 PATH 目录忽略 */ }
        }
        return null;
    }
}