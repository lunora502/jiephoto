// Headless regression for JieDraw (ASCII only). Safe to run while someone is using the machine:
// no window on screen (the real canvas window sits off-screen, never activated, no taskbar item),
// no input injection, no clipboard access, and settings/draft/log are redirected to a temp dir.
// Covers "copy region" and the shape tools end to end at the code level (no real mouse routing, no popup on screen).
// Run: powershell -ExecutionPolicy Bypass -File test\headless-test.ps1
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Ink;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using JieDraw;

internal static class Program
{
    private static int _failed;
    private static readonly MethodInfo ApplyModeMethod =
        typeof(MainWindow).GetMethod("ApplyMode", BindingFlags.NonPublic | BindingFlags.Instance)!;

    [STAThread]
    private static int Main()
    {
        try
        {
            TestPixelRect();
            TestShapes();
            TestWindow();
        }
        catch (Exception ex)
        {
            Fail("unexpected: " + ex);
        }
        Console.WriteLine(_failed == 0 ? "ALL PASS (headless)" : "FAILED (headless): " + _failed);
        return _failed == 0 ? 0 : 1;
    }

    // ---------- 1. RegionCrop: DIP rect -> physical pixel rect (pure math, any DPI scale) ----------

    private static void TestPixelRect()
    {
        var id = Matrix.Identity;
        Eq(new Int32Rect(10, 20, 100, 50), RegionCrop.ToPixelRect(new Rect(10, 20, 100, 50), id, 1140, 720), "identity");
        // 150%: edges scale with the canvas
        Eq(new Int32Rect(15, 30, 150, 75), RegionCrop.ToPixelRect(new Rect(10, 20, 100, 50), new Matrix(1.5, 0, 0, 1.5, 0, 0), 1140, 720), "150%");
        // 125% with fractional edges: grow to every touched pixel (13.0, 25.75) -> (137.625, 88.625)
        Eq(new Int32Rect(13, 25, 125, 64), RegionCrop.ToPixelRect(new Rect(10.4, 20.6, 99.7, 50.3), new Matrix(1.25, 0, 0, 1.25, 0, 0), 1140, 720), "125% fractional");
        // reversed drag points are normalized by Rect(point1, point2)
        Eq(new Int32Rect(50, 50, 200, 150), RegionCrop.ToPixelRect(new Rect(new Point(250, 200), new Point(50, 50)), id, 1140, 720), "reversed points");
        // outside the canvas: clipped on the low side, null when there is no intersection
        Eq(new Int32Rect(0, 0, 70, 70), RegionCrop.ToPixelRect(new Rect(-30, -30, 100, 100), id, 1140, 720), "negative origin clipped");
        Eq(new Int32Rect(0, 0, 1140, 720), RegionCrop.ToPixelRect(new Rect(-500, -500, 5000, 5000), id, 1140, 720), "whole canvas");
        Eq(null, RegionCrop.ToPixelRect(new Rect(1200, 700, 100, 100), id, 1140, 720), "beyond canvas -> null");
        Eq(null, RegionCrop.ToPixelRect(new Rect(10, 10, 0, 0), id, 1140, 720), "zero size -> null");
        Console.WriteLine("OK 1: RegionCrop.ToPixelRect (identity/150%/125%/reversed/clipped/whole/null)");
    }

    // ---------- 2. Shape tools: catalog + geometry (pure math, no window) ----------

    private static readonly Point A = new(100, 100), B = new(300, 200); // a drag that spans a 200x100 box

    private static void TestShapes()
    {
        var kinds = Enum.GetValues<ShapeKind>().Where(k => k != ShapeKind.None).ToArray();
        Check(kinds.Length == ShapeCatalog.All.Length, $"every ShapeKind is in the catalog ({kinds.Length} kinds vs {ShapeCatalog.All.Length} entries)");
        Check(ShapeCatalog.All.Select(d => d.Tag).Distinct().Count() == ShapeCatalog.All.Length, "shape tags are unique");
        Check(ShapeCatalog.All.Select(d => d.Kind).Distinct().Count() == ShapeCatalog.All.Length, "shape kinds are unique");
        Check(ShapeCatalog.All.All(d => d.Tag.StartsWith("shape_") && d.Name.Length > 0 && d.Hint.Contains(d.Name)), "tag prefix, name and hint");
        // the v0.4 tags must keep working: Ctrl+7/8/9/0 and copy-region restore go through them
        Check(ShapeCatalog.Find("shape_line")?.Kind == ShapeKind.Line && ShapeCatalog.Find("shape_arrow")?.Kind == ShapeKind.Arrow
              && ShapeCatalog.Find("shape_rect")?.Kind == ShapeKind.Rect && ShapeCatalog.Find("shape_ellipse")?.Kind == ShapeKind.Ellipse,
            "v0.4 shape tags unchanged");
        Check(ShapeCatalog.Find("ink") is null && ShapeCatalog.Find("rect") is null && ShapeCatalog.Find(null) is null && ShapeCatalog.Find("") is null,
            "non-shape tags are not shapes");
        foreach (var k in kinds)
        {
            Check(ShapeCatalog.Get(k).Kind == k, $"{k}: Get");
            var icon = ShapeCatalog.IconGeometry(k);
            Check(icon.IsFrozen && icon.Bounds.Width > 5 && icon.Bounds.Height > 5, $"{k}: icon geometry");
        }

        // exact outlines of the straight-edged shapes
        EqPts(ShapeKind.Rect, (100, 100), (300, 100), (300, 200), (100, 200), (100, 100));
        EqPts(ShapeKind.Triangle, (200, 100), (300, 200), (100, 200), (200, 100));
        EqPts(ShapeKind.Diamond, (200, 100), (300, 150), (200, 200), (100, 150), (200, 100));
        EqPts(ShapeKind.Line, (100, 100), (300, 200));
        // reversed drag points give the same outline (a box shape always starts at its top-left corner)
        var reversed = ShapeStrokeBuilder.BuildPoints(ShapeKind.Rect, B, A, 4, false)!;
        Check(Near(reversed[0], A) && Near(reversed[2], B), "reversed drag points");

        // rounded rectangle: radius 20 (20% of the short side); every point is on a straight edge or on a corner circle,
        // the outline still spans the whole box, and the box corners themselves are cut off
        var rr = ShapeStrokeBuilder.BuildPoints(ShapeKind.RoundedRect, A, B, 4, false)!;
        Check(rr.Count == 69 && Near(rr[0], new Point(120, 100)) && Near(rr[^1], rr[0]), $"rounded rect: {rr.Count} points, closed");
        // start of the top edge, then where each corner arc starts / ends
            Near(rr[1], (280, 100)); Near(rr[17], (300, 120)); Near(rr[18], (300, 180)); Near(rr[34], (280, 200));
            Near(rr[35], (120, 200)); Near(rr[51], (100, 180)); Near(rr[52], (100, 120)); Near(rr[68], (120, 100));
        var corners = new[] { new Point(120, 120), new Point(280, 120), new Point(280, 180), new Point(120, 180) };
        int bad = 0;
        foreach (var p in rr)
        {
            double d = corners.Min(c => (p - c).Length);
            bool onArc = Math.Abs(d - 20) < 1e-6;
            bool onEdge = (Near(p.X, 100) || Near(p.X, 300) || Near(p.Y, 100) || Near(p.Y, 200))
                          && p.X > 100 - 1e-6 && p.X < 300 + 1e-6 && p.Y > 100 - 1e-6 && p.Y < 200 + 1e-6;
            if (!onArc && !onEdge) bad++;
        }
        Check(bad == 0, $"rounded rect: {bad} points off the outline");
        Check(Near(rr.Min(p => p.X), 100) && Near(rr.Max(p => p.X), 300) && Near(rr.Min(p => p.Y), 100) && Near(rr.Max(p => p.Y), 200),
            "rounded rect spans the drag box");
        Check(rr.All(p => (p - new Point(100, 100)).Length > 7 && (p - new Point(300, 100)).Length > 7
                          && (p - new Point(300, 200)).Length > 7 && (p - new Point(100, 200)).Length > 7),
            "rounded rect corners are rounded");

        // ellipse: 64 segments, every point on the 100x50 ellipse, closed
        var el = ShapeStrokeBuilder.BuildPoints(ShapeKind.Ellipse, A, B, 4, false)!;
        Check(el.Count == 65 && OnEllipse(el, 1.0) && Near(el[0], el[^1]), "ellipse: 64 segments on the ellipse, closed");

        // five-point star: fills the drag box exactly like the other shapes; vertices sit on two similar ellipses
        // (outer radius, 38.2% of it) whose centre is below the box centre, starting straight up
        var st = ShapeStrokeBuilder.BuildPoints(ShapeKind.Star, A, B, 4, false)!;
        Check(st.Count == 11 && Near(st[0], new Point(200, 100)) && Near(st[0], st[^1]), "star: 10 vertices + closing point, starts at the top");
        BoxIs(st, 100, 100, 200, 100, "star fills the drag box");
        double sRx = 200 / (2 * Math.Cos(18 * Math.PI / 180)), sRy = 100 / (1 + Math.Sin(54 * Math.PI / 180)), sCy = 100 + sRy;
        bool OnStar(Point p, double k) => Math.Abs(Math.Pow((p.X - 200) / (sRx * k), 2) + Math.Pow((p.Y - sCy) / (sRy * k), 2) - 1) < 1e-9;
        Check(st.Where((_, i) => i % 2 == 0).All(p => OnStar(p, 1.0)) && st.Where((_, i) => i % 2 == 1).All(p => OnStar(p, 0.382)),
            "star: outer/inner radii");

        // arrows: one continuous polyline through the shaft and both barbs; head length 4.5 x pen size, capped at 36
        var ar = ShapeStrokeBuilder.BuildPoints(ShapeKind.Arrow, A, B, 4, false)!;
        Check(ar.Count == 5 && Near(ar[0], A) && Near(ar[1], B) && Near(ar[3], B)
              && Near((ar[2] - B).Length, 18) && Near((ar[4] - B).Length, 18), "arrow: shaft + 2 barbs of 18");
        var da = ShapeStrokeBuilder.BuildPoints(ShapeKind.DoubleArrow, A, B, 4, false)!;
        Check(da.Count == 8 && Near(da[1], A) && Near(da[3], A) && Near(da[4], B) && Near(da[6], B)
              && Near((da[0] - A).Length, 18) && Near((da[2] - A).Length, 18)
              && Near((da[5] - B).Length, 18) && Near((da[7] - B).Length, 18), "double arrow: shaft + 2 barbs at each end");
        // a short double arrow keeps each head to a third of the length, so the two heads never cross
        var shortDa = ShapeStrokeBuilder.BuildPoints(ShapeKind.DoubleArrow, new Point(100, 100), new Point(110, 100), 8, false)!;
        Check(shortDa.All(p => p.X >= 100 - 1e-9 && p.X <= 110 + 1e-9), "short double arrow: heads stay inside the drag");

        // Shift constraints
        var tilted = new Point(300, 126); // 7.4 degrees off horizontal
        var sl = ShapeStrokeBuilder.BuildPoints(ShapeKind.Line, A, tilted, 4, true)!;
        Check(Near(sl[1].Y, 100) && Near(sl[1].X, 100 + Math.Sqrt(200 * 200 + 26 * 26)), "Shift + line snaps horizontal, length kept");
        Check(Near(ShapeStrokeBuilder.BuildPoints(ShapeKind.DoubleArrow, A, tilted, 4, true)![4].Y, 100), "Shift + double arrow snaps horizontal");
        foreach (var k in new[] { ShapeKind.Rect, ShapeKind.RoundedRect, ShapeKind.Ellipse, ShapeKind.Diamond })
            BoxIs(ShapeStrokeBuilder.BuildPoints(k, A, tilted, 4, true)!, 100, 100, 200, 200, $"Shift + {k} is a square box");
        var tri = ShapeStrokeBuilder.BuildPoints(ShapeKind.Triangle, A, tilted, 4, true)!;
        Check(Near((tri[0] - tri[1]).Length, 200) && Near((tri[1] - tri[2]).Length, 200) && Near((tri[2] - tri[0]).Length, 200),
            "Shift + triangle is equilateral");
        var sst = ShapeStrokeBuilder.BuildPoints(ShapeKind.Star, A, tilted, 4, true)!;
        var edges = Enumerable.Range(0, 10).Select(i => (sst[i + 1] - sst[i]).Length).ToList();
        Check(edges.Max() - edges.Min() < 1e-6, "Shift + star is a regular five-point star (all edges equal)");

        // too small = accidental click: nothing
        foreach (var k in kinds)
            Check(ShapeStrokeBuilder.BuildPoints(k, A, new Point(101.9, 101.9), 4, false) is null, $"{k}: too-small drag yields nothing");
        Check(ShapeStrokeBuilder.BuildPoints(ShapeKind.Line, A, new Point(103, 100), 4, false)?.Count == 2, "3-DIP line is the minimum");

        // strokes and preview follow the same points
        foreach (var k in kinds)
        {
            var pts = ShapeStrokeBuilder.BuildPoints(k, A, B, 4, false)!;
            var stroke = ShapeStrokeBuilder.BuildStroke(k, A, B, Colors.Red, 4, false)!;
            var da2 = stroke.DrawingAttributes;
            Check(stroke.StylusPoints.Count == pts.Count && stroke.StylusPoints.Select(p => new Point(p.X, p.Y)).Zip(pts).All(pair => Near(pair.First, pair.Second)),
                $"{k}: stroke points");
            Check(da2.Color == Colors.Red && Near(da2.Width, 4) && Near(da2.Height, 4) && !da2.FitToCurve && da2.IgnorePressure, $"{k}: stroke attributes");
            var g = (StreamGeometry)ShapeStrokeBuilder.BuildPreviewGeometry(k, A, B, 4, false)!;
            // Geometry.Bounds is computed in single precision inside WPF, so allow 1e-4 here
            bool boundsMatch = g.IsFrozen && Math.Abs(g.Bounds.Left - pts.Min(p => p.X)) < 1e-4 && Math.Abs(g.Bounds.Right - pts.Max(p => p.X)) < 1e-4
                               && Math.Abs(g.Bounds.Top - pts.Min(p => p.Y)) < 1e-4 && Math.Abs(g.Bounds.Bottom - pts.Max(p => p.Y)) < 1e-4;
            Check(boundsMatch,
                $"{k}: preview geometry follows the same points (geometry {g.Bounds} vs points " +
                $"({pts.Min(p => p.X)},{pts.Min(p => p.Y)})-({pts.Max(p => p.X)},{pts.Max(p => p.Y)}))");
            // the rendered stroke = the same outline widened by half the pen on every side
            var sb = stroke.GetBounds();
            Check(Math.Abs(sb.Width - g.Bounds.Width - 4) < 0.5 && Math.Abs(sb.Height - g.Bounds.Height - 4) < 0.5,
                $"{k}: stroke bounds = outline + pen width ({sb.Width:F3}x{sb.Height:F3} vs {g.Bounds.Width:F3}x{g.Bounds.Height:F3})");
        }
        Console.WriteLine($"OK 2: {ShapeCatalog.All.Length} shapes in the catalog; outlines, Shift constraints, min size, stroke/preview consistent");
    }

