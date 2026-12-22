using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using ClipboardShare.Clipboard;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Platform.Windows;

/// <summary>
/// 系统剪贴板监听与读写。在独立 STA 线程上创建隐藏的消息窗口：
/// 用 AddClipboardFormatListener 即时收到变化通知，并每 250ms 检查序列号兜底（以管理员身份运行时部分通知可能被系统过滤）。
/// 本插件写入的内容会被识别并忽略，不会再次触发同步。
/// </summary>
public sealed class ClipboardMonitor : IDisposable
{
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_CLIPBOARDUPDATE = 0x031D;
    private const uint WM_APP_WORK = 0x8001;
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_DIB = 8;
    private const uint CF_HDROP = 15;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint MSGFLT_ALLOW = 1;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private const nuint PollTimerId = 1;
    private const nuint ReadTimerId = 2;
    private const uint PollIntervalMs = 500;
    /// <summary>收到变化通知后的防抖等待时间：连续更新时重置计时，待截图/富文本工具完整写完后再读，避免抢占剪贴板锁。</summary>
    public const uint ReadDebounceMs = 220;
    private const int VK_LBUTTON = 0x01;
    private const int VK_RBUTTON = 0x02;
    /// <summary>原始未压缩 CF_DIB 的读取上限（高分/多屏截图未压缩前可达数十 MB，转 PNG 后仍按 MaxClipBytes 校验）。</summary>
    private const nuint MaxRawDibBytes = 128u * 1024u * 1024u;
    private static readonly uint[] RetryBackoffMs = [200, 350, 500, 750, 1000, 1500, 2000];
    private static readonly int[] WriteRetryDelaysMs = [40, 80, 120, 180, 250, 350, 500];

    private readonly ConcurrentQueue<Action> _work = new();
    private readonly ManualResetEventSlim _ready = new();
    private readonly WndProc _wndProc;
    private Thread? _thread;
    private IntPtr _hwnd;
    private uint _lastSeq;
    private uint _scheduledSeq;
    private bool _readScheduled;
    private int _readAttempts;
    private bool _disposed;

    private readonly uint _fmtPng = RegisterClipboardFormatW("PNG");
    private readonly uint _fmtMarker = RegisterClipboardFormatW("EasyTierExt.ClipboardShare");
    private readonly uint _fmtExcludeMonitor = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
    private readonly uint _fmtViewerIgnore = RegisterClipboardFormatW("Clipboard Viewer Ignore");

    /// <summary>在调用 OpenClipboard 前做无锁预检：有排除/本插件标记或没有任何可同步格式时直接跳过，避免与截图工具争抢剪贴板。</summary>
    public static bool ShouldOpenForRead(bool hasOwnMarker, bool hasExcludeFormat, bool hasSyncableFormat) =>
        !hasOwnMarker && !hasExcludeFormat && hasSyncableFormat;

    /// <summary>读取遇占用时的退避间隔（毫秒）；超过重试次数返回 0 表示放弃本次序列号。</summary>
    public static uint RetryDelayMs(int failedAttempt) =>
        failedAttempt > 0 && failedAttempt <= RetryBackoffMs.Length ? RetryBackoffMs[failedAttempt - 1] : 0;

    public ClipboardMonitor()
    {
        _wndProc = WindowProc;
    }

    /// <summary>用户复制了新内容。在线程池上触发。</summary>
    public event Action<ClipboardContent>? Copied;

    /// <summary>复制的内容不会同步（如文件）。参数为原因。</summary>
    public event Action<string>? Skipped;

    public bool IsRunning => _hwnd != IntPtr.Zero;

