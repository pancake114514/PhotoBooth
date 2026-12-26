using System.Globalization;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Tiff;
using MetadataExtractor.IO;

namespace PhotoBooth.Core.Services;

public sealed record ParsedExif(
    long? TakenAt,
    string? Make,
    string? Model,
    string? Lens,
    double? FNumber,
    int? Iso,
    string? Exposure,
    double? FocalLength,
    double? GpsLat,
    double? GpsLng,
    double? GpsAlt
)
{
    public static readonly ParsedExif Empty = new(null, null, null, null, null, null, null, null, null, null, null);

    public bool HasUsefulData =>
        GpsLat.HasValue || TakenAt.HasValue || !string.IsNullOrEmpty(Make) || !string.IsNullOrEmpty(Model);
}

/// <summary>
/// 纯托管 EXIF / GPS 解析器，并内建苹果 10-bit HDR HEIC（ftypheix）内嵌 TIFF 块兜底提取
/// </summary>
public static class ExifReader
{
    private static readonly byte[] ExifTiffMm = [0x45, 0x78, 0x69, 0x66, 0x00, 0x00, 0x4d, 0x4d, 0x00, 0x2a];
    private static readonly byte[] ExifTiffIi = [0x45, 0x78, 0x69, 0x66, 0x00, 0x00, 0x49, 0x49, 0x2a, 0x00];
    private const int ProbeChunkBytes = 256 * 1024;
    private const int MaxTiffSliceBytes = 128 * 1024;
    private const long MaxFullScanBytes = 16 * 1024 * 1024;

    public static ParsedExif Parse(string filePath)
    {
        ParsedExif? direct = null;
        try
        {
            var dirs = ImageMetadataReader.ReadMetadata(filePath);
            direct = ExtractFromDirectories(dirs);
            if (direct.HasUsefulData && direct.GpsLat.HasValue)
            {
                return direct;
            }
        }
        catch
        {
            // 部分特殊 HEIC/HEIX 盒结构可能抛异常，走下方内嵌 TIFF 兜底
        }

        var fallback = TryParseEmbeddedTiff(filePath);
        if (fallback is not null)
        {
            if (fallback.GpsLat.HasValue || direct is null || !direct.HasUsefulData)
            {
                return fallback;
            }
        }

        return direct ?? ParsedExif.Empty;
    }

    public static List<int> FindExifTiffOffsets(ReadOnlySpan<byte> data)
    {
        var offsets = new List<int>();
        var pos = 0;
        while (pos < data.Length)
        {
            var slice = data[pos..];
            var i1 = slice.IndexOf(ExifTiffMm);
            var i2 = slice.IndexOf(ExifTiffIi);
            var idx = i1 >= 0 && i2 >= 0 ? Math.Min(i1, i2) : Math.Max(i1, i2);
            if (idx < 0) break;
            offsets.Add(pos + idx + 6); // 跳过 "Exif\0\0"
            pos += idx + 10;
        }
        return offsets;
    }

