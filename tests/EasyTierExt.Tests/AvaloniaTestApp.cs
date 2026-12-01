using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(EasyTierExt.Tests.AvaloniaTestApp))]

namespace EasyTierExt.Tests;

/// <summary>
/// Avalonia.Headless 测试入口：[AvaloniaFact] 测试在无界面的 Avalonia 平台上运行（含 Fluent 主题）。
/// 设置环境变量 <c>EASYTIER_UI_SHOTS</c>（截图输出目录）时改用 Skia 真实绘制，<see cref="UiScreenshotTests"/> 把页面存成 PNG 供人工查看。
/// </summary>
public static class AvaloniaTestApp
{
    public static string? ShotDirectory => Environment.GetEnvironmentVariable("EASYTIER_UI_SHOTS") is { Length: > 0 } d ? d : null;

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<EasyTierExt.App.App>();
        return ShotDirectory is null
            ? builder.UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
            : builder.UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }
}
