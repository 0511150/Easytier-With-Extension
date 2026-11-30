using System.Text.Json;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>侧栏布局纯函数：合并、移动、文件夹的新建 / 重命名 / 删除 / 展开、插件卸载与持久化格式。</summary>
public sealed class PluginSidebarLayoutTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"et_sidebar_test_{Guid.NewGuid():N}");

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

    private static readonly string A = "a:main", B = "b:main", C = "c:main", D = "d:main";

    /// <summary>布局的简写：根级项为键，文件夹为 "[id:键,键]"。</summary>
    private static string Shape(PluginSidebarLayout layout) => string.Join(" ", layout.Entries.Select(e =>
        e.IsFolder ? $"[{e.Id}:{string.Join(",", e.Items!)}]" : e.Key));

    private static PluginSidebarLayout Layout(params PluginSidebarNode[] nodes) => new() { Entries = [.. nodes] };

    private static PluginSidebarNode Item(string key) => PluginSidebarNode.NewItem(key);

    private static PluginSidebarNode Folder(string id, params string[] items) => PluginSidebarNode.NewFolder(id, "名称" + id, true, items);

    [Fact]
    public void Merge_AppendsNewKeysAndKeepsHiddenOnes()
    {
        var layout = Layout(Item(B), Folder("f", C), Item("gone:main"));
        var merged = layout.Merge([A, B, C, D]);
        Assert.Equal("b:main [f:c:main] gone:main a:main d:main", Shape(merged));
        // 原布局不变
        Assert.Equal("b:main [f:c:main] gone:main", Shape(layout));
        // 已在布局里的不重复追加
        Assert.Equal(Shape(merged), Shape(merged.Merge([D, A])));
    }

    [Fact]
    public void Normalize_DropsDuplicatesAndInvalidNodes()
    {
        var layout = Layout(Item(A), Item(A), Item(""), Folder("f", A, B, B), Folder("f", C),
            new PluginSidebarNode { Type = "folder", Id = "g", Name = "  ", Items = null });
        var n = layout.Normalize();
        Assert.Equal("a:main [f:b:main] [g:]", Shape(n));
        Assert.Equal("文件夹", n.FindFolder("g")!.Name);
    }

    [Fact]
    public void Move_ReordersRootItems()
    {
        var layout = Layout(Item(A), Item(B), Item(C));
        Assert.Equal("c:main a:main b:main", Shape(layout.Move(SidebarRef.Item(C), SidebarDropTarget.Before(SidebarRef.Item(A)))));
        Assert.Equal("b:main a:main c:main", Shape(layout.Move(SidebarRef.Item(A), SidebarDropTarget.After(SidebarRef.Item(B)))));
        Assert.Equal("b:main c:main a:main", Shape(layout.Move(SidebarRef.Item(A), SidebarDropTarget.RootEnd)));
        // 目标就是源、源或目标不存在：不变
        Assert.Equal("a:main b:main c:main", Shape(layout.Move(SidebarRef.Item(A), SidebarDropTarget.Before(SidebarRef.Item(A)))));
        Assert.Equal("a:main b:main c:main", Shape(layout.Move(SidebarRef.Item("x:main"), SidebarDropTarget.RootEnd)));
        Assert.Equal("a:main b:main c:main", Shape(layout.Move(SidebarRef.Item(A), SidebarDropTarget.After(SidebarRef.Item("x:main")))));
        Assert.Equal("a:main b:main c:main", Shape(layout.Move(SidebarRef.Item(A), SidebarDropTarget.Into("nope"))));
    }

    [Fact]
    public void Move_ItemsIntoOutOfAndWithinFolders()
    {
        var layout = Layout(Item(A), Folder("f", B, C), Item(D));
        Assert.Equal("[f:b:main,c:main,a:main] d:main", Shape(layout.Move(SidebarRef.Item(A), SidebarDropTarget.Into("f"))));
        Assert.Equal("a:main [f:b:main,d:main,c:main]", Shape(layout.Move(SidebarRef.Item(D), SidebarDropTarget.Before(SidebarRef.Item(C)))));
        Assert.Equal("a:main [f:c:main,b:main] d:main", Shape(layout.Move(SidebarRef.Item(B), SidebarDropTarget.After(SidebarRef.Item(C)))));
        Assert.Equal("a:main c:main [f:b:main] d:main", Shape(layout.Move(SidebarRef.Item(C), SidebarDropTarget.Before(SidebarRef.Folder("f")))));
        Assert.Equal("a:main [f:b:main] d:main c:main", Shape(layout.Move(SidebarRef.Item(C), SidebarDropTarget.RootEnd)));
        Assert.Equal("a:main [f:c:main] b:main d:main", Shape(layout.MoveOutOfFolder(B)));
        Assert.Equal("[f:b:main,c:main,a:main] d:main", Shape(layout.MoveToFolder(A, "f")));
        Assert.Equal(Shape(layout), Shape(layout.MoveOutOfFolder(A)));
        Assert.Equal("f", layout.FolderOf(C));
        Assert.Null(layout.FolderOf(A));
    }

    [Fact]
    public void Move_FoldersStayAtRootLevel()
    {
        var layout = Layout(Item(A), Folder("f", B), Folder("g", C), Item(D));
        Assert.Equal("[g:c:main] a:main [f:b:main] d:main", Shape(layout.Move(SidebarRef.Folder("g"), SidebarDropTarget.Before(SidebarRef.Item(A)))));
        Assert.Equal("a:main [g:c:main] d:main [f:b:main]", Shape(layout.Move(SidebarRef.Folder("f"), SidebarDropTarget.RootEnd)));
        // 目标是文件夹内的插件项：按其所在文件夹计算
        Assert.Equal("a:main [g:c:main] [f:b:main] d:main", Shape(layout.Move(SidebarRef.Folder("f"), SidebarDropTarget.After(SidebarRef.Item(C)))));
        // 不嵌套、不能放到自己里面
        Assert.Equal(Shape(layout), Shape(layout.Move(SidebarRef.Folder("f"), SidebarDropTarget.Into("g"))));
        Assert.Equal(Shape(layout), Shape(layout.Move(SidebarRef.Folder("f"), SidebarDropTarget.After(SidebarRef.Item(B)))));
    }

    [Fact]
    public void Folders_CreateRenameToggleDelete()
    {
        var layout = Layout(Item(A), Item(B));
        var created = layout.CreateFolder("  远程协作 ", out var id, id: "f1");
        Assert.Equal("f1", id);
        Assert.Equal("a:main b:main [f1:]", Shape(created));
        Assert.Equal("远程协作", created.FindFolder("f1")!.Name);
        Assert.True(created.FindFolder("f1")!.IsExpanded);

        // 空名称不接受
        var none = layout.CreateFolder("   ", out var noId);
        Assert.Null(noId);
        Assert.Equal(Shape(layout), Shape(none));
        Assert.Equal("远程协作", created.RenameFolder("f1", " ").FindFolder("f1")!.Name);
        Assert.Equal("工具", created.RenameFolder("f1", "工具\n").FindFolder("f1")!.Name);
        Assert.Equal(PluginSidebarLayout.MaxFolderNameLength, created.RenameFolder("f1", new string('长', 100)).FindFolder("f1")!.Name!.Length);

        // 同 id 已存在时另取一个
        created.CreateFolder("其他", out var id2, id: "f1");
        Assert.NotEqual("f1", id2);

        var collapsed = created.ToggleExpanded("f1");
        Assert.False(collapsed.FindFolder("f1")!.IsExpanded);
        Assert.True(collapsed.ToggleExpanded("f1").FindFolder("f1")!.IsExpanded);
        Assert.False(created.SetExpanded("f1", false).FindFolder("f1")!.IsExpanded);

        // 删除文件夹：其中的插件按顺序回到根级、文件夹原来的位置
        var filled = Layout(Item(A), Folder("f", B, C), Item(D));
        Assert.Equal("a:main b:main c:main d:main", Shape(filled.DeleteFolder("f")));
        Assert.Equal(Shape(filled), Shape(filled.DeleteFolder("missing")));
    }

    [Fact]
    public void RemovePlugin_DeletesAllMenusOfThatPlugin()
    {
        var layout = Layout(Item("a:main"), Item("a:settings"), Folder("f", "a:viewer", B), Item("ab:main"));
        Assert.Equal("[f:b:main] ab:main", Shape(layout.RemovePlugin("a")));
        Assert.Equal("a", PluginSidebarLayout.PluginIdOf("a:main"));
        Assert.Equal("a:main", PluginSidebarLayout.ItemKey("a", "main"));
    }

    [Fact]
    public void Store_RoundTripsSnakeCaseJson()
    {
        var store = new ClientConfigStore(_dataDir);
        Assert.Empty(store.LoadPluginSidebarLayout().Entries);

        var layout = Layout(Item(A), PluginSidebarNode.NewFolder("f1", "远程", expanded: false, [B]));
        store.SavePluginSidebarLayout(layout);

        var path = Path.Combine(_dataDir, "config", "plugin_sidebar.json");
        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            var entries = doc.RootElement.GetProperty("entries");
            Assert.Equal(1, doc.RootElement.GetProperty("version").GetInt32());
            Assert.Equal("item", entries[0].GetProperty("type").GetString());
            Assert.Equal(A, entries[0].GetProperty("key").GetString());
            Assert.False(entries[0].TryGetProperty("items", out _));
            Assert.Equal("folder", entries[1].GetProperty("type").GetString());
            Assert.Equal("f1", entries[1].GetProperty("id").GetString());
            Assert.Equal("远程", entries[1].GetProperty("name").GetString());
            Assert.False(entries[1].GetProperty("expanded").GetBoolean());
            Assert.Equal(B, entries[1].GetProperty("items")[0].GetString());
        }

        var loaded = store.LoadPluginSidebarLayout();
        Assert.Equal("a:main [f1:b:main]", Shape(loaded));
        Assert.False(loaded.FindFolder("f1")!.IsExpanded);

        // 损坏的文件按空布局处理
        File.WriteAllText(path, "{ not json");
        Assert.Empty(store.LoadPluginSidebarLayout().Entries);
    }

    [Fact]
    public void MenuTitles_ShowSingleName()
    {
        var single = new PluginManifest { Id = "mouse-share", Name = "共享鼠标", Menus = [new PluginMenuSpec { Id = "main", Title = "共享鼠标 - 屏幕排列" }] };
        Assert.Equal("共享鼠标", PluginMenuTitles.Display(single, single.Menus[0]));

        var multi = new PluginManifest
        {
            Id = "screen-share",
            Name = "屏幕共享",
            Menus = [new PluginMenuSpec { Id = "main", Title = "屏幕共享 - 桌面共享" }, new PluginMenuSpec { Id = "settings", Title = "设置" }]
        };
        Assert.Equal("桌面共享", PluginMenuTitles.Display(multi, multi.Menus[0]));
        Assert.Equal("设置", PluginMenuTitles.Display(multi, multi.Menus[1]));
    }

    [Fact]
    public void OfficialManifests_KeepLegacyTitles_AndDisplayOnlyPluginName()
    {
        var root = FindRepoRoot();
        var manifests = Directory.GetFiles(Path.Combine(root, "plugins"), "manifest.json", SearchOption.AllDirectories);
        Assert.NotEmpty(manifests);
        foreach (var file in manifests)
        {
            var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(file))!;
            Assert.True(MenuNamingValidator.Validate(manifest).IsValid, file);
            // 2.0.2 之前的主程序要求“插件名 - 功能”，官方清单保持这种写法；新主程序侧栏只显示插件名
            Assert.All(manifest.Menus, m =>
            {
                Assert.StartsWith(manifest.Name + " - ", m.Title);
                Assert.Equal(manifest.Name, PluginMenuTitles.Display(manifest, m));
            });
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "plugins", "ScreenShare")))
        {
            dir = dir.Parent;
        }
        // 构建输出在系统临时目录下（见 Directory.Build.props）：退回到源码目录
        return dir?.FullName ?? Path.GetFullPath(Path.Combine(CallerDirectory(), "..", ".."));
    }

    private static string CallerDirectory([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
