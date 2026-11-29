#!/usr/bin/env bash
# EasyTier with Extension 卸载脚本（Linux x64）
#
# 用法：
#   ./uninstall.sh                  卸载当前用户安装（~/.local/opt/easytier-with-extension）
#   sudo ./uninstall.sh --system    卸载系统安装（/opt/easytier-with-extension）；同时清理执行 sudo 的用户的开机自启项
#   ./uninstall.sh --purge          同时删除用户数据（~/.config/Easytier_With_Extension，含网络配置与已安装的插件；
#                                   与 --system 一起使用时删除的是执行 sudo 的用户的数据，其他用户的数据不受影响）
#   ./uninstall.sh --prefix DIR     卸载安装在指定目录的版本

set -euo pipefail

APP_ID="easytier-with-extension"
MODE="user"
PREFIX=""
PURGE="no"

while [ $# -gt 0 ]; do
    case "$1" in
        --system) MODE="system" ;;
        --purge) PURGE="yes" ;;
        --prefix) shift; PREFIX="${1:-}"; [ -n "$PREFIX" ] || { echo "错误：--prefix 需要目录参数" >&2; exit 2; } ;;
        -h|--help) sed -n '2,9p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "未知参数：$1（使用 --help 查看用法）" >&2; exit 2 ;;
    esac
    shift
done

if [ "$MODE" = "system" ]; then
    if [ "$(id -u)" -ne 0 ]; then
        echo "错误：--system 需要 root 权限，请使用 sudo ./uninstall.sh --system" >&2
        exit 1
    fi
    INSTALL_DIR="${PREFIX:-/opt/$APP_ID}"
    APPS_DIR="/usr/share/applications"
    BIN_DIR="/usr/local/bin"
else
    INSTALL_DIR="${PREFIX:-$HOME/.local/opt/$APP_ID}"
    APPS_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
    BIN_DIR="$HOME/.local/bin"
fi
# 去掉末尾的 /（开机自启项里记录的是 <安装目录>/EasyTierClient）
while [ "${#INSTALL_DIR}" -gt 1 ] && [ "${INSTALL_DIR%/}" != "$INSTALL_DIR" ]; do INSTALL_DIR="${INSTALL_DIR%/}"; done

# 先结束仍在运行的客户端与核心，避免删除后留下进程
if command -v pkill >/dev/null 2>&1; then
    pkill -f "$INSTALL_DIR/EasyTierClient" 2>/dev/null || true
fi

if [ -d "$INSTALL_DIR" ]; then
    # 安全检查：只删除确实包含客户端主程序的目录
    if [ -f "$INSTALL_DIR/EasyTierClient" ]; then
        rm -rf "$INSTALL_DIR"
        echo "已删除 $INSTALL_DIR"
    else
        echo "警告：$INSTALL_DIR 中没有 EasyTierClient，不像是本程序的安装目录，已跳过删除。" >&2
    fi
else
    echo "未找到安装目录 $INSTALL_DIR。"
fi

rm -f "$APPS_DIR/$APP_ID.desktop" && echo "已删除菜单项 $APPS_DIR/$APP_ID.desktop"
if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database "$APPS_DIR" >/dev/null 2>&1 || true
fi

if [ -L "$BIN_DIR/$APP_ID" ]; then
    rm -f "$BIN_DIR/$APP_ID" && echo "已删除命令 $BIN_DIR/$APP_ID"
fi

# 开机自启项与用户数据在各用户自己的 ~/.config 下（由客户端以普通用户身份写入）。
# sudo 会把 HOME 设为 /root：--system 时改用执行 sudo 的用户（SUDO_USER）的家目录
CONFIG_HOME="${XDG_CONFIG_HOME:-$HOME/.config}"
if [ "$MODE" = "system" ] && [ -n "${SUDO_USER:-}" ] && [ "$SUDO_USER" != "root" ]; then
    SUDO_HOME=""
    if command -v getent >/dev/null 2>&1; then
        SUDO_HOME="$(getent passwd "$SUDO_USER" 2>/dev/null | cut -d: -f6 || true)"
    fi
    if [ -n "$SUDO_HOME" ] && [ -d "$SUDO_HOME" ]; then
        case "${XDG_CONFIG_HOME:-}" in
            "$SUDO_HOME"/*) CONFIG_HOME="$XDG_CONFIG_HOME" ;;
            *) CONFIG_HOME="$SUDO_HOME/.config" ;;
        esac
    else
        echo "警告：找不到用户 $SUDO_USER 的家目录，只清理 $CONFIG_HOME 下的开机自启项与数据。" >&2
    fi
fi

# 开机自启（XDG autostart）。--system 时只删除指向本次卸载目录的自启项（该用户可能另有一份当前用户安装）
AUTOSTART="$CONFIG_HOME/autostart/$APP_ID.desktop"
if [ -f "$AUTOSTART" ]; then
    if [ "$MODE" != "system" ] || grep -F -- "$INSTALL_DIR/EasyTierClient" "$AUTOSTART" >/dev/null 2>&1; then
        rm -f "$AUTOSTART" && echo "已删除开机自启项 $AUTOSTART"
    else
        echo "开机自启项 $AUTOSTART 指向其他位置的安装，已保留。"
    fi
fi

DATA_DIR="$CONFIG_HOME/Easytier_With_Extension"
if [ "$PURGE" = "yes" ]; then
    if [ -d "$DATA_DIR" ]; then
        rm -rf "$DATA_DIR"
        echo "已删除用户数据 $DATA_DIR"
    fi
else
    echo "用户数据已保留（$DATA_DIR）；如需一并删除请加 --purge。"
fi

if [ "$MODE" = "system" ]; then
    echo "提示：只清理了 $CONFIG_HOME 下的开机自启项与数据。其他开启过开机自启的用户，请删除各自的 ~/.config/autostart/$APP_ID.desktop（或卸载前在客户端设置里关闭开机自启）。"
fi

echo "卸载完成。"
