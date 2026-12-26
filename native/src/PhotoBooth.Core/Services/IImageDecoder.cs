using SkiaSharp;

namespace PhotoBooth.Core.Services;

public sealed record DecodedImage(SKBitmap Bitmap, int OriginalWidth, int OriginalHeight);

/// <summary>
/// 跨层图像解码接口：常规格式走 SkiaSharp SIMD，HEIC/HEIF/AVIF/TIFF 走 Windows 原生 WIC 硬件解码
/// </summary>
public interface IImageDecoder
{
    /// <summary>
    /// 解码图片并自动应用 EXIF 方向；maxLongEdge 指定时优先触发硬件/编解码器级缩略解码（shrink-on-load）
    /// </summary>
    DecodedImage? Decode(string filePath, int? maxLongEdge = null);

    /// <summary>直接从已解码的字节流（如 thumbs/*.jpg）快速解码为指定最大边长的 SKBitmap</summary>
    SKBitmap? DecodeBytes(ReadOnlySpan<byte> data, int? maxLongEdge = null);

    /// <summary>将 SKBitmap 缩放（可选）并编码为 JPEG 字节数组</summary>
    byte[]? EncodeJpeg(SKBitmap bitmap, int maxLongEdge, int quality);
}
