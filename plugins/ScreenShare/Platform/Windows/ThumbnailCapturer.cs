using System.Runtime.InteropServices;
using EasyTierExt.PluginKit.Imaging;
using ScreenShare.Streaming;

namespace ScreenShare.Platform.Windows;

public static class ThumbnailCapturer
{
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int HALFTONE = 4;
    private const uint SRCCOPY = 0x00CC0020;

    private static int _encodeErrorLogged;

    public static Task<string?> CaptureWindowJpegBase64Async(IntPtr hwnd, int thumbW = 288, int thumbH = 162)
    {
        if (!WindowEnumerator.IsValidWindow(hwnd) || IsIconic(hwnd) || IsHungAppWindow(hwnd))
        {
            return Task.FromResult<string?>(null);
        }

        try
        {
            if (!GetWindowRect(hwnd, out var rc))
            {
                return Task.FromResult<string?>(null);
            }

            int srcW = rc.Right - rc.Left;
            int srcH = rc.Bottom - rc.Top;
            if (srcW < 16 || srcH < 16)
            {
                return Task.FromResult<string?>(null);
            }

            byte[]? bgra = CaptureWindowBgra(hwnd, srcW, srcH, thumbW, thumbH);
            if (bgra is null)
            {
                return Task.FromResult<string?>(null);
            }

            return Task.FromResult(EncodeBgraToThumbnailBase64(bgra, thumbW, thumbH));
        }
        catch (Exception ex)
        {
            LogEncodeErrorOnce("窗口缩略图采集失败", ex);
            return Task.FromResult<string?>(null);
        }
    }

    public static Task<string?> CaptureMonitorJpegBase64Async(CapturableMonitorInfo mon, int thumbW = 288, int thumbH = 162)
    {
        if (mon.Width < 16 || mon.Height < 16)
        {
            return Task.FromResult<string?>(null);
        }

        try
        {
            byte[]? bgra = CaptureRectBgra(mon.Left, mon.Top, mon.Width, mon.Height, thumbW, thumbH);
            if (bgra is null)
            {
                return Task.FromResult<string?>(null);
            }

            return Task.FromResult(EncodeBgraToThumbnailBase64(bgra, thumbW, thumbH));
        }
        catch (Exception ex)
        {
            LogEncodeErrorOnce("屏幕缩略图采集失败", ex);
            return Task.FromResult<string?>(null);
        }
    }

    private static byte[]? CaptureWindowBgra(IntPtr hwnd, int srcW, int srcH, int thumbW, int thumbH)
    {
        IntPtr hdcScreen = GetDC(IntPtr.Zero);
        if (hdcScreen == IntPtr.Zero) return null;

        IntPtr hdcSrc = IntPtr.Zero;
        IntPtr hBmpSrc = IntPtr.Zero;
        IntPtr hOldSrc = IntPtr.Zero;
        IntPtr hdcDst = IntPtr.Zero;
        IntPtr hBmpDst = IntPtr.Zero;
        IntPtr hOldDst = IntPtr.Zero;

        try
        {
            hdcSrc = CreateCompatibleDC(hdcScreen);
            hBmpSrc = CreateCompatibleBitmap(hdcScreen, srcW, srcH);
            if (hdcSrc == IntPtr.Zero || hBmpSrc == IntPtr.Zero) return null;
            hOldSrc = SelectObject(hdcSrc, hBmpSrc);

            if (!PrintWindow(hwnd, hdcSrc, PW_RENDERFULLCONTENT) && !PrintWindow(hwnd, hdcSrc, 0))
            {
                return null;
            }

            return ScaleHdcToBgra(hdcSrc, 0, 0, srcW, srcH, hdcScreen, thumbW, thumbH, ref hdcDst, ref hBmpDst, ref hOldDst);
        }
        finally
        {
            if (hOldDst != IntPtr.Zero && hdcDst != IntPtr.Zero) SelectObject(hdcDst, hOldDst);
            if (hBmpDst != IntPtr.Zero) DeleteObject(hBmpDst);
            if (hdcDst != IntPtr.Zero) DeleteDC(hdcDst);

            if (hOldSrc != IntPtr.Zero && hdcSrc != IntPtr.Zero) SelectObject(hdcSrc, hOldSrc);
            if (hBmpSrc != IntPtr.Zero) DeleteObject(hBmpSrc);
            if (hdcSrc != IntPtr.Zero) DeleteDC(hdcSrc);

            ReleaseDC(IntPtr.Zero, hdcScreen);
        }
    }

    private static byte[]? CaptureRectBgra(int srcX, int srcY, int srcW, int srcH, int thumbW, int thumbH)
    {
        IntPtr hdcScreen = GetDC(IntPtr.Zero);
        if (hdcScreen == IntPtr.Zero) return null;

        IntPtr hdcDst = IntPtr.Zero;
        IntPtr hBmpDst = IntPtr.Zero;
        IntPtr hOldDst = IntPtr.Zero;

        try
        {
            return ScaleHdcToBgra(hdcScreen, srcX, srcY, srcW, srcH, hdcScreen, thumbW, thumbH, ref hdcDst, ref hBmpDst, ref hOldDst);
        }
        finally
        {
            if (hOldDst != IntPtr.Zero && hdcDst != IntPtr.Zero) SelectObject(hdcDst, hOldDst);
            if (hBmpDst != IntPtr.Zero) DeleteObject(hBmpDst);
            if (hdcDst != IntPtr.Zero) DeleteDC(hdcDst);
            ReleaseDC(IntPtr.Zero, hdcScreen);
        }
    }

