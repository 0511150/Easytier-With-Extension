# 构建、打包与发布

面向开发者：如何构建、测试、打包与发布 EasyTier with Extension。架构约定见 [ARCHITECTURE.md](ARCHITECTURE.md)，插件开发见 [插件开发规范.md](插件开发规范.md)。

## 1. 环境与项目

需要 **.NET 10 SDK** 与 **PowerShell 7**（打包脚本）。解决方案可整体构建：

```powershell
dotnet build EasyTierExtension.sln -c Release
```

| 项目 | 说明 |
| --- | --- |
| `src/EasyTierExt.Contracts` | IPC 契约、清单与插件源模型、平台标识（`PluginPlatforms`）、数据目录规则（`AppDataPaths`） |
| `src/EasyTierExt.PluginKit` | 官方插件共用的运行时与互操作代码（连接宿主、事件分发、数据文件、对端确认、PNG、macOS Objective-C），见 [ARCHITECTURE.md](ARCHITECTURE.md) 第 4 节 |
| `src/EasyTierExt.HostCore` | 核心托管、特权助手、插件管理、插件中心、客户端更新 |
| `src/EasyTierExt.App` | Avalonia 界面（输出 `EasyTierClient`） |
| `plugins/*` | 四个官方插件 |
| `tests/EasyTierExt.Tests` | xUnit 测试（含 Avalonia 无界面测试与已发布插件的冒烟测试） |
| `tools/DistPackager` | 打包工具（tar / zip 权限位、macOS .app、PE 架构检查） |

- 本地构建时 obj / bin 放在系统临时目录 `EasytierExtXBuild/<EtBuildTag>/`（源码在 OneDrive 下，避免同步占用文件）；并行构建用 `-p:EtBuildTag=<标签>` 隔离。GitHub Actions 上使用默认位置。
- 解决方案的 `Any CPU` 配置按 SDK 的架构构建（ARM64 机器上得到原生 ARM64 程序），`x64` / `ARM64` 配置固定架构。
- 屏幕共享、共享鼠标、剪贴板共享插件多目标：Windows 目标（`-r win-*` 时自动选用）与 `net10.0`（Linux / macOS）。csproj 设置了 `EnableWindowsTargeting`，在 Linux / macOS 主机上也能交叉发布 win-x64 / win-arm64。插件发布只用 `-r <rid>`，**不要加 `-f`**。
- **插件包体积**：Windows 目标框架写成 `net10.0-windows10.0.x` 会带上 65 MB 的 WinRT 投影 `Microsoft.Windows.SDK.NET.dll`。共享鼠标与剪贴板共享只用 Win32 / 经典 COM，目标框架为 `net10.0-windows`；屏幕共享要用 Windows.Graphics.Capture（WinRT），保留 `net10.0-windows10.0.22621.0`，发布时只裁剪这一个程序集（其余程序集不裁剪），见 `plugins/ScreenShare/ScreenShare.csproj`。

## 2. 测试

```powershell
dotnet test tests/EasyTierExt.Tests/EasyTierExt.Tests.csproj -c Release -p:Platform=x64     # x64 机器
dotnet test tests/EasyTierExt.Tests/EasyTierExt.Tests.csproj -c Release -p:Platform=ARM64   # Windows on ARM（arm64 SDK）
```

- 测试工程的 `Platform` 必须与运行测试的 dotnet 架构一致（testhost 由它启动）；`build-dist.ps1` 读取 dotnet 可执行文件的 PE 头自动选择。
- 单元测试与冒烟测试在 Windows 主机上运行（测试各插件的 Windows 实现）；Linux / macOS 实现中的纯函数也在 Windows 上测试。
- `Published*` 冒烟测试启动已发布的插件：设置 `EASYTIER_SMOKE_PLUGIN_ROOT=<root>`，插件位于 `<root>/plugins/<id>/`（含 `manifest.json`）。未设置时跳过。
- 异步测试里等待条件用 `TestWait.UntilAsync`，不要用 `SpinWait.SpinUntil`（整套并行运行时会让线程池饥饿，测试偶发失败）。
- 插件源构建脚本的测试只用 Python 标准库：`python -m unittest discover -s registry/scripts -p "test_*.py"`。

