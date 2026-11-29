namespace EasyTierExt.Tests;

/// <summary>
/// 异步测试里等待条件成立。不要在 async 测试里用 <see cref="SpinWait.SpinUntil(Func{bool}, TimeSpan)"/>：
/// 它同步占住一个线程池线程直到超时，整套测试并行运行时多个这样的等待会让线程池饥饿，
/// 被测服务端的异步续体（读控制消息、发送应答）排不上队，条件在超时内永远不成立，测试偶发失败。
/// </summary>
internal static class TestWait
{
    /// <summary>每 10 毫秒检查一次 <paramref name="condition"/>，在 <paramref name="timeout"/> 内成立返回 true。</summary>
    public static async Task<bool> UntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (condition()) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(10);
        }
    }
}
