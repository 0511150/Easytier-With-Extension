using ClipboardShare.Clipboard;
#if WINDOWS
using ClipboardShare.Platform.Windows;
#endif
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>剪贴板共享与截图工具防冲突策略（无锁预检、退避重试、写入防抖与去重回环防护）。</summary>
public sealed class ClipboardShareScreenshotTests
{
#if WINDOWS
    [Fact]
    public void ShouldOpenForRead_SkipsOwnExcludedAndEmptyWithoutOpeningClipboard()
    {
        Assert.False(ClipboardMonitor.ShouldOpenForRead(hasOwnMarker: true, hasExcludeFormat: false, hasSyncableFormat: true));
        Assert.False(ClipboardMonitor.ShouldOpenForRead(hasOwnMarker: false, hasExcludeFormat: true, hasSyncableFormat: true));
        Assert.False(ClipboardMonitor.ShouldOpenForRead(hasOwnMarker: false, hasExcludeFormat: false, hasSyncableFormat: false));
        Assert.True(ClipboardMonitor.ShouldOpenForRead(hasOwnMarker: false, hasExcludeFormat: false, hasSyncableFormat: true));
    }

    [Fact]
    public void RetryDelayMs_BacksOffProgressivelyAndStopsAfterLimit()
    {
        Assert.True(ClipboardMonitor.ReadDebounceMs >= 200);
        uint prev = 0;
        int attempts = 0;
        for (int i = 1; i <= 20; i++)
        {
            uint d = ClipboardMonitor.RetryDelayMs(i);
            if (d == 0) break;
            Assert.True(d >= prev, $"退避间隔应单调不减：{prev} -> {d}");
            prev = d;
            attempts++;
        }
        Assert.InRange(attempts, 5, 10);
        Assert.Equal(0u, ClipboardMonitor.RetryDelayMs(0));
        Assert.Equal(0u, ClipboardMonitor.RetryDelayMs(attempts + 1));
    }
#endif

    [Fact]
    public void ChangeTracker_RecognizesReencodedOwnScreenshotWithinGraceWindow()
    {
        var tracker = new ClipboardChangeTracker(ownWriteGraceMs: 2_000);
        string writtenKey = ClipboardChangeTracker.ImageKey([0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4, 5]);
        tracker.MarkOwnWrite(writtenKey, (1920, 1080), nowMs: 1_000);

        // Windows 剪贴板历史或截图工具在 2 秒内用相同分辨率重新编码重写，不得触发回环广播
        string reencodedKey = ClipboardChangeTracker.ImageKey([0x89, 0x50, 0x4E, 0x47, 9, 8, 7, 6, 5]);
        Assert.Equal(ClipboardObservation.OwnWrite, tracker.Observe(reencodedKey, (1920, 1080), nowMs: 1_500));

        // 超过保护期后用户截取了新的同分辨率截图，应正常识别为新复制
        string newShotKey = ClipboardChangeTracker.ImageKey([0x89, 0x50, 0x4E, 0x47, 4, 4, 4, 4, 4]);
        Assert.Equal(ClipboardObservation.New, tracker.Observe(newShotKey, (1920, 1080), nowMs: 5_000));
    }
}
