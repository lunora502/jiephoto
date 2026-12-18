using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace JieDraw;

/// <summary>
/// 画布区域 → 物理像素裁剪（「复制区域」用）。纯计算、不依赖窗口，
/// 供无窗口回归（test/headless）直接验证换算。
/// </summary>
internal static class RegionCrop
{
    /// <summary>
    /// 把画布 DIP 区域换算成已渲染画布位图里的像素矩形：向外取整到被区域擦到的整像素
    /// （框内可见内容不丢边），并裁到位图范围内。返回 null = 与画布没有交集。
    /// </summary>
    internal static Int32Rect? ToPixelRect(Rect regionDip, Matrix transformToDevice, int pixelWidth, int pixelHeight)
    {
        var tl = transformToDevice.Transform(regionDip.TopLeft);
        var br = transformToDevice.Transform(regionDip.BottomRight);
        int x0 = Math.Clamp((int)Math.Floor(tl.X), 0, pixelWidth);
        int y0 = Math.Clamp((int)Math.Floor(tl.Y), 0, pixelHeight);
        int x1 = Math.Clamp((int)Math.Ceiling(br.X), 0, pixelWidth);
        int y1 = Math.Clamp((int)Math.Ceiling(br.Y), 0, pixelHeight);
        return x1 - x0 >= 1 && y1 - y0 >= 1 ? new Int32Rect(x0, y0, x1 - x0, y1 - y0) : null;
    }

    /// <summary>从整画布渲染结果里裁出一块区域；返回 null = 区域与画布没有交集。</summary>
    internal static BitmapSource? Crop(BitmapSource full, Rect regionDip, Matrix transformToDevice)
    {
        var rect = ToPixelRect(regionDip, transformToDevice, full.PixelWidth, full.PixelHeight);
        return rect is null ? null : new CroppedBitmap(full, rect.Value);
    }
}
