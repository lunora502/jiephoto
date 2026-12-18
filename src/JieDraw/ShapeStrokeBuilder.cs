using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;

namespace JieDraw;

/// <summary>
/// 快捷图形构造器（直线 / 箭头 / 双向箭头 / 矩形 / 圆角矩形 / 椭圆 / 三角形 / 菱形 / 五角星）：
/// 将拖拽生成的图形构造为原生 InkCanvas Stroke（FitToCurve=false），天然兼容撤销/重做、
/// 框选/点选/套索、拖动/缩放/Del、复制粘贴 ISF、草稿持久化与高 DPI/透明导出。
/// 按住 Shift 时约束比例：直线类吸附 45° 方向，其余图形的外接框变为正方形。
/// 图形的名称、标签、图标见 <see cref="ShapeCatalog"/>。
/// </summary>
internal enum ShapeKind
{
    None, Line, Arrow, DoubleArrow, Rect, RoundedRect, Ellipse, Triangle, Diamond, Star
}

internal static class ShapeStrokeBuilder
{
    private const int EllipseSegments = 64;
    private const int CornerSegments = 16;   // 圆角每 90° 的段数：弦高 ≤ 半径的 0.12%，肉眼无棱角
    private const double ArrowSpread = 28.0 * Math.PI / 180.0;
    private const double StarInnerRatio = 0.382; // 正五角星内/外接圆半径比 sin18°/sin54°

    /// <summary>直线类图形（起止两点决定，Shift 吸附 45°）；其余均为外接框图形（Shift 变正方形）。</summary>
    public static bool IsLinear(ShapeKind kind) => kind is ShapeKind.Line or ShapeKind.Arrow or ShapeKind.DoubleArrow;

    public static Point ConstrainEnd(ShapeKind kind, Point start, Point end, bool shift)
    {
        if (!shift) return end;
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6) return end;

        if (IsLinear(kind))
        {
            var len = Math.Sqrt(dx * dx + dy * dy);
            var angle = Math.Atan2(dy, dx);
            var snapped = Math.Round(angle / (Math.PI / 4.0)) * (Math.PI / 4.0);
            return new Point(start.X + Math.Cos(snapped) * len, start.Y + Math.Sin(snapped) * len);
        }

