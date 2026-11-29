#if WINDOWS
using System.Reflection;
using System.Runtime.InteropServices;
using ScreenShare.Platform.Windows;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// Windows on ARM64 的 P/Invoke 调用约定：x64 把大于 8 字节的按值结构体参数传成指针，ARM64 不是（16 字节结构体用两个寄存器）。
/// 原生签名按值接收 GUID 的函数若声明成 <c>ref Guid</c>，x64 上碰巧能用，ARM64 原生进程一调用就访问冲突崩溃
/// （屏幕共享 ARM64 版曾因 MFTEnumEx 在探测编码器时崩溃、启动后页面一直出不来）。x64 测试宿主上测不出崩溃，这里检查声明本身。
/// </summary>
public class WindowsArm64AbiTests
{
    /// <summary>原生签名中按值接收 GUID 的函数：函数名 → 按值的参数位置。</summary>
    private static readonly Dictionary<string, int[]> ByValueGuidParameters = new(StringComparer.Ordinal)
    {
        ["MFTEnumEx"] = [0],  // HRESULT MFTEnumEx(GUID guidCategory, ...)
        ["MFTEnum"] = [0],    // HRESULT MFTEnum(GUID guidCategory, ...)
        ["MFTEnum2"] = [0],   // HRESULT MFTEnum2(GUID guidCategory, ...)
    };

    [Fact]
    public void PInvoke_GuidPassedByValueNatively_IsNotDeclaredByRef()
    {
        var assemblies = new[]
        {
            typeof(WindowsMediaCapabilities).Assembly,                         // ScreenShare
            typeof(MouseShare.Platform.Windows.WindowsPlatform).Assembly,      // MouseShare
            typeof(ClipboardShare.Platform.Windows.WindowsClipboardBackend).Assembly,
            typeof(EasyTierExt.App.App).Assembly,
            typeof(EasyTierExt.HostCore.Platform.PlatformInfo).Assembly
        };
        int checkedCount = 0;
        foreach (var method in assemblies.SelectMany(GetPInvokes))
        {
            var entry = method.GetCustomAttribute<DllImportAttribute>()?.EntryPoint ?? method.Name;
            if (!ByValueGuidParameters.TryGetValue(entry, out var positions)) continue;
            var parameters = method.GetParameters();
            foreach (var i in positions)
            {
                Assert.True(parameters[i].ParameterType == typeof(Guid),
                    $"{method.DeclaringType}.{method.Name} 的第 {i + 1} 个参数原生为按值 GUID，必须声明为 Guid（实际 {parameters[i].ParameterType}）；ref Guid 在 ARM64 上会崩溃");
            }
            checkedCount++;
        }
        Assert.True(checkedCount > 0, "没有找到 MFTEnumEx 的声明");
    }

    private static IEnumerable<MethodInfo> GetPInvokes(Assembly assembly)
    {
        Type?[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types; }
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
        return types.Where(t => t is not null)
            .SelectMany(t => t!.GetMethods(all))
            .Where(m => (m.Attributes & MethodAttributes.PinvokeImpl) != 0);
    }
}
#endif
