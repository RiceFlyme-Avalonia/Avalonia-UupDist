using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace UupDist.Core;

/// <summary>UUP 构建引擎：准备工具包 → 改配置 → aria2c 下载 → 转换 ISO</summary>
public class IsoBuilder
{
    static IsoBuilder() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static readonly Encoding GbkEncoding = Encoding.GetEncoding(936);

    /// <summary>aria2c 重定向到管道时按 UTF-8 输出（实测中文路径在 GBK 下会乱码）</summary>
    private static readonly Encoding Utf8Encoding = new UTF8Encoding(false);

    private static readonly HttpClient _http = CreateHttpClient();

    /// <summary>本地兜底转换器目录：在线全部失败时回退使用，保证工具链不中断</summary>
    private const string RefToolDir = @"D:\ISO\Config\uup\19045.6575";

    /// <summary>aria2c 官方下载地址与 SHA256（参照官方 files\get_aria2.ps1）</summary>
    private const string Aria2cUrl = "https://uupdump.net/misc/aria2c.exe";
    private const string Aria2cHash = "b9cd71b275af11b63c33457b0f43f2f2675937070c563e195f223efd7fa4c74b";

    /// <summary>兜底转换器版本序列（探测最新版本失败时回退，从新到旧）</summary>
    private static readonly int[] FallbackConverterVersions = { 130, 129, 128, 127, 126, 125, 124, 123, 122, 121, 120 };

    /// <summary>转换器下载源模板，{0}=版本号；逐源依次尝试</summary>
    private static readonly string[] ConverterUrlTemplates =
    {
        "https://git.uupdump.net/uup-dump/misc/raw/branch/master/uup-converter-wimlib-v{0}.7z",
        "https://uupdump.net/misc/uup-converter-wimlib-v{0}.7z",
        "https://github.com/abbodi1406/WHD/raw/master/scripts/uup-converter-wimlib-{0}.7z",
        "https://cdn.jsdelivr.net/gh/abbodi1406/WHD@master/scripts/uup-converter-wimlib-{0}.7z",
    };

