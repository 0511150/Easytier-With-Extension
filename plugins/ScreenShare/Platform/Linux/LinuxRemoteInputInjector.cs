// ============================================================================================
// Linux 远控注入（X11 XTest：libXtst.so.6 + libX11.so.6）。
//   - 鼠标：RemoteInputDecoder.DecodeMouse 拆成动作，归一化坐标按“当前正在采集的区域”换算成根窗口坐标
//     （与观众看到的画面一致；还没开始采集时按显示器 / 窗口当前几何换算），XTestFakeMotionEvent / XTestFakeButtonEvent：
//     左 / 中 / 右 / X1 / X2 = 按钮 1 / 2 / 3 / 8 / 9，滚轮向上 / 下 = 4 / 5、向左 / 右 = 6 / 7。
//   - 键盘：PC/AT Set-1 扫描码（extended = E0 前缀）→ evdev 键码 → X 键码（+8），XTestFakeKeyEvent。
//   - 所有 XTest 调用排队到 X11Worker.Input 的专用线程与连接上按顺序执行，队列空闲时 XFlush；调用方（观众的 TCP 读线程）不阻塞。
//   - Wayland 会话、无 DISPLAY、X 服务器没有 XTEST 扩展时为空操作（能力描述里已禁用远控并说明原因）。
// 约束：线程安全、不抛异常；Windows 上（单元测试）构造与调用都是空操作。
// ============================================================================================

using System.Diagnostics;
using System.Runtime.Versioning;

namespace ScreenShare.Platform.Linux;

/// <summary>Linux（X11 XTest）键鼠注入。</summary>
public sealed class LinuxRemoteInputInjector : IRemoteInputInjector
{
    /// <summary>还没有采集区域时按当前几何换算的结果缓存时长（避免每次移动都查询 XRandR）。</summary>
    private static readonly TimeSpan FallbackCacheDuration = TimeSpan.FromSeconds(1);

    private readonly LinuxCaptureState _state;

    // 以下字段只在 X11Worker.Input 的线程上使用
    private readonly WheelAccumulator _verticalWheel = new();
    private readonly WheelAccumulator _horizontalWheel = new();
    private VideoCaptureTarget? _fallbackTarget;
    private ScreenRect? _fallbackRegion;
    private long _fallbackTimestamp;

    public LinuxRemoteInputInjector()
        : this(new LinuxCaptureState())
    {
    }

    public LinuxRemoteInputInjector(LinuxCaptureState state)
    {
        _state = state;
    }

    public void InjectMouse(VideoCaptureTarget target, double sourceX, double sourceY, uint flags, int mouseData)
    {
        try
        {
            if (!OperatingSystem.IsLinux() || !LinuxSession.CanUseX11)
            {
                return;
            }
            var actions = RemoteInputDecoder.DecodeMouse(flags, mouseData);
            if (actions.Count == 0) return;
            _state.Pointer.Apply(actions);
            PostMouse(target, sourceX, sourceY, actions);
        }
        catch
        {
        }
    }

    public void InjectKey(ushort scanCode, bool extended, bool keyUp)
    {
        try
        {
            if (!OperatingSystem.IsLinux() || !LinuxSession.CanUseX11)
            {
                return;
            }
            if (LinuxKeyMap.ToX11Keycode(scanCode, extended) is not { } keycode) return;
            PostKey(keycode, press: !keyUp);
        }
        catch
        {
        }
    }

    [SupportedOSPlatform("linux")]
    private void PostMouse(VideoCaptureTarget target, double sourceX, double sourceY, IReadOnlyList<RemoteMouseAction> actions)
    {
        X11Worker.Input.Post(c =>
        {
            if (!c.HasXTest) return;
            var region = ResolveRegion(c, target);
            (int X, int Y)? point = region is { } r ? LinuxGeometry.MapToRoot(r, sourceX, sourceY) : null;
            var ops = LinuxInputPlanner.PlanMouse(actions, point, _verticalWheel, _horizontalWheel, Environment.TickCount64);
            foreach (var op in ops)
            {
                switch (op.Kind)
                {
                    case X11InputOpKind.Motion:
                        X11Native.FakeMotion(c.Display, c.Screen, op.X, op.Y);
                        break;
                    case X11InputOpKind.ButtonPress:
                        X11Native.FakeButton(c.Display, op.Button, press: true);
                        break;
                    case X11InputOpKind.ButtonRelease:
                        X11Native.FakeButton(c.Display, op.Button, press: false);
                        break;
                }
            }
        });
    }

    [SupportedOSPlatform("linux")]
    private static void PostKey(uint keycode, bool press)
    {
        X11Worker.Input.Post(c =>
        {
            if (c.HasXTest) X11Native.FakeKey(c.Display, keycode, press);
        });
    }

    /// <summary>
    /// 远控坐标对应的根窗口区域：优先用正在采集的区域（占位画面时为 null）；目标还没开始采集或刚切换时，
    /// 按窗口 / 显示器当前几何换算（缓存 1 秒）。只在 X11Worker.Input 的线程上调用。
    /// </summary>
    [SupportedOSPlatform("linux")]
    private ScreenRect? ResolveRegion(X11Connection c, VideoCaptureTarget target)
    {
        if (_state.ActiveFor(target) is { } active)
        {
            return active.IsPlaceholder ? null : active.Region;
        }

        if (_fallbackTarget == target && Stopwatch.GetElapsedTime(_fallbackTimestamp) < FallbackCacheDuration)
        {
            return _fallbackRegion;
        }

        ScreenRect? region = null;
        if (target.IsWindow)
        {
            if (target.WindowId > 0)
            {
                var state = X11Desktop.QueryWindow(c, (nuint)target.WindowId);
                region = state.IsCapturable ? state.Region : null;
            }
        }
        else
        {
            var (monitors, rootW, rootH) = X11Desktop.QueryScreens(c);
            region = LinuxCapturePlanner.MonitorRegion(monitors, target.MonitorId, target.MonitorDevice, rootW, rootH);
        }

        _fallbackTarget = target;
        _fallbackRegion = region;
        _fallbackTimestamp = Stopwatch.GetTimestamp();
        return region;
    }
}
