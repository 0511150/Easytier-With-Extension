using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using FileSharePlugin;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 文件类界面组件（section_header / file_list / drop_zone / path_bar）的无界面测试：各宽度下的布局、原地刷新、事件回传，
/// 以及文件分享插件新布局的整页渲染。
/// </summary>
public sealed class FileUiHeadlessTests
{
    private const string PluginId = "file-share";
    private const string MenuId = "main";

    private static JsonElement J<T>(T value) => JsonSerializer.SerializeToElement(value);

    private static UiPageSchema GallerySchema() => new() { Sections = [.. UiGalleryWindow.FileSections()] };

    [AvaloniaFact]
    public void FileSections_RenderAtEveryWidth_WithoutOverflow()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 1100);
        using var _ = viewport;
        var root = renderer.Render(PluginId, MenuId, GallerySchema(), null);
        window.Content = root;
        window.Show();
        try
        {
            foreach (int width in new[] { 1100, 760, 420 })
            {
                window.Width = width;
                Layout(window);
                AssertPanelsDoNotOverflow(root);
            }

            var texts = Texts(root).ToList();
            // 页面标题行：标题、在线网络、设备名
            Assert.Contains("文件分享", texts);
            Assert.Contains("在线网络：1", texts);
            Assert.Contains("GAMING", texts);
            // 卡片标题与操作区
            Assert.Contains("我分享的文件", texts);
            Assert.Contains("接收文件", texts);
            Assert.Contains("2 个待下载", texts);
            Assert.Contains("分享文件", texts);
            Assert.Contains("全部下载", texts);
            // 拖放区、文件行、路径行
            Assert.Contains("将文件拖到这里，或点击选择文件", texts);
            Assert.Contains("项目资料.zip", texts);
            Assert.Contains("128 MB · DESKTOP-PC", texts);
            Assert.Contains(@"D:\Win\Downloads", texts);
            Assert.Contains("更改", texts);
            Assert.Contains("打开目录", texts);

            // 文件行：按类型选图标；已完成为绿色、下载中有进度条
            var rows = Descendants<Border>(root).Where(b => b.Tag is string id && id.StartsWith('r')).ToList();
            Assert.Equal(4, rows.Count);
            var done = Descendants<TextBlock>(root).Single(t => t.Text == "已完成");
            Assert.Equal(Avalonia.Media.Color.FromArgb(255, 34, 197, 94), ((Avalonia.Media.ISolidColorBrush)done.Foreground!).Color);
            var progress = Descendants<ProgressBar>(root).Where(p => p.IsVisible).ToList();
            Assert.Single(progress);
            Assert.Equal(42, progress[0].Value);
            var icons = Descendants<Viewbox>(root).Select(v => v.Tag as string).ToList();
            Assert.Contains(UiIconNames.Archive, icons);
            Assert.Contains(UiIconNames.Image, icons);
            Assert.Contains(UiIconNames.Document, icons);
            Assert.Contains(UiIconNames.Video, icons);

            // 窄屏：卡片标题右侧按钮换到标题下方，但都在卡片内
            window.Width = 420;
            Layout(window);
            var allButton = FindButton(root, "全部下载");
            Assert.True(allButton.Bounds.Width > 0);
            Assert.Empty(actions);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FileList_RowActions_UpdateInPlace_AndRemoveRows()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 900);
        using var _ = viewport;
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "s", Title = "接收文件",
                    Items = [new UiItem { Key = "files", Type = "file_list", Placeholder = "暂时没有文件" }]
                }
            ]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);
            Assert.True(Descendants<TextBlock>(root).Single(t => t.Text == "暂时没有文件").IsEffectivelyVisible);

            object Row(string id, string status, double? progress, object[] acts) => new
            {
                id, title = $"{id}.zip", subtitle = "1 MB · PC", status = new { text = status, tone = UiTones.Accent }, progress, actions = acts,
                menu = new object[] { new { id = "discard", label = "删除下载进度" } }
            };
            object[] cancel = [new { id = "cancel", label = "取消", style = UiItemStyles.Outline }];
            renderer.ApplyValues(new Dictionary<string, JsonElement> { ["files"] = J(new[] { Row("a", "10%", 10, cancel), Row("b", "待下载", null, [new { id = "download", label = "下载", style = UiItemStyles.Accent }]) }) });
            Layout(window);
            Assert.False(Descendants<TextBlock>(root).Single(t => t.Text == "暂时没有文件").IsVisible);

            var rowA = Descendants<Border>(root).Single(b => Equals(b.Tag, "a"));
            var cancelBtn = Descendants<Button>(rowA).Single(b => Equals(b.Tag, "cancel"));
            // 每行一个“⋯”菜单按钮
            Assert.Equal(2, Descendants<Button>(root).Count(b => ToolTip.GetTip(b) as string == "更多操作"));

            // 进度刷新：同一行控件与按钮原地更新，不重建
            renderer.ApplyValues(new Dictionary<string, JsonElement> { ["files"] = J(new[] { Row("a", "55%", 55, cancel), Row("b", "待下载", null, [new { id = "download", label = "下载", style = UiItemStyles.Accent }]) }) });
            Layout(window);
            Assert.Same(rowA, Descendants<Border>(root).Single(b => Equals(b.Tag, "a")));
            Assert.Same(cancelBtn, Descendants<Button>(rowA).Single(b => Equals(b.Tag, "cancel")));
            Assert.Contains("55%", Texts(rowA));
            Assert.Equal(55, Descendants<ProgressBar>(rowA).Single().Value);

            cancelBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var a = Assert.Single(actions);
            Assert.Equal(("files", "cancel", "a"), (a.Key, a.Action, a.RowId));
            Assert.Null(a.Value);

            // 行被移除、顺序变化
            renderer.ApplyValues(new Dictionary<string, JsonElement> { ["files"] = J(new[] { Row("c", "待下载", null, []), Row("b", "待下载", null, []) }) });
            Layout(window);
            Assert.DoesNotContain(Descendants<Border>(root), b => Equals(b.Tag, "a"));
            var ids = Descendants<Border>(root).Where(b => b.Tag is "b" or "c").Select(b => (string)b.Tag!).ToList();
            Assert.Equal(new[] { "c", "b" }, ids);
            // 进度为空时隐藏进度条
            Assert.All(Descendants<ProgressBar>(root), p => Assert.False(p.IsVisible));

            renderer.ApplyValues(new Dictionary<string, JsonElement> { ["files"] = J(Array.Empty<object>()) });
            Layout(window);
            Assert.True(Descendants<TextBlock>(root).Single(t => t.Text == "暂时没有文件").IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void DropZone_PickOnClick_DeliversDroppedPaths_AndMenu()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 800);
        using var _ = viewport;
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "s", Title = "我分享的文件",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "drop", Type = "drop_zone", Label = "将文件拖到这里，或点击选择文件",
                            Menu = FileShareUi.SettingsMenu(true)
                        }
                    ]
                }
            ]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);
            var zone = Descendants<Border>(root).Single(b => DragDrop.GetAllowDrop(b));
            Assert.True(zone.Bounds.Height >= 150);

            // 点击 = 选择文件
            var center = zone.TranslatePoint(new Point(zone.Bounds.Width / 2, zone.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Layout(window);
            var pick = Assert.Single(actions);
            Assert.Equal(("drop", "pick"), (pick.Key, pick.Action));

            // 拖入文件：去重、去空后回传路径数组
            actions.Clear();
            var view = FindDropZoneView(renderer, zone);
            await_(view.DeliverPathsAsync([@"C:\a.txt", "", @"C:\a.txt", @"C:\b.png"]));
            var drop = Assert.Single(actions);
            Assert.Equal("drop", drop.Action);
            Assert.Equal(new[] { @"C:\a.txt", @"C:\b.png" }, drop.Value!.Value.EnumerateArray().Select(e => e.GetString()).ToArray());

            // 没有本地路径时不回传；超过上限时截断
            actions.Clear();
            await_(view.DeliverPathsAsync([]));
            Assert.Empty(actions);
            await_(view.DeliverPathsAsync(Enumerable.Range(0, 1500).Select(i => $"/tmp/{i}")));
            Assert.Equal(DeclarativePluginRenderer.MaxDroppedPaths, Assert.Single(actions).Value!.Value.GetArrayLength());

            // 拖动经过时高亮
            view.SetDragHighlight(true);
            Assert.True(view.IsDragHighlighted);
            view.SetDragHighlight(false);

            // “⋯”菜单按钮在拖放区下方居中
            Assert.NotNull(view.MenuButton);
            var btn = view.MenuButton!;
            double btnCenter = btn.TranslatePoint(new Point(btn.Bounds.Width / 2, 0), zone)!.Value.X;
            Assert.InRange(btnCenter, zone.Bounds.Width / 2 - 1, zone.Bounds.Width / 2 + 1);
            // 按钮直接显示当前选择，菜单更新后跟着变
            Assert.Equal("新分享默认给：所有人", view.MenuButtonText);
            renderer.ApplyValues(new Dictionary<string, JsonElement> { ["drop"] = J(new { menu = FileShareUi.SettingsMenu(false) }) });
            Assert.Equal("新分享默认给：指定用户", view.MenuButtonText);
            // 没有勾选项的菜单退回 “⋯”
            Assert.Null(ScreenLayoutView.MenuSummary(J(new object[] { new { id = "a", label = "甲" } })));

            // disabled 时点击不回传
            actions.Clear();
            renderer.ApplyValues(new Dictionary<string, JsonElement> { ["drop"] = J(new { disabled = true, text = "已暂停" }) });
            Layout(window);
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Layout(window);
            Assert.Empty(actions);
            Assert.Contains("已暂停", Texts(root));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void PathBar_And_HeaderItems_RaiseActions()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 1000);
        using var _ = viewport;
        var root = renderer.Render(PluginId, MenuId, GallerySchema(), null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);
            var change = Descendants<Button>(root).Single(b => Equals(b.Tag, "change"));
            change.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var a = Assert.Single(actions);
            Assert.Equal(("fs_dir", "change", @"D:\Win\Downloads"), (a.Key, a.Action, a.Value!.Value.GetString()));

            // 路径刷新后回传新路径；“更改”紧跟路径，“打开目录”靠右
            renderer.ApplyValues(new Dictionary<string, JsonElement> { ["fs_dir"] = J("/home/me/下载") });
            Layout(window);
            var openDir = Descendants<Button>(root).Single(b => Equals(b.Tag, "open_dir"));
            openDir.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(("open_dir", "/home/me/下载"), (actions[^1].Action, actions[^1].Value!.Value.GetString()));
            var pathText = Descendants<TextBlock>(root).Single(t => t.Text == "/home/me/下载");
            Assert.True(change.TranslatePoint(default, root)!.Value.X < openDir.TranslatePoint(default, root)!.Value.X);
            Assert.True(change.TranslatePoint(default, root)!.Value.X > pathText.TranslatePoint(default, root)!.Value.X);

            // 图标按钮与标题行按钮
            actions.Clear();
            var refresh = Descendants<Button>(root).Single(b => ToolTip.GetTip(b) as string == "刷新");
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            FindButton(root, "全部下载").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { ("fs_refresh", "click"), ("fs_all", "click") }, actions.Select(x => (x.Key, x.Action)).ToArray());

            // 徽标可隐藏；按钮可禁用；标题行状态可换图标与颜色
            renderer.ApplyValues(new Dictionary<string, JsonElement>
            {
                ["fs_pending"] = J(new { text = "0 个待下载", visible = false }),
                ["fs_all"] = J(new { disabled = true }),
                ["fs_refresh"] = J(new { disabled = true }),
                ["fs_net"] = J(new { text = "暂无在线网络", severity = "warning", icon = UiIconNames.Warning })
            });
            Layout(window);
            Assert.False(Descendants<TextBlock>(root).Single(t => t.Text == "0 个待下载").IsEffectivelyVisible);
            Assert.False(FindButton(root, "全部下载").IsEnabled);
            Assert.False(refresh.IsEnabled);
            Assert.Contains("暂无在线网络", Texts(root));
            Assert.Contains(UiIconNames.Warning, Descendants<Viewbox>(root).Select(v => v.Tag as string));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FileSharePage_ModernLayout_RendersInDesignOrder()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 900);
        using var _ = viewport;
        var page = FileShareUi.BuildPage(new FileSharePageModel(false, [], [("dev1", "LAPTOP")], true, 2, "a.zip", true, [], true, "/home/me/Downloads"));
        var root = renderer.Render(PluginId, MenuId, page, null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);
            double Y(string text) => Descendants<TextBlock>(root).First(t => t.Text == text).TranslatePoint(default, root)!.Value.Y;
            // 页面名称在主程序顶栏，页面里不再重复标题行；“文件”卡片（拖放区 + 分享和接收合在一起的列表）
            Assert.DoesNotContain("文件分享", Texts(root));
            Assert.True(Y("文件") < Y("将文件拖到这里，或点击选择文件"));
            Assert.DoesNotContain(Texts(root), t => t is "我分享的文件" or "接收文件");
            // 分享设置、修改分享对象是浮层，不占页面位置
            Assert.Equal(["edit", "settings"], renderer.Overlays.Keys.Order());
            Assert.DoesNotContain("分享设置", Texts(root));
            Assert.Contains("分享 2 个文件", Texts(renderer.Overlays["settings"].Child!));
            Assert.Contains("修改分享对象 · a.zip", Texts(renderer.Overlays["edit"].Child!));
            // 设计稿去掉的三排：筛选行、“支持多文件分享”、底部说明
            Assert.DoesNotContain(Texts(root), t => t.Contains("支持多文件分享") || t.Contains("不会重复复制") || t.StartsWith("全部 "));
            AssertPanelsDoNotOverflow(root);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FileSharePage_UsesOneFooterDividerWithOrWithoutFiles()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 900);
        using var _ = viewport;
        var page = FileShareUi.BuildPage(new FileSharePageModel(true, [], [], false, 0, null, true, [], true, "/home/me/Downloads",
            DropOverlay: true));
        var root = renderer.Render(PluginId, MenuId, page, null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);
            var heading = Descendants<TextBlock>(root).Single(t => t.Text == "文件");
            var footerLabel = Descendants<TextBlock>(root).Single(t => t.Text.StartsWith("保存至"));
            var fileSection = heading.GetVisualAncestors().OfType<Border>().First(b => b.Child is Grid);
            var footer = footerLabel.GetVisualAncestors().OfType<Border>().First(b => b.Child is LabeledRow);
            Assert.Equal(default, fileSection.BorderThickness);
            Assert.Equal(new Thickness(0, 1, 0, 0), footer.BorderThickness);
            Assert.True(footer.IsEffectivelyVisible);

            renderer.ApplyValues(new Dictionary<string, JsonElement>
            {
                ["files"] = J(new[] { new { id = "example", title = "example.txt" } })
            });
            Layout(window);
            var row = Descendants<Border>(root).Single(b => Equals(b.Tag, "example"));
            Assert.DoesNotContain(row.GetVisualAncestors().OfType<Border>(), b => b.BorderThickness == new Thickness(0, 0, 0, 1));
            Assert.True(footer.IsEffectivelyVisible);
            Assert.True(footer.TranslatePoint(default, root)!.Value.Y > row.TranslatePoint(default, root)!.Value.Y);
            Assert.NotNull(FindButton(footer, "打开目录"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void OverlaySection_FloatsOverPage_AndDismissIsReported()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 900);
        using var _ = viewport;
        UiPageSchema Page(bool withSettings)
        {
            var sections = new List<UiSection>
            {
                new()
                {
                    Id = "overview", Compact = true,
                    Items = [new UiItem { Key = "status", Type = "status", Value = J("已共享 1 台") }, new UiItem { Key = "btn_settings", Type = "button", Label = "同步设置" }]
                },
                new() { Id = "history", Title = "剪贴板历史", Items = [new UiItem { Key = "h", Type = "text", Value = J("历史") }] }
            };
            if (withSettings)
            {
                sections.Insert(1, new UiSection
                {
                    Id = "settings", Title = "同步设置", Overlay = "btn_settings",
                    Items = [new UiItem { Key = "sync_enabled", Type = "switch", Label = "同步剪贴板", Value = J(true) }]
                });
            }
            return new UiPageSchema { Sections = sections };
        }

        // 没有浮层时“剪贴板历史”的位置
        var root = renderer.Render(PluginId, MenuId, Page(false), null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);
            double HistoryY(Visual r) => Descendants<TextBlock>(r).First(t => t.Text == "剪贴板历史").TranslatePoint(default, window)!.Value.Y;
            double before = HistoryY(root);

            // 浮层：不占页面位置（历史不下移），在“同步设置”按钮下方弹出
            root = renderer.Render(PluginId, MenuId, Page(true), null);
            window.Content = root;
            Layout(window);
            Assert.Equal(before, HistoryY(root), 1);
            var popup = Assert.Single(renderer.Overlays).Value;
            Assert.True(popup.IsOpen);
            Assert.Equal(PlacementMode.BottomEdgeAlignedRight, popup.Placement);
            Assert.Contains("同步设置", Texts(Assert.IsType<Button>(popup.PlacementTarget)));
            Assert.Contains("同步剪贴板", Texts(popup.Child!));
            Assert.DoesNotContain("同步剪贴板", Texts(root));

            // 重新渲染时旧浮层静默关闭，不回传 dismiss
            root = renderer.Render(PluginId, MenuId, Page(true), null);
            window.Content = root;
            Layout(window);
            Assert.False(popup.IsOpen);
            Assert.DoesNotContain(actions, a => a.Action == UiOverlay.DismissAction);

            // 点外面 / Esc 关闭：回传 { key: 分组 id, action: dismiss }
            var current = renderer.Overlays["settings"];
            Assert.True(current.IsOpen);
            current.IsOpen = false;
            Layout(window);
            var dismiss = Assert.Single(actions, a => a.Action == UiOverlay.DismissAction);
            Assert.Equal("settings", dismiss.Key);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void PageFileDrop_FillsPluginAreaOnFileDrag_IgnoresText_AndDeliversPaths()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 900);
        window.Height = 600;
        using var _ = viewport;
        var host = new Grid();
        renderer.OverlayHost = host;
        var schema = FileShareUi.BuildPage(new FileSharePageModel(
            true, [], [], false, 0, null, true, [], true, @"C:\dl", PageFileDrop: true));
        var root = renderer.Render(PluginId, MenuId, schema, null);
        host.Children.Add(root);
        window.Content = host;
        window.Show();
        try
        {
            Layout(window);
            var drop = renderer.PageFileDrop;
            Assert.NotNull(drop);
            Assert.False(drop!.IsActive);
            Assert.True(DragDrop.GetAllowDrop(root));

            // 拖动非文件（纯文本）时不触发覆盖层
            var textTransfer = new DataTransfer();
            textTransfer.Add(DataTransferItem.CreateText("hello"));
            var textDrag = new DragEventArgs(DragDrop.DragOverEvent, textTransfer, root, new Point(100, 100), KeyModifiers.None);
            root.RaiseEvent(textDrag);
            Layout(window);
            Assert.False(drop.IsActive);

            // 拖动文件进入插件区域：覆盖层立即激活并铺满整个插件区域
            var filePath = Path.GetTempFileName();
            try
            {
                var storageFile = window.StorageProvider.TryGetFileFromPathAsync(new Uri(filePath)).GetAwaiter().GetResult();
                Assert.NotNull(storageFile);
                var fileTransfer = new DataTransfer();
                fileTransfer.Add(DataTransferItem.CreateFile(storageFile!));

                var enter = new DragEventArgs(DragDrop.DragEnterEvent, fileTransfer, root, new Point(100, 100), KeyModifiers.None);
                root.RaiseEvent(enter);
                Layout(window);
                Assert.True(drop.IsActive);
                Assert.Equal(DragDropEffects.Copy, enter.DragEffects);
                Assert.Equal(root.Bounds.Width, drop.Overlay.Bounds.Width, 1);
                Assert.Equal(root.Bounds.Height, drop.Overlay.Bounds.Height, 1);
                Assert.False(drop.InnerZone.IsHitTestVisible);

                // 底层控件 DragLeave 紧跟覆盖层 DragEnter（同一帧）：不闪烁、保持显示
                root.RaiseEvent(new DragEventArgs(DragDrop.DragLeaveEvent, fileTransfer, root, new Point(100, 100), KeyModifiers.None));
                root.RaiseEvent(new DragEventArgs(DragDrop.DragEnterEvent, fileTransfer, drop.Overlay, new Point(100, 100), KeyModifiers.None));
                Layout(window);
                Assert.True(drop.IsActive);

                // 真正拖出区域：DragLeave 后无后续 DragEnter，延迟帧收起覆盖层
                root.RaiseEvent(new DragEventArgs(DragDrop.DragLeaveEvent, fileTransfer, drop.Overlay, new Point(100, 100), KeyModifiers.None));
                Layout(window);
                Assert.False(drop.IsActive);

                // 再次拖入并松开（Drop）：隐藏覆盖层并回传文件路径
                root.RaiseEvent(new DragEventArgs(DragDrop.DragOverEvent, fileTransfer, root, new Point(100, 100), KeyModifiers.None));
                Layout(window);
                Assert.True(drop.IsActive);

                var dropEvent = new DragEventArgs(DragDrop.DropEvent, fileTransfer, drop.Overlay, new Point(100, 100), KeyModifiers.None);
                root.RaiseEvent(dropEvent);
                Layout(window);
                Assert.False(drop.IsActive);
                Assert.True(dropEvent.Handled);
                var delivered = Assert.Single(actions);
                Assert.Equal(("drop", "drop"), (delivered.Key, delivered.Action));
                Assert.Equal(new[] { filePath }, delivered.Value!.Value.EnumerateArray().Select(e => e.GetString()!).ToArray());
            }
            finally
            {
                try { File.Delete(filePath); } catch { }
            }

            // 仅打开 / 关闭浮层（如“分享 N 个文件”）时原地更新浮层，不重建整页
            var withSettings = FileShareUi.BuildPage(new FileSharePageModel(
                true, [], [], true, 1, null, true, [], true, @"C:\dl", PageFileDrop: true));
            Assert.True(renderer.TryUpdateOverlaysOnly(PluginId, MenuId, withSettings, null));
        }
        finally
        {
            window.Close();
        }
    }

    // ---------------- 工具 ----------------

    private static void await_(Task task) => task.GetAwaiter().GetResult();

    /// <summary>拖放区的视图对象由渲染器持有：通过刷新回调间接取得（按 Border 反查）。</summary>
    private static DeclarativePluginRenderer.DropZoneView FindDropZoneView(DeclarativePluginRenderer renderer, Border zone) =>
        renderer.DropZones.Single(z => ReferenceEquals(z.Zone, zone));

    private static (Window, ViewportHostController, DeclarativePluginRenderer) Create(List<EventUiActionParams> actions, double width)
    {
        var window = new Window { Width = width, Height = 2400 };
        var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((pluginId, _, action) =>
        {
            Assert.Equal(PluginId, pluginId);
            actions.Add(action);
            return Task.CompletedTask;
        }, viewport);
        return (window, viewport, renderer);
    }

    private static void Layout(Window window)
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    private static IEnumerable<T> Descendants<T>(Visual root) => root.GetVisualDescendants().OfType<T>();

    private static IEnumerable<string> Texts(Visual root) =>
        Descendants<TextBlock>(root).Select(t => t.Text ?? t.Inlines?.Text).OfType<string>();

    private static Button FindButton(Visual root, string text) =>
        Descendants<Button>(root).First(b => Descendants<TextBlock>(b).Any(t => t.Text == text));

    private static void AssertPanelsDoNotOverflow(Visual root)
    {
        foreach (var panel in Descendants<Panel>(root).Where(p => p is LabeledRow or FlowPanel or TrimRow))
        {
            if (!panel.IsEffectivelyVisible) continue;
            foreach (var child in panel.Children.Where(c => c.IsVisible))
            {
                Assert.True(child.Bounds.X >= -1, $"{panel.GetType().Name} 的子元素左侧越界：{child.Bounds}");
                Assert.True(child.Bounds.Right <= panel.Bounds.Width + 1,
                    $"{panel.GetType().Name} 的子元素超出面板宽度：{child.Bounds} / {panel.Bounds.Width}");
            }
        }
    }
}
