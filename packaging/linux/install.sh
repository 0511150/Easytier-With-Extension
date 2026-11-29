#!/usr/bin/env bash
# EasyTier with Extension 安装脚本（Linux x64）
#
# 用法：
#   ./install.sh                 安装到 ~/.local/opt/easytier-with-extension（当前用户，无需 root）
#   sudo ./install.sh --system   安装到 /opt/easytier-with-extension（所有用户，程序文件属于 root）
#   ./install.sh --setcap        同时给 core/easytier-core 授予网络管理能力（需要 root，会调用 sudo）
#   ./install.sh --no-setcap     不询问 setcap
#   ./install.sh --prefix DIR    安装到 DIR（DIR 就是最终的安装目录，例如 /opt/easytier-with-extension，不是它的上级目录）；
#                                DIR 必须不存在、为空，或是本程序以前的安装，否则拒绝安装
#
# 关于 setcap（可选）：
#   EasyTier 核心需要创建 TUN 虚拟网卡，普通用户没有这个权限。有两种办法：
#   1) 默认：第一次启动网络时由 pkexec 弹出系统授权窗口（需要已安装 polkit），之后本次运行内不再询问；
#   2) 对核心执行 setcap cap_net_admin,cap_net_raw+ep，授予“管理网络接口”和“使用原始套接字”两项能力，
#      之后普通用户直接启动核心，不再弹授权窗口。代价是任何能执行该文件的本机用户都能用它创建网卡。
#   更新客户端会替换核心文件，能力标记会丢失，需要重新执行本脚本或 setcap。
#   当前用户安装时程序文件属于当前用户：授权后以 root 运行的助手与核心来自该目录，以当前用户身份运行的其他程序
#   可以改写它们。多用户或安全要求高的机器请用 --system 安装（程序文件属于 root，普通用户不可改写）。

set -euo pipefail

APP_ID="easytier-with-extension"
SRC_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"

MODE="user"
PREFIX=""
SETCAP="ask"

while [ $# -gt 0 ]; do
    case "$1" in
        --system) MODE="system" ;;
        --setcap) SETCAP="yes" ;;
        --no-setcap) SETCAP="no" ;;
        --prefix) shift; PREFIX="${1:-}"; [ -n "$PREFIX" ] || { echo "错误：--prefix 需要目录参数" >&2; exit 2; } ;;
        -h|--help) sed -n '2,19p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "未知参数：$1（使用 --help 查看用法）" >&2; exit 2 ;;
    esac
    shift
done

if [ ! -f "$SRC_DIR/EasyTierClient" ]; then
    echo "错误：在 $SRC_DIR 中找不到 EasyTierClient，请在解压后的安装包目录里运行本脚本。" >&2
    exit 1
fi
if [ ! -f "$SRC_DIR/core/easytier-core" ]; then
    echo "错误：在 $SRC_DIR/core 中找不到 easytier-core，安装包不完整。" >&2
    exit 1
fi

if [ "$MODE" = "system" ]; then
    if [ "$(id -u)" -ne 0 ]; then
        echo "错误：--system 需要 root 权限，请使用 sudo ./install.sh --system" >&2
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

