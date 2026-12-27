using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace UupDist.Core;

/// <summary>单个 install.wim 索引（版本）解析结果。</summary>
public sealed class WimIndexInfo
{
    public int Index { get; set; }
    public string EditionId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Build { get; set; } = "";
    public string SpBuild { get; set; } = "";

    /// <summary>版本号标签，如 26300.10253。</summary>
    public string BuildLabel => string.IsNullOrWhiteSpace(SpBuild) ? Build : $"{Build}.{SpBuild}";
}

/// <summary>wimlib 多索引拆分-合并-标记处理结果。</summary>
public sealed class WimRepackResult
{
    public string NewWimPath { get; set; } = "";
    public List<WimIndexInfo> Indexes { get; set; } = new();
    public bool Repacked { get; set; }
}

/// <summary>
/// install.wim 多索引处理：索引多于 1 时，用 wimlib-imagex 逐索引导出为单索引分卷，
/// 把版本名与版本号写入 Name/Description 后，再合并回单个 install.wim。
/// </summary>
public sealed class WimIndexService
{
    private const string RefToolDir = @"D:\ISO\Config\uup\19045.6575";
    private readonly string _wimlib = Path.Combine(RefToolDir, "bin", "wimlib-imagex.exe");

    private readonly Action<string> _log;

    public WimIndexService(Action<string> log)
    {
        _log = log ?? (_ => { });
    }

    private bool WimlibAvailable => File.Exists(_wimlib);

    /// <summary>解析 install.wim 的全部索引（版本/名称/描述/构建号）。</summary>
    public async Task<List<WimIndexInfo>> InspectAsync(string wimPath)
    {
        var result = new List<WimIndexInfo>();
        if (!File.Exists(wimPath) || !WimlibAvailable) return result;

        string output = await RunWimlibAsync("info", $"\"{wimPath}\"");
        WimIndexInfo? current = null;

        foreach (var raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("Index:", StringComparison.OrdinalIgnoreCase))
            {
                current = new WimIndexInfo();
                if (Regex.Match(line, @"Index:\s+(\d+)").Groups[1].Success &&
                    int.TryParse(Regex.Match(line, @"(\d+)").Groups[1].Value, out int idx))
                    current.Index = idx;
                result.Add(current);
                continue;
            }

            if (current == null) continue;

            if (line.StartsWith("Name:", StringComparison.OrdinalIgnoreCase))
                current.Name = Regex.Match(line, @"Name:\s+(.*)").Groups[1].Value.Trim();
            else if (line.StartsWith("Description:", StringComparison.OrdinalIgnoreCase))
                current.Description = Regex.Match(line, @"Description:\s+(.*)").Groups[1].Value.Trim();
            else if (line.StartsWith("Edition ID:", StringComparison.OrdinalIgnoreCase))
                current.EditionId = Regex.Match(line, @"Edition ID:\s+(.*)").Groups[1].Value.Trim();
            else if (line.StartsWith("Build:", StringComparison.OrdinalIgnoreCase))
                current.Build = Regex.Match(line, @"Build:\s+(.*)").Groups[1].Value.Trim();
            else if (line.StartsWith("Service Pack Build:", StringComparison.OrdinalIgnoreCase))
                current.SpBuild = Regex.Match(line, @"Service Pack Build:\s+(.*)").Groups[1].Value.Trim();
        }

