using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace EasyTierExt.HostCore.Core;

/// <summary>解析 Linux 文件能力扩展属性（security.capability，内核 struct vfs_cap_data，小端）。</summary>
public static class CoreFileCapabilities
{
    public const int CapNetAdmin = 12;
    private const uint RevisionMask = 0xFF000000;
    private const uint FlagEffective = 0x000001;
    private const uint Revision1 = 0x01000000;
    private const uint Revision2 = 0x02000000;
    private const uint Revision3 = 0x03000000;

    /// <summary>
    /// cap_net_admin 在 permitted 集合中且设置了 effective 标志（文件能力的 effective 是一个整体标志）。
    /// 版本 3（带 rootid 的命名空间能力）只在 rootid 为 0 时视为对本机有效；格式不认识或长度不足时返回 false。
    /// </summary>
    public static bool HasEffectiveNetAdmin(ReadOnlySpan<byte> xattr)
    {
        if (xattr.Length < 4)
        {
            return false;
        }
        uint magic = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(xattr);
        int required = (magic & RevisionMask) switch
        {
            Revision1 => 12,
            Revision2 => 20,
            Revision3 => 24,
            _ => -1
        };
        if (required < 0 || xattr.Length < required || (magic & FlagEffective) == 0)
        {
            return false;
        }
        if ((magic & RevisionMask) == Revision3 && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(xattr[20..]) != 0)
        {
            return false;
        }
        uint permitted0 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(xattr[4..]);
        return (permitted0 & (1u << CapNetAdmin)) != 0;
    }
}

/// <summary>核心启动模型用到的少量 libc 调用与私有文件操作。</summary>
internal static partial class CoreNative
{
    private const int EPERM = 1;

    /// <summary>
    /// Linux：文件的 security.capability 扩展属性中 cap_net_admin 同时在 permitted 集合里且带 effective 标志
    /// （例如 setcap cap_net_admin,cap_net_raw+ep）。只有 cap_net_raw、或只有 +p 没有 +e 时返回 false（改走特权助手）。
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static unsafe bool HasFileCapabilities(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }
            byte* buffer = stackalloc byte[64];
            nint length = LinuxGetXattr(path, "security.capability", (nint)buffer, 64);
            return length > 0 && CoreFileCapabilities.HasEffectiveNetAdmin(new ReadOnlySpan<byte>(buffer, (int)length));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [UnsupportedOSPlatform("windows")]
    public static uint GetUid() => NativeGetUid();

    /// <summary>进程是否仍存在。Unix 用 kill(pid, 0)（EPERM 也视为存在），Windows 用进程句柄。</summary>
    public static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                if (NativeKill(pid, 0) == 0)
                {
                    return true;
                }
                return Marshal.GetLastPInvokeError() == EPERM;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
            }
        }
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    [LibraryImport("libc", EntryPoint = "getxattr", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    [SupportedOSPlatform("linux")]
    private static partial nint LinuxGetXattr(string path, string name, nint value, nuint size);

    [LibraryImport("libc", EntryPoint = "getuid")]
    [UnsupportedOSPlatform("windows")]
    private static partial uint NativeGetUid();

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    [UnsupportedOSPlatform("windows")]
    private static partial int NativeKill(int pid, int sig);
}

/// <summary>只允许当前用户访问的目录 / 文件（Unix 0700 / 0600；Windows 上与普通文件操作一致）。</summary>
internal static class CorePrivateFiles
{
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>创建目录；Unix 上新建为 0700，<paramref name="enforceMode"/> 为 true 时已存在的目录也改为 0700。</summary>
    public static void CreateDirectory(string path, bool enforceMode)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }
        Directory.CreateDirectory(path, DirectoryMode);
        if (enforceMode && File.GetUnixFileMode(path) != DirectoryMode)
        {
            File.SetUnixFileMode(path, DirectoryMode);
        }
    }

    /// <summary>
    /// 写入文本文件（UTF-8 无 BOM）。Windows 与原版一致直接覆盖；
    /// Unix 先删除旧文件再以 0600 新建，避免内容出现在权限更宽的旧文件里。
    /// </summary>
    public static void WriteAllText(string path, string content)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, content);
            return;
        }
        TryDelete(path);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = FileMode600
        };
        using var stream = new FileStream(path, options);
        using var writer = new StreamWriter(stream, Utf8NoBom);
        writer.Write(content);
    }

    public static async Task WriteAllTextAsync(string path, string content)
    {
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(path, content);
            return;
        }
        TryDelete(path);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = FileMode600,
            Options = FileOptions.Asynchronous
        };
        await using var stream = new FileStream(path, options);
        await using var writer = new StreamWriter(stream, Utf8NoBom);
        await writer.WriteAsync(content);
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }

    public static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
