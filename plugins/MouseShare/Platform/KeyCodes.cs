namespace MouseShare.Platform;

/// <summary>
/// 一个物理键在各平台的编码。
/// </summary>
/// <param name="Name">键名（W3C KeyboardEvent.code 风格，诊断用）。</param>
/// <param name="Scan">PC/AT Set-1 扫描码（不含 E0 前缀）。</param>
/// <param name="Extended">是否带 E0 前缀（Windows LLKHF_EXTENDED / KEYEVENTF_EXTENDEDKEY）。</param>
/// <param name="Vk">Windows 虚拟键码（美式布局；Windows 被控方只在扫描码为 0 或 Pause 时使用）。</param>
/// <param name="Evdev">Linux evdev 键码（KEY_*）；X11 键码 = evdev + 8。-1 表示没有对应键。</param>
/// <param name="Mac">macOS 虚拟键码（kVK_*）。-1 表示没有对应键。</param>
public sealed record KeyDefinition(string Name, ushort Scan, bool Extended, ushort Vk, int Evdev, int Mac)
{
    /// <summary>协议中的键（发送端按此填写）。</summary>
    public KeyStroke Stroke => new(Vk, Scan, Extended);
}

/// <summary>
/// 协议键码（Windows 虚拟键码 + Set-1 扫描码 + E0 标志，与 Windows 低级键盘钩子一致）与 Linux evdev / X11、macOS kVK 之间的换算。
/// <list type="bullet">
/// <item>发送端（Linux / macOS 捕获）：本机键码 → <see cref="FromEvdev"/> / <see cref="FromX11Keycode"/> / <see cref="FromMacKeyCode"/>，找不到的键不发送。</item>
/// <item>接收端（Linux / macOS 注入）：<see cref="ToEvdev"/> / <see cref="ToX11Keycode"/> / <see cref="ToMacKeyCode"/>，返回 null 的键忽略。</item>
/// </list>
/// Windows 习惯：NumLock 上报为 0x45 + 扩展，Pause 为 0x45 非扩展且虚拟键码 0x13（真实 Set-1 中 Pause 是 E1 1D 45），
/// 本表与之保持一致；接收端对 0x45 先看虚拟键码再看扩展标志。
/// </summary>
public static class KeyCodes
{
    public const int X11KeycodeOffset = 8;
    public const ushort VkPause = 0x13;
    public const ushort VkNumLock = 0x90;

