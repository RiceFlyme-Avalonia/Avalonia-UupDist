# Avalonia-UupDist UUP 系统分发工具

基于 **Avalonia UI 12 + .NET 10（C#）** 的 Windows 系统镜像制作与精简工具：支持在线 UUP 版本查询、文件集下载与 ISO 转换，支持本地 UUP 脚本兜底、已有成品 ISO 直接精简、驱动集成、无人值守定制、组件精简与系统优化，并提供后期任务编辑与系统安装页。

> 当前版本：**v1.0.37**　|　目标框架：`net10.0-windows`　|　平台：Windows 10/11 x64（构建查询支持 x64 / ARM64）

## 功能特性

### 在线 UUP 制作
- 从 UUP 数据源查询正式发布版本（过滤内部/Insider 渠道），支持 x64 与 ARM64。
- 按系统版本直接读取构建结果，构建查询超时自动失败并可重试；切换版本时终止上一版本查询。
- 调用下载器（aria2c 等）与转换脚本完成 UUP 文件下载、转换与 ISO 生成；下载失败时支持多源回退与本地包兜底。
- 支持 `ConvertConfig.ini` 常用选项：是否转换 ESD/SWM、是否制作 ISO、虚拟版本（专业工作站/企业/IoT 企业）、版本排序、应用保留级别（AppsLevel）、自定义应用清单（CustomAppsList）、.NET 3.5 集成等。
- 生成的 ISO 文件名与所选版本号严格对应。

### 本地脚本 / 成品 ISO 兜底
- 可选择本地 `uup_download_windows.cmd` 脚本读取构建版本，在网络查询失败时继续制作。
- 可选择已有成品 ISO，跳过在线下载与转换器，直接解包 `install.wim` 进行后续处理（源 ISO 保留不删除）。
- 多索引 `install.wim` 自动用 wimlib 拆分为单索引处理、最终合并，并把版本与版本号写入镜像名/描述。

### 镜像定制
- **驱动集成**：向 `install.wim` 注入驱动，支持单个或按范围选择、驱动导出。
- **无人值守**：跳过 OOBE、创建账户、启用内置 Administrator、密码永不过期、账户与管理员策略；支持登录前与进桌面阶段执行命令（如导入注册表）。
- **后期任务**：主机开始菜单布局（`start2.bin`）、向镜像复制文件、命令/脚本调用与静默参数、部署后/进桌面阶段执行；支持上移/下移/编辑/删除与列表滚动。
- **组件精简**：按白名单移除预装应用、可选功能（FOD）、轻松访问工具、媒体组件、Cortana/Xbox/Teams/Widgets/Copilot/Defender 等，并可移除 `support`、`sources\sxs`、`_wim_tag` 等目录。
- **系统优化策略**：资源管理器、桌面图标、开始菜单、任务栏、页面文件、UAC、Windows 更新、隐私与遥测、服务、网络与共享等大量开关，部分策略在提权环境写入注册表。
- **清理**：清理临时挂载目录与下载缓存（保留下载的系统文件与产物）。

### 系统安装页
- 分区枚举与目标选择（原生 WMI，PE 无 PowerShell 可用），支持 USB 设备判定与安装位置提示。
- 安装相关的分区/镜像操作与进度、日志展示。

### 体验与可靠性
- 日志框显示全部日志并自动滚动，进度按行输出；制作过程中仅允许取消，忙碌态取消按钮可正常响应。
- 取消任务时清理挂载与临时状态；关闭窗口会请求取消并退出。
- 单实例唤醒已有窗口；PE 下 PowerShell 缺失时通过 `pwsh-min` 查找链与原生 WMI 降级。

## 技术栈

- .NET 10（`net10.0-windows`）、C#、Avalonia UI 12.1.5
- `System.Management`（WMI 分区/USB 枚举）
- 外部工具/脚本（按功能调用）：DISM、wimlib（`wimlib-imagex`）、aria2c、UUP 转换脚本、`dism++` 等
- PowerShell（可选精简版 `pwsh-min` 兜底）
- 单文件自包含发布（`PublishSingleFile` + 裁剪，程序集整体扎根保护 JSON 反序列化模型）

## 环境要求

- Windows 10/11 x64，**管理员权限**；制作/精简镜像需要充足磁盘空间（建议数十 GB）。
- 在线功能需要访问 UUP 数据源与下载地址；离线/本地 ISO 流程不依赖 UUP 网站。
- 部分功能依赖 DISM、wimlib、aria2c 等外部工具，请按程序提示放置或加入 PATH。
- 开发构建需安装 [.NET 10 SDK](https://dotnet.microsoft.com/download)。

## 构建

```powershell
dotnet restore
dotnet build -c Release
```

```powershell
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
  -o publish
```

## 目录结构

```
Avalonia-UupDist/
├─ Assets/        # 图标等资源
├─ Core/          # UUP 查询/下载、转换、WIM/ISO、驱动、无人值守、后期任务、
│                 # 组件精简、优化策略、分区(WMI)、PwshHost、配置模型等
├─ Views/         # 在线制作、本地/ISO 精简、系统安装等标签页 AXAML
├─ App.axaml(.cs)
├─ Program.cs
├─ app.manifest
├─ UupDist.csproj
└─ 发布.ps1
```

> `refs/` 目录为第三方开源项目（如 tiny11builder、MSMG ToolKit 等）的研读参考源码，不参与编译，也不随本仓库分发。

## 配置与数据

- `settings.json`：版本与渠道、应用保留级别、组件精简、优化策略、无人值守账户、后期任务、外部工具路径等全部选项（默认值可直接使用）。
- 制作产物默认位于程序目录的 `Output\`（含下载、挂载工作目录与最终 ISO）；`Output` 体积可能非常大，已在 `.gitignore` 与 Release 打包中排除。

## 免责声明

- 本项目仅供学习与技术交流，按“现状”提供。
- 系统精简、驱动注入、无人值守与后期任务可能导致镜像损坏、功能缺失或无法安装/启动；请在虚拟机或测试机充分验证，并提前备份重要数据与原始 ISO。
- 请仅对合法获取、拥有授权的 Windows 镜像与组件进行操作，遵守微软许可条款与当地法律法规；本项目不提供任何盗版系统或激活能力。
- 第三方工具、脚本与参考项目（DISM、wimlib、aria2c、tiny11builder、MSMG ToolKit、Dism++ 等）版权归各自权利人所有。


<!-- SCREENSHOTS:START -->
## 界面预览

### 在线 UUP 制作

![在线 UUP 制作](docs/screenshots/01-uup.png)

### LTSC 补丁更新

![LTSC 补丁更新](docs/screenshots/02-ltsc.png)

### 系统安装

![系统安装](docs/screenshots/03-install.png)

<!-- SCREENSHOTS:END -->

## 许可
本项目基于 [MIT License](LICENSE) 开源，版权所有 © 2026 RiceFlyme。

> 第三方组件（如 Avalonia 等 NuGet 依赖）遵循其各自许可证，具体以各依赖包内的 LICENSE 为准。
