using System.Diagnostics;
using static EasyTierExt.Contracts.Localization.Lang;
using System.Runtime.InteropServices;
using ScreenShare.Streaming;

namespace ScreenShare.Platform.Windows;

/// <summary>
/// 进程环回采集（Windows 10 2004 / build 19041 起）：<c>ActivateAudioInterfaceAsync("VAD\Process_Loopback")</c> 取得只含某进程树声音的
/// IAudioClient。共享窗口时只录该窗口所属程序；共享屏幕且有不录制的程序时，对其余每个有声音会话的程序各采集一路再混音。
/// </summary>
internal static class AppAudioNative
{
    public const string ProcessLoopbackDevice = @"VAD\Process_Loopback";
    public const int AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1;
    public const int PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0;
    public const ushort VT_BLOB = 65;
    public const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;

    /// <summary>进程环回需要的最低系统版本。</summary>
    public static bool Supported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);

    [StructLayout(LayoutKind.Sequential)]
    public struct AUDIOCLIENT_ACTIVATION_PARAMS
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    public static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [In] ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    /// <summary>标记接口：完成回调须是 agile 对象。</summary>
    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAgileObject
    {
    }

    public sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new(false);

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            Done.Set();
            return 0;
        }
    }

    // ---- 声音会话（列出正在使用声音的程序）----

    public static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    public const int eMultimedia = 1;

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, int streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, int streamFlags, out IntPtr audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionCount, out IAudioSessionControl2 session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr value, IntPtr eventContext);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr value, IntPtr eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(IntPtr overrideValue, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(bool optOut);
    }

    public const int AudioSessionStateActive = 1;
    public const int AudioSessionStateExpired = 2;

    // ---- 进程树（Toolhelp 快照）----

    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint lpdwProcessId);

    /// <summary>进程号 → (父进程号, 进程名)。取不到时为空。</summary>
    public static Dictionary<int, (int Parent, string Name)> SnapshotProcesses()
    {
        var map = new Dictionary<int, (int, string)>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref e)) return map;
            do
            {
                map[(int)e.th32ProcessID] = ((int)e.th32ParentProcessID, e.szExeFile ?? string.Empty);
            }
            while (Process32NextW(snap, ref e));
        }
        finally
        {
            CloseHandle(snap);
        }
        return map;
    }

    /// <summary>默认播放设备上的声音会话：(进程号, 是否正在播放)；不含系统声音与已结束的会话。</summary>
    public static List<(int Pid, bool Active)> ListSessions()
    {
        var list = new List<(int, bool)>();
        try
        {
            var clsid = WasapiNative.CLSID_MMDeviceEnumerator;
            var iidEnum = typeof(WasapiNative.IMMDeviceEnumerator).GUID;
            if (WasapiNative.CoCreateInstance(ref clsid, IntPtr.Zero, WasapiNative.CLSCTX_ALL, ref iidEnum, out var enumObj) != 0) return list;
            var enumerator = (WasapiNative.IMMDeviceEnumerator)enumObj;
            if (enumerator.GetDefaultAudioEndpoint(WasapiNative.eRender, eMultimedia, out var device) != 0) return list;
            var iid = IID_IAudioSessionManager2;
            if (device.Activate(ref iid, WasapiNative.CLSCTX_ALL, IntPtr.Zero, out var mgrObj) != 0) return list;
            var manager = (IAudioSessionManager2)mgrObj;
            if (manager.GetSessionEnumerator(out var sessions) != 0) return list;
            if (sessions.GetCount(out int count) != 0) return list;
            for (int i = 0; i < count; i++)
            {
                if (sessions.GetSession(i, out var session) != 0) continue;
                try
                {
                    if (session.IsSystemSoundsSession() == 0) continue; // S_OK：系统声音
                    if (session.GetState(out int state) != 0 || state == AudioSessionStateExpired) continue;
                    if (session.GetProcessId(out uint pid) != 0 || pid == 0) continue;
                    list.Add(((int)pid, state == AudioSessionStateActive));
                }
                finally
                {
                    Marshal.ReleaseComObject(session);
                }
            }
        }
        catch
        {
        }
        return list;
    }
}

