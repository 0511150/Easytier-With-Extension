using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Streaming;

/// <summary>
/// 屏幕共享的一次性提示（主程序支持 <c>ui.notify</c> 时作为顶栏通知显示，见插件开发规范“通知”一节）：一行、精简、不带句号。
/// 协议里给用户看的原因（<see cref="ScreenShareProtocol"/> 的消息、对方发来的 error）较长，弹通知前用 <see cref="Brief"/> 缩短；
/// 旧主程序上仍按原文显示在页面里。
/// </summary>
public static class ScreenShareNotices
{
    public static string SelectWindowFirst => Tr("请先选择要共享的窗口", "Select a window to share first");
    public static string CaptureTargetClosed => Tr("共享窗口已关闭，已停止共享", "The shared window was closed, sharing stopped");

    /// <summary>
    /// 进入页面时的平台提示合成一行短通知：说明性的（如“将使用 H.264 软件编码共享”）只取标题，共享与观看的编码提示合并为一句，
    /// 详情在顶栏 / 浮层的能力标签悬停提示里；需要处理的（警告）为“标题：第一句原因”。
    /// </summary>
    public static string PlatformSummary(IReadOnlyList<ScreenShare.Platform.PlatformNotice> notices)
    {
        var parts = new List<string>();
        var infos = notices.Where(n => n.Severity == ScreenShare.Platform.NoticeSeverity.Info).Select(n => n.Title).ToList();
        if (infos.Count > 1 && infos.All(t => IsEnglish ? t.Contains(" with H.264", StringComparison.Ordinal) : t.StartsWith("将使用 H.264", StringComparison.Ordinal)))
        {
            parts.Add(infos.Any(t => t.Contains(Tr("软件", "software"), StringComparison.Ordinal))
                ? Tr("将使用 H.264 软件编解码", "Using H.264 software encoding / decoding")
                : Tr("将使用 H.264 编解码", "Using H.264"));
        }
        else
        {
            parts.AddRange(infos);
        }
        parts.AddRange(notices.Where(n => n.Severity != ScreenShare.Platform.NoticeSeverity.Info).Select(n => Tr($"{n.Title}：{Brief(n.Message)}", $"{n.Title}: {Brief(n.Message)}")));
        return string.Join(Tr(" ｜ ", " | "), parts);
    }

    /// <summary>观看断开 / 连接失败的原因 → 一行通知：常见原因换成短句，其余去掉括号里的补充说明、换行与句末标点。</summary>
    public static string Brief(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return Tr("观看已断开", "Viewing disconnected");
        switch (message)
        {
            case ScreenShareProtocol.RemoteClosedMessage: return Tr("对方已停止共享", "The other device stopped sharing");
            case ScreenShareProtocol.ConnectFailedMessage: return Tr("无法连接对方的屏幕共享", "Can't connect to the other device's Screen Share");
            case ScreenShareProtocol.SharerTooOldMessage: return Tr("对方的插件版本过旧", "The other device's plugin is too old");
        }
        if (ScreenShareProtocol.IsViewerTooOld(message)) return Tr("对方的插件版本过旧", "The other device's plugin is too old");
        if (message == ScreenShareProtocol.NoDecoderMessage) return Tr("本机不支持 H.265 / H.264 解码", "This device can't decode H.265 / H.264");
        string text = ScreenShareUi.OneLine(ScreenShareProtocol.Localize(message));
        int paren = text.IndexOf('（');
        if (paren > 0) text = text[..paren];
        // 多句时只取第一句
        int stop = text.IndexOfAny(['。', '！', '；']);
        if (stop > 0) text = text[..stop];
        // 英文（本机为英文或对方发来英文）：去掉 " (" 起的补充说明，只取第一句
        if (!text.Any(c => c >= '一' && c <= '鿿'))
        {
            int p = text.IndexOf(" (", StringComparison.Ordinal);
            if (p > 0) text = text[..p];
            foreach (var end in new[] { ". ", "; " })
            {
                int i = text.IndexOf(end, StringComparison.Ordinal);
                if (i > 0) text = text[..i];
            }
        }
        text = text.Trim().TrimEnd('。', '，', '.', ' ');
        return text.Length == 0 ? Tr("观看已断开", "Viewing disconnected") : text;
    }
}
