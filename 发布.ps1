<#
.SYNOPSIS
    UUP 系统分发工具（Avalonia）一键 Debug / 发布 / 压缩。

.DESCRIPTION
    -Debug    快速测试：清理 bin\Debug → Debug 干净重建（驻留可选）。
    -Publish  Release 自包含单文件发布到桌面【UUP系统分发】→ 剔 pdb → 校验。
    -Compress 极限压缩：桌面发布目录 → 桌面 .7z + 镜像转移到 D:\SoftwareDir\其它套装\（保留套装已有文件）。

    默认不结束残留进程、不做启动冒烟（遵循工程偏好）；
    需要时用 -Kill 结束残留进程、-Smoke 启动冒烟判定。

.PARAMETER Runtime
    发布目标运行时标识，默认 win-x64（可选 win-x86 / win-arm64）。

.PARAMETER NoTrim
    关闭 IL 裁剪（默认开启，与播放器/工具箱一致；真机发现类型被误删时用此参数回退完整运行时）。

.PARAMETER Kill
    发布/重建前结束同名残留进程（默认不结束）。

.PARAMETER Smoke
    发布后启动 exe 做存活判定（默认不冒烟）。

.PARAMETER Version
    可选版本号（示例 1.0.9 或 v1.0.9），搭配 -Debug / -Publish 生效：
    回写程序集版本（csproj <Version>）。本工具无状态栏版本标签，仅同步程序集版本；不传则保持现有版本号。

.PARAMETER CopyExe
    仅复制 exe：结束同名残留进程后跳过压缩，只把桌面发布文件夹里的单个 exe
    覆盖到 D:\SoftwareDir\其它套装\UUP系统分发 同名 exe（不清空、不同步目录其他内容）。
.PARAMETER IncludePwsh
    把套装根 pwsh-min（缺失时回退工程 config\pwsh）复制到发布目录 exe 同级 pwsh-min\ 并打入 7z，用于 PE 自包含单包。默认关闭：套装根共享一份，由程序父目录查找链命中，不重复打包。
#>

param(
    [switch]$Debug,
    [switch]$Publish,
    [switch]$Compress,
    [switch]$CopyExe,
    [switch]$IncludePwsh,
    [string]$Version,
    [string]$Runtime = 'win-x64',
    [switch]$NoTrim,
    [switch]$Kill,
    [switch]$Smoke
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}
$OutputEncoding = [System.Text.Encoding]::UTF8

# ---------- 路径常量（工程位置变化时改这里） ----------
$SdkRoot    = 'D:\SoftwareDir\补丁驱动\DotnetSDK'
$ProjectDir = 'D:\ToolBox\UUP系统分发'
$Csproj     = Join-Path $ProjectDir 'UupDist.csproj'
$Desktop    = [Environment]::GetFolderPath('Desktop')
$AppName    = 'UUP系统分发'
$PublishDir = Join-Path $Desktop $AppName
$PublishExe = 'UupDist.exe'
$DebugExe   = Join-Path $ProjectDir 'bin\Debug\net10.0-windows\UupDist.exe'
$DebugDir   = Join-Path $ProjectDir 'bin\Debug'
$PublishLog = Join-Path $env:TEMP 'uupdist_publish.log'
$ProcessNames = @('UupDist')

# ---------- 默认配置（工程根预置 settings.json 作为发布版基准） ----------
$SettingsName   = 'settings.json'
$DefaultSettings = Join-Path $ProjectDir $SettingsName

# ---------- PE 精简 PowerShell 运行时 pwsh-min（PE 无系统 powershell/pwsh 时兜底） ----------
# 默认共享：pwsh-min 统一放套装根 $PackDir\pwsh-min（各工具子目录的“父目录”命中 PwshHost 查找链），
#   不逐工程复制，避免每个 7z / 套装子目录重复约 116MB。
# -IncludePwsh：复制到发布目录 exe 同级的 pwsh-min\ 并随单个 7z 自包含分发；套装根仍只保留一份共享副本。
# 旧工程内携带目录 config\pwsh 仅作回退源（程序也兼容 <目录>\pwsh\pwsh.exe）。
$PwshLegacySrc = Join-Path $ProjectDir 'config\pwsh'
$PwshFolder    = 'pwsh-min'

