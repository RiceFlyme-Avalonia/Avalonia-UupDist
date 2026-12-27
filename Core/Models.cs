namespace UupDist.Core;

/// <summary>Windows 版本枚举（下拉顺序与主窗 ComboBoxItem 一致）。</summary>
public enum WinVersion
{
    Win11_26H2Experimental,
    Win11_26H2,
    Win11_26H1,
    Win11_25H2Beta,
    Win11_25H2,
    Win11_24H2Beta,
    Win11_24H2,
    Win11_23H2,
    Win11_22H2,
    Server24H2,
    Server23H2,
    Server22H2,
    Server21H2,
    Win10_22H2,
    Win10_21H2,
    Win10_1809,
}

/// <summary>版本枚举 → uupdump known.php 分类标签与基线构建前缀。</summary>
public static class VersionCatalog
{
    public static readonly IReadOnlyList<(WinVersion Version, string Label, string Category, string MajorBuild)> Items =
        new List<(WinVersion, string, string, string)>
        {
            (WinVersion.Win11_26H2Experimental, "Win11 26H2-Experimental", "w11-26h2-experimental", "26300"),
            (WinVersion.Win11_26H2,              "Win11 26H2",              "w11-26h2",              "26300"),
            (WinVersion.Win11_26H1,              "Win11 26H1",              "w11-26h1",              "26400"),
            (WinVersion.Win11_25H2Beta,          "Win11 25H2-Beta",         "w11-25h2-beta",         "26200"),
            (WinVersion.Win11_25H2,               "Win11 25H2",              "w11-25h2",              "26200"),
            (WinVersion.Win11_24H2Beta,           "Win11 24H2-Beta",         "w11-24h2-beta",         "26100"),
            (WinVersion.Win11_24H2,               "Win11 24H2",              "w11-24h2",              "26100"),
            (WinVersion.Win11_23H2,               "Win11 23H2",              "w11-23h2",              "22631"),
            (WinVersion.Win11_22H2,               "Win11 22H2",              "w11-22h2",              "22621"),
            (WinVersion.Server24H2,              "Server 24H2",             "server-24h2",           "26100"),
            (WinVersion.Server23H2,              "Server 23H2",             "server-23h2",           "22631"),
            (WinVersion.Server22H2,              "Server 22H2",             "server-22h2",           "22621"),
            (WinVersion.Server21H2,              "Server 21H2",             "server-21h2",           "19044"),
            (WinVersion.Win10_22H2,               "Win10 22H2",              "w10-22h2",              "19045"),
            (WinVersion.Win10_21H2,               "Win10 21H2",              "w10-21h2",              "19044"),
            (WinVersion.Win10_1809,               "Win10 1809",              "w10-1809",              "17763"),
        };

    public static string Category(WinVersion version) =>
        Items.FirstOrDefault(i => i.Version == version).Category;

    public static string MajorBuild(WinVersion version) =>
        Items.FirstOrDefault(i => i.Version == version).MajorBuild;
}

/// <summary>版本枚举（SKU）</summary>
public enum WinEdition
{
    HomeChinese,   // 家庭中文版
    Professional,  // 专业版
    Enterprise,    // 企业版
    LTSC,          // LTSC
    Workstation,   // 专业工作站版
}

/// <summary>构建来源：在线 API 查询 / 本地已下载的 uup_download_windows.cmd / 已生成的成品 ISO</summary>
public enum BuildSource
{
    Online,
    LocalScript,
    LocalIso,
}

/// <summary>构建查询在 30 秒上限内未返回任何构建（网络/源站不可达）。</summary>
public class QueryTimeoutException : Exception
{
    public QueryTimeoutException() : base("查询超时（30 秒内未返回构建）") { }
    public QueryTimeoutException(string message) : base(message) { }
}

/// <summary>单个 UUP 构建版本信息（从 API 或本地脚本解析）</summary>
public class UupBuildInfo
{
    public string BuildId { get; set; } = "";
    public string Version { get; set; } = "";
    public string Arch { get; set; } = "amd64";
    public string DateAdded { get; set; } = "";
    public string Title { get; set; } = "";
    public string Uuid { get; set; } = "";  // API 后续调用用的真实 ID
}

/// <summary>本地 uup_download_windows.cmd 解析结果</summary>
public class LocalScriptInfo
{
    /// <summary>脚本文件完整路径</summary>
    public string ScriptPath { get; set; } = "";

    /// <summary>UUP 集合 UUID（脚本 get.php id= 参数）</summary>
    public string Uuid { get; set; } = "";

