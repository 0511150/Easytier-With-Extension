using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using ScreenShare.Media;
using ScreenShare.Platform;

namespace ScreenShare.Streaming;

/// <summary>宿主通知的处理方式（Program 启动 IPC 时使用，便于测试）。</summary>
public static class ScreenShareHostEvents
{
    /// <summary>
    /// 必须按到达顺序逐条处理的宿主通知（<see cref="JsonRpcPipeConnection.Start"/> 的 orderedNotifications）：
    /// 远控键鼠 event.viewportInput（乱序会让对方的按键 / 鼠标按钮卡住、拖选起点错位）、
    /// 画面尺寸与可见性 event.viewportChanged（以最后一条为准）、弹出 / 收回 event.viewportPopoutChanged。
    /// 这些通知的处理函数都不等待同一连接上其他请求的响应。
    /// </summary>
    public static IReadOnlyList<string> Ordered { get; } =
    [
        IpcMethods.EventViewportInput,
        IpcMethods.EventViewportChanged,
        IpcMethods.EventViewportPopoutChanged
    ];
}

/// <summary>界面文字与观看页 Schema（纯函数，Program 使用，便于测试）。</summary>
public static class ScreenShareUi
{
    /// <summary>远控方式说明（观看端工具栏，远控按钮旁）。</summary>
    public const string ControlModeHint = "使用主控端鼠标：跟手性更好，部分软件或游戏不兼容。";

    /// <summary>
    /// 共享中的状态行：编码中为“共享中 · 1920x1080@30fps · 8 Mbps · 观众 2 人 · H.265 硬件编码”，
    /// 还没有观众（未编码）时为“共享中 · 2 个虚拟网络在线 · 8 Mbps · 观众 0 人”。
    /// </summary>
    public static string SharingStatus(int runningNetworks, VideoEncoderInfo? encoder, int fps, int bitrateMbps, int viewers)
    {
        var parts = new List<string>
        {
            "共享中",
            encoder is { } e ? $"{e.Width}x{e.Height}@{(e.Fps > 0 ? e.Fps : fps)}fps" : $"{runningNetworks} 个虚拟网络在线",
            VideoBitrates.Label(bitrateMbps),
            $"观众 {viewers} 人"
        };
        if (encoder is { } info) parts.Add(info.Description);
        return string.Join(" · ", parts);
    }

    /// <summary>“独立窗口”按钮文字：未弹出时“独立窗口”，弹出后“收回到页面”。</summary>
    public static string PopoutButtonLabel(bool poppedOut) => poppedOut ? "收回到页面" : "独立窗口";

    /// <summary>
    /// 设置页“本机能力”：只列出有问题的项（都正常时为空，页面不显示这一块），每项一行。
    /// 不能共享 / 观看时取原因的第一句；只能用 H.264 时注明“仅 H.264”，只能软件编解码时注明“软件”。
    /// </summary>
    public static List<Dictionary<string, string>> CapabilityEntries(ScreenShareCapabilities caps)
    {
        ArgumentNullException.ThrowIfNull(caps);
        var entries = new List<Dictionary<string, string>>();
        if (!caps.CanShare)
        {
            entries.Add(Entry("共享", "无法共享：" + OneLine(caps.ScreenShareHint ?? caps.WindowShareHint ?? VideoEncoderPolicy.NoAnyEncoderMessage)));
        }
        else if (!caps.EncodeCodecs.Contains(VideoCodec.Hevc) && caps.EncodeCodecs.Contains(VideoCodec.H264))
        {
            entries.Add(Entry("共享", caps.SoftwareEncodeCodecs.Contains(VideoCodec.H264)
                ? "仅支持 H.264 软件编码（CPU 占用较高）"
                : "仅支持 H.264 硬件编码（画质略低）"));
        }
        if (!caps.CanView)
        {
            entries.Add(Entry("观看", "无法观看：" + OneLine(caps.ViewHint ?? ScreenShareProtocol.NoDecoderMessage)));
        }
        else if (!caps.DecodeCodecs.Contains(VideoCodec.Hevc) && caps.DecodeCodecs.Contains(VideoCodec.H264))
        {
            entries.Add(Entry("观看", caps.SoftwareDecodeCodecs.Contains(VideoCodec.H264)
                ? "仅支持 H.264 软件解码"
                : "仅支持 H.264 硬件解码"));
        }
        return entries;

        static Dictionary<string, string> Entry(string label, string value) => new() { ["label"] = label, ["value"] = value };
    }

    /// <summary>
    /// 长说明压成一行：取第一句（到“。”或换行），去掉重复的结论（“，无法共享屏幕（仍可观看）”“，无法观看”）。
    /// </summary>
    public static string OneLine(string text)
    {
        var s = text.Trim();
        int end = s.IndexOfAny(['。', '\n', '\r']);
        if (end > 0) s = s[..end];
        foreach (var tail in new[] { "，无法共享屏幕（仍可观看）", "，无法共享屏幕", "，无法观看" })
        {
            if (s.EndsWith(tail, StringComparison.Ordinal)) s = s[..^tail.Length];
        }
        return s.TrimEnd('，', '；', ' ');
    }

    /// <summary>
    /// 观看页：紧凑工具栏（状态、码率、远控方式说明、静音、远控、独立窗口、断开）+ viewport。
    /// 宿主不支持 popout 时不放“独立窗口”按钮。码率下拉的值随 welcome / bitrate_state 更新，用户选择后发 set_bitrate。
    /// </summary>
    public static UiPageSchema BuildViewerSchema(bool supportsPopout, int bitrateMbps)
    {
        var toolbar = new List<UiItem>
        {
            new() { Key = "viewer_status", Type = "status", Label = "状态", Value = JsonSerializer.SerializeToElement("正在连接...") },
            new()
            {
                Key = "bitrate",
                Type = "select",
                Label = "码率",
                Value = JsonSerializer.SerializeToElement(VideoBitrates.IsValid(bitrateMbps) ? bitrateMbps : VideoBitrates.Default),
                Options = VideoBitrates.Options.Select(mbps => new UiSelectOption
                {
                    Label = VideoBitrates.Label(mbps),
                    Value = JsonSerializer.SerializeToElement(mbps)
                }).ToList()
            },
            new() { Key = "control_hint", Type = "status", Label = "远控方式", Value = JsonSerializer.SerializeToElement(ControlModeHint) },
            new() { Key = "btn_mute", Type = "button", Label = "静音" },
            new() { Key = "btn_control", Type = "button", Label = "对方未开启被控", Disabled = true }
        };
        if (supportsPopout)
        {
            toolbar.Add(new UiItem { Key = "btn_popout", Type = "button", Label = PopoutButtonLabel(false) });
        }
        toolbar.Add(new UiItem { Key = "btn_disconnect", Type = "button", Label = "断开并返回", Danger = true });

        return new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "toolbar",
                    Title = "",
                    Compact = true,
                    Items = toolbar
                },
                new UiSection
                {
                    Id = "canvas",
                    Title = "",
                    Items =
                    [
                        new UiItem { Key = "main_canvas", Type = "viewport", Label = "远程画面" }
                    ]
                }
            ]
        };
    }
}