# ---------- 压缩打包目标（对齐播放器/工具箱） ----------
$SevenZip   = 'C:\Program Files\7-Zip\7z.exe'
$PackDir    = 'D:\SoftwareDir\其它套装'
$PackFile   = Join-Path $Desktop "$AppName.7z"
$TargetDir  = Join-Path $PackDir $AppName

# ---------- 环境：定位 dotnet ----------
$env:DOTNET_ROOT = $SdkRoot
$env:PATH = "$SdkRoot;$env:PATH"
try { $env:DOTNET_CLI_UI_LANGUAGE = 'zh-Hans' } catch {}

function Write-Step([string]$msg) { Write-Host "`n==> $msg" -ForegroundColor Cyan }

function Stop-StaleProcesses {
    foreach ($name in $ProcessNames) {
        Get-Process -Name $name -ErrorAction SilentlyContinue |
            Stop-Process -Force -ErrorAction SilentlyContinue
    }
}

# 确保发布目录带默认配置：缺 settings.json 时从工程预置复制；已存在则保留不覆盖。
function Ensure-DefaultSettings {
    param([string]$Dir)
    if (-not (Test-Path -LiteralPath $Dir)) { return }
    $dst = Join-Path $Dir $SettingsName
    if (Test-Path -LiteralPath $dst) { return }
    if (Test-Path -LiteralPath $DefaultSettings) {
        Copy-Item -LiteralPath $DefaultSettings -Destination $dst -Force
        Write-Host "  ✓ 已带入默认配置: $SettingsName" -ForegroundColor DarkGray
    }
}

# PE 运行时处理：默认共享不复制，仅探测套装根 pwsh-min 并提示；-IncludePwsh 时复制到目标目录 exe 同级 pwsh-min\。
function Ensure-Pwsh {
    param([string]$Dir)
    if (-not $Dir -or -not (Test-Path -LiteralPath $Dir)) { return }

    $shared = Join-Path $PackDir $PwshFolder
    $source = $null
    if (Test-Path -LiteralPath (Join-Path $shared 'pwsh.exe')) { $source = $shared }
    elseif (Test-Path -LiteralPath (Join-Path $PwshLegacySrc 'pwsh.exe')) { $source = $PwshLegacySrc }

    if (-not $IncludePwsh) {
        if ($source) {
            Write-Host "  ✓ PE 共享运行时就绪：$source（父目录查找链命中，不重复打包）" -ForegroundColor DarkGray
        }
        else {
            Write-Host "  ! 未找到套装根 pwsh-min；PE 无系统 PowerShell 时将降级原生 WMI。需要单包内置请加 -IncludePwsh" -ForegroundColor DarkYellow
        }
        return
    }

    if (-not $source) {
        throw "未找到 pwsh-min：已查找 $shared 与 $PwshLegacySrc。请先把精简 PowerShell 7 放到套装根 pwsh-min，或确认工程 config\pwsh 存在。"
    }

    $dst = Join-Path $Dir $PwshFolder
    if ($source -ieq $dst) { return }
    Write-Host "  ✓ 内置 PE 运行时 pwsh-min -> $dst" -ForegroundColor DarkGray
    & C:\Windows\System32\robocopy.exe "$source" "$dst" /E /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy 复制 pwsh-min 失败，退出码 $LASTEXITCODE" }
    if (-not (Test-Path -LiteralPath (Join-Path $dst 'pwsh.exe'))) { throw "pwsh-min 复制后缺少 pwsh.exe：$dst" }
}

