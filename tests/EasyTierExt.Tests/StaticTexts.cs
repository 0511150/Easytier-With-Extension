using System.Reflection;

namespace EasyTierExt.Tests;

/// <summary>一个类型里公开的静态文字：常量、静态字段与静态属性（3.0.3 起提示文字多为随语言变化的属性）。</summary>
internal static class StaticTexts
{
    public static IEnumerable<(string Name, string Text)> Of(Type type)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        foreach (var f in type.GetFields(flags))
        {
            if (f.FieldType == typeof(string) && f.GetValue(null) is string s) yield return (f.Name, s);
        }
        foreach (var p in type.GetProperties(flags))
        {
            if (p.PropertyType == typeof(string) && p.GetIndexParameters().Length == 0 && p.GetValue(null) is string s) yield return (p.Name, s);
        }
    }
}
