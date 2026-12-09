using System.Diagnostics;

namespace ScreenShare.Platform.Linux;

/// <summary>
/// PC/AT Set-1 扫描码（远控协议，与 Windows 键盘消息 lParam / SendInput 的 wScan 一致）→ Linux evdev 键码（KEY_*）→ X 键码（evdev + 8）。
/// 按 Windows 约定：NumLock 为 0x45 + E0、Pause 为 0x45（不带 E0），Ctrl+Pause（Break）为 0x46 + E0，Alt+PrintScreen（SysRq）为 0x54。
/// 扫描码表示物理键位，实际字符由共享端的键盘布局（XKB）决定，与 Windows 版行为一致。
/// </summary>
public static class LinuxKeyMap
{
    /// <summary>X 服务器（evdev / libinput 驱动）的键码 = evdev 键码 + 8。</summary>
    public const int X11KeycodeOffset = 8;

    // 不带 E0 前缀：0x01（Esc）~ 0x53（小键盘 .）与 evdev 键码数值相同，其余单独列出
    private static readonly Dictionary<ushort, int> Plain = BuildPlain();

    // E0 扩展键
    private static readonly Dictionary<ushort, int> Extended = new()
    {
        [0x1C] = 96,  // 小键盘 Enter      KEY_KPENTER
        [0x1D] = 97,  // 右 Ctrl           KEY_RIGHTCTRL
        [0x35] = 98,  // 小键盘 /          KEY_KPSLASH
        [0x36] = 54,  // 右 Shift（部分系统带扩展标志）
        [0x37] = 99,  // PrintScreen       KEY_SYSRQ
        [0x38] = 100, // 右 Alt / AltGr    KEY_RIGHTALT
        [0x45] = 69,  // NumLock           KEY_NUMLOCK
        [0x46] = 119, // Ctrl+Pause（Break）KEY_PAUSE
        [0x47] = 102, // Home
        [0x48] = 103, // ↑
        [0x49] = 104, // PageUp
        [0x4B] = 105, // ←
        [0x4D] = 106, // →
        [0x4F] = 107, // End
        [0x50] = 108, // ↓
        [0x51] = 109, // PageDown
        [0x52] = 110, // Insert
        [0x53] = 111, // Delete
        [0x5B] = 125, // 左 Win            KEY_LEFTMETA
        [0x5C] = 126, // 右 Win            KEY_RIGHTMETA
        [0x5D] = 127, // 菜单键            KEY_COMPOSE
        [0x5E] = 116, // 电源              KEY_POWER
        [0x5F] = 142, // 睡眠              KEY_SLEEP
        [0x63] = 143, // 唤醒              KEY_WAKEUP
        // 多媒体键
        [0x10] = 165, // 上一曲            KEY_PREVIOUSSONG
        [0x19] = 163, // 下一曲            KEY_NEXTSONG
        [0x20] = 113, // 静音              KEY_MUTE
        [0x21] = 140, // 计算器            KEY_CALC
        [0x22] = 164, // 播放 / 暂停       KEY_PLAYPAUSE
        [0x24] = 166, // 停止              KEY_STOPCD
        [0x2E] = 114, // 音量 -            KEY_VOLUMEDOWN
        [0x30] = 115, // 音量 +            KEY_VOLUMEUP
        [0x32] = 172, // 浏览器主页        KEY_HOMEPAGE
        [0x65] = 217, // 浏览器搜索        KEY_SEARCH
        [0x66] = 156, // 浏览器收藏        KEY_BOOKMARKS
        [0x67] = 173, // 浏览器刷新        KEY_REFRESH
        [0x68] = 128, // 浏览器停止        KEY_STOP
        [0x69] = 159, // 浏览器前进        KEY_FORWARD
        [0x6A] = 158, // 浏览器后退        KEY_BACK
        [0x6B] = 157, // 我的电脑          KEY_COMPUTER
        [0x6C] = 155, // 邮件              KEY_MAIL
        [0x6D] = 226  // 媒体选择          KEY_MEDIA
    };

    private static Dictionary<ushort, int> BuildPlain()
    {
        var map = new Dictionary<ushort, int>();
        for (ushort scan = 0x01; scan <= 0x53; scan++)
        {
            map[scan] = scan;
        }
        map[0x45] = 119; // Pause（Windows 约定；NumLock 带 E0）
        map[0x54] = 99;  // Alt+PrintScreen（SysRq）
        map[0x56] = 86;  // 102 键键盘的 \|     KEY_102ND
        map[0x57] = 87;  // F11
        map[0x58] = 88;  // F12
        map[0x59] = 117; // 小键盘 =            KEY_KPEQUAL
        for (ushort scan = 0x64; scan <= 0x6E; scan++)
        {
            map[scan] = 183 + (scan - 0x64); // F13 ~ F23
        }
        map[0x76] = 194; // F24
        map[0x70] = 93;  // 日文 かな           KEY_KATAKANAHIRAGANA
        map[0x71] = 123; // Lang2（韩文 汉字）  KEY_HANJA
        map[0x72] = 122; // Lang1（韩文 한/영） KEY_HANGEUL
        map[0x73] = 89;  // 日文 ろ             KEY_RO
        map[0x79] = 92;  // 日文 変換           KEY_HENKAN
        map[0x7B] = 94;  // 日文 無変換         KEY_MUHENKAN
        map[0x7D] = 124; // 日文 ￥             KEY_YEN
        map[0x7E] = 121; // 巴西小键盘 ,        KEY_KPCOMMA
        return map;
    }

