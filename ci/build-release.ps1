# =====================================================================
# Avalonia 工程 CI 构建 / 组装 / 打包脚本
# 由 .github/workflows/release.yml 在 windows-latest 上调用；也可本地手动执行。
#
# 产物：%RUNNER_TEMP%\avbuild\<Repo>-v<Version>-win-x64.zip
#       zip 内为单一顶层文件夹 <Repo>-v<Version>\，结构与本机发布包一致。
#
# 发布口径对齐各工程“发布.ps1”：
#   net10.0-windows / win-x64 / 自包含 / 单文件 / 原生库自解压 / 压缩 / 裁剪 / 关 pdb
# 本脚本只构建与打包，不启动程序、不杀进程、不做冒烟。
# =====================================================================
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Repo,
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(Mandatory = $true)][string]$Version,
    [ValidateSet('simple', 'player', 'toolbox')][string]$Kind = 'simple',
    # simple 类工程位于仓库根的出厂配置文件名（settings.json / todo.json）；留空则不复制
    [string]$RootConfig = 'settings.json',
    [string]$Csproj = '',
    [string]$CnName = ''
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}

# 仓库根 = 本脚本所在 ci 目录的上一级
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

if ([string]::IsNullOrWhiteSpace($Csproj)) {
    $c = Get-ChildItem -LiteralPath $repoRoot -Filter *.csproj -File | Select-Object -First 1
    if (-not $c) { throw "未在仓库根找到 csproj：$repoRoot" }
    $Csproj = $c.FullName
}
elseif (-not [IO.Path]::IsPathRooted($Csproj)) {
    $Csproj = Join-Path $repoRoot $Csproj
}
Write-Host "==> 仓库根：$repoRoot"
Write-Host "==> 工程文件：$Csproj"
Write-Host "==> 类型：$Kind；版本：$Version"

# 工作目录放系统临时目录，避免污染仓库工作区
$work = if ($env:RUNNER_TEMP) { Join-Path $env:RUNNER_TEMP 'avbuild' } else { Join-Path $env:TEMP 'avbuild' }
$pub        = Join-Path $work 'publish'
$stageName  = "$Repo-v$Version"
$stage      = Join-Path $work (Join-Path 'stage' $stageName)
$zip        = Join-Path $work "$stageName-win-x64.zip"

