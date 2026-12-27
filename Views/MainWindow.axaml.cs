using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using UupDist.Core;

namespace UupDist.Views;

/// <summary>主界面：复刻原 WinForms 版的版本/构建/语言选择、高级配置、APP 列表、日志与构建流程。</summary>
public partial class MainWindow : Window
{
    private readonly UupApiClient _api = new();
    private IsoBuilder? _builder;
    private LtscPatcherService? _ltsc;
    private CancellationTokenSource? _ltscCts;

    private List<UupBuildInfo> _builds = new();
    private UupBuildInfo? _selectedBuild;
    private LocalScriptInfo? _localScript;
    private bool _useLocalScript;
    private string? _localIsoPath;
    private bool _useLocalIso;
    private Dictionary<string, string> _languages = new();
    // 本机第三方驱动包枚举结果（供单个/按类别选择导出）
    private readonly List<DriverPackage> _drivers = new();
    // 后期任务清单（文件复制 / 命令脚本 / 注册表导入 / 静默安装）
    private readonly List<PostSetupTask> _postSetupTasks = new();
    private int _selectedTask = -1;
    private bool _taskEditorSyncing;
    // 商店应用 → 所属 AppsLevel 档位（1=商店/Defender/WinGet 基线；2/3/4 逐级追加）
    private readonly Dictionary<string, int> _appLevels = new();
    private CancellationTokenSource? _cts;
    private int _queryGeneration;

    // ===== 系统安装标签页（复刻 AU3 _INSTALLWIZARDGUI） =====
    private readonly List<SysVolume> _sysVolumes = new();
    private string? _sysInstallImage;
    private string? _resolvedInstallImage;
    private readonly List<SysImageIndex> _sysIndexes = new();
    private CancellationTokenSource? _sysCts;
    private bool _sysBusy;
    private string? _unattendFile;

    // ===== 制作期间窗口锁定：禁用标题栏拖动/边框缩放与关闭（Win32 钩子，仅 Windows） =====
    private bool _busy;
    private IntPtr _hwnd;
    private WndProcDelegate? _wndProcDelegate;
    private IntPtr _originalWndProc;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const int GWLP_WNDPROC = -4;
    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_CLOSE = 0x0010;
    private const int HTCLIENT = 1, HTCAPTION = 2,
        HTTOP = 6, HTBOTTOM = 7, HTLEFT = 10, HTRIGHT = 11,
        HTTOPLEFT = 12, HTTOPRIGHT = 13, HTBOTTOMLEFT = 14, HTBOTTOMRIGHT = 15;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW", SetLastError = true)]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    // ===== 日志缓冲：后台线程写入缓冲，UI 线程按节流批量刷新，避免高频 TextBox 拼接拖死界面 =====
    private readonly object _logLock = new();
    private readonly List<string> _logLines = new();
    private bool _logDirty;
    private bool _lastIsProgress;
    private const int MaxLogLines = 2000;
    private DispatcherTimer? _logTimer;

    public MainWindow()
    {
        InitializeComponent();
        Icon = LoadWindowIcon();
        LoadStoreApps();
        RestoreSettings();
        StartLogTimer();
        _ = LoadBuildsAsync(++_queryGeneration);

        cmbWinVersion.SelectionChanged += async (_, _) => await OnWinVersionChanged();
        cmbBuild.SelectionChanged += async (_, _) => await OnBuildChanged();
        btnStart.Click += async (_, _) => await OnStartClick();
        btnCancel.Click += (_, _) => { _builder?.Cancel(); _ltsc?.Cancel(); };
        btnCleanTemp.Click += async (_, _) => await CleanupTempScriptAsync();
        btnCleanCache.Click += async (_, _) => await CleanupCacheAsync();

        tabs.SelectionChanged += (_, _) => ToggleMode();
        ToggleMode();
        btnLtscBrowse.Click += async (_, _) => await BrowseLtscIso();
        btnLocalBrowse.Click += async (_, _) => await BrowseLocalScript();
        btnLocalClear.Click += (_, _) => ClearLocalScript();
        btnLocalIsoBrowse.Click += async (_, _) => await BrowseLocalIso();
        btnLocalIsoClear.Click += (_, _) => ClearLocalIso();
        btnDriverBrowse.Click += async (_, _) => await BrowseDriverDir();
        btnEnumDrivers.Click += async (_, _) => await EnumDriversAsync();
        btnExportSelectedDrivers.Click += async (_, _) => await ExportSelectedDriversAsync();
        btnExportDrivers.Click += async (_, _) => await ExportDriversAsync();
        btnCustomizeBrowse.Click += async (_, _) => await BrowseCustomizeDir();
        btnTaskAdd.Click += (_, _) => AddPostSetupTask();
        btnTaskDelete.Click += (_, _) => DeletePostSetupTask();
        btnTaskUp.Click += (_, _) => MovePostSetupTask(-1);
        btnTaskDown.Click += (_, _) => MovePostSetupTask(1);
        btnTaskSourceBrowse.Click += async (_, _) => await BrowsePostSetupSource();
        lstPostSetup.SelectionChanged += (_, _) => OnPostSetupSelected();
        txtTaskName.TextChanged += (_, _) => SaveTaskFromEditor();
        txtTaskSource.TextChanged += (_, _) => SaveTaskFromEditor();
        txtTaskTarget.TextChanged += (_, _) => SaveTaskFromEditor();
        txtTaskArgs.TextChanged += (_, _) => SaveTaskFromEditor();
        chkTaskEnabled.IsCheckedChanged += (_, _) => SaveTaskFromEditor();
        cmbTaskTiming.SelectionChanged += (_, _) => SaveTaskFromEditor();
        cmbTaskKind.SelectionChanged += (_, _) => { UpdateTaskEditorByKind(); SaveTaskFromEditor(); };
        cmbAppsLevel.SelectionChanged += (_, _) => ApplyAppsLevel();
        chkSkipApps.IsCheckedChanged += (_, _) => RefreshAppMode();
        chkCustomList.IsCheckedChanged += (_, _) => RefreshAppMode();
        btnEvalLink.Click += (_, _) => OpenUrl(
            "https://www.microsoft.com/en-us/evalcenter/download-windows-11-iot-enterprise-ltsc-eval");
        btnEvalLinkWin10.Click += (_, _) => OpenUrl(
            "https://www.microsoft.com/en-us/evalcenter/download-windows-10-enterprise");

        // 系统安装标签页事件
        btnSysPick.Click += async (_, _) => await PickSysImageAsync();
        btnSysClearImage.Click += (_, _) => ClearSysImage();
        btnRefreshParts.Click += (_, _) => RefreshPartitions();
        btnNetBrowse.Click += async (_, _) => await BrowseNetSrcAsync();
        cboUnattend.SelectionChanged += (_, _) => OnUnattendChanged();
        btnRepair.Click += async (_, _) => await RepairBootAsync();
        btnSysInstall.Click += async (_, _) => await InstallSystemAsync();

        RefreshPartitions();

        Opened += (_, _) => HookWindowProc();
        // 关闭窗口时：若任务正在进行，先执行取消，再允许程序退出（不拦截关闭）
        Closing += (_, e) =>
        {
            if (_busy)
            {
                _builder?.Cancel();
                _ltsc?.Cancel();
            }
        };
    }

    /// <summary>嵌入资源图标：avares://UupDist/Assets/logo.ico；资源缺失返回 null。</summary>
    private static WindowIcon? LoadWindowIcon()
    {
        try
        {
            using var s = AssetLoader.Open(new Uri("avares://UupDist/Assets/logo.ico"));
            return new WindowIcon(s);
        }
        catch { return null; }
    }

    /// <summary>窗口句柄就绪后替换 WndProc，使忙碌态可拦截标题栏拖动/缩放与关闭。</summary>
    private void HookWindowProc()
    {
        if (_hwnd != IntPtr.Zero) return;
        var handle = TryGetPlatformHandle();
        if (handle == null) return;
        _hwnd = handle.Handle;
        _wndProcDelegate = WndProc;
        _originalWndProc = SetWindowLongPtr(_hwnd, GWLP_WNDPROC,
            Marshal.GetFunctionPointerForDelegate(_wndProcDelegate));
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_busy)
        {
            // 制作期间仅把标题栏/边框命中改为客户区，禁止拖动与调整大小；关闭消息正常放行，由 Closing 触发取消并退出

            // 制作期间把标题栏/边框命中改为客户区，禁止拖动与调整大小
            if (msg == WM_NCHITTEST)
            {
                IntPtr hit = CallWindowProc(_originalWndProc, hWnd, msg, wParam, lParam);
                switch (hit.ToInt32())
                {
                    case HTCAPTION:
                    case HTTOP:
                    case HTBOTTOM:
                    case HTLEFT:
                    case HTRIGHT:
                    case HTTOPLEFT:
                    case HTTOPRIGHT:
                    case HTBOTTOMLEFT:
                    case HTBOTTOMRIGHT:
                        return (IntPtr)HTCLIENT;
                    default:
                        return hit;
                }
            }
        }

