using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>侧栏新建 / 重命名文件夹：失去焦点自动确认，反复失焦、重新获得焦点、编辑中侧栏重建都不出错，也不重复新建。</summary>
public class SidebarFolderEditTests
{
    private static MainWindow Create(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), $"et_folder_{Guid.NewGuid():N}");
        var main = new MainWindow(new MainWindowOptions { DataRootDirectory = dir, StartBackgroundServices = false }) { Width = 1140, Height = 740 };
        main.Show();
        NetworkAdvancedUiTests.Pump(main);
        return main;
    }

    private static TextBox? Editor(MainWindow main) =>
        main.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => Equals(t.Tag, "folder-name-editor"));

    private static int Folders(MainWindow main) => main.CurrentSidebarLayout.Entries.Count(e => e.IsFolder);

    /// <summary>点页面中间的空白处（不会让输入框失去焦点的地方）。</summary>
    private static void FocusElsewhere(MainWindow main)
    {
        var p = new Avalonia.Point(main.Width * 0.6, main.Height * 0.6);
        main.MouseDown(p, MouseButton.Left);
        main.MouseUp(p, MouseButton.Left);
        NetworkAdvancedUiTests.Pump(main);
    }

    private static void Rebuild(MainWindow main)
    {
        typeof(MainWindow).GetMethod("RebuildPluginMenus", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, null);
        NetworkAdvancedUiTests.Pump(main);
    }

    [AvaloniaFact]
    public void Create_LoseFocus_CommitsOnce()
    {
        var main = Create(out _);
        try
        {
            main.BeginCreateSidebarFolder();
            NetworkAdvancedUiTests.Pump(main);
            var box = Editor(main);
            Assert.NotNull(box);
            Assert.True(box!.IsFocused);
            FocusElsewhere(main);
            Assert.Null(Editor(main));
            Assert.Equal(1, Folders(main));
            // 再次获得焦点等操作不会再新建
            box.Focus();
            NetworkAdvancedUiTests.Pump(main);
            FocusElsewhere(main);
            Assert.Equal(1, Folders(main));
        }
        finally { main.Close(); }
    }

    [AvaloniaFact]
    public void Create_RebuildWhileEditing_DoesNotDuplicateOrCrash()
    {
        var main = Create(out _);
        try
        {
            main.BeginCreateSidebarFolder();
            NetworkAdvancedUiTests.Pump(main);
            Rebuild(main); // 插件状态变化等会重建侧栏
            Rebuild(main);
            FocusElsewhere(main);
            Rebuild(main);
            Assert.Null(Editor(main));
            Assert.Equal(1, Folders(main));
        }
        finally { main.Close(); }
    }

    [AvaloniaFact]
    public void Create_ClickNewFolderTwice_DoesNotCrash()
    {
        var main = Create(out _);
        try
        {
            main.BeginCreateSidebarFolder();
            NetworkAdvancedUiTests.Pump(main);
            main.BeginCreateSidebarFolder();
            NetworkAdvancedUiTests.Pump(main);
            FocusElsewhere(main);
            Assert.Null(Editor(main));
            Assert.InRange(Folders(main), 1, 2);
        }
        finally { main.Close(); }
    }

    [AvaloniaFact]
    public void Create_EmptyName_LoseFocusThenRegain_ThenEnter()
    {
        var main = Create(out _);
        try
        {
            main.BeginCreateSidebarFolder();
            NetworkAdvancedUiTests.Pump(main);
            var box = Editor(main)!;
            box.Text = "  ";
            FocusElsewhere(main);
            // 名称为空：失焦时取消，不新建
            Assert.Null(Editor(main));
            Assert.Equal(0, Folders(main));
            box.Focus(); // 已移除的输入框重新获得焦点也不出错
            NetworkAdvancedUiTests.Pump(main);
            main.BeginCreateSidebarFolder();
            NetworkAdvancedUiTests.Pump(main);
            var box2 = Editor(main)!;
            box2.Text = "工具";
            box2.Focus();
            main.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            NetworkAdvancedUiTests.Pump(main);
            Assert.Equal("工具", main.CurrentSidebarLayout.Entries.Single(e => e.IsFolder).Name);
        }
        finally { main.Close(); }
    }

    [AvaloniaFact]
    public void Rename_LoseFocus_Commits_AndRegainFocusIsSafe()
    {
        var main = Create(out _);
        try
        {
            main.BeginCreateSidebarFolder();
            NetworkAdvancedUiTests.Pump(main);
            FocusElsewhere(main);
            var id = main.CurrentSidebarLayout.Entries.Single(e => e.IsFolder).Id!;
            main.BeginRenameSidebarFolder(id);
            NetworkAdvancedUiTests.Pump(main);
            var box = Editor(main)!;
            box.Text = "常用";
            FocusElsewhere(main);
            box.Focus();
            NetworkAdvancedUiTests.Pump(main);
            Rebuild(main);
            Assert.Equal("常用", main.CurrentSidebarLayout.Entries.Single(e => e.IsFolder).Name);
            Assert.Null(Editor(main));
        }
        finally { main.Close(); }
    }

    [AvaloniaFact]
    public void SidebarItemMenu_ContainsRestartPluginAction()
    {
        var main = Create(out _);
        try
        {
            var menu = (ContextMenu)typeof(MainWindow)
                .GetMethod("BuildSidebarItemMenu", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(main, ["screen-share:main", null])!;
            var items = menu.Items.OfType<MenuItem>().ToList();
            var restartItem = Assert.Single(items, i => Equals(i.Tag, MainWindow.SidebarRestartPluginMenuTag));
            Assert.True(restartItem.IsEnabled);
            Assert.True(restartItem.Header is "重启插件" or "Restart plugin");
        }
        finally { main.Close(); }
    }
}
