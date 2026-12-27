using System.Diagnostics;
using System.Text;

namespace UupDist.Core;

/// <summary>
/// 镜像离线注册表策略注入：挂载 install.wim 后，加载其 SOFTWARE / SYSTEM hive，
/// 写入遥测、广告建议、后台应用、隐私/广告 ID 策略，并禁用非必要服务，完成后卸载 hive 回写。
/// 对标 tiny11builder / MSMG ToolKit / Dism++ 的系统优化注册表项。
/// 任一命令失败只记日志，不破坏镜像；hive 必须在 finally 中卸载，避免残留挂载。
/// </summary>
public static class RegistryPolicyService
{
    private const string SoftwareHive = "HKLM\\OfflineSoftware";
    private const string SystemHive = "HKLM\\OfflineSystem";
    private const string UserHive = "HKLM\\OfflineUser";

    static RegistryPolicyService() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>
    /// 在已挂载的镜像目录内写入策略并禁用服务。
    /// </summary>
    /// <param name="mountDir">install.wim 挂载目录</param>
    /// <param name="config">精简/无人值守配置</param>
    /// <param name="log">日志回调</param>
    public static async Task ApplyAsync(string mountDir, BuildConfig config, Action<string>? log)
    {
        await ApplySoftwarePolicyAsync(mountDir, config, log);
        await ApplyUserPolicyAsync(mountDir, config, log);
        await ApplyServicePolicyAsync(mountDir, config, log);
    }

    // ======================== SOFTWARE hive：策略项 ========================

    private static async Task ApplySoftwarePolicyAsync(string mountDir, BuildConfig config, Action<string>? log)
    {
        string hivePath = Path.Combine(mountDir, "Windows", "System32", "config", "SOFTWARE");
        if (!File.Exists(hivePath))
        {
            log?.Invoke("  [提示] 未找到镜像 SOFTWARE hive，跳过注册表策略");
            return;
        }

        bool loaded = false;
        try
        {
            await EnsureHiveFreeAsync(SoftwareHive, log);
            int loadRc = await RunRegAsync($"load \"{SoftwareHive}\" \"{hivePath}\"", log);
            if (loadRc != 0)
            {
                log?.Invoke("  [警告] SOFTWARE hive 加载失败（需管理员权限，或该 hive 仍被其它进程占用），跳过注册表策略");
                return;
            }
            loaded = true;

            // ---- 遥测等级：0=禁用（Disabled）；组策略识别路径 Policies\Microsoft\Windows\DataCollection ----
            if (config.DisableTelemetry)
            {
                await RegAddDwordAsync(
                    $@"Policies\Microsoft\Windows\DataCollection",
                    "AllowTelemetry", 0, log);
                await RegAddDwordAsync(
                    $@"Policies\Microsoft\Windows\DataCollection",
                    "MaxTelemetryAllowed", 0, log);
                log?.Invoke("  ✓ 已写入遥测禁用策略");
            }

            // ---- 广告 / 建议内容推送（独立子项；组合遥测回退） ----
            if (config.DisableAdvertising || config.DisableTelemetry)
            {
                // 机器级消费者功能 / 云优化内容策略（组策略识别路径）
                string cloud = @"Policies\Microsoft\Windows\CloudContent";
                foreach (var value in new[]
                {
                    "DisableWindowsConsumerFeatures",
                    "DisableConsumerAccountStateContent",
                    "DisableCloudOptimizedContent",
                })
                {
                    await RegAddDwordAsync(cloud, value, 1, log);
                }

                string cdm = @"Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
                foreach (var value in new[]
                {
                    "SubscribedContent-338389Enabled",
                    "SubscribedContent-310093Enabled",
                    "SubscribedContent-353698Enabled",
                    "SubscribedContent-353694Enabled",
                    "SubscribedContent-338388Enabled",
                    "SubscribedContent-338393Enabled",
                    "SubscribedContent-353696Enabled",
                    "SystemPaneSuggestionsEnabled",
                    "SilentInstalledAppsEnabled",
                    "OemPreInstalledAppsEnabled",
                    "PreInstalledAppsEnabled",
                    "RotatingLockScreenEnabled",
                    "RotatingLockScreenOverlayEnabled",
                })
                {
                    await RegAddDwordAsync(cdm, value, 0, log);
                }

                // 关闭按需推送安装（Push to Install）
                await RegAddDwordAsync(@"Policies\Microsoft\PushToInstall", "DisablePushToInstall", 1, log);
                log?.Invoke("  ✓ 已关闭广告、消费者功能与推送建议");
            }

            // ---- 云搜索建议（独立子项；组合遥测回退） ----
            if (config.DisableCloudSearch || config.DisableTelemetry)
            {
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\Windows Search", "AllowCloudSearch", 0, log);
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\Windows Search", "EnableDynamicContentInWSB", 0, log);
            }

            // ---- 小组件 / 资讯与兴趣（机器策略） ----
            if (config.RemoveWidgets)
                await RegAddDwordAsync(@"Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0, log);

            // ---- OneDrive 同步禁用（机器策略） ----
            if (config.RemoveOneDrive)
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC", 1, log);

            // ---- Teams 预安装与安装抑制（机器策略） ----
            if (config.RemoveTeams)
                await RegAddDwordAsync(@"Policies\Microsoft\Teams", "DisableInstallation", 1, log);

            // ---- OOBE 隐私体验关闭（机器策略） ----
            if (config.HidePrivacy)
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\OOBE", "DisablePrivacyExperience", 1, log);

            // ---- Copilot / AI 助手关闭（机器策略，挂 Cortana 移除） ----
            if (config.RemoveCortana)
            {
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1, log);
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1, log);
            }

            // ---- Edge 首运行与推广 UI 抑制（机器策略，挂不集成 Edge） ----
            if (config.SkipEdge)
            {
                await RegAddDwordAsync(@"Policies\Microsoft\Edge", "HideFirstRunExperience", 1, log);
                foreach (var value in new[]
                {
                    "HubsSidebarEnabled", "ShowRecommendationsEnabled",
                    "UserFeedbackAllowed", "SpotlightExperiencesAndRecommendationsEnabled",
                })
                {
                    await RegAddDwordAsync(@"Policies\Microsoft\Edge", value, 0, log);
                }
            }

            // ---- 后台应用 ----
            if (config.DisableBackgroundApps)
            {
                await RegAddDwordAsync(
                    @"Microsoft\Windows\CurrentVersion\Privacy",
                    "LetAppsRunInBackground", 2, log);   // 2=手动（不自动后台运行）
                await RegAddDwordAsync(
                    @"Policies\Microsoft\Windows\AppPrivacy",
                    "LetAppsRunInBackground", 2, log);
                log?.Invoke("  ✓ 已禁止应用在后台自动运行");
            }

            // ---- 隐私：广告 ID、定位 ----
            if (config.HidePrivacy || config.DisableTelemetry)
            {
                // 机器级广告 ID 组策略禁用
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\AdvertisingInfo", "DisabledByGroupPolicy", 1, log);
                string privacy = @"Microsoft\Windows\CurrentVersion\Privacy";
                await RegAddDwordAsync(privacy, "AdvertisingInfo", 0, log);
                await RegAddDwordAsync(privacy, "LetAppsAccessLocation", 2, log);
                await RegAddDwordAsync(privacy, "LetAppsAccessAccountInfo", 2, log);
                await RegAddDwordAsync(privacy, "LetAppsAccessContacts", 2, log);
                // 组策略识别路径 AppPrivacy（2=拒绝），与上一处用户隐私设置互补
                string appPrivacy = @"Policies\Microsoft\Windows\AppPrivacy";
                await RegAddDwordAsync(appPrivacy, "LetAppsAccessLocation", 2, log);
                await RegAddDwordAsync(appPrivacy, "LetAppsAccessAccountInfo", 2, log);
                await RegAddDwordAsync(appPrivacy, "LetAppsAccessContacts", 2, log);
                log?.Invoke("  ✓ 已写入隐私与广告 ID 策略");
            }

            // ---- SmartScreen 关闭（独立子项；策略关闭，不删组件） ----
            if (config.RemoveSmartScreen)
                await ApplySmartScreenPolicyBlockAsync(log);

            // ---- Defender 组件移除（高级、默认关；高风险，可能致防护失效） ----
            if (config.RemoveDefender)
                await ApplyDefenderPolicyBlockAsync(log);

            // ---- Defender 任务计划 / CLSID / Shell 关联清理（离线 SOFTWARE hive） ----
            if (config.RemoveDefender)
                await ApplyDefenderCleanupAsync(log);

            // ---- 关闭保留存储（ReserveManager 预留分区不复用） ----
            if (config.DisableReservedStorage)
            {
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\ReserveManager", "ShippedWithReserves", 0, log);
                log?.Invoke("  ✓ 已关闭系统保留存储");
            }

            // ---- 禁止设备加密（阻止 BitLocker 自动加密新设备） ----
            if (config.DisableDeviceEncryption)
            {
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\BitLocker", "PreventDeviceEncryption", 1, log);
                log?.Invoke("  ✓ 已禁止设备自动加密");
            }

            // ---- 禁用通知中心 / 推送通知（Dism++ 优化项） ----
            if (config.DisableNotifications)
            {
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\PushNotifications", "DisableNotifications", 1, log);
                log?.Invoke("  ✓ 已禁用通知中心与推送通知");
            }

            // ---- Windows 更新策略（机器侧；公开组策略路径） ----
            var wu = @"Policies\Microsoft\Windows\WindowsUpdate";
            if (config.DisableUpdateDrivers)
                await RegAddDwordAsync(wu, "ExcludeWUDriversInQualityUpdate", 1, log);
            if (config.DisableUpdateRebootNotifications)
                await RegAddDwordAsync(wu, "AutoRestartNotificationDisable", 1, log);
            if (config.DisableMrtThroughWua)
                await RegAddDwordAsync(@"Policies\Microsoft\MRT", "DontOfferThroughWUA", 1, log);

            // ---- UAC 提示级别（机器侧；EnableInstallerDetection 关闭，普通用户安全桌面提示，管理员直接提升） ----
            var uac = @"Policies\Microsoft\Windows\UAC";
            if (config.UacInstallerDetectionOff)
                await RegAddDwordAsync(uac, "EnableInstallerDetection", 0, log);
            if (config.UacPromptUserSecureDesktop)
                await RegAddDwordAsync(uac, "ConsentPromptBehaviorUser", 1, log);
            if (config.UacPromptAdminElevate)
            {
                await RegAddDwordAsync(uac, "ConsentPromptBehaviorAdmin", 0, log);
                await RegAddDwordAsync(uac, "PromptOnSecureDesktop", 1, log);
            }

            // ---- 绕过联网 OOBE（BypassNRO；机器侧） ----
            if (config.EnableBypassNro)
                await RegAddDwordAsync(@"Microsoft\Windows\CurrentVersion\OOBE", "BypassNRO", 1, log);

            // ---- 禁用 Game Bar 与游戏录制（GameDVR；Dism++ 优化项） ----
            if (config.DisableGameBar)
            {
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0, log);
                await RegAddDwordAsync(@"Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, log);
                await RegAddDwordAsync(@"Microsoft\GameBar", "UseNexusForGameBarEnabled", 0, log);
                log?.Invoke("  ✓ 已禁用 Game Bar 与后台游戏录制");
            }

            // ---- 关闭传送优化（DODownloadMode=0；Dism++ 优化项） ----
            if (config.DisableDeliveryOptimization)
            {
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0, log);
                log?.Invoke("  ✓ 已关闭传送优化（禁用 P2P 分发）");
            }

