namespace UupDist.Core;

/// <summary>
/// LTSC 补丁更新（adavak Win_ISO_Patching_Scripts）专用配置。
/// 对应脚本根目录 W10UI.ini 的开关项；默认值按需求设定。
/// </summary>
public class LtscConfig
{
    /// <summary>Net35：集成 .NET Framework 3.5（默认不集成）。</summary>
    public bool Net35 { get; set; } = false;

    /// <summary>wim2esd：转换为 install.esd 高压缩（默认不转）。</summary>
    public bool Wim2Esd { get; set; } = false;

    /// <summary>AutoStart：多版本镜像自动开始集成（默认开启）。</summary>
    public bool AutoStart { get; set; } = true;

    /// <summary>ltscfix：修复 LTSC 2021/2024 库文件（默认开启）。</summary>
    public bool LtscFix { get; set; } = true;

    /// <summary>netfx481：集成 .NET Framework 4.8.1（默认开启）。</summary>
    public bool NetFx481 { get; set; } = true;

    /// <summary>nosuggapp：禁止安装后擅自安装第三方 App（默认开启）。</summary>
    public bool NoSuggApp { get; set; } = true;

    /// <summary>nosuggtip：禁用各处无用建议提示与功能（默认开启）。</summary>
    public bool NoSuggTip { get; set; } = true;

    /// <summary>norestorage：禁用保留存储空间占用（默认开启）。</summary>
    public bool NoRestStorage { get; set; } = true;

    /// <summary>nogamebar：禁用游戏栏 Game Bar（默认开启）。</summary>
    public bool NoGameBar { get; set; } = true;

    /// <summary>oobebypass：禁用在线账号、启用本地账号创建（默认开启）。</summary>
    public bool OobeBypass { get; set; } = true;

    /// <summary>用户选择的原版 LTSC/IoT LTSC 镜像 ISO 本地路径。</summary>
    public string SourceIsoPath { get; set; } = "";

    /// <summary>生成 W10UI.ini 文本（沿用脚本其余默认项，仅覆盖上述开关）。</summary>
    public string BuildIni()
    {
        static string OnOff(bool v) => v ? "1" : "0";

        var lines = new[]
        {
            "[W10UI-Configuration]",
            "Target        =%cd%\\ISO",
            "Repo          =%cd%\\patch",
            "DismRoot      =dism.exe",
            $"Net35         ={OnOff(Net35)}",
            "Net35Source   =%cd%\\ISO\\sources\\sxs",
            "Cleanup       =1",
            "ResetBase     =2",
            "LCUwinre      =1",
            "WinRE         =1",
            "LCUmsuExpand  =0",
            "UpdtBootFiles =0",
            "SkipEdge      =0",
            "SkipWebView   =0",
            "UseWimlib     =1",
            "WimCreateTime =0",
            "LtscAddEP     =1",
            "_CabDir       =W10UItemp",
            "MountDir      =W10UImount",
            "WinreMount    =W10UImountre",
            $"wim2esd       ={OnOff(Wim2Esd)}",
            "wim2swm       =0",
            "ISO           =1",
            "ISODir        =",
            "Delete_Source =0",
            $"AutoStart     ={OnOff(AutoStart)}",
            "AddDrivers    =0",
            "Drv_Source    =\\Drivers",
            $"ltscfix       ={OnOff(LtscFix)}",
            $"netfx481      ={OnOff(NetFx481)}",
            $"nosuggapp     ={OnOff(NoSuggApp)}",
            $"nosuggtip     ={OnOff(NoSuggTip)}",
            $"norestorage   ={OnOff(NoRestStorage)}",
            $"nogamebar     ={OnOff(NoGameBar)}",
            $"oobebypass    ={OnOff(OobeBypass)}",
        };
        return string.Join("\r\n", lines) + "\r\n";
    }
}