## 3. 打包脚本

```powershell
pwsh -NoProfile -File scripts/build-dist.ps1                       # 全部平台：win-x64、win-arm64、linux-x64、linux-arm64、osx-x64、osx-arm64
pwsh -NoProfile -File scripts/build-dist.ps1 -Rids linux-x64       # 只打指定平台
pwsh -NoProfile -File scripts/build-dist.ps1 -SkipTests            # 跳过测试
pwsh -NoProfile -File scripts/build-dist.ps1 -SkipPlugins          # 不打包官方插件
pwsh -NoProfile -File scripts/build-dist.ps1 -ExtractRids win-arm64,win-x64   # 打包后解压哪些平台的包（默认 win-arm64）
```

流程：

1. （Windows 主机）运行单元测试与核心集成测试；
2. 对每个 RID 发布主程序到 `dist/<rid>/`（`dotnet publish -r <rid> --self-contained true -p:PublishReadyToRun=true`，可在 Windows 上交叉发布六个平台），复制该平台的核心到 `core/`，macOS 再组装 `.app`；Windows 发布目录（含 `core/`）用 `DistPackager verify-arch` 检查所有 PE 文件都是目标架构；
3. 生成 `artifacts/EasyTier-with-Extension-<rid>-v<版本>.zip`（Windows、macOS）或 `.tar.gz`（Linux，附带 `install.sh` / `uninstall.sh` / `.desktop` 模板）。可执行文件（ELF / Mach-O、`*.sh`、`EasyTierClient`、核心程序）带 `0755` 权限，其余 `0644`。包名与 `ClientUpdateService.GetPackageFileName` 一致；`-ExtractRids` 中的平台再把包解压到 `artifacts/<包名去掉扩展名>/`；
4. 把四个官方插件按 RID 发布并打包到 `artifacts/plugins/<id>-<版本>-<rid>.zip`（只打包 `manifest.platforms` 包含该 RID 的插件；Windows 插件同样做 `verify-arch` 检查）；
5. （Windows 主机）用当前平台的插件发布产物运行含 `Published*` 冒烟测试的完整测试。

脚本开始时会删除 `artifacts/` 下以前留下的客户端包、解压出来的客户端目录与插件包（`-SkipPlugins` 时保留插件包）。版本号取环境变量 `APP_VERSION`，缺省为 `Directory.Build.props` 中的 `Version`。`dist/` 与 `artifacts/` 不进版本库。

**.NET SDK**：优先使用 `-CoreCacheDir` 同级缓存里的离线 SDK（`<缓存目录>\dotnet\dotnet.exe`），否则用 PATH 上的 `dotnet`。

**EasyTier 核心来源**：每个 RID 先看环境变量 `EASYTIER_CORE_SRC_<RID 大写下划线>`（`EASYTIER_CORE_SRC_WIN_X64`、`..._WIN_ARM64`、`..._LINUX_X64`、`..._LINUX_ARM64`、`..._OSX_X64`、`..._OSX_ARM64`），再看 `-CoreCacheDir` 下的 `xcore\core-*`（win-arm64 为 `xcorere-windows-arm64`，linux-arm64 为 `xcorere-linux-aarch64`）与 `core-unpack\easytier-windows-x86_64`。只复制 `easytier-core`、`easytier-cli`，Windows 另含 `wintun.dll`、`Packet.dll`，win-x64 还有 `WinDivert64.sys`（官方 win-arm64 核心包里的 `WinDivert64.sys` 只是占位文本，WinDivert 不支持 ARM64，不复制）。官方核心 v2.6.4 下载地址：`https://github.com/EasyTier/EasyTier/releases/download/v2.6.4/easytier-<windows-x86_64|windows-arm64|linux-x86_64|linux-aarch64|macos-x86_64|macos-aarch64>-v2.6.4.zip`。

