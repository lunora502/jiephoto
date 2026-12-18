using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace JieDraw;

/// <summary>
/// 图形落笔样式。描边 = 原生墨迹 Stroke；填充 / 虚线 / 高亮无法用一条 Stroke 表达（Stroke 不能填充、不能断开），
/// 改为高清透明位图元素，与粘贴的图片走同一套链路（选中拖动缩放、撤销、复制、草稿、导出）。
/// 填充 / 高亮只对封闭图形有意义，直线类（直线/箭头/双向箭头）自动按描边处理。
/// </summary>
internal enum ShapeStyle { Outline, Filled, Dashed, Highlight }

/// <summary>当前图形样式能否按位图落笔；不能的一律回到描边墨迹。</summary>
internal static class ShapeStyleRules
{
    public static bool UsesElement(ShapeKind kind, ShapeStyle style) =>
        style == ShapeStyle.Dashed
        || (style is ShapeStyle.Filled or ShapeStyle.Highlight && !ShapeStrokeBuilder.IsLinear(kind));

    public static string Name(ShapeStyle style) => style switch
    {
        ShapeStyle.Filled => "填充",
        ShapeStyle.Dashed => "虚线",
        ShapeStyle.Highlight => "高亮",
        _ => "描边",
    };
}

/// <summary>
/// 把填充类图形 / 文字 / 序号标记画成透明位图（每个 DIP 3 个像素，屏幕与导出都清晰），放进画布后就是普通图片元素。
/// 文字与序号不做矢量元素：画布的撤销、选择、草稿、导出都是围绕「笔迹 + 图片」建立的，位图元素零改动即可全兼容。
/// </summary>
internal static class CanvasElementFactory
{
    public const int Oversample = 3;
    private const double TextPad = 2;

    private static Typeface UiFace(FontWeight weight) =>
        new(SystemFonts.MessageFontFamily, FontStyles.Normal, weight, FontStretches.Normal);

