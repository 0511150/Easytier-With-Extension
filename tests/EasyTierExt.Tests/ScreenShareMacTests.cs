using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Avalonia.Input;
using EasyTierExt.App.Native;
using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Platform.MacOS;
using ScreenShare.Platform.Unix;
using Xunit;
using EasyTierExt.PluginKit.Imaging;

namespace EasyTierExt.Tests;

/// <summary>macOS 屏幕共享的纯函数部分（参数构建、扫描码 → kVK、坐标换算、设备列表解析、能力描述、PNG 解码），在任何系统上都能测。</summary>
public class ScreenShareMacTests(Xunit.Abstractions.ITestOutputHelper output)
{
    // ---------------- 扫描码 → kVK ----------------

    [Theory]
    [InlineData(0x1E, false, 0x00)] // A → kVK_ANSI_A
    [InlineData(0x1C, false, 0x24)] // Enter → kVK_Return
    [InlineData(0x1C, true, 0x4C)]  // 小键盘 Enter → kVK_ANSI_KeypadEnter
    [InlineData(0x48, true, 0x7E)]  // ↑ → kVK_UpArrow
    [InlineData(0x48, false, 0x5B)] // 小键盘 8
    [InlineData(0x0E, false, 0x33)] // Backspace → kVK_Delete
    [InlineData(0x53, true, 0x75)]  // Delete → kVK_ForwardDelete
    [InlineData(0x52, true, 0x72)]  // Insert → kVK_Help
    [InlineData(0x1D, false, 0x3B)] // 左 Ctrl → Control
    [InlineData(0x1D, true, 0x3E)]  // 右 Ctrl → RightControl
    [InlineData(0x38, false, 0x3A)] // 左 Alt → Option
    [InlineData(0x38, true, 0x3D)]  // 右 Alt → RightOption
    [InlineData(0x5B, true, 0x37)]  // 左 Win → Command
    [InlineData(0x5C, true, 0x36)]  // 右 Win → RightCommand
    [InlineData(0x2A, false, 0x38)] // 左 Shift
    [InlineData(0x36, false, 0x3C)] // 右 Shift
    [InlineData(0x3A, false, 0x39)] // CapsLock
    [InlineData(0x45, true, 0x47)]  // NumLock（Windows 约定带 E0）→ 小键盘 Clear
    [InlineData(0x01, false, 0x35)] // Esc
    [InlineData(0x3B, false, 0x7A)] // F1
    [InlineData(0x58, false, 0x6F)] // F12
    [InlineData(0x64, false, 0x69)] // F13
    [InlineData(0x6B, false, 0x5A)] // F20
    [InlineData(0x29, false, 0x32)] // `
    [InlineData(0x56, false, 0x0A)] // ISO \ → kVK_ISO_Section
    [InlineData(0x7D, false, 0x5D)] // ¥ → kVK_JIS_Yen
    [InlineData(0x73, false, 0x5E)] // ろ → kVK_JIS_Underscore
    [InlineData(0x79, false, 0x68)] // 変換 → かな
    [InlineData(0x7B, false, 0x66)] // 無変換 → 英数
    public void MacKeyMap_MapsSet1ScanCodesToVirtualKeys(int scan, bool extended, int expected)
    {
        Assert.Equal(expected, MacKeyMap.ToMacKeyCode((ushort)scan, extended));
    }

    [Theory]
    [InlineData(0x45, false)] // Pause
    [InlineData(0x46, false)] // ScrollLock
    [InlineData(0x37, true)]  // PrintScreen
    [InlineData(0x54, false)] // SysRq
    [InlineData(0x46, true)]  // Ctrl+Break
    [InlineData(0x2A, true)]  // PrintScreen 前缀的假 Shift
    [InlineData(0x76, false)] // F24
    [InlineData(0x00, false)]
    [InlineData(0xFF, true)]
    public void MacKeyMap_KeysWithoutMacEquivalent_AreIgnored(int scan, bool extended)
    {
        Assert.Null(MacKeyMap.ToMacKeyCode((ushort)scan, extended));
    }

    [Fact]
    public void MacKeyMap_LettersDigitsAndPunctuation_MatchAnsiLayout()
    {
        // 美式布局字母键位（扫描码顺序）与 HIToolbox kVK_ANSI_* 常量
        var letters = new (ushort Scan, int Mac)[]
        {
            (0x10, 0x0C), (0x11, 0x0D), (0x12, 0x0E), (0x13, 0x0F), (0x14, 0x11), (0x15, 0x10), (0x16, 0x20), (0x17, 0x22), (0x18, 0x1F), (0x19, 0x23),
            (0x1E, 0x00), (0x1F, 0x01), (0x20, 0x02), (0x21, 0x03), (0x22, 0x05), (0x23, 0x04), (0x24, 0x26), (0x25, 0x28), (0x26, 0x25),
            (0x2C, 0x06), (0x2D, 0x07), (0x2E, 0x08), (0x2F, 0x09), (0x30, 0x0B), (0x31, 0x2D), (0x32, 0x2E)
        };
        foreach (var (scan, mac) in letters)
        {
            Assert.Equal(mac, MacKeyMap.ToMacKeyCode(scan, false));
        }
        // 数字行 1~0
        Assert.Equal([0x12, 0x13, 0x14, 0x15, 0x17, 0x16, 0x1A, 0x1C, 0x19, 0x1D],
            Enumerable.Range(0x02, 10).Select(s => MacKeyMap.ToMacKeyCode((ushort)s, false)!.Value).ToArray());
        // 标点：- = [ ] ; ' \ , . /
        Assert.Equal([0x1B, 0x18, 0x21, 0x1E, 0x29, 0x27, 0x2A, 0x2B, 0x2F, 0x2C],
            new ushort[] { 0x0C, 0x0D, 0x1A, 0x1B, 0x27, 0x28, 0x2B, 0x33, 0x34, 0x35 }.Select(s => MacKeyMap.ToMacKeyCode(s, false)!.Value).ToArray());
        // 小键盘 0~9
        Assert.Equal([0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5B, 0x5C],
            new ushort[] { 0x52, 0x4F, 0x50, 0x51, 0x4B, 0x4C, 0x4D, 0x47, 0x48, 0x49 }.Select(s => MacKeyMap.ToMacKeyCode(s, false)!.Value).ToArray());
        // F1~F12
        Assert.Equal([0x7A, 0x78, 0x63, 0x76, 0x60, 0x61, 0x62, 0x64, 0x65, 0x6D, 0x67, 0x6F],
            new ushort[] { 0x3B, 0x3C, 0x3D, 0x3E, 0x3F, 0x40, 0x41, 0x42, 0x43, 0x44, 0x57, 0x58 }.Select(s => MacKeyMap.ToMacKeyCode(s, false)!.Value).ToArray());
    }

    [Fact]
    public void MacKeyMap_DistinctKeysMapToDistinctVirtualKeys_ExceptJapaneseImeAliases()
    {
        // 只有输入法切换键（かな / 英数）与右 Shift 的两种上报形式允许共用一个 kVK
        var allowedShared = new HashSet<int> { MacKeyMap.JisKana, MacKeyMap.JisEisu, MacKeyMap.RightShift };
        var duplicates = MacKeyMap.Entries
            .GroupBy(e => e.MacKeyCode)
            .Where(g => g.Count() > 1 && !allowedShared.Contains(g.Key))
            .Select(g => $"kVK 0x{g.Key:X2}: " + string.Join(", ", g.Select(e => $"{(e.Extended ? "E0 " : "")}{e.Scan:X2}")))
            .ToList();
        Assert.Empty(duplicates);
        Assert.All(MacKeyMap.Entries, e => Assert.InRange(e.MacKeyCode, 0, 0x7F));
    }

    [Fact]
    public void MacKeyMap_CoversEveryStandardKeyTheHostSends()
    {
        // 宿主（Avalonia）把物理键换成扫描码发出；除了 macOS 没有的键（PrintScreen / ScrollLock / Pause、F21~F24、
        // 电源 / 浏览器 / 多媒体键）都必须能注入
        var noMacEquivalent = new HashSet<PhysicalKey>
        {
            PhysicalKey.PrintScreen, PhysicalKey.ScrollLock, PhysicalKey.Pause,
            PhysicalKey.F21, PhysicalKey.F22, PhysicalKey.F23, PhysicalKey.F24
        };
        var missing = new List<string>();
        int checkedKeys = 0;
        foreach (var key in Enum.GetValues<PhysicalKey>())
        {
            if (!ScanCodeMap.TryGetScanCode(key, out int scan, out bool extended)) continue;
            bool multimedia = extended && scan is 0x5E or 0x5F or 0x63 or 0x10 or 0x19 or 0x21 or 0x22 or 0x24 or 0x32
                or 0x65 or 0x66 or 0x67 or 0x68 or 0x69 or 0x6A or 0x6B or 0x6C or 0x6D;
            if (noMacEquivalent.Contains(key) || multimedia) continue;
            checkedKeys++;
            if (MacKeyMap.ToMacKeyCode((ushort)scan, extended) is null)
            {
                missing.Add($"{key} ({(extended ? "E0 " : "")}{scan:X2})");
            }
        }
        Assert.True(checkedKeys > 100, $"只检查了 {checkedKeys} 个键");
        Assert.Empty(missing);
    }

    // ---------------- 鼠标、滚轮、修饰键 ----------------

    [Fact]
    public void MacMouseEvents_MapButtonsAndDragTypes()
    {
        Assert.Equal((MacEventTypes.LeftMouseDown, MacEventTypes.ButtonLeft), MacMouseEvents.ButtonEvent(RemoteMouseButton.Left, true));
        Assert.Equal((MacEventTypes.RightMouseUp, MacEventTypes.ButtonRight), MacMouseEvents.ButtonEvent(RemoteMouseButton.Right, false));
        Assert.Equal((MacEventTypes.OtherMouseDown, 2u), MacMouseEvents.ButtonEvent(RemoteMouseButton.Middle, true));
        Assert.Equal((MacEventTypes.OtherMouseDown, 3u), MacMouseEvents.ButtonEvent(RemoteMouseButton.X1, true));
        Assert.Equal((MacEventTypes.OtherMouseUp, 4u), MacMouseEvents.ButtonEvent(RemoteMouseButton.X2, false));

        Assert.Equal((MacEventTypes.MouseMoved, MacEventTypes.ButtonLeft), MacMouseEvents.MoveEvent(0));
        int left = MacMouseEvents.ButtonBit(RemoteMouseButton.Left);
        int right = MacMouseEvents.ButtonBit(RemoteMouseButton.Right);
        int x2 = MacMouseEvents.ButtonBit(RemoteMouseButton.X2);
        Assert.Equal((MacEventTypes.LeftMouseDragged, MacEventTypes.ButtonLeft), MacMouseEvents.MoveEvent(left | right));
        Assert.Equal((MacEventTypes.RightMouseDragged, MacEventTypes.ButtonRight), MacMouseEvents.MoveEvent(right));
        Assert.Equal((MacEventTypes.OtherMouseDragged, 4u), MacMouseEvents.MoveEvent(x2));
    }

