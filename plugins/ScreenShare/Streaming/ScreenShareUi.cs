using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using ScreenShare.Media;
using ScreenShare.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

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
    /// <summary>观看页刚打开、还在连接时画面中间的提示。</summary>
    public static string ViewerConnectingMessage => Tr("正在连接…", "Connecting…");

    public static string ControlModeHint => Tr("使用主控端鼠标：跟手性更好，部分软件或游戏不兼容。",
        "Uses the controlling device's mouse: more responsive, but some apps or games aren't compatible.");

    /// <summary>“共享中”标签（<see cref="SplitForPanel"/> 据此识别共享状态）。</summary>
    private static string SharingLabel => Tr("共享中", "Sharing");

    /// <summary>观众人数标签的前缀（<see cref="SplitForPanel"/> 据此识别）。</summary>
    private static string ViewersPrefix => Tr("观众 ", "Viewers ");

    /// <summary>
    /// 共享中的状态行：编码中为“共享中 · 1920x1080@30fps · 8 Mbps · 观众 2 人 · H.265 硬件编码”，
    /// 还没有观众（未编码）时为“共享中 · 2 个虚拟网络在线 · 8 Mbps · 观众 0 人”。
    /// </summary>
    public static string SharingStatus(int runningNetworks, VideoEncoderInfo? encoder, int fps, int bitrateMbps, int viewers, int? effectiveMbps = null)
    {
        var parts = new List<string>
        {
            SharingLabel,
            encoder is { } e ? $"{e.Width}x{e.Height}@{(e.Fps > 0 ? e.Fps : fps)}fps" : NetworksOnline(runningNetworks),
            BitrateText(bitrateMbps, effectiveMbps),
            Tr($"观众 {viewers} 人", $"Viewers {viewers}")
        };
        if (encoder is { } info) parts.Add(info.Description);
        return string.Join(" · ", parts);
    }

    /// <summary>码率的写法：自动降低时为“4 Mbps（自动，所选 8）”，选了自动时为“20 Mbps（自动）”，否则如“8 Mbps”。</summary>
    public static string BitrateText(int selectedMbps, int? effectiveMbps) =>
        selectedMbps == VideoBitrates.Auto
            ? effectiveMbps is { } auto && auto > 0 ? Tr($"{VideoBitrates.Label(auto)}（自动）", $"{VideoBitrates.Label(auto)} (auto)") : VideoBitrates.Label(selectedMbps)
            : effectiveMbps is { } eff && eff > 0 && eff < selectedMbps
                ? Tr($"{VideoBitrates.Label(eff)}（自动，所选 {selectedMbps}）", $"{VideoBitrates.Label(eff)} (auto, selected {selectedMbps})")
                : VideoBitrates.Label(selectedMbps);

    /// <summary>码率选了自动时的标签：当前实际码率。</summary>
    private static Chip AutoModeChip(int effectiveMbps) => new(
        effectiveMbps > 0 ? Tr($"自动 {effectiveMbps} Mbps", $"Auto {effectiveMbps} Mbps") : VideoBitrates.Label(VideoBitrates.Auto),
        Tr($"码率自动：按网络情况在 {VideoBitrates.Min}~{VideoBitrates.InputMax} Mbps 之间调整",
            $"Automatic bitrate: adjusted between {VideoBitrates.Min} and {VideoBitrates.InputMax} Mbps to suit the network"));

    /// <summary>
    /// 观看端顶栏：选了自动时显示当前实际码率；共享端因网络拥塞自动降低了所选码率时显示警告标签；都不是时为 null。
    /// </summary>
    public static Chip? AutoBitrateChip(int selectedMbps, int effectiveMbps) =>
        selectedMbps == VideoBitrates.Auto ? AutoModeChip(effectiveMbps)
        : effectiveMbps > 0 && effectiveMbps < selectedMbps
            ? new Chip(Tr($"自动 {effectiveMbps} Mbps", $"Auto {effectiveMbps} Mbps"),
                Tr($"网络拥塞，对方已把码率从 {selectedMbps} Mbps 自动降到 {effectiveMbps} Mbps，网络好转后逐步回升",
                    $"The network is congested, so the other device lowered the bitrate from {selectedMbps} Mbps to {effectiveMbps} Mbps. It goes back up as the network recovers."),
                UiIconNames.Warning, "warning")
            : null;

    private static string NetworksOnline(int n) =>
        Tr($"{n} 个虚拟网络在线", n == 1 ? "1 virtual network online" : $"{n} virtual networks online");

    /// <summary>紧凑标签（宿主 <c>chips</c> 控件）：文字尽量短，完整说明放在悬停提示里。</summary>
    public sealed record Chip(
        [property: System.Text.Json.Serialization.JsonPropertyName("text")] string Text,
        [property: System.Text.Json.Serialization.JsonPropertyName("tip")] string? Tip = null,
        [property: System.Text.Json.Serialization.JsonPropertyName("icon")] string? Icon = null,
        [property: System.Text.Json.Serialization.JsonPropertyName("severity")] string? Severity = null);

    /// <summary>
    /// 共享状态标签：共享中为“共享中 / 1920x1080@30 / 8 Mbps / 观众 2 / H.265 HW”，未开启为“未开启 / 就绪”；
    /// <paramref name="overrideText"/>（如“已停止共享：原因”）显示为冒号前的短文字，全文在提示里。
    /// </summary>
    public static List<Chip> StatusChips(string? overrideText, bool sharing, bool available, string? unavailableHint,
        int runningNetworks, VideoEncoderInfo? encoder, int fps, int bitrateMbps, int viewers, string? codecNote, int? effectiveMbps = null)
    {
        var chips = new List<Chip>();
        if (!string.IsNullOrWhiteSpace(overrideText))
        {
            var text = overrideText.Trim();
            int colon = text.IndexOf('：');
            if (colon < 0 && IsEnglish) colon = text.IndexOf(": ", StringComparison.Ordinal);
            chips.Add(new Chip(colon > 0 ? text[..colon] : OneLine(text), text, UiIconNames.Warning, "warning"));
            return chips;
        }
        if (sharing)
        {
            chips.Add(new Chip(SharingLabel, null, null, "success"));
            if (encoder is { } e)
            {
                chips.Add(new Chip($"{e.Width}x{e.Height}@{(e.Fps > 0 ? e.Fps : fps)}", Tr("编码尺寸与帧率", "Encoding size and frame rate")));
            }
            else
            {
                chips.Add(new Chip(Tr($"{runningNetworks} 网络", runningNetworks == 1 ? "1 network" : $"{runningNetworks} networks"), NetworksOnline(runningNetworks)));
            }
            chips.Add(bitrateMbps == VideoBitrates.Auto ? AutoModeChip(effectiveMbps ?? 0)
                : effectiveMbps is { } eff && eff > 0 && eff < bitrateMbps
                ? new Chip(VideoBitrates.Label(eff),
                    Tr($"码率：网络拥塞，已从所选的 {bitrateMbps} Mbps 自动降到 {eff} Mbps，网络好转后逐步回升",
                        $"Bitrate: the network is congested, so it was lowered from the selected {bitrateMbps} Mbps to {eff} Mbps. It goes back up as the network recovers."),
                    UiIconNames.Warning, "warning")
                : new Chip(VideoBitrates.Label(bitrateMbps), Tr("码率", "Bitrate")));
            chips.Add(new Chip(ViewersPrefix + viewers, Tr($"{viewers} 人正在观看", viewers == 1 ? "1 person watching" : $"{viewers} people watching")));
            if (encoder is { } info)
            {
                string tip = codecNote is { Length: > 0 } ? Tr($"{info.Description}。{OneLine(codecNote)}", $"{info.Description}. {OneLine(codecNote)}") : info.Description;
                chips.Add(new Chip(CodecTag(info.Codec, info.Software), tip, null, info.Software ? "warning" : null));
            }
            else if (codecNote is { Length: > 0 })
            {
                chips.Add(new Chip("H.264", OneLine(codecNote), null, "warning"));
            }
            return chips;
        }
        if (!available)
        {
            chips.Add(new Chip(Tr("不可用", "Unavailable"), OneLine(unavailableHint ?? Tr("当前系统暂不支持屏幕共享", "Screen Share isn't supported on this system yet")), UiIconNames.Warning, "error"));
            return chips;
        }
        chips.Add(new Chip(Tr("未开启", "Off")));
        chips.Add(runningNetworks > 0
            ? new Chip(Tr("就绪", "Ready"), NetworksOnline(runningNetworks), null, "success")
            : new Chip(Tr("无在线网络", "No network online"), Tr("没有在线的虚拟网络，观众无法连接", "No virtual network is online, so viewers can't connect"), null, "warning"));
        return chips;
    }

    /// <summary>
    /// 页面顶栏只放主要状态（共享中 / 未开启 / 就绪 / 观众人数 / 警告），其余（在线网络数或编码尺寸、码率、当前编码）
    /// 放进“共享屏幕”浮层；本机的共享（上传）编码并入“开始共享”按钮（<see cref="ShareButtonLabel"/>），观看能力不在这里显示。
    /// </summary>
    public static (List<Chip> Top, List<Chip> Details) SplitForPanel(List<Chip> status)
    {
        var top = new List<Chip>();
        var details = new List<Chip>();
        bool sharing = status.Count > 0 && status[0].Text == SharingLabel;
        for (int i = 0; i < status.Count; i++)
        {
            bool primary = !sharing || i == 0 || status[i].Text.StartsWith(ViewersPrefix, StringComparison.Ordinal);
            (primary ? top : details).Add(status[i]);
        }
        return (top, details);
    }

    /// <summary>“开始共享”按钮文字：未共享且本机能共享时带上共享编码，如“开始共享 · H.265 HW”；共享中为“停止共享”。</summary>
    public static string ShareButtonLabel(bool sharing, ScreenShareCapabilities caps)
    {
        ArgumentNullException.ThrowIfNull(caps);
        if (sharing) return Tr("停止共享", "Stop sharing");
        return caps.CanShare ? Tr($"开始共享 · {CapabilityChips(caps)[0].Text}", $"Start sharing · {CapabilityChips(caps)[0].Text}") : Tr("开始共享", "Start sharing");
    }

    /// <summary>本机能力标签：共享（上传图标）与观看（下载图标）各一个，如“H.265 HW”“H.264 SW”“不可用”，原因在提示里。</summary>
    public static List<Chip> CapabilityChips(ScreenShareCapabilities caps)
    {
        ArgumentNullException.ThrowIfNull(caps);
        var chips = new List<Chip>();
        if (!caps.CanShare)
        {
            chips.Add(new Chip(Tr("不可共享", "Can't share"), Tr("无法共享：", "Can't share: ") + OneLine(caps.ScreenShareHint ?? caps.WindowShareHint ?? VideoEncoderPolicy.NoAnyEncoderMessage), UiIconNames.Upload, "error"));
        }
        else if (caps.EncodeCodecs.Contains(VideoCodec.Hevc))
        {
            chips.Add(new Chip("H.265 HW", Tr("共享：H.265 硬件编码", "Share: H.265 hardware encoding"), UiIconNames.Upload));
        }
        else
        {
            bool sw = caps.SoftwareEncodeCodecs.Contains(VideoCodec.H264);
            chips.Add(new Chip(CodecTag(VideoCodec.H264, sw),
                sw ? Tr("共享：仅支持 H.264 软件编码（CPU 占用较高）", "Share: H.264 software encoding only (higher CPU usage)")
                    : Tr("共享：仅支持 H.264 硬件编码（画质略低）", "Share: H.264 hardware encoding only (slightly lower quality)"),
                UiIconNames.Upload, sw ? "warning" : null));
        }
        if (!caps.CanView)
        {
            chips.Add(new Chip(Tr("不可观看", "Can't watch"), Tr("无法观看：", "Can't watch: ") + OneLine(caps.ViewHint ?? ScreenShareProtocol.NoDecoderMessage), UiIconNames.Download, "error"));
        }
        else if (caps.DecodeCodecs.Contains(VideoCodec.Hevc))
        {
            chips.Add(new Chip("H.265 HW", Tr("观看：H.265 硬件解码", "Watch: H.265 hardware decoding"), UiIconNames.Download));
        }
        else
        {
            bool sw = caps.SoftwareDecodeCodecs.Contains(VideoCodec.H264);
            chips.Add(new Chip(CodecTag(VideoCodec.H264, sw),
                sw ? Tr("观看：仅支持 H.264 软件解码", "Watch: H.264 software decoding only") : Tr("观看：仅支持 H.264 硬件解码", "Watch: H.264 hardware decoding only"),
                UiIconNames.Download, sw ? "warning" : null));
        }
        return chips;
    }

    /// <summary>
    /// 节点缩略图网格的一格：缩略图（还没取到时“正在获取画面”，对方版本过旧等取不到时“暂无预览”）、小标签“名称 / 共享内容”（画面规格在提示里）、
    /// 观看 + 远控（对方允许远控时）。本机不能观看时没有按钮。
    /// </summary>
    public static Dictionary<string, object?> PeerTile(string id, string hostname, string ip, string? title, string? spec,
        bool allowsControl, bool canView, string? imageBase64, bool fetched = false)
    {
        var chips = new List<Chip> { new(string.IsNullOrWhiteSpace(hostname) ? ip : hostname, Tr("节点名称", "Hostname"), null, "info") };
        if (!string.IsNullOrWhiteSpace(title)) chips.Add(new Chip(title.Length > 24 ? title[..24] + "…" : title, Tr($"正在共享：{title}", $"Sharing: {title}")));
        if (!string.IsNullOrWhiteSpace(spec)) chips[^1] = chips[^1] with { Tip = $"{chips[^1].Tip} · {spec}" };
        var actions = new List<object>();
        if (canView)
        {
            actions.Add(new { id = "watch", label = Tr("观看", "Watch"), style = UiItemStyles.Accent });
            if (allowsControl) actions.Add(new { id = "control_watch", label = Tr("远控", "Remote control") });
        }
        return new Dictionary<string, object?>
        {
            ["id"] = id,
            ["image_base64"] = imageBase64,
            ["placeholder"] = fetched ? Tr("暂无预览", "No preview") : Tr("正在获取画面", "Getting preview"),
            ["chips"] = chips,
            ["actions"] = actions
        };
    }

    /// <summary>本机正在共享时网格里排第一的一格：只有预览（共享画面缩略图）和“本机 / 共享内容”小标签，没有按钮。</summary>
    public static Dictionary<string, object?> SelfTile(string hostname, string? title, string? imageBase64, bool fetched)
    {
        var chips = new List<Chip> { new(string.IsNullOrWhiteSpace(hostname) ? Tr("本机", "This device") : Tr($"本机 · {hostname}", $"This device · {hostname}"), Tr("本机正在共享的画面", "What this device is sharing"), null, "success") };
        if (!string.IsNullOrWhiteSpace(title)) chips.Add(new Chip(title.Length > 24 ? title[..24] + "…" : title, Tr($"正在共享：{title}", $"Sharing: {title}")));
        return new Dictionary<string, object?>
        {
            ["id"] = SelfTileId,
            ["image_base64"] = imageBase64,
            ["placeholder"] = fetched ? Tr("暂无预览", "No preview") : Tr("正在获取画面", "Getting preview"),
            ["chips"] = chips,
            ["actions"] = Array.Empty<object>()
        };
    }

    /// <summary>本机那一格的 id（不会与节点行 id “网络|IP” 冲突）。</summary>
    public const string SelfTileId = "self";

    /// <summary>显示器缩略图尺寸：宽 384，高按屏幕比例（偶数，96～480），缩略图不留黑边。</summary>
    public static (int Width, int Height) MonitorThumbnailSize(int screenWidth, int screenHeight)
    {
        const int w = 384;
        if (screenWidth <= 0 || screenHeight <= 0) return (w, 216);
        int h = (int)Math.Round(w * (double)screenHeight / screenWidth / 2) * 2;
        return (w, Math.Clamp(h, 96, 480));
    }

    /// <summary>如“H.265 HW”“H.264 SW”。</summary>
    public static string CodecTag(VideoCodec codec, bool software) => $"{VideoCodecs.DisplayName(codec)} {(software ? "SW" : "HW")}";

    /// <summary>“独立窗口”按钮文字：未弹出时“独立窗口”，弹出后“收回到页面”。</summary>
    public static string PopoutButtonLabel(bool poppedOut) => poppedOut ? Tr("收回到页面", "Back to page") : Tr("独立窗口", "Pop out");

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
            entries.Add(Entry(Tr("共享", "Share"), Tr("无法共享：", "Can't share: ") + OneLine(caps.ScreenShareHint ?? caps.WindowShareHint ?? VideoEncoderPolicy.NoAnyEncoderMessage)));
        }
        else if (!caps.EncodeCodecs.Contains(VideoCodec.Hevc) && caps.EncodeCodecs.Contains(VideoCodec.H264))
        {
            entries.Add(Entry(Tr("共享", "Share"), caps.SoftwareEncodeCodecs.Contains(VideoCodec.H264)
                ? Tr("仅支持 H.264 软件编码（CPU 占用较高）", "H.264 software encoding only (higher CPU usage)")
                : Tr("仅支持 H.264 硬件编码（画质略低）", "H.264 hardware encoding only (slightly lower quality)")));
        }
        if (!caps.CanView)
        {
            entries.Add(Entry(Tr("观看", "Watch"), Tr("无法观看：", "Can't watch: ") + OneLine(caps.ViewHint ?? ScreenShareProtocol.NoDecoderMessage)));
        }
        else if (!caps.DecodeCodecs.Contains(VideoCodec.Hevc) && caps.DecodeCodecs.Contains(VideoCodec.H264))
        {
            entries.Add(Entry(Tr("观看", "Watch"), caps.SoftwareDecodeCodecs.Contains(VideoCodec.H264)
                ? Tr("仅支持 H.264 软件解码", "H.264 software decoding only")
                : Tr("仅支持 H.264 硬件解码", "H.264 hardware decoding only")));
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
        if (IsEnglish && !s.Any(c => c >= '一' && c <= '鿿'))
        {
            // 英文：取第一句（到 ". "），去掉重复的结论
            int stop = s.IndexOf(". ", StringComparison.Ordinal);
            if (stop > 0) s = s[..stop];
            s = s.TrimEnd('.');
            foreach (var tail in new[] { ", so you can't share your screen (you can still watch)", ", so you can't share your screen", ", so you can't watch" })
            {
                if (s.EndsWith(tail, StringComparison.Ordinal)) s = s[..^tail.Length];
            }
        }
        return s.TrimEnd('，', '；', ' ', ',', ';');
    }

    /// <summary>
    /// 观看页：紧凑工具栏（状态、码率、直播缓存、远控方式说明、静音、远控、独立窗口、断开）+ viewport。
    /// 宿主不支持 popout 时不放“独立窗口”按钮。码率下拉的值随 welcome / bitrate_state 更新，用户选择后发 set_bitrate。
    /// </summary>
    /// <param name="viewportMessage">
    /// 宿主支持画面区域居中提示（viewport_message）：工具栏只有一行（简短状态 + 不带标签的码率下拉 + 按钮），
    /// 出画面之前的提示显示在画面中间的深色底上。
    /// </param>
    /// <summary>
    /// 观看页（主程序 2.2.1 起，<c>title_controls</c>）：工具栏放进主窗口顶栏——观看对象与分辨率、解码方式（如“H.265 硬解”）两组小标签，
    /// 码率、缓存下拉，声音（扬声器）、远控（鼠标）图标开关，“离开”；页面只有画面。画面出来之前的提示显示在画面中间。
    /// </summary>
    /// <param name="chipsOnViewport">
    /// 宿主支持画面上的小标签（<see cref="UiFeatures.ViewportOverlay"/>，主程序 2.2.5 起）：两组小标签叠在画面左上角（约 2/3 不透明），顶栏只留控件。
    /// </param>
    /// <summary>码率输入框的悬停提示。</summary>
    public static string BitrateInputTip => Tr($"锁定码率（Mbps）：{VideoBitrates.Min}~{VideoBitrates.InputMax}（禁止 0）；点击左侧 Auto 开启自动码率",
        $"Locked bitrate (Mbps): {VideoBitrates.Min} to {VideoBitrates.InputMax}; click Auto on the left for automatic bitrate");

    /// <summary>码率自动开关按钮（位于码率输入框左侧）：开启时高亮，点击切换自动 / 锁定当前码率。</summary>
    public static UiItem BitrateAutoButton(bool isAuto) => new()
    {
        Key = "btn_bitrate_auto",
        Type = "button",
        Label = "Auto",
        Style = isAuto ? UiItemStyles.Accent : null
    };

    /// <summary>码率输入框：1~99 的整数（禁止输入 0）；回车或失去焦点时锁定为输入码率。</summary>
    public static UiItem BitrateInput(int currentMbps, int? effectiveMbps = null) => new()
    {
        Key = "bitrate",
        Type = "number",
        Label = BitrateInputTip,
        Unit = "Mbps",
        Min = VideoBitrates.Min,
        Max = VideoBitrates.InputMax,
        Step = 1,
        Value = JsonSerializer.SerializeToElement(BitrateInputValue(currentMbps, effectiveMbps))
    };

    /// <summary>输入框显示的值：手动模式显示所选码率（1~99），自动模式显示当前实际码率（缺省为 <see cref="VideoBitrates.AutoStart"/>）。</summary>
    public static int BitrateInputValue(int currentMbps, int? effectiveMbps = null)
    {
        if (currentMbps == VideoBitrates.Auto)
        {
            return effectiveMbps is { } eff && VideoBitrates.IsValid(eff)
                ? Math.Min(eff, VideoBitrates.InputMax)
                : VideoBitrates.AutoStart;
        }
        return VideoBitrates.IsValid(currentMbps) ? Math.Min(currentMbps, VideoBitrates.InputMax) : VideoBitrates.Default;
    }

    /// <summary>宿主顶栏不支持输入框时（主程序 3.0.7 及更早）的码率下拉：自动与常用档位，加上当前值。</summary>
    public static List<UiSelectOption> BitrateOptions(int currentMbps) =>
        VideoBitrates.OptionsWith(currentMbps).Select(mbps => new UiSelectOption
        {
            Label = VideoBitrates.Label(mbps),
            Value = JsonSerializer.SerializeToElement(mbps)
        }).ToList();

    /// <summary>旧宿主顶栏用的码率下拉。</summary>
    public static UiItem BitrateSelect(int currentMbps) => new()
    {
        Key = "bitrate",
        Type = "select",
        Value = JsonSerializer.SerializeToElement(VideoBitrates.IsValidSelection(currentMbps) ? currentMbps : VideoBitrates.Default),
        Options = BitrateOptions(currentMbps)
    };

    private static UiItem WithLabel(UiItem item, string label)
    {
        item.Label = label;
        return item;
    }

    private static UiItem WithPlaceholder(UiItem item, string? placeholder)
    {
        item.Placeholder = placeholder;
        return item;
    }

    /// <param name="numberInTitle">宿主顶栏支持输入框（<see cref="UiFeatures.TitleNumber"/>，主程序 3.0.8 起）；否则码率用下拉。</param>
    public static UiPageSchema BuildViewerTitleBarSchema(int bitrateMbps, int bufferSeconds = PlayoutBufferSeconds.Default, bool chipsOnViewport = false, bool numberInTitle = true, int? effectiveMbps = null)
    {
        var schema = BuildViewerSchema(supportsPopout: false, bitrateMbps, viewportMessage: true, bufferSeconds, effectiveMbps: effectiveMbps);
        var toolbar = schema.Sections[0].Items;
        UiItem Take(string key) => toolbar.First(i => i.Key == key);
        var bitrate = numberInTitle ? Take("bitrate") : BitrateSelect(bitrateMbps);
        bitrate.Label = numberInTitle ? BitrateInputTip : Tr("码率", "Bitrate");
        bitrate.Placeholder = null;
        var buffer = Take("buffer");
        buffer.Label = Tr("缓存（抹平网络抖动，远控时自动切换为 0s）", "Buffer (smooths out network jitter; switches to 0s during remote control)");
        buffer.Placeholder = null;
        var titleItems = new List<UiItem>
        {
            new UiItem { Key = "viewer_status", Type = "chips", Value = JsonSerializer.SerializeToElement(new[] { new Chip(Tr("正在连接...", "Connecting...")) }) },
            new UiItem { Key = "viewer_codec", Type = "chips", Value = JsonSerializer.SerializeToElement(Array.Empty<Chip>()) }
        };
        if (numberInTitle) titleItems.Add(BitrateAutoButton(bitrateMbps == VideoBitrates.Auto));
        titleItems.Add(bitrate);
        titleItems.Add(buffer);
        // 图标开关：悬停提示为“开启 / 关闭 + label”，关闭时带叉号
        titleItems.Add(new UiItem { Key = "btn_mute", Type = "switch", Icon = UiIconNames.Volume, Label = Tr("声音", "Sound"), Value = JsonSerializer.SerializeToElement(true) });
        titleItems.Add(new UiItem { Key = "btn_control", Type = "switch", Icon = UiIconNames.Mouse, Label = Tr("远控", "Remote control"), Value = JsonSerializer.SerializeToElement(false) });
        titleItems.Add(new UiItem { Key = "btn_disconnect", Type = "button", Label = Tr("离开", "Leave"), Danger = true });
        schema.Sections[0] = new UiSection
        {
            Id = "title",
            Layout = "title",
            Items = titleItems
        };
        if (chipsOnViewport)
        {
            var title = schema.Sections[0].Items;
            var chips = title.Where(i => i.Type == "chips").ToList();
            title.RemoveAll(i => i.Type == "chips");
            foreach (var c in chips) c.Style = UiItemStyles.Overlay;
            schema.Sections[1].Items.AddRange(chips);
        }
        return schema;
    }

    internal static bool IsSharingTitleSetting(UiItem item) => item.Key is "fps" or "share_audio" or "allow_control";

    internal static UiSection BuildSharingToolbar(JsonElement status, IReadOnlyList<UiItem> settings, bool titleBar, bool sharing)
    {
        var items = new List<UiItem>
        {
            new() { Key = "share_status", Type = "chips", Value = status },
            new() { Key = "btn_share_panel", Type = "button", Label = Tr("共享屏幕", "Share screen"), Icon = UiIconNames.Monitor, Style = UiItemStyles.Accent }
        };
        if (titleBar && sharing)
        {
            foreach (var setting in settings.Where(IsSharingTitleSetting))
            {
                items.Add(new UiItem
                {
                    Key = setting.Key,
                    Type = setting.Key == "fps" ? "select" : "switch",
                    Icon = setting.Key switch
                    {
                        "share_audio" => UiIconNames.Volume,
                        "allow_control" => UiIconNames.Mouse,
                        _ => null
                    },
                    Label = setting.Label,
                    Subtitle = setting.Subtitle,
                    Disabled = setting.Disabled,
                    Value = setting.Value,
                    Options = setting.Options
                });
            }
        }

        return new UiSection { Id = "top", Layout = titleBar ? "title" : null, Compact = !titleBar, Items = items };
    }

    internal static void ConfigureViewerLayout(UiPageSchema schema, string session)
    {
        var canvas = schema.Sections.First(section => section.Id == "canvas");
        canvas.Layout = "viewer";
        canvas.Items.First(item => item.Type == "viewport").Value =
            JsonSerializer.SerializeToElement(new { message = ViewerConnectingMessage, session });
    }

    /// <param name="numberInput">宿主支持码率输入框（主程序 3.0.8 起）；旧宿主页面内工具栏里输入框排不进控件一行，改用下拉。</param>
    public static UiPageSchema BuildViewerSchema(bool supportsPopout, int bitrateMbps, bool viewportMessage = false, int bufferSeconds = PlayoutBufferSeconds.Default,
        bool numberInput = true, int? effectiveMbps = null)
    {
        var toolbar = new List<UiItem>
        {
            new() { Key = "viewer_status", Type = "status", Label = Tr("状态", "Status"), Value = JsonSerializer.SerializeToElement(Tr("正在连接...", "Connecting...")) }
        };
        if (numberInput) toolbar.Add(BitrateAutoButton(bitrateMbps == VideoBitrates.Auto));
        toolbar.Add(
            numberInput
                ? WithLabel(BitrateInput(bitrateMbps, effectiveMbps), viewportMessage ? string.Empty : Tr("码率（Mbps）", "Bitrate (Mbps)"))
                : WithPlaceholder(WithLabel(BitrateSelect(bitrateMbps), viewportMessage ? string.Empty : Tr("码率", "Bitrate")), viewportMessage ? Tr("码率", "Bitrate") : null));
        toolbar.AddRange(
        [
            new()
            {
                Key = "buffer",
                Type = "select",
                Label = viewportMessage ? string.Empty : Tr("缓存", "Buffer"),
                Placeholder = viewportMessage ? Tr("缓存", "Buffer") : null,
                Value = JsonSerializer.SerializeToElement(PlayoutBufferSeconds.Normalize(bufferSeconds)),
                Options = PlayoutBufferSeconds.Options.Select(s => new UiSelectOption
                {
                    Label = PlayoutBufferSeconds.Label(s),
                    Value = JsonSerializer.SerializeToElement(s)
                }).ToList()
            },
            new() { Key = "btn_mute", Type = "button", Label = Tr("静音", "Mute") },
            new() { Key = "btn_control", Type = "button", Label = Tr("远控", "Remote control") }
        ]);
        if (!viewportMessage)
        {
            toolbar.Insert(toolbar.FindIndex(i => i.Key == "btn_mute"), new UiItem { Key = "control_hint", Type = "status", Label = Tr("远控方式", "Control mode"), Value = JsonSerializer.SerializeToElement(ControlModeHint) });
        }
        if (supportsPopout)
        {
            toolbar.Add(new UiItem { Key = "btn_popout", Type = "button", Label = PopoutButtonLabel(false) });
        }
        toolbar.Add(new UiItem { Key = "btn_disconnect", Type = "button", Label = Tr("离开", "Leave"), Danger = true });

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
                        new UiItem
                        {
                            Key = "main_canvas", Type = "viewport", Label = Tr("远程画面", "Remote screen"),
                            Value = viewportMessage ? JsonSerializer.SerializeToElement(new { message = ViewerConnectingMessage }) : (JsonElement?)null
                        }
                    ]
                }
            ]
        };
    }
}