/// <summary>一路进程环回采集（包含某进程及其子进程的声音），把 PCM（s16 交错立体声 48 kHz）回调给调用方。</summary>
internal sealed class ProcessLoopbackSource : IDisposable
{
    private readonly int _pid;
    private readonly Action<ReadOnlySpan<short>> _onPcm;
    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;

    public ProcessLoopbackSource(int pid, Action<ReadOnlySpan<short>> onPcm)
    {
        _pid = pid;
        _onPcm = onPcm;
    }

    /// <summary>激活并开始采集；失败时返回说明（不抛异常）。</summary>
    public string? Start()
    {
        WasapiNative.IAudioClient client;
        try
        {
            client = Activate(_pid);
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        var ready = new ManualResetEventSlim(false);
        string? error = null;
        _thread = new Thread(() => Loop(client, ready, e => error = e)) { IsBackground = true, Name = "屏幕共享 · 程序声音 " + _pid };
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(3));
        return error;
    }

    /// <summary>取得只含 <paramref name="pid"/> 进程树声音的 IAudioClient。</summary>
    public static WasapiNative.IAudioClient Activate(int pid)
    {
        var p = new AppAudioNative.AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = AppAudioNative.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
            TargetProcessId = (uint)pid,
            ProcessLoopbackMode = AppAudioNative.PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
        };
        int paramsSize = Marshal.SizeOf<AppAudioNative.AUDIOCLIENT_ACTIVATION_PARAMS>();
        IntPtr paramsPtr = Marshal.AllocHGlobal(paramsSize);
        // PROPVARIANT（VT_BLOB）：vt 在 0，BLOB.cbSize 在 8，BLOB.pBlobData 在 16（64 位）
        IntPtr variant = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.StructureToPtr(p, paramsPtr, false);
            for (int i = 0; i < 24; i++) Marshal.WriteByte(variant, i, 0);
            Marshal.WriteInt16(variant, 0, (short)AppAudioNative.VT_BLOB);
            Marshal.WriteInt32(variant, 8, paramsSize);
            Marshal.WriteIntPtr(variant, 16, paramsPtr);

            var handler = new AppAudioNative.CompletionHandler();
            var iid = WasapiNative.IID_IAudioClient;
            Marshal.ThrowExceptionForHR(AppAudioNative.ActivateAudioInterfaceAsync(AppAudioNative.ProcessLoopbackDevice, ref iid, variant, handler, out var op));
            if (!handler.Done.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException(Tr("激活程序声音采集超时", "Timed out while activating app audio capture"));
            Marshal.ThrowExceptionForHR(op.GetActivateResult(out int hr, out var obj));
            Marshal.ThrowExceptionForHR(hr);
            var client = (WasapiNative.IAudioClient)obj!;

            var fmt = WasapiNative.CreatePcm48kStereo16();
            uint flags = WasapiNative.AUDCLNT_STREAMFLAGS_LOOPBACK | AppAudioNative.AUDCLNT_STREAMFLAGS_EVENTCALLBACK |
                         WasapiNative.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | WasapiNative.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            Marshal.ThrowExceptionForHR(client.Initialize(WasapiNative.AUDCLNT_SHAREMODE_SHARED, flags, 200_000, 0, ref fmt, IntPtr.Zero));
            return client;
        }
        finally
        {
            Marshal.FreeHGlobal(variant);
            Marshal.FreeHGlobal(paramsPtr);
        }
    }

    private void Loop(WasapiNative.IAudioClient client, ManualResetEventSlim ready, Action<string> fail)
    {
        using var evt = new AutoResetEvent(false);
        WasapiNative.IAudioCaptureClient? capture = null;
        try
        {
            Marshal.ThrowExceptionForHR(client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle()));
            var iidCap = WasapiNative.IID_IAudioCaptureClient;
            Marshal.ThrowExceptionForHR(client.GetService(ref iidCap, out var capObj));
            capture = (WasapiNative.IAudioCaptureClient)capObj;
            Marshal.ThrowExceptionForHR(client.Start());
        }
        catch (Exception ex)
        {
            fail(ex.Message);
            ready.Set();
            return;
        }
        ready.Set();

        short[] buffer = new short[4800];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                evt.WaitOne(100);
                while (!_cts.IsCancellationRequested && capture.GetNextPacketSize(out uint frames) == 0 && frames > 0)
                {
                    if (capture.GetBuffer(out IntPtr data, out uint numFrames, out uint bufFlags, out _, out _) != 0) break;
                    try
                    {
                        int samples = (int)numFrames * 2;
                        if (buffer.Length < samples) buffer = new short[samples];
                        if ((bufFlags & 0x2) != 0) Array.Clear(buffer, 0, samples); // AUDCLNT_BUFFERFLAGS_SILENT
                        else Marshal.Copy(data, buffer, 0, samples);
                        _onPcm(buffer.AsSpan(0, samples));
                    }
                    finally
                    {
                        capture.ReleaseBuffer(numFrames);
                    }
                }
            }
        }
        catch
        {
        }
        finally
        {
            try { client.Stop(); } catch { }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _thread?.Join(500); } catch { }
    }
}

