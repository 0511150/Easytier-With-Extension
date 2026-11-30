using ClipboardShare.Engine;
using EasyTierExt.Contracts.Ipc;

namespace ClipboardShare;

/// <summary>剪贴板共享的一次性提示文字（一行、精简，主程序支持时作为顶栏通知显示，见插件开发规范“通知”一节）。</summary>
public static class ClipNotices
{
    /// <summary>发起共享的结果与级别。</summary>
    public static (string Text, string Severity) PairResult(string name, PairResult result) => result switch
    {
        Engine.PairResult.Accepted => ($"{name} 已同意共享", UiNotifySeverities.Success),
        Engine.PairResult.Rejected => ($"{name} 拒绝了共享请求", UiNotifySeverities.Warning),
        Engine.PairResult.Timeout => ($"{name} 未在 60 秒内同意", UiNotifySeverities.Warning),
        Engine.PairResult.Busy => ($"{name} 正忙，请稍后再试", UiNotifySeverities.Warning),
        Engine.PairResult.Paused => ($"{name} 已关闭同步", UiNotifySeverities.Warning),
        Engine.PairResult.Unreachable => ($"无法连接 {name}", UiNotifySeverities.Error),
        _ => ($"向 {name} 发起共享失败", UiNotifySeverities.Error)
    };
}
