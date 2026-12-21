#requires -Version 7.0
<#
.SYNOPSIS
  EasyTier with Extension 跨平台打包脚本（PowerShell 7，可在 Windows / Linux / macOS 上运行）。

.DESCRIPTION
  1. （仅 Windows 主机）运行单元测试与核心集成测试；
  2. 对每个 RID 发布主程序（自包含 + ReadyToRun）到 dist/<rid>/，复制该平台的 EasyTier 核心到 core/，macOS 再组装 .app；
     Windows（win-x64 / win-arm64）发布目录（含 core）用 DistPackager verify-arch 检查所有 PE 文件都是目标架构；
  3. 生成 artifacts/EasyTier-with-Extension-<rid>-v<版本>.zip（Windows、macOS）或 .tar.gz（Linux），带 Unix 权限
     （包名与 ClientUpdateService.GetPackageFileName 一致）；Windows 包根目录只有启动器 EasyTier.exe 与程序目录 app（3.0.2 起）；
  4. -ExtractRids 中的平台（默认 win-arm64）把刚生成的包解压到 artifacts/<包名去掉扩展名>/（与发出去的包内容完全一致），
     例如 artifacts/EasyTier-with-Extension-win-arm64-v<版本>/；
  5. 同时为每个 RID 生成增量更新包到 dist/updates/<rid>/：app-<rid>-v<版本>.zip|.tar.gz、runtime-<rid>-<指纹>.zip、
     core-<rid>-<指纹>.zip 与该平台的 update.json，最后合并为 dist/updates/update.json（本机检查用；发布时由更新仓库从完整包拆出同样的包）；
     完整包内的 install-manifest.json 记录 runtime 与 core 的指纹（规则见 EasyTierExt.Contracts.Update.UpdatePackages）；
  6. 把四个官方插件按 RID 发布并打包到 artifacts/plugins/<id>-<版本>-<rid>.zip（只打包 manifest.platforms 包含该 RID 的插件），
     Windows 插件发布目录同样做 verify-arch 检查；
  7. （仅 Windows 主机）用当前平台的插件发布产物运行含冒烟测试的完整测试。

  EasyTier 核心来源（每个 RID 依次尝试）：
    - 环境变量 EASYTIER_CORE_SRC_<RID 大写下划线>，如 EASYTIER_CORE_SRC_WIN_ARM64、EASYTIER_CORE_SRC_LINUX_X64、
      EASYTIER_CORE_SRC_OSX_ARM64（win-x64 兼容旧的 EASYTIER_CORE_SRC）；
    - -CoreCacheDir 下的 xcore\core-* 与 core-unpack\easytier-windows-x86_64（默认为本机离线缓存目录）。
  win-arm64 不复制 WinDivert64.sys（WinDivert 不支持 ARM64，官方 ARM64 核心包里只有占位文本）。

.PARAMETER Rids
  目标平台，默认 win-x64,win-arm64,linux-x64,linux-arm64,osx-x64,osx-arm64。

.PARAMETER ExtractRids
  打包后额外解压到 artifacts 下同名目录的平台，默认 win-arm64（只在本次 -Rids 包含该平台时生效）；传 @() 不解压。

.PARAMETER SkipTests
  跳过单元测试与发布后的冒烟测试。

.PARAMETER SkipPlugins
  不打包官方插件（默认会打包）。

.PARAMETER CoreCacheDir
  EasyTier 核心缓存目录（内含 xcore 与 core-unpack）。

.PARAMETER BuildTag
  传给 MSBuild 的 EtBuildTag，用于并行构建时隔离 obj/bin。

.PARAMETER UpdatesBaseUrl
  update.json 中附件地址的前缀，默认为更新仓库 v<版本> 标签的下载地址（本机测试时可改）。
#>
[CmdletBinding()]
param(
    [string[]]$Rids = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64'),
    [string[]]$ExtractRids = @('win-arm64'),
    [switch]$SkipTests,
    [switch]$SkipPlugins,
    [string]$CoreCacheDir = 'C:\Users\admin\AppData\Local\Packages\Claude_pzs8sxrjxfjjc\LocalCache\Local\EasytierExtBuild',
    [string]$BuildTag = '',
    [string]$UpdatesBaseUrl = ''
)

$ErrorActionPreference = 'Stop'