    public void Start()
    {
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "ClipboardMonitor" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    public Task WriteTextAsync(string text) => RunOnThreadAsync(() =>
    {
        WithClipboard(() =>
        {
            SetData(CF_UNICODETEXT, Encoding.Unicode.GetBytes(text + "\0"));
        });
    });

    /// <summary>写入图片：同时放入 PNG（保留透明度）与 CF_DIB（兼容所有程序）。</summary>
    public Task WriteImageAsync(byte[] png, byte[] dib) => RunOnThreadAsync(() =>
    {
        WithClipboard(() =>
        {
            SetData(CF_DIB, dib);
            if (_fmtPng != 0) SetData(_fmtPng, png);
        });
    });

    /// <summary>
    /// 读取剪贴板当前的文字或图片（包括本插件写入的内容）；没有可同步的格式时返回 null。
    /// </summary>
    public async Task<ClipboardContent?> ReadAsync()
    {
        ClipboardContent? content = null;
        await RunOnThreadAsync(() =>
        {
            if (!OpenClipboardWithRetry(IntPtr.Zero)) throw new IOException(Tr("剪贴板被其他程序占用", "The clipboard is in use by another app"));
            try
            {
                content = ReadOpenClipboard(includeOwn: true).Content;
            }
            finally
            {
                CloseClipboard();
            }
        });
        return content;
    }

    private void WithClipboard(Action setFormats)
    {
        CancelScheduledRead();
        if (!OpenClipboardWithRetry(_hwnd)) throw new IOException(Tr("剪贴板被其他程序占用", "The clipboard is in use by another app"));
        try
        {
            if (!EmptyClipboard()) throw new IOException(Tr("无法清空剪贴板", "Can't clear the clipboard"));
            setFormats();
            if (_fmtMarker != 0) SetData(_fmtMarker, [1, 0, 0, 0]);
        }
        finally
        {
            CloseClipboard();
        }
        // 记下写入后的序列号，变化通知到来时据此识别为本插件写入
        _lastSeq = GetClipboardSequenceNumber();
        _readAttempts = 0;
    }

    private static void SetData(uint format, byte[] data)
    {
        IntPtr h = GlobalAlloc(GMEM_MOVEABLE, (nuint)Math.Max(1, data.Length));
        if (h == IntPtr.Zero) throw new OutOfMemoryException();
        IntPtr p = GlobalLock(h);
        if (p == IntPtr.Zero)
        {
            GlobalFree(h);
            throw new OutOfMemoryException();
        }
        Marshal.Copy(data, 0, p, data.Length);
        GlobalUnlock(h);
        if (SetClipboardData(format, h) == IntPtr.Zero)
        {
            GlobalFree(h);
            throw new IOException(Tr("写入剪贴板失败", "Failed to write to the clipboard"));
        }
        // 成功后内存归系统所有，不能再释放
    }

    private Task RunOnThreadAsync(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_hwnd == IntPtr.Zero)
        {
            tcs.SetException(new InvalidOperationException(ClipboardMessages.NotRunning));
            return tcs.Task;
        }
        _work.Enqueue(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        PostMessageW(_hwnd, WM_APP_WORK, 0, 0);
        return tcs.Task;
    }

    private void ThreadMain()
    {
        string className = $"EasyTierClipboardShare_{Environment.ProcessId}_{Guid.NewGuid():N}";
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandleW(null),
            lpszClassName = className
        };
        if (RegisterClassExW(ref wc) == 0)
        {
            _ready.Set();
            return;
        }

        _hwnd = CreateWindowExW(0, className, "EasyTier Clipboard Share", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            _ready.Set();
            return;
        }

        // 允许较低权限的进程触发变化通知（宿主以管理员身份运行）
        ChangeWindowMessageFilterEx(_hwnd, WM_CLIPBOARDUPDATE, MSGFLT_ALLOW, IntPtr.Zero);
        AddClipboardFormatListener(_hwnd);
        // 插件启动前已在剪贴板中的内容不算新的复制
        _lastSeq = GetClipboardSequenceNumber();
        SetTimer(_hwnd, PollTimerId, PollIntervalMs, IntPtr.Zero);
        _ready.Set();

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        RemoveClipboardFormatListener(_hwnd);
        _hwnd = IntPtr.Zero;
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_CLIPBOARDUPDATE:
                // 每次变化都重置防抖计时，等截图工具分多步写完格式后再读
                _readAttempts = 0;
                ScheduleRead(ReadDebounceMs);
                return IntPtr.Zero;
            case WM_TIMER when (nuint)wParam == PollTimerId:
                if (GetClipboardSequenceNumber() is var seq && seq != _lastSeq && (!_readScheduled || seq != _scheduledSeq))
                {
                    _readAttempts = 0;
                    ScheduleRead(ReadDebounceMs);
                }
                return IntPtr.Zero;
            case WM_TIMER when (nuint)wParam == ReadTimerId:
                KillTimer(hwnd, ReadTimerId);
                _readScheduled = false;
                ReadNow();
                return IntPtr.Zero;
            case WM_APP_WORK:
                while (_work.TryDequeue(out var action)) action();
                return IntPtr.Zero;
            case WM_DESTROY:
                CancelScheduledRead();
                KillTimer(hwnd, PollTimerId);
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void ScheduleRead(uint delayMs)
    {
        _readScheduled = true;
        _scheduledSeq = GetClipboardSequenceNumber();
        // SetTimer 对相同 timerId 会重置到期时间，实现真正的防抖
        SetTimer(_hwnd, ReadTimerId, delayMs, IntPtr.Zero);
    }

    private void CancelScheduledRead()
    {
        if (!_readScheduled || _hwnd == IntPtr.Zero) return;
        KillTimer(_hwnd, ReadTimerId);
        _readScheduled = false;
    }

    private void ScheduleRetryOrGiveUp(uint seq)
    {
        uint delay = RetryDelayMs(++_readAttempts);
        if (delay > 0)
        {
            ScheduleRead(delay);
        }
        else
        {
            _readAttempts = 0;
            _lastSeq = seq;
        }
    }

    private static bool IsMouseButtonDown() =>
        (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0 || (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0;

    private bool HasAnySyncableFormat() =>
        IsClipboardFormatAvailable(CF_UNICODETEXT) ||
        IsAvailable(_fmtPng) ||
        IsClipboardFormatAvailable(CF_DIB) ||
        IsClipboardFormatAvailable(CF_HDROP);

    private void ReadNow()
    {
        uint seq = GetClipboardSequenceNumber();
        if (seq == _lastSeq) return;

        // 计时期间又发生新写入：继续防抖等待最后一次写入稳定
        if (seq != _scheduledSeq)
        {
            _readAttempts = 0;
            ScheduleRead(ReadDebounceMs);
            return;
        }

        // 无锁预检：本插件写入、系统/工具要求忽略的暂态内容、或无任何可同步格式时完全不调用 OpenClipboard
        bool own = IsAvailable(_fmtMarker);
        bool excluded = IsAvailable(_fmtExcludeMonitor) || IsAvailable(_fmtViewerIgnore);
        bool syncable = !own && !excluded && HasAnySyncableFormat();
        if (!ShouldOpenForRead(own, excluded, syncable))
        {
            _readAttempts = 0;
            _lastSeq = seq;
            return;
        }

        // 其他程序正持有剪贴板锁，或用户正在按住鼠标拖选截图区域：退避让路，绝不争抢 OpenClipboard
        if (GetOpenClipboardWindow() != IntPtr.Zero || IsMouseButtonDown())
        {
            ScheduleRetryOrGiveUp(seq);
            return;
        }

        // 只读访问传 IntPtr.Zero，避免把隐藏窗口挂成剪贴板所有者
        if (!OpenClipboard(IntPtr.Zero))
        {
            ScheduleRetryOrGiveUp(seq);
            return;
        }

        _readAttempts = 0;
        ClipboardContent? content = null;
        string? skipped = null;
        try
        {
            _lastSeq = GetClipboardSequenceNumber();
            (content, skipped) = ReadOpenClipboard();
        }
        catch
        {
            content = null;
        }
        finally
        {
            CloseClipboard();
        }

        if (content is not null)
        {
            var c = content;
            ThreadPool.QueueUserWorkItem(_ => Copied?.Invoke(c));
        }
        else if (skipped is not null)
        {
            var reason = skipped;
            ThreadPool.QueueUserWorkItem(_ => Skipped?.Invoke(reason));
        }
    }

    /// <summary>读取已打开的剪贴板：返回可同步的内容，或不同步的原因（两者都为 null 表示忽略）。</summary>
    /// <param name="includeOwn">为 true 时本插件写入的内容也照常读取（按需读取当前内容时使用）。</param>
    private (ClipboardContent? Content, string? Skipped) ReadOpenClipboard(bool includeOwn = false)
    {
        if (!includeOwn && (IsAvailable(_fmtMarker) || IsAvailable(_fmtExcludeMonitor) || IsAvailable(_fmtViewerIgnore)))
        {
            return (null, null);
        }
        if (IsClipboardFormatAvailable(CF_UNICODETEXT) && ReadBytes(CF_UNICODETEXT, (nuint)Engine.ClipProtocol.MaxFrameBytes) is { } textBytes)
        {
            string text = Encoding.Unicode.GetString(textBytes);
            int nul = text.IndexOf('\0');
            if (nul >= 0) text = text[..nul];
            return (text.Length > 0 ? new ClipboardContent(text, null, null) : null, null);
        }
        if (IsAvailable(_fmtPng) && ReadBytes(_fmtPng, (nuint)Engine.ClipProtocol.MaxFrameBytes) is { Length: > 8 } png)
        {
            return (new ClipboardContent(null, png, null), null);
        }
        if (IsClipboardFormatAvailable(CF_DIB) && ReadBytes(CF_DIB, MaxRawDibBytes) is { Length: > 40 } dib)
        {
            return (new ClipboardContent(null, null, dib), null);
        }
        if (IsClipboardFormatAvailable(CF_HDROP))
        {
            return (null, Tr("暂不支持同步文件，仅同步文字与图片", "Syncing files isn't supported yet, only text and images"));
        }
        return (null, null);
    }

    private bool IsAvailable(uint format) => format != 0 && IsClipboardFormatAvailable(format);

    private static byte[]? ReadBytes(uint format, nuint maxBytes)
    {
        IntPtr h = GetClipboardData(format);
        if (h == IntPtr.Zero) return null;
        nuint size = GlobalSize(h);
        if (size == 0 || size > maxBytes) return null;
        IntPtr p = GlobalLock(h);
        if (p == IntPtr.Zero) return null;
        try
        {
            var data = new byte[(int)size];
            Marshal.Copy(p, data, 0, data.Length);
            return data;
        }
        finally
        {
            GlobalUnlock(h);
        }
    }

    private static bool OpenClipboardWithRetry(IntPtr owner)
    {
        for (int i = 0; i <= WriteRetryDelaysMs.Length; i++)
        {
            if (GetOpenClipboardWindow() == IntPtr.Zero && OpenClipboard(owner)) return true;
            if (i < WriteRetryDelaysMs.Length) Thread.Sleep(WriteRetryDelaysMs[i]);
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            var hwnd = _hwnd;
            _work.Enqueue(() => DestroyWindow(hwnd));
            PostMessageW(hwnd, WM_APP_WORK, 0, 0);
            _thread?.Join(TimeSpan.FromMilliseconds(500));
        }
        _ready.Dispose();
    }

    // ---------------- Win32 ----------------

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
        public uint lPrivate;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll")]
    private static extern nuint SetTimer(IntPtr hwnd, nuint id, uint elapse, IntPtr timerFunc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hwnd, nuint id);

    [DllImport("user32.dll")]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr changeInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern IntPtr GetOpenClipboardWindow();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr mem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr mem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr mem);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(IntPtr mem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr mem);
}
