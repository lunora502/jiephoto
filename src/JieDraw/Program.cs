using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace JieDraw;

/// <summary>
/// 自定义入口（取代 App.xaml 的自动生成 Main）：
/// - 零 WPF/WinForms 二启通道：若已有实例在运行，仅用 CoreLib 置位命名事件并立即退出，
///   不加载任何 UI 程序集（实测二次启动激活从约 300ms 降到约 100ms）。
/// - 防吞唤醒：已有实例已终止、但内核对象仍被其它进程的句柄拖着时（如任务管理器/脚本握着进程句柄，
///   实测可达 1.5 秒），按旧逻辑这次启动会给一个"已死"的实例发信号然后自己退出。现在改为：
///   互斥已无主（持有线程已终止）→ 本进程接管成为主实例。
/// </summary>
internal static class Program
{
    private const string InstanceMutexName = @"Local\JieDraw.Instance";
    private const string ActivateEventName = @"Local\JieDraw.Activate";

    [STAThread]
    private static void Main(string[] args)
    {
        StartupTiming.Log("main entry (process create -> CLR ready)");

        var singleInstance = new Mutex(initiallyOwned: true, InstanceMutexName, out var isNew);
        if (!isNew && !TryTakeOver(ref singleInstance))
            return; // 已有实例在运行：已通知它，本实例退出。不写日志——二启快通道上一次文件 IO 实测要 20~40ms

        var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        RunWpfApp(args, singleInstance, activateEvent);
    }

    /// <summary>已有同名互斥时调用：先通知已有实例；仅当互斥已无主时接管。返回 true = 本进程应作为主实例继续。</summary>
    private static bool TryTakeOver(ref Mutex singleInstance)
    {
        singleInstance.Dispose();
        singleInstance = null!;
        try
        {
            using var activate = EventWaitHandle.OpenExisting(ActivateEventName);
            activate.Set();
        }
        catch
        {
            // 激活事件不存在（已有实例尚未创建它，或刚消失）：下面按互斥状态判定
        }

        Mutex existing;
        try { existing = Mutex.OpenExisting(InstanceMutexName); }
        catch (WaitHandleCannotBeOpenedException)
        {
            // 互斥在两次调用之间消失了 = 原持有者已死且再无句柄拖着，刚才的信号也随之消失 → 本进程做主实例
            singleInstance = new Mutex(initiallyOwned: true, InstanceMutexName);
            return true;
        }

        bool owns;
        try { owns = existing.WaitOne(0); }
        catch (AbandonedMutexException) { owns = true; } // 持有线程已终止：接管
        if (owns)
        {
            singleInstance = existing;
            // 刚才发给"已死实例"的激活信号还留在事件里：清掉，否则静默启动（无 /show）也会弹出画板
            try { using var stale = EventWaitHandle.OpenExisting(ActivateEventName); stale.Reset(); }
            catch { }
            return true;
        }
        existing.Dispose();
        return false; // 仍被一个存活的实例持有
    }

    /// <summary>隔离 WPF/WinForms 类型引用，保证二启快退路径不触发任何 UI 程序集加载。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunWpfApp(string[] args, Mutex singleInstance, EventWaitHandle activateEvent)
    {
        var app = new App(singleInstance, activateEvent, args);
        app.Run();
    }
}

/// <summary>
/// 启动耗时埋点（相对进程创建时刻）。只进内存缓冲，首帧之后由 AppLog 落盘——
/// 启动路径上的第一次文件 IO 实测要 20~40ms，不应让画板等它。
/// </summary>
internal static class StartupTiming
{
    private static readonly DateTime ProcessStartUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime();
    private static readonly StringBuilder Buffer = new();
    private static readonly object Gate = new();

    public static void Log(string phase)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} startup+{(int)(DateTime.UtcNow - ProcessStartUtc).TotalMilliseconds}ms {phase}\r\n";
        lock (Gate) Buffer.Append(line);
    }

    /// <summary>取出并清空缓冲。AppLog 在下一次真正写日志前调用，保证 trace.log 里的时间顺序。</summary>
    internal static string Drain()
    {
        lock (Gate)
        {
            if (Buffer.Length == 0) return "";
            var text = Buffer.ToString();
            Buffer.Clear();
            return text;
        }
    }
}
