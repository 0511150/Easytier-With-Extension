using System.Runtime.InteropServices;
using static EasyTierExt.Contracts.Localization.Lang;
using ScreenShare.Media;

namespace ScreenShare.Platform.Windows;

internal static class MfNative
{
    public const int MF_VERSION = 0x00020070;
    public const uint MFSTARTUP_NOSOCKET = 1;
    public const uint MFT_ENUM_FLAG_SYNCMFT = 0x00000001;
    public const uint MFT_ENUM_FLAG_HARDWARE = 0x00000004;
    public const uint MFT_ENUM_FLAG_LOCALMFT = 0x00000010;
    public const uint MFT_ENUM_FLAG_SORTANDFILTER = 0x00000040;
    public const uint MFT_ENUM_FLAG_ALL = 0x0000003F;

    public const int MFT_MESSAGE_COMMAND_FLUSH = 0x00000000;
    public const int MFT_MESSAGE_SET_D3D_MANAGER = 0x00000002;
    public const int MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    public const int MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000002;
    public const int MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;
    public const int MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x00000100;
    public const int MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x00000200;
    public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    public const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);

    public const uint METransformNeedInput = 601;
    public const uint METransformHaveOutput = 602;

    public const int S_OK = 0;
    public const ushort VT_BOOL = 11;
    public const ushort VT_UI4 = 19;

    public static readonly Guid MFT_CATEGORY_VIDEO_ENCODER = new("F79EAC7D-E545-4387-BDEE-D647D7BDE42A");
    public static readonly Guid MFT_CATEGORY_VIDEO_DECODER = new("D6C02D4B-6833-45B4-971A-05A4B04BAB91");
    public static readonly Guid CLSID_MSH265DecoderMFT = new("420A51A3-D605-430C-B4FC-45274FA6C562");
    public static readonly Guid CLSID_CMSH264DecoderMFT = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    /// <summary>系统自带的 Microsoft H.264 编码器（软件，msmpeg2venc.dll，同步 MFT）。</summary>
    public static readonly Guid CLSID_MSH264EncoderMFT = new("6CA50344-051A-4DED-9779-A43305165E35");
    public static readonly Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    public static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");

    public static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    public static readonly Guid MFVideoFormat_HEVC = new("43564548-0000-0010-8000-00AA00389B71");
    public static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");

    public static readonly Guid MF_SA_D3D11_AWARE = new("206B4FC8-FCF9-4C51-AFE3-9764369E33A0");
    public static readonly Guid MF_TRANSFORM_ASYNC = new("F81A699A-649A-497D-8C73-29F8FED6AD7A");
    public static readonly Guid MF_TRANSFORM_ASYNC_UNLOCK = new("E5666D6B-3422-4EB6-A421-DA7DB1F8E207");
    public static readonly Guid MF_LOW_LATENCY = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    public static readonly Guid MFT_FRIENDLY_NAME_Attribute = new("314FFBAE-5B41-4C95-9C19-4E7D586FACE3");
    public static readonly Guid MF_MT_MINIMUM_DISPLAY_APERTURE = new("D7388766-18FE-48C6-A177-EE894867C8C4");
    public static readonly Guid MF_MT_MPEG2_PROFILE = new("AD76A80B-2D5C-4E0B-B375-64E520137036");
    public static readonly Guid MF_MT_MPEG_SEQUENCE_HEADER = new("3C036DE7-3AD0-4C9E-9216-EE6D6AC21CB3");
    public static readonly Guid MFSampleExtension_CleanPoint = new("9CDF01D8-A0F0-43BA-B077-EAA06CBD728A");

    public static readonly Guid IID_IMFMediaEventGenerator = new("2CD0BD52-BCD5-4B89-B62C-EADC0C031E7D");
    public static readonly Guid IID_IMFShutdown = new("97EC2EA4-0E42-4937-97AC-9D6D328824E1");
    public static readonly Guid IID_IMFDXGIBuffer = new("E7174CFA-1C9E-48B1-8866-626226BFC258");
    public static readonly Guid IID_ID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    public static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    public static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    public static readonly Guid MF_MT_AVG_BITRATE = new("20332624-FB0D-4D9E-BD0D-CBF6786C102E");
    public static readonly Guid MF_MT_INTERLACE_MODE = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
    public static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
    public static readonly Guid MF_MT_FRAME_RATE = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
    public static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("C6376A1E-8D0A-4027-BE45-6D9A0AD39BB6");

    // codecapi.h（Windows SDK 10.0.26100）核对过的 GUID
    public static readonly Guid CODECAPI_AVLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    public static readonly Guid CODECAPI_AVEncMPVDefaultBPictureCount = new("8D390AAC-DC5C-4200-B57F-814D04BABAB2");
    public static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new("398C1B98-8353-475A-9EF2-8F265D260345");
    public static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new("F7222374-2144-4815-B550-A37F8E12EE52");
    public static readonly Guid CODECAPI_AVEncCommonMaxBitRate = new("9651EAE4-39B9-4EBF-85EF-D7F444EC7465");

    public static void EnsureInitialized()
    {
        MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET);
    }

    public static long Pack2UInt32(uint high, uint low) => ((long)high << 32) | low;

    [DllImport("mfplat.dll")]
    public static extern int MFStartup(int version, uint dwFlags);

    [DllImport("mfplat.dll")]
    public static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll")]
    public static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfplat.dll")]
    public static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);

    [DllImport("mfplat.dll")]
    public static extern int MFCreateDXGIDeviceManager(out uint resetToken, out IntPtr ppDeviceManager);

    // ---- 原始 vtable 调用：输出样本走这里，避免 RCW 拖到 GC 才释放，占住解码器的显存样本池 ----
    // IUnknown 3 个槽 + IMFAttributes 30 个槽 = 33，派生接口方法从 33 开始。

    public static unsafe int QueryInterface(IntPtr unk, Guid iid, out IntPtr ppv)
    {
        IntPtr result;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)(*(void***)unk)[0])(unk, &iid, &result);
        ppv = hr >= 0 ? result : IntPtr.Zero;
        return hr;
    }

    public static unsafe uint AttrGetUInt32(IntPtr attributes, Guid key, uint fallback)
    {
        uint v;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint*, int>)(*(void***)attributes)[7])(attributes, &key, &v);
        return hr >= 0 ? v : fallback;
    }

    public static unsafe long SampleTime(IntPtr sample)
    {
        long t;
        return ((delegate* unmanaged[Stdcall]<IntPtr, long*, int>)(*(void***)sample)[35])(sample, &t) >= 0 ? t : 0;
    }

    public static unsafe IntPtr SampleBuffer(IntPtr sample)
    {
        IntPtr buf;
        return ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)(*(void***)sample)[40])(sample, 0, &buf) >= 0 ? buf : IntPtr.Zero;
    }

    public static unsafe IntPtr SampleContiguousBuffer(IntPtr sample)
    {
        IntPtr buf;
        return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)(*(void***)sample)[41])(sample, &buf) >= 0 ? buf : IntPtr.Zero;
    }

    public static unsafe int BufferLock(IntPtr buffer, out IntPtr data, out uint length)
    {
        IntPtr p;
        uint max, cur;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, uint*, uint*, int>)(*(void***)buffer)[3])(buffer, &p, &max, &cur);
        data = p;
        length = cur;
        return hr;
    }

    public static unsafe void BufferUnlock(IntPtr buffer) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(void***)buffer)[4])(buffer);

    public static unsafe int DxgiBufferGetTexture(IntPtr dxgiBuffer, out IntPtr texture, out uint subresource)
    {
        Guid iid = IID_ID3D11Texture2D;
        IntPtr tex;
        uint sub = 0;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)(*(void***)dxgiBuffer)[3])(dxgiBuffer, &iid, &tex);
        if (hr >= 0)
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)(*(void***)dxgiBuffer)[4])(dxgiBuffer, &sub);
        }
        texture = hr >= 0 ? tex : IntPtr.Zero;
        subresource = sub;
        return hr;
    }

    public static unsafe int DeviceManagerReset(IntPtr manager, IntPtr device, uint token) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)(*(void***)manager)[7])(manager, device, token);

    /// <summary>IMFMediaEventGenerator::GetEvent，flags=0 时阻塞直到有事件或 MFT 关闭。</summary>
    public static unsafe int GetEvent(IntPtr generator, uint flags, out uint eventType, out int status)
    {
        IntPtr ev;
        eventType = 0;
        status = 0;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)(*(void***)generator)[3])(generator, flags, &ev);
        if (hr < 0) return hr;
        uint met;
        int st;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)(*(void***)ev)[33])(ev, &met);
        ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)(*(void***)ev)[35])(ev, &st);
        Marshal.Release(ev);
        eventType = met;
        status = st;
        return hr;
    }

    public static unsafe void Shutdown(IntPtr shutdown) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(void***)shutdown)[3])(shutdown);

    public static byte[] CopySampleBytes(IntPtr sample)
    {
        IntPtr buf = SampleContiguousBuffer(sample);
        if (buf == IntPtr.Zero) return [];
        try
        {
            if (BufferLock(buf, out var data, out var len) < 0) return [];
            try
            {
                var bytes = new byte[len];
                Marshal.Copy(data, bytes, 0, (int)len);
                return bytes;
            }
            finally
            {
                BufferUnlock(buf);
            }
        }
        finally
        {
            Marshal.Release(buf);
        }
    }

    /// <summary>MFTEnumEx 枚举（不激活）；没有或失败时返回空列表。</summary>
    public static List<IMFActivate> EnumerateActivates(Guid category, uint flags, Guid inSubtype, Guid outSubtype)
    {
        var activates = new List<IMFActivate>();
        var inInfo = new MFT_REGISTER_TYPE_INFO { guidMajorType = MFMediaType_Video, guidSubtype = inSubtype };
        var outInfo = new MFT_REGISTER_TYPE_INFO { guidMajorType = MFMediaType_Video, guidSubtype = outSubtype };
        if (MFTEnumEx(category, flags, ref inInfo, ref outInfo, out IntPtr pActivates, out uint count) < 0 || count == 0)
        {
            if (pActivates != IntPtr.Zero) Marshal.FreeCoTaskMem(pActivates);
            return activates;
        }

        try
        {
            for (int i = 0; i < count; i++)
            {
                IntPtr ptr = Marshal.ReadIntPtr(pActivates, i * IntPtr.Size);
                if (ptr != IntPtr.Zero) activates.Add((IMFActivate)Marshal.GetObjectForIUnknown(ptr));
            }
        }
        finally
        {
            for (int i = 0; i < count; i++)
            {
                IntPtr ptr = Marshal.ReadIntPtr(pActivates, i * IntPtr.Size);
                if (ptr != IntPtr.Zero) Marshal.Release(ptr);
            }
            Marshal.FreeCoTaskMem(pActivates);
        }
        return activates;
    }

    /// <summary>枚举 MFT 并逐个激活，返回第一个通过 configure 的实例；configure 抛异常就换下一个。</summary>
    public static T? EnumerateAndActivate<T>(Guid category, uint flags, Guid inSubtype, Guid outSubtype, Func<IMFActivate, IMFTransform, T> configure)
        where T : class
    {
        var activates = EnumerateActivates(category, flags, inSubtype, outSubtype);
        foreach (var activate in activates)
        {
            IMFTransform? mft = null;
            try
            {
                var iid = typeof(IMFTransform).GUID;
                activate.ActivateObject(ref iid, out IntPtr pMft);
                mft = (IMFTransform)Marshal.GetObjectForIUnknown(pMft);
                Marshal.Release(pMft);
                return configure(activate, mft);
            }
            catch
            {
                try { activate.ShutdownObject(); } catch { }
                if (mft is not null) Marshal.ReleaseComObject(mft);
            }
        }
        return null;
    }

    public static string? GetString(IMFAttributes attrs, Guid key)
    {
        try
        {
            attrs.GetAllocatedString(ref key, out IntPtr p, out _);
            try { return Marshal.PtrToStringUni(p); }
            finally { Marshal.FreeCoTaskMem(p); }
        }
        catch
        {
            return null;
        }
    }

    public static byte[]? GetBlob(IMFAttributes attrs, Guid key)
    {
        try
        {
            attrs.GetAllocatedBlob(ref key, out IntPtr p, out uint size);
            try
            {
                var bytes = new byte[size];
                Marshal.Copy(p, bytes, 0, (int)size);
                return bytes;
            }
            finally
            {
                Marshal.FreeCoTaskMem(p);
            }
        }
        catch
        {
            return null;
        }
    }

    public static bool TrySetUInt32(IMFAttributes attrs, Guid key, uint value)
    {
        try { attrs.SetUINT32(ref key, value); return true; } catch { return false; }
    }

    public static uint GetUInt32(IMFAttributes attrs, Guid key, uint fallback)
    {
        try { attrs.GetUINT32(ref key, out var v); return v; } catch { return fallback; }
    }

    /// <summary>
    /// mfapi.h：<c>HRESULT MFTEnumEx(GUID guidCategory, UINT32 Flags, ...)</c>，类别 GUID 按值传递。
    /// 不能声明成 <c>ref Guid</c>：x64 调用约定把 16 字节结构体按值参数也传成指针，碰巧能用；
    /// ARM64 按值传递 16 字节结构体用两个寄存器，传指针会让 mfplat 把指针值当作 GUID 读，进程直接访问冲突崩溃。
    /// </summary>
    [DllImport("mfplat.dll")]
    public static extern int MFTEnumEx(
        Guid guidCategory,
        uint flags,
        [In] ref MFT_REGISTER_TYPE_INFO pInputType,
        [In] ref MFT_REGISTER_TYPE_INFO pOutputType,
        out IntPtr pppMFTActivate,
        out uint pnumMFTActivate);

    [DllImport("ole32.dll")]
    public static extern int CoCreateInstance(
        [In] ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        [In] ref Guid riid,
        out IntPtr ppv);

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_REGISTER_TYPE_INFO
    {
        public Guid guidMajorType;
        public Guid guidSubtype;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_OUTPUT_STREAM_INFO
    {
        public uint dwFlags;
        public uint cbSize;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_OUTPUT_DATA_BUFFER
    {
        public uint dwStreamID;
        public IntPtr pSample;
        public uint dwStatus;
        public IntPtr pEvents;
    }

    /// <summary>
    /// propidlbase.h PROPVARIANT：VARTYPE vt + 3 个 WORD 保留字段 + 联合体。64 位 Windows（x64 与 ARM64 布局相同）上联合体最大成员（BLOB：ULONG + 指针）为 16 字节，
    /// 整体 24 字节；GetValue 等输出参数会写满整个结构，所以补足尾部。VT_UI4 / VT_BOOL 的值在 <see cref="val"/> 的低位。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public long val;
        public IntPtr valHigh;

        public static PROPVARIANT UInt32(uint value) => new() { vt = VT_UI4, val = value };

        public static PROPVARIANT Bool(bool value) => new() { vt = VT_BOOL, val = value ? 0xFFFF : 0 }; // VARIANT_TRUE = (short)-1
    }

    [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFAttributes
    {
        void GetItem([In] ref Guid guidKey, IntPtr pValue);
        void GetItemType([In] ref Guid guidKey, out int pType);
        void CompareItem([In] ref Guid guidKey, IntPtr Value, out bool pbResult);
        void Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        void GetUINT32([In] ref Guid guidKey, out uint punValue);
        void GetUINT64([In] ref Guid guidKey, out ulong punValue);
        void GetDouble([In] ref Guid guidKey, out double pfValue);
        void GetGUID([In] ref Guid guidKey, out Guid pguidValue);
        void GetStringLength([In] ref Guid guidKey, out uint pcchLength);
        void GetString([In] ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        void GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        void GetBlobSize([In] ref Guid guidKey, out uint pcbBlobSize);
        void GetBlob([In] ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        void GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        void GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
        void SetItem([In] ref Guid guidKey, IntPtr Value);
        void DeleteItem([In] ref Guid guidKey);
        void DeleteAllItems();
        void SetUINT32([In] ref Guid guidKey, uint unValue);
        void SetUINT64([In] ref Guid guidKey, ulong unValue);
        void SetDouble([In] ref Guid guidKey, double fValue);
        void SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
        void SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        void SetBlob([In] ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        void SetUnknown([In] ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        void LockStore();
        void UnlockStore();
        void GetCount(out uint pcItems);
        void GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        void CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFMediaType : IMFAttributes
    {
        new void GetItem([In] ref Guid guidKey, IntPtr pValue);
        new void GetItemType([In] ref Guid guidKey, out int pType);
        new void CompareItem([In] ref Guid guidKey, IntPtr Value, out bool pbResult);
        new void Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        new void GetUINT32([In] ref Guid guidKey, out uint punValue);
        new void GetUINT64([In] ref Guid guidKey, out ulong punValue);
        new void GetDouble([In] ref Guid guidKey, out double pfValue);
        new void GetGUID([In] ref Guid guidKey, out Guid pguidValue);
        new void GetStringLength([In] ref Guid guidKey, out uint pcchLength);
        new void GetString([In] ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        new void GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        new void GetBlobSize([In] ref Guid guidKey, out uint pcbBlobSize);
        new void GetBlob([In] ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        new void GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        new void GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
        new void SetItem([In] ref Guid guidKey, IntPtr Value);
        new void DeleteItem([In] ref Guid guidKey);
        new void DeleteAllItems();
        new void SetUINT32([In] ref Guid guidKey, uint unValue);
        new void SetUINT64([In] ref Guid guidKey, ulong unValue);
        new void SetDouble([In] ref Guid guidKey, double fValue);
        new void SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
        new void SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        new void SetBlob([In] ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        new void SetUnknown([In] ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        new void LockStore();
        new void UnlockStore();
        new void GetCount(out uint pcItems);
        new void GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        new void CopyAllItems(IMFAttributes pDest);
        void GetMajorType(out Guid pguidMajorType);
        void IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool pfCompressed);
        void IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        void GetRepresentation([In] ref Guid guidRepresentation, out IntPtr ppvRepresentation);
        void FreeRepresentation([In] ref Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFMediaBuffer
    {
        void Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        void Unlock();
        void GetCurrentLength(out uint pcbCurrentLength);
        void SetCurrentLength(uint cbCurrentLength);
        void GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFSample : IMFAttributes
    {
        new void GetItem([In] ref Guid guidKey, IntPtr pValue);
        new void GetItemType([In] ref Guid guidKey, out int pType);
        new void CompareItem([In] ref Guid guidKey, IntPtr Value, out bool pbResult);
        new void Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        new void GetUINT32([In] ref Guid guidKey, out uint punValue);
        new void GetUINT64([In] ref Guid guidKey, out ulong punValue);
        new void GetDouble([In] ref Guid guidKey, out double pfValue);
        new void GetGUID([In] ref Guid guidKey, out Guid pguidValue);
        new void GetStringLength([In] ref Guid guidKey, out uint pcchLength);
        new void GetString([In] ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        new void GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        new void GetBlobSize([In] ref Guid guidKey, out uint pcbBlobSize);
        new void GetBlob([In] ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        new void GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        new void GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
        new void SetItem([In] ref Guid guidKey, IntPtr Value);
        new void DeleteItem([In] ref Guid guidKey);
        new void DeleteAllItems();
        new void SetUINT32([In] ref Guid guidKey, uint unValue);
        new void SetUINT64([In] ref Guid guidKey, ulong unValue);
        new void SetDouble([In] ref Guid guidKey, double fValue);
        new void SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
        new void SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        new void SetBlob([In] ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        new void SetUnknown([In] ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        new void LockStore();
        new void UnlockStore();
        new void GetCount(out uint pcItems);
        new void GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        new void CopyAllItems(IMFAttributes pDest);
        void GetSampleFlags(out uint pdwSampleFlags);
        void SetSampleFlags(uint dwSampleFlags);
        void GetSampleTime(out long phnsSampleTime);
        void SetSampleTime(long hnsSampleTime);
        void GetSampleDuration(out long phnsSampleDuration);
        void SetSampleDuration(long hnsSampleDuration);
        void GetBufferCount(out uint pdwBufferCount);
        void GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        void ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        void AddBuffer(IMFMediaBuffer pBuffer);
        void RemoveBufferByIndex(uint dwIndex);
        void RemoveAllBuffers();
        void GetTotalLength(out uint pcbTotalLength);
        void CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("7FEE9E9A-4A89-47A6-899C-B6A53A70FB67"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFActivate : IMFAttributes
    {
        new void GetItem([In] ref Guid guidKey, IntPtr pValue);
        new void GetItemType([In] ref Guid guidKey, out int pType);
        new void CompareItem([In] ref Guid guidKey, IntPtr Value, out bool pbResult);
        new void Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        new void GetUINT32([In] ref Guid guidKey, out uint punValue);
        new void GetUINT64([In] ref Guid guidKey, out ulong punValue);
        new void GetDouble([In] ref Guid guidKey, out double pfValue);
        new void GetGUID([In] ref Guid guidKey, out Guid pguidValue);
        new void GetStringLength([In] ref Guid guidKey, out uint pcchLength);
        new void GetString([In] ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        new void GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        new void GetBlobSize([In] ref Guid guidKey, out uint pcbBlobSize);
        new void GetBlob([In] ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        new void GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        new void GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
        new void SetItem([In] ref Guid guidKey, IntPtr Value);
        new void DeleteItem([In] ref Guid guidKey);
        new void DeleteAllItems();
        new void SetUINT32([In] ref Guid guidKey, uint unValue);
        new void SetUINT64([In] ref Guid guidKey, ulong unValue);
        new void SetDouble([In] ref Guid guidKey, double fValue);
        new void SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
        new void SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        new void SetBlob([In] ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        new void SetUnknown([In] ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        new void LockStore();
        new void UnlockStore();
        new void GetCount(out uint pcItems);
        new void GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        new void CopyAllItems(IMFAttributes pDest);
        void ActivateObject([In] ref Guid riid, out IntPtr ppv);
        void ShutdownObject();
        void DetachObject();
    }

    [ComImport, Guid("BF94C121-5B05-4E6F-8000-BA598961414D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFTransform
    {
        void GetStreamLimits(out uint pdwInputMinimum, out uint pdwInputMaximum, out uint pdwOutputMinimum, out uint pdwOutputMaximum);
        void GetStreamCount(out uint pcInputStreams, out uint pcOutputStreams);
        void GetStreamIDs(uint dwInputIDArraySize, IntPtr pdwInputIDs, uint dwOutputIDArraySize, IntPtr pdwOutputIDs);
        void GetInputStreamInfo(uint dwInputStreamID, out ulong pStreamInfo);
        void GetOutputStreamInfo(uint dwOutputStreamID, out MFT_OUTPUT_STREAM_INFO pStreamInfo);
        void GetAttributes(out IMFAttributes pAttributes);
        void GetInputStreamAttributes(uint dwInputStreamID, out IMFAttributes pAttributes);
        void GetOutputStreamAttributes(uint dwOutputStreamID, out IMFAttributes pAttributes);
        void DeleteInputStream(uint dwStreamID);
        void AddInputStreams(uint cStreams, IntPtr adwStreamIDs);
        [PreserveSig] int GetInputAvailableType(uint dwInputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int GetOutputAvailableType(uint dwOutputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int SetInputType(uint dwInputStreamID, IMFMediaType pType, uint dwFlags);
        [PreserveSig] int SetOutputType(uint dwOutputStreamID, IMFMediaType pType, uint dwFlags);
        void GetInputCurrentType(uint dwInputStreamID, out IMFMediaType ppType);
        void GetOutputCurrentType(uint dwOutputStreamID, out IMFMediaType ppType);
        void GetInputStatus(uint dwInputStreamID, out uint pdwFlags);
        void GetOutputStatus(out uint pdwFlags);
        void SetOutputBounds(long hnsLowerBound, long hnsUpperBound);
        void ProcessEvent(uint dwInputStreamID, IntPtr pEvent);
        [PreserveSig] int ProcessMessage(int eMessage, IntPtr ulParam);
        [PreserveSig] int ProcessInput(uint dwInputStreamID, IMFSample pSample, uint dwFlags);
        [PreserveSig] int ProcessOutput(uint dwFlags, uint cOutputBufferCount, ref MFT_OUTPUT_DATA_BUFFER pOutputSamples, out uint pdwStatus);
    }

    [ComImport, Guid("901DB4C7-31CE-41A2-85DC-8FA0BF41B8DA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface ICodecAPI
    {
        [PreserveSig] int IsSupported([In] ref Guid Api);
        [PreserveSig] int IsModifiable([In] ref Guid Api);
        [PreserveSig] int GetParameterRange([In] ref Guid Api, out PROPVARIANT ValueMin, out PROPVARIANT ValueMax, out PROPVARIANT SteppingDelta);
        [PreserveSig] int GetParameterValues([In] ref Guid Api, out IntPtr Values, out uint ValuesCount);
        [PreserveSig] int GetDefaultValue([In] ref Guid Api, out PROPVARIANT Value);
        [PreserveSig] int GetValue([In] ref Guid Api, out PROPVARIANT Value);
        [PreserveSig] int SetValue([In] ref Guid Api, [In] ref PROPVARIANT Value);
    }
}

/// <summary>
/// Media Foundation H.265 / H.264 编码器：<see cref="TryCreate"/> 只枚举显卡驱动提供的硬件 MFT（NVENC / Quick Sync / AMF 等）；
/// 没有可用的 H.264 硬件编码器时调用方改用 <see cref="TryCreateSoftware"/>（系统自带的 Microsoft H.264 编码器，CPU 编码）。
/// 硬件编码器是异步 MFT，由事件线程驱动（同步实现与软件编码器走同步分支），输出通过构造时的回调送出。
/// 运行中可用 <see cref="TrySetBitrate"/> 经 ICodecAPI 实时改码率，用 <see cref="RequestKeyFrame"/> 强制关键帧。
/// </summary>
public sealed class MfVideoEncoder : IDisposable
{
    /// <summary>MFTEnumEx 的类别：视频编码器。</summary>
    public static Guid Category => MfNative.MFT_CATEGORY_VIDEO_ENCODER;

    /// <summary>MFTEnumEx 的标志：只要硬件 MFT（按系统优先级排序），不含 SYNCMFT / LOCALMFT 等软件实现。</summary>
    public const uint EnumFlags = MfNative.MFT_ENUM_FLAG_HARDWARE | MfNative.MFT_ENUM_FLAG_SORTANDFILTER;

    /// <summary>编码器输入格式：NV12。</summary>
    public static Guid InputSubtype => MfNative.MFVideoFormat_NV12;

    /// <summary>编码器输出格式：HEVC（H.265）。H.264 见 <see cref="OutputSubtypeOf"/>。</summary>
    public static Guid OutputSubtype => MfNative.MFVideoFormat_HEVC;

    /// <summary>指定格式的编码器输出子类型（HEVC / H264）。</summary>
    public static Guid OutputSubtypeOf(VideoCodec codec) => codec == VideoCodec.H264 ? MfNative.MFVideoFormat_H264 : MfNative.MFVideoFormat_HEVC;

    /// <summary>H.264 输出的 eAVEncH264VProfile_High。</summary>
    public const uint H264ProfileHigh = 100;

    /// <summary>H.264 输出的 eAVEncH264VProfile_Main（High 被拒绝时回退）。</summary>
    public const uint H264ProfileMain = 77;

    private readonly MfNative.IMFActivate? _activate;
    private readonly MfNative.IMFTransform _mft;
    private readonly MfNative.ICodecAPI? _codecApi;
    private readonly bool _async;
    private readonly IntPtr _eventGenerator;
    private readonly Thread? _eventThread;
    private readonly Action<byte[], long> _onOutput;
    private readonly object _outputLock = new();
    private readonly object _codecApiLock = new();
    private readonly byte[] _nv12Buffer;
    private readonly int _faultThreshold;
    private bool _mftProvidesSamples;
    private MfNative.IMFSample? _reusableOutSample;
    private byte[]? _sequenceHeader;
    private int _needInput;
    private int _callsWithoutOutput;
    private int _consecutiveErrors;
    private volatile int _bitrateMbps;
    private DateTime _lastKeyFrameRequest = DateTime.MinValue;
    private volatile bool _disposed;

    /// <summary>MFT 的友好名称（如“NVIDIA HEVC Encoder MFT”），诊断用。</summary>
    public string Name { get; }
    public int Width { get; }
    public int Height { get; }

    /// <summary>当前码率（Mbps）：创建时的码率，或最近一次 <see cref="TrySetBitrate"/> 成功设置的码率。</summary>
    public int BitrateMbps => _bitrateMbps;

    /// <summary>持续出错或长时间没有输出；调用方应重建编码器。</summary>
    public bool IsFaulted { get; private set; }

    public byte[] Nv12Buffer => _nv12Buffer;

    /// <summary>本编码器的格式。</summary>
    public VideoCodec Codec { get; }

    /// <summary>软件编码器（Microsoft H.264 编码器，见 <see cref="TryCreateSoftware"/>）。</summary>
    public bool IsSoftware { get; }

    /// <summary>编码帧率（创建时给出；软件编码由调用方限制在 30fps 以内）。</summary>
    public int Fps { get; }

    /// <summary>如“H.265 硬件编码”或“H.264 软件编码（CPU 占用较高）”。</summary>
    public string Description => VideoCodecs.EncoderDescriptionOf(Codec, IsSoftware);

    /// <summary>软件编码器的名称（诊断用）。</summary>
    public const string SoftwareEncoderName = "Microsoft H264 Encoder MFT";

    /// <summary>枚举本机指定格式（默认 H.265）的硬件编码器 MFT（不激活），返回友好名称；没有时为空。不抛异常。</summary>
    public static IReadOnlyList<string> EnumerateHardwareEncoders(VideoCodec codec = VideoCodec.Hevc)
    {
        var names = new List<string>();
        try
        {
            MfNative.EnsureInitialized();
            foreach (var activate in MfNative.EnumerateActivates(Category, EnumFlags, InputSubtype, OutputSubtypeOf(codec)))
            {
                names.Add(MfNative.GetString(activate, MfNative.MFT_FRIENDLY_NAME_Attribute) ?? Tr($"{VideoCodecs.DisplayName(codec)} 硬件编码器", $"{VideoCodecs.DisplayName(codec)} hardware encoder"));
                Marshal.ReleaseComObject(activate);
            }
        }
        catch
        {
        }
        return names;
    }

    /// <summary>创建指定格式（默认 H.265）的硬件编码器（按枚举顺序逐个尝试）；没有硬件编码器或都配置失败时返回 null。</summary>
    public static MfVideoEncoder? TryCreate(
        int width, int height, int fps, int bitrateMbps, Action<byte[], long> onOutput, VideoCodec codec = VideoCodec.Hevc)
    {
        MfNative.EnsureInitialized();
        return MfNative.EnumerateAndActivate(
            Category, EnumFlags, InputSubtype, OutputSubtypeOf(codec),
            (activate, mft) => new MfVideoEncoder(activate, mft, width, height, fps, bitrateMbps, onOutput, codec, software: false));
    }

    /// <summary>
    /// 创建 H.264 软件编码器（系统自带的 Microsoft H.264 编码器，同步 MFT、NV12 输入）；不可用或配置失败时返回 null。
    /// 只在没有可用的 H.264 硬件编码器时使用；帧率与尺寸由调用方按 <see cref="VideoCodecs.SoftwareFps"/> / <see cref="VideoCodecs.SoftwareSize"/> 限制。
    /// </summary>
    public static MfVideoEncoder? TryCreateSoftware(int width, int height, int fps, int bitrateMbps, Action<byte[], long> onOutput)
    {
        try
        {
            MfNative.EnsureInitialized();
            var clsid = MfNative.CLSID_MSH264EncoderMFT;
            var iid = typeof(MfNative.IMFTransform).GUID;
            if (MfNative.CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr pMft) < 0 || pMft == IntPtr.Zero) return null;
            var mft = (MfNative.IMFTransform)Marshal.GetObjectForIUnknown(pMft);
            Marshal.Release(pMft);
            try
            {
                return new MfVideoEncoder(null, mft, width, height, fps, bitrateMbps, onOutput, VideoCodec.H264, software: true);
            }
            catch
            {
                Marshal.ReleaseComObject(mft);
                return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private MfVideoEncoder(
        MfNative.IMFActivate? activate,
        MfNative.IMFTransform mft,
        int width,
        int height,
        int fps,
        int bitrateMbps,
        Action<byte[], long> onOutput,
        VideoCodec codec,
        bool software)
    {
        Codec = codec;
        IsSoftware = software;
        Fps = Math.Max(1, fps);
        _activate = activate;
        _mft = mft;
        _onOutput = onOutput;
        Width = width & ~1;
        Height = height & ~1;
        _bitrateMbps = Math.Max(1, bitrateMbps);
        _nv12Buffer = new byte[Width * Height * 3 / 2];
        _faultThreshold = Math.Max(30, fps * 3);
        Name = software
            ? SoftwareEncoderName
            : (activate is not null ? MfNative.GetString(activate, MfNative.MFT_FRIENDLY_NAME_Attribute) : null) ?? VideoCodecs.DisplayName(codec);

        MfNative.IMFAttributes? attrs = null;
        try { _mft.GetAttributes(out attrs); } catch { }
        if (attrs is not null)
        {
            if (MfNative.GetUInt32(attrs, MfNative.MF_TRANSFORM_ASYNC, 0) != 0)
            {
                var unlock = MfNative.MF_TRANSFORM_ASYNC_UNLOCK;
                attrs.SetUINT32(ref unlock, 1);
                _async = true;
            }
            MfNative.TrySetUInt32(attrs, MfNative.MF_LOW_LATENCY, 1);
        }

        _codecApi = _mft as MfNative.ICodecAPI;
        if (_codecApi is not null)
        {
            var vtTrue = MfNative.PROPVARIANT.Bool(true);
            var zeroU32 = MfNative.PROPVARIANT.UInt32(0);
            var lowLat = MfNative.CODECAPI_AVLowLatencyMode;
            var bCount = MfNative.CODECAPI_AVEncMPVDefaultBPictureCount;
            _codecApi.SetValue(ref lowLat, ref vtTrue);
            _codecApi.SetValue(ref bCount, ref zeroU32);
        }

        MfNative.MFCreateMediaType(out var outType);
        SetGuid(outType, MfNative.MF_MT_MAJOR_TYPE, MfNative.MFMediaType_Video);
        SetGuid(outType, MfNative.MF_MT_SUBTYPE, OutputSubtypeOf(codec));
        SetU32(outType, MfNative.MF_MT_AVG_BITRATE, ToBitsPerSecond(_bitrateMbps));
        SetU32(outType, MfNative.MF_MT_INTERLACE_MODE, 2); // Progressive
        SetU64(outType, MfNative.MF_MT_FRAME_SIZE, (ulong)MfNative.Pack2UInt32((uint)Width, (uint)Height));
        SetU64(outType, MfNative.MF_MT_FRAME_RATE, (ulong)MfNative.Pack2UInt32((uint)fps, 1));
        SetU64(outType, MfNative.MF_MT_PIXEL_ASPECT_RATIO, (ulong)MfNative.Pack2UInt32(1, 1));
        if (codec == VideoCodec.H264)
        {
            // 先试 High，驱动不接受再退到 Main
            SetU32(outType, MfNative.MF_MT_MPEG2_PROFILE, H264ProfileHigh);
            int hrOut = _mft.SetOutputType(0, outType, 0);
            if (hrOut < 0)
            {
                SetU32(outType, MfNative.MF_MT_MPEG2_PROFILE, H264ProfileMain);
                hrOut = _mft.SetOutputType(0, outType, 0);
            }
            Marshal.ThrowExceptionForHR(hrOut);
        }
        else
        {
            SetU32(outType, MfNative.MF_MT_MPEG2_PROFILE, 1); // eAVEncH265VProfile_Main_420_8
            Marshal.ThrowExceptionForHR(_mft.SetOutputType(0, outType, 0));
        }

        MfNative.MFCreateMediaType(out var inType);
        SetGuid(inType, MfNative.MF_MT_MAJOR_TYPE, MfNative.MFMediaType_Video);
        SetGuid(inType, MfNative.MF_MT_SUBTYPE, InputSubtype);
        SetU32(inType, MfNative.MF_MT_INTERLACE_MODE, 2);
        SetU64(inType, MfNative.MF_MT_FRAME_SIZE, (ulong)MfNative.Pack2UInt32((uint)Width, (uint)Height));
        SetU64(inType, MfNative.MF_MT_FRAME_RATE, (ulong)MfNative.Pack2UInt32((uint)fps, 1));
        SetU64(inType, MfNative.MF_MT_PIXEL_ASPECT_RATIO, (ulong)MfNative.Pack2UInt32(1, 1));
        Marshal.ThrowExceptionForHR(_mft.SetInputType(0, inType, 0));

        AllocateOutputSample();

        if (_async)
        {
            IntPtr unk = Marshal.GetIUnknownForObject(_mft);
            try
            {
                Marshal.ThrowExceptionForHR(MfNative.QueryInterface(unk, MfNative.IID_IMFMediaEventGenerator, out _eventGenerator));
            }
            finally
            {
                Marshal.Release(unk);
            }
        }

        Marshal.ThrowExceptionForHR(_mft.ProcessMessage(MfNative.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero));
        Marshal.ThrowExceptionForHR(_mft.ProcessMessage(MfNative.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero));

        if (_async)
        {
            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "MF encoder events" };
            _eventThread.Start();
        }
    }

    /// <summary>Mbps → bps（MF_MT_AVG_BITRATE / CODECAPI_AVEncCommon*BitRate 的单位），不溢出 UINT32。</summary>
    public static uint ToBitsPerSecond(int mbps) => (uint)Math.Clamp((long)mbps * 1_000_000, 1, uint.MaxValue);

    private void AllocateOutputSample()
    {
        _mft.GetOutputStreamInfo(0, out var streamInfo);
        _mftProvidesSamples = (streamInfo.dwFlags & MfNative.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;
        if (_mftProvidesSamples)
        {
            _reusableOutSample = null;
            return;
        }
        MfNative.MFCreateSample(out var sample);
        uint bufSize = Math.Max(streamInfo.cbSize, (uint)(Width * Height));
        MfNative.MFCreateMemoryBuffer(bufSize, out var buf);
        sample.AddBuffer(buf);
        _reusableOutSample = sample;
    }

    /// <summary>
    /// 运行中改码率（不重建编码器、不断开观众）：经 ICodecAPI 设置 CODECAPI_AVEncCommonMeanBitRate，编码器支持时同时设置
    /// CODECAPI_AVEncCommonMaxBitRate（与 Unix 的 -maxrate 一致，取同一值）。设置前用 IsSupported / IsModifiable 确认；
    /// 调高时先抬上限再设均值，调低时先设均值再降上限，避免均值超过上限被拒。
    /// 编码器不支持运行中修改或设置失败时返回 false（调用方应按新码率重建编码器）。成功后调用方应强制关键帧。
    /// </summary>
    public bool TrySetBitrate(int mbps)
    {
        if (_disposed || IsFaulted || _codecApi is null || mbps <= 0) return false;
        lock (_codecApiLock)
        {
            try
            {
                var mean = MfNative.CODECAPI_AVEncCommonMeanBitRate;
                var max = MfNative.CODECAPI_AVEncCommonMaxBitRate;
                if (_codecApi.IsSupported(ref mean) != MfNative.S_OK) return false;
                bool maxSettable = _codecApi.IsSupported(ref max) == MfNative.S_OK;

                // 部分 GPU 驱动的 ICodecAPI.IsModifiable 返回 S_FALSE/E_NOTIMPL，但直接 SetValue 实际生效；
                // 直接尝试 SetValue 并以 HRESULT 判断是否支持动态改码率，避免无谓触发重建编码器导致卡顿。
                var value = MfNative.PROPVARIANT.UInt32(ToBitsPerSecond(mbps));
                bool raising = mbps > _bitrateMbps;
                if (raising && maxSettable) _codecApi.SetValue(ref max, ref value);
                if (_codecApi.SetValue(ref mean, ref value) < 0) return false;
                if (!raising && maxSettable) _codecApi.SetValue(ref max, ref value);
                _bitrateMbps = mbps;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 强制下一帧为关键帧（CODECAPI_AVEncVideoForceKeyFrame）。<paramref name="force"/> 为 false 时 200ms 内的重复请求合并为一次。
    /// </summary>
    public void RequestKeyFrame(bool force = false)
    {
        if (_disposed || _codecApi is null) return;
        lock (_codecApiLock)
        {
            var now = DateTime.UtcNow;
            if (!force && (now - _lastKeyFrameRequest).TotalMilliseconds < 200) return;
            _lastKeyFrameRequest = now;

            var forceKey = MfNative.CODECAPI_AVEncVideoForceKeyFrame;
            var val = MfNative.PROPVARIANT.UInt32(1);
            try { _codecApi.SetValue(ref forceKey, ref val); } catch { }
        }
    }

    /// <summary>编码 <see cref="Nv12Buffer"/> 里的当前画面。输出经构造时的回调送出（异步编码器在事件线程上回调）。</summary>
    public void EncodeNv12(long ptsHns, long durationHns)
    {
        if (_disposed || IsFaulted) return;

        if (Interlocked.Increment(ref _callsWithoutOutput) > _faultThreshold)
        {
            IsFaulted = true;
            return;
        }

        if (_async)
        {
            // 编码器还没要输入：丢掉这一帧，不阻塞采集
            if (Interlocked.Decrement(ref _needInput) < 0)
            {
                Interlocked.Increment(ref _needInput);
                return;
            }
        }

        MfNative.MFCreateSample(out var inSample);
        MfNative.MFCreateMemoryBuffer((uint)_nv12Buffer.Length, out var inBuf);
        int hrIn;
        try
        {
            inBuf.Lock(out IntPtr pDst, out _, out _);
            Marshal.Copy(_nv12Buffer, 0, pDst, _nv12Buffer.Length);
            inBuf.Unlock();
            inBuf.SetCurrentLength((uint)_nv12Buffer.Length);
            inSample.AddBuffer(inBuf);
            inSample.SetSampleTime(ptsHns);
            inSample.SetSampleDuration(durationHns);
            hrIn = _mft.ProcessInput(0, inSample, 0);
        }
        finally
        {
            Marshal.ReleaseComObject(inBuf);
            Marshal.ReleaseComObject(inSample);
        }

        if (hrIn < 0 && hrIn != MfNative.MF_E_NOTACCEPTING)
        {
            if (++_consecutiveErrors > 10) IsFaulted = true;
            return;
        }
        _consecutiveErrors = 0;

        if (!_async)
        {
            lock (_outputLock)
            {
                for (int i = 0; i < 8; i++)
                {
                    int hr = PullOutput();
                    if (hr == MfNative.MF_E_TRANSFORM_STREAM_CHANGE) continue;
                    if (hr < 0) break;
                }
            }
        }
    }

    private void EventLoop()
    {
        while (!_disposed)
        {
            if (MfNative.GetEvent(_eventGenerator, 0, out uint type, out _) < 0) break;
            if (type == MfNative.METransformNeedInput)
            {
                Interlocked.Increment(ref _needInput);
            }
            else if (type == MfNative.METransformHaveOutput)
            {
                lock (_outputLock)
                {
                    if (_disposed) break;
                    if (PullOutput() == MfNative.MF_E_TRANSFORM_STREAM_CHANGE)
                    {
                        PullOutput();
                    }
                }
            }
        }
    }

    private int PullOutput()
    {
        var outBufData = new MfNative.MFT_OUTPUT_DATA_BUFFER
        {
            dwStreamID = 0,
            pSample = _mftProvidesSamples || _reusableOutSample is null ? IntPtr.Zero : Marshal.GetIUnknownForObject(_reusableOutSample)
        };

        try
        {
            int hr = _mft.ProcessOutput(0, 1, ref outBufData, out _);
            if (hr == MfNative.MF_E_TRANSFORM_STREAM_CHANGE)
            {
                if (_mft.GetOutputAvailableType(0, 0, out var newType) >= 0)
                {
                    _mft.SetOutputType(0, newType, 0);
                }
                AllocateOutputSample();
                _sequenceHeader = null;
                return hr;
            }
            if (hr < 0) return hr;
            if (outBufData.pSample == IntPtr.Zero) return MfNative.MF_E_TRANSFORM_NEED_MORE_INPUT;

            var bytes = MfNative.CopySampleBytes(outBufData.pSample);
            if (bytes.Length == 0) return 0;

            long pts = MfNative.SampleTime(outBufData.pSample);
            bool keyFrame = MfNative.AttrGetUInt32(outBufData.pSample, MfNative.MFSampleExtension_CleanPoint, 0) != 0;
            Interlocked.Exchange(ref _callsWithoutOutput, 0);

            // 个别硬件编码器只把参数集放在媒体类型里：补到关键帧前面，观看端才能从这一帧开始解码
            if (keyFrame && !VideoCodecs.ContainsParameterSets(Codec, bytes))
            {
                _sequenceHeader ??= ReadSequenceHeader();
                if (_sequenceHeader is { Length: > 0 } header)
                {
                    var merged = new byte[header.Length + bytes.Length];
                    Buffer.BlockCopy(header, 0, merged, 0, header.Length);
                    Buffer.BlockCopy(bytes, 0, merged, header.Length, bytes.Length);
                    bytes = merged;
                }
            }

            try { _onOutput(bytes, pts); } catch { }
            return 0;
        }
        finally
        {
            if (outBufData.pSample != IntPtr.Zero) Marshal.Release(outBufData.pSample);
            if (outBufData.pEvents != IntPtr.Zero) Marshal.Release(outBufData.pEvents);
        }
    }

    private byte[] ReadSequenceHeader()
    {
        try
        {
            _mft.GetOutputCurrentType(0, out var current);
            var blob = MfNative.GetBlob(current, MfNative.MF_MT_MPEG_SEQUENCE_HEADER);
            return blob is not null && VideoCodecs.StartsWithStartCode(blob) ? blob : [];
        }
        catch
        {
            return [];
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _mft.ProcessMessage(MfNative.MFT_MESSAGE_NOTIFY_END_OF_STREAM, IntPtr.Zero); } catch { }

        bool eventThreadExited = true;
        if (_async)
        {
            try { _mft.ProcessMessage(MfNative.MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero); } catch { }
            // 关闭 MFT 让阻塞中的 GetEvent 返回
            IntPtr unk = Marshal.GetIUnknownForObject(_mft);
            try
            {
                if (MfNative.QueryInterface(unk, MfNative.IID_IMFShutdown, out var shutdown) >= 0)
                {
                    MfNative.Shutdown(shutdown);
                    Marshal.Release(shutdown);
                }
            }
            catch
            {
            }
            finally
            {
                Marshal.Release(unk);
            }
            eventThreadExited = _eventThread?.Join(1000) ?? true;
        }

        lock (_outputLock)
        {
            lock (_codecApiLock)
            {
                try { _activate?.ShutdownObject(); } catch { }
                if (_eventGenerator != IntPtr.Zero && eventThreadExited) Marshal.Release(_eventGenerator);
                Marshal.ReleaseComObject(_mft);
            }
        }
    }

    internal static void SetGuid(MfNative.IMFMediaType mt, Guid k, Guid v) => mt.SetGUID(ref k, ref v);
    internal static void SetU32(MfNative.IMFMediaType mt, Guid k, uint v) => mt.SetUINT32(ref k, v);
    internal static void SetU64(MfNative.IMFMediaType mt, Guid k, ulong v) => mt.SetUINT64(ref k, v);
    internal static Guid GetGuid(MfNative.IMFMediaType mt, Guid k) { mt.GetGUID(ref k, out var v); return v; }
    internal static ulong GetU64(MfNative.IMFMediaType mt, Guid k) { mt.GetUINT64(ref k, out var v); return v; }
}

/// <summary>解码出的 NV12 画面的接收方（<see cref="EmbeddedD3D11Renderer"/>）：硬件解码给显存纹理，H.264 软件解码给内存帧。</summary>
public interface IVideoFrameSink
{
    /// <summary>
    /// 呈现一帧：<paramref name="texture"/>（ID3D11Texture2D，NV12，可能是纹理数组）的第 <paramref name="subresource"/> 个子资源，
    /// 显示区域为左上角 <paramref name="width"/> × <paramref name="height"/>。引用归解码器所有，只在调用期间有效。
    /// </summary>
    void PresentNv12Texture(IntPtr texture, uint subresource, int width, int height);

    /// <summary>
    /// 呈现软件解码的内存 NV12 帧：Y 平面 <paramref name="planeHeight"/> 行（含对齐填充）、行距 <paramref name="stride"/>，UV 平面紧随其后、行距相同；
    /// 显示区域为左上角 <paramref name="width"/> × <paramref name="height"/>。<paramref name="data"/> 只在调用期间有效。
    /// </summary>
    void PresentNv12Frame(IntPtr data, int stride, int planeHeight, int width, int height);
}

/// <summary>
/// Media Foundation H.265 / H.264 解码器，两种模式：
/// <list type="bullet">
///   <item>D3D11（DXVA）硬件解码（<see cref="Create"/>）：解码器 MFT 接受渲染端的 D3D11 设备，解出的画面留在显存，直接交给 <see cref="IVideoFrameSink.PresentNv12Texture"/>；
///   MFT 不接受 D3D11 设备时创建失败，输出样本不是显存纹理时不呈现（观看端按“没有输出”判定故障）。
///   显卡是否真有解码配置由调用方另行检查（<see cref="WindowsMediaCapabilities.DeviceSupportsDecoderProfile"/>）。</item>
///   <item>H.264 软件解码（<see cref="CreateSoftware"/>）：不设 D3D 管理器，系统自带的 Microsoft H.264 解码器输出内存 NV12，
///   交给 <see cref="IVideoFrameSink.PresentNv12Frame"/>。只在硬件解码不可用时使用。</item>
/// </list>
/// </summary>
public sealed class MfVideoDecoder : IDisposable
{
    private readonly MfNative.IMFActivate? _activate;
    private readonly MfNative.IMFTransform _mft;
    private IntPtr _deviceManager;
    private int _frameW;
    private int _frameH;
    private int _stride;
    private bool _mftProvidesSamples;
    private MfNative.IMFSample? _outSample;
    private bool _disposed;

    /// <summary>已经实际输出过显存纹理。</summary>
    public bool IsHardwareOutput { get; private set; }

    /// <summary>软件解码模式（见 <see cref="CreateSoftware"/>）。</summary>
    public bool IsSoftware { get; }

    public int RequestedWidth { get; }
    public int RequestedHeight { get; }
    public int DisplayWidth { get; private set; }
    public int DisplayHeight { get; private set; }

    /// <summary>
    /// 创建 H.265 D3D11 硬件解码器。先枚举系统的 HEVC 解码器 MFT，枚举不到再直接创建 Microsoft H.265 解码器；
    /// 都不可用或不接受 D3D11 设备时抛 <see cref="NotSupportedException"/>。
    /// </summary>
    public static MfVideoDecoder Create(int width, int height, IntPtr d3dDevice, VideoCodec codec = VideoCodec.Hevc)
    {
        if (d3dDevice == IntPtr.Zero)
        {
            throw new NotSupportedException(Tr("没有可用于硬件解码的 D3D11 设备。", "No D3D11 device is available for hardware decoding."));
        }
        MfNative.EnsureInitialized();
        var viaEnum = MfNative.EnumerateAndActivate(
            MfNative.MFT_CATEGORY_VIDEO_DECODER,
            MfNative.MFT_ENUM_FLAG_SYNCMFT | MfNative.MFT_ENUM_FLAG_LOCALMFT | MfNative.MFT_ENUM_FLAG_SORTANDFILTER,
            MfVideoEncoder.OutputSubtypeOf(codec), MfNative.MFVideoFormat_NV12,
            (activate, mft) => new MfVideoDecoder(activate, mft, width, height, d3dDevice, codec, software: false));
        if (viaEnum is not null) return viaEnum;

        var clsid = codec == VideoCodec.H264 ? MfNative.CLSID_CMSH264DecoderMFT : MfNative.CLSID_MSH265DecoderMFT;
        var iid = typeof(MfNative.IMFTransform).GUID;
        int hr = MfNative.CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr pMft);
        if (hr < 0)
        {
            throw new NotSupportedException(Tr($"系统没有可用的 {VideoCodecs.DisplayName(codec)} 解码组件。", $"The system has no usable {VideoCodecs.DisplayName(codec)} decoder."));
        }
        var transform = (MfNative.IMFTransform)Marshal.GetObjectForIUnknown(pMft);
        Marshal.Release(pMft);
        try
        {
            return new MfVideoDecoder(null, transform, width, height, d3dDevice, codec, software: false);
        }
        catch
        {
            Marshal.ReleaseComObject(transform);
            throw;
        }
    }

    /// <summary>
    /// 创建 H.264 软件解码器（系统自带的 Microsoft H.264 解码器，不设 D3D 管理器，输出内存 NV12）。
    /// 只支持 H.264（H.265 没有软件回退）；不可用时抛 <see cref="NotSupportedException"/>。
    /// </summary>
    public static MfVideoDecoder CreateSoftware(int width, int height, VideoCodec codec = VideoCodec.H264)
    {
        if (codec != VideoCodecs.SoftwareCodec)
        {
            throw new NotSupportedException(Tr($"{VideoCodecs.DisplayName(codec)} 没有软件解码。", $"{VideoCodecs.DisplayName(codec)} has no software decoder."));
        }
        MfNative.EnsureInitialized();
        var clsid = MfNative.CLSID_CMSH264DecoderMFT;
        var iid = typeof(MfNative.IMFTransform).GUID;
        if (MfNative.CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr pMft) < 0 || pMft == IntPtr.Zero)
        {
            throw new NotSupportedException(Tr("系统没有可用的 H.264 解码组件。", "The system has no usable H.264 decoder."));
        }
        var transform = (MfNative.IMFTransform)Marshal.GetObjectForIUnknown(pMft);
        Marshal.Release(pMft);
        try
        {
            return new MfVideoDecoder(null, transform, width, height, IntPtr.Zero, codec, software: true);
        }
        catch
        {
            Marshal.ReleaseComObject(transform);
            throw;
        }
    }

    /// <summary>能否创建 H.264 软件解码器（实际创建一个 1920×1080 的解码器再释放）。不抛异常。</summary>
    public static bool ProbeSoftware(VideoCodec codec = VideoCodec.H264)
    {
        try
        {
            using var probe = CreateSoftware(1920, 1080, codec);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>能否用这块 D3D11 设备创建 H.265 硬件解码器（实际创建一个 1920×1080 的解码器再释放）。</summary>
    public static bool ProbeD3D11(IntPtr d3dDevice, VideoCodec codec = VideoCodec.Hevc) => ProbeD3D11Error(d3dDevice, codec) is null;

    /// <summary>同 <see cref="ProbeD3D11"/>，返回失败原因（异常类型与说明；可用时为 null，诊断日志用）。</summary>
    public static string? ProbeD3D11Error(IntPtr d3dDevice, VideoCodec codec = VideoCodec.Hevc)
    {
        if (d3dDevice == IntPtr.Zero) return Tr("没有 D3D11 设备", "No D3D11 device");
        try
        {
            using var probe = Create(1920, 1080, d3dDevice, codec);
            return null;
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name} {ex.Message}";
        }
    }

    private MfVideoDecoder(
        MfNative.IMFActivate? activate,
        MfNative.IMFTransform mft,
        int width,
        int height,
        IntPtr d3dDevice,
        VideoCodec codec,
        bool software)
    {
        _activate = activate;
        _mft = mft;
        IsSoftware = software;
        RequestedWidth = width;
        RequestedHeight = height;
        DisplayWidth = width;
        DisplayHeight = height;
        _frameW = width;
        _frameH = height;

        try
        {
            MfNative.IMFAttributes? attrs = null;
            try { _mft.GetAttributes(out attrs); } catch { }
            if (!software && (attrs is null || MfNative.GetUInt32(attrs, MfNative.MF_SA_D3D11_AWARE, 0) == 0))
            {
                throw new NotSupportedException(Tr("解码器不支持 D3D11 硬件加速。", "The decoder does not support D3D11 hardware acceleration."));
            }
            if (attrs is not null) MfNative.TrySetUInt32(attrs, MfNative.MF_LOW_LATENCY, 1);

            if (_mft is MfNative.ICodecAPI codecApi)
            {
                var vtTrue = MfNative.PROPVARIANT.Bool(true);
                var lowLat = MfNative.CODECAPI_AVLowLatencyMode;
                try { codecApi.SetValue(ref lowLat, ref vtTrue); } catch { }
            }

            // 软件模式不设 D3D 管理器：解码器输出内存 NV12
            if (!software)
            {
                if (MfNative.MFCreateDXGIDeviceManager(out uint token, out IntPtr manager) < 0)
                {
                    throw new NotSupportedException(Tr("无法创建 DXGI 设备管理器。", "Could not create the DXGI device manager."));
                }
                if (MfNative.DeviceManagerReset(manager, d3dDevice, token) < 0 ||
                    _mft.ProcessMessage(MfNative.MFT_MESSAGE_SET_D3D_MANAGER, manager) < 0)
                {
                    Marshal.Release(manager);
                    throw new NotSupportedException(Tr("解码器不接受 D3D11 设备。", "The decoder rejected the D3D11 device."));
                }
                _deviceManager = manager;
            }

            MfNative.MFCreateMediaType(out var inType);
            MfVideoEncoder.SetGuid(inType, MfNative.MF_MT_MAJOR_TYPE, MfNative.MFMediaType_Video);
            MfVideoEncoder.SetGuid(inType, MfNative.MF_MT_SUBTYPE, MfVideoEncoder.OutputSubtypeOf(codec));
            MfVideoEncoder.SetU32(inType, MfNative.MF_MT_INTERLACE_MODE, 2);
            MfVideoEncoder.SetU64(inType, MfNative.MF_MT_FRAME_SIZE, (ulong)MfNative.Pack2UInt32((uint)width, (uint)height));
            Marshal.ThrowExceptionForHR(_mft.SetInputType(0, inType, 0));

            if (!SelectNv12Output())
            {
                throw new NotSupportedException(Tr("解码器不支持 NV12 输出。", "The decoder does not support NV12 output."));
            }

            _mft.ProcessMessage(MfNative.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
            _mft.ProcessMessage(MfNative.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
        }
        catch
        {
            if (_deviceManager != IntPtr.Zero)
            {
                try { _mft.ProcessMessage(MfNative.MFT_MESSAGE_SET_D3D_MANAGER, IntPtr.Zero); } catch { }
                Marshal.Release(_deviceManager);
                _deviceManager = IntPtr.Zero;
            }
            throw;
        }
    }

    private bool SelectNv12Output()
    {
        for (uint i = 0; ; i++)
        {
            if (_mft.GetOutputAvailableType(0, i, out var avail) < 0) return false;
            if (MfVideoEncoder.GetGuid(avail, MfNative.MF_MT_SUBTYPE) != MfNative.MFVideoFormat_NV12) continue;
            if (_mft.SetOutputType(0, avail, 0) < 0) return false;

            try
            {
                ulong fs = MfVideoEncoder.GetU64(avail, MfNative.MF_MT_FRAME_SIZE);
                _frameW = (int)(fs >> 32);
                _frameH = (int)(fs & 0xFFFFFFFF);
            }
            catch
            {
            }

            // 编码尺寸按 16 对齐（1080 → 1088），真正的画面区域在 display aperture 里
            var aperture = MfNative.GetBlob(avail, MfNative.MF_MT_MINIMUM_DISPLAY_APERTURE);
            int apW = 0, apH = 0;
            if (aperture is { Length: >= 16 })
            {
                apW = BitConverter.ToInt32(aperture, 8);
                apH = BitConverter.ToInt32(aperture, 12);
            }
            DisplayWidth = apW > 0 && apW <= _frameW ? apW : Math.Min(RequestedWidth, _frameW);
            DisplayHeight = apH > 0 && apH <= _frameH ? apH : Math.Min(RequestedHeight, _frameH);
            DisplayWidth &= ~1;
            DisplayHeight &= ~1;

            // 内存帧的行距（MF_MT_DEFAULT_STRIDE，缺省为编码宽度）；软件模式的输出样本按新格式重新分配
            int stride = (int)MfNative.GetUInt32(avail, MfNative.MF_MT_DEFAULT_STRIDE, 0);
            _stride = stride > 0 && stride >= _frameW ? stride : _frameW;
            if (IsSoftware) AllocateOutputSample();
            return true;
        }
    }

    /// <summary>软件模式：解码器不自带输出样本时分配一个内存样本（大小取输出流信息与 NV12 帧大小的较大者）。</summary>
    private void AllocateOutputSample()
    {
        if (_outSample is not null)
        {
            Marshal.ReleaseComObject(_outSample);
            _outSample = null;
        }
        _mft.GetOutputStreamInfo(0, out var info);
        _mftProvidesSamples = (info.dwFlags & MfNative.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;
        if (_mftProvidesSamples) return;
        uint size = Math.Max(info.cbSize, (uint)(_stride * _frameH * 3 / 2));
        MfNative.MFCreateSample(out var sample);
        MfNative.MFCreateMemoryBuffer(size, out var buffer);
        sample.AddBuffer(buffer);
        Marshal.ReleaseComObject(buffer);
        _outSample = sample;
    }

    /// <summary>送入一帧码流，把解出的画面交给 sink，返回本次呈现的帧数。</summary>
    public int Decode(byte[] annexB, long ptsHns, IVideoFrameSink sink)
    {
        if (_disposed) return 0;

        MfNative.MFCreateSample(out var inSample);
        MfNative.MFCreateMemoryBuffer((uint)annexB.Length, out var inBuf);
        int hrIn;
        try
        {
            inBuf.Lock(out IntPtr pDst, out _, out _);
            Marshal.Copy(annexB, 0, pDst, annexB.Length);
            inBuf.Unlock();
            inBuf.SetCurrentLength((uint)annexB.Length);
            inSample.AddBuffer(inBuf);
            inSample.SetSampleTime(ptsHns);

            hrIn = _mft.ProcessInput(0, inSample, 0);
            int presented = 0;
            if (hrIn == MfNative.MF_E_NOTACCEPTING)
            {
                // 解码器积压了输出：先取走再重送
                presented += DrainOutputs(sink);
                hrIn = _mft.ProcessInput(0, inSample, 0);
            }
            if (hrIn < 0) return presented;
            return presented + DrainOutputs(sink);
        }
        finally
        {
            Marshal.ReleaseComObject(inBuf);
            Marshal.ReleaseComObject(inSample);
        }
    }

    /// <summary>
    /// 取走解码器的输出。D3D11 模式下输出样本由解码器从自己的显存样本池提供（pSample 传空）；
    /// 软件模式下解码器不自带样本时传入内存样本（引用计数由下面的 Release 抵消 GetIUnknownForObject 的 AddRef）；
    /// 每输出一帧换一个新样本：Microsoft H.264 解码器不接受再次传入已写过的样本（ProcessOutput 返回 E_FAIL）。
    /// </summary>
    private int DrainOutputs(IVideoFrameSink sink)
    {
        int presented = 0;
        for (int i = 0; i < 8; i++)
        {
            bool callerSample = IsSoftware && !_mftProvidesSamples;
            if (callerSample && _outSample is null) AllocateOutputSample();
            var outBufData = new MfNative.MFT_OUTPUT_DATA_BUFFER
            {
                dwStreamID = 0,
                pSample = callerSample && _outSample is not null ? Marshal.GetIUnknownForObject(_outSample) : IntPtr.Zero
            };
            try
            {
                int hr = _mft.ProcessOutput(0, 1, ref outBufData, out _);
                if (hr == MfNative.MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    if (!SelectNv12Output()) break;
                    continue;
                }
                if (hr < 0 || outBufData.pSample == IntPtr.Zero) break;
                if (PresentSample(outBufData.pSample, sink)) presented++;
                if (callerSample && _outSample is not null)
                {
                    // 这个样本已写入一帧：下次换新的
                    Marshal.ReleaseComObject(_outSample);
                    _outSample = null;
                }
            }
            finally
            {
                if (outBufData.pSample != IntPtr.Zero) Marshal.Release(outBufData.pSample);
                if (outBufData.pEvents != IntPtr.Zero) Marshal.Release(outBufData.pEvents);
            }
        }
        return presented;
    }

    /// <summary>软件模式：锁住内存样本，把 NV12 帧交给 sink。数据不足一帧时不呈现。</summary>
    private bool PresentMemorySample(IntPtr sample, IVideoFrameSink sink)
    {
        IntPtr buffer = MfNative.SampleContiguousBuffer(sample);
        if (buffer == IntPtr.Zero) return false;
        try
        {
            if (MfNative.BufferLock(buffer, out var data, out uint length) < 0) return false;
            try
            {
                if (length < (long)_stride * _frameH * 3 / 2) return false;
                sink.PresentNv12Frame(data, _stride, _frameH, DisplayWidth, DisplayHeight);
                return true;
            }
            finally
            {
                MfNative.BufferUnlock(buffer);
            }
        }
        finally
        {
            Marshal.Release(buffer);
        }
    }

    /// <summary>硬件模式只呈现显存纹理（IMFDXGIBuffer）；其他样本说明解码器没有走硬件，丢弃。软件模式见 <see cref="PresentMemorySample"/>。</summary>
    private bool PresentSample(IntPtr sample, IVideoFrameSink sink)
    {
        if (IsSoftware) return PresentMemorySample(sample, sink);
        IntPtr buffer = MfNative.SampleBuffer(sample);
        if (buffer == IntPtr.Zero) return false;
        try
        {
            if (MfNative.QueryInterface(buffer, MfNative.IID_IMFDXGIBuffer, out var dxgiBuffer) < 0) return false;
            try
            {
                if (MfNative.DxgiBufferGetTexture(dxgiBuffer, out var texture, out uint subresource) < 0) return false;
                try
                {
                    sink.PresentNv12Texture(texture, subresource, DisplayWidth, DisplayHeight);
                    IsHardwareOutput = true;
                    return true;
                }
                finally
                {
                    Marshal.Release(texture);
                }
            }
            finally
            {
                Marshal.Release(dxgiBuffer);
            }
        }
        finally
        {
            Marshal.Release(buffer);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _mft.ProcessMessage(MfNative.MFT_MESSAGE_NOTIFY_END_OF_STREAM, IntPtr.Zero); } catch { }
        try { _activate?.ShutdownObject(); } catch { }
        Marshal.ReleaseComObject(_mft);
        if (_outSample is not null)
        {
            Marshal.ReleaseComObject(_outSample);
            _outSample = null;
        }
        if (_deviceManager != IntPtr.Zero)
        {
            Marshal.Release(_deviceManager);
            _deviceManager = IntPtr.Zero;
        }
    }
}