    [Fact]
    public void MacScroll_NotchIsThreeLines_HorizontalInverted_FractionsAccumulate()
    {
        Assert.Equal(3, MacScrollMath.ToLines(120, horizontal: false));
        Assert.Equal(-3, MacScrollMath.ToLines(-120, horizontal: false));
        Assert.Equal(-3, MacScrollMath.ToLines(120, horizontal: true)); // 协议向右为正，macOS 第二轴向左为正

        var acc = new MacFraction();
        Assert.Equal(0, acc.Add(MacScrollMath.ToLines(30, false)));  // 0.75 行
        Assert.Equal(1, acc.Add(MacScrollMath.ToLines(30, false)));  // 累计 1.5 行 → 输出 1
        Assert.Equal(0.5, acc.Rest, 6);
        Assert.Equal(0, acc.Add(MacScrollMath.ToLines(-10, false))); // 反向：丢弃余数
        Assert.Equal(-0.25, acc.Rest, 6);
    }

    [Fact]
    public void MacClickCounter_CountsDoubleAndTripleClicks()
    {
        var clicks = new MacClickCounter();
        Assert.Equal(1, clicks.Down(RemoteMouseButton.Left, 100, 100, 1000));
        Assert.Equal(1, clicks.Up(RemoteMouseButton.Left));
        Assert.Equal(2, clicks.Down(RemoteMouseButton.Left, 101, 102, 1300));
        Assert.Equal(2, clicks.Up(RemoteMouseButton.Left));
        Assert.Equal(3, clicks.Down(RemoteMouseButton.Left, 101, 102, 1700));
        Assert.Equal(1, clicks.Down(RemoteMouseButton.Left, 101, 102, 2300)); // 超过 500 毫秒
        Assert.Equal(1, clicks.Down(RemoteMouseButton.Right, 101, 102, 2400)); // 换了按键
        Assert.Equal(1, clicks.Down(RemoteMouseButton.Right, 120, 102, 2500)); // 移动超过 4 点
    }

    [Fact]
    public void MacModifierFlags_BuildEventFlags()
    {
        ulong flags = MacModifierFlags.FlagsFor([MacKeyMap.Command, MacKeyMap.RightShift, 0x00], capsLock: false);
        Assert.Equal(MacEventTypes.FlagNonCoalesced | MacEventTypes.FlagCommand | MacEventTypes.DeviceLeftCommand
                     | MacEventTypes.FlagShift | MacEventTypes.DeviceRightShift, flags);
        Assert.Equal(MacEventTypes.FlagNonCoalesced | MacEventTypes.FlagAlphaShift, MacModifierFlags.FlagsFor([], capsLock: true));
        Assert.Equal(MacEventTypes.FlagControl | MacEventTypes.DeviceRightControl, MacModifierFlags.HeldFlags(MacKeyMap.RightControl));
        Assert.Equal(0UL, MacModifierFlags.HeldFlags(MacKeyMap.CapsLock));

        Assert.Equal(MacEventTypes.FlagNumericPad | MacEventTypes.FlagSecondaryFn, MacModifierFlags.KeyFlags(MacKeyMap.UpArrow));
        Assert.Equal(MacEventTypes.FlagSecondaryFn, MacModifierFlags.KeyFlags(0x7A)); // F1
        Assert.Equal(MacEventTypes.FlagSecondaryFn, MacModifierFlags.KeyFlags(MacKeyMap.ForwardDelete));
        Assert.Equal(MacEventTypes.FlagNumericPad, MacModifierFlags.KeyFlags(MacKeyMap.KeypadEnter));
        Assert.Equal(MacEventTypes.FlagNumericPad, MacModifierFlags.KeyFlags(0x52)); // 小键盘 0
        Assert.Equal(0UL, MacModifierFlags.KeyFlags(0x00)); // A
    }

    // ---------------- 显示器几何与坐标换算 ----------------

    private static MacDisplayInfo Display(uint id, int index, double x, double y, double w, double h, int pw, int ph, bool main = false, bool mirror = false, string? device = null) =>
        new(id, index, x, y, w, h, pw, ph, main, mirror, device ?? $"uuid-{id}");

    [Fact]
    public void MacDisplays_PixelBoundsAndMonitorList()
    {
        var retina = Display(1, 0, 0, 0, 1512, 982, 3024, 1964, main: true);
        var external = Display(5, 1, -1920, -200, 1920, 1080, 1920, 1080);
        var mirror = Display(9, 2, 0, 0, 1512, 982, 3024, 1964, mirror: true);

        Assert.Equal(2.0, retina.Scale, 6);
        Assert.Equal(new ScreenRect(0, 0, 3024, 1964), MacDisplays.PixelBounds(retina));
        Assert.Equal(new ScreenRect(-1920, -200, 1920, 1080), MacDisplays.PixelBounds(external));

        var monitors = MacDisplays.ToMonitorList([external, mirror, retina]);
        Assert.Equal(2, monitors.Count); // 镜像屏不列出
        Assert.Equal(1, monitors[0].Id);
        Assert.True(monitors[0].IsPrimary);
        Assert.Equal("屏幕 1 · 主屏 (3024×1964)", monitors[0].DisplayLabel);
        Assert.Equal(5, monitors[1].Id);
        Assert.Equal("uuid-5", monitors[1].DeviceName);
        Assert.Equal("屏幕 2 (1920×1080)", monitors[1].DisplayLabel);
        Assert.Equal((-1920, -200, 1920, 1080), (monitors[1].Left, monitors[1].Top, monitors[1].Width, monitors[1].Height));
    }

    [Fact]
    public void MacDisplays_ResolveByIdThenDeviceName_NeverSilentlySwitchesScreen()
    {
        var main = Display(1, 0, 0, 0, 1440, 900, 2880, 1800, main: true, device: "AAAA");
        var second = Display(7, 1, 1440, 0, 1920, 1080, 1920, 1080, device: "BBBB");
        IReadOnlyList<MacDisplayInfo> displays = [main, second];

        Assert.Same(second, MacDisplays.Resolve(displays, 7, "whatever"));
        Assert.Same(second, MacDisplays.Resolve(displays, 42, "bbbb")); // ID 变了（重新连接），按设备名找回
        Assert.Same(main, MacDisplays.Resolve(displays, 0, ""));         // 尚未选择：主屏
        Assert.Null(MacDisplays.Resolve(displays, 42, "CCCC"));          // 选的屏已断开：不改为共享其他屏
        Assert.Null(MacDisplays.Resolve([], 0, ""));
    }

    [Fact]
    public void MacDisplays_NormalizedToGlobalPoints()
    {
        // 主屏左侧的外接屏：全局点坐标为负
        Assert.Equal((-960.0, 540.0), MacDisplays.ToGlobalPoint(-1920, 0, 1920, 1080, 0.5, 0.5));
        Assert.Equal((1440.0, 0.0), MacDisplays.ToGlobalPoint(1440, 0, 1920, 1080, 0, 0));
        // 右 / 下边缘取最后一个点，不越界到相邻屏幕；超出范围与非法值夹到屏内
        Assert.Equal((1439.0, 899.0), MacDisplays.ToGlobalPoint(0, 0, 1440, 900, 1.0, 1.0));
        Assert.Equal((1439.0, 0.0), MacDisplays.ToGlobalPoint(0, 0, 1440, 900, 3.0, -2.0));
        Assert.Equal((0.0, 0.0), MacDisplays.ToGlobalPoint(0, 0, 1440, 900, double.NaN, double.NegativeInfinity));
        // Retina：按点换算（1440×900 点的屏幕，像素是 2880×1800）
        Assert.Equal((360.0, 225.0), MacDisplays.ToGlobalPoint(0, 0, 1440, 900, 0.25, 0.25));
    }

    [Fact]
    public void MacDisplays_FallbackDeviceName()
    {
        Assert.Equal("display-610-a050-0", MacDisplays.FallbackDeviceName(0x610, 0xA050, 0, 3));
        Assert.Equal("display-3", MacDisplays.FallbackDeviceName(0, 0, 0, 3));
    }

    // ---------------- avfoundation 设备列表与采集参数 ----------------

    private const string ListDevicesOutput =
        "[AVFoundation indev @ 0x7fa1b2c04a40] AVFoundation video devices:\r\n" +
        "[AVFoundation indev @ 0x7fa1b2c04a40] [0] FaceTime HD Camera\r\n" +
        "[AVFoundation indev @ 0x7fa1b2c04a40] [1] OBS Virtual Camera\r\n" +
        "[AVFoundation indev @ 0x7fa1b2c04a40] [2] Capture screen 0\r\n" +
        "[AVFoundation indev @ 0x7fa1b2c04a40] [3] Capture screen 1\r\n" +
        "[AVFoundation indev @ 0x7fa1b2c04a40] AVFoundation audio devices:\r\n" +
        "[AVFoundation indev @ 0x7fa1b2c04a40] [0] MacBook Pro Microphone\r\n" +
        "[AVFoundation indev @ 0x7fa1b2c04a40] [1] BlackHole 2ch\r\n" +
        "[AVFoundation indev @ 0x7fa1b2c04a40] [2] Microsoft Teams Audio\r\n" +
        "[in#0 @ 0x600001d0c000] Error opening input: Input/output error\r\n" +
        "Error opening input file .\r\n";

