using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;

namespace JieDraw;

/// <summary>
/// 快捷几何图形构造器（直线 / 箭头 / 矩形 / 椭圆）：
/// 将拖拽生成的图形构造为原生 InkCanvas Stroke（FitToCurve=false），天然兼容撤销/重做、
/// 框选/点选/套索、拖动/缩放/Del、复制粘贴 ISF、草稿持久化与高 DPI/透明导出。
/// 按住 Shift 时约束比例：直线/箭头吸附 45° 方向，矩形变正方形，椭圆变正圆。
/// </summary>
internal enum ShapeKind { None, Line, Arrow, Rect, Ellipse }

internal static class ShapeStrokeBuilder
{
    private const int EllipseSegments = 64;

    public static Point ConstrainEnd(ShapeKind kind, Point start, Point end, bool shift)
    {
        if (!shift) return end;
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6) return end;

        if (kind is ShapeKind.Line or ShapeKind.Arrow)
        {
            var len = Math.Sqrt(dx * dx + dy * dy);
            var angle = Math.Atan2(dy, dx);
            var snapped = Math.Round(angle / (Math.PI / 4.0)) * (Math.PI / 4.0);
            return new Point(start.X + Math.Cos(snapped) * len, start.Y + Math.Sin(snapped) * len);
        }

        if (kind is ShapeKind.Rect or ShapeKind.Ellipse)
        {
            var side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            return new Point(
                start.X + (dx >= 0 ? side : -side),
                start.Y + (dy >= 0 ? side : -side));
        }

        return end;
    }

    public static List<Point>? BuildPoints(ShapeKind kind, Point start, Point rawEnd, double penSize, bool shift)
    {
        if (kind == ShapeKind.None) return null;
        var end = ConstrainEnd(kind, start, rawEnd, shift);
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 3.0) return null;

        switch (kind)
        {
            case ShapeKind.Line:
                return new List<Point>(2) { start, end };

            case ShapeKind.Arrow:
            {
                var angle = Math.Atan2(dy, dx);
                var maxHead = Math.Min(36.0, len * 0.45);
                var headLen = Math.Min(maxHead, Math.Max(4.0, penSize * 4.5));
                const double spread = 28.0 * Math.PI / 180.0;
                var b1 = new Point(
                    end.X - headLen * Math.Cos(angle - spread),
                    end.Y - headLen * Math.Sin(angle - spread));
                var b2 = new Point(
                    end.X - headLen * Math.Cos(angle + spread),
                    end.Y - headLen * Math.Sin(angle + spread));
                // 单条连续折线：选区/拖动/缩放/删除作为整体处理
                return new List<Point>(5) { start, end, b1, end, b2 };
            }

            case ShapeKind.Rect:
            {
                var r = new Rect(start, end);
                if (r.Width < 2.0 || r.Height < 2.0) return null;
                return new List<Point>(5)
                {
                    r.TopLeft, r.TopRight, r.BottomRight, r.BottomLeft, r.TopLeft
                };
            }

            case ShapeKind.Ellipse:
            {
                var r = new Rect(start, end);
                if (r.Width < 2.0 || r.Height < 2.0) return null;
                var cx = r.X + r.Width / 2.0;
                var cy = r.Y + r.Height / 2.0;
                var rx = r.Width / 2.0;
                var ry = r.Height / 2.0;
                var pts = new List<Point>(EllipseSegments + 1);
                for (int i = 0; i <= EllipseSegments; i++)
                {
                    var theta = 2.0 * Math.PI * i / EllipseSegments;
                    pts.Add(new Point(cx + rx * Math.Cos(theta), cy + ry * Math.Sin(theta)));
                }
                return pts;
            }

            default:
                return null;
        }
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

    public static Geometry? BuildPreviewGeometry(ShapeKind kind, Point start, Point rawEnd, double penSize, bool shift)
    {
        var pts = BuildPoints(kind, start, rawEnd, penSize, shift);
        if (pts is null || pts.Count < 2) return null;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(pts[0], isFilled: false, isClosed: false);
            ctx.PolyLineTo(pts.GetRange(1, pts.Count - 1), isStroked: true, isSmoothJoin: false);
        }
        geo.Freeze();
        return geo;
    }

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