    private static byte[]? ScaleHdcToBgra(
        IntPtr hdcSrc,
        int srcX,
        int srcY,
        int srcW,
        int srcH,
        IntPtr hdcRef,
        int thumbW,
        int thumbH,
        ref IntPtr hdcDst,
        ref IntPtr hBmpDst,
        ref IntPtr hOldDst)
    {
        hdcDst = CreateCompatibleDC(hdcRef);
        if (hdcDst == IntPtr.Zero) return null;

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = thumbW,
                biHeight = -thumbH, // Top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };

        hBmpDst = CreateDIBSection(hdcDst, ref bmi, 0, out IntPtr pBits, IntPtr.Zero, 0);
        if (hBmpDst == IntPtr.Zero || pBits == IntPtr.Zero) return null;

        hOldDst = SelectObject(hdcDst, hBmpDst);
        SetStretchBltMode(hdcDst, HALFTONE);
        SetBrushOrgEx(hdcDst, 0, 0, IntPtr.Zero);

        double scale = Math.Min((double)thumbW / srcW, (double)thumbH / srcH);
        int fitW = Math.Max(1, (int)Math.Round(srcW * scale));
        int fitH = Math.Max(1, (int)Math.Round(srcH * scale));
        int dstX = (thumbW - fitW) / 2;
        int dstY = (thumbH - fitH) / 2;

        if (!StretchBlt(hdcDst, dstX, dstY, fitW, fitH, hdcSrc, srcX, srcY, srcW, srcH, SRCCOPY))
        {
            return null;
        }

        int byteCount = thumbW * thumbH * 4;
        var bgra = new byte[byteCount];
        Marshal.Copy(pBits, bgra, 0, byteCount);
        for (int i = 3; i < byteCount; i += 4)
        {
            bgra[i] = 255;
        }
        return bgra;
    }

    /// <summary>
    /// 优先用经典 COM WIC 编成 JPEG（零 WinRT 依赖，体积小）；若 WIC 异常则回退到托管 PNG 编码，保证缩略图不因投影缺失或 COM 异常变黑。
    /// </summary>
    internal static string? EncodeBgraToThumbnailBase64(byte[] bgra, int width, int height)
    {
        if (bgra.Length < width * height * 4 || width <= 0 || height <= 0) return null;
        try
        {
            var jpeg = WicJpegEncoder.EncodeBgra(bgra, width, height);
            return Convert.ToBase64String(jpeg);
        }
        catch (Exception ex)
        {
            LogEncodeErrorOnce("WIC JPEG 编码失败，回退到托管 PNG", ex);
        }

        try
        {
            var rgba = new byte[width * height * 4];
            for (int i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = bgra[i + 2];
                rgba[i + 1] = bgra[i + 1];
                rgba[i + 2] = bgra[i];
                rgba[i + 3] = 255;
            }
            return Convert.ToBase64String(PngCodec.Encode(rgba, width, height));
        }
        catch (Exception ex)
        {
            LogEncodeErrorOnce("托管 PNG 缩略图编码失败", ex);
            return null;
        }
    }

