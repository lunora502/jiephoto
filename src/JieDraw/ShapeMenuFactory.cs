using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace JieDraw;

/// <summary>深色图形菜单：选中菜单项时回调 OnPick（标签 = shape_* / text / number）。</summary>
internal sealed class ShapeMenu : ContextMenu
{
    public Action<string>? OnPick;
}

/// <summary>
/// 图形菜单的公共部分：主画板与屏幕批注层共用同一套深色样式（ShapeMenuStyles.xaml）和按 ShapeCatalog 生成的菜单项；
/// 两边各自决定底部放什么内容（Tag）、选中之后做什么（OnPick）。
/// </summary>
internal static class ShapeMenuFactory
{
    public const string HintText = "拖拽绘制，Esc 取消\n按住 Shift 约束角度 / 比例";

    private static ResourceDictionary? _styles;

    // 两套窗口各自加载一份即可（纯样式，无状态）
    // 带程序集名的 pack URI：无窗口回归里入口程序集是测试工程，不带程序集名会去那里找资源
    private static ResourceDictionary Styles => _styles ??= new ResourceDictionary
    {
        Source = new Uri("pack://application:,,,/" + typeof(ShapeMenuFactory).Assembly.GetName().Name + ";component/ShapeMenuStyles.xaml", UriKind.Absolute)
    };

    public static Brush DimBrush => (Brush)Styles["ShapeMenuDimBrush"];
    public static Brush LineBrush => (Brush)Styles["ShapeMenuLineBrush"];
    public static Style StyleChipStyle => (Style)Styles["ShapeStyleChip"];

    /// <summary>新建菜单并加入目录里的全部图形。footer 显示在菜单底部（模板从 Tag 里取）。</summary>
    public static ShapeMenu Create(FrameworkElement placementTarget, Action<string> onPick, UIElement? footer = null)
    {
        var menu = new ShapeMenu
        {
            Style = (Style)Styles["ShapeMenuStyle"],
            Placement = PlacementMode.Bottom,
            PlacementTarget = placementTarget, // 菜单左缘对齐整个入口按钮，而不是小小的 ▾
            Tag = footer,
            OnPick = onPick
        };
        foreach (var def in ShapeCatalog.All)
            AddItem(menu, def.Tag, def.Name, def.Hint, def.Shortcut);
        return menu;
    }

    public static MenuItem AddItem(ShapeMenu menu, string tag, string name, string hint, string shortcut = "")
    {
        var item = new MenuItem
        {
            Style = (Style)Styles["ShapeItem"],
            Header = name,
            Icon = ShapeCatalog.CreateIcon(tag, 14),
            InputGestureText = shortcut,
            Tag = tag,
            ToolTip = hint
        };
        item.Click += (_, _) => menu.OnPick?.Invoke(tag);
        menu.Items.Add(item);
        return item;
    }

    /// <summary>菜单底部那两行操作提示（两个窗口共用同一份文案）。</summary>
    public static TextBlock CreateHint() => new()
    {
        Text = HintText,
        Foreground = DimBrush,
        FontSize = 12,
        LineHeight = 18,
        Margin = new Thickness(36, 2, 10, 6)
    };
}