$Root = Split-Path -Parent $PSScriptRoot
# 本机离线缓存（.NET SDK 与 EasyTier 核心）：就是 -CoreCacheDir，存在 <缓存目录>\dotnet\dotnet.exe 时优先使用这个 SDK
$LocalOffline = $CoreCacheDir
$SupportedRids = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')
$MacAppName = 'EasyTier with Extension'

# -Rids / -ExtractRids 可能以 "win-x64,linux-x64" 单个字符串传入（pwsh -File）
$Rids = @($Rids | ForEach-Object { $_ -split '[,;\s]+' } | Where-Object { $_ } | Select-Object -Unique)
$ExtractRids = @($ExtractRids | ForEach-Object { $_ -split '[,;\s]+' } | Where-Object { $_ } | Select-Object -Unique)
foreach ($r in @($Rids) + @($ExtractRids)) {
    if ($r -notin $SupportedRids) { throw "不支持的 RID：$r（可选：$($SupportedRids -join ', ')）" }
}

# 主机平台：按操作系统架构（OSArchitecture）而不是进程架构判断，x64 仿真运行的 pwsh 在 ARM64 Windows 上也得到 win-arm64
function Get-HostRid {
    param(
        [string]$Os = $(if ($IsWindows) { 'windows' } elseif ($IsMacOS) { 'macos' } else { 'linux' }),
        [string]$Architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    )
    $arm64 = $Architecture -eq 'Arm64'
    switch ($Os) {
        'windows' { if ($arm64) { return 'win-arm64' } else { return 'win-x64' } }
        'macos' { if ($arm64) { return 'osx-arm64' } else { return 'osx-x64' } }
        default { if ($arm64) { return 'linux-arm64' } else { return 'linux-x64' } }
    }
}

# 包名（不含扩展名），与 ClientUpdateService.GetPackageFileName 一致，所有平台同一前缀
function Get-PackageBaseName {
    param([string]$Rid, [string]$Version)
    return "EasyTier-with-Extension-$Rid-v$Version"
}

# ---------- .NET SDK ----------
$LocalDotnet = Join-Path $LocalOffline 'dotnet\dotnet.exe'
if ($IsWindows -and (Test-Path $LocalDotnet)) {
    $env:DOTNET_ROOT = Join-Path $LocalOffline 'dotnet'
    $env:DOTNET_CLI_HOME = Join-Path $LocalOffline 'home'
    $Dotnet = $LocalDotnet
    Write-Host '使用本机离线 .NET SDK。'
}
else {
    $Dotnet = (Get-Command dotnet -ErrorAction Stop).Source
    Write-Host "使用系统 .NET SDK：$Dotnet"
}
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

$TagProps = @()
if ($BuildTag) { $TagProps += "-p:EtBuildTag=$BuildTag" }

# 测试工程的 Platform 必须与 dotnet 主机的架构一致：testhost 由该 dotnet 启动，
# ARM64 Windows 上的原生 arm64 SDK 运行 x64 testhost 需要另装 x64 运行时（通常没有），会直接失败。
# 按 dotnet 可执行文件 PE 头的 Machine 字段判断（x64 SDK 在 ARM64 上仿真运行时仍为 x64，与它能启动的 testhost 一致）。
function Get-DotnetTestPlatform {
    param([string]$DotnetPath)
    try {
        $fs = [System.IO.File]::OpenRead($DotnetPath)
        try {
            $br = [System.IO.BinaryReader]::new($fs)
            $fs.Position = 0x3C
            $peOffset = $br.ReadInt32()
            $fs.Position = $peOffset + 4
            $machine = $br.ReadUInt16()
        }
        finally { $fs.Dispose() }
        switch ($machine) {
            0xAA64 { return 'ARM64' }
            0x8664 { return 'x64' }
        }
    }
    catch {
        Write-Warning "无法读取 $DotnetPath 的 PE 头：$($_.Exception.Message)"
    }
    if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { return 'ARM64' }
    return 'x64'
}
$TestPlatformProps = @()
if ($IsWindows) {
    $TestPlatform = Get-DotnetTestPlatform -DotnetPath $Dotnet
    $TestPlatformProps = @("-p:Platform=$TestPlatform")
    Write-Host "测试平台：$TestPlatform"
}

