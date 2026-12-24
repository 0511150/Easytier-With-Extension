using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 声明式 UI 扩展能力测试：顶栏富控件/左右对齐/可点胶囊、布局容器（row/column/grid/card/collapsible/tabs）、
/// 按钮菜单（menu）与动态选项更新（select/input/switch）。
/// </summary>
public sealed class DeclarativeUiRichTests
{
    private const string PluginId = "test.rich";
    private const string MenuId = "main";

    private static JsonElement J<T>(T value) => JsonSerializer.SerializeToElement(value);

    private static (DeclarativePluginRenderer Renderer, Window Window, ViewportHostController Viewport, List<EventUiActionParams> Actions) CreateHost(bool titleBar = true)
    {
        var actions = new List<EventUiActionParams>();
        var window = new Window { Width = 1000, Height = 700 };
        var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, p) =>
        {
            actions.Add(p);
            return Task.CompletedTask;
        }, viewport)
        {
            TitleBarSupported = titleBar
        };
        return (renderer, window, viewport, actions);
    }

    [Fact]
    public void UiFeatures_All_IncludesNewRichCapabilities()
    {
        Assert.Contains(UiFeatures.TitleRich, UiFeatures.All);
        Assert.Contains(UiFeatures.LayoutContainers, UiFeatures.All);
        Assert.Contains(UiFeatures.ButtonMenu, UiFeatures.All);
        Assert.Contains(UiFeatures.DynamicOptions, UiFeatures.All);
    }

    [AvaloniaFact]
    public void TitleBar_SupportsRichControls_LeftAndRightAlignment_AndTabs()
    {
        var (renderer, window, viewport, actions) = CreateHost(titleBar: true);
        using var _ = viewport;
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "tb",
                    Layout = "title",
                    Items =
                    [
                        new UiItem { Key = "lbl", Type = "text", Column = "left", Label = "网络：", Severity = "info" },
                        new UiItem
                        {
                            Key = "nav_tabs",
                            Type = "tabs",
                            Column = "left",
                            ActiveTab = "a",
                            Options = [new UiSelectOption { Label = "概览", Value = J("a") }, new UiSelectOption { Label = "日志", Value = J("b") }]
                        },
                        new UiItem { Key = "badge1", Type = "badge", Column = "left", Value = J("v2"), Severity = "success" },
                        new UiItem { Key = "right_chips", Type = "chips", Column = "right", Value = J(new[] { new { id = "c1", text = "可点", pill = true } }) },
                        new UiItem { Key = "sep1", Type = "divider" },
                        new UiItem { Key = "sw1", Type = "switch", Label = "自动", Value = J(true) },
                        new UiItem { Key = "prog1", Type = "progress", Value = J(50), Width = 80 },
                        new UiItem { Key = "hidden_btn", Type = "button", Label = "隐藏项", Hidden = true }
                    ]
                }
            ]
        };

        var root = renderer.Render(PluginId, MenuId, schema, null);
        Assert.NotNull(renderer.TitleBarStatus);
        Assert.NotNull(renderer.TitleBarContent);

        var host = new StackPanel();
        host.Children.Add(renderer.TitleBarStatus!);
        host.Children.Add(renderer.TitleBarContent!);
        host.Children.Add(root);
        window.Content = host;
        window.Show();
        try
        {
            // 左侧包含文本、页签按钮、徽标
            var leftTexts = renderer.TitleBarStatus!.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("网络：", leftTexts);
            Assert.Contains("概览", leftTexts);
            Assert.Contains("日志", leftTexts);
            Assert.Contains("v2", leftTexts);

            // 点击顶栏页签回传 action = "tab"
            var logTabBtn = renderer.TitleBarStatus!.GetVisualDescendants().OfType<Button>()
                .First(b => Equals(b.Tag, DeclarativePluginRenderer.TabButtonTagPrefix + "b"));
            logTabBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains(actions, a => a.Key == "nav_tabs" && a.Action == "tab" && a.Value?.GetString() == "b");

            // 右侧包含 chips（column: right）、switch、progress
            var rightTexts = renderer.TitleBarContent!.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("可点", rightTexts);
            Assert.Contains("自动", rightTexts);
            Assert.Single(renderer.TitleBarContent!.GetVisualDescendants().OfType<ProgressBar>());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Containers_RowGridCardCollapsible_RenderAndToggle()
    {
        var (renderer, window, viewport, actions) = CreateHost();
        using var _ = viewport;
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "sec_row",
                    Title = "容器测试",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "r1",
                            Type = "row",
                            Items =
                            [
                                new UiItem { Key = "t1", Type = "text", Label = "左侧文本" },
                                new UiItem { Key = "sp", Type = "spacer" },
                                new UiItem { Key = "b1", Type = "button", Label = "右侧按钮", Style = UiItemStyles.Outline }
                            ]
                        },
                        new UiItem
                        {
                            Key = "g1",
                            Type = "grid",
                            Min = 180,
                            Max = 2,
                            Items =
                            [
                                new UiItem
                                {
                                    Key = "c1",
                                    Type = "card",
                                    Label = "子卡片A",
                                    Severity = "info",
                                    Items = [new UiItem { Key = "ct1", Type = "text", Value = J("卡片内容A") }]
                                },
                                new UiItem
                                {
                                    Key = "c2",
                                    Type = "card",
                                    Label = "子卡片B",
                                    Items = [new UiItem { Key = "ct2", Type = "text", Value = J("卡片内容B") }]
                                }
                            ]
                        },
                        new UiItem
                        {
                            Key = "col1",
                            Type = "collapsible",
                            Label = "高级选项",
                            Value = J(false),
                            Items = [new UiItem { Key = "inner_sw", Type = "switch", Label = "内部开关", Value = J(false) }]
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
            var texts = root.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("左侧文本", texts);
            Assert.Contains("右侧按钮", texts);
            Assert.Contains("子卡片A", texts);
            Assert.Contains("卡片内容A", texts);
            Assert.Contains("高级选项", texts);

            // 点击可折叠面板标题切换展开并回传 toggle
            var collapseBtn = root.GetVisualDescendants().OfType<Button>()
                .First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "高级选项"));
            collapseBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains(actions, a => a.Key == "col1" && a.Action == "toggle" && a.Value?.ValueKind == JsonValueKind.True);

            // Overlay-only 更新不应因为嵌套 items 误判或异常
            Assert.True(renderer.TryUpdateOverlaysOnly(PluginId, MenuId, schema, null) == false); // OverlayHost 未设置
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void DynamicOptions_AndButtonMenu_UpdateInPlace()
    {
        var (renderer, window, viewport, _) = CreateHost();
        using var _ = viewport;
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "s1",
                    Title = "动态控件",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "sel",
                            Type = "select",
                            Label = "节点",
                            Value = J("a"),
                            Options = [new UiSelectOption { Label = "A", Value = J("a") }]
                        },
                        new UiItem
                        {
                            Key = "search",
                            Type = "input",
                            Style = UiItemStyles.Search,
                            Placeholder = "搜索...",
                            Value = J("")
                        },
                        new UiItem
                        {
                            Key = "menu_btn",
                            Type = "button",
                            Label = "更多",
                            Style = UiItemStyles.Ghost,
                            Menu = J(new[] { new { id = "m1", label = "选项1" }, new { id = "m2", label = "选项2" } })
                        },
                        new UiItem
                        {
                            Key = "menu_icon",
                            Type = "icon_button",
                            Icon = UiIconNames.More,
                            Label = "菜单",
                            Menu = J(new[] { new { id = "i1", label = "图标项" } })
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
            var combo = root.GetVisualDescendants().OfType<ComboBox>().Single();
            Assert.Single(combo.Items);

            var searchBox = root.GetVisualDescendants().OfType<TextBox>().Single(t => t.Watermark == "搜索...");
            Assert.NotNull(searchBox.InnerLeftContent);

            var menuBtn = root.GetVisualDescendants().OfType<Button>()
                .First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "更多"));
            Assert.NotNull(menuBtn.ContextMenu);
            Assert.Equal(2, menuBtn.ContextMenu!.Items.Count);

            var menuIconBtn = root.GetVisualDescendants().OfType<Button>()
                .First(b => b.ContextMenu is not null && !ReferenceEquals(b, menuBtn));
            Assert.Single(menuIconBtn.ContextMenu!.Items);

            // 动态更新 select 选项、选中项与禁用状态，无需重建页面
            renderer.ApplyValues(new Dictionary<string, JsonElement>
            {
                ["sel"] = J(new
                {
                    options = new[] { new { label = "X", value = "x" }, new { label = "Y", value = "y" } },
                    value = "y",
                    disabled = true
                }),
                ["search"] = J(new { value = "hello", disabled = true })
            });

            Assert.Equal(2, combo.Items.Count);
            Assert.Equal(1, combo.SelectedIndex);
            Assert.False(combo.IsEnabled);
            Assert.Equal("hello", searchBox.Text);
            Assert.False(searchBox.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }
}
