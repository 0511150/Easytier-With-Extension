using Avalonia;
using EasyTierExt.App;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>主窗口初始尺寸按所在屏幕工作区收紧（Width / Height 为客户区 DIP，不含标题栏）。</summary>
public class MainWindowInitialSizeTests
{
    private static readonly Size Desired = new(1140, 740);
    private static readonly Size Minimum = new(720, 520);

    [Fact]
    public void LargeWorkingArea_KeepsDefaultSize()
    {
        // 1920×1080、100% 缩放，任务栏 40px
        Assert.Equal(Desired, MainWindow.FitToWorkingArea(Desired, Minimum, new PixelRect(0, 0, 1920, 1040), 1.0));
        // 2560×1440、125%
        Assert.Equal(Desired, MainWindow.FitToWorkingArea(Desired, Minimum, new PixelRect(0, 0, 2560, 1392), 1.25));
    }

    [Fact]
    public void HighScaling_On1080p_FitsWindowAndTitleBarIntoWorkingArea()
    {
        // 1920×1080、150% 缩放，任务栏 72px：工作区 1280×672 DIP
        var fitted = MainWindow.FitToWorkingArea(Desired, Minimum, new PixelRect(0, 0, 1920, 1008), 1.5);
        Assert.Equal(1140, fitted.Width);
        Assert.True(fitted.Height + MainWindow.WindowChromeAllowance.Height <= 672);
        Assert.True(fitted.Height >= Minimum.Height);
    }

    [Fact]
    public void WorkingAreaOnSecondaryMonitor_UsesItsSizeNotOrigin()
    {
        var fitted = MainWindow.FitToWorkingArea(Desired, Minimum, new PixelRect(1920, -200, 1366, 728), 1.0);
        Assert.Equal(1140, fitted.Width);
        Assert.Equal(728 - MainWindow.WindowChromeAllowance.Height, fitted.Height);
    }

    [Fact]
    public void TinyWorkingArea_NeverGoesBelowMinimumSize()
    {
        Assert.Equal(Minimum, MainWindow.FitToWorkingArea(Desired, Minimum, new PixelRect(0, 0, 800, 600), 2.0));
    }

    [Theory]
    [InlineData(0, 0, 1.0)]
    [InlineData(1920, 1080, 0.0)]
    [InlineData(1920, 1080, double.NaN)]
    public void InvalidScreenInfo_KeepsDesiredSize(int width, int height, double scaling)
    {
        Assert.Equal(Desired, MainWindow.FitToWorkingArea(Desired, Minimum, new PixelRect(0, 0, width, height), scaling));
    }
}
