using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using McpShare.Cli;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>item_list 行可展开（item_list_expand）与 MCP 共享的 Full Shell Access For CLI。</summary>
public sealed class ItemListExpandTests
{
    private static JsonElement J(object v) => JsonSerializer.SerializeToElement(v);

    [AvaloniaFact]
    public void ExpandableRow_ShowsDetail_AndRaisesToggle()
    {
        var window = new Window { Width = 1100, Height = 520, Background = new SolidColorBrush(Color.Parse("#141416")) };
        var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var actions = new List<EventUiActionParams>();
        var renderer = new DeclarativePluginRenderer((_, _, a) =>
        {
            actions.Add(a);
            return Task.CompletedTask;
        }, viewport);
        var apps = new[] { "claude", "codex", "antigravity" };
        var columns = apps.Select(a => new UiTableColumn { Key = a, Label = a, Badge = a[..2].ToUpperInvariant() }).ToList();
        var more = new UiRowAction { Id = "more", Label = "更多", Icon = UiIconNames.More, Style = UiItemStyles.Icon, Menu = J(Array.Empty<object>()) };
        var rows = new object[]
        {
            new
            {
                id = "s:shell", title = "Full Shell Access For CLI", subtitle = "PowerShell 7 · 管理员权限", dot = UiTones.Warning, addr = "10.10.0.1:65020",
                detail = new[] { new { title = "shell", text = "在远端设备 OSAKASTAR（Windows）上用 PowerShell 7 执行一条命令（管理员权限），支持管道、重定向与多条命令。" } }
            },
            new
            {
                id = "l:unity", title = "unity", subtitle = "3 个工具", dot = UiTones.Success, addr = "10.10.0.1:65001",
                checks = apps.ToDictionary(a => a, a => a == "claude"),
                detail = new[]
                {
                    new { title = "open_scene", text = "打开场景" },
                    new { title = "run_tests", text = "运行编辑器测试并返回结果" },
                    new { title = "build", text = "构建当前平台" }
                }
            },
            new { id = "r:gaming/git", title = "Git", subtitle = "Gaming · 2 个工具", dot = UiTones.Accent, addr = "10.10.0.9:65005", detail = "正在读取工具…" }
        };
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "list", Fill = true,
                    Items = [new UiItem { Key = "rows", Type = "item_list", Style = UiItemStyles.Inline, Columns = columns, RowActions = [more], Value = J(rows), Expandable = true }]
                }
            ]
        };
        window.Content = new Border { Padding = new Thickness(20), Child = renderer.Render("mcp-share-test", "main", schema, null) };
        window.Show();
        Pump(window);
        try
        {
            var details = window.GetVisualDescendants().OfType<Border>().Where(b => Equals(b.Tag, DeclarativePluginRenderer.ItemListDetailTag)).ToList();
            Assert.Equal(3, details.Count);
            Assert.All(details, d => Assert.False(d.IsVisible));
            Assert.Equal(3, window.GetVisualDescendants().OfType<Control>().Count(c => Equals(c.Tag, DeclarativePluginRenderer.ItemListChevronTag)));

            // 点行（标题处）展开：详情显示，回传 toggle
            var unityTitle = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "unity");
            Click(window, unityTitle);
            var unityDetail = details.Single(d => d.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "run_tests"));
            Assert.True(unityDetail.IsVisible);
            var toggle = Assert.Single(actions, a => a.Action == "toggle");
            Assert.Equal("l:unity", toggle.RowId);
            Assert.True(toggle.Value!.Value.GetProperty("expanded").GetBoolean());

            // 点复选框不展开 / 收起
            var box = window.GetVisualDescendants().OfType<CheckBox>().First(c => c.IsChecked == true);
            Click(window, box);
            Assert.True(unityDetail.IsVisible);
            Assert.Single(actions, a => a.Action == "toggle");

            // 数据更新后保持展开
            renderer.ApplyValues(new() { ["rows"] = J(rows.Select(r => r).Append(new { id = "c:gh", title = "GitHub CLI", subtitle = "2 个工具", dot = UiTones.Success, addr = "", detail = "没有工具" }).ToArray()) });
            Pump(window);
            Assert.Contains(window.GetVisualDescendants().OfType<Border>(), b => Equals(b.Tag, DeclarativePluginRenderer.ItemListDetailTag) && b.IsVisible
                && b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "run_tests"));
            Click(window, window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Full Shell Access For CLI"));
            if (AvaloniaTestApp.ShotDirectory is { } dir)
            {
                Directory.CreateDirectory(dir);
                window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "mcp-share-expand.png"));
            }

            // 再点收起
            Click(window, window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "unity"));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Border>(), b => Equals(b.Tag, DeclarativePluginRenderer.ItemListDetailTag) && b.IsVisible
                && b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "run_tests"));
            Assert.False(actions.Last(a => a.Action == "toggle").Value!.Value.GetProperty("expanded").GetBoolean());
        }
        finally
        {
            window.Close();
            viewport.Dispose();
        }
    }

    [Fact]
    public async Task Shell_RunsCommandWithPipes()
    {
        var command = OperatingSystem.IsWindows() ? "'a','b' | ForEach-Object { $_.ToUpper() }" : "printf 'a\\nb\\n' | tr a-z A-Z";
        var r = await ShellAccess.RunAsync(false, command, null, null, TimeSpan.FromSeconds(60), null, CancellationToken.None);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("A", r.Stdout);
        Assert.Contains("B", r.Stdout);
    }

    [Fact]
    public async Task Shell_AdminOnWindows_WithoutHelper_ExplainsHowToStart()
    {
        if (!OperatingSystem.IsWindows() || ShellAccess.IsPrivileged) return;
        var r = await ShellAccess.RunAsync(true, "whoami", null, null, TimeSpan.FromSeconds(10), null, CancellationToken.None);
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("管理员 shell 没有运行", r.Stderr);
    }

    [Fact]
    public void Shell_HasSingleToolWithCommand()
    {
        var t = new CliTarget(ShellAccess.ServiceId, ShellAccess.DisplayName, "sh", "LinuxShell", "", null, "DEV", IsShell: true, Admin: true);
        var tools = CliBackend.ToolDefinitions(t);
        var tool = Assert.Single(tools)!;
        Assert.Equal("shell", (string?)tool["name"]);
        Assert.Contains("管理员权限", (string?)tool["description"]);
        Assert.Equal("command", (string?)tool["inputSchema"]!["required"]![0]);
    }

    [Fact]
    public void Shell_ResolveAndRemoteLabel_UseMajorPowerShellAndOsShellNames()
    {
        var (_, _, localName) = ShellAccess.Resolve();
        if (OperatingSystem.IsWindows())
            Assert.True(localName is "PowerShell 7" or "PowerShell 5", $"Unexpected Windows shell name: {localName}");
        else if (OperatingSystem.IsMacOS())
            Assert.Equal("MacShell", localName);
        else
            Assert.Equal("LinuxShell", localName);

        Assert.Equal("PowerShell 7", ShellAccess.FormatRemoteLabel("PowerShell 7", "windows"));
        Assert.Equal("PowerShell 5", ShellAccess.FormatRemoteLabel("PowerShell 5", "windows"));
        Assert.Equal("PowerShell 5", ShellAccess.FormatRemoteLabel("Windows PowerShell", "windows"));
        Assert.Equal("LinuxShell", ShellAccess.FormatRemoteLabel("LinuxShell", "linux"));
        Assert.Equal("MacShell", ShellAccess.FormatRemoteLabel("MacShell", "macos"));
        Assert.Equal("LinuxShell", ShellAccess.FormatRemoteLabel("bash", "linux"));
        Assert.Equal("MacShell", ShellAccess.FormatRemoteLabel("bash", "macos"));

        // 旧版目录未携带 Shell 字段时从 Os 与工具说明推断
        Assert.Equal("PowerShell 7", ShellAccess.FormatRemoteLabel(null, "windows", "Runs one command with PowerShell 7 on remote device DEV"));
        Assert.Equal("PowerShell 5", ShellAccess.FormatRemoteLabel(null, "windows", "Runs one command with Windows PowerShell on remote device DEV"));
        Assert.Equal("PowerShell 5", ShellAccess.FormatRemoteLabel(null, "windows", null));
        Assert.Equal("LinuxShell", ShellAccess.FormatRemoteLabel(null, "linux", null));
        Assert.Equal("MacShell", ShellAccess.FormatRemoteLabel(null, "macos", null));
    }

    private static void Click(Window window, Control c)
    {
        var p = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;
        // 先单独松开一次：没有在行上按下的松开不算点击
        window.MouseUp(p, MouseButton.Left);
        window.MouseMove(p);
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Pump(window);
    }

    private static void Pump(Window window)
    {
        for (int i = 0; i < 6; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            window.UpdateLayout();
        }
    }
}
