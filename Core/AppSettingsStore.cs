using System.Text.Json;
using System.Text;
using System.Text.Encodings.Web;

namespace UupDist.Core;

/// <summary>界面配置持久化 DTO：覆盖版本勾选、高级选项、精简/清理、无人值守、目录与商店应用勾选。</summary>
public class AppSettingsDto
{
    // 版本勾选
    public bool IncludeCoreCountry { get; set; }
    public bool IncludeProfessional { get; set; } = true;
    public bool IncludeEnterprise { get; set; }
    public bool IncludeWorkstation { get; set; }
    public bool IncludeIoTEnterprise { get; set; }

    // 高级选项
    public bool ResetBase { get; set; } = true;
    public bool LCUwinre { get; set; } = true;
    public bool UpdtBootFiles { get; set; } = true;
    public bool SkipEdge { get; set; } = true;
    public bool SkipApps { get; set; } = true;
    public bool CustomList { get; set; }
    public bool NetFx3 { get; set; }
    public bool wim2esd { get; set; }
    public bool Compact { get; set; }
    public int AppsLevel { get; set; } = 1;

    // 组件精简
    public bool RemoveOneDrive { get; set; }
    public bool RemoveCortana { get; set; }
    public bool RemoveXbox { get; set; }
    public bool RemoveWidgets { get; set; }
    public bool RemoveTeams { get; set; }
    public bool RemoveFeedbackHub { get; set; }
    public bool DisableTelemetry { get; set; }
    public bool DisableBackgroundApps { get; set; }
    public bool DisableNonEssentialServices { get; set; }
    public bool RemoveOptionalFoD { get; set; }
    public bool RemoveOptionalPackages { get; set; }

    // 细化单个组件
    public bool RemoveXboxApp { get; set; }
    public bool RemoveXboxIdentity { get; set; }
    public bool RemoveXboxNetwork { get; set; }
    public bool DisableErrorReporting { get; set; }
    public bool DisableRetailDemo { get; set; }
    public bool DisableMapsService { get; set; }
    public bool DisableMailSync { get; set; }
    public bool DisableAdvertising { get; set; }
    public bool DisableCloudSearch { get; set; }
    public bool RemoveSmartScreen { get; set; }
    public bool RemoveDefender { get; set; }
    public bool DisableReservedStorage { get; set; }
    public bool DisableDeviceEncryption { get; set; }
    public bool DisableFastStartup { get; set; }
    public bool DisableNotifications { get; set; }
    public bool DisableGameBar { get; set; }
    public bool DisableDeliveryOptimization { get; set; }
    public bool DisableSystemRestore { get; set; }
    public bool DisableTextSuggestions { get; set; }

    // 更新 / 安全 / 服务 / 网络（机器侧）
    public bool DisableUpdateDrivers { get; set; }
    public bool DisableMrtThroughWua { get; set; }
    public bool DisableUpdateRebootNotifications { get; set; }
    public bool UacInstallerDetectionOff { get; set; }
    public bool UacPromptUserSecureDesktop { get; set; }
    public bool UacPromptAdminElevate { get; set; }
    public bool DisableRemoteRegistry { get; set; }
    public bool DisableDiagnosticPolicy { get; set; }
    public bool DisableHomeGroup { get; set; }
    public bool DisableDefaultShares { get; set; }
    public bool DisableSmb1 { get; set; }
    public bool EnableGpuScheduling { get; set; }
    public bool EnableBypassNro { get; set; }
    public bool EnableStorageSense { get; set; }
    public bool RestartAppsOff { get; set; }
    public bool DisableRemoteAssistance { get; set; }
    public bool DisableCompatAssistant { get; set; }
    public bool TaskbarSearchIcon { get; set; }
    public bool SearchEnhanced { get; set; }