/// <summary>共享窗口：只录该窗口所属程序（含子进程）的声音。激活失败（系统太旧等）时退回录全部声音。</summary>
internal sealed class ProcessLoopbackOpusCapturer : ISystemAudioCapturer
{
    private readonly int _pid;
    private readonly Action<byte[]> _onOpusPacket;
    private readonly object _lock = new();
    private ProcessLoopbackSource? _source;
    private ISystemAudioCapturer? _fallback;
    private bool _disposed;

    public ProcessLoopbackOpusCapturer(int pid, Action<byte[]> onOpusPacket)
    {
        _pid = pid;
        _onOpusPacket = onOpusPacket;
    }

    public void Start()
    {
        var encoder = new OpusPcmEncoder(_onOpusPacket);
        var source = new ProcessLoopbackSource(_pid, pcm =>
        {
            lock (encoder) encoder.Write(pcm);
        });
        string? error = source.Start();
        lock (_lock)
        {
            if (_disposed)
            {
                source.Dispose();
                return;
            }
            if (error is null)
            {
                _source = source;
                return;
            }
            source.Dispose();
            ShareLog.Write($"只录所选程序的声音失败（进程 {_pid}）：{error}；改为录全部声音");
            _fallback = new WasapiLoopbackOpusCapturer(_onOpusPacket);
            _fallback.Start();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _source?.Dispose();
            _fallback?.Dispose();
        }
    }
}

/// <summary>
/// 共享屏幕且有不录制的程序：每 2 秒列一次声音会话，按 <see cref="AppAudioPlan"/> 对其余程序各采集一路（进程环回），
/// 混音后每 20 ms 编码一包。没有声音时不发包（与系统环回一致）。激活全部失败时退回录全部声音。
/// </summary>
internal sealed class ExcludingAppAudioCapturer : ISystemAudioCapturer
{
    private readonly IReadOnlyCollection<string> _excluded;
    private readonly Action<byte[]> _onOpusPacket;
    private readonly PcmMixer _mixer = new();
    private readonly Dictionary<int, ProcessLoopbackSource> _sources = new();
    private readonly CancellationTokenSource _cts = new();
    private Thread? _mixThread;
    private Thread? _watchThread;

    public ExcludingAppAudioCapturer(IReadOnlyCollection<string> excluded, Action<byte[]> onOpusPacket)
    {
        _excluded = excluded;
        _onOpusPacket = onOpusPacket;
    }