        var side = Math.Max(Math.Abs(dx), Math.Abs(dy));
        // 等边三角形、正五角星的高宽比不是 1：按真实比例定高，Shift 画出来的才是"正"的
        var height = side * ShiftAspect(kind);
        return new Point(
            start.X + (dx >= 0 ? side : -side),
            start.Y + (dy >= 0 ? height : -height));
    }

    /// <summary>Shift 约束时外接框的高宽比：等边三角形 √3/2；正五角星 cos18°（宽 2R·cos18°，高 R(1+sin54°)）；其余 1（正方形）。</summary>
    public static double ShiftAspect(ShapeKind kind) => kind switch
    {
        ShapeKind.Triangle => Math.Sqrt(3.0) / 2.0,
        ShapeKind.Star => Math.Cos(18.0 * Math.PI / 180.0),
        _ => 1.0
    };

    public static List<Point>? BuildPoints(ShapeKind kind, Point start, Point rawEnd, double penSize, bool shift)
    {
        if (kind == ShapeKind.None) return null;
        var end = ConstrainEnd(kind, start, rawEnd, shift);
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);

        if (IsLinear(kind))
        {
            if (len < 3.0) return null;
            return BuildLinear(kind, start, end, len, dx, dy, penSize);
        }

        var r = new Rect(start, end);
        if (r.Width < 2.0 || r.Height < 2.0) return null;
        var cx = r.X + r.Width / 2.0;
        var cy = r.Y + r.Height / 2.0;

        switch (kind)
        {
            case ShapeKind.Rect:
                return new List<Point>(5)
                {
                    r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft, r.TopLeft
                };

            case ShapeKind.RoundedRect:
                return RoundedRectPoints(r);

            case ShapeKind.Ellipse:
            {
                var rx = r.Width / 2.0;
                var ry = r.Height / 2.0;
                return EllipseArcPoints(cx, cy, rx, ry, 0, 2.0 * Math.PI, EllipseSegments);
            }

            case ShapeKind.Triangle:
                // 等腰：顶点在上边中点，底边为外接框下边（Shift 正方框时即等边）
                return new List<Point>(4)
                {
                    new Point(cx, r.Top), r.BottomRight, r.BottomLeft, new Point(cx, r.Top)
                };

            case ShapeKind.Diamond:
                // 四个顶点落在上下左右四边中点
                return new List<Point>(5)
                {
                    new Point(cx, r.Top), new Point(r.Right, cy), new Point(cx, r.Bottom),
                    new Point(r.Left, cy), new Point(cx, r.Top)
                };

            case ShapeKind.Star:
            {
                // 内外顶点交替，从正上方起每 36° 一个。按星形自身的外接框反推半径（宽 2R·cos18°、高 R(1+sin54°)），
                // 使它和别的图形一样正好铺满拖拽框：非正方框时随框拉伸，Shift 正方框时即正五角星
                var rx = r.Width / (2.0 * Math.Cos(18.0 * Math.PI / 180.0));
                var ry = r.Height / (1.0 + Math.Sin(54.0 * Math.PI / 180.0));
                var pts = new List<Point>(11);
                for (int i = 0; i <= 10; i++)
                {
                    var theta = -Math.PI / 2.0 + Math.PI * i / 5.0;
                    var k = i % 2 == 0 ? 1.0 : StarInnerRatio;
                    pts.Add(new Point(cx + rx * k * Math.Cos(theta), r.Top + ry * (1.0 + k * Math.Sin(theta))));
                }
                return pts;
            }

            default:
                return null;
        }
    }

    /// <summary>直线类：直线两点；箭头/双向箭头为一条经过所有杆与倒钩的连续折线（选区/拖动/缩放/删除作为整体处理）。</summary>
    private static List<Point> BuildLinear(ShapeKind kind, Point start, Point end, double len, double dx, double dy, double penSize)
    {
        if (kind == ShapeKind.Line)
            return new List<Point>(2) { start, end };

        // 两端都有箭头时各占更短一截，避免短线时两个箭头头部互相穿过
        var angle = Math.Atan2(dy, dx);
        var maxHead = Math.Min(36.0, len * (kind == ShapeKind.DoubleArrow ? 0.33 : 0.45));
        var headLen = Math.Min(maxHead, Math.Max(4.0, penSize * 4.5));

        // 终点处的倒钩 b1/b2（从箭尖沿杆方向回撤 headLen，再左右张开 ArrowSpread）
        var b1 = new Point(end.X - headLen * Math.Cos(angle - ArrowSpread), end.Y - headLen * Math.Sin(angle - ArrowSpread));
        var b2 = new Point(end.X - headLen * Math.Cos(angle + ArrowSpread), end.Y - headLen * Math.Sin(angle + ArrowSpread));
        if (kind == ShapeKind.Arrow)
            return new List<Point>(5) { start, end, b1, end, b2 };

        // 起点处的倒钩 c1/c2 方向相反：从起点沿杆方向前进 headLen
        var c1 = new Point(start.X + headLen * Math.Cos(angle - ArrowSpread), start.Y + headLen * Math.Sin(angle - ArrowSpread));
        var c2 = new Point(start.X + headLen * Math.Cos(angle + ArrowSpread), start.Y + headLen * Math.Sin(angle + ArrowSpread));
        return new List<Point>(8) { c1, start, c2, start, end, b1, end, b2 };
    }

    /// <summary>圆角矩形：半径取短边的 20%，四角各 CornerSegments 段，首尾同点闭合。</summary>
    private static List<Point> RoundedRectPoints(Rect r)
    {
        var rad = Math.Min(r.Width, r.Height) * 0.2;
        var pts = new List<Point>(CornerSegments * 4 + 1) { new Point(r.Left + rad, r.Top) };
        // 顺时针：右上角 -90°→0°、右下角 0°→90°、左下角 90°→180°、左上角 180°→270°（回到首点）
        Arc(r.Right - rad, r.Top + rad, rad, rad, -Math.PI / 2.0, pts);
        Arc(r.Right - rad, r.Bottom - rad, rad, rad, 0, pts);
        Arc(r.Left + rad, r.Bottom - rad, rad, rad, Math.PI / 2.0, pts);
        Arc(r.Left + rad, r.Top + rad, rad, rad, Math.PI, pts);
        return pts;
    }

    private static void Arc(double cx, double cy, double rx, double ry, double startAngle, List<Point> pts) =>
        EllipseArcPoints(cx, cy, rx, ry, startAngle, startAngle + Math.PI / 2.0, CornerSegments, pts);

    /// <summary>椭圆弧采样，含起止两端点；传入 list 时追加到其后。</summary>
    private static List<Point> EllipseArcPoints(double cx, double cy, double rx, double ry, double a0, double a1, int segments, List<Point>? pts = null)
    {
        pts ??= new List<Point>(segments + 1);
        for (int i = 0; i <= segments; i++)
        {
            var theta = a0 + (a1 - a0) * i / segments;
            pts.Add(new Point(cx + rx * Math.Cos(theta), cy + ry * Math.Sin(theta)));
        }
        return pts;
    }

    public static Stroke? BuildStroke(ShapeKind kind, Point start, Point rawEnd, Color color, double penSize, bool shift)
    {
        var pts = BuildPoints(kind, start, rawEnd, penSize, shift);
        if (pts is null || pts.Count < 2) return null;

        var spc = new StylusPointCollection(pts.Count);
        foreach (var p in pts) spc.Add(new StylusPoint(p.X, p.Y));

        var da = new DrawingAttributes
        {
            Color = color,
            Width = penSize,
            Height = penSize,
            FitToCurve = false,
            IgnorePressure = true,
            StylusTip = StylusTip.Ellipse
        };
        return new Stroke(spc, da);
    }

    /// <summary>预览/位图用的折线几何。forFill=true 时按可填充的闭合图形构造（只有矩形这类闭合图形填得上色）。</summary>
    public static Geometry? BuildPreviewGeometry(ShapeKind kind, Point start, Point rawEnd, double penSize, bool shift, bool forFill = false)
    {
        var pts = BuildPoints(kind, start, rawEnd, penSize, shift);
        if (pts is null || pts.Count < 2) return null;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            bool closed = forFill && Near(pts[0], pts[^1]);
            ctx.BeginFigure(pts[0], isFilled: closed, isClosed: closed);
            ctx.PolyLineTo(pts.GetRange(1, pts.Count - 1), isStroked: true, isSmoothJoin: false);
        }
        geo.Freeze();
        return geo;
    }

    private static bool Near(Point a, Point b) =>
        Math.Abs(a.X - b.X) < 1e-6 && Math.Abs(a.Y - b.Y) < 1e-6;

    /// <summary>点 p 到线段 ab 的最短距离平方（用于精确点选直线/矩形/快速笔迹）。</summary>
    public static double DistanceToSegmentSquared(Point p, Point a, Point b)
    {
        var vx = b.X - a.X;
        var vy = b.Y - a.Y;
        var wx = p.X - a.X;
        var wy = p.Y - a.Y;
        var lenSq = vx * vx + vy * vy;
        if (lenSq <= 1e-9) return wx * wx + wy * wy;
        var t = Math.Clamp((wx * vx + wy * vy) / lenSq, 0.0, 1.0);
        var dx = p.X - (a.X + t * vx);
        var dy = p.Y - (a.Y + t * vy);
        return dx * dx + dy * dy;
    }
}