    private static readonly KeyDefinition[] Table =
    [
        // ---- 主键区（Set-1 非扩展）----
        new("Escape", 0x01, false, 0x1B, 1, 0x35),
        new("Digit1", 0x02, false, 0x31, 2, 0x12),
        new("Digit2", 0x03, false, 0x32, 3, 0x13),
        new("Digit3", 0x04, false, 0x33, 4, 0x14),
        new("Digit4", 0x05, false, 0x34, 5, 0x15),
        new("Digit5", 0x06, false, 0x35, 6, 0x17),
        new("Digit6", 0x07, false, 0x36, 7, 0x16),
        new("Digit7", 0x08, false, 0x37, 8, 0x1A),
        new("Digit8", 0x09, false, 0x38, 9, 0x1C),
        new("Digit9", 0x0A, false, 0x39, 10, 0x19),
        new("Digit0", 0x0B, false, 0x30, 11, 0x1D),
        new("Minus", 0x0C, false, 0xBD, 12, 0x1B),
        new("Equal", 0x0D, false, 0xBB, 13, 0x18),
        new("Backspace", 0x0E, false, 0x08, 14, 0x33),
        new("Tab", 0x0F, false, 0x09, 15, 0x30),
        new("KeyQ", 0x10, false, 0x51, 16, 0x0C),
        new("KeyW", 0x11, false, 0x57, 17, 0x0D),
        new("KeyE", 0x12, false, 0x45, 18, 0x0E),
        new("KeyR", 0x13, false, 0x52, 19, 0x0F),
        new("KeyT", 0x14, false, 0x54, 20, 0x11),
        new("KeyY", 0x15, false, 0x59, 21, 0x10),
        new("KeyU", 0x16, false, 0x55, 22, 0x20),
        new("KeyI", 0x17, false, 0x49, 23, 0x22),
        new("KeyO", 0x18, false, 0x4F, 24, 0x1F),
        new("KeyP", 0x19, false, 0x50, 25, 0x23),
        new("BracketLeft", 0x1A, false, 0xDB, 26, 0x21),
        new("BracketRight", 0x1B, false, 0xDD, 27, 0x1E),
        new("Enter", 0x1C, false, 0x0D, 28, 0x24),
        new("ControlLeft", 0x1D, false, 0xA2, 29, 0x3B),
        new("KeyA", 0x1E, false, 0x41, 30, 0x00),
        new("KeyS", 0x1F, false, 0x53, 31, 0x01),
        new("KeyD", 0x20, false, 0x44, 32, 0x02),
        new("KeyF", 0x21, false, 0x46, 33, 0x03),
        new("KeyG", 0x22, false, 0x47, 34, 0x05),
        new("KeyH", 0x23, false, 0x48, 35, 0x04),
        new("KeyJ", 0x24, false, 0x4A, 36, 0x26),
        new("KeyK", 0x25, false, 0x4B, 37, 0x28),
        new("KeyL", 0x26, false, 0x4C, 38, 0x25),
        new("Semicolon", 0x27, false, 0xBA, 39, 0x29),
        new("Quote", 0x28, false, 0xDE, 40, 0x27),
        new("Backquote", 0x29, false, 0xC0, 41, 0x32),
        new("ShiftLeft", 0x2A, false, 0xA0, 42, 0x38),
        new("Backslash", 0x2B, false, 0xDC, 43, 0x2A),
        new("KeyZ", 0x2C, false, 0x5A, 44, 0x06),
        new("KeyX", 0x2D, false, 0x58, 45, 0x07),
        new("KeyC", 0x2E, false, 0x43, 46, 0x08),
        new("KeyV", 0x2F, false, 0x56, 47, 0x09),
        new("KeyB", 0x30, false, 0x42, 48, 0x0B),
        new("KeyN", 0x31, false, 0x4E, 49, 0x2D),
        new("KeyM", 0x32, false, 0x4D, 50, 0x2E),
        new("Comma", 0x33, false, 0xBC, 51, 0x2B),
        new("Period", 0x34, false, 0xBE, 52, 0x2F),
        new("Slash", 0x35, false, 0xBF, 53, 0x2C),
        new("ShiftRight", 0x36, false, 0xA1, 54, 0x3C),
        new("NumpadMultiply", 0x37, false, 0x6A, 55, 0x43),
        new("AltLeft", 0x38, false, 0xA4, 56, 0x3A),
        new("Space", 0x39, false, 0x20, 57, 0x31),
        new("CapsLock", 0x3A, false, 0x14, 58, 0x39),
        new("F1", 0x3B, false, 0x70, 59, 0x7A),
        new("F2", 0x3C, false, 0x71, 60, 0x78),
        new("F3", 0x3D, false, 0x72, 61, 0x63),
        new("F4", 0x3E, false, 0x73, 62, 0x76),
        new("F5", 0x3F, false, 0x74, 63, 0x60),
        new("F6", 0x40, false, 0x75, 64, 0x61),
        new("F7", 0x41, false, 0x76, 65, 0x62),
        new("F8", 0x42, false, 0x77, 66, 0x64),
        new("F9", 0x43, false, 0x78, 67, 0x65),
        new("F10", 0x44, false, 0x79, 68, 0x6D),
        new("NumLock", 0x45, true, VkNumLock, 69, 0x47),
        new("Pause", 0x45, false, VkPause, 119, -1),
        new("ScrollLock", 0x46, false, 0x91, 70, -1),
        new("Numpad7", 0x47, false, 0x67, 71, 0x59),
        new("Numpad8", 0x48, false, 0x68, 72, 0x5B),
        new("Numpad9", 0x49, false, 0x69, 73, 0x5C),
        new("NumpadSubtract", 0x4A, false, 0x6D, 74, 0x4E),
        new("Numpad4", 0x4B, false, 0x64, 75, 0x56),
        new("Numpad5", 0x4C, false, 0x65, 76, 0x57),
        new("Numpad6", 0x4D, false, 0x66, 77, 0x58),
        new("NumpadAdd", 0x4E, false, 0x6B, 78, 0x45),
        new("Numpad1", 0x4F, false, 0x61, 79, 0x53),
        new("Numpad2", 0x50, false, 0x62, 80, 0x54),
        new("Numpad3", 0x51, false, 0x63, 81, 0x55),
        new("Numpad0", 0x52, false, 0x60, 82, 0x52),
        new("NumpadDecimal", 0x53, false, 0x6E, 83, 0x41),
        new("IntlBackslash", 0x56, false, 0xE2, 86, 0x0A),
        new("F11", 0x57, false, 0x7A, 87, 0x67),
        new("F12", 0x58, false, 0x7B, 88, 0x6F),
        new("NumpadEqual", 0x59, false, 0x92, 117, 0x51),
        new("F13", 0x64, false, 0x7C, 183, 0x69),
        new("F14", 0x65, false, 0x7D, 184, 0x6B),
        new("F15", 0x66, false, 0x7E, 185, 0x71),
        new("F16", 0x67, false, 0x7F, 186, 0x6A),
        new("F17", 0x68, false, 0x80, 187, 0x40),
        new("F18", 0x69, false, 0x81, 188, 0x4F),
        new("F19", 0x6A, false, 0x82, 189, 0x50),
        new("F20", 0x6B, false, 0x83, 190, 0x5A),
        new("F21", 0x6C, false, 0x84, 191, -1),
        new("F22", 0x6D, false, 0x85, 192, -1),
        new("F23", 0x6E, false, 0x86, 193, -1),
        new("F24", 0x76, false, 0x87, 194, -1),
        // ---- 日文 / 韩文 / 巴西键盘 ----
        new("KanaMode", 0x70, false, 0x15, 93, -1),
        new("Lang2", 0x71, false, 0x19, 123, 0x66),
        new("Lang1", 0x72, false, 0x15, 122, 0x68),
        new("IntlRo", 0x73, false, 0xC1, 89, 0x5E),
        new("Convert", 0x79, false, 0x1C, 92, -1),
        new("NonConvert", 0x7B, false, 0x1D, 94, -1),
        new("IntlYen", 0x7D, false, 0xDC, 124, 0x5D),
        new("NumpadComma", 0x7E, false, 0x6C, 121, 0x5F),
        // ---- E0 扩展键 ----
        new("NumpadEnter", 0x1C, true, 0x0D, 96, 0x4C),
        new("ControlRight", 0x1D, true, 0xA3, 97, 0x3E),
        new("NumpadDivide", 0x35, true, 0x6F, 98, 0x4B),
        new("PrintScreen", 0x37, true, 0x2C, 99, -1),
        new("AltRight", 0x38, true, 0xA5, 100, 0x3D),
        new("Home", 0x47, true, 0x24, 102, 0x73),
        new("ArrowUp", 0x48, true, 0x26, 103, 0x7E),
        new("PageUp", 0x49, true, 0x21, 104, 0x74),
        new("ArrowLeft", 0x4B, true, 0x25, 105, 0x7B),
        new("ArrowRight", 0x4D, true, 0x27, 106, 0x7C),
        new("End", 0x4F, true, 0x23, 107, 0x77),
        new("ArrowDown", 0x50, true, 0x28, 108, 0x7D),
        new("PageDown", 0x51, true, 0x22, 109, 0x79),
        new("Insert", 0x52, true, 0x2D, 110, 0x72),
        new("Delete", 0x53, true, 0x2E, 111, 0x75),
        new("MetaLeft", 0x5B, true, 0x5B, 125, 0x37),
        new("MetaRight", 0x5C, true, 0x5C, 126, 0x36),
        new("ContextMenu", 0x5D, true, 0x5D, 127, 0x6E),
        // ---- 多媒体键（E0 扩展）----
        new("AudioVolumeMute", 0x20, true, 0xAD, 113, 0x4A),
        new("AudioVolumeDown", 0x2E, true, 0xAE, 114, 0x49),
        new("AudioVolumeUp", 0x30, true, 0xAF, 115, 0x48),
        new("MediaTrackNext", 0x19, true, 0xB0, 163, -1),
        new("MediaTrackPrevious", 0x10, true, 0xB1, 165, -1),
        new("MediaStop", 0x24, true, 0xB2, 166, -1),
        new("MediaPlayPause", 0x22, true, 0xB3, 164, -1),
        new("LaunchApp2", 0x21, true, 0xB7, 140, -1),
        new("LaunchMail", 0x6C, true, 0xB4, 155, -1),
        new("BrowserHome", 0x32, true, 0xAC, 172, -1),
        new("BrowserSearch", 0x65, true, 0xAA, 217, -1),
        new("BrowserRefresh", 0x67, true, 0xA8, 173, -1),
        new("BrowserForward", 0x69, true, 0xA7, 159, -1),
        new("BrowserBack", 0x6A, true, 0xA6, 158, -1)
    ];