# ---------- 版本号同步：-Version 传入后回写程序集版本(csproj)；本工具无状态栏版本标签 ----------
function Set-AppVersion {
    param([string]$Raw)
    $v = ($Raw.Trim() -replace '^[vV]', '')
    if ($v -notmatch '^\d+(\.\d+){1,3}$') {
        throw "版本号格式无效：$Raw（示例：1.0.9 或 v1.0.9）"
    }
    $utf8 = New-Object System.Text.UTF8Encoding($false)

    $projText = [IO.File]::ReadAllText($Csproj, [Text.Encoding]::UTF8)
    $projText = [Text.RegularExpressions.Regex]::Replace(
        $projText, '<Version>[^<]*</Version>', "<Version>$v</Version>")
    [IO.File]::WriteAllText($Csproj, $projText, $utf8)

    Write-Host "版本号已同步：v$v（程序集 $v）" -ForegroundColor DarkCyan
}

# 默认不杀进程；仅当显式 -Kill 时结束残留
$doKill = $Kill.IsPresent
# 默认不冒烟；仅当显式 -Smoke 时启动判定
$doSmoke = $Smoke.IsPresent

# ===== 无参数：用法 =====
if (-not $Debug -and -not $Publish -and -not $Compress -and -not $CopyExe) {
    Write-Host '用法：' -ForegroundColor Yellow
    Write-Host '  pwsh .\发布.ps1 -Debug      # Debug 干净重建'
    Write-Host '  pwsh .\发布.ps1 -Publish    # Release 单文件发布到桌面'
    Write-Host '  pwsh .\发布.ps1 -Compress   # 极限压缩桌面目录到 .7z + 镜像转移到其它套装目录'
Write-Host '  pwsh .\发布.ps1 -CopyExe    # 仅复制 exe（结束进程→跳过压缩→覆盖套装目录同名 exe，不同步其他文件）'
    Write-Host '  可选 -IncludePwsh          # 把 pwsh-min 内置进发布目录/7z（PE 自包含，约+116MB；默认共享套装根一份）'
    Write-Host '  版本号：搭配 -Debug/-Publish 加 -Version 1.0.9（或 v1.0.9），同步程序集版本' -ForegroundColor DarkGray
    Write-Host '  可选：-Runtime win-x86|win-arm64  -NoTrim  -Kill  -Smoke' -ForegroundColor DarkGray
    exit 0
}

# ===== -Debug 快速测试 =====
if ($Debug) {
    if ($Version) { Set-AppVersion -Raw $Version }
    if ($doKill) { Stop-StaleProcesses }

    Write-Step '清理 Debug 输出文件夹'
    if (Test-Path -LiteralPath $DebugDir) {
        Remove-Item -LiteralPath $DebugDir -Recurse -Force
    }

    Write-Step '编译 Debug（干净重建）'
    & dotnet build $Csproj -c Debug --no-incremental --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet build 退出码 $LASTEXITCODE" }

    if (-not (Test-Path -LiteralPath $DebugExe)) { throw "找不到 Debug exe：$DebugExe" }

    Write-Host 'Debug 构建完成。' -ForegroundColor Green

    if ($doSmoke) { Start-Process -FilePath $DebugExe }
    exit 0
}

