# EasyTier with Extension

[简体中文](README.md) | English

An easy-to-use desktop client for **EasyTier** on **Windows, Linux and macOS**. Put your computers on the same virtual LAN in a few clicks, then share screens, files, clipboards, mice and AI tools between them with plugins. Devices on all three platforms can join the same network and use each other's plugins.

- Unzip and run, no runtime to install
- Connect to several networks at once, each with its own switch
- Install plugins when you need them, update them in one click
- Built-in updates that keep your networks connected
- Interface in English and Simplified Chinese

## Download and install

Download the package for your system from [GitHub Releases](https://github.com/0511150/Easytier-With-Extension/releases):

| System | Download | How to run |
| --- | --- | --- |
| Windows 10 / 11 | `win-x64` (most PCs) or `win-arm64` (ARM PCs) | Unzip and double-click **EasyTier.exe**. It asks for administrator rights the first time only |
| Linux | `linux-x64` or `linux-arm64` | Unzip, run `./install.sh`, then open it from the app menu |
| macOS 12 or later | `osx-arm64` (Apple silicon) or `osx-x64` (Intel) | Unzip and drag **EasyTier with Extension** to Applications. The first time, right-click it and choose Open |

Plugins are not in the download. Install them from the **Plugin Center** inside the app.

## Getting started

1. Open the app, go to **Network Config** and create a network.
2. Enter a **network name** and **network secret** (use the same name and secret as your friends to join the same network), and a server address if you have one.
3. Turn the network on. Other devices on the network appear in **Overview**.
4. Install plugins from the **Plugin Center** for more features.

## Features

### Networks

- **Several networks at once**: each network is a card with its own switch; drag to reorder.
- **Device list**: online devices and their virtual IPs, grouped by network, with filtering and refresh.
- **Simple settings**: the basics need only a name, a secret and a server. Subnet proxy, port forwarding and access control live in Advanced settings, or edit the config file directly.
- **Fully trust this network**: tick it for networks that contain only your own devices, so plugins stop asking for confirmation. MCP Share and Mouse Share need it.
- **LAN games**: UDP broadcasts are forwarded by default so games can find each other's rooms.
- **Live log**: the network log is shown at the bottom of the page.

### Everyday use

- **System tray**: closing the window keeps the app in the tray. It can start with your computer and connect automatically.
- **Updates**: when a new version is out, **Update** appears in the top-left corner. One click updates without dropping your networks.
- **EasyTier core version**: click the version number to switch to any version, including betas.
- **Plugin windows**: right-click a plugin in the sidebar to open it in its own window.

### Plugin Center

- Official and third-party stores, with search and categories. Tags on each card show which networks a plugin suits.
- One-click install and update-all, and you can roll back to an older version.
- Optional GitHub download mirror, and import from a local .zip.

## Official plugins

Install them from **Plugin Center → Official Store**. All official plugins run on Windows, Linux and macOS.

| Plugin | What it does | Works on |
| --- | --- | --- |
| Screen Share | Low-latency screen sharing for several viewers, with sound and remote control | Public networks · [docs](plugins/ScreenShare/README.md) |
| File Share | Share files with chosen devices or everyone; they decide what to download; resumable | Public networks · [docs](plugins/FileShare/README.md) |
| Peer Speed Test | Measure latency, jitter and bandwidth to other devices, with live charts | Public networks · [docs](plugins/PeerSpeedTest/README.md) |
| Clipboard Share | Copy on one computer, paste on the others; keeps a clipboard history | Private networks · [docs](plugins/ClipboardShare/README.md) |
| Mouse Share | One keyboard and mouse for several computers; move the pointer across screen edges to switch | Private networks · [docs](plugins/MouseShare/README.md) |
| MCP Share | Manage the MCP servers of your AI apps (Claude Code, Codex and more) in one place, and share MCP servers, command-line tools and a shell between your devices | Private networks · [docs](plugins/McpShare/README.md) |
| EasyTier Server Manager | Install, configure and monitor EasyTier on Linux servers over SSH | No LAN needed · [docs](plugins/RemoteEasyTier/README.md) |

"Public networks" plugins work on any network. "Private networks" plugins need **Fully trust this network**. "No LAN needed" plugins don't use the virtual network.

The plugin docs linked above are in Chinese.

## FAQ

- **Why does Windows ask for administrator rights?** Creating the virtual network adapter needs them. You're asked once; after that the app starts as administrator automatically (you can turn this off in settings).
- **Linux / macOS asks for my password on first connect?** Also for the virtual adapter, and only once. See [the Linux and macOS guide](docs/Linux与macOS使用说明.md) (Chinese).
- **Screen sharing doesn't work?** It needs hardware video encoding/decoding on the graphics card. Virtual machines and remote desktop sessions usually can't. "Device capabilities" in the plugin's settings explains why.
- **Do plugins need anything extra?** Not on Windows. Some plugins on Linux / macOS need ffmpeg and similar tools; see Requirements below.

---

## Technical details

For people who want to dig deeper or contribute.

### Requirements

| Platform | Requirements |
| --- | --- |
| Windows | Windows 10 1809+ / Windows 11; x64 and ARM64 packages (the ARM64 core has no `WinDivert64.sys`, so features that rely on it are unavailable) |
| Linux | Mainstream distributions, x64 and ARM64; an X11 session is recommended (screen and mouse sharing are limited on Wayland); needs **polkit** or `setcap` on the core; needs system **libicu** |
| macOS | macOS 12+, Intel and Apple silicon |

Plugin dependencies (only if you use them):

- **Screen Share**: hardware codecs only, H.265 preferred, H.264 fallback. Built in on Windows (viewing H.265 needs "HEVC Video Extensions" from the Microsoft Store). Linux (X11) needs ffmpeg plus VA-API / NVENC drivers; remote cursor needs `libXfixes`, being controlled needs `libXtst`. macOS needs `brew install ffmpeg` (VideoToolbox).
- **Clipboard Share**: Linux needs `xclip` or `xsel`; `wl-clipboard` is recommended on Wayland.
- **Mouse Share**: Linux needs X11 with `libX11`, `libXtst`, `libXi`, `libXfixes`, `libXrandr`; macOS needs Accessibility and Input Monitoring permissions.

### Installation details

- **Windows**: the package root holds the launcher `EasyTier.exe` and the program folder `app\` (you can also run `app\EasyTierClient.exe`). The app asks for administrator rights at start: UAC the first time, then a "start without UAC" scheduled task, which you can turn off in settings.
- **Linux**: `./install.sh` installs to `~/.local/opt/easytier-with-extension` and adds a menu entry; `sudo ./install.sh --system` installs to `/opt`; `./uninstall.sh` removes it. You can also run `EasyTierClient` from the unpacked folder.
- **macOS**: if Gatekeeper blocks it, you can also run `xattr -dr com.apple.quarantine "EasyTier with Extension.app"`. See [packaging/macos/README.md](packaging/macos/README.md).

### Permissions

- **Windows**: the app runs as administrator and creates the adapter with WinTUN.
- **Linux**: the UI runs as a normal user. If you're root or `core/easytier-core` has `cap_net_admin`, the core starts directly; otherwise the first network start asks via `pkexec`, and a `--core-helper` privileged helper starts and stops cores. Or run `sudo setcap cap_net_admin,cap_net_raw+ep <install dir>/core/easytier-core` (`install.sh --setcap` does it for you).
- **macOS**: the first network start asks for an administrator password via `osascript` to start the privileged helper. Screen Share and Mouse Share also need Screen Recording / Accessibility / Input Monitoring.
- The helper talks to the UI over a Unix domain socket in the data folder's `run/` (token-authenticated). If the UI restarts for an update or crashes, cores keep running and the next UI takes them over.

### Network settings

- **Peer address**: pick the protocol on the left (TCP / UDP / QUIC / WS / WSS / FakeTCP) and enter only hosts on the right, comma-separated; leave it empty for a standalone network. Default ports: TCP / UDP 11010, WS 11011, WSS / QUIC 11012, FakeTCP 11013 (WSS also tries 443).
- **Address**: "DHCP" can take a range like `10.10.10.x` (core 2.7.1+), or use a static IPv4. Protocol `Default` / `KCP` / `QUIC`; new networks default to QUIC. "Compatibility mode" is on by default: it enables the userspace network stack for subnet and KCP proxies and binds to the physical adapter.
- **No listening ports by default**: new networks have empty `listeners`, so several networks can run together. To let other nodes connect to you directly, add listeners in Advanced settings, e.g. `tcp://0.0.0.0:11020` and `udp://0.0.0.0:11020`.
- **TUN adapter name**: `EasyTier_With_Extension` on Windows, `easytier_ext` on Linux, with `_2`, `_3` appended for extra networks; macOS assigns `utunN`.
- **Core versions**: manually installed versions are kept in `core-versions/` in the data folder and restored after an app update.
- **Autostart**: Task Scheduler (`EasyTierWithExtension_AutoStart`) on Windows, XDG autostart on Linux, a LaunchAgent on macOS. `--autostart` starts in the tray and connects networks marked "connect when the app starts".
- **Updates**: from this repository's GitHub Releases, verified by `SHA256`, optionally through a GitHub mirror prefix. Only changed parts are downloaded when possible (incremental update); any failure falls back to the full package.
- **Messages and logs**: messages appear in the top bar; full details go to `logs/client.log` in the data folder.

### Plugin system

- Plugins are separate processes that talk JSON-RPC 2.0 to the app over a named pipe (a Unix domain socket on Linux / macOS). The app draws their UI from a declarative description the plugin sends.
- Plugin packages install only through the Plugin Center (or a local .zip import) and are verified by `SHA256`. Official plugins are built by GitHub Actions in the [official registry repository](https://github.com/0511150/Easytier_Extension_v2_Registry), subscribed at `https://0511150.github.io/Easytier_Extension_v2_Registry/registry.json`. Anyone can run their own store from the same template (this repo's [`registry/`](registry/) is a copy).
- Registry schema v3 ships one package per platform (`win-x64` / `win-arm64` / `linux-x64` / `linux-arm64` / `osx-x64` / `osx-arm64`); on Windows ARM64, plugins with only an x64 package run under emulation.
- **Unified port 65000**: only TCP / UDP 65000 is opened on the virtual network; the app forwards traffic to plugins by service name. Old ports (39527, 39600, 39700, 39710, 39720, 39730) remain during a transition, see [docs/统一端口65000.md](docs/统一端口65000.md). Services published by MCP Share use 65001–65535.
- Child processes: a Job Object on Windows, a tracked process tree on Linux / macOS; all plugin processes end when the app exits. Embedded video: a native child window on Windows, shared-memory frames on Linux / macOS.

### Data folder

| Platform | Location |
| --- | --- |
| Windows | `%AppData%\Easytier_With_Extension\` |
| Linux | `$XDG_CONFIG_HOME` (default `~/.config`) `/Easytier_With_Extension/` |
| macOS | `~/Library/Application Support/Easytier_With_Extension/` |

```text
Easytier_With_Extension/
├── config/
│   ├── client.json                 # app settings and network configs
│   ├── networks/                   # core configs of running networks (deleted when stopped)
│   └── plugins_state.json          # plugin enabled state
├── plugins/                        # installed plugins
├── plugins_data/<plugin_id>/       # per-plugin data
└── run/                            # runtime files; cores/ holds core run records and logs
```

### Development

Developer docs are in Chinese.

| Doc | Contents |
| --- | --- |
| [docs/BUILD.md](docs/BUILD.md) | Build, test, packaging and release |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Architecture decisions and conventions |
| [docs/插件开发规范.md](docs/插件开发规范.md) | Plugin manifest, IPC, declarative UI, registry schema v3 |
| [registry/README.md](registry/README.md) | Running a plugin store |

Quick start: `dotnet build EasyTierExtension.sln -c Release`; package all platforms: `pwsh -NoProfile -File scripts/build-dist.ps1`; control gallery: `EasyTierClient --ui-gallery`.
