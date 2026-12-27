using System.Diagnostics;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;

namespace UupDist.Core;

/// <summary>本机分区（复刻 AU3 <c>_WMIPARTITIONS / _FILLPARTITIONCOMBOS</c> 口径）。</summary>
public sealed class SysVolume
{
    public string DriveLetter { get; set; } = "";
    public string DiskIndex { get; set; } = "";
    public string PartitionNo { get; set; } = "";
    public string FileSystem { get; set; } = "未知";
    public double SizeGb { get; set; }
    public bool IsBoot { get; set; }
    public bool IsSystem { get; set; }

    /// <summary>下拉显示文本：磁盘X分区Y 盘符:（FS，大小）。</summary>
    public string DisplayText
    {
        get
        {
            string drive = string.IsNullOrEmpty(DriveLetter) ? "无盘符" : $"{DriveLetter}:";
            return $"磁盘{DiskIndex}分区{PartitionNo} {drive}（{FileSystem}，{FormatSize(SizeGb * 1024 * 1024 * 1024)}" +
                   (IsSystem ? "，系统分区" : IsBoot ? "，引导分区" : "") + "）";
        }
    }

    /// <summary>盘符冒号形式，如 D:；无盘符返回空。</summary>
    public string DriveColon => string.IsNullOrEmpty(DriveLetter) ? "" : $"{DriveLetter}:";

    private static string FormatSize(double bytes)
    {
        if (bytes >= 1024.0 * 1024 * 1024) return $"{bytes / 1024 / 1024 / 1024:0.#}GB";
        if (bytes >= 1024.0 * 1024) return $"{bytes / 1024 / 1024:0.#}MB";
        if (bytes >= 1024.0) return $"{bytes / 1024:0.#}KB";
        return $"{bytes:0}B";
    }
}

/// <summary>镜像内单个版本索引。</summary>
public sealed class SysImageIndex
{
    public int Idx { get; set; }
    public string Name { get; set; } = "";
    public string BuildLabel { get; set; } = "";
    public string SizeText { get; set; } = "";

    public string Display =>
        string.IsNullOrWhiteSpace(BuildLabel) && string.IsNullOrWhiteSpace(SizeText)
            ? $"{Idx} - {Name}"
            : $"{Idx} - {Name}" +
              (string.IsNullOrWhiteSpace(BuildLabel) ? "" : $"（版本 {BuildLabel}）") +
              (string.IsNullOrWhiteSpace(SizeText) ? "" : $"，展开约 {SizeText}");
}

/// <summary>一次系统安装的计划参数。</summary>
public sealed class SysInstallPlan
{
    /// <summary>原始所选镜像（wim/esd/iso）。</summary>
    public string ImagePath { get; set; } = "";

    /// <summary>实际部署用镜像（iso 装载后定位到的 install.wim/esd）。</summary>
    public string InstallImage { get; set; } = "";

    /// <summary>镜像索引（1 起始）。</summary>
    public int Index { get; set; } = 1;

    /// <summary>系统分区（NTFS，将被格式化覆盖）。</summary>
    public SysVolume? SysVolume { get; set; }

    /// <summary>引导分区（FAT32/ESP）。</summary>
    public SysVolume? BootVolume { get; set; }

    /// <summary>.NET 3.5 安装源 cab 路径（留空不集成）。</summary>
    public string NetSrc { get; set; } = "";

    /// <summary>无人值守下拉选择原文。</summary>
    public string UnattendChoice { get; set; } = "不使用（默认）";

    /// <summary>自定义无人值守 xml 路径（选择“浏览自定义文件…”时填写）。</summary>
    public string UnattendFile { get; set; } = "";

    /// <summary>是否曾装载 ISO（结束后需卸载）。</summary>
    public bool IsoMounted { get; set; }
}

