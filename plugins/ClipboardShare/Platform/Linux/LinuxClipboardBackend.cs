using System.Text;
using ClipboardShare.Clipboard;
using ClipboardShare.Engine;
using EasyTierExt.PluginKit.Imaging;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Platform.Linux;

/// <summary>
/// Linux 实现：通过命令行工具访问剪贴板。
/// <list type="bullet">
/// <item>Wayland：wl-paste / wl-copy。合成器支持 data-control 协议时用 <c>wl-paste --watch</c> 接收变化通知；
/// 不支持（如 GNOME）时改用 xclip / xsel 经 XWayland 访问，都没有时只能写入不能监听；</item>
/// <item>X11：xclip（文字与图片，用 TARGETS / TIMESTAMP 判断变化），没有 xclip 时用 xsel（只有文字）。</item>
/// </list>
/// 没有变化通知时每 500ms 轮询一次，按内容哈希去重，并识别本插件写入的内容（见 <see cref="ClipboardChangeTracker"/>），不会把收到的内容再次广播。
/// </summary>
public sealed class LinuxClipboardBackend : PollingClipboardBackend
{
    public const int DefaultPollIntervalMs = 500;
    public const int ListTimeoutMs = 3_000;
    public const int ReadTimeoutMs = 10_000;
    public const int WriteTimeoutMs = 10_000;

    /// <summary>启动 wl-paste --watch 后最多等这么久判断合成器是否支持（不支持时会立即退出）。</summary>
    public const int WatchProbeTimeoutMs = 1_500;

    /// <summary>类型列表与时间戳的输出上限。</summary>
    private const int MaxListBytes = 64 * 1024;

    /// <summary>连续读取内容失败这么多次后不再重试，直到剪贴板变化（与 Windows 版一致）。</summary>
    private const int MaxReadAttempts = 10;

    private readonly IClipboardCommandRunner _runner;
    private readonly LinuxClipboardSession _session;
    private readonly LinuxClipboardTools _tools;
    private readonly LinuxClipboardMode _fallback;
    private readonly int _pollIntervalMs;
    private readonly ClipboardChangeTracker _tracker = new();
    private LinuxClipboardMode _mode;
    private IClipboardWatch? _watch;
    private volatile bool _watchActive;
    private volatile bool _forceRead;
    private bool _baselinePending = true;
    private bool _lastReadOversize;
    private int _failedReads;

