namespace ScreenShare.Platform;

/// <summary>
/// 远控 <c>mouse</c> 消息的 flags 位：沿用 Windows MOUSEEVENTF_*（三平台互通，Linux / macOS 注入端按此解释）。
/// 观看端不发送 <see cref="Absolute"/> / <see cref="VirtualDesk"/>，由 Windows 注入端自行添加。
/// </summary>
public static class RemoteMouseFlags
{
    public const uint Move = 0x0001;
    public const uint LeftDown = 0x0002;
    public const uint LeftUp = 0x0004;
    public const uint RightDown = 0x0008;
    public const uint RightUp = 0x0010;
    public const uint MiddleDown = 0x0020;
    public const uint MiddleUp = 0x0040;
    public const uint XDown = 0x0080;
    public const uint XUp = 0x0100;
    public const uint Wheel = 0x0800;
    public const uint HWheel = 0x1000;
    public const uint VirtualDesk = 0x4000;
    public const uint Absolute = 0x8000;

    /// <summary>滚轮一格的增量（WHEEL_DELTA）。</summary>
    public const int WheelDelta = 120;

    /// <summary>X 键按下 / 抬起时 mouseData 的取值：XBUTTON1 = 1（后退）、XBUTTON2 = 2（前进）。</summary>
    public const int XButton1 = 1;
    public const int XButton2 = 2;
}

public enum RemoteMouseButton
{
    Left,
    Right,
    Middle,
    X1,
    X2
}

public enum RemoteMouseActionKind
{
    /// <summary>移动到消息里的坐标。</summary>
    Move,
    ButtonDown,
    ButtonUp,

    /// <summary>垂直滚轮，<see cref="RemoteMouseAction.WheelDelta"/> 向上（远离用户）为正，120 = 一格。</summary>
    Wheel,

    /// <summary>水平滚轮，向右为正，120 = 一格。</summary>
    HorizontalWheel
}

public readonly record struct RemoteMouseAction(RemoteMouseActionKind Kind, RemoteMouseButton Button = RemoteMouseButton.Left, int WheelDelta = 0);

/// <summary>远控消息解码（纯函数，供 Linux / macOS 注入端使用）。</summary>
public static class RemoteInputDecoder
{
    /// <summary>
    /// 把 <c>mouse</c> 消息拆成按顺序执行的动作：先移动（仅当带 <see cref="RemoteMouseFlags.Move"/>，与 Windows SendInput 一致），
    /// 再依次处理左 / 右 / 中 / X 键的按下与抬起，最后是滚轮。
    /// </summary>
    public static IReadOnlyList<RemoteMouseAction> DecodeMouse(uint flags, int mouseData)
    {
        var actions = new List<RemoteMouseAction>(2);
        if ((flags & RemoteMouseFlags.Move) != 0) actions.Add(new(RemoteMouseActionKind.Move));
        if ((flags & RemoteMouseFlags.LeftDown) != 0) actions.Add(new(RemoteMouseActionKind.ButtonDown, RemoteMouseButton.Left));
        if ((flags & RemoteMouseFlags.LeftUp) != 0) actions.Add(new(RemoteMouseActionKind.ButtonUp, RemoteMouseButton.Left));
        if ((flags & RemoteMouseFlags.RightDown) != 0) actions.Add(new(RemoteMouseActionKind.ButtonDown, RemoteMouseButton.Right));
        if ((flags & RemoteMouseFlags.RightUp) != 0) actions.Add(new(RemoteMouseActionKind.ButtonUp, RemoteMouseButton.Right));
        if ((flags & RemoteMouseFlags.MiddleDown) != 0) actions.Add(new(RemoteMouseActionKind.ButtonDown, RemoteMouseButton.Middle));
        if ((flags & RemoteMouseFlags.MiddleUp) != 0) actions.Add(new(RemoteMouseActionKind.ButtonUp, RemoteMouseButton.Middle));
        if ((flags & (RemoteMouseFlags.XDown | RemoteMouseFlags.XUp)) != 0)
        {
            var button = mouseData == RemoteMouseFlags.XButton2 ? RemoteMouseButton.X2 : RemoteMouseButton.X1;
            if ((flags & RemoteMouseFlags.XDown) != 0) actions.Add(new(RemoteMouseActionKind.ButtonDown, button));
            if ((flags & RemoteMouseFlags.XUp) != 0) actions.Add(new(RemoteMouseActionKind.ButtonUp, button));
        }
        if ((flags & RemoteMouseFlags.Wheel) != 0 && mouseData != 0) actions.Add(new(RemoteMouseActionKind.Wheel, WheelDelta: mouseData));
        if ((flags & RemoteMouseFlags.HWheel) != 0 && mouseData != 0) actions.Add(new(RemoteMouseActionKind.HorizontalWheel, WheelDelta: mouseData));
        return actions;
    }
}

/// <summary>
/// 共享端的键鼠注入（远控）。服务端已完成权限判断（允许远控且该观众持有控制权）与黑边扣除。
/// 实现必须线程安全、不得抛异常、不得阻塞过久（在每个观众的 TCP 读线程上调用）。
/// </summary>
public interface IRemoteInputInjector
{
    /// <summary>
    /// 注入鼠标事件。<paramref name="sourceX"/> / <paramref name="sourceY"/> 是相对采集源（窗口或显示器内容区域）的归一化坐标 0~1；
    /// <paramref name="flags"/> / <paramref name="mouseData"/> 含义见 <see cref="RemoteMouseFlags"/> 与 <see cref="RemoteInputDecoder.DecodeMouse"/>。
    /// </summary>
    void InjectMouse(VideoCaptureTarget target, double sourceX, double sourceY, uint flags, int mouseData);

    void InjectMouse(VideoCaptureTarget target, double sourceX, double sourceY, uint flags, int mouseData, int frameWidth, int frameHeight) =>
        InjectMouse(target, sourceX, sourceY, flags, mouseData);

    /// <summary>注入按键：PC/AT Set-1 扫描码，<paramref name="extended"/> 表示 E0 前缀键。</summary>
    void InjectKey(ushort scanCode, bool extended, bool keyUp);
}

/// <summary>不支持远控的平台：忽略所有输入。</summary>
public sealed class NullRemoteInputInjector : IRemoteInputInjector
{
    public static NullRemoteInputInjector Instance { get; } = new();

    public void InjectMouse(VideoCaptureTarget target, double sourceX, double sourceY, uint flags, int mouseData)
    {
    }

    public void InjectKey(ushort scanCode, bool extended, bool keyUp)
    {
    }
}
