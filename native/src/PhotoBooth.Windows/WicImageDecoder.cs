using System.IO;
using System.Runtime.InteropServices;
using PhotoBooth.Core.Services;
using SkiaSharp;

namespace PhotoBooth.Windows;

/// <summary>
/// 纯原生混合图像解码器（零 WPF 依赖）：
/// - JPG/PNG/WebP/GIF/BMP 优先走 SkiaSharp SKCodec（libjpeg-turbo SIMD 1/N shrink-on-load）；
/// - HEIC/HEIF/AVIF/TIFF 走 Windows 原生 WIC COM（IWICImagingFactory / windowscodecs.dll，直接调用系统硬件扩展）。
/// </summary>
public sealed class WicImageDecoder : IImageDecoder
{
    private static readonly HashSet<string> WicPreferredExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".heic",
        ".heif",
        ".avif",
        ".tif",
        ".tiff"
    };

    public DecodedImage? Decode(string filePath, int? maxLongEdge = null)
    {
        if (!File.Exists(filePath)) return null;
        var ext = Path.GetExtension(filePath);

        if (!WicPreferredExts.Contains(ext))
        {
            var viaSkia = TryDecodeWithSkia(filePath, maxLongEdge);
            if (viaSkia is not null) return viaSkia;
        }

        return TryDecodeWithWic(filePath, maxLongEdge) ?? TryDecodeWithSkia(filePath, maxLongEdge);
    }

    public SKBitmap? DecodeBytes(ReadOnlySpan<byte> data, int? maxLongEdge = null)
    {
        if (data.IsEmpty) return null;
        try
        {
            using var skData = SKData.CreateCopy(data);
            using var codec = SKCodec.Create(skData);
            if (codec is null) return null;
            return DecodeCodecOriented(codec, maxLongEdge)?.Bitmap;
        }
        catch
        {
            return null;
        }
    }

    public byte[]? EncodeJpeg(SKBitmap bitmap, int maxLongEdge, int quality)
    {
        if (bitmap.Width <= 0 || bitmap.Height <= 0) return null;
        SKBitmap? resized = null;
        try
        {
            var target = bitmap;
            var longest = Math.Max(bitmap.Width, bitmap.Height);
            if (maxLongEdge > 0 && longest > maxLongEdge)
            {
                var scale = (double)maxLongEdge / longest;
                var w = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
                var h = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
                var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
                resized = bitmap.Resize(info, SKFilterQuality.Medium);
                if (resized is not null) target = resized;
            }

            using var image = SKImage.FromBitmap(target);
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 40, 98));
            return encoded?.ToArray();
        }
        finally
        {
            resized?.Dispose();
        }
    }

    // ---------- SkiaSharp SKCodec (libjpeg-turbo SIMD) ----------

    private static DecodedImage? TryDecodeWithSkia(string filePath, int? maxLongEdge)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var codec = SKCodec.Create(stream);
            if (codec is null) return null;
            return DecodeCodecOriented(codec, maxLongEdge);
        }
        catch
        {
            return null;
        }
    }

    private static DecodedImage? DecodeCodecOriented(SKCodec codec, int? maxLongEdge)
    {
        var rawInfo = codec.Info;
        if (rawInfo.Width <= 0 || rawInfo.Height <= 0) return null;

        var origin = codec.EncodedOrigin;
        var rotated90 = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var origW = rotated90 ? rawInfo.Height : rawInfo.Width;
        var origH = rotated90 ? rawInfo.Width : rawInfo.Height;

        var decodeW = rawInfo.Width;
        var decodeH = rawInfo.Height;
        if (maxLongEdge is > 0)
        {
            var rawLongest = Math.Max(rawInfo.Width, rawInfo.Height);
            if (rawLongest > maxLongEdge.Value)
            {
                var desiredScale = (float)maxLongEdge.Value / rawLongest;
                var scaled = codec.GetScaledDimensions(desiredScale);
                if (scaled.Width > 0 && scaled.Height > 0)
                {
                    decodeW = scaled.Width;
                    decodeH = scaled.Height;
                }
            }
        }

        var decodeInfo = new SKImageInfo(decodeW, decodeH, SKColorType.Bgra8888, SKAlphaType.Premul);
        var rawBmp = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, rawBmp.GetPixels());
        if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
        {
            rawBmp.Dispose();
            return null;
        }

        var oriented = ApplyOrigin(rawBmp, origin);
        if (!ReferenceEquals(oriented, rawBmp)) rawBmp.Dispose();

        if (maxLongEdge is > 0)
        {
            var longest = Math.Max(oriented.Width, oriented.Height);
            if (longest > maxLongEdge.Value)
            {
                var scale = (double)maxLongEdge.Value / longest;
                var tw = Math.Max(1, (int)Math.Round(oriented.Width * scale));
                var th = Math.Max(1, (int)Math.Round(oriented.Height * scale));
                var resized = oriented.Resize(new SKImageInfo(tw, th, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.Medium);
                if (resized is not null)
                {
                    oriented.Dispose();
                    oriented = resized;
                }
            }
        }

        return new DecodedImage(oriented, origW, origH);
    }

    private static SKBitmap ApplyOrigin(SKBitmap src, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default) return src;

        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var dstW = swap ? src.Height : src.Width;
        var dstH = swap ? src.Width : src.Height;
        var dst = new SKBitmap(new SKImageInfo(dstW, dstH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(dst);

        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Scale(-1, 1);
                canvas.Translate(-src.Width, 0);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.RotateDegrees(180, dstW / 2f, dstH / 2f);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Scale(1, -1);
                canvas.Translate(0, -src.Height);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(dstW, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(dstW, dstH);
                canvas.RotateDegrees(270);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, dstH);
                canvas.RotateDegrees(270);
                break;
        }

        canvas.DrawBitmap(src, 0, 0);
        canvas.Flush();
        return dst;
    }

    // ---------- Windows 原生 WIC COM（IWICImagingFactory） ----------

    private static readonly Guid ClsidWicImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid GuidWicPixelFormat32bppPbgra = new("6fddc324-4e03-4bfe-b185-3d77768dc910");

    public static DecodedImage? TryDecodeWithWic(string filePath, int? maxLongEdge)
    {
        IWICImagingFactory? factory = null;
        IWICBitmapDecoder? decoder = null;
        IWICBitmapFrameDecode? frame = null;
        IWICBitmapScaler? scaler = null;
        IWICBitmapFlipRotator? rotator = null;
        IWICFormatConverter? converter = null;

        try
        {
            var factoryType = Type.GetTypeFromCLSID(ClsidWicImagingFactory);
            if (factoryType is null) return null;
            factory = (IWICImagingFactory?)Activator.CreateInstance(factoryType);
            if (factory is null) return null;

            const uint GenericRead = 0x80000000;
            const uint DecodeMetadataCacheOnDemand = 0;
            factory.CreateDecoderFromFilename(filePath, nint.Zero, GenericRead, DecodeMetadataCacheOnDemand, out decoder);
            decoder.GetFrame(0, out frame);
            frame.GetSize(out var rawW, out var rawH);
            if (rawW == 0 || rawH == 0) return null;

            var orientation = ReadWicOrientation(frame);
            var rotated90 = orientation is 5 or 6 or 7 or 8;
            var origW = (int)(rotated90 ? rawH : rawW);
            var origH = (int)(rotated90 ? rawW : rawH);

            IWICBitmapSource current = frame;

            // 1. 缩放（可选）
            if (maxLongEdge is > 0)
            {
                var longest = Math.Max(rawW, rawH);
                if (longest > maxLongEdge.Value)
                {
                    var scale = (double)maxLongEdge.Value / longest;
                    var tw = Math.Max(1u, (uint)Math.Round(rawW * scale));
                    var th = Math.Max(1u, (uint)Math.Round(rawH * scale));
                    factory.CreateBitmapScaler(out scaler);
                    scaler.Initialize(current, tw, th, WicBitmapInterpolationModeFant);
                    current = scaler;
                }
            }

            // 2. EXIF 自动旋正
            var transformFlags = MapOrientationToWicTransform(orientation);
            if (transformFlags != 0)
            {
                factory.CreateBitmapFlipRotator(out rotator);
                rotator.Initialize(current, transformFlags);
                current = rotator;
            }

            // 3. 转换为 32bpp PBGRA（与 SkiaSharp Bgra8888 Premul 零转换匹配）
            factory.CreateFormatConverter(out converter);
            var targetFmt = GuidWicPixelFormat32bppPbgra;
            converter.Initialize(current, ref targetFmt, 0, nint.Zero, 0.0, 0);
            converter.GetSize(out var outW, out var outH);
            if (outW == 0 || outH == 0) return null;

            var bmp = new SKBitmap(new SKImageInfo((int)outW, (int)outH, SKColorType.Bgra8888, SKAlphaType.Premul));
            var stride = (uint)bmp.RowBytes;
            var bufSize = stride * outH;
            converter.CopyPixels(nint.Zero, stride, bufSize, bmp.GetPixels());
            return new DecodedImage(bmp, origW, origH);
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseCom(converter);
            ReleaseCom(rotator);
            ReleaseCom(scaler);
            ReleaseCom(frame);
            ReleaseCom(decoder);
            ReleaseCom(factory);
        }
    }

    private static ushort ReadWicOrientation(IWICBitmapFrameDecode frame)
    {
        IWICMetadataQueryReader? reader = null;
        try
        {
            if (frame.GetMetadataQueryReader(out reader) != 0 || reader is null) return 1;
            foreach (var q in new[] { "System.Photo.Orientation", "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}" })
            {
                var pv = new PropVariant();
                try
                {
                    if (reader.GetMetadataByName(q, ref pv) == 0)
                    {
                        var val = pv.GetUInt16();
                        if (val is >= 1 and <= 8) return val;
                    }
                }
                finally
                {
                    pv.Clear();
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(reader);
        }
        return 1;
    }

    private static uint MapOrientationToWicTransform(ushort orientation) => orientation switch
    {
        2 => 0x08,        // FlipHorizontal
        3 => 0x02,        // Rotate180
        4 => 0x10,        // FlipVertical
        5 => 0x01 | 0x08, // Rotate90 + FlipHorizontal
        6 => 0x01,        // Rotate90
        7 => 0x03 | 0x08, // Rotate270 + FlipHorizontal
        8 => 0x03,        // Rotate270
        _ => 0
    };

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }

    private const uint WicBitmapInterpolationModeFant = 2;

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public ushort UI2Val;
        [FieldOffset(8)] public uint UI4Val;

        public ushort GetUInt16() => Vt switch
        {
            18 => UI2Val,          // VT_UI2
            19 => (ushort)UI4Val,  // VT_UI4
            2 => UI2Val,           // VT_I2
            3 => (ushort)UI4Val,   // VT_I4
            _ => 0
        };

        public void Clear()
        {
            if (Vt != 0)
            {
                _ = PropVariantClear(ref this);
            }
        }

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant pvar);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapSource
    {
        void GetSize(out uint puiWidth, out uint puiHeight);
        void GetPixelFormat(out Guid pPixelFormat);
        void GetResolution(out double pDpiX, out double pDpiY);
        void CopyPalette(nint pIPalette);
        void CopyPixels(nint prc, uint cbStride, uint cbBufferSize, nint pbBuffer);
    }

    [ComImport, Guid("3B16811B-6A43-4ec9-A813-3D930C13B940"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFrameDecode : IWICBitmapSource
    {
        new void GetSize(out uint puiWidth, out uint puiHeight);
        new void GetPixelFormat(out Guid pPixelFormat);
        new void GetResolution(out double pDpiX, out double pDpiY);
        new void CopyPalette(nint pIPalette);
        new void CopyPixels(nint prc, uint cbStride, uint cbBufferSize, nint pbBuffer);
        [PreserveSig] int GetMetadataQueryReader(out IWICMetadataQueryReader ppIMetadataQueryReader);
    }

    [ComImport, Guid("9EDDE9E7-8DEE-47ea-99DF-E6FAF2ED44BF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapDecoder
    {
        void QueryCapability(nint pIStream, out uint pdwCapability);
        void Initialize(nint pIStream, uint cacheOptions);
        void GetContainerFormat(out Guid pguidContainerFormat);
        void GetDecoderInfo(out nint ppIDecoderInfo);
        void CopyPalette(nint pIPalette);
        void GetMetadataQueryReader(out nint ppIMetadataQueryReader);
        void GetPreview(out nint ppIBitmapSource);
        void GetColorContexts(uint cCount, nint ppIColorContexts, out uint pcActualCount);
        void GetThumbnail(out nint ppIThumbnail);
        void GetFrameCount(out uint pCount);
        void GetFrame(uint index, out IWICBitmapFrameDecode ppIBitmapFrame);
    }

    [ComImport, Guid("00000302-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapScaler : IWICBitmapSource
    {
        new void GetSize(out uint puiWidth, out uint puiHeight);
        new void GetPixelFormat(out Guid pPixelFormat);
        new void GetResolution(out double pDpiX, out double pDpiY);
        new void CopyPalette(nint pIPalette);
        new void CopyPixels(nint prc, uint cbStride, uint cbBufferSize, nint pbBuffer);
        void Initialize(IWICBitmapSource pISource, uint uiWidth, uint uiHeight, uint mode);
    }

    [ComImport, Guid("5009834F-2D6A-41ce-9E1B-17C5AFF7A782"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFlipRotator : IWICBitmapSource
    {
        new void GetSize(out uint puiWidth, out uint puiHeight);
        new void GetPixelFormat(out Guid pPixelFormat);
        new void GetResolution(out double pDpiX, out double pDpiY);
        new void CopyPalette(nint pIPalette);
        new void CopyPixels(nint prc, uint cbStride, uint cbBufferSize, nint pbBuffer);
        void Initialize(IWICBitmapSource pISource, uint options);
    }

    [ComImport, Guid("00000301-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICFormatConverter : IWICBitmapSource
    {
        new void GetSize(out uint puiWidth, out uint puiHeight);
        new void GetPixelFormat(out Guid pPixelFormat);
        new void GetResolution(out double pDpiX, out double pDpiY);
        new void CopyPalette(nint pIPalette);
        new void CopyPixels(nint prc, uint cbStride, uint cbBufferSize, nint pbBuffer);
        void Initialize(IWICBitmapSource pISource, ref Guid dstFormat, uint dither, nint pIPalette, double alphaThresholdPercent, uint paletteTranslate);
    }

    [ComImport, Guid("30989668-E1C9-4597-B395-458EEDB808DF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICMetadataQueryReader
    {
        void GetContainerFormat(out Guid pguidContainerFormat);
        void GetLocation(uint cchMaxLength, nint wzNamespace, out uint pcchActualLength);
        [PreserveSig] int GetMetadataByName([MarshalAs(UnmanagedType.LPWStr)] string wzName, ref PropVariant pvarValue);
    }

    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICImagingFactory
    {
        void CreateDecoderFromFilename(
            [MarshalAs(UnmanagedType.LPWStr)] string wzFilename,
            nint pguidVendor,
            uint dwDesiredAccess,
            uint metadataOptions,
            out IWICBitmapDecoder ppIDecoder);
        void CreateDecoderFromStream(nint pIStream, nint pguidVendor, uint metadataOptions, out IWICBitmapDecoder ppIDecoder);
        void CreateDecoderFromFileHandle(nint hFile, nint pguidVendor, uint metadataOptions, out IWICBitmapDecoder ppIDecoder);
        void CreateComponentInfo(ref Guid clsidComponent, out nint ppIInfo);
        void CreateDecoder(ref Guid guidContainerFormat, nint pguidVendor, out IWICBitmapDecoder ppIDecoder);
        void CreateEncoder(ref Guid guidContainerFormat, nint pguidVendor, out nint ppIEncoder);
        void CreatePalette(out nint ppIPalette);
        void CreateFormatConverter(out IWICFormatConverter ppIFormatConverter);
        void CreateBitmapScaler(out IWICBitmapScaler ppIBitmapScaler);
        void CreateBitmapClipper(out nint ppIBitmapClipper);
        void CreateBitmapFlipRotator(out IWICBitmapFlipRotator ppIBitmapFlipRotator);
    }
}
