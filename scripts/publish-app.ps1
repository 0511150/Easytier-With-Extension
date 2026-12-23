#requires -Version 7.0
<#
.SYNOPSIS
  EasyTier with Extension 本地一键构建并发布脚本（主程序 Release + 增量更新 Release，100% 本地构建，不依赖 GitHub Actions）。

.DESCRIPTION
  1. 自动下载并缓存 6 个平台的 EasyTier Core（win-x64 / win-arm64 / linux-x64 / linux-arm64 / osx-x64 / osx-arm64）；
  2. 调用 scripts/build-dist.ps1 -Rids win-x64,win-arm64,linux-x64,linux-arm64,osx-x64,osx-arm64 -SkipPlugins 交叉打包 6 个完整包，并同步产出 dist/updates/；
  3. 校验 6 个完整客户端包齐全，且 Linux 包内的 install.sh / uninstall.sh / *.desktop 为 LF 换行；
  4. 通过 gh release 上传 6 个完整包到主仓库（0511150/Easytier-With-Extension）v<版本>；
  5. 通过 DistPackager update-reuse 复用上一版未变动的 runtime / core 增量包链接，只上传有变动的增量包，最后上传 update.json 到增量更新仓库（0511150/Easytier-With-Extension-Updates）v<版本>。

.PARAMETER Version
  发布版本号（如 3.2.8，可带或不带 v 前缀）。留空则自动从 Directory.Build.props 读取 <Version>。

.PARAMETER CoreVersion
  EasyTier Core 版本标签，默认 v2.7.1。

.PARAMETER CoreCacheRoot
  EasyTier Core 本地缓存根目录，默认 %LOCALAPPDATA%\EasytierExtBuild\cores。

.PARAMETER MainRepo
  主程序 GitHub 仓库，默认 0511150/Easytier-With-Extension。

.PARAMETER UpdatesRepo
  增量更新 GitHub 仓库，默认 0511150/Easytier-With-Extension-Updates。

.PARAMETER SkipTests
  透传给 build-dist.ps1 跳过单元测试。

.PARAMETER SkipMainRelease
  跳过上传主仓库 Release（例如已传完主仓库，只补传增量更新）。

.PARAMETER SkipUpdatesRelease
  跳过上传增量更新仓库 Release。

.PARAMETER DryRun
  本地构建、校验并计算增量复用清单，但不向 GitHub 创建或上传任何 Release。
#>
[CmdletBinding()]
param(
    [string]$Version = '',
    [string]$CoreVersion = 'v2.7.1',
    [string]$CoreCacheRoot = '',
    [string]$MainRepo = '0511150/Easytier-With-Extension',
    [string]$UpdatesRepo = '0511150/Easytier-With-Extension-Updates',
    [switch]$SkipTests,
    [switch]$SkipMainRelease,
    [switch]$SkipUpdatesRelease,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot

# 补齐常用本机工具路径（dotnet / gh）
$extraPaths = @(
    (Join-Path $env:USERPROFILE '.dotnet'),
    'C:\Program Files\GitHub CLI'
) | Where-Object { Test-Path $_ }
if ($extraPaths.Count -gt 0) {
    $env:PATH = ($extraPaths -join [IO.Path]::PathSeparator) + [IO.Path]::PathSeparator + $env:PATH
}

if ([string]::IsNullOrWhiteSpace($CoreCacheRoot)) {
    $localBase = if ($env:LOCALAPPDATA) { $env:LOCALAPPDATA } else { Join-Path $HOME '.cache' }
    $CoreCacheRoot = Join-Path $localBase 'EasytierExtBuild\cores'
}

# ---------- 解析版本号 ----------
if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $Root 'Directory.Build.props'
    [xml]$propsXml = Get-Content -LiteralPath $propsPath -Encoding utf8
    $Version = ($propsXml.SelectSingleNode('//Version')?.InnerText ?? '').Trim()
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "无法从 $propsPath 读取 <Version>，请显式传入 -Version。"
    }
}
$AppVersion = $Version.Trim().TrimStart('v', 'V')
$ReleaseTag = "v$AppVersion"
$env:APP_VERSION = $AppVersion
Write-Host "=== 本地发布 EasyTier with Extension $ReleaseTag ==="