    private static void EqPts(ShapeKind kind, params (double X, double Y)[] expected)
    {
        var pts = ShapeStrokeBuilder.BuildPoints(kind, A, B, 4, false)!;
        bool ok = pts.Count == expected.Length && pts.Zip(expected).All(pair => Near(pair.First, new Point(pair.Second.X, pair.Second.Y)));
        Check(ok, $"{kind}: expected [{string.Join(" ", expected.Select(e => $"({e.X},{e.Y})"))}], got [{string.Join(" ", pts.Select(p => $"({p.X:F2},{p.Y:F2})"))}]");
    }

    private static bool OnEllipse(IEnumerable<Point> pts, double k) => pts.All(p =>
        Math.Abs(Math.Pow((p.X - 200) / (100 * k), 2) + Math.Pow((p.Y - 150) / (50 * k), 2) - 1) < 1e-9);

    private static void BoxIs(List<Point> pts, double x, double y, double w, double h, string what) =>
        Check(Near(pts.Min(p => p.X), x) && Near(pts.Min(p => p.Y), y) && Near(pts.Max(p => p.X), x + w) && Near(pts.Max(p => p.Y), y + h), what);

    private static bool Near(Point a, Point b) => Near(a.X, b.X) && Near(a.Y, b.Y);

    private static bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;

    private static void Near(Point a, (double X, double Y) b)
    {
        if (Near(a, new Point(b.X, b.Y))) return;
        Fail($"expected ({b.X},{b.Y}), got ({a.X:F4},{a.Y:F4})");
    }

    // ---------- 3. Real MainWindow (off-screen): copy region flow + shape tools ----------

    private static void TestWindow()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "JieDrawHeadless_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        SettingsStore.Dir = tempDir; // never touch the real %APPDATA%\JieDraw

