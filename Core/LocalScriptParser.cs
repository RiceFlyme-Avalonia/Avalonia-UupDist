using System.Text;
using System.Text.RegularExpressions;

namespace UupDist.Core;

/// <summary>
/// 解析本地已下载的 uup_download_windows.cmd：
/// 从 get.php 参数与 title 行提取 UUID / 构建号 / 架构 / 语言 / 请求版本清单。
/// 脚本由 uupdump.net 生成，字段位置稳定；解析失败时 <see cref="LocalScriptInfo.IsValid"/> 为 false。
/// </summary>
public static class LocalScriptParser
{
    static LocalScriptParser() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static readonly Encoding Gbk = Encoding.GetEncoding(936);

    private static readonly Regex UuidRegex = new(
        @"id=([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
        RegexOptions.IgnoreCase);

    private static readonly Regex TitleRegex = new(
        @"title\s+(\d+\.\d+)_([a-z0-9]+)_([a-z0-9\-]+)_",
        RegexOptions.IgnoreCase);

    private static readonly Regex EditionRegex = new(
        @"edition=([^\r\n&]+)", RegexOptions.IgnoreCase);

    /// <summary>读取脚本文本（UTF-8 优先，回退 GBK），避免 cmd 内中文注释导致乱码。</summary>
    private static string ReadScript(string path)
    {
        var bytes = File.ReadAllBytes(path);
        // 带 BOM 的 UTF-8 直接解码；无 BOM 按 UTF-8 严格试探，失败再走 GBK。
        try
        {
            var utf8 = new UTF8Encoding(false, true);
            return utf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Gbk.GetString(bytes);
        }
    }

    /// <summary>解析脚本；返回结果，<see cref="LocalScriptInfo.IsValid"/> 标识字段是否齐全。</summary>
    public static LocalScriptInfo Parse(string scriptPath)
    {
        var info = new LocalScriptInfo { ScriptPath = scriptPath };
        if (!File.Exists(scriptPath)) return info;

        string text = ReadScript(scriptPath);

        var uuid = UuidRegex.Match(text);
        if (uuid.Success) info.Uuid = uuid.Groups[1].Value.ToLowerInvariant();

        var title = TitleRegex.Match(text);
        if (title.Success)
        {
            info.BuildId = title.Groups[1].Value;
            info.Arch = title.Groups[2].Value.ToLowerInvariant();
            info.Lang = title.Groups[3].Value.ToLowerInvariant();
        }

        // 版本清单：edition=professional%%3Bcorecountryspecific，%%3B 是 cmd 内转义的分号
        foreach (Match ed in EditionRegex.Matches(text))
        {
            var raw = ed.Groups[1].Value.Replace("%%3B", ";", StringComparison.OrdinalIgnoreCase)
                                        .Replace("%3B", ";", StringComparison.OrdinalIgnoreCase);
            foreach (var e in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!info.Editions.Contains(e, StringComparer.OrdinalIgnoreCase))
                    info.Editions.Add(e.ToLowerInvariant());
            }
        }

        return info;
    }

    /// <summary>版本代码 → 中文显示名（脚本内 edition 参数到 UI 文案的就近映射）。</summary>
    public static string EditionDisplayName(string code) => code.ToLowerInvariant() switch
    {
        "professional" => "专业版",
        "corecountryspecific" => "家庭中文版",
        "enterprise" => "企业版",
        "professionalworkstation" => "专业工作站版",
        "iotenterprise" => "IoT 企业版",
        "education" => "教育版",
        "home" => "家庭版",
        _ => code,
    };
}
