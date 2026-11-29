// =====================================================================================
// macOS：区分“用户退出本程序”与“系统注销 / 重启 / 关机”。
//
// Avalonia.Native 在 applicationShouldTerminate: 里触发 ShutdownRequested，被取消时返回 NSTerminateCancel。
// 菜单 Cmd+Q、Dock“退出”与系统结束会话走的都是这一步，事件参数里没有原因；而系统结束会话时若返回 NSTerminateCancel，
// 整个注销 / 重启 / 关机都会被中止（系统提示“某程序取消了注销”）。
//
// 判断方法：applicationShouldTerminate: 在处理退出 Apple 事件的过程中同步调用，此时
// [[NSAppleEventManager sharedAppleEventManager] currentAppleEvent] 就是那个事件。loginwindow 结束会话时发送的
// 'aevt'/'quit' 事件带 kAEQuitReason（'why?'）属性，值为 kAELogOut / kAEReallyLogOut / kAEShowRestartDialog /
// kAEShowShutdownDialog / kAERestart / kAEShutDown；Cmd+Q 由菜单直接调用 terminate:（没有当前 Apple 事件），
// Dock“退出”的 quit 事件不带原因。
//
// objc_msgSend 在 arm64 上必须按方法的真实签名调用，每种签名单独声明一个入口（参数与返回值只用指针与 32 位整数）。
// 只在 macOS 的界面线程（AppKit 主线程）上调用；任何失败都按“不是系统结束会话”处理。
// =====================================================================================

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EasyTierExt.App.Native;

internal static class MacSessionEnd
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";

    /// <summary>kCoreEventClass 'aevt'。</summary>
    public static readonly uint CoreEventClass = FourCharCode("aevt");

    /// <summary>kAEQuitApplication 'quit'。</summary>
    public static readonly uint QuitApplicationEvent = FourCharCode("quit");

    /// <summary>kAEQuitReason 'why?'：quit 事件的退出原因属性。</summary>
    public static readonly uint QuitReasonKeyword = FourCharCode("why?");

    /// <summary>
    /// 表示系统结束会话的退出原因：kAELogOut 'logo'、kAEReallyLogOut 'rlgo'、kAEShowRestartDialog 'rrst'、
    /// kAEShowShutdownDialog 'rsdn'、kAERestart 'rest'、kAEShutDown 'shut'。
    /// </summary>
    public static readonly IReadOnlyList<uint> SessionEndReasons =
        [FourCharCode("logo"), FourCharCode("rlgo"), FourCharCode("rrst"), FourCharCode("rsdn"), FourCharCode("rest"), FourCharCode("shut")];

    /// <summary>四字符代码（OSType / FourCharCode）：第一个字符在最高字节。</summary>
    public static uint FourCharCode(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (code.Length != 4 || code.Any(c => c > 0x7F))
        {
            throw new ArgumentException("四字符代码必须是 4 个 ASCII 字符。", nameof(code));
        }
        return ((uint)code[0] << 24) | ((uint)code[1] << 16) | ((uint)code[2] << 8) | code[3];
    }

    /// <summary>纯函数：当前 Apple 事件是否为“系统结束会话”的 quit 事件。</summary>
    public static bool IsSessionEndQuit(uint eventClass, uint eventId, uint quitReason) =>
        eventClass == CoreEventClass && eventId == QuitApplicationEvent && SessionEndReasons.Contains(quitReason);

    /// <summary>当前的退出请求是否来自系统注销 / 重启 / 关机（只在 macOS 上有意义；查询失败返回 false）。</summary>
    [SupportedOSPlatform("macos")]
    public static bool IsSystemSessionEnding()
    {
        try
        {
            var managerClass = objc_getClass("NSAppleEventManager");
            if (managerClass == IntPtr.Zero) return false;
            var manager = SendPtr(managerClass, sel_registerName("sharedAppleEventManager"));
            if (manager == IntPtr.Zero) return false;
            var appleEvent = SendPtr(manager, sel_registerName("currentAppleEvent"));
            if (appleEvent == IntPtr.Zero) return false; // Cmd+Q：菜单直接调用 terminate:

            uint eventClass = SendUInt32(appleEvent, sel_registerName("eventClass"));
            uint eventId = SendUInt32(appleEvent, sel_registerName("eventID"));
            if (eventClass != CoreEventClass || eventId != QuitApplicationEvent) return false;

            // 退出原因按惯例是属性；个别发送方放在参数里，两处都看
            var reason = SendPtrUInt32(appleEvent, sel_registerName("attributeDescriptorForKeyword:"), QuitReasonKeyword);
            if (reason == IntPtr.Zero)
            {
                reason = SendPtrUInt32(appleEvent, sel_registerName("paramDescriptorForKeyword:"), QuitReasonKeyword);
            }
            if (reason == IntPtr.Zero) return false; // Dock“退出”等：不带原因

            uint code = SendUInt32(reason, sel_registerName("typeCodeValue"));
            if (code == 0) code = SendUInt32(reason, sel_registerName("enumCodeValue"));
            return IsSessionEndQuit(eventClass, eventId, code);
        }
        catch
        {
            return false;
        }
    }

    [DllImport(LibObjC)]
    private static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(LibObjC)]
    private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    /// <summary>id f(id, SEL)</summary>
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendPtr(IntPtr receiver, IntPtr selector);

    /// <summary>FourCharCode f(id, SEL)：eventClass、eventID、typeCodeValue、enumCodeValue</summary>
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern uint SendUInt32(IntPtr receiver, IntPtr selector);

    /// <summary>id f(id, SEL, AEKeyword)：attributeDescriptorForKeyword:、paramDescriptorForKeyword:</summary>
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendPtrUInt32(IntPtr receiver, IntPtr selector, uint keyword);
}
