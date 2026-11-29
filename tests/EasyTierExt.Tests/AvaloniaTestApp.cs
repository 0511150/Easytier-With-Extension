using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(EasyTierExt.Tests.AvaloniaTestApp))]

namespace EasyTierExt.Tests;

/// <summary>Avalonia.Headless 测试入口：[AvaloniaFact] 测试在无界面的 Avalonia 平台上运行（含 Fluent 主题）。</summary>
public static class AvaloniaTestApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<EasyTierExt.App.App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true });
}