# ---------- 1. 下载并缓存 6 平台 EasyTier Core ----------
$coreVerDir = Join-Path $CoreCacheRoot $CoreVersion
New-Item -ItemType Directory -Path $coreVerDir -Force | Out-Null

$coreTargets = @(
    @{ Rid = 'WIN_X64';     Name = 'easytier-windows-x86_64' },
    @{ Rid = 'WIN_ARM64';   Name = 'easytier-windows-arm64' },
    @{ Rid = 'LINUX_X64';   Name = 'easytier-linux-x86_64' },
    @{ Rid = 'LINUX_ARM64'; Name = 'easytier-linux-aarch64' },
    @{ Rid = 'OSX_X64';     Name = 'easytier-macos-x86_64' },
    @{ Rid = 'OSX_ARM64';   Name = 'easytier-macos-aarch64' }
)

foreach ($t in $coreTargets) {
    $coreName = if ($t.Rid -like 'WIN_*') { 'easytier-core.exe' } else { 'easytier-core' }
    $dir = Join-Path $coreVerDir $t.Name
    $hit = if (Test-Path $dir) { Get-ChildItem -Path $dir -Recurse -File -Filter $coreName | Select-Object -First 1 } else { $null }
    if (-not $hit) {
        $url = "https://github.com/EasyTier/EasyTier/releases/download/$CoreVersion/$($t.Name)-$CoreVersion.zip"
        $zip = Join-Path $coreVerDir "$($t.Name)-$CoreVersion.zip"
        Write-Host "[核心] 下载 $url ..."
        Invoke-WebRequest -Uri $url -OutFile $zip
        if (Test-Path $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
        Expand-Archive -Path $zip -DestinationPath $dir -Force
        Remove-Item -LiteralPath $zip -Force -ErrorAction SilentlyContinue
        $hit = Get-ChildItem -Path $dir -Recurse -File -Filter $coreName | Select-Object -First 1
        if (-not $hit) { throw "$($t.Name) 压缩包内找不到 $coreName" }
    }
    else {
        Write-Host "[核心] 复用本地缓存：$($t.Name) ($($hit.DirectoryName))"
    }
    Set-Item -Path "Env:EASYTIER_CORE_SRC_$($t.Rid)" -Value $hit.DirectoryName
    if ($t.Rid -eq 'WIN_X64') {
        $env:EASYTIER_CORE_SRC = $hit.DirectoryName
    }
}

# ---------- 2. 本地跨平台构建 6 个完整包 + dist/updates/ ----------
$updatesBaseUrl = "https://github.com/$UpdatesRepo/releases/download/$ReleaseTag/"
$buildArgs = @(
    '-NoProfile', '-ExecutionPolicy', 'Bypass',
    '-File', (Join-Path $Root 'scripts\build-dist.ps1'),
    '-Rids', 'win-x64,win-arm64,linux-x64,linux-arm64,osx-x64,osx-arm64',
    '-SkipPlugins',
    '-UpdatesBaseUrl', $updatesBaseUrl
)
if ($SkipTests) {
    $buildArgs += '-SkipTests'
}
Write-Host "[构建] 运行 build-dist.ps1（6 平台完整包 + 增量包）..."
& pwsh @buildArgs
if ($LASTEXITCODE -ne 0) {
    throw "build-dist.ps1 执行失败（退出码 $LASTEXITCODE）。"
}

# ---------- 3. 校验客户端包（完整包命名与 Linux 脚本 LF 换行） ----------
Push-Location $Root
try {
    # BEGIN VERIFY_CLIENT_PACKAGES
    $ver = $env:APP_VERSION
    $expected = @(
        "EasyTier-with-Extension-win-x64-v$ver.zip",
        "EasyTier-with-Extension-win-arm64-v$ver.zip",
        "EasyTier-with-Extension-linux-x64-v$ver.tar.gz",
        "EasyTier-with-Extension-linux-arm64-v$ver.tar.gz",
        "EasyTier-with-Extension-osx-x64-v$ver.zip",
        "EasyTier-with-Extension-osx-arm64-v$ver.zip"
    )
    foreach ($name in $expected) {
        $p = Join-Path 'artifacts' $name
        if (-not (Test-Path $p)) { throw "缺少客户端包：$name" }
        Write-Host ("{0}  {1:N1} MB" -f $name, ((Get-Item $p).Length / 1MB))
    }
    # END VERIFY_CLIENT_PACKAGES

    Add-Type -AssemblyName System.Formats.Tar
    foreach ($linuxRid in @('linux-x64', 'linux-arm64')) {
        $checked = @()
        $fs = [System.IO.File]::OpenRead((Resolve-Path (Join-Path 'artifacts' "EasyTier-with-Extension-$linuxRid-v$ver.tar.gz")).Path)
        try {
            $gz = [System.IO.Compression.GZipStream]::new($fs, [System.IO.Compression.CompressionMode]::Decompress)
            $tar = [System.Formats.Tar.TarReader]::new($gz)
            while ($null -ne ($entry = $tar.GetNextEntry())) {
                if ($entry.Name -notmatch '/(install\.sh|uninstall\.sh|[^/]+\.desktop)$' -or $null -eq $entry.DataStream) { continue }
                $ms = [System.IO.MemoryStream]::new()
                $entry.DataStream.CopyTo($ms)
                if ([Array]::IndexOf($ms.ToArray(), [byte]13) -ge 0) { throw "$linuxRid 包中的 $($entry.Name) 含 CR（CRLF 换行）" }
                $checked += $entry.Name
            }
        }
        finally { $fs.Dispose() }
        if ($checked.Count -lt 3) { throw "$linuxRid 包中缺少安装脚本或桌面项（只找到：$($checked -join ', ')）" }
        Write-Host "$linuxRid 包脚本换行检查通过：$($checked -join ', ')"
    }

    $mainAssets = $expected | ForEach-Object { Join-Path (Join-Path $Root 'artifacts') $_ }

    # ---------- 4. 发布主程序 Release（6 个完整包） ----------
    if ($SkipMainRelease) {
        Write-Host "[主仓库] 已跳过上传主仓库 Release（-SkipMainRelease）。"
    }
    elseif ($DryRun) {
        Write-Host "[DryRun] 将向 $MainRepo 发布 $ReleaseTag，上传 6 个包："
        $mainAssets | ForEach-Object { Write-Host "  $_" }
    }
    else {
        Write-Host "[主仓库] 上传 6 个完整包到 $MainRepo ($ReleaseTag)..."
        & gh release view $ReleaseTag --repo $MainRepo *> $null
        if ($LASTEXITCODE -eq 0) {
            & gh release upload $ReleaseTag --repo $MainRepo --clobber @mainAssets
        }
        else {
            & gh release create $ReleaseTag --repo $MainRepo --title $ReleaseTag --generate-notes @mainAssets
        }
        if ($LASTEXITCODE -ne 0) {
            throw "主仓库 Release 上传失败（退出码 $LASTEXITCODE）。"
        }
    }

    # ---------- 5. 复用上一版增量包并发布到增量更新仓库 ----------
    if ($SkipUpdatesRelease) {
        Write-Host "[增量仓库] 已跳过上传增量更新 Release（-SkipUpdatesRelease）。"
    }
    else {
        $updatesDir = Join-Path $Root 'dist\updates'
        $manifestPath = Join-Path $updatesDir 'update.json'
        $toolDll = Join-Path $Root 'artifacts\.tools\DistPackager\DistPackager.dll'
        if (-not (Test-Path $manifestPath)) { throw "找不到 $manifestPath" }
        if (-not (Test-Path $toolDll)) { throw "找不到 $toolDll" }

        $tmpDir = Join-Path ([IO.Path]::GetTempPath()) ("et_updates_" + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $tmpDir -Force | Out-Null
        try {
            $reuseArgs = @('update-reuse', '--manifest', $manifestPath)
            $prevTag = (& gh release list --repo $UpdatesRepo --exclude-drafts --limit 30 --json tagName -q '.[].tagName' 2>$null |
                Where-Object { $_ -and $_ -ne $ReleaseTag } | Select-Object -First 1)
            if ($prevTag) {
                $prevDir = Join-Path $tmpDir 'prev'
                New-Item -ItemType Directory -Path $prevDir -Force | Out-Null
                & gh release download $prevTag --repo $UpdatesRepo --pattern 'update.json' --dir $prevDir *> $null
                $prevManifest = Join-Path $prevDir 'update.json'
                if ($LASTEXITCODE -eq 0 -and (Test-Path $prevManifest)) {
                    $reuseArgs += @('--previous', $prevManifest)
                    Write-Host "[增量仓库] 对照上一版 $prevTag 复用未变动的 runtime / core 链接..."
                }
            }

            $uploadListPath = Join-Path $tmpDir 'upload.txt'
            $reuseArgs += @('--upload-list', $uploadListPath)
            & dotnet $toolDll @reuseArgs
            if ($LASTEXITCODE -ne 0) {
                throw "DistPackager update-reuse 失败（退出码 $LASTEXITCODE）。"
            }

            $uploadFiles = @()
            foreach ($line in (Get-Content -LiteralPath $uploadListPath -Encoding utf8)) {
                $name = $line.Trim()
                if ([string]::IsNullOrWhiteSpace($name) -or $name -eq 'update.json') { continue }
                $hit = Get-ChildItem -Path $updatesDir -Recurse -File -Filter $name | Select-Object -First 1
                if (-not $hit) { throw "找不到增量包：$name" }
                $uploadFiles += $hit.FullName
            }

            if ($DryRun) {
                Write-Host "[DryRun] 将向 $UpdatesRepo 发布 $ReleaseTag，上传 $($uploadFiles.Count) 个增量包 + update.json："
                $uploadFiles | ForEach-Object { Write-Host "  $(Split-Path -Leaf $_)" }
                Write-Host "  update.json"
            }
            else {
                Write-Host "[增量仓库] 上传 $($uploadFiles.Count) 个增量包到 $UpdatesRepo ($ReleaseTag)..."
                & gh release view $ReleaseTag --repo $UpdatesRepo *> $null
                if ($LASTEXITCODE -eq 0) {
                    if ($uploadFiles.Count -gt 0) {
                        & gh release upload $ReleaseTag --repo $UpdatesRepo --clobber @uploadFiles
                        if ($LASTEXITCODE -ne 0) { throw "增量包上传失败（退出码 $LASTEXITCODE）。" }
                    }
                }
                else {
                    $notes = "EasyTier-with-Extension $ReleaseTag 的增量更新包（客户端自动使用，见主仓库 docs/BUILD.md）。"
                    & gh release create $ReleaseTag --repo $UpdatesRepo --title $ReleaseTag --notes $notes @uploadFiles
                    if ($LASTEXITCODE -ne 0) { throw "增量更新 Release 创建失败（退出码 $LASTEXITCODE）。" }
                }

                # 最后上传 update.json：客户端读到 update.json 时它引用的包都已就绪
                & gh release upload $ReleaseTag --repo $UpdatesRepo --clobber $manifestPath
                if ($LASTEXITCODE -ne 0) { throw "update.json 上传失败（退出码 $LASTEXITCODE）。" }
                Write-Host "[增量仓库] 已发布 $ReleaseTag 增量更新与 update.json。"
            }
        }
        finally {
            Remove-Item -LiteralPath $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    # ---------- 6. 上传完成后清理本地构建产物，释放磁盘空间 ----------
    if (-not $DryRun -and -not $SkipMainRelease -and -not $SkipUpdatesRelease) {
        Write-Host "[清理] 删除本地构建产物 dist/ 与 artifacts/ ..."
        foreach ($dirName in @('dist', 'artifacts')) {
            $dirPath = Join-Path $Root $dirName
            if (Test-Path $dirPath) {
                Remove-Item -LiteralPath $dirPath -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }
}
finally {
    Pop-Location
}

Write-Host "=== 完成 EasyTier with Extension $ReleaseTag 本地发布 ==="