    [Fact]
    public void AvFoundation_ParsesDeviceList()
    {
        var list = MacAvFoundation.ParseDeviceList(ListDevicesOutput);
        Assert.Equal(
            [new AvFoundationDevice(0, "FaceTime HD Camera"), new(1, "OBS Virtual Camera"), new(2, "Capture screen 0"), new(3, "Capture screen 1")],
            list.Video);
        Assert.Equal([new AvFoundationDevice(0, "MacBook Pro Microphone"), new(1, "BlackHole 2ch"), new(2, "Microsoft Teams Audio")], list.Audio);
        Assert.Equal(2, list.ScreenCount);
        Assert.Equal(2, list.FindScreenDeviceIndex(0));
        Assert.Equal(3, list.FindScreenDeviceIndex(1));
        Assert.Null(list.FindScreenDeviceIndex(2));
        Assert.Equal(new AvFoundationDevice(1, "BlackHole 2ch"), MacAvFoundation.FindLoopbackAudioDevice(list));

        // 旧版 ffmpeg 的日志前缀不同；没有前缀的行也能识别
        var old = MacAvFoundation.ParseDeviceList(
            "[AVFoundation input device @ 0x7f8] AVFoundation video devices:\n[AVFoundation input device @ 0x7f8] [0] Capture screen 0\n" +
            "AVFoundation audio devices:\n[0] Built-in Microphone\n");
        Assert.Equal([new AvFoundationDevice(0, "Capture screen 0")], old.Video);
        Assert.Equal([new AvFoundationDevice(0, "Built-in Microphone")], old.Audio);
        Assert.Null(MacAvFoundation.FindLoopbackAudioDevice(old));

        // 输出过长、视频标题被截掉：音频标题之前的设备行仍是视频设备
        var truncated = MacAvFoundation.ParseDeviceList("[AVFoundation indev @ 0x1] [5] Capture screen 0\n[AVFoundation indev @ 0x1] AVFoundation audio devices:\n[AVFoundation indev @ 0x1] [0] Loopback Audio\n");
        Assert.Equal(5, truncated.FindScreenDeviceIndex(0));
        Assert.Equal("Loopback Audio", MacAvFoundation.FindLoopbackAudioDevice(truncated)!.Name);

        Assert.True(MacAvFoundation.ParseDeviceList("").IsEmpty);
        Assert.True(MacAvFoundation.ParseDeviceList(null).IsEmpty);
        Assert.True(MacAvFoundation.ParseDeviceList("Unknown input format: 'avfoundation'").IsEmpty);
    }

    [Fact]
    public void AvFoundation_LoopbackPreference_AndScreenNames()
    {
        var list = new AvFoundationDeviceList([], [new(0, "Soundflower (2ch)"), new(1, "BlackHole 16ch"), new(2, "USB Mic")]);
        Assert.Equal(1, MacAvFoundation.FindLoopbackAudioDevice(list)!.Index); // BlackHole 优先
        Assert.Null(MacAvFoundation.FindLoopbackAudioDevice(null));

        Assert.True(MacAvFoundation.TryParseScreenNumber("Capture screen 12", out int n));
        Assert.Equal(12, n);
        Assert.False(MacAvFoundation.TryParseScreenNumber("Capture screen", out _));
        Assert.False(MacAvFoundation.TryParseScreenNumber("My Capture screen 1 camera", out _));
    }

    [Fact]
    public void AvFoundation_BuildsCaptureArguments()
    {
        var list = MacAvFoundation.ParseDeviceList(ListDevicesOutput);
        Assert.Equal("3", MacAvFoundation.ScreenDeviceSpec(list, 1));
        Assert.Equal("Capture screen 1", MacAvFoundation.ScreenDeviceSpec(null, 1));       // 列举失败：按设备名
        Assert.Equal("Capture screen 4", MacAvFoundation.ScreenDeviceSpec(list, 4));       // 列表里没有该屏

        // 画面不含光标（使用主控端鼠标：光标单独发送）
        Assert.Equal(
            ["-f", "avfoundation", "-capture_cursor", "0", "-pixel_format", "nv12", "-framerate", "30", "-i", "3:none"],
            MacAvFoundation.BuildScreenCaptureInput("3", 30));
        Assert.Equal("Capture screen 0:none", MacAvFoundation.BuildScreenCaptureInput("Capture screen 0", 60)[^1]);
        Assert.Equal(["-f", "avfoundation", "-i", ":1"], MacAvFoundation.BuildAudioCaptureInput(1));
        Assert.Equal(["-hide_banner", "-nostdin", "-f", "avfoundation", "-list_devices", "true", "-i", ""], MacAvFoundation.ListDevicesArgs);
    }

    [Fact]
    public void MacCaptureBackend_BuildsInputFromDisplay_AndPrefersVideoToolbox()
    {
        var display = Display(3, 1, 1512, 0, 1920, 1080, 3840, 2160);
        var list = MacAvFoundation.ParseDeviceList(ListDevicesOutput);

        var input = MacCaptureBackend.BuildInput(display, list, 60);
        Assert.Equal(["-f", "avfoundation", "-capture_cursor", "0", "-pixel_format", "nv12", "-framerate", "60", "-i", "3:none"], input.InputArgs);
        Assert.Equal((3840, 2160), (input.SourceWidth, input.SourceHeight)); // 像素尺寸（远控换算与缩放以此为准）
        Assert.Null(input.InputFilter);
        Assert.Equal(TimeSpan.MaxValue, input.StallTimeout); // 静止画面不出帧不算卡死

        Assert.Equal("Capture screen 1:none", MacCaptureBackend.BuildInput(display, null, 30).InputArgs[^1]);

        var backend = new MacCaptureBackend();
        if (!OperatingSystem.IsMacOS())
        {
            // 非 macOS 不实测：给出未经确认的 hevc_videotoolbox（只有 H.265 硬件编码，没有 H.264 / 软件编码）
            var hevc0 = Assert.Single(backend.GetHardwareEncoders(FfmpegInfo.Minimal("ffmpeg")));
            Assert.Same(FfmpegEncoderProfiles.VideoToolbox, hevc0);
        }
        var hevc = FfmpegEncoderProfiles.VideoToolbox;
        Assert.Equal("hevc_videotoolbox", hevc.Name);
        Assert.Contains("-realtime", hevc.CodecArgs);
        Assert.Equal(["-realtime", "1", "-allow_sw", "0"], hevc.CodecArgs);

        // 没有可用编码器时的原因：ffmpeg 没有 hevc_videotoolbox → 重装 ffmpeg；有但试编失败 → 本机不支持 H.265 硬件编码
        Assert.Equal(MacHints.FfmpegNoHardwareEncoder, backend.DescribeMissingHardwareEncoder(FfmpegInfo.Minimal("ffmpeg")));
        Assert.Equal(MacHints.HardwareEncodeUnsupported, backend.DescribeMissingHardwareEncoder(FakeFfmpeg()));

        // 完整编码命令：avfoundation 输入 + VideoToolbox H.265（实时、不允许软件编码、无 B 帧）+ 等比缩放填黑 + Annex B 输出
        var args = FfmpegArgs.BuildEncode(new FfmpegEncodeRequest(hevc, input.InputArgs, input.SourceWidth, input.SourceHeight,
            1920, 1080, 60, 8, FfmpegVideoStreamer.KeyFrameIntervalSeconds, new Version(7, 1), input.InputFilter));
        string joined = string.Join(' ', args);
        Assert.Contains("-f avfoundation -capture_cursor 0 -pixel_format nv12 -framerate 60 -i 3:none", joined);
        Assert.Contains("-vf scale=1920:1080:flags=bilinear,format=nv12", joined);
        Assert.Contains("-c:v hevc_videotoolbox -realtime 1 -allow_sw 0", joined);
        Assert.Contains("-b:v 8000k", joined);
        Assert.Contains("-bf 0", joined);
        Assert.EndsWith("-f hevc pipe:1", joined);

        // 程序窗口首版不支持；屏幕不会“关闭”
        var window = backend.CreateCaptureInput(new VideoCaptureTarget("window", 123, 0, "", "wgc"), 30, FfmpegInfo.Minimal("ffmpeg"));
        Assert.Null(window.Input);
        Assert.Equal(MacHints.WindowShareUnsupported, window.Error);
        Assert.False(backend.IsTargetClosed(new VideoCaptureTarget("fullscreen", 0, 1, "", "wgc")));
        if (!OperatingSystem.IsMacOS())
        {
            var screen = backend.CreateCaptureInput(new VideoCaptureTarget("fullscreen", 0, 1, "", "wgc"), 30, FfmpegInfo.Minimal("ffmpeg"));
            Assert.Equal(MacHints.NotMacOS, screen.Error);
            Assert.Null(backend.GetTargetBounds(new VideoCaptureTarget("fullscreen", 0, 1, "", "wgc")));
        }
    }

    // ---------------- 声音与解码参数 ----------------

    private static FfmpegInfo FakeFfmpeg(string path = "/opt/homebrew/bin/ffmpeg", Version? version = null, string[]? outputs = null, string[]? hwaccels = null, string[]? decoders = null) =>
        new(path, version ?? new Version(7, 1),
            new HashSet<string>(["hevc_videotoolbox"], StringComparer.Ordinal),
            new HashSet<string>(decoders ?? ["hevc"], StringComparer.Ordinal),
            new HashSet<string>(hwaccels ?? ["videotoolbox"], StringComparer.Ordinal),
            new HashSet<string>(["avfoundation", "lavfi"], StringComparer.Ordinal),
            new HashSet<string>(outputs ?? ["audiotoolbox"], StringComparer.Ordinal));

    [Fact]
    public void MacMediaDevices_PlaybackCommands_AudioToolboxThenFfplay()
    {
        var ffmpeg = FakeFfmpeg();
        Assert.Equal(["-f", "audiotoolbox", "-"], MacMediaDevices.GetAudioPlaybackOutputArgs(ffmpeg));
        Assert.Null(MacMediaDevices.GetAudioPlaybackOutputArgs(FakeFfmpeg(outputs: [])));

        var commands = MacMediaDevices.BuildPlaybackCommands(ffmpeg, "/opt/homebrew/bin/ffplay");
        Assert.Equal(["ffmpeg audiotoolbox", "ffplay"], commands.Select(c => c.Name));
        Assert.Equal("/opt/homebrew/bin/ffmpeg", commands[0].FileName);
        Assert.Equal(FfmpegArgs.BuildPcmPlayback(["-f", "audiotoolbox", "-"]), commands[0].Arguments);
        Assert.Equal("/opt/homebrew/bin/ffplay", commands[1].FileName);

        // 没有 audiotoolbox（ffmpeg 4.4 之前）：只剩 ffplay；都没有：无候选
        Assert.Equal(["ffplay"], MacMediaDevices.BuildPlaybackCommands(FakeFfmpeg(outputs: []), "/usr/local/bin/ffplay").Select(c => c.Name));
        Assert.Empty(MacMediaDevices.BuildPlaybackCommands(FakeFfmpeg(outputs: []), null));
    }

