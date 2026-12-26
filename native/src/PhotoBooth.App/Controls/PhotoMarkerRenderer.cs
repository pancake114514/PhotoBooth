using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Rendering;
using Mapsui.Rendering.Skia.SkiaStyles;
using Mapsui.Styles;
using PhotoBooth.Core.Models;
using PhotoBooth.Core.Services;
using SkiaSharp;

namespace PhotoBooth.App.Controls;

/// <summary>
/// 自定义圆形缩略图照片标记样式（单张或聚合簇）
/// </summary>
public sealed class PhotoMarkerStyle : IStyle
{
    public double MinVisible { get; set; }
    public double MaxVisible { get; set; } = double.MaxValue;
    public bool Enabled { get; set; } = true;
    public float Opacity { get; set; } = 1f;

    public required PhotoItem CoverPhoto { get; init; }
    public int ClusterCount { get; init; } = 1;
}

/// <summary>
/// 在 Mapsui Skia 画布上直接绘制 44px 白色描边圆形缩略图 + 阴影 + 聚合数字角标（零 BitmapRegistry 泄漏）
/// </summary>
public sealed class PhotoMarkerStyleRenderer : ISkiaStyleRenderer
{
    // 缓存不可变 Skia 资源，避免每帧每个标记（含 MapInfo 命中测试）重复分配并泄漏非托管句柄
    private static readonly SKMaskFilter ShadowBlurFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 3.5f);
    private static readonly SKTypeface BadgeTypeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold);

    private readonly TwoTierThumbManager _thumbs;
    private readonly Action? _onThumbReady;

    public PhotoMarkerStyleRenderer(TwoTierThumbManager thumbs, Action? onThumbReady)
    {
        _thumbs = thumbs;
        _onThumbReady = onThumbReady;
    }

    public bool Draw(
        SKCanvas canvas,
        Viewport viewport,
        ILayer layer,
        IFeature feature,
        IStyle style,
        IRenderCache renderCache,
        long iteration)
    {
        if (style is not PhotoMarkerStyle pms || feature is not PointFeature pf) return false;

        var screen = viewport.WorldToScreen(pf.Point);
        var cx = (float)screen.X;
        var cy = (float)screen.Y;
        const float radius = 22f;

        if (cx + radius + 16 < 0 || cy + radius + 16 < 0 ||
            cx - radius - 16 > viewport.Width || cy - radius - 16 > viewport.Height)
        {
            return true;
        }

        // 1. 柔和阴影
        using (var shadowPaint = new SKPaint
        {
            Color = new SKColor(0, 0, 0, 145),
            IsAntialias = true,
            MaskFilter = ShadowBlurFilter
        })
        {
            canvas.DrawCircle(cx, cy + 1.5f, radius, shadowPaint);
        }

        // 2. 圆形底色与缩略图裁切绘制
        var photo = pms.CoverPhoto;
        var key = photo.ThumbPath ?? ThumbPaths.ComputeThumbFileName(photo.Path);
        var (shared, _) = _thumbs.TryGetMemoryImage(key);
        if (shared is null)
        {
            _thumbs.RequestLoad(key, photo.Path, loadHd: true, CancellationToken.None);
        }

        canvas.Save();
        using (var clipPath = new SKPath())
        {
            clipPath.AddCircle(cx, cy, radius - 1f);
            canvas.ClipPath(clipPath, antialias: true);

            using (var bgPaint = new SKPaint { Color = new SKColor(0x2a, 0x2a, 0x2d), IsAntialias = true })
            {
                canvas.DrawCircle(cx, cy, radius, bgPaint);
            }

            if (shared is not null)
            {
                var skImg = shared.TryAcquire(out var ok);
                if (ok && skImg is not null)
                {
                    try
                    {
                        float sw = skImg.Width;
                        float sh = skImg.Height;
                        var crop = Math.Min(sw, sh);
                        var src = new SKRect((sw - crop) / 2f, (sh - crop) / 2f, (sw + crop) / 2f, (sh + crop) / 2f);
                        var dst = new SKRect(cx - radius, cy - radius, cx + radius, cy + radius);
                        using var imgPaint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium };
                        canvas.DrawImage(skImg, src, dst, imgPaint);
                    }
                    finally
                    {
                        shared.Release();
                    }
                }
            }
        }
        canvas.Restore();

        // 3. 2px 白色外描边（与截图完全一致）
        using (var borderPaint = new SKPaint
        {
            Color = SKColors.White,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.2f,
            IsAntialias = true
        })
        {
            canvas.DrawCircle(cx, cy, radius - 0.5f, borderPaint);
        }

        // 4. 聚合数量角标（>1 张时显示在右上角）
        if (pms.ClusterCount > 1)
        {
            var text = pms.ClusterCount > 999 ? "999+" : pms.ClusterCount.ToString();
            using var textPaint = new SKPaint
            {
                Color = SKColors.White,
                IsAntialias = true,
                TextSize = 11f,
                Typeface = BadgeTypeface
            };
            var tw = textPaint.MeasureText(text);
            var pillW = Math.Max(20f, tw + 10f);
            const float pillH = 18f;
            var px = cx + radius - pillW * 0.55f;
            var py = cy - radius - 3f;
            var pillRect = new SKRect(px, py, px + pillW, py + pillH);

            using var pillBg = new SKPaint { Color = new SKColor(0x29, 0x97, 0xff), IsAntialias = true };
            using var pillRing = new SKPaint
            {
                Color = SKColors.White,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.5f,
                IsAntialias = true
            };
            canvas.DrawRoundRect(pillRect, pillH / 2f, pillH / 2f, pillBg);
            canvas.DrawRoundRect(pillRect, pillH / 2f, pillH / 2f, pillRing);
            canvas.DrawText(text, px + (pillW - tw) / 2f, py + 13f, textPaint);
        }

        _ = _onThumbReady;
        return true;
    }
}
