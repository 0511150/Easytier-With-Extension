using System.Text.Json;
using MouseShare.Engine;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class MouseShareMonitorMenuTests
{
    private static readonly int[] Percents = [100, 125, 150];

    [Fact]
    public void Build_AutoMode_ChecksFollowSystem_AndListsSizesAndScales()
    {
        var menu = MonitorMenu.Build("1 · 台式机（本机）", "2560 × 1440 · 系统缩放 100%", new MonitorSetting(), 26.6, Percents);
        var json = JsonSerializer.SerializeToElement(menu);

        Assert.Equal("1 · 台式机（本机）", json[0].GetProperty("label").GetString());
        Assert.True(json[0].GetProperty("disabled").GetBoolean());
        Assert.True(json[2].GetProperty("separator").GetBoolean());
        Assert.Equal("scale:auto", json[3].GetProperty("id").GetString());
        Assert.True(json[3].GetProperty("checked").GetBoolean());

        var sizes = json[4].GetProperty("items").EnumerateArray().ToList();
        Assert.False(json[4].GetProperty("checked").GetBoolean());
        Assert.Contains(sizes, s => s.GetProperty("id").GetString() == "inches:27.0");
        // 按分辨率估计的尺寸不在常见列表里时加入并注明
        Assert.Contains(sizes, s => s.GetProperty("id").GetString() == "inches:26.6" && s.GetProperty("label").GetString()!.Contains("估计"));
        Assert.All(sizes, s => Assert.False(s.GetProperty("checked").GetBoolean()));

        var scales = json[5].GetProperty("items").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToList();
        Assert.Equal(new[] { "scale:100", "scale:125", "scale:150" }, scales);
    }

    [Fact]
    public void Build_SizeAndScaleModes_CheckCurrentChoice()
    {
        var size = JsonSerializer.SerializeToElement(MonitorMenu.Build("t", "r", new MonitorSetting { Mode = MonitorSetting.ModeSize, Inches = 27 }, 24, Percents));
        Assert.False(size[3].GetProperty("checked").GetBoolean());
        Assert.True(size[4].GetProperty("checked").GetBoolean());
        Assert.Contains("27", size[4].GetProperty("label").GetString());
        Assert.Single(size[4].GetProperty("items").EnumerateArray(), s => s.GetProperty("checked").GetBoolean());

        var scale = JsonSerializer.SerializeToElement(MonitorMenu.Build("t", "r", new MonitorSetting { Mode = MonitorSetting.ModeScale, ScalePercent = 125 }, 24, Percents));
        Assert.True(scale[5].GetProperty("checked").GetBoolean());
        var checkedScale = Assert.Single(scale[5].GetProperty("items").EnumerateArray(), s => s.GetProperty("checked").GetBoolean());
        Assert.Equal("scale:125", checkedScale.GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("scale:auto", "auto", null)]
    [InlineData("scale:150", "150", null)]
    [InlineData("inches:27.0", null, 27.0)]
    public void TryParse_Valid(string id, string? scale, double? inches)
    {
        Assert.True(MonitorMenu.TryParse(id, out var s, out var i));
        Assert.Equal(scale, s);
        Assert.Equal(inches, i);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("scale:-5")]
    [InlineData("scale:abc")]
    [InlineData("inches:1")]
    [InlineData("inches:NaN")]
    [InlineData("other")]
    public void TryParse_Invalid(string? id)
    {
        Assert.False(MonitorMenu.TryParse(id, out _, out _));
    }
}