    /// <summary>Windows 上同一个键可能出现的其他上报形式（只用于接收端解析）。</summary>
    private static readonly Dictionary<(ushort Scan, bool Ext), string> ScanAliases = new()
    {
        [(0x36, true)] = "ShiftRight",   // 部分系统右 Shift 带扩展标志
        [(0x54, false)] = "PrintScreen", // Alt+PrintScreen（SysRq）
        [(0x46, true)] = "Pause"         // Ctrl+Pause（Break）
    };

    /// <summary>通用修饰键虚拟键码（不区分左右）在扫描码为 0 时按左侧键处理。</summary>
    private static readonly Dictionary<ushort, string> VkAliases = new()
    {
        [0x10] = "ShiftLeft",
        [0x11] = "ControlLeft",
        [0x12] = "AltLeft",
        [0x03] = "Pause" // VK_CANCEL（Ctrl+Break）
    };

    private static readonly Dictionary<string, KeyDefinition> ByName = Table.ToDictionary(k => k.Name, StringComparer.Ordinal);
    private static readonly Dictionary<(ushort, bool), KeyDefinition> ByScan = Table.ToDictionary(k => (k.Scan, k.Extended));
    private static readonly Dictionary<int, KeyDefinition> ByEvdev = Table.Where(k => k.Evdev >= 0).ToDictionary(k => k.Evdev);
    private static readonly Dictionary<int, KeyDefinition> ByMac = Table.Where(k => k.Mac >= 0).ToDictionary(k => k.Mac);
    private static readonly Dictionary<ushort, KeyDefinition> ByVk = Table.GroupBy(k => k.Vk).ToDictionary(g => g.Key, g => g.First());

