using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JieDraw;

/// <summary>应用设置（%APPDATA%\JieDraw\settings.json）。</summary>
public sealed class AppSettings
{
    public string Hotkey { get; set; } = "Alt+Q";
    public string PenColor { get; set; } = "#1A1A1A";
    /// <summary>色板末格的自定义颜色；空 = 尚未取色。</summary>
    public string CustomColor { get; set; } = "";
    public int PenSize { get; set; } = 4;
    public bool Topmost { get; set; } = true;
    /// <summary>导出目录；空 = 默认 图片\JieDraw\。</summary>
    public string SaveDir { get; set; } = "";

    /// <summary>导出 PNG 是否透明背景（无选中复制/保存时生效）。</summary>
    public bool TransparentExport { get; set; } = false;

    /// <summary>画布底纹：white（纯白）/ grid（方格）/ dot（点阵）/ dark（深色黑板）。</summary>
    public string CanvasBackground { get; set; } = "white";

    /// <summary>更新检查地址；空 = 不检查。支持 http(s):// 与 file://。</summary>
    public string UpdateUrl { get; set; } = "";

    /// <summary>快捷键唤醒：开始菜单 .lnk 热键（Ctrl+Alt+Q），未运行时按下由系统启动。
    /// 默认开——配合"开机自启默认关"，实现不占后台也能快捷键唤起。</summary>
    public bool WakeHotkey { get; set; } = true;

    // 窗口几何记忆（WPF 逻辑单位；null = 从未保存，走居中）
    public double? WinLeft { get; set; }
    public double? WinTop { get; set; }
    public double? WinWidth { get; set; }
    public double? WinHeight { get; set; }
    public bool WinMaximized { get; set; }
}

/// <summary>草稿里的一张画布图片。Number = 序号标记的数字（普通图片为 null）。</summary>
internal sealed record DraftImageMeta(string File, double Left, double Top, double Width, double Height, int? Number = null);

/// <summary>编译期源生成 JSON 上下文：零运行时反射与动态代码生成，显著降低冷启动首帧耗时。</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(List<DraftImageMeta>))]
internal partial class AppJsonContext : JsonSerializerContext { }

public static class SettingsStore
{
    private static readonly AppJsonContext SaveContext = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping // + 号不被转义成 \uXXXX，保持文件人类可读
    });

    /// <summary>数据目录。无窗口回归（test/headless）经 InternalsVisibleTo 改指到临时目录，不碰真实的设置、草稿与日志。</summary>
    public static string Dir { get; internal set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JieDraw");

    private static string FilePath => Path.Combine(Dir, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize(File.ReadAllText(FilePath), AppJsonContext.Default.AppSettings);
                if (s is not null) return s;
            }
        }
        catch
        {
            // 设置损坏时回落默认值
        }
        return new AppSettings();
    }

    public static void Save(AppSettings s)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(s, SaveContext.AppSettings));
        }
        catch
        {
            // 写失败不打断交互，下次修改再写
        }
    }
}
