using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ClipboardShare.Clipboard;
using EasyTierExt.PluginKit.Imaging;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Platform.Windows;

/// <summary>
/// 剪贴板图片格式转换：CF_DIB ↔ PNG，以及历史列表缩略图。
/// <list type="bullet">
/// <item>CF_DIB → 像素：经典 COM 的 WIC BMP 解码器（支持各种位深、调色板、位域与 RLE），不用 WinRT，
///   插件因此不需要 65 MB 的 WinRT 投影 Microsoft.Windows.SDK.NET.dll；</item>
/// <item>PNG 编解码与缩略图：托管的 <see cref="PngCodec"/>（与 Linux / macOS 相同）。</item>
/// </list>
/// 方法保留 Task 形式，调用方不变。
/// </summary>
public static class ImageCodec
{
    private const int BitmapFileHeaderSize = 14;
    private const uint BI_BITFIELDS = 3;

    /// <summary>CF_DIB（BITMAPINFO + 像素）转 PNG。</summary>
    public static Task<(byte[] Png, int Width, int Height)> DibToPngAsync(byte[] dib) => Task.Run(() =>
    {
        var (bgra, width, height) = WicBmpDecoder.DecodeToBgra(DibToBmpFile(dib));
        SwapRedBlue(bgra);
        return (PngCodec.Encode(bgra, width, height), width, height);
    });

    /// <summary>PNG 转 32 位自下而上的 CF_DIB，供不认识 PNG 格式的程序粘贴。</summary>
    public static Task<byte[]> PngToDibAsync(byte[] png) => Task.Run(() =>
    {
        var (pixels, width, height) = PngCodec.Decode(png);
        SwapRedBlue(pixels); // RGBA → BGRA
        int stride = width * 4;
        var dib = new byte[40 + stride * height];
        var header = dib.AsSpan(0, 40);
        BinaryPrimitives.WriteInt32LittleEndian(header, 40);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], height); // 正数：自下而上
        BinaryPrimitives.WriteInt16LittleEndian(header[12..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[14..], 32);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], stride * height);
        for (int y = 0; y < height; y++)
        {
            System.Buffer.BlockCopy(pixels, y * stride, dib, 40 + (height - 1 - y) * stride, stride);
        }
        return dib;
    });

    /// <summary>读取 PNG 的宽高（IHDR），格式不对时返回 (0, 0)。</summary>
    public static (int Width, int Height) PngSize(byte[] png) => PngCodec.ReadSize(png);

    /// <summary>生成不超过 maxWidth × maxHeight 的 PNG 缩略图（base64）。</summary>
    public static Task<string> ThumbnailBase64Async(byte[] png, int maxWidth = 360, int maxHeight = 200) =>
        Task.Run(() => PngCodec.ThumbnailBase64(png, maxWidth, maxHeight));

    /// <summary>就地交换每个像素的第 0、2 字节（BGRA ↔ RGBA）。</summary>
    private static void SwapRedBlue(byte[] pixels)
    {
        for (int i = 0; i + 3 < pixels.Length; i += 4)
        {
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        }
    }

    /// <summary>在 DIB 前补上 BITMAPFILEHEADER，交给 WIC 的 BMP 解码器（支持各种位深、调色板与位域）。</summary>
    private static byte[] DibToBmpFile(byte[] dib)
    {
        if (dib.Length < 40) throw new InvalidDataException(Tr("DIB 数据过短", "DIB data is too short"));
        int headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib);
        int bitCount = BinaryPrimitives.ReadInt16LittleEndian(dib.AsSpan(14));
        uint compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16));
        int colorsUsed = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(32));
        if (headerSize < 40 || headerSize > dib.Length) throw new InvalidDataException(Tr("DIB 头无效", "Invalid DIB header"));

        int masks = compression == BI_BITFIELDS && headerSize == 40 ? 12 : 0;
        int colors = colorsUsed > 0 ? colorsUsed : bitCount <= 8 ? 1 << bitCount : 0;
        int pixelOffset = BitmapFileHeaderSize + headerSize + masks + colors * 4;

        var bmp = new byte[BitmapFileHeaderSize + dib.Length];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), pixelOffset);
        dib.CopyTo(bmp, BitmapFileHeaderSize);
        return bmp;
    }
}

