using ClipboardShare.Engine;
using EasyTierExt.Contracts.Ipc;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare;

/// <summary>剪贴板共享的一次性提示文字（一行、精简，主程序支持时作为顶栏通知显示，见插件开发规范“通知”一节）。</summary>
public static class ClipNotices
{
    /// <summary>发起共享的结果与级别。</summary>
    public static (string Text, string Severity) PairResult(string name, PairResult result) => result switch
    {
        Engine.PairResult.Accepted => (Tr($"{name} 已同意共享", $"{name} accepted sharing"), UiNotifySeverities.Success),
        Engine.PairResult.Rejected => (Tr($"{name} 拒绝了共享请求", $"{name} declined the share request"), UiNotifySeverities.Warning),
        Engine.PairResult.Timeout => (Tr($"{name} 未在 60 秒内同意", $"{name} didn't accept within 60 seconds"), UiNotifySeverities.Warning),
        Engine.PairResult.Busy => (Tr($"{name} 正忙，请稍后再试", $"{name} is busy. Try again later"), UiNotifySeverities.Warning),
        Engine.PairResult.Paused => (Tr($"{name} 已关闭同步", $"{name} has sync turned off"), UiNotifySeverities.Warning),
        Engine.PairResult.Unreachable => (Tr($"无法连接 {name}", $"Can't connect to {name}"), UiNotifySeverities.Error),
        _ => (Tr($"向 {name} 发起共享失败", $"Couldn't send a share request to {name}"), UiNotifySeverities.Error)
    };
}