        // Off-screen (same spot Windows uses for minimized windows), ShowActivated=false + ShowInTaskbar=false from XAML,
        // Topmost off, no global hotkey (Hotkey = "") so the resident instance is left alone.
        var win = new MainWindow(new AppSettings { Hotkey = "", Topmost = false })
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -30000,
            Top = -30000
        };
        try
        {
            win.Show(); // a real PresentationSource is needed for layout and TransformToDevice
            Pump(win);
            var ink = win.Ink;
            Check(ink.ActualWidth > 1 && ink.ActualHeight > 1, "canvas laid out");
            var m = ((HwndSource)PresentationSource.FromVisual(win)!).CompositionTarget!.TransformToDevice;
            double sx = m.M11, sy = m.M22;
            Console.WriteLine($"info: canvas {ink.ActualWidth:F0}x{ink.ActualHeight:F0} DIP, scale {sx:F2}");
            DumpToolbar(win);

            // Canvas content: red image 200x100 DIP at (100,100) + blue 20-DIP-thick capsule (y 240..260, x 100..300)
            // 8x8 solid red: the draft restore drops images under 5 px, and this image goes through a save / restore below
            var redBytes = new byte[256];
            for (int i = 0; i < 64; i++) { redBytes[i * 4 + 2] = 255; redBytes[i * 4 + 3] = 255; }
            var red = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32, null, redBytes, 32);
            var img = new Image { Source = red, Width = 200, Height = 100, Stretch = Stretch.Fill };
            InkCanvas.SetLeft(img, 100); InkCanvas.SetTop(img, 100);
            ink.Children.Add(img);
            ink.Strokes.Add(new Stroke(
                new StylusPointCollection(new[] { new StylusPoint(110, 250), new StylusPoint(290, 250) }),
                new DrawingAttributes { Color = Color.FromRgb(0x1E, 0x40, 0xAF), Width = 20, Height = 20 }));
            Pump(win);

            // Independent reference: the regular PNG export of the same canvas (written to the temp dir)
            var settings = (AppSettings)typeof(MainWindow)
                .GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(win)!;
            settings.SaveDir = tempDir;
            typeof(MainWindow).GetMethod("SavePng", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(win, null);
            var exported = new FormatConvertedBitmap(
                BitmapFrame.Create(new MemoryStream(File.ReadAllBytes(Directory.GetFiles(tempDir, "*.png").Single()))),
                PixelFormats.Bgra32, null, 0);
            var exportedPx = Pixels(exported);

            // 2a. arm: cross cursor, built-in ink handling off, button highlighted
            win.ArmCopyRegion();
            Check(ink.EditingMode == InkCanvasEditingMode.None, "armed: EditingMode None");
            Check(ink.Cursor == Cursors.Cross, "armed: cross cursor");
            Check(win.btnCopyRegion.ReadLocalValue(Control.ForegroundProperty) != DependencyProperty.UnsetValue, "armed: button highlighted");
            // the whole drag is clamped to the canvas: a rect reaching past the canvas edge equals the full export
            var whole = win.FinishCopyRegion(new Point(0, 0), new Point(ink.ActualWidth, ink.ActualHeight));
            Check(whole is not null
                  && whole.PixelWidth == (int)Math.Ceiling(ink.ActualWidth * sx)
                  && whole.PixelHeight == (int)Math.Ceiling(ink.ActualHeight * sy),
                $"full-canvas crop {whole?.PixelWidth}x{whole?.PixelHeight}");
            Check(exported.PixelWidth == whole?.PixelWidth && exported.PixelHeight == whole.PixelHeight,
                $"full-canvas crop vs PNG export {exported.PixelWidth}x{exported.PixelHeight}");
            Check(win.btnCopyRegion.ReadLocalValue(Control.ForegroundProperty) == DependencyProperty.UnsetValue, "done: button highlight cleared");

            // 2b. drag (50,50)->(270,270): size in physical pixels, content pixels, then back to the previous tool (pen)
            win.ArmCopyRegion();
            win.ArmCopyRegion(); // second call is a no-op
            var bmp = win.FinishCopyRegion(new Point(50, 50), new Point(270, 270));
            Check(bmp is not null, "finish returns a bitmap");
            int ox = (int)Math.Floor(50 * sx), oy = (int)Math.Floor(50 * sy);
            int ew = (int)Math.Ceiling(270 * sx) - ox, eh = (int)Math.Ceiling(270 * sy) - oy;
            Check(bmp!.PixelWidth == ew && bmp.PixelHeight == eh, $"crop size {bmp.PixelWidth}x{bmp.PixelHeight}, expected {ew}x{eh}");
            var px = Pixels(bmp);
            Check(Rgba(px, bmp.PixelWidth, sx, ox, sy, oy, 60, 60) == "255,255,255,255", "canvas (60,60) white background");
            Check(Rgba(px, bmp.PixelWidth, sx, ox, sy, oy, 150, 150) == "255,0,0,255", "canvas (150,150) red image");
            Check(Rgba(px, bmp.PixelWidth, sx, ox, sy, oy, 250, 245) == "30,64,175,255", "canvas (250,245) blue stroke");
            // right at the feature edges (+-2/3 DIP): a crop that is offset even slightly flips these
            Check(Rgba(px, bmp.PixelWidth, sx, ox, sy, oy, 102, 150) == "255,0,0,255", "canvas (102,150) just inside image left edge");
            Check(Rgba(px, bmp.PixelWidth, sx, ox, sy, oy, 98, 150) == "255,255,255,255", "canvas (98,150) just outside image left edge");
            Check(Rgba(px, bmp.PixelWidth, sx, ox, sy, oy, 150, 198) == "255,0,0,255", "canvas (150,198) just inside image bottom edge");
            Check(Rgba(px, bmp.PixelWidth, sx, ox, sy, oy, 150, 202) == "255,255,255,255", "canvas (150,202) just outside image bottom edge");
            Check(Rgba(px, bmp.PixelWidth, sx, ox, sy, oy, 250, 243) == "30,64,175,255", "canvas (250,243) just inside stroke top edge");
            Check(Rgba(px, bmp.PixelWidth, sx, ox, sy, oy, 250, 237) == "255,255,255,255", "canvas (250,237) just outside stroke top edge");
            // and pixel-for-pixel against the same window of the PNG export (independent of RegionCrop)
            var wholePx = Pixels(whole!);
            int mismatch = 0, mismatchExport = 0;
            for (int j = 0; j < bmp.PixelHeight; j++)
                for (int i = 0; i < bmp.PixelWidth; i++)
                {
                    if (Rgba(px, bmp.PixelWidth, i, j) != Rgba(wholePx, whole!.PixelWidth, ox + i, oy + j)) mismatch++;
                    if (Rgba(px, bmp.PixelWidth, i, j) != Rgba(exportedPx, exported.PixelWidth, ox + i, oy + j)) mismatchExport++;
                }
            Check(mismatch == 0, $"crop differs from full-canvas crop at {mismatch} pixels");
            Check(mismatchExport == 0, $"crop differs from PNG export at {mismatchExport} pixels");
            Check(ink.EditingMode == InkCanvasEditingMode.Ink && win.mPen.IsChecked == true, "done: back to pen");
            Check(ink.Cursor is null, "done: cursor reset");
            Console.WriteLine($"OK 2: crop {bmp.PixelWidth}x{bmp.PixelHeight}px from (50,50)-(270,270) DIP, pixels verified, tool restored (pen)");

            // 2c. region only (no stroke/image inside): plain background
            win.ArmCopyRegion();
            var blank = win.FinishCopyRegion(new Point(400, 300), new Point(520, 380));
            var blankPx = Pixels(blank!);
            Check(Rgba(blankPx, blank!.PixelWidth, sx, (int)Math.Floor(400 * sx), sy, (int)Math.Floor(300 * sy), 460, 340) == "255,255,255,255", "blank region is white");

            // 2d. from every other tool: the same tool is restored afterwards
            foreach (var (tag, mode, chip) in new (string, InkCanvasEditingMode, RadioButton)[]
                     {
                         ("marker", InkCanvasEditingMode.Ink, win.mMarker),
                         ("erase", InkCanvasEditingMode.EraseByPoint, win.mErase),
                         ("rect", InkCanvasEditingMode.Select, win.mRect),
                         ("click", InkCanvasEditingMode.Select, win.mClick),
                         ("lasso", InkCanvasEditingMode.Select, win.mLasso),
                         ("shape_rect", InkCanvasEditingMode.None, win.mShape),
                         ("shape_arrow", InkCanvasEditingMode.None, win.mShape),
                         ("shape_triangle", InkCanvasEditingMode.None, win.mShape),
                         ("shape_double_arrow", InkCanvasEditingMode.None, win.mShape),
                     })
            {
                ApplyModeMethod.Invoke(win, new object?[] { tag });
                win.ArmCopyRegion();
                Check(ink.EditingMode == InkCanvasEditingMode.None && ink.Cursor == Cursors.Cross, $"armed from {tag}");
                var b = win.FinishCopyRegion(new Point(10, 10), new Point(90, 70));
                Check(b is not null && ink.EditingMode == mode && chip.IsChecked == true, $"restored to {tag}");
            }
            Console.WriteLine("OK 3: armed from marker/erase/rect/click/lasso/shape_rect/shape_arrow/shape_triangle/shape_double_arrow -> each tool restored");

            // 2e. tiny drag (accidental click): nothing copied, stays armed; Esc cancels without hiding the canvas
            ApplyModeMethod.Invoke(win, new object?[] { "ink" }); // the loop above ended in shape mode
            win.ArmCopyRegion();
            Check(win.FinishCopyRegion(new Point(100, 100), new Point(102, 102)) is null, "tiny rect ignored");
            Check(ink.EditingMode == InkCanvasEditingMode.None && ink.Cursor == Cursors.Cross, "still armed after tiny rect");
            win.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(win)!, 0, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Check(ink.EditingMode == InkCanvasEditingMode.Ink && win.mShape.IsChecked != true, "Esc cancels copy region");
            Check(win.IsVisible, "Esc while armed does not hide the canvas");

            // 2f. right-click cancels (same as the screenshot overlay)
            win.ArmCopyRegion();
            ink.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
            { RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent });
            Check(ink.EditingMode == InkCanvasEditingMode.Ink, "right-click cancels copy region");

            // 2g. switching to another tool while armed ends the armed state
            win.ArmCopyRegion();
            ApplyModeMethod.Invoke(win, new object?[] { "erase" });
            Check(ink.EditingMode == InkCanvasEditingMode.EraseByPoint && win.mErase.IsChecked == true, "tool switch ends copy region");
            Check(win.btnCopyRegion.ReadLocalValue(Control.ForegroundProperty) == DependencyProperty.UnsetValue, "tool switch clears button highlight");
            ApplyModeMethod.Invoke(win, new object?[] { "ink" });

            // 2h. same renderer as the full export: transparent export setting and canvas texture are honoured
            settings.TransparentExport = true;
            win.ArmCopyRegion();
            var transparent = Pixels(win.FinishCopyRegion(new Point(400, 300), new Point(520, 380))!);
            Check(transparent[3] == 0 && transparent[2] == 0, "transparent export: alpha 0 background");
            settings.TransparentExport = false;
            win.btnBg.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); // white -> grid
            win.ArmCopyRegion();
            var grid = win.FinishCopyRegion(new Point(400, 300), new Point(520, 380))!;
            int nonWhite = 0;
            foreach (var b in Pixels(grid)) if (b < 235) nonWhite++;
            Check(nonWhite > 100, $"grid texture copied into the region (nonWhite bytes={nonWhite})");
            Console.WriteLine("OK 4: tiny drag ignored, Esc / right-click / tool switch cancel, transparent export + grid texture honoured");

            // 2i. nothing left behind: back to pen, nothing armed
            Check(ink.EditingMode == InkCanvasEditingMode.Ink && win.mPen.IsChecked == true, "final state: pen");

            // 2j. the crop encodes as PNG (the clipboard also stores a native "PNG" stream next to the bitmap)
            win.ArmCopyRegion();
            using (var ms = new MemoryStream())
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(win.FinishCopyRegion(new Point(100, 100), new Point(300, 200))!));
                enc.Save(ms);
                var decoded = BitmapFrame.Create(new MemoryStream(ms.ToArray()));
                Check(decoded.PixelWidth == (int)Math.Ceiling(300 * sx) - (int)Math.Floor(100 * sx)
                      && decoded.PixelHeight == (int)Math.Ceiling(200 * sy) - (int)Math.Floor(100 * sy),
                    $"crop re-encodes as PNG {decoded.PixelWidth}x{decoded.PixelHeight}");
            }

            // 2l. shape tools on the real window: every catalog entry switches in as a drag tool, the "shape" chip follows,
            //     a drag lands as exactly one stroke and one undo step, a tiny drag lands nothing
            int penSize = settings.PenSize;
            var penColor = (Color)ColorConverter.ConvertFromString(settings.PenColor);
            foreach (var def in ShapeCatalog.All)
            {
                win.PickShape(def.Tag);
                Check(ink.EditingMode == InkCanvasEditingMode.None && ink.Cursor == Cursors.Cross
                      && win.mShape.IsChecked == true && win.mPen.IsChecked != true,
                    $"{def.Tag}: shape tool active");
                Check(ShapeName(win) == "图形：" + def.Name, $"{def.Tag}: chip shows the shape ({ShapeName(win)})");
                Check(win.StatusText.Text == def.Hint, $"{def.Tag}: status hint");

                int before = ink.Strokes.Count;
                Check(win.CommitShapeDrag(new Point(40, 40), new Point(240, 140), false), $"{def.Tag}: drag commits a stroke");
                Check(ink.Strokes.Count == before + 1, $"{def.Tag}: exactly one stroke added");
                var added = ink.Strokes[before];
                var want = ShapeStrokeBuilder.BuildPoints(def.Kind, new Point(40, 40), new Point(240, 140), penSize, false)!;
                Check(added.StylusPoints.Count == want.Count
                      && added.StylusPoints.Select(p => new Point(p.X, p.Y)).Zip(want).All(pair => Near(pair.First, pair.Second)),
                    $"{def.Tag}: stroke geometry");
                var attr = added.DrawingAttributes;
                Check(attr.Color == penColor && Near(attr.Width, penSize) && Near(attr.Height, penSize) && !attr.FitToCurve,
                    $"{def.Tag}: pen colour and size");
                // independent of the builder: every shape spans the drag box plus half the pen on every side
                var b = added.GetBounds();
                Check(Tol(b.Left, 40 - penSize / 2.0) && Tol(b.Top, 40 - penSize / 2.0)
                      && Tol(b.Right, 240 + penSize / 2.0) && Tol(b.Bottom, 140 + penSize / 2.0),
                    $"{def.Kind}: stroke spans the drag box (bounds {b})");
                Check(!win.CommitShapeDrag(new Point(10, 10), new Point(11, 10), false) && ink.Strokes.Count == before + 1, $"{def.Tag}: tiny drag ignored");
                win.btnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(ink.Strokes.Count == before, $"{def.Tag}: one undo removes the shape");
                win.btnRedo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(ink.Strokes.Count == before + 1, $"{def.Tag}: redo brings it back");
                win.btnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(ink.Strokes.Count == before, $"{def.Tag}: undone again");
            }
            Console.WriteLine($"OK 6: all {ShapeCatalog.All.Length} shapes switch in, chip + status follow, drag = 1 stroke = 1 undo step, tiny drag ignored");

            // 2m. the Shift flag through the window path: a 7.4-degree line comes out exactly horizontal
            win.PickShape("shape_line");
            int countBefore = ink.Strokes.Count;
            win.CommitShapeDrag(new Point(40, 40), new Point(240, 66), true);
            var shifted = ink.Strokes[ink.Strokes.Count - 1].GetBounds();
            Check(ink.Strokes.Count == countBefore + 1 && Tol(shifted.Height, penSize)
                  && Tol(shifted.Left, 40 - penSize / 2.0)
                  && Tol(shifted.Right, 40 + Math.Sqrt(200 * 200 + 26 * 26) + penSize / 2.0),
                $"Shift line is horizontal and keeps its length (bounds {shifted})");
            win.btnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            // 2m2. losing the mouse capture mid-drag (Alt+Tab, a system dialog) means no mouse-up will ever arrive:
            //      the drag ends on LostMouseCapture - no ghost preview left on the canvas, nothing landed
            int beforeCapture = ink.Strokes.Count;
            var drawingField = typeof(MainWindow).GetField("_shapeDrawing", BindingFlags.NonPublic | BindingFlags.Instance)!;
            typeof(MainWindow).GetMethod("Ink_PreviewMouseLeftButtonDown", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(win,
                new object?[] { ink, new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent } });
            Check((bool?)drawingField.GetValue(win) == true && win.ShapePreviewPath.Visibility == Visibility.Visible, "press on the canvas starts a shape drag");
            ink.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });
            Check((bool?)drawingField.GetValue(win) != true && win.ShapePreviewPath.Visibility == Visibility.Collapsed && win.ShapePreviewPath.Data is null
                  && ink.Strokes.Count == beforeCapture, "losing the mouse capture ends the drag: preview gone, nothing landed");
            ink.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });
            Check(win.IsVisible, "LostMouseCapture with no drag in progress changes nothing");

            // 2n. the shape button: left half re-uses the last shape, the menu lists the catalog and picks on click,
            //     open/close highlight the caret and mark the current shape.
            //     (The popup itself is never opened here: it is a real on-screen window.)
            ApplyModeMethod.Invoke(win, new object?[] { "ink" });
            Check(win.mShape.IsChecked != true && ShapeName(win) == "图形：直线", "back in pen mode the chip keeps the last shape");
            win.mShape.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
            Check(ink.EditingMode == InkCanvasEditingMode.None && win.mShape.IsChecked == true && ShapeName(win) == "图形：直线",
                "clicking the chip re-activates the last shape");
            var items = win.ShapeMenuItems;
            var menuItems = items.OfType<MenuItem>().ToList();
            int shapeCount = ShapeCatalog.All.Length;
            Check(items.Count == shapeCount + 2 && menuItems.Count == shapeCount + 2,
                $"menu has the {shapeCount} shapes + text + marker (got {items.Count} items)");
            Check(menuItems.Take(shapeCount).Zip(ShapeCatalog.All).All(pair => Equals(pair.First.Header, pair.Second.Name) && Equals(pair.First.Tag, pair.Second.Tag)
                                                               && pair.First.InputGestureText == pair.Second.Shortcut
                                                               && pair.First.Icon is System.Windows.Shapes.Path p
                                                               && ReferenceEquals(p.Data, ShapeCatalog.IconGeometry(pair.Second.Kind))),
                "menu items = catalog (name, tag, shortcut, icon)");
            Check(Equals(menuItems[shapeCount].Header, "文字") && Equals(menuItems[shapeCount].Tag, "text")
                  && Equals(menuItems[shapeCount + 1].Header, "序号标记") && Equals(menuItems[shapeCount + 1].Tag, "number")
                  && menuItems[shapeCount].Icon is System.Windows.Shapes.Path && menuItems[shapeCount + 1].Icon is System.Windows.Shapes.Path,
                "text and marker follow the shapes in the menu");
            // The footer (separator + hint) belongs to the menu template, not to the items: ContextMenu wraps any
            // non-MenuItem item in a default-styled MenuItem container (icon column, system hover highlight).
            // Laid out by hand, never opened as a popup.
            var menu = win.ShapeMenu;
            menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            menu.Arrange(new Rect(0, 0, menu.DesiredSize.Width, menu.DesiredSize.Height));
            menu.UpdateLayout();
            Check(Descendants(menu).OfType<MenuItem>().Count() == shapeCount + 2, "no generated MenuItem containers around the footer");
            var styleChips = Descendants(menu).OfType<RadioButton>().ToList();
            Check(styleChips.Count == 4 && styleChips.Select(c => (string)c.Content).SequenceEqual(new[] { "描边", "填充", "虚线", "高亮" })
                  && styleChips.Count(c => c.IsChecked == true) == 1 && Equals(styleChips.Single(c => c.IsChecked == true).Tag, ShapeStyle.Outline),
                "footer has the 4 style chips with outline selected");
            var hint = Descendants(menu).OfType<TextBlock>().SingleOrDefault(t => t.Text.Contains("Shift"));
            Check(hint is not null && hint.Text.Contains("Esc"), "menu footer hint is laid out in the template");
            var firstName = Descendants(menuItems[0]).OfType<TextBlock>().First(t => t.Text == ShapeCatalog.All[0].Name);
            Check(hint is not null
                  && Math.Abs(RectIn(menu, hint).Left - RectIn(menu, firstName).Left) < 1.0,
                "hint text lines up with the item names " + (hint is null ? "(hint missing)" : $"(x {RectIn(menu, hint).Left:F1} vs {RectIn(menu, firstName).Left:F1})"));
            menuItems[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(ShapeName(win) == "图形：双向箭头" && ink.EditingMode == InkCanvasEditingMode.None && win.mShape.IsChecked == true,
                "menu item click picks that shape");
            var handlers = typeof(MainWindow);
            handlers.GetMethod("ShapeMenu_Opened", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(win, new object?[] { null, new RoutedEventArgs() });
            Check(win.btnShapeMenu.Background is SolidColorBrush openBrush && openBrush.Color == Color.FromRgb(0x4A, 0x4E, 0x55),
                "menu open: caret highlighted");
            Check(menuItems.Count(m => m.IsChecked) == 1 && Equals(menuItems.Single(m => m.IsChecked).Tag, "shape_double_arrow"),
                "menu open: exactly the current shape is marked");
            handlers.GetMethod("ShapeMenu_Closed", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(win, new object?[] { null, new RoutedEventArgs() });
            Pump(win);
            Check(win.btnShapeMenu.ReadLocalValue(Control.BackgroundProperty) == DependencyProperty.UnsetValue, "menu closed: caret highlight cleared");
            Check(!Descendants(win).OfType<RadioButton>().Any(r => AutomationProperties.GetAutomationId(r) is "mShapeLine" or "mShapeArrow" or "mShapeRect" or "mShapeEllipse"),
                "v0.4 icon chips replaced by the single shape button");
            ApplyModeMethod.Invoke(win, new object?[] { "erase" });
            Check(win.mShape.IsChecked != true && win.mErase.IsChecked == true, "another tool ends the shape tool");
            ApplyModeMethod.Invoke(win, new object?[] { "ink" });
            Console.WriteLine("OK 7: shape button re-uses last shape, menu = catalog + text + marker + style chips, item click picks, open/close highlight");

            // 2p. shape styles. Filled / dashed / highlight cannot be a single Stroke, so they land as image elements;
            //     outline stays a stroke, and linear shapes ignore filled / highlight.
            int strokes0 = ink.Strokes.Count, images0 = ink.Children.Count;
            win.PickShape("shape_ellipse");
            win.SetShapeStyle(ShapeStyle.Filled);
            Check(win.ShapeStyle == ShapeStyle.Filled && win.StatusText.Text == "图形样式：填充"
                  && ((string)win.mShape.ToolTip).Contains("填充"),
                "style chip switches the style and the chip tooltip mentions it");
            Check(win.CommitShapeDrag(new Point(60, 60), new Point(160, 140), false)
                  && ink.Strokes.Count == strokes0 && ink.Children.Count == images0 + 1,
                "filled ellipse lands as an image element, not a stroke");
            var filled = (Image)ink.Children[images0];
            var fr = ElementRect(filled);
            Check(Tol(fr.Left, 58) && Tol(fr.Top, 58) && Tol(fr.Width, 104) && Tol(fr.Height, 84),
                $"filled ellipse covers the drag box + half a pen ({fr})");
            var f = Straight((BitmapSource)filled.Source);
            Check(f.W == 104 * CanvasElementFactory.Oversample && f.H == 84 * CanvasElementFactory.Oversample,
                $"filled bitmap is {CanvasElementFactory.Oversample} px per DIP ({f.W}x{f.H})");
            Check(At(f, f.W / 2, f.H / 2) == $"{penColor.R},{penColor.G},{penColor.B},255", "filled centre is solid pen colour");
            Check(At(f, 1, 1) == "0,0,0,0", "filled corners stay transparent");
            win.btnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(ink.Children.Count == images0, "undo removes the filled shape");

            win.SetShapeStyle(ShapeStyle.Highlight);
            Check(win.CommitShapeDrag(new Point(60, 60), new Point(160, 140), false), "highlight ellipse lands");
            var hl = (Image)ink.Children[images0];
            var hr = ElementRect(hl);
            var hb = Straight((BitmapSource)hl.Source);
            Check(Tol(hr.Left, 60) && Tol(hr.Top, 60) && Tol(hr.Width, 100) && Tol(hr.Height, 80) && hb.W == 300 && hb.H == 240,
                $"highlight covers exactly the drag box ({hr}, {hb.W}x{hb.H})");
            Check(At(hb, hb.W / 2, hb.H / 2) == $"{penColor.R},{penColor.G},{penColor.B},96", "highlight centre is pen colour at ~38% alpha");
            Check(At(hb, hb.W / 2, 3) == $"{penColor.R},{penColor.G},{penColor.B},96", "highlight has no outline: 1 DIP inside the edge is still 38% alpha");
            Check(At(hb, 1, 1) == "0,0,0,0", "highlight corners stay transparent");
            win.btnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            win.PickShape("shape_line");
            win.SetShapeStyle(ShapeStyle.Dashed);
            Check(win.CommitShapeDrag(new Point(60, 120), new Point(260, 120), false) && ink.Children.Count == images0 + 1,
                "a dashed horizontal line lands as an element");
            var dashedLine = (Image)ink.Children[images0];
            var db = Straight((BitmapSource)dashedLine.Source);
            var dr = ElementRect(dashedLine);
            Check(Tol(dr.Left, 60 - penSize) && Tol(dr.Top, 120 - penSize) && Tol(dr.Width, 200 + 2 * penSize) && db.H == (int)Math.Ceiling(penSize * 2.0 * CanvasElementFactory.Oversample),
                $"dashed line element pads a full pen around the line ({dr}, {db.W}x{db.H})");
            int runs = 1;
            bool? lastOn = null;
            for (int x = 0; x < db.W; x++)
            {
                bool on = At(db, x, db.H / 2).EndsWith(",255", StringComparison.Ordinal);
                if (lastOn is { } l && l != on) runs++;
                lastOn = on;
            }
            Check(runs >= 12, $"dashed line alternates ink and gaps along its centre ({runs} runs)");
            Check(!win.CommitShapeDrag(new Point(60, 120), new Point(62, 120), false), "tiny dashed line ignored");

            // a dashed arrow keeps solid heads: only the shaft is dashed, both barbs are inked along their whole length
            // (one continuous dashed polyline would put a barb into a gap depending on the shaft length)
            foreach (var arrowKind in new[] { ShapeKind.Arrow, ShapeKind.DoubleArrow })
            {
                win.PickShape(ShapeCatalog.TagOf(arrowKind));
                Check(win.CommitShapeDrag(new Point(60, 120), new Point(260, 120), false) && ink.Children.Count == images0 + 2,
                    $"dashed {arrowKind} lands as an element (the dashed line above is still there)");
                var ab = Straight((BitmapSource)((Image)ink.Children[images0 + 1]).Source);
                var ap = ShapeStrokeBuilder.BuildPoints(arrowKind, new Point(0, 0), new Point(200, 0), penSize, false)!;
                // the element covers the shape's own extent (barbs stick out above / below the drag box) plus one pen
                double ax = -ap.Min(p => p.X) + penSize, ay = -ap.Min(p => p.Y) + penSize;
                var ar = ElementRect((Image)ink.Children[images0 + 1]);
                Check(Tol(ar.Left, 60 - ax) && Tol(ar.Top, 120 - ay) && Tol(ar.Width, 200 + 2 * penSize) && Tol(ar.Height, 2 * (ay - penSize) + 2 * penSize),
                    $"dashed {arrowKind}: element spans the barbs, not just the drag box ({ar})");
                int[] heads = arrowKind == ShapeKind.Arrow ? new[] { 2, 4 } : new[] { 0, 2, 5, 7 };
                int[] tips = arrowKind == ShapeKind.Arrow ? new[] { 1, 1 } : new[] { 1, 1, 4, 4 };
                var missing = new List<string>();
                for (int h = 0; h < heads.Length; h++)
                {
                    var tip = ap[tips[h]];
                    var back = ap[heads[h]];
                    foreach (double t in new[] { 0.55, 0.7, 0.85 })
                    {
                        int bx = (int)Math.Round((tip.X + t * (back.X - tip.X) + ax) * CanvasElementFactory.Oversample);
                        int by = (int)Math.Round((tip.Y + t * (back.Y - tip.Y) + ay) * CanvasElementFactory.Oversample);
                        if (!At(ab, bx, by).EndsWith(",255", StringComparison.Ordinal)) missing.Add($"barb {h} at {t}: {At(ab, bx, by)}");
                    }
                }
                Check(missing.Count == 0, $"dashed {arrowKind}: barbs are solid ({string.Join("; ", missing)})");
                win.btnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            win.SetShapeStyle(ShapeStyle.Filled);
            Check(win.CommitShapeDrag(new Point(60, 200), new Point(160, 200), false)
                  && ink.Strokes.Count == strokes0 + 1 && ink.Children.Count == images0 + 1,
                "filled style on a line falls back to a stroke");
            win.btnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            win.btnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(ink.Strokes.Count == strokes0 && ink.Children.Count == images0, "both undone");
            win.SetShapeStyle(ShapeStyle.Outline);
            Console.WriteLine("OK 9: filled / highlight / dashed land as image elements (box + pen, solid / 38% alpha / alternating), outline and lines stay strokes");

            // 2q. text tool: a click opens the entry box, Enter lands the text as an image element where it was typed,
            //     Esc cancels, an empty entry is dropped, the window's own shortcuts stay out of the way while typing,
            //     and switching tools commits what was typed.
            win.PickShape("text");
            Check(ink.EditingMode == InkCanvasEditingMode.None && ink.Cursor == Cursors.IBeam && win.mShape.IsChecked == true
                  && ShapeName(win) == "文字" && win.ShapeChipLabel.Text == "文字",
                "text tool active and the chip says text");
            win.BeginTextEntry(new Point(80, 90));
            Check(win.TextEntryActive && win.TextEntryBox.Visibility == Visibility.Visible, "entry box opens on click");
            Check(Tol(win.TextEntry.FontSize, 16 + penSize * 2.5), "text size follows the pen size");
            win.TextEntry.Text = "Hello 123";
            Press(win.TextEntry, Key.Enter);
            Check(!win.TextEntryActive && win.TextEntryBox.Visibility == Visibility.Collapsed && ink.Children.Count == images0 + 1,
                "Enter lands one text element and closes the box");
            var textImg = (Image)ink.Children[images0];
            var tr = ElementRect(textImg);
            Check(Tol(tr.Left, 81) && Tol(tr.Top, 90) && tr.Width > 40 && tr.Height >= 16 + penSize * 2.5,
                $"text element sits where it was typed ({tr})");
            var tb = Straight((BitmapSource)textImg.Source);
            int inkPixels = 0, offColour = 0;
            for (int i = 0; i < tb.Bgra.Length; i += 4)
            {
                if (tb.Bgra[i + 3] != 255) continue;
                inkPixels++;
                if (tb.Bgra[i + 2] != penColor.R || tb.Bgra[i + 1] != penColor.G || tb.Bgra[i] != penColor.B) offColour++;
            }
            Check(inkPixels > 200 && offColour == 0, $"text pixels are solid pen colour ({inkPixels} px, {offColour} off)");

            win.BeginTextEntry(new Point(80, 90));
            win.TextEntry.Text = "cancel me";
            Press(win.TextEntry, Key.Escape);
            Check(!win.TextEntryActive && ink.Children.Count == images0 + 1, "Esc cancels the entry");
            win.BeginTextEntry(new Point(80, 90));
            Press(win.TextEntry, Key.Enter);
            Check(!win.TextEntryActive && ink.Children.Count == images0 + 1, "an empty entry is dropped");

            win.BeginTextEntry(new Point(80, 90));
            win.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(win)!, 0, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Check(win.IsVisible && win.TextEntryActive, "window-level Esc is ignored while typing (it must not hide the canvas)");
            win.TextEntry.Text = "abc";
            ApplyModeMethod.Invoke(win, new object?[] { "ink" });
            Check(!win.TextEntryActive && ink.Children.Count == images0 + 2 && ink.EditingMode == InkCanvasEditingMode.Ink,
                "switching tools commits the typed text");
            Console.WriteLine("OK 10: text entry opens / lands where typed / cancels / drops empty / commits on tool switch; shortcuts off while typing");

            // 2r. numbered markers: every click places max + 1, centred on the click; undo frees the number;
            //     undo + redo restore the numbers because they travel with the snapshot.
            win.PickShape("number");
            Check(ink.Cursor == Cursors.Cross && ShapeName(win) == "序号标记" && win.ShapeChipLabel.Text == "序号", "marker tool active and the chip says marker");
            int imagesM = ink.Children.Count;
            int[] placed =
            {
                win.PlaceMarker(new Point(50, 50)), win.PlaceMarker(new Point(90, 50)), win.PlaceMarker(new Point(130, 50))
            };
            Check(placed[0] == 1 && placed[1] == 2 && placed[2] == 3 && ink.Children.Count == imagesM + 3,
                $"markers are numbered 1, 2, 3 (got {string.Join(",", placed)})");
            double diameter = 22 + penSize * 1.5;
            var markers = ink.Children.Cast<Image>().Skip(imagesM).ToList();
            Check(markers.Select(i => i.Tag).SequenceEqual(new object?[] { 1, 2, 3 }), "the number is kept on the element");
            var m0 = ElementRect(markers[0]);
            Check(Tol(m0.Left, 50 - diameter / 2) && Tol(m0.Top, 50 - diameter / 2) && Tol(m0.Width, diameter) && Tol(m0.Height, diameter),
                $"marker is centred on the click ({m0})");
            var mb = Straight((BitmapSource)markers[0].Source);
            Check(mb.W == (int)Math.Ceiling(diameter * CanvasElementFactory.Oversample), $"marker bitmap {mb.W} px for {diameter} DIP");
            Check(At(mb, mb.W / 2, mb.H / 2) == "255,255,255,255", "digit is white on a dark pen colour");
            Check(At(mb, 4, mb.H / 2) == $"{penColor.R},{penColor.G},{penColor.B},255", "disc is pen colour");

            win.btnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(ink.Children.Count == imagesM + 2 && win.PlaceMarker(new Point(170, 50)) == 3, "undo frees the number");
            for (int i = 0; i < 3; i++) win.btnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(ink.Children.Count == imagesM, "all markers undone");
            for (int i = 0; i < 3; i++) win.btnRedo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(ink.Children.Cast<Image>().Skip(imagesM).Select(i => i.Tag).SequenceEqual(new object?[] { 1, 2, 3 }), "redo brings the numbers back");
            Check(win.PlaceMarker(new Point(210, 50)) == 4, "numbering continues after undo + redo");
            win.btnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Console.WriteLine("OK 11: markers 1,2,3 centred on the click, undo frees a number, redo restores numbers");

            // 2s. the numbers survive a restart: save the draft, open a second window on the same data folder, keep numbering
            win.ShutdownCleanup();
            var win2 = new MainWindow(new AppSettings { Hotkey = "", Topmost = false })
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -30000,
                Top = -30000
            };
            try
            {
                win2.Show();
                Pump(win2);
                Check(win2.Ink.Children.Count == ink.Children.Count && win2.Ink.Strokes.Count == ink.Strokes.Count,
                    $"second window restores the draft ({win2.Ink.Children.Count} elements / {win2.Ink.Strokes.Count} strokes vs {ink.Children.Count} / {ink.Strokes.Count})");
                Check(win2.Ink.Children.Cast<Image>().Select(i => i.Tag).SequenceEqual(ink.Children.Cast<Image>().Select(i => i.Tag)),
                    "marker numbers are restored from the draft");
                win2.PickShape("number");
                Check(win2.PlaceMarker(new Point(50, 50)) == 4, "numbering continues after a restart");
            }
            finally
            {
                try { win2.Close(); } catch { }
            }
            ApplyModeMethod.Invoke(win, new object?[] { "ink" });
            Console.WriteLine("OK 12: draft round trip keeps strokes, elements and marker numbers; numbering continues in a new window");

            // 2t. annotate layer shapes, on an instance that is never shown (showing it would cover the whole screen):
            //     every catalog shape lands as one stroke in the annotate ink, Shift applies, undo / redo work,
            //     a tiny drag lands nothing, and the menu lists exactly the catalog
            var anno = new AnnotateWindow();
            try
            {
                var aink = anno.Ink;
                foreach (var def in ShapeCatalog.All)
                {
                    anno.PickShape(def.Tag);
                    Check(anno.CurrentShape == def.Kind && aink.EditingMode == InkCanvasEditingMode.None && aink.Cursor == Cursors.Cross,
                        $"annotate {def.Tag}: shape mode");
                    int before = aink.Strokes.Count;
                    Check(anno.CommitShapeDrag(new Point(40, 40), new Point(240, 140), false) && aink.Strokes.Count == before + 1,
                        $"annotate {def.Tag}: lands one stroke");
                    Check(!anno.CommitShapeDrag(new Point(10, 10), new Point(11, 10), false) && aink.Strokes.Count == before + 1,
                        $"annotate {def.Tag}: tiny drag ignored");
                }
                anno.PickShape("shape_line");
                int aCount = aink.Strokes.Count;
                anno.CommitShapeDrag(new Point(40, 40), new Point(240, 66), true);
                var aLine = aink.Strokes[aink.Strokes.Count - 1].GetBounds();
                Check(aink.Strokes.Count == aCount + 1 && Tol(aLine.Height, 5) && Tol(aLine.Left, 37.5),
                    $"annotate: Shift line is horizontal with the 5-wide annotate pen ({aLine})");

                var annoType = typeof(AnnotateWindow);
                var annoUndo = annoType.GetMethod("Undo", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var annoRedo = annoType.GetMethod("Redo", BindingFlags.NonPublic | BindingFlags.Instance)!;
                annoUndo.Invoke(anno, null);
                Check(aink.Strokes.Count == aCount, "annotate: undo removes the shape");
                annoRedo.Invoke(anno, null);
                Check(aink.Strokes.Count == aCount + 1, "annotate: redo brings it back");

                var annoTool = annoType.GetNestedType("AnnoTool", BindingFlags.NonPublic)!;
                var setTool = annoType.GetMethod("SetTool", BindingFlags.NonPublic | BindingFlags.Instance)!;
                setTool.Invoke(anno, new object?[] { Enum.Parse(annoTool, "Erase"), null });
                Check(aink.EditingMode == InkCanvasEditingMode.EraseByPoint && anno.CurrentShape == ShapeKind.None, "annotate: eraser leaves shape mode");
                Check(!anno.CommitShapeDrag(new Point(40, 40), new Point(240, 140), false), "annotate: nothing commits outside shape mode");

                // a drag in progress is dropped (nothing lands) by switching tools or by Esc, without leaving the annotate layer
                var beginDrag = annoType.GetMethod("BeginShapeDrag", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var keyDown = annoType.GetMethod("HandleKeyDown", BindingFlags.NonPublic | BindingFlags.Instance)!;
                anno.PickShape("shape_rect");
                beginDrag.Invoke(anno, new object?[] { new Point(40, 40) });
                Check(anno.ShapeDrawing, "annotate: drag starts in shape mode");
                setTool.Invoke(anno, new object?[] { Enum.Parse(annoTool, "Pen"), null });
                Check(!anno.ShapeDrawing && aink.EditingMode == InkCanvasEditingMode.Ink && anno.CurrentShape == ShapeKind.None,
                    "annotate: switching tools drops the drag");
                anno.PickShape("shape_rect");
                int aDrag = aink.Strokes.Count;
                beginDrag.Invoke(anno, new object?[] { new Point(40, 40) });
                keyDown.Invoke(anno, new object?[] { anno, KeyArgs(win, Key.Escape, Keyboard.PreviewKeyDownEvent) });
                Check(!anno.ShapeDrawing && aink.Strokes.Count == aDrag && anno.CurrentShape == ShapeKind.Rect,
                    "annotate: Esc drops the drag, lands nothing and keeps the shape tool");
                beginDrag.Invoke(anno, new object?[] { new Point(40, 40) });
                aink.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });
                Check(!anno.ShapeDrawing && aink.Strokes.Count == aDrag, "annotate: losing the mouse capture ends the drag");

                var annoItems = anno.ShapeMenuItems;
                Check(annoItems.Count == ShapeCatalog.All.Length
                      && annoItems.Zip(ShapeCatalog.All).All(pair => pair.First is MenuItem mi && Equals(mi.Header, pair.Second.Name) && Equals(mi.Tag, pair.Second.Tag)),
                    "annotate menu lists exactly the catalog");
                ((MenuItem)annoItems[4]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(anno.CurrentShape == ShapeCatalog.All[4].Kind && aink.EditingMode == InkCanvasEditingMode.None,
                    "annotate menu item click picks that shape");
            }
            finally
            {
                try { anno.Close(); } catch { }
            }
            Console.WriteLine($"OK 13: annotate layer draws all {ShapeCatalog.All.Length} shapes as strokes (Shift, tiny drag, undo/redo, tool switch / Esc drop a drag, menu)");

            // 2k. toolbar layout with the shape button: row 1 fits at MinWidth and the status text still keeps the 100 physical px
            //     that t8-test.ps1 requires, without running into the shape button; row 2 is untouched and stays on one line
            //     at the default width (760 DIP) and at the 700-DIP width the UI suites resize the window to
            Check(InWindow(win, win.mShape) && InWindow(win, win.btnShapeMenu) && InWindow(win, win.btnCopyRegion) && InWindow(win, win.btnClose),
                "first row (shape button, btnCopyRegion, window buttons) inside the window");
            double fullWidth = win.Width;
            Check(Row2OnOneLine(win, out double spareDefault), $"second row is one line at the default width (spare {spareDefault:F1} DIP)");
            win.Width = 700;
            Pump(win);
            Check(Row2OnOneLine(win, out double spare700), $"second row is one line at 700 DIP (spare {spare700:F1} DIP)");
            win.Width = win.MinWidth;
            Pump(win);
            Console.WriteLine($"info: MinWidth window {win.ActualWidth:F0} DIP -> statusText {win.StatusText.ActualWidth:F0} DIP = {win.StatusText.ActualWidth * sx:F0} physical px");
            Check(InWindow(win, win.btnClose) && InWindow(win, win.mShape), "first row inside the window at MinWidth");
            Check(win.StatusText.ActualWidth * sx >= 100,
                $"statusText at MinWidth keeps >= 100 physical px (has {win.StatusText.ActualWidth * sx:F0} = {win.StatusText.ActualWidth:F0} DIP)");
            Check(RectIn(win, win.StatusText).Right <= RectIn(win, win.mShape).Left + 0.5, "statusText does not overlap the shape button at MinWidth");
            // The "Save PNG" button is the last chip of the second toolbar row (the only WrapPanel), so if it fits, that row is still inside
            var save = (FrameworkElement)((WrapPanel)Descendants(win).First(d => d is WrapPanel)).Children.Cast<UIElement>().Last();
            Check(InWindow(win, save), "second row (save button) inside the window at MinWidth");
            win.Width = fullWidth;
            Pump(win);
            Console.WriteLine($"OK 8: crop encodes as PNG; row 1 with the shape button fits at MinWidth, statusText >= 100 physical px; row 2 one line at 760/700 DIP (spare {spareDefault:F1}/{spare700:F1} DIP)");

            // 2o. nothing left behind: back to pen, nothing armed, the popup was never opened
            Check(ink.EditingMode == InkCanvasEditingMode.Ink && win.mPen.IsChecked == true, "final state: pen");
            Check(!win.ShapeMenu.IsOpen, "shape menu was never opened");
            WritePreviewImages(win);
        }
        finally
        {
            try { win.Close(); } catch { }
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    // ---------- helpers ----------

    /// <summary>
    /// Off-screen renders (RenderTargetBitmap, nothing ever appears on screen) of the toolbar, the shape menu and every
    /// shape, written to test-out/headless/*.png so the look can be reviewed without running a UI suite.
    /// Diagnostic only: a problem here is reported, never counted as a failure.
    /// </summary>
    private static void WritePreviewImages(MainWindow win)
    {
        try
        {
            string? root = AppContext.BaseDirectory;
            while (root is not null && !File.Exists(Path.Combine(root, "src", "JieDraw", "JieDraw.csproj"))) root = Path.GetDirectoryName(root);
            if (root is null) { Console.WriteLine("info: preview images skipped (repo root not found)"); return; }
            var dir = Path.Combine(root, "test-out", "headless");
            Directory.CreateDirectory(dir);

            // toolbar strip (both rows) at 2x
            var toolbar = new RenderTargetBitmap((int)Math.Ceiling(win.ActualWidth * 2), 150, 192, 192, PixelFormats.Pbgra32);
            toolbar.Render(win);
            Save(toolbar, Path.Combine(dir, "toolbar.png"));

            // the real canvas with the text and markers the checks above left behind, plus a few styled shapes added here
            // and undone again: highlight box over the red image, filled triangle, dashed rounded rect,
            // dashed arrow and double arrow (heads must come out solid)
            var canvas = win.Ink;
            win.PickShape("shape_rect");
            win.SetShapeStyle(ShapeStyle.Highlight);
            win.CommitShapeDrag(new Point(90, 90), new Point(310, 210), false);
            win.PickShape("shape_triangle");
            win.SetShapeStyle(ShapeStyle.Filled);
            win.CommitShapeDrag(new Point(330, 250), new Point(470, 370), false);
            win.PickShape("shape_round_rect");
            win.SetShapeStyle(ShapeStyle.Dashed);
            win.CommitShapeDrag(new Point(330, 90), new Point(560, 200), false);
            win.PickShape("shape_arrow");
            win.CommitShapeDrag(new Point(480, 250), new Point(700, 250), false);
            win.PickShape("shape_double_arrow");
            win.CommitShapeDrag(new Point(480, 300), new Point(700, 420), false);
            win.SetShapeStyle(ShapeStyle.Outline);
            Pump(win);
            // drawn through a VisualBrush: rendering the InkCanvas itself would include its layout offset (toolbar strip) as a blank band
            Save(CropRender(canvas, 2, Brushes.White), Path.Combine(dir, "canvas.png"));
            for (int i = 0; i < 6; i++) win.btnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ApplyModeMethod.Invoke(win, new object?[] { "ink" });

            // the shape menu at 2x: laid out by hand (see the menu checks above), never opened as a popup
            var menu = win.ShapeMenu;
            var menuBmp = new RenderTargetBitmap((int)Math.Ceiling(menu.ActualWidth * 2), (int)Math.Ceiling(menu.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
            menuBmp.Render(menu);
            Save(menuBmp, Path.Combine(dir, "shape-menu.png"));

            // every shape: a free drag (150x80) and a Shift-constrained drag of a 150x12 gesture, pen width 4
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                // cell per shape (200 DIP): free drag on the first row, Shift-constrained drag of a 150x12 gesture on the second
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 9 * 200 + 20, 410));
                var free = MakePen(Color.FromRgb(0x1A, 0x73, 0xE8));
                var constrained = MakePen(Color.FromRgb(0xE5, 0x48, 0x4D));
                var typeface = new Typeface("Microsoft YaHei UI");
                var culture = System.Globalization.CultureInfo.GetCultureInfo("zh-CN");
                for (int i = 0; i < ShapeCatalog.All.Length; i++)
                {
                    var def = ShapeCatalog.All[i];
                    double x = 10 + i * 200;
                    dc.DrawGeometry(null, free, ShapeStrokeBuilder.BuildPreviewGeometry(def.Kind, new Point(x, 30), new Point(x + 150, 110), 4, false)!);
                    dc.DrawGeometry(null, constrained, ShapeStrokeBuilder.BuildPreviewGeometry(def.Kind, new Point(x, 230), new Point(x + 150, 242), 4, true)!);
                    dc.DrawText(new FormattedText(def.Name, culture, FlowDirection.LeftToRight, typeface, 11, Brushes.Black, 1.0), new Point(x, 128));
                    dc.DrawText(new FormattedText("Shift", culture, FlowDirection.LeftToRight, typeface, 10, Brushes.DimGray, 1.0), new Point(x, 386));
                }
            }
            var shapes = new RenderTargetBitmap((9 * 200 + 20) * 2, 410 * 2, 192, 192, PixelFormats.Pbgra32);
            shapes.Render(dv);
            Save(shapes, Path.Combine(dir, "shapes.png"));

            // the split button alone at 4x on the toolbar colour: idle (pen active), shape tool active, and active + menu open
            var chip = win.shapeChip;
            RenderElement(chip, 4, Path.Combine(dir, "chip-idle.png"));
            win.PickShape("shape_triangle");
            Pump(win); // a live visual only reflects a change after the layout / render pass has run
            RenderElement(chip, 4, Path.Combine(dir, "chip-active.png"));
            var mainWindowType = typeof(MainWindow);
            var eventArgs = new object?[] { null, new RoutedEventArgs() };
            mainWindowType.GetMethod("ShapeMenu_Opened", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(win, eventArgs);
            Pump(win);
            RenderElement(chip, 4, Path.Combine(dir, "chip-open.png"));
            mainWindowType.GetMethod("ShapeMenu_Closed", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(win, eventArgs);
            Pump(win);
            ApplyModeMethod.Invoke(win, new object?[] { "ink" });
            Console.WriteLine("info: preview images written to " + dir);
        }
        catch (Exception ex)
        {
            Console.WriteLine("info: preview images skipped: " + ex.Message);
        }
    }

    /// <summary>One element at the given zoom, painted over the toolbar colour (the chips themselves are transparent).</summary>
    private static void RenderElement(FrameworkElement element, int scale, string path) =>
        Save(CropRender(element, scale, new SolidColorBrush(Color.FromRgb(0x20, 0x21, 0x24))), path);

    /// <summary>
    /// Exactly the element's own rectangle (no layout offset), over the given background.
    /// </summary>
    private static BitmapSource CropRender(FrameworkElement element, int scale, Brush background)
    {
        double w = Math.Ceiling(element.ActualWidth), h = Math.Ceiling(element.ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(background, null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(element)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, w, h),
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0, 0, w, h)
            }, null, new Rect(0, 0, w, h));
        }
        var bmp = new RenderTargetBitmap((int)(w * scale), (int)(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(visual);
        return bmp;
    }

    private static Pen MakePen(Color color)
    {
        var pen = new Pen(new SolidColorBrush(color), 4)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    private static void Save(BitmapSource bitmap, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bitmap));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static string ShapeName(MainWindow win) => AutomationProperties.GetName(win.mShape);

    /// <summary>PreviewKeyDown raised on an element, as the element's own preview handler would see it.</summary>
    private static void Press(FrameworkElement element, Key key) =>
        element.RaiseEvent(KeyArgs(element, key, Keyboard.PreviewKeyDownEvent));

    /// <summary>
    /// Key arguments for a key handler called by reflection. The source only has to be a shown window
    /// (a never-shown one has no presentation source); it is not the window that receives the key.
    /// </summary>
    private static KeyEventArgs KeyArgs(Visual source, Key key, RoutedEvent routedEvent) =>
        new(Keyboard.PrimaryDevice, PresentationSource.FromVisual(source)!, 0, key) { RoutedEvent = routedEvent };

    /// <summary>An InkCanvas child element's rectangle in canvas DIP.</summary>
    private static Rect ElementRect(FrameworkElement element) => new(
        InkCanvas.GetLeft(element), InkCanvas.GetTop(element), element.Width, element.Height);

    private sealed record Bitmap(int W, int H, byte[] Bgra);

    /// <summary>A bitmap as straight-alpha Bgra32 bytes (RenderTargetBitmap produces premultiplied Pbgra32).</summary>
    private static Bitmap Straight(BitmapSource source)
    {
        var conv = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var buf = new byte[conv.PixelWidth * conv.PixelHeight * 4];
        conv.CopyPixels(buf, conv.PixelWidth * 4, 0);
        return new Bitmap(conv.PixelWidth, conv.PixelHeight, buf);
    }

    /// <summary>"R,G,B,A" of pixel (x, y) in a straight-alpha Bgra32 bitmap.</summary>
    private static string At(Bitmap bmp, int x, int y)
    {
        int i = (y * bmp.W + x) * 4;
        return $"{bmp.Bgra[i + 2]},{bmp.Bgra[i + 1]},{bmp.Bgra[i]},{bmp.Bgra[i + 3]}";
    }

    private static bool Tol(double a, double b) => Math.Abs(a - b) < 0.5;

    private static Rect RectIn(Visual ancestor, FrameworkElement element) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    /// <summary>All chips of the second toolbar row share one vertical centre and fit inside the row; spare = room left on the line.</summary>
    private static bool Row2OnOneLine(MainWindow win, out double spare)
    {
        var wrap = Descendants(win).OfType<WrapPanel>().First();
        var rects = wrap.Children.Cast<FrameworkElement>()
            .Select(c => c.TransformToAncestor(wrap).TransformBounds(new Rect(0, 0, c.ActualWidth, c.ActualHeight))).ToList();
        double cMin = rects.Min(r => r.Top + r.Height / 2), cMax = rects.Max(r => r.Top + r.Height / 2);
        double rightMax = rects.Max(r => r.Right);
        spare = wrap.ActualWidth - rightMax;
        return cMax - cMin < 0.5 && rightMax <= wrap.ActualWidth + 0.5;
    }

    private static void DumpToolbar(MainWindow win)
    {
        var wrap = Descendants(win).OfType<WrapPanel>().First();
        Console.WriteLine($"info: wrap panel {wrap.ActualWidth:F1}x{wrap.ActualHeight:F1}, children:");
        foreach (var c in wrap.Children.Cast<FrameworkElement>())
        {
            var r = c.TransformToAncestor(wrap).TransformBounds(new Rect(0, 0, c.ActualWidth, c.ActualHeight));
            Console.WriteLine($"info:   {c.GetType().Name,-14} {c.Name,-12} x={r.X,6:F1} w={c.ActualWidth,6:F1} h={c.ActualHeight,5:F1} ml={c.Margin.Left,4:F1} mr={c.Margin.Right,4:F1}");
        }
        var right = Descendants(win).OfType<StackPanel>().First(p => p.Orientation == Orientation.Horizontal && p.Children.Count > 8);
        Console.WriteLine($"info: row-1 right cluster width={right.ActualWidth:F1}, statusText={win.StatusText.ActualWidth:F1}, window={win.ActualWidth:F1}");
        foreach (var c in right.Children.Cast<FrameworkElement>())
            Console.WriteLine($"info:   {c.GetType().Name,-14} {c.Name,-16} w={c.ActualWidth,6:F1} ml={c.Margin.Left,4:F1} mr={c.Margin.Right,4:F1}");
    }

    private static void Pump(Window win) =>
        win.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));

    private static IEnumerable<DependencyObject> Descendants(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var child = VisualTreeHelper.GetChild(d, i);
            yield return child;
            foreach (var grandChild in Descendants(child)) yield return grandChild;
        }
    }

    /// <summary>True when the element's current layout rectangle lies inside the window.</summary>
    private static bool InWindow(Window win, FrameworkElement element)
    {
        var r = element.TransformToAncestor(win).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        return r.Left >= -0.5 && r.Right <= win.ActualWidth + 0.5 && r.Top >= -0.5 && r.Bottom <= win.ActualHeight + 0.5;
    }

    private static byte[] Pixels(BitmapSource bs)
    {
        var buf = new byte[bs.PixelWidth * bs.PixelHeight * 4];
        bs.CopyPixels(buf, bs.PixelWidth * 4, 0);
        return buf;
    }

    /// <summary>Reads "R,G,B,A" of pixel (x,y) in a Pbgra32 buffer (byte order B,G,R,A).</summary>
    private static string Rgba(byte[] buf, int width, int x, int y)
    {
        var i = (y * width + x) * 4;
        return $"{buf[i + 2]},{buf[i + 1]},{buf[i]},{buf[i + 3]}";
    }

    /// <summary>Reads "R,G,B,A" at a canvas DIP point inside a crop whose pixel origin is (ox,oy).</summary>
    private static string Rgba(byte[] buf, int width, double sx, int ox, double sy, int oy, double dipX, double dipY)
    {
        var x = (int)Math.Round(dipX * sx - ox);
        var y = (int)Math.Round(dipY * sy - oy);
        return Rgba(buf, width, x, y);
    }

    private static void Check(bool ok, string what)
    {
        if (ok) return;
        Fail(what);
    }

    private static void Eq(Int32Rect? expected, Int32Rect? actual, string what)
    {
        // Int32Rect is a struct: boxed nulls compare equal, values compare by members
        if (Equals(expected, actual)) return;
        Fail($"{what}: expected {Fmt(expected)}, got {Fmt(actual)}");
    }

    private static string Fmt(Int32Rect? r) => r is null ? "null" : $"{r.Value.X},{r.Value.Y},{r.Value.Width},{r.Value.Height}";

    private static void Fail(string what)
    {
        _failed++;
        Console.WriteLine("FAIL: " + what);
    }
}