    /// <summary>构建号（如 26220.7070）</summary>
    public string BuildId { get; set; } = "";

    /// <summary>架构（amd64）</summary>
    public string Arch { get; set; } = "amd64";

    /// <summary>语言包代码（zh-cn）</summary>
    public string Lang { get; set; } = "zh-cn";

    /// <summary>脚本内请求的版本清单（分号分隔，如 professional;corecountryspecific）</summary>
    public List<string> Editions { get; set; } = new();

    /// <summary>解析是否成功、字段是否齐全</summary>
    public bool IsValid => !string.IsNullOrWhiteSpace(Uuid) && !string.IsNullOrWhiteSpace(BuildId);
}

/// <summary>下载任务项</summary>
public class DownloadItem
{
    public string FileName { get; set; } = "";
    public string Url { get; set; } = "";
    public long Size { get; set; }
    public string OutputPath { get; set; } = "";
    public bool IsCompleted { get; set; }
}

/// <summary>商店 APP 集成开关</summary>
public class StoreAppOption
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool IsCritical { get; set; }  // 系统必需，不可关闭
}

/// <summary>本机第三方驱动包（pnputil 枚举），供单个/按类别选择导出。</summary>
public class DriverPackage
{
    public string PublishedName { get; set; } = "";   // oem*.inf
    public string OriginalName { get; set; } = "";    // 原始 INF 名
    public string Provider { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string Version { get; set; } = "";
    public bool Selected { get; set; } = true;
}

/// <summary>后期任务执行时机：Offline=部署后离线挂载镜像内执行；FirstLogon=进桌面首次登录时执行。</summary>
public enum PostSetupTiming
{
    Offline,
    FirstLogon,
}

/// <summary>后期任务类型：复制文件 / 执行命令 / 导入注册表 / 静默安装程序。</summary>
public enum PostSetupKind
{
    CopyFile,
    Command,
    RegImport,
    Installer,
}

/// <summary>
/// 后期任务：在镜像内复制文件、执行命令/脚本、导入注册表或静默安装程序，
/// 时机可选离线挂载阶段或进桌面首登。文件先复制进镜像暂存目录，首登命令由无人值守应答文件生成。
/// </summary>
public class PostSetupTask
{
    /// <summary>是否启用该任务。</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>任务名称（同时作为镜像内暂存子目录名，自动清洗非法字符）。</summary>
    public string Name { get; set; } = "";
    /// <summary>执行时机：离线镜像内 / 进桌面首登。</summary>
    public PostSetupTiming Timing { get; set; } = PostSetupTiming.FirstLogon;
    /// <summary>任务类型。</summary>
    public PostSetupKind Kind { get; set; } = PostSetupKind.Command;
    /// <summary>本地源文件路径（CopyFile/RegImport/Installer 的安装包）。</summary>
    public string SourcePath { get; set; } = "";
    /// <summary>镜像内目标路径（CopyFile）；或命令行/脚本路径（Command/Installer 备用）。</summary>
    public string TargetPath { get; set; } = "";
    /// <summary>静默安装参数（Installer）或命令附加参数。</summary>
    public string Arguments { get; set; } = "";
}

/// <summary>
/// 构建配置：覆盖 ConvertConfig.ini 三小节全部字段。
/// 默认值对齐基线 ConvertConfig.ini 与注释口径；UI 未暴露的高级项保留基线默认。
/// </summary>
public class BuildConfig
{
    // ===== 来源与基础选择 =====
    public BuildSource Source { get; set; } = BuildSource.Online;
    public WinVersion WinVersion { get; set; }
    public WinEdition Edition { get; set; } = WinEdition.Professional;
    public string Language { get; set; } = "zh-cn";
    public string Arch { get; set; } = "amd64";
    public string BuildId { get; set; } = "";
    public string Uuid { get; set; } = "";  // API 调用用的真实 ID
    public string BaseEdition { get; set; } = "PROFESSIONAL";  // 基础版本（用于下载文件集）
    public List<StoreAppOption> StoreApps { get; set; } = new();
    public bool SkipEditionUpgrade { get; set; } = true;
    public bool DoNotVerify64 { get; set; } = false;
    public string OutputDir { get; set; } = "";

    /// <summary>本地成品 ISO 路径；非空时跳过在线下载/转换器，直接解包精简后重封。</summary>
    public string? LocalIsoPath { get; set; }

