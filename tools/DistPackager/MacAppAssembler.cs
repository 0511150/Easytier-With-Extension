using System.Security;
using System.Text;

namespace DistPackager;

/// <summary>把 dist/osx-* 目录组装为 “EasyTier with Extension.app”。</summary>
public static class MacAppAssembler
{
    public const string DefaultAppName = "EasyTier with Extension";
    public const string ExecutableName = "EasyTierClient";
    public const string BundleIdentifier = "com.easytier.withextension";
    public const string MinimumSystemVersion = "12.0";

    /// <summary>组装 .app，返回 .app 目录的完整路径。</summary>
    /// <param name="inputDir">已发布好的目录（含 EasyTierClient 与 core/）。</param>
    /// <param name="outputParentDir">.app 所在的父目录。</param>
    /// <param name="version">版本号，例如 2.0.0。</param>
    /// <param name="iconFile">可选的 .icns 图标，复制到 Contents/Resources/。</param>
    public static string Assemble(string inputDir, string outputParentDir, string version, string? iconFile = null, string appName = DefaultAppName)
    {
        string input = Path.GetFullPath(inputDir);
        if (!Directory.Exists(input))
        {
            throw new DirectoryNotFoundException($"输入目录不存在：{input}");
        }
        if (!File.Exists(Path.Combine(input, ExecutableName)))
        {
            throw new FileNotFoundException($"输入目录缺少主程序 {ExecutableName}：{input}");
        }

        string appDir = Path.Combine(Path.GetFullPath(outputParentDir), appName + ".app");
        if (Directory.Exists(appDir))
        {
            Directory.Delete(appDir, recursive: true);
        }

        string contents = Path.Combine(appDir, "Contents");
        string macOs = Path.Combine(contents, "MacOS");
        string resources = Path.Combine(contents, "Resources");
        Directory.CreateDirectory(macOs);
        Directory.CreateDirectory(resources);

        CopyDirectory(input, macOs);

        string? iconName = null;
        if (!string.IsNullOrWhiteSpace(iconFile) && File.Exists(iconFile))
        {
            iconName = Path.GetFileName(iconFile);
            File.Copy(iconFile, Path.Combine(resources, iconName), overwrite: true);
        }

        File.WriteAllText(Path.Combine(contents, "Info.plist"), BuildInfoPlist(appName, version, iconName), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(contents, "PkgInfo"), "APPL????", Encoding.ASCII);
        return appDir;
    }

    public static string BuildInfoPlist(string appName, string version, string? iconFileName = null)
    {
        string v = SecurityElement.Escape(string.IsNullOrWhiteSpace(version) ? "2.0.0" : version.Trim());
        string name = SecurityElement.Escape(appName);
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">");
        sb.AppendLine("<plist version=\"1.0\">");
        sb.AppendLine("<dict>");
        Add(sb, "CFBundleDevelopmentRegion", "zh_CN");
        Add(sb, "CFBundleExecutable", ExecutableName);
        Add(sb, "CFBundleIdentifier", BundleIdentifier);
        Add(sb, "CFBundleInfoDictionaryVersion", "6.0");
        Add(sb, "CFBundleName", name);
        Add(sb, "CFBundleDisplayName", name);
        Add(sb, "CFBundlePackageType", "APPL");
        Add(sb, "CFBundleShortVersionString", v);
        Add(sb, "CFBundleVersion", v);
        if (!string.IsNullOrEmpty(iconFileName))
        {
            Add(sb, "CFBundleIconFile", SecurityElement.Escape(Path.GetFileNameWithoutExtension(iconFileName)));
        }
        Add(sb, "LSMinimumSystemVersion", MinimumSystemVersion);
        sb.AppendLine("  <key>NSHighResolutionCapable</key>");
        sb.AppendLine("  <true/>");
        Add(sb, "NSScreenCaptureUsageDescription", "屏幕共享插件需要录制屏幕内容。");
        // 屏幕共享经 BlackHole 等虚拟声卡采集系统声音时，ffmpeg（由插件启动，权限记在主程序名下）要打开音频输入设备：
        // 主程序缺少该说明时系统直接拒绝或终止采集进程，也不会出现“麦克风”授权弹窗
        Add(sb, "NSMicrophoneUsageDescription", "屏幕共享插件需要从虚拟声卡（如 BlackHole）采集系统声音。");
        Add(sb, "NSAppleEventsUsageDescription", "启动 EasyTier 核心时需要请求管理员权限以创建虚拟网卡。");
        sb.AppendLine("</dict>");
        sb.AppendLine("</plist>");
        return sb.ToString();
    }

    private static void Add(StringBuilder sb, string key, string value)
    {
        sb.Append("  <key>").Append(key).AppendLine("</key>");
        sb.Append("  <string>").Append(value).AppendLine("</string>");
    }

    private static void CopyDirectory(string source, string destination)
    {
        foreach (string dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
        }
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(destination, Path.GetRelativePath(source, file));
            File.Copy(file, target, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(target, File.GetUnixFileMode(file));
            }
        }
    }
}