        return CallWindowProc(_originalWndProc, hWnd, msg, wParam, lParam);
    }

    // ===== 构建 / 语言 / 版本查询 =====

    private async Task OnWinVersionChanged()
    {
        // 立即结束切换前版本的构建查询，再开始新版本查询
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        int gen = ++_queryGeneration;

        cmbBuild.Items.Clear();
        cmbBuild.SelectedItem = "加载中...";
        cmbLang.Items.Clear();
        cmbLang.SelectedItem = "等待...";

        await LoadBuildsAsync(gen, _cts.Token);
    }

    private async Task LoadBuildsAsync(int gen, CancellationToken cancellationToken = default)
    {
        string versionText = cmbWinVersion.SelectedItem is ComboBoxItem it ? it.Content?.ToString() ?? "" : "";
        if (gen != _queryGeneration) return;

        Log($"查询 {versionText} 最新构建...");

        // 先做轻量网络预检：离线 / 无法连接时直接提示，不空等超时
        bool online;
        try
        {
            online = await _api.IsReachableAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // 切换版本导致的主动取消：直接返回，不判为离线
            return;
        }
        catch
        {
            online = false;
        }
        if (!online)
        {
            if (gen != _queryGeneration) return;
            Log("  [离线] 无网络或无法连接 uupdump.net，无法构建 ISO");
            cmbBuild.Items.Clear();
            cmbBuild.SelectedItem = "无网络，无法构建 ISO";
            return;
        }

        try
        {
            _builds = await _api.GetLatestBuildsAsync((WinVersion)cmbWinVersion.SelectedIndex, cancellationToken);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            if (gen != _queryGeneration) return;
            cmbBuild.Items.Clear();
            if (UupApiClient.IsOffline(ex))
            {
                Log("  [离线] 无网络或无法连接 uupdump.net，无法构建 ISO");
                cmbBuild.SelectedItem = "无网络，无法构建 ISO";
            }
            else
            {
                Log($"  [错误] {ex.Message}");
                cmbBuild.SelectedItem = "加载失败";
            }
            return;
        }

        if (gen != _queryGeneration) return;

        cmbBuild.Items.Clear();
        if (_builds.Count == 0)
        {
            cmbBuild.SelectedItem = "未找到构建";
            Log("  未找到匹配的构建；可在下方本地脚本兜底区选择 uup_download_windows.cmd 加载");
            return;
        }

        foreach (var b in _builds)
            cmbBuild.Items.Add($"{b.BuildId}  ({b.DateAdded})");
        cmbBuild.SelectedIndex = 0;
        Log($"  找到 {_builds.Count} 个构建");
    }

    private async Task OnBuildChanged()
    {
        if (_builds.Count == 0 || cmbBuild.SelectedIndex < 0) return;
        _selectedBuild = _builds[cmbBuild.SelectedIndex];
        if (_selectedBuild == null) return;

        int gen = _queryGeneration;
        cmbLang.Items.Clear();
        cmbLang.SelectedItem = "加载中...";

        Log($"获取语言列表: {_selectedBuild.BuildId}");
        _languages = await _api.GetLanguagesAsync(_selectedBuild.Uuid);
        if (gen != _queryGeneration) return;

        cmbLang.Items.Clear();
        if (_languages.Count == 0)
        {
            cmbLang.SelectedItem = "未找到语言";
            return;
        }

        foreach (var (code, name) in _languages)
            cmbLang.Items.Add($"{name} ({code})");
        int zhIdx = cmbLang.Items.IndexOf("Chinese (Simplified) (zh-cn)");
        cmbLang.SelectedIndex = zhIdx >= 0 ? zhIdx : 0;
        Log($"  找到 {_languages.Count} 种语言");
    }

    // ===== 开始构建 =====

    private async Task OnStartClick()
    {
        // LTSC 补丁更新模式：走独立管线，不走在线 UUP 流程
        if (tabs.SelectedIndex == 1)
        {
            await RunLtscAsync();
            return;
        }

        // 本地成品 ISO 优先：选了有效 ISO 后直接解包精简，跳过在线下载与脚本兜底判定
        bool useLocalIso = _useLocalIso && !string.IsNullOrWhiteSpace(_localIsoPath);

        // 本地脚本兜底：存在有效本地脚本时以脚本信息驱动管线，否则要求在线构建已加载
        bool useLocal = !useLocalIso && _useLocalScript && _localScript?.IsValid == true;

        if (!useLocal && !useLocalIso)
        {
            if (_selectedBuild == null || _builds.Count == 0)
            {
                Log("[错误] 请先等待构建列表加载完成；若无在线构建，可在下方选择本地 uup_download_windows.cmd 兜底，或选择成品 ISO 直接精简");
                return;
            }
            if (_languages.Count == 0)
            {
                Log("[错误] 请先等待语言列表加载完成");
                return;
            }
        }

        bool hasEdition = chkCoreCountry.IsChecked == true || chkProfessional.IsChecked == true ||
                          chkEnterprise.IsChecked == true || chkWorkstation.IsChecked == true ||
                          chkIoTEnterprise.IsChecked == true;
        if (!useLocalIso && !hasEdition)
        {
            Log("[错误] 请至少选择一个版本");
            return;
        }

        // 开始制作前再次确认网络可达，离线直接终止，不空等下载超时（本地 ISO 模式无需联网）
        if (!useLocalIso)
        {
            Log("[校验] 检测网络连接...");
            if (!await _api.IsReachableAsync())
            {
                Log("[离线] 无网络或无法连接 uupdump.net，无法构建 ISO");
                return;
            }
        }

        SetBusy(true);
        ClearLog();
        try
        {
            string outputRoot = CleanupService.ResolveOutputRoot();
            string workDir = Path.Combine(outputRoot, "Output", "Work");
            string outputDir = Path.Combine(outputRoot, "Output", "ISO");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(outputDir);

            string langCode = useLocalIso ? "zh-cn" : useLocal ? _localScript!.Lang : _languages.Keys.ElementAt(cmbLang.SelectedIndex);

            string baseEdition;
            if (chkProfessional.IsChecked == true) baseEdition = "PROFESSIONAL";
            else if (chkCoreCountry.IsChecked == true) baseEdition = "CORECOUNTRYSPECIFIC";
            else if (chkEnterprise.IsChecked == true) baseEdition = "ENTERPRISE";
            else if (chkWorkstation.IsChecked == true) baseEdition = "PROFESSIONALWORKSTATION";
            else baseEdition = "IOTENTERPRISE";

            string? driverDir = string.IsNullOrWhiteSpace(txtDriverDir.Text) ? null : txtDriverDir.Text.Trim();
            string? customizeDir = string.IsNullOrWhiteSpace(txtCustomizeDir.Text) ? null : txtCustomizeDir.Text.Trim();

            var config = new BuildConfig
            {
                Source = useLocalIso ? BuildSource.LocalIso : useLocal ? BuildSource.LocalScript : BuildSource.Online,
                WinVersion = (WinVersion)cmbWinVersion.SelectedIndex,
                BuildId = useLocalIso ? Path.GetFileNameWithoutExtension(_localIsoPath!) : useLocal ? _localScript!.BuildId : _selectedBuild!.BuildId,
                Uuid = useLocalIso ? "" : useLocal ? _localScript!.Uuid : _selectedBuild!.Uuid,
                Language = langCode,
                Arch = useLocalIso ? "amd64" : useLocal ? _localScript!.Arch : "amd64",
                BaseEdition = baseEdition,
                OutputDir = outputDir,
                LocalIsoPath = useLocalIso ? _localIsoPath : null,
                ResetBase = chkResetBase.IsChecked == true,
                LCUwinre = chkLCUwinre.IsChecked == true,
                UpdtBootFiles = chkUpdtBootFiles.IsChecked == true,
                SkipEdge = chkSkipEdge.IsChecked == true,
                SkipApps = chkSkipApps.IsChecked == true,
                CustomList = chkCustomList.IsChecked == true,
                NetFx3 = chkNetFx3.IsChecked == true,
                wim2esd = chkwim2esd.IsChecked == true,
                Compact = chkCompact.IsChecked == true,
                AppsLevel = cmbAppsLevel.SelectedIndex,
                AddDrivers = chkAddDrivers.IsChecked == true && driverDir != null,
                DriverSourceDir = driverDir,
                CustomizeDir = customizeDir,
                PostSetupTasks = _postSetupTasks,
                RemoveOneDrive = chkRemoveOneDrive.IsChecked == true,
                RemoveCortana = chkRemoveCortana.IsChecked == true,
                RemoveWidgets = chkRemoveWidgets.IsChecked == true,
                RemoveTeams = chkRemoveTeams.IsChecked == true,
                RemoveFeedbackHub = chkRemoveFeedbackHub.IsChecked == true,
                DisableTelemetry = chkDisableTelemetry.IsChecked == true,
                DisableBackgroundApps = chkDisableBackgroundApps.IsChecked == true,
                RemoveOptionalFoD = chkRemoveOptionalFoD.IsChecked == true,
                RemoveOptionalPackages = chkRemoveOptionalPackages.IsChecked == true,
                RemoveXboxApp = chkRemoveXboxApp.IsChecked == true,
                RemoveXboxIdentity = chkRemoveXboxIdentity.IsChecked == true,
                RemoveXboxNetwork = chkRemoveXboxNetwork.IsChecked == true,
                DisableErrorReporting = chkDisableErrorReporting.IsChecked == true,
                DisableRetailDemo = chkDisableRetailDemo.IsChecked == true,
                DisableMapsService = chkDisableMapsService.IsChecked == true,
                DisableMailSync = chkDisableMailSync.IsChecked == true,
                DisableAdvertising = chkDisableAdvertising.IsChecked == true,
                DisableCloudSearch = chkDisableCloudSearch.IsChecked == true,
                RemoveSmartScreen = chkRemoveSmartScreen.IsChecked == true,
                RemoveDefender = chkRemoveDefender.IsChecked == true,
                DisableReservedStorage = chkDisableReservedStorage.IsChecked == true,
                DisableDeviceEncryption = chkDisableDeviceEncryption.IsChecked == true,
                DisableFastStartup = chkDisableFastStartup.IsChecked == true,
                DisableNotifications = chkDisableNotifications.IsChecked == true,
                DisableGameBar = chkDisableGameBar.IsChecked == true,
                DisableDeliveryOptimization = chkDisableDeliveryOptimization.IsChecked == true,
                DisableSystemRestore = chkDisableSystemRestore.IsChecked == true,
                DisableTextSuggestions = chkDisableTextSuggestions.IsChecked == true,
                DisableUpdateDrivers = chkDisableUpdateDrivers.IsChecked == true,
                DisableMrtThroughWua = chkDisableMrtThroughWua.IsChecked == true,
                DisableUpdateRebootNotifications = chkDisableUpdateRebootNotifications.IsChecked == true,
                UacInstallerDetectionOff = chkUacInstallerDetectionOff.IsChecked == true,
                UacPromptUserSecureDesktop = chkUacPromptUserSecureDesktop.IsChecked == true,
                UacPromptAdminElevate = chkUacPromptAdminElevate.IsChecked == true,
                DisableRemoteRegistry = chkDisableRemoteRegistry.IsChecked == true,
                DisableDiagnosticPolicy = chkDisableDiagnosticPolicy.IsChecked == true,
                DisableHomeGroup = chkDisableHomeGroup.IsChecked == true,
                DisableDefaultShares = chkDisableDefaultShares.IsChecked == true,
                DisableSmb1 = chkDisableSmb1.IsChecked == true,
                EnableGpuScheduling = chkEnableGpuScheduling.IsChecked == true,
                EnableBypassNro = chkEnableBypassNro.IsChecked == true,
                EnableStorageSense = chkEnableStorageSense.IsChecked == true,
                RestartAppsOff = chkRestartAppsOff.IsChecked == true,
                DisableRemoteAssistance = chkDisableRemoteAssistance.IsChecked == true,
                DisableCompatAssistant = chkDisableCompatAssistant.IsChecked == true,
                TaskbarSearchIcon = chkTaskbarSearchIcon.IsChecked == true,
                SearchEnhanced = chkSearchEnhanced.IsChecked == true,
                StartMenuSuggestionsOff = chkStartMenuSuggestionsOff.IsChecked == true,
                LockScreenSpotlightOff = chkLockScreenSpotlightOff.IsChecked == true,
                TipsSuggestionsOff = chkTipsSuggestionsOff.IsChecked == true,
                HighlightNewAppsOff = chkHighlightNewAppsOff.IsChecked == true,
                AutoInstallRecommendedOff = chkAutoInstallRecommendedOff.IsChecked == true,
                StorePromotionOff = chkStorePromotionOff.IsChecked == true,
                ExplorerOpenToPc = chkExplorerOpenToPc.IsChecked == true,
                ShowFileExtensions = chkShowFileExtensions.IsChecked == true,
                ShowHiddenFiles = chkShowHiddenFiles.IsChecked == true,
                AutoPlayOff = chkAutoPlayOff.IsChecked == true,
                QuickAccessFrequentOff = chkQuickAccessFrequentOff.IsChecked == true,
                QuickAccessRecentOff = chkQuickAccessRecentOff.IsChecked == true,
                ClassicContextMenu = chkClassicContextMenu.IsChecked == true,
                ExplorerSeparateProcess = chkExplorerSeparateProcess.IsChecked == true,
                ExplorerFullPath = chkExplorerFullPath.IsChecked == true,
                HideTaskViewButton = chkHideTaskViewButton.IsChecked == true,
                NotificationCenterOff = chkNotificationCenterOff.IsChecked == true,
                TaskbarCombineFull = chkTaskbarCombineFull.IsChecked == true,
                HidePeopleBand = chkHidePeopleBand.IsChecked == true,
                TaskbarClockSeconds = chkTaskbarClockSeconds.IsChecked == true,
                ShowThisPcIcon = chkShowThisPcIcon.IsChecked == true,
                ShowRecycleBinIcon = chkShowRecycleBinIcon.IsChecked == true,
                ShowUserFolderIcon = chkShowUserFolderIcon.IsChecked == true,
                ShowNetworkIcon = chkShowNetworkIcon.IsChecked == true,
                ShowControlPanelIcon = chkShowControlPanelIcon.IsChecked == true,
                ShowLibraryIcon = chkShowLibraryIcon.IsChecked == true,
                StartMenuMorePinned = chkStartMenuMorePinned.IsChecked == true,
                StartMenuFrequentAppsOff = chkStartMenuFrequentAppsOff.IsChecked == true,
                ExplorerCompactView = chkExplorerCompactView.IsChecked == true,
                ExplorerCheckboxesOff = chkExplorerCheckboxesOff.IsChecked == true,
                ExplorerFileSizeInfoTip = chkExplorerFileSizeInfoTip.IsChecked == true,
                ExplorerStatusBar = chkExplorerStatusBar.IsChecked == true,
                TaskbarAlignLeft = chkTaskbarAlignLeft.IsChecked == true,
                ShowTaskbarDesktopButton = chkShowTaskbarDesktopButton.IsChecked == true,
                ShowAccentTitleBars = chkShowAccentTitleBars.IsChecked == true,
                CleanEventLogs = chkCleanEventLogs.IsChecked == true,
                CleanShaderCache = chkCleanShaderCache.IsChecked == true,
                CleanDefenderTemp = chkCleanDefenderTemp.IsChecked == true,
                CleanUpdateCache = chkCleanUpdateCache.IsChecked == true,
                CleanIsoRedundantDirs = chkCleanIsoRedundant.IsChecked == true,
                UnattendAccount = string.IsNullOrWhiteSpace(txtUnattendAccount.Text) ? "User" : txtUnattendAccount.Text.Trim(),
                SkipOobe = chkSkipOobe.IsChecked == true,
                BypassHwChecks = chkBypassHwChecks.IsChecked == true,
                EnableRdp = chkEnableRdp.IsChecked == true,
                EnableAdminAccount = chkEnableAdminAccount.IsChecked == true,
                CreateStandardAdminAccount = chkCreateStandardAdminAccount.IsChecked == true,
                HidePrivacy = chkHidePrivacy.IsChecked == true,
                TimeZone = string.IsNullOrWhiteSpace(txtTimeZone.Text) ? "China Standard Time" : txtTimeZone.Text.Trim(),
                IncludeProfessional = chkProfessional.IsChecked == true,
                IncludeEnterprise = chkEnterprise.IsChecked == true,
                IncludeWorkstation = chkWorkstation.IsChecked == true,
                IncludeIoTEnterprise = chkIoTEnterprise.IsChecked == true,
            };

            // 账户联动：至少创建一个账户；两者都取消时回勾普通管理员账户，避免首登无账户
            if (!config.CreateStandardAdminAccount && !config.EnableAdminAccount)
            {
                chkCreateStandardAdminAccount.IsChecked = true;
                config.CreateStandardAdminAccount = true;
                Log("[提示] 至少需创建一个账户，已默认勾选普通管理员账户");
            }

            foreach (var item in lstApps.Items)
            {
                if (item is ListBoxItem lbi && lbi.Content is CheckBox cb && cb.Tag is StoreAppOption app)
                {
                    config.StoreApps.Add(new StoreAppOption
                    {
                        Id = app.Id,
                        Name = app.Name,
                        Enabled = cb.IsChecked == true,
                        IsCritical = app.IsCritical,
                    });
                }
            }

            SaveSettings(config);

            Log("=" + new string('=', 60));
            string sourceTag = useLocalIso ? "（本地成品 ISO）" : useLocal ? "（本地脚本）" : "";
            Log($"开始制作: {config.BuildId} | {langCode} | {config.BaseEdition}{sourceTag}");
            Log("=" + new string('=', 60));

            // Step 1: 下载 aria2 脚本并校验文件索引（本地 ISO 模式跳过在线下载）
            string? aria2ScriptPath = null;
            if (!useLocalIso)
            {
                Log("[1/3] 下载 aria2 下载脚本...");
                aria2ScriptPath = Path.Combine(workDir, $"aria2_{config.BuildId}_{langCode}.txt");
                string scriptContent = await _api.DownloadAria2ScriptAsync(config.Uuid, langCode, config.BaseEdition);

                var (indexOk, indexMessage) = UupApiClient.ValidateAria2Index(scriptContent);
                if (!indexOk)
                {
                    Log($"[提示] {indexMessage}");
                    if (!useLocal) cmbBuild.SelectedItem = $"⚠ {_selectedBuild!.BuildId}：{indexMessage}";
                    return;
                }
                Log($"  {indexMessage}");

                await File.WriteAllTextAsync(aria2ScriptPath, scriptContent, new System.Text.UTF8Encoding(false));
            }

            // Step 2: 构建 ISO（在线/本地脚本走下载转换；本地 ISO 直接解包精简重封）
            Log("[2/3] 开始构建流程...");
            _builder = new IsoBuilder();
            _builder.OnLog += msg => Log(msg);
            _builder.OnCompleted += (success, result) =>
            {
                Dispatcher.UIThread.Post(async () =>
                {
                    if (success) Log($"✓ 完成! ISO 路径: {result}");
                    else Log($"✗ 失败: {result}");
                    SetBusy(false);

                    if (success && !string.IsNullOrWhiteSpace(result) && File.Exists(result))
                    {
                        bool open = await ConfirmAsync("制作完成", "是否打开生成的 ISO 镜像所在位置？");
                        if (open) OpenInExplorer(result);
                    }
                });
            };
            if (useLocalIso)
                await _builder.BuildFromLocalIsoAsync(config, workDir);
            else
                await _builder.BuildAsync(config, aria2ScriptPath!, workDir);

            Log("[3/3] 流程结束");
        }
        catch (Exception ex)
        {
            Log(UupApiClient.IsOffline(ex)
                ? "[离线] 无网络或无法连接 uupdump.net，无法构建 ISO"
                : $"[错误] {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ===== LTSC 补丁更新模式 =====

    /// <summary>切换在线 UUP / LTSC 补丁 / 系统安装三个标签页；本地脚本是在线面板内的兜底来源，不单独成模式。</summary>
    private void ToggleMode()
    {
        bool online = tabs.SelectedIndex == 0;
        panelLocalFallback.IsVisible = online;
        // 系统安装页：底部日志框下方只显示“修复引导 / 开始安装”，隐藏在线制作组；切回其余标签页恢复。
        bool sysInstall = tabs.SelectedIndex == 2;
        panelOnlineButtons.IsVisible = !sysInstall;
        panelSysButtons.IsVisible = sysInstall;
        ClearLog();
    }

    /// <summary>选择本地 uup_download_windows.cmd 并解析构建号 / 架构 / 语言 / 版本清单（在线查询无结果时的兜底来源）。</summary>
    private async Task BrowseLocalScript()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 uup_download_windows.cmd",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("UUP 下载脚本 (*.cmd)") { Patterns = new[] { "*.cmd" } },
            },
        });
        var file = files.FirstOrDefault();
        if (file == null) return;
        LoadLocalScript(file.Path.LocalPath);
    }

    /// <summary>解析并载入本地 uup_download_windows.cmd（浏览选择与启动回填共用）。</summary>
    private void LoadLocalScript(string path)
    {
        _localScript = LocalScriptParser.Parse(path);
        txtLocalScript.Text = path;

        if (_localScript.IsValid)
        {
            _useLocalScript = true;
            var eds = string.Join("、", _localScript.Editions.Select(LocalScriptParser.EditionDisplayName));
            lblLocalSummary.Text = $"构建 {_localScript.BuildId} | {_localScript.Arch} | {_localScript.Lang} | 版本：{eds}";
            Log($"  已解析本地脚本：{_localScript.BuildId}（{_localScript.Lang}）");
        }
        else
        {
            _useLocalScript = false;
            lblLocalSummary.Text = "未从脚本解析到构建号 / UUID，请确认文件为 uup_download_windows.cmd";
            Log("  [提示] 脚本解析失败：缺少构建号或 UUID");
        }
    }

    /// <summary>清除已选本地脚本，回退到在线构建来源。</summary>
    private void ClearLocalScript()
    {
        _localScript = null;
        _useLocalScript = false;
        txtLocalScript.Text = "";
        lblLocalSummary.Text = "尚未选择脚本";
    }

    /// <summary>选择本地成品 ISO（.iso），直接进入解包精简流程，跳过在线下载。</summary>
    private async Task BrowseLocalIso()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择本地成品 ISO",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Windows 镜像 (*.iso)") { Patterns = new[] { "*.iso" } },
            },
        });
        var file = files.FirstOrDefault();
        if (file == null) return;
        LoadLocalIso(file.Path.LocalPath);
    }

    /// <summary>载入本地成品 ISO 路径；不存在则标记无效并提示。</summary>
    private void LoadLocalIso(string path)
    {
        if (File.Exists(path))
        {
            _localIsoPath = path;
            _useLocalIso = true;
            txtLocalIsoPath.Text = path;
            var sizeMb = Math.Round(new FileInfo(path).Length / 1024.0 / 1024.0, 1);
            lblLocalIsoSummary.Text = $"已选择：{Path.GetFileName(path)}（{sizeMb} MB）";
            Log($"  已选本地镜像：{path}");
        }
        else
        {
            _localIsoPath = null;
            _useLocalIso = false;
            txtLocalIsoPath.Text = "";
            lblLocalIsoSummary.Text = "所选 ISO 不存在，请重新选择";
        }
    }

    /// <summary>清除已选本地成品 ISO，回退到在线/本地脚本来源。</summary>
    private void ClearLocalIso()
    {
        _localIsoPath = null;
        _useLocalIso = false;
        txtLocalIsoPath.Text = "";
        lblLocalIsoSummary.Text = "尚未选择 ISO";
    }

    /// <summary>选择可选驱动目录（芯片组 / 磁盘控制器 / 网卡 / 无线网卡）。</summary>
    private async Task BrowseDriverDir()
    {
        var dirs = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择驱动目录（可选）",
            AllowMultiple = false,
        });
        var dir = dirs.FirstOrDefault();
        if (dir != null) txtDriverDir.Text = dir.Path.LocalPath;
    }

    /// <summary>导出本机全部第三方驱动到所选目录，供注入精简镜像。</summary>
    private async Task ExportDriversAsync()
    {
        var dirs = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择导出驱动目录",
            AllowMultiple = false,
        });
        var dir = dirs.FirstOrDefault();
        if (dir == null) return;

        string dest = dir.Path.LocalPath;
        txtDriverDir.Text = dest;
        SetBusy(true);
        try
        {
            Log("[驱动导出] 正在导出本机第三方驱动到：" + dest);
            // pnputil /export-driver * 等价于 dism /export-driver 全量导出
            var rc = await RunPnputilAsync($" /export-driver * \"{dest}\"");
            if (rc == 0) Log("[驱动导出] ✓ 本机第三方驱动导出完成");
            else Log($"[驱动导出] [错误] pnputil 退出码 {rc}（需管理员权限）");
        }
        catch (Exception ex)
        {
            Log("[错误] 驱动导出失败：" + ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>枚举本机第三方驱动包（pnputil /enum-drivers），填充驱动列表供勾选导出。</summary>
    private async Task EnumDriversAsync()
    {
        SetBusy(true);
        try
        {
            Log("[驱动] 正在枚举本机第三方驱动包…");
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var gbk = System.Text.Encoding.GetEncoding(936);

            var psi = new ProcessStartInfo
            {
                FileName = "pnputil.exe",
                Arguments = "/enum-drivers",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = gbk,
                StandardErrorEncoding = gbk,
            };
            using var p = Process.Start(psi);
            if (p == null) { Log("[错误] 无法启动 pnputil"); return; }
            var output = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();

            _drivers.Clear();
            var blocks = output.Split(new[] { "\r\n\r\n", "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var block in blocks)
            {
                string? published = null, original = null, provider = null, cls = null, ver = null;
                foreach (var line in block.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int idx = line.IndexOf(':');
                    if (idx <= 0) continue;
                    string key = line[..idx].Trim();
                    string val = line[(idx + 1)..].Trim();
                    switch (key)
                    {
                        case "Published Name": published = val; break;
                        case "Original Name": original = val; break;
                        case "Provider Name": provider = val; break;
                        case "Class Name": cls = val; break;
                        case "Driver Version": ver = val; break;
                    }
                }
                if (!string.IsNullOrWhiteSpace(published))
                    _drivers.Add(new DriverPackage
                    {
                        PublishedName = published!, OriginalName = original ?? "",
                        Provider = provider ?? "", ClassName = cls ?? "", Version = ver ?? "",
                    });
            }

            lstDrivers.Items.Clear();
            foreach (var drv in _drivers)
            {
                var cb = new CheckBox
                {
                    Content = $"{drv.Provider} · {drv.ClassName} · {drv.OriginalName}（{drv.Version}）",
                    IsChecked = true,
                    Margin = new Thickness(0, 2, 0, 2),
                };
                cb.Tag = drv;
                lstDrivers.Items.Add(new ListBoxItem { Content = cb, Padding = new Thickness(2, 1, 2, 1) });
            }
            Log($"[驱动] 共枚举到 {_drivers.Count} 个第三方驱动包，可勾选后导出选定项。");
        }
        catch (Exception ex)
        {
            Log("[错误] 驱动枚举失败：" + ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>导出列表中勾选的驱动包到所选目录（逐个 pnputil /export-driver）。</summary>
    private async Task ExportSelectedDriversAsync()
    {
        var selected = new List<DriverPackage>();
        foreach (var item in lstDrivers.Items)
        {
            if (item is ListBoxItem lbi && lbi.Content is CheckBox cb && cb.Tag is DriverPackage drv && cb.IsChecked == true)
                selected.Add(drv);
        }
        if (selected.Count == 0) { Log("[驱动] 未勾选任何驱动包。"); return; }

        var dirs = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择导出驱动目录",
            AllowMultiple = false,
        });
        var dir = dirs.FirstOrDefault();
        if (dir == null) return;
        string dest = dir.Path.LocalPath;
        txtDriverDir.Text = dest;

        SetBusy(true);
        int ok = 0;
        try
        {
            Log($"[驱动导出] 正在导出选定的 {selected.Count} 个驱动包到：" + dest);
            foreach (var drv in selected)
            {
                var rc = await RunPnputilAsync($" /export-driver {drv.PublishedName} \"{dest}\"");
                if (rc == 0) ok++;
                else Log($"  [警告] 导出失败：{drv.PublishedName}（退出码 {rc}）");
            }
            Log($"[驱动导出] ✓ 选定驱动导出完成：{ok}/{selected.Count} 个成功。");
        }
        catch (Exception ex)
        {
            Log("[错误] 选定驱动导出失败：" + ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>执行 pnputil 命令并返回退出码；输出写入日志。</summary>
    private async Task<int> RunPnputilAsync(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "pnputil.exe",
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi);
        if (p == null) return -1;
        var stdout = await p.StandardOutput.ReadToEndAsync();
        var stderr = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (!string.IsNullOrWhiteSpace(line)) Log("    " + line.Trim());
        if (!string.IsNullOrWhiteSpace(stderr)) Log("    [错误] " + stderr.Trim());
        return p.ExitCode;
    }

    /// <summary>选择无人值守 / 预置文件目录（可选，挂载进 install.wim 提交）。</summary>
    private async Task BrowseCustomizeDir()
    {
        var dirs = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择预置文件目录（可选）",
            AllowMultiple = false,
        });
        var dir = dirs.FirstOrDefault();
        if (dir != null) txtCustomizeDir.Text = dir.Path.LocalPath;
    }

    // ===== 后期任务清单（文件复制 / 命令脚本 / 注册表导入 / 静默安装） =====

    private static string TaskKindText(PostSetupKind k) => k switch
    {
        PostSetupKind.CopyFile => "复制文件",
        PostSetupKind.Command => "命令/脚本",
        PostSetupKind.RegImport => "导入注册表",
        PostSetupKind.Installer => "静默安装",
        _ => k.ToString(),
    };

    private static string TaskTimingText(PostSetupTiming t) =>
        t == PostSetupTiming.Offline ? "离线镜像内" : "进桌面首登";

    private static string TaskDisplayText(PostSetupTask t) =>
        $"{(t.Enabled ? "✓" : "✗")} {t.Name} · {TaskKindText(t.Kind)} · {TaskTimingText(t.Timing)}";

    private void RefreshTaskList()
    {
        lstPostSetup.Items.Clear();
        foreach (var t in _postSetupTasks) lstPostSetup.Items.Add(TaskDisplayText(t));
        if (_selectedTask >= 0 && _selectedTask < _postSetupTasks.Count)
            lstPostSetup.SelectedIndex = _selectedTask;
    }

    private void OnPostSetupSelected()
    {
        _selectedTask = lstPostSetup.SelectedIndex;
        LoadTaskIntoEditor();
    }

    private void LoadTaskIntoEditor()
    {
        _taskEditorSyncing = true;
        try
        {
            if (_selectedTask < 0 || _selectedTask >= _postSetupTasks.Count)
            {
                txtTaskName.Text = "";
                txtTaskSource.Text = "";
                txtTaskTarget.Text = "";
                txtTaskArgs.Text = "";
                chkTaskEnabled.IsChecked = true;
                cmbTaskTiming.SelectedIndex = 1;
                cmbTaskKind.SelectedIndex = 1;
                return;
            }
            var t = _postSetupTasks[_selectedTask];
            txtTaskName.Text = t.Name;
            txtTaskSource.Text = t.SourcePath;
            txtTaskTarget.Text = t.TargetPath;
            txtTaskArgs.Text = t.Arguments;
            chkTaskEnabled.IsChecked = t.Enabled;
            cmbTaskTiming.SelectedIndex = (int)t.Timing;
            cmbTaskKind.SelectedIndex = (int)t.Kind;
        }
        finally
        {
            _taskEditorSyncing = false;
            // 空/非空分支都按当前类型刷新占位符，避免启动时停留通用字段名
            UpdateTaskEditorByKind();
        }
    }

    /// <summary>按后期任务类型联动显隐字段并刷新占位符示例，避免写错路径格式。</summary>
    private void UpdateTaskEditorByKind()
    {
        int kind = cmbTaskKind.SelectedIndex;
        bool showTarget = kind == (int)PostSetupKind.CopyFile || kind == (int)PostSetupKind.Command;
        bool showArgs = kind == (int)PostSetupKind.Command || kind == (int)PostSetupKind.Installer;

        txtTaskTarget.IsVisible = showTarget;
        txtTaskArgs.IsVisible = showArgs;

        txtTaskSource.PlaceholderText = kind switch
        {
            (int)PostSetupKind.CopyFile => "待复制到镜像的源文件（如 start2.bin）",
            (int)PostSetupKind.Command => "脚本 / 可执行文件（.bat/.ps1/.exe）；纯命令行可留空",
            (int)PostSetupKind.RegImport => "待导入的 .reg 文件",
            _ => "待静默安装的安装包（.exe / .msi）",
        };

        txtTaskTarget.PlaceholderText = kind switch
        {
            (int)PostSetupKind.CopyFile =>
                @"镜像内相对路径（相对镜像根），如 Windows\System32\file.dll",
            _ => @"命令行或脚本路径，如 %SystemDrive%\PostSetup\script.bat",
        };

        txtTaskArgs.PlaceholderText = kind == (int)PostSetupKind.Command
            ? "命令附加参数（如 /S）"
            : "静默安装参数（如 /S /qn /norestart）";
    }

    private void SaveTaskFromEditor()
    {
        if (_taskEditorSyncing) return;
        if (_selectedTask < 0 || _selectedTask >= _postSetupTasks.Count) return;
        var t = _postSetupTasks[_selectedTask];
        t.Name = txtTaskName.Text?.Trim() ?? "";
        t.SourcePath = txtTaskSource.Text?.Trim() ?? "";
        t.TargetPath = txtTaskTarget.Text?.Trim() ?? "";
        t.Arguments = txtTaskArgs.Text?.Trim() ?? "";
        t.Enabled = chkTaskEnabled.IsChecked == true;
        t.Timing = (PostSetupTiming)cmbTaskTiming.SelectedIndex;
        t.Kind = (PostSetupKind)cmbTaskKind.SelectedIndex;
        if (_selectedTask < lstPostSetup.Items.Count)
            lstPostSetup.Items[_selectedTask] = TaskDisplayText(t);
    }

    private void AddPostSetupTask()
    {
        var t = new PostSetupTask
        {
            Name = $"任务 {_postSetupTasks.Count + 1}",
            Timing = PostSetupTiming.FirstLogon,
            Kind = PostSetupKind.Command,
        };
        _postSetupTasks.Add(t);
        RefreshTaskList();
        lstPostSetup.SelectedIndex = _postSetupTasks.Count - 1;
    }

    private void DeletePostSetupTask()
    {
        if (_selectedTask < 0 || _selectedTask >= _postSetupTasks.Count) return;
        _postSetupTasks.RemoveAt(_selectedTask);
        _selectedTask = _postSetupTasks.Count > 0 ? Math.Min(_selectedTask, _postSetupTasks.Count - 1) : -1;
        RefreshTaskList();
        LoadTaskIntoEditor();
    }

    private void MovePostSetupTask(int delta)
    {
        if (_selectedTask < 0) return;
        int to = _selectedTask + delta;
        if (to < 0 || to >= _postSetupTasks.Count) return;
        var item = _postSetupTasks[_selectedTask];
        _postSetupTasks.RemoveAt(_selectedTask);
        _postSetupTasks.Insert(to, item);
        _selectedTask = to;
        RefreshTaskList();
    }

    private async Task BrowsePostSetupSource()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择后期任务源文件",
            AllowMultiple = false,
        });
        var f = files.FirstOrDefault();
        if (f != null) txtTaskSource.Text = f.Path.LocalPath;
    }

    /// <summary>选择本地原版 LTSC 镜像 ISO（脚本仅接受 ISO，不支持直接 wim/esd）。</summary>
    private async Task BrowseLtscIso()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择原版 LTSC / IoT LTSC 镜像 ISO",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("ISO 镜像 (*.iso)") { Patterns = new[] { "*.iso" } },
            },
        });
        var file = files.FirstOrDefault();
        if (file != null) txtLtscIso.Text = file.Path.LocalPath;
    }

    /// <summary>从 LTSC 面板采集配置。</summary>
    private LtscConfig CollectLtscConfig()
    {
        return new LtscConfig
        {
            SourceIsoPath = (txtLtscIso.Text ?? "").Trim(),
            Net35 = chkLtscNet35.IsChecked == true,
            Wim2Esd = chkLtscWim2Esd.IsChecked == true,
            AutoStart = chkLtscAutoStart.IsChecked == true,
            LtscFix = chkLtscFix.IsChecked == true,
            NetFx481 = chkLtscNetFx481.IsChecked == true,
            NoSuggApp = chkLtscNoSuggApp.IsChecked == true,
            NoSuggTip = chkLtscNoSuggTip.IsChecked == true,
            NoRestStorage = chkLtscNoRestStorage.IsChecked == true,
            NoGameBar = chkLtscNoGameBar.IsChecked == true,
            OobeBypass = chkLtscOobeBypass.IsChecked == true,
        };
    }

    /// <summary>运行 LTSC 补丁集成管线。</summary>
    private async Task RunLtscAsync()
    {
        var config = CollectLtscConfig();
        if (string.IsNullOrWhiteSpace(config.SourceIsoPath))
        {
            Log("[错误] 请先选择原版 LTSC / IoT LTSC 镜像 ISO");
            return;
        }
        if (!File.Exists(config.SourceIsoPath))
        {
            Log("[错误] 所选镜像文件不存在：" + config.SourceIsoPath);
            return;
        }

        if (!LtscPatcherService.IsRunAsAdmin())
            Log("[提示] 补丁脚本需要管理员权限，请确认本程序已以管理员身份运行");

        SetBusy(true);
        ClearLog();
        string? productDir = null;

        _ltscCts?.Dispose();
        _ltscCts = new CancellationTokenSource();

        try
        {
            string outputRoot = CleanupService.ResolveOutputRoot();
            _ltsc = new LtscPatcherService();
            _ltsc.OnLog += msg => Log(msg);
            productDir = await _ltsc.RunAsync(config, outputRoot, _ltscCts.Token);
            Log("✓ LTSC 补丁集成流程结束，成品 ISO 见脚本输出目录。");
        }
        catch (OperationCanceledException)
        {
            Log("[已取消] 补丁流程已终止");
        }
        catch (Exception ex)
        {
            Log($"[错误] {ex.Message}");
        }
        finally
        {
            SetBusy(false);
            _ltsc = null;
        }

        if (!string.IsNullOrWhiteSpace(productDir) && Directory.Exists(productDir))
        {
            bool open = await ConfirmAsync("制作完成", "是否打开成品 ISO 所在位置？");
            if (open) OpenDirectory(productDir);
        }
    }

    /// <summary>制作期间锁定模式切换/清理/开始按钮，保留配置区可上下滚动，「取消」按钮保持可点；结束后恢复。</summary>
    private void SetBusy(bool busy)
    {
        _busy = busy;
        CanResize = !busy;
        bool unlocked = !busy;

        // 面板保持启用，保证制作过程中可上下滚动；仅禁用清理与开始按钮，取消按钮在忙碌时可用
        panelOnline.IsEnabled = true;
        panelLtsc.IsEnabled = true;
        panelSysInstall.IsEnabled = true;
        btnCleanTemp.IsEnabled = unlocked;
        btnCleanCache.IsEnabled = unlocked;
        btnStart.IsEnabled = unlocked;
        btnCancel.IsEnabled = busy;
    }

    // ===== 系统安装标签页 =====

    /// <summary>刷新引导分区 / 系统分区下拉（引导：FAT32/ESP≥80MB；系统：NTFS）。</summary>
    private async void RefreshPartitions()
    {
        var vols = await Task.Run(() => SysInstallService.EnumerateVolumes());
        _sysVolumes.Clear();
        _sysVolumes.AddRange(vols);

        cboBoot.Items.Clear();
        cboSys.Items.Clear();
        foreach (var v in SysInstallService.BootCandidates(_sysVolumes))
            cboBoot.Items.Add(new ComboBoxItem { Content = v.DisplayText, Tag = v });
        foreach (var v in SysInstallService.SysCandidates(_sysVolumes))
            cboSys.Items.Add(new ComboBoxItem { Content = v.DisplayText, Tag = v });

        SetSysStatus($"已枚举 {_sysVolumes.Count} 个分区：引导候选 {cboBoot.Items.Count}，系统候选 {cboSys.Items.Count}。");
    }

    /// <summary>选择系统镜像并识别版本索引（iso 自动装载定位 install.wim/esd）。</summary>
    private async Task PickSysImageAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择系统镜像（wim / esd / iso）",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("系统镜像 (*.wim;*.esd;*.iso)") { Patterns = new[] { "*.wim", "*.esd", "*.iso" } },
            },
        });
        var file = files.FirstOrDefault();
        if (file == null) return;

        _sysInstallImage = file.Path.LocalPath;
        txtSysImage.Text = _sysInstallImage;
        lblSysMount.Text = "正在识别镜像…";
        SetSysStatus("正在识别镜像与版本索引…");

        var resolved = await Task.Run(() => SysInstallService.ResolveInstallImage(_sysInstallImage, Log));
        _resolvedInstallImage = resolved;
        cboIndex.Items.Clear();
        _sysIndexes.Clear();

        if (string.IsNullOrEmpty(resolved))
        {
            lblSysMount.Text = "未能定位 install.wim / install.esd。";
            SetSysStatus("镜像识别失败，请检查镜像完整性。");
            return;
        }

        var indexes = await Task.Run(() => SysInstallService.ReadIndexes(resolved));
        _sysIndexes.AddRange(indexes);
        foreach (var ix in indexes)
            cboIndex.Items.Add(new ComboBoxItem { Content = ix.Display, Tag = ix });
        if (cboIndex.Items.Count > 0) cboIndex.SelectedIndex = 0;

        lblSysMount.Text = indexes.Count > 0 ? $"已识别 {indexes.Count} 个版本。" : "镜像可读取，但未解析到版本索引。";
        SetSysStatus($"镜像已就绪：{Path.GetFileName(resolved)}。");
    }

    /// <summary>清除已选镜像与索引。</summary>
    private void ClearSysImage()
    {
        _sysInstallImage = null;
        _resolvedInstallImage = null;
        txtSysImage.Text = "";
        lblSysMount.Text = "";
        cboIndex.Items.Clear();
        _sysIndexes.Clear();
        SetSysStatus("已清除镜像。");
    }

    /// <summary>浏览 .NET 3.5 安装源（cab）。</summary>
    private async Task BrowseNetSrcAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 .NET 3.5 安装源 cab（可选）",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("安装源 (*.cab)") { Patterns = new[] { "*.cab" } },
            },
        });
        var file = files.FirstOrDefault();
        if (file == null) return;
        txtNetSrc.Text = file.Path.LocalPath;
    }

    /// <summary>无人值守下拉变化：选“浏览自定义文件…”时弹文件选择。</summary>
    private void OnUnattendChanged()
    {
        if (SelectedUnattendText() == "浏览自定义文件…")
            _ = BrowseUnattendFileAsync();
    }

    private async Task BrowseUnattendFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择自定义无人值守 xml",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("无人值守 (*.xml)") { Patterns = new[] { "*.xml" } },
            },
        });
        var file = files.FirstOrDefault();
        if (file == null) return;
        _unattendFile = file.Path.LocalPath;
    }

    private string SelectedUnattendText() =>
        cboUnattend.SelectedItem is ComboBoxItem ci ? ci.Content?.ToString() ?? "不使用（默认）" : "不使用（默认）";

    /// <summary>收集并校验当前安装计划；不合法时返回 null 并给出状态提示。</summary>
    private SysInstallPlan? BuildPlan()
    {
        var bootItem = cboBoot.SelectedItem as ComboBoxItem;
        var sysItem = cboSys.SelectedItem as ComboBoxItem;
        var idxItem = cboIndex.SelectedItem as ComboBoxItem;

        if (string.IsNullOrEmpty(_resolvedInstallImage)) { SetSysStatus("请先选择系统镜像。"); return null; }
        if (bootItem?.Tag is not SysVolume boot) { SetSysStatus("请选择引导分区。"); return null; }
        if (sysItem?.Tag is not SysVolume sys) { SetSysStatus("请选择系统分区（NTFS，将被格式化覆盖）。"); return null; }

        int index = idxItem?.Tag is SysImageIndex ix ? ix.Idx : 1;
        return new SysInstallPlan
        {
            ImagePath = _sysInstallImage ?? "",
            InstallImage = _resolvedInstallImage,
            Index = index,
            SysVolume = sys,
            BootVolume = boot,
            NetSrc = txtNetSrc.Text?.Trim() ?? "",
            UnattendChoice = SelectedUnattendText(),
            UnattendFile = _unattendFile ?? "",
            IsoMounted = string.Equals(Path.GetExtension(_sysInstallImage ?? ""), ".iso", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>开始安装系统：高危二次确认后顺序执行应用镜像 → 引导 → .NET 3.5 → 无人值守。</summary>
    private async Task InstallSystemAsync()
    {
        if (_sysBusy) return;
        var plan = BuildPlan();
        if (plan == null) return;

        bool confirmed = await ConfirmAsync("确认安装系统",
            $"即将把镜像索引 {plan.Index} 部署到 {plan.SysVolume!.DriveColon}，引导写入 {plan.BootVolume!.DriveColon}。\n" +
            "目标分区将被格式化覆盖，请确认已备份数据！是否继续？");
        if (!confirmed) return;

        _sysBusy = true;
        _sysCts = new CancellationTokenSource();
        SetBusy(true);
        btnSysInstall.IsEnabled = false;
        SetSysStatus("正在安装系统…");
        Log("[系统安装] 开始部署。");

        try
        {
            var (ok, msg) = await Task.Run(() => SysInstallService.InstallAsync(plan, Log, _sysCts.Token));
            SetSysStatus(ok ? "✓ " + msg : "✗ " + msg);
            Log(ok ? $"[系统安装] {msg}" : $"[系统安装] 失败：{msg}");
        }
        catch (OperationCanceledException)
        {
            SetSysStatus("已取消。");
            Log("[系统安装] 已被用户取消。");
        }
        catch (Exception ex)
        {
            SetSysStatus("✗ 安装异常：" + ex.Message);
            Log($"[系统安装] 异常：{ex.Message}");
        }
        finally
        {
            _sysBusy = false;
            SetBusy(false);
            btnSysInstall.IsEnabled = true;
            _sysCts?.Dispose();
            _sysCts = null;
        }
    }

    /// <summary>单独修复引导（bcdboot 系统分区\Windows → 引导分区）。</summary>
    private async Task RepairBootAsync()
    {
        if (_sysBusy) return;
        var bootItem = cboBoot.SelectedItem as ComboBoxItem;
        var sysItem = cboSys.SelectedItem as ComboBoxItem;
        if (bootItem?.Tag is not SysVolume boot) { SetSysStatus("请选择引导分区。"); return; }
        if (sysItem?.Tag is not SysVolume sys) { SetSysStatus("请选择系统分区。"); return; }

        bool confirmed = await ConfirmAsync("修复引导", $"将为 {sys.DriveColon}\\Windows 写入引导到 {boot.DriveColon}。是否继续？");
        if (!confirmed) return;

        _sysBusy = true;
        SetBusy(true);
        SetSysStatus("正在修复引导…");
        try
        {
            var (ok, msg) = await Task.Run(() =>
                SysInstallService.RepairBootAsync(new SysInstallPlan { SysVolume = sys, BootVolume = boot }, Log, CancellationToken.None));
            SetSysStatus(ok ? "✓ " + msg : "✗ " + msg);
        }
        catch (Exception ex)
        {
            SetSysStatus("✗ " + ex.Message);
            Log($"[引导修复] 异常：{ex.Message}");
        }
        finally
        {
            _sysBusy = false;
            SetBusy(false);
        }
    }

    private void SetSysStatus(string text) => lblSysStatus.Text = text;

    // ===== 清理功能 =====

    /// <summary>清理下载缓存：清空 Output\Work\uup 下的下载集与缓存。</summary>
    private async Task CleanupCacheAsync()
    {
        try
        {
            string root = CleanupService.ResolveOutputRoot();
            var report = await Task.Run(() => CleanupService.CleanDownloadCache(root));
            Log($"[清理] 下载缓存：删除 {report.DeletedFiles} 项，释放 {report.FreedBytes / 1024.0 / 1024.0:0.0} MB");
            if (report.Failed.Count > 0)
                Log($"  [警告] {report.Failed.Count} 项未能删除：{string.Join("；", report.Failed)}");
            else
                Log("  ✓ 下载缓存清理完成");
        }
        catch (Exception ex)
        {
            Log($"[错误] 清理下载缓存失败: {ex.Message}");
        }
    }

    /// <summary>执行转换器自带的临时目录/挂载残留清理脚本（自动应答交互提示）。</summary>
    private async Task CleanupTempScriptAsync()
    {
        try
        {
            string root = CleanupService.ResolveOutputRoot();
            Log("[清理] 执行临时挂载/残留目录清理脚本...");
            var report = await Task.Run(() => CleanupService.RunCleanupScript(root, Log));
            if (report.Failed.Count > 0)
                Log($"  [警告] {report.Failed.Count} 项未能删除：{string.Join("；", report.Failed)}");
            else
                Log("  ✓ 临时文件清理完成");
        }
        catch (Exception ex)
        {
            Log($"[错误] 清理临时文件失败: {ex.Message}");
        }
    }

    // ===== 完成提示与资源管理器打开 =====

    /// <summary>是/否模态确认框；「是」返回 true，「否」/关闭返回 false。</summary>
    private async Task<bool> ConfirmAsync(string title, string message)
    {
        var win = new Window
        {
            Title = title,
            Width = 380,
            Height = 160,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF6, 0xF8)),
            FontFamily = new FontFamily("微软雅黑"),
        };

        var panel = new StackPanel { Margin = new Thickness(16, 16, 16, 14), Spacing = 14 };
        var msg = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        var yes = new Button { Content = "是", Padding = new Thickness(16, 6) };
        var no = new Button { Content = "否", Padding = new Thickness(16, 6) };
        yes.Click += (_, _) => win.Close(true);
        no.Click += (_, _) => win.Close(false);
        buttons.Children.Add(yes);
        buttons.Children.Add(no);
        panel.Children.Add(msg);
        panel.Children.Add(buttons);
        win.Content = panel;

        return await win.ShowDialog<bool>(this);
    }

    /// <summary>用资源管理器选中并定位指定文件。</summary>
    private static void OpenInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex.Message);
        }
    }

    /// <summary>用资源管理器打开指定目录。</summary>
    private static void OpenDirectory(string dir)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\""));
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex.Message);
        }
    }

    /// <summary>用默认浏览器打开 URL。</summary>
    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex.Message);
        }
    }

    // ===== 商店 APP 列表 =====

    private void LoadStoreApps()
    {
        // (id, 名称, 是否关键, 所属档位, 默认勾选)
        // 档位：1=商店+Defender+WinGet；2=+照片/相机/记事本/画图；3=+终端/邮件/Clipchamp；4=+媒体及其他
        var apps = new (string id, string name, bool critical, int level, bool defaultOn)[]
        {
            ("Microsoft.DesktopAppInstaller", "应用安装程序 (WinGet)", true, 1, true),
            ("Microsoft.SecHealthUI", "Windows 安全中心 (Defender)", true, 1, true),
            ("Microsoft.WindowsStore", "应用商店", false, 1, true),
            ("Microsoft.StorePurchaseApp", "商店购买应用", false, 1, false),
            ("Microsoft.Windows.Photos", "照片", false, 2, true),
            ("Microsoft.WindowsCamera", "相机", false, 2, true),
            ("Microsoft.WindowsNotepad", "记事本", false, 2, true),
            ("Microsoft.Paint", "画图", false, 2, true),
            ("Microsoft.WindowsTerminal", "终端", false, 3, true),
            ("MicrosoftWindows.Client.WebExperience", "小组件 (Widgets)", false, 3, false),
            ("microsoft.windowscommunicationsapps", "邮件和日历", false, 3, false),
            ("Clipchamp.Clipchamp", "Clipchamp", false, 3, false),
            ("Microsoft.ZuneMusic", "Groove 音乐", false, 4, false),
            ("Microsoft.ZuneVideo", "电影和电视", false, 4, false),
            ("Microsoft.WindowsSoundRecorder", "录音机", false, 4, true),
            ("Microsoft.WindowsCalculator", "计算器", false, 4, true),
            ("Microsoft.WindowsAlarms", "闹钟和时钟", false, 4, false),
            ("Microsoft.WindowsMaps", "地图", false, 4, false),
            ("Microsoft.MicrosoftStickyNotes", "便笺", false, 4, false),
            ("Microsoft.ScreenSketch", "截图和草图", false, 4, true),
            ("Microsoft.People", "联系人", false, 4, false),
            ("Microsoft.YourPhone", "手机连接", false, 4, false),
            ("Microsoft.OutlookForWindows", "Outlook (新)", false, 4, false),
            ("MicrosoftTeams", "Teams", false, 4, false),
            ("Microsoft.XboxGameOverlay", "Xbox Game Bar", false, 4, false),
            ("Microsoft.GamingApp", "Xbox", false, 4, false),
            ("Microsoft.MicrosoftSolitaireCollection", "Solitaire", false, 4, false),
            ("Microsoft.BingNews", "资讯", false, 4, false),
            ("Microsoft.BingWeather", "天气", false, 4, false),
            ("Microsoft.BingSearch", "搜索", false, 4, false),
            ("Microsoft.MicrosoftOfficeHub", "Office 中心", false, 4, false),
            ("Microsoft.WindowsFeedbackHub", "反馈中心", false, 4, false),
            ("Microsoft.GetHelp", "获取帮助", false, 4, false),
            ("Microsoft.Getstarted", "提示", false, 4, false),
            ("Microsoft.Todos", "Microsoft To Do", false, 4, false),
            ("MicrosoftCorporationII.QuickAssist", "快速助手", false, 4, false),
            ("Microsoft.Windows.CrossDevice", "手机连接配套", false, 4, false),
            ("Microsoft.SkypeApp", "Skype", false, 4, false),
            ("MicrosoftCorporationII.MicrosoftFamily", "家庭安全组", false, 4, false),
            ("Microsoft.MixedReality.Portal", "混合现实门户", false, 4, false),
            ("Microsoft.OfficePushNotificationUtility", "Office 推广推送", false, 4, false),
            ("Microsoft.Windows.DevHome", "Dev Home", false, 4, false),
            ("Microsoft.PowerAutomateDesktop", "Power Automate", false, 4, false),
            ("Microsoft.Microsoft3DViewer", "3D 查看器", false, 4, false),
            ("Microsoft.Office.OneNote", "OneNote", false, 4, false),
            ("Microsoft.Copilot", "Copilot 应用", false, 4, false),
            ("Microsoft.Windows.Copilot", "Windows Copilot", false, 4, false),
            ("Microsoft.549981C3F5F10", "Copilot 任务栏组件", false, 4, false),
        };

        lstApps.Items.Clear();
        _appLevels.Clear();

        foreach (var (id, name, critical, level, defaultOn) in apps)
        {
            _appLevels[id] = level;
            var option = new StoreAppOption { Id = id, Name = name, IsCritical = critical };
            var check = new CheckBox
            {
                Content = name,
                IsChecked = critical || defaultOn,
                Tag = option,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
            lstApps.Items.Add(new ListBoxItem { Content = check, Padding = new Avalonia.Thickness(6, 3) });
        }

        // 按默认档位（1）一次性收敛勾选，保证档位与列表严格一致
        ApplyAppsLevel();
    }

    /// <summary>
    /// 按 AppsLevel 档位严格驱动商店勾选：
    /// 0=全部保留；1=商店+Defender+WinGet；2/3/4 逐级追加对应应用。关键应用始终保留。
    /// </summary>
    private void ApplyAppsLevel()
    {
        if (lstApps == null) return;
        int level = cmbAppsLevel.SelectedIndex;
        if (level < 0) level = 1;

        foreach (var item in lstApps.Items)
        {
            if (item is not ListBoxItem lbi || lbi.Content is not CheckBox cb || cb.Tag is not StoreAppOption app)
                continue;

            int appLevel = _appLevels.TryGetValue(app.Id, out var lv) ? lv : 4;
            bool on = level == 0 || appLevel <= level;
            cb.IsChecked = on;
        }
    }

    // 使用自定义 APP 清单时默认勾选的应用（应用安装程序/计算器/记事本/相机/画图/终端/截图和草图/照片/录音机）
    private static readonly HashSet<string> _customListDefaults = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.DesktopAppInstaller",
        "Microsoft.WindowsCalculator",
        "Microsoft.WindowsNotepad",
        "Microsoft.WindowsCamera",
        "Microsoft.Paint",
        "Microsoft.WindowsTerminal",
        "Microsoft.ScreenSketch",
        "Microsoft.Windows.Photos",
        "Microsoft.WindowsSoundRecorder",
    };

    /// <summary>
    /// 应用集成联动：
    /// SkipApps=1 → 不安装应用，列表/档位禁用；
    /// SkipApps=0 且 CustomList=0 → AppsLevel 档位生效；
    /// SkipApps=0 且 CustomList=1 → 优先 CustomAppsList.txt，清单内默认勾选 9 项。
    /// </summary>
    private void RefreshAppMode()
    {
        bool skipApps = chkSkipApps.IsChecked == true;

        // 联动：勾选「不集成商店应用」→ 置灰「使用自定义 APP 清单」并强制未选中；
        // 取消勾选 → 启用清单，保持未选中。
        chkCustomList.IsEnabled = !skipApps;
        if (skipApps)
        {
            if (chkCustomList.IsChecked == true) chkCustomList.IsChecked = false;
            cmbAppsLevel.IsEnabled = false;
            lstApps.IsEnabled = false;
            return;
        }

        bool customList = chkCustomList.IsChecked == true;
        cmbAppsLevel.IsEnabled = !customList;
        lstApps.IsEnabled = true;

        if (customList) ApplyCustomListDefaults();
        else ApplyAppsLevel();
    }

    /// <summary>自定义清单模式：保留关键应用与默认 9 项，其余取消勾选。</summary>
    private void ApplyCustomListDefaults()
    {
        foreach (var item in lstApps.Items)
        {
            if (item is not ListBoxItem lbi || lbi.Content is not CheckBox cb || cb.Tag is not StoreAppOption app)
                continue;
            cb.IsChecked = app.IsCritical || _customListDefaults.Contains(app.Id);
        }
    }

    /// <summary>把当前界面配置持久化到 settings.json（含商店应用勾选）。</summary>
    private void SaveSettings(BuildConfig config)
    {
        var dto = new AppSettingsDto
        {
            IncludeCoreCountry = chkCoreCountry.IsChecked == true,
            IncludeProfessional = chkProfessional.IsChecked == true,
            IncludeEnterprise = chkEnterprise.IsChecked == true,
            IncludeWorkstation = chkWorkstation.IsChecked == true,
            IncludeIoTEnterprise = chkIoTEnterprise.IsChecked == true,

            ResetBase = config.ResetBase,
            LCUwinre = config.LCUwinre,
            UpdtBootFiles = config.UpdtBootFiles,
            SkipEdge = config.SkipEdge,
            SkipApps = config.SkipApps,
            CustomList = config.CustomList,
            NetFx3 = config.NetFx3,
            wim2esd = config.wim2esd,
            Compact = config.Compact,
            AppsLevel = config.AppsLevel,

            RemoveOneDrive = config.RemoveOneDrive,
            RemoveCortana = config.RemoveCortana,
            RemoveWidgets = config.RemoveWidgets,
            RemoveTeams = config.RemoveTeams,
            RemoveFeedbackHub = config.RemoveFeedbackHub,
            DisableTelemetry = config.DisableTelemetry,
            DisableBackgroundApps = config.DisableBackgroundApps,
            RemoveOptionalFoD = config.RemoveOptionalFoD,
            RemoveOptionalPackages = config.RemoveOptionalPackages,
            RemoveXboxApp = config.RemoveXboxApp,
            RemoveXboxIdentity = config.RemoveXboxIdentity,
            RemoveXboxNetwork = config.RemoveXboxNetwork,
            DisableErrorReporting = config.DisableErrorReporting,
            DisableRetailDemo = config.DisableRetailDemo,
            DisableMapsService = config.DisableMapsService,
            DisableMailSync = config.DisableMailSync,
            DisableAdvertising = config.DisableAdvertising,
            DisableCloudSearch = config.DisableCloudSearch,
            RemoveSmartScreen = config.RemoveSmartScreen,
            RemoveDefender = config.RemoveDefender,
            DisableReservedStorage = config.DisableReservedStorage,
            DisableDeviceEncryption = config.DisableDeviceEncryption,
            DisableFastStartup = config.DisableFastStartup,
            DisableNotifications = config.DisableNotifications,
            DisableGameBar = config.DisableGameBar,
            DisableDeliveryOptimization = config.DisableDeliveryOptimization,
            DisableSystemRestore = config.DisableSystemRestore,
            DisableTextSuggestions = config.DisableTextSuggestions,
            DisableUpdateDrivers = config.DisableUpdateDrivers,
            DisableMrtThroughWua = config.DisableMrtThroughWua,
            DisableUpdateRebootNotifications = config.DisableUpdateRebootNotifications,
            UacInstallerDetectionOff = config.UacInstallerDetectionOff,
            UacPromptUserSecureDesktop = config.UacPromptUserSecureDesktop,
            UacPromptAdminElevate = config.UacPromptAdminElevate,
            DisableRemoteRegistry = config.DisableRemoteRegistry,
            DisableDiagnosticPolicy = config.DisableDiagnosticPolicy,
            DisableHomeGroup = config.DisableHomeGroup,
            DisableDefaultShares = config.DisableDefaultShares,
            DisableSmb1 = config.DisableSmb1,
            EnableGpuScheduling = config.EnableGpuScheduling,
            EnableBypassNro = config.EnableBypassNro,
            EnableStorageSense = config.EnableStorageSense,
            RestartAppsOff = config.RestartAppsOff,
            DisableRemoteAssistance = config.DisableRemoteAssistance,
            DisableCompatAssistant = config.DisableCompatAssistant,
            TaskbarSearchIcon = config.TaskbarSearchIcon,
            SearchEnhanced = config.SearchEnhanced,
            StartMenuSuggestionsOff = config.StartMenuSuggestionsOff,
            LockScreenSpotlightOff = config.LockScreenSpotlightOff,
            TipsSuggestionsOff = config.TipsSuggestionsOff,
            HighlightNewAppsOff = config.HighlightNewAppsOff,
            AutoInstallRecommendedOff = config.AutoInstallRecommendedOff,
            StorePromotionOff = config.StorePromotionOff,
            ExplorerOpenToPc = config.ExplorerOpenToPc,
            ShowFileExtensions = config.ShowFileExtensions,
            ShowHiddenFiles = config.ShowHiddenFiles,
            AutoPlayOff = config.AutoPlayOff,
            QuickAccessFrequentOff = config.QuickAccessFrequentOff,
            QuickAccessRecentOff = config.QuickAccessRecentOff,
            ClassicContextMenu = config.ClassicContextMenu,
            ExplorerSeparateProcess = config.ExplorerSeparateProcess,
            ExplorerFullPath = config.ExplorerFullPath,
            HideTaskViewButton = config.HideTaskViewButton,
            NotificationCenterOff = config.NotificationCenterOff,
            TaskbarCombineFull = config.TaskbarCombineFull,
            HidePeopleBand = config.HidePeopleBand,
            TaskbarClockSeconds = config.TaskbarClockSeconds,
            ShowThisPcIcon = config.ShowThisPcIcon,
            ShowRecycleBinIcon = config.ShowRecycleBinIcon,
            ShowUserFolderIcon = config.ShowUserFolderIcon,
            ShowNetworkIcon = config.ShowNetworkIcon,
            ShowControlPanelIcon = config.ShowControlPanelIcon,
            ShowLibraryIcon = config.ShowLibraryIcon,
            StartMenuMorePinned = config.StartMenuMorePinned,
            StartMenuFrequentAppsOff = config.StartMenuFrequentAppsOff,
            ExplorerCompactView = config.ExplorerCompactView,
            ExplorerCheckboxesOff = config.ExplorerCheckboxesOff,
            ExplorerFileSizeInfoTip = config.ExplorerFileSizeInfoTip,
            ExplorerStatusBar = config.ExplorerStatusBar,
            TaskbarAlignLeft = config.TaskbarAlignLeft,
            ShowTaskbarDesktopButton = config.ShowTaskbarDesktopButton,
            ShowAccentTitleBars = config.ShowAccentTitleBars,

            CleanEventLogs = config.CleanEventLogs,
            CleanShaderCache = config.CleanShaderCache,
            CleanDefenderTemp = config.CleanDefenderTemp,
            CleanUpdateCache = config.CleanUpdateCache,
            CleanIsoRedundantDirs = config.CleanIsoRedundantDirs,

            UnattendAccount = config.UnattendAccount,
            TimeZone = config.TimeZone,
            SkipOobe = config.SkipOobe,
            BypassHwChecks = config.BypassHwChecks,
            EnableRdp = config.EnableRdp,
            EnableAdminAccount = config.EnableAdminAccount,
            CreateStandardAdminAccount = config.CreateStandardAdminAccount,
            HidePrivacy = config.HidePrivacy,

            DriverSourceDir = config.DriverSourceDir,
            CustomizeDir = config.CustomizeDir,
            PostSetupTasks = config.PostSetupTasks,
            LocalScriptPath = _useLocalScript ? txtLocalScript.Text : null,
            LocalIsoPath = _useLocalIso ? txtLocalIsoPath.Text : null,
        };

        foreach (var app in config.StoreApps)
            dto.StoreApps[app.Id] = app.Enabled;

        AppSettingsStore.Save(dto);
    }

    /// <summary>启动时从 settings.json 回填界面配置；无保存记录则保留默认。</summary>
    private void RestoreSettings()
    {
        var dto = AppSettingsStore.Load();
        if (dto == null) { RefreshAppMode(); return; }

        // 版本勾选
        chkCoreCountry.IsChecked = dto.IncludeCoreCountry;
        chkProfessional.IsChecked = dto.IncludeProfessional;
        chkEnterprise.IsChecked = dto.IncludeEnterprise;
        chkWorkstation.IsChecked = dto.IncludeWorkstation;
        chkIoTEnterprise.IsChecked = dto.IncludeIoTEnterprise;

        // 高级选项
        chkResetBase.IsChecked = dto.ResetBase;
        chkLCUwinre.IsChecked = dto.LCUwinre;
        chkUpdtBootFiles.IsChecked = dto.UpdtBootFiles;
        chkSkipEdge.IsChecked = dto.SkipEdge;
        chkSkipApps.IsChecked = dto.SkipApps;
        chkCustomList.IsChecked = dto.CustomList;
        chkNetFx3.IsChecked = dto.NetFx3;
        chkwim2esd.IsChecked = dto.wim2esd;
        chkCompact.IsChecked = dto.Compact;
        if (dto.AppsLevel is >= 0 and <= 4) cmbAppsLevel.SelectedIndex = dto.AppsLevel;

        // 组件精简
        chkRemoveOneDrive.IsChecked = dto.RemoveOneDrive;
        chkRemoveCortana.IsChecked = dto.RemoveCortana;
        chkRemoveWidgets.IsChecked = dto.RemoveWidgets;
        chkRemoveTeams.IsChecked = dto.RemoveTeams;
        chkRemoveFeedbackHub.IsChecked = dto.RemoveFeedbackHub;
        chkDisableTelemetry.IsChecked = dto.DisableTelemetry;
        chkDisableBackgroundApps.IsChecked = dto.DisableBackgroundApps;
        chkRemoveOptionalFoD.IsChecked = dto.RemoveOptionalFoD;
        chkRemoveOptionalPackages.IsChecked = dto.RemoveOptionalPackages;
        chkRemoveXboxApp.IsChecked = dto.RemoveXboxApp;
        chkRemoveXboxIdentity.IsChecked = dto.RemoveXboxIdentity;
        chkRemoveXboxNetwork.IsChecked = dto.RemoveXboxNetwork;
        chkDisableErrorReporting.IsChecked = dto.DisableErrorReporting;
        chkDisableRetailDemo.IsChecked = dto.DisableRetailDemo;
        chkDisableMapsService.IsChecked = dto.DisableMapsService;
        chkDisableMailSync.IsChecked = dto.DisableMailSync;
        chkDisableAdvertising.IsChecked = dto.DisableAdvertising;
        chkDisableCloudSearch.IsChecked = dto.DisableCloudSearch;
        chkRemoveSmartScreen.IsChecked = dto.RemoveSmartScreen;
        chkRemoveDefender.IsChecked = dto.RemoveDefender;
        chkDisableReservedStorage.IsChecked = dto.DisableReservedStorage;
        chkDisableDeviceEncryption.IsChecked = dto.DisableDeviceEncryption;
        chkDisableFastStartup.IsChecked = dto.DisableFastStartup;
        chkDisableNotifications.IsChecked = dto.DisableNotifications;
        chkDisableGameBar.IsChecked = dto.DisableGameBar;
        chkDisableDeliveryOptimization.IsChecked = dto.DisableDeliveryOptimization;
        chkDisableSystemRestore.IsChecked = dto.DisableSystemRestore;
        chkDisableTextSuggestions.IsChecked = dto.DisableTextSuggestions;
        chkDisableUpdateDrivers.IsChecked = dto.DisableUpdateDrivers;
        chkDisableMrtThroughWua.IsChecked = dto.DisableMrtThroughWua;
        chkDisableUpdateRebootNotifications.IsChecked = dto.DisableUpdateRebootNotifications;
        chkUacInstallerDetectionOff.IsChecked = dto.UacInstallerDetectionOff;
        chkUacPromptUserSecureDesktop.IsChecked = dto.UacPromptUserSecureDesktop;
        chkUacPromptAdminElevate.IsChecked = dto.UacPromptAdminElevate;
        chkDisableRemoteRegistry.IsChecked = dto.DisableRemoteRegistry;
        chkDisableDiagnosticPolicy.IsChecked = dto.DisableDiagnosticPolicy;
        chkDisableHomeGroup.IsChecked = dto.DisableHomeGroup;
        chkDisableDefaultShares.IsChecked = dto.DisableDefaultShares;
        chkDisableSmb1.IsChecked = dto.DisableSmb1;
        chkEnableGpuScheduling.IsChecked = dto.EnableGpuScheduling;
        chkEnableBypassNro.IsChecked = dto.EnableBypassNro;
        chkEnableStorageSense.IsChecked = dto.EnableStorageSense;
        chkRestartAppsOff.IsChecked = dto.RestartAppsOff;
        chkDisableRemoteAssistance.IsChecked = dto.DisableRemoteAssistance;
        chkDisableCompatAssistant.IsChecked = dto.DisableCompatAssistant;
        chkTaskbarSearchIcon.IsChecked = dto.TaskbarSearchIcon;
        chkSearchEnhanced.IsChecked = dto.SearchEnhanced;
        chkStartMenuSuggestionsOff.IsChecked = dto.StartMenuSuggestionsOff;
        chkLockScreenSpotlightOff.IsChecked = dto.LockScreenSpotlightOff;
        chkTipsSuggestionsOff.IsChecked = dto.TipsSuggestionsOff;
        chkHighlightNewAppsOff.IsChecked = dto.HighlightNewAppsOff;
        chkAutoInstallRecommendedOff.IsChecked = dto.AutoInstallRecommendedOff;
        chkStorePromotionOff.IsChecked = dto.StorePromotionOff;
        chkExplorerOpenToPc.IsChecked = dto.ExplorerOpenToPc;
        chkShowFileExtensions.IsChecked = dto.ShowFileExtensions;
        chkShowHiddenFiles.IsChecked = dto.ShowHiddenFiles;
        chkAutoPlayOff.IsChecked = dto.AutoPlayOff;
        chkQuickAccessFrequentOff.IsChecked = dto.QuickAccessFrequentOff;
        chkQuickAccessRecentOff.IsChecked = dto.QuickAccessRecentOff;
        chkClassicContextMenu.IsChecked = dto.ClassicContextMenu;
        chkExplorerSeparateProcess.IsChecked = dto.ExplorerSeparateProcess;
        chkExplorerFullPath.IsChecked = dto.ExplorerFullPath;
        chkHideTaskViewButton.IsChecked = dto.HideTaskViewButton;
        chkNotificationCenterOff.IsChecked = dto.NotificationCenterOff;
        chkTaskbarCombineFull.IsChecked = dto.TaskbarCombineFull;
        chkHidePeopleBand.IsChecked = dto.HidePeopleBand;
        chkTaskbarClockSeconds.IsChecked = dto.TaskbarClockSeconds;
        chkShowThisPcIcon.IsChecked = dto.ShowThisPcIcon;
        chkShowRecycleBinIcon.IsChecked = dto.ShowRecycleBinIcon;
        chkShowUserFolderIcon.IsChecked = dto.ShowUserFolderIcon;
        chkShowNetworkIcon.IsChecked = dto.ShowNetworkIcon;
        chkShowControlPanelIcon.IsChecked = dto.ShowControlPanelIcon;
        chkShowLibraryIcon.IsChecked = dto.ShowLibraryIcon;
        chkStartMenuMorePinned.IsChecked = dto.StartMenuMorePinned;
        chkStartMenuFrequentAppsOff.IsChecked = dto.StartMenuFrequentAppsOff;
        chkExplorerCompactView.IsChecked = dto.ExplorerCompactView;
        chkExplorerCheckboxesOff.IsChecked = dto.ExplorerCheckboxesOff;
        chkExplorerFileSizeInfoTip.IsChecked = dto.ExplorerFileSizeInfoTip;
        chkExplorerStatusBar.IsChecked = dto.ExplorerStatusBar;
        chkTaskbarAlignLeft.IsChecked = dto.TaskbarAlignLeft;
        chkShowTaskbarDesktopButton.IsChecked = dto.ShowTaskbarDesktopButton;
        chkShowAccentTitleBars.IsChecked = dto.ShowAccentTitleBars;

        // 垃圾清理
        chkCleanEventLogs.IsChecked = dto.CleanEventLogs;
        chkCleanShaderCache.IsChecked = dto.CleanShaderCache;
        chkCleanDefenderTemp.IsChecked = dto.CleanDefenderTemp;
        chkCleanUpdateCache.IsChecked = dto.CleanUpdateCache;
        chkCleanIsoRedundant.IsChecked = dto.CleanIsoRedundantDirs;

        // 无人值守
        txtUnattendAccount.Text = dto.UnattendAccount;
        txtTimeZone.Text = dto.TimeZone;
        chkSkipOobe.IsChecked = dto.SkipOobe;
        chkBypassHwChecks.IsChecked = dto.BypassHwChecks;
        chkEnableRdp.IsChecked = dto.EnableRdp;
        chkEnableAdminAccount.IsChecked = dto.EnableAdminAccount;
        chkCreateStandardAdminAccount.IsChecked = dto.CreateStandardAdminAccount;
        chkHidePrivacy.IsChecked = dto.HidePrivacy;

        // 目录
        txtDriverDir.Text = dto.DriverSourceDir ?? "";
        txtCustomizeDir.Text = dto.CustomizeDir ?? "";

        // 后期任务清单回填
        _postSetupTasks.Clear();
        if (dto.PostSetupTasks != null)
        {
            foreach (var t in dto.PostSetupTasks)
            {
                _postSetupTasks.Add(new PostSetupTask
                {
                    Enabled = t.Enabled,
                    Name = t.Name ?? "",
                    Timing = t.Timing,
                    Kind = t.Kind,
                    SourcePath = t.SourcePath ?? "",
                    TargetPath = t.TargetPath ?? "",
                    Arguments = t.Arguments ?? "",
                });
            }
        }
        _selectedTask = -1;
        RefreshTaskList();
        LoadTaskIntoEditor();

        // 本地脚本兜底：上次路径文件仍存在则自动重新解析载入
        if (!string.IsNullOrWhiteSpace(dto.LocalScriptPath) && File.Exists(dto.LocalScriptPath))
            LoadLocalScript(dto.LocalScriptPath);

        // 本地成品 ISO：上次路径仍存在则自动回填
        if (!string.IsNullOrWhiteSpace(dto.LocalIsoPath) && File.Exists(dto.LocalIsoPath))
            LoadLocalIso(dto.LocalIsoPath);

        // 先按联动规则刷新商店档位/默认清单，再用保存的应用勾选覆盖（关键应用始终保留）
        RefreshAppMode();
        foreach (var item in lstApps.Items)
        {
            if (item is not ListBoxItem lbi || lbi.Content is not CheckBox cb || cb.Tag is not StoreAppOption app)
                continue;
            if (app.IsCritical) continue;
            if (dto.StoreApps.TryGetValue(app.Id, out bool enabled))
                cb.IsChecked = enabled;
        }
    }

    // ===== 日志缓冲与节流刷新 =====

    private void StartLogTimer()
    {
        _logTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _logTimer.Tick += (_, _) => FlushLog();
        _logTimer.Start();
    }

    private void ClearLog()
    {
        lock (_logLock)
        {
            _logLines.Clear();
            _lastIsProgress = false;
            _logDirty = true;
        }
    }

    private void Log(string msg)
    {
        msg = LogSanitizer.StripAnsi(msg);
        if (LogSanitizer.IsBlank(msg)) return;

        bool progress = LogSanitizer.IsProgressLine(msg);
        string line = $"[{DateTime.Now:HH:mm:ss}] {msg}";

        lock (_logLock)
        {
            // 进度行覆盖缓冲内最后一条进度行，避免百分比逐行刷屏
            if (progress && _lastIsProgress && _logLines.Count > 0)
                _logLines[^1] = line;
            else
                _logLines.Add(line);

            _lastIsProgress = progress;
            if (_logLines.Count > MaxLogLines)
                _logLines.RemoveRange(0, _logLines.Count - MaxLogLines);
            _logDirty = true;
        }
    }

    /// <summary>把缓冲批量刷新到日志框（200ms 一次），整体赋值避免逐行拼接的 O(n²) 开销。</summary>
    private void FlushLog()
    {
        List<string>? snapshot = null;
        lock (_logLock)
        {
            if (!_logDirty) return;
            snapshot = new List<string>(_logLines);
            _logDirty = false;
        }

        if (txtLog == null) return;
        txtLog.Text = string.Join(Environment.NewLine, snapshot);
        txtLog.CaretIndex = txtLog.Text.Length;
        if (snapshot.Count > 0 && lblStatus != null)
            lblStatus.Text = snapshot[^1];
    }
}
