using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Principal;
using System.Text;

namespace UupDist.Core;

/// <summary>
/// LTSC 补丁更新管线：在线获取 adavak Win_ISO_Patching_Scripts 脚本包 →
/// 按 <see cref="LtscConfig"/> 生成 W10UI.ini → 放置原版镜像 → 调用 Start.cmd 集成最新补丁并重封 ISO。
/// 与在线 UUP 制作管线相互独立。
/// </summary>
public class LtscPatcherService
{
    static LtscPatcherService() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static readonly Encoding GbkEncoding = Encoding.GetEncoding(936);

    /// <summary>adavak 脚本包 GitHub codeload 直链（master 分支 zip）。</summary>
    private const string ToolkitZipUrl =
        "https://codeload.github.com/adavak/Win_ISO_Patching_Scripts/zip/refs/heads/master";

    private readonly HttpClient _http = CreateHttpClient();

    private Process? _process;
    private bool _cancelled;

    /// <summary>脚本日志回显（原样上行到主窗日志框）。</summary>
    public event Action<string>? OnLog;

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("UupDist/1.0");
        return client;
    }

    private void Log(string msg) => OnLog?.Invoke(msg);

    /// <summary>完整 LTSC 补丁流程，返回成品 ISO 所在目录。</summary>
    public async Task<string> RunAsync(LtscConfig config, string outputRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(config.SourceIsoPath) || !File.Exists(config.SourceIsoPath))
            throw new Exception("请先选择原版 LTSC / IoT LTSC 镜像 ISO");

        string workDir = Path.Combine(outputRoot, "Work", "ltsc");
        if (workDir.Contains(' '))
            throw new Exception("脚本要求工作路径不含空格，请调整工具输出目录后重试");
        Directory.CreateDirectory(workDir);

        Log("[1/3] 获取 Win_ISO_Patching_Scripts 脚本包...");
        string toolDir = await EnsureToolkitAsync(workDir, cancellationToken);

        Log("[2/3] 写入补丁配置并放置原版镜像...");
        string iniPath = Path.Combine(toolDir, "W10UI.ini");
        File.WriteAllText(iniPath, config.BuildIni(), new UTF8Encoding(false));

        // Start.cmd 扫描脚本根目录下的单个 *.iso；先清掉残留旧 ISO，避免“多个 ISO”报错
        foreach (var oldIso in Directory.GetFiles(toolDir, "*.iso"))
        {
            try { File.Delete(oldIso); } catch { }
        }
        string isoName = Path.GetFileName(config.SourceIsoPath);
        File.Copy(config.SourceIsoPath, Path.Combine(toolDir, isoName), true);
        Log($"  原版镜像已就位：{isoName}");

        Log("[3/3] 开始集成最新补丁并制作 ISO（耗时较长，请耐心等待）...");
        await RunStartCmdAsync(toolDir, cancellationToken);

        // 成品 ISO 输出到脚本根目录（ini ISODir 留空 → 脚本当前目录）
        return toolDir;
    }

    /// <summary>下载并解压脚本包；已存在 Start.cmd 则复用，避免重复下载。返回脚本根目录。</summary>
    private async Task<string> EnsureToolkitAsync(string workDir, CancellationToken cancellationToken)
    {
        // 复用已有脚本目录（固定落点 workDir\toolkit）
        string toolDir = Path.Combine(workDir, "toolkit");
        if (File.Exists(Path.Combine(toolDir, "Start.cmd")))
        {
            Log("  ✓ 脚本包已存在，复用本地副本");
            return toolDir;
        }

        string zipPath = Path.Combine(workDir, "toolkit.zip");
        Log("  正在从 GitHub 下载脚本包...");
        using (var resp = await _http.GetAsync(ToolkitZipUrl, cancellationToken))
        {
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(zipPath);
            await resp.Content.CopyToAsync(fs, cancellationToken);
        }

        string extractDir = Path.Combine(workDir, "extract");
        if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
        ZipFile.ExtractToDirectory(zipPath, extractDir);
        try { File.Delete(zipPath); } catch { }

        // zip 顶层通常为 <repo>-<branch>，定位含 Start.cmd 的目录，再整体归位到 toolkit
        var extracted = Directory.EnumerateDirectories(extractDir, "*", SearchOption.AllDirectories)
            .FirstOrDefault(d => File.Exists(Path.Combine(d, "Start.cmd")));
        if (extracted == null)
            throw new Exception("脚本包解压后未找到 Start.cmd，包结构可能已变更");

        if (Directory.Exists(toolDir)) Directory.Delete(toolDir, true);
        Directory.Move(extracted, toolDir);
        try { Directory.Delete(extractDir, true); } catch { }

        Log("  ✓ 脚本包就绪：" + Path.GetFileName(toolDir));
        return toolDir;
    }

    /// <summary>调用 Start.cmd，回显标准输出/错误，等待脚本结束；choice 退出提示自动应答。</summary>
    private async Task RunStartCmdAsync(string toolDir, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/q /c Start.cmd",
            WorkingDirectory = toolDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = GbkEncoding,
            StandardErrorEncoding = GbkEncoding,
        };

        _process = Process.Start(psi);
        if (_process == null) throw new Exception("无法启动补丁脚本 Start.cmd");

        bool answeredExit = false;

        void Emit(string? raw)
        {
            if (raw == null) return;
            string line = LogSanitizer.StripAnsi(raw);
            if (LogSanitizer.IsBlank(line)) return;
            Log("  " + line);

            // 脚本结尾 `choice /c 7` 等待按键；检测到退出提示后自动喂 7，避免挂起
            if (!answeredExit &&
                (line.Contains("按 7 退出", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("Press 7 to exit", StringComparison.OrdinalIgnoreCase)))
            {
                answeredExit = true;
                try { _process?.StandardInput.WriteLine("7"); } catch { }
            }
        }

        _process.OutputDataReceived += (_, e) => Emit(e.Data);
        _process.ErrorDataReceived += (_, e) => Emit(e.Data);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        try
        {
            await _process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _cancelled = true;
            try { if (!_process.HasExited) _process.Kill(true); } catch { }
            throw;
        }

        if (_cancelled) throw new Exception("用户取消");
        if (_process.ExitCode != 0)
            throw new Exception($"补丁脚本退出码 {_process.ExitCode}，请查看日志定位原因");
    }

    /// <summary>取消当前补丁流程并终止脚本进程树。</summary>
    public void Cancel()
    {
        _cancelled = true;
        try { _process?.Kill(true); } catch { }
    }

    /// <summary>当前进程是否已具备管理员权限（脚本链路需要）。</summary>
    public static bool IsRunAsAdmin()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
