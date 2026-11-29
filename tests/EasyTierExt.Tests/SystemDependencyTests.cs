using Xunit;
using EasyTierExt.PluginKit.Setup;

namespace EasyTierExt.Tests;

public sealed class SystemDependencyTests
{
    [Fact]
    public void PlanLinux_Apt_InstallsAndAddsGroups_InOnePkexecCall()
    {
        var plan = SystemDependencyPlanner.PlanLinux(
            [SystemDependency.Ffmpeg, SystemDependency.VaapiIntel, SystemDependency.Ffmpeg],
            LinuxPackageManager.Apt, ["render", "video"], "alice");

        Assert.Equal(new[] { "ffmpeg", "intel-media-va-driver" }, plan.Packages);
        Assert.True(plan.NeedsAdmin);
        Assert.Equal(new[] { "pkexec", "sh", "-c" }, plan.Command.Take(3));
        Assert.Equal(4, plan.Command.Count);
        var script = plan.Command[3];
        Assert.Contains("apt-get update", script);
        Assert.Contains("apt-get install -y ffmpeg intel-media-va-driver", script);
        Assert.Contains("usermod -aG render alice", script);
        Assert.Contains("usermod -aG video alice", script);
        Assert.Contains("重新登录", plan.Summary);
        Assert.Empty(plan.Manual);
    }

    [Theory]
    [InlineData(LinuxPackageManager.Dnf, "dnf install -y libXtst")]
    [InlineData(LinuxPackageManager.Zypper, "zypper --non-interactive install libXtst6")]
    [InlineData(LinuxPackageManager.Pacman, "pacman -S --noconfirm --needed libxtst")]
    public void PlanLinux_UsesDistroCommand(LinuxPackageManager pm, string expected)
    {
        var plan = SystemDependencyPlanner.PlanLinux([SystemDependency.LibXtst], pm, [], "bob");
        Assert.Equal(expected, plan.Command[3]);
    }

    [Fact]
    public void PlanLinux_FedoraFfmpeg_IsManualOnly()
    {
        var plan = SystemDependencyPlanner.PlanLinux([SystemDependency.Ffmpeg], LinuxPackageManager.Dnf, [], "bob");
        Assert.False(plan.CanRun);
        Assert.Contains(plan.Manual, m => m.Contains("RPM Fusion"));
    }

    [Fact]
    public void PlanLinux_UnknownPackageManager_IsManual_ButGroupsStillFixable()
    {
        var plan = SystemDependencyPlanner.PlanLinux([SystemDependency.Ffmpeg], LinuxPackageManager.None, ["render"], "bob");
        Assert.Empty(plan.Packages);
        Assert.Single(plan.Manual);
        Assert.True(plan.CanRun);
        Assert.Contains("usermod -aG render bob", plan.Command[3]);
    }

    [Theory]
    [InlineData("bob; rm -rf /")]
    [InlineData("-o")]
    [InlineData("$(id)")]
    [InlineData("")]
    public void PlanLinux_RejectsUnsafeUserName(string user)
    {
        var plan = SystemDependencyPlanner.PlanLinux([], LinuxPackageManager.Apt, ["render"], user);
        Assert.False(plan.CanRun);
    }

    [Fact]
    public void PlanMac_UsesBrew_WithoutAdmin()
    {
        var plan = SystemDependencyPlanner.PlanMac([SystemDependency.Ffmpeg], "/opt/homebrew/bin/brew");
        Assert.Equal(new[] { "/opt/homebrew/bin/brew", "install", "ffmpeg" }, plan.Command);
        Assert.False(plan.NeedsAdmin);
    }

    [Fact]
    public void PlanMac_NoBrew_ExplainsHowToGetIt()
    {
        var plan = SystemDependencyPlanner.PlanMac([SystemDependency.Ffmpeg], null);
        Assert.False(plan.CanRun);
        Assert.Contains(plan.Manual, m => m.Contains("brew.sh"));
    }