    // 外观 / 资源管理器 / 开始菜单优化
    public bool StartMenuSuggestionsOff { get; set; }
    public bool LockScreenSpotlightOff { get; set; }
    public bool TipsSuggestionsOff { get; set; }
    public bool HighlightNewAppsOff { get; set; }
    public bool AutoInstallRecommendedOff { get; set; }
    public bool StorePromotionOff { get; set; }
    public bool ExplorerOpenToPc { get; set; }
    public bool ShowFileExtensions { get; set; }
    public bool ShowHiddenFiles { get; set; }
    public bool AutoPlayOff { get; set; }
    public bool QuickAccessFrequentOff { get; set; }
    public bool QuickAccessRecentOff { get; set; }
    public bool ClassicContextMenu { get; set; }
    public bool ExplorerSeparateProcess { get; set; }
    public bool ExplorerFullPath { get; set; }
    public bool HideTaskViewButton { get; set; }
    public bool NotificationCenterOff { get; set; }
    public bool TaskbarCombineFull { get; set; }
    public bool HidePeopleBand { get; set; }
    public bool TaskbarClockSeconds { get; set; }
    public bool ShowThisPcIcon { get; set; } = true;
    public bool ShowRecycleBinIcon { get; set; } = true;
    public bool ShowUserFolderIcon { get; set; }
    public bool ShowNetworkIcon { get; set; }
    public bool ShowControlPanelIcon { get; set; }
    public bool ShowLibraryIcon { get; set; }

    // 外观补充（用户侧）
    public bool StartMenuMorePinned { get; set; }
    public bool StartMenuFrequentAppsOff { get; set; }
    public bool ExplorerCompactView { get; set; }
    public bool ExplorerCheckboxesOff { get; set; }
    public bool ExplorerFileSizeInfoTip { get; set; }
    public bool ExplorerStatusBar { get; set; }
    public bool TaskbarAlignLeft { get; set; }
    public bool ShowTaskbarDesktopButton { get; set; }
    public bool ShowAccentTitleBars { get; set; }

    // 镜像内垃圾清理
    public bool CleanEventLogs { get; set; }
    public bool CleanShaderCache { get; set; }
    public bool CleanDefenderTemp { get; set; }
    public bool CleanUpdateCache { get; set; }
    public bool CleanIsoRedundantDirs { get; set; } = true;

    // 无人值守
    public string UnattendAccount { get; set; } = "User";
    public string TimeZone { get; set; } = "China Standard Time";
    public bool SkipOobe { get; set; } = true;
    public bool BypassHwChecks { get; set; } = true;
    public bool EnableRdp { get; set; }
    public bool HidePrivacy { get; set; } = true;
    public bool EnableAdminAccount { get; set; }
    public bool CreateStandardAdminAccount { get; set; } = true;

    // 目录
    public string? DriverSourceDir { get; set; }
    public string? CustomizeDir { get; set; }

    // 本地脚本兜底：上次选择的 uup_download_windows.cmd 路径，重启后自动重新解析
    public string? LocalScriptPath { get; set; }

    // 本地成品 ISO：直接解包精简后重封，跳过在线下载
    public string? LocalIsoPath { get; set; }

    // 商店应用勾选：应用 Id → 是否启用
    public Dictionary<string, bool> StoreApps { get; set; } = new();

    // 后期任务：文件复制 / 命令脚本 / 注册表导入 / 静默安装
    public List<PostSetupTask> PostSetupTasks { get; set; } = new();
}

/// <summary>设置 JSON 读写：无 BOM UTF-8；读取显式指定 UTF-8，避免按系统默认编码解码乱码。</summary>
public static class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        // 使用源生成器上下文，裁剪/AOT/反射禁用环境下不依赖运行时反射元数据
        TypeInfoResolver = AppSettingsJsonContext.Default,
        // 不转义非 ASCII 字符，中文/路径原样写入 UTF-8，避免文件里出现 \uXXXX 转义
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string SettingsPath =>
        Path.Combine(CleanupService.ResolveOutputRoot(), "settings.json");

    /// <summary>持久化配置；写前建目录，异常落 settings-error.log 便于排查，不再静默吞掉。</summary>
    public static void Save(AppSettingsDto dto)
    {
        string root;
        try { root = CleanupService.ResolveOutputRoot(); }
        catch { root = AppContext.BaseDirectory; }

        try
        {
            Directory.CreateDirectory(root);
            string json = JsonSerializer.Serialize(dto, JsonOpts);
            File.WriteAllText(Path.Combine(root, "settings.json"), json, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            try
            {
                Directory.CreateDirectory(root);
                File.AppendAllText(
                    Path.Combine(root, "settings-error.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex.GetType().FullName}: {ex.Message}\r\n",
                    new UTF8Encoding(false));
            }
            catch { /* 错误日志也写失败则放弃，不影响主流程 */ }
        }
    }

    public static AppSettingsDto? Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return null;
            // 显式 UTF-8 读取，规避 PS/系统默认 GBK 解码
            string json = File.ReadAllText(SettingsPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<AppSettingsDto>(json, JsonOpts);
        }
        catch { return null; }
    }
}