# ---------- 版本号：APP_VERSION 环境变量 > Directory.Build.props 默认值 ----------
$Version = $null
if ($env:APP_VERSION -and $env:APP_VERSION.Trim()) {
    $Version = $env:APP_VERSION.Trim().TrimStart('v', 'V')
}
else {
    $props = Get-Content (Join-Path $Root 'Directory.Build.props') -Raw
    if ($props -match '<Version[^>]*>\s*([0-9][^<\s]*)\s*</Version>') { $Version = $Matches[1] }
}
if (-not $Version) { throw '无法确定版本号，请设置环境变量 APP_VERSION。' }
$VersionProps = @("-p:Version=$Version")
Write-Host "版本号：$Version"

# ---------- 目录 ----------
$Dist = Join-Path $Root 'dist'
$UpdatesRoot = Join-Path $Dist 'updates'
$Artifacts = Join-Path $Root 'artifacts'
$PluginArtifacts = Join-Path $Artifacts 'plugins'
$Stage = Join-Path $Artifacts '.stage'
$ToolsOut = Join-Path $Artifacts '.tools\DistPackager'
New-Item -ItemType Directory -Path $Artifacts, $PluginArtifacts -Force | Out-Null

# artifacts 只放本次打包的产物：先删掉以前留下的客户端包（含旧版本与旧的 EasyTierWithExtension 命名）、
# 解压出来的客户端目录（如 EasyTier-with-Extension-win-arm64-v<版本>/）与插件包（打包插件时），
# 免得手动上传 Release 时混进过期的包。Release 只应上传 release.yml 列出的六个客户端包。
$StalePackages = @(Get-ChildItem -Path $Artifacts -File -ErrorAction SilentlyContinue | Where-Object {
        ($_.Name -like 'EasyTierWithExtension-*' -or $_.Name -like 'EasyTier-with-Extension-*') -and
        ($_.Name -like '*.zip' -or $_.Name -like '*.tar.gz')
    })
$StalePackages += @(Get-ChildItem -Path $Artifacts -Directory -ErrorAction SilentlyContinue | Where-Object {
        $_.Name -match '^(EasyTierWithExtension|EasyTier-with-Extension)-.+-v\d'
    })
if (-not $SkipPlugins) {
    $StalePackages += @(Get-ChildItem -Path $PluginArtifacts -File -Filter '*.zip' -ErrorAction SilentlyContinue)
}
foreach ($StalePackage in $StalePackages) {
    Write-Host "清理旧产物：$($StalePackage.FullName)"
    Remove-Item -LiteralPath $StalePackage.FullName -Recurse -Force
}

$HostRid = Get-HostRid

# 注意：不能用 param / [Parameter] 声明（会让 -o 等参数被 PowerShell 当作公共参数 -OutVariable 的缩写）
function Invoke-Dotnet {
    & $Dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) 失败（退出码 $LASTEXITCODE）。" }
}

# 在目录（可含子目录）中找到包含 easytier-core[.exe] 的目录
function Find-CoreDirectory {
    param([string]$Path, [string]$Rid)
    if (-not $Path -or -not (Test-Path $Path)) { return $null }
    $coreName = if ($Rid -like 'win-*') { 'easytier-core.exe' } else { 'easytier-core' }
    if (Test-Path (Join-Path $Path $coreName)) { return (Resolve-Path $Path).Path }
    $hit = Get-ChildItem -Path $Path -Recurse -File -Filter $coreName -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($hit) { return $hit.DirectoryName }
    return $null
}

function Resolve-CoreSource {
    param([string]$Rid)
    $envName = 'EASYTIER_CORE_SRC_' + $Rid.ToUpperInvariant().Replace('-', '_')
    $candidates = @()
    $fromEnv = [Environment]::GetEnvironmentVariable($envName)
    if ($fromEnv) { $candidates += $fromEnv }
    if ($Rid -eq 'win-x64' -and $env:EASYTIER_CORE_SRC) { $candidates += $env:EASYTIER_CORE_SRC }
    if ($CoreCacheDir) {
        switch ($Rid) {
            'win-x64' { $candidates += (Join-Path $CoreCacheDir 'core-unpack\easytier-windows-x86_64') }
            'win-arm64' { $candidates += (Join-Path $CoreCacheDir 'xcore\core-windows-arm64') }
            'linux-x64' { $candidates += (Join-Path $CoreCacheDir 'xcore\core-linux-x86_64') }
            'osx-arm64' { $candidates += (Join-Path $CoreCacheDir 'xcore\core-macos-aarch64') }
            'osx-x64' { $candidates += (Join-Path $CoreCacheDir 'xcore\core-macos-x86_64') }
        }
    }
    foreach ($c in $candidates) {
        $dir = Find-CoreDirectory -Path $c -Rid $Rid
        if ($dir) { return $dir }
    }
    throw "找不到 $Rid 的 EasyTier 核心。请设置环境变量 $envName 指向含 easytier-core 的目录，或用 -CoreCacheDir 指定缓存目录。"
}

