using McpShare.Model;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class McpShareOfflineDeviceTests
{
    private const string SelfId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Dev1Id = "11111111111111111111111111111111";
    private const string Dev2Id = "22222222222222222222222222222222";

    [Fact]
    public void KnownDevices_SameIpAndName_DifferentDeviceIds_AreKeptSeparate()
    {
        var now = DateTimeOffset.UtcNow;
        var settings = new Settings
        {
            KnownDevices =
            [
                new KnownDevice { Id = Dev1Id, Name = "Gaming", Ip = "10.10.0.2", LastSeenUtc = now.AddMinutes(-10) },
                new KnownDevice { Id = Dev2Id, Name = "Gaming", Ip = "10.10.0.2", LastSeenUtc = now }
            ]
        };

        settings.Normalize();

        Assert.Equal(2, settings.KnownDevices.Count);
        Assert.Contains(settings.KnownDevices, d => d.Id == Dev1Id);
        Assert.Contains(settings.KnownDevices, d => d.Id == Dev2Id);
    }

    [Fact]
    public void DeletedDeviceRecord_ExpiresAfterThreeDays()
    {
        var t0 = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var rec = new DeletedDeviceRecord { Id = Dev1Id, Name = "OldPC", DeletedAtUtc = t0 };

        Assert.True(rec.IsActiveDeletion);
        Assert.False(rec.IsExpired(t0.AddDays(2).AddHours(23)));
        Assert.True(rec.IsExpired(t0.AddDays(3)));
    }

    [Fact]
    public void DeletedDeviceSync_PropagatesDeleteRestorePurge_AndNeverDeletesSelf()
    {
        var t0 = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        var local = new List<DeletedDeviceRecord>();

        // 1. 对端删除 Dev1，并尝试带入本机 SelfId（应忽略 SelfId）
        var incomingDelete = new List<DeletedDeviceRecord>
        {
            new() { Id = Dev1Id, Name = "Gaming", Ip = "10.10.0.2", DeletedAtUtc = t0, DeletedBy = Dev2Id },
            new() { Id = SelfId, Name = "Me", Ip = "10.10.0.1", DeletedAtUtc = t0, DeletedBy = Dev2Id }
        };
        var r1 = DeletedDeviceSync.Merge(local, incomingDelete, SelfId, t0.AddMinutes(1));
        Assert.True(r1.Changed);
        Assert.Equal([Dev1Id], r1.NewlyDeletedIds);
        Assert.Empty(r1.NewlyRestoredIds);
        Assert.Single(local);
        Assert.Equal(Dev1Id, local[0].Id);

        // 2. 对端从垃圾桶恢复 Dev1
        var incomingRestore = new List<DeletedDeviceRecord>
        {
            new() { Id = Dev1Id, Name = "Gaming", Ip = "10.10.0.2", DeletedAtUtc = t0, RestoredAtUtc = t0.AddMinutes(5), DeletedBy = Dev2Id }
        };
        var r2 = DeletedDeviceSync.Merge(local, incomingRestore, SelfId, t0.AddMinutes(6));
        Assert.True(r2.Changed);
        Assert.Empty(r2.NewlyDeletedIds);
        Assert.Equal([Dev1Id], r2.NewlyRestoredIds);
        Assert.False(local[0].IsActiveDeletion);

        // 3. 再次删除并手动彻底删除（Purged = true）
        var incomingPurge = new List<DeletedDeviceRecord>
        {
            new() { Id = Dev1Id, Name = "Gaming", Ip = "10.10.0.2", DeletedAtUtc = t0.AddMinutes(10), RestoredAtUtc = t0.AddMinutes(5), Purged = true, DeletedBy = Dev2Id }
        };
        var r3 = DeletedDeviceSync.Merge(local, incomingPurge, SelfId, t0.AddMinutes(11));
        Assert.True(r3.Changed);
        Assert.Equal([Dev1Id], r3.NewlyDeletedIds);
        Assert.True(local[0].IsActiveDeletion);
        Assert.True(local[0].Purged);

        // 4. 超过 3 天自动过期清除
        Assert.True(DeletedDeviceSync.PruneExpired(local, t0.AddDays(3).AddMinutes(11)));
        Assert.Empty(local);
    }

    [Fact]
    public void InferDeviceNameFromBinding_StripsShellAndServicePrefix()
    {
        Assert.Equal("osakastar", McpShare.McpShareApp.InferDeviceNameFromBinding("full-shell-access-for-cli-osakastar", "shell", Dev1Id));
        Assert.Equal("gaming", McpShare.McpShareApp.InferDeviceNameFromBinding("tripo-gaming", "tripo", Dev1Id));
        Assert.Equal("11111111", McpShare.McpShareApp.InferDeviceNameFromBinding("unknown-entry", "other", Dev1Id));
    }
}
