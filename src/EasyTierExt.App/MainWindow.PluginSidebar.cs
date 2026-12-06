using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Plugins;
using ShapePath = Avalonia.Controls.Shapes.Path;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 左侧“扩展插件”侧栏：插件项与文件夹组成的树（文件夹只在根级），可拖动排序、拖入文件夹，
/// 文件夹可展开 / 收起、重命名、删除。布局由 <see cref="PluginSidebarLayout"/> 计算并保存在 config/plugin_sidebar.json。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>按下后移动超过该距离（像素）才开始拖动，避免误触点击导航。</summary>
    internal const double SidebarDragThreshold = 4;

    /// <summary>文件夹内插件项的缩进。</summary>
    private const double SidebarIndent = 22;

    private static string NewFolderDefaultName => Tr("新建文件夹", "New folder");

    private const string ChevronGeometry = "M 4.5,2.5 L 8,6 L 4.5,9.5";
    private const string FolderGeometry = "M 1.5,3.5 Q 1.5,2.5 2.5,2.5 L 5.2,2.5 L 6.6,4 L 11.5,4 Q 12.5,4 12.5,5 L 12.5,11 Q 12.5,12 11.5,12 L 2.5,12 Q 1.5,12 1.5,11 Z";

    private static readonly IBrush SidebarIconBrush = new ImmutableSolidColorBrush(Color.FromRgb(142, 146, 159));
    private static readonly IBrush SidebarAccentBrush = new ImmutableSolidColorBrush(Color.FromRgb(124, 92, 255));
    private static readonly IBrush SidebarFolderDropBrush = new ImmutableSolidColorBrush(Color.FromArgb(56, 124, 92, 255));
    private static readonly IBrush SidebarHoverBrush = new ImmutableSolidColorBrush(Color.FromRgb(37, 37, 43));

    private PluginSidebarLayout? _sidebarLayout;

    /// <summary>侧栏布局写盘在后台按顺序进行（不让界面等待磁盘）；退出前等它写完。</summary>
    internal Task PendingSidebarSave { get; private set; } = Task.CompletedTask;

    /// <summary>正在编辑的文件夹名称输入框：编辑期间插件菜单变化不重建侧栏，保留草稿与焦点。</summary>
    private TextBox? _sidebarNameEditor;
    private readonly List<SidebarRow> _sidebarRows = [];
    private SidebarDragState? _sidebarDrag;
    private Border? _sidebarDropLine;
    private Border? _sidebarDropFolderRow;
    private bool _sidebarHeaderWired;

    /// <summary>正在内联重命名的文件夹 id。</summary>
    private string? _renamingFolderId;

    /// <summary>正在输入新文件夹的名称（回车后才真正新建）。</summary>
    private bool _creatingFolder;

    /// <summary>侧栏中的一行：插件项（<see cref="SidebarRef.Item"/>）或文件夹行。</summary>
    private sealed record SidebarRow(Border Element, SidebarRef Ref, string? ParentFolderId);

    private sealed class SidebarDragState
    {
        public required SidebarRef Source { get; init; }
        public required Border Element { get; init; }
        public required Point Start { get; init; }
        public required Action OnClick { get; init; }
        public bool Dragging { get; set; }
        public SidebarDropTarget? Target { get; set; }
    }

    private PluginSidebarLayout SidebarLayout => _sidebarLayout ??= _configStore.LoadPluginSidebarLayout();

    /// <summary>当前侧栏布局（无界面测试用）。</summary>
    internal PluginSidebarLayout CurrentSidebarLayout => SidebarLayout;

    /// <summary>侧栏是否正在拖动（无界面测试用）。</summary>
    internal bool IsSidebarDragging => _sidebarDrag?.Dragging == true;

    private void RebuildPluginMenus()
    {
        WireSidebarHeader();
        ClearSidebarDropFeedback();
        if (_sidebarDrag is not null)
        {
            _sidebarDrag.Element.Opacity = 1;
            _sidebarDrag = null;
        }

        // 当前可显示的插件项（已启用插件的菜单）与显示名称
        var manifests = _pluginManager.GetInstalledPlugins().ToDictionary(p => p.Manifest.Id, p => p.Manifest, StringComparer.Ordinal);
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (pluginId, menu) in _pluginManager.GetActivePluginMenus())
        {
            var key = PluginSidebarLayout.ItemKey(pluginId, menu.Id);
            titles[key] = manifests.TryGetValue(pluginId, out var manifest) ? PluginMenuTitles.Display(manifest, menu) : menu.Title;
        }

        var merged = SidebarLayout.Merge(titles.Keys);
        if (!SidebarLayoutEquals(merged, SidebarLayout))
        {
            _sidebarLayout = merged;
            SaveSidebarLayout();
        }
        else
        {
            _sidebarLayout = merged;
        }

        if (_renamingFolderId is not null && SidebarLayout.FindFolder(_renamingFolderId) is null)
        {
            _renamingFolderId = null;
            _sidebarNameEditor = null;
        }

        // 正在编辑文件夹名称：不拆掉仍在接收焦点与输入法消息的输入框（编辑结束时一定会重建侧栏）
        if (_sidebarNameEditor is not null)
        {
            SyncPluginWindows(titles);
            return;
        }

        while (PluginMenuPanel.Children.Count > 1)
        {
            PluginMenuPanel.Children.RemoveAt(1);
        }
        foreach (var key in _navButtons.Keys.Where(k => k.StartsWith("plugin:", StringComparison.Ordinal)).ToList())
        {
            _navButtons.Remove(key);
        }
        _sidebarRows.Clear();

        foreach (var node in SidebarLayout.Entries)
        {
            if (node.IsFolder)
            {
                var visible = (node.Items ?? []).Where(titles.ContainsKey).ToList();
                AddSidebarFolderRow(node, visible.Count);
                if (node.IsExpanded)
                {
                    for (int i = 0; i < visible.Count; i++)
                    {
                        AddSidebarPluginRow(visible[i], titles[visible[i]], node.Id, isFirstChild: i == 0, isLastChild: i == visible.Count - 1);
                    }
                }
            }
            else if (node.Key is not null && titles.TryGetValue(node.Key, out var title))
            {
                AddSidebarPluginRow(node.Key, title, null);
            }
        }

        if (_creatingFolder)
        {
            AddSidebarNewFolderRow();
        }
        HighlightActiveNav();
        SyncPluginWindows(titles);
    }

    private static bool SidebarLayoutEquals(PluginSidebarLayout a, PluginSidebarLayout b) =>
        JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    private void SaveSidebarLayout()
    {
        var layout = SidebarLayout;
        var previous = PendingSidebarSave;
        PendingSidebarSave = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            try
            {
                _configStore.SavePluginSidebarLayout(layout);
            }
            catch
            {
                // 布局保存失败不影响使用（下次启动按默认顺序）
            }
        });
    }

    private void UpdateSidebarLayout(PluginSidebarLayout next)
    {
        _sidebarLayout = next;
        SaveSidebarLayout();
        RebuildPluginMenus();
    }

    /// <summary>插件卸载：从侧栏布局中删除它的菜单项。</summary>
    private void RemovePluginFromSidebar(string pluginId)
    {
        _sidebarLayout = SidebarLayout.RemovePlugin(pluginId);
        SaveSidebarLayout();
    }

    private void WireSidebarHeader()
    {
        if (_sidebarHeaderWired) return;
        _sidebarHeaderWired = true;

        NewFolderButton.PointerEntered += (_, _) => NewFolderButton.Background = SidebarHoverBrush;
        NewFolderButton.PointerExited += (_, _) => NewFolderButton.Background = Brushes.Transparent;
        NewFolderButton.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(NewFolderButton).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            BeginCreateSidebarFolder();
        };
    }

    /// <summary>新建文件夹：在根级末尾显示名称输入框，回车确认、Esc 取消。</summary>
    internal void BeginCreateSidebarFolder()
    {
        if (_creatingFolder) return;
        _sidebarNameEditor = null;
        _renamingFolderId = null;
        _creatingFolder = true;
        RebuildPluginMenus();
    }

    /// <summary>进入文件夹的内联重命名。</summary>
    internal void BeginRenameSidebarFolder(string folderId)
    {
        if (_renamingFolderId == folderId) return;
        _sidebarNameEditor = null;
        _creatingFolder = false;
        _renamingFolderId = folderId;
        RebuildPluginMenus();
    }

    #region Rows

    private void AddSidebarPluginRow(string key, string title, string? parentFolderId, bool isFirstChild = false, bool isLastChild = false)
    {
        var route = "plugin:" + key;
        var border = CreateNavRow(title);
        var sref = SidebarRef.Item(key);
        AttachSidebarDrag(border, sref, () => NavigateTo(route));
        border.ContextMenu = BuildSidebarItemMenu(key, parentFolderId);

        _navButtons[route] = border;
        _sidebarRows.Add(new SidebarRow(border, sref, parentFolderId));
        if (parentFolderId is null)
        {
            PluginMenuPanel.Children.Add(border);
            return;
        }

        // 文件夹内的行：左侧缩进处画树形连线（竖线从文件夹箭头下方引出，每行一个横向分支，最后一行竖线到分支处为止）
        var wrapper = new Grid { Tag = "tree-child" };
        wrapper.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SidebarIndent) });
        wrapper.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var connector = new SidebarTreeConnector { IsFirst = isFirstChild, IsLast = isLastChild, Gap = PluginMenuPanel.Spacing, IsHitTestVisible = false };
        Grid.SetColumn(connector, 0);
        Grid.SetColumn(border, 1);
        wrapper.Children.Add(connector);
        wrapper.Children.Add(border);
        PluginMenuPanel.Children.Add(wrapper);
    }

    /// <summary>侧栏文件夹子项左侧的树形连线：竖线对齐文件夹箭头中心，横线连到行首。</summary>
    private sealed class SidebarTreeConnector : Control
    {
        /// <summary>竖线的横坐标：与文件夹行箭头的中心对齐（行内边距 6 + 箭头宽 12 的一半）。</summary>
        private const double LineX = 12;

        private static readonly IPen LinePen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(92, 95, 110)), 1);

        public bool IsFirst { get; init; }

        public bool IsLast { get; init; }

        /// <summary>行间距：竖线向上（和非末行向下）延伸到间隙里，相邻行的线连成一条。</summary>
        public double Gap { get; init; }

        public override void Render(DrawingContext context)
        {
            var h = Bounds.Height;
            var mid = Math.Round(h / 2) + 0.5;
            var x = LineX + 0.5;
            // 第一行再往上接到文件夹箭头下方（越过文件夹行的下内边距）；其他行只补上行间距
            context.DrawLine(LinePen, new Point(x, IsFirst ? -Gap - 6 : -Gap), new Point(x, IsLast ? mid : h));
            context.DrawLine(LinePen, new Point(x, mid), new Point(Bounds.Width - 2, mid));
        }
    }

    private void AddSidebarFolderRow(PluginSidebarNode folder, int visibleCount)
    {
        var folderId = folder.Id!;
        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 7, 6, 7),
            Background = Brushes.Transparent,
            Tag = "folder:" + folderId
        };

        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var chevron = new ShapePath
        {
            Data = Geometry.Parse(ChevronGeometry),
            Stroke = SidebarIconBrush,
            StrokeThickness = 1.5,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Width = 12,
            Height = 12,
            Stretch = Stretch.None,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = folder.IsExpanded ? new RotateTransform(90) : null,
            Tag = "chevron"
        };
        var icon = new ShapePath
        {
            Data = Geometry.Parse(FolderGeometry),
            Stroke = SidebarIconBrush,
            StrokeThickness = 1.2,
            StrokeJoin = PenLineJoin.Round,
            Width = 14,
            Height = 14,
            Stretch = Stretch.None,
            VerticalAlignment = VerticalAlignment.Center
        };

        Control name;
        bool renaming = _renamingFolderId == folderId;
        if (renaming)
        {
            name = CreateSidebarNameEditor(folder.Name ?? string.Empty,
                commit: n =>
                {
                    if (_renamingFolderId != folderId) return;
                    _renamingFolderId = null;
                    UpdateSidebarLayout(SidebarLayout.RenameFolder(folderId, n));
                },
                cancel: () =>
                {
                    if (_renamingFolderId != folderId) return;
                    _renamingFolderId = null;
                    RebuildPluginMenus();
                });
        }
        else
        {
            name = new TextBlock
            {
                Text = folder.Name,
                FontSize = 13,
                Foreground = RgbBrush(185, 190, 200),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        var count = new TextBlock
        {
            Text = visibleCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            FontSize = 11,
            Foreground = RgbBrush(107, 114, 128),
            VerticalAlignment = VerticalAlignment.Center,
            Tag = "count"
        };

        var dots = new Border
        {
            Width = 20,
            Height = 18,
            CornerRadius = new CornerRadius(4),
            Background = Brushes.Transparent,
            Opacity = 0,
            Cursor = new Cursor(StandardCursorType.Hand),
            Tag = "more",
            Child = new ShapePath
            {
                Data = new GeometryGroup
                {
                    Children = new GeometryCollection
                    {
                        new EllipseGeometry(new Rect(1.5, 4.8, 2.4, 2.4)),
                        new EllipseGeometry(new Rect(5.8, 4.8, 2.4, 2.4)),
                        new EllipseGeometry(new Rect(10.1, 4.8, 2.4, 2.4))
                    }
                },
                Fill = SidebarIconBrush,
                Width = 14,
                Height = 12,
                Stretch = Stretch.None,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        ToolTip.SetTip(dots, Tr("更多操作", "More actions"));

        Grid.SetColumn(chevron, 0);
        Grid.SetColumn(icon, 1);
        Grid.SetColumn(name, 2);
        Grid.SetColumn(count, 3);
        Grid.SetColumn(dots, 4);
        row.Children.Add(chevron);
        row.Children.Add(icon);
        row.Children.Add(name);
        row.Children.Add(count);
        row.Children.Add(dots);
        border.Child = row;

        var menu = BuildSidebarFolderMenu(folderId);
        border.ContextMenu = menu;
        border.PointerEntered += (_, _) => dots.Opacity = 1;
        border.PointerExited += (_, _) => { if (!menu.IsOpen) dots.Opacity = 0; };
        menu.Closed += (_, _) => { if (!border.IsPointerOver) dots.Opacity = 0; };
        dots.PointerEntered += (_, _) => dots.Background = SidebarHoverBrush;
        dots.PointerExited += (_, _) => dots.Background = Brushes.Transparent;
        dots.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(dots).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            dots.Opacity = 1;
            menu.Open(dots);
        };

        if (!renaming)
        {
            AttachSidebarDrag(border, SidebarRef.Folder(folderId), () => Dispatcher.UIThread.Post(() => UpdateSidebarLayout(SidebarLayout.ToggleExpanded(folderId))));
        }
        _sidebarRows.Add(new SidebarRow(border, SidebarRef.Folder(folderId), null));
        PluginMenuPanel.Children.Add(border);
    }

    private void AddSidebarNewFolderRow()
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 5, 6, 5),
            Background = Brushes.Transparent,
            Tag = "new-folder"
        };
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new ShapePath
        {
            Data = Geometry.Parse(FolderGeometry),
            Stroke = SidebarIconBrush,
            StrokeThickness = 1.2,
            StrokeJoin = PenLineJoin.Round,
            Width = 14,
            Height = 14,
            Stretch = Stretch.None,
            VerticalAlignment = VerticalAlignment.Center
        };
        var editor = CreateSidebarNameEditor(NewFolderDefaultName,
            commit: n =>
            {
                // 侧栏重建时旧输入框也会结束编辑：只认第一次，避免重复新建
                if (!_creatingFolder) return;
                _creatingFolder = false;
                UpdateSidebarLayout(SidebarLayout.CreateFolder(n, out _));
            },
            cancel: () =>
            {
                if (!_creatingFolder) return;
                _creatingFolder = false;
                RebuildPluginMenus();
            });
        Grid.SetColumn(icon, 1);
        Grid.SetColumn(editor, 2);
        row.Children.Add(icon);
        row.Children.Add(editor);
        border.Child = row;
        PluginMenuPanel.Children.Add(border);
    }

    /// <summary>
    /// 内联名称输入框：回车确认（空名称不接受）、Esc 取消；失去焦点、点输入框以外的任何地方或窗口失去激活时，
    /// 有名称就确认，否则取消（3.0.4 起；之前点空白处不会失焦，输入框一直停在编辑状态）。
    /// </summary>
    private TextBox CreateSidebarNameEditor(string initial, Action<string> commit, Action cancel)
    {
        var box = new TextBox
        {
            Text = initial,
            FontSize = 13,
            MinHeight = 0,
            Padding = new Thickness(4, 2, 4, 2),
            VerticalAlignment = VerticalAlignment.Center,
            MaxLength = PluginSidebarLayout.MaxFolderNameLength,
            Watermark = Tr("文件夹名称", "Folder name"),
            Tag = "folder-name-editor"
        };
        _sidebarNameEditor = box;
        bool done = false;
        void Finish(bool accept)
        {
            if (done || _sidebarNameEditor != box) return;
            var normalized = PluginSidebarLayout.NormalizeFolderName(box.Text);
            if (accept && normalized is null) return;
            done = true;
            Unhook();
            // 在当前输入事件处理完后再重建侧栏（重建会移除这个输入框）
            Dispatcher.UIThread.Post(() =>
            {
                if (_sidebarNameEditor != box) return;
                _sidebarNameEditor = null;
                if (accept) commit(normalized!);
                else cancel();
            });
        }
        // 离开编辑：有名称就确认，没有就取消
        void Leave() => Finish(accept: PluginSidebarLayout.NormalizeFolderName(box.Text) is not null);

        TopLevel? top = null;
        void OnPointerPressedAnywhere(object? sender, PointerPressedEventArgs e)
        {
            if (e.Source is Visual v && (ReferenceEquals(v, box) || box.IsVisualAncestorOf(v))) return;
            Leave();
        }
        void OnDeactivated(object? sender, EventArgs e) => Leave();
        void Unhook()
        {
            if (top is null) return;
            top.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressedAnywhere);
            if (top is Window w) w.Deactivated -= OnDeactivated;
            top = null;
        }
        box.AttachedToVisualTree += (_, _) =>
        {
            if (done || top is not null) return;
            top = TopLevel.GetTopLevel(box);
            if (top is null) return;
            top.AddHandler(InputElement.PointerPressedEvent, OnPointerPressedAnywhere, RoutingStrategies.Tunnel, handledEventsToo: true);
            if (top is Window w) w.Deactivated += OnDeactivated;
        };
        // 被移出界面（侧栏重建，重建后的新输入框接着编辑）：只解除挂在窗口上的事件，不确认也不取消
        box.DetachedFromVisualTree += (_, _) =>
        {
            if (done) return;
            done = true;
            Unhook();
        };
        box.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Finish(accept: true);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Finish(accept: false);
            }
        }, RoutingStrategies.Tunnel);
        // 失去焦点：等这次输入处理完，仍在界面上且焦点没有回来时才确认（被移出界面引起的失焦不算）
        box.LostFocus += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!done && box.GetVisualRoot() is not null && !box.IsKeyboardFocusWithin) Leave();
        });
        box.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (done || _sidebarNameEditor != box || TopLevel.GetTopLevel(box) != this) return;
            box.Focus();
            box.SelectAll();
        });
        return box;
    }

    #endregion

    #region Context Menus

    private ContextMenu BuildSidebarFolderMenu(string folderId)
    {
        var menu = new ContextMenu { Placement = PlacementMode.Pointer };
        var rename = new MenuItem { Header = Tr("重命名", "Rename") };
        rename.Click += (_, _) => BeginRenameSidebarFolder(folderId);
        var delete = new MenuItem { Header = Tr("删除文件夹", "Delete folder") };
        ToolTip.SetTip(delete, Tr("其中的插件移回根级，不会卸载插件", "Its plugins move back to the top level. Nothing is uninstalled"));
        delete.Click += (_, _) => Dispatcher.UIThread.Post(() => UpdateSidebarLayout(SidebarLayout.DeleteFolder(folderId)));
        menu.Items.Add(rename);
        menu.Items.Add(delete);
        return menu;
    }

    private ContextMenu BuildSidebarItemMenu(string key, string? currentFolderId)
    {
        var menu = new ContextMenu { Placement = PlacementMode.Pointer };
        // 把插件页面分离到独立窗口 / 收回到主窗口
        var detach = BuildDetachMenuItem(key);
        menu.Opening += (_, _) => RefreshDetachMenuItem(detach, key);
        menu.Items.Add(detach);
        menu.Items.Add(new Separator());
        var moveTo = new MenuItem { Header = Tr("移动到文件夹", "Move to folder") };
        var folders = SidebarLayout.Entries.Where(e => e.IsFolder).ToList();
        foreach (var folder in folders)
        {
            var id = folder.Id!;
            var item = new MenuItem
            {
                Header = folder.Name,
                IsEnabled = id != currentFolderId
            };
            item.Click += (_, _) => Dispatcher.UIThread.Post(() => UpdateSidebarLayout(SidebarLayout.MoveToFolder(key, id)));
            moveTo.Items.Add(item);
        }
        if (folders.Count == 0)
        {
            moveTo.Items.Add(new MenuItem { Header = Tr("（暂无文件夹）", "(No folders yet)"), IsEnabled = false });
        }
        moveTo.Items.Add(new Separator());
        var moveOut = new MenuItem { Header = Tr("移出文件夹", "Move out of folder"), IsEnabled = currentFolderId is not null };
        moveOut.Click += (_, _) => Dispatcher.UIThread.Post(() => UpdateSidebarLayout(SidebarLayout.MoveOutOfFolder(key)));
        moveTo.Items.Add(moveOut);
        menu.Items.Add(moveTo);
        return menu;
    }

    #endregion

    #region Drag & Drop

    /// <summary>
    /// 行的按下 / 移动 / 松开：移动不超过 <see cref="SidebarDragThreshold"/> 时松开算点击（<paramref name="onClick"/>），
    /// 超过后开始拖动，松开时按指针位置移动节点。
    /// </summary>
    private void AttachSidebarDrag(Border border, SidebarRef source, Action onClick)
    {
        border.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            _sidebarDrag = new SidebarDragState
            {
                Source = source,
                Element = border,
                Start = e.GetPosition(PluginMenuPanel),
                OnClick = onClick
            };
            e.Pointer.Capture(border);
        };
        border.PointerMoved += (_, e) =>
        {
            var drag = _sidebarDrag;
            if (drag is null || drag.Element != border) return;
            var p = e.GetPosition(PluginMenuPanel);
            if (!drag.Dragging)
            {
                var d = p - drag.Start;
                if (Math.Sqrt(d.X * d.X + d.Y * d.Y) <= SidebarDragThreshold) return;
                drag.Dragging = true;
                border.Opacity = 0.5;
            }
            drag.Target = ComputeSidebarDropTarget(drag.Source, p);
            ShowSidebarDropFeedback(drag.Target);
            e.Handled = true;
        };
        border.PointerReleased += (_, e) =>
        {
            var drag = _sidebarDrag;
            if (drag is null || drag.Element != border) return;
            _sidebarDrag = null;
            e.Pointer.Capture(null);
            border.Opacity = 1;
            ClearSidebarDropFeedback();
            e.Handled = true;
            if (!drag.Dragging)
            {
                drag.OnClick();
            }
            else if (drag.Target is { } target)
            {
                var next = SidebarLayout.Move(drag.Source, target);
                // 在当前输入事件处理完后再重建侧栏
                Dispatcher.UIThread.Post(() => UpdateSidebarLayout(next));
            }
        };
        border.PointerCaptureLost += (_, _) =>
        {
            var drag = _sidebarDrag;
            if (drag is null || drag.Element != border) return;
            _sidebarDrag = null;
            border.Opacity = 1;
            ClearSidebarDropFeedback();
        };
    }

    /// <summary>
    /// 按指针位置（PluginMenuPanel 坐标）计算放置位置：项的上半 / 下半插入其前 / 后；
    /// 拖插件项到文件夹行（上方 1/4 以外）放入该文件夹；拖文件夹只在根级前后；标题行与下方空白放到根级末尾。
    /// 放下后不会改变位置时返回 null。
    /// </summary>
    private SidebarDropTarget? ComputeSidebarDropTarget(SidebarRef source, Point p)
    {
        if (_sidebarRows.Count == 0) return SidebarDropTarget.RootEnd;
        double half = PluginMenuPanel.Spacing / 2;
        double firstTop = RowTop(_sidebarRows[0]);
        if (p.Y < firstTop - half) return SidebarDropTarget.RootEnd;

        SidebarRow? hit = null;
        foreach (var row in _sidebarRows)
        {
            if (p.Y < RowTop(row) + row.Element.Bounds.Height + half)
            {
                hit = row;
                break;
            }
        }
        if (hit is null) return SidebarDropTarget.RootEnd;

        double h = Math.Max(1, hit.Element.Bounds.Height);
        double rel = Math.Clamp((p.Y - RowTop(hit)) / h, 0, 1);
        SidebarDropTarget target;
        if (source.Kind == SidebarNodeKind.Item)
        {
            if (hit.Ref.Kind == SidebarNodeKind.Folder)
            {
                target = rel < 0.25 ? SidebarDropTarget.Before(hit.Ref) : SidebarDropTarget.Into(hit.Ref.Id);
            }
            else
            {
                target = rel < 0.5 ? SidebarDropTarget.Before(hit.Ref) : SidebarDropTarget.After(hit.Ref);
            }
        }
        else if (hit.ParentFolderId is not null)
        {
            // 文件夹不嵌套：拖到文件夹内的插件项上时放在那个文件夹之后
            target = SidebarDropTarget.After(SidebarRef.Folder(hit.ParentFolderId));
        }
        else
        {
            target = rel < 0.5 ? SidebarDropTarget.Before(hit.Ref) : SidebarDropTarget.After(hit.Ref);
        }

        if (target.Kind != SidebarDropKind.RootEnd && target.Target == source) return null;
        if (target.Kind == SidebarDropKind.IntoFolder && SidebarLayout.FolderOf(source.Id) == target.Target.Id) return null;
        return target;
    }

    private double RowTop(SidebarRow row) =>
        row.Element.TranslatePoint(new Point(0, 0), PluginMenuPanel)?.Y ?? row.Element.Bounds.Y;

    private void ShowSidebarDropFeedback(SidebarDropTarget? target)
    {
        ClearSidebarDropFeedback();
        if (target is not { } t) return;

        if (t.Kind == SidebarDropKind.IntoFolder)
        {
            var folderRow = _sidebarRows.FirstOrDefault(r => r.Ref == t.Target);
            if (folderRow is not null)
            {
                folderRow.Element.Background = SidebarFolderDropBrush;
                _sidebarDropFolderRow = folderRow.Element;
            }
            return;
        }

        double half = PluginMenuPanel.Spacing / 2;
        double y;
        double left = 0;
        if (t.Kind == SidebarDropKind.RootEnd)
        {
            y = _sidebarRows.Count > 0
                ? RowTop(_sidebarRows[^1]) + _sidebarRows[^1].Element.Bounds.Height + half
                : PluginMenuHeader.Bounds.Bottom + half;
        }
        else
        {
            int index = _sidebarRows.FindIndex(r => r.Ref == t.Target);
            if (index < 0) return;
            var row = _sidebarRows[index];
            left = row.ParentFolderId is null ? 0 : SidebarIndent;
            if (t.Kind == SidebarDropKind.Before)
            {
                y = RowTop(row) - half;
            }
            else
            {
                // 文件夹之后：画在它最后一个显示的子项下方
                var last = row;
                if (row.Ref.Kind == SidebarNodeKind.Folder)
                {
                    for (int i = index + 1; i < _sidebarRows.Count && _sidebarRows[i].ParentFolderId == row.Ref.Id; i++)
                    {
                        last = _sidebarRows[i];
                    }
                }
                y = RowTop(last) + last.Element.Bounds.Height + half;
            }
        }

        _sidebarDropLine ??= new Border
        {
            Height = 2,
            CornerRadius = new CornerRadius(1),
            Background = SidebarAccentBrush,
            IsHitTestVisible = false
        };
        _sidebarDropLine.Width = Math.Max(0, PluginMenuPanel.Bounds.Width - left);
        Canvas.SetLeft(_sidebarDropLine, left);
        Canvas.SetTop(_sidebarDropLine, y - 1);
        if (!PluginDropOverlay.Children.Contains(_sidebarDropLine))
        {
            PluginDropOverlay.Children.Add(_sidebarDropLine);
        }
    }

    private void ClearSidebarDropFeedback()
    {
        if (_sidebarDropLine is not null)
        {
            PluginDropOverlay.Children.Remove(_sidebarDropLine);
        }
        if (_sidebarDropFolderRow is not null)
        {
            _sidebarDropFolderRow.Background = Brushes.Transparent;
            _sidebarDropFolderRow = null;
        }
    }

    /// <summary>当前显示的插入指示线位置（PluginMenuPanel 坐标，无界面测试用）；未显示时为 null。</summary>
    internal double? SidebarDropLineY =>
        _sidebarDropLine is not null && PluginDropOverlay.Children.Contains(_sidebarDropLine) ? Canvas.GetTop(_sidebarDropLine) + 1 : null;

    /// <summary>拖动中高亮的文件夹 id（无界面测试用）。</summary>
    internal string? SidebarDropFolderId =>
        _sidebarDropFolderRow?.Tag is string tag && tag.StartsWith("folder:", StringComparison.Ordinal) ? tag["folder:".Length..] : null;

    #endregion
}