**换行**：`install.sh`、`uninstall.sh`、`.desktop` 必须是 LF 换行。`.gitattributes` 规定 `*.sh`、`*.desktop`、`*.py` 以 LF 检出，DistPackager 写包时也会把这些文件里的 CRLF 换成 LF，`release.yml` 发布前还会检查。

### 发布目录结构

```text
dist/win-x64/                       # Windows（win-arm64 同理，core 下没有 WinDivert64.sys）；zip 包内为启动器 EasyTier.exe + app\（即本目录，3.0.2 起）
├── EasyTierClient.exe
└── core/
    ├── easytier-core.exe           # EasyTier v2.6.4 核心
    ├── easytier-cli.exe
    └── wintun.dll / Packet.dll / WinDivert64.sys

dist/linux-x64/                     # Linux（打成 tar.gz，包内根目录 EasyTier-with-Extension-linux-x64/；linux-arm64 同理）
├── EasyTierClient
└── core/{easytier-core, easytier-cli}

dist/osx-arm64/EasyTier with Extension.app/   # macOS（osx-x64 同理）
└── Contents/
    ├── Info.plist
    └── MacOS/
        ├── EasyTierClient
        └── core/{easytier-core, easytier-cli}
```

核心必须位于主程序旁的 `core/` 目录（macOS 为 `Contents/MacOS/core/`）。

## 4. 发布

推送 `v*` 标签（或手动触发）后，`.github/workflows/release.yml` 在 `windows-latest` 上下载六个平台的核心、运行 `build-dist.ps1` 全部 RID，检查六个客户端包齐全、Linux 包脚本为 LF 换行，再上传到 GitHub Release，并通过 `secrets.DISPATCH_PAT` 自动触发增量更新仓库拆包。插件包由插件源仓库 `Easytier_Extension_v2_Registry` 构建（`registry/` 是它的副本，主仓库 `main` 分支的 `plugins/**`、`EasyTierExt.Contracts`、`EasyTierExt.PluginKit` 变更时由 `.github/workflows/dispatch-registry.yml` 通过同一个 `secrets.DISPATCH_PAT` 自动触发），作为该仓库 `packages` Release 的附件发布，不上传到本仓库的 Release。

**增量更新**：`build-dist.ps1` 同时为每个 RID 生成三类包到 `dist/updates/<rid>/`，合并出 `dist/updates/update.json`：

- `app-<rid>-v<版本>.zip`（Linux `.tar.gz`）：主程序自己的文件，不含 `core/` 与 .NET 运行时；
- `runtime-<rid>-<指纹前 12 位>.zip`：.NET 运行时文件（publish 输出 `*.deps.json` 中 runtimepack 项列出的文件）；
- `core-<rid>-<指纹前 12 位>.zip`：`core/` 目录。

指纹 = 组件全部文件按“相对路径 + SHA256”排序后再做一次 SHA256，归属与指纹规则在 `EasyTierExt.Contracts.Update.UpdatePackages`，打包与客户端共用。完整包内的 `install-manifest.json` 记录 runtime 与 core 的指纹和文件清单。主仓库 Release 仍只有六个完整包。主仓库 `release.yml` 发布 Release 后，用细粒度 PAT（`secrets.DISPATCH_PAT`，仅授 `Easytier-With-Extension-Updates` 与 `Easytier_Extension_v2_Registry` 两个仓库的 `Actions: Read and write` 权限）通过 `workflow_dispatch` 触发更新仓库 `0511150/Easytier-With-Extension-Updates` 的 `publish-updates.yml`（也可手动运行并指定标签），下载六个完整包，用该标签的 `DistPackager update-split` 拆出三类包（校验与包内 `install-manifest.json` 指纹一致），发布到同名 Release，最后上传 `update.json`。拆包工作流自身只用更新仓库的 `GITHUB_TOKEN`。指纹与上一版相同的 runtime / core 包不上传，`update.json` 指向旧 Release 的地址（`update-reuse`）。客户端读不到、对不上或下载失败时一律退回完整包（见 [ARCHITECTURE.md](ARCHITECTURE.md) 第 3 节第 10 条）。

