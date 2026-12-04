using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Point = System.Windows.Point;
using Color = System.Windows.Media.Color;

namespace JieDraw;

/// <summary>
/// 截图覆盖层：虚拟屏全屏置顶半透明变暗（支持多显示器与混合 DPI），拖出矩形时实时显示
/// 物理像素尺寸角标，松开后把该屏幕区域捕获为 Bitmap。
/// 捕获时把窗口 Opacity 置 0（不能用 Hide——模态会话会提前结束），异步等 DWM 合成后再截。
/// Esc 或右键取消。
/// </summary>
public sealed class ScreenshotOverlayWindow : Window
{
    private readonly System.Windows.Shapes.Rectangle _rect;
    private readonly Border _sizeBadge;
    private readonly TextBlock _sizeText;
    private Point? _start;
    private bool _finishing;

    public Bitmap? Captured { get; private set; }

    public ScreenshotOverlayWindow()
    {
        Title = "捷画 截图";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(70, 0, 0, 0)); // 全屏变暗
        Cursor = Cursors.Cross;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // 显式覆盖整个虚拟屏（修补原未设 Width/Height 的缺陷，并天然支持多屏）
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        _rect = new System.Windows.Shapes.Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(26, 115, 232)),
            StrokeThickness = 2,
            Fill = new SolidColorBrush(Color.FromArgb(40, 26, 115, 232)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            SnapsToDevicePixels = true
        };
        _sizeText = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.White,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(_sizeText, "shotSizeText");
        _sizeBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(215, 32, 33, 36)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = _sizeText
        };
        var hint = new TextBlock
        {
            Text = "拖出截图区域，松开即截；右键或 Esc 取消",
            Foreground = new SolidColorBrush(Color.FromRgb(232, 234, 237)),
            FontSize = 15,
            Margin = new Thickness(0, 26, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false
        };
        Content = new Grid { Children = { hint, _rect, _sizeBadge } };

        PreviewMouseLeftButtonDown += OnDown;
        PreviewMouseMove += OnMove;
        PreviewMouseLeftButtonUp += OnUp;
        PreviewMouseRightButtonDown += (_, e) =>
        {
            if (_finishing) return;
            if (IsMouseCaptured) ReleaseMouseCapture();
            Captured = null;
            e.Handled = true;
            Close();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_finishing)
            {
                if (IsMouseCaptured) ReleaseMouseCapture();
                Captured = null;
                Close();
            }
        };
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (_finishing) return;
        _start = e.GetPosition(this);
        UpdateRect(_start.Value, _start.Value);
        _rect.Visibility = Visibility.Visible;
        _sizeBadge.Visibility = Visibility.Visible;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (_start is Point s) UpdateRect(s, e.GetPosition(this));
    }

    private async void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (_start is null || _finishing) return;
        ReleaseMouseCapture();
        var rect = new Rect(_start.Value, e.GetPosition(this));
        _start = null;
        _rect.Visibility = Visibility.Collapsed;
        _sizeBadge.Visibility = Visibility.Collapsed;
        e.Handled = true;

        if (rect.Width < 5 || rect.Height < 5)
        {
            AppLog.Log($"screenshot: rect too small {rect.Width}x{rect.Height}");
            Close();
            return;
        }

        // 隐身（Opacity=0 保持模态会话），异步等 DWM 合成帧后捕获，避免遮罩入镜与卡顿 UI
        _finishing = true;
        AppLog.Log($"screenshot: finishing rect={rect.Width:F0}x{rect.Height:F0}");
        Opacity = 0;
        IsHitTestVisible = false;
        await Task.Delay(200);
        try
        {
            Captured = CaptureScreenRect(rect);
            AppLog.Log($"screenshot: captured {Captured.Width}x{Captured.Height}");
        }
        catch (Exception ex)
        {
            AppLog.Log("screenshot capture failed: " + ex);
            Captured = null;
        }
        Close();
    }

    private void UpdateRect(Point a, Point b)
    {
        var r = new Rect(a, b);
        _rect.Margin = new Thickness(r.X, r.Y, 0, 0);
        _rect.Width = Math.Max(1, r.Width);
        _rect.Height = Math.Max(1, r.Height);

        var (pw, ph) = GetPhysicalSize(r);
        _sizeText.Text = $"{pw} × {ph} px";
        var badgeY = r.Y >= 28 ? r.Y - 26 : r.Bottom + 6;
        var badgeX = Math.Clamp(r.X, 4, Math.Max(4, ActualWidth - 110));
        _sizeBadge.Margin = new Thickness(badgeX, badgeY, 0, 0);
    }

    private (int W, int H) GetPhysicalSize(Rect dipRect)
    {
        try
        {
            var tl = PointToScreen(dipRect.TopLeft);
            var br = PointToScreen(dipRect.BottomRight);
            return (Math.Max(0, (int)Math.Round(br.X - tl.X)), Math.Max(0, (int)Math.Round(br.Y - tl.Y)));
        }
        catch
        {
            return ((int)Math.Round(dipRect.Width), (int)Math.Round(dipRect.Height));
        }
    }

    private Bitmap CaptureScreenRect(Rect dipRect)
    {
        // PointToScreen 直接映射为物理虚拟屏像素坐标，天然适配多屏及混合 DPI
        var tl = PointToScreen(dipRect.TopLeft);
        var br = PointToScreen(dipRect.BottomRight);
        var x = (int)Math.Round(tl.X);
        var y = (int)Math.Round(tl.Y);
        var w = (int)Math.Round(br.X - tl.X);
        var h = (int)Math.Round(br.Y - tl.Y);
        if (w < 1 || h < 1) throw new InvalidOperationException("empty capture rect");

        var bmp = new Bitmap(w, h);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(w, h));
        }
        return bmp;
    }
}
