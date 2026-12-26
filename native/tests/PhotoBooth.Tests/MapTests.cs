using System.Diagnostics;
using System.Reflection;
using BruTile;
using BruTile.Web;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Projections;
using Mapsui.Rendering.Skia;
using Mapsui.Tiling.Layers;
using Microsoft.Data.Sqlite;
using PhotoBooth.App.Controls;
using PhotoBooth.Core.Models;
using PhotoBooth.Core.Services;
using PhotoBooth.Windows;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace PhotoBooth.Tests;

public sealed class MapTests
{
    private readonly ITestOutputHelper _out;

    public MapTests(ITestOutputHelper output)
    {
        _out = output;
    }

    private static PhotoItem MakePhoto(long id, double? lat, double? lng, string? filename = null)
    {
        var name = filename ?? $"p_{id}.jpg";
        return new PhotoItem(
            Id: id,
            FolderId: 1,
            Path: $@"D:\Photos\{name}",
            Filename: name,
            Size: 1024,
            Mtime: 1000,
            Width: 4000,
            Height: 3000,
            Format: "jpg",
            ThumbPath: null,
            TakenAt: 1000,
            Make: null,
            Model: null,
            Lens: null,
            FNumber: null,
            Iso: null,
            Exposure: null,
            FocalLength: null,
            GpsLat: lat,
            GpsLng: lng,
            GpsAlt: null,
            Rating: 0,
            Favorite: 0);
    }

