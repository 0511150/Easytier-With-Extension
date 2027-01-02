using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using EasyTierExt.Contracts.Models;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 原生双栏文件浏览器控件（<c>type: "file_browser"</c>，<see cref="UiFeatures.FileBrowser"/>）：
/// 1:1 复刻桌面文件管理器体验（设备标题栏 + 发送按钮 + 工具栏 + 带图标快捷路径下拉框 +
/// 名称 / 修改日期 / 类型 / 大小 四列勾选列表 + 双击进入 + 内联重命名 + 右键菜单）。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    private const string BrowserArrowLeftPath = "M19 12H5 M12 19l-7-7 7-7";
    private const string BrowserArrowUpPath = "M12 19V5 M5 12l7-7 7 7";
    private const string BrowserArrowRightPath = "M5 12h14 M12 5l7 7-7 7";
    private const string BrowserFolderPlusPath = "M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z M12 10.5v5 M9.5 13h5";
    private const string BrowserFolderFillPath = "M3 6.5A1.5 1.5 0 0 1 4.5 5h4.3l1.7 2H19.5A1.5 1.5 0 0 1 21 8.5v9A1.5 1.5 0 0 1 19.5 19h-15A1.5 1.5 0 0 1 3 17.5z";
    private const string BrowserDrivePath = "M4 13h16v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1z M6 5h12l2 8H4z M16.5 16h.01";

    private Control CreateFileBrowser(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var view = new FileBrowserView(pluginId, menuId, item.Key, RaiseRow);
        if (initial is { ValueKind: JsonValueKind.Object } init) view.Apply(init);
        _updaters[item.Key] = v =>
        {
            if (v.ValueKind == JsonValueKind.Object) view.Apply(v);
        };
        return view.Root;
    }

    private sealed class FileBrowserView
    {
        private static readonly Color HeaderBarBg = Color.FromArgb(255, 31, 31, 36);
        private static readonly Color RowHoverBg = Color.FromArgb(255, 37, 37, 44);
        private static readonly Color RowSelectedBg = Color.FromArgb(255, 37, 48, 65);
        private static readonly Color ColDivider = Color.FromArgb(255, 48, 48, 58);
        private static readonly Color LocalBadgeBg = Color.FromArgb(255, 29, 46, 70);
        private static readonly Color LocalBadgeFg = Color.FromArgb(255, 96, 165, 250);
        private static readonly Color RemoteBadgeBg = Color.FromArgb(255, 18, 53, 44);
        private static readonly Color RemoteBadgeFg = Color.FromArgb(255, 52, 211, 153);
        private static readonly Color FolderAmber = Color.FromArgb(255, 245, 190, 65);
        private static readonly Color FolderAmberStroke = Color.FromArgb(255, 217, 161, 38);

        private readonly string _pluginId;
        private readonly string _menuId;
        private readonly string _key;
        private readonly Action<string, string, string, string, string?, JsonElement?> _raise;

        private readonly DockPanel _headerRow = new() { Height = 38, Margin = new Thickness(0, 0, 0, 8), LastChildFill = false };
        private readonly Button _backBtn;
        private readonly Button _upBtn;
        private readonly Button _refreshBtn;
        private readonly Button _mkdirBtn;
        private readonly ComboBox _pathCombo = new()
        {
            Height = 30,
            MinHeight = 30,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(8, 0, 6, 0)
        };
        private readonly CheckBox _selectAllBox = new()
        {
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        private readonly TextBlock _colName = HeaderLabel("名称");
        private readonly TextBlock _colDate = HeaderLabel("修改日期");
        private readonly TextBlock _colType = HeaderLabel("类型");
        private readonly TextBlock _colSize = HeaderLabel("大小", TextAlignment.Right);
        private readonly StackPanel _rowsPanel = new() { Spacing = 0 };
        private readonly TextBlock _placeholder = new()
        {
            FontSize = 13,
            Foreground = Brush(TextMuted),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(16),
            IsVisible = false
        };

        private bool _updating;
        private bool _canBack;
        private bool _canUp;
        private bool _canRefresh;
        private bool _canMkdir;
        private List<string> _rootPaths = [];
        private List<string> _peerIds = [];
        private string? _lastRenameCommitKey;

        public StackPanel Root { get; } = new() { Spacing = 0 };

        public FileBrowserView(
            string pluginId,
            string menuId,
            string key,
            Action<string, string, string, string, string?, JsonElement?> raise)
        {
            _pluginId = pluginId;
            _menuId = menuId;
            _key = key;
            _raise = raise;

            _backBtn = CreateToolbarIconButton(BrowserArrowLeftPath, Brush(TextBody));
            _upBtn = CreateToolbarIconButton(BrowserArrowUpPath, Brush(TextBody));
            _refreshBtn = CreateToolbarIconButton("M20 12a8 8 0 1 1-2.34-5.66 M20 4v5h-5", Brush(TextBody));
            _mkdirBtn = CreateToolbarIconButton(BrowserFolderPlusPath, Brush(TextBody));

            _backBtn.Click += (_, _) => { if (_canBack) Raise("back", null, null); };
            _upBtn.Click += (_, _) => { if (_canUp) Raise("up", null, null); };
            _refreshBtn.Click += (_, _) => { if (_canRefresh) Raise("refresh", null, null); };
            _mkdirBtn.Click += (_, _) => { if (_canMkdir) Raise("mkdir", null, null); };

            _pathCombo.SelectionChanged += (_, _) =>
            {
                if (_updating || _pathCombo.SelectedIndex < 0 || _pathCombo.SelectedIndex >= _rootPaths.Count) return;
                Raise("navigate", null, JsonSerializer.SerializeToElement(_rootPaths[_pathCombo.SelectedIndex]));
            };

            _selectAllBox.Click += (_, _) =>
            {
                if (_updating) return;
                Raise("select_all", null, JsonSerializer.SerializeToElement(_selectAllBox.IsChecked == true));
            };

            var toolbarGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto,Auto,*"),
                ColumnSpacing = 2,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(_backBtn, 0);
            Grid.SetColumn(_upBtn, 1);
            Grid.SetColumn(_refreshBtn, 2);
            var sep = new Border
            {
                Width = 1,
                Height = 16,
                Background = Brush(ColDivider),
                Margin = new Thickness(6, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(sep, 3);
            Grid.SetColumn(_mkdirBtn, 4);
            Grid.SetColumn(_pathCombo, 5);
            toolbarGrid.Children.Add(_backBtn);
            toolbarGrid.Children.Add(_upBtn);
            toolbarGrid.Children.Add(_refreshBtn);
            toolbarGrid.Children.Add(sep);
            toolbarGrid.Children.Add(_mkdirBtn);
            toolbarGrid.Children.Add(_pathCombo);

            var toolbar = new Border
            {
                Height = 42,
                Padding = new Thickness(8, 0, 8, 0),
                BorderBrush = Brush(RowDivider),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = toolbarGrid
            };

            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("32,*,118,58,72"),
                VerticalAlignment = VerticalAlignment.Stretch
            };
            Grid.SetColumn(_selectAllBox, 0);
            headerGrid.Children.Add(_selectAllBox);
            AddHeaderCell(headerGrid, 1, _colName, leftDivider: false);
            AddHeaderCell(headerGrid, 2, _colDate, leftDivider: true);
            AddHeaderCell(headerGrid, 3, _colType, leftDivider: true);
            AddHeaderCell(headerGrid, 4, _colSize, leftDivider: true);

            var colHeader = new Border
            {
                Height = 32,
                Padding = new Thickness(8, 0, 10, 0),
                Background = Brush(HeaderBarBg),
                BorderBrush = Brush(RowDivider),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = headerGrid
            };

            var bodyLayers = new Grid { MinHeight = 276 };
            bodyLayers.Children.Add(_rowsPanel);
            bodyLayers.Children.Add(_placeholder);

            var scroller = new ScrollViewer
            {
                Height = 276,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = bodyLayers
            };

            var explorerStack = new StackPanel { Spacing = 0 };
            explorerStack.Children.Add(toolbar);
            explorerStack.Children.Add(colHeader);
            explorerStack.Children.Add(scroller);

            var explorerCard = new Border
            {
                Background = Brush(PaneBackground),
                BorderBrush = Brush(PaneBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Child = explorerStack
            };

            Root.Children.Add(_headerRow);
            Root.Children.Add(explorerCard);
        }

        public void Apply(JsonElement data)
        {
            _updating = true;
            try
            {
                string side = GetStr(data, "side") ?? "local";
                bool isRemote = string.Equals(side, "remote", StringComparison.OrdinalIgnoreCase);
                string deviceName = GetStr(data, "device_name") ?? string.Empty;
                string deviceBadge = GetStr(data, "device_badge") ?? (isRemote ? "远端" : "本机");
                string sendLabel = GetStr(data, "send_label") ?? "发送";
                bool canSend = GetBool(data, "can_send");
                string selectedText = GetStr(data, "selected_text") ?? string.Empty;
                string currentPath = GetStr(data, "current_path") ?? string.Empty;
                bool browsable = GetBool(data, "browsable", true);
                bool canBack = GetBool(data, "can_back");
                bool canUp = GetBool(data, "can_up");
                bool canMkdir = GetBool(data, "can_mkdir");
                string? renamingName = GetStr(data, "renaming_name");
                string placeholder = GetStr(data, "placeholder") ?? string.Empty;
                bool allSelected = GetBool(data, "all_selected");

                string tipBack = "返回", tipUp = "上级目录", tipRefresh = "刷新", tipMkdir = "新建文件夹";
                string menuDelete = "删除", menuRename = "重命名", menuSelectAll = "全选", noPeers = "无在线设备";
                if (data.TryGetProperty("labels", out var lbl) && lbl.ValueKind == JsonValueKind.Object)
                {
                    _colName.Text = GetStr(lbl, "col_name") ?? _colName.Text;
                    _colDate.Text = GetStr(lbl, "col_date") ?? _colDate.Text;
                    _colType.Text = GetStr(lbl, "col_type") ?? _colType.Text;
                    _colSize.Text = GetStr(lbl, "col_size") ?? _colSize.Text;
                    tipBack = GetStr(lbl, "tip_back") ?? tipBack;
                    tipUp = GetStr(lbl, "tip_up") ?? tipUp;
                    tipRefresh = GetStr(lbl, "tip_refresh") ?? tipRefresh;
                    tipMkdir = GetStr(lbl, "tip_mkdir") ?? tipMkdir;
                    menuDelete = GetStr(lbl, "menu_delete") ?? menuDelete;
                    menuRename = GetStr(lbl, "menu_rename") ?? menuRename;
                    menuSelectAll = GetStr(lbl, "menu_select_all") ?? menuSelectAll;
                    noPeers = GetStr(lbl, "no_peers") ?? noPeers;
                }

                ToolTip.SetTip(_backBtn, tipBack);
                ToolTip.SetTip(_upBtn, tipUp);
                ToolTip.SetTip(_refreshBtn, tipRefresh);
                ToolTip.SetTip(_mkdirBtn, tipMkdir);

                _canBack = canBack;
                _canUp = canUp;
                _canRefresh = !isRemote || HasPeers(data);
                _canMkdir = canMkdir;
                SetIconBtnEnabled(_backBtn, _canBack);
                SetIconBtnEnabled(_upBtn, _canUp);
                SetIconBtnEnabled(_refreshBtn, _canRefresh);
                SetIconBtnEnabled(_mkdirBtn, _canMkdir);

                BuildHeader(data, isRemote, deviceName, deviceBadge, sendLabel, canSend, selectedText, noPeers);
                BuildPathCombo(data, currentPath);

                _selectAllBox.IsVisible = browsable;
                _selectAllBox.IsChecked = allSelected;

                _rowsPanel.Children.Clear();
                int count = 0;
                if (data.TryGetProperty("entries", out var entriesEl) && entriesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in entriesEl.EnumerateArray())
                    {
                        if (e.ValueKind != JsonValueKind.Object) continue;
                        _rowsPanel.Children.Add(BuildFileRow(
                            e, browsable, renamingName, menuDelete, menuRename, menuSelectAll));
                        count++;
                    }
                }

                _rowsPanel.IsVisible = count > 0;
                _placeholder.Text = placeholder;
                _placeholder.IsVisible = count == 0 && placeholder.Length > 0;
                if (renamingName is null) _lastRenameCommitKey = null;
            }
            finally
            {
                _updating = false;
            }
        }

        private static bool HasPeers(JsonElement data) =>
            data.TryGetProperty("peers", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0;

        private void BuildHeader(
            JsonElement data,
            bool isRemote,
            string deviceName,
            string deviceBadge,
            string sendLabel,
            bool canSend,
            string selectedText,
            string noPeers)
        {
            _headerRow.Children.Clear();

            var badge = new Border
            {
                Background = Brush(isRemote ? RemoteBadgeBg : LocalBadgeBg),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = deviceBadge,
                    FontSize = 11.5,
                    FontWeight = FontWeight.Medium,
                    Foreground = Brush(isRemote ? RemoteBadgeFg : LocalBadgeFg)
                }
            };

            var sendBtn = CreateSendButton(sendLabel, isRemote, canSend);
            sendBtn.Click += (_, _) => Raise("send", null, null);

            var selInfo = new TextBlock
            {
                Text = selectedText,
                FontSize = 12.5,
                Foreground = Brush(TextSecondary),
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = selectedText.Length > 0
            };

            if (!isRemote)
            {
                var left = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center
                };
                left.Children.Add(new TextBlock
                {
                    Text = deviceName,
                    FontSize = 18,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush(TextTitle),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 220
                });
                left.Children.Add(badge);

                var right = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    VerticalAlignment = VerticalAlignment.Center
                };
                right.Children.Add(selInfo);
                right.Children.Add(sendBtn);

                DockPanel.SetDock(left, Dock.Left);
                DockPanel.SetDock(right, Dock.Right);
                _headerRow.Children.Add(left);
                _headerRow.Children.Add(right);
            }
            else
            {
                var left = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    VerticalAlignment = VerticalAlignment.Center
                };
                left.Children.Add(sendBtn);
                left.Children.Add(selInfo);

                var peerCombo = new ComboBox
                {
                    MinWidth = 120,
                    MaxWidth = 210,
                    Height = 32,
                    MinHeight = 32,
                    FontSize = 15,
                    FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    Padding = new Thickness(10, 0, 6, 0)
                };
                _peerIds = [];
                string activePeer = GetStr(data, "peer_id") ?? string.Empty;
                int selIdx = -1;
                if (data.TryGetProperty("peers", out var peersEl) && peersEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in peersEl.EnumerateArray())
                    {
                        string pid = GetStr(p, "id") ?? string.Empty;
                        string plabel = GetStr(p, "label") ?? pid;
                        if (pid.Length == 0) continue;
                        if (pid == activePeer) selIdx = _peerIds.Count;
                        _peerIds.Add(pid);
                        peerCombo.Items.Add(plabel);
                    }
                }
                if (_peerIds.Count == 0)
                {
                    peerCombo.Items.Add(noPeers);
                    peerCombo.SelectedIndex = 0;
                    peerCombo.IsEnabled = false;
                }
                else
                {
                    peerCombo.SelectedIndex = selIdx >= 0 ? selIdx : 0;
                    peerCombo.SelectionChanged += (_, _) =>
                    {
                        if (_updating || peerCombo.SelectedIndex < 0 || peerCombo.SelectedIndex >= _peerIds.Count) return;
                        Raise("peer", null, JsonSerializer.SerializeToElement(_peerIds[peerCombo.SelectedIndex]));
                    };
                }

                var right = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center
                };
                right.Children.Add(badge);
                right.Children.Add(peerCombo);

                DockPanel.SetDock(left, Dock.Left);
                DockPanel.SetDock(right, Dock.Right);
                _headerRow.Children.Add(left);
                _headerRow.Children.Add(right);
            }
        }

        private void BuildPathCombo(JsonElement data, string currentPath)
        {
            _pathCombo.Items.Clear();
            _rootPaths = [];
            int selectedIdx = -1;

            if (data.TryGetProperty("roots", out var rootsEl) && rootsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in rootsEl.EnumerateArray())
                {
                    string label = GetStr(r, "label") ?? string.Empty;
                    string path = GetStr(r, "path") ?? string.Empty;
                    string icon = GetStr(r, "icon") ?? "folder";
                    if (SamePath(path, currentPath)) selectedIdx = _rootPaths.Count;
                    _rootPaths.Add(path);
                    _pathCombo.Items.Add(BuildRootComboItem(label, icon));
                }
            }

            if (selectedIdx < 0 && currentPath.Length > 0)
            {
                selectedIdx = _rootPaths.Count;
                _rootPaths.Add(currentPath);
                _pathCombo.Items.Add(BuildRootComboItem(currentPath, "folder"));
            }

            _pathCombo.IsEnabled = _rootPaths.Count > 0;
            if (selectedIdx >= 0) _pathCombo.SelectedIndex = selectedIdx;
            else if (_rootPaths.Count > 0) _pathCombo.SelectedIndex = 0;
        }

        private static ComboBoxItem BuildRootComboItem(string label, string iconKind)
        {
            var sp = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                VerticalAlignment = VerticalAlignment.Center
            };
            var icon = CreateRootIcon(iconKind);
            icon.VerticalAlignment = VerticalAlignment.Center;
            sp.Children.Add(icon);
            sp.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            return new ComboBoxItem { Content = sp, Padding = new Thickness(8, 4, 8, 4) };
        }

        private Control BuildFileRow(
            JsonElement e,
            bool browsable,
            string? renamingName,
            string menuDelete,
            string menuRename,
            string menuSelectAll)
        {
            string name = GetStr(e, "name") ?? string.Empty;
            string mtime = GetStr(e, "mtime") ?? string.Empty;
            string kind = GetStr(e, "kind") ?? string.Empty;
            string size = GetStr(e, "size") ?? "--";
            bool isDir = GetBool(e, "is_dir");
            bool selected = GetBool(e, "selected");
            string iconName = GetStr(e, "icon") ?? (isDir ? "folder" : UiFileKinds.ForFileName(name));
            bool isRenaming = browsable && renamingName is not null && string.Equals(renamingName, name, StringComparison.Ordinal);

            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("32,*,118,58,72"),
                VerticalAlignment = VerticalAlignment.Center
            };

            if (browsable)
            {
                var cb = new CheckBox
                {
                    IsChecked = selected,
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                cb.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    if (_updating) return;
                    Raise("toggle_select", name, JsonSerializer.SerializeToElement(cb.IsChecked == true));
                };
                Grid.SetColumn(cb, 0);
                grid.Children.Add(cb);
            }

            var nameCell = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 7,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 6, 0)
            };
            var icon = isDir
                ? CreateFilledFolderIcon(16)
                : (UiIcons.Create(iconName, 15, Brush(TextSecondary), 1.8) ?? new Border { Width = 15, Height = 15 });
            icon.VerticalAlignment = VerticalAlignment.Center;
            nameCell.Children.Add(icon);

            if (isRenaming)
            {
                var box = new TextBox
                {
                    Text = name,
                    FontSize = 12.5,
                    Height = 25,
                    MinHeight = 25,
                    Padding = new Thickness(5, 1, 5, 1),
                    VerticalContentAlignment = VerticalAlignment.Center,
                    BorderBrush = Brush(Accent),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(3)
                };
                bool finished = false;
                void Commit()
                {
                    if (finished) return;
                    finished = true;
                    string next = (box.Text ?? string.Empty).Trim();
                    string commitKey = $"{name}\n{next}";
                    if (_lastRenameCommitKey == commitKey) return;
                    _lastRenameCommitKey = commitKey;
                    if (next.Length == 0 || next == name)
                        Raise("rename_cancel", name, null);
                    else
                        Raise("rename_commit", name, JsonSerializer.SerializeToElement(next));
                }
                box.AttachedToVisualTree += (_, _) =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        box.Focus();
                        int dot = isDir ? -1 : name.LastIndexOf('.');
                        if (dot > 0)
                        {
                            box.SelectionStart = 0;
                            box.SelectionEnd = dot;
                        }
                        else
                        {
                            box.SelectAll();
                        }
                    }, DispatcherPriority.Input);
                };
                box.KeyDown += (_, ke) =>
                {
                    if (ke.Key == Key.Enter)
                    {
                        ke.Handled = true;
                        Commit();
                    }
                    else if (ke.Key == Key.Escape)
                    {
                        ke.Handled = true;
                        finished = true;
                        Raise("rename_cancel", name, null);
                    }
                };
                box.LostFocus += (_, _) => Commit();
                Grid.SetColumn(box, 1);
                nameCell.Children.Add(box);
            }
            else
            {
                var nameText = new TextBlock
                {
                    Text = name,
                    FontSize = 12.5,
                    Foreground = Brush(TextTitle),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                ToolTip.SetTip(nameText, name);
                Grid.SetColumn(nameText, 1);
                nameCell.Children.Add(nameText);
            }
            Grid.SetColumn(nameCell, 1);
            grid.Children.Add(nameCell);

            var dateText = new TextBlock
            {
                Text = mtime,
                FontSize = 12,
                Foreground = Brush(TextSecondary),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 4, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(dateText, 2);
            grid.Children.Add(dateText);

            var kindText = new TextBlock
            {
                Text = kind,
                FontSize = 12,
                Foreground = Brush(TextSecondary),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 4, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(kindText, 3);
            grid.Children.Add(kindText);

            var sizeText = new TextBlock
            {
                Text = size,
                FontSize = 12,
                Foreground = Brush(TextSecondary),
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right,
                Margin = new Thickness(4, 0, 0, 0)
            };
            Grid.SetColumn(sizeText, 4);
            grid.Children.Add(sizeText);

            var rowBorder = new Border
            {
                Height = 34,
                Padding = new Thickness(8, 0, 10, 0),
                Background = Brush(selected ? RowSelectedBg : Colors.Transparent),
                Child = grid
            };

            rowBorder.PointerEntered += (_, _) =>
            {
                if (!selected) rowBorder.Background = Brush(RowHoverBg);
            };
            rowBorder.PointerExited += (_, _) =>
            {
                if (!selected) rowBorder.Background = Brush(Colors.Transparent);
            };

            if (isDir)
            {
                rowBorder.DoubleTapped += (_, ev) =>
                {
                    if (isRenaming) return;
                    ev.Handled = true;
                    Raise("open", name, null);
                };
            }

            if (browsable && !isRenaming)
            {
                var menu = new ContextMenu();
                menu.Items.Add(BuildCtxItem(menuDelete, UiIconNames.Trash, () => Raise("delete", name, null)));
                menu.Items.Add(BuildCtxItem(menuRename, UiIconNames.Edit, () => Raise("rename_start", name, null)));
                menu.Items.Add(BuildCtxItem(menuSelectAll, UiIconNames.Check, () => Raise("select_all", null, JsonSerializer.SerializeToElement(true))));
                rowBorder.ContextMenu = menu;
            }

            return rowBorder;
        }

        private static MenuItem BuildCtxItem(string label, string iconName, Action onClick)
        {
            var mi = new MenuItem
            {
                Header = label,
                Icon = UiIcons.Create(iconName, 14, Brush(TextBody), 1.8)
            };
            mi.Click += (_, _) => onClick();
            return mi;
        }

        private static Button CreateToolbarIconButton(string pathData, IBrush stroke)
        {
            var btn = new Button
            {
                Width = 28,
                Height = 28,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = BuildSvgIcon(pathData, 16, stroke, fill: null, strokeWidth: 1.9)
            };
            return btn;
        }

        private static void SetIconBtnEnabled(Button btn, bool enabled)
        {
            btn.Opacity = enabled ? 1.0 : 0.32;
            btn.Cursor = enabled ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        }

        private static Button CreateSendButton(string label, bool isRemote, bool enabled)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center
            };
            var fg = Brush(enabled ? Colors.White : TextMuted);
            var arrow = BuildSvgIcon(isRemote ? BrowserArrowLeftPath : BrowserArrowRightPath, 13, fg, null, 2.2);
            arrow.VerticalAlignment = VerticalAlignment.Center;
            var text = new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                FontWeight = FontWeight.Medium,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (isRemote)
            {
                row.Children.Add(arrow);
                row.Children.Add(text);
            }
            else
            {
                row.Children.Add(text);
                row.Children.Add(arrow);
            }

            return new Button
            {
                Height = 30,
                MinHeight = 30,
                MinWidth = 0,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(0),
                Background = Brush(enabled ? Accent : Color.FromArgb(255, 45, 45, 52)),
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                IsEnabled = enabled,
                Content = row
            };
        }

        private static TextBlock HeaderLabel(string text, TextAlignment align = TextAlignment.Left) => new()
        {
            Text = text,
            FontSize = 12,
            Foreground = Brush(TextSecondary),
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = align
        };

        private static void AddHeaderCell(Grid grid, int col, TextBlock text, bool leftDivider)
        {
            var cell = new Border
            {
                Padding = new Thickness(col == 1 ? 4 : 8, 0, col == 4 ? 0 : 4, 0),
                BorderBrush = Brush(ColDivider),
                BorderThickness = leftDivider ? new Thickness(1, 0, 0, 0) : default,
                Margin = leftDivider ? new Thickness(0, 6, 0, 6) : default,
                Child = text
            };
            Grid.SetColumn(cell, col);
            grid.Children.Add(cell);
        }

        private static Control CreateFilledFolderIcon(double size) =>
            BuildSvgIcon(BrowserFolderFillPath, size, Brush(FolderAmberStroke), Brush(FolderAmber), 1.4);

        private static Control CreateRootIcon(string kind) => kind switch
        {
            "pc" => UiIcons.Create(UiIconNames.Monitor, 15, Brush(Color.FromArgb(255, 56, 189, 248)), 1.9) ?? new Border(),
            "drive" => BuildSvgIcon(BrowserDrivePath, 15, Brush(Color.FromArgb(255, 148, 163, 184)), null, 1.8),
            "document" => UiIcons.Create(UiIconNames.Document, 15, Brush(Color.FromArgb(255, 148, 163, 184)), 1.9) ?? new Border(),
            "desktop" => UiIcons.Create(UiIconNames.Monitor, 15, Brush(Color.FromArgb(255, 34, 211, 238)), 1.9) ?? new Border(),
            "image" => UiIcons.Create(UiIconNames.Image, 15, Brush(Color.FromArgb(255, 96, 165, 250)), 1.9) ?? new Border(),
            "video" => UiIcons.Create(UiIconNames.Video, 15, Brush(Color.FromArgb(255, 167, 139, 250)), 1.9) ?? new Border(),
            "audio" => UiIcons.Create(UiIconNames.Audio, 15, Brush(Color.FromArgb(255, 244, 114, 182)), 1.9) ?? new Border(),
            "download" => UiIcons.Create(UiIconNames.Download, 15, Brush(Color.FromArgb(255, 45, 212, 191)), 1.9) ?? new Border(),
            _ => CreateFilledFolderIcon(15)
        };

        private static Control BuildSvgIcon(string data, double size, IBrush stroke, IBrush? fill, double strokeWidth)
        {
            var path = new ShapePath
            {
                Data = Geometry.Parse(data),
                Stroke = stroke,
                Fill = fill,
                StrokeThickness = strokeWidth,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round
            };
            var canvas = new Canvas { Width = 24, Height = 24 };
            canvas.Children.Add(path);
            return new Viewbox { Width = size, Height = size, Child = canvas };
        }

        private void Raise(string action, string? rowId, JsonElement? value) =>
            _raise(_pluginId, _menuId, _key, action, rowId, value);

        private static bool SamePath(string a, string b) =>
            string.Equals(a.TrimEnd('/', '\\'), b.TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase);

        private static string? GetStr(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static bool GetBool(JsonElement obj, string name, bool fallback = false) =>
            obj.TryGetProperty(name, out var v)
                ? v.ValueKind == JsonValueKind.True
                : fallback;
    }
}