            // ---- 禁用系统还原（默认关，谨慎；Dism++ 优化项） ----
            if (config.DisableSystemRestore)
            {
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\SystemRestore", "DisableSR", 1, log);
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\SystemRestore", "DisableConfig", 1, log);
                log?.Invoke("  ✓ 已禁用系统还原");
            }

            // ---- 关闭文字输入 / 墨迹建议（Dism++ 优化项） ----
            if (config.DisableTextSuggestions)
            {
                await RegAddDwordAsync(@"Policies\Microsoft\Windows\TextInput", "DisableTextSuggestions", 1, log);
                log?.Invoke("  ✓ 已关闭文字输入与墨迹建议");
            }

            // ---- 启动项清理：移除已卸载应用对应的已知自启值；键/值不存在容错跳过 ----
            await RemoveStartupEntriesAsync(config, log);
        }
        catch (Exception ex)
        {
            log?.Invoke($"  [警告] 注册表策略写入异常: {ex.Message}");
        }
        finally
        {
            if (loaded)
            {
                try { await RunRegAsync($"unload \"{SoftwareHive}\"", log); }
                catch { /* 卸载失败不影响镜像主体 */ }
            }
        }
    }

    // ======================== DefaultUser hive：用户级策略 ========================

    /// <summary>
    /// 加载离线镜像的 Default 用户 hive（NTUSER.DAT），写入用户级广告推送、后台应用、隐私收集策略。
    /// 用户级设置需落到 HKCU 兜底，与机器策略互补；hive 必须 finally 卸载。
    /// </summary>
    private static async Task ApplyUserPolicyAsync(string mountDir, BuildConfig config, Action<string>? log)
    {
        string hivePath = Path.Combine(mountDir, "Users", "Default", "NTUSER.DAT");
        if (!File.Exists(hivePath))
        {
            log?.Invoke("  [提示] 未找到 Default 用户 hive，跳过用户策略");
            return;
        }

        bool loaded = false;
        try
        {
            await EnsureHiveFreeAsync(UserHive, log);
            int loadRc = await RunRegAsync($"load \"{UserHive}\" \"{hivePath}\"", log);
            if (loadRc != 0)
            {
                log?.Invoke("  [警告] Default 用户 hive 加载失败（需管理员权限，或该 hive 仍被其它进程占用），跳过用户策略");
                return;
            }
            loaded = true;

            if (config.DisableBackgroundApps)
            {
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\Privacy",
                    "LetAppsRunInBackground", 2, log);
            }

            if (config.HidePrivacy || config.DisableTelemetry)
            {
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo",
                    "Enabled", 0, log);
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\Privacy",
                    "TailoredExperiencesWithDiagnosticDataEnabled", 0, log);
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\InputPersonalization",
                    "RestrictImplicitInkCollection", 1, log);
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\InputPersonalization",
                    "RestrictImplicitTextCollection", 1, log);
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\InputPersonalization\TrainedDataStore",
                    "HarvestContacts", 0, log);
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy",
                    "HasAccepted", 0, log);
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Input\TIPC",
                    "Enabled", 0, log);

                // 用户级消费者功能 / 云建议策略
                string userCloud = @"Software\Policies\Microsoft\Windows\CloudContent";
                foreach (var value in new[]
                {
                    "DisableWindowsSpotlightFeatures",
                    "DisableThirdPartySuggestions",
                    "DisableTailoredExperiencesWithDiagnosticData",
                })
                {
                    await RegAddDwordAsync(UserHive, userCloud, value, 1, log);
                }

                string cdm = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
                foreach (var value in new[]
                {
                    "ContentDeliveryAllowed", "OemPreInstalledAppsEnabled", "PreInstalledAppsEnabled",
                    "SilentInstalledAppsEnabled", "SoftLandingEnabled", "SubscribedContentEnabled",
                    "SystemPaneSuggestionsEnabled", "SubscribedContent-310093Enabled",
                    "SubscribedContent-338389Enabled", "SubscribedContent-338388Enabled",
                    "SubscribedContent-338393Enabled", "SubscribedContent-353694Enabled",
                    "SubscribedContent-353696Enabled"
                })
                {
                    await RegAddDwordAsync(UserHive, cdm, value, 0, log);
                }

                // 关闭同步提供方通知、任务栏 Copilot/资讯、搜索框云建议
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                    "ShowSyncProviderNotifications", 0, log);
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                    "TaskbarMn", 0, log);
                await RegAddDwordAsync(UserHive, @"Software\Policies\Microsoft\Windows\Explorer",
                    "DisableSearchBoxSuggestions", 1, log);

                // OOBE 用户隐私引导关闭
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement",
                    "ScoobeSystemSettingEnabled", 0, log);
                log?.Invoke("  ✓ 已写入用户级隐私与广告推送策略");
            }

            // ---- Copilot / AI 助手关闭（用户策略，挂 Cortana 移除） ----
            if (config.RemoveCortana)
            {
                await RegAddDwordAsync(UserHive, @"Software\Policies\Microsoft\Windows\WindowsCopilot",
                    "TurnOffWindowsCopilot", 1, log);
                await RegAddDwordAsync(UserHive, @"Software\Policies\Microsoft\Windows\WindowsAI",
                    "DisableAIDataAnalysis", 1, log);
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                    "ShowCopilotButton", 0, log);
            }

            // ---- SmartScreen 用户侧（应用宿主 / Edge 侧，配合机器策略） ----
            if (config.RemoveSmartScreen)
            {
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\AppHost",
                    "EnableWebContentEvaluation", 0, log);
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\AppHost",
                    "PreventOverride", 0, log);
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Edge",
                    "SmartScreenEnabled", 0, log);
            }

            // ---- 隐藏不受支持硬件的升级通知提示 ----
            if (config.BypassHwChecks)
            {
                await RegAddDwordAsync(UserHive, @"Control Panel\UnsupportedHardwareNotificationCache", "SV1", 0, log);
                await RegAddDwordAsync(UserHive, @"Control Panel\UnsupportedHardwareNotificationCache", "SV2", 0, log);
            }

            // ---- 存储感知：启用，自动清理临时文件 + 回收站 14 天 + 每周运行 ----
            // 键值含义（实机 StoragePolicy 对照）：01=总开关 04=临时文件 256=回收站保留天数 2048=运行频率(7=每周)
            if (config.EnableStorageSense)
            {
                string sp = @"Software\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy";
                await RegAddDwordAsync(UserHive, sp, "01", 1, log);
                await RegAddDwordAsync(UserHive, sp, "04", 1, log);
                await RegAddDwordAsync(UserHive, sp, "256", 14, log);
                await RegAddDwordAsync(UserHive, sp, "2048", 7, log);
                log?.Invoke("  ✓ 已启用存储感知（临时文件 + 回收站14天 + 每周运行）");
            }

            // ---- 注销/重启后不重新打开已应用（RestartApps=0） ----
            if (config.RestartAppsOff)
                await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "RestartApps", 0, log);

            await ApplyAppearancePolicyAsync(config, log);
        }
        catch (Exception ex)
        {
            log?.Invoke($"  [警告] 用户策略写入异常: {ex.Message}");
        }
        finally
        {
            if (loaded)
            {
                try { await RunRegAsync($"unload \"{UserHive}\"", log); }
                catch { /* 卸载失败不影响镜像主体 */ }
            }
        }
    }

    // ======================== 外观 / 资源管理器 / 任务栏 / 桌面图标（Default 用户 hive） ========================

    /// <summary>
    /// 对标 Dism++ SystemOptimization 中离线可直接落地的 Default 用户 hive 项：开始菜单建议、资源管理器、
    /// 任务栏、桌面图标显隐。规则取自 dism++ Data.xml 的 Default 段；用户外观设置写入离线 NTUSER.DAT。
    /// </summary>
    private static async Task ApplyAppearancePolicyAsync(BuildConfig config, Action<string>? log)
    {
        const string adv = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        const string cdm = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";

        // ---- 开始菜单与体验 ----
        if (config.StartMenuSuggestionsOff)
        {
            await RegAddDwordAsync(UserHive, cdm, "SystemPaneSuggestionsEnabled", 0, log);
            await RegAddDwordAsync(UserHive, cdm, "SubscribedContent-338388Enabled", 0, log);
        }
        if (config.LockScreenSpotlightOff)
            await RegAddDwordAsync(UserHive, cdm, "RotatingLockScreenEnable", 0, log);
        if (config.TipsSuggestionsOff)
            await RegAddDwordAsync(UserHive, cdm, "SoftLandingEnabled", 0, log);
        if (config.HighlightNewAppsOff)
            await RegAddDwordAsync(UserHive, adv, "Start_NotifyNewApps", 0, log);
        if (config.AutoInstallRecommendedOff)
            await RegAddDwordAsync(UserHive, cdm, "SilentInstalledAppsEnabled", 0, log);
        if (config.StorePromotionOff)
            await RegAddDwordAsync(UserHive, cdm, "PreInstalledAppsEnabled", 0, log);

        // ---- 资源管理器 ----
        if (config.ExplorerOpenToPc)
            await RegAddDwordAsync(UserHive, adv, "LaunchTo", 1, log);
        if (config.ShowFileExtensions)
            await RegAddDwordAsync(UserHive, adv, "HideFileExt", 0, log);
        if (config.ShowHiddenFiles)
        {
            await RegAddDwordAsync(UserHive, adv, "Hidden", 1, log);
            await RegAddDwordAsync(UserHive, adv, "ShowSuperHidden", 1, log);
        }
        if (config.AutoPlayOff)
            await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers",
                "DisableAutoplay", 1, log);
        if (config.QuickAccessFrequentOff)
            await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\Explorer", "ShowFrequent", 0, log);
        if (config.QuickAccessRecentOff)
            await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\Explorer", "ShowRecent", 0, log);
        if (config.ExplorerSeparateProcess)
            await RegAddDwordAsync(UserHive, adv, "SeparateProcess", 1, log);
        if (config.ExplorerFullPath)
            await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\Explorer\CabinetState",
                "FullPath", 1, log);
        if (config.ClassicContextMenu)
        {
            // 经典右键菜单：清空 CLSID 内 InprocServer32 的默认值（空 REG_SZ）
            string clsid = $@"{UserHive}\Software\Classes\CLSID\{{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}}\InprocServer32";
            await RunRegAsync($"add \"{clsid}\" /ve /t REG_SZ /d \"\" /f", log);
        }

        // ---- 任务栏 ----
        if (config.HideTaskViewButton)
            await RegAddDwordAsync(UserHive, adv, "ShowTaskViewButton", 0, log);
        if (config.NotificationCenterOff)
            await RegAddDwordAsync(UserHive, @"Software\Policies\Microsoft\Windows\Explorer",
                "DisableNotificationCenter", 1, log);
        if (config.TaskbarCombineFull)
            await RegAddDwordAsync(UserHive, adv, "TaskbarGlomLevel", 1, log);
        if (config.HidePeopleBand)
            await RegAddDwordAsync(UserHive, adv + @"\People", "PeopleBand", 0, log);
        if (config.TaskbarClockSeconds)
            await RegAddDwordAsync(UserHive, adv, "ShowSecondsInSystemClock", 1, log);

        // ---- 桌面图标（NewStartPanel GUID；0=显示，1=隐藏） ----
        var desktopIcons = new (string Guid, bool Visible)[]
        {
            ("20D04FE0-3AEA-1069-A2D8-08002B30309D", config.ShowThisPcIcon),
            ("645FF040-5081-101B-9F08-00AA002F954E", config.ShowRecycleBinIcon),
            ("59031a47-3f72-44a7-89c5-5595fe6b30ee", config.ShowUserFolderIcon),
            ("F02C1A0D-BE21-4350-88B0-7367FC96EF3C", config.ShowNetworkIcon),
            ("5399E694-6CE5-4D6C-8FCE-1D8870FDCBA0", config.ShowControlPanelIcon),
            ("031E4825-7B94-4dc3-B131-E946B44C8DD5", config.ShowLibraryIcon),
        };
        foreach (var (guid, visible) in desktopIcons)
        {
            string iconKey = $@"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";
            await RegAddDwordAsync(UserHive, iconKey, $"{{{guid}}}", visible ? 0 : 1, log);
        }

        // ---- 开始菜单：更多固定项 / 不显示常用应用 ----
        if (config.StartMenuMorePinned)
            await RegAddDwordAsync(UserHive, adv, "Start_Layout", 1, log);
        if (config.StartMenuFrequentAppsOff)
            await RegAddDwordAsync(UserHive, adv, "Start_TrackProgs", 0, log);

        // ---- 资源管理器：紧凑视图 / 关闭复选框 / 文件大小提示 / 状态栏 ----
        if (config.ExplorerCompactView)
            await RegAddDwordAsync(UserHive, adv, "UseCompactMode", 1, log);
        if (config.ExplorerCheckboxesOff)
            await RegAddDwordAsync(UserHive, adv, "AutoCheckSelect", 0, log);
        if (config.ExplorerFileSizeInfoTip)
            await RegAddDwordAsync(UserHive, adv, "FolderContentsInfoTip", 1, log);
        if (config.ExplorerStatusBar)
            await RegAddDwordAsync(UserHive, adv, "ShowStatusBar", 1, log);

        // ---- 任务栏：居左 / 显示桌面按钮 / 主题色标题栏 / 搜索框形态 ----
        if (config.TaskbarAlignLeft)
            await RegAddDwordAsync(UserHive, adv, "TaskbarAl", 0, log);
        if (config.TaskbarSearchIcon)
        {
            // 0=隐藏 1=仅图标 2=搜索框。
            // 实测 Win11 25H2/26300 的 Default 用户 hive 里 CurrentVersion\Search 是被限定访问的键
            // （列不出、打不开、同名也建不了，reg add 返回拒绝访问），此处失败属镜像侧限制，
            // 由无人值守 oobeSystem 的首次登录命令兜底写入 HKCU。
            bool ok = await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\Search",
                "SearchboxTaskbarMode", 1, log);
            if (!ok)
                log?.Invoke("    [提示] 该镜像 Default hive 的 Search 键不可离线写入，改由首次登录命令（无人值守）落地");
        }
        if (config.SearchEnhanced)
            await RegAddDwordAsync(UserHive, adv, "Start_SearchFiles", 2, log);  // 0=经典 1=经典+搜索 2=增强
        if (config.ShowTaskbarDesktopButton)
            await RegAddDwordAsync(UserHive, adv, "ShowDesktopButtonOnTaskbar", 1, log);
        if (config.ShowAccentTitleBars)
        {
            // dism++ 同时写 Themes\Personalize 与 Software\Microsoft\Windows\DWM 两处
            await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "ColorPrevalence", 1, log);
            await RegAddDwordAsync(UserHive, @"Software\Microsoft\Windows\DWM", "ColorPrevalence", 1, log);
        }

        log?.Invoke("  ✓ 已写入外观 / 资源管理器 / 任务栏 / 桌面图标策略");
    }

    // ======================== SYSTEM hive：服务禁用 ========================

    /// <summary>按配置汇总需要禁用（Start=4）的系统服务名。</summary>
    private static List<string> GetServicesToDisable(BuildConfig config)
    {
        var services = new List<string>();

        // 遥测 / 设备管理推送
        if (config.DisableTelemetry)
        {
            services.AddRange(new[]
            {
                "DiagTrack",              // 连接用户体验和遥测
                "dmwappushservice",       // DMW 推送服务
                "diagnosticshubcollector", // 诊断中心收集器
            });
        }

        // Windows 错误报告（独立子项）
        if (config.DisableErrorReporting) services.Add("WerSvc");

        // Xbox 应用 / Game Bar 相关服务
        bool xboxApp = config.RemoveXboxApp || config.RemoveXbox;
        bool xboxNet = config.RemoveXboxNetwork || config.RemoveXbox;
        if (xboxApp)
        {
            services.AddRange(new[] { "XblAuthManager", "XblGameSave", "XboxGipSvc" });
        }
        if (xboxNet) services.Add("XboxNetApiSvc");

        // 非必要后台服务（独立子项；组合项回退）
        if (config.DisableRetailDemo || config.DisableNonEssentialServices) services.Add("RetailDemo");
        if (config.DisableMapsService || config.DisableNonEssentialServices) services.Add("MapsBroker");
        if (config.DisableMailSync || config.DisableNonEssentialServices) services.Add("OneSyncSvc");

        // 安全 / 网络相关后台服务
        if (config.DisableRemoteRegistry) services.Add("RemoteRegistry");
        if (config.DisableDiagnosticPolicy) services.Add("DPS");
        if (config.DisableHomeGroup) services.AddRange(new[] { "HomeGroupListener", "HomeGroupProvider" });
        if (config.DisableCompatAssistant) services.Add("PcaSvc");   // 程序兼容性助手

        // Defender 服务/驱动组：不在此禁用，改由离线 SYSTEM hive 直接删注册键（见 ApplyServicePolicyAsync）
        return services.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Defender 引擎/感知/安全中心/网络威胁防护服务与驱动（对标参考包 RemoveServices.reg）。
    /// 离线镜像下直接删除 SYSTEM hive 中的服务注册键，比 Start=4 更彻底；逐项容错。
    /// 注：PlutonHsp2/PlutonHeci/Hsp 属硬件安全设备通道，不在此删除，避免影响 UEFI/TPM 初始化。
    /// </summary>
    private static List<string> GetDefenderServicesToRemove()
    {
        return new[]
        {
            "MsSecCore", "wscsvc", "WdNisDrv", "WdNisSvc", "WdFilter", "WdBoot",
            "SgrmAgent", "SgrmBroker", "WinDefend", "MsSecFlt", "MsSecWfp", "whesvc",
            "webthreatdefsvc", "webthreatdefusersvc", "SenseService", "SecurityHealthService",
        }.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task ApplyServicePolicyAsync(string mountDir, BuildConfig config, Action<string>? log)
    {
        var services = GetServicesToDisable(config);
        if (services.Count == 0 && !config.BypassHwChecks && !config.RemoveDefender) return;

        string hivePath = Path.Combine(mountDir, "Windows", "System32", "config", "SYSTEM");
        if (!File.Exists(hivePath))
        {
            log?.Invoke("  [提示] 未找到镜像 SYSTEM hive，跳过服务禁用与硬件绕过策略");
            return;
        }

        bool loaded = false;
        try
        {
            await EnsureHiveFreeAsync(SystemHive, log);
            int loadRc = await RunRegAsync($"load \"{SystemHive}\" \"{hivePath}\"", log);
            if (loadRc != 0)
            {
                log?.Invoke("  [警告] SYSTEM hive 加载失败（需管理员权限，或该 hive 仍被其它进程占用），跳过服务禁用与硬件绕过策略");
                return;
            }
            loaded = true;

            int disabled = 0;
            var svcFailed = new List<string>();
            // 离线 hive 里没有 CurrentControlSet 这个链接键（只在运行中的系统上由内核生成），
            // 直接写 CurrentControlSet 会被 reg add 新建成一个假根键、值写进去却对镜像无效。
            // 必须先按 Select\Current 解析出真实的 ControlSet00N。
            string ccs = await ResolveControlSetAsync(log);
            foreach (var svc in services)
            {
                // Start=4 表示禁用；服务不存在时 reg 报错，容错跳过
                int rc = await RunRegAsync(
                    $"add \"{SystemHive}\\{ccs}\\Services\\{svc}\" /v Start /t REG_DWORD /d 4 /f", log);
                if (rc == 0) disabled++;
                else svcFailed.Add(svc);
            }
            if (disabled > 0) log?.Invoke($"  ✓ 已禁用 {disabled} 个非必要系统服务");
            if (svcFailed.Count > 0)
                log?.Invoke($"  [提示] 以下服务未改动（键不存在，或受保护服务键仅授管理员只读）: {string.Join("、", svcFailed)}");

            // ---- Defender 服务/驱动：直接删除离线 SYSTEM hive 中的服务注册键 ----
            if (config.RemoveDefender)
            {
                int removed = 0;
                foreach (var svc in GetDefenderServicesToRemove())
                {
                    int rc = await RunRegAsync(
                        $"delete \"{SystemHive}\\{ccs}\\Services\\{svc}\" /f", log);
                    if (rc == 0) removed++;
                }
                log?.Invoke($"  ✓ 已移除 {removed} 个 Defender 服务/驱动注册项（高风险）");
            }

            // ---- 绕过 TPM/CPU/RAM/安全启动/存储硬件要求（LabConfig + MoSetup） ----
            if (config.BypassHwChecks)
            {
                foreach (var value in new[]
                {
                    "BypassCPUCheck", "BypassRAMCheck", "BypassSecureBootCheck",
                    "BypassStorageCheck", "BypassTPMCheck",
                })
                {
                    await RegAddDwordAsync(SystemHive, @"Setup\LabConfig", value, 1, log);
                }
                await RegAddDwordAsync(SystemHive, @"Setup\MoSetup",
                    "AllowUpgradesWithUnsupportedTPMOrCPU", 1, log);
                log?.Invoke("  ✓ 已写入绕过硬件要求（TPM/CPU/RAM/安全启动/存储）策略");
            }

            // ---- 关闭快速启动（HiberbootEnabled=0；Dism++ 优化项） ----
            if (config.DisableFastStartup)
            {
                await RegAddDwordAsync(SystemHive, @"ControlSet001\Control\Power", "HiberbootEnabled", 0, log);
                log?.Invoke("  ✓ 已关闭快速启动");
            }

            // ---- 关闭工作站/服务器默认隐藏共享（C$/ADMIN$ 等） ----
            if (config.DisableDefaultShares)
            {
                string lanman = @"ControlSet001\Services\LanmanServer\Parameters";
                await RegAddDwordAsync(SystemHive, lanman, "AutoShareWks", 0, log);
                await RegAddDwordAsync(SystemHive, lanman, "AutoShareServer", 0, log);
                log?.Invoke("  ✓ 已关闭默认隐藏共享");
            }

            // ---- 禁用 SMB1 协议 ----
            if (config.DisableSmb1)
            {
                await RegAddDwordAsync(SystemHive, @"ControlSet001\Services\LanmanServer\Parameters", "SMB1", 0, log);
                log?.Invoke("  ✓ 已禁用 SMB1");
            }

            // ---- 启用 GPU 硬件加速计划（HwSchMode=2） ----
            if (config.EnableGpuScheduling)
            {
                await RegAddDwordAsync(SystemHive, @"ControlSet001\Control\GraphicsDrivers", "HwSchMode", 2, log);
                log?.Invoke("  ✓ 已启用 GPU 硬件加速计划");
            }

            // ---- 关闭远程协助（System 属性→远程 中“允许远程协助连接此计算机”取消） ----
            if (config.DisableRemoteAssistance)
            {
                string ra = @"ControlSet001\Control\Remote Assistance";
                await RegAddDwordAsync(SystemHive, ra, "fAllowToGetHelp", 0, log);
                await RegAddDwordAsync(SystemHive, ra, "fAllowFullControl", 0, log);
                log?.Invoke("  ✓ 已关闭远程协助");
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"  [警告] 服务禁用异常: {ex.Message}");
        }
        finally
        {
            if (loaded)
            {
                try { await RunRegAsync($"unload \"{SystemHive}\"", log); }
                catch { /* 卸载失败不影响镜像主体 */ }
            }
        }
    }

    // ======================== Defender / SmartScreen 策略块 ========================

    /// <summary>SmartScreen 关闭策略（机器侧；对标参考包 Disable SmartScreen.reg）。</summary>
    private static async Task ApplySmartScreenPolicyBlockAsync(Action<string>? log)
    {
        // Shell / 系统策略
        await RegAddDwordAsync(@"Policies\Microsoft\Windows\System\SmartScreen", "Enabled", 0, log);
        await RegAddDwordAsync(@"Policies\Microsoft\Windows\System", "EnableSmartScreen", 0, log);
        await RegAddStringAsync(SoftwareHive, @"Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled", "off", log);

        // PolicyManager 注册项（Shell / 应用安装控制）
        await RegAddDwordAsync(@"PolicyManager\default\Browser\AllowSmartScreen", "value", 0, log);
        await RegAddDwordAsync(@"PolicyManager\default\SmartScreen\EnableSmartScreenInShell", "value", 0, log);
        await RegAddDwordAsync(@"PolicyManager\default\SmartScreen\EnableAppInstallControl", "value", 0, log);
        await RegAddDwordAsync(@"PolicyManager\default\SmartScreen\PreventOverrideForFilesInShell", "value", 0, log);

        // 应用安装控制：允许任意来源（配合 SmartScreen 关闭）
        await RegAddDwordAsync(@"Policies\Microsoft\Windows Defender\SmartScreen", "ConfigureAppInstallControlEnabled", 1, log);
        await RegAddStringAsync(SoftwareHive, @"Policies\Microsoft\Windows Defender\SmartScreen", "ConfigureAppInstallControl", "Anywhere", log);
        log?.Invoke("  ✓ 已写入 SmartScreen 关闭策略");
    }

    /// <summary>Defender 禁用策略全套（对标参考包 DisableDefenderPolicies / DisableAntivirusProtection / SignatureUpdates / Notifications）。</summary>
    private static async Task ApplyDefenderPolicyBlockAsync(Action<string>? log)
    {
        string root = @"Policies\Microsoft\Windows Defender";

        // 根策略：禁用反间谍/反病毒、不主动处置、不驻留服务、不快速启动
        foreach (var v in new (string, int)[]
        {
            ("DisableAntiSpyware", 1), ("DisableAntiVirus", 1), ("DisableRoutinelyTakingAction", 1),
            ("ServiceKeepAlive", 0), ("AllowFastServiceStartup", 0), ("DisableLocalAdminMerge", 1),
            ("PUAProtection", 0),
        })
            await RegAddDwordAsync(root, v.Item1, v.Item2, log);

        // 实时保护全套
        string rtp = root + @"\Real-Time Protection";
        foreach (var v in new (string, int)[]
        {
            ("DisableRealtimeMonitoring", 1), ("DisableBehaviorMonitoring", 1), ("DisableOnAccessProtection", 1),
            ("DisableIOAVProtection", 1), ("DisableScanOnRealtimeEnable", 1), ("DisableIntrusionPreventionSystem", 1),
            ("DisableInformationProtectionControl", 1), ("DisableRawWriteNotification", 1), ("RealtimeScanDirection", 2),
            ("LocalSettingOverrideDisableOnAccessProtection", 0), ("LocalSettingOverrideRealtimeScanDirection", 0),
            ("LocalSettingOverrideDisableIOAVProtection", 0), ("LocalSettingOverrideDisableBehaviorMonitoring", 0),
            ("LocalSettingOverrideDisableIntrusionPreventionSystem", 0), ("LocalSettingOverrideDisableRealtimeMonitoring", 0),
        })
            await RegAddDwordAsync(rtp, v.Item1, v.Item2, log);

        // 云提交 / Spynet：不拦截首见、不上报、不提交样本
        string spy = root + @"\Spynet";
        foreach (var v in new (string, int)[]
        {
            ("DisableBlockAtFirstSeen", 1), ("LocalSettingOverrideSpynetReporting", 0),
            ("SpynetReporting", 0), ("SubmitSamplesConsent", 2),
        })
            await RegAddDwordAsync(spy, v.Item1, v.Item2, log);

        // 签名更新：不通知、不实时分发、不强制 MU、开机不更新
        string sig = root + @"\Signature Updates";
        foreach (var v in new (string, int)[]
        {
            ("SignatureDisableNotification", 1), ("RealtimeSignatureDelivery", 0), ("ForceUpdateFromMU", 0),
            ("DisableScheduledSignatureUpdateOnBattery", 1), ("UpdateOnStartUp", 0), ("SignatureUpdateCatchupInterval", 2),
            ("DisableUpdateOnStartupWithoutEngine", 1), ("ScheduleTime", 1440), ("DisableScanOnUpdate", 1),
        })
            await RegAddDwordAsync(sig, v.Item1, v.Item2, log);

        // UX 重启通知抑制、受控文件夹访问 / 网络保护关闭、上报抑制
        await RegAddDwordAsync(root + @"\UX Configuration", "SuppressRebootNotification", 1, log);
        await RegAddDwordAsync(root + @"\Windows Defender Exploit Guard\Controlled Folder Access", "EnableControlledFolderAccess", 0, log);
        await RegAddDwordAsync(root + @"\Windows Defender Exploit Guard\Network Protection", "EnableNetworkProtection", 0, log);
        await RegAddDwordAsync(root + @"\Reporting", "DisableEnhancedNotifications", 1, log);
        await RegAddDwordAsync(root + @"\Reporting", "DisableGenericRePorts", 1, log);
        await RegAddDwordAsync(root + @"\Reporting", "WppTracingLevel", 0, log);
        await RegAddDwordAsync(root + @"\Reporting", "WppTracingComponents", 0, log);

        // 禁止联网修复：引擎不推送/不上云自愈、不拉取云端哈希计算；NIS 不退役签名、不做协议识别
        string mp = root + @"\MpEngine";
        foreach (var v in new (string, int)[]
        {
            ("MpEnablePus", 0), ("MpCloudBlockLevel", 0), ("MpBafsExtendedTimeout", 0),
            ("EnableFileHashComputation", 0),
        })
            await RegAddDwordAsync(mp, v.Item1, v.Item2, log);

        string nis = root + @"\NIS\Consumers\IPS";
        foreach (var v in new (string, int)[]
        {
            ("DisableSignatureRetirement", 1), ("DisableProtocolRecognition", 1), ("ThrottleDetectionEventsRate", 0),
        })
            await RegAddDwordAsync(nis, v.Item1, v.Item2, log);

        // 排除项不自动加、扫描不联网文件、启发式/重解析点/还原点关闭
        await RegAddDwordAsync(root + @"\Exclusions", "DisableAutoExclusions", 1, log);
        await RegAddDwordAsync(root + @"\Policy Manager", "DisableScanningNetworkFiles", 1, log);
        string scan = root + @"\Scan";
        foreach (var v in new (string, int)[]
        {
            ("DisableHeuristics", 1), ("DisableReparsePointScanning", 1), ("DisableRestorePoint", 1), ("LowCpuPriority", 1),
        })
            await RegAddDwordAsync(scan, v.Item1, v.Item2, log);

        // Microsoft Antimalware 旧节点同步
        string amw = @"Policies\Microsoft\Microsoft Antimalware";
        foreach (var v in new (string, int)[]
        {
            ("ServiceKeepAlive", 0), ("AllowFastServiceStartup", 0), ("DisableRoutinelyTakingAction", 1),
            ("DisableAntiSpyware", 1), ("DisableAntiVirus", 1),
        })
            await RegAddDwordAsync(amw, v.Item1, v.Item2, log);

        // 安全中心通知 / 首跑 / 覆盖告警
        await RegAddDwordAsync(root + @"\Security Center\Notifications", "DisableEnhancedNotifications", 1, log);
        await RegAddDwordAsync(root + @"\Security Center\Notifications", "DisableNotifications", 1, log);
        string sc = @"Microsoft\Security Center";
        await RegAddDwordAsync(sc, "FirstRunDisabled", 1, log);
        await RegAddDwordAsync(sc, "AntiVirusOverride", 1, log);
        await RegAddDwordAsync(sc, "FirewallOverride", 1, log);

        // PolicyManager\default\Defender 关键能力关闭
        foreach (var allow in new[]
        {
            "AllowRealtimeMonitoring", "AllowOnAccessProtection", "AllowBehaviorMonitoring", "AllowIOAVProtection",
            "AllowCloudProtection", "AllowNetworkProtection", "AllowIntrusionPreventionSystem",
        })
            await RegAddDwordAsync(@"PolicyManager\default\Defender\" + allow, "value", 0, log);

        // Web 威胁防护（WTDS）：不复用密码、不告警恶意
        string wtds = @"Policies\Microsoft\Windows\WTDS\Components";
        await RegAddDwordAsync(wtds, "NotifyPasswordReuse", 0, log);
        await RegAddDwordAsync(wtds, "NotifyMalicious", 0, log);

        log?.Invoke("  ✓ 已写入 Defender 禁用策略全套（高风险）");
    }

    /// <summary>Defender 任务计划 GUID、CLSID、Shell 上下文菜单与关联清理（离线 SOFTWARE hive，容错跳过）。</summary>
    private static async Task ApplyDefenderCleanupAsync(Action<string>? log)
    {
        // 任务计划缓存中的 Defender 计划任务
        var taskGuids = new[]
        {
            "0ACC9108-2000-46C0-8407-5FD9F89521E8", "1D77BCC8-1D07-42D0-8C89-3A98674DFB6F",
            "4A9233DB-A7D3-45D6-B476-8C7D8DF73EB5", "B05F34EE-83F2-413D-BC1D-7D5BD6E98300",
        };
        foreach (var g in taskGuids)
            await RegDeleteKeyAsync(SoftwareHive,
                $@"Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tasks\{{{g}}}", log);

        // Defender 外壳 COM 注册项（32/64 视图）
        var clsids = new[]
        {
            "2781761E-28E0-4109-99FE-B9D127C57AFE", "2781761E-28E2-4109-99FE-B9D127C57AFE",
            "195B4D07-3DE2-4744-BBF2-D90121AE785B", "361290c0-cb1b-49ae-9f3e-ba1cbe5dab35",
            "45F2C32F-ED16-4C94-8493-D72EF93A051B", "6CED0DAA-4CDE-49C9-BA3A-AE163DC3D7AF",
            "8a696d12-576b-422e-9712-01b9dd84b446", "8C9C0DB7-2CBA-40F1-AFE0-C55740DD91A0",
            "A2D75874-6750-4931-94C1-C99D3BC9D0C7", "A7C452EF-8E9F-42EB-9F2B-245613CA0DC9",
            "DACA056E-216A-4FD1-84A6-C306A017ECEC", "E3C9166D-1D39-4D4E-A45D-BC7BE9B00578",
            "F6976CF5-68A8-436C-975A-40BE53616D59",
        };
        foreach (var g in clsids)
        {
            await RegDeleteKeyAsync(SoftwareHive, $@"Classes\CLSID\{{{g}}}", log);
            await RegDeleteKeyAsync(SoftwareHive, $@"Classes\WOW6432Node\CLSID\{{{g}}}", log);
        }

        // 外壳服务对象、右键“使用 Defender 扫描”与协议关联
        await RegDeleteKeyAsync(SoftwareHive,
            @"Classes\Microsoft\Windows\CurrentVersion\Explorer\ShellServiceObjects\{900c0763-5cad-4a34-bc1f-40cd513679d5}", log);
        await RegDeleteKeyAsync(SoftwareHive, @"Classes\Folder\shell\WindowsDefender", log);
        await RegDeleteKeyAsync(SoftwareHive, @"Classes\WindowsDefender", log);
        log?.Invoke("  ✓ 已清理 Defender 任务计划 / CLSID / Shell 关联");
    }

    // ======================== 通用 reg 执行 ========================

    /// <summary>按配置汇总需要从离线镜像 Run 键移除的自启值（已卸载应用对应的已知启动项）。</summary>
    private static List<(string Key, string ValueName)> GetStartupEntries(BuildConfig config)
    {
        var entries = new List<(string Key, string ValueName)>();
        const string run = @"Microsoft\Windows\CurrentVersion\Run";
        if (config.RemoveOneDrive) entries.Add((run, "OneDrive"));
        if (config.RemoveTeams)
        {
            entries.Add((run, "Teams"));
            entries.Add((run, "Microsoft Teams"));
            entries.Add((run, "MSTeams"));
        }
        if (config.RemoveCortana) entries.Add((run, "Cortana"));
        if (config.RemoveXbox || config.RemoveXboxApp || config.RemoveXboxIdentity || config.RemoveXboxNetwork)
            entries.Add((run, "XboxApp"));
        return entries;
    }

    /// <summary>在已加载的离线 SOFTWARE hive 中删除卸载应用对应的自启项；键/值不存在容错跳过。</summary>
    private static async Task RemoveStartupEntriesAsync(BuildConfig config, Action<string>? log)
    {
        var entries = GetStartupEntries(config);
        if (entries.Count == 0) return;

        int removed = 0;
        foreach (var (key, valueName) in entries)
        {
            string fullKey = $"{SoftwareHive}\\{key}";
            // 值不存在属正常，先探测再删除，避免刷错误
            int probe = await RunRegQueryAsync($"query \"{fullKey}\" /v \"{valueName}\"");
            if (probe != 0) continue;
            int rc = await RunRegAsync($"delete \"{fullKey}\" /v \"{valueName}\" /f", log);
            if (rc == 0) removed++;
        }
        if (removed > 0) log?.Invoke($"  ✓ 已清理 {removed} 项卸载应用自启项");
    }

    /// <summary>
    /// 加载前先清掉同名残留 hive：上一次运行若异常退出（或外部工具占着句柄），
    /// 残留的 HKLM\OfflineXxx 会让本次 reg load 直接返回“拒绝访问”，而策略会被静默写进旧路径。
    /// </summary>
    private static async Task EnsureHiveFreeAsync(string hiveName, Action<string>? log)
    {
        int q = await RunRegQueryAsync($"query \"{hiveName}\"");
        if (q != 0) return;   // 未加载，正常路径

        log?.Invoke($"  [提示] 检测到残留 hive {hiveName}，先卸载再加载");
        int rc = await RunRegAsync($"unload \"{hiveName}\"", log);
        if (rc != 0)
            log?.Invoke($"  [警告] 残留 hive {hiveName} 卸载失败，可能仍被其它进程占用");
    }

    /// <summary>
    /// 解析离线 SYSTEM hive 的真实控制集名：读 Select\Current（如 1 → ControlSet001）。
    /// 离线 hive 不含 CurrentControlSet 链接键，必须用它定位服务所在控制集。
    /// </summary>
    private static async Task<string> ResolveControlSetAsync(Action<string>? log)
    {
        var (rc, output) = await RunRegCaptureAsync($"query \"{SystemHive}\\Select\" /v Current");
        if (rc == 0 && !string.IsNullOrEmpty(output))
        {
            var m = System.Text.RegularExpressions.Regex.Match(
                output, @"Current\s+REG_DWORD\s+0x([0-9a-fA-F]+)");
            if (m.Success &&
                int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out int cur) && cur > 0)
            {
                string name = $"ControlSet{cur:D3}";
                log?.Invoke($"  · SYSTEM 控制集: {name}");
                return name;
            }
        }
        log?.Invoke("  [提示] 未能从 Select\\Current 解析控制集编号，回退 ControlSet001");
        return "ControlSet001";
    }

    /// <summary>查询用：只取退出码，不回显输出（用于判断键/hive 是否存在）。</summary>
    private static async Task<int> RunRegQueryAsync(string arguments)
    {
        var (rc, _) = await RunRegCaptureAsync(arguments);
        return rc;
    }

    /// <summary>查询用：返回退出码与标准输出（用于解析键值）。</summary>
    private static async Task<(int Rc, string? Output)> RunRegCaptureAsync(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "reg.exe",
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };

        using var p = Process.Start(psi);
        if (p == null) return (-1, null);
        string stdout = await p.StandardOutput.ReadToEndAsync();
        await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, stdout);
    }

    /// <summary>向已加载的离线 SOFTWARE hive 写入一个 DWORD 值。</summary>
    private static Task<bool> RegAddDwordAsync(string subKey, string valueName, int data, Action<string>? log)
        => RegAddDwordAsync(SoftwareHive, subKey, valueName, data, log);

    /// <summary>向指定已加载的离线 hive 写入一个 DWORD 值；返回是否写入成功。</summary>
    private static async Task<bool> RegAddDwordAsync(string hiveName, string subKey, string valueName, int data, Action<string>? log)
    {
        string fullKey = $"{hiveName}\\{subKey}";
        int rc = await RunRegAsync(
            $"add \"{fullKey}\" /v \"{valueName}\" /t REG_DWORD /d {data} /f", log);
        if (rc != 0) log?.Invoke($"    [警告] 注册表项写入失败: {fullKey}\\{valueName}");
        return rc == 0;
    }

    /// <summary>向指定已加载的离线 hive 写入一个 REG_SZ 字符串值。</summary>
    private static async Task RegAddStringAsync(string hiveName, string subKey, string valueName, string data, Action<string>? log)
    {
        string fullKey = $"{hiveName}\\{subKey}";
        int rc = await RunRegAsync(
            $"add \"{fullKey}\" /v \"{valueName}\" /t REG_SZ /d \"{data}\" /f", log);
        if (rc != 0) log?.Invoke($"    [警告] 注册表字符串项写入失败: {valueName}");
    }

    /// <summary>删除指定已加载 hive 下的整个子键；键不存在属离线正常情况，先探测再删除，不刷错误/警告。</summary>
    private static async Task RegDeleteKeyAsync(string hiveName, string subKey, Action<string>? log)
    {
        string fullKey = $"{hiveName}\\{subKey}";
        // 先 query 探测：键不存在直接跳过，避免对离线镜像本就缺失的项刷 [错误]/[警告]
        int probe = await RunRegQueryAsync($"query \"{fullKey}\"");
        if (probe != 0) return;

        int rc = await RunRegAsync($"delete \"{fullKey}\" /f", log);
        if (rc != 0) log?.Invoke($"    [警告] 注册表键删除失败: {subKey}");
    }

    private static async Task<int> RunRegAsync(string arguments, Action<string>? log)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "reg.exe",
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var p = Process.Start(psi);
        if (p == null) return -1;

        string? err = null;
        p.OutputDataReceived += (s, e) => { if (e.Data != null) log?.Invoke("    " + e.Data); };
        p.ErrorDataReceived += (s, e) => { if (e.Data != null) err = e.Data; };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0 && err != null) log?.Invoke("    [错误] " + err);
        return p.ExitCode;
    }

    /// <summary>
    /// 对照 MSMG :UnHidePackage：解锁锁定/隐藏的组件包（CBS\Packages 下写 Visibility=1、DefVis=2，
    /// 删除 Owners 子键），便于后续 DISM /Remove-Package。逐项容错，包键不存在则跳过。
    /// </summary>
    public static async Task UnlockHiddenPackagesAsync(string mountDir, IEnumerable<string> packageNames, Action<string>? log)
    {
        string hivePath = Path.Combine(mountDir, "Windows", "System32", "config", "SOFTWARE");
        if (!File.Exists(hivePath)) { log?.Invoke("  [警告] 未找到离线 SOFTWARE hive，跳过解锁"); return; }

        int loadRc = await RunRegAsync($"load \"{SoftwareHive}\" \"{hivePath}\"", log);
        if (loadRc != 0) { log?.Invoke("  [警告] 离线 SOFTWARE hive 加载失败，跳过解锁"); return; }

        try
        {
            foreach (var pkg in packageNames)
            {
                string pkgKey = $"{SoftwareHive}\\CBS\\Packages\\{pkg}";
                // 包键不存在（非隐藏/已移除）则跳过，避免新建空键
                int probe = await RunRegAsync($"query \"{pkgKey}\"", log);
                if (probe != 0) continue;

                await RunRegAsync($"add \"{pkgKey}\" /v Visibility /t REG_DWORD /d 1 /f", log);
                await RunRegAsync($"add \"{pkgKey}\" /v DefVis /t REG_DWORD /d 2 /f", log);
                await RunRegAsync($"delete \"{pkgKey}\\Owners\" /f", log);
            }
        }
        finally
        {
            try { await RunRegAsync($"unload \"{SoftwareHive}\"", log); } catch { /* 忽略 */ }
        }
    }
}
