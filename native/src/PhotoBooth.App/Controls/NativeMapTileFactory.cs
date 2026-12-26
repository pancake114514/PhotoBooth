using System.Net;
using BruTile;
using BruTile.Predefined;
using BruTile.Web;
using Mapsui.Layers;
using Mapsui.Projections;
using Mapsui.Tiling.Layers;
using PhotoBooth.Core.Models;
using PhotoBooth.Core.Services;
using SkiaSharp;

namespace PhotoBooth.App.Controls;

public sealed record BasemapInfo(
    string Id,
    string Name,
    bool Gcj02,
    bool DarkTileFilter,
    string Attribution);

/// <summary>
/// 纯原生 Mapsui 瓦片源工厂（零浏览器内核）：
/// - 完整支持高德街道 / 高德卫星 / OSM（支持独立 HTTP/SOCKS5 代理）/ ArcGIS（暗黑模式原生双层）；
/// - 暗黑模式下的高德/OSM 瓦片在 Skia 侧应用保色反色矩阵并写入 BruTile 内存缓存，照片标记保持真实原色。
/// </summary>
public static class NativeMapTileFactory
{
    public static readonly IReadOnlyList<BasemapInfo> Basemaps =
    [
        new("amap", "高德", Gcj02: true, DarkTileFilter: true, "© 高德地图"),
        new("amap-sat", "卫星", Gcj02: true, DarkTileFilter: false, "© 高德地图"),
        new("osm", "OSM", Gcj02: false, DarkTileFilter: true, "© OpenStreetMap"),
        new("arcgis", "ARCGIS", Gcj02: false, DarkTileFilter: false, "© Esri")
    ];

    // 复用直连 HttpClient（强制 TLS 1.2 以兼容高德瓦片服务器）
    private static readonly HttpClient DirectClient = CreateHttpClient(proxyUrl: null);
    private static readonly object OsmClientGate = new();
    private static string? _cachedOsmProxyUrl;
    private static HttpClient? _cachedOsmClient;

    // 对应 CSS: invert(1) hue-rotate(180deg) brightness(0.92) contrast(0.9) 的合成 4x5 颜色矩阵
    private static readonly SKColorFilter DarkStreetTileFilter = BuildDarkStreetColorFilter();

    private const double MaxMercatorLat = 85.05112878;

    public static BasemapInfo GetBasemapInfo(string id) =>
        Basemaps.FirstOrDefault(b => b.Id == id) ?? Basemaps[0];

    public static int GetMaxZoom(string basemapId, bool isDark) => basemapId switch
    {
        "osm" => 19,
        "arcgis" => isDark ? 16 : 18,
        _ => 18
    };

    /// <summary>返回指定底图最大原生缩放级别对应的最小 Mercator 分辨率（m/px）</summary>
    public static double GetMinResolution(string basemapId, bool isDark) =>
        156543.03392804097 / (1 << GetMaxZoom(basemapId, isDark));

    public static bool TryPhotoToMercator(PhotoItem p, bool gcj02, out double x, out double y)
    {
        x = 0;
        y = 0;
        if (!p.HasGps) return false;
        var lng = p.GpsLng!.Value;
        var lat = p.GpsLat!.Value;
        if (!double.IsFinite(lng) || !double.IsFinite(lat)) return false;
        if (Math.Abs(lng) > 180.0 || Math.Abs(lat) > 90.0) return false;

        lat = Math.Clamp(lat, -MaxMercatorLat, MaxMercatorLat);
        if (gcj02)
        {
            (lng, lat) = CoordTransform.Wgs84ToGcj02(lng, lat);
            lat = Math.Clamp(lat, -MaxMercatorLat, MaxMercatorLat);
        }
        (x, y) = SphericalMercator.FromLonLat(lng, lat);
        return double.IsFinite(x) && double.IsFinite(y);
    }

