using MouseShare.Engine;

namespace MouseShare.Platform;

// =====================================================================================
// 共享鼠标的平台抽象。跨屏状态机（Engine/InputEngine）、排列与协议都与平台无关，
// 各平台只需实现下面几个接口，由 MouseSharePlatform.Create() 按当前系统选择：
//   IDisplayProvider   显示器枚举（输入坐标系几何、物理分辨率、缩放、名称、变化通知）
//   IInputCapture      全局键鼠捕获：本地模式观察光标以检测边缘；远程模式抑制本机输入并上报相对位移 / 按键 / 滚轮 / 键盘
//   IInputInjector     被控时注入键鼠（绝对移动、按键、滚轮、键盘扫描码）
//   IIdentifyOverlay   “识别”时在各显示器中央显示编号
//   PlatformCapability 能力描述：缺少权限 / 依赖时给界面的提示
//
// 线程约定（所有平台必须遵守）：
//   - IInputCapture 拥有一个专用“输入线程”。IInputCaptureSink 的全部回调与 Post 投递的操作都在这个线程上串行执行；
//     StartListening / StopListening / EnterRemote / ExitRemote / IIdentifyOverlay.ShowIdentify 也由引擎在这个线程上调用，
//     而且可能就在某个 sink 回调内部调用（不得阻塞、不得同步再回调 sink）。
//   - IInputInjector 的方法可能在任意线程（设备连接的接收线程、线程池）并发调用，实现自行加锁。
//   - 捕获端不得上报本插件注入器自己产生的事件（Windows 用 dwExtraInfo 签名，macOS 用 kCGEventSourceUserData，
//     X11 按 XTest 设备过滤），否则被控时会把注入的移动误判为本机用户在动鼠标而收回控制权。
//   - 所有方法都不得抛出异常（失败时返回 false / 空列表，或通过能力描述提示）。
//
// 网络协议（必须与 Windows 版逐字节兼容，三平台节点可以互通）：
//   - 坐标：MonitorInfo 与 Enter / MouseMove 都使用被控方自己的输入坐标系（Windows、X11 为物理像素，macOS 为点）。
//   - 鼠标键：1 左键、2 右键、3 中键、4 侧键 1（后退）、5 侧键 2（前进）。
//   - 滚轮：Windows WHEEL_DELTA 单位，120 = 一格；垂直向上（远离用户）为正，水平向右为正。
//   - 键盘：KeyStroke = Windows 虚拟键码 + PC/AT Set-1 扫描码 + E0 扩展标志，与 Windows 低级键盘钩子上报的一致
//     （NumLock = 0x45 + 扩展，Pause = 0x45 非扩展且虚拟键码 0x13）；各平台用 KeyCodes 与本机键码互换。
// =====================================================================================

/// <summary>
/// 平台显示器描述。
/// </summary>
/// <param name="Id">跨次启动稳定的标识，作为排列中的显示器 id（Windows <c>\\.\DISPLAY1</c>、X11 输出名如 <c>HDMI-1</c>、macOS 显示器 UUID）；为空时按序号生成。</param>
/// <param name="Name">友好名称，可为空字符串。</param>
/// <param name="Bounds">在输入坐标系中的矩形：光标位置与注入坐标使用的坐标系（Windows Per-Monitor V2 物理像素；X11 根窗口像素；macOS 全局点坐标，左上原点、y 向下）。</param>
/// <param name="PixelWidth">物理像素宽度（只用于界面显示）。</param>
/// <param name="PixelHeight">物理像素高度。</param>
/// <param name="Scale">输入坐标单位与排列单位（约 1/96 英寸）之比：排列尺寸 = Bounds 尺寸 / Scale。Windows 为 DPI / 96；X11 为全局缩放；macOS 的点已是逻辑单位，取 1。</param>
/// <param name="Primary">是否主显示器。</param>
public sealed record DisplayInfo(string Id, string Name, PixelRect Bounds, int PixelWidth, int PixelHeight, double Scale, bool Primary)
{
    /// <summary>逻辑几何（排列单位）：Bounds / Scale。</summary>
    public LayoutRect LogicalBounds
    {
        get
        {
            double s = DisplayMath.SanitizeScale(Scale);
            return new LayoutRect(Bounds.X / s, Bounds.Y / s, Bounds.W / s, Bounds.H / s);
        }
    }
}

/// <summary>显示器提供者。</summary>
public interface IDisplayProvider
{
    /// <summary>
    /// 枚举本机显示器（任意线程调用，不得抛异常；拿不到时返回空列表）。顺序不限，
    /// 由 <see cref="DisplayMath.ToMonitorInfos"/> 统一过滤与排序。插件每 2 秒调用一次，应尽量快。
    /// </summary>
    IReadOnlyList<DisplayInfo> GetDisplays();

