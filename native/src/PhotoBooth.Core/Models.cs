using System.Text.Json.Serialization;

namespace PhotoBooth.Core.Models;

public sealed record FolderItem(
    long Id,
    string Path,
    string Name,
    int PhotoCount
);

public sealed record PhotoItem(
    long Id,
    long FolderId,
    string Path,
    string Filename,
    long? Size,
    long? Mtime,
    int? Width,
    int? Height,
    string? Format,
    string? ThumbPath,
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
    double? GpsAlt,
    int Rating,
    int Favorite
)
{
    public bool IsFavorite => Favorite == 1;
    public bool HasGps => GpsLat.HasValue && GpsLng.HasValue;
}

public enum SortBy
{
    TakenDesc,
    TakenAsc,
    Filename
}

public sealed record PhotoListOptions(
    bool FavoriteOnly = false,
    int? ExactRating = null,
    int? MinRating = null,
    SortBy SortBy = SortBy.TakenDesc,
    string? Search = null,
    bool SkipCount = false
);

public sealed record PhotoPage(
    IReadOnlyList<PhotoItem> Photos,
    int Total
);

/// <summary>虚拟网格常驻内存轻量索引（2 万张仅 ~1.4MB），狂拖进度条全程零 SQLite OFFSET 查询</summary>
public readonly record struct GridIndexItem(
    long Id,
    string ThumbKey,
    byte Rating,
    bool IsFavorite,
    int YearMonth = 0,
    char SortInitial = '\0'
);

public sealed record GpsPhotoList(
    IReadOnlyList<PhotoItem> Photos,
    int Total
);

public sealed record ScanProgress(
    long FolderId,
    string Phase,
    int Done,
    int Total,
    string? Message = null
);

public sealed record StorageStats(
    long ThumbsBytes,
    int ThumbsCount,
    long AtlasBytes,
    int AtlasCount,
    long PreviewsBytes,
    int PreviewsCount,
    long DbBytes,
    string CacheDir,
    string DefaultCacheDir
);

public sealed record CacheMigrationProgress(
    string Phase,
    int Done,
    int Total,
    long CopiedBytes,
    long TotalBytes,
    string? Message = null
);

/// <summary>
/// 100% 兼容 Electron 版 settings.json 的字段名与取值
/// </summary>
public sealed class AppSettings
{
    [JsonPropertyName("theme")]
    public string Theme { get; set; } = "dark";

    [JsonPropertyName("lightboxWheelMode")]
    public string LightboxWheelMode { get; set; } = "zoom";

    [JsonPropertyName("lightboxDoubleClick")]
    public string LightboxDoubleClick { get; set; } = "fullscreen";

    [JsonPropertyName("slideshowInterval")]
    public int SlideshowInterval { get; set; } = 3000;

    [JsonPropertyName("slideshowLoop")]
    public bool SlideshowLoop { get; set; }

    [JsonPropertyName("lightboxSidePanelMode")]
    public string LightboxSidePanelMode { get; set; } = "open";

    [JsonPropertyName("lightboxSideOpen")]
    public bool LightboxSideOpen { get; set; } = true;

    [JsonPropertyName("defaultBasemap")]
    public string DefaultBasemap { get; set; } = "amap";

    [JsonPropertyName("lastBasemap")]
    public string LastBasemap { get; set; } = "amap";

    [JsonPropertyName("osmProxyMode")]
    public string OsmProxyMode { get; set; } = "system";

    [JsonPropertyName("osmProxyUrl")]
    public string OsmProxyUrl { get; set; } = "";

    [JsonPropertyName("autoScanOnStartup")]
    public string AutoScanOnStartup { get; set; } = "off";

    [JsonPropertyName("previewCacheLimitMb")]
    public int PreviewCacheLimitMb { get; set; } = 200;

    [JsonPropertyName("diskIoMode")]
    public string DiskIoMode { get; set; } = "balanced";

    [JsonPropertyName("cacheDir")]
    public string CacheDir { get; set; } = "";

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}
