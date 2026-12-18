using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace JieDraw;

/// <summary>
/// 应用生命周期：由 Program.Main 完成单实例检查后启动（入口见 Program.cs，不再使用 App.xaml）。
/// /show 冷启动走首帧直出路径：先呈现画板，WinForms 托盘/自愈/更新检查全部延后至首帧渲染完成后执行。
/// </summary>
public partial class App : Application
{
    private readonly Mutex _singleInstance;
    private readonly EventWaitHandle _activateEvent;
    private readonly string[] _startupArgs;
    private RegisteredWaitHandle? _activateWait;
    private MainWindow _main = null!;
    private TrayHost? _tray;

    public App(Mutex singleInstance, EventWaitHandle activateEvent, string[] startupArgs)
    {
        _singleInstance = singleInstance;
        _activateEvent = activateEvent;
        _startupArgs = startupArgs;
        ShutdownMode = ShutdownMode.OnExplicitShutdown; // 常驻托盘：不随窗口关闭而退出，仅托盘菜单「退出」结束进程
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Log("UNHANDLED: " + args.Exception);
            args.Handled = true; // 常驻应用不崩，异常落日志
        };

        var settings = SettingsStore.Load();
        bool showNow = _startupArgs.Contains("/show", StringComparer.OrdinalIgnoreCase);
        StartupTiming.Log($"settings loaded (showNow={showNow})");

        _main = new MainWindow(settings, deferNonEssential: showNow);
        StartupTiming.Log("main window constructed");
        if (showNow)
        {
            // /show 快捷键唤醒：直接呈现画板（省去 Show→Hide→BeginInvoke 往返与同步加载 WinForms 托盘）
            _main.ShowCanvas();
            StartupTiming.Log("canvas shown (/show)");
        }
        else
        {
            // 常驻托盘启动：Show()+Hide() 同帧完成，保证 SourceInitialized 挂好全局热键且无闪烁
            _main.Show();
            _main.Hide();
            StartupTiming.Log("resident (hotkey ready)");
        }

        WatchActivate();

        // 将 WinForms 托盘、唤醒器、更新检查、自启自愈延后至首帧空闲时执行，避免阻塞画板首显
        Dispatcher.InvokeAsync(() =>
        {
            EnsureTray(settings);
            if (settings.WakeHotkey) WakeShortcutHelper.Ensure(settings.Hotkey);
            CheckUpdateAsync(settings.UpdateUrl);
            AutoStartHelper.EnsureCurrentPath();
            StartupTiming.Log("tray + wake helper + self-heal done");
            AppLog.Log($"startup ok, hotkey={settings.Hotkey}"); // 顺带把缓存的启动耗时行落盘
        }, DispatcherPriority.ApplicationIdle);
    }

    /// <summary>独立方法隔离 TrayHost/WinForms 类型加载，确保 /show 首帧前不加载 WinForms 与 GDI+。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnsureTray(AppSettings settings)
    {
        if (_tray is not null) return;
        _tray = new TrayHost(
            settings.Hotkey,
            onToggle: Toggle,
            onAnnotate: OpenAnnotate,
            onOpenSaveFolder: () => Dispatcher.BeginInvoke(() => _main.OpenSaveFolder()),
            onOpenSettings: OpenSettings,
            onExit: () => Dispatcher.BeginInvoke(Shutdown));

        if (_main.HotkeyConfigured && !_main.HotkeyRegistered)
        {
            _tray.ShowBalloon(
                "捷画 JieDraw",
                $"热键 {settings.Hotkey} 注册失败（可能被占用）。可点击托盘菜单「设置…」更换热键。",
                5000);
        }
    }

    /// <summary>后台线程等待激活事件（二次启动时由新实例触发）。</summary>
    private void WatchActivate()
    {
        _activateWait = ThreadPool.RegisterWaitForSingleObject(_activateEvent, (_, _) =>
        {
            Dispatcher.BeginInvoke(() => _main.ShowCanvas());
        }, null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>
    /// 更新检查（客户端机制）：UpdateUrl 支持 http(s):// 与 file://（离线可测）。
    /// 返回 {"Version":"x.y.z","Url":"..."}；Version 大于当前 → 托盘气泡提示。静默失败不打扰。
    /// </summary>
    private void CheckUpdateAsync(string updateUrl)
    {
        if (string.IsNullOrWhiteSpace(updateUrl)) return;
        Task.Run(() =>
        {
            try
            {
                string json;
                if (updateUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                    json = File.ReadAllText(new Uri(updateUrl).LocalPath);
                else
                {
                    using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                    json = http.GetStringAsync(updateUrl).GetAwaiter().GetResult();
                }
                var doc = System.Text.Json.JsonDocument.Parse(json);
                var ver = doc.RootElement.GetProperty("Version").GetString();
                var url = doc.RootElement.TryGetProperty("Url", out var u) ? u.GetString() ?? "" : "";
                var cur = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version;
                if (ver is not null && cur is not null && new Version(ver) > cur)
                {
                    AppLog.Log($"update available: {ver} (current {cur}) -> {url}");
                    Dispatcher.BeginInvoke(() =>
                    {
                        _tray?.ShowBalloon(
                            "捷画 JieDraw",
                            $"发现新版本 {ver}（当前 {cur.ToString(3)}）。下载地址：{url}",
                            6000);
                    });
                }
                else
                {
                    AppLog.Log("update check: up to date");
                }
            }
            catch (Exception ex)
            {
                AppLog.Log("update check failed: " + ex.Message);
            }
        });
    }

    /// <summary>托盘屏幕批注入口。</summary>
    private void OpenAnnotate() => Dispatcher.BeginInvoke(() =>
    {
        try
        {
            if (_main.IsVisible) _main.Hide();
            AnnotateWindow.ShowOrActivate();
        }
        catch (Exception ex) { AppLog.Log("annotate open failed: " + ex); }
    });

    /// <summary>托盘菜单设置入口：唤起画板并打开设置窗口。</summary>
    private void OpenSettings() => Dispatcher.BeginInvoke(() =>
    {
        if (!_main.IsVisible) _main.ToggleFromHotkey();
        _main.OpenSettingsUi();
    });

    /// <summary>热键变更后刷新托盘提示与菜单文案（空串 = 已停用热键）。</summary>
    public void RefreshTrayText(string hotkey) => _tray?.RefreshHotkeyText(hotkey);

    private void Toggle() => Dispatcher.BeginInvoke(() => _main.ToggleFromHotkey());

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _tray?.Dispose();
            _main?.ShutdownCleanup();
        }
        catch
        {
            // 退出路径尽力清理
        }
        _singleInstance.Dispose();
        _activateWait?.Unregister(null);
        _activateEvent.Dispose();
        base.OnExit(e);
    }
}
