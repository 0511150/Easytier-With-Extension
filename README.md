# EasyTier with Extension

<p align="left">
  <a href="README.md"><img src="https://img.shields.io/badge/Language-English-7C5CFF?style=for-the-badge" alt="English" /></a>
  <a href="README.zh-CN.md"><img src="https://img.shields.io/badge/语言-简体中文-2B2B33?style=for-the-badge" alt="简体中文" /></a>
  <a href="https://0511150.github.io/Easytier-With-Extension/"><img src="https://img.shields.io/badge/Live_UI_Demo-Try_Online-22C55E?style=for-the-badge" alt="Live Interactive UI Demo" /></a>
</p>

> **Language / 语言**: **English** | [**简体中文**](README.zh-CN.md) · [**Live Interactive UI Demo**](https://0511150.github.io/Easytier-With-Extension/)

Cross-platform **EasyTier** desktop client (Windows / Linux / macOS) with a built-in plugin ecosystem.

## How to Use

1. **Download & Run** ([GitHub Releases](https://github.com/0511150/Easytier-With-Extension/releases)):
   - **Windows**: Unzip and run `EasyTier.exe` (prompts for admin once, then runs UAC-free).
   - **Linux**: Unzip, run `./install.sh`, launch from the app menu.
   - **macOS**: Drag to Applications; right-click → Open on first launch.
2. **Connect**: Open **Settings** → create a network → enter name, secret, and peer → toggle on.
3. **Install Plugins**: Open **Plugin Center** to install or update in one click (dependencies bundled).

## Features

### Client UI
- **Overview**: Multi-network cards with individual switches, drag reorder, peer list, and live logs.
- **Settings**: General network form, Advanced settings / TOML editor, Client settings (English / 简体中文 switcher, EasyTier core version manager, auto-start), and Runtime logs, plus "Fully trust this network" toggle.
- **Version history** in App Settings shows the current versions and up to 10 local snapshots from before client or plugin updates. Expand a snapshot to see installed plugin versions. A batch update counts once. Recording starts with the first launch of this feature.
- **Experience**: System tray, auto-start, zero-downtime updates, EasyTier core version switcher, pop-out plugin windows, prominent EN / 中文 language switcher.
- **Plugin Center**: Official & custom stores, search/filter, one-click updates, version rollback, local `.zip` import, GitHub mirror.

### Official Plugins (Cross-platform)

| Plugin | What it does | Network |
| --- | --- | --- |
| [Screen Share](plugins/ScreenShare/README.md) | Low-latency multi-viewer screen, audio & remote control | Public |
| [File Share](plugins/FileShare/README.md) | Share files with chosen peers or everyone, resumable | Public |
| [Peer Speed Test](plugins/PeerSpeedTest/README.md) | Latency, jitter & bandwidth with live charts | Public |
| [Clipboard Share](plugins/ClipboardShare/README.md) | Real-time text/image sync; click any history card to copy | Private |
| [Mouse Share](plugins/MouseShare/README.md) | One keyboard & mouse across computers via screen edges | Private |
| [MCP Share](plugins/McpShare/README.md) | Unified AI MCP manager; share MCP, CLI & shell across devices | Private |
| [Server Manager](plugins/RemoteEasyTier/README.md) | Manage EasyTier on Linux servers over SSH | No LAN |

> "Private" plugins require **Fully trust this network** in **Settings → General**.

## Notes

- **Zero-setup plugins**: FFmpeg (macOS/Linux), clipboard tools, and X11 client libraries are bundled inside plugin packages.
- **Windows Screen Share**: Uses system hardware codecs; automatically falls back to H.264 if HEVC is unavailable.
- **Linux**: X11 recommended (Screen/Mouse Share are limited on Wayland); GPU hardware encoding needs VA-API/NVENC drivers.
- **macOS**: Grant Screen Recording / Accessibility / Input Monitoring when prompted on first use.