    /// <summary>全部已知键。</summary>
    public static IReadOnlyList<KeyDefinition> All => Table;

    /// <summary>按名称查找（如 “KeyA”“ArrowUp”）。</summary>
    public static KeyDefinition? ByKeyName(string name) => ByName.GetValueOrDefault(name);

    /// <summary>解析协议中的键（接收端）。扫描码为 0 时按虚拟键码查找。</summary>
    public static KeyDefinition? Find(KeyStroke key)
    {
        if (key.Scan == 0)
        {
            if (ByVk.TryGetValue(key.Vk, out var byVk)) return byVk;
            return VkAliases.TryGetValue(key.Vk, out var vkAlias) ? ByName[vkAlias] : null;
        }
        if (key.Scan == 0x45 && (!key.Extended || key.Vk == VkPause))
        {
            // Pause 与 NumLock 扫描码相同：虚拟键码优先，其次按扩展标志
            return key.Vk == VkNumLock ? ByName["NumLock"] : ByName["Pause"];
        }
        if (ByScan.TryGetValue((key.Scan, key.Extended), out var def)) return def;
        return ScanAliases.TryGetValue((key.Scan, key.Extended), out var alias) ? ByName[alias] : null;
    }

    public static KeyStroke? FromEvdev(int evdevCode) => ByEvdev.TryGetValue(evdevCode, out var d) ? d.Stroke : null;

    public static int? ToEvdev(KeyStroke key) => Find(key) is { Evdev: >= 0 } d ? d.Evdev : null;

    public static KeyStroke? FromX11Keycode(int keycode) => FromEvdev(keycode - X11KeycodeOffset);

    public static int? ToX11Keycode(KeyStroke key) => ToEvdev(key) is { } e ? e + X11KeycodeOffset : null;

    public static KeyStroke? FromMacKeyCode(int macKeyCode) => ByMac.TryGetValue(macKeyCode, out var d) ? d.Stroke : null;

    public static int? ToMacKeyCode(KeyStroke key) => Find(key) is { Mac: >= 0 } d ? d.Mac : null;
}