    private static void LogEncodeErrorOnce(string prefix, Exception ex)
    {
        if (Interlocked.Exchange(ref _encodeErrorLogged, 1) == 0)
        {
            ShareLog.Write($"{prefix}：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 经典 COM WIC JPEG 编码器（wincodec.h），直接通过 vtable 调用，不依赖 Microsoft.Windows.SDK.NET / WinRT。
    /// </summary>
    private static unsafe class WicJpegEncoder
    {
        private static readonly Guid CLSID_WICImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
        private static readonly Guid IID_IWICImagingFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
        private static readonly Guid GUID_ContainerFormatJpeg = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
        private static readonly Guid GUID_WICPixelFormat24bppBGR = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");

        private const uint CLSCTX_INPROC_SERVER = 1;
        private const uint COINIT_MULTITHREADED = 0;
        private const int WICBitmapEncoderNoCache = 2;
        private const uint STREAM_SEEK_SET = 0;
        private const uint STREAM_SEEK_END = 2;

        // IWICImagingFactory: CreateEncoder(8)
        private const int Factory_CreateEncoder = 8;
        // IWICBitmapEncoder: Initialize(3), CreateNewFrame(10), Commit(11)
        private const int Encoder_Initialize = 3;
        private const int Encoder_CreateNewFrame = 10;
        private const int Encoder_Commit = 11;
        // IWICBitmapFrameEncode: Initialize(3), SetSize(4), SetResolution(5), SetPixelFormat(6), WritePixels(10), Commit(12)
        private const int Frame_Initialize = 3;
        private const int Frame_SetSize = 4;
        private const int Frame_SetResolution = 5;
        private const int Frame_SetPixelFormat = 6;
        private const int Frame_WritePixels = 10;
        private const int Frame_Commit = 12;
        // ISequentialStream: Read(3); IStream: Seek(5)
        private const int Stream_Read = 3;
        private const int Stream_Seek = 5;

        public static byte[] EncodeBgra(byte[] bgra, int width, int height)
        {
            int stride = width * 3;
            var bgr = new byte[stride * height];
            int src = 0, dst = 0;
            int totalPixels = width * height;
            for (int p = 0; p < totalPixels; p++)
            {
                bgr[dst++] = bgra[src];
                bgr[dst++] = bgra[src + 1];
                bgr[dst++] = bgra[src + 2];
                src += 4;
            }

            int coHr = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
            IntPtr factory = IntPtr.Zero, stream = IntPtr.Zero, encoder = IntPtr.Zero, frame = IntPtr.Zero, props = IntPtr.Zero;
            try
            {
                var clsid = CLSID_WICImagingFactory;
                var iid = IID_IWICImagingFactory;
                Check(CoCreateInstance(&clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, &iid, &factory), "CoCreateInstance(WICImagingFactory)");

                stream = SHCreateMemStream(null, 0);
                if (stream == IntPtr.Zero) throw new OutOfMemoryException("SHCreateMemStream failed");

                var container = GUID_ContainerFormatJpeg;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, IntPtr*, int>)Slot(factory, Factory_CreateEncoder))(
                    factory, &container, null, &encoder), "CreateEncoder");
                Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int>)Slot(encoder, Encoder_Initialize))(
                    encoder, stream, WICBitmapEncoderNoCache), "Encoder.Initialize");
                Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, IntPtr*, int>)Slot(encoder, Encoder_CreateNewFrame))(
                    encoder, &frame, &props), "CreateNewFrame");
                Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(frame, Frame_Initialize))(
                    frame, props), "Frame.Initialize");
                Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)Slot(frame, Frame_SetSize))(
                    frame, (uint)width, (uint)height), "Frame.SetSize");
                Check(((delegate* unmanaged[Stdcall]<IntPtr, double, double, int>)Slot(frame, Frame_SetResolution))(
                    frame, 96.0, 96.0), "Frame.SetResolution");

                var fmt = GUID_WICPixelFormat24bppBGR;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, int>)Slot(frame, Frame_SetPixelFormat))(
                    frame, &fmt), "Frame.SetPixelFormat");
                if (fmt != GUID_WICPixelFormat24bppBGR)
                {
                    throw new NotSupportedException($"WIC JPEG encoder returned unexpected pixel format {fmt}");
                }

                fixed (byte* pixels = bgr)
                {
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, byte*, int>)Slot(frame, Frame_WritePixels))(
                        frame, (uint)height, (uint)stride, (uint)bgr.Length, pixels), "Frame.WritePixels");
                }
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(frame, Frame_Commit))(frame), "Frame.Commit");
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(encoder, Encoder_Commit))(encoder), "Encoder.Commit");

                ulong streamSize = 0;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, long, uint, ulong*, int>)Slot(stream, Stream_Seek))(
                    stream, 0, STREAM_SEEK_END, &streamSize), "Stream.Seek(END)");
                if (streamSize == 0 || streamSize > 16 * 1024 * 1024)
                {
                    throw new InvalidDataException($"Unexpected encoded JPEG size: {streamSize}");
                }
                ulong zeroPos = 0;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, long, uint, ulong*, int>)Slot(stream, Stream_Seek))(
                    stream, 0, STREAM_SEEK_SET, &zeroPos), "Stream.Seek(SET)");

                var output = new byte[(int)streamSize];
                uint totalRead = 0;
                fixed (byte* dstPtr = output)
                {
                    while (totalRead < (uint)output.Length)
                    {
                        uint chunk = 0;
                        Check(((delegate* unmanaged[Stdcall]<IntPtr, byte*, uint, uint*, int>)Slot(stream, Stream_Read))(
                            stream, dstPtr + totalRead, (uint)output.Length - totalRead, &chunk), "Stream.Read");
                        if (chunk == 0) break;
                        totalRead += chunk;
                    }
                }
                if (totalRead != (uint)output.Length)
                {
                    Array.Resize(ref output, (int)totalRead);
                }
                return output;
            }
            finally
            {
                foreach (var unk in new[] { props, frame, encoder, stream, factory })
                {
                    if (unk != IntPtr.Zero) Marshal.Release(unk);
                }
                if (coHr >= 0) CoUninitialize();
            }
        }

        private static IntPtr Slot(IntPtr comObject, int index) => (IntPtr)(*(void***)comObject)[index];

        private static void Check(int hr, string what)
        {
            if (hr < 0) throw new InvalidDataException($"WIC {what} failed (0x{hr:X8})");
        }

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(Guid* rclsid, IntPtr outer, uint clsContext, Guid* riid, IntPtr* ppv);

        [DllImport("shlwapi.dll")]
        private static extern IntPtr SHCreateMemStream(byte* data, uint size);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }
}