    // ===== [convert-UUP] 转换与清理 =====
    public bool AutoStart { get; set; } = true;        // 自动开始
    public bool AddUpdates { get; set; } = true;      // 添加更新补丁
    public bool Cleanup { get; set; } = true;          // 清理垃圾，减少体积
    public bool ResetBase { get; set; } = true;       // 清理 winsxs（配合 Cleanup=1）
    public bool NetFx3 { get; set; } = false;          // 不集成 .NET 3.5（否则 winsxs 清理失败）
    public bool StartVirtual { get; set; } = true;     // 启用虚拟版本
    public bool wim2esd { get; set; } = false;        // 不转 ESD 高压缩
    public bool wim2swm { get; set; } = false;         // 不转 SWM 分卷
    public bool SkipISO { get; set; } = false;        // 不跳过 ISO（做成 ISO 方便搬运）
    public bool SkipWinRE { get; set; } = false;      // 保留系统恢复环境
    public bool LCUwinre { get; set; } = true;        // 恢复环境补丁
    public int LCUmsuExpand { get; set; } = 0;        // 0=启用扩展累积更新（22621+），2=禁用
    public bool UpdtBootFiles { get; set; } = true;    // 更新引导文件
    public bool ForceDism { get; set; } = false;       // 使用 dism 创建 boot.wim
    public bool RefESD { get; set; } = false;         // 基线 RefESD
    public bool SkipLCUmsu { get; set; } = false;     // 添加 LCU 方式
    public bool SkipEdge { get; set; } = true;        // 不集成 Edge
    public bool AutoExit { get; set; } = true;        // 转换器结束后自动退出，不再停留“Press 0 or q”提示
    public int DisableUpdatingUpgrade { get; set; } = 0; // 0=多版本共用更新，2=独立版本更新
    public bool Compact { get; set; } = false;        // Compact OS 压缩（旧 UI 保留位）

    // ===== 驱动注入 =====
    public bool AddDrivers { get; set; } = false;      // 0=禁用，1=启用
    public string DrvSource { get; set; } = @"\Drivers";  // 脚本所在位置相对路径
    public string? DriverSourceDir { get; set; }      // 用户选择的驱动目录（拷贝到 Drivers）

    // ===== [Store_Apps] 应用商店 =====
    public bool SkipApps { get; set; } = true;        // 不添加应用商店应用
    public int AppsLevel { get; set; } = 1;           // 0=全部；1=商店+Defender+WinGet；2=1+图片+相机+记事本+绘画；3=2+终端+小部件+邮件+Clipchamp；4=3+媒体应用
    public bool StubAppsFull { get; set; } = false;   // 0=仅开始菜单快捷方式，1=完整安装
    public bool CustomList { get; set; } = false;     // 0=不用 CustomAppsList.txt，1=安装清单内非 # 开头应用

    // ===== [create_virtual_editions] 虚拟版本 =====
    public bool vUseDism { get; set; } = true;
    public bool vAutoStart { get; set; } = true;
    public bool vDeleteSource { get; set; } = false;  // 0=不删除专业版，1=删除
    public bool vPreserve { get; set; } = false;
    public bool vwim2esd { get; set; } = false;
    public bool vwim2swm { get; set; } = false;
    public bool vSkipISO { get; set; } = false;
    public string vAutoEditions { get; set; } = "";    // 专业工作站,企业,IoT 企业
    public string vSortEditions { get; set; } = "";    // install 内版本排序

    // ===== 虚拟版本勾选（供 UI 与清单生成） =====
    public bool IncludeProfessional { get; set; } = true;
    public bool IncludeEnterprise { get; set; } = false;
    public bool IncludeWorkstation { get; set; } = false;
    public bool IncludeIoTEnterprise { get; set; } = false;
    public bool VirtualEditionsEnabled => IncludeEnterprise || IncludeWorkstation || IncludeIoTEnterprise;

    // ===== 自定义封装（无人值守/预置文件目录，可选） =====
    public string? CustomizeDir { get; set; }

    // ===== 组件精简（对标 tiny11builder / MSMG ToolKit） =====
    public bool RemoveOneDrive { get; set; }
    public bool RemoveCortana { get; set; }
    public bool RemoveXbox { get; set; }
    public bool RemoveWidgets { get; set; }
    public bool RemoveTeams { get; set; }
    public bool RemoveFeedbackHub { get; set; }
    public bool DisableTelemetry { get; set; }
    public bool DisableBackgroundApps { get; set; }   // 禁止后台应用运行
    public bool DisableNonEssentialServices { get; set; } // 禁用零售演示/地图/同步等非必要后台服务
    public bool RemoveOptionalFoD { get; set; }       // 移除非必要按需功能（步骤记录器/无线显示/旧播放器等）
    public bool RemoveOptionalPackages { get; set; }  // 高级：移除可选系统组件包（保守清单，默认关闭）