**旧端口倒计时**：每发布一次 GitHub Release，就把 [统一端口65000.md](统一端口65000.md) 里的“剩余发布次数”减 1 并记一行；减到 0 后的下一个版本移除旧端口。

客户端更新只认本平台的包：`EasyTier-with-Extension-<rid>-v<版本>.zip`（Linux 为 `.tar.gz`）。Windows on ARM 上以 x64 仿真运行的客户端优先更新到 win-arm64 包（Release 里没有时仍用 win-x64 包），见 `PlatformInfo.ClientUpdateRids`。更新只重启界面与插件，运行中的核心不停止（见 [ARCHITECTURE.md](ARCHITECTURE.md) 第 3 节第 2、10 条）：Windows 更新脚本跳过内容相同的 `core\` 文件，把被占用且内容不同的旧文件改名为 `*.old-<时间戳>` 再复制，新界面启动时清理；调试时运行中核心的记录与日志在数据目录 `run/cores/`。

## 5. DistPackager

```text
DistPackager tar    --input <目录> --output <文件.tar.gz> [--root <包内根目录名>]
DistPackager zip    --input <目录> --output <文件.zip>    [--root <包内根目录名>]   # 权限写入 ExternalAttributes 高 16 位
DistPackager macapp --input <目录> --output <父目录> --version <版本号> [--icon <文件.icns>]
DistPackager verify-arch --input <目录> --arch <x64|arm64>   # 所有 .exe/.dll/.sys 的 PE Machine 必须是该架构（纯 IL 的 AnyCPU 程序集跳过）
DistPackager install-manifest --input <程序目录> --rid <rid> --version <版本号>                     # 写 install-manifest.json
DistPackager update-parts --input <目录> --rid <rid> --version <版本号> --output <目录> [--base <程序目录相对路径>] [--root <根目录名>] [--base-url <地址前缀>]
DistPackager update-merge --input dist/updates --version <版本号> --output <update.json>
DistPackager update-reuse --manifest <update.json> [--previous <上一版 update.json>] --upload-list <文件>
DistPackager update-split --package <完整客户端包> --rid <rid> --version <版本号> --output <目录> [--base-url <地址前缀>]
DistPackager win-launcher --input <程序目录> --output <EasyTier.exe>   # 复制 EasyTierClient.exe 并把程序路径改为 app\EasyTierClient.dll
```

Windows 包（3.0.2 起）：根目录只有启动器 `EasyTier.exe`（apphost 副本，运行 `app\` 里的程序）与程序目录 `app\`。程序目录仍是 `app\`，增量更新包按它打包（不含启动器，包内路径与之前相同），旧版本更新时按“唯一的子目录”找到它；更新后从启动器重启。

测试：`tests/EasyTierExt.Tests/DistPackagerTests.cs`、`DistPackagerVerifyArchTests.cs`、`IncrementalUpdateTests.cs`（测试工程引用了该工具项目并定义编译符号 `DISTPACKAGER_TESTS`）。

## 6. Windows on ARM64 注意事项

- x64 调用约定会把大于 8 字节的按值结构体参数传成指针，ARM64 不会。原生签名按值接收 `GUID`、`RECT` 等结构体的函数**不能**声明成 `ref`，否则在 x64 上碰巧能用、ARM64 原生进程一调用就崩溃（屏幕共享曾因 `MFTEnumEx` 这样崩溃）。`WindowsArm64AbiTests` 检查已知的这类声明。
- x64 机器上的测试测不出 ARM64 专有问题：发布 `-r win-arm64` 后在 ARM64 设备上运行 `Published*` 冒烟测试。