    public static (double X, double Y) PhotoToMercator(PhotoItem p, bool gcj02) =>
        TryPhotoToMercator(p, gcj02, out var x, out var y) ? (x, y) : (0, 0);

    public static List<ILayer> CreateBasemapLayers(string basemapId, bool isDark, string osmProxyMode, string osmProxyUrl)
    {
        var layers = new List<ILayer>();
        switch (basemapId)
        {
            case "amap-sat":
                layers.Add(CreateTileLayer(
                    "amap-sat",
                    "https://webst0{s}.is.autonavi.com/appmaptile?style=6&x={x}&y={y}&z={z}",
                    ["1", "2", "3", "4"],
                    maxZoom: 18,
                    DirectClient,
                    applyDarkFilter: false));
                break;

            case "osm":
                var osmClient = GetOsmClient(osmProxyMode, osmProxyUrl);
                layers.Add(CreateTileLayer(
                    isDark ? "osm-dark" : "osm-light",
                    "https://tile.openstreetmap.org/{z}/{x}/{y}.png",
                    null,
                    maxZoom: 19,
                    osmClient,
                    applyDarkFilter: isDark));
                break;

            case "arcgis":
                if (isDark)
                {
                    layers.Add(CreateTileLayer(
                        "arcgis-dark-base",
                        "https://server.arcgisonline.com/ArcGIS/rest/services/Canvas/World_Dark_Gray_Base/MapServer/tile/{z}/{y}/{x}",
                        null,
                        maxZoom: 16,
                        DirectClient,
                        applyDarkFilter: false));
                    layers.Add(CreateTileLayer(
                        "arcgis-dark-ref",
                        "https://server.arcgisonline.com/ArcGIS/rest/services/Canvas/World_Dark_Gray_Reference/MapServer/tile/{z}/{y}/{x}",
                        null,
                        maxZoom: 16,
                        DirectClient,
                        applyDarkFilter: false));
                }
                else
                {
                    layers.Add(CreateTileLayer(
                        "arcgis-light",
                        "https://server.arcgisonline.com/ArcGIS/rest/services/World_Street_Map/MapServer/tile/{z}/{y}/{x}",
                        null,
                        maxZoom: 18,
                        DirectClient,
                        applyDarkFilter: false));
                }
                break;

            default: // amap
                layers.Add(CreateTileLayer(
                    isDark ? "amap-dark" : "amap-light",
                    "https://webrd0{s}.is.autonavi.com/appmaptile?lang=zh_cn&size=1&scale=1&style=8&x={x}&y={y}&z={z}",
                    ["1", "2", "3", "4"],
                    maxZoom: 18,
                    DirectClient,
                    applyDarkFilter: isDark));
                break;
        }
        return layers;
    }

    private static TileLayer CreateTileLayer(
        string name,
        string urlTemplate,
        IEnumerable<string>? serverNodes,
        int maxZoom,
        HttpClient client,
        bool applyDarkFilter)
    {
        var schema = new GlobalSphericalMercator(YAxis.OSM, minZoomLevel: 0, maxZoomLevel: maxZoom);
        var source = new HttpTileSource(
            schema,
            urlTemplate,
            serverNodes: serverNodes,
            name: name,
            tileFetcher: async uri => await FetchTileAsync(client, uri, applyDarkFilter));
        return new TileLayer(source) { Name = name };
    }

