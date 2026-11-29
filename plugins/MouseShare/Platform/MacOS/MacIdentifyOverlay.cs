// =====================================================================================
// macOS “识别”浮层：在各显示器中央显示约 2.5 秒的编号方块（样式同 Windows 版：深色底、蓝色描边、白色粗体编号）。
// 插件是没有 NSApplication 的子进程，不能在自己的线程上创建 AppKit 窗口；因此生成一段 JavaScript for Automation 脚本，
// 交给系统自带的 /usr/bin/osascript 运行（它有自己的主线程与运行循环）：脚本用 ObjC 桥创建无边框、忽略鼠标、
// 位于所有空间之上的窗口，运行 2.5 秒后自行退出。再次识别时先结束上一次的进程；进程超时未退出时强制结束。
// 坐标：编号方块按 DisplayMath.IdentifyBox 计算（CoreGraphics 全局点坐标），再换算为 Cocoa 屏幕坐标（左下原点、y 向上）。
// 失败（osascript 不存在、脚本出错）时什么也不显示，不影响其他功能。
// =====================================================================================

using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MouseShare.Platform.MacOS;

/// <summary>生成识别浮层的 JXA 脚本（纯函数，便于测试）。</summary>
public static class MacIdentifyScript
{
    /// <summary>显示时长（秒），与 Windows 版一致。</summary>
    public const double DisplaySeconds = 2.5;

    private const string Template =
        """
        ObjC.import('Cocoa');
        var items = __ITEMS__;
        var app = $.NSApplication.sharedApplication;
        app.setActivationPolicy(1);
        var wins = [];
        for (var i = 0; i < items.length; i++) {
          var it = items[i];
          var win = $.NSWindow.alloc.initWithContentRectStyleMaskBackingDefer($.NSMakeRect(it.x, it.y, it.s, it.s), 0, 2, false);
          win.setOpaque(false);
          win.setBackgroundColor($.NSColor.clearColor);
          win.setLevel(1000);
          win.setIgnoresMouseEvents(true);
          win.setHasShadow(true);
          win.setCollectionBehavior(1 | 16 | 64 | 256);
          win.setReleasedWhenClosed(false);
          var root = $.NSView.alloc.initWithFrame($.NSMakeRect(0, 0, it.s, it.s));
          var box = $.NSBox.alloc.initWithFrame($.NSMakeRect(0, 0, it.s, it.s));
          box.setBoxType(4);
          box.setTitlePosition(0);
          box.setBorderWidth(it.b);
          box.setCornerRadius(8);
          box.setBorderColor($.NSColor.colorWithSRGBRedGreenBlueAlpha(59 / 255, 130 / 255, 246 / 255, 1));
          box.setFillColor($.NSColor.colorWithSRGBRedGreenBlueAlpha(30 / 255, 30 / 255, 34 / 255, 0.92));
          root.addSubview(box);
          var label = $.NSTextField.labelWithString($(it.t));
          label.setFont($.NSFont.boldSystemFontOfSize(it.f));
          label.setTextColor($.NSColor.whiteColor);
          label.sizeToFit;
          var size = label.frame.size;
          label.setFrameOrigin($.NSMakePoint((it.s - size.width) / 2, (it.s - size.height) / 2));
          root.addSubview(label);
          win.setContentView(root);
          win.orderFrontRegardless;
          win.display;
          wins.push(win);
        }
        $.NSRunLoop.currentRunLoop.runUntilDate($.NSDate.dateWithTimeIntervalSinceNow(__SECONDS__));
        """;

    /// <summary>一个编号方块（Cocoa 屏幕坐标，左下角）。</summary>
    public readonly record struct Item(double X, double Y, int Size, int Border, int FontSize, string Text);

