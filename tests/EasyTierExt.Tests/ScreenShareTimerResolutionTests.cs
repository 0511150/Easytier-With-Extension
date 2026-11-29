#if WINDOWS
using ScreenShare.Platform.Windows;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>共享端只在有观众时持有 1ms 系统定时器精度：申请 / 释放成对，不重复申请，失败后不再重试。</summary>
public class ScreenShareTimerResolutionTests
{
    private sealed class FakeTimer
    {
        public int Begins;
        public int Ends;
        public bool Succeed = true;
        public uint LastPeriod;

        public bool Begin(uint period)
        {
            Begins++;
            LastPeriod = period;
            return Succeed;
        }

        public void End(uint period)
        {
            Ends++;
            LastPeriod = period;
        }
    }

    [Fact]
    public void HoldsOnlyWhileWanted_AndPairsBeginWithEnd()
    {
        var fake = new FakeTimer();
        using (var hold = new TimerResolutionHold(1, fake.Begin, fake.End))
        {
            // 没有观众：不申请
            hold.Set(false);
            Assert.False(hold.IsHeld);
            Assert.Equal(0, fake.Begins);

            // 有观众：申请一次，持续有观众时不重复申请
            hold.Set(true);
            hold.Set(true);
            Assert.True(hold.IsHeld);
            Assert.Equal(1, fake.Begins);
            Assert.Equal(1u, fake.LastPeriod);

            // 观众都走了：释放
            hold.Set(false);
            Assert.False(hold.IsHeld);
            Assert.Equal(1, fake.Ends);

            hold.Set(true);
            Assert.Equal(2, fake.Begins);
        }
        // 共享结束时仍持有：Dispose 释放
        Assert.Equal(2, fake.Ends);
    }

    [Fact]
    public void FailedRequest_IsNotRetried_AndNeverEnded()
    {
        var fake = new FakeTimer { Succeed = false };
        var hold = new TimerResolutionHold(1, fake.Begin, fake.End);
        hold.Set(true);
        hold.Set(true);
        hold.Set(false);
        hold.Dispose();
        Assert.Equal(1, fake.Begins);
        Assert.Equal(0, fake.Ends);
        Assert.False(hold.IsHeld);
    }

    [Fact]
    public void RealWinmm_RequestAndRelease_DoNotThrow()
    {
        using var hold = new TimerResolutionHold(1);
        hold.Set(true);
        hold.Set(false);
        hold.Set(true);
    }
}
#endif
