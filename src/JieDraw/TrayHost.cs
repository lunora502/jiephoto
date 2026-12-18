using System;
using System.Windows.Forms;

namespace JieDraw;

/// <summary>
/// 独立封装 WinForms 托盘图标与右键菜单：
/// 将 System.Windows.Forms / System.Drawing 类型引用与 App/MainWindow 彻底隔离，
/// 使 /show 冷启动在首帧画板渲染完成前完全不加载 WinForms 与 GDI+ 程序集。
/// </summary>
internal sealed class TrayHost : IDisposable
{
    private readonly NotifyIcon _tray;

    public TrayHost(
        string hotkey,
        Action onToggle,
        Action onAnnotate,
        Action onOpenSaveFolder,
        Action onOpenSettings,
        Action onExit)
    {
        _tray = new NotifyIcon
        {
            Icon = IconFactory.TrayIcon,
            Text = FormatTrayTip(hotkey),
            Visible = true
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(FormatOpenLabel(hotkey), null, (_, _) => onToggle());
        menu.Items.Add("屏幕批注", null, (_, _) => onAnnotate());
        menu.Items.Add("打开保存目录", null, (_, _) => onOpenSaveFolder());
        menu.Items.Add("设置…", null, (_, _) => onOpenSettings());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => onExit());

        _tray.ContextMenuStrip = menu;
        // 左键单击 = 显示/隐藏画板（Windows 惯例）；右键 = 菜单
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) onToggle();
        };
    }

    public void RefreshHotkeyText(string hotkey)
    {
        _tray.Text = FormatTrayTip(hotkey);
        if (_tray.ContextMenuStrip?.Items.Count > 0
            && _tray.ContextMenuStrip.Items[0] is ToolStripMenuItem openItem)
        {
            openItem.Text = FormatOpenLabel(hotkey);
        }
    }

    public void ShowBalloon(string title, string text, int timeoutMs)
    {
        _tray.BalloonTipTitle = title;
        _tray.BalloonTipText = text;
        _tray.ShowBalloonTip(timeoutMs);
    }

    private static string FormatTrayTip(string hotkey) =>
        string.IsNullOrEmpty(hotkey) ? "捷画 JieDraw（热键已停用）" : "捷画 JieDraw（" + hotkey + "）";

    private static string FormatOpenLabel(string hotkey) =>
        string.IsNullOrEmpty(hotkey) ? "打开画板" : "打开画板（" + hotkey + "）";

    public void Dispose()
    {
        try
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        catch { }
    }
}
