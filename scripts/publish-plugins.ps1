#requires -Version 7.0
<#
.SYNOPSIS
  EasyTier 插件市场本地一键构建并发布脚本（本地构建插件 zip + 上传 packages Release + 直接推送 gh-pages，零 GitHub Actions）。

.DESCRIPTION
  1. 克隆或更新插件源仓库（0511150/Easytier_Extension_v2_Registry）到本地缓存目录；
  2. 若需要构建带 Linux 原生依赖的插件（screen-share / mouse-share / clipboard-share），自动准备或从已发布包缓存 native-deps；
  3. 运行 python scripts/build_registry.py --output site --previous-registry auto（支持 -Plugins 仅重编指定插件，其余直接沿用线上 registry.json）；
  4. 调用 publish_release_assets.py upload 将新打包的 .zip 上传到 packages Release（并从 site/ 清理 packages/）；
  5. 将 site/（registry.json + index.html）直接强推到 gh-pages 分支更新 GitHub Pages；
  6. 调用 publish_release_assets.py prune 清理不再被 registry.json 引用的旧包。

.PARAMETER Plugins
  可选：仅重新构建指定的插件 ID（如 -Plugins clipboard-share,lan-optimizer）；留空则构建全部插件。

.PARAMETER RegistryRepo
  插件市场 GitHub 仓库，默认 0511150/Easytier_Extension_v2_Registry。

.PARAMETER RegistryDir
  本地插件市场仓库目录，默认 %LOCALAPPDATA%\EasytierExtBuild\registry。

.PARAMETER NativeDepsDir
  Linux 插件原生依赖缓存目录（screen-share / mouse-share / clipboard-share），默认 %LOCALAPPDATA%\EasytierExtBuild\native-deps。

.PARAMETER UseLocalMainRepo
  对本仓库 plugins/ 下的官方插件直接使用当前本地工作区源码构建（无需先 push 到 GitHub）。

.PARAMETER NoPreservePublished
  不传 --preserve-published（允许同版本号重打包覆盖；默认保留已发布版本号的包以防误覆写）。

.PARAMETER DryRun
  仅本地构建并校验 site/，不上传 Release 资产，也不推送 gh-pages。
