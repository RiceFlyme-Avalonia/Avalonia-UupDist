using System.Text;

namespace UupDist.Core;

/// <summary>
/// 后期任务解析辅助：镜像内暂存目录约定、目标路径归一化、首登命令行构造。
/// 暂存目录统一位于镜像系统盘根下 <c>Windows\PostSetup\&lt;任务名&gt;\</c>，
/// 首登命令以 <c>%SystemDrive%</c> 指向同一系统盘。
/// </summary>
public static class PostSetupTasks
{
    /// <summary>清洗为文件系统安全的 ASCII 目录名（剔除非 ASCII 字符，避免命令行/OEM 代码页乱码）。</summary>
    public static string SafeName(PostSetupTask task)
    {
        string raw = string.IsNullOrWhiteSpace(task.Name) ? "task" : task.Name.Trim();
        var sb = new StringBuilder();
        bool lastUnderscore = false;
        foreach (char c in raw)
        {
            if (c < 128 && char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                lastUnderscore = false;
            }
            else if (!lastUnderscore)
            {
                sb.Append('_');
                lastUnderscore = true;
            }
        }
        var name = sb.ToString().Trim('_');
        if (string.IsNullOrWhiteSpace(name))
        {
            // 全非 ASCII 名称：退化为 task + 名称哈希尾数，避免不同任务撞名
            name = "task" + (Math.Abs(raw.GetHashCode()) % 1000);
        }
        return name;
    }

    /// <summary>镜像内暂存目录相对路径（系统盘根起，反斜杠）。</summary>
    public static string StagingRelDir(PostSetupTask task) =>
        Path.Combine("Windows", "PostSetup", SafeName(task));

    /// <summary>源文件名（取 SourcePath 末段）。</summary>
    public static string SourceFileName(PostSetupTask task) =>
        string.IsNullOrWhiteSpace(task.SourcePath) ? "" : Path.GetFileName(task.SourcePath.Trim());

    /// <summary>镜像内暂存文件相对路径（文件名 ASCII 化：安全名 + 源扩展名，避免命令行乱码）。</summary>
    public static string StagingFileRel(PostSetupTask task)
    {
        string ext = Path.GetExtension(SourceFileName(task));
        return Path.Combine(StagingRelDir(task), SafeName(task) + ext);
    }

    /// <summary>
    /// 把用户填写的镜像目标路径归一化为镜像根相对路径。
    /// 去除 <c>%SystemDrive%</c>、盘符、前导分隔符；统一反斜杠。
    /// </summary>
    public static string ResolveImageTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return "";
        string t = target.Trim()
            .Replace("%SystemDrive%", "", StringComparison.OrdinalIgnoreCase)
            .Replace("%systemdrive%", "", StringComparison.OrdinalIgnoreCase);
        // 去掉盘符前缀（C:、C:\）
        if (t.Length >= 2 && t[1] == ':') t = t[2..];
        t = t.Replace('/', '\\').TrimStart('\\');
        return t;
    }

    /// <summary>
    /// 构造进桌面首登命令行。CopyFile 无需首登命令（文件已离线落位）；
    /// Command 取 TargetPath 为命令行并附加 Arguments；Installer/RegImport 调用暂存内文件。
    /// </summary>
    public static string? BuildFirstLogonCommand(PostSetupTask task)
    {
        switch (task.Kind)
        {
            case PostSetupKind.CopyFile:
                return null;

            case PostSetupKind.Command:
            {
                string cmd = task.TargetPath?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(cmd)) return null;
                if (!string.IsNullOrWhiteSpace(task.Arguments))
                    cmd = $"{cmd} {task.Arguments.Trim()}";
                return cmd;
            }

            case PostSetupKind.RegImport:
            {
                string rel = StagingFileRel(task);
                return $"reg.exe import \"%SystemDrive%\\{rel}\"";
            }

            case PostSetupKind.Installer:
            {
                string rel = StagingFileRel(task);
                string args = task.Arguments?.Trim() ?? "";
                return string.IsNullOrWhiteSpace(args)
                    ? $"\"%SystemDrive%\\{rel}\""
                    : $"\"%SystemDrive%\\{rel}\" {args}";
            }

            default:
                return null;
        }
    }
}
