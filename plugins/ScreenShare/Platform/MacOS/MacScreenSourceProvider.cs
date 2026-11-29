// ============================================================================================
// macOS 选源：
//   - 显示器：CGGetActiveDisplayList（见 MacDisplays）；Id = CGDirectDisplayID，主屏在前，镜像屏不列出。
//   - 程序窗口：首版不支持（能力描述 CanShareWindow = false，界面只显示“屏幕”页签），窗口列表为空。
//   - 缩略图：/usr/sbin/screencapture -x -D <N+1> -t png <临时文件>（N 为该屏在 CGGetActiveDisplayList 中的位置，
//     与 avfoundation 的 “Capture screen N” 一致），先用 /usr/bin/sips -Z 把长边缩到缩略图的两倍（减少解码量，失败时直接解码原图），
//     再解码 PNG、按面积平均缩成 width × height（等比、居中、四周填黑）并编码为 PNG base64。
//     未授予“屏幕录制”权限时 screencapture 只能拍到桌面背景，所以直接返回 null（卡片显示占位）。
// 所有方法不抛异常；非 macOS（Windows 上的单元测试）返回空列表 / null。
// ============================================================================================

using System.Globalization;
using ScreenShare.Platform.Unix;

namespace ScreenShare.Platform.MacOS;

/// <summary>macOS 显示器枚举与缩略图（程序窗口共享首版不支持）。</summary>
public sealed class MacScreenSourceProvider : IScreenSourceProvider
{
    public const string ScreencapturePath = "/usr/sbin/screencapture";
    public const string SipsPath = "/usr/bin/sips";

    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(10);

    private readonly FfmpegToolchain _toolchain;

    public MacScreenSourceProvider(FfmpegToolchain toolchain)
    {
        _toolchain = toolchain;
    }

    /// <summary>共享的 ffmpeg 工具链（与平台实现相同）。</summary>
    public FfmpegToolchain Toolchain => _toolchain;

    /// <summary>首版不支持共享程序窗口。</summary>
    public IReadOnlyList<CapturableWindowInfo> GetWindows() => [];

    public IReadOnlyList<CapturableMonitorInfo> GetMonitors()
    {
        try
        {
            return MacDisplays.ToMonitorList(MacDisplays.Enumerate());
        }
        catch
        {
            return [];
        }
    }

    public bool IsValidWindow(long windowId) => false;

    public Task<string?> CaptureWindowThumbnailAsync(long windowId, int width, int height) => Task.FromResult<string?>(null);

    public async Task<string?> CaptureMonitorThumbnailAsync(CapturableMonitorInfo monitor, int width, int height)
    {
        if (!OperatingSystem.IsMacOS() || monitor is null || width <= 0 || height <= 0) return null;
        string? file = null;
        try
        {
            if (MacPermissions.HasScreenRecordingAccess() == false) return null;
            var display = MacDisplays.Resolve(MacDisplays.Enumerate(), monitor.Id, monitor.DeviceName);
            if (display is null) return null;

            file = Path.Combine(Path.GetTempPath(), $"easytier-screenshare-{Guid.NewGuid():N}.png");
            var shot = await FfmpegProcess.RunAsync(ScreencapturePath, BuildScreencaptureArgs(display.ScreenIndex, file), ToolTimeout).ConfigureAwait(false);
            if (shot.TimedOut || shot.ExitCode != 0 || !File.Exists(file)) return null;

            // 预缩小：截图动辄 5K，先交给系统缩到缩略图的两倍再解码；sips 失败时原图仍在，直接解码
            await FfmpegProcess.RunAsync(SipsPath, BuildSipsDownscaleArgs(file, width, height), ToolTimeout).ConfigureAwait(false);

            var bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
            return ThumbnailFromPng(bytes, width, height);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (file is not null)
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                }
            }
        }
    }

    /// <summary><c>screencapture -x -D &lt;N+1&gt; -t png &lt;文件&gt;</c>：不出快门声，-D 从 1 开始（1 为主屏）。</summary>
    public static IReadOnlyList<string> BuildScreencaptureArgs(int screenIndex, string outputFile) =>
        ["-x", "-D", (Math.Max(0, screenIndex) + 1).ToString(CultureInfo.InvariantCulture), "-t", "png", outputFile];

    /// <summary><c>sips -Z &lt;长边&gt; &lt;文件&gt;</c>：等比缩小到长边不超过缩略图长边的两倍（就地覆盖）。</summary>
    public static IReadOnlyList<string> BuildSipsDownscaleArgs(string file, int width, int height) =>
        ["-Z", (Math.Max(width, height) * 2).ToString(CultureInfo.InvariantCulture), file];

    /// <summary>PNG 文件内容 → 缩略图 PNG base64（尺寸恰好为 width × height，等比居中填黑）；无法解码时返回 null。</summary>
    public static string? ThumbnailFromPng(byte[] png, int width, int height)
    {
        var bitmap = PngBgraDecoder.Decode(png);
        return bitmap is null ? null : BgraImage.ToThumbnailPngBase64(bitmap.Pixels, bitmap.Width, bitmap.Height, bitmap.Stride, width, height);
    }
}
