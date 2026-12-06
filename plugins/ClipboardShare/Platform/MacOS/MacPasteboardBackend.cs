using ClipboardShare.Clipboard;
using EasyTierExt.PluginKit.Imaging;

using EasyTierExt.PluginKit.MacOS;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Platform.MacOS;

/// <summary>
/// macOS 实现：通用剪贴板 NSPasteboard（objc 运行时 P/Invoke）。
/// <list type="bullet">
/// <item>每 250ms 读取 changeCount（与 Windows 版的序列号兜底相同频率），变化后按类型读取：文字取 public.utf8-plain-text，
/// 图片取 public.png，没有 PNG 时取 public.tiff 用 NSBitmapImageRep 转为 PNG；</item>
/// <item>写入时 clearContents 后放入文字，或 PNG + TIFF（兼容只认 TIFF 的程序），并附带本插件的标记类型；
/// 记下写入后的 changeCount 与内容键，读回时不会再次广播；</item>
/// </list>
/// 所有访问都在同一个工作线程上进行，每次都包在自动释放池中。
/// </summary>
public sealed class MacPasteboardBackend : PollingClipboardBackend
{
    public const int DefaultPollIntervalMs = 250;
    public static string BackendDisplayName => Tr("NSPasteboard（macOS）", "NSPasteboard (macOS)");

    private readonly ClipboardChangeTracker _tracker = new();
    private ObjCSelectors? _objc;
    private IntPtr _pasteboard;
    private IntPtr _typeText;
    private IntPtr _typePng;
    private IntPtr _typeTiff;
    private IntPtr _typeMarker;
    private nint _lastChangeCount = -1;
    private nint _ownChangeCount = -1;

    public MacPasteboardBackend(int pollIntervalMs = DefaultPollIntervalMs)
        : base(new ClipboardCapabilities
        {
            BackendName = BackendDisplayName,
            CanMonitor = true,
            CanWrite = true,
            SupportsImages = true
        }, pollIntervalMs)
    {
    }

    protected override string ThreadName => "ClipboardShare.MacOS";

    protected override void Initialize()
    {
        ObjC.LoadFramework(ObjC.FoundationPath);
        ObjC.LoadFramework(ObjC.AppKitPath);
        var objc = new ObjCSelectors();
        using (AutoreleasePool.Push())
        {
            IntPtr pasteboard = ObjC.SendPtr(objc.NSPasteboard, objc.GeneralPasteboard);
            if (pasteboard == IntPtr.Zero) throw new InvalidOperationException(Tr("无法打开系统剪贴板", "Can't open the system clipboard"));
            _typeText = objc.CreateString(MacPasteboardFormats.Utf8PlainText);
            _typePng = objc.CreateString(MacPasteboardFormats.Png);
            _typeTiff = objc.CreateString(MacPasteboardFormats.Tiff);
            _typeMarker = objc.CreateString(MacPasteboardFormats.OwnMarker);
            _pasteboard = objc.RetainObject(pasteboard);
        }
        // 全部就绪后才允许读写
        _objc = objc;

        // 启动前已在剪贴板中的内容不算新的复制
        using (AutoreleasePool.Push())
        {
            _lastChangeCount = ObjC.SendInt(_pasteboard, objc.ChangeCount);
            try
            {
                var snapshot = ReadSnapshot(objc);
                _tracker.SetBaseline(snapshot.Key);
            }
            catch
            {
                // 读取失败时按空处理：之后的第一次复制照常同步
                _tracker.SetBaseline(ClipboardChangeTracker.EmptyKey);
            }
        }
        Monitoring = true;
    }