    // ---- 细化单个组件（在组合开关基础上独立勾选；未勾选时回退到对应组合项） ----
    // Xbox 拆分：应用/Game Bar、身份提供、网络组件
    public bool RemoveXboxApp { get; set; }
    public bool RemoveXboxIdentity { get; set; }
    public bool RemoveXboxNetwork { get; set; }
    // 服务/策略拆分：错误报告、零售演示、地图、邮件日历同步、广告建议、云搜索
    public bool DisableErrorReporting { get; set; }
    public bool DisableRetailDemo { get; set; }
    public bool DisableMapsService { get; set; }
    public bool DisableMailSync { get; set; }
    public bool DisableAdvertising { get; set; }
    public bool DisableCloudSearch { get; set; }
    // 高级：SmartScreen 关闭、Defender 组件移除（默认关闭，高风险）
    public bool RemoveSmartScreen { get; set; }
    public bool RemoveDefender { get; set; }

    // ===== 系统优化（对标 Dism++ 优化项；策略/体验类，不删组件包） =====
    public bool DisableReservedStorage { get; set; }   // 关闭系统保留存储
    public bool DisableDeviceEncryption { get; set; }  // 禁止设备自动加密（BitLocker）
    public bool DisableFastStartup { get; set; }       // 关闭快速启动（HiberbootEnabled=0）
    public bool DisableNotifications { get; set; }      // 禁用通知中心 / 推送通知
    public bool DisableGameBar { get; set; }           // 禁用 Game Bar 与游戏录制（GameDVR）
    public bool DisableDeliveryOptimization { get; set; } // 关闭传送优化（DODownloadMode=0）
    public bool DisableSystemRestore { get; set; }     // 禁用系统还原（默认关，谨慎）
    public bool DisableTextSuggestions { get; set; }   // 关闭文字输入/墨迹建议

    // ===== 更新 / 安全 / 服务 / 网络（机器侧；写离线 SOFTWARE/SYSTEM hive） =====
    public bool DisableUpdateDrivers { get; set; }        // 驱动更新不随质量更新下发
    public bool DisableMrtThroughWua { get; set; }        // 恶意软件删除工具不通过 WU 提供
    public bool DisableUpdateRebootNotifications { get; set; } // 禁用更新重启通知
    public bool UacInstallerDetectionOff { get; set; }    // UAC 关闭安装程序检测
    public bool UacPromptUserSecureDesktop { get; set; }  // UAC 普通用户在安全桌面提示凭据
    public bool UacPromptAdminElevate { get; set; }       // UAC 管理员不提示直接提升
    public bool DisableRemoteRegistry { get; set; }       // 禁用远程注册表服务
    public bool DisableDiagnosticPolicy { get; set; }     // 禁用诊断策略服务（DPS）
    public bool DisableHomeGroup { get; set; }            // 禁用家庭组服务
    public bool DisableDefaultShares { get; set; }        // 关闭工作站/服务器默认隐藏共享
    public bool DisableSmb1 { get; set; }                 // 禁用 SMB1 协议
    public bool EnableGpuScheduling { get; set; }         // 启用 GPU 硬件加速计划
    public bool EnableBypassNro { get; set; }            // 绕过联网 OOBE（BypassNRO）
    public bool EnableStorageSense { get; set; }           // 启用存储感知并自动清理临时文件
    public bool RestartAppsOff { get; set; }              // 注销/重启后不重新打开已应用
    public bool DisableRemoteAssistance { get; set; }     // 关闭远程协助（fAllowToGetHelp=0）
    public bool DisableCompatAssistant { get; set; }      // 禁用程序兼容性助手服务（PcaSvc）
    public bool TaskbarSearchIcon { get; set; }           // 任务栏搜索显示图标（SearchboxTaskbarMode=1）
    public bool SearchEnhanced { get; set; }              // 搜索查找改为增强模式（Start_SearchFiles=2）