/// <summary>
/// 经典 COM 的 WIC（wincodec.h）：把 BMP 文件解码为 32 位 BGRA（非预乘，自上而下）。
/// 接口方法按 vtable 槽位用函数指针调用（GUID 参数都是指针 REFGUID，ARM64 / x64 调用约定一致）。
/// </summary>
internal static unsafe class WicBmpDecoder
{
    private static readonly Guid CLSID_WICImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid IID_IWICImagingFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
    private static readonly Guid GUID_WICPixelFormat32bppBGRA = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");

    private const uint CLSCTX_INPROC_SERVER = 1;
    private const uint COINIT_MULTITHREADED = 0;
    private const int WICDecodeMetadataCacheOnDemand = 0;
    private const int WICBitmapDitherTypeNone = 0;
    private const int WICBitmapPaletteTypeCustom = 0;

    /// <summary>剪贴板图片的像素上限（与托管 PNG 解码一致），防止异常尺寸耗尽内存。</summary>
    private const long MaxPixels = PngCodec.MaxInterlacedPixels;

    // IWICImagingFactory：IUnknown 3 个槽之后依次为 CreateDecoderFromFilename(3)、CreateDecoderFromStream(4) …… CreateFormatConverter(10)
    private const int Factory_CreateDecoderFromStream = 4;
    private const int Factory_CreateFormatConverter = 10;
    // IWICBitmapDecoder：GetFrame(13)
    private const int Decoder_GetFrame = 13;
    // IWICBitmapSource：GetSize(3) …… CopyPixels(7)；IWICFormatConverter：Initialize(8)
    private const int Source_GetSize = 3;
    private const int Source_CopyPixels = 7;
    private const int Converter_Initialize = 8;

    public static (byte[] Bgra, int Width, int Height) DecodeToBgra(byte[] bmpFile)
    {
        int coHr = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
        IntPtr factory = IntPtr.Zero, stream = IntPtr.Zero, decoder = IntPtr.Zero, frame = IntPtr.Zero, converter = IntPtr.Zero;
        try
        {
            var clsid = CLSID_WICImagingFactory;
            var iid = IID_IWICImagingFactory;
            Check(CoCreateInstance(&clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, &iid, &factory), "CoCreateInstance(WICImagingFactory)");

            fixed (byte* data = bmpFile)
            {
                stream = SHCreateMemStream(data, (uint)bmpFile.Length);
            }
            if (stream == IntPtr.Zero) throw new OutOfMemoryException(Tr("SHCreateMemStream 失败", "SHCreateMemStream failed"));

            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, int, IntPtr*, int>)Slot(factory, Factory_CreateDecoderFromStream))(
                factory, stream, null, WICDecodeMetadataCacheOnDemand, &decoder), "CreateDecoderFromStream");
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(decoder, Decoder_GetFrame))(decoder, 0, &frame), "GetFrame");
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(factory, Factory_CreateFormatConverter))(factory, &converter), "CreateFormatConverter");

            var bgra = GUID_WICPixelFormat32bppBGRA;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, int, IntPtr, double, int, int>)Slot(converter, Converter_Initialize))(
                converter, frame, &bgra, WICBitmapDitherTypeNone, IntPtr.Zero, 0.0, WICBitmapPaletteTypeCustom), "FormatConverter.Initialize");

            uint width, height;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, uint*, int>)Slot(converter, Source_GetSize))(converter, &width, &height), "GetSize");
            if (width == 0 || height == 0 || (long)width * height > MaxPixels) throw new NotSupportedException(Tr("图片尺寸无效或过大", "Image size is invalid or too large"));

            uint stride = width * 4;
            var pixels = new byte[checked((int)(stride * height))];
            fixed (byte* p = pixels)
            {
                Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, byte*, int>)Slot(converter, Source_CopyPixels))(
                    converter, IntPtr.Zero, stride, (uint)pixels.Length, p), "CopyPixels");
            }
            return (pixels, (int)width, (int)height);
        }
        finally
        {
            foreach (var unk in new[] { converter, frame, decoder, stream, factory })
            {
                if (unk != IntPtr.Zero) Marshal.Release(unk);
            }
            // S_OK / S_FALSE 表示本次调用初始化了（或增加了）COM 引用，需要配对；RPC_E_CHANGED_MODE 时线程已是 STA，不能反初始化
            if (coHr >= 0) CoUninitialize();
        }
    }

    private static IntPtr Slot(IntPtr comObject, int index) => (IntPtr)(*(void***)comObject)[index];

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidDataException(Tr($"WIC {what} 失败（0x{hr:X8}）", $"WIC {what} failed (0x{hr:X8})"));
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
