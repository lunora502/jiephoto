using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace JieDraw;

/// <summary>
/// 剪贴板多源图片解析器：
/// 1) 原生 PNG 流（保留透明通道，适配浏览器/聊天软件/设计工具）
/// 2) 标准系统位图（WPF Clipboard.GetImage，失败时回退 WinForms 位图适配 DIBV5）
/// 3) 文件复制（FileDrop，适配资源管理器 Ctrl+C 图片文件）
/// 带异步退避重试，避免剪贴板瞬时被占时抛 COMException 或阻塞 UI 线程。
/// </summary>
internal static class ClipboardImageHelper
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp"
    };

    public static bool IsSupportedImageFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return ImageExtensions.Contains(ext) && File.Exists(path);
    }

    public sealed record ReadResult(List<BitmapSource> Images, bool ClipboardBusy);

    /// <summary>精确检测剪贴板是否包含本应用复制的 ISF 矢量笔迹（避免 InkCanvas.CanPaste 被文本/XAML 误触发）。</summary>
    public static bool ContainsInkSerializedFormat()
    {
        try
        {
            return System.Windows.Clipboard.ContainsData(StrokeCollection.InkSerializedFormat);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>异步读取剪贴板图片（支持多源与瞬时占用退避重试）。</summary>
    public static async Task<ReadResult> TryGetImagesAsync()
    {
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            try
            {
                var images = ReadImagesOnce();
                return new ReadResult(images, false);
            }
            catch (COMException ex) when (attempt < 4)
            {
                AppLog.Log($"clipboard read busy, retry {attempt}: {ex.Message}");
                await Task.Delay(120 * attempt);
            }
            catch (COMException ex)
            {
                AppLog.Log("clipboard read failed (busy): " + ex.Message);
                return new ReadResult(new List<BitmapSource>(), true);
            }
        }
        return new ReadResult(new List<BitmapSource>(), true);
    }

    private static List<BitmapSource> ReadImagesOnce()
    {
        var result = new List<BitmapSource>();
        var dataObj = System.Windows.Clipboard.GetDataObject();
        if (dataObj is null) return result;

        // 1. 优先读取原生 PNG 流：保留完整 Alpha 透明通道
        if (TryReadPngStream(dataObj, "PNG", out var pngBs) ||
            TryReadPngStream(dataObj, "image/png", out pngBs))
        {
            if (pngBs is not null)
            {
                result.Add(pngBs);
                return result;
            }
        }

        // 2. 标准系统位图（截图工具 / 画图 / QQ / 浏览器位图）
        if (System.Windows.Clipboard.ContainsImage())
        {
            var bs = TryGetBitmapFromClipboard();
            if (bs is not null)
            {
                result.Add(bs);
                return result;
            }
        }

        // 3. 文件复制（资源管理器 Ctrl+C 图片文件 / 微信复制图片文件）
        if (dataObj.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            if (dataObj.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
            {
                foreach (var path in files)
                {
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    var ext = Path.GetExtension(path);
                    if (!ImageExtensions.Contains(ext) || !File.Exists(path)) continue;
                    var fileImg = TryLoadFromFile(path);
                    if (fileImg is not null) result.Add(fileImg);
                }
            }
        }

        return result;
    }

    private static bool TryReadPngStream(System.Windows.IDataObject dataObj, string format, out BitmapSource? bitmap)
    {
        bitmap = null;
        try
        {
            if (!dataObj.GetDataPresent(format, false)) return false;
            var raw = dataObj.GetData(format, false);
            byte[]? bytes = raw switch
            {
                MemoryStream ms => ms.ToArray(),
                Stream s => ReadAllBytes(s),
                byte[] b => b,
                _ => null
            };
            if (bytes is null || bytes.Length < 16) return false;
            bitmap = DecodeBytes(bytes);
            return bitmap is not null;
        }
        catch (COMException)
        {
            throw; // 交给外层重试
        }
        catch (Exception ex)
        {
            AppLog.Log($"clipboard png({format}) decode skipped: {ex.Message}");
            return false;
        }
    }

    private static BitmapSource? TryGetBitmapFromClipboard()
    {
        try
        {
            var bs = System.Windows.Clipboard.GetImage();
            if (bs is not null && bs.PixelWidth >= 5 && bs.PixelHeight >= 5)
            {
                bs.Freeze();
                return bs;
            }
        }
        catch (COMException)
        {
            throw; // 交给外层重试
        }
        catch (Exception ex)
        {
            AppLog.Log("wpf Clipboard.GetImage fallback: " + ex.Message);
        }

        // 回退 WinForms Clipboard.GetImage（兼容部分 WPF 无法解码的 DIBV5 位图）
        try
        {
            using var wfImg = System.Windows.Forms.Clipboard.GetImage();
            if (wfImg is System.Drawing.Bitmap bmp && bmp.Width >= 5 && bmp.Height >= 5)
                return FromDrawingBitmap(bmp);
        }
        catch (COMException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Log("winforms Clipboard.GetImage failed: " + ex.Message);
        }
        return null;
    }

    /// <summary>从磁盘读取图片并立即脱钩文件句柄（避免锁定原文件）。</summary>
    public static BitmapSource? TryLoadFromFile(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            return DecodeBytes(bytes);
        }
        catch (Exception ex)
        {
            AppLog.Log($"image file load failed ({path}): {ex.Message}");
            return null;
        }
    }

    /// <summary>从字节数组解码任意 WIC 支持的图片格式，返回已 Freeze 的 BitmapSource。</summary>
    public static BitmapSource? DecodeBytes(byte[] bytes)
    {
        if (bytes.Length < 8) return null;
        using var ms = new MemoryStream(bytes);
        var decoder = BitmapDecoder.Create(
            ms,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0) return null;
        var frame = decoder.Frames[0];
        if (frame.PixelWidth < 5 || frame.PixelHeight < 5) return null;
        frame.Freeze();
        return frame;
    }

    /// <summary>将 GDI Bitmap 安全转换为已 Freeze 的 WPF BitmapSource（立即释放 HBITMAP）。</summary>
    public static BitmapSource FromDrawingBitmap(System.Drawing.Bitmap bmp)
    {
        var hBmp = bmp.GetHbitmap();
        try
        {
            var bs = Imaging.CreateBitmapSourceFromHBitmap(
                hBmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bs.Freeze();
            return bs;
        }
        finally
        {
            DeleteObject(hBmp);
        }
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        if (stream.CanSeek) stream.Position = 0;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