    /// <summary>
    /// 可选：检测到显示器增减、分辨率或缩放变化时触发（任意线程），插件随即重新枚举；
    /// 不触发也可以，插件每 2 秒轮询一次（Windows 版即如此）。
    /// </summary>
    event Action? DisplaysChanged;
}

/// <summary>一个键：Windows 虚拟键码 + PC/AT Set-1 扫描码 + E0 扩展标志（协议中的键盘格式）。</summary>
public readonly record struct KeyStroke(ushort Vk, ushort Scan, bool Extended);

/// <summary>捕获端事件的接收者（由 <see cref="InputEngine"/> 实现）。全部回调都在输入线程上调用，必须很快返回。</summary>
public interface IInputCaptureSink
{
    /// <summary>
    /// 本地模式：光标移动到 (<paramref name="x"/>, <paramref name="y"/>)（输入坐标；Windows 为钩子里即将移到的位置）。
    /// <paramref name="dx"/>、<paramref name="dy"/> 为本次物理移动量（不含本插件注入的移动），用于“被控时动一下本机鼠标即收回控制权”；拿不到时传 0。
    /// 引擎可能在回调中调用 <see cref="IInputCapture.EnterRemote"/>。
    /// </summary>
    void OnPointerMoved(int x, int y, int dx, int dy);

    /// <summary>远程模式：鼠标相对位移（输入坐标单位，已含本机指针加速），不要上报 (0, 0)。</summary>
    void OnRelativeMove(int dx, int dy);

    /// <summary>鼠标键按下 / 松开（两种模式都上报）。button：1 左键、2 右键、3 中键、4 侧键 1、5 侧键 2。</summary>
    void OnButton(int button, bool down);

    /// <summary>滚轮（远程模式上报；本地模式可不报）。delta 以 120 为一格，向上 / 向右为正。</summary>
    void OnWheel(int delta, bool horizontal);

    /// <summary>键盘（两种模式都上报：本地模式用于记录仍按着的键，切换前先松开）。</summary>
    void OnKey(KeyStroke key, bool down);

    /// <summary>远程模式下捕获端无法继续抑制本机输入（抓取被抢走、事件监听被系统停用、权限被撤销等），引擎随即回到本机。</summary>
    void OnCaptureLost();
}

/// <summary>
/// 全局键鼠捕获。两种模式：
/// <list type="bullet">
/// <item>本地模式（默认）：只观察、不拦截。光标移动用 <see cref="IInputCaptureSink.OnPointerMoved"/> 上报绝对位置，鼠标键与键盘也要上报。</item>
/// <item>远程模式（<see cref="EnterRemote"/> 之后）：抑制本机全部键鼠输入，光标隐藏并保持在停放点，
/// 鼠标移动以 <see cref="IInputCaptureSink.OnRelativeMove"/> 上报相对位移，鼠标键、滚轮、键盘照常上报；<see cref="ExitRemote"/> 时恢复。</item>
/// </list>
/// 线程约定见文件头注释。
/// </summary>
public interface IInputCapture : IDisposable
{
    /// <summary>登记接收者并启动输入线程，返回前输入线程应已就绪（最多等待约 5 秒）。只调用一次。</summary>
    void Start(IInputCaptureSink sink);

    /// <summary>把操作投递到输入线程串行执行。任意线程可调用；释放后静默丢弃。</summary>
    void Post(Action action);

    /// <summary>是否已开始全局监听（输入线程上读取）。部分成功时也为 true，以便 <see cref="StopListening"/> 清理。</summary>
    bool IsListening { get; }

    /// <summary>开始全局监听（输入线程）。返回是否完全成功；缺少权限或依赖时返回 false。有已连接设备时才会调用，避免无谓地经手全部输入。</summary>
    bool StartListening();

    /// <summary>停止全局监听（输入线程）。</summary>
    void StopListening();

    /// <summary>进入远程模式（输入线程，可能在 sink 回调内部）：光标移到停放点 (<paramref name="parkX"/>, <paramref name="parkY"/>) 并隐藏，开始抑制本机输入。</summary>
    void EnterRemote(int parkX, int parkY);

    /// <summary>退出远程模式（输入线程）：显示光标并移到 (<paramref name="x"/>, <paramref name="y"/>)，恢复本机输入。</summary>
    void ExitRemote(int x, int y);
}

/// <summary>
/// 键鼠注入（被控方）。坐标为本机输入坐标系。可在任意线程并发调用。
/// 注入的事件必须能被本机 <see cref="IInputCapture"/> 识别并忽略。一般继承 <see cref="InjectorBase"/>，由它记录按下状态。
/// </summary>
public interface IInputInjector
{
    /// <summary>当前能否注入（缺少权限 / 依赖时为 false，此时对方切换过来会被立即退回）。</summary>
    bool IsAvailable { get; }

