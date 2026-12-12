using System.Runtime.InteropServices;

namespace ScreenShare.Platform.Windows;

internal static class WasapiNative
{
    public const int CLSCTX_ALL = 23;
    public const int eRender = 0;
    public const int eConsole = 0;
    public const int AUDCLNT_SHAREMODE_SHARED = 0;
    public const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    public const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    public const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;

    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    public static readonly Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    [StructLayout(LayoutKind.Sequential)]
    public struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [DllImport("ole32.dll")]
    public static extern int CoCreateInstance(
        [In] ref Guid rclsid,
        IntPtr pUnkOuter,
        int dwClsContext,
        [In] ref Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object ppv);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDevice
    {
        [PreserveSig] int Activate([In] ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioClient
    {
        [PreserveSig] int Initialize(int ShareMode, uint StreamFlags, long hnsBufferDuration, long hnsPeriodicity, [In] ref WAVEFORMATEX pFormat, IntPtr AudioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int ShareMode, [In] ref WAVEFORMATEX pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService([In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint NumFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint NumFramesRequested, out IntPtr ppData);
        [PreserveSig] int ReleaseBuffer(uint NumFramesWritten, uint dwFlags);
    }

    public static WAVEFORMATEX CreatePcm48kStereo16() => new()
    {
        wFormatTag = 1, // PCM
        nChannels = 2,
        nSamplesPerSec = 48000,
        wBitsPerSample = 16,
        nBlockAlign = 4,
        nAvgBytesPerSec = 48000 * 4,
        cbSize = 0
    };
}

public sealed class WasapiLoopbackOpusCapturer : ISystemAudioCapturer
{
    private readonly Action<byte[]> _onOpusPacket;
    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;

    public WasapiLoopbackOpusCapturer(Action<byte[]> onOpusPacket)
    {
        _onOpusPacket = onOpusPacket;
    }

    public void Start()
    {
        if (_thread is not null || _cts.IsCancellationRequested) return;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "屏幕共享 · 系统声音采集" };
        _thread.Start();
    }

    private void CaptureLoop()
    {
        WasapiNative.IAudioClient? audioClient = null;
        WasapiNative.IAudioCaptureClient? captureClient = null;
        using var timer = new TimerResolutionHold(1);
        timer.Set(true);
        try
        {
            var clsid = WasapiNative.CLSID_MMDeviceEnumerator;
            var iidEnum = typeof(WasapiNative.IMMDeviceEnumerator).GUID;
            Marshal.ThrowExceptionForHR(WasapiNative.CoCreateInstance(ref clsid, IntPtr.Zero, WasapiNative.CLSCTX_ALL, ref iidEnum, out var enumObj));
            var enumerator = (WasapiNative.IMMDeviceEnumerator)enumObj;
            Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(WasapiNative.eRender, WasapiNative.eConsole, out var device));

            var iidClient = WasapiNative.IID_IAudioClient;
            Marshal.ThrowExceptionForHR(device.Activate(ref iidClient, WasapiNative.CLSCTX_ALL, IntPtr.Zero, out var clientObj));
            audioClient = (WasapiNative.IAudioClient)clientObj;

            var fmt = WasapiNative.CreatePcm48kStereo16();
            uint flags = WasapiNative.AUDCLNT_STREAMFLAGS_LOOPBACK |
                         WasapiNative.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                         WasapiNative.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            Marshal.ThrowExceptionForHR(audioClient.Initialize(WasapiNative.AUDCLNT_SHAREMODE_SHARED, flags, 400_000, 0, ref fmt, IntPtr.Zero));

            var iidCap = WasapiNative.IID_IAudioCaptureClient;
            Marshal.ThrowExceptionForHR(audioClient.GetService(ref iidCap, out var capObj));
            captureClient = (WasapiNative.IAudioCaptureClient)capObj;
            Marshal.ThrowExceptionForHR(audioClient.Start());

            var encoder = new OpusPcmEncoder(_onOpusPacket);
            var temp = new short[4800];

            while (!_cts.IsCancellationRequested)
            {
                while (!_cts.IsCancellationRequested && captureClient.GetNextPacketSize(out uint packetFrames) == 0 && packetFrames > 0)
                {
                    if (captureClient.GetBuffer(out IntPtr pData, out uint numFrames, out uint bufFlags, out _, out _) != 0)
                        break;

                    try
                    {
                        int sampleCount = (int)numFrames * 2;
                        if (temp.Length < sampleCount) temp = new short[sampleCount];
                        if ((bufFlags & 0x2) != 0) Array.Clear(temp, 0, sampleCount); // AUDCLNT_BUFFERFLAGS_SILENT
                        else Marshal.Copy(pData, temp, 0, sampleCount);
                        encoder.Write(temp.AsSpan(0, sampleCount));
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(numFrames);
                    }
                }

                _cts.Token.WaitHandle.WaitOne(5);
            }
        }
        catch
        {
        }
        finally
        {
            try { audioClient?.Stop(); } catch { }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _thread?.Join(500); } catch { }
        _cts.Dispose();
    }
}

/// <summary>
/// Windows 观看端音频播放：Opus 解码写入 <see cref="AudioPlayoutRing"/>，独立播放线程以 1 ms 定时器精度
/// 将 PCM 稳定喂给 200 ms WASAPI 渲染缓冲（目标水位 60 ms），消除 15.6 ms 系统时钟抖动与小突发引起的卡顿和电音。
/// </summary>
public sealed class WasapiOpusPlayer : IAudioPlayer
{
    private const int FrameSamplesPerChannel = OpusAudioFormat.FrameSamplesPerChannel;
    /// <summary>WASAPI 硬件缓冲时长：200 ms（100ns 单位）。</summary>
    private const long BufferDurationHns = 2_000_000;
    /// <summary>向 WASAPI 喂数据的目标水位：60 ms（2880 帧）。</summary>
    private const uint TargetPaddingFrames = AudioPlayoutRing.PrebufferFrames * FrameSamplesPerChannel;

    public TimeSpan StartupDelay => TimeSpan.FromSeconds(
        (AudioPlayoutRing.PrebufferFrames - 1) * FrameSamplesPerChannel / (double)OpusAudioFormat.SampleRate);

    private readonly OpusPcmDecoder _decoder = new();
    private readonly AudioPlayoutRing _ring = new();
    private readonly object _decodeLock = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _playThread;
    private volatile bool _muted;
    private volatile bool _disposed;

    public bool Muted
    {
        get => _muted;
        set
        {
            _muted = value;
            if (value) _ring.Clear();
            else SignalWake();
        }
    }

    public WasapiOpusPlayer()
    {
        _playThread = new Thread(PlaybackLoop) { IsBackground = true, Name = "屏幕共享 · 声音播放" };
        _playThread.Start();
    }

    public void PlayOpusPacket(byte[] opus)
    {
        if (_disposed || _muted || opus is null || opus.Length == 0) return;
        lock (_decodeLock)
        {
            if (_disposed || _muted) return;
            var pcm = _decoder.Decode(opus);
            if (pcm.IsEmpty) return;
            _ring.Enqueue(pcm);
        }
        SignalWake();
    }

    public void PlayPacketLoss()
    {
        if (_disposed || _muted) return;
        lock (_decodeLock)
        {
            if (_disposed || _muted || !_ring.IsPrimed) return;
            var pcm = _decoder.DecodePacketLoss();
            if (pcm.IsEmpty) return;
            _ring.Enqueue(pcm);
        }
        SignalWake();
    }

    private void SignalWake()
    {
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    private void PlaybackLoop()
    {
        WasapiNative.IAudioClient? audioClient = null;
        WasapiNative.IAudioRenderClient? renderClient = null;
        uint bufferFrames = 0;
        var framePcm = new short[AudioPlayoutRing.FrameSamples];
        using var timer = new TimerResolutionHold(1);

        try
        {
            while (!_disposed)
            {
                if (_muted)
                {
                    timer.Set(false);
                    _wake.WaitOne(50);
                    continue;
                }

                if (audioClient is null || renderClient is null)
                {
                    if (!_ring.IsPrimed)
                    {
                        timer.Set(false);
                        _wake.WaitOne(50);
                        continue;
                    }
                    if (!TryOpenRenderDevice(out audioClient, out renderClient, out bufferFrames))
                    {
                        timer.Set(false);
                        _ring.Clear();
                        _wake.WaitOne(1000);
                        continue;
                    }
                }

                if (audioClient.GetCurrentPadding(out uint padding) != 0)
                {
                    // 音频设备失效或切换：释放并在下次有声音时重开默认设备
                    CloseRenderDevice(ref audioClient, ref renderClient);
                    timer.Set(false);
                    _wake.WaitOne(200);
                    continue;
                }

                uint target = Math.Min(bufferFrames, TargetPaddingFrames);
                _ring.TrimBacklog(padding);
                bool wroteAny = false;
                while (!_disposed && !_muted && padding + FrameSamplesPerChannel <= target &&
                       _ring.TryDequeue(framePcm, out int samples, padding))
                {
                    uint frames = (uint)(samples / OpusAudioFormat.Channels);
                    if (frames == 0 || bufferFrames - padding < frames) break;
                    if (renderClient.GetBuffer(frames, out IntPtr pData) != 0)
                    {
                        CloseRenderDevice(ref audioClient, ref renderClient);
                        break;
                    }
                    Marshal.Copy(framePcm, 0, pData, samples);
                    renderClient.ReleaseBuffer(frames, 0);
                    padding += frames;
                    wroteAny = true;
                }

                bool active = wroteAny || _ring.IsPrimed || padding > 0;
                timer.Set(active);
                _wake.WaitOne(active ? 5 : 50);
            }
        }
        catch
        {
        }
        finally
        {
            CloseRenderDevice(ref audioClient, ref renderClient);
        }
    }

    private static bool TryOpenRenderDevice(
        out WasapiNative.IAudioClient? audioClient,
        out WasapiNative.IAudioRenderClient? renderClient,
        out uint bufferFrames)
    {
        audioClient = null;
        renderClient = null;
        bufferFrames = 0;
        try
        {
            var clsid = WasapiNative.CLSID_MMDeviceEnumerator;
            var iidEnum = typeof(WasapiNative.IMMDeviceEnumerator).GUID;
            Marshal.ThrowExceptionForHR(WasapiNative.CoCreateInstance(ref clsid, IntPtr.Zero, WasapiNative.CLSCTX_ALL, ref iidEnum, out var enumObj));
            var enumerator = (WasapiNative.IMMDeviceEnumerator)enumObj;
            Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(WasapiNative.eRender, WasapiNative.eConsole, out var device));

            var iidClient = WasapiNative.IID_IAudioClient;
            Marshal.ThrowExceptionForHR(device.Activate(ref iidClient, WasapiNative.CLSCTX_ALL, IntPtr.Zero, out var clientObj));
            audioClient = (WasapiNative.IAudioClient)clientObj;

            var fmt = WasapiNative.CreatePcm48kStereo16();
            uint flags = WasapiNative.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | WasapiNative.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            Marshal.ThrowExceptionForHR(audioClient.Initialize(WasapiNative.AUDCLNT_SHAREMODE_SHARED, flags, BufferDurationHns, 0, ref fmt, IntPtr.Zero));
            Marshal.ThrowExceptionForHR(audioClient.GetBufferSize(out bufferFrames));

            var iidRender = WasapiNative.IID_IAudioRenderClient;
            Marshal.ThrowExceptionForHR(audioClient.GetService(ref iidRender, out var renderObj));
            renderClient = (WasapiNative.IAudioRenderClient)renderObj;
            Marshal.ThrowExceptionForHR(audioClient.Start());
            return true;
        }
        catch
        {
            CloseRenderDevice(ref audioClient, ref renderClient);
            bufferFrames = 0;
            return false;
        }
    }

    private static void CloseRenderDevice(ref WasapiNative.IAudioClient? audioClient, ref WasapiNative.IAudioRenderClient? renderClient)
    {
        try { audioClient?.Stop(); } catch { }
        audioClient = null;
        renderClient = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ring.Clear();
        SignalWake();
        try { _playThread.Join(500); } catch { }
        _wake.Dispose();
    }
}