function Copy-CoreFiles {
    param([string]$Rid, [string]$Source, [string]$Destination)
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $isWin = $Rid -like 'win-*'
    $required = if ($isWin) { @('easytier-core.exe', 'easytier-cli.exe') } else { @('easytier-core', 'easytier-cli') }
    # WinDivert 不支持 ARM64：官方 win-arm64 核心包里的 WinDivert64.sys 只是几十字节的占位文本，不打进包里
    $optional = if ($Rid -eq 'win-arm64') { @('wintun.dll', 'Packet.dll') }
    elseif ($isWin) { @('wintun.dll', 'Packet.dll', 'WinDivert64.sys') }
    else { @() }
    foreach ($name in $required) {
        $src = Join-Path $Source $name
        if (-not (Test-Path $src)) { throw "核心目录缺少 $name：$Source" }
        Copy-Item $src (Join-Path $Destination $name) -Force
    }
    foreach ($name in $optional) {
        $src = Join-Path $Source $name
        if (-not (Test-Path $src)) { Write-Warning "核心目录缺少 $name（$Rid）。"; continue }
        # 小于 1 KB 的 .sys 不可能是真正的驱动（占位文本），跳过
        if ($name -like '*.sys' -and (Get-Item $src).Length -lt 1KB) {
            Write-Host "  跳过占位文件 $name（$((Get-Item $src).Length) 字节）。"
            continue
        }
        Copy-Item $src (Join-Path $Destination $name) -Force
    }
}

function Remove-RuntimePackFiles {
    param([string]$PublishDir)
    $depsFile = Get-ChildItem -Path $PublishDir -File -Filter '*.deps.json' | Select-Object -First 1
    if (-not $depsFile) { return }
    $doc = Get-Content $depsFile.FullName -Raw -Encoding utf8 | ConvertFrom-Json
    $runtimePacks = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    if ($doc.libraries) {
        foreach ($prop in $doc.libraries.PSObject.Properties) {
            # 只剥离主程序共享的 .NET 基础运行时（Microsoft.NETCore.App），保留插件独有的 WinRT 投影等（如 Microsoft.Windows.SDK.NET.Ref）
            if ($prop.Value.type -eq 'runtimepack' -and $prop.Name -like 'runtimepack.Microsoft.NETCore.App.*') {
                [void]$runtimePacks.Add($prop.Name)
            }
        }
    }
    $runtimeFiles = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    if ($doc.targets) {
        foreach ($targetProp in $doc.targets.PSObject.Properties) {
            foreach ($libProp in $targetProp.Value.PSObject.Properties) {
                if (-not $runtimePacks.Contains($libProp.Name)) { continue }
                foreach ($group in @('runtime', 'native', 'resources')) {
                    $g = $libProp.Value.$group
                    if (-not $g) { continue }
                    foreach ($f in $g.PSObject.Properties) {
                        $leaf = ($f.Name -replace '\\', '/').Split('/')[-1]
                        if ($leaf) { [void]$runtimeFiles.Add($leaf) }
                    }
                }
            }
        }
    }
    [void]$runtimeFiles.Add('createdump.exe')
    [void]$runtimeFiles.Add('createdump')
    # ScreenShare Windows 需要 --self-contained true + UseAppHost=true 才能运行 ILLink 裁剪，发布后顺带移除多余的 apphost
    $appHostName = ($depsFile.Name -replace '\.deps\.json$', '') + '.exe'
    [void]$runtimeFiles.Add($appHostName)
    foreach ($file in Get-ChildItem -Path $PublishDir -File) {
        if ($runtimeFiles.Contains($file.Name) -or $file.Extension -eq '.pdb') {
            Remove-Item -LiteralPath $file.FullName -Force
        }
    }
}