        return result;
    }

    /// <summary>
    /// 拆分单索引分卷 → 标记版本名/版本号 → 合并为新 install.wim。
    /// 单索引时原样返回（不做重排）。返回新 wim 路径与索引清单。
    /// </summary>
    public async Task<WimRepackResult> SplitTagMergeAsync(string srcWim, string workDir)
    {
        var repack = new WimRepackResult();
        if (!File.Exists(srcWim) || !WimlibAvailable)
        {
            repack.NewWimPath = srcWim;
            return repack;
        }

        var indexes = await InspectAsync(srcWim);
        repack.Indexes = indexes;
        if (indexes.Count == 0)
        {
            repack.NewWimPath = srcWim;
            return repack;
        }

        // 单索引无需拆分-合并；直接返回原 wim
        if (indexes.Count == 1)
        {
            repack.NewWimPath = srcWim;
            repack.Repacked = false;
            _log("  仅含单个版本索引，跳过拆分-合并");
            return repack;
        }

        string tagDir = Path.Combine(workDir, "_wim_tag");
        Directory.CreateDirectory(tagDir);
        string finalWim = Path.Combine(tagDir, "install_tagged.wim");

        _log($"  检测到 {indexes.Count} 个版本索引，开始逐索引导出-标记-合并...");

        try
        {
            if (File.Exists(finalWim)) File.Delete(finalWim);

            // 逐索引导出到新 wim：首卷创建，后续追加；wimlib 对共享文件做去重压缩
            foreach (var img in indexes)
            {
                string friendly = FriendlyName(img);
                string displayName = $"{friendly} {img.BuildLabel}".Trim();
                string displayDesc = $"{friendly} (Build {img.BuildLabel})";

                _log($"    索引 {img.Index}：{displayName}");
                await RunWimlibAsync(
                    "export",
                    $"\"{srcWim}\" {img.Index} \"{finalWim}\" \"{displayName}\" \"{displayDesc}\" --compress=LZX --nocheck");

                if (!File.Exists(finalWim))
                    throw new Exception("合并后的 install.wim 未生成");
            }

            repack.NewWimPath = finalWim;
            repack.Repacked = true;
            _log($"  ✓ 多版本索引已合并标记：{finalWim}");
            return repack;
        }
        finally
        {
            // 中间分卷目录（如复用兜底路径）清理；保留标记后的 finalWim
            try { var parts = Path.Combine(tagDir, "_wim_parts"); if (Directory.Exists(parts)) Directory.Delete(parts, true); } catch { }
        }
    }

    /// <summary>
    /// 提交后的映像用 wimlib 重新导出为 LZX 最高压缩并重建跨索引单实例。
    /// dism /Unmount /Commit 重打包的 LZX 压缩率低于 wimlib 原打包，会使 wim 体积膨胀；
    /// 重建可收回这部分体积。失败时由调用方保留提交结果。
    /// </summary>
    public async Task<WimRepackResult> RebuildAsync(string srcWim, string workDir)
    {
        var repack = new WimRepackResult();
        if (!File.Exists(srcWim) || !WimlibAvailable)
        {
            repack.NewWimPath = srcWim;
            return repack;
        }

        var indexes = await InspectAsync(srcWim);
        repack.Indexes = indexes;
        if (indexes.Count == 0)
        {
            repack.NewWimPath = srcWim;
            return repack;
        }

        string rebuildDir = Path.Combine(workDir, "_wim_rebuild");
        Directory.CreateDirectory(rebuildDir);
        string finalWim = Path.Combine(rebuildDir, "install_rebuilt.wim");

        try
        {
            if (File.Exists(finalWim)) File.Delete(finalWim);

            foreach (var img in indexes)
            {
                string friendly = FriendlyName(img);
                string displayName = $"{friendly} {img.BuildLabel}".Trim();
                string displayDesc = $"{friendly} (Build {img.BuildLabel})";

                await RunWimlibAsync(
                    "export",
                    $"\"{srcWim}\" {img.Index} \"{finalWim}\" \"{displayName}\" \"{displayDesc}\" --compress=LZX --nocheck");

                if (!File.Exists(finalWim))
                    throw new Exception("重建后的 install.wim 未生成");
            }

            repack.NewWimPath = finalWim;
            repack.Repacked = true;
            _log("  ✓ 已重建最高压缩映像（LZX，跨索引单实例）");
            return repack;
        }
        finally
        {
            // 中间目录保留最终 wim，由调用方移动回原路径；清理临时分卷
            try { var parts = Path.Combine(rebuildDir, "_wim_parts"); if (Directory.Exists(parts)) Directory.Delete(parts, true); } catch { }
        }
    }

    /// <summary>Edition ID → 友好版本名；识别不到时回退到原 Name。</summary>
    private string FriendlyName(WimIndexInfo img)
    {
        switch (img.EditionId.ToLowerInvariant())
        {
            case "professional": return "Windows 11 Pro";
            case "professionaln": return "Windows 11 Pro N";
            case "enterprise": return "Windows 11 Enterprise";
            case "enterprisen": return "Windows 11 Enterprise N";
            case "iotenterprise": return "Windows 11 IoT Enterprise";
            case "professionalworkstation": return "Windows 11 Pro for Workstations";
            case "education": return "Windows 11 Education";
            case "educationn": return "Windows 11 Education N";
            case "core": return "Windows 11 Home";
            case "coren": return "Windows 11 Home N";
            case "corecountryspecific": return "Windows 11 Home China";
            case "cloud": return "Windows 11 Cloud";
            case "cloudedition": return "Windows 11 Cloud";
            default:
                return string.IsNullOrWhiteSpace(img.Name) ? img.EditionId : img.Name;
        }
    }

    /// <summary>运行 wimlib-imagex，合并标准输出；非零退出码抛异常。</summary>
    private async Task<string> RunWimlibAsync(string command, string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _wimlib,
            Arguments = $"{command} {arguments}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var p = Process.Start(psi);
        if (p == null) throw new Exception("无法启动 wimlib-imagex");

        string stdout = await p.StandardOutput.ReadToEndAsync();
        string stderr = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();

        if (p.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new Exception($"wimlib-imagex {command} 退出码 {p.ExitCode}：{detail.Trim()}");
        }

        return stdout;
    }
}
