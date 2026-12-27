using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Avalonia;

namespace UupDist;

/// <summary>
/// Avalonia 桌面宿主入口：代码页注册 → 单实例互斥锁 → 进入 Avalonia 生命周期。
/// 锁名与工具箱 RiceFlyme_Toolbox_SingleInstance、播放器 RiceFlyme_Player_SingleInstance 相互独立。
/// </summary>
internal static class Program
{
    // 字段类型用 object 占位，实际 Mutex 在 Main 中创建，避免类型加载期提前解析 System.Threading。
    private static object? _instanceMutex;

    /// <summary>崩溃日志：未处理异常写 exe 旁 crash.log，便于绿色/PE 环境诊断。</summary>
    static Program()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try
            {
                File.WriteAllText(
                    Path.Combine(AppContext.BaseDirectory, "crash.log"),
                    e.ExceptionObject?.ToString() ?? "null");
            }
            catch { /* 日志失败不覆盖主流程 */ }
        };
    }

    [STAThread]
    public static int Main(string[] args)
    {
        // 注册 GBK(936) 等代码页：解码 cmd/aria2/DISM 输出需要（.NET 默认仅内置 UTF-8）
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // 维护开关：--verify-policies <镜像目录>，对指定已展开镜像树跑一次全量策略注入并输出日志。
        // 仅用于真机/镜像核对，不进入 GUI 流程，不加单实例锁。
        if (args.Length >= 2 && string.Equals(args[0], "--verify-policies", StringComparison.OrdinalIgnoreCase))
            return RunPolicyVerification(args[1]);

        // 独立单实例锁；重复运行时唤醒已运行实例的主窗口，再结束第二实例
        _instanceMutex = new Mutex(true, "RiceFlyme_UupDist_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            WakeExistingInstance();
            return 0;
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>全量策略注入核对：所有开关打开，逐条打印写入了哪些键，异常直接落到控制台与日志文件。</summary>
    private static int RunPolicyVerification(string imageDir)
    {
        string logPath = Path.Combine(AppContext.BaseDirectory, $"policy_verify_{DateTime.Now:yyyyMMdd_HHmmss}.log");
        var lines = new System.Collections.Generic.List<string>();

        void Log(string m)
        {
            lines.Add(m);
            Console.WriteLine(m);
        }

        try
        {
            if (!Directory.Exists(imageDir))
            {
                Console.WriteLine($"镜像目录不存在：{imageDir}");
                return 2;
            }

            var cfg = new UupDist.Core.BuildConfig
            {
                // 全部策略开关打开，覆盖最高分支
                DisableTelemetry = true, HidePrivacy = true, DisableAdvertising = true,
                RemoveCortana = true, RemoveTeams = true, DisableCloudSearch = true,
                DisableNotifications = true, DisableGameBar = true, DisableErrorReporting = true,
                DisableReservedStorage = true, DisableDeviceEncryption = true, DisableFastStartup = true,
                DisableDeliveryOptimization = true, DisableSystemRestore = true, DisableTextSuggestions = true,
                DisableBackgroundApps = true, DisableRetailDemo = true, DisableMapsService = true,
                DisableMailSync = true, DisableNonEssentialServices = true,
                StartMenuSuggestionsOff = true, LockScreenSpotlightOff = true, TipsSuggestionsOff = true,
                HighlightNewAppsOff = true, AutoInstallRecommendedOff = true, StorePromotionOff = true,
                ExplorerOpenToPc = true, ShowFileExtensions = true, ShowHiddenFiles = true, AutoPlayOff = true,
                QuickAccessFrequentOff = true, QuickAccessRecentOff = true, ClassicContextMenu = true,
                ExplorerSeparateProcess = true, ExplorerFullPath = true, HideTaskViewButton = true,
                NotificationCenterOff = true, TaskbarCombineFull = true, HidePeopleBand = true,
                TaskbarClockSeconds = true, ShowThisPcIcon = true, ShowRecycleBinIcon = true,
                ShowUserFolderIcon = true, ShowNetworkIcon = true, ShowControlPanelIcon = true,
                ShowLibraryIcon = true,
                StartMenuMorePinned = true, StartMenuFrequentAppsOff = true, ExplorerCompactView = true,
                ExplorerCheckboxesOff = true, ExplorerFileSizeInfoTip = true, ExplorerStatusBar = true,
                TaskbarAlignLeft = true, ShowTaskbarDesktopButton = true, ShowAccentTitleBars = true,
                DisableUpdateDrivers = true, DisableMrtThroughWua = true, DisableUpdateRebootNotifications = true,
                UacInstallerDetectionOff = true, UacPromptUserSecureDesktop = true, UacPromptAdminElevate = true,
                DisableRemoteRegistry = true, DisableDiagnosticPolicy = true, DisableHomeGroup = true,
                DisableDefaultShares = true, DisableSmb1 = true, EnableGpuScheduling = true,
                EnableBypassNro = true, EnableStorageSense = true, RestartAppsOff = true,
                DisableRemoteAssistance = true, DisableCompatAssistant = true,
                TaskbarSearchIcon = true, SearchEnhanced = true,
                BypassHwChecks = true,
            };

            Log($"镜像目录：{imageDir}");
            Log($"当前提权：{new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)}");
            Log("========== 开始注入 ==========");

            UupDist.Core.RegistryPolicyService.ApplyAsync(imageDir, cfg, Log).GetAwaiter().GetResult();

            Log("========== 注入结束 ==========");
            File.WriteAllLines(logPath, lines, new UTF8Encoding(false));
            Console.WriteLine($"日志：{logPath}");
            return 0;
        }
        catch (Exception ex)
        {
            Log($"[失败] {ex}");
            try { File.WriteAllLines(logPath, lines, new UTF8Encoding(false)); } catch { }
            Console.WriteLine($"日志：{logPath}");
            return 1;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    /// <summary>唤醒已运行实例的主窗口（SW_RESTORE + SetForegroundWindow），第二实例随后退出。</summary>
    private static void WakeExistingInstance()
    {
        try
        {
            var peerPids = new HashSet<uint>();
            string pname = Process.GetCurrentProcess().ProcessName;
            foreach (var pr in Process.GetProcessesByName(pname))
            {
                if (pr.Id != Environment.ProcessId) peerPids.Add((uint)pr.Id);
            }
            if (peerPids.Count == 0) return;

            IntPtr firstTitled = IntPtr.Zero, firstVisible = IntPtr.Zero, firstAny = IntPtr.Zero;
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out uint wpid);
                if (!peerPids.Contains(wpid)) return true;
                if (h == IntPtr.Zero) return true;
                if (firstAny == IntPtr.Zero) firstAny = h;
                var sb = new StringBuilder(256);
                GetWindowText(h, sb, sb.Capacity);
                if (sb.Length > 0 && firstTitled == IntPtr.Zero) firstTitled = h;
                if (IsWindowVisible(h) && firstVisible == IntPtr.Zero) firstVisible = h;
                return true;
            }, IntPtr.Zero);

            IntPtr target = firstVisible != IntPtr.Zero ? firstVisible
                          : firstTitled != IntPtr.Zero ? firstTitled
                          : firstAny;
            if (target == IntPtr.Zero) return;
            ShowWindow(target, 9); // SW_RESTORE
            SetForegroundWindow(target);
        }
        catch { /* 唤醒失败不影响第二实例退出 */ }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
