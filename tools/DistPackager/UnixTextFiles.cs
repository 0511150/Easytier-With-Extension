namespace DistPackager;

/// <summary>
/// 在 Linux / macOS 上由 shell 执行或由桌面环境解析的文本文件（<c>*.sh</c>、<c>*.command</c>、<c>*.desktop</c>）：
/// 打包时把 CR LF 换成 LF，否则 <c>#!/usr/bin/env bash</c> 会变成找不到的 <c>bash\r</c>。
/// 仓库的 .gitattributes 已要求这些文件以 LF 检出，这里是第二道保险（例如源码经 core.autocrlf=true 的 Windows 检出或复制而来）。
/// </summary>
public static class UnixTextFiles
{
    private static readonly string[] LfExtensions = { ".sh", ".command", ".desktop" };

    public static bool RequiresLf(string path)
    {
        string ext = Path.GetExtension(path);
        foreach (string candidate in LfExtensions)
        {
            if (string.Equals(ext, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>打开要写入包内的文件内容：需要 LF 的文件返回换行已规范化的内存流，其余文件原样返回文件流。</summary>
    public static Stream OpenForPackaging(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!RequiresLf(path))
        {
            return file;
        }
        using (file)
        {
            using var buffer = new MemoryStream();
            file.CopyTo(buffer);
            return new MemoryStream(ToLf(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)), writable: false);
        }
    }

    /// <summary>把每个 CR LF 换成 LF（单独的 CR 保持不变）。</summary>
    public static byte[] ToLf(ReadOnlySpan<byte> data)
    {
        var result = new byte[data.Length];
        int n = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] == (byte)'\r' && i + 1 < data.Length && data[i + 1] == (byte)'\n')
            {
                continue;
            }
            result[n++] = data[i];
        }
        return n == result.Length ? result : result[..n];
    }
}