    /// <summary>已知的扫描码数量（不带 / 带 E0）。</summary>
    public static int Count => Plain.Count + Extended.Count;

    /// <summary>扫描码 → evdev 键码；未知键返回 null（忽略该按键）。</summary>
    public static int? ToEvdev(ushort scanCode, bool extended) =>
        (extended ? Extended : Plain).TryGetValue(scanCode, out int code) ? code : null;

    /// <summary>扫描码 → X 键码（evdev + 8，有效范围 8~255）；未知键返回 null。</summary>
    public static uint? ToX11Keycode(ushort scanCode, bool extended) =>
        ToEvdev(scanCode, extended) is int evdev && evdev + X11KeycodeOffset is >= 8 and <= 255
            ? (uint)(evdev + X11KeycodeOffset)
            : null;
}

/// <summary>远控鼠标按钮 / 滚轮 → X 按钮号。</summary>
public static class LinuxMouseButtons
{
    public const uint WheelUp = 4;
    public const uint WheelDown = 5;
    public const uint WheelLeft = 6;
    public const uint WheelRight = 7;

    /// <summary>左 1、中 2、右 3、X1（后退）8、X2（前进）9。</summary>
    public static uint ToX11Button(RemoteMouseButton button) => button switch
    {
        RemoteMouseButton.Left => 1,
        RemoteMouseButton.Middle => 2,
        RemoteMouseButton.Right => 3,
        RemoteMouseButton.X1 => 8,
        RemoteMouseButton.X2 => 9,
        _ => 1
    };

    /// <summary>滚动格数（正 = 向上 / 向右）→ X 按钮号：垂直 4 / 5，水平 7 / 6。</summary>
    public static uint WheelButton(bool horizontal, int clicks) => horizontal
        ? (clicks > 0 ? WheelRight : WheelLeft)
        : (clicks > 0 ? WheelUp : WheelDown);
}

/// <summary>
/// 滚轮增量（120 = 一格）→ X 滚轮按钮的点击次数。X 的滚轮按钮只能整格滚动，而触控板 / 高精度滚轮会发来小于一格的增量：
/// 同方向连续滚动时累积到整格再输出（不丢失、不放大）；一次滚动手势（间隔超过 <see cref="IdleResetMilliseconds"/> 或换向）的
/// 第一次不足一格也先滚一格，之后从累积量里扣回，保证轻轻一滑也有反应。不是线程安全的（只在远控线程上使用）。
/// </summary>
public sealed class WheelAccumulator
{
    public const int IdleResetMilliseconds = 300;

    private int _accumulated;
    private int _lastSign;
    private long _lastMilliseconds = long.MinValue;

    /// <summary>加入一次增量，返回本次应输出的格数（带符号）。</summary>
    public int Add(int delta, long nowMilliseconds)
    {
        if (delta == 0) return 0;
        int sign = Math.Sign(delta);
        bool fresh = sign != _lastSign ||
                     _lastMilliseconds == long.MinValue ||
                     nowMilliseconds - _lastMilliseconds > IdleResetMilliseconds;
        if (fresh)
        {
            _accumulated = 0;
        }
        _lastSign = sign;
        _lastMilliseconds = nowMilliseconds;

        _accumulated += delta;
        int clicks = _accumulated / RemoteMouseFlags.WheelDelta;
        _accumulated -= clicks * RemoteMouseFlags.WheelDelta;
        if (clicks == 0 && fresh)
        {
            clicks = sign;
            _accumulated -= sign * RemoteMouseFlags.WheelDelta;
        }
        return clicks;
    }
}