#>
[CmdletBinding()]
param(
    [string[]]$Plugins = @(),
    [string]$RegistryRepo = '0511150/Easytier_Extension_v2_Registry',
    [string]$RegistryDir = '',
    [string]$NativeDepsDir = '',
    [switch]$UseLocalMainRepo,
    [switch]$NoPreservePublished,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$MainRepoRoot = Split-Path -Parent $PSScriptRoot

$extraPaths = @(
    (Join-Path $env:USERPROFILE '.dotnet'),
    'C:\Program Files\GitHub CLI'
) | Where-Object { Test-Path $_ }
if ($extraPaths.Count -gt 0) {
    $env:PATH = ($extraPaths -join [IO.Path]::PathSeparator) + [IO.Path]::PathSeparator + $env:PATH
}

$localBase = if ($env:LOCALAPPDATA) { $env:LOCALAPPDATA } else { Join-Path $HOME '.cache' }
if ([string]::IsNullOrWhiteSpace($RegistryDir)) {
    $RegistryDir = Join-Path $localBase 'EasytierExtBuild\registry'
}
if ([string]::IsNullOrWhiteSpace($NativeDepsDir)) {
    $NativeDepsDir = Join-Path $localBase 'EasytierExtBuild\native-deps'
}

$Plugins = @($Plugins | ForEach-Object { $_ -split '[,;\s]+' } | Where-Object { $_ } | Select-Object -Unique)

function Resolve-PythonCommand {
    $embedExe = Join-Path $localBase 'EasytierExtBuild\python\python.exe'
    $candidates = @(@('python'), @('py', '-3'), @('python3'))
    if (Test-Path $embedExe) { $candidates = ,@($embedExe) + $candidates }
    foreach ($candidate in $candidates) {
        try {
            $exe = $candidate[0]
            $extra = if ($candidate.Count -gt 1) { $candidate[1..($candidate.Count - 1)] } else { @() }
            $ver = & $exe @extra --version 2>&1
            if ($LASTEXITCODE -eq 0 -and "$ver" -match '^Python 3\.') {
                return ,$candidate
            }
        }
        catch { }
    }
    if ($IsWindows) {
        $pyDir = Join-Path $localBase 'EasytierExtBuild\python'
        $zipUrl = 'https://www.python.org/ftp/python/3.12.9/python-3.12.9-embed-amd64.zip'
        $zipPath = Join-Path ([IO.Path]::GetTempPath()) 'python-3.12.9-embed-amd64.zip'
        Write-Host "[Python] 本机未安装 Python 3，自动下载便携版 Python 3.12 到 $pyDir ..."
        Invoke-WebRequest -Uri $zipUrl -OutFile $zipPath -TimeoutSec 120
        New-Item -ItemType Directory -Path $pyDir -Force | Out-Null
        Expand-Archive -Path $zipPath -DestinationPath $pyDir -Force
        Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
        if (Test-Path $embedExe) {
            return ,@($embedExe)
        }
    }
    throw "未找到可用的 Python 3。请先安装 Python 3 后再运行 publish-plugins.ps1。"
}

$PythonCmd = Resolve-PythonCommand
$PythonExe = $PythonCmd[0]
$PythonPreArgs = if ($PythonCmd.Count -gt 1) { $PythonCmd[1..($PythonCmd.Count - 1)] } else { @() }

# ---------- 1. 准备本地插件源仓库 ----------
if (-not (Test-Path (Join-Path $RegistryDir '.git'))) {
    Write-Host "[插件源] 克隆 $RegistryRepo 到 $RegistryDir ..."
    New-Item -ItemType Directory -Path (Split-Path -Parent $RegistryDir) -Force | Out-Null
    & git clone "https://github.com/$RegistryRepo.git" $RegistryDir
    if ($LASTEXITCODE -ne 0) { throw "克隆 $RegistryRepo 失败。" }
}
else {
    Write-Host "[插件源] 更新本地仓库 $RegistryDir ..."
    & git -C $RegistryDir fetch origin main
    & git -C $RegistryDir checkout main
    & git -C $RegistryDir pull --ff-only origin main
    if ($LASTEXITCODE -ne 0) { throw "更新 $RegistryDir 失败。" }
}

# ---------- 2. 自动补齐 Linux 原生依赖缓存（从线上已发布的 Linux 包提取 native/，避免 Windows 本地缺 .so） ----------
$nativePlugins = @('screen-share', 'mouse-share', 'clipboard-share')
$needNative = if ($Plugins.Count -eq 0) { $nativePlugins } else { @($Plugins | Where-Object { $_ -in $nativePlugins }) }
if ($needNative.Count -gt 0) {
    $missingNative = @()
    foreach ($pluginId in $needNative) {
        foreach ($rid in @('linux-x64', 'linux-arm64')) {
            $pdir = Join-Path $NativeDepsDir "$pluginId\$rid"
            if (-not (Test-Path $pdir) -or -not (Get-ChildItem -Path $pdir -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 1)) {
                $missingNative += @{ Id = $pluginId; Rid = $rid; Dir = $pdir }
            }
        }
    }
    if ($missingNative.Count -gt 0) {
        Write-Host "[原生依赖] 本地缓存缺少 $($missingNative.Count) 组 Linux native-deps，尝试从线上已发布包提取..."
        $regUrl = "https://0511150.github.io/Easytier_Extension_v2_Registry/registry.json"
        $liveReg = Invoke-RestMethod -Uri $regUrl -TimeoutSec 30
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        foreach ($item in $missingNative) {
            $entry = $liveReg.plugins | Where-Object { $_.id -eq $item.Id } | Select-Object -First 1
            $pkg = $entry?.packages?."$($item.Rid)"
            if (-not $pkg?.download_url) { continue }
            $tmpZip = Join-Path ([IO.Path]::GetTempPath()) ("et_nat_" + [Guid]::NewGuid().ToString('N') + '.zip')
            try {
                Invoke-WebRequest -Uri $pkg.download_url -OutFile $tmpZip -TimeoutSec 120
                $zip = [System.IO.Compression.ZipFile]::OpenRead($tmpZip)
                try {
                    foreach ($ze in $zip.Entries) {
                        if ([string]::IsNullOrEmpty($ze.Name)) { continue }
                        if ($ze.FullName -notlike 'native/*' -and $ze.FullName -notlike 'runtimes/*') { continue }
                        $dest = Join-Path $item.Dir ($ze.FullName -replace '/', '\')
                        New-Item -ItemType Directory -Path (Split-Path -Parent $dest) -Force | Out-Null
                        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($ze, $dest, $true)
                    }
                }
                finally { $zip.Dispose() }
                Write-Host "  已缓存 $($item.Id)/$($item.Rid)"
            }
            catch {
                Write-Warning "  提取 $($item.Id)/$($item.Rid) 失败：$($_.Exception.Message)"
            }
            finally {
                Remove-Item -LiteralPath $tmpZip -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

# ---------- 3. 运行 build_registry.py ----------
$siteDir = Join-Path $RegistryDir 'site'
if (Test-Path $siteDir) { Remove-Item -LiteralPath $siteDir -Recurse -Force }

$pyArgs = @(
    (Join-Path $RegistryDir 'scripts\build_registry.py'),
    '--config', (Join-Path $RegistryDir 'registry.config.json'),
    '--plugins-dir', (Join-Path $RegistryDir 'plugins'),
    '--output', $siteDir,
    '--previous-registry', 'auto'
)
if (-not $NoPreservePublished) {
    $pyArgs += '--preserve-published'
}
if (Test-Path $NativeDepsDir) {
    $pyArgs += @('--native-deps', $NativeDepsDir)
}
if ($Plugins.Count -gt 0) {
    $pyArgs += @('--only', ($Plugins -join ','))
}
if ($UseLocalMainRepo) {
    foreach ($manifest in (Get-ChildItem -Path (Join-Path $MainRepoRoot 'plugins') -Recurse -Filter 'manifest.json')) {
        $m = Get-Content -LiteralPath $manifest.FullName -Raw -Encoding utf8 | ConvertFrom-Json
        if ($m.id -and ($Plugins.Count -eq 0 -or $m.id -in $Plugins)) {
            $pyArgs += @('--local-source', "$($m.id)=$MainRepoRoot")
        }
    }
}

Write-Host "[构建] 运行 build_registry.py $(if ($Plugins.Count -gt 0) { "(仅: $($Plugins -join ', '))" } else { '(全部插件)' })..."
& $PythonExe @PythonPreArgs @pyArgs
if ($LASTEXITCODE -ne 0) { throw "build_registry.py 失败（退出码 $LASTEXITCODE）。" }

if ($DryRun) {
    Write-Host "[DryRun] 本地构建完成，产物位于：$siteDir"
    exit 0
}

# ---------- 4. 上传插件 .zip 到 packages Release ----------
$token = (& gh auth token).Trim()
if ([string]::IsNullOrWhiteSpace($token)) { throw "未获取到 gh auth token，请先运行 gh auth login。" }
$env:GITHUB_TOKEN = $token

Write-Host "[发布] 上传新插件包到 $RegistryRepo (packages Release)..."
& $PythonExe @PythonPreArgs (Join-Path $RegistryDir 'scripts\publish_release_assets.py') --config (Join-Path $RegistryDir 'registry.config.json') upload --site $siteDir
if ($LASTEXITCODE -ne 0) { throw "publish_release_assets.py upload 失败（退出码 $LASTEXITCODE）。" }

# ---------- 5. 直接推送 site/ 到 gh-pages 分支（零 GitHub Actions） ----------
Write-Host "[Pages] 推送 site/ 到 $RegistryRepo gh-pages 分支..."
$pagesTmp = Join-Path ([IO.Path]::GetTempPath()) ("et_ghpages_" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $pagesTmp -Force | Out-Null
try {
    Copy-Item -Path (Join-Path $siteDir '*') -Destination $pagesTmp -Recurse -Force
    New-Item -ItemType File -Path (Join-Path $pagesTmp '.nojekyll') -Force | Out-Null
    & git -C $pagesTmp init -b gh-pages
    & git -C $pagesTmp config user.name 'EasyTier Local Publisher'
    & git -C $pagesTmp config user.email 'noreply@easytier.local'
    & git -C $pagesTmp add -A
    & git -C $pagesTmp commit -m "Publish registry $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
    & git -C $pagesTmp remote add origin "https://github.com/$RegistryRepo.git"
    & git -C $pagesTmp push --force origin gh-pages:gh-pages
    if ($LASTEXITCODE -ne 0) { throw "推送 gh-pages 失败（退出码 $LASTEXITCODE）。" }
}
finally {
    Remove-Item -LiteralPath $pagesTmp -Recurse -Force -ErrorAction SilentlyContinue
}

# ---------- 6. 清理不再被引用的旧包与本地临时构建产物 ----------
Write-Host "[清理] 清理 packages Release 中未被引用的旧资产..."
& $PythonExe @PythonPreArgs (Join-Path $RegistryDir 'scripts\publish_release_assets.py') --config (Join-Path $RegistryDir 'registry.config.json') prune --registry (Join-Path $siteDir 'registry.json')
if ($LASTEXITCODE -ne 0) { Write-Warning "prune 返回退出码 $LASTEXITCODE（不影响已发布的 registry.json）。" }

if (Test-Path $siteDir) {
    Write-Host "[清理] 删除本地构建输出 $siteDir ..."
    Remove-Item -LiteralPath $siteDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "=== 插件市场本地发布完成 ==="
