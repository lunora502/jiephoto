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
using System.Windows.Controls.Primitives;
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

    /// <summary>点击落位类工具（文字 / 序号标记），与图形拖拽工具、选择工具互斥。</summary>
    private enum ElementTool { None, Text, Marker }
    private ElementTool _elementTool;

    /// <summary>「图形」按钮当前代表的工具标签（shape_* / text / marker；默认矩形，之后 = 上次用过的）：
    /// 点按钮左半直接用它，点 ▾ 才换别的。</summary>
    private string _chipTag = ShapeCatalog.DefaultTag;
    /// <summary>图形落笔样式（只对拖拽图形有意义；填充/虚线/高亮落成位图元素）。</summary>
    private ShapeStyle _shapeStyle = ShapeStyle.Outline;
    private bool _textEntryActive;
    private ShapeMenu _shapeMenu = null!;
    private static readonly Brush ShapeMenuOpenBrush = CreateFrozenBrush(0x4A, 0x4E, 0x55); // 菜单打开期间 ▾ 保持按下色

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>「复制区域」待拖框状态：画布变十字光标，下一次拖框即把框内画面以图片复制进剪贴板，用完/取消后回到之前的工具。</summary>
    private bool _copyRegionArmed;
    private string _copyRegionReturnTag = "ink"; // 进入前所在的工具（Mode_Click 的 Tag），用完原样回去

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
    /// 预存 RGB 字节以省去启动时 17 次 ColorConverter TypeConverter 反射解析；Hex 统一大写以兼容旧设置。</summary>
    private static readonly (string Hex, string Name, byte R, byte G, byte B)[] Palette =
    {
        ("#1A1A1A", "墨黑", 0x1A, 0x1A, 0x1A), ("#6B7280", "深灰", 0x6B, 0x72, 0x80), ("#FFFFFF", "白色", 0xFF, 0xFF, 0xFF),
        ("#E5484D", "朱红", 0xE5, 0x48, 0x4D), ("#F59E0B", "橙",   0xF5, 0x9E, 0x0B), ("#EAB308", "黄",   0xEA, 0xB3, 0x08),
        ("#92400E", "棕",   0x92, 0x40, 0x0E), ("#EC4899", "粉",   0xEC, 0x48, 0x99), ("#D946EF", "洋红", 0xD9, 0x46, 0xEF),
        ("#8B5CF6", "紫",   0x8B, 0x5C, 0xF6), ("#6366F1", "靛蓝", 0x63, 0x66, 0xF1), ("#3B82F6", "蓝",   0x3B, 0x82, 0xF6),
        ("#1E40AF", "深蓝", 0x1E, 0x40, 0xAF), ("#38BDF8", "天蓝", 0x38, 0xBD, 0xF8), ("#06B6D4", "青",   0x06, 0xB6, 0xD4),
        ("#2E9E5B", "绿",   0x2E, 0x9E, 0x5B), ("#84CC16", "草绿", 0x84, 0xCC, 0x16),
    };
    private readonly List<RadioButton> _colorRadios = new(); // 预设色块 + 自定义格（同组互斥）

    // 撤销/重做：统一画布快照栈（同时覆盖笔迹 + 粘贴/截图图片的位置与尺寸）。
    // 两项加固：
    // 1) _restoring 防重入：还原快照替换 Strokes/Children 期间触发的事件不再入栈
    // 2) 300ms 静默期合并：橡皮分割一条笔迹会产生一串事件，按"变更前"状态合并为一个撤销单元
    /// <summary>Number = 序号标记的数字（其它图片为 null）：撤销/重做/草稿恢复后靠它接着编号。</summary>
    private sealed record ImageEntry(BitmapSource Source, double Left, double Top, double Width, double Height, int? Number = null);
    private sealed record CanvasSnapshot(StrokeCollection Strokes, List<ImageEntry> Images);

    private readonly Stack<CanvasSnapshot> _undoStack = new();
    private readonly Stack<CanvasSnapshot> _redoStack = new();
    private const int MaxUndoDepth = 500;
    private bool _restoring;
    private bool _draftDirty;
    private bool _draftRestored;
    private CanvasSnapshot? _burstBase;
    private CanvasSnapshot? _transformBase;
    private readonly DispatcherTimer _burstTimer;
    private readonly DispatcherTimer _draftTimer; // 笔迹/图片变更后 2.5s 自动存草稿（防崩溃丢内容）
    /// <summary>上一稳定状态（上次突发提交/还原后的画布快照）＝ 本次突发的"变更前"基线。
    /// 不从事件参数反推（e.Added 实例与集合元素不一致，Remove 会静默失效导致基线错位）。</summary>
    private CanvasSnapshot _lastStable = new(new StrokeCollection(), new List<ImageEntry>());

    public MainWindow(AppSettings settings, bool deferNonEssential = false)
    {
        InitializeComponent();
        _settings = settings;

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
        if (deferNonEssential)
        {
            // /show 极速冷启动路径：首帧先画出来，图标解码与草稿磁盘读取延后到 Loaded（数毫秒后无缝补上）
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                Icon = IconFactory.WindowIcon;
                RestoreDraft();
                StartupTiming.Log("draft restored (deferred)");
            });
        }
        else
        {
            Icon = IconFactory.WindowIcon;
            RestoreDraft();
        }
        Ink.SelectionMoving += (_, _) => CaptureTransformBase();
        Ink.SelectionResizing += (_, _) => CaptureTransformBase();
        Ink.SelectionMoved += (_, _) => CommitTransform();
        Ink.SelectionResized += (_, _) => CommitTransform();

        // 框选/点选：接管 InkCanvas 预览鼠标事件（选择模式下内建套索会抢先）
        Ink.PreviewMouseLeftButtonDown += Ink_PreviewMouseLeftButtonDown;
        Ink.PreviewMouseMove += Ink_PreviewMouseMove;
        Ink.PreviewMouseLeftButtonUp += Ink_PreviewMouseLeftButtonUp;
        Ink.PreviewMouseRightButtonDown += Ink_PreviewMouseRightButtonDown;
        Ink.LostMouseCapture += Ink_LostMouseCapture;
        TextEntry.PreviewKeyDown += TextEntry_PreviewKeyDown;

        // 滚轮（光标在画布上）：循环切换粗细档位，免去来回点工具栏
        PreviewMouseWheel += OnPreviewWheel;
        // 图片文件直接拖放进画布
        PreviewDragOver += OnPreviewDragOver;
        PreviewDrop += OnPreviewDrop;

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _statusTimer.Tick += (_, _) => { StatusText.Text = ""; _statusTimer.Stop(); };

        BuildPalette();
        BuildShapeMenu();
        UpdateToolChip();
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
                list.Add(new ImageEntry(bs, r.Left, r.Top, r.Width, r.Height, child.Tag as int?));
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
                Ink.Children.Add(CreateCanvasImage(entry.Source, entry.Left, entry.Top, entry.Width, entry.Height, entry.Number));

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
        if (_shapeMenu.IsOpen) _shapeMenu.IsOpen = false; // 菜单是独立弹出窗，画板收起后不会自己消失
        FinishTextEntry(commit: true); // 正在输入的文字先落笔
        if (_copyRegionArmed) CancelCopyRegion(""); // 收起即结束待拖框状态，避免再唤出时十字光标悬而未决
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
        if (!_draftRestored || !_draftDirty) return;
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
            metas.Add(new DraftImageMeta(fileName, entry.Left, entry.Top, entry.Width, entry.Height, entry.Number));
        }

        foreach (var f in Directory.GetFiles(DraftImagesDir))
        {
            if (!keepFiles.Contains(Path.GetFileName(f)))
                try { File.Delete(f); } catch { }
        }
        File.WriteAllText(DraftImagesMetaPath, JsonSerializer.Serialize(metas, AppJsonContext.Default.ListDraftImageMeta));
    }

    private void RestoreDraft()
    {
        if (_draftRestored) return;
        _draftRestored = true;
        _restoring = true;
        try
        {
            int imgCount = 0;
            if (File.Exists(DraftImagesMetaPath))
            {
                var metas = JsonSerializer.Deserialize(File.ReadAllText(DraftImagesMetaPath), AppJsonContext.Default.ListDraftImageMeta);
                if (metas is not null)
                {
                    foreach (var m in metas)
                    {
                        var path = Path.Combine(DraftImagesDir, m.File);
                        if (!File.Exists(path)) continue;
                        var bs = ClipboardImageHelper.TryLoadFromFile(path);
                        if (bs is null) continue;
                        Ink.Children.Add(CreateCanvasImage(bs, m.Left, m.Top, m.Width, m.Height, m.Number));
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
        var color = TryParseColor(_settings.PenColor) ?? Color.FromRgb(0x1A, 0x1A, 0x1A);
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
        var swatchStyle = (Style)FindResource("Swatch");
        for (int i = 0; i < Palette.Length; i++)
        {
            var (hex, name, r, g, b) = Palette[i];
            var color = Color.FromRgb(r, g, b);
            var fill = new SolidColorBrush(color);
            fill.Freeze();
            var dot = new System.Windows.Shapes.Ellipse { Width = 14, Height = 14, Fill = fill };
            // 近黑色在深色工具栏上看不见，补一圈细描边
            if ((0.299 * r + 0.587 * g + 0.114 * b) / 255 < 0.08)
                dot.Stroke = darkEdge;
            var rb = new RadioButton
            {
                Style = swatchStyle,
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

    /// <summary>零反射快速解析 #RRGGBB / #AARRGGBB（启动热路径不触发 ColorConverter TypeConverter），其余格式回落 ColorConverter。</summary>
    private static Color? TryParseColor(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        if (s[0] == '#')
        {
            if (s.Length == 7
                && TryHexByte(s, 1, out var r)
                && TryHexByte(s, 3, out var g)
                && TryHexByte(s, 5, out var b))
                return Color.FromRgb(r, g, b);
            if (s.Length == 9
                && TryHexByte(s, 1, out var a)
                && TryHexByte(s, 3, out var r2)
                && TryHexByte(s, 5, out var g2)
                && TryHexByte(s, 7, out var b2))
                return Color.FromArgb(a, r2, g2, b2);
        }
        try { return (Color)ColorConverter.ConvertFromString(s); }
        catch { return null; }
    }

    private static bool TryHexByte(string s, int offset, out byte value)
    {
        int hi = HexVal(s[offset]), lo = HexVal(s[offset + 1]);
        if (hi < 0 || lo < 0) { value = 0; return false; }
        value = (byte)((hi << 4) | lo);
        return true;
    }

    private static int HexVal(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'A' and <= 'F' => c - 'A' + 10,
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => -1
    };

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
        DisarmCopyRegion(); // 切到任何工具都结束「复制区域」的待拖框状态；光标与编辑模式随后由本方法重设
        EndMarquee();
        FinishTextEntry(commit: true); // 切工具时正在输入的文字先落笔（空输入则丢弃）
        _elementTool = ElementTool.None;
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
            default:
                // 图形标签（shape_line 等，含今后在 ShapeCatalog 登记的新图形）统一走目录
                if (ShapeCatalog.Find(tag) is { } shape)
                {
                    _selTool = SelTool.None;
                    _shapeTool = shape.Kind;
                    _chipTag = shape.Tag; // 快捷键/临时工具恢复选到的工具，同样成为「图形」按钮的当前工具
                    UpdateToolChip();
                    ClearSelection();
                    Ink.EditingMode = InkCanvasEditingMode.None;
                    Ink.Cursor = Cursors.Cross;
                    mShape.IsChecked = true;
                    break;
                }
                if (tag == ShapeCatalog.TextTag || tag == ShapeCatalog.MarkerTag)
                {
                    _selTool = SelTool.None;
                    _shapeTool = ShapeKind.None;
                    _elementTool = tag == ShapeCatalog.TextTag ? ElementTool.Text : ElementTool.Marker;
                    _chipTag = tag;
                    UpdateToolChip();
                    ClearSelection();
                    Ink.EditingMode = InkCanvasEditingMode.None; // 内建墨迹/选择处理全部让位给点击落位
                    Ink.Cursor = _elementTool == ElementTool.Text ? Cursors.IBeam : Cursors.Cross;
                    mShape.IsChecked = true;
                    break;
                }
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

    // ---------- 图形入口（拆分按钮 + 图形菜单） ----------

    private static readonly (ShapeStyle Style, string Name)[] ShapeStyles =
    {
        (ShapeStyle.Outline, "描边"), (ShapeStyle.Filled, "填充"), (ShapeStyle.Dashed, "虚线"), (ShapeStyle.Highlight, "高亮"),
    };
    private readonly List<RadioButton> _styleChips = new();

    /// <summary>图形菜单：目录里的 9 种图形 + 文字 + 序号标记（同一个按钮的入口），每项 = 图标 + 名称 + 快捷键。
    /// 样式与条目生成走 ShapeMenuFactory（与屏幕批注层共用），底部的「样式」选择与操作提示通过 Tag 交给菜单模板。</summary>
    private void BuildShapeMenu()
    {
        _shapeMenu = ShapeMenuFactory.Create(shapeChip, PickShape, BuildShapeMenuFooter());
        // 文字 / 序号与图形同属这个按钮（左半 = 用当前工具），上方留一点间距与图形区分
        var text = ShapeMenuFactory.AddItem(_shapeMenu, ShapeCatalog.TextTag, "文字",
            "文字：在画布上点击后输入，Enter 落笔（Shift+Enter 换行），Esc 取消");
        text.Margin = new Thickness(0, 5, 0, 0);
        ShapeMenuFactory.AddItem(_shapeMenu, ShapeCatalog.MarkerTag, "序号标记",
            "序号标记：在画布上点击放置自动编号的圆圈标记");
        _shapeMenu.Opened += ShapeMenu_Opened;
        _shapeMenu.Closed += ShapeMenu_Closed;
    }

    /// <summary>菜单底部（由模板显示）：分隔线 + 「样式」四选一 + 两行操作提示。样式芯片点了只改样式，不关菜单。</summary>
    private UIElement BuildShapeMenuFooter()
    {
        var panel = new StackPanel();
        panel.Children.Add(new Border { Height = 1, Background = ShapeMenuFactory.LineBrush, Margin = new Thickness(8, 5, 8, 4) });

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 8, 0) };
        row.Children.Add(new TextBlock
        {
            Text = "样式", Foreground = ShapeMenuFactory.DimBrush, FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 6, 0)
        });
        foreach (var (style, name) in ShapeStyles)
        {
            var chip = new RadioButton
            {
                Style = ShapeMenuFactory.StyleChipStyle,
                GroupName = "shapeStyle",
                Content = name,
                Tag = style,
                IsChecked = style == _shapeStyle,
                ToolTip = style switch
                {
                    ShapeStyle.Filled => "填充：实心图形（直线类仍为描边）",
                    ShapeStyle.Dashed => "虚线：虚线轮廓",
                    ShapeStyle.Highlight => "高亮：半透明色块，压在内容上做重点标注（直线类仍为描边）",
                    _ => "描边：与手绘笔迹相同的墨迹轮廓"
                }
            };
            chip.Click += ShapeStyleChip_Click;
            _styleChips.Add(chip);
            row.Children.Add(chip);
        }
        panel.Children.Add(row);
        panel.Children.Add(ShapeMenuFactory.CreateHint());
        return panel;
    }

    /// <summary>图形菜单本体与菜单项（无窗口回归用：不打开菜单即可核对条目、离屏渲染外观）。</summary>
    internal ContextMenu ShapeMenu => _shapeMenu;
    internal IReadOnlyList<object> ShapeMenuItems => _shapeMenu.Items.Cast<object>().ToList();

    internal ShapeStyle ShapeStyle => _shapeStyle;

    /// <summary>选用一种落笔样式（菜单底部的样式芯片与无窗口回归共用）。</summary>
    internal void SetShapeStyle(ShapeStyle style)
    {
        var chip = _styleChips.First(c => Equals(c.Tag, style));
        chip.IsChecked = true;
        ShapeStyleChip_Click(chip, new RoutedEventArgs());
    }

    private void ShapeStyleChip_Click(object sender, RoutedEventArgs e)
    {
        _shapeStyle = (ShapeStyle)((FrameworkElement)sender).Tag;
        UpdateToolChip();
        Flash("图形样式：" + ShapeStyleRules.Name(_shapeStyle));
    }

    private void ShapeMenu_Opened(object? sender, RoutedEventArgs e)
    {
        btnShapeMenu.Background = ShapeMenuOpenBrush;
        foreach (var item in _shapeMenu.Items.OfType<MenuItem>())
            item.IsChecked = (string?)item.Tag == _chipTag;
    }

    private void ShapeMenu_Closed(object? sender, RoutedEventArgs e)
    {
        btnShapeMenu.ClearValue(Control.BackgroundProperty);
        // 菜单是独立的弹出窗口，键盘焦点在它那里。关闭后若焦点没有自己回到画板窗口（图形按钮都不可聚焦，WPF 未必会还），
        // Esc / Ctrl+Z 等窗口级快捷键就会失灵——等弹出窗口销毁、窗口重新激活之后（Background 优先级）再检查并补一次焦点。
        // 画板已收起、或焦点已被别的程序拿走（窗口非活动）时不动。
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!IsVisible || !IsActive) return;
            var focused = Keyboard.FocusedElement as Visual;
            if (focused is not null
                && ReferenceEquals(PresentationSource.FromVisual(focused), PresentationSource.FromVisual(this)))
                return; // WPF 已经把焦点还回来了
            try { Focus(); } catch { }
        }));
    }

    private void ShapeMenu_Click(object sender, RoutedEventArgs e)
    {
        if (!_shapeMenu.IsOpen) _shapeMenu.IsOpen = true;
    }

    /// <summary>「图形」按钮左半：直接用当前工具（图形 / 文字 / 序号）。</summary>
    private void ShapeChip_Click(object sender, RoutedEventArgs e) => PickShape(_chipTag);

    /// <summary>选用一种工具：成为「图形」按钮的当前工具并立即进入，状态栏提示怎么用（图形含 Shift 约束说明）。
    /// 按钮左半、菜单项与 Ctrl+7/8/9/0 共用。</summary>
    internal void PickShape(string tag)
    {
        if (!ShapeCatalog.IsToolTag(tag)) return;
        ApplyMode(tag);
        Flash(ShapeCatalog.Find(tag)?.Hint
              ?? (_elementTool == ElementTool.Text ? "文字：点击画布输入，Enter 落笔，Esc 取消" : "序号标记：点击画布放置，自动编号"));
    }

    /// <summary>「图形」按钮的名字、图标、提示与 UIA 名称随当前工具（图形 / 文字 / 序号）变化。</summary>
    private void UpdateToolChip()
    {
        var info = ShapeCatalog.Describe(_chipTag);
        ShapeChipIcon.Content = ShapeCatalog.CreateIcon(_chipTag, 12);
        ShapeChipLabel.Text = info.Label;
        // 图形样式不是描边时提示里带上，免得落笔成色块却不知道为什么
        var styleNote = ShapeCatalog.Find(_chipTag) is not null && _shapeStyle != ShapeStyle.Outline
            ? $"（{ShapeStyleRules.Name(_shapeStyle)}）"
            : "";
        mShape.ToolTip = $"{info.Label}：{info.Name}{styleNote}（点击直接使用；点右侧 ▾ 换其它）";
        // 图形用「图形：矩形」；文字 / 序号本身就是工具名
        System.Windows.Automation.AutomationProperties.SetName(mShape,
            ShapeCatalog.Find(_chipTag) is not null ? $"图形：{info.Name}" : info.Name);
    }

    // ---------- 框选 / 点选 / 快捷几何图形 ----------

    private void Ink_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_copyRegionArmed)
        {
            e.Handled = true;
            _pressPoint = e.GetPosition(Ink);
            _marqueeActive = true;
            Ink.CaptureMouse();
            UpdateMarquee(_pressPoint, _pressPoint);
            MarqueeRect.Visibility = Visibility.Visible;
            return;
        }

        if (_elementTool != ElementTool.None)
        {
            // 文字 / 序号：点击落位。上一次还在输入的文字先落笔，再在点击处开始新的
            e.Handled = true;
            var at = e.GetPosition(Ink);
            FinishTextEntry(commit: true);
            if (_elementTool == ElementTool.Text) BeginTextEntry(at);
            else PlaceMarker(at);
            return;
        }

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
        if (_copyRegionArmed)
        {
            if (_marqueeActive) UpdateMarquee(_pressPoint, e.GetPosition(Ink));
            return;
        }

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
        if (_copyRegionArmed)
        {
            if (!_marqueeActive) return;
            _marqueeActive = false;
            Ink.ReleaseMouseCapture();
            MarqueeRect.Visibility = Visibility.Collapsed;
            var bmp = FinishCopyRegion(_pressPoint, e.GetPosition(Ink));
            if (bmp is not null)
                CopyBitmapToClipboard(bmp, $"已复制区域 {bmp.PixelWidth}×{bmp.PixelHeight} 到剪贴板");
            return;
        }

        if (_shapeDrawing)
        {
            _shapeDrawing = false;
            Ink.ReleaseMouseCapture();
            ShapePreviewPath.Visibility = Visibility.Collapsed;
            ShapePreviewPath.Data = null;
            CommitShapeDrag(_pressPoint, e.GetPosition(Ink), Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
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

    /// <summary>图形拖拽结束：按当前图形工具与样式落笔，作为一个撤销单元；拖得太小（误触）不加。返回是否落笔。
    /// 描边 = 原生墨迹 Stroke；填充 / 虚线 / 高亮 = 高清位图元素（外扩半支笔，位置与描边落笔对齐）。</summary>
    internal bool CommitShapeDrag(Point start, Point end, bool shift)
    {
        if (_shapeTool == ShapeKind.None) return false;
        var color = TryParseColor(_settings.PenColor) ?? Color.FromRgb(0x1A, 0x1A, 0x1A);

        if (ShapeStyleRules.UsesElement(_shapeTool, _shapeStyle))
        {
            var constrained = ShapeStrokeBuilder.ConstrainEnd(_shapeTool, start, end, shift);
            var box = new Rect(start, constrained);
            // 与墨迹落笔相同的最小尺寸门槛：框类 2 DIP，直线类长度 3 DIP（水平/竖直的直线外接框有一边是 0）
            bool tooSmall = ShapeStrokeBuilder.IsLinear(_shapeTool)
                ? box.Width * box.Width + box.Height * box.Height < 9.0
                : box.Width < 2.0 || box.Height < 2.0;
            if (tooSmall) return false;
            var element = CanvasElementFactory.RenderShape(_shapeTool, _shapeStyle, color, _settings.PenSize, start, constrained, out var elementRect);
            AddCanvasElement(element, elementRect, "shape-" + _shapeTool.ToString().ToLowerInvariant());
            return true;
        }

        var stroke = ShapeStrokeBuilder.BuildStroke(_shapeTool, start, end, color, _settings.PenSize, shift);
        if (stroke is null) return false;

        CommitBurst();
        var before = CaptureSnapshot();
        _restoring = true;
        try { Ink.Strokes.Add(stroke); }
        finally { _restoring = false; }
        PushUndoSnapshot(before, "shape-" + _shapeTool.ToString().ToLowerInvariant());
        _lastStable = CaptureSnapshot();
        ScheduleDraftSave();
        return true;
    }

    /// <summary>把一张位图按给定的画布矩形作为图片元素放进画布，作为一个撤销单元（填充类图形 / 文字 / 序号共用）。</summary>
    private void AddCanvasElement(BitmapSource bitmap, Rect rect, string reason, int? number = null)
    {
        CommitBurst();
        var before = CaptureSnapshot();
        Ink.Children.Add(CreateCanvasImage(bitmap, rect.Left, rect.Top, rect.Width, rect.Height, number));
        PushUndoSnapshot(before, reason);
        _lastStable = CaptureSnapshot();
        ScheduleDraftSave();
    }

    /// <summary>文字字号随笔的粗细档位：细/中/粗 → 21 / 26 / 36。</summary>
    private double TextFontSize => 16 + _settings.PenSize * 2.5;

    private double PixelsPerDip => VisualTreeHelper.GetDpi(this).PixelsPerDip;

    // ---------- 文字 ----------

    /// <summary>文字工具下点击画布：在点击处打开输入框并聚焦。</summary>
    internal void BeginTextEntry(Point p)
    {
        var color = TryParseColor(_settings.PenColor) ?? Color.FromRgb(0x1A, 0x1A, 0x1A);
        double fontSize = TextFontSize;
        TextEntry.FontSize = fontSize;
        TextEntry.Foreground = new SolidColorBrush(color);
        TextEntry.Text = "";

        // 输入框整体留在画布内，长行不超出右缘
        double x = Math.Clamp(p.X, 0, Math.Max(0, Ink.ActualWidth - 60));
        double y = Math.Clamp(p.Y, 0, Math.Max(0, Ink.ActualHeight - fontSize * 1.6));
        TextEntryBox.Margin = new Thickness(x, y, 0, 0);
        TextEntryBox.MaxWidth = Math.Max(60, Ink.ActualWidth - x - 6);
        TextEntryBox.Visibility = Visibility.Visible;
        _textEntryActive = true;
        Keyboard.Focus(TextEntry);
        Flash("输入文字：Enter 落笔，Shift+Enter 换行，Esc 取消");
    }

    /// <summary>结束文字输入：commit=true 且有内容时把文字落成图片元素（位置、大小与输入框里看到的一致）。返回是否落笔。</summary>
    internal bool FinishTextEntry(bool commit)
    {
        if (!_textEntryActive) return false;
        _textEntryActive = false;
        var text = commit ? TextEntry.Text.TrimEnd() : "";
        var origin = TextEntryBox.Margin;
        double fontSize = TextEntry.FontSize;
        TextEntryBox.Visibility = Visibility.Collapsed;
        if (text.Length == 0) return false;

        var color = TryParseColor(_settings.PenColor) ?? Color.FromRgb(0x1A, 0x1A, 0x1A);
        var bitmap = CanvasElementFactory.RenderText(text, color, fontSize, PixelsPerDip, out double w, out double h);
        // 输入框里文字的起点 = 框左上角 + (边框 1 + 内边距 2, 边框 1 + 内边距 1)；位图四周又有 2 的留白，两者相抵
        AddCanvasElement(bitmap, new Rect(origin.Left + 1, origin.Top, w, h), "text");
        return true;
    }

    internal bool TextEntryActive => _textEntryActive;

    /// <summary>输入框里的按键，在输入框自己的预览阶段处理（先于输入框内部对 Enter 的默认处理，否则会被它先吃掉）。
    /// 输入法组字期间的按键 Key 是 Key.ImeProcessed，不是 Enter / Esc，所以打拼音时按 Enter 确认英文、
    /// 按 Esc 取消候选都不会误触发落笔或取消。Enter 落笔，Shift+Enter 交给输入框换行。</summary>
    private void TextEntry_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            FinishTextEntry(commit: false);
            Flash("已取消文字输入");
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers != ModifierKeys.Shift)
        {
            FinishTextEntry(commit: true);
            e.Handled = true;
        }
    }

    // ---------- 序号标记 ----------

    /// <summary>序号工具下点击画布：在点击处放一个圆圈标记，编号 = 画布上现有标记的最大号 + 1（撤销/删除后号码自动让出）。返回编号。</summary>
    internal int PlaceMarker(Point center)
    {
        if (_elementTool != ElementTool.Marker) return 0;
        int number = 0;
        foreach (var img in Ink.Children.OfType<System.Windows.Controls.Image>())
            if (img.Tag is int n) number = Math.Max(number, n);
        number++;

        double diameter = 22 + _settings.PenSize * 1.5; // 细/中/粗 → 25 / 28 / 34
        var color = TryParseColor(_settings.PenColor) ?? Color.FromRgb(0x1A, 0x1A, 0x1A);
        var bitmap = CanvasElementFactory.RenderMarker(number, color, diameter, PixelsPerDip);
        AddCanvasElement(bitmap, new Rect(center.X - diameter / 2.0, center.Y - diameter / 2.0, diameter, diameter), "marker", number);
        return number;
    }

    /// <summary>拖拽中的实时预览，与最终落笔的样子一致：描边=线框，填充=实心，虚线=虚线框，高亮=半透明色块。</summary>
    private void UpdateShapePreview(Point start, Point current)
    {
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var color = TryParseColor(_settings.PenColor) ?? Color.FromRgb(0x1A, 0x1A, 0x1A);
        bool asElement = ShapeStyleRules.UsesElement(_shapeTool, _shapeStyle);
        bool highlight = asElement && _shapeStyle == ShapeStyle.Highlight;
        bool solid = asElement && !highlight;
        ShapePreviewPath.Stroke = highlight ? null : new SolidColorBrush(color);
        ShapePreviewPath.StrokeThickness = _settings.PenSize;
        ShapePreviewPath.StrokeDashArray = solid && _shapeStyle == ShapeStyle.Dashed
            ? CanvasElementFactory.DashPattern(_settings.PenSize)
            : null;
        ShapePreviewPath.Fill = highlight
            ? new SolidColorBrush(Color.FromArgb(0x60, color.R, color.G, color.B))
            : solid ? new SolidColorBrush(color) : null;
        ShapePreviewPath.Data = ShapeStrokeBuilder.BuildPreviewGeometry(_shapeTool, start, current, _settings.PenSize, shift, forFill: asElement && !(_shapeStyle == ShapeStyle.Dashed));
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

    /// <summary>拖拽中鼠标捕获被拿走（Alt+Tab、系统弹窗等）后不会再收到松开事件：结束本次拖拽，别在画布上留一个幽灵框。
    /// 正常松开时各处都是先清标志再 ReleaseMouseCapture，所以正常流程不会走到这里。</summary>
    private void Ink_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_shapeDrawing || _marqueeActive) EndMarquee();
    }

    /// <summary>回到对应的绘制模式（保持当前笔种、图形或点击类工具，退出选择/橡皮避免拦截画笔输入）。</summary>
    private void EnsureInkMode()
    {
        EndMarquee();
        _selTool = SelTool.None;
        if (_shapeTool != ShapeKind.None || _elementTool != ElementTool.None) return; // 图形/文字/序号模式下改色只更新颜色，不跳回手绘笔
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

    /// <summary>创建按 InkCanvas 坐标定位的图片子元素（InkCanvas 原生支持选择/拖动/8向缩放）。
    /// number = 序号标记的数字，存进 Tag 供快照与再次编号使用。</summary>
    private static System.Windows.Controls.Image CreateCanvasImage(
        BitmapSource bs, double left, double top, double width, double height, int? number = null)
    {
        var img = new System.Windows.Controls.Image
        {
            Source = bs,
            Width = width,
            Height = height,
            Stretch = Stretch.Fill,
            Tag = number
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
        if (_textEntryActive) return; // 文字输入期间快捷键都归输入框（Ctrl+Z/V、Enter、Esc 在输入框自己的 KeyDown 里处理）
        if (e.Key == Key.Escape)
        {
            if (_shapeMenu.IsOpen)
                _shapeMenu.IsOpen = false; // 图形菜单打开时 Esc 只关菜单，不收起画板
            else if (_copyRegionArmed)
                CancelCopyRegion("已取消复制区域");
            else if (_shapeDrawing || _marqueeActive)
                EndMarquee(); // 拖拽中按 Esc 只取消本次框选/图形，不收起画板
            else
                HideCanvas();
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            ToggleCopyRegion();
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
                case Key.D7 or Key.NumPad7: PickShape("shape_line"); e.Handled = true; break;
                case Key.D8 or Key.NumPad8: PickShape("shape_arrow"); e.Handled = true; break;
                case Key.D9 or Key.NumPad9: PickShape("shape_rect"); e.Handled = true; break;
                case Key.D0 or Key.NumPad0: PickShape("shape_ellipse"); e.Handled = true; break;
            }
        }
    }

    // ---------- 复制区域到剪贴板 ----------

    private const double MinRegionDip = 3; // 小于此尺寸视为误触（单击），不复制

    private void CopyRegion_Click(object sender, RoutedEventArgs e) => ToggleCopyRegion();

    /// <summary>「复制区域」按钮与 Ctrl+Shift+C 共用：未进入则进入，已进入则取消。</summary>
    private void ToggleCopyRegion()
    {
        if (_copyRegionArmed) CancelCopyRegion("已取消复制区域");
        else ArmCopyRegion();
    }

    /// <summary>进入「复制区域」：画布变十字光标，下一次拖框即把框内画面以图片复制进剪贴板；用完或取消后回到之前的工具。</summary>
    internal void ArmCopyRegion()
    {
        if (_copyRegionArmed) return;
        EndMarquee();
        _copyRegionReturnTag = CurrentModeTag();
        _copyRegionArmed = true;
        Ink.EditingMode = InkCanvasEditingMode.None; // 阻断内建墨迹/选择处理，鼠标全部交给预览事件
        Ink.Cursor = Cursors.Cross;
        btnCopyRegion.Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0xB4, 0xF8)); // 待拖框期间按钮高亮
        Flash("拖框复制到剪贴板，Esc 取消");
        AppLog.Log("copy region: armed (return=" + _copyRegionReturnTag + ")");
    }

    /// <summary>当前工具对应的模式标签（与 Mode_Click 的 Tag 同一套字符串），供临时工具用完后原样恢复。</summary>
    private string CurrentModeTag() => _shapeTool != ShapeKind.None
        ? ShapeCatalog.TagOf(_shapeTool)
        : _elementTool switch
        {
            ElementTool.Text => ShapeCatalog.TextTag,
            ElementTool.Marker => ShapeCatalog.MarkerTag,
            _ => _selTool switch
            {
                SelTool.Rect => "rect",
                SelTool.Click => "click",
                SelTool.Lasso => "lasso",
                _ => Ink.EditingMode == InkCanvasEditingMode.EraseByPoint ? "erase" : (_mode == DrawMode.Marker ? "marker" : "ink")
            }
        };

    /// <summary>拖框松开：框内画面裁成图片并结束「复制区域」（回到之前的工具）。
    /// 返回 null = 框太小（视为误触，保持待拖框）或画布未就绪。</summary>
    internal BitmapSource? FinishCopyRegion(Point a, Point b)
    {
        if (!_copyRegionArmed) return null;
        var rect = new Rect(a, b);
        if (rect.Width < MinRegionDip || rect.Height < MinRegionDip) return null;
        var bmp = RenderRegion(rect);
        if (bmp is null) return null;
        ExitCopyRegion();
        AppLog.Log($"copy region: crop {bmp.PixelWidth}x{bmp.PixelHeight}px");
        return bmp;
    }

    /// <summary>结束「复制区域」并回到进入前的工具。</summary>
    private void ExitCopyRegion()
    {
        DisarmCopyRegion();
        ApplyMode(_copyRegionReturnTag);
    }

    /// <summary>只解除待拖框状态与按钮高亮；工具、光标与编辑模式由调用方随后设置。</summary>
    private void DisarmCopyRegion()
    {
        _copyRegionArmed = false;
        btnCopyRegion.ClearValue(Control.ForegroundProperty); // 回落到样式默认色
    }

    private void CancelCopyRegion(string msg)
    {
        if (!_copyRegionArmed) return;
        ExitCopyRegion();
        AppLog.Log("copy region: cancelled");
        if (msg.Length > 0) Flash(msg);
    }

    /// <summary>「复制区域」待拖框期间右键取消（与截图遮罩一致）。</summary>
    private void Ink_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_copyRegionArmed) return;
        e.Handled = true;
        CancelCopyRegion("已取消复制区域");
    }

    // ---------- 导出 ----------

    /// <summary>当前窗口的 DIP → 物理像素变换（导出按它换算，高 DPI 下依然清晰）。</summary>
    private Matrix DeviceTransform => PresentationSource.FromVisual(this)!.CompositionTarget!.TransformToDevice;

    /// <summary>按物理像素渲染画布（高 DPI 下导出依然清晰）。</summary>
    private RenderTargetBitmap? RenderCanvas()
    {
        if (Ink.ActualWidth < 1 || Ink.ActualHeight < 1) return null;
        var m = DeviceTransform;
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

    /// <summary>框内画面按物理像素裁出：与整画布导出同一份渲染（底纹/图片/笔迹，不含选择框），所见即所得。</summary>
    private BitmapSource? RenderRegion(Rect region)
    {
        var full = RenderCanvas();
        return full is null ? null : RegionCrop.Crop(full, region, DeviceTransform);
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
                    AppLog.Log("clipboard: " + successMsg);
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
