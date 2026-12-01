namespace ScreenShare.Streaming;

/// <summary>
/// 屏幕共享的诊断日志：插件数据目录下的 <c>screen-share.log</c>（超过 1 MB 时改名为 .log.1 再重新写），
/// 只记录连接、地址、编解码与出画面等关键节点，便于排查“连上了但黑屏”。写入失败不影响使用。
/// </summary>
public static class ShareLog
{
    private const long MaxBytes = 1_000_000;
    private static readonly object Gate = new();
    private static string? _path;

    /// <summary>日志文件路径；未初始化时为 null（不写）。</summary>
    public static string? FilePath => _path;

    public static void Init(string dataDirectory)
    {
        try
        {
            Directory.CreateDirectory(dataDirectory);
            _path = Path.Combine(dataDirectory, "screen-share.log");
        }
        catch
        {
            _path = null;
        }
    }

    public static void Write(string message)
    {
        var path = _path;
        if (path is null) return;
        lock (Gate)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxBytes) File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch
            {
            }
        }
    }
}
