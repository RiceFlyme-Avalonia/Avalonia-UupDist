using System.Text.RegularExpressions;

namespace UupDist.Core;

/// <summary>
/// 日志行清洗与分类规则（界面日志框与 convert_log.txt 共用）：
/// ANSI 转义剥离、空白行判断、进度刷新行识别。
/// </summary>
public static class LogSanitizer
{
    private static readonly Regex AnsiCsi = new("\x1b\\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled);
    private static readonly Regex AnsiBracket = new("\\[[0-9;]+m", RegexOptions.Compiled);

    /// <summary>剥离 ANSI 颜色/控制转义序列（含 ESC 被吞后残留的 [42;97m 形式），并去掉不可打印控制字符。</summary>
    public static string StripAnsi(string? s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        s = AnsiCsi.Replace(s, "");
        s = AnsiBracket.Replace(s, "");
        return new string(s.Where(c => c >= ' ' || c is '\t' or '\r' or '\n').ToArray());
    }

    /// <summary>是否为空白行（纯空白/回车换行），界面与文件日志均跳过。</summary>
    public static bool IsBlank(string? s) => string.IsNullOrWhiteSpace(s);

    /// <summary>
    /// 判断是否为进度刷新行（7z Archiving / DISM 进度条 / aria2 DL/ETA）。
    /// 这类行在界面上覆盖上一条，避免百分比逐行刷屏。
    /// </summary>
    public static bool IsProgressLine(string s)
    {
        if (IsBlank(s)) return false;

        // 7z: Archiving file data: 5251 MiB of 7257 MiB (72%) done
        if (s.Contains("Archiving file data", StringComparison.OrdinalIgnoreCase)) return true;
        // DISM/wimlib 进度条: [=====93.5%=====]
        if (Regex.IsMatch(s, @"^\s*\[=+")) return true;
        // 括号内百分比：7z (72%)
        if (Regex.IsMatch(s, @"\(\s*\d+(?:\.\d+)?%\s*\)")) return true;
        // aria2: [#....] / DL: / ETA:
        if (Regex.IsMatch(s, @"^\s*\[#|^\s*DL:|^\s*ETA:")) return true;
        return false;
    }
}
