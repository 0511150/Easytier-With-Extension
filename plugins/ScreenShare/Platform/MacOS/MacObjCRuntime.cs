// ============================================================================================
// Objective-C 运行时的最小绑定（光标形状用：NSCursor.currentSystemCursor → image / hotSpot → CGImage）。
//   - objc_msgSend 是按被调方法真实签名跳转的蹦床：在 Apple arm64 上必须按方法的确切（非变参）原型调用，
//     因此每种“参数 + 返回类型”组合单独声明一个 DllImport 入口（EntryPoint 都是 objc_msgSend）。
//   - 返回结构体：arm64 没有 objc_msgSend_stret，结构体一律经 objc_msgSend 返回（HFA 用 d0–d3，其余经 x8 间接返回）；
//     x86_64 上不超过 16 字节的结构体（NSPoint / NSSize = 两个 double，按 SysV 归为 SSE 类）经 xmm0 / xmm1 返回，同样用 objc_msgSend，
//     超过 16 字节（如 NSRect）才需要 objc_msgSend_stret——这里没有用到，规则见 MacObjCAbi（纯函数，有单元测试）。
//   - BOOL：arm64 为 bool、x86_64 为 signed char，都是 1 字节，按 byte 接收。
//   - 内存管理：类方法 / 属性返回的对象是 autorelease 的，只在当前自动释放池内有效；.NET 线程默认没有自动释放池，
//     每次访问都包在 objc_autoreleasePoolPush / Pop 之间。
//   - 插件不是 Cocoa 程序：NSCursor / NSImage 所在的 AppKit 需要先 dlopen（/System/Library/Frameworks/AppKit.framework/AppKit）。
//     调用前用 class_respondsToSelector 确认方法存在，避免向对象发送不认识的消息（会抛 Objective-C 异常并终止进程）。
// 只在 macOS 上调用；Windows / Linux（含单元测试）不会加载 libobjc。
// ============================================================================================

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using EasyTierExt.PluginKit.MacOS;

namespace ScreenShare.Platform.MacOS;

/// <summary>Objective-C 消息调用约定的纯函数部分（在任何系统上都能测）。</summary>
public static class MacObjCAbi
{
    /// <summary>
    /// 返回 <paramref name="structSize"/> 字节结构体的方法是否必须用 objc_msgSend_stret：
    /// 只有 x86_64 上超过 16 字节的结构体经内存返回需要；arm64 没有 _stret 变体，一律用 objc_msgSend。
    /// </summary>
    public static bool RequiresStructReturnEntry(Architecture architecture, int structSize) =>
        architecture == Architecture.X64 && structSize > 16;

    /// <summary>选择器的参数个数（冒号数），用于核对 objc_msgSend 入口的参数表（self、_cmd 之后的参数）。</summary>
    public static int SelectorArgumentCount(string selector) =>
        string.IsNullOrEmpty(selector) ? 0 : selector.Count(c => c == ':');

    /// <summary>NSPoint / CGPoint 的大小（字节）。</summary>
    public static int PointSize => Unsafe.SizeOf<CGPoint>();

    /// <summary>NSSize / CGSize 的大小（字节）。</summary>
    public static int SizeSize => Unsafe.SizeOf<CGSize>();

    /// <summary>NSRect / CGRect 的大小（字节）。</summary>
    public static int RectSize => Unsafe.SizeOf<CGRect>();

    /// <summary>CGRect 中 size.width 的偏移（字节，应为 16：origin 两个 double 之后）。</summary>
    public static int RectWidthOffset => (int)Marshal.OffsetOf<CGRect>(nameof(CGRect.Width));
}

/// <summary>光标形状用到的 Objective-C 类与选择器名（与 AppKit 头文件 NSCursor.h / NSImage.h 一致）。</summary>
public static class MacObjCNames
{
    public const string NSCursor = "NSCursor";
    public const string NSImage = "NSImage";

    /// <summary>+ (NSCursor *)currentSystemCursor（macOS 10.6+）：系统当前显示的光标（任何程序设置的），取不到时为 nil。</summary>
    public const string CurrentSystemCursor = "currentSystemCursor";

    /// <summary>@property(readonly, strong) NSImage *image。</summary>
    public const string Image = "image";

    /// <summary>@property(readonly) NSPoint hotSpot：热点，图像坐标（左上角为原点、y 向下），单位为点。</summary>
    public const string HotSpot = "hotSpot";

    /// <summary>@property NSSize size：图像尺寸（点）。</summary>
    public const string Size = "size";

    /// <summary>- (CGImageRef)CGImageForProposedRect:(NSRect *)rect context:(NSGraphicsContext *)ctx hints:(NSDictionary *)hints（macOS 10.6+）；返回的 CGImage 归 NSImage 所有，不要释放。</summary>
    public const string CGImageForProposedRect = "CGImageForProposedRect:context:hints:";
}

/// <summary>
/// 光标形状用到的返回结构体 / 结构体指针参数的 objc_msgSend 入口（通用入口与自动释放池见共用的 <see cref="ObjC"/>）。
/// </summary>
[SupportedOSPlatform("macos")]
internal static unsafe class MacObjC
{
    /// <summary>NSPoint f(id, SEL)：hotSpot（16 字节结构体，arm64 与 x86_64 都经寄存器返回）。</summary>
    [DllImport(ObjC.LibObjC, EntryPoint = "objc_msgSend")]
    public static extern CGPoint SendPoint(IntPtr receiver, IntPtr selector);

    /// <summary>NSSize f(id, SEL)：size（同上）。</summary>
    [DllImport(ObjC.LibObjC, EntryPoint = "objc_msgSend")]
    public static extern CGSize SendSize(IntPtr receiver, IntPtr selector);

    /// <summary>CGImageRef f(id, SEL, NSRect*, NSGraphicsContext*, NSDictionary*)：CGImageForProposedRect:context:hints:。</summary>
    [DllImport(ObjC.LibObjC, EntryPoint = "objc_msgSend")]
    public static extern IntPtr SendCGImageForProposedRect(IntPtr receiver, IntPtr selector, CGRect* proposedRect, IntPtr context, IntPtr hints);
}