    private static SolidColorBrush Frozen(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static BitmapSource Render(double dipWidth, double dipHeight, Action<DrawingContext> draw)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen()) draw(dc);
        var bmp = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(dipWidth * Oversample)),
            Math.Max(1, (int)Math.Ceiling(dipHeight * Oversample)),
            96 * Oversample, 96 * Oversample, PixelFormats.Pbgra32);
        bmp.Render(dv);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>虚线的段长/间隔。WPF 里 DashStyle 的数值单位是「笔宽的倍数」而不是 DIP，
    /// 所以这里给出的是目标长度除以笔宽；圆头端点还会让每段两头各多出半支笔，已在目标长度里扣除。</summary>
    public static DoubleCollection DashPattern(double penSize)
    {
        // 画出来约 3 支笔长的一段 + 2 支笔长的间隔（细笔时各保底 2 DIP，免得糊成一串点）
        var dashes = new DoubleCollection { 2.0 + 2.0 / penSize, 3.0 + 2.0 / penSize };
        dashes.Freeze();
        return dashes;
    }

    /// <summary>
    /// 图形位图：覆盖图形顶点的实际范围 plus 半支笔（描边/填充）或一支笔（虚线圆头）的外扩量，高亮不外扩。
    /// 范围按顶点算而不是按拖拽框：箭头的倒钩伸出拖拽框，只按框裁会把箭头切掉。
    /// 返回的 elementRect 是元素在画布上应放的位置（图形按画布坐标 start→end 画，拖拽框落在其中）。
    /// </summary>
    public static BitmapSource RenderShape(ShapeKind kind, ShapeStyle style, Color color, double penSize, Point start, Point end, out Rect elementRect)
    {
        var pts = ShapeStrokeBuilder.BuildPoints(kind, start, end, penSize, false)!;
        double left = pts.Min(p => p.X), top = pts.Min(p => p.Y), right = pts.Max(p => p.X), bottom = pts.Max(p => p.Y);
        bool filled = style == ShapeStyle.Filled;
        bool highlight = style == ShapeStyle.Highlight;
        bool dashed = style == ShapeStyle.Dashed;
        double grow = dashed ? penSize : highlight ? 0 : penSize / 2.0;
        elementRect = new Rect(left - grow, top - grow, right - left + 2 * grow, bottom - top + 2 * grow);
        var rect = elementRect; // lambda 里不能用 out 参数
        var zero = new Point(0, 0); // 图形范围 左上角为原点；放进位图再整体外扩 grow
        var span = new Point(right - left, bottom - top);

        return Render(rect.Width, rect.Height, dc =>
        {
            var fillGeometry = Translate(ShapeStrokeBuilder.BuildPreviewGeometry(kind, zero, span, penSize, false, forFill: true)!, grow, grow);
            if (filled || highlight)
            {
                var fill = highlight
                    ? new SolidColorBrush(Color.FromArgb(0x60, color.R, color.G, color.B)) // 约 38% 不透明
                    : Frozen(color);
                fill.Freeze();
                dc.DrawGeometry(fill, null, fillGeometry);
            }
            if (!highlight)
            {
                var pen = new Pen(Frozen(color), penSize)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                if (dashed)
                {
                    pen.DashStyle = new DashStyle(DashPattern(penSize), 0);
                    pen.DashCap = PenLineCap.Round;
                }
                pen.Freeze();
                if (dashed && kind is ShapeKind.Arrow or ShapeKind.DoubleArrow)
                {
                    // 杆走虚线，倒钩走实线：整条折线一起虚线的话，倒钩会按杆长决定的相位落进空隙里，箭头缺一半
                    // pts 是画布坐标，平移到元素左上角（上面按范围原点画的图形只需外扩 grow）
                    bool single = kind == ShapeKind.Arrow;
                    double ox = rect.Left, oy = rect.Top;
                    dc.DrawGeometry(null, pen, Translate(Polyline(pts, single ? 0 : 3, single ? 1 : 4), -ox, -oy));
                    var headPen = new Pen(Frozen(color), penSize)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                        LineJoin = PenLineJoin.Round
                    };
                    headPen.Freeze();
                    dc.DrawGeometry(null, headPen, Translate(Polyline(pts, single ? 2 : 5, single ? 4 : 7), -ox, -oy));
                    if (!single) dc.DrawGeometry(null, headPen, Translate(Polyline(pts, 0, 2), -ox, -oy));
                }
                else
                {
                    dc.DrawGeometry(null, pen, Translate(ShapeStrokeBuilder.BuildPreviewGeometry(kind, zero, span, penSize, false)!, grow, grow));
                }
            }
        });
    }

    /// <summary>points[first..last] 连成的折线（不闭合、不填充）。</summary>
    private static Geometry Polyline(IReadOnlyList<Point> points, int first, int last)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(points[first], false, false);
            var rest = new List<Point>(last - first);
            for (int i = first + 1; i <= last; i++) rest.Add(points[i]);
            ctx.PolyLineTo(rest, true, false);
        }
        geo.Freeze();
        return geo;
    }

    /// <summary>把图形平移 (dx, dy) 后冻结。</summary>
    private static Geometry Translate(Geometry g, double dx, double dy)
    {
        if (dx == 0 && dy == 0) return g;
        var clone = g.Clone();
        clone.Transform = new TranslateTransform(dx, dy);
        clone.Freeze();
        return clone;
    }

    /// <summary>文字位图（可含换行）。返回的尺寸是 DIP，元素按这个尺寸放置时与屏幕上看到的文字一样大。</summary>
    public static BitmapSource RenderText(string text, Color color, double fontSize, double pixelsPerDip, out double dipWidth, out double dipHeight)
    {
        var brush = Frozen(color);
        var face = UiFace(FontWeights.Normal);
        double lineHeight = 0, width = 0;
        var lines = new List<FormattedText>();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = Format(raw, face, fontSize, brush, pixelsPerDip);
            lines.Add(line);
            lineHeight = Math.Max(lineHeight, line.Height);
            width = Math.Max(width, line.Width);
        }
        dipWidth = Math.Ceiling(width) + 2 * TextPad;
        dipHeight = Math.Ceiling(lineHeight * lines.Count) + 2 * TextPad;
        return Render(dipWidth, dipHeight, dc =>
        {
            for (int i = 0; i < lines.Count; i++)
                dc.DrawText(lines[i], new Point(TextPad, TextPad + i * lineHeight));
        });
    }

    private static FormattedText Format(string text, Typeface face, double size, Brush brush, double pixelsPerDip) => new(
        text,
        CultureInfo.GetCultureInfo("zh-CN"),
        FlowDirection.LeftToRight,
        face,
        size,
        brush,
        pixelsPerDip);

    /// <summary>序号标记：实心圆 + 居中数字。浅色笔色时数字用深色并给圆加一圈灰边，白底上才看得见。</summary>
    public static BitmapSource RenderMarker(int number, Color color, double diameter, double pixelsPerDip)
    {
        double luminance = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255.0;
        bool light = luminance > 0.6;
        var digitColor = light ? Color.FromRgb(0x1A, 0x1A, 0x1A) : Colors.White;
        var face = UiFace(FontWeights.Bold);
        var digit = Format(number.ToString(CultureInfo.InvariantCulture), face, diameter * 0.56, Frozen(digitColor), pixelsPerDip);

        return Render(diameter, diameter, dc =>
        {
            var center = new Point(diameter / 2.0, diameter / 2.0);
            var radius = diameter / 2.0 - 0.75;
            Pen? edge = null;
            if (light)
            {
                edge = new Pen(Frozen(Color.FromRgb(0x5F, 0x63, 0x68)), 1.5);
                edge.Freeze();
            }
            dc.DrawEllipse(Frozen(color), edge, center, radius, radius);
            dc.DrawText(digit, new Point(center.X - digit.Width / 2.0, center.Y - digit.Height / 2.0));
        });
    }
}