    private static ParsedExif? TryParseEmbeddedTiff(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var size = fs.Length;
            if (size <= 0) return null;

            var headLen = (int)Math.Min(size, ProbeChunkBytes);
            var headBuf = new byte[headLen];
            var headRead = ReadExact(fs, headBuf);
            var fromHead = ParseTiffBlocks(headBuf.AsSpan(0, headRead));
            if (fromHead is not null && (fromHead.GpsLat.HasValue || size <= ProbeChunkBytes))
            {
                return fromHead;
            }

            if (size > ProbeChunkBytes)
            {
                var tailLen = (int)Math.Min(size - headLen, ProbeChunkBytes);
                var tailBuf = new byte[tailLen];
                fs.Seek(size - tailLen, SeekOrigin.Begin);
                var tailRead = ReadExact(fs, tailBuf);
                var fromTail = ParseTiffBlocks(tailBuf.AsSpan(0, tailRead));
                if (fromTail is not null && fromTail.GpsLat.HasValue) return fromTail;
                if (fromHead is null && fromTail is not null) return fromTail;
            }

            if (fromHead is null && size > ProbeChunkBytes * 2 && size <= MaxFullScanBytes)
            {
                fs.Seek(0, SeekOrigin.Begin);
                var full = new byte[size];
                var fullRead = ReadExact(fs, full);
                return ParseTiffBlocks(full.AsSpan(0, fullRead));
            }

            return fromHead;
        }
        catch
        {
            return null;
        }
    }

    private static int ReadExact(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer, total, buffer.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static ParsedExif? ParseTiffBlocks(ReadOnlySpan<byte> buf)
    {
        var offsets = FindExifTiffOffsets(buf);
        ParsedExif? best = null;
        foreach (var off in offsets)
        {
            var len = Math.Min(buf.Length - off, MaxTiffSliceBytes);
            if (len < 16) continue;
            try
            {
                var slice = buf.Slice(off, len).ToArray();
                var dirs = new List<MetadataExtractor.Directory>();
                var reader = new ByteArrayReader(slice);
                TiffReader.ProcessTiff(reader, new ExifTiffHandler(dirs, exifStartOffset: 0));
                var parsed = ExtractFromDirectories(dirs);
                if (parsed.GpsLat.HasValue) return parsed;
                if (best is null && parsed.HasUsefulData) best = parsed;
            }
            catch
            {
                // 跳过无效或辅助图像 EXIF 块
            }
        }
        return best;
    }

    private static ParsedExif ExtractFromDirectories(IReadOnlyList<MetadataExtractor.Directory> dirs)
    {
        var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
        var subIfd = dirs.OfType<ExifSubIfdDirectory>().FirstOrDefault();
        var gps = dirs.OfType<GpsDirectory>().FirstOrDefault();

        long? takenAt = null;
        if (subIfd is not null && subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out var dt))
        {
            takenAt = new DateTimeOffset(dt).ToUnixTimeMilliseconds();
        }

        var make = CleanString(ifd0?.GetString(ExifDirectoryBase.TagMake));
        var model = CleanString(ifd0?.GetString(ExifDirectoryBase.TagModel));
        var lens = CleanString(subIfd?.GetString(ExifDirectoryBase.TagLensModel));

        double? fnumber = null;
        if (subIfd is not null && subIfd.TryGetDouble(ExifDirectoryBase.TagFNumber, out var fn) && double.IsFinite(fn) && fn > 0)
        {
            fnumber = fn;
        }

        int? iso = null;
        if (subIfd is not null && subIfd.TryGetInt32(ExifDirectoryBase.TagIsoEquivalent, out var isoVal) && isoVal > 0)
        {
            iso = isoVal;
        }

        string? exposure = null;
        if (subIfd is not null && subIfd.TryGetDouble(ExifDirectoryBase.TagExposureTime, out var exp) && double.IsFinite(exp) && exp > 0)
        {
            exposure = FormatExposure(exp);
        }

        double? focalLength = null;
        if (subIfd is not null && subIfd.TryGetDouble(ExifDirectoryBase.TagFocalLength, out var fl) && double.IsFinite(fl) && fl > 0)
        {
            focalLength = Math.Round(fl * 100.0) / 100.0;
        }

        double? gpsLat = null;
        double? gpsLng = null;
        double? gpsAlt = null;
        if (gps is not null)
        {
            var loc = gps.GetGeoLocation();
            if (loc is not null && !loc.IsZero && Math.Abs(loc.Latitude) <= 90 && Math.Abs(loc.Longitude) <= 180)
            {
                gpsLat = loc.Latitude;
                gpsLng = loc.Longitude;
            }
            if (gps.TryGetDouble(GpsDirectory.TagAltitude, out var alt) && double.IsFinite(alt))
            {
                var altRef = gps.TryGetInt32(GpsDirectory.TagAltitudeRef, out var r) ? r : 0;
                gpsAlt = altRef == 1 ? -alt : alt;
            }
        }

        return new ParsedExif(takenAt, make, model, lens, fnumber, iso, exposure, focalLength, gpsLat, gpsLng, gpsAlt);
    }

    public static string FormatExposure(double seconds)
    {
        if (seconds < 1.0)
        {
            return $"1/{Math.Round(1.0 / seconds)}s";
        }
        return $"{seconds.ToString("G", CultureInfo.InvariantCulture)}s";
    }

    private static string? CleanString(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return s.Replace("\0", "").Trim();
    }
}
