using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace JieDraw;

/// <summary>一种图形工具的定义。Tag 与工具栏/快捷键/临时工具恢复用的是同一套字符串。</summary>
internal sealed record ShapeDef(ShapeKind Kind, string Tag, string Name, string Shortcut, string Hint);

/// <summary>
/// 图形目录：名称、标签、快捷键、提示与图标的唯一来源。
/// 工具栏「图形」拆分按钮、图形菜单与 ApplyMode/CurrentModeTag 都从这里取数，新增图形只需在这里登记一行
/// 并在 <see cref="ShapeStrokeBuilder"/> 里实现几何。
/// </summary>
internal static class ShapeCatalog
{
    public static readonly ShapeDef[] All =
    {
        new(ShapeKind.Line,        "shape_line",         "直线",     "Ctrl+7", "直线 (Ctrl+7，按住 Shift 吸附 45°)"),
        new(ShapeKind.Arrow,       "shape_arrow",        "箭头",     "Ctrl+8", "箭头 (Ctrl+8，按住 Shift 吸附 45°)"),
        new(ShapeKind.DoubleArrow, "shape_double_arrow", "双向箭头", "",       "双向箭头（按住 Shift 吸附 45°）"),
        new(ShapeKind.Rect,        "shape_rect",         "矩形",     "Ctrl+9", "矩形 (Ctrl+9，按住 Shift 画正方形)"),
        new(ShapeKind.RoundedRect, "shape_round_rect",   "圆角矩形", "",       "圆角矩形（按住 Shift 画圆角正方形）"),
        new(ShapeKind.Ellipse,     "shape_ellipse",      "椭圆",     "Ctrl+0", "椭圆 (Ctrl+0，按住 Shift 画正圆)"),
        new(ShapeKind.Triangle,    "shape_triangle",     "三角形",   "",       "三角形（按住 Shift 画等边三角形）"),
        new(ShapeKind.Diamond,     "shape_diamond",      "菱形",     "",       "菱形（按住 Shift 画正菱形）"),
        new(ShapeKind.Star,        "shape_star",         "五角星",   "",       "五角星（按住 Shift 画正五角星）"),
    };

    /// <summary>「图形」按钮默认/上次使用的图形：画框最常用。</summary>
    public static readonly ShapeKind DefaultKind = ShapeKind.Rect;

    /// <summary>拆分按钮还能代表两种点击落位的工具（与图形同属一个菜单、一个按钮）。
    /// 序号用 number 而不是 marker："marker" 早就是荧光笔的模式标签（DrawMode.Marker），不能重名。</summary>
    public const string TextTag = "text";
    public const string MarkerTag = "number";
    public static string DefaultTag => Get(DefaultKind).Tag;

    /// <summary>拆分按钮能代表的工具：图形（目录里的）或文字 / 序号。</summary>
    public static bool IsToolTag(string? tag) => tag is TextTag or MarkerTag || Find(tag) is not null;

    /// <summary>拆分按钮上的显示信息：两个字的名字、工具全名、图标几何。</summary>
    internal sealed record ToolInfo(string Label, string Name, Geometry Icon);

    /// <summary>不是已知工具标签时按默认图形显示。</summary>
    public static ToolInfo Describe(string? tag)
    {
        if (tag == TextTag) return new ToolInfo("文字", "文字", TextIconGeometry);
        if (tag == MarkerTag) return new ToolInfo("序号", "序号标记", MarkerIconGeometry);
        var def = Find(tag) ?? Get(DefaultKind);
        return new ToolInfo("图形", def.Name, IconGeometry(def.Kind));
    }

    private static readonly Geometry TextIconGeometry = BuildIcon(
        new LineGeometry(new Point(2, 3), new Point(14, 3)),
        new LineGeometry(new Point(8, 3), new Point(8, 13)));

    private static readonly Geometry MarkerIconGeometry = BuildIcon(   // 圆圈里一个「1」
        new EllipseGeometry(new Point(8, 8), 6.5, 6.5),
        new LineGeometry(new Point(9.2, 5.2), new Point(9.2, 11)),
        new LineGeometry(new Point(6.9, 6.8), new Point(9.2, 5.2)));

    private static Geometry BuildIcon(params Geometry[] parts)
    {
        var group = new GeometryGroup();
        foreach (var part in parts) group.Children.Add(part);
        group.Freeze();
        return group;
    }

    private static readonly Dictionary<string, ShapeDef> ByTag = new(StringComparer.Ordinal);
    private static readonly Dictionary<ShapeKind, ShapeDef> ByKind = [];
    private static readonly Dictionary<ShapeKind, Geometry> IconGeometries = [];

    static ShapeCatalog()
    {
        foreach (var def in All)
        {
            ByTag[def.Tag] = def;
            ByKind[def.Kind] = def;
        }
    }

    /// <summary>按标签取图形（不是图形标签时返回 null）。</summary>
    public static ShapeDef? Find(string? tag) => tag is not null && ByTag.TryGetValue(tag, out var def) ? def : null;

    /// <summary>按图形种类取定义；没登记的种类属于编码错误，直接抛出。</summary>
    public static ShapeDef Get(ShapeKind kind) =>
        ByKind.TryGetValue(kind, out var def)
            ? def
            : throw new ArgumentOutOfRangeException(nameof(kind), kind, "图形未在 ShapeCatalog 登记");

    /// <summary>工具栏「图形」按钮当前展示的图形对应的标签。</summary>
    public static string TagOf(ShapeKind kind) => Get(kind).Tag;

    /// <summary>
    /// 图标几何：直接用图形构造器在 12×12 的线框里生成（框类拉对角框、直线类画对角线），
    /// 图标与实际画出的形状永远一致。返回冻结的折线，使用方用 Stretch=Uniform 缩放到所需尺寸。
    /// </summary>
    public static Geometry IconGeometry(ShapeKind kind)
    {
        if (IconGeometries.TryGetValue(kind, out var cached)) return cached;
        var pts = ShapeStrokeBuilder.IsLinear(kind)
            ? ShapeStrokeBuilder.BuildPoints(kind, new Point(1, 11), new Point(11, 1), 2.0, false)
            : ShapeStrokeBuilder.BuildPoints(kind, new Point(1, 1), new Point(11, 11), 2.0, false);
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(pts![0], isFilled: false, isClosed: false);
            ctx.PolyLineTo(pts.GetRange(1, pts.Count - 1), isStroked: true, isSmoothJoin: false);
        }
        geo.Freeze();
        IconGeometries[kind] = geo;
        return geo;
    }

    /// <summary>创建一个工具小图标（线框，随参数缩放）：图形用各自的轮廓，文字 / 序号用固定图形。</summary>
    public static Path CreateIcon(string? tag, double size, double thickness = 1.4) =>
        CreateIcon(Describe(tag).Icon, size, thickness);

    public static Path CreateIcon(ShapeKind kind, double size, double thickness = 1.4) =>
        CreateIcon(IconGeometry(kind), size, thickness);

    private static Path CreateIcon(Geometry geometry, double size, double thickness)
    {
        var stroke = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xED));
        stroke.Freeze();
        return new Path
        {
            Data = geometry,
            Stroke = stroke,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform,
            Width = size,
            Height = size,
            Margin = new Thickness(1)
        };
    }
}