    [Fact]
    public void MacMediaDevices_FfplayArgs_UseDemuxerOptionsByVersion()
    {
        var modern = MacMediaDevices.BuildFfplayPcmArgs(new Version(6, 1));
        Assert.Equal(
            ["-hide_banner", "-loglevel", "error", "-nodisp", "-autoexit", "-probesize", "32", "-analyzeduration", "0",
             "-f", "s16le", "-sample_rate", "48000", "-ch_layout", "stereo", "pipe:0"],
            modern);
        Assert.Equal(modern, MacMediaDevices.BuildFfplayPcmArgs(null)); // 版本未知按新版本
        var old = MacMediaDevices.BuildFfplayPcmArgs(new Version(4, 4));
        Assert.Contains("-channels", old);
        Assert.DoesNotContain("-ch_layout", old);
        Assert.Equal("2", old[old.IndexOf("-channels") + 1]);
    }

    [Fact]
    public void MacMediaDevices_DecoderOptions()
    {
        // 只有 H.265，且强制硬件帧（-hwaccel videotoolbox -hwaccel_output_format videotoolbox_vld）
        Assert.Same(FfmpegDecoderOptions.None, MacMediaDevices.BuildDecoderOptions(false, true, true, true));

        var hw = MacMediaDevices.BuildDecoderOptions(true, true, true, isArm64: false).Hevc;
        Assert.NotNull(hw);
        Assert.Equal(["-hwaccel", "videotoolbox"], hw!.Args);
        Assert.Equal("videotoolbox_vld", hw.HardwareFormat);

        // 系统表示不能硬解 H.265（老款 Intel Mac）：不能观看
        Assert.Null(MacMediaDevices.BuildDecoderOptions(true, true, false, isArm64: false).Hevc);
        // 无法查询：Apple 芯片按能硬解，Intel 按不能
        Assert.NotNull(MacMediaDevices.BuildDecoderOptions(true, true, null, isArm64: true).Hevc);
        Assert.Null(MacMediaDevices.BuildDecoderOptions(true, true, null, isArm64: false).Hevc);
        // ffmpeg 没有 hevc 解码器
        Assert.Null(MacMediaDevices.BuildDecoderOptions(true, false, true, isArm64: true).Hevc);

        if (!OperatingSystem.IsMacOS())
        {
            // 非 macOS 没有 VideoToolbox：不查询系统、不实测，一律不能硬解（也就不能观看）
            Assert.Same(FfmpegDecoderOptions.None, MacMediaDevices.GetDecoderOptions(FakeFfmpeg()));
            Assert.Same(FfmpegDecoderOptions.None, MacMediaDevices.GetDecoderOptions(FakeFfmpeg(hwaccels: [])));
            Assert.Null(MacMediaDevices.HevcHardwareDecodeSupported);
            Assert.Null(MacMediaDevices.GetAudioCaptureInputArgs(FakeFfmpeg()));
            // 实测前的静态条件不满足时不运行 ffmpeg（路径不存在也不会出错）
            Assert.Same(FfmpegDecoderOptions.None, MacMediaDevices.ProbeHardwareDecoder(FakeFfmpeg("/no/such/ffmpeg", hwaccels: []), true, true));
            Assert.Same(FfmpegDecoderOptions.None, MacMediaDevices.ProbeHardwareDecoder(FakeFfmpeg("/no/such/ffmpeg"), false, true));
        }
    }

