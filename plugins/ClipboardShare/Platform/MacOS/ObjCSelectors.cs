// =====================================================================================
// 剪贴板用到的 Objective-C 类、选择器与 NSString / NSData 转换（只在 macOS 上创建）。
// 运行时入口与自动释放池见共用的 EasyTierExt.PluginKit.MacOS.ObjC。
// =====================================================================================

using System.Text;
using EasyTierExt.PluginKit.MacOS;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Platform.MacOS;

/// <summary>剪贴板用到的类与选择器（构造时注册，只在 macOS 上创建）。</summary>
internal sealed class ObjCSelectors
{
    /// <summary>NSBitmapImageFileTypePNG。</summary>
    public const nuint NSBitmapImageFileTypePNG = 4;

    public readonly IntPtr NSString = ObjC.RequireClass("NSString");
    public readonly IntPtr NSData = ObjC.RequireClass("NSData");
    public readonly IntPtr NSDictionary = ObjC.RequireClass("NSDictionary");
    public readonly IntPtr NSPasteboard = ObjC.RequireClass("NSPasteboard");
    public readonly IntPtr NSBitmapImageRep = ObjC.RequireClass("NSBitmapImageRep");

    public readonly IntPtr Alloc = ObjC.RegisterSelector("alloc");
    public readonly IntPtr Retain = ObjC.RegisterSelector("retain");
    public readonly IntPtr Release = ObjC.RegisterSelector("release");
    public readonly IntPtr InitWithBytesLengthEncoding = ObjC.RegisterSelector("initWithBytes:length:encoding:");
    public readonly IntPtr DataUsingEncoding = ObjC.RegisterSelector("dataUsingEncoding:");
    public readonly IntPtr Utf8String = ObjC.RegisterSelector("UTF8String");
    public readonly IntPtr DataWithBytesLength = ObjC.RegisterSelector("dataWithBytes:length:");
    public readonly IntPtr Bytes = ObjC.RegisterSelector("bytes");
    public readonly IntPtr Length = ObjC.RegisterSelector("length");
    public readonly IntPtr Count = ObjC.RegisterSelector("count");
    public readonly IntPtr ObjectAtIndex = ObjC.RegisterSelector("objectAtIndex:");
    public readonly IntPtr Dictionary = ObjC.RegisterSelector("dictionary");

    public readonly IntPtr GeneralPasteboard = ObjC.RegisterSelector("generalPasteboard");
    public readonly IntPtr ChangeCount = ObjC.RegisterSelector("changeCount");
    public readonly IntPtr Types = ObjC.RegisterSelector("types");
    public readonly IntPtr ClearContents = ObjC.RegisterSelector("clearContents");
    public readonly IntPtr StringForType = ObjC.RegisterSelector("stringForType:");
    public readonly IntPtr DataForType = ObjC.RegisterSelector("dataForType:");
    public readonly IntPtr SetStringForType = ObjC.RegisterSelector("setString:forType:");
    public readonly IntPtr SetDataForType = ObjC.RegisterSelector("setData:forType:");

    public readonly IntPtr ImageRepWithData = ObjC.RegisterSelector("imageRepWithData:");
    public readonly IntPtr RepresentationUsingTypeProperties = ObjC.RegisterSelector("representationUsingType:properties:");
    public readonly IntPtr TiffRepresentation = ObjC.RegisterSelector("TIFFRepresentation");

    /// <summary>创建 NSString（+1 引用，调用方负责 <see cref="ReleaseObject"/>）。</summary>
    public unsafe IntPtr CreateString(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        IntPtr instance = ObjC.SendPtr(NSString, Alloc);
        if (instance == IntPtr.Zero) throw new OutOfMemoryException();
        IntPtr result;
        // 空字符串也传一个有效指针
        byte dummy = 0;
        fixed (byte* p = bytes)
        {
            result = ObjC.SendPtrBytesUInt(instance, InitWithBytesLengthEncoding,
                bytes.Length > 0 ? (IntPtr)p : (IntPtr)(&dummy), (nuint)bytes.Length, ObjC.NSUTF8StringEncoding);
        }
        return result != IntPtr.Zero ? result : throw new InvalidOperationException(Tr("无法创建 NSString", "Can't create NSString"));
    }

    /// <summary>NSString 转为 .NET 字符串（nil 返回 null）。</summary>
    public string? ToManagedString(IntPtr nsString)
    {
        if (nsString == IntPtr.Zero) return null;
        IntPtr data = ObjC.SendPtrUInt(nsString, DataUsingEncoding, ObjC.NSUTF8StringEncoding);
        if (data != IntPtr.Zero) return Encoding.UTF8.GetString(ToBytes(data));
        IntPtr utf8 = ObjC.SendPtr(nsString, Utf8String);
        return utf8 == IntPtr.Zero ? null : System.Runtime.InteropServices.Marshal.PtrToStringUTF8(utf8);
    }

    /// <summary>创建 autorelease 的 NSData（只在当前自动释放池内有效）。</summary>
    public unsafe IntPtr CreateData(ReadOnlySpan<byte> bytes)
    {
        byte dummy = 0;
        fixed (byte* p = bytes)
        {
            IntPtr data = ObjC.SendPtrBytes(NSData, DataWithBytesLength, bytes.Length > 0 ? (IntPtr)p : (IntPtr)(&dummy), (nuint)bytes.Length);
            return data != IntPtr.Zero ? data : throw new OutOfMemoryException();
        }
    }

    /// <summary>复制 NSData 的内容（nil 返回空数组）。</summary>
    public byte[] ToBytes(IntPtr nsData)
    {
        if (nsData == IntPtr.Zero) return [];
        nuint length = ObjC.SendUInt(nsData, Length);
        if (length == 0) return [];
        if (length > int.MaxValue) throw new InvalidDataException(Tr("剪贴板内容过大", "Clipboard content is too large"));
        IntPtr bytes = ObjC.SendPtr(nsData, Bytes);
        if (bytes == IntPtr.Zero) return [];
        var result = new byte[(int)length];
        System.Runtime.InteropServices.Marshal.Copy(bytes, result, 0, result.Length);
        return result;
    }

    /// <summary>NSData 的长度（nil 为 0）。</summary>
    public long DataLength(IntPtr nsData) => nsData == IntPtr.Zero ? 0 : (long)ObjC.SendUInt(nsData, Length);

    /// <summary>NSArray&lt;NSString&gt; 转为字符串列表（nil 返回空列表）。</summary>
    public IReadOnlyList<string> ToStringList(IntPtr nsArray)
    {
        if (nsArray == IntPtr.Zero) return [];
        nuint count = ObjC.SendUInt(nsArray, Count);
        var list = new List<string>((int)Math.Min(count, 256));
        for (nuint i = 0; i < count; i++)
        {
            var item = ToManagedString(ObjC.SendPtrUInt(nsArray, ObjectAtIndex, i));
            if (!string.IsNullOrEmpty(item)) list.Add(item);
        }
        return list;
    }

    public IntPtr RetainObject(IntPtr obj) => obj == IntPtr.Zero ? obj : ObjC.SendPtr(obj, Retain);

    public void ReleaseObject(IntPtr obj)
    {
        if (obj != IntPtr.Zero) ObjC.SendPtr(obj, Release);
    }
}