/// <summary>
/// 远控输入的共享状态（线程安全）：哪些鼠标键被远端按住。采集端据此在远程拖动时暂缓“跟随窗口位置”的重启。
/// 超过 <see cref="StaleAfter"/> 没有任何鼠标输入时视为已松开（观众掉线没有发出抬起时不至于一直不跟随）。
/// </summary>
public sealed class LinuxRemoteInputState
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(5);

    private int _buttonsDown;
    private long _lastInputTimestamp;

    /// <summary>远端当前按住了鼠标键。</summary>
    public bool IsPointerHeld
    {
        get
        {
            if (Volatile.Read(ref _buttonsDown) == 0) return false;
            long last = Interlocked.Read(ref _lastInputTimestamp);
            return last != 0 && Stopwatch.GetElapsedTime(last) < StaleAfter;
        }
    }

    public bool IsButtonDown(RemoteMouseButton button) =>
        (Volatile.Read(ref _buttonsDown) & (1 << (int)button)) != 0;

    /// <summary>记录一条鼠标消息里的按下 / 抬起。</summary>
    public void Apply(IReadOnlyList<RemoteMouseAction> actions)
    {
        Interlocked.Exchange(ref _lastInputTimestamp, Stopwatch.GetTimestamp());
        foreach (var action in actions)
        {
            int bit = 1 << (int)action.Button;
            if (action.Kind == RemoteMouseActionKind.ButtonDown)
            {
                Interlocked.Or(ref _buttonsDown, bit);
            }
            else if (action.Kind == RemoteMouseActionKind.ButtonUp)
            {
                Interlocked.And(ref _buttonsDown, ~bit);
            }
        }
    }

    public void Reset() => Interlocked.Exchange(ref _buttonsDown, 0);
}

public enum X11InputOpKind
{
    /// <summary>移动到根窗口坐标（XTestFakeMotionEvent）。</summary>
    Motion,

    /// <summary>按下 X 按钮（XTestFakeButtonEvent，is_press = True）。</summary>
    ButtonPress,

    /// <summary>抬起 X 按钮。</summary>
    ButtonRelease
}

/// <summary>一条 XTest 鼠标注入操作。</summary>
public readonly record struct X11InputOp(X11InputOpKind Kind, int X = 0, int Y = 0, uint Button = 0)
{
    public static X11InputOp Motion(int x, int y) => new(X11InputOpKind.Motion, x, y);

    public static X11InputOp Press(uint button) => new(X11InputOpKind.ButtonPress, Button: button);

    public static X11InputOp Release(uint button) => new(X11InputOpKind.ButtonRelease, Button: button);
}

/// <summary>远控鼠标消息 → XTest 操作序列（纯函数，便于测试）。</summary>
public static class LinuxInputPlanner
{
    /// <summary>一条消息最多滚动的格数（防止异常增量造成长时间连续滚动）。</summary>
    public const int MaxWheelClicksPerMessage = 10;

    /// <summary>
    /// 按 <see cref="RemoteInputDecoder.DecodeMouse"/> 的动作顺序生成操作。<paramref name="point"/> 是消息坐标换算后的根窗口坐标；
    /// 为 null 表示当前没有可对应的屏幕区域（如共享的窗口暂时不可见，观众看到的是黑色占位画面），此时只执行抬起
    /// （避免按键卡住），移动、按下与滚轮都忽略，以免点到其他程序。
    /// 滚轮经 <see cref="WheelAccumulator"/> 换成整格：垂直向上 / 下为按钮 4 / 5，水平向左 / 右为 6 / 7，每格一次按下 + 抬起。
    /// </summary>
    public static List<X11InputOp> PlanMouse(
        IReadOnlyList<RemoteMouseAction> actions,
        (int X, int Y)? point,
        WheelAccumulator verticalWheel,
        WheelAccumulator horizontalWheel,
        long nowMilliseconds,
        bool moveBeforeActions = false)
    {
        var ops = new List<X11InputOp>(4);
        if (moveBeforeActions && point is { } windowPoint)
            ops.Add(X11InputOp.Motion(windowPoint.X, windowPoint.Y));

        foreach (var action in actions)
        {
            switch (action.Kind)
            {
                case RemoteMouseActionKind.Move:
                    if (!moveBeforeActions && point is { } p) ops.Add(X11InputOp.Motion(p.X, p.Y));
                    break;
                case RemoteMouseActionKind.ButtonDown:
                    if (point is not null) ops.Add(X11InputOp.Press(LinuxMouseButtons.ToX11Button(action.Button)));
                    break;
                case RemoteMouseActionKind.ButtonUp:
                    ops.Add(X11InputOp.Release(LinuxMouseButtons.ToX11Button(action.Button)));
                    break;
                case RemoteMouseActionKind.Wheel:
                case RemoteMouseActionKind.HorizontalWheel:
                {
                    if (point is null) break;
                    bool horizontal = action.Kind == RemoteMouseActionKind.HorizontalWheel;
                    int clicks = (horizontal ? horizontalWheel : verticalWheel).Add(action.WheelDelta, nowMilliseconds);
                    if (clicks == 0) break;
                    uint button = LinuxMouseButtons.WheelButton(horizontal, clicks);
                    int count = Math.Min(Math.Abs(clicks), MaxWheelClicksPerMessage);
                    for (int i = 0; i < count; i++)
                    {
                        ops.Add(X11InputOp.Press(button));
                        ops.Add(X11InputOp.Release(button));
                    }
                    break;
                }
            }
        }
        return ops;
    }
}