# ===== -Publish 发布 =====
if ($Publish) {
    if ($Version) { Set-AppVersion -Raw $Version }
    if ($doKill) { Stop-StaleProcesses }

    # ---------- 前置：清理桌面发布文件夹（删除失败重试一次） ----------
    if (Test-Path -LiteralPath $PublishDir) {
        Remove-Item -LiteralPath $PublishDir -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $PublishDir) {
            Start-Sleep -Milliseconds 500
            Remove-Item -LiteralPath $PublishDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null
    Ensure-DefaultSettings $PublishDir

    # ---------- 组装发布参数 ----------
    $publishArgs = @(
        'publish', $Csproj,
        '-c', 'Release',
        '-r', $Runtime,
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true',
        '-p:DebugSymbols=false',
        '-p:DebugType=none',
        '--self-contained', 'true',
        '-o', $PublishDir
    )
    # IL 裁剪默认开启（对齐播放器/工具箱）；-NoTrim 回退为完整运行时
    $trimmed = -not $NoTrim
    if ($trimmed) { $publishArgs += '-p:PublishTrimmed=true' }

    Write-Step 'Release 单文件发布'
    & dotnet @publishArgs > $PublishLog 2>&1
    $code = $LASTEXITCODE

    $errors = Select-String -Path $PublishLog -Pattern 'error CS|error IL'
    if ($errors) {
        Write-Host "`n发布错误：" -ForegroundColor Red
        $errors | ForEach-Object { Write-Host $_.Line -ForegroundColor Red }
        exit 1
    }
    if ($code -ne 0) {
        Write-Host "`ndotnet publish 退出码 $code" -ForegroundColor Red
        Get-Content $PublishLog -Tail 15
        exit 1
    }

    # ---------- 产物校验 ----------
    $exe = Join-Path $PublishDir $PublishExe
    if (-not (Test-Path -LiteralPath $exe)) {
        Write-Host "`n缺少发布 exe：$exe" -ForegroundColor Red
        exit 1
    }

    # ---------- 剔除 pdb 调试符号（带重试） ----------
    for ($a = 1; $a -le 3; $a++) {
        $pdbFiles = Get-ChildItem -LiteralPath $PublishDir -Recurse -Filter '*.pdb' -ErrorAction SilentlyContinue
        if (-not $pdbFiles) { break }
        foreach ($f in $pdbFiles) {
            try { Remove-Item -LiteralPath $f.FullName -Force -ErrorAction Stop } catch {}
        }
        Start-Sleep -Milliseconds 400
    }

    # ---------- PE 运行时：publish 完成后再处理（默认仅探测提示；-IncludePwsh 内置到发布目录） ----------
    Ensure-Pwsh $PublishDir

    # ---------- 体积统计 ----------
    $exeSize = (Get-Item -LiteralPath $exe).Length / 1MB
    $dirSize = ((Get-ChildItem -LiteralPath $PublishDir -Recurse -File |
        Measure-Object -Property Length -Sum).Sum) / 1MB
    Write-Host ("`nexe 体积：{0:N2} MB    发布目录合计：{1:N2} MB" -f $exeSize, $dirSize) -ForegroundColor Green
    Write-Host "发布目录：$PublishDir" -ForegroundColor Cyan

    # ---------- 可选冒烟判定（默认不启动） ----------
    if ($doSmoke) {
        Write-Step '启动冒烟判定（3 秒）'
        $proc = Start-Process -FilePath $exe -WorkingDirectory $PublishDir -PassThru
        Start-Sleep -Seconds 3
        $alive = Get-Process -Id $proc.Id -ErrorAction SilentlyContinue
        if ($alive) {
            Write-Host "进程存活：PID $($proc.Id)。" -ForegroundColor Green
        }
        else {
            Write-Host '进程未存活（启动即退出或崩溃）。' -ForegroundColor Red
            exit 2
        }
    }

    Write-Host "`n发布完成。" -ForegroundColor Green
    exit 0
}

# ===== -CopyExe 仅复制 exe（结束进程 → 跳过压缩 → 覆盖套装目录同名 exe，不同步其他文件） =====
if ($CopyExe) {
    Stop-StaleProcesses

    $srcExe = Join-Path $PublishDir $PublishExe
    if (-not (Test-Path -LiteralPath $srcExe)) {
        throw "桌面发布文件夹缺少 exe：$srcExe，请先执行 -Publish"
    }
    if (-not (Test-Path -LiteralPath $TargetDir)) {
        New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null
    }
    $dstExe = Join-Path $TargetDir $PublishExe
    Write-Step "仅复制 exe：$srcExe -> $dstExe（不压缩、不同步其他文件）"
    Copy-Item -LiteralPath $srcExe -Destination $dstExe -Force
    $size = (Get-Item -LiteralPath $dstExe).Length / 1MB
    Write-Host ("完成：{0}（{1:N2} MB）" -f $dstExe, $size) -ForegroundColor Green
    exit 0
}

# ===== -Compress 极限压缩 =====
if ($Compress) {
    if ($doKill) { Stop-StaleProcesses }

    # 打包来源：优先刚发布到桌面的目录；桌面目录已被上次压缩流程清理时，回退套装目录再次出包。
    $srcDir = $PublishDir
    if (-not (Test-Path -LiteralPath $srcDir)) {
        if (Test-Path -LiteralPath $TargetDir) {
            $srcDir = $TargetDir
            Write-Host "  桌面目录不存在，回退套装目录打包：$TargetDir" -ForegroundColor DarkYellow
        }
        else {
            throw "桌面与套装目录均不存在：$PublishDir / $TargetDir，请先执行 -Publish"
        }
    }
    if (-not (Test-Path -LiteralPath $PackDir)) { New-Item -ItemType Directory -Force -Path $PackDir | Out-Null }

    # 确保打包目录带默认配置：缺 settings.json 时从工程预置补；已存在则保留
    Ensure-DefaultSettings $srcDir
    # 回退到套装目录打包时，不向套装子目录写入重复 pwsh-min（套装根已有共享副本）；PE 自包含包请先 -Publish 再 -Compress。
    if ($IncludePwsh -and $srcDir -eq $TargetDir) {
        Write-Host "  ! 当前从套装目录回退打包，已跳过向套装子目录内置 pwsh-min；如需 PE 自包含 7z，请先执行 -Publish 再 -Compress。" -ForegroundColor DarkYellow
    }
    else {
        Ensure-Pwsh $srcDir
    }

    # 剔除调试符号（pdb 不进归档、不随包交付）
    Get-ChildItem -LiteralPath $srcDir -Recurse -Filter '*.pdb' -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue

    # 7z 极限压缩：归档名紧跟 a，排除项显式引号，避免 token 被误解析为归档名
    if (Test-Path -LiteralPath $PackFile) { Remove-Item -LiteralPath $PackFile -Force }
    Write-Step "7z 极限压缩 $srcDir -> $PackFile"
    & $SevenZip a -t7z -sccUTF-8 $PackFile "$srcDir" -mx=9 -m0=lzma2 -mfb=273 -ms=on -mmt=on -myx=9 '-xr!*.pdb' -y
    if ($LASTEXITCODE -ne 0) { throw "7z 失败，退出码 $LASTEXITCODE" }

    # 覆盖同步到套装目录（仅当打包源是桌面目录；源已是套装目录则只出 7z，不再同步）。
    # 只复制发布 exe，不带 /E、不带 /MIR：不清空、不覆盖套装目录里已有的其他文件。
    if ($srcDir -ne $TargetDir) {
        Write-Step "覆盖 $PublishDir 的 $PublishExe -> $TargetDir（不清空目标）"
        & C:\Windows\System32\robocopy.exe "$PublishDir" "$TargetDir" "$PublishExe" /NFL /NDL /NJH /NJS | Out-Null

        # 套装统一使用套装根共享 pwsh-min，不向各工程子目录复制运行时（避免每份重复约 116MB）。
        if ($LASTEXITCODE -ge 8) { throw "robocopy 失败，退出码 $LASTEXITCODE" }

        # 配置兜底：套装目录缺 settings.json 才从发布目录补；已存在保留不覆盖
        $dstSettings = Join-Path $TargetDir $SettingsName
        if (-not (Test-Path -LiteralPath $dstSettings)) {
            $srcSettings = Join-Path $srcDir $SettingsName
            if (Test-Path -LiteralPath $srcSettings) {
                Copy-Item -LiteralPath $srcSettings -Destination $dstSettings -Force
                Write-Host "  ✓ 已补默认配置到套装目录: $SettingsName" -ForegroundColor DarkGray
            }
        }

        # 清理桌面发布文件夹
        Write-Step '清理桌面发布文件夹'
        Remove-Item -LiteralPath $PublishDir -Recurse -Force
    }

    $zipSize = (Get-Item -LiteralPath $PackFile).Length / 1MB
    Write-Host ("`n完成：{0}（{1:N2} MB）+ {2}" -f $PackFile, $zipSize, $TargetDir) -ForegroundColor Green
    exit 0
}