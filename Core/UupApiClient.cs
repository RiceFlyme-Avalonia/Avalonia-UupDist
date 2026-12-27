using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace UupDist.Core;

/// <summary>UUP dump API 客户端（对接 uupdump.net 公开 API）
/// 真实流程：选 build → 选语言 → 选版本 → 下载脚本包</summary>
public class UupApiClient
{
    private const string BaseUrl = "https://api.uupdump.net";
    // 中文镜像站：无 JSON API，兜底时解析 known.php 服务端渲染的 HTML 表格
    private const string CnBaseUrl = "https://uupdump.cn";
    private readonly HttpClient _http;
    // 预检专用短超时客户端：只读响应头，不下载正文，用于快速判断是否离线
    private readonly HttpClient _probe;

    /// <summary>构建查询整体上限 30 秒：超时即判定失败，不再空等或重试翻倍等待。</summary>
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);

    public UupApiClient()
    {
        // 主请求超时 30 秒：超过即按查询失败处理，避免长时间挂起
        _http = new HttpClient { Timeout = QueryTimeout };
        _http.DefaultRequestHeaders.Add("User-Agent", "UupDist/1.0");
        _probe = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        _probe.DefaultRequestHeaders.Add("User-Agent", "UupDist/1.0");
    }

    /// <summary>快速探测 API 主机是否可达（只取响应头，不下载正文）。不可达 / DNS 失败 / 超时返回 false。</summary>
    public async Task<bool> IsReachableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var resp = await _probe.GetAsync($"{BaseUrl}/listid.php",
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (IsOffline(ex))
        {
            return false;
        }
    }

    /// <summary>判断异常是否属于离线 / 网络不可达类（DNS、连接拒绝、SSL、超时、Socket 错误）。</summary>
    public static bool IsOffline(Exception ex)
    {
        return ex switch
        {
            HttpRequestException => true,
            SocketException => true,
            TaskCanceledException { CancellationToken: { IsCancellationRequested: false } } => true,
            _ => ex.InnerException is SocketException or HttpRequestException,
        };
    }

    /// <summary>获取指定 Windows 版本的最新构建列表。
    /// 主源 listid.php（本地数据库全量）；结果为空时回退 fetchupd.php（直连 Windows Update 取最新）。</summary>
    public async Task<List<UupBuildInfo>> GetLatestBuildsAsync(WinVersion version, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(QueryTimeout);
        var token = cts.Token;
        try
        {
            return await GetLatestBuildsCoreAsync(version, token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 非用户主动取消：30 秒上限内未返回构建，按查询失败处理
            throw new QueryTimeoutException();
        }
    }

    private async Task<List<UupBuildInfo>> GetLatestBuildsCoreAsync(WinVersion version, CancellationToken cancellationToken = default)
    {
        var result = new List<UupBuildInfo>();

        // 主源：直接读取 known.php 分类直链（服务端渲染 HTML 表格），不再走 JSON listid。
        var category = VersionCatalog.Category(version);
        try
        {
            string html = await GetKnownHtmlAsync(category, cancellationToken);
            result.AddRange(ParseKnownHtml(html));
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 主源失败继续兜底 */ }

        // 兜底源：分类直链未命中时，直连 Windows Update 拉该基线最新构建。
        if (result.Count == 0)
        {
            var fallback = await FetchUpdFallbackAsync(VersionCatalog.MajorBuild(version), cancellationToken);
            result.AddRange(fallback);
        }

        // 第二兜底：官方源不可达时，解析中文镜像站同分类 known.php 表格。
        if (result.Count == 0)
        {
            result.AddRange(await FetchCnMirrorAsync(category, cancellationToken));
        }

        // 不去重数量上限：返回分类下全部可用构建；架构保留 amd64 与 arm64。
        return result
            .GroupBy(b => b.BuildId + "|" + b.Arch)
            .Select(g => g.First())
            .OrderByDescending(b => ParseBuildNumber(b.BuildId))
            .ToList();
    }

    /// <summary>抓取 known.php 分类列表 HTML。</summary>
    private async Task<string> GetKnownHtmlAsync(string category, CancellationToken cancellationToken)
    {
        string url = $"https://uupdump.net/known.php?q=category:{category}";
        return await GetJsonWithRetryAsync(url, cancellationToken);
    }

    /// <summary>中文镜像站同分类兜底：官方主源不可达时解析 uupdump.cn 的 known.php 表格。</summary>
    private async Task<List<UupBuildInfo>> FetchCnMirrorAsync(string category, CancellationToken cancellationToken)
    {
        var result = new List<UupBuildInfo>();
        try
        {
            string url = $"{CnBaseUrl}/known.php?q=category:{category}";
            string html = await GetJsonWithRetryAsync(url, cancellationToken);
            result.AddRange(ParseKnownHtml(html, null));
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 镜像不可达/解析失败返回空，不影响主源结果 */ }
        return result;
    }

    /// <summary>带一次重试的 JSON GET；主动取消直接抛出，网络/超时失败间隔 1 秒重试一次。</summary>
    private async Task<string> GetJsonWithRetryAsync(string url, CancellationToken cancellationToken)
    {
        Exception? last = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return await _http.GetStringAsync(url, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (IsOffline(ex))
            {
                last = ex;
                if (attempt == 0) await Task.Delay(1000, cancellationToken);
            }
        }
        throw last ?? new Exception("查询构建列表失败");
    }

    /// <summary>解析 listid.php 返回的 builds 数组，按正式版规则筛选。</summary>
    private List<UupBuildInfo> ParseListId(JsonElement root, string majorBuild)
    {
        var result = new List<UupBuildInfo>();
        if (!root.TryGetProperty("response", out var respObj) ||
            !respObj.TryGetProperty("builds", out var builds))
            return result;

        foreach (var b in builds.EnumerateArray())
        {
            string buildId = b.TryGetProperty("build", out var bd) ? (bd.GetString() ?? "") : "";
            string title = b.TryGetProperty("title", out var td) ? (td.GetString() ?? "") : "";
            string arch = b.TryGetProperty("arch", out var ad) ? (ad.GetString() ?? "amd64") : "amd64";
            string uuid = b.TryGetProperty("uuid", out var ud) ? (ud.GetString() ?? "") : "";
            long created = 0;
            if (b.TryGetProperty("created", out var c) && c.ValueKind == JsonValueKind.Number)
                created = c.GetInt64();

            if (!IsBuildWanted(arch, buildId, title, majorBuild)) continue;

            result.Add(new UupBuildInfo
            {
                BuildId = buildId,
                Version = title,
                Arch = arch,
                DateAdded = created > 0 ? DateTimeOffset.FromUnixTimeSeconds(created).ToString("yyyy-MM-dd") : "",
                Title = title,
                Uuid = uuid,
            });
        }
        return result;
    }

    /// <summary>兜底：直连 Windows Update 拉取指定基线的最新零售通道构建（fetchupd.php）。</summary>
    private async Task<List<UupBuildInfo>> FetchUpdFallbackAsync(string majorBuild, CancellationToken cancellationToken)
    {
        var result = new List<UupBuildInfo>();
        try
        {
            string url = $"{BaseUrl}/fetchupd.php?arch=amd64&ring=Retail&flight=Active&build={majorBuild}";
            string json = await _http.GetStringAsync(url, cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("response", out var resp) ||
                !resp.TryGetProperty("updateArray", out var updates))
                return result;

            foreach (var u in updates.EnumerateArray())
            {
                string buildId = u.TryGetProperty("foundBuild", out var fb) ? (fb.GetString() ?? "") : "";
                string title = u.TryGetProperty("updateTitle", out var ut) ? (ut.GetString() ?? "") : "";
                string arch = u.TryGetProperty("arch", out var ar) ? (ar.GetString() ?? "amd64") : "amd64";
                string uuid = u.TryGetProperty("updateId", out var uid) ? (uid.GetString() ?? "") : "";

                if (!IsBuildWanted(arch, buildId, title, majorBuild)) continue;

                result.Add(new UupBuildInfo
                {
                    BuildId = buildId,
                    Version = title,
                    Arch = arch,
                    DateAdded = "",
                    Title = title,
                    Uuid = uuid,
                });
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 兜底源限流(429)/无结果(500)时返回空，由上层提示未找到构建 */ }
        return result;
    }

    /// <summary>兜底：解析镜像站 / 分类直链 known.php 表格 HTML，提取 amd64、arm64 候选构建。</summary>
    private static List<UupBuildInfo> ParseKnownHtml(string html, string? majorBuild = null)
    {
        var result = new List<UupBuildInfo>();
        if (string.IsNullOrWhiteSpace(html)) return result;

        var rowMatches = System.Text.RegularExpressions.Regex.Matches(
            html, "<tr[^>]*>(.*?)</tr>", System.Text.RegularExpressions.RegexOptions.Singleline);

        foreach (System.Text.RegularExpressions.Match row in rowMatches)
        {
            string rowHtml = row.Groups[1].Value;

            var uuidMatch = System.Text.RegularExpressions.Regex.Match(
                rowHtml, @"selectlang\.php\?id=([0-9a-fA-F-]{36})");
            if (!uuidMatch.Success) continue;
            string uuid = uuidMatch.Groups[1].Value;

            var linkMatch = System.Text.RegularExpressions.Regex.Match(
                rowHtml, @"<a[^>]*>(.*?)</a>", System.Text.RegularExpressions.RegexOptions.Singleline);
            string title = linkMatch.Success ? StripHtml(linkMatch.Groups[1].Value) : "";

            var buildMatch = System.Text.RegularExpressions.Regex.Match(title, @"\((\d+\.\d+)\)");
            if (!buildMatch.Success) continue;
            string buildId = buildMatch.Groups[1].Value;
            if (!string.IsNullOrEmpty(majorBuild) && !buildId.StartsWith(majorBuild)) continue;

            // 架构：表格独立一列，x64 归一为 amd64；保留 arm64；仅排除 x86。
            string archCell = StripHtml(rowHtml);
            string arch = archCell.Contains("arm64", StringComparison.OrdinalIgnoreCase) ? "arm64"
                : archCell.Contains("x86", StringComparison.OrdinalIgnoreCase) ? "x86" : "amd64";
            if (arch == "x86") continue;

            if (!IsBuildWanted(arch, buildId, title, majorBuild)) continue;

            var dateMatch = System.Text.RegularExpressions.Regex.Match(archCell, @"(\d{4}-\d{2}-\d{2})");
            string date = dateMatch.Success ? dateMatch.Groups[1].Value : "";

            result.Add(new UupBuildInfo
            {
                BuildId = buildId,
                Version = title,
                Arch = arch,
                DateAdded = date,
                Title = title,
                Uuid = uuid,
            });
        }
        return result;
    }

    /// <summary>去除 HTML 标签与多余空白。</summary>
    private static string StripHtml(string text)
    {
        var noTags = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", " ");
        return System.Net.WebUtility.HtmlDecode(noTags).Trim();
    }

    /// <summary>正式版筛选规则：保留 amd64 / arm64，排除预览/服务栈/语言包/CPC 等非正式条目。</summary>
    private static bool IsBuildWanted(string arch, string buildId, string title, string? majorBuild)
    {
        if (arch != "amd64" && arch != "arm64") return false;
        if (string.IsNullOrEmpty(buildId)) return false;
        if (!string.IsNullOrEmpty(majorBuild) && !buildId.StartsWith(majorBuild)) return false;
        string[] exclude =
        {
            "Insider Preview", "Preview Update", "Update Stack Package", "OOBE",
            "Azure Stack", "Hotpatch", "Language Pack", "Features on Demand", "CPC OS",
            "Beta Channel", "Release Preview", "Canary Channel", "Cumulative Update",
        };
        foreach (var ex in exclude)
            if (title.Contains(ex)) return false;

        bool isRelease = title.Contains("Windows 11, version")
            || title.Contains("Windows 10, version")
            || title.Contains("Windows Server");
        return isRelease;
    }

    /// <summary>获取指定构建的语言列表（兼容 langFancyNames 为对象字典或数组；空则回退镜像站 HTML 选项）</summary>
    public async Task<Dictionary<string, string>> GetLanguagesAsync(string uuid, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string url = $"{BaseUrl}/listlangs.php?id={uuid}";
            var resp = await _http.GetStringAsync(url, cancellationToken);
            using var doc = JsonDocument.Parse(resp);
            if (doc.RootElement.TryGetProperty("response", out var respObj))
            {
                if (respObj.TryGetProperty("langFancyNames", out var langs))
                {
                    if (langs.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in langs.EnumerateObject())
                            result[prop.Name] = prop.Value.GetString() ?? prop.Name;
                    }
                    else if (langs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in langs.EnumerateArray())
                        {
                            var (code, name) = ReadLangElement(el);
                            if (code != null) result[code] = name ?? code;
                        }
                    }
                }

                // 兜底：langFancyNames 为空时，用 langList 仅代码补入
                if (result.Count == 0 && respObj.TryGetProperty("langList", out var langList) &&
                    langList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var codeEl in langList.EnumerateArray())
                    {
                        string? c = codeEl.ValueKind == JsonValueKind.String ? codeEl.GetString() : null;
                        if (c != null) result[c] = c;
                    }
                }
            }
        }
        catch { /* 接口失败进入镜像站 HTML 兜底 */ }

        // 镜像站兜底：api 不识别镜像 uuid 时，解析 selectlang.php HTML 的 <option> 语言项
        if (result.Count == 0)
        {
            try
            {
                string cnHtml = await _http.GetStringAsync($"{CnBaseUrl}/selectlang.php?id={uuid}", cancellationToken);
                var optMatches = System.Text.RegularExpressions.Regex.Matches(
                    cnHtml, "<option[^>]*value=\"([^\"]+)\"[^>]*>([^<]+)</option>");
                foreach (System.Text.RegularExpressions.Match m in optMatches)
                {
                    string code = m.Groups[1].Value;
                    string name = System.Net.WebUtility.HtmlDecode(m.Groups[2].Value.Trim());
                    if (!string.IsNullOrWhiteSpace(code)) result[code] = name;
                }
            }
            catch { /* 仍为空则返回空字典 */ }
        }
        return result;
    }

    /// <summary>读取语言数组元素：兼容 [代码, 名称] 数组与含 lang/fancyName 属性的对象。</summary>
    private static (string? code, string? name) ReadLangElement(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            var arr = el.EnumerateArray().ToList();
            string? code = arr.Count > 0 ? arr[0].GetString() : null;
            string? name = arr.Count > 1 ? arr[1].GetString() : code;
            return (code, name);
        }
        if (el.ValueKind == JsonValueKind.Object)
        {
            string? code = null, name = null;
            foreach (var p in el.EnumerateObject())
            {
                switch (p.Name.ToLowerInvariant())
                {
                    case "lang": case "langcode": case "code": case "language": code = p.Value.GetString(); break;
                    case "fancyname": case "name": case "description": name = p.Value.GetString(); break;
                }
            }
            return (code, name ?? code);
        }
        return (null, null);
    }

    /// <summary>获取指定构建+语言的版本列表（兼容对象字典/数组；空则返回空字典）</summary>
    public async Task<Dictionary<string, string>> GetEditionsAsync(string uuid, string lang)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string url = $"{BaseUrl}/listeditions.php?id={uuid}&lang={lang}";
            var resp = await _http.GetStringAsync(url);
            using var doc = JsonDocument.Parse(resp);
            if (!doc.RootElement.TryGetProperty("response", out var respObj) ||
                !respObj.TryGetProperty("editionFancyNames", out var editions))
                return result;

            if (editions.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in editions.EnumerateObject())
                    result[prop.Name] = prop.Value.GetString() ?? prop.Name;
            }
            else if (editions.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in editions.EnumerateArray())
                {
                    var (code, name) = ReadEditionElement(el);
                    if (code != null) result[code] = name ?? code;
                }
            }
        }
        catch { /* 返回空字典，由上层固定版本勾选兜底 */ }
        return result;
    }

    /// <summary>读取版本数组元素：兼容 [代码, 名称] 数组与含 edition/fancyName 属性的对象。</summary>
    private static (string? code, string? name) ReadEditionElement(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            var arr = el.EnumerateArray().ToList();
            string? code = arr.Count > 0 ? arr[0].GetString() : null;
            string? name = arr.Count > 1 ? arr[1].GetString() : code;
            return (code, name);
        }
        if (el.ValueKind == JsonValueKind.Object)
        {
            string? code = null, name = null;
            foreach (var p in el.EnumerateObject())
            {
                switch (p.Name.ToLowerInvariant())
                {
                    case "edition": case "editionid": case "code": case "sku": code = p.Value.GetString(); break;
                    case "fancyname": case "name": case "description": name = p.Value.GetString(); break;
                }
            }
            return (code, name ?? code);
        }
        return (null, null);
    }

    /// <summary>下载 aria2 下载脚本（文本格式，包含所有文件链接）</summary>
    public async Task<string> DownloadAria2ScriptAsync(string uuid, string lang, string edition)
    {
        // 加 aria2=2 参数，返回 aria2 格式的下载脚本（文本文件）
        string url = $"https://uupdump.net/get.php?id={uuid}&pack={lang}&edition={edition}&aria2=2";
        var content = await _http.GetStringAsync(url);
        if (string.IsNullOrEmpty(content) || content.Length < 100)
            throw new Exception("下载的 aria2 脚本内容为空或太小");
        return content;
    }

    /// <summary>
    /// 校验 aria2 脚本索引是否就绪：必须含真实下载链接与 out= 文件名；
    /// 检测官方错误标记 #UUPDUMP_ERROR:。返回 (是否就绪, 提示信息)。
    /// 最新构建有时尚未完成文件索引，脚本里可能只有空壳、没有链接/文件名/校验值。
    /// </summary>
    public static (bool ok, string message) ValidateAria2Index(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return (false, "aria2 脚本为空，该构建尚未提供文件索引。");

        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        int linkCount = lines.Count(l => l.TrimStart().StartsWith("http"));
        int outCount = lines.Count(l => l.TrimStart().StartsWith("out="));

        // 官方错误标记：#UUPDUMP_ERROR: <原因>
        var errLine = lines.FirstOrDefault(l => l.Contains("#UUPDUMP_ERROR:", StringComparison.OrdinalIgnoreCase));
        if (errLine != null)
        {
            string reason = errLine[(errLine.IndexOf(":", StringComparison.OrdinalIgnoreCase) + 1)..].Trim();
            return (false, $"服务器返回错误：{reason}");
        }

        if (linkCount == 0 || outCount == 0)
            return (false, "该构建尚未做好文件索引（缺少下载链接或文件名），请稍后重试或选择其他构建。");

        return (true, $"索引就绪：{linkCount} 个文件。");
    }

    /// <summary>把 BuildId 字符串（如 "26100.994"）解析成可比较的数字</summary>
    private static long ParseBuildNumber(string buildId)
    {
        var parts = buildId.Split('.');
        if (parts.Length >= 2 && long.TryParse(parts[0], out long major) && long.TryParse(parts[1], out long minor))
            return major * 100000 + minor;
        return 0;
    }
}