    protected override void Poll()
    {
        var objc = _objc;
        if (objc is null) return;
        using var pool = AutoreleasePool.Push();
        nint changeCount = ObjC.SendInt(_pasteboard, objc.ChangeCount);
        if (changeCount == _lastChangeCount) return;
        _lastChangeCount = changeCount;
        if (changeCount == _ownChangeCount) return; // 本插件刚写入

        var snapshot = ReadSnapshot(objc);
        if (snapshot.Kind == ClipboardFormatKind.Own) return;
        var observation = _tracker.Observe(snapshot.Key, snapshot.ImageSize, Environment.TickCount64);
        if (observation != ClipboardObservation.New) return;
        if (snapshot.Content is { } content) RaiseCopied(content);
        else if (snapshot.SkipReason is { } reason) RaiseSkipped(reason);
    }

    private sealed record Snapshot(ClipboardFormatKind Kind, string Key, ClipboardContent? Content, string? SkipReason, (int Width, int Height)? ImageSize = null);

    /// <summary>读取当前内容（调用方负责自动释放池）。</summary>
    private Snapshot ReadSnapshot(ObjCSelectors objc)
    {
        var types = objc.ToStringList(ObjC.SendPtr(_pasteboard, objc.Types));
        var choice = MacPasteboardFormats.Choose(types);
        string token = _lastChangeCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        switch (choice.Kind)
        {
            case ClipboardFormatKind.Text:
            {
                var text = ClipboardContent.NormalizeText(objc.ToManagedString(ObjC.SendPtrPtr(_pasteboard, objc.StringForType, _typeText)));
                return text is null
                    ? new Snapshot(ClipboardFormatKind.None, ClipboardChangeTracker.StateKey(ClipboardFormatKind.None, "empty-text", token), null, null)
                    : new Snapshot(ClipboardFormatKind.Text, ClipboardChangeTracker.TextKey(text), new ClipboardContent(text, null, null), null);
            }
            case ClipboardFormatKind.Image:
            {
                var png = choice.Type == MacPasteboardFormats.Png
                    ? objc.ToBytes(ObjC.SendPtrPtr(_pasteboard, objc.DataForType, _typePng))
                    : TiffToPng(objc, ObjC.SendPtrPtr(_pasteboard, objc.DataForType, _typeTiff));
                if (png.Length <= 8 || !PngCodec.IsPng(png))
                {
                    return new Snapshot(ClipboardFormatKind.None, ClipboardChangeTracker.StateKey(ClipboardFormatKind.None, "bad-image", token), null, null);
                }
                return new Snapshot(ClipboardFormatKind.Image, ClipboardChangeTracker.ImageKey(png), new ClipboardContent(null, png, null), null, PngCodec.ReadSize(png));
            }
            case ClipboardFormatKind.Files:
                return new Snapshot(choice.Kind, ClipboardChangeTracker.StateKey(choice.Kind, string.Empty, token), null, ClipboardMessages.Files);
            case ClipboardFormatKind.Own:
                return new Snapshot(choice.Kind, ClipboardChangeTracker.StateKey(choice.Kind, string.Empty, token), null, null);
            default:
                return new Snapshot(ClipboardFormatKind.None,
                    types.Count == 0 ? ClipboardChangeTracker.EmptyKey : ClipboardChangeTracker.StateKey(ClipboardFormatKind.None, string.Join('\n', types), token),
                    null, null);
        }
    }

    /// <summary>TIFF（NSData）经 NSBitmapImageRep 转为 PNG；无法转换时返回空数组。</summary>
    private static byte[] TiffToPng(ObjCSelectors objc, IntPtr tiffData)
    {
        if (tiffData == IntPtr.Zero || objc.DataLength(tiffData) == 0) return [];
        IntPtr rep = ObjC.SendPtrPtr(objc.NSBitmapImageRep, objc.ImageRepWithData, tiffData);
        if (rep == IntPtr.Zero) return [];
        IntPtr properties = ObjC.SendPtr(objc.NSDictionary, objc.Dictionary);
        IntPtr png = ObjC.SendPtrUIntPtr(rep, objc.RepresentationUsingTypeProperties, ObjCSelectors.NSBitmapImageFileTypePNG, properties);
        return objc.ToBytes(png);
    }

