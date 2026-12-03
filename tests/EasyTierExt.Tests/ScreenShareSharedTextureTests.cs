#if WINDOWS
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using EasyTierExt.Contracts.Ipc;
using ScreenShare.Platform;
using ScreenShare.Platform.Windows;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// shared_texture 观看端呈现面（真实 D3D11，WARP 也可）：NV12 → BGRA 写入带 keyed mutex 的共享纹理并登记；
/// 测试里的“宿主”在另一个设备上打开同一句柄，按 AcquireSync(1) → 读取 → ReleaseSync(0) 取用。
/// 验证每次发布都对应一条帧通知、宿主没取走时不发新通知（取走后补发）、尺寸变化与重新可见时换新纹理。
/// </summary>
public sealed class ScreenShareSharedTextureTests
{
    private sealed class FakeHost : IViewportChannel, IDisposable
    {
        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private readonly object _lock = new();
        private readonly Dictionary<long, (ID3D11Texture2D Texture, IDXGIKeyedMutex Mutex, int W, int H)> _textures = [];

        public FakeHost()
        {
            D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0, FeatureLevel.Level_10_0], out ID3D11Device? device).CheckError();
            _device = device!;
            _context = _device.ImmediateContext;
        }

        public ConcurrentQueue<(long Id, int W, int H)> Attached { get; } = new();
        public ConcurrentQueue<(long Id, long Seq)> Notified { get; } = new();
        public int Consumed;

        public Task AttachSurfaceAsync(string path) => Task.CompletedTask;
        public void NotifyFrame(int slot, long seq, int width, int height) { }
        public void SendCursor(UiViewportCursorParams cursor) { }

        public Task AttachTextureAsync(long textureId, long handle, int width, int height)
        {
            lock (_lock)
            {
                var texture = _device.OpenSharedResource<ID3D11Texture2D>(new IntPtr(handle));
                _textures[textureId] = (texture, texture.QueryInterface<IDXGIKeyedMutex>(), width, height);
            }
            Attached.Enqueue((textureId, width, height));
            return Task.CompletedTask;
        }

        public void NotifyTextureFrame(long textureId, long seq, int width, int height) => Notified.Enqueue((textureId, seq));

        /// <summary>取用一帧：返回中心像素（B, G, R）。拿不到 key 1 时返回 null。</summary>
        public (byte B, byte G, byte R)? Consume(long textureId)
        {
            lock (_lock)
            {
                var (texture, mutex, w, h) = _textures[textureId];
                if (AcquireSync(mutex.NativePointer, 1, 1000) != 0) return null;
                try
                {
                    using var staging = _device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)w,
                        Height = (uint)h,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Staging,
                        CPUAccessFlags = CpuAccessFlags.Read
                    });
                    _context.CopyResource(staging, texture);
                    var mapped = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                    try
                    {
                        nint p = mapped.DataPointer + (nint)(h / 2 * (long)mapped.RowPitch) + w / 2 * 4;
                        Interlocked.Increment(ref Consumed);
                        return (Marshal.ReadByte(p), Marshal.ReadByte(p + 1), Marshal.ReadByte(p + 2));
                    }
                    finally
                    {
                        _context.Unmap(staging, 0);
                    }
                }
                finally
                {
                    mutex.ReleaseSync(0);
                }
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int AcquireSyncFn(IntPtr self, ulong key, uint milliseconds);

        /// <summary>IDXGIKeyedMutex::AcquireSync（vtable 第 8 项），返回原始 HRESULT（超时为 0x102）。</summary>
        private static int AcquireSync(IntPtr mutex, ulong key, uint ms)
        {
            IntPtr vtable = Marshal.ReadIntPtr(mutex);
            IntPtr fn = Marshal.ReadIntPtr(vtable, 8 * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer<AcquireSyncFn>(fn)(mutex, key, ms);
        }

        public void Dispose()
        {
            foreach (var (texture, mutex, _, _) in _textures.Values)
            {
                mutex.Dispose();
                texture.Dispose();
            }
            _context.Dispose();
            _device.Dispose();
        }
    }

    // BT.601 有限范围的纯色（与发送端 BgraToNv12 一致）
    private static readonly (byte Y, byte U, byte V) Red = (81, 90, 240);
    private static readonly (byte Y, byte U, byte V) Blue = (41, 240, 110);

    private static void Present(SharedTextureViewportPresenter presenter, int w, int h, (byte Y, byte U, byte V) color)
    {
        var buffer = new byte[w * h * 3 / 2];
        Array.Fill(buffer, color.Y, 0, w * h);
        for (int i = w * h; i < buffer.Length; i += 2)
        {
            buffer[i] = color.U;
            buffer[i + 1] = color.V;
        }
        var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            presenter.PresentNv12Frame(pin.AddrOfPinnedObject(), w, h, w, h);
        }
        finally
        {
            pin.Free();
        }
    }

    private static async Task<T> WaitFor<T>(Func<T?> probe, string what) where T : struct
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (probe() is { } value) return value;
            await Task.Delay(10);
        }
        throw new TimeoutException(what);
    }

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        await WaitFor<bool>(() => condition() ? true : null, what);
    }

    [Fact]
    public async Task PublishesThroughKeyedMutex_OneNotificationPerConsumedFrame()
    {
        using var host = new FakeHost();
        var info = new ViewerHostInfo(ViewportModes.SharedTexture, 0, 800, 450, Visible: true, [ViewportFeatures.Popout, ViewportFeatures.Cursor]);
        using var presenter = SharedTextureViewportPresenter.TryCreate(host, info, out var error);
        Assert.True(presenter is not null, error);

        // 首帧：新建纹理并登记，登记完成后写入并通知
        Present(presenter!, 64, 36, Red);
        await WaitUntil(() => !host.Notified.IsEmpty, "首帧通知");
        var (id, w, h) = Assert.Single(host.Attached);
        Assert.Equal((64, 36), (w, h));
        var pixel = host.Consume(id);
        Assert.NotNull(pixel);
        Assert.True(pixel.Value.R > 230 && pixel.Value.G < 25 && pixel.Value.B < 25, $"红色像素 {pixel}");

        // 宿主取走后再来两帧：第二帧时上一帧还没取走 → 只有一条新通知；取走后自动补发最新一帧（蓝色）
        Present(presenter!, 64, 36, Red);
        await WaitUntil(() => host.Notified.Count == 2, "第二帧通知");
        Present(presenter!, 64, 36, Blue);
        await Task.Delay(100);
        Assert.Equal(2, host.Notified.Count);
        Assert.NotNull(host.Consume(id));
        await WaitUntil(() => host.Notified.Count == 3, "取走后补发");
        pixel = host.Consume(id);
        Assert.True(pixel!.Value.B > 230 && pixel.Value.R < 25, $"蓝色像素 {pixel}");
        Assert.Equal(host.Consumed, host.Notified.Count);
        Assert.Equal([1L, 2L, 3L], host.Notified.Select(n => n.Seq).ToArray());

        // 尺寸变化：新纹理（新编号）重新登记
        Present(presenter!, 96, 54, Red);
        await WaitUntil(() => host.Attached.Count == 2, "新尺寸登记");
        var resized = host.Attached.Last();
        Assert.True(resized.Id > id);
        Assert.Equal((96, 54), (resized.W, resized.H));
        await WaitUntil(() => host.Notified.Any(n => n.Id == resized.Id), "新纹理的帧通知");
        Assert.NotNull(host.Consume(resized.Id));

        // 隐藏时不写帧；重新可见时换新纹理，并补发最后一帧（静止画面没有新帧到达）
        presenter!.Resize(800, 450, false);
        int notified = host.Notified.Count;
        Present(presenter, 96, 54, Blue);
        await Task.Delay(100);
        Assert.Equal(notified, host.Notified.Count);
        presenter.Resize(800, 450, true);
        await WaitUntil(() => host.Attached.Count == 3, "重新可见后登记新纹理");
        var reshown = host.Attached.Last();
        await WaitUntil(() => host.Notified.Any(n => n.Id == reshown.Id), "重新可见后补发");
        pixel = host.Consume(reshown.Id);
        Assert.True(pixel!.Value.B > 230, $"补发的是隐藏期间的最新帧 {pixel}");
    }

    [Fact]
    public void UnknownAdapter_FallsBack()
    {
        using var host = new FakeHost();
        var info = new ViewerHostInfo(ViewportModes.SharedTexture, 0, 800, 450, Visible: true, AdapterLuid: 0x7FFF_FFFF_0000_0001);
        Assert.Null(SharedTextureViewportPresenter.TryCreate(host, info, out var error));
        Assert.Contains("找不到", error);
    }
}
#endif