if (Test-Path -LiteralPath $pub)   { Remove-Item -LiteralPath $pub -Recurse -Force -ErrorAction SilentlyContinue }
$stageParent = Join-Path $work 'stage'
if (Test-Path -LiteralPath $stageParent) { Remove-Item -LiteralPath $stageParent -Recurse -Force -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Force -Path $pub, $stage | Out-Null

# 1) dotnet publish（参数与本机“发布.ps1 -Publish”一致；裁剪默认开启）
$publishArgs = @(
    'publish', $Csproj,
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugSymbols=false',
    '-p:DebugType=none',
    '-p:PublishTrimmed=true',
    '-o', $pub
)
Write-Host "==> dotnet $($publishArgs -join ' ')"
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败，退出码 $LASTEXITCODE" }

# 2) 清理 pdb / 崩溃日志 / 运行期缓存（字体、图片缓存不进交付包）
Get-ChildItem -LiteralPath $pub -Recurse -File -Filter '*.pdb' -ErrorAction SilentlyContinue |
    Remove-Item -Force -ErrorAction SilentlyContinue
Get-ChildItem -LiteralPath $pub -Recurse -File -Filter 'crash.log' -ErrorAction SilentlyContinue |
    Remove-Item -Force -ErrorAction SilentlyContinue
foreach ($d in @('config\fonts', 'config\cache')) {
    $p = Join-Path $pub $d
    if (Test-Path -LiteralPath $p) {
        Remove-Item -LiteralPath $p -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# 3) 复制发布产物到顶层目录
Get-ChildItem -LiteralPath $pub -Force | Copy-Item -Destination $stage -Recurse -Force

function Copy-ConfigFile {
    param([string]$Src, [string]$DstDir)
    if (Test-Path -LiteralPath $Src) {
        New-Item -ItemType Directory -Force -Path $DstDir | Out-Null
        Copy-Item -LiteralPath $Src -Destination (Join-Path $DstDir (Split-Path $Src -Leaf)) -Force
        Write-Host "  带入出厂配置：$(Split-Path $Src -Leaf)"
    }
    else {
        Write-Host "  [警告] 出厂配置不存在：$Src" -ForegroundColor Yellow
    }
}

# 4) 按工程类型放入出厂配置
switch ($Kind) {
    'simple' {
        # 多数工程：仓库根 settings.json；待办事项为 todo.json（可能是空文件）
        if (-not [string]::IsNullOrWhiteSpace($RootConfig)) {
            Copy-ConfigFile -Src (Join-Path $repoRoot $RootConfig) -DstDir $stage
        }
    }
    'player' {
        $cfgDst = Join-Path $stage 'config'
        New-Item -ItemType Directory -Force -Path $cfgDst | Out-Null

        # 源码内 config/settings.json 已保持出厂干净（无扫描目录/本机路径），直接复制以保证与发布包一致
        Copy-ConfigFile -Src (Join-Path $repoRoot 'config\settings.json') -DstDir $cfgDst
        Copy-ConfigFile -Src (Join-Path $repoRoot 'config\font-sources.json') -DstDir $cfgDst

        # FFmpeg 原生库由 workflow 预下载到 native\ffmpeg，csproj 会复制到输出根（ExcludeFromSingleFile）
        foreach ($dll in @('avcodec-63.dll', 'avformat-63.dll', 'avutil-61.dll', 'swresample-7.dll', 'swscale-10.dll')) {
            if (-not (Test-Path -LiteralPath (Join-Path $stage $dll))) {
                throw "缺少 FFmpeg 运行库：$dll（请确认 CI 已下载 deps-ffmpeg-63.24 依赖包并解压到 native\ffmpeg）"
            }
        }
        Write-Host '  FFmpeg 5 个原生库校验通过'
    }
    'toolbox' {
        # 工具箱：整包复制 config（含 icon），排除运行期字体/图片缓存
        $srcCfg = Join-Path $repoRoot 'config'
        $dstCfg = Join-Path $stage 'config'
        if (Test-Path -LiteralPath $srcCfg) {
            New-Item -ItemType Directory -Force -Path $dstCfg | Out-Null
            Get-ChildItem -LiteralPath $srcCfg -Force | Copy-Item -Destination $dstCfg -Recurse -Force
            foreach ($d in @('fonts', 'cache')) {
                $p = Join-Path $dstCfg $d
                if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force -ErrorAction SilentlyContinue }
            }
            Write-Host '  复制 config/（已排除 fonts/cache）'
        }
        else {
            Write-Host '  [警告] 未找到 config 目录' -ForegroundColor Yellow
        }
    }
}

# 5) 主程序校验
if (-not (Test-Path -LiteralPath (Join-Path $stage $Exe))) {
    throw "打包目录中未找到主程序：$Exe（$stage）"
}

# 6) 打 zip：Compress-Archive 压缩目录本身，zip 内保留单一顶层文件夹
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -LiteralPath $stage -DestinationPath $zip -CompressionLevel Optimal
$zipMB = [math]::Round((Get-Item -LiteralPath $zip).Length / 1MB, 2)
Write-Host ("==> 打包完成：{0}（{1} MB）" -f $zip, $zipMB)

Write-Host '==> 包内文件清单：'
Get-ChildItem -LiteralPath $stage -Recurse -File | ForEach-Object {
    '    ' + $_.FullName.Substring($stage.Length + 1)
}

# 7) Release Notes（供 workflow 的 gh release 使用）
$cn = if ($CnName) { $CnName } else { $Repo }
$ffmpegLine = if ($Kind -eq 'player') {
    '- 已附带 FFmpeg 运行库（LGPL-2.1-or-later）；不含版权字体与启动音效。'
} else {
    '- 版权字体等资源不随包预置，缺失时可按 config/font-sources.json 自行配置下载源。'
}
$notes = Join-Path $work 'release-notes.md'
$notesText = @"
## $cn v$Version

Windows 10/11 x64 绿色版，解压后运行 ``$Exe`` 即可（无需安装）。

- 由 GitHub Actions 自动构建：.NET 10 / Avalonia 12，自包含单文件（已裁剪）。
- 本程序未做代码签名，首次运行若出现 SmartScreen 提示，请选择“更多信息 → 仍要运行”。
$ffmpegLine
- 系统操作类功能请先备份数据，风险自负。
"@
[IO.File]::WriteAllText($notes, $notesText, (New-Object Text.UTF8Encoding($false)))

# 8) 输出给 GitHub Actions
if ($env:GITHUB_OUTPUT) {
    "zip=$zip"   | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
    "notes=$notes" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
}
Write-Host "ZIP_FILE=$zip"
Write-Host "NOTES_FILE=$notes"