# 路径会写进菜单项的 Exec= / Path= 并经 sed 替换：拒绝含这些特殊字符的目录，而不是生成错误的菜单项
case "$INSTALL_DIR" in
    *[\|\&\\\"\`\$%]* | *$'\n'* | *$'\r'* | *$'\t'*)
        echo "错误：安装目录不能包含 | & \\ \" \` \$ % 或换行、制表符：$INSTALL_DIR" >&2
        exit 2
        ;;
esac

# 规范化为绝对路径（不要求目录已存在；已存在的部分解析符号链接）
resolve_dir() {
    local p="$1" rest=""
    case "$p" in /*) ;; *) p="$(pwd -P)/$p" ;; esac
    while [ "${#p}" -gt 1 ] && [ "${p%/}" != "$p" ]; do p="${p%/}"; done
    while [ ! -d "$p" ]; do
        rest="/$(basename "$p")$rest"
        p="$(dirname "$p")"
    done
    p="$(cd "$p" && pwd -P)"
    [ "$p" = "/" ] && p=""
    printf '%s%s\n' "$p" "$rest"
}
INSTALL_DIR="$(resolve_dir "$INSTALL_DIR")"
[ -n "$INSTALL_DIR" ] || INSTALL_DIR="/"

echo "安装目录：$INSTALL_DIR"

# 安装前会清空安装目录：拒绝根目录、系统目录与家目录，以及与安装包目录互相包含的位置
HOME_REAL="$(cd "${HOME:-/}" 2>/dev/null && pwd -P || printf '%s' "${HOME:-/}")"
case "$INSTALL_DIR" in
    / | /bin | /boot | /dev | /etc | /home | /lib | /lib32 | /lib64 | /libx32 | /media | /mnt | /opt | /proc | /root | /run | /sbin | \
    /snap | /srv | /sys | /tmp | /usr | /usr/bin | /usr/sbin | /usr/lib | /usr/lib32 | /usr/lib64 | /usr/libexec | /usr/include | \
    /usr/share | /usr/src | /usr/local | /usr/local/bin | /usr/local/sbin | /usr/local/lib | /usr/local/share | /usr/local/etc | \
    /usr/local/include | /usr/local/src | /var | /var/lib | /var/opt | /var/tmp | /var/log | /var/cache)
        echo "错误：不能安装到系统目录 $INSTALL_DIR，请指定一个专用目录，例如 /opt/$APP_ID。" >&2
        exit 2
        ;;
esac
if [ "$INSTALL_DIR" = "$HOME_REAL" ] || [ "$INSTALL_DIR" = "$HOME_REAL/.local" ] || [ "$INSTALL_DIR" = "$HOME_REAL/.local/opt" ] || \
   [ "$INSTALL_DIR" = "$HOME_REAL/.local/share" ] || [ "$INSTALL_DIR" = "$HOME_REAL/.local/bin" ] || [ "$INSTALL_DIR" = "$HOME_REAL/.config" ]; then
    echo "错误：不能安装到 $INSTALL_DIR（会清空该目录），请指定一个专用目录，例如 $HOME_REAL/.local/opt/$APP_ID。" >&2
    exit 2
fi
if [ "$INSTALL_DIR" != "$SRC_DIR" ]; then
    case "$SRC_DIR/" in
        "$INSTALL_DIR"/*) echo "错误：安装包位于安装目录 $INSTALL_DIR 之内，安装会删除安装包本身。请把安装包解压到其他位置。" >&2; exit 2 ;;
    esac
    case "$INSTALL_DIR/" in
        "$SRC_DIR"/*) echo "错误：安装目录 $INSTALL_DIR 位于安装包目录之内，请指定其他位置。" >&2; exit 2 ;;
    esac
fi

# 已存在的目录只有在为空、或确实是本程序以前的安装时才会被清空
if [ "$INSTALL_DIR" != "$SRC_DIR" ] && [ -e "$INSTALL_DIR" ]; then
    if [ ! -d "$INSTALL_DIR" ] || [ -L "$INSTALL_DIR" ]; then
        echo "错误：$INSTALL_DIR 不是目录。" >&2
        exit 2
    fi
    if [ -n "$(ls -A "$INSTALL_DIR" 2>/dev/null)" ]; then
        if [ ! -f "$INSTALL_DIR/EasyTierClient" ] || [ ! -f "$INSTALL_DIR/core/easytier-core" ]; then
            echo "错误：$INSTALL_DIR 不为空，且不是本程序以前的安装（缺少 EasyTierClient 或 core/easytier-core）。" >&2
            echo "      为避免误删其中的文件，已停止安装。--prefix 的参数是最终的安装目录，请指定一个新的或空的目录。" >&2
            exit 2
        fi
    fi
fi

# 运行时依赖提示（自包含程序仍需要系统的 ICU 库）。
# 不能写成 ldconfig -p | grep -q：grep -q 匹配后立即退出，ldconfig 继续写管道会收到 SIGPIPE，
# 在 pipefail 下整个管道算作失败，装了 libicu 也会误报。Debian 普通用户的 PATH 不含 /sbin，所以另外直接查找 ldconfig 与库文件。
has_libicu() {
    local ldconfig_bin="" cache="" f
    ldconfig_bin="$(command -v ldconfig 2>/dev/null || true)"
    for f in /sbin/ldconfig /usr/sbin/ldconfig; do
        if [ -z "$ldconfig_bin" ] && [ -x "$f" ]; then ldconfig_bin="$f"; fi
    done
    if [ -n "$ldconfig_bin" ]; then
        cache="$("$ldconfig_bin" -p 2>/dev/null || true)"
        case "$cache" in *libicuuc.so*) return 0 ;; esac
    fi
    for f in /lib/libicuuc.so* /lib64/libicuuc.so* /lib/*-linux-gnu/libicuuc.so* \
             /usr/lib/libicuuc.so* /usr/lib64/libicuuc.so* /usr/lib/*-linux-gnu/libicuuc.so* /usr/local/lib/libicuuc.so*; do
        if [ -e "$f" ]; then return 0; fi
    done
    return 1
}
if ! has_libicu; then
    echo "警告：未检测到 libicu。请先安装：Debian/Ubuntu: sudo apt install libicu-dev（或 libicu7x 等运行库）；Fedora: sudo dnf install libicu；Arch: sudo pacman -S icu。" >&2
fi

# 复制程序（保留可执行位）；覆盖安装时先移走旧文件，保留用户数据（数据在 ~/.config，不在安装目录）
mkdir -p "$INSTALL_DIR"
if [ "$INSTALL_DIR" != "$SRC_DIR" ]; then
    find "$INSTALL_DIR" -mindepth 1 -maxdepth 1 -exec rm -rf {} +
    cp -a "$SRC_DIR"/. "$INSTALL_DIR"/
    rm -f "$INSTALL_DIR/install.sh.bak"
fi
chmod 0755 "$INSTALL_DIR" "$INSTALL_DIR/EasyTierClient" "$INSTALL_DIR/core/easytier-core"
[ -f "$INSTALL_DIR/core/easytier-cli" ] && chmod 0755 "$INSTALL_DIR/core/easytier-cli"
# 其他用户不可改写程序文件；系统安装时 cp -a 会保留解压者的属主，改为 root 所有
chmod -R go-w "$INSTALL_DIR"
if [ "$MODE" = "system" ]; then
    chown -R -h 0:0 "$INSTALL_DIR"
fi

# 桌面项
ICON="network-wired"
mkdir -p "$APPS_DIR"
DESKTOP_TEMPLATE="$SRC_DIR/$APP_ID.desktop"
DESKTOP_TARGET="$APPS_DIR/$APP_ID.desktop"
if [ -f "$DESKTOP_TEMPLATE" ]; then
    sed -e "s|@INSTALL_DIR@|$INSTALL_DIR|g" -e "s|@ICON@|$ICON|g" "$DESKTOP_TEMPLATE" > "$DESKTOP_TARGET"
    chmod 0644 "$DESKTOP_TARGET"
    if command -v update-desktop-database >/dev/null 2>&1; then
        update-desktop-database "$APPS_DIR" >/dev/null 2>&1 || true
    fi
    echo "已创建菜单项：$DESKTOP_TARGET"
fi

# 命令行入口
mkdir -p "$BIN_DIR"
ln -sf "$INSTALL_DIR/EasyTierClient" "$BIN_DIR/$APP_ID"
echo "已创建命令：$BIN_DIR/$APP_ID"

# setcap
do_setcap() {
    if ! command -v setcap >/dev/null 2>&1; then
        echo "未找到 setcap（需要安装 libcap2-bin / libcap），已跳过。" >&2
        return 0
    fi
    local core="$INSTALL_DIR/core/easytier-core"
    if [ "$(id -u)" -eq 0 ]; then
        setcap cap_net_admin,cap_net_raw+ep "$core"
    else
        sudo setcap cap_net_admin,cap_net_raw+ep "$core"
    fi
    echo "已对 $core 执行 setcap cap_net_admin,cap_net_raw+ep。"
}

if [ "$SETCAP" = "ask" ]; then
    if [ -t 0 ]; then
        echo
        echo "是否对 core/easytier-core 授予 cap_net_admin,cap_net_raw 能力？"
        echo "  授予后普通用户可直接启动核心，不再弹出 pkexec 授权窗口；"
        echo "  不授予则在第一次连接网络时通过 pkexec 授权（需要 polkit）。"
        read -r -p "现在执行 setcap？[y/N] " answer
        case "$answer" in y|Y|yes|YES) SETCAP="yes" ;; *) SETCAP="no" ;; esac
    else
        SETCAP="no"
    fi
fi
if [ "$SETCAP" = "yes" ]; then
    do_setcap
fi

echo
echo "安装完成。从应用菜单启动 “EasyTier with Extension”，或运行：$BIN_DIR/$APP_ID"
case ":$PATH:" in *":$BIN_DIR:"*) ;; *) echo "提示：$BIN_DIR 不在 PATH 中，命令行启动请使用完整路径。" ;; esac
echo "屏幕共享需要 ffmpeg；剪贴板共享需要 xclip 或 wl-clipboard（详见 docs/Linux与macOS使用说明.md）。"
