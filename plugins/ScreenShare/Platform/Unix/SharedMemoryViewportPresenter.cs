using System.Diagnostics;
using EasyTierExt.Contracts.Ipc;

namespace ScreenShare.Platform.Unix;

public enum TranslatedInputKind
{
    /// <summary>远控 mouse 消息。</summary>
    Mouse,

    /// <summary>远控 key 消息。</summary>
    Key,

    /// <summary>Ctrl + Alt + Esc：释放远控（组合键本身不发给对方）。</summary>
    ReleaseControl,

    /// <summary>viewport 失去焦点：释放仍按下的键与按钮。</summary>
    FocusLost
}

/// <summary>由 event.viewportInput 转换得到的一条远控输入（字段即 TCP 39600 上 mouse / key 消息的字段）。</summary>
public readonly record struct TranslatedInput(
    TranslatedInputKind Kind,
    double X = 0,
    double Y = 0,
    uint Flags = 0,
    int MouseData = 0,
    ushort ScanCode = 0,
    bool Extended = false,
    bool KeyUp = false);

/// <summary>
/// event.viewportInput → 远控消息（纯函数）。宿主给的坐标已是相对画面图像区域的归一化值，正好对应视频帧（含黑边），
/// 与 Windows 子窗口版发送的坐标含义相同；键盘为 PC/AT Set-1 扫描码，原样沿用。
/// 按键 / 滚轮事件带上 <see cref="RemoteMouseFlags.Move"/>，保证在宿主合并了移动事件时也落在正确位置。
/// </summary>
public static class ViewportInputTranslator
{
    /// <summary>Esc 的 Set-1 扫描码。</summary>
    public const ushort EscapeScanCode = 0x01;

    public static IReadOnlyList<TranslatedInput> Translate(EventViewportInputParams input)
    {
        ArgumentNullException.ThrowIfNull(input);
        switch (input.Kind)
        {
            case ViewportInputKinds.MouseMove:
            {
                if (!TryPoint(input, out double x, out double y)) return [];
                return [new TranslatedInput(TranslatedInputKind.Mouse, x, y, RemoteMouseFlags.Move)];
            }
            case ViewportInputKinds.MouseDown:
            case ViewportInputKinds.MouseUp:
            {
                if (!TryPoint(input, out double x, out double y)) return [];
                bool down = input.Kind == ViewportInputKinds.MouseDown;
                if (!TryButtonFlags(input.Button, down, out uint flags, out int data)) return [];
                return [new TranslatedInput(TranslatedInputKind.Mouse, x, y, RemoteMouseFlags.Move | flags, data)];
            }
            case ViewportInputKinds.Wheel:
            {
                if (!TryPoint(input, out double x, out double y)) return [];
                var result = new List<TranslatedInput>(2);
                int vertical = ToWheelDelta(input.DeltaY);
                if (vertical != 0)
                {
                    result.Add(new TranslatedInput(TranslatedInputKind.Mouse, x, y, RemoteMouseFlags.Move | RemoteMouseFlags.Wheel, vertical));
                }
                int horizontal = ToWheelDelta(input.DeltaX);
                if (horizontal != 0)
                {
                    result.Add(new TranslatedInput(TranslatedInputKind.Mouse, x, y, RemoteMouseFlags.Move | RemoteMouseFlags.HWheel, horizontal));
                }
                return result;
            }
            case ViewportInputKinds.KeyDown:
            case ViewportInputKinds.KeyUp:
            {
                if (input.ScanCode <= 0 || input.ScanCode > ushort.MaxValue) return [];
                ushort scan = (ushort)input.ScanCode;
                bool up = input.Kind == ViewportInputKinds.KeyUp;
                if (!up && scan == EscapeScanCode && !input.Extended &&
                    (input.Modifiers & ViewportModifiers.Control) != 0 &&
                    (input.Modifiers & ViewportModifiers.Alt) != 0)
                {
                    return [new TranslatedInput(TranslatedInputKind.ReleaseControl)];
                }
                return [new TranslatedInput(TranslatedInputKind.Key, ScanCode: scan, Extended: input.Extended, KeyUp: up)];
            }
            case ViewportInputKinds.FocusLost:
                return [new TranslatedInput(TranslatedInputKind.FocusLost)];
            default:
                return [];
        }
    }

    /// <summary>按键名（left / right / middle / x1 / x2）→ MOUSEEVENTF 位与 mouseData。</summary>
    public static bool TryButtonFlags(string? button, bool down, out uint flags, out int mouseData)
    {
        mouseData = 0;
        switch (button)
        {
            case "left":
                flags = down ? RemoteMouseFlags.LeftDown : RemoteMouseFlags.LeftUp;
                return true;
            case "right":
                flags = down ? RemoteMouseFlags.RightDown : RemoteMouseFlags.RightUp;
                return true;
            case "middle":
                flags = down ? RemoteMouseFlags.MiddleDown : RemoteMouseFlags.MiddleUp;
                return true;
            case "x1":
                flags = down ? RemoteMouseFlags.XDown : RemoteMouseFlags.XUp;
                mouseData = RemoteMouseFlags.XButton1;
                return true;
            case "x2":
                flags = down ? RemoteMouseFlags.XDown : RemoteMouseFlags.XUp;
                mouseData = RemoteMouseFlags.XButton2;
                return true;
            default:
                flags = 0;
                return false;
        }
    }