    /// <summary>
    /// 计算各编号方块：边长同 Windows（显示器短边的 30%，至少 120），描边 max(3, 边长 / 40)，字号为边长的 60%。
    /// <paramref name="mainDisplayHeight"/> 为主显示器高度（点），用于换算为 Cocoa 坐标。
    /// </summary>
    public static IReadOnlyList<Item> Layout(IReadOnlyList<IdentifyLabel> labels, double mainDisplayHeight)
    {
        var items = new List<Item>(labels.Count);
        foreach (var label in labels)
        {
            var box = DisplayMath.IdentifyBox(label.Bounds);
            items.Add(new Item(box.X, MacDisplayMath.ToCocoaY(box, mainDisplayHeight), box.W, Math.Max(3, box.W / 40),
                (int)Math.Round(box.H * 0.6), label.Text ?? string.Empty));
        }
        return items;
    }

    /// <summary>生成脚本；没有编号时返回 null。</summary>
    public static string? Build(IReadOnlyList<IdentifyLabel> labels, double mainDisplayHeight, double seconds = DisplaySeconds)
    {
        var items = Layout(labels, mainDisplayHeight);
        if (items.Count == 0) return null;
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder("[");
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"x\":").Append(it.X.ToString("R", inv))
                .Append(",\"y\":").Append(it.Y.ToString("R", inv))
                .Append(",\"s\":").Append(it.Size.ToString(inv))
                .Append(",\"b\":").Append(it.Border.ToString(inv))
                .Append(",\"f\":").Append(it.FontSize.ToString(inv))
                .Append(",\"t\":\"").Append(JsonEncodedText.Encode(it.Text, JavaScriptEncoder.Default).Value).Append("\"}");
        }
        sb.Append(']');
        double secs = double.IsFinite(seconds) && seconds > 0 ? seconds : DisplaySeconds;
        return Template.Replace("__ITEMS__", sb.ToString()).Replace("__SECONDS__", secs.ToString("0.###", inv));
    }
}

/// <summary>用 osascript 显示识别浮层（每次只保留最新一次的进程）。</summary>
internal sealed class MacIdentifyOverlay : IDisposable
{
    private const string OsaScriptPath = "/usr/bin/osascript";

    private readonly object _lock = new();
    private Process? _current;
    private int _generation;
    private bool _disposed;

    /// <summary>显示编号（输入线程调用；只计算坐标，启动进程放到线程池，不阻塞输入线程）。</summary>
    [SupportedOSPlatform("macos")]
    public void Show(IReadOnlyList<IdentifyLabel> labels)
    {
        int generation = Interlocked.Increment(ref _generation);
        string? script = labels.Count == 0 ? null : MacIdentifyScript.Build(labels, MacNative.MainDisplayHeight());
        ThreadPool.QueueUserWorkItem(_ => Launch(generation, script));
    }

    private void Launch(int generation, string? script)
    {
        Process? previous;
        Process? started = null;
        lock (_lock)
        {
            // 线程池可能乱序执行：只处理最新一次
            if (generation != Volatile.Read(ref _generation)) return;
            previous = _current;
            _current = null;
            if (!_disposed && script is not null)
            {
                started = TryStart(script);
                _current = started;
            }
        }
        Stop(previous);
        if (started is not null)
        {
            _ = Task.Delay(TimeSpan.FromSeconds(MacIdentifyScript.DisplaySeconds + 5)).ContinueWith(_ => Expire(started), TaskScheduler.Default);
        }
    }

    private static Process? TryStart(string script)
    {
        try
        {
            var psi = new ProcessStartInfo(OsaScriptPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-l");
            psi.ArgumentList.Add("JavaScript");
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add(script);
            var p = new Process { StartInfo = psi };
            p.OutputDataReceived += static (_, _) => { };
            p.ErrorDataReceived += static (_, _) => { };
            if (!p.Start())
            {
                p.Dispose();
                return null;
            }
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            return p;
        }
        catch
        {
            return null;
        }
    }

    private void Expire(Process process)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_current, process)) return;
            _current = null;
        }
        Stop(process);
    }

    private static void Stop(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch
        {
        }
        try
        {
            process.Dispose();
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        Process? current;
        lock (_lock)
        {
            _disposed = true;
            current = _current;
            _current = null;
        }
        Stop(current);
    }
}