/// <summary>
/// 系统安装服务：分区/磁盘枚举（CIM）、镜像索引读取（DISM 兜底）、
/// 应用镜像 → bcdboot 引导 → .NET 3.5 → 无人值守注入。命令口径复刻 AU3 <c>_SYSWORKERMAIN</c>。
/// </summary>
public static class SysInstallService
{
    // ===================== 分区枚举 =====================

    /// <summary>枚举本机分区；WMI 不可用时返回空列表。</summary>
    public static List<SysVolume> EnumerateVolumes()
    {
        var vols = new List<SysVolume>();
        try
        {
            // 系统盘盘符首字母（大写）
            string sysDrive = "";
            using (var osSearch = new ManagementObjectSearcher("SELECT SystemDrive FROM Win32_OperatingSystem"))
            {
                foreach (ManagementObject os in osSearch.Get())
                {
                    var sd = os["SystemDrive"]?.ToString() ?? "";
                    if (sd.Length > 0) sysDrive = sd[..1].ToUpperInvariant();
                    break;
                }
            }

            // 分区 → 盘符映射：键 "磁盘#分区0"（0 起始）→ 盘符字母
            var map = new Dictionary<string, string>();
            using (var relSearch = new ManagementObjectSearcher("SELECT Antecedent, Dependent FROM Win32_LogicalDiskToPartition"))
            {
                foreach (ManagementObject rel in relSearch.Get())
                {
                    var ant = rel["Antecedent"]?.ToString() ?? "";
                    var dep = rel["Dependent"]?.ToString() ?? "";
                    var ma = Regex.Match(ant, @"Disk #(\d+), Partition #(\d+)");
                    var md = Regex.Match(dep, @"DeviceID=""([A-Z]):""");
                    if (ma.Success && md.Success)
                        map[$"{ma.Groups[1].Value}#{ma.Groups[2].Value}"] = md.Groups[1].Value;
                }
            }

            // 盘符 → 文件系统
            var fs = new Dictionary<string, string>();
            using (var ldSearch = new ManagementObjectSearcher("SELECT DeviceID, FileSystem FROM Win32_LogicalDisk"))
            {
                foreach (ManagementObject ld in ldSearch.Get())
                {
                    var dev = ld["DeviceID"]?.ToString() ?? "";
                    var m = Regex.Match(dev, @"^([A-Z]):");
                    if (m.Success) fs[m.Groups[1].Value] = ld["FileSystem"]?.ToString() ?? "";
                }
            }

            using (var partSearch = new ManagementObjectSearcher("SELECT DeviceID, Type, Size, BootPartition FROM Win32_DiskPartition"))
            {
                foreach (ManagementObject p in partSearch.Get())
                {
                    var dev = p["DeviceID"]?.ToString() ?? "";
                    var m = Regex.Match(dev, @"Disk #(\d+), Partition #(\d+)");
                    if (!m.Success) continue;

                    string disk = m.Groups[1].Value;
                    string part0 = m.Groups[2].Value;
                    map.TryGetValue($"{disk}#{part0}", out string? drive);
                    drive ??= "";

                    string? f = null;
                    if (drive.Length > 0) fs.TryGetValue(drive, out f);
                    if (string.IsNullOrEmpty(f))
                    {
                        var type = p["Type"]?.ToString() ?? "";
                        f = type.Contains("System", StringComparison.OrdinalIgnoreCase) ? "ESP" : "未知";
                    }

                    long size = ToLong(p["Size"]);
                    vols.Add(new SysVolume
                    {
                        DriveLetter = drive,
                        DiskIndex = disk,
                        PartitionNo = (int.Parse(part0) + 1).ToString(),
                        FileSystem = f,
                        SizeGb = Math.Round(size / 1024.0 / 1024 / 1024, 2),
                        IsBoot = p["BootPartition"] is bool b && b,
                        IsSystem = drive.Length > 0 && drive.Equals(sysDrive, StringComparison.OrdinalIgnoreCase),
                    });
                }
            }
        }
        catch { /* WMI 不可用返回空列表，界面给出提示 */ }
        return vols;
    }

