using System.Diagnostics;
using System.Text;

namespace UupDist.Core;

/// <summary>清理报告：删除文件数、释放字节数、未能删除的条目清单</summary>
public class CleanupReport
{
    public int DeletedFiles { get; set; }
    public long FreedBytes { get; set; }
    public List<string> Failed { get; set; } = new();
}

/// <summary>
/// 一键清理：
/// 1. 临时文件清理：执行转换器自带的 Remove_Failure_MountDir_TempDir.cmd，卸载残留 WIM 挂载并删除 W10UI* 临时目录。
/// 2. 下载缓存清理：清空 Output\Work\uup 下下载的文件集与缓存（保留 uup 目录本身）。
/// 删除遇只读先清属性；被占用/无权删除的条目记录到 Failed，不中断整体清理。
/// </summary>
public static class CleanupService
{
    static CleanupService() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static readonly Encoding GbkEncoding = Encoding.GetEncoding(936);

    /// <summary>清理下载缓存：清空 Output\Work\uup 下的文件与子目录（下载集、bin、缓存等），保留 uup 目录本身。</summary>
    public static CleanupReport CleanDownloadCache(string outputRoot)
    {
        var report = new CleanupReport();
        string uupDir = ResolveUupDir(outputRoot);
        if (!Directory.Exists(uupDir)) return report;

        foreach (var entry in Directory.GetFileSystemEntries(uupDir))
        {
            if (Directory.Exists(entry))
                TryDeleteDirectory(entry, report);
            else
                TryDeleteFile(entry, report);
        }
        return report;
    }

    /// <summary>
    /// 定位转换器工作目录 uup：标准布局为 outputRoot\Output\Work\uup；
    /// 旧布局 outputRoot\Work\uup 作为回退，避免目录结构差异导致清理落空。
    /// </summary>
    private static string ResolveUupDir(string outputRoot)
    {
        string primary = Path.Combine(outputRoot, "Output", "Work", "uup");
        if (Directory.Exists(primary)) return primary;
        return Path.Combine(outputRoot, "Work", "uup");
    }

    /// <summary>
    /// 执行转换器自带的失败挂载/临时目录清理脚本（Remove_Failure_MountDir_TempDir.cmd）。
    /// 脚本内置两个 choice 交互提示与末尾 pause，这里自动应答 Y 并把输出回显到日志。
    /// </summary>
    public static CleanupReport RunCleanupScript(string outputRoot, Action<string>? onLog)
    {
        var report = new CleanupReport();
        string uupDir = ResolveUupDir(outputRoot);
        string script = Path.Combine(uupDir, "Remove_Failure_MountDir_TempDir.cmd");
        if (!File.Exists(script))
        {
            onLog?.Invoke("  [提示] 未找到清理脚本：" + script);
            return report;
        }

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/q /c \"{script}\"",
            WorkingDirectory = uupDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = GbkEncoding,
            StandardErrorEncoding = GbkEncoding,
        };

        var proc = Process.Start(psi);
        if (proc == null)
        {
            onLog?.Invoke("  [错误] 无法启动清理脚本");
            return report;
        }

        proc.OutputDataReceived += (_, e) => { if (e.Data != null) onLog?.Invoke("  " + e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) onLog?.Invoke("  [错误] " + e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        // 依次应答：是否清理挂载目录=Y、是否删除临时目录=Y、末尾 pause 回车跳过
        using (var writer = proc.StandardInput)
        {
            writer.WriteLine("Y");
            writer.WriteLine("Y");
            writer.WriteLine();
        }

        proc.WaitForExit();
        return report;
    }

    /// <summary>
    /// 定位产物根目录：优先 exe 同级目录（Environment.ProcessPath，单文件发布下稳定指向 exe 所在目录），
    /// 从该目录向上查找包含 csproj 的目录即工程根；找不到回退 exe 同级。
    /// 配置 settings.json 与 Output 产物共用此根，保证绿色工具目录内自洽。
    /// </summary>
    public static string ResolveOutputRoot()
    {
        string? exeDir = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
                exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        }
        catch { /* 取进程路径失败时回退 BaseDirectory */ }

        string startDir = exeDir ?? AppContext.BaseDirectory;
        var cur = new DirectoryInfo(startDir);
        while (cur != null)
        {
            try
            {
                if (Directory.EnumerateFiles(cur.FullName, "*.csproj").Any())
                    return cur.FullName;
            }
            catch { /* 无权限枚举的目录跳过 */ }
            cur = cur.Parent;
        }
        return startDir;
    }

    private static void TryDeleteFile(string path, CleanupReport report)
    {
        try
        {
            if (!File.Exists(path)) return;
            var size = new FileInfo(path).Length;
            ClearReadOnly(path);
            File.Delete(path);
            report.DeletedFiles++;
            report.FreedBytes += size;
        }
        catch (Exception ex)
        {
            report.Failed.Add($"{Path.GetFileName(path)}（{ex.Message}）");
        }
    }

    private static void TryDeleteDirectory(string path, CleanupReport report)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            // 先统计大小（尽力而为），再递归删除
            long size = 0;
            try { size = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0; } }); } catch { }

            ClearReadOnlyRecursive(path);
            Directory.Delete(path, true);
            report.DeletedFiles++;
            report.FreedBytes += size;
        }
        catch (Exception ex)
        {
            report.Failed.Add($"{Path.GetFileName(path)}（{ex.Message}）");
        }
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            var attr = File.GetAttributes(path);
            if ((attr & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attr & ~FileAttributes.ReadOnly);
        }
        catch { /* 忽略属性清理失败 */ }
    }

    private static void ClearReadOnlyRecursive(string dir)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                ClearReadOnly(file);
        }
        catch { /* 忽略 */ }
    }
}