    public LinuxClipboardBackend(LinuxClipboardPlan plan, LinuxClipboardSession session, LinuxClipboardTools tools,
        IClipboardCommandRunner? runner = null, int pollIntervalMs = DefaultPollIntervalMs)
        : base(plan.Capabilities, pollIntervalMs)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tools);
        _mode = plan.Mode;
        _fallback = plan.Fallback;
        _session = session;
        _tools = tools;
        _runner = runner ?? ProcessCommandRunner.Instance;
        _pollIntervalMs = Math.Max(1, pollIntervalMs);
    }

    /// <summary>当前使用的方式（wl-clipboard 探测失败后可能改为 xclip / xsel）。</summary>
    public LinuxClipboardMode Mode => _mode;

    protected override string ThreadName => "ClipboardShare.Linux";

    // ---------------- 初始化 ----------------

    protected override void Initialize()
    {
        if (_mode == LinuxClipboardMode.Unavailable) return;

        if (_mode == LinuxClipboardMode.WlClipboard && !TryStartWatch())
        {
            // 已切换到备用方式，或只能写入
            if (_mode == LinuxClipboardMode.Unavailable || !Capabilities.CanMonitor) return;
        }

        // 启动前已在剪贴板中的内容不算新的复制
        TryEstablishBaseline();
        Monitoring = true;
    }

    /// <summary>
    /// 启动 wl-paste --watch。成功时改为事件驱动；失败时按原因切换到备用方式（xclip / xsel 经 XWayland），
    /// 或在 wl-paste 本身可用时退回轮询，返回 false。
    /// </summary>
    private bool TryStartWatch()
    {
        IClipboardWatch? watch = null;
        string error;
        bool exited;
        using (var signal = new ManualResetEventSlim(false))
        {
            try
            {
                watch = _runner.StartWatch(LinuxClipboardCommands.WlWatch(Tool(_tools.WlPaste, LinuxClipboardTools.WlPasteName)),
                    onLine: () =>
                    {
                        SetQuietly(signal);
                        OnWatchLine();
                    },
                    onExited: () =>
                    {
                        SetQuietly(signal);
                        OnWatchExited();
                    });
                signal.Wait(WatchProbeTimeoutMs);
                exited = watch.HasExited;
                error = exited ? watch.ErrorText : string.Empty;
            }
            catch (Exception ex)
            {
                exited = true;
                error = ex.Message;
            }
        }

        if (!exited && watch is not null)
        {
            _watch = watch;
            _watchActive = true;
            PollIntervalMs = 0; // 只在收到通知时检查
            Capabilities = Capabilities with { EventDriven = true };
            return true;
        }

        watch?.Dispose();
        bool noDataControl = IsNoDataControlError(error);
        if (_fallback != LinuxClipboardMode.Unavailable)
        {
            _mode = _fallback;
            Capabilities = LinuxClipboardPlanner.AfterWaylandProbeFailed(_fallback, noDataControl, error, _session.HasX11Display);
            return false;
        }

        if (!noDataControl && TryListTypesOnce())
        {
            // wl-paste 能用，只是不支持 --watch（旧版本）：退回轮询
            return false;
        }

        Capabilities = LinuxClipboardPlanner.AfterWaylandProbeFailed(LinuxClipboardMode.Unavailable, noDataControl, error, _session.HasX11Display);
        if (!Capabilities.CanWrite) _mode = LinuxClipboardMode.Unavailable;
        return false;
    }

    /// <summary>wl-paste 在合成器不支持 data-control 协议时的提示（各版本措辞略有不同）。</summary>
    public static bool IsNoDataControlError(string? error) =>
        !string.IsNullOrEmpty(error) &&
        (error.Contains("data-control", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("data_control", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("Watch mode requires", StringComparison.OrdinalIgnoreCase));

    private bool TryListTypesOnce()
    {
        try
        {
            var result = _runner.Run(LinuxClipboardCommands.WlListTypes(Tool(_tools.WlPaste, LinuxClipboardTools.WlPasteName)), ListTimeoutMs, MaxListBytes);
            // 剪贴板为空时退出码也非 0，只要没有超时并输出了内容或常见的“空”提示就算可用
            return !result.TimedOut && (result.Success || result.Error.Contains("No selection", StringComparison.OrdinalIgnoreCase) ||
                                        result.Error.Contains("Nothing is copied", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private void TryEstablishBaseline()
    {
        try
        {
            var state = ReadState(force: true);
            if (state is not null)
            {
                _tracker.SetBaseline(state.Key);
                _baselinePending = false;
            }
        }
        catch
        {
            // 下一次成功读取时再记下基准
        }
    }

    private void OnWatchLine()
    {
        _forceRead = true;
        RequestPoll();
    }

    private void OnWatchExited()
    {
        if (!_watchActive || IsStopping) return;
        // wl-paste --watch 意外退出：改为定时轮询
        Post(() =>
        {
            if (!_watchActive) return;
            _watchActive = false;
            _watch?.Dispose();
            _watch = null;
            Capabilities = Capabilities with { EventDriven = false };
            PollIntervalMs = _pollIntervalMs;
            RequestPoll(0);
        });
    }

    private static void SetQuietly(ManualResetEventSlim signal)
    {
        try { signal.Set(); } catch (ObjectDisposedException) { }
    }

    // ---------------- 轮询 ----------------

    protected override void Poll()
    {
        bool force = _forceRead;
        _forceRead = false;
        var state = ReadState(force);
        if (state is null) return;

        if (_baselinePending)
        {
            _tracker.SetBaseline(state.Key);
            _baselinePending = false;
            return;
        }

        var observation = _tracker.Observe(state.Key, state.ImageSize, Environment.TickCount64);
        if (observation != ClipboardObservation.New) return;
        if (state.Content is { } content)
        {
            // 类型列表与内容是两次调用读的：用户恰好在中间复制了别的东西（如文件管理器复制文件，附带路径文字）时，
            // 读到的内容和类型列表对不上。交出新内容前再核对一次类型列表，变了就丢弃这次结果、立即重新检查。
            if (state.TypesKey is { } before && LinuxClipboardFormats.TypesKey(ListTypes()) != before)
            {
                _tracker.InvalidateContent();
                RequestPoll(0);
                return;
            }
            RaiseCopied(content);
        }
        else if (state.SkipReason is { } reason) RaiseSkipped(reason);
    }

    /// <summary>一次检查的结果：内容键，以及要交出的内容或不同步的原因。</summary>
    private sealed record ClipboardState(string Key, ClipboardContent? Content, string? SkipReason, (int Width, int Height)? ImageSize = null)
    {
        /// <summary>读取内容前的类型列表（xsel 没有类型列表时为 null）。</summary>
        public string? TypesKey { get; init; }
    }

    /// <summary>读取剪贴板状态；类型与时间戳都没变、不需要重新读取内容时返回 null。</summary>
    private ClipboardState? ReadState(bool force)
    {
        if (_mode == LinuxClipboardMode.Xsel) return ReadXselState();

        var types = ListTypes();
        string typesKey = LinuxClipboardFormats.TypesKey(types);
        var choice = LinuxClipboardFormats.Choose(types);

        if (choice.Kind is not (ClipboardFormatKind.Text or ClipboardFormatKind.Image))
        {
            // 文件按类型列表判断，同一类型列表只提示一次
            _tracker.InvalidateContent();
            _failedReads = 0;
            _lastReadOversize = false;
            string key = types.Count == 0
                ? ClipboardChangeTracker.EmptyKey
                : ClipboardChangeTracker.StateKey(choice.Kind, typesKey, null);
            string? reason = choice.Kind switch
            {
                ClipboardFormatKind.Files => ClipboardMessages.Files,
                _ => null
            };
            return new ClipboardState(key, null, reason);
        }

        if (force) _tracker.InvalidateContent();
        bool isImage = choice.Kind == ClipboardFormatKind.Image;
        // X11 的 TIMESTAMP（所有者取得剪贴板的时间）只用来避免反复读取图片与超大内容：读到的内容本身决定内容键，
        // 即使所有者恰好在两次调用之间变化也不会误报。文字每次直接读取内容（开销与查询时间戳相同，也不依赖所有者更新时间戳）。
        string? token = isImage || _lastReadOversize ? ReadTimestamp(types) : null;
        if (!_tracker.ShouldReadContent(typesKey, token, isImage || _lastReadOversize, Environment.TickCount64)) return null;

        var result = RunRead(choice.Type!);
        if (result.OutputTooLarge)
        {
            // 之后按时间戳判断是否换了内容，不再反复读取这份超大内容
            if (!_lastReadOversize && token is null)
            {
                token = ReadTimestamp(types);
                _tracker.RecordContentRead(typesKey, token, Environment.TickCount64);
            }
            _lastReadOversize = true;
            _failedReads = 0;
            return new ClipboardState(
                ClipboardChangeTracker.StateKey(choice.Kind, "too-large|" + typesKey, token), null,
                isImage ? ClipboardMessages.ImageTooLarge : ClipboardMessages.TextTooLarge);
        }
        _lastReadOversize = false;
        if (!result.Success)
        {
            // 所有者暂时无响应等：稍后重试；多次失败后放弃这份内容（与 Windows 版一致）
            if (++_failedReads < MaxReadAttempts) _tracker.InvalidateContent();
            else _failedReads = 0;
            return null;
        }
        _failedReads = 0;
        return (isImage ? ImageState(result.Output, typesKey, token) : TextState(result.Output, choice.Latin1, typesKey, token)) with { TypesKey = typesKey };
    }

    private ClipboardState ReadXselState()
    {
        var result = _runner.Run(LinuxClipboardCommands.XselRead(Tool(_tools.Xsel, LinuxClipboardTools.XselName)), ReadTimeoutMs, ClipProtocol.MaxClipBytes);
        if (result.OutputTooLarge)
        {
            return new ClipboardState(ClipboardChangeTracker.StateKey(ClipboardFormatKind.Text, "too-large", null), null, ClipboardMessages.TextTooLarge);
        }
        if (result.TimedOut) throw new IOException(result.Describe("xsel"));
        // 剪贴板没有所有者或不是文字时按空处理
        if (!result.Success) return new ClipboardState(ClipboardChangeTracker.EmptyKey, null, null);
        return TextState(result.Output, latin1: false, "xsel", null);
    }

    private static ClipboardState TextState(byte[] data, bool latin1, string typesKey, string? token)
    {
        var text = LinuxClipboardFormats.DecodeText(data, latin1);
        if (text is null)
        {
            return new ClipboardState(ClipboardChangeTracker.StateKey(ClipboardFormatKind.None, "empty-text|" + typesKey, token), null, null);
        }
        return new ClipboardState(ClipboardChangeTracker.TextKey(text), new ClipboardContent(text, null, null), null);
    }

    private static ClipboardState ImageState(byte[] data, string typesKey, string? token)
    {
        if (data.Length <= 8 || !PngCodec.IsPng(data))
        {
            return new ClipboardState(ClipboardChangeTracker.StateKey(ClipboardFormatKind.None, "bad-image|" + typesKey, token), null, null);
        }
        var size = PngCodec.ReadSize(data);
        return new ClipboardState(ClipboardChangeTracker.ImageKey(data), new ClipboardContent(null, data, null), null, size);
    }

    /// <summary>读取类型列表（Wayland 的 MIME 类型或 X11 的 TARGETS，不含 TARGETS 本身）。剪贴板为空时返回空列表。</summary>
    private IReadOnlyList<string> ListTypes()
    {
        if (_mode == LinuxClipboardMode.WlClipboard)
        {
            var result = _runner.Run(LinuxClipboardCommands.WlListTypes(Tool(_tools.WlPaste, LinuxClipboardTools.WlPasteName)), ListTimeoutMs, MaxListBytes);
            if (result.TimedOut) throw new IOException(result.Describe("wl-paste"));
            return result.Success ? LinuxClipboardFormats.ParseTypeList(Encoding.UTF8.GetString(result.Output)) : [];
        }

        var targets = _runner.Run(LinuxClipboardCommands.XclipTargets(Tool(_tools.Xclip, LinuxClipboardTools.XclipName)), ListTimeoutMs, MaxListBytes);
        if (targets.TimedOut) throw new IOException(targets.Describe("xclip"));
        if (!targets.Success) return [];
        return LinuxClipboardFormats.ParseTypeList(Encoding.UTF8.GetString(targets.Output))
            .Where(t => t != LinuxClipboardFormats.Targets)
            .ToList();
    }

    /// <summary>X11 所有者提供 TIMESTAMP 时读取它作为变化标记；Wayland 或不提供时为 null。</summary>
    private string? ReadTimestamp(IReadOnlyList<string> types)
    {
        if (_mode != LinuxClipboardMode.Xclip || !types.Contains(LinuxClipboardFormats.Timestamp)) return null;
        var stamp = _runner.Run(LinuxClipboardCommands.XclipRead(LinuxClipboardFormats.Timestamp, Tool(_tools.Xclip, LinuxClipboardTools.XclipName)),
            ListTimeoutMs, MaxListBytes);
        return stamp.Success && stamp.Output.Length > 0 ? Convert.ToHexString(stamp.Output) : null;
    }

    private CommandResult RunRead(string type) => _mode == LinuxClipboardMode.WlClipboard
        ? _runner.Run(LinuxClipboardCommands.WlRead(type, Tool(_tools.WlPaste, LinuxClipboardTools.WlPasteName)), ReadTimeoutMs, ClipProtocol.MaxClipBytes)
        : _runner.Run(LinuxClipboardCommands.XclipRead(type, Tool(_tools.Xclip, LinuxClipboardTools.XclipName)), ReadTimeoutMs, ClipProtocol.MaxClipBytes);

    // ---------------- 按需读取与写入 ----------------

    protected override ClipboardContent? ReadCurrent()
    {
        EnsureUsable();
        if (_mode == LinuxClipboardMode.Xsel)
        {
            var r = _runner.Run(LinuxClipboardCommands.XselRead(Tool(_tools.Xsel, LinuxClipboardTools.XselName)), ReadTimeoutMs, ClipProtocol.MaxClipBytes);
            if (!r.Success) return null;
            var t = LinuxClipboardFormats.DecodeText(r.Output, latin1: false);
            return t is null ? null : new ClipboardContent(t, null, null);
        }
        if (_mode == LinuxClipboardMode.WlClipboard && !Capabilities.CanMonitor)
        {
            throw new InvalidOperationException(Capabilities.Problem ?? ClipboardMessages.NotRunning);
        }

        // 不经过变化判断（不影响下一次轮询）
        var types = ListTypes();
        var choice = LinuxClipboardFormats.Choose(types);
        if (choice.Kind is not (ClipboardFormatKind.Text or ClipboardFormatKind.Image)) return null;
        var result = RunRead(choice.Type!);
        if (!result.Success) return null;
        if (choice.Kind == ClipboardFormatKind.Text)
        {
            var text = LinuxClipboardFormats.DecodeText(result.Output, choice.Latin1);
            return text is null ? null : new ClipboardContent(text, null, null);
        }
        return result.Output.Length > 8 && PngCodec.IsPng(result.Output) ? new ClipboardContent(null, result.Output, null) : null;
    }

    protected override void WriteTextCore(string text)
    {
        EnsureUsable();
        var data = Encoding.UTF8.GetBytes(text);
        var (command, tool) = _mode switch
        {
            LinuxClipboardMode.WlClipboard => (LinuxClipboardCommands.WlWrite(LinuxClipboardFormats.TextPlainUtf8, Tool(_tools.WlCopy, LinuxClipboardTools.WlCopyName)), "wl-copy"),
            LinuxClipboardMode.Xclip => (LinuxClipboardCommands.XclipWrite(LinuxClipboardFormats.Utf8String, Tool(_tools.Xclip, LinuxClipboardTools.XclipName)), "xclip"),
            _ => (LinuxClipboardCommands.XselWrite(Tool(_tools.Xsel, LinuxClipboardTools.XselName)), "xsel")
        };
        Write(command, tool, data);
        _tracker.MarkOwnWrite(ClipboardChangeTracker.TextKey(text), null, Environment.TickCount64);
        _baselinePending = false;
        // 尽快读回，确认写入并更新状态
        RequestPoll(ClipboardChangeTracker.DefaultOwnWriteGraceMs / 4);
    }

    protected override void WriteImageCore(byte[] png)
    {
        EnsureUsable();
        if (!PngCodec.IsPng(png)) throw new InvalidDataException(Tr("不是 PNG 图片", "Not a PNG image"));
        var (command, tool) = _mode switch
        {
            LinuxClipboardMode.WlClipboard => (LinuxClipboardCommands.WlWrite(LinuxClipboardFormats.ImagePng, Tool(_tools.WlCopy, LinuxClipboardTools.WlCopyName)), "wl-copy"),
            LinuxClipboardMode.Xclip => (LinuxClipboardCommands.XclipWrite(LinuxClipboardFormats.ImagePng, Tool(_tools.Xclip, LinuxClipboardTools.XclipName)), "xclip"),
            _ => throw new InvalidOperationException(Tr("当前使用 xsel，只能写入文字；安装 xclip 后可同步图片", "xsel is in use and can only write text. Install xclip to sync images"))
        };
        Write(command, tool, png);
        _tracker.MarkOwnWrite(ClipboardChangeTracker.ImageKey(png), PngCodec.ReadSize(png), Environment.TickCount64);
        _baselinePending = false;
        RequestPoll(ClipboardChangeTracker.DefaultOwnWriteGraceMs / 4);
    }

    private void Write(ClipboardCommand command, string tool, byte[] data)
    {
        var result = _runner.RunWithInput(command, data, WriteTimeoutMs);
        if (!result.Success) throw new IOException(Tr($"写入剪贴板失败（{result.Describe(tool)}）", $"Failed to write to the clipboard ({result.Describe(tool)})"));
    }

    private void EnsureUsable()
    {
        if (_mode == LinuxClipboardMode.Unavailable)
        {
            throw new InvalidOperationException(Capabilities.Problem ?? ClipboardMessages.NotRunning);
        }
    }

    private static string Tool(string? path, string name) => path ?? name;

    protected override ClipboardCapabilities OnInitializeFailed(Exception ex) => Capabilities with
    {
        CanMonitor = false,
        CanWrite = false,
        Problem = Tr($"无法访问剪贴板：{ex.Message}", $"Can't access the clipboard: {ex.Message}")
    };

    protected override void Cleanup()
    {
        _watchActive = false;
        _watch?.Dispose();
        _watch = null;
    }
}