    /// <summary>协议滚轮增量（1.0 = 一格）→ WHEEL_DELTA 单位（120 = 一格），四舍五入。</summary>
    public static int ToWheelDelta(double ticks)
    {
        if (double.IsNaN(ticks) || double.IsInfinity(ticks)) return 0;
        double value = Math.Clamp(ticks * RemoteMouseFlags.WheelDelta, -32760, 32760);
        return (int)Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private static bool TryPoint(EventViewportInputParams input, out double x, out double y)
    {
        x = input.X;
        y = input.Y;
        if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y)) return false;
        x = Math.Clamp(x, 0, 1);
        y = Math.Clamp(y, 0, 1);
        return true;
    }
}

/// <summary>
/// shared_memory 模式的观看端呈现面（Linux / macOS）：
/// 帧写入 <see cref="ViewportSharedBuffer"/>（文件放在 <see cref="ViewportSharedBuffer.GetDefaultDirectory"/>），
/// 首帧时经 ui.attachViewportSurface 登记，之后每帧发 ui.viewportFrame 通知；光标与输入见 <see cref="HostViewportPresenter"/>。
/// </summary>
public sealed class SharedMemoryViewportPresenter : HostViewportPresenter, IBgraFrameSink
{
    private static int s_surfaceCounter;

    /// <summary>帧文件名：<c>easytier-screenshare-&lt;PID&gt;-&lt;序号&gt;-&lt;16 位随机十六进制&gt;.etvp</c>（每次创建都是新名字）。</summary>
    public static string BuildSurfaceFileName(int processId, int sequence) =>
        $"easytier-screenshare-{processId}-{sequence}-{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8))}.etvp";

    private readonly string _directory;
    private readonly List<string> _ownedFiles = [];

    /// <param name="hostSupportsCursor">宿主的 ui.getViewportHost 声明了 cursor 能力；false 时不发送 ui.viewportCursor。</param>
    public SharedMemoryViewportPresenter(IViewportChannel channel, string? directory = null, bool initiallyVisible = true, bool hostSupportsCursor = false)
        : base(channel, initiallyVisible, hostSupportsCursor)
    {
        _directory = directory ?? ViewportSharedBuffer.GetDefaultDirectory();
    }

    /// <summary>当前帧文件路径；还没有画面时为 null。</summary>
    public string? SurfacePath
    {
        get
        {
            lock (FrameLock)
            {
                return (CurrentSurface as FileSurface)?.Buffer.Path;
            }
        }
    }

    public void PresentBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0 || stride < width * 4) return;
        // Span 不能被 lambda 捕获：写入放在锁内用局部函数完成
        lock (FrameLock)
        {
            FileSurface? target = null;
            if (!PresentFrame<FileSurface>(
                    s => (long)stride * height <= s.Buffer.SlotCapacity,
                    () => CreateSurface(width, height, stride),
                    s => { target = s; return true; }))
            {
                return;
            }
            try
            {
                var (slot, seq) = target!.Buffer.WriteFrame(bgra, width, height, stride);
                Channel.NotifyFrame(slot, seq, width, height);
            }
            catch
            {
            }
        }
    }

    private FileSurface? CreateSurface(int width, int height, int stride)
    {
        // 旧帧文件已不再写入：宿主换用新文件前仍持有映射，删除只是解除目录项
        DeleteOwnedFilesLocked();
        Directory.CreateDirectory(_directory);
        int n = Interlocked.Increment(ref s_surfaceCounter);
        // 默认目录（/dev/shm、/tmp）所有人可写：文件名带随机部分，其他用户无法预先占用或猜到路径
        string path = Path.Combine(_directory, BuildSurfaceFileName(Environment.ProcessId, n));
        var buffer = ViewportSharedBuffer.CreateWriter(path, Math.Max(width, (stride + 3) / 4), height);
        _ownedFiles.Add(path);
        return new FileSurface(buffer);
    }

    protected override void OnDisposedLocked() => DeleteOwnedFilesLocked();

    private void DeleteOwnedFilesLocked()
    {
        foreach (var file in _ownedFiles)
        {
            try { File.Delete(file); } catch { }
        }
        _ownedFiles.Clear();
    }

    private sealed class FileSurface(ViewportSharedBuffer buffer) : IHostViewportSurface
    {
        public ViewportSharedBuffer Buffer { get; } = buffer;

        public bool CanReattach => true;

        public Task AttachAsync(IViewportChannel channel) => channel.AttachSurfaceAsync(Buffer.Path);

        public void Dispose() => Buffer.Dispose();
    }
}
/// <summary>
/// 跟踪宿主还缓存着的光标形状 id：与宿主相同的 FIFO 规则——最多 <see cref="Capacity"/> 个，按附带形状的先后淘汰，
/// 仅使用不改变顺序，再次附带同一 id 时移到最新。不是线程安全的。
/// </summary>
public sealed class CursorShapeTracker(int capacity)
{
    private readonly LinkedList<long> _order = new();
    private readonly Dictionary<long, LinkedListNode<long>> _nodes = [];

    public int Capacity { get; } = Math.Max(1, capacity);

    public int Count => _nodes.Count;

    public bool Contains(long id) => _nodes.ContainsKey(id);

    /// <summary>记下宿主刚收到 <paramref name="id"/> 的形状；超出容量时丢弃最早的。</summary>
    public void Add(long id)
    {
        if (_nodes.Remove(id, out var existing))
        {
            _order.Remove(existing);
        }
        _nodes[id] = _order.AddLast(id);
        while (_nodes.Count > Capacity && _order.First is { } oldest)
        {
            _order.RemoveFirst();
            _nodes.Remove(oldest.Value);
        }
    }

    public void Remove(long id)
    {
        if (_nodes.Remove(id, out var node))
        {
            _order.Remove(node);
        }
    }

    public void Clear()
    {
        _order.Clear();
        _nodes.Clear();
    }
}