    /// <summary>WMI 数值字段统一转 long（uint64/int/double 均可能出现）。</summary>
    private static long ToLong(object? v) => v switch
    {
        long l => l,
        ulong u => (long)u,
        int i => i,
        double d => (long)d,
        _ => 0,
    };

    /// <summary>引导分区候选：FAT32 / ESP / FAT16 / FAT 且容量 ≥ 80MB（复刻 AU3 过滤口径）。</summary>
    public static IEnumerable<SysVolume> BootCandidates(IEnumerable<SysVolume> vols) =>
        vols.Where(v =>
        {
            string fs = v.FileSystem.ToUpperInvariant();
            bool fsOk = fs is "FAT32" or "ESP" or "FAT16" or "FAT";
            return fsOk && v.SizeGb >= 0.078125;
        });

    /// <summary>系统分区候选：NTFS。</summary>
    public static IEnumerable<SysVolume> SysCandidates(IEnumerable<SysVolume> vols) =>
        vols.Where(v => v.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase));

    // ===================== 镜像装载与索引 =====================

    /// <summary>
    /// 装载镜像：wim/esd 直接采用；iso 经 Mount-DiskImage 定位 sources\install.wim / install.esd。
    /// 返回解析后的安装镜像路径；找不到返回空串。
    /// </summary>
    public static string ResolveInstallImage(string imagePath, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return "";
        string ext = Path.GetExtension(imagePath).ToLowerInvariant();

        if (ext != ".iso")
        {
            return File.Exists(imagePath) ? imagePath : "";
        }

        // 装载 ISO
        var drive = MountIso(imagePath);
        if (string.IsNullOrEmpty(drive))
        {
            log("ISO 装载失败，请检查镜像完整性或管理员权限。");
            return "";
        }

        foreach (var name in new[] { "install.wim", "install.esd" })
        {
            var candidate = Path.Combine(drive + @":\", "sources", name);
            if (File.Exists(candidate))
            {
                log($"ISO 已装载到 {drive}:，识别到：{candidate}");
                return candidate;
            }
        }
        log($"ISO 已装载到 {drive}:，但未找到 sources\\install.wim / install.esd。");
        return "";
    }

    /// <summary>读取镜像索引（DISM /Get-WimInfo 兜底）；失败返回空列表。</summary>
    public static List<SysImageIndex> ReadIndexes(string installImage)
    {
        var list = new List<SysImageIndex>();
        if (string.IsNullOrWhiteSpace(installImage) || !File.Exists(installImage)) return list;

        string comspec = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        string output = RunCapture(comspec, $"/c dism /Get-WimInfo /WimFile:\"{installImage}\" /English");
        if (string.IsNullOrWhiteSpace(output)) return list;

        SysImageIndex? cur = null;
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;

            var idx = Regex.Match(line, @"^(?:Index|索引)\s*:\s*(\d+)", RegexOptions.IgnoreCase);
            if (idx.Success)
            {
                if (cur != null) list.Add(cur);
                cur = new SysImageIndex { Idx = int.Parse(idx.Groups[1].Value) };
                continue;
            }
            if (cur == null) continue;

            var name = Regex.Match(line, @"^(?:Name|名称)\s*:\s*(.+)", RegexOptions.IgnoreCase);
            if (name.Success && string.IsNullOrEmpty(cur.Name)) cur.Name = name.Groups[1].Value.Trim();

            var build = Regex.Match(line, @"^(?:Build|内部版本)\s*:\s*(\S+)", RegexOptions.IgnoreCase);
            if (build.Success && string.IsNullOrEmpty(cur.BuildLabel)) cur.BuildLabel = build.Groups[1].Value;

            var size = Regex.Match(line, @"^(?:Size|大小)\s*:\s*([\d.,]+)\s*([KMG]?B)", RegexOptions.IgnoreCase);
            if (size.Success) cur.SizeText = size.Value.Trim();
        }
        if (cur != null) list.Add(cur);
        return list;
    }

    // ===================== 命令构造 =====================

    private static string ApplyImageCmd(string image, int index, string sysDrive) =>
        Path.GetExtension(image).Equals(".esd", StringComparison.OrdinalIgnoreCase)
            ? $"dism /Apply-ESD /ImageFile:\"{image}\" /Index:{index} /ApplyDir:\"{sysDrive}\\\""
            : $"dism /Apply-Image /ImageFile:\"{image}\" /Index:{index} /ApplyDir:\"{sysDrive}\\\"";

    private static string BcdbootCmd(string sysDrive, string bootDrive) =>
        $"bcdboot \"{sysDrive}\\Windows\" /s {bootDrive} /f ALL";

    private static string NetFx3Cmd(string sysDrive, string netSrc) =>
        $"Dism /Image:\"{sysDrive}\\\" /Enable-Feature /FeatureName:NetFx3 /All /Source:\"{netSrc}\" /LimitAccess";

    // ===================== 安装执行 =====================

    /// <summary>执行系统安装：应用镜像 → 引导 → .NET 3.5 → 无人值守 → 卸载 ISO。</summary>
    public static async Task<(bool Ok, string Message)> InstallAsync(SysInstallPlan plan, Action<string> log, CancellationToken ct)
    {
        if (plan.SysVolume == null || plan.BootVolume == null)
            return (false, "请选择引导分区和系统分区。");

        string sys = plan.SysVolume.DriveColon;
        string boot = plan.BootVolume.DriveColon;
        if (string.IsNullOrEmpty(sys)) return (false, "系统分区必须带盘符才能执行部署。");
        if (string.IsNullOrEmpty(boot)) return (false, "引导分区必须带盘符（无盘符请先在磁盘管理分配）。");

        // 1. 应用镜像
        log($"正在应用镜像到 {sys}\\（索引 {plan.Index}），请勿关闭工具箱…");
        var apply = ApplyImageCmd(plan.InstallImage, plan.Index, sys);
        var (code1, out1) = await RunCmdAsync(apply, ct);
        if (code1 != 0)
        {
            log($"镜像应用失败（退出码 {code1}）。请检查镜像有效性、目标分区格式（需 NTFS）与磁盘空间。");
            await CleanupAsync(plan, log);
            return (false, $"镜像应用失败（退出码 {code1}）。");
        }
        log("镜像应用完成。");

        // 2. 写入引导
        log($"正在写入引导到 {boot}（bcdboot）…");
        var bcd = BcdbootCmd(sys, boot);
        var (code2, _) = await RunCmdAsync(bcd, ct);
        log(code2 == 0 ? "引导写入完成。" : $"引导写入失败（退出码 {code2}），可稍后手动运行：{bcd}");

        // 3. 集成 .NET 3.5
        if (!string.IsNullOrWhiteSpace(plan.NetSrc))
        {
            log($"正在集成 .NET 3.5 到 {sys}\\…");
            var net = NetFx3Cmd(sys, plan.NetSrc);
            var (code3, _) = await RunCmdAsync(net, ct);
            log(code3 == 0 ? ".NET 3.5 已集成。" : $".NET 3.5 集成失败（退出码 {code3}），可进入系统后在线启用。");
        }

        // 4. 注入无人值守
        await InjectUnattendAsync(sys, plan, log);

        // 5. 卸载 ISO / 清理
        await CleanupAsync(plan, log);

        log($"系统安装完成！镜像已部署到 {sys}\\，引导已写入 {boot}。请备份数据并重启电脑进入新系统。");
        return (true, $"安装完成：镜像已部署到 {sys}\\，引导已写入 {boot}。");
    }

    /// <summary>单独修复引导：bcdboot 系统分区\Windows → 引导分区。</summary>
    public static async Task<(bool Ok, string Message)> RepairBootAsync(SysInstallPlan plan, Action<string> log, CancellationToken ct)
    {
        if (plan.SysVolume == null || plan.BootVolume == null)
            return (false, "请选择引导分区和系统分区。");
        string sys = plan.SysVolume.DriveColon;
        string boot = plan.BootVolume.DriveColon;
        if (string.IsNullOrEmpty(sys)) return (false, "系统分区必须带盘符才能执行 bcdboot。");
        if (string.IsNullOrEmpty(boot)) return (false, "引导分区必须带盘符。");

        var bcd = BcdbootCmd(sys, boot);
        log($"正在修复引导：{bcd}");
        var (code, _) = await RunCmdAsync(bcd, ct);
        if (code != 0)
        {
            log($"引导修复失败（退出码 {code}）。可稍后手动运行：{bcd}");
            return (false, $"引导修复失败（退出码 {code}）。");
        }
        log("引导修复完成！已为系统分区写入引导到所选引导分区。");
        return (true, "引导修复完成。");
    }

    // ===================== 无人值守 =====================

    /// <summary>向目标系统 Panther 目录写入 unattend.xml（UTF-8 BOM）。</summary>
    private static Task InjectUnattendAsync(string sysDrive, SysInstallPlan plan, Action<string> log)
    {
        if (plan.UnattendChoice == "不使用（默认）") return Task.CompletedTask;

        string xml = "";
        if (plan.UnattendChoice == "浏览自定义文件…")
        {
            if (!string.IsNullOrWhiteSpace(plan.UnattendFile) && File.Exists(plan.UnattendFile))
            {
                xml = File.ReadAllText(plan.UnattendFile, Encoding.UTF8);
            }
        }
        else
        {
            xml = GenerateUnattendXml();
        }

        if (string.IsNullOrWhiteSpace(xml))
        {
            log("无人值守文件为空或读取失败，已跳过。");
            return Task.CompletedTask;
        }

        try
        {
            string panther = Path.Combine(sysDrive + @":\", "Windows", "Panther");
            Directory.CreateDirectory(panther);
            string target = Path.Combine(panther, "unattend.xml");
            // 复刻 AU3：写 UTF-8 BOM 头 + XML 内容
            File.WriteAllText(target, xml, new UTF8Encoding(true));
            log($"无人值守已注入 {target}（首次进入将启用 Administrator，默认密码 123456）。");
        }
        catch (Exception ex)
        {
            log($"无人值守写入失败：{ex.Message}");
        }
        return Task.CompletedTask;
    }

    /// <summary>内置无人值守应答文件（复刻 AU3 <c>_GENERATEUNATTENDXML</c>）。</summary>
    public static string GenerateUnattendXml()
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.AppendLine("<unattend xmlns=\"urn:schemas-microsoft-com:unattend\">");
        sb.AppendLine("    <settings pass=\"specialize\">");
        sb.AppendLine("        <component name=\"Microsoft-Windows-Shell-Setup\" processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">");
        sb.AppendLine("            <ComputerName>WIN-PC</ComputerName>");
        sb.AppendLine("            <AutoLogon>");
        sb.AppendLine("                <Password><Value>123456</Value><PlainText>true</PlainText></Password>");
        sb.AppendLine("                <Enabled>true</Enabled>");
        sb.AppendLine("                <LogonCount>1</LogonCount>");
        sb.AppendLine("                <Username>Administrator</Username>");
        sb.AppendLine("            </AutoLogon>");
        sb.AppendLine("        </component>");
        sb.AppendLine("    </settings>");
        sb.AppendLine("    <settings pass=\"oobeSystem\">");
        sb.AppendLine("        <component name=\"Microsoft-Windows-Shell-Setup\" processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">");
        sb.AppendLine("            <OOBE>");
        sb.AppendLine("                <HideEULAPage>true</HideEULAPage>");
        sb.AppendLine("                <HideLocalAccountScreen>true</HideLocalAccountScreen>");
        sb.AppendLine("                <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>");
        sb.AppendLine("                <HideOnlineAccountScreens>true</HideOnlineAccountScreens>");
        sb.AppendLine("                <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>");
        sb.AppendLine("                <NetworkLocation>Work</NetworkLocation>");
        sb.AppendLine("                <ProtectYourPC>3</ProtectYourPC>");
        sb.AppendLine("                <SkipMachineOOBE>true</SkipMachineOOBE>");
        sb.AppendLine("                <SkipUserOOBE>true</SkipUserOOBE>");
        sb.AppendLine("            </OOBE>");
        sb.AppendLine("            <UserAccounts>");
        sb.AppendLine("                <AdministratorPassword>");
        sb.AppendLine("                    <Value>123456</Value>");
        sb.AppendLine("                    <PlainText>true</PlainText>");
        sb.AppendLine("                </AdministratorPassword>");
        sb.AppendLine("            </UserAccounts>");
        sb.AppendLine("            <AutoLogon>");
        sb.AppendLine("                <Password><Value>123456</Value><PlainText>true</PlainText></Password>");
        sb.AppendLine("                <Enabled>true</Enabled>");
        sb.AppendLine("                <LogonCount>1</LogonCount>");
        sb.AppendLine("                <Username>Administrator</Username>");
        sb.AppendLine("            </AutoLogon>");
        sb.AppendLine("        </component>");
        sb.AppendLine("    </settings>");
        sb.AppendLine("</unattend>");
        return sb.ToString();
    }

    // ===================== 内部工具 =====================

    private static string MountIso(string isoPath)
    {
        string? host = PwshHost.Resolve();
        if (string.IsNullOrEmpty(host)) return "";
        try
        {
            string script =
                $"Mount-DiskImage -ImagePath '{isoPath}' -PassThru | Get-Volume | Select-Object -ExpandProperty DriveLetter";
            var psi = new ProcessStartInfo
            {
                FileName = host,
                Arguments = "-NoProfile -ExecutionPolicy Bypass -Command \"" + script.Replace("\"", "\\\"") + "\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            string outp = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(15000);
            var m = Regex.Match(outp, @"([A-Z])");
            return m.Success ? m.Groups[1].Value : "";
        }
        catch { return ""; }
    }

    private static void UnmountIso(string isoPath)
    {
        string? host = PwshHost.Resolve();
        if (string.IsNullOrEmpty(host)) return;
        try
        {
            string script = $"Dismount-DiskImage -ImagePath '{isoPath}' -ErrorAction SilentlyContinue";
            var psi = new ProcessStartInfo
            {
                FileName = host,
                Arguments = "-NoProfile -ExecutionPolicy Bypass -Command \"" + script.Replace("\"", "\\\"") + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(10000);
        }
        catch { /* 卸载失败不阻断主流程 */ }
    }

    private static async Task CleanupAsync(SysInstallPlan plan, Action<string> log)
    {
        if (plan.IsoMounted && !string.IsNullOrWhiteSpace(plan.ImagePath))
        {
            UnmountIso(plan.ImagePath);
            log("ISO 已卸载。");
        }
        await Task.CompletedTask;
    }

    private static async Task<(int Code, string Output)> RunCmdAsync(string command, CancellationToken ct)
    {
        string comspec = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        var psi = new ProcessStartInfo
        {
            FileName = comspec,
            Arguments = "/c " + command,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.GetEncoding(936),
            StandardErrorEncoding = Encoding.GetEncoding(936),
        };

        using var proc = new Process { StartInfo = psi };
        var sb = new StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return (proc.ExitCode, sb.ToString().Trim());
    }

    private static string RunCapture(string fileName, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            string outp = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            return outp;
        }
        catch { return ""; }
    }
}