    public void Start()
    {
        _watchThread = new Thread(WatchLoop) { IsBackground = true, Name = "屏幕共享 · 声音会话" };
        _watchThread.Start();
        _mixThread = new Thread(MixLoop) { IsBackground = true, Name = "屏幕共享 · 混音" };
        _mixThread.Start();
    }

    private void WatchLoop()
    {
        int self = Environment.ProcessId;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var processes = AppAudioNative.SnapshotProcesses();
                var sessions = AppAudioNative.ListSessions().Select(s => s.Pid);
                var roots = AppAudioPlan.CaptureRoots(sessions,
                    pid => processes.TryGetValue(pid, out var p) ? p.Parent : 0,
                    pid => processes.TryGetValue(pid, out var p) ? p.Name : string.Empty,
                    _excluded, self);
                foreach (var gone in _sources.Keys.Where(p => !roots.Contains(p)).ToList())
                {
                    _sources[gone].Dispose();
                    _sources.Remove(gone);
                    _mixer.RemoveSource(gone);
                }
                foreach (var pid in roots.Where(p => !_sources.ContainsKey(p)))
                {
                    _mixer.AddSource(pid);
                    int id = pid;
                    var source = new ProcessLoopbackSource(pid, pcm => _mixer.Write(id, pcm));
                    if (source.Start() is { } error)
                    {
                        source.Dispose();
                        _mixer.RemoveSource(pid);
                        ShareLog.Write($"采集程序声音失败（进程 {pid}）：{error}");
                        continue;
                    }
                    _sources[pid] = source;
                }
            }
            catch (Exception ex)
            {
                ShareLog.Write("列出声音会话失败：" + ex.Message);
            }
            _cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
        }
        foreach (var s in _sources.Values) s.Dispose();
        _sources.Clear();
    }

    private void MixLoop()
    {
        using var timer = new TimerResolutionHold(1);
        timer.Set(true);
        var encoder = new OpusPcmEncoder(_onOpusPacket);
        var frame = new short[PcmMixer.FrameSamples];
        var clock = Stopwatch.StartNew();
        long frames = 0;
        while (!_cts.IsCancellationRequested)
        {
            long due = clock.ElapsedMilliseconds / 20;
            if (due - frames > 10) frames = due - 1; // 卡顿过久：不补发
            while (frames < due)
            {
                frames++;
                if (_mixer.ReadFrame(frame)) encoder.Write(frame);
            }
            Thread.Sleep(5);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _watchThread?.Join(1500); } catch { }
        try { _mixThread?.Join(500); } catch { }
    }
}

/// <summary>Windows 的按程序采集：列出正在使用声音的程序。</summary>
internal sealed class WindowsAppAudioSupport : IAppAudioSupport
{
    public IReadOnlyList<AudioApp> ListAudioApps()
    {
        try
        {
            var processes = AppAudioNative.SnapshotProcesses();
            int self = Environment.ProcessId;
            var apps = new Dictionary<string, AudioApp>(StringComparer.Ordinal);
            foreach (var (pid, active) in AppAudioNative.ListSessions())
            {
                if (pid == self || !processes.TryGetValue(pid, out var p)) continue;
                string name = AppAudioNames.Normalize(p.Name);
                if (name.Length == 0) continue;
                if (apps.TryGetValue(name, out var existing))
                {
                    if (active && !existing.Playing) apps[name] = existing with { Playing = true };
                    continue;
                }
                apps[name] = new AudioApp(name, DisplayNameOf(pid, p.Name), active);
            }
            return apps.Values.OrderByDescending(a => a.Playing).ThenBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string DisplayNameOf(int pid, string exe)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            var description = proc.MainModule?.FileVersionInfo.FileDescription;
            if (!string.IsNullOrWhiteSpace(description)) return description.Trim();
        }
        catch
        {
        }
        return Path.GetFileNameWithoutExtension(exe);
    }
}
