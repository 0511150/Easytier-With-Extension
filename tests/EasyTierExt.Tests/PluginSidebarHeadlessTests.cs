using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using EasyTierExt.App;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 左侧“扩展插件”侧栏的无界面测试：点击导航、拖动重排、新建文件夹（内联命名）、拖入文件夹、展开 / 收起与布局持久化。
/// 插件只写入清单与占位入口文件，不启动插件进程。
/// </summary>
public sealed class PluginSidebarHeadlessTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"et_sidebar_ui_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true);
        }
        catch
        {
        }
    }

    private void InstallPlugins(params (string Id, string Name)[] plugins)
    {
        var store = new ClientConfigStore(_dataDir);
        store.Load();
        var states = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, name) in plugins)
        {
            states[id] = true;
            var dir = Path.Combine(_dataDir, "plugins", id);
            Directory.CreateDirectory(dir);
            var manifest = new PluginManifest
            {
                Id = id,
                Name = name,
                Version = "1.0.0",
                Entry = "Local.exe",
                Platforms = [.. PluginPlatforms.Official],
                Menus = [new PluginMenuSpec { Id = "main", Title = $"{name} - 主页" }]
            };
            File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(manifest));
            File.WriteAllText(Path.Combine(dir, "Local.exe"), "stub");
        }
        store.SavePluginStates(states);
    }

    private MainWindow CreateWindow() =>
        new(new MainWindowOptions { DataRootDirectory = _dataDir, StartBackgroundServices = false });

    [AvaloniaFact]
    public async Task Sidebar_ClickNavigatesAndDragReorders()
    {
        InstallPlugins(("alpha", "Alpha"), ("beta", "Beta"), ("gamma", "Gamma"));
        var window = CreateWindow();
        window.Show();
        try
        {
            Layout(window);
            // 只显示插件名称，不显示“插件名 - 菜单名”
            Assert.Equal(new[] { "Alpha", "Beta", "Gamma" }, SidebarTexts(window));
            Assert.DoesNotContain(SidebarTexts(window), t => t.Contains(" - ", StringComparison.Ordinal));

            // 小于 4 像素的抖动仍算点击：导航到插件页面
            var beta = Center(window, Row(window, "Beta"));
            window.MouseDown(beta, MouseButton.Left);
            window.MouseMove(beta + new Point(2, 2));
            Assert.False(window.IsSidebarDragging);
            window.MouseUp(beta + new Point(2, 2), MouseButton.Left);
            Layout(window);
            Assert.Equal("plugin:beta:main", window.ActiveRoute);
            Assert.Equal("Beta", window.PageTitleText.Text);

            // 把 Gamma 拖到 Alpha 的上半部分：插到 Alpha 之前，拖动中显示插入指示线
            var gammaRow = Row(window, "Gamma");
            var alphaRow = Row(window, "Alpha");
            var from = Center(window, gammaRow);
            var to = At(window, alphaRow, alphaRow.Bounds.Width / 2, 3);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, -6));
            window.MouseMove(to);
            Assert.True(window.IsSidebarDragging);
            var alphaTop = alphaRow.TranslatePoint(new Point(0, 0), window.PluginMenuPanel)!.Value.Y;
            Assert.NotNull(window.SidebarDropLineY);
            Assert.InRange(window.SidebarDropLineY!.Value, alphaTop - 4, alphaTop);
            window.MouseUp(to, MouseButton.Left);
            Layout(window);

            Assert.False(window.IsSidebarDragging);
            Assert.Null(window.SidebarDropLineY);
            Assert.Equal(new[] { "Gamma", "Alpha", "Beta" }, SidebarTexts(window));
            // 拖动不触发导航
            Assert.Equal("plugin:beta:main", window.ActiveRoute);

            // 拖到下方空白处：放到根级末尾
            from = Center(window, Row(window, "Gamma"));
            var below = At(window, Row(window, "Beta"), 20, Row(window, "Beta").Bounds.Height + 60);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, 10));
            window.MouseMove(below);
            window.MouseUp(below, MouseButton.Left);
            Layout(window);
            Assert.Equal(new[] { "Alpha", "Beta", "Gamma" }, SidebarTexts(window));

            // 下半部分：插到其后
            from = Center(window, Row(window, "Alpha"));
            var betaRow = Row(window, "Beta");
            to = At(window, betaRow, betaRow.Bounds.Width / 2, betaRow.Bounds.Height - 3);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, 8));
            window.MouseMove(to);
            window.MouseUp(to, MouseButton.Left);
            Layout(window);
            Assert.Equal(new[] { "Beta", "Alpha", "Gamma" }, SidebarTexts(window));

            await window.PendingSidebarSave;
            Assert.Equal("beta:main alpha:main gamma:main", Shape(new ClientConfigStore(_dataDir).LoadPluginSidebarLayout()));
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }

        // 重新打开：按保存的顺序显示
        var reopened = CreateWindow();
        reopened.Show();
        try
        {
            Layout(reopened);
            Assert.Equal(new[] { "Beta", "Alpha", "Gamma" }, SidebarTexts(reopened));
        }
        finally
        {
            await reopened.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task Sidebar_CreateFolderAndDragIntoIt()
    {
        InstallPlugins(("alpha", "Alpha"), ("beta", "Beta"));
        var window = CreateWindow();
        window.Show();
        try
        {
            Layout(window);

            // 标题行的“新建文件夹”：进入内联命名，Esc 取消
            ClickAt(window, Center(window, window.NewFolderButton));
            var editor = Editor(window);
            Assert.Equal("新建文件夹", editor.Text);
            Assert.True(editor.IsFocused);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Layout(window);
            Assert.Empty(window.PluginMenuPanel.GetLogicalDescendants().OfType<TextBox>());
            Assert.DoesNotContain(window.CurrentSidebarLayout.Entries, e => e.IsFolder);

            // 空名称不接受，回车确认
            ClickAt(window, Center(window, window.NewFolderButton));
            editor = Editor(window);
            editor.Text = "  ";
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Layout(window);
            Assert.Same(editor, Editor(window));
            editor.Text = "远程";
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Layout(window);
            Assert.Empty(window.PluginMenuPanel.GetLogicalDescendants().OfType<TextBox>());
            var folder = Assert.Single(window.CurrentSidebarLayout.Entries, e => e.IsFolder);
            Assert.Equal("远程", folder.Name);
            Assert.Equal(new[] { "Alpha", "Beta", "远程", "0" }, SidebarTexts(window));

            // 把 Beta 拖到文件夹行上：放入文件夹，拖动中文件夹高亮
            var folderRow = Row(window, "远程");
            var from = Center(window, Row(window, "Beta"));
            var to = Center(window, folderRow);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, 6));
            window.MouseMove(to);
            Assert.Equal(folder.Id, window.SidebarDropFolderId);
            Assert.Null(window.SidebarDropLineY);
            window.MouseUp(to, MouseButton.Left);
            Layout(window);

            Assert.Null(window.SidebarDropFolderId);
            Assert.Equal($"alpha:main [{folder.Id}:beta:main]", Shape(window.CurrentSidebarLayout));
            Assert.Equal(new[] { "Alpha", "远程", "1", "Beta" }, SidebarTexts(window));
            // 文件夹内的行缩进 22（缩进处画树形连线），根级不缩进
            Assert.Equal(22, Row(window, "Beta").TranslatePoint(default, window.PluginMenuPanel)!.Value.X);
            Assert.Equal(0, Row(window, "Alpha").TranslatePoint(default, window.PluginMenuPanel)!.Value.X);

            // 文件夹也能拖：拖到 Alpha 上半部分，排到它前面
            from = Center(window, Row(window, "远程"));
            var alphaRow = Row(window, "Alpha");
            to = At(window, alphaRow, alphaRow.Bounds.Width / 2, 3);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, -6));
            window.MouseMove(to);
            window.MouseUp(to, MouseButton.Left);
            Layout(window);
            Assert.Equal($"[{folder.Id}:beta:main] alpha:main", Shape(window.CurrentSidebarLayout));

            // 点击文件夹行收起（状态持久化），再点展开
            ClickAt(window, Center(window, Row(window, "远程")));
            Assert.DoesNotContain("Beta", SidebarTexts(window));
            await window.PendingSidebarSave;
            Assert.False(new ClientConfigStore(_dataDir).LoadPluginSidebarLayout().FindFolder(folder.Id!)!.IsExpanded);
            ClickAt(window, Center(window, Row(window, "远程")));
            Assert.Contains("Beta", SidebarTexts(window));

            // 文件夹内的项拖到标题行：移到根级末尾
            from = Center(window, Row(window, "Beta"));
            var header = Center(window, window.PluginMenuHeader);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, -6));
            window.MouseMove(header);
            window.MouseUp(header, MouseButton.Left);
            Layout(window);
            await window.PendingSidebarSave;
            Assert.Equal($"[{folder.Id}:] alpha:main beta:main", Shape(new ClientConfigStore(_dataDir).LoadPluginSidebarLayout()));

            if (AvaloniaTestApp.ShotDirectory is { } shots)
            {
                // 两项都放进文件夹，看树形连线（中间行到底、末行到分支为止）
                foreach (var name in new[] { "Alpha", "Beta" })
                {
                    from = Center(window, Row(window, name));
                    to = Center(window, Row(window, "远程"));
                    window.MouseDown(from, MouseButton.Left);
                    window.MouseMove(from + new Point(0, -6));
                    window.MouseMove(to);
                    window.MouseUp(to, MouseButton.Left);
                    Layout(window);
                }
                Directory.CreateDirectory(shots);
                window.NavigateTo("plugin:beta:main");
                Layout(window);
                window.CaptureRenderedFrame()?.Save(Path.Combine(shots, "sidebar-folder-tree.png"));
            }
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaTheory]
    [InlineData(false, " 远程 ", "远程")]
    [InlineData(false, "   ", null)]
    [InlineData(true, " 远程 ", "远程")]
    [InlineData(true, "   ", "原名称")]
    public async Task Sidebar_FolderEditorFinishesWhenFocusMoves(bool rename, string draft, string? expected)
    {
        var window = CreateWindow();
        window.Show();
        try
        {
            var folderId = BeginFolderEdit(window, rename);
            var editor = Editor(window);
            Assert.True(editor.IsFocused);
            editor.Text = draft;

            var outside = window.FindControl<Grid>("ContentHost")!;
            outside.Focusable = true;
            Assert.True(outside.Focus());
            Layout(window);

            Assert.True(outside.IsFocused);
            Assert.Empty(window.PluginMenuPanel.GetLogicalDescendants().OfType<TextBox>());
            AssertFolderName(window.CurrentSidebarLayout, folderId, expected);
            await window.PendingSidebarSave;
            AssertFolderName(new ClientConfigStore(_dataDir).LoadPluginSidebarLayout(), folderId, expected);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sidebar_MenuRefreshPreservesFocusedFolderDraft(bool rename)
    {
        var window = CreateWindow();
        window.Show();
        try
        {
            var folderId = BeginFolderEdit(window, rename);
            Assert.True(Editor(window).IsFocused);
            Editor(window).Text = "编辑中的草稿";

            window.OnPluginMenusChanged();
            Layout(window);

            Assert.Equal("编辑中的草稿", Editor(window).Text);
            Assert.True(Editor(window).IsFocused);
            AssertFolderName(window.CurrentSidebarLayout, folderId, rename ? "原名称" : null);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Layout(window);

            Assert.Empty(window.PluginMenuPanel.GetLogicalDescendants().OfType<TextBox>());
            AssertFolderName(window.CurrentSidebarLayout, folderId, "编辑中的草稿");
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    private static string? BeginFolderEdit(MainWindow window, bool rename)
    {
        Layout(window);
        ClickAt(window, Center(window, window.NewFolderButton));
        if (!rename) return null;

        Editor(window).Text = "原名称";
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Layout(window);
        var folderId = Assert.Single(window.CurrentSidebarLayout.Entries, e => e.IsFolder).Id!;
        window.BeginRenameSidebarFolder(folderId);
        Layout(window);
        return folderId;
    }

    private static void AssertFolderName(PluginSidebarLayout layout, string? folderId, string? expected)
    {
        if (expected is null)
        {
            Assert.DoesNotContain(layout.Entries, e => e.IsFolder);
            return;
        }

        var folder = Assert.Single(layout.Entries, e => e.IsFolder);
        Assert.Equal(expected, folder.Name);
        if (folderId is not null) Assert.Equal(folderId, folder.Id);
    }

    private static void Layout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void ClickAt(Window window, Point p)
    {
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Layout(window);
    }

    private static TextBox Editor(MainWindow window) =>
        window.PluginMenuPanel.GetLogicalDescendants().OfType<TextBox>().Single();

    /// <summary>侧栏（标题行之后）显示的文字，按显示顺序。</summary>
    private static List<string> SidebarTexts(MainWindow window) =>
        window.PluginMenuPanel.Children.Skip(1)
            .SelectMany(c => c.GetLogicalDescendants().OfType<TextBlock>())
            .Select(t => t.Text ?? string.Empty)
            .ToList();

    /// <summary>显示 <paramref name="text"/> 的侧栏行。</summary>
    private static Border Row(MainWindow window, string text) =>
        window.PluginMenuPanel.Children.Skip(1)
            .Select(c => c as Border ?? (c as Panel)?.Children.OfType<Border>().FirstOrDefault()) // 文件夹内的行外面套着树形连线
            .OfType<Border>()
            .Single(b => b.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == text));

    private static Point Center(Window window, Control c) => At(window, c, c.Bounds.Width / 2, c.Bounds.Height / 2);

    private static Point At(Window window, Control c, double x, double y) =>
        c.TranslatePoint(new Point(x, y), window) ?? throw new InvalidOperationException("无法定位控件");

    private static string Shape(PluginSidebarLayout layout) => string.Join(" ", layout.Entries.Select(e =>
        e.IsFolder ? $"[{e.Id}:{string.Join(",", e.Items!)}]" : e.Key));
}
