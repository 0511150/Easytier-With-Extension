// =====================================================================================
// X11 输入换算（纯函数，与 X 连接无关，可在任意系统上测试）：
//   - 鼠标键：X 按钮 1 左 / 2 中 / 3 右 / 8 后退 / 9 前进 ↔ 协议 1 左 / 3 中 / 2 右 / 4 侧键1 / 5 侧键2；
//   - 滚轮：X 按钮 4 上 / 5 下 / 6 左 / 7 右 ↔ 协议 120 一格（向上 / 向右为正）；
//   - 键盘：X 键码 = evdev + 8，经 KeyCodes 换成协议的 Windows 虚拟键码 + Set-1 扫描码（含 E0 扩展）；
//   - XTest 设备识别、远程模式下光标拉回停放点的判断、原始位移与滚轮余量的累加。
// =====================================================================================

namespace MouseShare.Platform.Linux;

/// <summary>X11 与协议之间的鼠标键、滚轮、键码换算。</summary>
public static class X11Input
{
    /// <summary>一格滚轮（Windows WHEEL_DELTA）。</summary>
    public const int WheelNotch = 120;

    /// <summary>X 键码的取值范围（核心协议键码为 8 位，最小 8）。</summary>
    public const int MinKeycode = 8;

    public const int MaxKeycode = 255;

    /// <summary>远程模式下光标偏离停放点超过这么多像素时拉回（停放点在显示器中心，离边缘足够远，不会被屏幕边缘截断）。</summary>
    public const int RecenterThreshold = 32;

    /// <summary>X 按钮 → 协议鼠标键；滚轮按钮（4~7）与未知按钮返回 0。</summary>
    public static int ToProtocolButton(int xButton) => xButton switch
    {
        1 => 1,
        2 => 3,
        3 => 2,
        8 => 4,
        9 => 5,
        _ => 0
    };

    /// <summary>协议鼠标键 → X 按钮；无效键返回 0。</summary>
    public static int ToXButton(int protocolButton) => protocolButton switch
    {
        1 => 1,
        2 => 3,
        3 => 2,
        4 => 8,
        5 => 9,
        _ => 0
    };

    /// <summary>滚轮按钮（按下）→ 协议滚轮：4 上 +120、5 下 −120、6 左 −120（水平）、7 右 +120（水平）。</summary>
    public static bool TryGetWheel(int xButton, out int delta, out bool horizontal)
    {
        (delta, horizontal) = xButton switch
        {
            4 => (WheelNotch, false),
            5 => (-WheelNotch, false),
            6 => (-WheelNotch, true),
            7 => (WheelNotch, true),
            _ => (0, false)
        };
        return delta != 0;
    }

    /// <summary>注入一格滚轮使用的 X 按钮。</summary>
    public static int WheelButton(bool positive, bool horizontal) => horizontal ? (positive ? 7 : 6) : (positive ? 4 : 5);

    /// <summary>X 键码 → 协议键；不认识的键返回 null（不上报）。</summary>
    public static KeyStroke? KeyFromKeycode(int keycode) =>
        keycode is >= MinKeycode and <= MaxKeycode ? KeyCodes.FromX11Keycode(keycode) : null;

    /// <summary>协议键 → X 键码；没有对应键或超出 X 键码范围时返回 null（忽略）。</summary>
    public static int? KeycodeFromKey(KeyStroke key) =>
        KeyCodes.ToX11Keycode(key) is int k and >= MinKeycode and <= MaxKeycode ? k : null;

    /// <summary>
    /// XTest 虚拟设备（每个主设备各有一个，如 “Virtual core XTEST pointer”“Virtual core XTEST keyboard”）。
    /// 它们产生的事件来自 XTestFake*（本插件被控时注入的键鼠），捕获端一律忽略。
    /// </summary>
    public static bool IsXTestDeviceName(string? name) =>
        name is not null &&
        (name.EndsWith(" XTEST pointer", StringComparison.Ordinal) || name.EndsWith(" XTEST keyboard", StringComparison.Ordinal));

    /// <summary>远程模式：光标 (x, y) 偏离停放点超过 <paramref name="threshold"/> 时需要拉回。</summary>
    public static bool NeedsRecenter(int x, int y, int parkX, int parkY, int threshold = RecenterThreshold) =>
        Math.Abs((long)x - parkX) > threshold || Math.Abs((long)y - parkY) > threshold;
}

/// <summary>
/// 注入滚轮的余量累加（每个方向一个）：高精度滚轮、触控板发来的不足一格的量按方向累加，凑满一格再发；方向改变时清零。
/// 单次最多 <see cref="MaxNotches"/> 格，避免异常数据造成大量点击。不是线程安全的，由调用方加锁。
/// </summary>
public sealed class WheelAccumulator
{
    public const int MaxNotches = 50;

    private int _remainder;

    /// <summary>当前不足一格的余量。</summary>
    public int Remainder => _remainder;

    /// <summary>累加 <paramref name="delta"/>，返回本次应发出的整格数（带符号）。</summary>
    public int Add(int delta)
    {
        if (delta == 0) return 0;
        if (_remainder != 0 && Math.Sign(delta) != Math.Sign(_remainder)) _remainder = 0;
        long total = (long)_remainder + delta;
        long notches = total / X11Input.WheelNotch;
        _remainder = (int)(total - notches * X11Input.WheelNotch);
        return (int)Math.Clamp(notches, -MaxNotches, MaxNotches);
    }

    public void Reset() => _remainder = 0;
}

/// <summary>
/// 本地模式的物理位移累加：原始事件的位移是小数（指针加速后），合并若干事件后四舍五入上报，余数留到下一次。
/// </summary>
public sealed class MotionAccumulator
{
    private const double Limit = 1_000_000;

    private double _dx, _dy;

    public void Add(double dx, double dy)
    {
        if (double.IsFinite(dx)) _dx = Math.Clamp(_dx + dx, -Limit, Limit);
        if (double.IsFinite(dy)) _dy = Math.Clamp(_dy + dy, -Limit, Limit);
    }

    /// <summary>取出四舍五入后的整数位移，保留小数余量。</summary>
    public (int Dx, int Dy) Take()
    {
        int dx = (int)Math.Round(_dx, MidpointRounding.AwayFromZero);
        int dy = (int)Math.Round(_dy, MidpointRounding.AwayFromZero);
        _dx -= dx;
        _dy -= dy;
        return (dx, dy);
    }

    public void Reset() => _dx = _dy = 0;
}