    // ===== 外观 / 资源管理器 / 开始菜单优化（对标 Dism++；写离线 Default 用户 hive） =====
    // 开始菜单与体验
    public bool StartMenuSuggestionsOff { get; set; }   // 开始菜单不显示建议
    public bool LockScreenSpotlightOff { get; set; }   // 关闭锁屏聚焦推广
    public bool TipsSuggestionsOff { get; set; }       // 关闭“获取技巧和建议”
    public bool HighlightNewAppsOff { get; set; }       // 不突出显示新安装程序
    public bool AutoInstallRecommendedOff { get; set; }  // 禁止自动安装推荐应用
    public bool StorePromotionOff { get; set; }         // 关闭商店应用推广
    // 资源管理器
    public bool ExplorerOpenToPc { get; set; }        // 打开资源管理器时显示此电脑
    public bool ShowFileExtensions { get; set; }         // 显示文件扩展名
    public bool ShowHiddenFiles { get; set; }          // 显示隐藏文件
    public bool AutoPlayOff { get; set; }             // 禁止自动播放
    public bool QuickAccessFrequentOff { get; set; }    // 快速访问不显示常用文件夹
    public bool QuickAccessRecentOff { get; set; }     // 快速访问不显示最近使用文件
    public bool ClassicContextMenu { get; set; }      // 启用经典右键菜单（更多选项）
    public bool ExplorerSeparateProcess { get; set; }   // 在单独进程中打开文件夹窗口
    public bool ExplorerFullPath { get; set; }        // 标题栏显示完整路径
    // 任务栏
    public bool HideTaskViewButton { get; set; }      // 隐藏任务视图按钮
    public bool NotificationCenterOff { get; set; }    // 隐藏操作中心/通知中心
    public bool TaskbarCombineFull { get; set; }        // 任务栏占满时合并
    public bool HidePeopleBand { get; set; }            // 隐藏任务栏人脉
    public bool TaskbarClockSeconds { get; set; }      // 时钟显示秒
    // 桌面图标（NewStartPanel GUID，0=显示，1=隐藏）
    public bool ShowThisPcIcon { get; set; } = true;
    public bool ShowRecycleBinIcon { get; set; } = true;
    public bool ShowUserFolderIcon { get; set; }
    public bool ShowNetworkIcon { get; set; }
    public bool ShowControlPanelIcon { get; set; }
    public bool ShowLibraryIcon { get; set; }

    // ---- 外观补充（用户侧 Default hive；并入开始菜单/资源管理器/任务栏组） ----
    public bool StartMenuMorePinned { get; set; }         // 开始菜单显示更多固定项
    public bool StartMenuFrequentAppsOff { get; set; }     // 开始菜单不显示常用应用
    public bool ExplorerCompactView { get; set; }         // 资源管理器紧凑视图
    public bool ExplorerCheckboxesOff { get; set; }         // 资源管理器关闭复选框
    public bool ExplorerFileSizeInfoTip { get; set; }     // 资源管理器显示文件大小信息提示
    public bool ExplorerStatusBar { get; set; }            // 资源管理器显示状态栏
    public bool TaskbarAlignLeft { get; set; }             // 任务栏按钮居左
    public bool ShowTaskbarDesktopButton { get; set; }     // 任务栏末端显示“显示桌面”按钮
    public bool ShowAccentTitleBars { get; set; }           // 标题栏/任务栏显示主题色

    // ===== 镜像内垃圾清理细类（挂载后、提交前删除缓存/日志残留） =====
    public bool CleanEventLogs { get; set; }          // 事件日志残留
    public bool CleanShaderCache { get; set; }       // 着色器 / DX 缓存
    public bool CleanDefenderTemp { get; set; }       // Defender 扫描历史临时
    public bool CleanUpdateCache { get; set; }        // 更新下载缓存（SoftwareDistribution\Download）
    /// <summary>删除 ISO 暂存根冗余目录：support 安装支持目录、sources\sxs 按需功能库；_wim_tag 临时目录始终清理。</summary>
    public bool CleanIsoRedundantDirs { get; set; } = true;

    // ===== 无人值守应答文件（autounattend.xml） =====
    public string UnattendAccount { get; set; } = "User";
    public bool SkipOobe { get; set; } = true;
    public bool BypassHwChecks { get; set; } = true;
    public bool EnableRdp { get; set; }
    public bool HidePrivacy { get; set; } = true;
    public string TimeZone { get; set; } = "China Standard Time";
    /// <summary>启用内置 Administrator 账户；新建账户与 Administrator 均设密码永不过期。</summary>
    public bool EnableAdminAccount { get; set; }
    /// <summary>是否创建普通管理员账户（账户名 UnattendAccount）。与 EnableAdminAccount 至少一项为真。</summary>
    public bool CreateStandardAdminAccount { get; set; } = true;

    // ===== 多索引 install.wim 处理：拆分单索引 → 写版本名/版本号 → 合并重封 =====
    public bool RepackTaggedIndexes { get; set; } = true;

    // ===== 后期任务：镜像内复制文件 / 命令脚本 / 注册表导入 / 静默安装 =====
    public List<PostSetupTask> PostSetupTasks { get; set; } = new();
}
