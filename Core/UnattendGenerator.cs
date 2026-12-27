using System.Text;

namespace UupDist.Core;

/// <summary>
/// 按 BuildConfig 生成 autounattend.xml（对标 UnattendedWinstall / schneegans unattend-generator 口径）。
/// 覆盖：本地账号、跳过 OOBE/EULA、时区、绕过 TPM/SecureBoot/CPU/RAM 校验、RDP、隐私项隐藏。
/// 生成结果写入 ISO 根目录，Windows 安装程序启动时自动读取。
/// </summary>
public static class UnattendGenerator
{
    /// <summary>生成 autounattend.xml 内容（UTF-8 无 BOM）。</summary>
    public static string Generate(BuildConfig config)
    {
        string account = string.IsNullOrWhiteSpace(config.UnattendAccount) ? "User" : config.UnattendAccount.Trim();
        string timezone = string.IsNullOrWhiteSpace(config.TimeZone) ? "China Standard Time" : config.TimeZone.Trim();

        // 账户联动：普通管理员账户与内置 Administrator 至少创建一个；两者都关时兜底建普通账户，避免首登无账户。
        bool createStandard = config.CreateStandardAdminAccount || !config.EnableAdminAccount;
        bool createAdmin = config.EnableAdminAccount;
        string ownerName = createStandard ? account : "Administrator";

        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.AppendLine("<unattend xmlns=\"urn:schemas-microsoft-com:unattend\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">");

        // ===== windowsPE：接受 EULA =====
        sb.AppendLine("  <settings pass=\"windowsPE\">");
        sb.AppendLine("    <component name=\"Microsoft-Windows-Setup\" processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\">");
        sb.AppendLine("      <UserData>");
        sb.AppendLine("        <AcceptEula>true</AcceptEula>");
        sb.AppendLine("      </UserData>");
        sb.AppendLine("      <DynamicUpdate><Enable>false</Enable></DynamicUpdate>");
        sb.AppendLine("    </component>");
        sb.AppendLine("  </settings>");

        // ===== specialize：时区 / 绕过硬件校验 / RDP =====
        sb.AppendLine("  <settings pass=\"specialize\">");
        sb.AppendLine("    <component name=\"Microsoft-Windows-Shell-Setup\" processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\">");
        sb.AppendLine($"      <TimeZone>{Escape(timezone)}</TimeZone>");
        sb.AppendLine("    </component>");

        var sync = new List<string>();
        if (config.BypassHwChecks)
        {
            sync.Add("reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassTPMCheck /t REG_DWORD /d 1 /f");
            sync.Add("reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassSecureBootCheck /t REG_DWORD /d 1 /f");
            sync.Add("reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassStorageCheck /t REG_DWORD /d 1 /f");
            sync.Add("reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassCPUCheck /t REG_DWORD /d 1 /f");
            sync.Add("reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassRAMCheck /t REG_DWORD /d 1 /f");
        }
        if (config.EnableRdp)
        {
            sync.Add("reg.exe add \"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Terminal Server\" /v fDenyTSConnections /t REG_DWORD /d 0 /f");
            sync.Add("netsh advfirewall firewall add rule name=\"远程桌面 - TCP 3389\" dir=in action=allow protocol=TCP localport=3389");
        }

        // 新建本地账户：密码永不过期（PowerShell 设置 PasswordNeverExpires）
        if (createStandard)
            sync.Add($"powershell -NoProfile -Command \"Get-LocalUser -Name '{Escape(account)}' | Set-LocalUser -PasswordNeverExpires $true\"");

        // 启用内置 Administrator，并对其执行密码永不过期
        if (createAdmin)
        {
            sync.Add("net user Administrator /active:yes");
            sync.Add("powershell -NoProfile -Command \"Get-LocalUser -Name 'Administrator' | Set-LocalUser -PasswordNeverExpires $true\"");
        }

        // 实时系统兜底：与离线镜像注册表策略互补，specialize 阶段对装好的系统再落一次
        if (config.DisableTelemetry)
        {
            sync.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\DataCollection\" /v AllowTelemetry /t REG_DWORD /d 0 /f");
            sync.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\DataCollection\" /v MaxTelemetryAllowed /t REG_DWORD /d 0 /f");
        }
        if (config.DisableBackgroundApps)
        {
            sync.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\AppPrivacy\" /v LetAppsRunInBackground /t REG_DWORD /d 2 /f");
        }
        if (config.HidePrivacy || config.DisableTelemetry)
        {
            sync.Add("reg.exe add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Privacy\" /v AdvertisingInfo /t REG_DWORD /d 0 /f");
            sync.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\AppPrivacy\" /v LetAppsAccessLocation /t REG_DWORD /d 2 /f");
            sync.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\AppPrivacy\" /v LetAppsAccessAccountInfo /t REG_DWORD /d 2 /f");
            sync.Add("reg.exe add \"HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\AppPrivacy\" /v LetAppsAccessContacts /t REG_DWORD /d 2 /f");
        }

        // 后期任务：登录前（specialize 阶段）执行的命令 / 静默安装 / 注册表导入
        foreach (var task in config.PostSetupTasks)
        {
            if (!task.Enabled || task.Timing != PostSetupTiming.Offline) continue;
            var cmd = PostSetupTasks.BuildFirstLogonCommand(task);
            if (!string.IsNullOrWhiteSpace(cmd)) sync.Add(cmd);
        }

        if (sync.Count > 0)
        {
            sb.AppendLine("    <component name=\"Microsoft-Windows-Deployment\" processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\">");
            sb.AppendLine("      <RunSynchronous>");
            int order = 1;
            foreach (string cmd in sync)
            {
                sb.AppendLine($"        <RunSynchronousCommand wcm:action=\"add\"><Order>{order++}</Order><Path>{Escape(cmd)}</Path></RunSynchronousCommand>");
            }
            sb.AppendLine("      </RunSynchronous>");
            sb.AppendLine("    </component>");
        }
        sb.AppendLine("  </settings>");

        // ===== oobeSystem：跳过 OOBE / 本地账号 / 隐私 =====
        sb.AppendLine("  <settings pass=\"oobeSystem\">");
        sb.AppendLine("    <component name=\"Microsoft-Windows-Shell-Setup\" processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\">");
        sb.AppendLine($"      <RegisteredOwner>{Escape(ownerName)}</RegisteredOwner>");
        sb.AppendLine("      <RegisteredOrganization>");
        sb.AppendLine("      </RegisteredOrganization>");
        if (config.SkipOobe)
        {
            sb.AppendLine("      <HideEULAPage>true</HideEULAPage>");
            sb.AppendLine("      <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>");
            sb.AppendLine("      <HideOnlineAccountScreens>true</HideOnlineAccountScreens>");
            sb.AppendLine("      <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>");
            sb.AppendLine("      <OOBE>");
            sb.AppendLine("        <HideEULAPage>true</HideEULAPage>");
            sb.AppendLine("        <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>");
            sb.AppendLine("        <HideOnlineAccountScreens>true</HideOnlineAccountScreens>");
            sb.AppendLine("        <HideLocalAccountScreen>false</HideLocalAccountScreen>");
            sb.AppendLine("        <ProtectYourPC>3</ProtectYourPC>");
            sb.AppendLine("      </OOBE>");
        }
        sb.AppendLine("      <UserAccounts>");
        sb.AppendLine("        <LocalAccounts>");
        if (createStandard)
        {
            sb.AppendLine("          <LocalAccount wcm:action=\"add\">");
            sb.AppendLine($"            <Name>{Escape(account)}</Name>");
            sb.AppendLine("            <Group>Administrators</Group>");
            sb.AppendLine("            <Password><Value></Value><PlainText>true</PlainText></Password>");
            sb.AppendLine("          </LocalAccount>");
        }
        if (createAdmin)
        {
            sb.AppendLine("          <LocalAccount wcm:action=\"add\">");
            sb.AppendLine("            <Name>Administrator</Name>");
            sb.AppendLine("            <Group>Administrators</Group>");
            sb.AppendLine("            <Password><Value></Value><PlainText>true</PlainText></Password>");
            sb.AppendLine("          </LocalAccount>");
        }
        sb.AppendLine("        </LocalAccounts>");
        sb.AppendLine("      </UserAccounts>");

        // 首次登录命令：只落到「第一个登录用户」的 HKCU。
        // 用于离线 Default hive 写不进去的用户项（实测 25H2 的 CurrentVersion\Search 被限定访问）。
        var firstLogon = new List<string>();
        if (config.TaskbarSearchIcon)
            firstLogon.Add("reg.exe add \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Search\" /v SearchboxTaskbarMode /t REG_DWORD /d 1 /f");

        // 后期任务：进桌面首登执行的命令 / 静默安装 / 注册表导入（文件已离线复制进镜像暂存目录）
        foreach (var task in config.PostSetupTasks)
        {
            if (!task.Enabled || task.Timing != PostSetupTiming.FirstLogon) continue;
            var cmd = PostSetupTasks.BuildFirstLogonCommand(task);
            if (!string.IsNullOrWhiteSpace(cmd)) firstLogon.Add(cmd);
        }
        if (firstLogon.Count > 0)
        {
            sb.AppendLine("      <FirstLogonCommands>");
            int logonOrder = 1;
            foreach (string cmd in firstLogon)
            {
                sb.AppendLine($"        <SynchronousCommand wcm:action=\"add\"><Order>{logonOrder++}</Order><CommandLine>{Escape(cmd)}</CommandLine><Description>首次登录用户项</Description></SynchronousCommand>");
            }
            sb.AppendLine("      </FirstLogonCommands>");
        }

        sb.AppendLine("    </component>");
        sb.AppendLine("  </settings>");

        sb.AppendLine("</unattend>");
        return sb.ToString();
    }

    /// <summary>写入 ISO 根目录的 autounattend.xml（UTF-8 无 BOM）。</summary>
    public static void WriteToRoot(string isoRoot, BuildConfig config)
    {
        string path = Path.Combine(isoRoot, "autounattend.xml");
        File.WriteAllText(path, Generate(config), new UTF8Encoding(false));
    }

    private static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