    private static async Task<byte[]?> FetchTileAsync(HttpClient client, Uri uri, bool applyDarkFilter)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("PhotoBooth/2.0 (Windows Native)");
            using var resp = await client.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;
            var raw = await resp.Content.ReadAsByteArrayAsync();
            if (!applyDarkFilter || raw.Length == 0) return raw;
            return ApplyDarkFilterToTile(raw) ?? raw;
        }
        catch
        {
            return null;
        }
    }

    internal static byte[]? ApplyDarkFilterToTile(byte[] raw)
    {
        try
        {
            using var src = SKBitmap.Decode(raw);
            if (src is null) return null;
            using var dst = new SKBitmap(new SKImageInfo(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(dst))
            using (var paint = new SKPaint { ColorFilter = DarkStreetTileFilter })
            {
                canvas.DrawBitmap(src, 0, 0, paint);
            }
            using var img = SKImage.FromBitmap(dst);
            using var encoded = img.Encode(SKEncodedImageFormat.Png, 90);
            return encoded?.ToArray();
        }
        catch
        {
            return null;
        }
    }

    internal static string? NormalizeProxyUrlForDotNet(string? proxyUrl)
    {
        if (string.IsNullOrWhiteSpace(proxyUrl)) return null;
        var trimmed = proxyUrl.Trim();
        // .NET SocketsHttpHandler 仅支持 http/https/socks4/socks4a/socks5，不接受 socks5h://
        if (trimmed.StartsWith("socks5h://", StringComparison.OrdinalIgnoreCase))
        {
            return "socks5://" + trimmed["socks5h://".Length..];
        }
        return trimmed;
    }

    private static HttpClient GetOsmClient(string proxyMode, string proxyUrl)
    {
        var desired = proxyMode == "custom" ? NormalizeProxyUrlForDotNet(proxyUrl) : null;
        if (desired is null) return DirectClient;

        lock (OsmClientGate)
        {
            if (_cachedOsmClient is not null && _cachedOsmProxyUrl == desired)
            {
                return _cachedOsmClient;
            }
            try
            {
                var client = CreateHttpClient(desired);
                _cachedOsmProxyUrl = desired;
                _cachedOsmClient = client;
                return client;
            }
            catch
            {
                return DirectClient;
            }
        }
    }

    private static HttpClient CreateHttpClient(string? proxyUrl)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 8,
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12
            }
        };
        if (!string.IsNullOrEmpty(proxyUrl))
        {
            handler.Proxy = new WebProxy(proxyUrl);
            handler.UseProxy = true;
        }
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
    }

    /// <summary>
    /// 计算 CSS invert(1) -> hue-rotate(180deg) -> brightness(0.92) -> contrast(0.9) 的等效 Skia 4x5 颜色矩阵
    /// </summary>
    private static SKColorFilter BuildDarkStreetColorFilter()
    {
        // 1. invert(1): c' = 1 - c
        // 2. hue-rotate(180deg) 标准 W3C 矩阵（cos=-1, sin=0）
        // 3. brightness(0.92) & contrast(0.9): c'' = 0.9 * (0.92 * c) + 0.05
        float[] inv =
        [
            -1, 0, 0, 0, 1,
             0,-1, 0, 0, 1,
             0, 0,-1, 0, 1,
             0, 0, 0, 1, 0
        ];
        float[] hue180 =
        [
            -0.574f,  1.430f,  0.144f, 0, 0,
             0.426f,  0.430f,  0.144f, 0, 0,
             0.426f,  1.430f, -0.856f, 0, 0,
             0,       0,       0,      1, 0
        ];
        const float s = 0.92f * 0.90f;
        const float t = 0.05f;
        float[] bc =
        [
            s, 0, 0, 0, t,
            0, s, 0, 0, t,
            0, 0, s, 0, t,
            0, 0, 0, 1, 0
        ];

        var m1 = Multiply(hue180, inv);
        var m2 = Multiply(bc, m1);
        return SKColorFilter.CreateColorMatrix(m2);
    }

    private static float[] Multiply(float[] a, float[] b)
    {
        var r = new float[20];
        for (var row = 0; row < 4; row++)
        {
            for (var col = 0; col < 5; col++)
            {
                var sum = 0f;
                for (var k = 0; k < 4; k++) sum += a[row * 5 + k] * b[k * 5 + col];
                if (col == 4) sum += a[row * 5 + 4];
                r[row * 5 + col] = sum;
            }
        }
        return r;
    }
}