    [Fact]
    public void DetectLinuxPackageManager_PrefersApt()
    {
        Assert.Equal(LinuxPackageManager.Apt, SystemDependencyInstaller.DetectLinuxPackageManager(n => n is "apt-get" or "dnf" ? "/usr/bin/" + n : null));
        Assert.Equal(LinuxPackageManager.Pacman, SystemDependencyInstaller.DetectLinuxPackageManager(n => n == "pacman" ? "/usr/bin/pacman" : null));
        Assert.Equal(LinuxPackageManager.None, SystemDependencyInstaller.DetectLinuxPackageManager(_ => null));
    }

    private static SystemView FakeLinux(
        Dictionary<string, string> vendors,
        string[]? files = null,
        bool renderAccessible = true,
        string[]? missingLibs = null) => new()
        {
            ListFiles = (dir, _) => dir == "/dev/dri" ? [.. vendors.Keys.Select(k => "/dev/dri/" + k)] : [],
            ReadText = path => vendors.FirstOrDefault(v => path == $"/sys/class/drm/{v.Key}/device/vendor").Value is { } id ? id + "\n" : null,
            FileExists = path => files?.Contains(path) == true,
            CanOpenReadWrite = _ => renderAccessible,
            CanLoadLibrary = name => missingLibs?.Contains(name) != true
        };

    [Fact]
    public void ScreenShareLinux_IntelWithoutDriver_NeedsBothIntelDrivers_AndGroups()
    {
        var view = FakeLinux(new() { ["renderD128"] = "0x8086" }, renderAccessible: false, missingLibs: ["libXtst.so.6"]);
        var check = SystemDependencyProbe.ScreenShareLinux(view, ffmpegFound: false, isX11: true);

        Assert.Equal(new[] { SystemDependency.Ffmpeg, SystemDependency.VaapiIntel, SystemDependency.VaapiIntelLegacy, SystemDependency.LibXtst }, check.Missing);
        Assert.Equal(new[] { "render", "video" }, check.AddToGroups);
        Assert.True(check.HasFixable);
        Assert.Contains("ffmpeg", check.Describe());
    }

    [Fact]
    public void ScreenShareLinux_AmdWithDriver_AndAccess_IsComplete()
    {
        var view = FakeLinux(new() { ["renderD128"] = "0x1002" }, files: ["/usr/lib64/dri/radeonsi_drv_video.so"]);
        var check = SystemDependencyProbe.ScreenShareLinux(view, ffmpegFound: true, isX11: false);
        Assert.False(check.HasFixable);
        Assert.Empty(check.Notes);
    }

    [Fact]
    public void ScreenShareLinux_NvidiaWithoutDriver_OnlyNotes()
    {
        var view = FakeLinux(new() { ["renderD128"] = "0x10de" });
        var check = SystemDependencyProbe.ScreenShareLinux(view, ffmpegFound: true, isX11: false);
        Assert.False(check.HasFixable);
        Assert.Single(check.Notes);
    }

    [Fact]
    public void ClipboardLinux_PicksToolBySession()
    {
        Assert.Equal(new[] { SystemDependency.WlClipboard }, SystemDependencyProbe.ClipboardLinux(true, _ => null).Missing);
        Assert.Equal(new[] { SystemDependency.Xclip }, SystemDependencyProbe.ClipboardLinux(false, _ => null).Missing);
        Assert.False(SystemDependencyProbe.ClipboardLinux(false, n => n == "xsel" ? "/usr/bin/xsel" : null).HasFixable);
    }

    [Fact]
    public void EveryDependency_HasPackageOnApt_AndPacman()
    {
        foreach (var dep in Enum.GetValues<SystemDependency>())
        {
            Assert.NotNull(SystemDependencyPlanner.LinuxPackagesFor(dep, LinuxPackageManager.Apt));
            Assert.NotNull(SystemDependencyPlanner.LinuxPackagesFor(dep, LinuxPackageManager.Pacman));
        }
    }
}