    private static Uri GetTileUri(ITileSource source, TileInfo info)
    {
        var reqField = typeof(HttpTileSource).GetField("_request", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(reqField);
        var request = (IRequest)reqField!.GetValue(source)!;
        return request.GetUri(info);
    }

    [Fact]
    public void BasemapLayers_AllFourBasemaps_LightAndDark_ZoomYAxisAndUrls()
    {
        // 1. amap light/dark
        foreach (var isDark in new[] { false, true })
        {
            var layers = NativeMapTileFactory.CreateBasemapLayers("amap", isDark, "system", "");
            var tile = Assert.IsType<TileLayer>(Assert.Single(layers));
            Assert.Equal(isDark ? "amap-dark" : "amap-light", tile.Name);
            Assert.Equal(YAxis.OSM, tile.TileSource.Schema.YAxis);
            Assert.Equal(18, tile.TileSource.Schema.Resolutions.OrderBy(kv => kv.Value.UnitsPerPixel).First().Key);
            Assert.Equal(18, NativeMapTileFactory.GetMaxZoom("amap", isDark));
            var uri = GetTileUri(tile.TileSource, new TileInfo { Index = new TileIndex(211, 97, 8) });
            Assert.Matches(@"^https://webrd0[1-4]\.is\.autonavi\.com/appmaptile\?lang=zh_cn&size=1&scale=1&style=8&x=211&y=97&z=8$", uri.ToString());
        }

        // 2. amap-sat light/dark
        foreach (var isDark in new[] { false, true })
        {
            var layers = NativeMapTileFactory.CreateBasemapLayers("amap-sat", isDark, "system", "");
            var tile = Assert.IsType<TileLayer>(Assert.Single(layers));
            Assert.Equal("amap-sat", tile.Name);
            Assert.Equal(YAxis.OSM, tile.TileSource.Schema.YAxis);
            Assert.Equal(18, tile.TileSource.Schema.Resolutions.OrderBy(kv => kv.Value.UnitsPerPixel).First().Key);
            Assert.Equal(18, NativeMapTileFactory.GetMaxZoom("amap-sat", isDark));
            var uri = GetTileUri(tile.TileSource, new TileInfo { Index = new TileIndex(211, 97, 8) });
            Assert.Matches(@"^https://webst0[1-4]\.is\.autonavi\.com/appmaptile\?style=6&x=211&y=97&z=8$", uri.ToString());
        }

        // 3. osm light/dark
        foreach (var isDark in new[] { false, true })
        {
            var layers = NativeMapTileFactory.CreateBasemapLayers("osm", isDark, "system", "");
            var tile = Assert.IsType<TileLayer>(Assert.Single(layers));
            Assert.Equal(isDark ? "osm-dark" : "osm-light", tile.Name);
            Assert.Equal(YAxis.OSM, tile.TileSource.Schema.YAxis);
            Assert.Equal(19, tile.TileSource.Schema.Resolutions.OrderBy(kv => kv.Value.UnitsPerPixel).First().Key);
            Assert.Equal(19, NativeMapTileFactory.GetMaxZoom("osm", isDark));
            var uri = GetTileUri(tile.TileSource, new TileInfo { Index = new TileIndex(211, 97, 8) });
            Assert.Equal("https://tile.openstreetmap.org/8/211/97.png", uri.ToString());
        }

        // 4. arcgis light (single) & dark (dual base + reference)
        var arcLight = NativeMapTileFactory.CreateBasemapLayers("arcgis", isDark: false, "system", "");
        var arcLightTile = Assert.IsType<TileLayer>(Assert.Single(arcLight));
        Assert.Equal("arcgis-light", arcLightTile.Name);
        Assert.Equal(YAxis.OSM, arcLightTile.TileSource.Schema.YAxis);
        Assert.Equal(18, arcLightTile.TileSource.Schema.Resolutions.OrderBy(kv => kv.Value.UnitsPerPixel).First().Key);
        Assert.Equal(18, NativeMapTileFactory.GetMaxZoom("arcgis", isDark: false));
        var arcLightUri = GetTileUri(arcLightTile.TileSource, new TileInfo { Index = new TileIndex(211, 97, 8) });
        Assert.Equal("https://server.arcgisonline.com/ArcGIS/rest/services/World_Street_Map/MapServer/tile/8/97/211", arcLightUri.ToString());

        var arcDark = NativeMapTileFactory.CreateBasemapLayers("arcgis", isDark: true, "system", "");
        Assert.Equal(2, arcDark.Count);
        var arcBase = Assert.IsType<TileLayer>(arcDark[0]);
        var arcRef = Assert.IsType<TileLayer>(arcDark[1]);
        Assert.Equal("arcgis-dark-base", arcBase.Name);
        Assert.Equal("arcgis-dark-ref", arcRef.Name);
        Assert.Equal(YAxis.OSM, arcBase.TileSource.Schema.YAxis);
        Assert.Equal(YAxis.OSM, arcRef.TileSource.Schema.YAxis);
        Assert.Equal(16, arcBase.TileSource.Schema.Resolutions.OrderBy(kv => kv.Value.UnitsPerPixel).First().Key);
        Assert.Equal(16, arcRef.TileSource.Schema.Resolutions.OrderBy(kv => kv.Value.UnitsPerPixel).First().Key);
        Assert.Equal(16, NativeMapTileFactory.GetMaxZoom("arcgis", isDark: true));
        Assert.Equal(
            "https://server.arcgisonline.com/ArcGIS/rest/services/Canvas/World_Dark_Gray_Base/MapServer/tile/8/97/211",
            GetTileUri(arcBase.TileSource, new TileInfo { Index = new TileIndex(211, 97, 8) }).ToString());
        Assert.Equal(
            "https://server.arcgisonline.com/ArcGIS/rest/services/Canvas/World_Dark_Gray_Reference/MapServer/tile/8/97/211",
            GetTileUri(arcRef.TileSource, new TileInfo { Index = new TileIndex(211, 97, 8) }).ToString());

        // Min resolution ordering: osm (z19) < amap (z18) < arcgis-dark (z16)
        Assert.True(NativeMapTileFactory.GetMinResolution("osm", true) < NativeMapTileFactory.GetMinResolution("amap", true));
        Assert.True(NativeMapTileFactory.GetMinResolution("amap", true) < NativeMapTileFactory.GetMinResolution("arcgis", true));
    }

    [Fact]
    public void GlobalSphericalMercator_OsmYAxisPlacesNorthAtRow0()
    {
        var layers = NativeMapTileFactory.CreateBasemapLayers("osm", isDark: false, "system", "");
        var schema = ((TileLayer)layers[0]).TileSource.Schema;
        var (bjX, bjY) = SphericalMercator.FromLonLat(116.397, 39.908);
        var tiles = schema.GetTileInfos(new Extent(bjX - 1, bjY - 1, bjX + 1, bjY + 1), 8).ToList();
        Assert.NotEmpty(tiles);
        Assert.Equal(210, tiles[0].Index.Col);
        Assert.Equal(97, tiles[0].Index.Row);
    }

    [Fact]
    public void ProxyNormalization_RewritesSocks5hAndHandlesInvalidGracefully()
    {
        Assert.Equal("socks5://127.0.0.1:1080", NativeMapTileFactory.NormalizeProxyUrlForDotNet("socks5h://127.0.0.1:1080"));
        Assert.Equal("socks5://127.0.0.1:1080", NativeMapTileFactory.NormalizeProxyUrlForDotNet("SOCKS5H://127.0.0.1:1080"));
        Assert.Equal("http://127.0.0.1:7890", NativeMapTileFactory.NormalizeProxyUrlForDotNet("  http://127.0.0.1:7890  "));
        Assert.Equal("socks5://127.0.0.1:1080", NativeMapTileFactory.NormalizeProxyUrlForDotNet("socks5://127.0.0.1:1080"));
        Assert.Null(NativeMapTileFactory.NormalizeProxyUrlForDotNet("   "));

        // Must not throw when constructing OSM layers with socks5h or malformed proxy
        var socks5hLayers = NativeMapTileFactory.CreateBasemapLayers("osm", true, "custom", "socks5h://127.0.0.1:1080");
        Assert.Single(socks5hLayers);
        var invalidLayers = NativeMapTileFactory.CreateBasemapLayers("osm", true, "custom", "not-a-valid-proxy");
        Assert.Single(invalidLayers);
    }

    [Fact]
    public void PhotoProjection_Wgs84ToGcj02ToMercator_AccuracyAndBounds()
    {
        // Beijing Tiananmen: inside China -> GCJ-02 shifts ~500m east-northeast vs WGS-84
        var beijing = MakePhoto(1, 39.906217, 116.3912757);
        Assert.True(NativeMapTileFactory.TryPhotoToMercator(beijing, gcj02: false, out var wx, out var wy));
        Assert.True(NativeMapTileFactory.TryPhotoToMercator(beijing, gcj02: true, out var gx, out var gy));
        var (expectedGLng, expectedGLat) = CoordTransform.Wgs84ToGcj02(116.3912757, 39.906217);
        var (egx, egy) = SphericalMercator.FromLonLat(expectedGLng, expectedGLat);
        Assert.Equal(egx, gx, 3);
        Assert.Equal(egy, gy, 3);
        var shiftDist = Math.Sqrt((gx - wx) * (gx - wx) + (gy - wy) * (gy - wy));
        Assert.InRange(shiftDist, 500, 1000); // Mercator meters at ~40°N (~690m)

        // Tokyo: outside China -> GCJ-02 equals WGS-84 exactly
        var tokyo = MakePhoto(2, 35.6895, 139.6917);
        Assert.True(NativeMapTileFactory.TryPhotoToMercator(tokyo, gcj02: false, out var twx, out var twy));
        Assert.True(NativeMapTileFactory.TryPhotoToMercator(tokyo, gcj02: true, out var tgx, out var tgy));
        Assert.Equal(twx, tgx, 6);
        Assert.Equal(twy, tgy, 6);

        // Extreme poles (±90°): clamped safely to finite WebMercator bounds
        var northPole = MakePhoto(3, 90.0, 0.0);
        Assert.True(NativeMapTileFactory.TryPhotoToMercator(northPole, gcj02: false, out var npx, out var npy));
        Assert.True(double.IsFinite(npx) && double.IsFinite(npy));
        Assert.InRange(npy, 20_000_000, 20_050_000);

        // Invalid / missing GPS rejected cleanly
        Assert.False(NativeMapTileFactory.TryPhotoToMercator(MakePhoto(4, null, null), true, out _, out _));
        Assert.False(NativeMapTileFactory.TryPhotoToMercator(MakePhoto(5, double.NaN, 116.4), true, out _, out _));
        Assert.False(NativeMapTileFactory.TryPhotoToMercator(MakePhoto(6, 39.9, double.PositiveInfinity), false, out _, out _));
        Assert.False(NativeMapTileFactory.TryPhotoToMercator(MakePhoto(7, 95.0, 116.4), false, out _, out _));
        Assert.False(NativeMapTileFactory.TryPhotoToMercator(MakePhoto(8, 39.9, 185.0), false, out _, out _));
    }

    [Fact]
    public void DarkStreetFilter_EndToEndTileEncodeDecode_PreservesHues()
    {
        var palette = new[]
        {
            new SKColor(255, 255, 255),       // White background -> dark
            new SKColor(0, 0, 0),             // Black text -> light gray
            new SKColor(0xAA, 0xDA, 0xFF),    // AMap water -> dark blue
            new SKColor(0xC9, 0xE4, 0xC5),    // Park -> dark green
            new SKColor(0xFF, 0xE5, 0x99)     // Road -> dark amber
        };

        using var src = new SKBitmap(new SKImageInfo(palette.Length, 1, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (var i = 0; i < palette.Length; i++) src.SetPixel(i, 0, palette[i]);
        using var srcImg = SKImage.FromBitmap(src);
        using var srcData = srcImg.Encode(SKEncodedImageFormat.Png, 100);

        var filteredBytes = NativeMapTileFactory.ApplyDarkFilterToTile(srcData.ToArray());
        Assert.NotNull(filteredBytes);
        using var dst = SKBitmap.Decode(filteredBytes!);
        Assert.NotNull(dst);
        Assert.Equal(palette.Length, dst!.Width);

        var white = dst.GetPixel(0, 0);
        var black = dst.GetPixel(1, 0);
        var water = dst.GetPixel(2, 0);
        var park = dst.GetPixel(3, 0);
        var road = dst.GetPixel(4, 0);

        _out.WriteLine($"White->{white}, Black->{black}, Water->{water}, Park->{park}, Road->{road}");

        Assert.InRange(white.Red, 8, 25);
        Assert.InRange(white.Green, 8, 25);
        Assert.InRange(white.Blue, 8, 25);
        Assert.InRange(black.Red, 210, 238);
        Assert.True(water.Blue > water.Red && water.Blue > water.Green && water.Blue < 130);
        Assert.True(park.Green > park.Red && park.Green > park.Blue && park.Green < 120);
        Assert.True(road.Red > road.Blue && road.Green > road.Blue);

        // Corrupt bytes return null cleanly
        Assert.Null(NativeMapTileFactory.ApplyDarkFilterToTile([1, 2, 3, 4]));
    }

    [Fact]
    public void BuildClusters_SingleNearMultiSameCoordAndInvalidGps()
    {
        // Empty
        Assert.Empty(NativeMapView.BuildClusters([], gcj02: true, resolution: 100));

        // Single point
        var p1 = MakePhoto(1, 39.9062, 116.3913);
        var cSingle = NativeMapView.BuildClusters([p1], gcj02: false, resolution: 100);
        Assert.Single(cSingle);
        Assert.Equal(1, cSingle[0].Count);
        Assert.Equal(p1.Id, cSingle[0].CoverPhoto.Id);

        // Same coordinate (3 photos stacked)
        var sameA = MakePhoto(10, 31.2304, 121.4737);
        var sameB = MakePhoto(11, 31.2304, 121.4737);
        var sameC = MakePhoto(12, 31.2304, 121.4737);
        var cSame = NativeMapView.BuildClusters([sameA, sameB, sameC], gcj02: true, resolution: 2.0);
        Assert.Single(cSame);
        Assert.Equal(3, cSame[0].Count);
        Assert.Equal(0.0, cSame[0].Bounds.Width, 6);
        Assert.Equal(0.0, cSame[0].Bounds.Height, 6);

        // Near points cluster at coarse zoom, split at fine zoom
        var bj1 = MakePhoto(20, 39.9062, 116.3913);
        var bj2 = MakePhoto(21, 39.9080, 116.3930); // ~250m away
        var coarse = NativeMapView.BuildClusters([bj1, bj2], gcj02: true, resolution: 50.0);
        Assert.Single(coarse);
        Assert.Equal(2, coarse[0].Count);
        Assert.True(coarse[0].Bounds.Width > 20 && coarse[0].Bounds.Height > 20);

        var fine = NativeMapView.BuildClusters([bj1, bj2], gcj02: true, resolution: 1.0);
        Assert.Equal(2, fine.Count);

        // Multiple separated clusters (Beijing vs Shanghai) + invalid GPS ignored
        var sh = MakePhoto(30, 31.2304, 121.4737);
        var bad = MakePhoto(31, double.NaN, 121.0);
        var noGps = MakePhoto(32, null, null);
        var multi = NativeMapView.BuildClusters([bj1, bj2, sh, bad, noGps], gcj02: true, resolution: 50.0);
        Assert.Equal(2, multi.Count);
        Assert.Equal(3, multi.Sum(c => c.Count));

        // GCJ-02 shift moves cluster center east-northeast relative to WGS-84
        var wgsC = Assert.Single(NativeMapView.BuildClusters([p1], gcj02: false, resolution: 50.0));
        var gcjC = Assert.Single(NativeMapView.BuildClusters([p1], gcj02: true, resolution: 50.0));
        Assert.True(Math.Abs(gcjC.CenterX - wgsC.CenterX) > 400);
    }

    [Fact]
    public void MapRenderer_HitTest_CustomPhotoMarkerStyle_WorksWhenRegistered()
    {
        var photo = MakePhoto(1, 39.9, 116.4);
        var pt = SphericalMercator.FromLonLat(116.4, 39.9);
        var pf = new PointFeature(new MPoint(pt.x, pt.y));
        pf["photo"] = photo;
        pf["count"] = 1;
        pf.Styles.Add(new PhotoMarkerStyle { CoverPhoto = photo, ClusterCount = 1 });

        var layer = new MemoryLayer
        {
            Name = "Photos",
            Style = null,
            IsMapInfoLayer = true,
            Features = [pf]
        };

        var renderer = new MapRenderer();
        using var thumbs = new TwoTierThumbManager(new WicImageDecoder());
        renderer.StyleRenderers[typeof(PhotoMarkerStyle)] = new PhotoMarkerStyleRenderer(thumbs, null);

        var viewport = new Viewport(pt.x, pt.y, 10.0, 0, 800, 600);
        var centerHit = renderer.GetMapInfo(400, 300, viewport, [layer], 0);
        var edgeHit = renderer.GetMapInfo(418, 300, viewport, [layer], 0);
        var outsideHit = renderer.GetMapInfo(460, 300, viewport, [layer], 0);

        Assert.NotNull(centerHit?.Feature);
        Assert.NotNull(edgeHit?.Feature);
        Assert.Null(outsideHit?.Feature);
    }

    [Fact]
    public void ReadOnly_RealDatabase_ListGpsAndClusterPerf()
    {
        var realDb = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "photobooth",
            "photobooth.db");
        if (!File.Exists(realDb))
        {
            _out.WriteLine("No real photobooth.db present, skipping.");
            return;
        }

        // Open strictly read-only — never modify the user's real database
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = realDb,
            Mode = SqliteOpenMode.ReadOnly
        };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        var gpsPhotos = new List<PhotoItem>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, folder_id, path, filename, gps_lat, gps_lng, gps_alt, thumb_path, rating, favorite
                FROM photos
                WHERE gps_lat IS NOT NULL AND gps_lng IS NOT NULL
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                gpsPhotos.Add(new PhotoItem(
                    Id: r.GetInt64(0),
                    FolderId: r.GetInt64(1),
                    Path: r.GetString(2),
                    Filename: r.GetString(3),
                    Size: null,
                    Mtime: null,
                    Width: null,
                    Height: null,
                    Format: null,
                    ThumbPath: r.IsDBNull(7) ? null : r.GetString(7),
                    TakenAt: null,
                    Make: null,
                    Model: null,
                    Lens: null,
                    FNumber: null,
                    Iso: null,
                    Exposure: null,
                    FocalLength: null,
                    GpsLat: r.GetDouble(4),
                    GpsLng: r.GetDouble(5),
                    GpsAlt: r.IsDBNull(6) ? null : r.GetDouble(6),
                    Rating: r.GetInt32(8),
                    Favorite: r.GetInt32(9)));
            }
        }

        // Also verify SqliteRepository.ListGpsPhotos against a temporary snapshot copy (real DB untouched)
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pb-ro-gps-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var tmpDb = Path.Combine(tmpDir, "photobooth.db");
            File.Copy(realDb, tmpDb, overwrite: true);
            using var repo = new SqliteRepository(tmpDb);
            var res = repo.ListGpsPhotos(null);
            Assert.Equal(gpsPhotos.Count, res.Photos.Count);
            Assert.True(res.Total >= res.Photos.Count);
            _out.WriteLine($"SqliteRepository.ListGpsPhotos(snapshot): gps={res.Photos.Count}, total={res.Total}");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        var sw = Stopwatch.StartNew();
        var clusters = NativeMapView.BuildClusters(gpsPhotos, gcj02: true, resolution: 9000);
        sw.Stop();

        _out.WriteLine($"Real DB GPS rows={gpsPhotos.Count}, clusters@res=9000={clusters.Count}, time={sw.ElapsedMilliseconds}ms");
        Assert.Equal(gpsPhotos.Count, clusters.Sum(c => c.Count));
        Assert.All(clusters, c =>
        {
            Assert.True(double.IsFinite(c.CenterX));
            Assert.True(double.IsFinite(c.CenterY));
        });
    }
}
