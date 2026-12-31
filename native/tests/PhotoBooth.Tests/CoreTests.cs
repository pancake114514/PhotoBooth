using PhotoBooth.Core.Models;
using PhotoBooth.Core.Services;
using Xunit;

namespace PhotoBooth.Tests;

public sealed class CoreTests : IDisposable
{
    private readonly List<string> _tmpDirs = [];

    private string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tmpDirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var dir in _tmpDirs)
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void CoordTransform_MatchesGcj02AndSkipsOutsideChina()
    {
        // 天安门 WGS-84 → GCJ-02 应有约数百米偏移
        var (lng, lat) = CoordTransform.Wgs84ToGcj02(116.3912757, 39.906217);
        Assert.InRange(lng, 116.395, 116.400);
        Assert.InRange(lat, 39.906, 39.910);

        // 韩国釜山/日本境外坐标不做偏移
        var (outLng, outLat) = CoordTransform.Wgs84ToGcj02(139.6917, 35.6895);
        Assert.Equal(139.6917, outLng);
        Assert.Equal(35.6895, outLat);
    }

    [Fact]
    public void GridGeometry_SymmetricSeamAndAnchoredZoom()
    {
        var m = GridGeometry.ComputeMetrics(1000, 132);
        Assert.Equal(7, m.Cols);
        var rightEdge = GridGeometry.GridGap + (m.Cols - 1) * m.Stride + m.TileSize + GridGeometry.GridGap;
        Assert.Equal(1000.0, rightEdge, 5);

        var nextM = GridGeometry.ComputeMetrics(1000, 220);
        var nextScroll = GridGeometry.ComputeAnchoredScrollTop(
            new GridAnchor(500, 0.5, 300),
            17062,
            nextM,
            10000,
            800);
        var range = GridGeometry.ComputeVirtualRange(17062, nextM, nextScroll, 800);
        Assert.True(range.StartRow * nextM.Stride <= nextScroll);
        Assert.True((range.EndRow + 1) * nextM.Stride >= nextScroll + 800);
    }

    [Fact]
    public void SettingsService_ValidatesProxyAndPersistsSettings()
    {
        var (ok1, err1) = SettingsService.ValidateProxyUrl("127.0.0.1:7890");
        Assert.Null(err1);
        Assert.Equal("http://127.0.0.1:7890", ok1);

        var (ok2, err2) = SettingsService.ValidateProxyUrl("socks5://127.0.0.1:1080");
        Assert.Null(err2);
        Assert.Equal("socks5://127.0.0.1:1080", ok2);

        var (_, err3) = SettingsService.ValidateProxyUrl("http://127.0.0.1");
        Assert.NotNull(err3);

        var dir = CreateTempDir("pb-set-");
        var svc = new SettingsService();
        svc.Initialize(dir);
        var (updated, updateErr) = svc.Update(s =>
        {
            s.Theme = "light";
            s.DiskIoMode = "hdd";
            s.CacheDir = dir;
        });
        Assert.Null(updateErr);
        Assert.Equal("light", updated.Theme);
        Assert.Equal("hdd", updated.DiskIoMode);
        Assert.Equal(Path.GetFullPath(dir), updated.CacheDir);

        var svc2 = new SettingsService();
        svc2.Initialize(dir);
        Assert.Equal("light", svc2.Get().Theme);
        Assert.Equal("hdd", svc2.Get().DiskIoMode);
    }

    [Fact]
    public void SqliteRepository_CrudOverviewFilterAndBackup()
    {
        var dir = CreateTempDir("pb-db-");
        var dbPath = Path.Combine(dir, "photobooth.db");
        using var repo = new SqliteRepository(dbPath);

        var f1 = repo.AddFolder(@"D:\Photos\A", "A");
        var f2 = repo.AddFolder(@"D:\Photos\B", "B");
        Assert.Equal(2, repo.ListFolders().Count);

        // 嵌套检测
        Assert.NotNull(repo.FindNestedFolderConflict(@"D:\Photos\A\Sub"));
        Assert.NotNull(repo.FindNestedFolderConflict(@"D:\Photos"));
        Assert.Null(repo.FindNestedFolderConflict(@"D:\Photos\C"));

        repo.ScanBegin(f1.Id);
        repo.FlushScanBatch(f1.Id,
        [
            new PhotoUpsertRecord(f1.Id, @"D:\Photos\A\1.jpg", "1.jpg", 1000, 100, 4000, 3000, "jpg",
                ThumbPaths.ComputeThumbFileName(@"D:\Photos\A\1.jpg"), 2000, "Apple", "iPhone", null, 1.8, 100, "1/125s", 24, 30.5, 114.3, 12.0),
            new PhotoUpsertRecord(f1.Id, @"D:\Photos\A\2.jpg", "2.jpg", 1200, 300, 4000, 3000, "jpg",
                ThumbPaths.ComputeThumbFileName(@"D:\Photos\A\2.jpg"), null, null, null, null, null, null, null, null, null, null, null)
        ], [@"D:\Photos\A\1.jpg", @"D:\Photos\A\2.jpg"]);
        Assert.Empty(repo.ScanEnd(f1.Id));

        repo.ScanBegin(f2.Id);
        repo.FlushScanBatch(f2.Id,
        [
            new PhotoUpsertRecord(f2.Id, @"D:\Photos\B\3.heic", "3.heic", 2000, 500, 4032, 3024, "heic",
                ThumbPaths.ComputeThumbFileName(@"D:\Photos\B\3.heic"), 5000, "Apple", "iPhone 15 Pro", null, 1.78, 50, "1/500s", 24, 31.2, 121.4, null)
        ], [@"D:\Photos\B\3.heic"]);
        Assert.Empty(repo.ScanEnd(f2.Id));

        // 全部照片总览按 COALESCE(taken_at, mtime) DESC 排序：3.heic (5000) → 1.jpg (2000) → 2.jpg (300)
        var all = repo.ListPhotos(null, 0, 50);
        Assert.Equal(3, all.Total);
        Assert.Equal(["3.heic", "1.jpg", "2.jpg"], all.Photos.Select(p => p.Filename).ToArray());

        // 评分、收藏与叠加筛选
        repo.UpdateRating(all.Photos[0].Id, 5);
        repo.UpdateFavorite(all.Photos[0].Id, true);
        var filtered = repo.ListPhotos(null, 0, 50, new PhotoListOptions(FavoriteOnly: true, ExactRating: 5));
        Assert.Equal(1, filtered.Total);
        Assert.Equal("3.heic", filtered.Photos[0].Filename);

        // GPS 列表
        var gps = repo.ListGpsPhotos(null);
        Assert.Equal(2, gps.Photos.Count);
        Assert.Equal(3, gps.Total);

        // 备份导出与导入
        var exported = repo.ExportUserMeta();
        Assert.Single(exported);
        repo.UpdateRating(all.Photos[0].Id, 0);
        repo.UpdateFavorite(all.Photos[0].Id, false);
        var (matched, total) = repo.ImportUserMeta(exported);
        Assert.Equal(1, matched);
        Assert.Equal(1, total);
        var restored = repo.ListPhotos(null, 0, 10, new PhotoListOptions(FavoriteOnly: true));
        Assert.Equal(1, restored.Total);
    }

    [Fact]
    public void SqliteRepository_GridIndexIncludesYearMonthAndSortInitial()
    {
        var dir = CreateTempDir("pb-idx-");
        var dbPath = Path.Combine(dir, "photobooth.db");
        using var repo = new SqliteRepository(dbPath);
        var folder = repo.AddFolder(@"D:\Photos\Idx", "Idx");

        var dtTaken = new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var dtMtime = new DateTimeOffset(2024, 11, 2, 12, 0, 0, TimeSpan.Zero);
        var expectedTakenYm = dtTaken.ToLocalTime().Year * 100 + dtTaken.ToLocalTime().Month;
        var expectedMtimeYm = dtMtime.ToLocalTime().Year * 100 + dtMtime.ToLocalTime().Month;

        repo.ScanBegin(folder.Id);
        repo.FlushScanBatch(folder.Id,
        [
            new PhotoUpsertRecord(folder.Id, @"D:\Photos\Idx\img_01.jpg", "img_01.jpg", 100, dtMtime.ToUnixTimeMilliseconds(), 100, 100, "jpg",
                ThumbPaths.ComputeThumbFileName(@"D:\Photos\Idx\img_01.jpg"), dtTaken.ToUnixTimeMilliseconds(), null, null, null, null, null, null, null, null, null, null),
            new PhotoUpsertRecord(folder.Id, @"D:\Photos\Idx\2024_pic.jpg", "2024_pic.jpg", 100, dtMtime.ToUnixTimeMilliseconds(), 100, 100, "jpg",
                ThumbPaths.ComputeThumbFileName(@"D:\Photos\Idx\2024_pic.jpg"), null, null, null, null, null, null, null, null, null, null, null),
            new PhotoUpsertRecord(folder.Id, @"D:\Photos\Idx\风景.jpg", "风景.jpg", 100, null, 100, 100, "jpg",
                ThumbPaths.ComputeThumbFileName(@"D:\Photos\Idx\风景.jpg"), null, null, null, null, null, null, null, null, null, null, null),
            new PhotoUpsertRecord(folder.Id, @"D:\Photos\Idx\_draft.png", "_draft.png", 100, null, 100, 100, "png",
                ThumbPaths.ComputeThumbFileName(@"D:\Photos\Idx\_draft.png"), null, null, null, null, null, null, null, null, null, null, null)
        ], [
            @"D:\Photos\Idx\img_01.jpg",
            @"D:\Photos\Idx\2024_pic.jpg",
            @"D:\Photos\Idx\风景.jpg",
            @"D:\Photos\Idx\_draft.png"
        ]);
        Assert.Empty(repo.ScanEnd(folder.Id));

        var byDate = repo.ListGridIndex(folder.Id, new PhotoListOptions(SortBy: SortBy.TakenDesc));
        Assert.Equal(4, byDate.Count);
        Assert.Equal(expectedTakenYm, byDate[0].YearMonth);
        Assert.Equal('I', byDate[0].SortInitial);
        Assert.Equal(expectedMtimeYm, byDate[1].YearMonth);
        Assert.Equal('2', byDate[1].SortInitial);
        Assert.Equal(0, byDate[2].YearMonth);
        Assert.Equal(0, byDate[3].YearMonth);

        // SQLite COLLATE NOCASE 将 A-Z 折叠为小写 a-z(97-122)，因此 ASCII 顺序为 '2'(50) < '_'(95) < 'i'(105) < '风'
        var byName = repo.ListGridIndex(folder.Id, new PhotoListOptions(SortBy: SortBy.Filename));
        Assert.Equal(['2', '#', 'I', '风'], byName.Select(x => x.SortInitial).ToArray());
    }

    [Fact]
    public void ExifReader_FindsEmbeddedTiffOffsets()
    {
        byte[] sample = [0x00, 0x01, 0x45, 0x78, 0x69, 0x66, 0x00, 0x00, 0x4d, 0x4d, 0x00, 0x2a, 0x99];
        var offsets = ExifReader.FindExifTiffOffsets(sample);
        Assert.Single(offsets);
        Assert.Equal(8, offsets[0]);
    }

    [Fact]
    public void GridMotion_FlipEasingAndFrameRateIndependentSmoothScroll()
    {
        // cubic-bezier(0.2, 0.8, 0.2, 1.0) 端值与快启慢停单调性
        Assert.Equal(0.0, GridMotion.EvaluateFlipEasing(0.0));
        Assert.Equal(1.0, GridMotion.EvaluateFlipEasing(1.0));
        var t25 = GridMotion.EvaluateFlipEasing(0.25);
        var t50 = GridMotion.EvaluateFlipEasing(0.50);
        var t75 = GridMotion.EvaluateFlipEasing(0.75);
        Assert.True(t25 > 0.5 && t25 < t50 && t50 < t75 && t75 < 1.0);

        // 60Hz 与 120Hz 经过相同 0.1s 物理时间后，平滑滚动位置应高度一致
        double pos60 = 0.0;
        for (var i = 0; i < 6; i++) (pos60, _) = GridMotion.StepSmoothScroll(pos60, 500.0, 1.0 / 60.0);

        double pos120 = 0.0;
        for (var i = 0; i < 12; i++) (pos120, _) = GridMotion.StepSmoothScroll(pos120, 500.0, 1.0 / 120.0);

        Assert.InRange(Math.Abs(pos60 - pos120), 0.0, 0.5);

        // 接近目标时自动吸附并停止动画循环
        var (snapped, active) = GridMotion.StepSmoothScroll(499.7, 500.0, 1.0 / 60.0);
        Assert.Equal(500.0, snapped);
        Assert.False(active);
    }
}