    protected override ClipboardContent? ReadCurrent()
    {
        var objc = RequireObjC();
        using var pool = AutoreleasePool.Push();
        var snapshot = ReadSnapshot(objc);
        if (snapshot.Kind != ClipboardFormatKind.Own) return snapshot.Content;

        // 本插件写入的内容也照常读取
        var text = ClipboardContent.NormalizeText(objc.ToManagedString(ObjC.SendPtrPtr(_pasteboard, objc.StringForType, _typeText)));
        if (text is not null) return new ClipboardContent(text, null, null);
        var png = objc.ToBytes(ObjC.SendPtrPtr(_pasteboard, objc.DataForType, _typePng));
        return png.Length > 8 && PngCodec.IsPng(png) ? new ClipboardContent(null, png, null) : null;
    }

    protected override void WriteTextCore(string text)
    {
        var objc = RequireObjC();
        using var pool = AutoreleasePool.Push();
        IntPtr value = objc.CreateString(text);
        try
        {
            ObjC.SendInt(_pasteboard, objc.ClearContents);
            if (!ObjC.SendBoolPtrPtr(_pasteboard, objc.SetStringForType, value, _typeText))
            {
                throw new IOException(Tr("写入剪贴板失败", "Failed to write to the clipboard"));
            }
            SetMarker(objc);
        }
        finally
        {
            objc.ReleaseObject(value);
        }
        RememberOwnWrite(objc, ClipboardChangeTracker.TextKey(text), null);
    }

    protected override void WriteImageCore(byte[] png)
    {
        var objc = RequireObjC();
        if (!PngCodec.IsPng(png)) throw new InvalidDataException(Tr("不是 PNG 图片", "Not a PNG image"));
        using var pool = AutoreleasePool.Push();
        IntPtr pngData = objc.CreateData(png);
        // 同时提供 TIFF：部分只认 TIFF 的老程序也能粘贴
        IntPtr tiffData = IntPtr.Zero;
        IntPtr rep = ObjC.SendPtrPtr(objc.NSBitmapImageRep, objc.ImageRepWithData, pngData);
        if (rep != IntPtr.Zero) tiffData = ObjC.SendPtr(rep, objc.TiffRepresentation);

        ObjC.SendInt(_pasteboard, objc.ClearContents);
        if (!ObjC.SendBoolPtrPtr(_pasteboard, objc.SetDataForType, pngData, _typePng))
        {
            throw new IOException(Tr("写入剪贴板失败", "Failed to write to the clipboard"));
        }
        if (tiffData != IntPtr.Zero) ObjC.SendBoolPtrPtr(_pasteboard, objc.SetDataForType, tiffData, _typeTiff);
        SetMarker(objc);
        RememberOwnWrite(objc, ClipboardChangeTracker.ImageKey(png), PngCodec.ReadSize(png));
    }

    private void SetMarker(ObjCSelectors objc)
    {
        ObjC.SendBoolPtrPtr(_pasteboard, objc.SetDataForType, objc.CreateData([1]), _typeMarker);
    }

    private void RememberOwnWrite(ObjCSelectors objc, string key, (int Width, int Height)? imageSize)
    {
        _ownChangeCount = ObjC.SendInt(_pasteboard, objc.ChangeCount);
        _lastChangeCount = _ownChangeCount;
        _tracker.MarkOwnWrite(key, imageSize, Environment.TickCount64);
    }

    private ObjCSelectors RequireObjC() =>
        _objc is { } objc && _pasteboard != IntPtr.Zero ? objc : throw new InvalidOperationException(Capabilities.Problem ?? ClipboardMessages.NotRunning);

    protected override void Cleanup()
    {
        var objc = _objc;
        if (objc is null) return;
        _objc = null;
        using var pool = AutoreleasePool.Push();
        objc.ReleaseObject(_typeText);
        objc.ReleaseObject(_typePng);
        objc.ReleaseObject(_typeTiff);
        objc.ReleaseObject(_typeMarker);
        objc.ReleaseObject(_pasteboard);
        _typeText = _typePng = _typeTiff = _typeMarker = _pasteboard = IntPtr.Zero;
    }
}
