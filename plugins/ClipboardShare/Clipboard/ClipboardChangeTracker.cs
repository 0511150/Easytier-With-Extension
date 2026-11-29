using System.Text;
using ClipboardShare.Engine;

namespace ClipboardShare.Clipboard;

public enum ClipboardObservation
{
    /// <summary>用户复制了新内容。</summary>
    New,

    /// <summary>与上次看到的相同（或是写入尚未生效时读到的旧内容）。</summary>
    Unchanged,

    /// <summary>本插件刚写入的内容。</summary>
    OwnWrite
}

/// <summary>
/// 轮询式剪贴板的变化判断（纯逻辑，时间由调用方传入）：
/// - 每次读到的内容折算成“内容键”（文字 / 图片为内容哈希，与历史记录的 Id 一致；敏感、文件、空等状态也各有键），与上次相同即视为未变化；
/// - 本插件写入后记下写入内容的键，读回时不再当作新的复制；写入后短时间内读到的写入前旧内容（写入尚未生效）
///   与尺寸相同的图片（剪贴板管理器接管后重新编码）也视为本插件写入，避免把收到的内容再次广播；
/// - X11 下用 TARGETS 与 TIMESTAMP 判断是否需要重新读取内容，减少对剪贴板所有者的请求。
/// </summary>
public sealed class ClipboardChangeTracker
{
    /// <summary>写入后在这段时间内用宽松规则识别本插件写入的内容。</summary>
    public const int DefaultOwnWriteGraceMs = 2_000;

    /// <summary>没有 TIMESTAMP 可用时，图片内容最多每隔这么久重新读取一次（文字每次轮询都读）。</summary>
    public const int ImageRereadIntervalMs = 2_000;

    public const string EmptyKey = "state:empty";

    private readonly long _graceMs;
    private string? _lastKey;
    private string? _ownKey;
    private string? _preWriteKey;
    private (int Width, int Height)? _ownImageSize;
    private long _ownWriteAt = long.MinValue / 2;
    private string? _lastTypesKey;
    private string? _lastToken;
    private long _lastContentReadAt = long.MinValue / 2;

    public ClipboardChangeTracker(int ownWriteGraceMs = DefaultOwnWriteGraceMs)
    {
        _graceMs = Math.Max(0, ownWriteGraceMs);
    }

    /// <summary>最近一次看到的内容键。</summary>
    public string? LastKey => _lastKey;

    /// <summary>记下启动时的内容（不算新的复制）。</summary>
    public void SetBaseline(string key) => _lastKey = key;

    /// <summary>本插件写入了内容。</summary>
    /// <param name="imageSize">写入图片时为其宽高，用于识别剪贴板管理器重新编码后的同一张图片。</param>
    public void MarkOwnWrite(string key, (int Width, int Height)? imageSize, long nowMs)
    {
        _preWriteKey = _lastKey;
        _ownKey = key;
        _ownImageSize = imageSize is { Width: > 0, Height: > 0 } ? imageSize : null;
        _ownWriteAt = nowMs;
        _lastKey = key;
        // 下次轮询一定重新读取内容
        _lastTypesKey = null;
        _lastToken = null;
    }

    /// <summary>判断读到的内容是否为新的复制，并更新状态。</summary>
    public ClipboardObservation Observe(string key, (int Width, int Height)? imageSize, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key == _lastKey) return ClipboardObservation.Unchanged;

        if (nowMs - _ownWriteAt <= _graceMs)
        {
            // 写入尚未生效（wl-copy / xclip 在后台进程中接管选区），读到的仍是写入前的内容
            if (key == _preWriteKey) return ClipboardObservation.Unchanged;
            if (key == _ownKey || (imageSize is { } size && _ownImageSize == size))
            {
                _lastKey = key;
                return ClipboardObservation.OwnWrite;
            }
        }

        _lastKey = key;
        return ClipboardObservation.New;
    }

    /// <summary>
    /// 是否需要重新读取内容：类型列表变化、TIMESTAMP 变化时读取；没有 TIMESTAMP 时文字每次都读，图片按 <see cref="ImageRereadIntervalMs"/> 限频。
    /// 返回 true 时记下本次的类型与时间戳。
    /// </summary>
    public bool ShouldReadContent(string typesKey, string? changeToken, bool isImage, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(typesKey);
        bool read;
        if (typesKey != _lastTypesKey) read = true;
        else if (changeToken is not null) read = changeToken != _lastToken;
        else read = !isImage || nowMs - _lastContentReadAt >= ImageRereadIntervalMs;

        if (!read) return false;
        RecordContentRead(typesKey, changeToken, nowMs);
        return true;
    }

    /// <summary>记下已按这组类型与时间戳读取过内容（读取后才取得时间戳时用来补记）。</summary>
    public void RecordContentRead(string typesKey, string? changeToken, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(typesKey);
        _lastTypesKey = typesKey;
        _lastToken = changeToken;
        _lastContentReadAt = nowMs;
    }

    /// <summary>读取内容失败：下次轮询重新读取。</summary>
    public void InvalidateContent()
    {
        _lastTypesKey = null;
        _lastToken = null;
    }

    /// <summary>文字的内容键（与历史记录 Id 一致）。</summary>
    public static string TextKey(string text) => ClipEntry.ComputeId(ClipKind.Text, Encoding.UTF8.GetBytes(text));

    /// <summary>PNG 图片的内容键（与历史记录 Id 一致）。</summary>
    public static string ImageKey(byte[] png) => ClipEntry.ComputeId(ClipKind.Image, png);

    /// <summary>不读取内容的状态（敏感、文件、无可同步格式）的键。</summary>
    public static string StateKey(ClipboardFormatKind kind, string typesKey, string? changeToken) =>
        $"state:{kind}|{typesKey}|{changeToken}";
}
