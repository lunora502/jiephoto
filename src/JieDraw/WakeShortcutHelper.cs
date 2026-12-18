using System;
using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;

namespace JieDraw;

/// <summary>
/// 快捷键唤醒：应用未运行时按 Ctrl+Alt+Q 也能启动捷画并弹出画板。
///
/// v0.5 起由随包的原生唤醒器 JieDrawWake.exe 承担（纯 Win32，实测工作集约 5 MB、CPU 0%）：
/// 它常驻注册全局热键——应用已运行时直接置位命名事件唤起画板；未运行时直接 CreateProcess 冷启动。
/// 取代 Windows Explorer 的开始菜单 .lnk 快捷键（实测按键到拉起进程约 3 秒）。
/// 唤醒器随登录自启（HKCU Run 的 JieDrawWake 项），与主程序的「开机自动启动」相互独立；
/// 热键写在 %APPDATA%\JieDraw\wake.json，唤醒器启动时读取。包内没有唤醒器时回落到 .lnk 方式。
/// </summary>
internal static class WakeShortcutHelper
{
    private const string RunValueName = "JieDrawWake";
    private const string ExitEventName = @"Local\JieDraw.WakeExit";
    private const string FallbackHotkey = "Ctrl+Alt+Q";

    private static string HelperExePath => Path.Combine(AppContext.BaseDirectory, "JieDrawWake.exe");
    private static string StatePath => Path.Combine(SettingsStore.Dir, "wake.json");
    private static string LegacyShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        "捷画 JieDraw.lnk");

    /// <summary>包内是否带原生唤醒器；没有（如旧版便携目录）时回落到 Explorer .lnk 快捷键方式。</summary>
    public static bool IsAvailable => File.Exists(HelperExePath);

    /// <summary>应用内热键若已是 Ctrl+Alt+X 形式则复用同一组合，否则回落 Ctrl+Alt+Q。</summary>
    public static string DeriveHotkey(string? appHotkey)
    {
        if (!string.IsNullOrEmpty(appHotkey))
        {
            var parts = appHotkey.Split('+');
            if (parts.Length == 3
                && parts[0].Equals("Ctrl", StringComparison.OrdinalIgnoreCase)
                && parts[1].Equals("Alt", StringComparison.OrdinalIgnoreCase))
                return "Ctrl+Alt+" + parts[2].ToUpperInvariant();
        }
        return FallbackHotkey;
    }

    /// <summary>创建/更新唤醒器（幂等）：启动或按新热键重启，并保证登录自启项指向当前路径。</summary>
    public static void Ensure(string? appHotkey)
    {
        string hotkey = DeriveHotkey(appHotkey);
        try
        {
            if (!IsAvailable)
            {
                EnsureLegacyShortcut(appHotkey);
                return;
            }

            // 旧版把同一组合注册给了 Explorer：必须释放，唤醒器才注册得上（删除后约 0.1~0.7 秒生效）
            RemoveLegacyShortcut();
            AutoStartHelper.SetRunValue(RunValueName, "\"" + HelperExePath + "\"");

            bool running = IsHelperRunning();
            if (running && string.Equals(ReadStateHotkey(), hotkey, StringComparison.OrdinalIgnoreCase))
                return;
            WriteState(hotkey);
            if (running)
                SignalHelperExit(); // 热键变更：新实例会等旧实例退出后再接管
            StartHelper();
            AppLog.Log($"wake helper {(running ? "restarted" : "started")}, hotkey={hotkey}");
        }
        catch (Exception ex)
        {
            AppLog.Log("wake helper ensure failed: " + ex.Message);
        }
    }

    /// <summary>关闭快捷键唤醒：唤醒器退出、登录自启项删除（旧版 .lnk 一并清理）。</summary>
    public static void Remove()
    {
        try
        {
            RemoveLegacyShortcut();
            AutoStartHelper.DeleteRunValue(RunValueName);
            if (IsHelperRunning())
            {
                SignalHelperExit();
                // 等它真的退出：否则紧随其后的 Ensure 会把「正在退出的旧实例」当成在运行
                for (int i = 0; i < 50 && IsHelperRunning(); i++) Thread.Sleep(20);
            }
            if (File.Exists(StatePath)) File.Delete(StatePath);
            AppLog.Log("wake helper removed");
        }
        catch (Exception ex)
        {
            AppLog.Log("wake helper remove failed: " + ex.Message);
        }
    }

    // ---------- 原生唤醒器 ----------

    /// <summary>wake.json 记录的是「当前在运行的唤醒器」启动时的热键。</summary>
    private static string? ReadStateHotkey()
    {
        try
        {
            if (!File.Exists(StatePath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(StatePath));
            return doc.RootElement.TryGetProperty("Hotkey", out var h) ? h.GetString() : null;
        }
        catch { return null; }
    }

    private static readonly JsonSerializerOptions StateJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static void WriteState(string hotkey)
    {
        Directory.CreateDirectory(SettingsStore.Dir);
        // 默认编码器会把 '+' 转义成 \u002B，唤醒器按原文读会解析失败而回落默认热键——必须写成字面量
        File.WriteAllText(StatePath, "{\"Hotkey\":" + JsonSerializer.Serialize(hotkey, StateJson) + "}");
    }

    private static bool IsHelperRunning()
    {
        try { using var evt = EventWaitHandle.OpenExisting(ExitEventName); return true; }
        catch { return false; }
    }

    private static void SignalHelperExit()
    {
        using var evt = EventWaitHandle.OpenExisting(ExitEventName);
        evt.Set();
    }

    private static void StartHelper()
    {
        using var _ = Process.Start(new ProcessStartInfo(HelperExePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        });
    }

    // ---------- 回落：Explorer .lnk 快捷键（无唤醒器时） ----------

    /// <summary>创建/更新开始菜单快捷方式（幂等，路径自愈：exe 挪位后下次启动自动修正）。</summary>
    private static void EnsureLegacyShortcut(string? appHotkey)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            var shellType = Type.GetTypeFromProgID("WScript.Shell")!;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic sc = shell.CreateShortcut(LegacyShortcutPath);
            sc.TargetPath = exe;
            sc.Arguments = "/show";                       // 冷启动直接弹画板，而非仅驻托盘
            sc.WorkingDirectory = Path.GetDirectoryName(exe)!;
            sc.Hotkey = DeriveHotkey(appHotkey);
            sc.IconLocation = exe + ",0";
            sc.Description = "捷画 JieDraw（快捷键唤醒）";
            sc.Save();
            AppLog.Log("wake shortcut ensured: " + LegacyShortcutPath + " hotkey=" + DeriveHotkey(appHotkey));
        }
        catch (Exception ex)
        {
            AppLog.Log("wake shortcut ensure failed: " + ex.Message);
        }
    }

    /// <summary>只删除带热键的旧唤醒快捷方式。安装脚本创建的开始菜单快捷方式同名但无热键，必须保留。
    /// 直接读 .lnk 头部的热键字段（偏移 0x40，两字节，0 = 无热键），不依赖 COM。</summary>
    private static void RemoveLegacyShortcut()
    {
        try
        {
            if (!File.Exists(LegacyShortcutPath) || !ShortcutHasHotkey(LegacyShortcutPath)) return;
            File.Delete(LegacyShortcutPath);
            AppLog.Log("legacy wake shortcut removed: " + LegacyShortcutPath);
        }
        catch (Exception ex)
        {
            AppLog.Log("wake shortcut remove failed: " + ex.Message);
        }
    }

    internal static bool ShortcutHasHotkey(string path)
    {
        using var fs = File.OpenRead(path);
        Span<byte> header = stackalloc byte[0x42];
        if (fs.Read(header) < header.Length) return false;
        return header[0x40] != 0 || header[0x41] != 0;
    }
}