    [Fact]
    public void MacMediaDevices_ProbeArguments_ForceHardwareFramesAndUseRealEncodeCommand()
    {
        // 试解码：VideoToolbox + 强制硬件帧，再 hwdownload（软件解码的帧过不了 hwdownload，不会误判为硬解）
        var decode = MacMediaDevices.BuildDecodeProbeArgs(MacMediaDevices.VideoToolboxHevcDecoder, "/tmp/sample.hevc");
        Assert.Equal(
            ["-hide_banner", "-loglevel", "error", "-nostdin",
             "-hwaccel", "videotoolbox", "-hwaccel_output_format", "videotoolbox_vld",
             "-f", "hevc", "-i", "/tmp/sample.hevc", "-frames:v", "1", "-an", "-sn", "-dn",
             "-vf", "hwdownload,format=nv12", "-f", "rawvideo", "pipe:1"],
            decode);

        // 观看时的解码命令同样强制硬件帧（ss-core 的 FfmpegArgs.BuildDecode）
        string viewing = string.Join(' ', FfmpegArgs.BuildDecode(1280, 720, MacMediaDevices.VideoToolboxHevcDecoder, new Version(7, 1)));
        Assert.Contains("-hwaccel videotoolbox -hwaccel_output_format videotoolbox_vld -f hevc -i pipe:0", viewing);
        Assert.Contains("-vf hwdownload,format=nv12,scale=1280:720:flags=bilinear,format=bgra", viewing);

        // 试编码：与正式共享完全相同的 hevc_videotoolbox 参数（不允许软件编码），输入换成 0.5 秒黑场
        string encode = string.Join(' ', MacMediaDevices.BuildEncodeProbeArgs(new Version(7, 1)));
        Assert.Contains("-f lavfi -i color=c=black:s=640x360:r=30:d=0.5", encode);
        Assert.Contains("-c:v hevc_videotoolbox -realtime 1 -allow_sw 0", encode);
        Assert.EndsWith("-f hevc pipe:1", encode);
        Assert.DoesNotContain("264", encode);

        // 内置样本：H.265 Annex B（VPS 起始）
        var sample = MacMediaDevices.ProbeSample();
        Assert.True(sample.Length > 64);
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x40, 0x01 }, sample[..6]);

        // 没有 hevc_videotoolbox：不试编，直接不可用；没有 lavfi（无法生成试编画面）：给出未经确认的编码器
        Assert.Empty(MacMediaDevices.ProbeHardwareEncoders(new FfmpegInfo("/no/such/ffmpeg", null,
            new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(["hevc"], StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal))));
        Assert.Equal([FfmpegEncoderProfiles.VideoToolbox], MacMediaDevices.ProbeHardwareEncoders(new FfmpegInfo("/no/such/ffmpeg", null,
            new HashSet<string>(["hevc_videotoolbox"], StringComparer.Ordinal), new HashSet<string>(["hevc"], StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal))));
    }

    [Fact]
    public void MacHardwareProbe_StatesFollowTaskResults()
    {
        var pending = new TaskCompletionSource<FfmpegDecoderOptions>();
        var probe = new MacHardwareProbe(pending.Task, Task.FromResult<IReadOnlyList<FfmpegEncoderProfile>>([FfmpegEncoderProfiles.VideoToolbox]));
        Assert.Equal(MacProbeState.Pending, probe.DecoderState);
        Assert.Equal(MacProbeState.Succeeded, probe.EncoderState);
        Assert.False(probe.Wait(TimeSpan.FromMilliseconds(10)));

        pending.SetResult(FfmpegDecoderOptions.None);
        Assert.Equal(MacProbeState.Failed, probe.DecoderState);
        Assert.True(probe.Wait(TimeSpan.Zero));

        var ok = new MacHardwareProbe(Task.FromResult(new FfmpegDecoderOptions(MacMediaDevices.VideoToolboxHevcDecoder)),
            Task.FromResult<IReadOnlyList<FfmpegEncoderProfile>>([]));
        Assert.Equal(MacProbeState.Succeeded, ok.DecoderState);
        Assert.Equal(MacProbeState.Failed, ok.EncoderState);
        Assert.Equal(MacProbeState.Failed, MacHardwareProbe.StateOf(Task.FromException<int>(new InvalidOperationException()), _ => true));
        Assert.Equal(MacProbeState.Failed, MacHardwareProbe.StateOf(Task.FromResult(1), _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void PlaybackCandidateSelector_SwitchesAfterRepeatedQuickExits()
    {
        var selector = new PlaybackCandidateSelector(2);
        Assert.Equal(0, selector.Current);
        Assert.False(selector.OnExited(TimeSpan.FromMilliseconds(200)));
        Assert.True(selector.OnExited(TimeSpan.FromMilliseconds(300))); // 连续两次很快退出：换 ffplay
        Assert.Equal(1, selector.Current);
        Assert.False(selector.OnExited(TimeSpan.Zero));
        Assert.False(selector.OnExited(TimeSpan.Zero)); // 已是最后一个：继续重试它
        Assert.Equal(1, selector.Current);

        var stable = new PlaybackCandidateSelector(2);
        Assert.False(stable.OnExited(TimeSpan.FromSeconds(1)));
        Assert.False(stable.OnExited(TimeSpan.FromMinutes(5))); // 正常播放一段时间后退出：计数清零
        Assert.False(stable.OnExited(TimeSpan.FromSeconds(1)));
        Assert.Equal(0, stable.Current);

        var none = new PlaybackCandidateSelector(0);
        Assert.False(none.HasCandidate);
        Assert.False(none.OnExited(TimeSpan.Zero));
    }

    [Fact]
    public void MacOpusAudioPlayer_WithMissingProgram_DoesNotThrow()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"no-such-player-{Guid.NewGuid():N}");
        using var player = new MacOpusAudioPlayer([new PcmPlaybackCommand("missing", missing, ["pipe:0"]), new PcmPlaybackCommand("missing2", missing + "2", [])]);
        var encoder = new OpusPcmEncoder(packet => player.PlayOpusPacket(packet));
        encoder.Write(new short[OpusAudioFormat.FrameSamplesPerChannel * OpusAudioFormat.Channels * 3]);
        player.Muted = true;
        player.PlayOpusPacket([1, 2, 3]);
        player.PlayOpusPacket([]);
    }

    // ---------------- 能力描述 ----------------

    private static MacCapabilityInputs ReadyMac() => new()
    {
        IsMacOS = true,
        IsArm64 = true,
        FfmpegFound = true,
        HasAvFoundation = true,
        HasHevcVideoToolboxEncoder = true,
        HasHevcDecoder = true,
        HasVideoToolboxHwAccel = true,
        HevcHardwareDecode = true,
        EncoderProbe = MacProbeState.Succeeded,
        DecoderProbe = MacProbeState.Succeeded,
        NativeAvailable = true,
        DisplayCount = 2,
        ScreenRecording = true,
        Accessibility = true
    };

    [Fact]
    public void MacCapabilities_AllGranted_ScreenOnly_NoSystemAudioWithoutLoopback()
    {
        var caps = MacCapabilities.Build(ReadyMac());
        Assert.True(caps.CanShareScreen);
        Assert.False(caps.CanShareWindow);
        Assert.Equal(MacHints.WindowShareUnsupported, caps.WindowShareHint);
        Assert.False(caps.CanShareAudio);
        Assert.Equal(UnixDependencyHints.MacSystemAudioUnavailable, caps.AudioHint);
        Assert.True(caps.CanBeControlled);
        Assert.True(caps.CanView);
        Assert.Empty(caps.Notices);
        Assert.Null(caps.ScreenShareHint);
        Assert.Null(caps.ViewHint);

        var withBlackHole = MacCapabilities.Build(ReadyMac() with { LoopbackAudioDevice = "BlackHole 2ch" });
        Assert.True(withBlackHole.CanShareAudio);
        Assert.Null(withBlackHole.AudioHint);

        // 后台实测还没结束：暂按静态条件判断（开始共享 / 观看时再以实测为准）
        var pending = MacCapabilities.Build(ReadyMac() with { EncoderProbe = MacProbeState.Pending, DecoderProbe = MacProbeState.Pending });
        Assert.True(pending.CanShareScreen);
        Assert.True(pending.CanView);

        // 设置页“本机能力”分别说明能否共享（H.265 硬件编码）与能否观看（H.265 硬件解码）
        var entries = ScreenShare.Streaming.ScreenShareUi.CapabilityEntries(caps);
        Assert.Equal(["可以共享", "可以观看"], entries.Select(e => e["value"]));
    }

    [Fact]
    public void MacCapabilities_MissingPermissions_DisableAndExplain()
    {
        var noRecording = MacCapabilities.Build(ReadyMac() with { ScreenRecording = false, LoopbackAudioDevice = "BlackHole 2ch" });
        Assert.False(noRecording.CanShare);
        Assert.Equal(MacHints.ScreenRecordingPermission, noRecording.ScreenShareHint);
        Assert.Contains(MacHints.ScreenRecordingNotice, noRecording.Notices);
        Assert.False(noRecording.CanShareAudio);
        Assert.False(noRecording.CanBeControlled);
        Assert.Equal(MacHints.ControlNeedsScreenShare, noRecording.RemoteControlHint);
        Assert.True(noRecording.CanView); // 观看不需要任何权限

        // 权限名称：屏幕录制（macOS 15 起为“屏幕与系统录音”）
        Assert.Equal("屏幕录制（macOS 15 起为“屏幕与系统录音”）", MacHints.ScreenRecordingPermissionName);
        Assert.Contains(MacHints.ScreenRecordingPermissionName, MacHints.ScreenRecordingPermission);
        Assert.Contains("系统设置 → 隐私与安全性", MacHints.ScreenRecordingPermission);
        Assert.Equal(MacHints.ScreenRecordingPermission, MacHints.ScreenRecordingNotice.Message);

        var noAccessibility = MacCapabilities.Build(ReadyMac() with { Accessibility = false });
        Assert.True(noAccessibility.CanShareScreen);
        Assert.False(noAccessibility.CanBeControlled);
        Assert.Equal(UnixDependencyHints.MacAccessibilityPermission, noAccessibility.RemoteControlHint);
        Assert.Equal([UnixDependencyHints.MacAccessibilityNotice], noAccessibility.Notices);

        // 两项都缺：两条提示都列出（屏幕录制在前）
        var both = MacCapabilities.Build(ReadyMac() with { ScreenRecording = false, Accessibility = false });
        Assert.Equal([MacHints.ScreenRecordingNotice, UnixDependencyHints.MacAccessibilityNotice], both.Notices);

        // 无法判断（null）按已授权处理
        var unknown = MacCapabilities.Build(ReadyMac() with { ScreenRecording = null, Accessibility = null });
        Assert.True(unknown.CanShareScreen && unknown.CanBeControlled);
    }

    [Fact]
    public void MacCapabilities_MissingDependencies()
    {
        var noFfmpeg = MacCapabilities.Build(ReadyMac() with
        {
            FfmpegFound = false, HasAvFoundation = false, HasHevcVideoToolboxEncoder = false, HasHevcDecoder = false, HasVideoToolboxHwAccel = false
        });
        Assert.False(noFfmpeg.CanShare);
        Assert.False(noFfmpeg.CanView);
        Assert.False(noFfmpeg.CanShareAudio);
        Assert.False(noFfmpeg.CanBeControlled);
        Assert.Equal(UnixDependencyHints.FfmpegMissingTitle, noFfmpeg.Notices[0].Title);
        Assert.Contains("brew install ffmpeg", noFfmpeg.ScreenShareHint);
        Assert.Contains("brew install ffmpeg", noFfmpeg.ViewHint);

        var noAvFoundation = MacCapabilities.Build(ReadyMac() with { HasAvFoundation = false });
        Assert.False(noAvFoundation.CanShareScreen);
        Assert.Equal(MacHints.AvFoundationMissing, noAvFoundation.ScreenShareHint);
        Assert.Contains(noAvFoundation.Notices, n => n.Title == MacHints.AvFoundationMissingTitle);
        Assert.True(noAvFoundation.CanView);

        var noNative = MacCapabilities.Build(ReadyMac() with { NativeAvailable = false, NativeError = "CoreGraphics" });
        Assert.False(noNative.CanShareScreen);
        Assert.Contains("CoreGraphics", noNative.ScreenShareHint);
        Assert.Contains(noNative.Notices, n => n.Title == MacHints.FrameworkUnavailableTitle);

        var noDisplay = MacCapabilities.Build(ReadyMac() with { DisplayCount = 0 });
        Assert.Equal(MacHints.NoMonitor, noDisplay.ScreenShareHint);

        var notMac = MacCapabilities.Build(ReadyMac() with { IsMacOS = false });
        Assert.Equal(MacHints.NotMacOS, notMac.ScreenShareHint);
        Assert.False(notMac.CanView);
        Assert.Equal(MacHints.NotMacOSView, notMac.ViewHint);
    }

    [Fact]
    public void MacCapabilities_SharingNeedsHevcHardwareEncoder()
    {
        string noEncoderMessage = VideoEncoderPolicy.NoHardwareEncoderMessage;

        // ffmpeg 没有 hevc_videotoolbox：不能共享，顶部提示重装 ffmpeg（仍可观看）
        var noEncoder = MacCapabilities.Build(ReadyMac() with { HasHevcVideoToolboxEncoder = false });
        Assert.False(noEncoder.CanShareScreen);
        Assert.Equal(noEncoderMessage + MacHints.FfmpegNoHardwareEncoder, noEncoder.ScreenShareHint);
        Assert.Contains(noEncoder.Notices, n => n.Title == MacHints.FfmpegNoHardwareEncoderTitle);
        Assert.False(noEncoder.CanBeControlled);
        Assert.True(noEncoder.CanView);

        // 有编码器但试编码失败（本机不支持 H.265 硬件编码）：不能共享，只在“本机能力”里说明，不加顶部提示
        var probeFailed = MacCapabilities.Build(ReadyMac() with { EncoderProbe = MacProbeState.Failed });
        Assert.False(probeFailed.CanShareScreen);
        Assert.Equal(noEncoderMessage + MacHints.HardwareEncodeUnsupported, probeFailed.ScreenShareHint);
        Assert.Empty(probeFailed.Notices);
        Assert.True(probeFailed.CanView);
        var entries = ScreenShare.Streaming.ScreenShareUi.CapabilityEntries(probeFailed);
        Assert.Equal("无法共享：" + noEncoderMessage + MacHints.HardwareEncodeUnsupported, entries[0]["value"]);
        Assert.Equal("可以观看", entries[1]["value"]);
    }

    [Fact]
    public void MacCapabilities_ViewingNeedsHevcHardwareDecode()
    {
        string noDecoderMessage = ScreenShare.Streaming.ScreenShareProtocol.NoHardwareDecoderMessage;

        void AssertCannotView(MacCapabilityInputs inputs, string reason, bool ffmpegNotice)
        {
            var caps = MacCapabilities.Build(inputs);
            Assert.False(caps.CanView);
            Assert.True(caps.CanShareScreen); // 不影响共享
            Assert.Equal(noDecoderMessage + reason, caps.ViewHint);
            Assert.Equal(ffmpegNotice, caps.Notices.Any(n => n.Title == MacHints.FfmpegNoHardwareDecodeTitle));
        }

        AssertCannotView(ReadyMac() with { HasHevcDecoder = false }, MacHints.FfmpegNoHevcDecoder, ffmpegNotice: true);
        AssertCannotView(ReadyMac() with { HasVideoToolboxHwAccel = false }, MacHints.FfmpegNoVideoToolbox, ffmpegNotice: true);
        // 系统表示不能硬解 H.265（老款 Intel Mac）
        AssertCannotView(ReadyMac() with { HevcHardwareDecode = false, IsArm64 = false }, MacHints.HardwareDecodeUnsupported, ffmpegNotice: false);
        AssertCannotView(ReadyMac() with { HevcHardwareDecode = false }, MacHints.HardwareDecodeUnsupported, ffmpegNotice: false);
        // 无法查询：Intel 按不能（Apple 芯片按能）
        AssertCannotView(ReadyMac() with { HevcHardwareDecode = null, IsArm64 = false }, MacHints.HardwareDecodeUnknown, ffmpegNotice: false);
        Assert.True(MacCapabilities.Build(ReadyMac() with { HevcHardwareDecode = null, IsArm64 = true }).CanView);
        // 强制硬件帧的试解码失败
        AssertCannotView(ReadyMac() with { DecoderProbe = MacProbeState.Failed }, MacHints.HardwareDecodeProbeFailed, ffmpegNotice: false);

        Assert.Null(MacHints.HardwareDecoderProblem(true, true, true, false, probeFailed: false));
        Assert.Equal(MacHints.FfmpegNoHevcDecoder, MacHints.HardwareDecoderProblem(false, false, false, false, probeFailed: true));
    }

    [Fact]
    public void MacHints_MentionOnlyHevcHardware_NoH264OrSoftware()
    {
        var texts = typeof(MacHints).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(f => f.FieldType == typeof(string))
            .Select(f => (string)f.GetValue(null)!)
            .Concat([
                MacHints.EncoderMissing(MacHints.HardwareEncoderProblem(true)),
                MacHints.EncoderMissing(MacHints.HardwareEncoderProblem(false)),
                MacHints.DecoderMissing(MacHints.HardwareDecoderProblem(true, true, false, false, false)!),
                MacHints.FrameworkUnavailable(null)
            ])
            .ToList();
        Assert.True(texts.Count > 15);
        foreach (var text in texts)
        {
            Assert.DoesNotContain("264", text);
            Assert.DoesNotContain("x264", text);
            Assert.DoesNotContain("软件解码", text);
            Assert.DoesNotContain("软解", text);
        }
        Assert.DoesNotContain(texts, t => t.Contains("屏幕录制") && !t.Contains(MacHints.ScreenRecordingPermissionName) && t != MacHints.ScreenRecordingTitle && t != MacHints.ScreenRecordingPermissionName);
    }

    [Fact]
    public async Task MacPlatform_OnNonMacSystems_DegradesWithoutTouchingFrameworks()
    {
        if (OperatingSystem.IsMacOS()) return;
        var platform = new MacScreenSharePlatform(new FfmpegToolchain(() => "ffmpeg", p => FfmpegInfo.Minimal(p)));
        var caps = platform.GetCapabilities();
        Assert.False(caps.CanShare);
        Assert.Equal(MacHints.NotMacOS, caps.ScreenShareHint);
        Assert.False(caps.CanView); // 没有 VideoToolbox 就不能硬解，也就不能观看（没有软件解码）
        Assert.Equal(MacHints.NotMacOSView, caps.ViewHint);
        Assert.DoesNotContain(caps.Notices, n => n.Message.Contains("暂不支持", StringComparison.Ordinal) && n.Title == "暂不支持");
        Assert.Equal(caps, platform.GetCapabilities()); // 第二次探测（进入页面）同样不触碰系统框架

        Assert.Empty(platform.Sources.GetWindows());
        Assert.Empty(platform.Sources.GetMonitors());
        Assert.False(platform.Sources.IsValidWindow(1));
        var monitor = new CapturableMonitorInfo(1, "uuid", 0, 0, 1920, 1080, true, "屏幕 1");
        Assert.Null(await platform.Sources.CaptureMonitorThumbnailAsync(monitor, 288, 162));
        Assert.Null(await platform.Sources.CaptureWindowThumbnailAsync(1, 288, 162));

        var target = new VideoCaptureTarget("fullscreen", 0, 1, "uuid", "wgc");
        platform.InputInjector.InjectMouse(target, 0.5, 0.5, RemoteMouseFlags.Move | RemoteMouseFlags.LeftDown, 0);
        platform.InputInjector.InjectMouse(target, 0.5, 0.5, RemoteMouseFlags.Wheel, 120);
        platform.InputInjector.InjectKey(0x1E, false, false);
        platform.InputInjector.InjectKey(0x1E, false, true);

        // 光标源：macOS 实现（服务端据此采样）；非 macOS 上取不到，不加载任何框架
        var cursor = Assert.IsType<MacCursorSource>(platform.CursorSource);
        Assert.Null(cursor.Sample(target));
        Assert.Null(cursor.Sample(new VideoCaptureTarget("window", 123, 0, "", "wgc")));
        Assert.Null(cursor.GetShape(0));
        Assert.Null(cursor.GetShape(12345));
        Assert.Equal(0, cursor.CachedShapeCount);

        using var player = platform.CreateAudioPlayer();
        Assert.NotNull(player);
        Assert.False(MacPermissions.RequestScreenRecordingAccessOnce());
        Assert.Null(MacPermissions.HasScreenRecordingAccess());
        Assert.Null(MacPermissions.HasAccessibilityAccess());
        Assert.Empty(MacDisplays.Enumerate());
    }

    // ---------------- 光标：坐标、位图、形状登记、Objective-C 调用约定 ----------------

    [Fact]
    public void MacCursorGeometry_GlobalPointsToCaptureSource()
    {
        // Retina 主屏：1512×982 点 = 3024×1964 像素
        var retina = Display(1, 0, 0, 0, 1512, 982, 3024, 1964, main: true);
        Assert.Equal((0.5, 0.5), MacCursorGeometry.ToSourceCoordinates(retina, 756, 491));
        Assert.Equal((0.0, 0.0), MacCursorGeometry.ToSourceCoordinates(retina, 0, 0));
        var (x, y) = MacCursorGeometry.ToSourceCoordinates(retina, 378, 245.5);
        Assert.Equal(0.25, x, 9);
        Assert.Equal(0.25, y, 9);

        // 主屏左侧、略高的外接屏：全局点坐标为负
        var external = Display(5, 1, -1920, -200, 1920, 1080, 1920, 1080);
        Assert.Equal((0.5, 0.5), MacCursorGeometry.ToSourceCoordinates(external, -960, 340));

        // 光标在其他屏幕上：超出 0–1（服务端按不可见处理）
        var (ox, _) = MacCursorGeometry.ToSourceCoordinates(external, 100, 100);
        Assert.True(ox > 1);
        var (lx, _) = MacCursorGeometry.ToSourceCoordinates(retina, -1, 10);
        Assert.True(lx < 0);

        // 与远控注入互逆：0–1 → 全局点（MacDisplays.ToGlobalPoint）→ 0–1
        foreach (var (sx, sy) in new[] { (0.1, 0.2), (0.5, 0.5), (0.73, 0.91) })
        {
            var (gx, gy) = MacDisplays.ToGlobalPoint(external.X, external.Y, external.Width, external.Height, sx, sy);
            var (rx, ry) = MacCursorGeometry.ToSourceCoordinates(external, gx, gy);
            Assert.Equal(sx, rx, 9);
            Assert.Equal(sy, ry, 9);
        }

        // 无效输入：区域外
        Assert.Equal((-1.0, -1.0), MacCursorGeometry.ToSourceCoordinates(retina, double.NaN, 0));
        Assert.Equal((-1.0, -1.0), MacCursorGeometry.ToSourceCoordinates(Display(2, 0, 0, 0, 0, 0, 0, 0), 1, 1));
        // 取不到像素尺寸时按点尺寸
        Assert.Equal((0.5, 0.5), MacCursorGeometry.ToSourceCoordinates(Display(3, 0, 100, 0, 800, 600, 0, 0), 500, 300));
    }

    [Fact]
    public void MacCursorGeometry_BitmapSizeAndHotspotFollowDisplayScale()
    {
        Assert.Equal((64, 64), MacCursorGeometry.ComputeBitmapSize(32, 32, 2));        // Retina
        Assert.Equal((32, 32), MacCursorGeometry.ComputeBitmapSize(32, 32, 1));
        Assert.Equal((17, 23), MacCursorGeometry.ComputeBitmapSize(17, 23, double.NaN)); // 缩放比无效按 1
        Assert.Equal((28, 42), MacCursorGeometry.ComputeBitmapSize(16, 24, 1.75));      // 缩放显示模式
        Assert.Equal((256, 128), MacCursorGeometry.ComputeBitmapSize(200, 100, 2));     // 较长边限制在 256
        Assert.Null(MacCursorGeometry.ComputeBitmapSize(0, 32, 2));
        Assert.Null(MacCursorGeometry.ComputeBitmapSize(32, double.PositiveInfinity, 2));
        Assert.Null(MacCursorGeometry.ComputeBitmapSize(5000, 32, 1));

        // 热点（点，左上角为原点）→ 像素：按像素宽 / 点宽换算后取所在像素，限制在位图内
        Assert.Equal((8, 6), MacCursorGeometry.ScaleHotspot(4, 3, 32, 32, 64, 64));
        Assert.Equal((9, 6), MacCursorGeometry.ScaleHotspot(4.5, 3.2, 32, 32, 64, 64));
        Assert.Equal((63, 0), MacCursorGeometry.ScaleHotspot(40, -2, 32, 32, 64, 64));
        Assert.Equal((0, 0), MacCursorGeometry.ScaleHotspot(double.NaN, double.NaN, 32, 32, 64, 64));
        Assert.Equal((5, 5), MacCursorGeometry.ScaleHotspot(5, 5, 0, 0, 64, 64)); // 尺寸无效按 1:1
        // 被限制到 256 的大光标：热点同比缩小
        var size = MacCursorGeometry.ComputeBitmapSize(200, 100, 2)!.Value;
        Assert.Equal((128, 64), MacCursorGeometry.ScaleHotspot(100, 50, 200, 100, size.Width, size.Height));
    }

    [Fact]
    public void MacCursorBitmaps_UnpremultipliesBitmapContextOutput()
    {
        // kCGImageAlphaPremultipliedFirst | kCGBitmapByteOrder32Little：内存中为预乘的 B G R A
        Assert.Equal(0x2002u, MacCursorBitmaps.BitmapInfo);
        Assert.Equal(3, MacCursorBitmaps.InterpolationHigh);

        // 2×2，每行 12 字节（4 字节行尾填充）
        byte[] premultiplied =
        [
            64, 32, 0, 128,   255, 255, 255, 255,   9, 9, 9, 9,
            10, 20, 30, 0,    0, 0, 0, 255,         9, 9, 9, 9
        ];
        var straight = MacCursorBitmaps.ToStraightBgra(premultiplied, 2, 2, 12);
        Assert.Equal(
            new byte[]
            {
                128, 64, 0, 128,  255, 255, 255, 255,
                0, 0, 0, 0,       0, 0, 0, 255
            },
            straight);

        // 半透明白色阴影（预乘后各通道 = alpha）还原为纯白
        var shadow = MacCursorBitmaps.ToStraightBgra([77, 77, 77, 77], 1, 1, 4);
        Assert.Equal(new byte[] { 255, 255, 255, 77 }, shadow);

        Assert.Throws<ArgumentOutOfRangeException>(() => MacCursorBitmaps.ToStraightBgra(new byte[16], 2, 2, 4));
        Assert.Throws<ArgumentException>(() => MacCursorBitmaps.ToStraightBgra(new byte[15], 2, 2, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => MacCursorBitmaps.ToStraightBgra(new byte[16], 0, 2, 8));

        Assert.True(MacCursorBitmaps.IsFullyTransparent(new byte[16]));
        Assert.False(MacCursorBitmaps.IsFullyTransparent([0, 0, 0, 0, 0, 0, 0, 1]));
    }

    private static CursorShapeImage Shape(int w, int h, int hx, int hy, byte fill, byte alpha = 255)
    {
        var bgra = new byte[w * h * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = bgra[i + 1] = bgra[i + 2] = fill;
            bgra[i + 3] = alpha;
        }
        return new CursorShapeImage(w, h, hx, hy, bgra);
    }

    [Fact]
    public void MacCursorTracker_KeysByContent_CachesFifo_AndHidesTransparentShapes()
    {
        // 内容相同（即使是不同的对象，如系统每次重建的 NSCursor）→ 同一个 key；热点或像素不同 → 不同 key；从不为 0
        long arrow = MacCursorBitmaps.ShapeKey(Shape(32, 32, 2, 2, 0));
        Assert.Equal(arrow, MacCursorBitmaps.ShapeKey(Shape(32, 32, 2, 2, 0)));
        Assert.NotEqual(arrow, MacCursorBitmaps.ShapeKey(Shape(32, 32, 3, 2, 0)));
        Assert.NotEqual(arrow, MacCursorBitmaps.ShapeKey(Shape(32, 32, 2, 2, 1)));
        Assert.NotEqual(arrow, MacCursorBitmaps.ShapeKey(Shape(16, 64, 2, 2, 0)));
        Assert.True(arrow > 0);

        var tracker = new MacCursorTracker();
        Assert.Equal(0, tracker.Register(null, out bool t0));
        Assert.False(t0);
        Assert.Equal(0, tracker.Register(new CursorShapeImage(4, 4, 0, 0, new byte[8]), out _)); // 像素不足
        Assert.Null(tracker.GetShape(0));

        var ibeam = Shape(18, 36, 9, 18, 0);
        long key = tracker.Register(ibeam, out bool transparent);
        Assert.False(transparent);
        Assert.Same(ibeam, tracker.GetShape(key));
        Assert.Equal(key, tracker.Register(Shape(18, 36, 9, 18, 0), out _)); // 再次出现：沿用缓存
        Assert.Same(ibeam, tracker.GetShape(key));
        Assert.Equal(1, tracker.CachedShapeCount);

        // 全透明（程序隐藏光标时的空白光标）
        long blank = tracker.Register(Shape(16, 16, 0, 0, 0, alpha: 0), out bool blankTransparent);
        Assert.True(blankTransparent);
        Assert.NotEqual(0, blank);

        // 先进先出，最多 64 个
        for (int i = 0; i < MacCursorTracker.MaxCachedShapes; i++)
        {
            tracker.Register(Shape(8, 8, 0, 0, (byte)(i + 10)), out _);
        }
        Assert.Equal(MacCursorTracker.MaxCachedShapes, tracker.CachedShapeCount);
        Assert.Null(tracker.GetShape(key)); // 最早的被淘汰
        Assert.NotNull(tracker.GetShape(MacCursorBitmaps.ShapeKey(Shape(8, 8, 0, 0, 73))));
    }

    [Fact]
    public void MacCursorTracker_SampleAndRefreshRules()
    {
        Assert.Equal(new CursorSample(true, 0.25, 0.75, 42), MacCursorTracker.BuildSample(true, 0.25, 0.75, 42, transparent: false));
        Assert.Equal(new CursorSample(false, 0.25, 0.75, 42), MacCursorTracker.BuildSample(false, 0.25, 0.75, 42, transparent: false)); // CGCursorIsVisible 为假
        Assert.Equal(new CursorSample(false, 0.25, 0.75, 0), MacCursorTracker.BuildSample(true, 0.25, 0.75, 42, transparent: true));   // 空白光标
        Assert.Equal(new CursorSample(true, 0.5, 0.5, 0), MacCursorTracker.BuildSample(true, 0.5, 0.5, 0, transparent: false));       // 取不到形状：默认箭头

        // 形状最多每 33 毫秒读一次；采集屏缩放比变化时立即重读
        long interval = MacCursorSource.ShapeRefreshMilliseconds;
        Assert.True(MacCursorTracker.ShouldRefreshShape(false, 0, 0, 0, 2, interval));
        Assert.False(MacCursorTracker.ShouldRefreshShape(true, 1000, 1000 + interval - 1, 2, 2, interval));
        Assert.True(MacCursorTracker.ShouldRefreshShape(true, 1000, 1000 + interval, 2, 2, interval));
        Assert.True(MacCursorTracker.ShouldRefreshShape(true, 1000, 1001, 2, 1, interval));
    }

    [Fact]
    public void MacObjCAbi_StructReturnsAndSelectorSignatures()
    {
        // NSPoint / NSSize 为两个 double（16 字节）：arm64 与 x86_64 都经寄存器返回，用 objc_msgSend（不需要 _stret）
        Assert.Equal(16, MacObjCAbi.PointSize);
        Assert.Equal(16, MacObjCAbi.SizeSize);
        Assert.Equal(32, MacObjCAbi.RectSize);
        Assert.Equal(16, MacObjCAbi.RectWidthOffset);
        foreach (var arch in new[] { System.Runtime.InteropServices.Architecture.Arm64, System.Runtime.InteropServices.Architecture.X64 })
        {
            Assert.False(MacObjCAbi.RequiresStructReturnEntry(arch, MacObjCAbi.PointSize));
            Assert.False(MacObjCAbi.RequiresStructReturnEntry(arch, MacObjCAbi.SizeSize));
        }
        // NSRect（32 字节）在 x86_64 上才需要 objc_msgSend_stret；arm64 没有 _stret
        Assert.True(MacObjCAbi.RequiresStructReturnEntry(System.Runtime.InteropServices.Architecture.X64, MacObjCAbi.RectSize));
        Assert.False(MacObjCAbi.RequiresStructReturnEntry(System.Runtime.InteropServices.Architecture.Arm64, MacObjCAbi.RectSize));

        // 选择器参数个数与各 objc_msgSend 入口的参数表一致（self、_cmd 之后）
        Assert.Equal(0, MacObjCAbi.SelectorArgumentCount(MacObjCNames.CurrentSystemCursor));
        Assert.Equal(0, MacObjCAbi.SelectorArgumentCount(MacObjCNames.Image));
        Assert.Equal(0, MacObjCAbi.SelectorArgumentCount(MacObjCNames.HotSpot));
        Assert.Equal(0, MacObjCAbi.SelectorArgumentCount(MacObjCNames.Size));
        Assert.Equal(3, MacObjCAbi.SelectorArgumentCount(MacObjCNames.CGImageForProposedRect)); // NSRect*、NSGraphicsContext*、NSDictionary*
        Assert.Equal(0, MacObjCAbi.SelectorArgumentCount(""));
    }

    // ---------------- 缩略图与 PNG 解码 ----------------

    [Fact]
    public void Thumbnail_ArgumentsForScreencaptureAndSips()
    {
        Assert.Equal(["-x", "-D", "1", "-t", "png", "/tmp/a.png"], MacScreenSourceProvider.BuildScreencaptureArgs(0, "/tmp/a.png"));
        Assert.Equal("3", MacScreenSourceProvider.BuildScreencaptureArgs(2, "/tmp/a.png")[2]);
        Assert.Equal(["-Z", "576", "/tmp/a.png"], MacScreenSourceProvider.BuildSipsDownscaleArgs("/tmp/a.png", 288, 162));
    }

    [Fact]
    public void Thumbnail_FromScreenshotPng_IsLetterboxedToExactSize()
    {
        // 16:10 的截图（红色）放进 288×162：等比缩到 259×162，左右各留黑边
        int w = 1440, h = 900;
        var bgra = new byte[w * h * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i + 2] = 255;
            bgra[i + 3] = 255;
        }
        var screenshot = PngEncoder.EncodeBgra(bgra, w, h, w * 4, includeAlpha: true);
        Assert.Equal((1440, 900), PngBgraDecoder.ReadSize(screenshot));

        var base64 = MacScreenSourceProvider.ThumbnailFromPng(screenshot, 288, 162);
        Assert.NotNull(base64);
        var thumb = PngBgraDecoder.Decode(Convert.FromBase64String(base64!));
        Assert.NotNull(thumb);
        Assert.Equal((288, 162), (thumb!.Width, thumb.Height));
        var (x0, _, fitW, _) = BgraImage.ComputeFit(w, h, 288, 162);
        Assert.Equal(14, x0);
        Assert.Equal(259, fitW);
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(thumb, 0, 81));
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(thumb, 287, 81));
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, Pixel(thumb, 144, 81));

        Assert.Null(MacScreenSourceProvider.ThumbnailFromPng([1, 2, 3], 288, 162));
    }

    private static byte[] Pixel(BgraBitmap bitmap, int x, int y) => bitmap.Pixels.AsSpan(y * bitmap.Stride + x * 4, 4).ToArray();

    [Fact]
    public void PngDecoder_RoundTripsPngEncoderOutput()
    {
        int w = 37, h = 23;
        var bgra = new byte[w * h * 4];
        var rng = new Random(7);
        rng.NextBytes(bgra);
        foreach (bool alpha in new[] { false, true })
        {
            var decoded = PngBgraDecoder.Decode(PngEncoder.EncodeBgra(bgra, w, h, w * 4, includeAlpha: alpha));
            Assert.NotNull(decoded);
            Assert.Equal((w, h), (decoded!.Width, decoded.Height));
            for (int i = 0; i < bgra.Length; i += 4)
            {
                Assert.Equal(bgra[i], decoded.Pixels[i]);
                Assert.Equal(bgra[i + 1], decoded.Pixels[i + 1]);
                Assert.Equal(bgra[i + 2], decoded.Pixels[i + 2]);
                Assert.Equal(255, decoded.Pixels[i + 3]);
            }
        }
    }

    [Fact]
    public void PngDecoder_AllFilterTypes_SubByteDepthsAndPalettes()
    {
        // RGB 8 位，逐行轮换 None / Sub / Up / Average / Paeth 五种滤波
        int w = 19, h = 10;
        var rng = new Random(11);
        var rows = Enumerable.Range(0, h).Select(_ =>
        {
            var row = new byte[w * 3];
            rng.NextBytes(row);
            return row;
        }).ToArray();
        var rgb = PngBgraDecoder.Decode(BuildPng(w, h, 8, 2, rows, bytesPerPixel: 3));
        Assert.NotNull(rgb);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Assert.Equal(new[] { rows[y][x * 3 + 2], rows[y][x * 3 + 1], rows[y][x * 3], (byte)255 }, Pixel(rgb!, x, y));
            }
        }

        // RGBA 16 位：取高字节
        var rows16 = Enumerable.Range(0, 3).Select(y => Enumerable.Range(0, 5).SelectMany(x => new byte[]
        {
            (byte)(x * 40), 0x7F, (byte)(y * 60), 0x01, 0x10, 0xFF, 0xAA, 0x00
        }).ToArray()).ToArray();
        var rgba16 = PngBgraDecoder.Decode(BuildPng(5, 3, 16, 6, rows16, bytesPerPixel: 8));
        Assert.Equal(new byte[] { 0x10, (byte)(2 * 60), (byte)(3 * 40), 255 }, Pixel(rgba16!, 3, 2));

        // 灰度 1 位，宽度不是 8 的倍数
        var mono = new[] { new byte[] { 0b1010_1010, 0b1100_0000 }, new byte[] { 0b0000_0000, 0b0100_0000 } };
        var gray1 = PngBgraDecoder.Decode(BuildPng(10, 2, 1, 0, mono, bytesPerPixel: 1));
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel(gray1!, 0, 0));
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(gray1!, 1, 0));
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel(gray1!, 8, 0));
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(gray1!, 8, 1));
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel(gray1!, 9, 1));

        // 调色板 2 位
        byte[] palette = [255, 0, 0, 0, 255, 0, 0, 0, 255, 10, 20, 30];
        var indexed = new[] { new byte[] { 0b00_01_10_11, 0b11_00_0000 } };
        var pal2 = PngBgraDecoder.Decode(BuildPng(6, 1, 2, 3, indexed, bytesPerPixel: 1, palette: palette));
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, Pixel(pal2!, 0, 0));
        Assert.Equal(new byte[] { 0, 255, 0, 255 }, Pixel(pal2!, 1, 0));
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, Pixel(pal2!, 2, 0));
        Assert.Equal(new byte[] { 30, 20, 10, 255 }, Pixel(pal2!, 3, 0));
        Assert.Equal(new byte[] { 30, 20, 10, 255 }, Pixel(pal2!, 4, 0));

        // 声明隔行但数据不是 Adam7 布局（损坏）、截断、缺调色板、非 PNG：返回 null（隔行本身由共用的 PngCodec 支持）
        Assert.Null(PngBgraDecoder.Decode(BuildPng(w, h, 8, 2, rows, bytesPerPixel: 3, interlace: 1)));
        var full = BuildPng(w, h, 8, 2, rows, bytesPerPixel: 3);
        Assert.Null(PngBgraDecoder.Decode(full.AsSpan(0, full.Length / 2)));
        Assert.Null(PngBgraDecoder.Decode(BuildPng(6, 1, 2, 3, indexed, bytesPerPixel: 1)));
        Assert.Null(PngBgraDecoder.Decode(Encoding.ASCII.GetBytes("not a png file at all")));
        Assert.Null(PngBgraDecoder.ReadSize([1, 2, 3]));
        Assert.Null(PngBgraDecoder.Decode(full, maxPixels: 10));
    }

    /// <summary>测试用 PNG 生成：逐行轮换五种滤波（按 PNG 规范正向变换）。</summary>
    private static byte[] BuildPng(int width, int height, int bitDepth, int colorType, byte[][] rows, int bytesPerPixel, byte[]? palette = null, int interlace = 0)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = (byte)bitDepth;
        ihdr[9] = (byte)colorType;
        ihdr[12] = (byte)interlace;
        WriteChunk(ms, "IHDR", ihdr);
        if (palette is not null) WriteChunk(ms, "PLTE", palette);

        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
        {
            var prior = new byte[rows[0].Length];
            for (int y = 0; y < rows.Length; y++)
            {
                int filter = y % 5;
                var row = rows[y];
                var outRow = new byte[row.Length];
                for (int i = 0; i < row.Length; i++)
                {
                    int a = i >= bytesPerPixel ? row[i - bytesPerPixel] : 0;
                    int b = prior[i];
                    int c = i >= bytesPerPixel ? prior[i - bytesPerPixel] : 0;
                    int predictor = filter switch
                    {
                        1 => a,
                        2 => b,
                        3 => (a + b) >> 1,
                        4 => PaethPredictor(a, b, c),
                        _ => 0
                    };
                    outRow[i] = (byte)(row[i] - predictor);
                }
                z.WriteByte((byte)filter);
                z.Write(outRow);
                prior = row;
            }
        }
        // 拆成两个 IDAT 块，检验拼接
        var data = raw.ToArray();
        int half = data.Length / 2;
        WriteChunk(ms, "IDAT", data[..half]);
        WriteChunk(ms, "IDAT", data[half..]);
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static int PaethPredictor(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        Encoding.ASCII.GetBytes(type, header[4..]);
        stream.Write(header);
        stream.Write(data);
        uint crc = Crc32.Update(Crc32.Initial, header[4..]);
        crc = Crc32.Finish(Crc32.Update(crc, data));
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    // ---------------- 真实 ffmpeg（本机没有时跳过） ----------------

    [Fact]
    public async Task RealFfmpeg_PngVariants_DecodeLikeFfmpeg()
    {
        var ffmpeg = FfmpegLocator.Find();
        if (ffmpeg is null)
        {
            output.WriteLine($"跳过：未找到 ffmpeg（可设置环境变量 {FfmpegLocator.OverrideVariable}）");
            return;
        }
        var dir = Path.Combine(Path.GetTempPath(), $"ssmac-png-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            int w = 98, h = 62; // testsrc2 要求偶数尺寸；宽度不是 8 的倍数，检验 1 位格式的行尾填充
            foreach (var pixFmt in new[] { "rgb24", "rgba", "rgb48be", "rgba64be", "gray", "gray16be", "ya8", "ya16be", "pal8", "monob" })
            {
                var file = Path.Combine(dir, pixFmt + ".png");
                var encode = await FfmpegProcess.RunAsync(ffmpeg,
                    ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi", "-i", $"testsrc2=size={w}x{h}:rate=1",
                     "-frames:v", "1", "-pix_fmt", pixFmt, "-pred", "mixed", file], TimeSpan.FromSeconds(30));
                if (encode.ExitCode != 0 || !File.Exists(file))
                {
                    output.WriteLine($"跳过 {pixFmt}：{encode.StandardError}");
                    continue;
                }
                var reference = await FfmpegProcess.RunAsync(ffmpeg,
                    ["-hide_banner", "-loglevel", "error", "-nostdin", "-i", file, "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"], TimeSpan.FromSeconds(30));
                Assert.Equal(w * h * 4, reference.StandardOutput.Length);

                var decoded = PngBgraDecoder.Decode(await File.ReadAllBytesAsync(file));
                Assert.True(decoded is not null, $"{pixFmt} 无法解码");
                Assert.Equal((w, h), (decoded!.Width, decoded.Height));
                int maxDiff = 0;
                for (int i = 0; i < reference.StandardOutput.Length; i += 4)
                {
                    for (int c = 0; c < 3; c++)
                    {
                        maxDiff = Math.Max(maxDiff, Math.Abs(reference.StandardOutput[i + c] - decoded.Pixels[i + c]));
                    }
                }
                output.WriteLine($"{pixFmt}：最大差值 {maxDiff}");
                Assert.True(maxDiff <= 1, $"{pixFmt} 与 ffmpeg 的解码结果相差 {maxDiff}");
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task RealFfmpeg_AcceptsRawPcmDemuxerOptionsUsedForFfplay()
    {
        // ffplay 与 ffmpeg 用同一套选项路由：未知选项交给解复用器。这里用 ffmpeg 确认 -sample_rate / -ch_layout 被 s16le 解复用器接受
        var ffmpegPath = FfmpegLocator.Find();
        if (ffmpegPath is null)
        {
            output.WriteLine("跳过：未找到 ffmpeg");
            return;
        }
        var info = FfmpegProbe.Probe(ffmpegPath, TimeSpan.FromSeconds(10));
        Assert.NotNull(info);
        var file = Path.Combine(Path.GetTempPath(), $"ssmac-pcm-{Guid.NewGuid():N}.raw");
        await File.WriteAllBytesAsync(file, new byte[OpusAudioFormat.FrameBytes * 10]);
        try
        {
            var ffplayArgs = MacMediaDevices.BuildFfplayPcmArgs(info!.Version);
            int start = ffplayArgs.IndexOf("-f");
            var demuxerOptions = ffplayArgs.GetRange(start, ffplayArgs.Count - start - 1); // 去掉末尾的 pipe:0
            var args = new List<string> { "-hide_banner", "-nostdin" };
            args.AddRange(demuxerOptions);
            args.AddRange(["-i", file, "-f", "null", "-"]);
            var result = await FfmpegProcess.RunAsync(ffmpegPath, args, TimeSpan.FromSeconds(30));
            output.WriteLine(result.StandardError);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("48000 Hz, stereo", result.StandardError);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task RealFfmpeg_ProbeSampleDecodes_AndSoftwareFallbackIsNotMistakenForHardware()
    {
        var ffmpegPath = FfmpegLocator.Find();
        if (ffmpegPath is null)
        {
            output.WriteLine("跳过：未找到 ffmpeg");
            return;
        }
        var dir = Path.Combine(Path.GetTempPath(), $"ssmac-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "sample.hevc");
            await File.WriteAllBytesAsync(file, MacMediaDevices.ProbeSample());
            int frameBytes = MacMediaDevices.ProbeSampleWidth * MacMediaDevices.ProbeSampleHeight * 3 / 2;

            // 内置样本本身是完好的 320×240 H.265 单帧（软件解码只用来验证样本，产品代码不软解）
            var software = await FfmpegProcess.RunAsync(ffmpegPath,
                [.. FfmpegArgs.CommonPrefix, "-f", "hevc", "-i", file, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "nv12", "pipe:1"],
                TimeSpan.FromSeconds(30));
            Assert.Equal(0, software.ExitCode);
            Assert.Equal(frameBytes, software.StandardOutput.Length);

            // 强制硬件帧但实际是软件解码：帧过不了 hwdownload，试解码失败（不会把软解当成硬解）
            Assert.False(MacMediaDevices.ProbeDecoder(ffmpegPath, new FfmpegHardwareDecoder("software", [], "videotoolbox_vld"), file));

            if (!OperatingSystem.IsMacOS())
            {
                // 非 macOS 的 ffmpeg 没有 VideoToolbox：试解码、试编码都失败
                Assert.False(MacMediaDevices.ProbeDecoder(ffmpegPath, MacMediaDevices.VideoToolboxHevcDecoder, file));
                var info = FfmpegProbe.Probe(ffmpegPath, TimeSpan.FromSeconds(10));
                Assert.NotNull(info);
                Assert.False(MacMediaDevices.ProbeEncoder(ffmpegPath, info!.Version));
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
