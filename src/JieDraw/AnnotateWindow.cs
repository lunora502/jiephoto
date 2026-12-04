using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;

namespace JieDraw;

/// <summary>
/// 屏幕批注层（v0.4 升级）：覆盖整个虚拟屏的透明窗口，直接在屏幕上画（Epic Pen 式）。
/// 迷你工具条为独立可拖拽窗口（穿透时必须仍可点击）：穿透/绘制切换、颜色、粗细、
/// 笔/荧光笔/橡皮三态切换、真快照撤销/重做（含擦除与清空）、清空、整屏截图保存、退出。
/// 穿透 = WS_EX_TRANSPARENT。主画布与工具条均响应 Esc 退出及 Ctrl+Z/Y/S。
/// </summary>
public sealed class AnnotateWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExLayered = 0x80000;
    private const int MaxUndoDepth = 200;

    private static AnnotateWindow? _active;

    private enum AnnoTool { Pen, Marker, Erase }

    private InkCanvas _ink = null!;
    private Window _toolbar = null!;
    private TextBlock _tbStatus = null!;
    private Button _btnMode = null!;
    private Button[] _toolButtons = Array.Empty<Button>();
    private Button _btnPen = null!;
    private Button _btnMarker = null!;
    private Button _btnErase = null!;
    private Button _btnUndo = null!;
    private Button _btnRedo = null!;
    private IntPtr _hwnd;
    private bool _passthrough;
    private bool _saving;
    private readonly DispatcherTimer _statusTimer;

    private int _penSize = 5;
    private Color _penColor = Color.FromRgb(90, 156, 248); // 与图标同源的亮蓝
    private AnnoTool _tool = AnnoTool.Pen;

    // 稳定态快照撤销/重做栈（支持笔迹、橡皮擦除、清空全链路撤销/重做）
    private readonly Stack<StrokeCollection> _undoStack = new();
    private readonly Stack<StrokeCollection> _redoStack = new();
    private StrokeCollection _lastStable = new();
    private StrokeCollection? _burstBase;
    private bool _restoring;
    private readonly DispatcherTimer _burstTimer;

    /// <summary>单例入口：已有批注层在运行时直接激活，避免叠加多层透明窗口。</summary>
    public static void ShowOrActivate()
    {
        if (_active is not null)
        {
            try
            {
                _active.Activate();
                _active._toolbar?.Activate();
                return;
            }
            catch
            {
                _active = null;
            }
        }
        var win = new AnnotateWindow();
        _active = win;
        win.Show();
    }

    public AnnotateWindow()
    {
        Title = "捷画 屏幕批注";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        _burstTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _burstTimer.Tick += (_, _) => { _burstTimer.Stop(); CommitBurst(); };

        // AllowsTransparency=true 时 Alpha=0 会被 Win32 命中测试穿透，Alpha=1 肉眼不可见但能稳定捕获绘制鼠标；
        // 穿透模式由 WS_EX_TRANSPARENT 统一放行到下层窗口
        _ink = new InkCanvas { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) };
        _ink.Strokes.StrokesChanged += OnStrokesChanged;
        ApplyAnnoPen();
        Content = _ink;

        PreviewKeyDown += HandleKeyDown;
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            ShowToolbar();
        };
        Closed += (_, _) =>
        {
            if (ReferenceEquals(_active, this)) _active = null;
            CloseToolbar();
        };

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _statusTimer.Tick += (_, _) => { _tbStatus.Text = ""; _statusTimer.Stop(); };
    }

    private void HandleKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Exit();
            e.Handled = true;
        }
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Undo();
            e.Handled = true;
        }
        else if ((e.Key == Key.Y && Keyboard.Modifiers == ModifierKeys.Control)
              || (e.Key == Key.Z && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)))
        {
            Redo();
            e.Handled = true;
        }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SaveScreen();
            e.Handled = true;
        }
    }

    private void ApplyAnnoPen()
    {
        if (_tool == AnnoTool.Marker)
        {
            var size = Math.Max(14.0, _penSize * 4.0);
            _ink.DefaultDrawingAttributes = new DrawingAttributes
            {
                Color = _penColor,
                Width = size,
                Height = size,
                IsHighlighter = true,
                FitToCurve = false,
                IgnorePressure = true,
                StylusTip = StylusTip.Rectangle
            };
        }
        else
        {
            _ink.DefaultDrawingAttributes = new DrawingAttributes
            {
                Color = _penColor,
                Width = _penSize,
                Height = _penSize,
                FitToCurve = true,
                StylusTip = StylusTip.Ellipse
            };
        }
    }

    private void SetTool(AnnoTool tool, string? flashMsg = null)
    {
        _tool = tool;
        if (tool == AnnoTool.Erase)
        {
            _ink.EditingMode = InkCanvasEditingMode.EraseByPoint;
            _ink.EraserShape = new RectangleStylusShape(_penSize * 4, _penSize * 4);
        }
        else
        {
            _ink.EditingMode = InkCanvasEditingMode.Ink;
            ApplyAnnoPen();
        }
        if (_toolButtons.Length > 0)
        {
            var activeBtn = tool switch
            {
                AnnoTool.Marker => _btnMarker,
                AnnoTool.Erase => _btnErase,
                _ => _btnPen
            };
            Highlight(_toolButtons, activeBtn);
        }
        if (!string.IsNullOrEmpty(flashMsg)) Flash(flashMsg);
    }

    // ---------- 撤销 / 重做（稳定态基线快照栈） ----------

    private void OnStrokesChanged(object? sender, StrokeCollectionChangedEventArgs e)
    {
        if (_restoring || (e.Added.Count == 0 && e.Removed.Count == 0)) return;
        if (_burstBase is null) _burstBase = _lastStable.Clone();
        _burstTimer.Stop();
        _burstTimer.Start();
        UpdateUndoRedoUi();
    }

    private void CommitBurst()
    {
        if (_burstBase is null) return;
        PushUndo(_burstBase);
        _burstBase = null;
        _lastStable = _ink.Strokes.Clone();
        UpdateUndoRedoUi();
    }

    private void PushUndo(StrokeCollection before)
    {
        _undoStack.Push(before);
        if (_undoStack.Count > MaxUndoDepth)
        {
            var keep = _undoStack.Take(MaxUndoDepth).Reverse().ToList();
            _undoStack.Clear();
            foreach (var s in keep) _undoStack.Push(s);
        }
        _redoStack.Clear();
    }

    private void ApplyStrokes(StrokeCollection snap)
    {
        _restoring = true;
        try
        {
            var clone = snap.Clone();
            clone.StrokesChanged += OnStrokesChanged;
            _ink.Strokes = clone;
            _lastStable = _ink.Strokes.Clone();
        }
        finally
        {
            _restoring = false;
        }
    }

    private void Undo()
    {
        _burstTimer.Stop();
        CommitBurst();
        if (_undoStack.Count == 0) { UpdateUndoRedoUi(); return; }
        _redoStack.Push(_ink.Strokes.Clone());
        ApplyStrokes(_undoStack.Pop());
        UpdateUndoRedoUi();
    }

    private void Redo()
    {
        _burstTimer.Stop();
        CommitBurst();
        if (_redoStack.Count == 0) { UpdateUndoRedoUi(); return; }
        _undoStack.Push(_ink.Strokes.Clone());
        ApplyStrokes(_redoStack.Pop());
        UpdateUndoRedoUi();
    }

    private void ClearAll()
    {
        _burstTimer.Stop();
        CommitBurst();
        if (_ink.Strokes.Count == 0) return;
        var before = _ink.Strokes.Clone();
        _restoring = true;
        try { _ink.Strokes.Clear(); }
        finally { _restoring = false; }
        PushUndo(before);
        _lastStable = _ink.Strokes.Clone();
        UpdateUndoRedoUi();
        Flash("已清空（Ctrl+Z 撤销）");
    }

    private void UpdateUndoRedoUi()
    {
        if (_btnUndo is null || _btnRedo is null) return;
        bool canUndo = _undoStack.Count > 0 || _burstBase is not null;
        bool canRedo = _redoStack.Count > 0;
        _btnUndo.Opacity = canUndo ? 1.0 : 0.35;
        _btnRedo.Opacity = canRedo ? 1.0 : 0.35;
    }

    // ---------- 迷你工具条（独立可拖拽窗口：穿透时它必须仍可点击） ----------

    private void ShowToolbar()
    {
        _toolbar = new Window
        {
            Title = "捷画 批注工具",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Topmost = true,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth / 2 - 360,
            Top = SystemParameters.VirtualScreenTop + 8
        };
        _toolbar.PreviewKeyDown += HandleKeyDown;

        _tbStatus = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(138, 180, 248)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        _btnMode = MakeTextButton("穿透", "点击后鼠标穿透覆盖层、可操作下层应用；再点恢复绘制", (_, _) => TogglePassthrough());
        AutomationProperties.SetAutomationId(_btnMode, "btnAnnoMode");

        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 6, 10, 6) };
        panel.Children.Add(_btnMode);
        panel.Children.Add(Sep());

        // 颜色点（点击颜色若在橡皮模式自动切回绘制模式）
        var colorButtons = new Button[5];
        Color[] colors =
        {
            Color.FromRgb(90, 156, 248), Color.FromRgb(229, 72, 77), Color.FromRgb(46, 158, 91),
            Color.FromRgb(245, 158, 11), Color.FromRgb(232, 234, 237)
        };
        for (int i = 0; i < colors.Length; i++)
        {
            var idx = i;
            var c = colors[i];
            var b = MakeCircleButton(c, "切换颜色", 14);
            b.Click += (_, _) =>
            {
                _penColor = c;
                if (_tool == AnnoTool.Erase) SetTool(AnnoTool.Pen);
                else ApplyAnnoPen();
                Highlight(colorButtons, b);
                Flash("颜色已切换");
            };
            colorButtons[idx] = b;
            panel.Children.Add(b);
        }
        Highlight(colorButtons, colorButtons[0]); // 默认色高亮

        panel.Children.Add(Sep());
        var sizeButtons = new Button[3];
        int[] sizes = { 3, 5, 9 };
        for (int i = 0; i < sizes.Length; i++)
        {
            var idx = i;
            var s = sizes[i];
            var b = MakeCircleButton(Color.FromRgb(232, 234, 237), $"粗细 {s}", s + 3);
            b.Click += (_, _) =>
            {
                _penSize = s;
                if (_tool == AnnoTool.Erase) SetTool(AnnoTool.Erase);
                else ApplyAnnoPen();
                Highlight(sizeButtons, b);
                Flash("粗细已切换");
            };
            sizeButtons[idx] = b;
            panel.Children.Add(b);
        }
        Highlight(sizeButtons, sizeButtons[1]); // 默认中号

        panel.Children.Add(Sep());
        _btnPen = MakeTextButton("笔", "画笔模式", (_, _) => SetTool(AnnoTool.Pen, "画笔模式"));
        _btnMarker = MakeTextButton("荧光", "荧光笔半透明标记", (_, _) => SetTool(AnnoTool.Marker, "荧光笔模式"));
        _btnErase = MakeTextButton("橡皮", "擦除墨迹", (_, _) => SetTool(AnnoTool.Erase, "橡皮模式"));
        AutomationProperties.SetAutomationId(_btnPen, "btnAnnoPen");
        AutomationProperties.SetAutomationId(_btnMarker, "btnAnnoMarker");
        AutomationProperties.SetAutomationId(_btnErase, "btnAnnoErase");
        _toolButtons = new[] { _btnPen, _btnMarker, _btnErase };
        Highlight(_toolButtons, _btnPen);

        panel.Children.Add(_btnPen);
        panel.Children.Add(_btnMarker);
        panel.Children.Add(_btnErase);

        _btnUndo = MakeGlyphButton("\uE7A7", "撤销 (Ctrl+Z)", (_, _) => Undo());
        _btnRedo = MakeGlyphButton("\uE7A6", "重做 (Ctrl+Y)", (_, _) => Redo());
        var btnClear = MakeGlyphButton("\uE74D", "清空全部墨迹", (_, _) => ClearAll());
        AutomationProperties.SetAutomationId(_btnUndo, "btnAnnoUndo");
        AutomationProperties.SetAutomationId(_btnRedo, "btnAnnoRedo");
        AutomationProperties.SetAutomationId(btnClear, "btnAnnoClear");
        panel.Children.Add(_btnUndo);
        panel.Children.Add(_btnRedo);
        panel.Children.Add(btnClear);

        panel.Children.Add(Sep());
        var btnShot = MakeTextButton("整屏截图", "隐藏工具条并保存整屏（含墨迹）PNG (Ctrl+S)", (_, _) => SaveScreen());
        var btnExit = MakeGlyphButton("\uE8BB", "退出屏幕批注 (Esc)", (_, _) => Exit());
        AutomationProperties.SetAutomationId(btnShot, "btnAnnoShot");
        AutomationProperties.SetAutomationId(btnExit, "btnAnnoExit");
        panel.Children.Add(btnShot);
        panel.Children.Add(btnExit);
        panel.Children.Add(_tbStatus);

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(32, 33, 36)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(47, 49, 54)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = panel
        };
        // 拖拽工具条空白处可自由移动，避免遮挡屏幕内容
        border.MouseLeftButtonDown += (_, _) => { try { _toolbar.DragMove(); } catch { } };
        _toolbar.Content = border;
        UpdateUndoRedoUi();
        _toolbar.Show();
        _toolbar.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            _toolbar.Left = SystemParameters.VirtualScreenLeft +
                            (SystemParameters.VirtualScreenWidth - _toolbar.ActualWidth) / 2;
        });
    }

    private static void Highlight(Button[] buttons, Button selected)
    {
        foreach (var b in buttons)
            b.Background = new SolidColorBrush(ReferenceEquals(b, selected)
                ? Color.FromRgb(74, 78, 85)
                : Color.FromArgb(0, 0, 0, 0));
    }

    private static UIElement Sep() => new Border
    {
        Width = 1,
        Height = 22,
        Background = new SolidColorBrush(Color.FromRgb(60, 64, 67)),
        Margin = new Thickness(7, 0, 7, 0)
    };

    private Button MakeGlyphButton(string glyph, string tooltip, RoutedEventHandler onClick)
    {
        var b = new Button
        {
            Content = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(232, 234, 237)),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 5, 8, 5),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = tooltip
        };
        b.Click += onClick;
        return b;
    }

    private Button MakeTextButton(string text, string tooltip, RoutedEventHandler onClick)
    {
        var b = new Button
        {
            Content = text,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(232, 234, 237)),
            Background = new SolidColorBrush(Color.FromRgb(60, 64, 67)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(2, 0, 0, 0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = tooltip
        };
        b.Click += onClick;
        return b;
    }

    private Button MakeCircleButton(Color fill, string? tooltip, double dotSize)
    {
        return new Button
        {
            Content = new Ellipse { Width = dotSize, Height = dotSize, Fill = new SolidColorBrush(fill) },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 5, 6, 5),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = tooltip ?? ""
        };
    }

    private void Flash(string msg)
    {
        _tbStatus.Text = msg;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    // ---------- 穿透 ----------

    private void TogglePassthrough()
    {
        _passthrough = !_passthrough;
        var ex = GetWindowLong(_hwnd, GwlExStyle);
        SetWindowLong(_hwnd, GwlExStyle,
            _passthrough ? (ex | WsExTransparent | WsExLayered) : ((ex | WsExLayered) & ~WsExTransparent));
        _btnMode.Content = _passthrough ? "绘制" : "穿透";
        _btnMode.Background = new SolidColorBrush(_passthrough
            ? Color.FromRgb(30, 111, 217)
            : Color.FromRgb(60, 64, 67));
        Flash(_passthrough ? "已穿透：可操作下层应用，工具条仍可点" : "已恢复绘制");
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    // ---------- 整屏截图（墨迹已渲染在屏上，直接抓屏即可） ----------

    private async void SaveScreen()
    {
        if (_saving) return;
        _saving = true;
        const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN), vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);

        _toolbar.Hide();
        try
        {
            await Task.Delay(250); // 异步等工具条从 DWM 合成帧消失，不阻塞 UI 消息泵
            using var bmp = new System.Drawing.Bitmap(vw, vh);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(vx, vy, 0, 0, new System.Drawing.Size(vw, vh));
            }
            var file = PngExport.Save(SettingsStore.Load().SaveDir, "JieDraw_Screen",
                stream => bmp.Save(stream, System.Drawing.Imaging.ImageFormat.Png));
            AppLog.Log("screen annotate saved: " + file);
            FlashAfterShow("已保存 " + System.IO.Path.GetFileName(file));
        }
        catch (Exception ex)
        {
            AppLog.Log("screen save failed: " + ex);
            FlashAfterShow("保存失败");
        }
        finally
        {
            _saving = false;
            try { if (IsLoaded) _toolbar.Show(); } catch { }
        }
    }

    private void FlashAfterShow(string msg) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Flash(msg));

    private void Exit()
    {
        CloseToolbar();
        Close();
    }

    private void CloseToolbar()
    {
        try { _toolbar?.Close(); } catch { }
    }
}