    /// <summary>光标移到 (x, y)（输入坐标）。</summary>
    void MoveTo(int x, int y);

    /// <summary>鼠标键（记录按下状态，<see cref="ReleaseAll"/> 时松开）。button 取值同协议，其他值忽略。</summary>
    void Button(int button, bool down);

    /// <summary>滚轮：delta 以 120 为一格，向上 / 向右为正；可能是 120 的非整数倍（高精度滚轮、触控板）。</summary>
    void Wheel(int delta, bool horizontal);

    /// <summary>键盘（记录按下状态）。按扫描码注入，由被控方自己的键盘布局翻译，等同在被控方接了一块键盘。</summary>
    void Key(KeyStroke key, bool down);

    /// <summary>松开所有由本机注入且尚未松开的键与鼠标键（控制方离开或断线时调用，避免卡键）。</summary>
    void ReleaseAll();

    /// <summary>注入这些键的松开事件但不记录状态：切换去控制别的设备前，松开本机用户仍按着的物理键。</summary>
    void ReleaseKeys(IReadOnlyList<KeyStroke> keys);
}

/// <summary>“识别”时显示在某块显示器中央的编号。</summary>
public readonly record struct IdentifyLabel(PixelRect Bounds, string Text);

/// <summary>识别编号浮层。</summary>
public interface IIdentifyOverlay
{
    /// <summary>
    /// 在本机各显示器中央显示编号约 2.5 秒（方块大小见 <see cref="DisplayMath.IdentifyBox"/>），再次调用时先关闭上一次的。
    /// 由引擎在输入线程上调用；不支持的平台可以什么都不做。
    /// </summary>
    void ShowIdentify(IReadOnlyList<IdentifyLabel> labels);
}

/// <summary>能力不足时界面显示的一条提示（alert）。</summary>
/// <param name="Title">提示标题。</param>
/// <param name="Message">提示内容（说明原因与解决方法）。</param>
/// <param name="Severity">info / warning / error（与界面 alert 的 severity 一致）。</param>
public sealed record PlatformIssue(string Title, string Message, string Severity = PlatformIssue.SeverityError)
{
    public const string SeverityInfo = "info";
    public const string SeverityWarning = "warning";
    public const string SeverityError = "error";
}

/// <summary>
/// 平台能力描述。
/// </summary>
/// <param name="CanControlOthers">能否控制其他设备（全局捕获与抑制本机输入可用）。</param>
/// <param name="CanBeControlled">能否被其他设备控制（注入可用）。</param>
/// <param name="Issues">界面提示，按顺序显示在页面顶部；为空时不显示提示区。</param>
/// <param name="ActionLabel">提示区按钮文字（如“打开系统设置”），点击时调用 <see cref="IMouseSharePlatform.TryFixCapability"/>；null 表示没有按钮。</param>
public sealed record PlatformCapability(bool CanControlOthers, bool CanBeControlled, IReadOnlyList<PlatformIssue> Issues, string? ActionLabel = null)
{
    /// <summary>功能完整、没有提示。</summary>
    public static PlatformCapability Full { get; } = new(true, true, []);

    public bool IsFull => CanControlOthers && CanBeControlled && Issues.Count == 0;

    /// <summary>完全不可用。</summary>
    public static PlatformCapability Unsupported(string title, string message, string? actionLabel = null) =>
        new(false, false, [new PlatformIssue(title, message)], actionLabel);

    /// <summary>用于判断能力是否变化（变化时插件重建界面）。</summary>
    public string Signature =>
        $"{CanControlOthers}|{CanBeControlled}|{ActionLabel}|{string.Join("\u001f", Issues.Select(i => $"{i.Severity}\u001e{i.Title}\u001e{i.Message}"))}";
}

/// <summary>当前平台的全部实现（由 <see cref="MouseSharePlatform.Create"/> 创建，插件退出时释放）。</summary>
public interface IMouseSharePlatform : IDisposable
{
    /// <summary>平台名称（日志与提示用），如 “Windows”“Linux (X11)”“macOS”。</summary>
    string Name { get; }

    IDisplayProvider Displays { get; }

    IInputCapture Capture { get; }

    IInputInjector Injector { get; }

    IIdentifyOverlay Overlay { get; }

    /// <summary>检测当前能力。插件启动时与每 2 秒调用一次（权限可能在运行中被授予），应很快返回且不抛异常。</summary>
    PlatformCapability ProbeCapability();

    /// <summary>提示区按钮：申请权限或打开对应的系统设置页面。返回是否执行了操作。</summary>
    bool TryFixCapability();
}
