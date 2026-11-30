using EasyTierExt.HostCore.Configuration;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class SingleInstanceGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "et-single-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void SecondAcquire_FailsWhileFirstHeld_AndSucceedsAfterRelease()
    {
        var first = SingleInstanceGuard.TryAcquire(_root);
        Assert.NotNull(first);
        Assert.True(SingleInstanceGuard.IsHeldByAnother(_root));
        Assert.Null(SingleInstanceGuard.TryAcquire(_root));

        first!.Dispose();
        Assert.False(SingleInstanceGuard.IsHeldByAnother(_root));
        using var second = SingleInstanceGuard.TryAcquire(_root);
        Assert.NotNull(second);
    }

    [Fact]
    public async Task Acquire_WaitsForPreviousInstanceToExit()
    {
        var first = SingleInstanceGuard.TryAcquire(_root)!;
        var waiting = Task.Run(() => SingleInstanceGuard.TryAcquire(_root, TimeSpan.FromSeconds(10)));
        await Task.Delay(500);
        Assert.False(waiting.IsCompleted);
        first.Dispose();
        using var acquired = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(acquired);
    }

    [Fact]
    public async Task Signal_ActivatesRunningInstance()
    {
        using var guard = SingleInstanceGuard.TryAcquire(_root)!;
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        guard.StartListening(() => activated.TrySetResult());

        Assert.True(await Task.Run(() => SingleInstanceGuard.TrySignalExisting(_root, TimeSpan.FromSeconds(5))));
        await activated.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 可以多次唤醒
        activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(await Task.Run(() => SingleInstanceGuard.TrySignalExisting(_root, TimeSpan.FromSeconds(5))));
        await activated.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Signal_WithoutRunningInstance_ReturnsFalse()
    {
        Assert.False(SingleInstanceGuard.TrySignalExisting(_root, TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public void PipeName_DependsOnDataRoot()
    {
        Assert.Equal(SingleInstanceGuard.PipeName(_root), SingleInstanceGuard.PipeName(_root + Path.DirectorySeparatorChar));
        Assert.NotEqual(SingleInstanceGuard.PipeName(_root), SingleInstanceGuard.PipeName(_root + "-other"));
    }
}