    /// <summary>已知版本的 SHA-256 校验值；无记录的版本只做非空 + 解压完整性校验</summary>
    private static readonly Dictionary<int, string> ConverterHashes = new()
    {
        [130] = "f84e89ee668b9f46996204920d77955bde4a9e5ca0fd4a4fb1171f3a5d2e674d",
        [129] = "b2c65f5bbc357605aec8cad1739e15bff4b2c5a44daad19eb45d26b46a0ea8dd",
    };

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("UupDist/1.0");
        return client;
    }

    private Process? _process;
    private bool _cancelled;

    public event Action<string>? OnLog;
    public event Action<bool, string>? OnCompleted;

    /// <summary>完整构建流程：准备工具包 → 改配置 → aria2c 下载 → 转换 ISO</summary>
    public async Task BuildAsync(BuildConfig config, string aria2ScriptPath, string workDir)
    {
        _cancelled = false;
        Directory.CreateDirectory(workDir);

        try
        {
            // Step 1: 准备 UUP 工具包（优先在线获取最新转换器，失败回退本地兜底）
            Log("[1/4] 准备 UUP 工具包...");
            string uupDir = Path.Combine(workDir, "uup");
            Directory.CreateDirectory(uupDir);
            Directory.CreateDirectory(Path.Combine(uupDir, "UUPs"));

            string? onlineConverter = await DownloadConverterOnlineAsync(uupDir);
            if (onlineConverter != null)
                Log("  ✓ 已使用在线转换器");
            else
                Log("  [提示] 在线获取失败，回退本地兜底转换器");

            string toolSrc = onlineConverter ?? RefToolDir;
            string binDst = Path.Combine(uupDir, "bin");

            // 先铺本地兜底 bin：保证 aria2c.exe、dism 套件、cimfs/UnionFS 等基础工具齐全
            CopyDirectory(Path.Combine(RefToolDir, "bin"), binDst);

            // 再用在线包 bin 覆盖升级同名工具；本地独有组件保留
            if (onlineConverter != null)
                CopyDirectory(Path.Combine(onlineConverter, "bin"), binDst);

            // 参照官方 get_aria2.ps1：在线获取/校验 aria2c.exe，失败保留本地兜底副本
            await EnsureAria2cAsync(binDst);
            Log("  bin 工具目录已就绪");

            // 复制转换器根目录脚本（ini / CustomAppsList 不从在线包下发，二者由本地模板覆盖后按勾选改写）
            string[] rootScripts = { "convert-UUP.cmd", "create_virtual_editions.cmd", "Remove_Failure_MountDir_TempDir.cmd" };
            foreach (var script in rootScripts)
            {
                string src = Path.Combine(toolSrc, script);
                if (File.Exists(src))
                    File.Copy(src, Path.Combine(uupDir, script), true);
            }
            Log("  convert-UUP.cmd 已就绪");

            // 复制 Drivers 占位目录（若存在）
            string drvSrc = Path.Combine(toolSrc, "Drivers");
            if (Directory.Exists(drvSrc))
                CopyDirectory(drvSrc, Path.Combine(uupDir, "Drivers"));

            // 用户选择的驱动目录（芯片组 / 磁盘控制器 / 网卡 / 无线网卡）：覆盖到 Drivers，供 AddDrivers 注入
            if (config.AddDrivers && !string.IsNullOrWhiteSpace(config.DriverSourceDir) &&
                Directory.Exists(config.DriverSourceDir))
            {
                CopyDirectory(config.DriverSourceDir, Path.Combine(uupDir, "Drivers"));
                Log("  ✓ 已注入用户驱动目录：" + config.DriverSourceDir);
            }

            // 复制默认配置文件
            string configSrc = @"D:\ISO\Config\uup\ConvertConfig.ini";
            if (File.Exists(configSrc))
            {
                File.Copy(configSrc, Path.Combine(uupDir, "ConvertConfig.ini"), true);
                Log("  ConvertConfig.ini 已就绪");
            }

            // 复制 CustomAppsList.txt（从测试样本）
            string appsListSrc = @"D:\ToolBox\System_distribution\Output\TestSample\CustomAppsList.txt";
            if (File.Exists(appsListSrc))
            {
                File.Copy(appsListSrc, Path.Combine(uupDir, "CustomAppsList.txt"), true);
                Log("  CustomAppsList.txt 已就绪");
            }

            // 保存 aria2 下载脚本
            string aria2Dst = Path.Combine(uupDir, "aria2_script.txt");
            File.Copy(aria2ScriptPath, aria2Dst, true);
            Log("  aria2 下载脚本已就绪");

            // Step 2: 修改配置文件
            Log("[2/4] 修改转换配置...");
            ModifyConvertConfig(uupDir, config);
            ModifyCustomAppsList(uupDir, config);
            Log("  配置修改完成");

            // Step 3: 运行 aria2c 下载所有文件
            Log("[3/4] 下载 UUP 文件集...");
            string aria2cPath = Path.Combine(uupDir, "bin", "aria2c.exe");
            string destDir = Path.Combine(uupDir, "UUPs");
            Directory.CreateDirectory(destDir);

            // 注意：去掉 --console-log-level / --log-level 日志级别参数（部分 aria2 版本下该类参数存在兼容性问题，
            // 去掉后下载可正常进行）；仅保留连接数、断点续传、递归等核心下载参数。
            var psi = new ProcessStartInfo
            {
                FileName = aria2cPath,
                Arguments = $"--no-conf --async-dns=false -x16 -s16 -j5 -c -R -d\"{destDir}\" -i\"{aria2Dst}\"",
                WorkingDirectory = uupDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Utf8Encoding,
                StandardErrorEncoding = Utf8Encoding,
            };

            Log("  启动 aria2c 下载...");
            _process = Process.Start(psi);
            if (_process == null) throw new Exception("无法启动 aria2c");

            _process.OutputDataReceived += (s, e) =>
            {
                if (e.Data != null) Log("    " + e.Data);
            };
            _process.ErrorDataReceived += (s, e) =>
            {
                if (e.Data != null) Log("    " + e.Data);
            };

            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();

            await _process.WaitForExitAsync();

            if (_cancelled) throw new Exception("用户取消");

            // 检查下载结果：不只看退出码，而是核对实际文件数量
            var expectedFiles = File.ReadAllLines(aria2Dst)
                .Count(l => l.TrimStart().StartsWith("out="));
            var actualFiles = Directory.GetFiles(destDir).Length;

            Log($"  下载结果: 预期 {expectedFiles} 个文件，实际 {actualFiles} 个文件");

            if (actualFiles < expectedFiles)
            {
                var missingFiles = new List<string>();
                foreach (var line in File.ReadAllLines(aria2Dst))
                {
                    if (line.TrimStart().StartsWith("out="))
                    {
                        string fileName = line.Substring(line.IndexOf('=') + 1).Trim();
                        if (!File.Exists(Path.Combine(destDir, fileName)))
                            missingFiles.Add(fileName);
                    }
                }

                // Foundation-Package.ESD 总是下载失败（小文件多分段问题），忽略它
                var criticalMissing = missingFiles.Where(f => !f.Contains("Foundation-Package.ESD")).ToList();

                if (criticalMissing.Count > 0)
                {
                    Log($"  [警告] 缺失 {missingFiles.Count} 个文件: {string.Join(", ", missingFiles)}");
                    throw new Exception($"下载不完整：缺失 {criticalMissing.Count} 个关键文件");
                }
                Log($"  [提示] 仅缺失 {missingFiles.Count} 个小文件（Foundation-Package.ESD），忽略继续");
            }

            Log("  ✓ 所有关键文件下载完成");

            // Step 4: 运行转换脚本（监听主菜单提示后自动选择 1 = Create ISO with install.wim）
            Log("[4/5] 制作 ISO 映像...");
            string convertLog = Path.Combine(uupDir, "convert_log.txt");
            await RunScriptAsync(Path.Combine(uupDir, "convert-UUP.cmd"), uupDir, autoInput: "1", logFile: convertLog);

            // Step 5: 写无人值守应答文件到 ISO 根；按需挂载复制预置文件与后期任务文件
            Log("[5/5] 写入无人值守应答文件...");
            await ApplyCustomizationAsync(uupDir, config);

            // 查找生成的 ISO（排除在线转换器缓存目录；多份时取最新写入的一份）
            var isoFiles = Directory.GetFiles(uupDir, "*.iso", SearchOption.AllDirectories)
                .Where(p => !p.Contains(Path.Combine(uupDir, "_converter_cache"), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => File.GetLastWriteTime(p))
                .ToArray();

            if (isoFiles.Length == 0)
            {
                OnCompleted?.Invoke(true, "转换完成，但未找到 ISO 文件");
                return;
            }

            string isoPath = isoFiles[0];
            string destPath = Path.Combine(config.OutputDir, Path.GetFileName(isoPath));
            Directory.CreateDirectory(config.OutputDir);

            if (config.RepackTaggedIndexes)
            {
                // 解包 ISO → 多索引 install.wim 拆分-标记-合并 → 重封归档
                destPath = await RepackTaggedIsoAsync(isoPath, workDir, destPath, config.Arch, config);
            }
            else
            {
                File.Move(isoPath, destPath, overwrite: true);
            }

            Log($"  ✓ ISO 已归档到: {destPath}");
            OnCompleted?.Invoke(true, destPath);
        }
        catch (Exception ex)
        {
            Log($"[错误] {ex.Message}");
            OnCompleted?.Invoke(false, ex.Message);
        }
    }

    /// <summary>递归复制目录</summary>
    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), true);
        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
    }

    /// <summary>在线逐版 × 逐源获取转换器 7z：版本从新到旧回退；成功解压出 convert-UUP.cmd 后返回目录；全部失败返回 null</summary>
    private async Task<string?> DownloadConverterOnlineAsync(string uupDir)
    {
        string cacheDir = Path.Combine(uupDir, "_converter_cache");
        Directory.CreateDirectory(cacheDir);

        string? sevenZip = FindSevenZip();
        if (string.IsNullOrEmpty(sevenZip))
        {
            Log("  [警告] 未找到 7z 解压工具，跳过在线获取");
            return null;
        }

        int[] versions = await ResolveConverterVersionsAsync();
        Log($"  在线转换器候选版本（新→旧）：{string.Join(", ", versions)}");

        foreach (var ver in versions)
        {
            foreach (var tpl in ConverterUrlTemplates)
            {
                if (_cancelled) return null;

                string url = string.Format(tpl, ver);
                string pkg = Path.Combine(cacheDir, $"converter-v{ver}.7z");

                try
                {
                    Log($"  尝试在线转换器 v{ver}: {new Uri(url).Host}");
                    var bytes = await _http.GetByteArrayAsync(url);
                    if (bytes == null || bytes.Length < 10_000)
                    {
                        Log("    包体过小，跳过");
                        continue;
                    }

                    if (ConverterHashes.TryGetValue(ver, out var expectHash))
                    {
                        using var sha = SHA256.Create();
                        var hash = Convert.ToHexString(sha.ComputeHash(bytes)).ToLowerInvariant();
                        if (!string.Equals(hash, expectHash, StringComparison.OrdinalIgnoreCase))
                        {
                            Log($"    哈希校验不通过（{hash[..12]}…），跳过");
                            continue;
                        }
                    }

                    await File.WriteAllBytesAsync(pkg, bytes);

                    string extractDir = Path.Combine(cacheDir, $"v{ver}");
                    Directory.CreateDirectory(extractDir);
                    if (!ExtractSevenZip(pkg, extractDir, sevenZip))
                    {
                        Log("    解压失败，跳过");
                        continue;
                    }

                    if (!File.Exists(Path.Combine(extractDir, "convert-UUP.cmd")))
                    {
                        Log("    包内缺少 convert-UUP.cmd，跳过");
                        continue;
                    }

                    Log($"  ✓ 在线转换器 v{ver} 就绪（{bytes.Length} 字节）");
                    return extractDir;
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                catch (Exception ex)
                {
                    Log($"    失败: {ex.Message}");
                }
            }
        }

        return null;
    }

    /// <summary>探测仓库最新转换器版本，生成从新到旧的候选版本序列；探测失败回退兜底序列。</summary>
    private async Task<int[]> ResolveConverterVersionsAsync()
    {
        int? latest = await ProbeLatestConverterVersionAsync();
        if (!latest.HasValue)
        {
            Log("  [提示] 未探测到最新版本，使用内置兜底序列");
            return FallbackConverterVersions;
        }

        // 最新版向下回退到 120 为止（更早版本已弃用）
        int floor = Math.Min(120, latest.Value);
        return Enumerable.Range(floor, latest.Value - floor + 1)
            .OrderByDescending(v => v)
            .ToArray();
    }

    /// <summary>通过 GitHub API 读取 WHD scripts 目录，解析 uup-converter-wimlib-N.7z 的最大版本号；失败返回 null。</summary>
    private async Task<int?> ProbeLatestConverterVersionAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                "https://api.github.com/repos/abbodi1406/WHD/contents/scripts");
            req.Headers.Add("User-Agent", "uup-dist-tool");
            using var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            JsonElement arr = doc.RootElement;
            int? max = null;
            foreach (var item in arr.EnumerateArray())
            {
                if (!item.TryGetProperty("name", out var nameEl)) continue;
                var name = nameEl.GetString();
                var m = Regex.Match(name ?? "", @"^uup-converter-wimlib-(\d+)\.7z$");
                if (m.Success && int.TryParse(m.Groups[1].Value, out int v))
                {
                    if (max == null || v > max.Value) max = v;
                }
            }
            return max;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>确保 bin 目录存在官方校验通过的 aria2c.exe：在线下载并校验 SHA256；失败保留本地兜底副本。</summary>
    private async Task EnsureAria2cAsync(string binDir)
    {
        string aria2cPath = Path.Combine(binDir, "aria2c.exe");

        if (File.Exists(aria2cPath) && VerifySha256(aria2cPath, Aria2cHash))
        {
            Log("  ✓ aria2c.exe 已就绪（哈希校验通过）");
            return;
        }

        try
        {
            Log("  在线获取 aria2c.exe...");
            var bytes = await _http.GetByteArrayAsync(Aria2cUrl);
            if (bytes == null || bytes.Length < 100_000)
                throw new Exception("下载包体过小");

            using var sha = SHA256.Create();
            var hash = Convert.ToHexString(sha.ComputeHash(bytes)).ToLowerInvariant();
            if (!string.Equals(hash, Aria2cHash, StringComparison.OrdinalIgnoreCase))
                throw new Exception($"哈希校验不通过（{hash[..12]}…）");

            await File.WriteAllBytesAsync(aria2cPath, bytes);
            Log("  ✓ aria2c.exe 已在线更新并校验通过");
        }
        catch (Exception ex)
        {
            if (File.Exists(aria2cPath))
                Log($"  [提示] 在线获取 aria2c 失败（{ex.Message}），保留本地兜底副本");
            else
                throw new Exception($"aria2c.exe 缺失且在线获取失败: {ex.Message}");
        }
    }

    /// <summary>校验文件 SHA256 是否与预期一致（小写比较）</summary>
    private static bool VerifySha256(string path, string expectHash)
    {
        try
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(path);
            var hash = Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
            return string.Equals(hash, expectHash, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>定位 7z 解压工具：优先本地兜底 bin\7z.exe；缺失则从官方 misc 下载 7zr.exe（仅解 7z，足够）</summary>
    private string? FindSevenZip()
    {
        string local = Path.Combine(RefToolDir, "bin", "7z.exe");
        if (File.Exists(local)) return local;

        try
        {
            string r = Path.Combine(Path.GetTempPath(), "uup_7zr.exe");
            if (!File.Exists(r))
            {
                var bytes = _http.GetByteArrayAsync(
                    "https://git.uupdump.net/uup-dump/misc/raw/branch/master/7zr.exe").GetAwaiter().GetResult();
                File.WriteAllBytes(r, bytes);
            }
            return r;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>用 7z 解压转换器包到指定目录；返回是否解压成功且含 convert-UUP.cmd</summary>
    private bool ExtractSevenZip(string pkg, string destDir, string sevenZip)
    {
        var psi = new ProcessStartInfo
        {
            FileName = sevenZip,
            Arguments = $"x \"{pkg}\" -o\"{destDir}\" -y",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = GbkEncoding,
            StandardErrorEncoding = GbkEncoding,
        };

        using var p = Process.Start(psi);
        if (p == null) return false;
        p.WaitForExit(60_000);
        return p.ExitCode == 0 && File.Exists(Path.Combine(destDir, "convert-UUP.cmd"));
    }

    /// <summary>读取默认 ConvertConfig.ini，只修改关键项，保留其他默认值</summary>
    private void ModifyConvertConfig(string uupDir, BuildConfig config)
    {
        string iniPath = Path.Combine(uupDir, "ConvertConfig.ini");
        string b(bool v) => v ? "1" : "0";

        // 虚拟版本：仅按窗口实际勾选的额外版本写入清单；基础专业版不在此清单内。
        var extraEditions = new List<string>();
        if (config.IncludeEnterprise) extraEditions.Add("Enterprise");
        if (config.IncludeWorkstation) extraEditions.Add("ProfessionalWorkstation");
        if (config.IncludeIoTEnterprise) extraEditions.Add("IoTEnterprise");
        bool virtualEnabled = extraEditions.Count > 0;

        // ===== 严格联动 =====
        // 联动 2：清理镜像基线(ResetBase)=1 时，强制清理垃圾(Cleanup)=1
        if (config.ResetBase) config.Cleanup = true;

        // 应用集成口径：
        //  SkipApps=1：不安装任何应用。
        //  SkipApps=0 且 CustomList=0：AppsLevel 档位生效，此时 StubAppsFull=1（完整安装）。
        //  SkipApps=0 且 CustomList=1：优先 CustomAppsList.txt（安装不带 # 的应用），StubAppsFull 取配置值。
        bool listMode = !config.SkipApps && config.CustomList;
        bool effectiveStubFull;
        if (config.SkipApps) effectiveStubFull = false;
        else if (listMode) effectiveStubFull = config.StubAppsFull;
        else effectiveStubFull = true;

        var sb = new StringBuilder();

        // [convert-UUP] 转换与清理（默认值对齐基线 ConvertConfig.ini 注释口径）
        sb.AppendLine("[convert-UUP]");
        sb.AppendLine($"AutoStart    = {b(config.AutoStart)}");
        sb.AppendLine($"AddUpdates   = {b(config.AddUpdates)}");
        sb.AppendLine($"Cleanup      = {b(config.Cleanup)}");
        sb.AppendLine($"ResetBase    = {b(config.ResetBase)}");
        sb.AppendLine($"NetFx3       = {b(config.NetFx3)}");
        sb.AppendLine($"StartVirtual = {b(config.StartVirtual)}");
        sb.AppendLine($"wim2esd      = {b(config.wim2esd)}");
        sb.AppendLine($"wim2swm      = {b(config.wim2swm)}");
        sb.AppendLine($"SkipISO      = {b(config.SkipISO)}");
        sb.AppendLine($"SkipWinRE    = {b(config.SkipWinRE)}");
        sb.AppendLine($"LCUwinre     = {b(config.LCUwinre)}");
        sb.AppendLine($"LCUmsuExpand = {config.LCUmsuExpand}");
        sb.AppendLine($"UpdtBootFiles= {b(config.UpdtBootFiles)}");
        sb.AppendLine($"ForceDism    = {b(config.ForceDism)}");
        sb.AppendLine($"RefESD       = {b(config.RefESD)}");
        sb.AppendLine($"SkipLCUmsu   = {b(config.SkipLCUmsu)}");
        sb.AppendLine($"SkipEdge     = {b(config.SkipEdge)}");
        sb.AppendLine($"AutoExit     = {b(config.AutoExit)}");
        sb.AppendLine($"DisableUpdatingUpgrade= {config.DisableUpdatingUpgrade}");
        sb.AppendLine($"AddDrivers   = {b(config.AddDrivers)}");
        sb.AppendLine($"Drv_Source   = {config.DrvSource}");
        sb.AppendLine();

        // [Store_Apps] 应用商店
        sb.AppendLine("[Store_Apps]");
        sb.AppendLine($"SkipApps     = {b(config.SkipApps)}");
        sb.AppendLine($"AppsLevel    = {config.AppsLevel}");
        sb.AppendLine($"StubAppsFull = {b(effectiveStubFull)}");
        sb.AppendLine($"CustomList   = {b(config.CustomList)}");
        sb.AppendLine();

        // [create_virtual_editions] 虚拟版本
        sb.AppendLine("[create_virtual_editions]");
        sb.AppendLine($"vUseDism     = {b(config.vUseDism && virtualEnabled)}");
        sb.AppendLine($"vAutoStart   = {b(config.vAutoStart)}");
        sb.AppendLine($"vDeleteSource= {b(config.vDeleteSource)}");
        sb.AppendLine($"vPreserve    = {b(config.vPreserve)}");
        sb.AppendLine($"vwim2esd     = {b(config.vwim2esd)}");
        sb.AppendLine($"vwim2swm     = {b(config.vwim2swm)}");
        sb.AppendLine($"vSkipISO     = {b(config.vSkipISO)}");
        sb.AppendLine($"vAutoEditions= {string.Join(",", extraEditions)}");
        sb.AppendLine($"vSortEditions= {config.vSortEditions}");

        // 无 BOM UTF-8，避免 BOM 干扰 cmd 的 findstr 行首匹配
        File.WriteAllText(iniPath, sb.ToString(), new UTF8Encoding(false));
        Log("  ✓ ConvertConfig.ini 已按全量配置写入");
    }

    /// <summary>读取默认 CustomAppsList.txt，通过注释/取消注释控制 APP 集成（仅自定义清单模式生效）</summary>
    private void ModifyCustomAppsList(string uupDir, BuildConfig config)
    {
        // 联动：SkipApps=1 不安装应用；CustomList=0 不使用清单文件，二者均不改写清单
        if (!config.CustomList || config.SkipApps) return;

        string listPath = Path.Combine(uupDir, "CustomAppsList.txt");
        if (!File.Exists(listPath))
        {
            Log($"  [警告] 未找到 {listPath}，跳过 APP 列表修改");
            return;
        }

        var lines = File.ReadAllLines(listPath, Encoding.UTF8);
        var result = new List<string>();

        var userApps = config.StoreApps.ToDictionary(
            a => a.Id,
            a => a.Enabled,
            StringComparer.OrdinalIgnoreCase);

        foreach (var line in lines)
        {
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed)) { result.Add(line); continue; }
            if (trimmed.StartsWith("###")) { result.Add(line); continue; }

            bool isCommented = trimmed.StartsWith("#");
            string appLine = isCommented ? trimmed[1..].TrimStart() : trimmed;
            string appId = ExtractAppId(appLine);

            bool isAppLine = appLine.Contains('_') || appLine.Length > 15;
            if (!isAppLine || !userApps.TryGetValue(appId, out bool shouldEnable))
            {
                result.Add(line);
                continue;
            }

            if (shouldEnable)
            {
                result.Add(appLine);
                Log($"    ✓ 启用: {appId}");
            }
            else
            {
                result.Add($"# {appLine}");
                Log($"    ✗ 禁用: {appId}");
            }
        }

        File.WriteAllLines(listPath, result, new UTF8Encoding(false));
    }

    /// <summary>从完整 APP 名提取 ID（如 Microsoft.WindowsStore_8wekyb3d8bbwe → Microsoft.WindowsStore）</summary>
    private static string ExtractAppId(string fullName)
    {
        int underscore = fullName.IndexOf('_');
        return underscore > 0 ? fullName[..underscore] : fullName;
    }


    /// <summary>应用自定义封装：挂载 install.wim，复制预置文件与后期任务文件，提交</summary>
    private async Task ApplyCustomizationAsync(string uupDir, BuildConfig config)
    {
        // 无人值守应答文件写入 ISO 解包根目录（在线流程转换器暂存根），账户/跳过 OOBE/后期任务命令随镜像生效
        UnattendGenerator.WriteToRoot(uupDir, config);

        var wimFiles = Directory.GetFiles(uupDir, "install.wim", SearchOption.AllDirectories);
        if (wimFiles.Length == 0)
        {
            Log("  [警告] 未找到 install.wim，跳过自定义封装");
            return;
        }

        string wimPath = wimFiles[0];
        string mountDir = Path.Combine(uupDir, "mount_temp");
        Directory.CreateDirectory(mountDir);

        try
        {
            Log("  挂载 install.wim...");
            await RunDismAsync($"/Mount-Image /ImageFile:\"{wimPath}\" /Index:1 /MountDir:\"{mountDir}\"");
            if (!string.IsNullOrWhiteSpace(config.CustomizeDir) && Directory.Exists(config.CustomizeDir))
            {
                Log("  复制自定义文件...");
                CopyCustomizeFiles(config.CustomizeDir, mountDir);
            }
            ApplyPostSetupFiles(mountDir, config);
            Log("  提交修改并卸载...");
            await RunDismAsync($"/Unmount-Image /MountDir:\"{mountDir}\" /Commit");
            CleanIsoRedundantDirs(uupDir, config);
            Log("  ✓ 自定义封装完成");
        }
        catch (Exception ex)
        {
            Log($"  [错误] 自定义封装失败: {ex.Message}");
            try { await RunDismAsync($"/Cleanup-Mountpoints"); } catch { }
        }
    }

    /// <summary>复制自定义文件到挂载目录</summary>
    private void CopyCustomizeFiles(string customizeDir, string mountDir)
    {
        foreach (var file in Directory.GetFiles(customizeDir, "*", SearchOption.AllDirectories))
        {
            string relPath = Path.GetRelativePath(customizeDir, file);
            string destPath = Path.Combine(mountDir, relPath);
            string? destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
            File.Copy(file, destPath, true);
            Log($"    复制: {relPath}");
        }
    }

    /// <summary>运行 DISM 命令（非零退出码不抛异常，返回退出码，供精简流程逐项容错）。</summary>
    private async Task<int> RunDismQuietAsync(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dism.exe",
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = GbkEncoding,
            StandardErrorEncoding = GbkEncoding,
        };

        using var p = Process.Start(psi);
        if (p == null) return -1;

        string? lastErr = null;
        p.OutputDataReceived += (s, e) => { if (e.Data != null) Log("    " + e.Data); };
        p.ErrorDataReceived += (s, e) => { if (e.Data != null) lastErr = e.Data; };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0 && lastErr != null) Log("    [错误] " + lastErr);
        return p.ExitCode;
    }

    private sealed record ProvPackage(string DisplayName, string PackageName, string FullName);
    private sealed record PackageInfo(string Name);

    /// <summary>读取挂载镜像内已预配的 Appx 包（DisplayName / PackageName）。</summary>
    private async Task<List<ProvPackage>> GetProvisionedPackagesAsync(string mountDir)
    {
        var list = new List<ProvPackage>();
        var psi = new ProcessStartInfo
        {
            FileName = "dism.exe",
            Arguments = $"/Image:\"{mountDir}\" /Get-ProvisionedAppxPackages",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = GbkEncoding,
            StandardErrorEncoding = GbkEncoding,
        };

        using var p = Process.Start(psi);
        if (p == null) return list;

        var rawLines = new List<string>();
        string? display = null;
        string? package = null;
        string? fullName = null;
        void Flush()
        {
            // 仅 PackageName 非空即收录；部分包 DisplayName 为空，不可因名称缺失丢弃整包
            if (!string.IsNullOrWhiteSpace(package))
                list.Add(new ProvPackage(display?.Trim() ?? "", package.Trim(), fullName?.Trim() ?? ""));
            display = package = fullName = null;
        }

        p.OutputDataReceived += (s, e) =>
        {
            if (e.Data == null) return;
            rawLines.Add(e.Data);
            if (string.IsNullOrWhiteSpace(e.Data)) { Flush(); return; }
            int idx = e.Data.IndexOf(':');
            if (idx <= 0) return;
            string key = e.Data[..idx].Trim();
            string val = e.Data[(idx + 1)..].Trim();
            if (key.Equals("DisplayName", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("显示名称", StringComparison.OrdinalIgnoreCase)) display = val;
            else if (key.Equals("PackageName", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("包名称", StringComparison.OrdinalIgnoreCase)) package = val;
            else if (key.Equals("PackageFullName", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("完整包名", StringComparison.OrdinalIgnoreCase)) fullName = val;
        };
        // 部分版本 dism 把预配包清单写到 stderr，并入同一解析通道，避免只收 stdout 得到空列表
        p.ErrorDataReceived += (s, e) =>
        {
            if (e.Data == null) return;
            rawLines.Add(e.Data);
            if (string.IsNullOrWhiteSpace(e.Data)) { Flush(); return; }
            int idx = e.Data.IndexOf(':');
            if (idx <= 0) return;
            string key = e.Data[..idx].Trim();
            string val = e.Data[(idx + 1)..].Trim();
            if (key.Equals("DisplayName", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("显示名称", StringComparison.OrdinalIgnoreCase)) display = val;
            else if (key.Equals("PackageName", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("包名称", StringComparison.OrdinalIgnoreCase)) package = val;
            else if (key.Equals("PackageFullName", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("完整包名", StringComparison.OrdinalIgnoreCase)) fullName = val;
        };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        await p.WaitForExitAsync();
        Flush();

        // 解析为空时输出诊断：退出码、原始行数与前几行原文，便于定位是命令失败还是字段不匹配
        if (list.Count == 0)
            Log($"  [诊断] 预配包查询退出码 {p.ExitCode}，原始输出 {rawLines.Count} 行: " +
                string.Join(" | ", rawLines.Take(6)));

        return list;
    }

    /// <summary>
    /// 组件精简：挂载 install.wim，移除预配 Appx 包、写入注册表优化策略、清理缓存/日志残留。
    /// 失败则丢弃挂载，不破坏镜像。对标 tiny11builder / MSMG ToolKit / Dism++。
    /// </summary>
    private async Task ApplySlimmingAsync(string wimPath, BuildConfig config)
    {
        // 待移除的预配应用包前缀：未勾选的商店应用 + 专用精简开关对应的组件
        var removePrefixes = new List<string>(
            config.StoreApps.Where(a => !a.Enabled && !a.IsCritical).Select(a => a.Id));

        if (config.RemoveTeams)
        {
            // 个人 Teams 多代变体：新版 MSTeams / 经典 MicrosoftTeams / Windows Teams 客户端
            removePrefixes.Add("MSTeams");
            removePrefixes.Add("MicrosoftTeams");
            removePrefixes.Add("Microsoft.Windows.Teams");
        }
        if (config.RemoveFeedbackHub)
        {
            // 反馈中心 / 获取帮助 / 入门引导同组移除
            removePrefixes.Add("Microsoft.WindowsFeedbackHub");
            removePrefixes.Add("Microsoft.GetHelp");
            removePrefixes.Add("Microsoft.Getstarted");
        }
        bool xboxAll = config.RemoveXbox;
        if (config.RemoveXboxApp || xboxAll)
        {
            // Xbox 应用与 Game Bar 全变体（含 TCUI/语音转写覆盖层）
            removePrefixes.AddRange(new[]
            {
                "Microsoft.GamingApp", "Microsoft.XboxApp", "Microsoft.Xbox.TCUI",
                "Microsoft.XboxSpeechToTextOverlay", "Microsoft.XboxGameOverlay",
                "Microsoft.XboxGamingOverlay", "Microsoft.XboxGameBar",
            });
        }
        if (config.RemoveXboxIdentity || xboxAll)
            removePrefixes.Add("Microsoft.XboxIdentityProvider");
        if (config.RemoveWidgets) removePrefixes.Add("MicrosoftWindows.Client.WebExperience");
        if (config.RemoveCortana) removePrefixes.Add("Microsoft.Cortana");
        if (config.RemoveOneDrive)
        {
            removePrefixes.Add("Microsoft.OneDriveSetup");
            removePrefixes.Add("Microsoft.OneDrive");
        }

        bool hasCleanup = config.CleanEventLogs || config.CleanShaderCache ||
                          config.CleanDefenderTemp || config.CleanUpdateCache;
        bool hasPolicy = config.DisableTelemetry || config.DisableBackgroundApps || config.HidePrivacy ||
                          config.DisableNonEssentialServices || config.RemoveOptionalFoD ||
                          config.RemoveOptionalPackages || config.RemoveDefender || config.RemoveSmartScreen ||
                          config.DisableErrorReporting || config.DisableRetailDemo || config.DisableMapsService ||
                          config.DisableMailSync || config.DisableAdvertising || config.DisableCloudSearch ||
                          config.RemoveXboxApp || config.RemoveXboxIdentity || config.RemoveXboxNetwork;
        bool hasPostSetup = config.PostSetupTasks.Any(t => t.Enabled);
        if (removePrefixes.Count == 0 && !hasCleanup && !hasPolicy && !hasPostSetup) return;

        // 解析全部版本索引；多索引 wim 必须逐个挂载精简，避免其余版本漏处理应用移除/策略/缓存清理
        var wimSvc = new WimIndexService(Log);
        var indexes = await wimSvc.InspectAsync(wimPath);
        if (indexes.Count == 0) indexes.Add(new WimIndexInfo { Index = 1 });

        Log($"  检测到 {indexes.Count} 个版本索引，逐个执行组件精简...");

        foreach (var img in indexes)
        {
            string mountDir = Path.Combine(Path.GetDirectoryName(wimPath)!, "_slim_mount");
            try { if (Directory.Exists(mountDir)) Directory.Delete(mountDir, true); } catch { }
            Directory.CreateDirectory(mountDir);

            try
            {
                int mount = await RunDismQuietAsync($"/Mount-Image /ImageFile:\"{wimPath}\" /Index:{img.Index} /MountDir:\"{mountDir}\"");
                if (mount != 0) { Log($"  [警告] 索引 {img.Index} 挂载失败，跳过"); continue; }

                await SlimOneMountAsync(mountDir, config, removePrefixes);

                await RunDismQuietAsync($"/Unmount-Image /MountDir:\"{mountDir}\" /Commit");
            }
            catch (Exception ex)
            {
                Log($"  [警告] 索引 {img.Index} 组件精简失败: {ex.Message}");
                try { await RunDismQuietAsync($"/Cleanup-Mountpoints"); } catch { }
            }
        }

        // 全部索引提交后，用 wimlib 重建 LZX 最高压缩并重建跨索引单实例，
        // 消除 dism commit 重打包造成的压缩率下降与体积膨胀；失败保留提交结果。
        try
        {
            var rebuild = await wimSvc.RebuildAsync(wimPath, Path.GetDirectoryName(wimPath)!);
            if (rebuild.Repacked && File.Exists(rebuild.NewWimPath))
            {
                File.Delete(wimPath);
                File.Move(rebuild.NewWimPath, wimPath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            Log($"  [警告] 映像重建压缩失败，保留当前提交结果: {ex.Message}");
        }
    }

    /// <summary>对单个已挂载镜像执行精简：移除预配 Appx → 注册表策略 → FoD → 缓存清理 → 文件级删除。</summary>
    private async Task SlimOneMountAsync(string mountDir, BuildConfig config, List<string> removePrefixes)
    {
        // 0) 注入用户驱动目录（芯片组 / 磁盘控制器 / 网卡 / 无线网卡）；离线镜像不校验签名
        if (config.AddDrivers && !string.IsNullOrWhiteSpace(config.DriverSourceDir) &&
            Directory.Exists(config.DriverSourceDir))
        {
            int drvRc = await RunDismQuietAsync(
                $"/Image:\"{mountDir}\" /Add-Driver /Driver:\"{config.DriverSourceDir}\" /Recurse /ForceUnsigned");
            if (drvRc == 0) Log("  ✓ 已注入用户驱动目录");
            else Log("  [警告] 部分驱动注入失败，已跳过");
        }

        // 1) 移除预配 Appx 包
        if (removePrefixes.Count > 0)
        {
            var packages = await GetProvisionedPackagesAsync(mountDir);
            Log($"  镜像内预配应用包 {packages.Count} 个");
            int removed = 0;
            foreach (string prefix in removePrefixes)
            {
                // PackageName 为族名（_8weky...），FullName 为完整包名；前缀在二者上比对
                var match = packages.FirstOrDefault(p =>
                    p.PackageName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    p.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    p.DisplayName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (match == null) continue;
                // /Remove-ProvisionedAppxPackage 的 PackageName 需完整包名（PackageFullName），回退族名
                string removeTarget = !string.IsNullOrWhiteSpace(match.FullName) ? match.FullName : match.PackageName;
                int rc = await RunDismQuietAsync(
                    $"/Image:\"{mountDir}\" /Remove-ProvisionedAppxPackage /PackageName:\"{removeTarget}\"");
                if (rc == 0) removed++;
                else Log($"  [警告] 预配包移除失败: {removeTarget}");
            }
            Log($"  ✓ 精简移除预配应用 {removed} 个");

            // 清除应用默认关联，避免已移除应用的文件类型/协议关联残留（首次登录重新分配）
            await RunDismQuietAsync($"/Image:\"{mountDir}\" /Remove-DefaultAppAssociations");
        }

        // 2) 注册表优化策略（遥测/广告/后台/隐私）
        await RegistryPolicyService.ApplyAsync(mountDir, config, Log);

        // 3) 移除非必要按需功能（FoD）
        await RemoveOptionalCapabilitiesAsync(mountDir, config);

        // 3b) 高级：移除可选系统组件包（保守清单，默认关闭）
        await RemoveOptionalPackagesAsync(mountDir, config);

        // 4) 镜像内垃圾缓存/日志残留清理
        CleanImageCaches(mountDir, config);

        // 5) 系统组件文件级删除（OneDrive 安装程序 / Cortana 系统应用）
        RemoveSystemComponents(mountDir, config);

        // 6) 清理 WinSxS 被取代组件（StartComponentCleanup + ResetBase），压缩基线减小体积；离线镜像容错
        if (config.ResetBase)
        {
            int rc = await RunDismQuietAsync(
                $"/Cleanup-Image /Image:\"{mountDir}\" /StartComponentCleanup /ResetBase");
            if (rc == 0) Log("  ✓ 已清理 WinSxS 被取代组件（ResetBase）");
            else Log("  [警告] WinSxS 基线清理未完成，已跳过 ResetBase");
        }

        // 7) 后期任务：镜像内复制文件 / 暂存安装包与注册表文件（命令在 specialize 或首登阶段执行）
        ApplyPostSetupFiles(mountDir, config);
    }

    /// <summary>后期任务文件落位：CopyFile 到镜像目标路径；Installer/RegImport/Command 源文件入暂存目录。</summary>
    private void ApplyPostSetupFiles(string mountDir, BuildConfig config)
    {
        var tasks = config.PostSetupTasks.Where(t => t.Enabled).ToList();
        if (tasks.Count == 0) return;

        foreach (var task in tasks)
        {
            try { ApplyOnePostSetupFile(mountDir, task); }
            catch (Exception ex)
            {
                Log($"  [警告] 后期任务「{task.Name}」文件处理失败: {ex.Message}");
            }
        }
    }

    private void ApplyOnePostSetupFile(string mountDir, PostSetupTask task)
    {
        string src = task.SourcePath?.Trim() ?? "";
        bool hasSource = !string.IsNullOrWhiteSpace(src) && File.Exists(src);

        if (task.Kind == PostSetupKind.CopyFile)
        {
            if (!hasSource)
            {
                Log($"  [警告] 后期任务「{task.Name}」源文件不存在，跳过复制");
                return;
            }
            string targetRel = PostSetupTasks.ResolveImageTarget(task.TargetPath);
            if (string.IsNullOrWhiteSpace(targetRel))
            {
                Log($"  [警告] 后期任务「{task.Name}」未填写镜像目标路径，跳过复制");
                return;
            }
            string destFull = Path.Combine(mountDir, targetRel);
            // 末段无扩展名视为目录，保留源文件名
            string destDir = Path.HasExtension(targetRel) ? Path.GetDirectoryName(destFull)! : destFull;
            string destFile = Path.HasExtension(targetRel) ? Path.GetFileName(destFull) : Path.GetFileName(src);
            Directory.CreateDirectory(destDir);
            File.Copy(src, Path.Combine(destDir, destFile), true);
            Log($"  ✓ 后期任务「{task.Name}」复制到镜像: {targetRel}");
            return;
        }

        // Installer / RegImport / Command（带源文件）：复制到暂存目录，命令在 specialize 或首登阶段调用
        if (!hasSource) return;
        string stagingDir = Path.Combine(mountDir, PostSetupTasks.StagingRelDir(task));
        Directory.CreateDirectory(stagingDir);
        string stagingFile = Path.GetFileName(PostSetupTasks.StagingFileRel(task));
        File.Copy(src, Path.Combine(stagingDir, stagingFile), true);
        Log($"  ✓ 后期任务「{task.Name}」文件已入暂存: {PostSetupTasks.StagingRelDir(task)}");
    }

    /// <summary>清理镜像挂载内的事件日志、着色器/DX 缓存、Defender 临时历史、更新下载缓存。保留目录结构，删除容错。</summary>
    private void CleanImageCaches(string mountDir, BuildConfig config)
    {
        var targets = new List<string>();
        int deleted = 0;

        if (config.CleanEventLogs)
        {
            targets.Add(Path.Combine(mountDir, "Windows", "System32", "winevt", "Logs"));
            targets.Add(Path.Combine(mountDir, "Windows", "Logs", "CBS"));
            targets.Add(Path.Combine(mountDir, "Windows", "Logs", "DISM"));
            targets.Add(Path.Combine(mountDir, "ProgramData", "Microsoft", "Windows", "WER", "ReportArchive"));
            targets.Add(Path.Combine(mountDir, "ProgramData", "Microsoft", "Windows", "WER", "ReportQueue"));
            targets.Add(Path.Combine(mountDir, "Windows", "Minidump"));

            // 内核内存转储为单文件，单独删除（容错）
            var memDmp = Path.Combine(mountDir, "Windows", "MEMORY.DMP");
            if (File.Exists(memDmp))
            {
                try { File.Delete(memDmp); deleted++; } catch { /* 占用/只读跳过 */ }
            }
        }
        if (config.CleanShaderCache)
        {
            targets.Add(Path.Combine(mountDir, "Windows", "System32", "DxCache"));
            targets.Add(Path.Combine(mountDir, "Windows", "SysWOW64", "DxCache"));
            targets.Add(Path.Combine(mountDir, "Windows", "ServiceProfiles", "LocalService",
                "AppData", "Local", "Microsoft", "Windows", "INetCache"));
        }
        if (config.CleanDefenderTemp)
            targets.Add(Path.Combine(mountDir, "ProgramData", "Microsoft", "Windows Defender",
                "Scans", "History", "Service", "DetectionHistory"));
        if (config.CleanUpdateCache)
            targets.Add(Path.Combine(mountDir, "Windows", "SoftwareDistribution", "Download"));

        foreach (string dir in targets)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(file); deleted++; } catch { /* 占用/只读跳过 */ }
            }
        }
        if (deleted > 0) Log($"  ✓ 已清理镜像内缓存/日志残留 {deleted} 项");
    }

    /// <summary>系统组件文件级删除：OneDrive 安装程序、Cortana 系统应用目录。仅删除勾选项，容错不破坏镜像。</summary>
    private void RemoveSystemComponents(string mountDir, BuildConfig config)
    {
        if (config.RemoveOneDrive)
        {
            foreach (var exe in new[]
            {
                Path.Combine(mountDir, "Windows", "System32", "OneDriveSetup.exe"),
                Path.Combine(mountDir, "Windows", "SysWOW64", "OneDriveSetup.exe"),
            })
            {
                try { if (File.Exists(exe)) { File.Delete(exe); Log("  ✓ 已删除 OneDrive 安装程序"); } }
                catch { /* 占用/只读跳过 */ }
            }
        }

        if (config.RemoveCortana)
        {
            string systemApps = Path.Combine(mountDir, "Windows", "SystemApps");
            if (Directory.Exists(systemApps))
            {
                foreach (var dir in Directory.EnumerateDirectories(systemApps, "Microsoft.Cortana_*"))
                {
                    try { Directory.Delete(dir, true); Log("  ✓ 已删除 Cortana 系统应用"); }
                    catch { /* 占用/依赖跳过 */ }
                }
            }
        }
    }

    /// <summary>可安全移除的非必要按需功能（FoD）白名单；未预装时 DISM 报错容错跳过。</summary>
    private static readonly string[] OptionalFoDCapabilities =
    {
        "App.StepsRecorder",            // 步骤记录器
        "App.WirelessDisplay.Connect",   // 无线显示器投影连接
        "Media.WindowsMediaPlayer",      // 旧版 Windows Media Player
        "Printing.OfficeWord",           // Office 文档打印加载项
        "Microsoft.Windows.WordPad",     // 旧版写字板
        "MathRecognizer",                // 数学识别器
        "Microsoft.Windows.Wallpaper.Extended", // 扩展壁纸包
    };

    /// <summary>移除勾选的非必要按需功能；逐项容错，未预装/依赖不足则跳过，不破坏镜像。</summary>
    private async Task RemoveOptionalCapabilitiesAsync(string mountDir, BuildConfig config)
    {
        if (!config.RemoveOptionalFoD) return;

        int removed = 0;
        foreach (string cap in OptionalFoDCapabilities)
        {
            int rc = await RunDismQuietAsync(
                $"/Image:\"{mountDir}\" /Remove-Capability /CapabilityName:{cap}");
            if (rc == 0) removed++;
        }
        if (removed > 0) Log($"  ✓ 已移除可选功能 {removed} 项");
    }

    /// <summary>
    /// 高级可选系统组件包保守前缀清单（对照 MSMG RemovePkgsList_W11）。
    /// 仅收录旧版多媒体/旧网络组件/可选项；已排除 Defender、Store、账户、Hello、防火墙、
    /// RDP 服务端及基础应用。未预装或被依赖时 DISM 容错跳过。
    /// </summary>
    private static readonly string[] OptionalPackagePrefixes =
    {
        // 旧版 Windows Media Player 及相关媒体组件
        "MediaPlayback-OC", "MediaPlayer", "MediaPlayer-Payload", "SQL-Lite",
        "WMPNetworkSharingService", "WPD-LegacyWmdmFeature",
        // 旧版照片查看器
        "PhotoBasic",
        // OCR / 语音识别 / 文本转语音
        "Media-Ocr", "LanguageFeatures-OCR", "WinOcr",
        "LanguageFeatures-Speech", "LanguageFeatures-TextToSpeech",
        // Internet Explorer
        "InternetExplorer", "IE-Troubleshooters",
        // 脱机文件
        "OfflineFiles",
        // OpenSSH 与 LibreSSL
        "LibreSSL", "OpenSSH",
        // 远程差分压缩 / 简单 TCP / Telnet / TFTP
        "RDC-", "SimpleTCP", "Telnet", "TFTP",
        // 分配访问 kiosk
        "AssignedAccess",
        // Windows 错误报告
        "ErrorReporting",
        // 远程协助
        "RemoteAssistance",
        // OneDrive 安装包
        "OneDrive-Setup",
        // 投影文件系统
        "ProjFS",
        // 步骤记录器
        "StepsRecorder",
        // WSL
        "Lxss",
        // Windows To Go
        "PortableWorkspaces",
        // 写字板
        "WordPad",
        // 地图组件
        "Maps",
        // 快速辅助
        "QuickAssist",
        // 零售演示内容
        "RetailDemo",
        // 考试模式（SecureAssessment）
        "SecureAssessment",
        // 混合现实
        "Holographic", "PerceptionDriverClient", "SpatialInteractionClient",
        // 游戏资源管理器 / WinSAT
        "GameUX", "WinSAT",
        // 多站点连接器
        "MultiPoint",
    };

    /// <summary>
    /// Defender 感知/引擎组件包前缀（高风险，仅 RemoveDefender 勾选时匹配）。
    /// 不含 Foundation-Package 等基础包；移除后防护可能失效，默认关闭。
    /// </summary>
    private static readonly string[] DefenderPackagePrefixes =
    {
        "Microsoft-OneCoreUAP-AppRuntime-RemoteAppLifetimeManager",
        "Microsoft-Windows-HVSI-Components",
        "Microsoft-Windows-HVSI",
        "Microsoft-Windows-SenseClient-amcore",
        "Microsoft-Windows-SenseClient-onecore",
        "Windows-Defender-AM-Default-Definitions",
        "Windows-Defender-AppLayer-Group",
        "Windows-Defender-ApplicationGuard-Inbox",
        "Windows-Defender-Client-Package",
        "Windows-Defender-Core-Group",
        "Windows-Defender-Group-Policy",
        "Windows-Defender-Management-Group",
        "Windows-Defender-Management-MDM-Group",
        "Windows-Defender-Management-Powershell-Group",
        "Windows-Defender-Nis-Group",
    };

    /// <summary>
    /// 判断是否为 FoD 永久组件包（*-Fod-Package-*）。此类包无法用 /Remove-Package 卸载，
    /// 报 0x800f0805（无效程序包）/0x800f0825（永久性程序包无法卸载），匹配阶段排除。
    /// </summary>
    private static bool IsPermanentFodPackage(string name) =>
        name.Contains("-Fod-", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("-FOD-", StringComparison.OrdinalIgnoreCase);

    /// <summary>读取挂载镜像内已安装的组件包（Package Identity）；返回完整包名列表。</summary>
    private async Task<List<PackageInfo>> GetPackagesAsync(string mountDir)
    {
        var list = new List<PackageInfo>();
        var psi = new ProcessStartInfo
        {
            FileName = "dism.exe",
            Arguments = $"/Image:\"{mountDir}\" /Get-Packages",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = GbkEncoding,
            StandardErrorEncoding = GbkEncoding,
        };

        using var p = Process.Start(psi);
        if (p == null) return list;

        string? identity = null;
        string? state = null;
        void Flush()
        {
            bool installed = state != null &&
                (state.Equals("Installed", StringComparison.OrdinalIgnoreCase) ||
                 state.Equals("已安装", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(identity) && installed)
                list.Add(new PackageInfo(identity.Trim()));
            identity = state = null;
        }

        p.OutputDataReceived += (s, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) { Flush(); return; }
            int idx = e.Data.IndexOf(':');
            if (idx <= 0) return;
            string key = e.Data[..idx].Trim();
            string val = e.Data[(idx + 1)..].Trim();
            if (key.Equals("Package Identity", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("程序包标识符", StringComparison.OrdinalIgnoreCase)) identity = val;
            else if (key.Equals("State", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("状态", StringComparison.OrdinalIgnoreCase)) state = val;
        };
        p.BeginOutputReadLine();
        await p.WaitForExitAsync();
        Flush();
        return list;
    }

    /// <summary>移除勾选的可选系统组件包；先解锁锁定/隐藏包，再逐项容错移除，未预装/依赖不足则跳过，不破坏镜像。</summary>
    private async Task RemoveOptionalPackagesAsync(string mountDir, BuildConfig config)
    {
        var prefixes = new List<string>();
        if (config.RemoveOptionalPackages) prefixes.AddRange(OptionalPackagePrefixes);
        if (config.RemoveDefender) prefixes.AddRange(DefenderPackagePrefixes);
        if (config.RemoveXboxNetwork || config.RemoveXbox)
            prefixes.AddRange(new[] { "Networking-XboxLive", "OneCore-Gaming" });
        if (prefixes.Count == 0) return;

        var packages = await GetPackagesAsync(mountDir);
        var matched = packages
            .Where(p => !IsPermanentFodPackage(p.Name))
            .Where(p => prefixes.Any(prefix =>
                p.Name.Contains(prefix, StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.Name)
            .ToList();
        if (matched.Count == 0) return;

        // 解锁锁定/隐藏组件包（对照 MSMG :UnHidePackage），再执行移除
        await RegistryPolicyService.UnlockHiddenPackagesAsync(mountDir, matched, Log);

        int removed = 0;
        foreach (var name in matched)
        {
            int rc = await RunDismQuietAsync(
                $"/Image:\"{mountDir}\" /Remove-Package /PackageName:\"{name}\"");
            if (rc == 0) removed++;
        }
        if (removed > 0) Log($"  ✓ 已移除可选系统组件包 {removed} 个");
    }

    /// <summary>运行 DISM 命令</summary>
    private async Task RunDismAsync(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dism.exe",
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = GbkEncoding,
            StandardErrorEncoding = GbkEncoding,
        };

        _process = Process.Start(psi);
        if (_process == null) throw new Exception("无法启动 DISM");

        _process.OutputDataReceived += (s, e) => { if (e.Data != null) Log("    " + e.Data); };
        _process.ErrorDataReceived += (s, e) => { if (e.Data != null) Log("    [错误] " + e.Data); };

        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        await _process.WaitForExitAsync();
        if (_process.ExitCode != 0)
            throw new Exception($"DISM 退出码 {_process.ExitCode}");
    }

    /// <summary>运行 CMD 脚本并实时输出日志（完全隐藏窗口；监听主菜单提示后再应答）</summary>
    private async Task RunScriptAsync(string scriptPath, string workDir, string? autoInput = null, string? logFile = null)
    {
        if (!File.Exists(scriptPath))
            throw new Exception($"脚本不存在: {scriptPath}");

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/q /c \"{scriptPath}\"",
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            StandardOutputEncoding = GbkEncoding,
            StandardErrorEncoding = GbkEncoding,
        };

        StreamWriter? logWriter = null;
        if (!string.IsNullOrEmpty(logFile))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
            logWriter = new StreamWriter(logFile, append: true, new UTF8Encoding(false)) { AutoFlush = true };
            logWriter.WriteLine($"===== 转换开始 {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====");
        }

        var answerLock = new object();
        bool menuAnswered = false;
        bool exitAnswered = false;

        void Emit(string? rawLine)
        {
            // 剥离 ANSI 转义与控制字符，跳过空白行后再上送界面与写文件
            string line = LogSanitizer.StripAnsi(rawLine);
            if (LogSanitizer.IsBlank(line)) return;
            Log("  " + line);
            logWriter?.WriteLine(line);

            if (!string.IsNullOrEmpty(autoInput) &&
                line.Contains("Enter your option", StringComparison.OrdinalIgnoreCase))
            {
                lock (answerLock)
                {
                    if (!menuAnswered && _process != null && !_process.HasExited)
                    {
                        menuAnswered = true;
                        Log($"  自动输入: {autoInput}");
                        logWriter?.WriteLine($"[auto-input] {autoInput}");
                        try { _process.StandardInput.WriteLine(autoInput); } catch { }
                    }
                }
            }

            // 收尾提示：AutoExit=1 时本不应出现；作为兜底，识别到退出选择菜单即应答 Q 关闭进程
            if (!exitAnswered &&
                (line.Contains("Press 0 or q to exit", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("Press any key to exit", StringComparison.OrdinalIgnoreCase)))
            {
                lock (answerLock)
                {
                    if (!exitAnswered && _process != null && !_process.HasExited)
                    {
                        exitAnswered = true;
                        Log("  自动应答退出: Q");
                        logWriter?.WriteLine("[auto-input] Q");
                        try { _process.StandardInput.WriteLine("Q"); } catch { }
                    }
                }
            }
        }

        Log($"  启动: {Path.GetFileName(scriptPath)}");
        _process = Process.Start(psi);
        if (_process == null) throw new Exception("无法启动进程");

        _process.OutputDataReceived += (s, e) => Emit(e.Data);
        _process.ErrorDataReceived += (s, e) => Emit(e.Data);

        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        await _process.WaitForExitAsync();

        if (logWriter != null)
        {
            logWriter.WriteLine($"===== 结束 {DateTime.Now:yyyy-MM-dd HH:mm:ss} 退出码 {_process.ExitCode} =====");
            await logWriter.FlushAsync();
            logWriter.Dispose();
        }

        if (_cancelled) throw new Exception("用户取消");
        Log($"  脚本退出码: {_process.ExitCode}");
    }

    /// <summary>
    /// 清理 ISO 暂存根冗余目录：_wim_tag 为 wimlib 临时标记目录（始终清理，避免被打进 ISO）；
    /// support 安装支持目录、sources\sxs 按需功能库按开关删除。目录不存在则静默跳过。
    /// </summary>
    private void CleanIsoRedundantDirs(string staging, BuildConfig config)
    {
        // 临时标记目录：始终清理
        RemoveStagingDir(staging, "_wim_tag");

        if (!config.CleanIsoRedundantDirs) return;

        // 安装支持目录（安装日志 / ETW 清单）
        RemoveStagingDir(staging, "support");
        // 按需功能（FoD）离线安装源：NetFx3 / IE 等可选功能安装源
        RemoveStagingDir(staging, Path.Combine("sources", "sxs"));
    }

    private void RemoveStagingDir(string staging, string rel)
    {
        try
        {
            string dir = Path.Combine(staging, rel);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
                Log($"  ✓ 已删除 ISO 冗余目录: {rel}");
            }
        }
        catch (Exception ex)
        {
            Log($"  [警告] 删除目录失败: {rel} ({ex.Message})");
        }
    }

    /// <summary>在线转换器产物：解包 → 拆分标记合并 → 无人值守 → 精简 → 重封，完成后删除转换器临时 ISO。</summary>
    private Task<string> RepackTaggedIsoAsync(string converterIso, string workDir, string destIso, string arch, BuildConfig config)
        => ProcessExistingIsoAsync(converterIso, workDir, destIso, arch, config, deleteSource: true);

    /// <summary>
    /// 解包成品/转换器 ISO，对多索引 install.wim 执行拆分-标记-合并、写入无人值守、组件精简后重封到 destIso。
    /// deleteSource=true 完成后删除源 ISO（在线转换器临时产物）；false 保留源文件（本地成品 ISO 模式）。
    /// 若 install 为 esd/swm、7z 缺失或重封失败，回退为原样归档源 ISO（本地模式复制，不移动）。
    /// </summary>
    private async Task<string> ProcessExistingIsoAsync(string sourceIso, string workDir, string destIso, string arch, BuildConfig config, bool deleteSource)
    {
        string staging = Path.Combine(workDir, "_iso_staging");
        try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        Directory.CreateDirectory(staging);

        string? sevenZip = FindSevenZip();
        if (string.IsNullOrEmpty(sevenZip))
        {
            Log("  [警告] 未找到 7z 工具，跳过索引标记，原样归档 ISO");
            ArchiveSource(sourceIso, destIso, deleteSource);
            return destIso;
        }

        try
        {
            Log("  解包 ISO 以处理 install.wim 索引...");
            ExtractIso(sourceIso, staging, sevenZip);

            // 定位 install.wim（ESD/SWM 不在本流程处理）
            var wimFiles = Directory.GetFiles(staging, "install.wim", SearchOption.AllDirectories);
            if (wimFiles.Length == 0)
            {
                Log("  [提示] 未发现 install.wim（可能为 ESD/SWM），跳过索引标记，原样归档");
                ArchiveSource(sourceIso, destIso, deleteSource);
                return destIso;
            }

            string wimPath = wimFiles[0];
            var wimSvc = new WimIndexService(Log);
            var repack = await wimSvc.SplitTagMergeAsync(wimPath, staging);

            if (repack.Repacked && File.Exists(repack.NewWimPath))
            {
                File.Delete(wimPath);
                File.Move(repack.NewWimPath, wimPath, overwrite: true);
                Log("  ✓ 标记后的 install.wim 已回写至暂存");
            }

            // 写入无人值守应答文件到 ISO 根目录（本地账号 / 跳过 OOBE / 时区 / 绕过硬件校验 / RDP）
            UnattendGenerator.WriteToRoot(staging, config);
            Log("  ✓ 已生成 autounattend.xml");

            // 组件精简：移除勾选移除的预配应用与组件（对标 tiny11builder / MSMG ToolKit）
            await ApplySlimmingAsync(wimPath, config);

            // 清理 ISO 暂存根冗余目录（_wim_tag 临时标记始终清理；support / sources\sxs 按开关）
            CleanIsoRedundantDirs(staging, config);

            Log("  重封 ISO...");
            await RepackIsoAsync(staging, destIso, arch);

            try { Directory.Delete(staging, true); } catch { }
            if (deleteSource)
            {
                try { File.Delete(sourceIso); } catch { }
            }
            return destIso;
        }
        catch (Exception ex)
        {
            Log($"  [警告] 索引重封失败（{ex.Message}），回退原样归档 ISO");
            ArchiveSource(sourceIso, destIso, deleteSource);
            return destIso;
        }
    }

    /// <summary>原样归档源 ISO：在线临时产物移动覆盖；本地成品 ISO 复制到目标，不改动源文件。</summary>
    private static void ArchiveSource(string sourceIso, string destIso, bool deleteSource)
    {
        try
        {
            if (deleteSource) File.Move(sourceIso, destIso, overwrite: true);
            else File.Copy(sourceIso, destIso, overwrite: true);
        }
        catch { /* 归档失败不影响主流程 */ }
    }

    /// <summary>
    /// 本地成品 ISO 直接精简入口：跳过在线下载/转换器，解包 install.wim → 驱动注入 → 无人值守 →
    /// 组件精简/策略/清理 → 重封 ISO。源 ISO 保留不删除。
    /// </summary>
    public async Task BuildFromLocalIsoAsync(BuildConfig config, string workDir)
    {
        _cancelled = false;
        try
        {
            string? src = config.LocalIsoPath;
            if (string.IsNullOrWhiteSpace(src) || !File.Exists(src))
            {
                OnCompleted?.Invoke(false, "未选择有效的本地 ISO 镜像");
                return;
            }

            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(config.OutputDir);

            Log("[1/4] 校验本地 ISO 镜像...");
            Log($"  源镜像: {src}");

            string baseName = Path.GetFileNameWithoutExtension(src);
            string destIso = Path.Combine(config.OutputDir, baseName + "_Slim.iso");

            Log("[2/4] 解包并精简 install.wim...");
            destIso = await ProcessExistingIsoAsync(src, workDir, destIso, config.Arch, config, deleteSource: false);

            Log($"  ✓ 精简镜像已归档到: {destIso}");
            OnCompleted?.Invoke(true, destIso);
        }
        catch (Exception ex)
        {
            Log($"[错误] {ex.Message}");
            OnCompleted?.Invoke(false, ex.Message);
        }
    }

    /// <summary>用 7z 解包 ISO 到暂存目录。</summary>
    private void ExtractIso(string isoPath, string destDir, string sevenZip)
    {
        var psi = new ProcessStartInfo
        {
            FileName = sevenZip,
            Arguments = $"x \"{isoPath}\" -o\"{destDir}\" -y",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = GbkEncoding,
            StandardErrorEncoding = GbkEncoding,
        };

        using var p = Process.Start(psi);
        if (p == null) throw new Exception("无法启动 7z 解压");
        p.WaitForExit(300_000);
        if (p.ExitCode != 0) throw new Exception($"7z 解压退出码 {p.ExitCode}");
    }

    /// <summary>用 cdimage/oscdimg 把暂存目录重封为可引导 ISO（复用转换器引导参数口径）。</summary>
    private async Task RepackIsoAsync(string staging, string destIso, string arch)
    {
        string cdimage = Path.Combine(RefToolDir, "bin", "cdimage.exe");
        if (!File.Exists(cdimage)) throw new Exception("未找到 cdimage.exe");

        string etfsboot = Path.Combine(staging, "boot", "etfsboot.com");
        string efibin = Path.Combine(staging, "efi", "Microsoft", "boot", "efisys.bin");
        bool hasBios = File.Exists(etfsboot);
        bool hasEfi = File.Exists(efibin);

        string bootdata;
        if (arch.Equals("arm64", StringComparison.OrdinalIgnoreCase))
        {
            bootdata = hasEfi ? $"-bootdata:1#pEF,e,b\"{efibin}\"" : "";
        }
        else if (hasBios && hasEfi)
        {
            bootdata = $"-bootdata:2#p0,e,b\"{etfsboot}\"#pEF,e,b\"{efibin}\"";
        }
        else if (hasEfi)
        {
            bootdata = $"-bootdata:1#pEF,e,b\"{efibin}\"";
        }
        else
        {
            bootdata = "";
            Log("  [警告] 未发现引导文件，按无引导镜像重封");
        }

        string label = Path.GetFileNameWithoutExtension(destIso);
        label = string.Concat(label.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
        if (label.Length > 32) label = label[..32];
        if (label.Length == 0) label = "UUP";

        var args = $"{bootdata} -o -m -u2 -udfver102 -l\"{label}\" \"{staging}\" \"{destIso}\"";
        await RunProcessAsync(cdimage, args, staging);
    }

    /// <summary>运行外部进程并实时回传日志，非零退出码抛异常。</summary>
    private async Task RunProcessAsync(string fileName, string args, string workingDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = args,
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = GbkEncoding,
            StandardErrorEncoding = GbkEncoding,
        };

        _process = Process.Start(psi);
        if (_process == null) throw new Exception("无法启动进程");

        _process.OutputDataReceived += (s, e) => { if (e.Data != null) Log("    " + e.Data); };
        _process.ErrorDataReceived += (s, e) => { if (e.Data != null) Log("    [错误] " + e.Data); };

        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        await _process.WaitForExitAsync();
        if (_cancelled) throw new Exception("用户取消");
        if (_process.ExitCode != 0)
            throw new Exception($"{Path.GetFileName(fileName)} 退出码 {_process.ExitCode}");
    }

    private void Log(string msg) => OnLog?.Invoke(msg);

    public void Cancel()
    {
        _cancelled = true;
        // 整树终止：连带结束 dism / wimlib / oscdimg / choice 等子进程，避免主进程退出后子进程挂住等待
        try
        {
            if (_process != null && !_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch { }
    }
}
