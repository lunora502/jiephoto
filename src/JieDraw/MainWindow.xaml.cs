using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace JieDraw;

/// <summary>
/// 画板主窗口：预创建隐藏驻留，热键 Show/Hide（毫秒级）；
/// InkCanvas 负责墨迹（压感+平滑+内建撤销栈），导出按物理像素渲染。
/// </summary>
public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _statusTimer;
    private IntPtr _hwnd;
    private bool _hotkeyOk;
    private HwndSource? _hookedSource;

    /// <summary>当前绘制模式（橡皮是 EditingMode，不在此列）。</summary>
    private enum DrawMode { Pen, Marker }
    private DrawMode _mode = DrawMode.Pen;

    /// <summary>选择工具：None=非选择；Lasso=套索（内建）；Rect=框选（矩形橡皮筋）；Click=点选（Ctrl 加选）。</summary>
    private enum SelTool { None, Lasso, Rect, Click }
    private SelTool _selTool = SelTool.None;
    private ShapeKind _shapeTool = ShapeKind.None;

    // 框选/点选/图形的鼠标状态
    private bool _marqueeActive;   // 框选橡皮筋拖拽中
    private bool _clickTracking;   // 点选按下跟踪中
    private bool _shapeDrawing;    // 快捷图形拖拽中
    private Point _pressPoint;     // 按下位置（画布 DIP 坐标）
    private string? _lastSavedFile;
    private Brush _canvasBgBrush = Brushes.White;

    private static readonly (string Key, string Label)[] CanvasBgModes =
    {
        ("white", "纯白"), ("grid", "方格"), ("dot", "点阵"), ("dark", "深色黑板")
    };

    /// <summary>色板预设色（2 行 × 9 列网格按行填充的前 17 格，末格为自定义颜色）。
    /// Hex 统一大写，直接与 settings.json 的 PenColor 比对；原有 5 色的值保持不变以兼容旧设置。</summary>
    private static readonly (string Hex, string Name)[] Palette =
    {
        ("#1A1A1A", "墨黑"), ("#6B7280", "深灰"), ("#FFFFFF", "白色"), ("#E5484D", "朱红"),
        ("#F59E0B", "橙"), ("#EAB308", "黄"), ("#92400E", "棕"), ("#EC4899", "粉"), ("#D946EF", "洋红"),
        ("#8B5CF6", "紫"), ("#6366F1", "靛蓝"), ("#3B82F6", "蓝"), ("#1E40AF", "深蓝"),
        ("#38BDF8", "天蓝"), ("#06B6D4", "青"), ("#2E9E5B", "绿"), ("#84CC16", "草绿"),
    };
    private readonly List<RadioButton> _colorRadios = new(); // 预设色块 + 自定义格（同组互斥）

    // 撤销/重做：统一画布快照栈（同时覆盖笔迹 + 粘贴/截图图片的位置与尺寸）。
    // 两项加固：
    // 1) _restoring 防重入：还原快照替换 Strokes/Children 期间触发的事件不再入栈
    // 2) 300ms 静默期合并：橡皮分割一条笔迹会产生一串事件，按"变更前"状态合并为一个撤销单元
    private sealed record ImageEntry(BitmapSource Source, double Left, double Top, double Width, double Height);
    private sealed record CanvasSnapshot(StrokeCollection Strokes, List<ImageEntry> Images);
    private sealed record DraftImageMeta(string File, double Left, double Top, double Width, double Height);

    private readonly Stack<CanvasSnapshot> _undoStack = new();
    private readonly Stack<CanvasSnapshot> _redoStack = new();
    private const int MaxUndoDepth = 500;
    private bool _restoring;
    private bool _draftDirty;
    private CanvasSnapshot? _burstBase;
    private CanvasSnapshot? _transformBase;
    private readonly DispatcherTimer _burstTimer;
    private readonly DispatcherTimer _draftTimer; // 笔迹/图片变更后 2.5s 自动存草稿（防崩溃丢内容）
    /// <summary>上一稳定状态（上次突发提交/还原后的画布快照）＝ 本次突发的"变更前"基线。
    /// 不从事件参数反推（e.Added 实例与集合元素不一致，Remove 会静默失效导致基线错位）。</summary>
    private CanvasSnapshot _lastStable = new(new StrokeCollection(), new List<ImageEntry>());

    public MainWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;

        Icon = IconFactory.WindowIcon;
        RestoreWindowBounds();
        ApplyDrawingAttributes();
        UpdateEraserShape();

        _burstTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _burstTimer.Tick += OnBurstQuiet;

        _draftTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _draftTimer.Tick += (_, _) => { _draftTimer.Stop(); SaveDraft(); };

        // 事件挂接与草稿恢复必须在全部定时器就绪之后：
        // RestoreDraft 的 Add 会触发 StrokesChanged → OnStrokesChanged 用到 _burstTimer
        HookStrokesChanged();
        RestoreDraft();
        Ink.SelectionMoving += (_, _) => CaptureTransformBase();
        Ink.SelectionResizing += (_, _) => CaptureTransformBase();
        Ink.SelectionMoved += (_, _) => CommitTransform();
        Ink.SelectionResized += (_, _) => CommitTransform();

        // 框选/点选：接管 InkCanvas 预览鼠标事件（选择模式下内建套索会抢先）
        Ink.PreviewMouseLeftButtonDown += Ink_PreviewMouseLeftButtonDown;
        Ink.PreviewMouseMove += Ink_PreviewMouseMove;
        Ink.PreviewMouseLeftButtonUp += Ink_PreviewMouseLeftButtonUp;

        // 滚轮（光标在画布上）：循环切换粗细档位，免去来回点工具栏
        PreviewMouseWheel += OnPreviewWheel;
        // 图片文件直接拖放进画布
        PreviewDragOver += OnPreviewDragOver;
        PreviewDrop += OnPreviewDrop;

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _statusTimer.Tick += (_, _) => { StatusText.Text = ""; _statusTimer.Stop(); };

        BuildPalette();
        ApplyCanvasBackground();
        SelectInitialUiState();
        UpdateMaximizeGlyph(); // RestoreWindowBounds 可能已恢复最大化状态
        UpdateUndoRedoUi();
        btnPin.IsChecked = _settings.Topmost;             // 先置初值（在接线前，避免触发一次 ApplyPin）
        btnPin.Checked += (_, _) => ApplyPin();           // 真实点击 / 空格 / UIA Toggle 都会走 IsChecked 变化
        btnPin.Unchecked += (_, _) => ApplyPin();
    }

    // ---------- 撤销 / 重做 ----------

    private void HookStrokesChanged() => Ink.Strokes.StrokesChanged += OnStrokesChanged;

    private List<ImageEntry> SnapshotImages()
    {
        var list = new List<ImageEntry>();
        foreach (var child in Ink.Children.OfType<System.Windows.Controls.Image>())
        {
            if (child.Source is not BitmapSource bs) continue;
            var r = GetElementRect(child);
            if (r.Width > 0 && r.Height > 0)
                list.Add(new ImageEntry(bs, r.Left, r.Top, r.Width, r.Height));
        }
        return list;
    }

    private CanvasSnapshot CaptureSnapshot() => new(Ink.Strokes.Clone(), SnapshotImages());

    private void PushUndoSnapshot(CanvasSnapshot before, string reason)
    {
        AppLog.Log($"undo push {reason} (strokes={before.Strokes.Count}, images={before.Images.Count}) depth={_undoStack.Count + 1}");
        _undoStack.Push(before);
        if (_undoStack.Count > MaxUndoDepth) TrimUndo();
        _redoStack.Clear();
        UpdateUndoRedoUi();
    }

    private void CaptureTransformBase()
    {
        if (_restoring || _transformBase is not null) return;
        CommitBurst();
        _transformBase = CaptureSnapshot();
    }

    private void CommitTransform()
    {
        if (_restoring)
        {
            _transformBase = null;
            return;
        }
        if (_transformBase is not null)
        {
            PushUndoSnapshot(_transformBase, "transform");
            _transformBase = null;
        }
        _lastStable = CaptureSnapshot();
        ScheduleDraftSave();
    }

    private void OnStrokesChanged(object? sender, StrokeCollectionChangedEventArgs e)
    {
        if (e.Added.Count == 0 && e.Removed.Count == 0) return;
        if (_restoring) return;
        ScheduleDraftSave();

        if (_burstBase is null)
            _burstBase = _lastStable; // 本串突发开始前的画布状态
        _burstTimer.Stop();
        _burstTimer.Start(); // 静默 300ms 后整串提交为一个撤销单元
        UpdateUndoRedoUi();
    }

    private void OnBurstQuiet(object? sender, EventArgs e)
    {
        _burstTimer.Stop();
        CommitBurst();
    }

    /// <summary>提交当前事件串（撤销/非墨迹变更前也会调用，保证最新操作可立即撤销）。</summary>
    private void CommitBurst()
    {
        if (_burstBase is null) return;
        PushUndoSnapshot(_burstBase, "burst");
        _burstBase = null;
        _lastStable = CaptureSnapshot(); // 突发结束，刷新稳定态基线
    }

    private void TrimUndo()
    {
        // Stack<T> 按栈顶（最新）→ 栈底（最旧）枚举：保留最新 MaxUndoDepth 条并恢复原序
        var keep = _undoStack.Take(MaxUndoDepth).Reverse().ToList();
        _undoStack.Clear();
        foreach (var s in keep) _undoStack.Push(s);
    }

    /// <summary>同步撤销/重做按钮的视觉可用态与步数提示（保持 IsEnabled=true 避免空栈调用抛异常）。</summary>
    private void UpdateUndoRedoUi()
    {
        int undoSteps = _undoStack.Count + (_burstBase is not null ? 1 : 0);
        int redoSteps = _redoStack.Count;
        btnUndo.Opacity = undoSteps > 0 ? 1.0 : 0.35;
        btnRedo.Opacity = redoSteps > 0 ? 1.0 : 0.35;
        btnUndo.ToolTip = undoSteps > 0 ? $"撤销 (Ctrl+Z) · 可撤 {undoSteps} 步" : "撤销 (Ctrl+Z)";
        btnRedo.ToolTip = redoSteps > 0 ? $"重做 (Ctrl+Y) · 可重做 {redoSteps} 步" : "重做 (Ctrl+Y)";
    }

    /// <summary>仅在选择模式下清除选区：在 Ink/Erase 模式下调用 Ink.Select() 会被 WPF 强制切回 Select 模式。</summary>
    private void ClearSelection()
    {
        if (Ink.EditingMode == InkCanvasEditingMode.Select
            && (Ink.GetSelectedStrokes().Count > 0 || Ink.GetSelectedElements().Count > 0))
        {
            Ink.Select(new StrokeCollection(), Array.Empty<UIElement>());
        }
    }

    private void ApplySnapshot(CanvasSnapshot snapshot)
    {
        _restoring = true;
        try
        {
            ClearSelection();
            var restored = snapshot.Strokes.Clone();       // 深拷贝笔迹，防止后续移动修改栈内副本
            restored.StrokesChanged += OnStrokesChanged;   // 换了集合实例，事件需重挂
            Ink.Strokes = restored;

            Ink.Children.Clear();
            foreach (var entry in snapshot.Images)
                Ink.Children.Add(CreateCanvasImage(entry.Source, entry.Left, entry.Top, entry.Width, entry.Height));

            _lastStable = CaptureSnapshot();               // 还原也是一种稳定态，刷新基线
        }
        finally
        {
            _restoring = false;
        }
    }

    private void Undo() { _transformBase = null; CommitBurst(); DoUndo(); ScheduleDraftSave(); }
    private void Redo() { _transformBase = null; CommitBurst(); DoRedo(); ScheduleDraftSave(); }

    private void ScheduleDraftSave()
    {
        _draftDirty = true;
        _draftTimer.Stop();
        _draftTimer.Start();
    }

    private void DoUndo()
    {
        if (_undoStack.Count == 0) { AppLog.Log("undo: empty stack"); UpdateUndoRedoUi(); return; }
        _redoStack.Push(CaptureSnapshot());
        var snap = _undoStack.Pop();
        AppLog.Log($"undo: apply {snap.Strokes.Count} strokes, {snap.Images.Count} images");
        ApplySnapshot(snap);
        UpdateUndoRedoUi();
    }

    private void DoRedo()
    {
        if (_redoStack.Count == 0) { AppLog.Log("redo: empty stack"); UpdateUndoRedoUi(); return; }
        _undoStack.Push(CaptureSnapshot());
        var snap = _redoStack.Pop();
        AppLog.Log($"redo: apply {snap.Strokes.Count} strokes, {snap.Images.Count} images");
        ApplySnapshot(snap);
        UpdateUndoRedoUi();
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => Undo();

    private void Redo_Click(object sender, RoutedEventArgs e) => Redo();

    /// <summary>热键是否注册成功（供托盘 Balloon 提示）。</summary>
    public bool HotkeyRegistered => _hotkeyOk;

    /// <summary>用户是否配置了热键（空串 = 主动停用，属正常状态非错误）。</summary>
    public bool HotkeyConfigured => !string.IsNullOrEmpty(_settings.Hotkey);

    // ---------- 热键链路 ----------

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var src = PresentationSource.FromVisual(this) as HwndSource;
        if (src is null || ReferenceEquals(src, _hookedSource)) return;

        // 窗口句柄重建（少见）时：摘旧钩子、注销旧热键，再挂新的
        _hookedSource?.RemoveHook(WndProc);
        if (_hotkeyOk && _hwnd != IntPtr.Zero) { try { HotkeyService.Unregister(_hwnd); } catch { } }

        _hookedSource = src;
        _hwnd = src.Handle;
        src.AddHook(WndProc);
        if (HotkeyConfigured)
        {
            _hotkeyOk = HotkeyService.TryRegister(_hwnd, _settings.Hotkey, out var err);
            if (!_hotkeyOk) AppLog.Log(err);
        }
        else
        {
            AppLog.Log("hotkey disabled by settings"); // 主动停用：仅托盘/设置入口可用
        }
        AppLog.Log($"hotkey ready hwnd=0x{_hwnd.ToInt64():X}");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == HotkeyService.WmHotkey && wParam.ToInt32() == HotkeyService.Id)
        {
            handled = true;
            var sw = Stopwatch.StartNew();
            Dispatcher.BeginInvoke(() =>
            {
                ToggleFromHotkey();
                AppLog.Log($"hotkey -> {(IsVisible ? "show" : "hide")} in {sw.ElapsedMilliseconds}ms");
            });
        }
        return IntPtr.Zero;
    }

    /// <summary>热键/托盘入口：显示或隐藏（内容始终保留）。</summary>
    public void ToggleFromHotkey()
    {
        if (IsVisible)
        {
            HideCanvas();
            return;
        }
        ShowCanvas();
    }

    /// <summary>显示画板（热键/托盘/单实例激活共用）：置顶归位 + 抢前台。</summary>
    public void ShowCanvas()
    {
        Show();
        Topmost = _settings.Topmost;
        EnsureTopmostStyle(_settings.Topmost);
        Activate();
        try { HotkeyService.SetForegroundWindow(_hwnd); } catch { }
    }

    public void ShutdownCleanup()
    {
        SaveWindowBounds();
        SaveDraft();
        try { if (_hwnd != IntPtr.Zero) HotkeyService.Unregister(_hwnd); } catch { }
    }

    // ---------- 窗口几何：位置/大小/最大化记忆 ----------

    /// <summary>启动时恢复上次窗口几何；已保存位置至少部分落在当前虚拟屏内才恢复。</summary>
    private void RestoreWindowBounds()
    {
        if (_settings.WinWidth is not double w || _settings.WinHeight is not double h
            || _settings.WinLeft is not double l || _settings.WinTop is not double t)
            return; // 首次运行 → XAML 的 CenterScreen
        if (w < MinWidth || h < MinHeight) return;

        var vsL = SystemParameters.VirtualScreenLeft;
        var vsT = SystemParameters.VirtualScreenTop;
        var vsR = vsL + SystemParameters.VirtualScreenWidth;
        var vsB = vsT + SystemParameters.VirtualScreenHeight;
        // 拔掉显示器后旧坐标可能整体在屏外：要求标题区（上缘 100px 条带）至少在虚拟屏内
        if (l + 60 > vsR || t + 60 > vsB || l + w - 60 < vsL || t >= vsB) return;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = l; Top = t; Width = w; Height = h;
        if (_settings.WinMaximized) WindowState = WindowState.Maximized;
    }

    /// <summary>持久化当前几何；最大化时用 RestoreBounds 记录"还原态"。</summary>
    private void SaveWindowBounds()
    {
        if (WindowState == WindowState.Maximized)
        {
            var rb = RestoreBounds; // 正常态边界（窗口已显示过，必然有效）
            _settings.WinLeft = rb.Left; _settings.WinTop = rb.Top;
            _settings.WinWidth = rb.Width; _settings.WinHeight = rb.Height;
            _settings.WinMaximized = true;
        }
        else
        {
            _settings.WinLeft = Left; _settings.WinTop = Top;
            _settings.WinWidth = Width; _settings.WinHeight = Height;
            _settings.WinMaximized = false;
        }
        SettingsStore.Save(_settings);
    }

    /// <summary>收起画板（保存窗口几何 + 笔迹草稿）。</summary>
    private void HideCanvas()
    {
        Hide();
        SaveWindowBounds();
        SaveDraft();
    }

    // ---------- 草稿持久化 ----------

    private static string DraftPath => Path.Combine(SettingsStore.Dir, "draft.isf");
    private static string DraftImagesMetaPath => Path.Combine(SettingsStore.Dir, "draft-images.json");
    private static string DraftImagesDir => Path.Combine(SettingsStore.Dir, "draft-images");

    /// <summary>收起/退出时把笔迹与画布图片序列化到草稿目录，下次启动自动恢复（"随手记"不断线）。</summary>
    private void SaveDraft()
    {
        if (!_draftDirty) return;
        _draftTimer.Stop();
        try
        {
            Directory.CreateDirectory(SettingsStore.Dir);
            using (var fs = File.Create(DraftPath)) Ink.Strokes.Save(fs);
            SaveDraftImages();
            _draftDirty = false;
        }
        catch (Exception ex)
        {
            AppLog.Log("draft save failed: " + ex.Message);
        }
    }

    private void SaveDraftImages()
    {
        var images = SnapshotImages();
        if (images.Count == 0)
        {
            if (File.Exists(DraftImagesMetaPath)) File.Delete(DraftImagesMetaPath);
            if (Directory.Exists(DraftImagesDir)) Directory.Delete(DraftImagesDir, true);
            return;
        }

        Directory.CreateDirectory(DraftImagesDir);
        var metas = new List<DraftImageMeta>(images.Count);
        var keepFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < images.Count; i++)
        {
            var entry = images[i];
            var fileName = $"img_{i}.png";
            var fullPath = Path.Combine(DraftImagesDir, fileName);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(entry.Source));
            using (var fs = File.Create(fullPath)) enc.Save(fs);
            keepFiles.Add(fileName);
            metas.Add(new DraftImageMeta(fileName, entry.Left, entry.Top, entry.Width, entry.Height));
        }

        foreach (var f in Directory.GetFiles(DraftImagesDir))
        {
            if (!keepFiles.Contains(Path.GetFileName(f)))
                try { File.Delete(f); } catch { }
        }
        File.WriteAllText(DraftImagesMetaPath, JsonSerializer.Serialize(metas));
    }

    private void RestoreDraft()
    {
        _restoring = true;
        try
        {
            int imgCount = 0;
            if (File.Exists(DraftImagesMetaPath))
            {
                var metas = JsonSerializer.Deserialize<List<DraftImageMeta>>(File.ReadAllText(DraftImagesMetaPath));
                if (metas is not null)
                {
                    foreach (var m in metas)
                    {
                        var path = Path.Combine(DraftImagesDir, m.File);
                        if (!File.Exists(path)) continue;
                        var bs = ClipboardImageHelper.TryLoadFromFile(path);
                        if (bs is null) continue;
                        Ink.Children.Add(CreateCanvasImage(bs, m.Left, m.Top, m.Width, m.Height));
                        imgCount++;
                    }
                }
            }

            int strokeCount = 0;
            if (File.Exists(DraftPath))
            {
                using var fs = File.OpenRead(DraftPath);
                var sc = new StrokeCollection(fs);
                if (sc.Count > 0)
                {
                    Ink.Strokes.Add(sc);
                    strokeCount = sc.Count;
                }
            }

            _draftTimer.Stop();
            _draftDirty = false;
            _lastStable = CaptureSnapshot();
            if (strokeCount > 0 || imgCount > 0)
                AppLog.Log($"draft restored: {strokeCount} strokes, {imgCount} images");
        }
        catch (Exception ex)
        {
            AppLog.Log("draft restore failed: " + ex); // 全栈便于定位
        }
        finally
        {
            _restoring = false;
        }
    }

    // ---------- 画笔状态 ----------

    /// <summary>按当前模式（笔/荧光笔）+ 设置的色/粗细生成 DrawingAttributes。</summary>
    private void ApplyDrawingAttributes()
    {
        var color = (Color)ColorConverter.ConvertFromString(_settings.PenColor);
        if (_mode == DrawMode.Marker)
        {
            // 荧光笔：半透明叠加、矩形笔尖、随粗细档位放大、不吃压感
            var size = Math.Max(12.0, _settings.PenSize * 4);
            Ink.DefaultDrawingAttributes = new DrawingAttributes
            {
                Color = color,
                Width = size, Height = size,
                IsHighlighter = true,
                FitToCurve = false,
                IgnorePressure = true,
                StylusTip = StylusTip.Rectangle
            };
        }
        else
        {
            Ink.DefaultDrawingAttributes = new DrawingAttributes
            {
                Color = color,
                Width = _settings.PenSize,
                Height = _settings.PenSize,
                FitToCurve = true,          // 贝塞尔平滑手抖
                IgnorePressure = false,     // 手写笔压感生效
                StylusTip = StylusTip.Ellipse
            };
        }
    }

    private void UpdateEraserShape()
    {
        Ink.EraserShape = new System.Windows.Ink.RectangleStylusShape(
            _settings.PenSize * 6, _settings.PenSize * 6);
    }

    private void SelectInitialUiState()
    {
        SyncColorRadios();

        SyncSizeRadios();

        mPen.IsChecked = true;
        Ink.EditingMode = InkCanvasEditingMode.Ink;
    }

    // ---------- 颜色：色板 + 自定义取色 ----------

    /// <summary>按 Palette 生成色块并插到自定义格之前（自定义格在 XAML 里，须保持为末格）。</summary>
    private void BuildPalette()
    {
        var darkEdge = new SolidColorBrush(Color.FromRgb(0x5F, 0x63, 0x68));
        darkEdge.Freeze();
        for (int i = 0; i < Palette.Length; i++)
        {
            var (hex, name) = Palette[i];
            var color = (Color)ColorConverter.ConvertFromString(hex);
            var fill = new SolidColorBrush(color);
            fill.Freeze();
            var dot = new System.Windows.Shapes.Ellipse { Width = 14, Height = 14, Fill = fill };
            // 近黑色在深色工具栏上看不见，补一圈细描边
            if ((0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255 < 0.08)
                dot.Stroke = darkEdge;
            var rb = new RadioButton
            {
                Style = (Style)FindResource("Swatch"),
                GroupName = "color", // 与粗细档（GroupName=size）分开：同父容器下无 GroupName 的 RadioButton 会被当成一组互斥
                Tag = hex,
                ToolTip = name,
                Content = dot
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(rb, "swatch_" + hex.Substring(1));
            rb.Click += Color_Click;
            PaletteGrid.Children.Insert(i, rb);
        }
        _colorRadios.AddRange(PaletteGrid.Children.OfType<RadioButton>());
    }

    /// <summary>按当前画笔色同步色板选中态；无预设匹配时（手改设置等来源的任意颜色）归入自定义格。</summary>
    private void SyncColorRadios()
    {
        if (Palette.All(p => p.Hex != _settings.PenColor))
            _settings.CustomColor = _settings.PenColor;
        UpdateCustomSwatch();

        foreach (var rb in _colorRadios)
            rb.IsChecked = (string)rb.Tag! == _settings.PenColor;
    }

    /// <summary>自定义格外观：彩虹描边常驻作标识，内部填充当前自定义色（尚未取色时透明）。</summary>
    private void UpdateCustomSwatch()
    {
        var custom = TryParseColor(_settings.CustomColor);
        cCustom.Tag = custom is null ? "" : _settings.CustomColor;
        CustomDot.Fill = custom is null ? Brushes.Transparent : new SolidColorBrush(custom.Value);
        cCustom.ToolTip = custom is null
            ? "自定义颜色…（任意取色）"
            : $"自定义色 {cCustom.Tag}（点击选用；已选中时再点可更换）";
    }

    private static Color? TryParseColor(string? s)
    {
        try { return (Color)ColorConverter.ConvertFromString(s ?? ""); }
        catch { return null; }
    }

    private static System.Drawing.Color ToDrawingColor(Color c) =>
        System.Drawing.Color.FromArgb(c.R, c.G, c.B);

    private void Color_Click(object sender, RoutedEventArgs e) =>
        SetPenColor((string)((FrameworkElement)sender).Tag!);

    /// <summary>设置画笔色：回绘制模式 + 应用 + 持久化（色板与自定义色共用）。</summary>
    private void SetPenColor(string hex)
    {
        _settings.PenColor = hex;
        EnsureInkMode();
        ApplyDrawingAttributes();
        SettingsStore.Save(_settings);
    }

    /// <summary>自定义色格。点击时 RadioButton 已被置为选中，须按"点击前的画笔色"判断走向：
    /// 自定义色尚未设置或已生效 → 打开取色对话框更换；否则直接选用已有的自定义色。</summary>
    private void CustomSwatch_Click(object sender, RoutedEventArgs e)
    {
        bool customActive = !string.IsNullOrEmpty(_settings.CustomColor) && _settings.PenColor == _settings.CustomColor;
        if (!customActive && !string.IsNullOrEmpty(_settings.CustomColor))
        {
            SetPenColor(_settings.CustomColor);
            return;
        }

        if (PickCustomColor() is { } hex)
        {
            _settings.CustomColor = hex;
            SetPenColor(hex);
        }
        SyncColorRadios(); // 取消时把点击造成的选中态还原回当前画笔色
    }

    /// <summary>系统取色对话框（WinForms ColorDialog）。以画板为 owner，保证弹在置顶画板之上；取消返回 null。</summary>
    private string? PickCustomColor()
    {
        using var dlg = new System.Windows.Forms.ColorDialog
        {
            AllowFullOpen = true,
            AnyColor = true,
            SolidColorOnly = true,
            FullOpen = true,
            Color = ToDrawingColor(TryParseColor(_settings.CustomColor)
                    ?? (Color)ColorConverter.ConvertFromString(_settings.PenColor))
        };
        var syncCtx = SynchronizationContext.Current; // WinForms 模态循环可能替换同步上下文，用完还原
        try
        {
            if (dlg.ShowDialog(new Win32Window(_hwnd)) != System.Windows.Forms.DialogResult.OK)
                return null;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(syncCtx);
        }
        var c = dlg.Color;
        return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }

    /// <summary>用 HWND 包装 IWin32Window，给 WinForms 对话框当 owner。</summary>
    private sealed class Win32Window(IntPtr handle) : System.Windows.Forms.IWin32Window
    {
        public IntPtr Handle { get; } = handle;
    }

    // ---------- 工具栏事件 ----------

    private void Size_Click(object sender, RoutedEventArgs e)
    {
        _settings.PenSize = int.Parse((string)((FrameworkElement)sender).Tag!);
        // 橡皮模式下只调整橡皮尺寸，不跳回笔（其余模式更新画笔属性，保持当前编辑模式）
        if (Ink.EditingMode == InkCanvasEditingMode.EraseByPoint)
        {
            UpdateEraserShape();
        }
        else
        {
            ApplyDrawingAttributes();
            UpdateEraserShape();
        }
        SettingsStore.Save(_settings);
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        ApplyMode((string)((FrameworkElement)sender).Tag!);
    }

    /// <summary>切换到指定模式并同步芯片选中态（工具栏点击与 Ctrl+1..0 快捷键共用）。</summary>
    private void ApplyMode(string tag)
    {
        EndMarquee();
        switch (tag)
        {
            case "erase":
                _selTool = SelTool.None;
                _shapeTool = ShapeKind.None;
                Ink.Cursor = null;
                Ink.EditingMode = InkCanvasEditingMode.EraseByPoint;
                mErase.IsChecked = true;
                break;
            case "rect":
                _selTool = SelTool.Rect;
                _shapeTool = ShapeKind.None;
                Ink.Cursor = null;
                Ink.EditingMode = InkCanvasEditingMode.Select; // 选中集仍在：可拖动/调柄
                mRect.IsChecked = true;
                break;
            case "click":
                _selTool = SelTool.Click;
                _shapeTool = ShapeKind.None;
                Ink.Cursor = null;
                Ink.EditingMode = InkCanvasEditingMode.Select;
                mClick.IsChecked = true;
                break;
            case "lasso":
                _selTool = SelTool.Lasso;
                _shapeTool = ShapeKind.None;
                Ink.Cursor = null;
                Ink.EditingMode = InkCanvasEditingMode.Select; // 内建套索圈选
                mLasso.IsChecked = true;
                break;
            case "shape_line":
            case "shape_arrow":
            case "shape_rect":
            case "shape_ellipse":
                _selTool = SelTool.None;
                _shapeTool = tag switch
                {
                    "shape_line" => ShapeKind.Line,
                    "shape_arrow" => ShapeKind.Arrow,
                    "shape_rect" => ShapeKind.Rect,
                    _ => ShapeKind.Ellipse
                };
                ClearSelection();
                Ink.EditingMode = InkCanvasEditingMode.None;
                Ink.Cursor = Cursors.Cross;
                (tag switch
                {
                    "shape_line" => mShapeLine,
                    "shape_arrow" => mShapeArrow,
                    "shape_rect" => mShapeRect,
                    _ => mShapeEllipse
                }).IsChecked = true;
                break;
            default:
                _selTool = SelTool.None;
                _shapeTool = ShapeKind.None;
                Ink.Cursor = null;
                _mode = tag == "marker" ? DrawMode.Marker : DrawMode.Pen;
                Ink.EditingMode = InkCanvasEditingMode.Ink;
                (_mode == DrawMode.Marker ? mMarker : mPen).IsChecked = true;
                ApplyDrawingAttributes();
                break;
        }
    }

    // ---------- 框选 / 点选 / 快捷几何图形 ----------

    private void Ink_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_shapeTool != ShapeKind.None)
        {
            e.Handled = true;
            _pressPoint = e.GetPosition(Ink);
            _shapeDrawing = true;
            Ink.CaptureMouse();
            UpdateShapePreview(_pressPoint, _pressPoint);
            ShapePreviewPath.Visibility = Visibility.Visible;
            return;
        }

        if (_selTool != SelTool.Rect && _selTool != SelTool.Click) return;
        var p = e.GetPosition(Ink);

        // 点在既有选区/控制柄上：放行给内建逻辑（拖动、缩放选择）
        if (Ink.HitTestSelection(p) != InkCanvasSelectionHitResult.None) return;

        // 其余按下全部接管（阻断内建套索），框选拖橡皮筋 / 点选等抬起定夺
        e.Handled = true;
        _pressPoint = p;
        Ink.CaptureMouse();
        if (_selTool == SelTool.Rect)
        {
            _marqueeActive = true;
            UpdateMarquee(p, p);
            MarqueeRect.Visibility = Visibility.Visible;
        }
        else
        {
            _clickTracking = true;
        }
    }

    private void Ink_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_shapeDrawing)
        {
            UpdateShapePreview(_pressPoint, e.GetPosition(Ink));
            return;
        }
        if (!_marqueeActive) return;
        UpdateMarquee(_pressPoint, e.GetPosition(Ink));
    }

    private void Ink_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_shapeDrawing)
        {
            _shapeDrawing = false;
            Ink.ReleaseMouseCapture();
            ShapePreviewPath.Visibility = Visibility.Collapsed;
            ShapePreviewPath.Data = null;

            var p = e.GetPosition(Ink);
            var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            var color = TryParseColor(_settings.PenColor) ?? Color.FromRgb(0x1A, 0x1A, 0x1A);
            var stroke = ShapeStrokeBuilder.BuildStroke(_shapeTool, _pressPoint, p, color, _settings.PenSize, shift);
            if (stroke is not null)
            {
                CommitBurst();
                var before = CaptureSnapshot();
                _restoring = true;
                try { Ink.Strokes.Add(stroke); }
                finally { _restoring = false; }
                PushUndoSnapshot(before, "shape-" + _shapeTool.ToString().ToLowerInvariant());
                _lastStable = CaptureSnapshot();
                ScheduleDraftSave();
            }
            return;
        }

        if (_marqueeActive)
        {
            _marqueeActive = false;
            Ink.ReleaseMouseCapture();
            var p = e.GetPosition(Ink);
            MarqueeRect.Visibility = Visibility.Collapsed;

            var rect = new Rect(_pressPoint, p);
            var hitStrokes = new StrokeCollection();
            foreach (var s in Ink.Strokes)
                if (s.GetBounds().IntersectsWith(rect)) hitStrokes.Add(s);
            var hitElements = new List<UIElement>();
            foreach (var img in Ink.Children.OfType<System.Windows.Controls.Image>())
                if (GetElementRect(img).IntersectsWith(rect)) hitElements.Add(img);
            Ink.Select(hitStrokes, hitElements);
            int total = hitStrokes.Count + hitElements.Count;
            Flash(total > 0 ? $"已框选 {total} 项（可拖动/缩放）" : "未选中内容");
        }
        else if (_clickTracking)
        {
            _clickTracking = false;
            Ink.ReleaseMouseCapture();
            var p = e.GetPosition(Ink);

            var clickedStrokes = new StrokeCollection();
            foreach (var s in Ink.Strokes)
                if (IsPointNearStroke(p, s)) clickedStrokes.Add(s);

            UIElement? clickedElement = null;
            if (clickedStrokes.Count == 0)
            {
                // 笔迹位于图片上方，未点中笔迹时倒序命中顶层图片
                foreach (var img in Ink.Children.OfType<System.Windows.Controls.Image>().Reverse())
                {
                    if (GetElementRect(img).Contains(p))
                    {
                        clickedElement = img;
                        break;
                    }
                }
            }

            if (clickedStrokes.Count == 0 && clickedElement is null)
            {
                Ink.Select(new StrokeCollection(), Array.Empty<UIElement>()); // 点空白 → 清除选择
                return;
            }

            bool additive = Keyboard.Modifiers is ModifierKeys.Control or ModifierKeys.Shift;
            if (additive)
            {
                // Ctrl/Shift+点击：在既有选择中加选/减选。
                // 注意必须用 Ink.Strokes 的原实例——Clone 出来的实例 Ink.Select() 按引用匹配不上
                var curStrokes = new StrokeCollection();
                foreach (var s in Ink.GetSelectedStrokes()) curStrokes.Add(s);
                foreach (var s in clickedStrokes)
                {
                    if (curStrokes.IndexOf(s) >= 0) curStrokes.Remove(s); else curStrokes.Add(s);
                }

                var curElements = new List<UIElement>(Ink.GetSelectedElements());
                if (clickedElement is not null)
                {
                    if (curElements.Contains(clickedElement)) curElements.Remove(clickedElement);
                    else curElements.Add(clickedElement);
                }

                Ink.Select(curStrokes, curElements);
                Flash($"已选中 {curStrokes.Count + curElements.Count} 项");
            }
            else
            {
                var els = clickedElement is not null ? new[] { clickedElement } : Array.Empty<UIElement>();
                Ink.Select(clickedStrokes, els);
                Flash(clickedElement is not null
                    ? "已选中图片（可拖动/缩放，Del 删除）"
                    : "已选中 1 项（Ctrl+点击加选）");
            }
        }
    }

    /// <summary>滚轮循环切换粗细档位（细 2 → 中 4 → 粗 8）。</summary>
    private void OnPreviewWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Ink.IsMouseOver) return;
        int[] sizes = { 2, 4, 8 };
        int idx = Array.IndexOf(sizes, _settings.PenSize);
        if (idx < 0) idx = 1;
        int next = Math.Clamp(idx + (e.Delta > 0 ? 1 : -1), 0, sizes.Length - 1);
        e.Handled = true;
        if (next == idx) return;

        _settings.PenSize = sizes[next];
        if (Ink.EditingMode == InkCanvasEditingMode.EraseByPoint)
            UpdateEraserShape(); // 橡皮模式只改橡皮尺寸（同 Size_Click 逻辑）
        else
            ApplyDrawingAttributes();
        UpdateEraserShape();
        SyncSizeRadios();
        SettingsStore.Save(_settings);
        Flash($"粗细 {_settings.PenSize}（滚轮）");
    }

    private void SyncSizeRadios()
    {
        foreach (var rb in new[] { s1, s2, s3 })
            rb.IsChecked = (string)rb.Tag! == _settings.PenSize.ToString();
    }

    /// <summary>点选命中判定：点到笔迹任一线段的最短距离 ≤6 DIP 即命中（兼顾直线/矩形边与快速手绘）。
    /// 内建 HitTest(Point) 容差是亚像素级，鼠标点细线几乎必 miss，不可用。</summary>
    private static bool IsPointNearStroke(Point p, System.Windows.Ink.Stroke s)
    {
        var pts = s.StylusPoints;
        if (pts.Count == 0) return false;
        if (pts.Count == 1)
        {
            var dx = pts[0].X - p.X; var dy = pts[0].Y - p.Y;
            return dx * dx + dy * dy <= 36;
        }
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = new Point(pts[i].X, pts[i].Y);
            var b = new Point(pts[i + 1].X, pts[i + 1].Y);
            if (ShapeStrokeBuilder.DistanceToSegmentSquared(p, a, b) <= 36) return true; // 6^2
        }
        return false;
    }

    private void UpdateShapePreview(Point start, Point current)
    {
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var color = TryParseColor(_settings.PenColor) ?? Color.FromRgb(0x1A, 0x1A, 0x1A);
        ShapePreviewPath.Stroke = new SolidColorBrush(color);
        ShapePreviewPath.StrokeThickness = _settings.PenSize;
        ShapePreviewPath.Data = ShapeStrokeBuilder.BuildPreviewGeometry(_shapeTool, start, current, _settings.PenSize, shift);
    }

    private void UpdateMarquee(Point a, Point b)
    {
        var r = new Rect(a, b);
        MarqueeRect.Margin = new Thickness(r.X, r.Y, 0, 0);
        MarqueeRect.Width = Math.Max(1, r.Width);
        MarqueeRect.Height = Math.Max(1, r.Height);
    }

    private void EndMarquee()
    {
        _marqueeActive = false;
        _clickTracking = false;
        _shapeDrawing = false;
        MarqueeRect.Visibility = Visibility.Collapsed;
        ShapePreviewPath.Visibility = Visibility.Collapsed;
        ShapePreviewPath.Data = null;
        if (Ink.IsMouseCaptured) Ink.ReleaseMouseCapture();
    }

    /// <summary>回到对应的绘制模式（保持当前笔种或图形模式，退出选择/橡皮避免拦截画笔输入）。</summary>
    private void EnsureInkMode()
    {
        EndMarquee();
        _selTool = SelTool.None;
        if (_shapeTool != ShapeKind.None) return; // 图形模式下改色只更新线条色，不跳回手绘笔
        Ink.Cursor = null;
        if (Ink.EditingMode == InkCanvasEditingMode.Ink) return;
        (_mode == DrawMode.Marker ? mMarker : mPen).IsChecked = true;
        Ink.EditingMode = InkCanvasEditingMode.Ink;
        ApplyDrawingAttributes();
    }

    // ---------- 画布底纹（纯白 / 方格 / 点阵 / 深色黑板） ----------

    private void CycleBg_Click(object sender, RoutedEventArgs e)
    {
        int idx = Array.FindIndex(CanvasBgModes, m => string.Equals(m.Key, _settings.CanvasBackground, StringComparison.OrdinalIgnoreCase));
        idx = (idx + 1) % CanvasBgModes.Length;
        var next = CanvasBgModes[idx];
        _settings.CanvasBackground = next.Key;
        ApplyCanvasBackground();
        SettingsStore.Save(_settings);

        if (next.Key == "dark" && string.Equals(_settings.PenColor, "#1A1A1A", StringComparison.OrdinalIgnoreCase))
            Flash($"画布底纹：{next.Label}（提示：可切换浅色画笔更清晰）");
        else
            Flash($"画布底纹：{next.Label}");
    }

    private void ApplyCanvasBackground()
    {
        var key = (_settings.CanvasBackground ?? "white").ToLowerInvariant();
        var mode = CanvasBgModes.FirstOrDefault(m => m.Key == key);
        if (string.IsNullOrEmpty(mode.Key))
        {
            key = "white";
            mode = CanvasBgModes[0];
        }
        _canvasBgBrush = BuildCanvasBackgroundBrush(key);
        Ink.Background = _canvasBgBrush;
        btnBg.ToolTip = $"画布底纹：{mode.Label}（点击循环切换：白底 / 方格 / 点阵 / 深色黑板）";
    }

    private static Brush BuildCanvasBackgroundBrush(string key)
    {
        switch (key)
        {
            case "grid":
            {
                const double step = 24;
                var group = new DrawingGroup();
                group.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, step, step))));
                var pen = new Pen(new SolidColorBrush(Color.FromRgb(0xD4, 0xD9, 0xE0)), 1);
                pen.Freeze();
                var lines = new GeometryGroup();
                lines.Children.Add(new LineGeometry(new Point(0, step - 0.5), new Point(step, step - 0.5)));
                lines.Children.Add(new LineGeometry(new Point(step - 0.5, 0), new Point(step - 0.5, step)));
                group.Children.Add(new GeometryDrawing(null, pen, lines));
                var db = new DrawingBrush(group)
                {
                    TileMode = TileMode.Tile,
                    Viewbox = new Rect(0, 0, step, step),
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewport = new Rect(0, 0, step, step),
                    ViewportUnits = BrushMappingMode.Absolute
                };
                db.Freeze();
                return db;
            }
            case "dot":
            {
                const double step = 20;
                var group = new DrawingGroup();
                group.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, step, step))));
                var dotBrush = new SolidColorBrush(Color.FromRgb(0xB4, 0xBC, 0xC8));
                dotBrush.Freeze();
                group.Children.Add(new GeometryDrawing(dotBrush, null, new EllipseGeometry(new Point(step / 2, step / 2), 1.3, 1.3)));
                var db = new DrawingBrush(group)
                {
                    TileMode = TileMode.Tile,
                    Viewbox = new Rect(0, 0, step, step),
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewport = new Rect(0, 0, step, step),
                    ViewportUnits = BrushMappingMode.Absolute
                };
                db.Freeze();
                return db;
            }
            case "dark":
            {
                var b = new SolidColorBrush(Color.FromRgb(0x1E, 0x1F, 0x22));
                b.Freeze();
                return b;
            }
            default:
                return Brushes.White;
        }
    }

    // ---------- 文件拖放进画布 ----------

    private void OnPreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] files
            && files.Any(ClipboardImageHelper.IsSupportedImageFile))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnPreviewDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)
            || e.Data.GetData(DataFormats.FileDrop) is not string[] files)
            return;

        var loaded = new List<BitmapSource>();
        foreach (var path in files)
        {
            if (!ClipboardImageHelper.IsSupportedImageFile(path)) continue;
            var bs = ClipboardImageHelper.TryLoadFromFile(path);
            if (bs is not null) loaded.Add(bs);
        }

        if (loaded.Count == 0) return;
        e.Handled = true;
        var msg = loaded.Count == 1
            ? "已拖入图片，可直接手绘；选择工具可拖动/缩放"
            : $"已拖入 {loaded.Count} 张图片，可直接手绘；选择工具可拖动/缩放";
        AddImagesToCanvas(loaded, "drop", msg);
    }

    /// <summary>分级清空：有笔迹时先清笔迹留底图，再点一次清图片（两步均可 Ctrl+Z 撤销）。</summary>
    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        CommitBurst();
        var hasStrokes = Ink.Strokes.Count > 0;
        var hasImages = Ink.Children.OfType<System.Windows.Controls.Image>().Any();
        if (!hasStrokes && !hasImages) return;

        var before = CaptureSnapshot();
        _restoring = true;
        try
        {
            ClearSelection();
            if (hasStrokes)
                Ink.Strokes.Clear();
            else
                Ink.Children.Clear();
        }
        finally
        {
            _restoring = false;
        }

        PushUndoSnapshot(before, hasStrokes ? "clear-strokes" : "clear-images");
        _lastStable = CaptureSnapshot();
        ScheduleDraftSave();
        Flash(hasStrokes
            ? (hasImages ? "已清空笔迹（再点一次清空图片，Ctrl+Z 撤销）" : "已清空")
            : "已清空图片（Ctrl+Z 撤销）");
    }

    private void Hide_Click(object sender, RoutedEventArgs e) => HideCanvas();

    private void Close_Click(object sender, RoutedEventArgs e) =>
        System.Windows.Application.Current.Shutdown(); // 收起=保留内容常驻；✕=退出应用

    // ---------- 最大化 / 全屏 ----------

    /// <summary>最大化/还原切换（WindowChrome 让无边框窗口最大化时正确避开任务栏）。</summary>
    private void ToggleFullscreen()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateMaximizeGlyph();
    }

    /// <summary>随窗口状态切换浏览器式图标：□ 最大化 / ❐ 还原。</summary>
    private void UpdateMaximizeGlyph()
    {
        btnMaximize.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    /// <summary>屏幕批注：全屏透明覆盖，直接在屏幕上画（Epic Pen 式）。Esc/✕ 退出。</summary>
    private void Annotate_Click(object sender, RoutedEventArgs e)
    {
        HideCanvas(); // 画板先收起，避免与覆盖层抢焦点
        AnnotateWindow.ShowOrActivate();
    }

    // ---------- 置顶开关 ----------

    private void ApplyPin()
    {
        _settings.Topmost = btnPin.IsChecked == true;
        Topmost = _settings.Topmost;
        EnsureTopmostStyle(_settings.Topmost); // WPF Topmost=false 实测可能残留 WS_EX_TOPMOST 位，显式归位
        SettingsStore.Save(_settings);
        Flash(_settings.Topmost ? "画板已置顶" : "画板已取消置顶（不再遮挡其他窗口）");
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    /// <summary>显式把窗口放进/移出置顶层（-1 TOPMOST / -2 NOTOPMOST），不改位置大小不抢焦点。</summary>
    private void EnsureTopmostStyle(bool topmost)
    {
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;
        try { SetWindowPos(_hwnd, (IntPtr)(topmost ? -1 : -2), 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE); }
        catch { }
    }

    // ---------- 截图联动 ----------

    /// <summary>隐藏画板 → 全屏遮罩拖框截屏 → 底图放进画布，直接用墨迹标注。</summary>
    private void Screenshot_Click(object sender, RoutedEventArgs e)
    {
        HideCanvas(); // 自己先出镜
        var overlay = new ScreenshotOverlayWindow();
        overlay.ShowDialog();
        var bmp = overlay.Captured;
        AppLog.Log($"screenshot: dialog done, captured={(bmp is null ? "null" : bmp.Width + "x" + bmp.Height)}");
        if (bmp is null) { Flash("已取消截图"); ShowCanvasAfterOverlay(); return; }
        AddScreenshotToCanvas(bmp);
        ShowCanvasAfterOverlay();
    }

    private void ShowCanvasAfterOverlay()
    {
        if (!IsVisible)
        {
            Show();
            Topmost = _settings.Topmost;
            Activate();
            try { HotkeyService.SetForegroundWindow(_hwnd); } catch { }
        }
    }

    /// <summary>创建按 InkCanvas 坐标定位的图片子元素（InkCanvas 原生支持选择/拖动/8向缩放）。</summary>
    private static System.Windows.Controls.Image CreateCanvasImage(
        BitmapSource bs, double left, double top, double width, double height)
    {
        var img = new System.Windows.Controls.Image
        {
            Source = bs,
            Width = width,
            Height = height,
            Stretch = Stretch.Fill
        };
        InkCanvas.SetLeft(img, left);
        InkCanvas.SetTop(img, top);
        return img;
    }

    /// <summary>统一读取图片子元素在 InkCanvas 中的 DIP 矩形（用于导出、框选、点选、快照）。</summary>
    private static Rect GetElementRect(System.Windows.Controls.Image img)
    {
        var left = InkCanvas.GetLeft(img);
        if (double.IsNaN(left)) left = 0;
        var top = InkCanvas.GetTop(img);
        if (double.IsNaN(top)) top = 0;
        var width = !double.IsNaN(img.Width) && img.Width > 0 ? img.Width : img.ActualWidth;
        var height = !double.IsNaN(img.Height) && img.Height > 0 ? img.Height : img.ActualHeight;
        return new Rect(left, top, Math.Max(0, width), Math.Max(0, height));
    }

    /// <summary>将一张或多张图片按比例缩放放入画布中央，纳入撤销栈并切回画笔直接手绘。</summary>
    private void AddImagesToCanvas(IReadOnlyList<BitmapSource> bitmaps, string logTag, string flashMsg)
    {
        if (bitmaps.Count == 0) return;

        CommitBurst();
        var before = CaptureSnapshot();
        var canvasW = Ink.ActualWidth > 1 ? Ink.ActualWidth : Math.Max(1, Width);
        var canvasH = Ink.ActualHeight > 1 ? Ink.ActualHeight : Math.Max(1, Height - 80);

        foreach (var bs in bitmaps)
        {
            var rawW = bs.PixelWidth > 0 ? (double)bs.PixelWidth : bs.Width;
            var rawH = bs.PixelHeight > 0 ? (double)bs.PixelHeight : bs.Height;
            if (rawW < 5 || rawH < 5) continue;

            var scale = Math.Min(canvasW / rawW, canvasH / rawH);
            if (scale > 1) scale = 1;
            var w = Math.Max(1, rawW * scale);
            var h = Math.Max(1, rawH * scale);
            var left = Math.Max(0, (canvasW - w) / 2);
            var top = Math.Max(0, (canvasH - h) / 2);

            // 连续粘贴多张图片时错开位置，避免完全重叠
            for (int step = 0; step < 8; step++)
            {
                bool overlaps = false;
                foreach (var existing in Ink.Children.OfType<System.Windows.Controls.Image>())
                {
                    var er = GetElementRect(existing);
                    if (Math.Abs(er.Left - left) < 6 && Math.Abs(er.Top - top) < 6)
                    {
                        overlaps = true;
                        break;
                    }
                }
                if (!overlaps) break;
                left = Math.Min(Math.Max(0, canvasW - w), left + 24);
                top = Math.Min(Math.Max(0, canvasH - h), top + 24);
            }

            Ink.Children.Add(CreateCanvasImage(bs, left, top, w, h));
            AppLog.Log($"{logTag}: image on canvas {w:F0}x{h:F0} at {left:F0},{top:F0}");
        }

        PushUndoSnapshot(before, logTag);
        _lastStable = CaptureSnapshot();
        ScheduleDraftSave();
        ClearSelection();
        EnsureInkMode();
        Flash(flashMsg);
    }

    /// <summary>截图按比例缩放放入画布中央（InkCanvas 子元素在墨迹下层，标注覆盖其上）。</summary>
    private void AddScreenshotToCanvas(System.Drawing.Bitmap bmp)
    {
        var bs = ClipboardImageHelper.FromDrawingBitmap(bmp);
        AddImagesToCanvas(new[] { bs }, "screenshot", "截图已放入画布，可直接手绘；选择工具可拖动/缩放");
    }

    // ---------- 设置 ----------

    /// <summary>打开设置窗口（工具栏 ⚙ 与托盘菜单共用入口）。</summary>
    public void OpenSettingsUi()
    {
        AppLog.Log("settings: opening");
        var win = new SettingsWindow(_settings) { Owner = this };
        var result = win.ShowDialog();
        if (result != true) return;

        bool changed = false;
        if (win.NewHotkey != _settings.Hotkey)
        {
            ApplyHotkey(win.NewHotkey); // ApplyHotkey 内部保存设置
        }
        if (win.AutoStartNew != AutoStartHelper.IsEnabled())
        {
            AutoStartHelper.Set(win.AutoStartNew);
            changed = true;
        }
        if (win.SaveDirNew != _settings.SaveDir)
        {
            _settings.SaveDir = win.SaveDirNew;
            changed = true;
        }
        if (win.TransparentNew != _settings.TransparentExport)
        {
            _settings.TransparentExport = win.TransparentNew;
            changed = true;
        }
        if (win.WakeNew != _settings.WakeHotkey)
        {
            _settings.WakeHotkey = win.WakeNew;
            if (win.WakeNew) WakeShortcutHelper.Ensure(_settings.Hotkey);
            else WakeShortcutHelper.Remove();
            changed = true;
        }
        if (changed)
        {
            SettingsStore.Save(_settings);
            Flash("设置已更新");
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettingsUi();

    /// <summary>换绑全局热键：空串=停用；否则先注销旧的再注册新的，失败自动回滚旧热键。</summary>
    private void ApplyHotkey(string spec)
    {
        HotkeyService.Unregister(_hwnd);
        _hotkeyOk = false;

        if (string.IsNullOrEmpty(spec))
        {
            _settings.Hotkey = "";
            SettingsStore.Save(_settings);
            (System.Windows.Application.Current as App)?.RefreshTrayText("");
            Flash("已停用全局热键（托盘双击仍可唤起）");
            AppLog.Log("hotkey disabled");
            return;
        }

        if (HotkeyService.TryRegister(_hwnd, spec, out var err))
        {
            _settings.Hotkey = spec;
            SettingsStore.Save(_settings);
            (System.Windows.Application.Current as App)?.RefreshTrayText(spec);
            if (_settings.WakeHotkey)
                WakeShortcutHelper.Ensure(spec); // 应用热键若为 Ctrl+Alt+X，唤醒快捷键同步为同组合
            Flash("热键已更新为 " + spec);
            AppLog.Log("hotkey changed to " + spec);
            return;
        }

        // 新热键被占用：回滚旧热键，保持可用
        if (HotkeyService.TryRegister(_hwnd, _settings.Hotkey, out var rollbackErr))
            _hotkeyOk = true;
        AppLog.Log($"{err}; rollback: {(_hotkeyOk ? "ok" : rollbackErr)}");
        Flash("注册失败（被占用？），已保留 " + _settings.Hotkey);
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => DoCopy();

    private void Paste_Click(object sender, RoutedEventArgs e) => PasteFromClipboard();

    /// <summary>复制：仅选中笔迹=矢量 ISF；仅选中单张图片=该图位图；其余/无选中=整画布 PNG。</summary>
    private void DoCopy()
    {
        var selStrokes = Ink.GetSelectedStrokes();
        var selElements = Ink.GetSelectedElements();
        if (selStrokes.Count > 0 && selElements.Count == 0)
        {
            try
            {
                Ink.CopySelection();
                Flash("已复制选中的笔迹");
                return;
            }
            catch (Exception ex)
            {
                AppLog.Log("copy strokes failed: " + ex);
            }
        }
        else if (selStrokes.Count == 0 && selElements.Count == 1
                 && selElements[0] is System.Windows.Controls.Image img
                 && img.Source is BitmapSource bs)
        {
            CopyBitmapToClipboard(bs, "已复制选中的图片");
            return;
        }
        CopyToClipboard(); // 无选中或混合选中 → 整画布 PNG
    }

    private bool _pasteBusy;

    /// <summary>粘贴：精确识别 ISF 笔迹回画布可拖动；否则解析剪贴板图片（PNG 流/位图/文件）入画布并切回画笔直接手绘。</summary>
    private async void PasteFromClipboard()
    {
        if (_pasteBusy) return;
        _pasteBusy = true;
        try
        {
            // 精确检查 ISF 格式，防止浏览器/聊天软件复制图片时附带的文本/XAML 被 Ink.CanPaste() 截胡
            if (ClipboardImageHelper.ContainsInkSerializedFormat() && Ink.CanPaste())
            {
                CommitBurst();
                var before = new HashSet<System.Windows.Ink.Stroke>(Ink.Strokes);
                Ink.Paste(new Point(
                    Math.Max(0, Ink.ActualWidth / 2 - 120),
                    Math.Max(0, Ink.ActualHeight / 2 - 90)));
                var added = Ink.Strokes.Where(s => !before.Contains(s)).ToList();
                if (added.Count > 0)
                {
                    Ink.Select(new StrokeCollection(added));
                    Ink.EditingMode = InkCanvasEditingMode.Select;
                    _selTool = SelTool.Lasso; // 粘贴后自然进入选择态，可拖动
                    mLasso.IsChecked = true;
                }
                Flash("已粘贴，可拖动到合适位置（Ctrl+Z 撤销）");
                return;
            }

            // 多源图片粘贴（原生 PNG 流 / 系统位图 / 复制的图片文件）
            var read = await ClipboardImageHelper.TryGetImagesAsync();
            if (read.Images.Count > 0)
            {
                var msg = read.Images.Count == 1
                    ? "已粘贴图片，可直接手绘；选择工具可拖动/缩放"
                    : $"已粘贴 {read.Images.Count} 张图片，可直接手绘；选择工具可拖动/缩放";
                AddImagesToCanvas(read.Images, "paste", msg);
                return;
            }

            Flash(read.ClipboardBusy ? "剪贴板正被占用，请稍后重试" : "剪贴板没有可粘贴的图片或笔迹");
        }
        catch (Exception ex)
        {
            AppLog.Log("paste failed: " + ex);
            Flash("粘贴失败");
        }
        finally
        {
            _pasteBusy = false;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => SavePng();

    private void ToolBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 按钮自身吃掉按下事件，能走到这里的一定是工具栏空白处
        if (e.ClickCount == 2)
        {
            ToggleFullscreen(); // 双击工具栏 = 全屏/还原（标准窗口习惯）
            return;
        }
        try { DragMove(); } catch { }
    }

    // ---------- 窗口级快捷键 ----------

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Escape)
        {
            if (_shapeDrawing || _marqueeActive)
                EndMarquee(); // 拖拽中按 Esc 只取消本次框选/图形，不收起画板
            else
                HideCanvas();
            e.Handled = true;
        }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SavePng();
            e.Handled = true;
        }
        else if (e.Key == Key.O && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            OpenSaveFolder();
            e.Handled = true;
        }
        else if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control
                 && Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Shift))
        {
            Undo();
            e.Handled = true;
        }
        else if (e.Key == Key.Y && Keyboard.Modifiers == ModifierKeys.Control
             || e.Key == Key.Z && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            Redo();
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            DoCopy();
            e.Handled = true;
        }
        else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
        {
            PasteFromClipboard();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete
                 && (Ink.GetSelectedStrokes().Count > 0 || Ink.GetSelectedElements().Count > 0))
        {
            CommitBurst();
            var before = CaptureSnapshot();
            var selStrokes = Ink.GetSelectedStrokes().ToList();
            var selElements = Ink.GetSelectedElements().ToList();
            int count = selStrokes.Count + selElements.Count;

            _restoring = true;
            try
            {
                ClearSelection();
                foreach (var s in selStrokes) Ink.Strokes.Remove(s);
                foreach (var el in selElements) Ink.Children.Remove(el);
            }
            finally
            {
                _restoring = false;
            }

            PushUndoSnapshot(before, "delete");
            _lastStable = CaptureSnapshot();
            ScheduleDraftSave();
            Flash($"已删除 {count} 项（Ctrl+Z 撤销）");
            e.Handled = true;
        }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
        {
            var elements = Ink.Children.OfType<UIElement>().ToList();
            Ink.Select(Ink.Strokes, elements);
            int total = Ink.Strokes.Count + elements.Count;
            if (total > 0 && Ink.EditingMode != InkCanvasEditingMode.Select)
                ApplyMode("lasso"); // 非选择模式 → 切到套索呈现选区
            Flash($"已全选 {total} 项（Del 删除）");
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            // Ctrl+1..6：笔/荧光笔/橡皮/框选/点选/套索；Ctrl+7/8/9/0：直线/箭头/矩形/椭圆
            switch (e.Key)
            {
                case Key.D1 or Key.NumPad1: ApplyMode("ink"); e.Handled = true; break;
                case Key.D2 or Key.NumPad2: ApplyMode("marker"); e.Handled = true; break;
                case Key.D3 or Key.NumPad3: ApplyMode("erase"); e.Handled = true; break;
                case Key.D4 or Key.NumPad4: ApplyMode("rect"); e.Handled = true; break;
                case Key.D5 or Key.NumPad5: ApplyMode("click"); e.Handled = true; break;
                case Key.D6 or Key.NumPad6: ApplyMode("lasso"); e.Handled = true; break;
                case Key.D7 or Key.NumPad7: ApplyMode("shape_line"); e.Handled = true; break;
                case Key.D8 or Key.NumPad8: ApplyMode("shape_arrow"); e.Handled = true; break;
                case Key.D9 or Key.NumPad9: ApplyMode("shape_rect"); e.Handled = true; break;
                case Key.D0 or Key.NumPad0: ApplyMode("shape_ellipse"); e.Handled = true; break;
            }
        }
    }

    // ---------- 导出 ----------

    /// <summary>按物理像素渲染画布（高 DPI 下导出依然清晰）。</summary>
    private RenderTargetBitmap? RenderCanvas()
    {
        if (Ink.ActualWidth < 1 || Ink.ActualHeight < 1) return null;
        var m = PresentationSource.FromVisual(this)!.CompositionTarget!.TransformToDevice;
        var rtb = new RenderTargetBitmap(
            (int)Math.Ceiling(Ink.ActualWidth * m.M11),
            (int)Math.Ceiling(Ink.ActualHeight * m.M22),
            96 * m.M11, 96 * m.M22, PixelFormats.Pbgra32);
        // 直接 Render(Ink)/VisualBrush 会把选择框（adorner 层）也渲染进导出图，
        // 因此逐项绘制：底色（可选透明）+ 截图子元素 + 笔迹，只含内容不含装饰
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            if (!_settings.TransparentExport)
                dc.DrawRectangle(_canvasBgBrush, null,
                    new Rect(0, 0, Ink.ActualWidth, Ink.ActualHeight));
            foreach (var child in Ink.Children.OfType<System.Windows.Controls.Image>())
            {
                if (child.Source is BitmapSource bs)
                {
                    var rect = GetElementRect(child);
                    if (rect.Width > 0 && rect.Height > 0)
                        dc.DrawImage(bs, rect);
                }
            }
            foreach (var s in Ink.Strokes)
                s.Draw(dc, s.DrawingAttributes);
        }
        rtb.Render(dv);
        return rtb;
    }

    private void SavePng()
    {
        try
        {
            var rtb = RenderCanvas();
            if (rtb is null) { Flash("画布尚未就绪"); return; }

            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            var file = PngExport.Save(_settings.SaveDir, "JieDraw", enc.Save);
            _lastSavedFile = file;

            Flash("已保存 " + file);
            AppLog.Log("saved " + file);
        }
        catch (Exception ex)
        {
            AppLog.Log("save failed: " + ex);
            Flash("保存失败");
        }
    }

    /// <summary>打开当前保存目录（若刚保存过图片，直接在资源管理器中选中该文件）。</summary>
    public void OpenSaveFolder()
    {
        try
        {
            var dir = string.IsNullOrWhiteSpace(_settings.SaveDir)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "JieDraw")
                : _settings.SaveDir;
            Directory.CreateDirectory(dir);
            if (!string.IsNullOrEmpty(_lastSavedFile) && File.Exists(_lastSavedFile))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastSavedFile}\"") { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
            AppLog.Log("open save folder: " + dir);
        }
        catch (Exception ex)
        {
            AppLog.Log("open save folder failed: " + ex.Message);
            Flash("无法打开保存目录");
        }
    }

    private bool _clipboardBusy;

    /// <summary>异步复制整画布：剪贴板被占用时退避重试，不阻塞 UI 线程（锁屏下 OpenClipboard 必失败，重试后提示）。</summary>
    private void CopyToClipboard()
    {
        var rtb = RenderCanvas();
        if (rtb is null) { Flash("画布尚未就绪"); return; }
        CopyBitmapToClipboard(rtb, "已复制到剪贴板");
    }

    /// <summary>同时写入标准位图与原生 PNG 流，既兼容传统应用，也保留透明导出时的完整 Alpha 通道。</summary>
    private async void CopyBitmapToClipboard(BitmapSource bitmap, string successMsg)
    {
        if (_clipboardBusy) return;
        _clipboardBusy = true;
        try
        {
            byte[] pngBytes;
            using (var ms = new MemoryStream())
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bitmap));
                enc.Save(ms);
                pngBytes = ms.ToArray();
            }

            for (int attempt = 1; attempt <= 4; attempt++)
            {
                try
                {
                    var data = new DataObject();
                    data.SetImage(bitmap);
                    data.SetData("PNG", new MemoryStream(pngBytes), autoConvert: false);
                    Clipboard.SetDataObject(data, copy: true);
                    Flash(successMsg);
                    return;
                }
                catch (COMException ex) when (attempt < 4)
                {
                    AppLog.Log($"clipboard busy, retry {attempt}: {ex.Message}");
                    await Task.Delay(150 * attempt); // await 回 UI 上下文，不阻塞消息泵
                }
            }
            Flash("复制失败");
        }
        catch (Exception ex)
        {
            AppLog.Log("copy failed: " + ex);
            Flash("复制失败");
        }
        finally
        {
            _clipboardBusy = false;
        }
    }

    private void Flash(string msg)
    {
        StatusText.Text = msg;
        _statusTimer.Stop();
        _statusTimer.Start();
    }
}
