namespace ScreenShare.Streaming;

/// <summary>
/// 屏幕共享的一次性提示（主程序支持 <c>ui.notify</c> 时作为顶栏通知显示，见插件开发规范“通知”一节）：一行、精简、不带句号。
/// 协议里给用户看的原因（<see cref="ScreenShareProtocol"/> 的消息、对方发来的 error）较长，弹通知前用 <see cref="Brief"/> 缩短；
/// 旧主程序上仍按原文显示在页面里。
/// </summary>
public static class ScreenShareNotices
{
    public const string SelectWindowFirst = "请先选择要共享的窗口";
    public const string CaptureTargetClosed = "共享窗口已关闭，已停止共享";

    /// <summary>
    /// 进入页面时的平台提示合成一行短通知：说明性的（如“将使用 H.264 软件编码共享”）只取标题，共享与观看的编码提示合并为一句，
    /// 详情在顶栏 / 浮层的能力标签悬停提示里；需要处理的（警告）为“标题：第一句原因”。
    /// </summary>
    public static string PlatformSummary(IReadOnlyList<ScreenShare.Platform.PlatformNotice> notices)
    {
        var parts = new List<string>();
        var infos = notices.Where(n => n.Severity == ScreenShare.Platform.NoticeSeverity.Info).Select(n => n.Title).ToList();
        if (infos.Count > 1 && infos.All(t => t.StartsWith("将使用 H.264", StringComparison.Ordinal)))
        {
            parts.Add(infos.Any(t => t.Contains("软件", StringComparison.Ordinal)) ? "将使用 H.264 软件编解码" : "将使用 H.264 编解码");
        }
        else
        {
            parts.AddRange(infos);
        }
        parts.AddRange(notices.Where(n => n.Severity != ScreenShare.Platform.NoticeSeverity.Info).Select(n => $"{n.Title}：{Brief(n.Message)}"));
        return string.Join(" ｜ ", parts);
    }

    /// <summary>观看断开 / 连接失败的原因 → 一行通知：常见原因换成短句，其余去掉括号里的补充说明、换行与句末标点。</summary>
    public static string Brief(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "观看已断开";
        switch (message)
        {
            case ScreenShareProtocol.RemoteClosedMessage: return "对方已停止共享";
            case ScreenShareProtocol.ConnectFailedMessage: return "无法连接对方的屏幕共享";
            case ScreenShareProtocol.SharerTooOldMessage:
            case ScreenShareProtocol.ViewerTooOldMessage: return "对方的插件版本过旧";
            case ScreenShareProtocol.NoDecoderMessage: return "本机不支持 H.265 / H.264 解码";
        }
        string text = ScreenShareUi.OneLine(message);
        int paren = text.IndexOf('（');
        if (paren > 0) text = text[..paren];
        // 多句时只取第一句
        int stop = text.IndexOfAny(['。', '！', '；']);
        if (stop > 0) text = text[..stop];
        text = text.Trim().TrimEnd('。', '，', '.', ' ');
        return text.Length == 0 ? "观看已断开" : text;
    }
}