function Remove-DirectorySafe {
    param([string]$Path)
    if (Test-Path $Path) { Remove-Item $Path -Recurse -Force }
}

# RID 的处理器架构（DistPackager verify-arch 的 --arch）：win-arm64 → arm64，win-x64 → x64
function Get-RidArch {
    param([string]$Rid)
    return ($Rid -split '-', 2)[1]
}

# 把客户端包（.zip 或 .tar.gz）解压到 $Destination（先删除同名旧目录）
function Expand-PackageArchive {
    param([string]$Archive, [string]$Destination)
    Remove-DirectorySafe $Destination
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    if ($Archive -like '*.tar.gz') {
        Add-Type -AssemblyName System.Formats.Tar
        $fs = [System.IO.File]::OpenRead($Archive)
        try {
            $gz = [System.IO.Compression.GZipStream]::new($fs, [System.IO.Compression.CompressionMode]::Decompress)
            [System.Formats.Tar.TarFile]::ExtractToDirectory($gz, $Destination, $true)
        }
        finally { $fs.Dispose() }
    }
    else {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::ExtractToDirectory($Archive, $Destination)
    }
}

$StartedAt = Get-Date
try {
    # ---------- 打包工具 ----------
    Write-Host '[准备] 发布 DistPackager 打包工具...'
    Remove-DirectorySafe $ToolsOut
    Invoke-Dotnet publish (Join-Path $Root 'tools\DistPackager\DistPackager.csproj') -c Release --self-contained false @TagProps -o $ToolsOut
    $ToolDll = Join-Path $ToolsOut 'DistPackager.dll'
    function Invoke-DistPackager {
        & $Dotnet $ToolDll @args
        if ($LASTEXITCODE -ne 0) { throw "DistPackager $($args[0]) 失败（退出码 $LASTEXITCODE）。" }
    }

    # ---------- 单元测试 ----------
    if ($SkipTests) {
        Write-Host '[1] 已按 -SkipTests 跳过测试。'
    }
    elseif ($IsWindows) {
        Write-Host '[1] 运行单元测试与核心集成测试（不含已发布插件的冒烟测试）...'
        Invoke-Dotnet test (Join-Path $Root 'tests\EasyTierExt.Tests\EasyTierExt.Tests.csproj') -c Release @TestPlatformProps @TagProps --filter 'FullyQualifiedName!~Published'
    }
    else {
        Write-Host '[1] 非 Windows 主机：跳过单元测试（测试在 Windows 上运行）。'
    }

    # ---------- 客户端 ----------
    Remove-DirectorySafe $Stage
    New-Item -ItemType Directory -Path $Stage -Force | Out-Null
    New-Item -ItemType Directory -Path $Dist -Force | Out-Null
    $ExtractedDirs = @()

    foreach ($Rid in $Rids) {
        Write-Host "[客户端 $Rid] 解析 EasyTier 核心..."
        $CoreSrc = Resolve-CoreSource -Rid $Rid
        Write-Host "  核心来源：$CoreSrc"

        $RidDist = Join-Path $Dist $Rid
        if ($Rid -like 'win-*' -and (Test-Path $RidDist)) {
            # 有客户端正从 dist 运行时停止，避免删到一半留下残缺目录
            $Locked = Get-ChildItem $RidDist -Recurse -File -Include *.exe, *.dll, *.sys -ErrorAction SilentlyContinue | Where-Object {
                try { $s = [System.IO.File]::Open($_.FullName, 'Open', 'ReadWrite', 'None'); $s.Dispose(); $false } catch { $true }
            } | Select-Object -First 3
            if ($Locked) {
                throw "dist 中的文件正在使用（$(($Locked | ForEach-Object Name) -join ', ')），请先退出从 dist 运行的客户端后再打包。"
            }
        }
        Remove-DirectorySafe $RidDist
        # macOS：先发布到临时目录，组装 .app 后 dist/<rid>/ 只含 .app
        $PublishDir = if ($Rid -like 'osx-*') { Join-Path $Stage "app-$Rid" } else { $RidDist }
        Remove-DirectorySafe $PublishDir
        New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null

        Write-Host "[客户端 $Rid] 发布 EasyTierExt.App（自包含 + ReadyToRun）..."
        Invoke-Dotnet publish (Join-Path $Root 'src\EasyTierExt.App\EasyTierExt.App.csproj') `
            -c Release -r $Rid --self-contained true '-p:PublishReadyToRun=true' @VersionProps @TagProps -o $PublishDir

        Write-Host "[客户端 $Rid] 复制 EasyTier 核心..."
        Copy-CoreFiles -Rid $Rid -Source $CoreSrc -Destination (Join-Path $PublishDir 'core')

        if ((Test-Path (Join-Path $PublishDir 'plugins')) -or (Test-Path (Join-Path $PublishDir 'market'))) {
            throw "发布目录只能包含主程序与核心（发现 plugins 或 market 目录）：$PublishDir"
        }

        if ($Rid -like 'win-*') {
            # 防止 ARM64 包里混进 x64 原生文件（或反过来）：主程序、运行时与 core 下的所有 PE 文件都必须是目标架构
            Write-Host "[客户端 $Rid] 检查 PE 文件架构..."
            Invoke-DistPackager verify-arch --input $PublishDir --arch (Get-RidArch $Rid)
        }

        # 安装目录中的 install-manifest.json：记录 runtime 与 core 的指纹，客户端据此决定增量更新只下载哪些包
        Write-Host "[客户端 $Rid] 写入 install-manifest.json..."
        Invoke-DistPackager install-manifest --input $PublishDir --rid $Rid --version $Version

        # 与 ClientUpdateService.GetPackageFileName 一致（见 Get-PackageBaseName）
        $Base = Get-PackageBaseName -Rid $Rid -Version $Version
        if ($Rid -like 'osx-*') {
            Write-Host "[客户端 $Rid] 组装 $MacAppName.app..."
            New-Item -ItemType Directory -Path $RidDist -Force | Out-Null
            $IconArgs = @()
            $Icns = Join-Path $Root 'packaging\macos\AppIcon.icns'
            if (Test-Path $Icns) { $IconArgs = @('--icon', $Icns) }
            Invoke-DistPackager macapp --input $PublishDir --output $RidDist --version $Version @IconArgs
            Write-Host "[客户端 $Rid] 生成 $Base.zip..."
            $Pkg = Join-Path $Artifacts "$Base.zip"
            if (Test-Path $Pkg) { Remove-Item $Pkg -Force }
            Invoke-DistPackager zip --input $RidDist --output $Pkg
        }
        elseif ($Rid -like 'linux-*') {
            Write-Host "[客户端 $Rid] 生成 $Base.tar.gz..."
            # Linux 包附带安装 / 卸载脚本与桌面项模板
            $LinuxPkgSrc = Join-Path $Root 'packaging\linux'
            if (Test-Path $LinuxPkgSrc) {
                Get-ChildItem $LinuxPkgSrc -File | Where-Object { $_.Name -in @('install.sh', 'uninstall.sh', 'easytier-with-extension.desktop') } |
                    ForEach-Object { Copy-Item $_.FullName (Join-Path $PublishDir $_.Name) -Force }
            }
            $Pkg = Join-Path $Artifacts "$Base.tar.gz"
            if (Test-Path $Pkg) { Remove-Item $Pkg -Force }
            Invoke-DistPackager tar --input $PublishDir --output $Pkg --root "EasyTier-with-Extension-$Rid"
        }
        else {
            # Windows（3.0.2 起）：包根目录只放启动器 EasyTier.exe 与程序目录 app，解压后一眼能找到主程序；
            # 增量更新包仍按程序目录打包（见下），旧版本更新时按“唯一的子目录”找到 app
            Write-Host "[客户端 $Rid] 生成 $Base.zip（EasyTier.exe + app）..."
            $WinPkgDir = Join-Path $Stage "winpkg-$Rid"
            Remove-DirectorySafe $WinPkgDir
            New-Item -ItemType Directory -Path $WinPkgDir -Force | Out-Null
            Copy-Item -Path $PublishDir -Destination (Join-Path $WinPkgDir 'app') -Recurse -Force
            Invoke-DistPackager win-launcher --input (Join-Path $WinPkgDir 'app') --output (Join-Path $WinPkgDir 'EasyTier.exe')
            $Pkg = Join-Path $Artifacts "$Base.zip"
            if (Test-Path $Pkg) { Remove-Item $Pkg -Force }
            Invoke-DistPackager zip --input $WinPkgDir --output $Pkg
            Remove-DirectorySafe $WinPkgDir
        }
        Write-Host ("  -> {0}（{1:N1} MB）" -f $Pkg, ((Get-Item $Pkg).Length / 1MB))

        # 增量更新包：与完整包同一份目录、同样的包内路径
        Write-Host "[客户端 $Rid] 生成增量更新包..."
        $RidUpdates = Join-Path $UpdatesRoot $Rid
        Remove-DirectorySafe $RidUpdates
        $PartArgs = @('--rid', $Rid, '--version', $Version, '--output', $RidUpdates)
        if ($UpdatesBaseUrl) { $PartArgs += @('--base-url', $UpdatesBaseUrl) }
        if ($Rid -like 'osx-*') {
            Invoke-DistPackager update-parts --input $RidDist --base "$MacAppName.app/Contents/MacOS" @PartArgs
        }
        elseif ($Rid -like 'linux-*') {
            Invoke-DistPackager update-parts --input $PublishDir --root "EasyTier-with-Extension-$Rid" @PartArgs
        }
        else {
            Invoke-DistPackager update-parts --input $PublishDir @PartArgs
        }

        if ($Rid -in $ExtractRids) {
            # 解压刚生成的包本身（不是复制 dist），目录内容与发出去的包完全一致；release.yml 不上传这个目录
            $ExtractDir = Join-Path $Artifacts $Base
            Write-Host "[客户端 $Rid] 解压到 $ExtractDir..."
            Expand-PackageArchive -Archive $Pkg -Destination $ExtractDir
            $ExtractedDirs += $ExtractDir
        }
    }

    Invoke-DistPackager update-merge --input $UpdatesRoot --version $Version --output (Join-Path $UpdatesRoot 'update.json')

    # ---------- 官方插件 ----------
    if ($SkipPlugins) {
        Write-Host '[插件] 已按 -SkipPlugins 跳过。'
    }
    else {
        $OfficialPlugins = @(
            @{ Id = 'screen-share'; Dir = 'ScreenShare' },
            @{ Id = 'peer-speedtest'; Dir = 'PeerSpeedTest' },
            @{ Id = 'clipboard-share'; Dir = 'ClipboardShare' },
            @{ Id = 'mouse-share'; Dir = 'MouseShare' },
            @{ Id = 'file-share'; Dir = 'FileShare' },
            @{ Id = 'mcp-share'; Dir = 'McpShare' },
            @{ Id = 'remote-easytier'; Dir = 'RemoteEasyTier' },
            @{ Id = 'lan-optimizer'; Dir = 'LanOptimizer' }
        )
        $PluginFailures = @()
        foreach ($Rid in $Rids) {
            foreach ($Plugin in $OfficialPlugins) {
                $PluginSrc = Join-Path $Root ('plugins\' + $Plugin.Dir)
                $ManifestPath = Join-Path $PluginSrc 'manifest.json'
                $Manifest = Get-Content $ManifestPath -Raw -Encoding utf8 | ConvertFrom-Json
                if (-not $Manifest.platforms) { throw "插件清单缺少 platforms：$ManifestPath" }
                $Platforms = @($Manifest.platforms)
                if ($Rid -notin $Platforms) {
                    Write-Host "[插件 $($Plugin.Id) $Rid] manifest.platforms 不含该平台，跳过。"
                    continue
                }
                $PluginOut = Join-Path $Stage "plugins-$Rid\plugins\$($Plugin.Id)"
                Remove-DirectorySafe $PluginOut
                New-Item -ItemType Directory -Path $PluginOut -Force | Out-Null
                Write-Host "[插件 $($Plugin.Id) $Rid] 发布..."
                $CsprojPath = Join-Path $PluginSrc ($Plugin.Dir + '.csproj')
                $IsHostDotnet = ($Manifest.runtime -eq 'host-dotnet') -or ($Manifest.entry -like '*.dll')
                # 插件 csproj 按 -r 自动选择目标框架，不要加 -f
                if ($IsHostDotnet) {
                    # ScreenShare Windows 目标需要 ILLink 定向裁剪 65 MB 的 Microsoft.Windows.SDK.NET.dll，
                    # ILLink 要求 --self-contained true，发布后再剥离 deps.json 里的 runtimepack 文件以复用宿主运行时
                    $NeedsTrimThenStrip = ($Plugin.Id -eq 'screen-share') -and ($Rid -like 'win-*')
                    if ($NeedsTrimThenStrip) {
                        & $Dotnet publish $CsprojPath `
                            -c Release -r $Rid --self-contained true -p:PublishReadyToRun=false -p:UseAppHost=true `
                            -p:DebugType=none -p:DebugSymbols=false -p:SatelliteResourceLanguages=en%3Bzh-Hans @TagProps -o $PluginOut
                    }
                    else {
                        & $Dotnet publish $CsprojPath `
                            -c Release -r $Rid --self-contained false -p:UseAppHost=false `
                            -p:DebugType=none -p:DebugSymbols=false -p:SatelliteResourceLanguages=en%3Bzh-Hans @TagProps -o $PluginOut
                    }
                }
                else {
                    & $Dotnet publish $CsprojPath `
                        -c Release -r $Rid --self-contained true -p:PublishReadyToRun=true @TagProps -o $PluginOut
                }
                if ($LASTEXITCODE -ne 0) {
                    $PluginFailures += "$($Plugin.Id)/$Rid 发布失败（退出码 $LASTEXITCODE）"
                    Write-Warning $PluginFailures[-1]
                    continue
                }
                if ($IsHostDotnet -and ($Plugin.Id -eq 'screen-share') -and ($Rid -like 'win-*')) {
                    Remove-RuntimePackFiles -PublishDir $PluginOut
                }
                Copy-Item $ManifestPath (Join-Path $PluginOut 'manifest.json') -Force
                if ($Rid -like 'win-*') {
                    & $Dotnet $ToolDll verify-arch --input $PluginOut --arch (Get-RidArch $Rid)
                    if ($LASTEXITCODE -ne 0) {
                        $PluginFailures += "$($Plugin.Id)/$Rid 架构检查失败（发布目录含非 $(Get-RidArch $Rid) 的 PE 文件）"
                        Write-Warning $PluginFailures[-1]
                        continue
                    }
                }
                $PluginZip = Join-Path $PluginArtifacts "$($Plugin.Id)-$($Manifest.version)-$Rid.zip"
                if (Test-Path $PluginZip) { Remove-Item $PluginZip -Force }
                Invoke-DistPackager zip --input $PluginOut --output $PluginZip
                Write-Host ("  -> {0}（{1:N1} MB）" -f $PluginZip, ((Get-Item $PluginZip).Length / 1MB))
            }
        }
        if ($PluginFailures.Count -gt 0) {
            throw ("以下插件未能打包：`n  " + ($PluginFailures -join "`n  "))
        }

        # ---------- 发布后冒烟测试 ----------
        if (-not $SkipTests -and $IsWindows -and ($HostRid -in $Rids)) {
            Write-Host '[冒烟] 用已发布的插件运行完整测试（含 Published* 冒烟测试）...'
            $env:EASYTIER_SMOKE_PLUGIN_ROOT = Join-Path $Stage "plugins-$HostRid"
            $env:EASYTIER_SMOKE_HOST_RUNNER = Join-Path (Join-Path $Dist $HostRid) 'EasyTierClient.exe'
            Invoke-Dotnet test (Join-Path $Root 'tests\EasyTierExt.Tests\EasyTierExt.Tests.csproj') -c Release @TestPlatformProps @TagProps --no-build
        }
    }

    Write-Host ''
    Write-Host ('打包完成（用时 {0:N0} 秒）。' -f ((Get-Date) - $StartedAt).TotalSeconds)
    Write-Host "  dist：$Dist"
    Write-Host "  artifacts：$Artifacts"
    Write-Host "  增量更新包：$UpdatesRoot"
    foreach ($dir in $ExtractedDirs) {
        Write-Host "  已解压：$dir"
    }
}
finally {
    Remove-Item Env:EASYTIER_SMOKE_PLUGIN_ROOT -ErrorAction SilentlyContinue
    Remove-Item Env:EASYTIER_SMOKE_HOST_RUNNER -ErrorAction SilentlyContinue
    if (Test-Path $Stage) { Remove-Item $Stage -Recurse -Force -ErrorAction SilentlyContinue }
}
