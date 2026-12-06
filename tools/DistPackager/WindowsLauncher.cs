using System.Text;
using EasyTierExt.Contracts.Update;

namespace DistPackager;

/// <summary>
/// Windows 完整包根目录的启动器 <c>EasyTier.exe</c>（3.0.2 起）：程序目录里 <c>EasyTierClient.exe</c>（.NET apphost）的副本，
/// 把其中记录的程序路径从 <c>EasyTierClient.dll</c> 改为 <c>app\EasyTierClient.dll</c>。
/// apphost 支持带子目录的路径（hostfxr、运行时与 deps.json 都按 dll 所在目录查找），所以解压后双击根目录的 EasyTier.exe
/// 即可运行 app\ 里的程序，图标、版本信息与原 exe 相同。程序目录仍是 app\（AppContext.BaseDirectory），更新只改 app\。
/// </summary>
public static class WindowsLauncher
{
    /// <summary>apphost 中程序路径所在的缓冲区长度（SDK 写入时用 0 补齐）。</summary>
    private const int PathBufferLength = 1024;

    /// <param name="appDir">程序目录（含 EasyTierClient.exe 与 EasyTierClient.dll）。</param>
    /// <param name="output">输出的启动器路径。</param>
    /// <param name="subdirectory">程序目录相对启动器的路径。</param>
    public static void Create(string appDir, string output, string subdirectory = UpdatePackages.WindowsAppSubdirectory)
    {
        string exe = Path.Combine(appDir, "EasyTierClient.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("程序目录中找不到 EasyTierClient.exe。", exe);
        byte[] patched = Patch(File.ReadAllBytes(exe), "EasyTierClient.dll", subdirectory.TrimEnd('\\', '/') + "\\EasyTierClient.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllBytes(output, patched);
    }

    /// <summary>
    /// 把 apphost 里记录的程序路径 <paramref name="from"/>（UTF-8，后面是补齐用的 0）换成 <paramref name="to"/>。
    /// 必须恰好找到一处，否则说明不是预期的 apphost。
    /// </summary>
    public static byte[] Patch(byte[] apphost, string from, string to)
    {
        byte[] needle = Encoding.UTF8.GetBytes(from + "\0");
        byte[] replacement = Encoding.UTF8.GetBytes(to);
        if (replacement.Length >= PathBufferLength) throw new ArgumentException("程序路径过长。", nameof(to));
        int found = -1, count = 0;
        var span = apphost.AsSpan();
        for (int start = 0; start < span.Length;)
        {
            int i = span[start..].IndexOf(needle);
            if (i < 0) break;
            int at = start + i;
            // 程序路径后面是成片的 0（版本信息等别处的同名字符串后面不是）
            int tail = at + needle.Length;
            if (tail + 16 <= span.Length && !span.Slice(tail, 16).ContainsAnyExcept((byte)0))
            {
                found = at;
                count++;
            }
            start = at + 1;
        }
        if (count != 1) throw new InvalidDataException($"在 apphost 中找到 {count} 处程序路径（应为 1 处）。");
        if (found + PathBufferLength > apphost.Length) throw new InvalidDataException("apphost 中程序路径缓冲区不完整。");

        byte[] result = (byte[])apphost.Clone();
        Array.Clear(result, found, Math.Max(needle.Length, replacement.Length + 1));
        replacement.CopyTo(result, found);
        return result;
    }
}
