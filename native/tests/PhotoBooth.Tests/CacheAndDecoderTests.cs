using PhotoBooth.Core.Services;
using PhotoBooth.Windows;
using SkiaSharp;
using Xunit;

namespace PhotoBooth.Tests;

public sealed class CacheAndDecoderTests : IDisposable
{
    private readonly List<string> _tmpDirs = [];

    private string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tmpDirs.Add(dir);
        return dir;
    }

    private static void WriteTestJpeg(string path, int width, int height)
    {
        using var bmp = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(new SKColor(40, 120, 210));
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 85);
        using var fs = File.OpenWrite(path);
        data.SaveTo(fs);
    }

    public void Dispose()
    {
        foreach (var dir in _tmpDirs)
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task WicImageDecoder_AndTwoTierThumbManager_GenerateAndMigrateCleanly()
    {
        var oldCache = CreateTempDir("pb-cache-old-");
        var newCache = CreateTempDir("pb-cache-new-");
        var albumDir = CreateTempDir("pb-album-");
        var photoPath = Path.Combine(albumDir, "sample.jpg");
        WriteTestJpeg(photoPath, 1200, 800);

        var decoder = new WicImageDecoder();
        using var mgr = new TwoTierThumbManager(decoder);
        mgr.InitWithFallback("", oldCache);

        // 生成 384px 缩略图 + 96px 微缩略图包
        var gen = await mgr.GenerateThumbAsync(photoPath, urgent: true);
        Assert.NotNull(gen.ThumbPath);
        Assert.Equal(1200, gen.Width);
        Assert.Equal(800, gen.Height);
        Assert.True(File.Exists(Path.Combine(oldCache, "thumbs", gen.ThumbPath!)));

        var statsBefore = mgr.GetStorageStats(Path.Combine(oldCache, "photobooth.db"));
        Assert.Equal(1, statsBefore.ThumbsCount);
        Assert.Equal(1, statsBefore.MicroThumbsCount);

        // 目标校验：拒绝相册内路径与重复路径
        Assert.False(TwoTierThumbManager.ValidateCacheTargetDir(oldCache, oldCache, [albumDir]).Ok);
        Assert.False(TwoTierThumbManager.ValidateCacheTargetDir(Path.Combine(albumDir, "c"), oldCache, [albumDir]).Ok);
        Assert.True(TwoTierThumbManager.ValidateCacheTargetDir(newCache, oldCache, [albumDir]).Ok);

        // 完整迁移到新目录（含 micro-thumbs.db）
        var unrelated = Path.Combine(oldCache, "user-note.txt");
        File.WriteAllText(unrelated, "keep");
        var phases = new List<string>();
        var mig = await mgr.MigrateCacheDirectoryAsync(newCache, migrateFiles: true, p => phases.Add(p.Phase));
        Assert.Null(mig.Error);
        Assert.False(mig.Canceled);
        Assert.True(mig.MovedFiles >= 2);
        Assert.Equal(Path.GetFullPath(newCache), mgr.CacheBaseDir);
        Assert.True(File.Exists(Path.Combine(newCache, "thumbs", gen.ThumbPath!)));
        Assert.False(File.Exists(Path.Combine(oldCache, "thumbs", gen.ThumbPath!)));
        Assert.True(File.Exists(unrelated));
        Assert.Contains("copying", phases);
        Assert.Contains("done", phases);

        var statsAfter = mgr.GetStorageStats(Path.Combine(oldCache, "photobooth.db"));
        Assert.Equal(1, statsAfter.ThumbsCount);
        Assert.Equal(1, statsAfter.MicroThumbsCount);
    }

    [Fact]
    public void WicComDecoder_DecodesAndScalesDirectly()
    {
        var dir = CreateTempDir("pb-wic-");
        var photoPath = Path.Combine(dir, "wic_test.jpg");
        WriteTestJpeg(photoPath, 1600, 1200);

        var full = WicImageDecoder.TryDecodeWithWic(photoPath, null);
        Assert.NotNull(full);
        using (full!.Bitmap)
        {
            Assert.Equal(1600, full.OriginalWidth);
            Assert.Equal(1200, full.OriginalHeight);
            Assert.Equal(1600, full.Bitmap.Width);
            Assert.Equal(1200, full.Bitmap.Height);
        }

        var scaled = WicImageDecoder.TryDecodeWithWic(photoPath, 384);
        Assert.NotNull(scaled);
        using (scaled!.Bitmap)
        {
            Assert.Equal(1600, scaled.OriginalWidth);
            Assert.Equal(1200, scaled.OriginalHeight);
            Assert.Equal(384, scaled.Bitmap.Width);
            Assert.Equal(288, scaled.Bitmap.Height);
        }
    }

    [Fact]
    public async Task FolderScanner_IncrementalScanAndSkipCacheDirs()
    {
        var cacheDir = CreateTempDir("pb-scan-cache-");
        var albumDir = CreateTempDir("pb-scan-album-");
        var dbPath = Path.Combine(cacheDir, "photobooth.db");
        WriteTestJpeg(Path.Combine(albumDir, "a.jpg"), 800, 600);
        WriteTestJpeg(Path.Combine(albumDir, "b.jpg"), 600, 800);

        using var repo = new SqliteRepository(dbPath);
        using var thumbs = new TwoTierThumbManager(new WicImageDecoder());
        thumbs.InitWithFallback("", cacheDir);
        var scanner = new FolderScanner(repo, thumbs);

        var folder = repo.AddFolder(albumDir, "TestAlbum");
        await scanner.ScanFolderAsync(folder.Id, folder.Path);
        Assert.Equal(2, repo.ListPhotos(folder.Id, 0, 10).Total);

        // 再次增量扫描应跳过全部 2 张未变化照片
        string? doneMsg = null;
        scanner.ProgressChanged += p =>
        {
            if (p.Phase == "done") doneMsg = p.Message;
        };
        await scanner.ScanFolderAsync(folder.Id, folder.Path);
        Assert.Contains("跳过 2 张", doneMsg ?? "");
    }

    [Fact]
    public async Task TwoTierThumbManager_LargeViewportBurst_KeepsAllVisibleTilesHdWithoutEviction()
    {
        var cacheDir = CreateTempDir("pb-hd-burst-");
        var thumbsDir = Path.Combine(cacheDir, "thumbs");
        Directory.CreateDirectory(thumbsDir);

        // 生成一张真实 384x512 JPEG（每张解码占 786KB，模拟 2K 屏首屏 260 张 > 旧 160MB 阈值）
        var templatePath = Path.Combine(cacheDir, "tpl.jpg");
        WriteTestJpeg(templatePath, 384, 512);
        var jpegBytes = await File.ReadAllBytesAsync(templatePath);

        const int totalTiles = 260;
        var keys = new string[totalTiles];
        for (var i = 0; i < totalTiles; i++)
        {
            keys[i] = $"tile_{i:D4}.jpg";
            await File.WriteAllBytesAsync(Path.Combine(thumbsDir, keys[i]), jpegBytes);
        }

        using var mgr = new TwoTierThumbManager(new WicImageDecoder());
        mgr.InitWithFallback("", cacheDir);
        mgr.EnsureHdCacheForTiles(totalTiles + 32);

        using var cts = new CancellationTokenSource();
        var doneCount = 0;
        var allReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mgr.ThumbnailReady += key =>
        {
            if (mgr.TryGetMemoryImage(key).IsHd && Interlocked.Increment(ref doneCount) == totalTiles)
            {
                allReady.TrySetResult(true);
            }
        };

        for (var i = 0; i < totalTiles; i++)
        {
            mgr.RequestLoad(keys[i], null, loadHd: true, cts.Token, highPriority: i < 160);
        }

        var completed = await Task.WhenAny(allReady.Task, Task.Delay(15000));
        Assert.Same(allReady.Task, completed);

        // 确认第 0 张到最后一张全部保持 HD，未被后续预取淘汰回退到模糊微缩略图
        for (var i = 0; i < totalTiles; i++)
        {
            var (img, isHd) = mgr.TryGetMemoryImage(keys[i]);
            Assert.NotNull(img);
            Assert.True(isHd, $"Tile {i} fell back from HD");
        }
    }

    [Fact]
    public async Task TwoTierThumbManager_CanceledPreviousRequest_DoesNotDropFreshHdRequest()
    {
        var cacheDir = CreateTempDir("pb-hd-cancel-");
        var thumbsDir = Path.Combine(cacheDir, "thumbs");
        Directory.CreateDirectory(thumbsDir);

        const string key = "cancel_race.jpg";
        WriteTestJpeg(Path.Combine(thumbsDir, key), 384, 512);

        using var mgr = new TwoTierThumbManager(new WicImageDecoder());
        mgr.InitWithFallback("", cacheDir);

        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mgr.ThumbnailReady += k =>
        {
            if (k == key && mgr.TryGetMemoryImage(k).IsHd) ready.TrySetResult(true);
        };

        using var oldCts = new CancellationTokenSource();
        using var newCts = new CancellationTokenSource();
        mgr.RequestLoad(key, null, loadHd: true, oldCts.Token, highPriority: true);
        oldCts.Cancel();
        mgr.RequestLoad(key, null, loadHd: true, newCts.Token, highPriority: true);

        var completed = await Task.WhenAny(ready.Task, Task.Delay(5000));
        Assert.Same(ready.Task, completed);
        var (img, isHd) = mgr.TryGetMemoryImage(key);
        Assert.NotNull(img);
        Assert.True(isHd);
    }

    [Fact]
    public async Task TwoTierThumbManager_RapidScrubCancelStorm_NeverDeadlocks()
    {
        var cacheDir = CreateTempDir("pb-scrub-storm-");
        var thumbsDir = Path.Combine(cacheDir, "thumbs");
        Directory.CreateDirectory(thumbsDir);

        var tpl = Path.Combine(cacheDir, "tpl.jpg");
        WriteTestJpeg(tpl, 256, 256);
        var bytes = await File.ReadAllBytesAsync(tpl);
        for (var i = 0; i < 60; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(thumbsDir, $"s_{i:D3}.jpg"), bytes);
        }

        using var mgr = new TwoTierThumbManager(new WicImageDecoder());
        mgr.InitWithFallback("", cacheDir);

        // 模拟高频狂拖滚动条：连续 80 轮批量发起并立刻并发取消，验证绝不死锁
        var stormTask = Task.Run(async () =>
        {
            for (var round = 0; round < 80; round++)
            {
                using var cts = new CancellationTokenSource();
                for (var i = 0; i < 40; i++)
                {
                    var key = $"s_{(round + i) % 60:D3}.jpg";
                    mgr.RequestLoad(key, null, loadHd: round % 2 == 0, cts.Token, highPriority: i < 20);
                }
                if (round % 3 == 0) await Task.Delay(1);
                cts.Cancel();
            }
        });

        var done = await Task.WhenAny(stormTask, Task.Delay(10000));
        Assert.Same(stormTask, done);
        await stormTask;

        // 狂拖结束后最后一次高清加载仍可正常完成
        var finalReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mgr.ThumbnailReady += k =>
        {
            if (k == "s_000.jpg" && mgr.TryGetMemoryImage(k).IsHd) finalReady.TrySetResult(true);
        };
        if (!mgr.TryGetMemoryImage("s_000.jpg").IsHd)
        {
            using var finalCts = new CancellationTokenSource();
            mgr.RequestLoad("s_000.jpg", null, loadHd: true, finalCts.Token, highPriority: true);
            var ok = await Task.WhenAny(finalReady.Task, Task.Delay(5000));
            Assert.Same(finalReady.Task, ok);
        }
        Assert.True(mgr.TryGetMemoryImage("s_000.jpg").IsHd);
    }

    [Fact]
    public void MicroThumbStore_GetBatch_ReadsChunkedKeysAccurately()
    {
        var dir = CreateTempDir("pb-micro-batch-");
        using var store = new MicroThumbStore();
        store.Open(dir);

        var items = new List<(string Key, byte[] Data)>(220);
        for (var i = 0; i < 220; i++)
        {
            items.Add(($"k_{i:D3}.jpg", new byte[] { (byte)(i % 251), 1, 2, 3 }));
        }
        store.PutBatch(items);

        var queryKeys = items.Select(x => x.Key).Append("missing.jpg").ToList();
        var result = store.GetBatch(queryKeys);
        Assert.Equal(220, result.Count);
        Assert.False(result.ContainsKey("missing.jpg"));
        Assert.Equal((byte)(199 % 251), result["k_199.jpg"][0]);
    }

    [Fact]
    public async Task TwoTierThumbManager_ScrubMicroBatch_StreamsMicroAndUpgradesToHd()
    {
        var cacheDir = CreateTempDir("pb-scrub-batch-");
        var albumDir = CreateTempDir("pb-scrub-album-");
        var decoder = new WicImageDecoder();
        using var mgr = new TwoTierThumbManager(decoder);
        mgr.InitWithFallback("", cacheDir);

        var keys = new List<string>();
        for (var i = 0; i < 30; i++)
        {
            var photo = Path.Combine(albumDir, $"p_{i:D2}.jpg");
            WriteTestJpeg(photo, 400, 300);
            var genRes = await mgr.GenerateThumbAsync(photo, urgent: true);
            Assert.NotNull(genRes.ThumbPath);
            keys.Add(genRes.ThumbPath!);
        }

        // 清空内存缓存模拟冷启动快拖
        mgr.Initialize(cacheDir);
        mgr.SetScrubMode(true);

        var batchReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mgr.ThumbnailReady += _ =>
        {
            if (keys.All(k => mgr.TryGetMemoryImage(k).Image is not null))
            {
                batchReady.TrySetResult(true);
            }
        };

        // 先发起一个旧代次再立刻换代，验证旧代次被 O(1) 丢弃、新代次全部出 96px 微缩略图
        var staleGen = mgr.AdvanceViewportGeneration();
        mgr.RequestMicroBatch(keys, staleGen);
        var activeGen = mgr.AdvanceViewportGeneration();
        mgr.RequestMicroBatch(keys, activeGen);

        var okMicro = await Task.WhenAny(batchReady.Task, Task.Delay(5000));
        Assert.Same(batchReady.Task, okMicro);
        Assert.All(keys, k =>
        {
            var (img, isHd) = mgr.TryGetMemoryImage(k);
            Assert.NotNull(img);
            Assert.False(isHd);
        });

        // 退出快拖模式后升级到 384px 高清图
        mgr.SetScrubMode(false);
        var hdReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mgr.ThumbnailReady += _ =>
        {
            if (mgr.TryGetMemoryImage(keys[0]).IsHd) hdReady.TrySetResult(true);
        };
        using var cts = new CancellationTokenSource();
        mgr.RequestLoad(keys[0], null, loadHd: true, cts.Token, highPriority: true, generation: activeGen);
        var okHd = await Task.WhenAny(hdReady.Task, Task.Delay(5000));
        Assert.Same(hdReady.Task, okHd);
        Assert.True(mgr.TryGetMemoryImage(keys[0]).IsHd);
    }

    [Fact]
    public void ThumbAtlasStore_PacksMultiPageRgb565_PersistsAndDrawsCleanly()
    {
        var dir = CreateTempDir("pb-atlas-unit-");
        const int count = 270; // 跨越第 0 页（256 格）与第 1 页（14 格）

        using (var store = new ThumbAtlasStore())
        {
            store.Open(dir);
            var batch = new List<(string Key, SKBitmap Bitmap)>(count);
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var bmp = new SKBitmap(96, 72);
                    using var c = new SKCanvas(bmp);
                    c.Clear(new SKColor((byte)(i % 256), (byte)((i * 3) % 256), 180));
                    batch.Add(($"img_{i:D4}.jpg", bmp));
                }

                var written = store.AppendBatch(batch);
                Assert.Equal(count, written);
                var stats = store.GetStats();
                Assert.Equal(count, stats.KeyCount);
                Assert.Equal(2, stats.PageCount);
                Assert.True(stats.Bytes > 0);
            }
            finally
            {
                foreach (var (_, b) in batch) b.Dispose();
            }
        }

        // 重新打开验证持久化索引 + 按需 RGB565 解码 + 真实 SKCanvas 裁切绘制
        using var reopened = new ThumbAtlasStore();
        reopened.Open(dir);
        Assert.Equal(count, reopened.IndexedCount);

        var (beforeImg, _, missingPid) = reopened.TryGetTile("img_0260.jpg");
        Assert.Null(beforeImg);
        Assert.Equal(1, missingPid);

        Assert.True(reopened.TryLoadPageIntoMemory(1));
        var (afterImg, srcRect, missingAfter) = reopened.TryGetTile("img_0260.jpg");
        Assert.NotNull(afterImg);
        Assert.Equal(-1, missingAfter);
        Assert.Equal(ThumbAtlasStore.PagePixelSize * ThumbAtlasStore.PagePixelSize * 2L, afterImg!.EstimatedBytes);
        Assert.Equal(63f, srcRect.Width);
        Assert.Equal(63f, srcRect.Height);

        var skImg = afterImg.TryAcquire(out var acquired);
        Assert.True(acquired && skImg is not null);
        try
        {
            using var target = new SKBitmap(128, 128);
            using var canvas = new SKCanvas(target);
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.Low };
            canvas.DrawImage(skImg!, srcRect, new SKRect(0, 0, 128, 128), paint);
            canvas.Flush();
            var center = target.GetPixel(64, 64);
            Assert.True(center.Blue > 150);
        }
        finally
        {
            afterImg.Release();
        }
    }

    [Fact]
    public async Task TwoTierThumbManager_AtlasBuildWarmupAndMigration_WorksEndToEnd()
    {
        var oldCache = CreateTempDir("pb-atlas-mig-old-");
        var newCache = CreateTempDir("pb-atlas-mig-new-");
        var albumDir = CreateTempDir("pb-atlas-mig-album-");

        var decoder = new WicImageDecoder();
        using var mgr = new TwoTierThumbManager(decoder);
        mgr.InitWithFallback("", oldCache);

        var keys = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            var photo = Path.Combine(albumDir, $"a_{i:D2}.jpg");
            WriteTestJpeg(photo, 320, 240);
            var res = await mgr.GenerateThumbAsync(photo, urgent: true);
            Assert.NotNull(res.ThumbPath);
            keys.Add(res.ThumbPath!);
        }

        // 构建图集并验证 TryGetRenderImage 零锁命中 Atlas UV
        mgr.Initialize(oldCache);
        var built = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mgr.ThumbnailReady += _ =>
        {
            if (mgr.AtlasIndexedCount >= 20) built.TrySetResult(true);
        };
        mgr.StartAtlasWarmupAndBuild(() => keys, initialDelayMs: 0);
        var done = await Task.WhenAny(built.Task, Task.Delay(8000));
        Assert.Same(built.Task, done);

        var (atlasImg, srcRect, isHd, missingPid) = mgr.TryGetRenderImage(keys[5]);
        Assert.NotNull(atlasImg);
        Assert.NotNull(srcRect);
        Assert.False(isHd);
        Assert.Equal(-1, missingPid);

        // 迁移缓存目录，验证 atlas.db 一并迁移且新目录索引完好
        var mig = await mgr.MigrateCacheDirectoryAsync(newCache, migrateFiles: true);
        Assert.Null(mig.Error);
        Assert.False(mig.Canceled);
        Assert.True(File.Exists(Path.Combine(newCache, "atlas.db")));
        Assert.Equal(20, mgr.AtlasIndexedCount);
    }

    [Fact]
    public void SqliteRepository_ListGridIndexAndGetPhotoById_MatchFullOrder()
    {
        var dir = CreateTempDir("pb-grid-idx-");
        using var repo = new SqliteRepository(Path.Combine(dir, "photobooth.db"));
        var f = repo.AddFolder(dir, "IdxAlbum");

        repo.FlushScanBatch(f.Id, [
            new PhotoUpsertRecord(f.Id, Path.Combine(dir, "1.jpg"), "1.jpg", 100, 1000, 800, 600, "jpg", "k1.jpg", 2000, null, null, null, null, null, null, null, null, null, null),
            new PhotoUpsertRecord(f.Id, Path.Combine(dir, "2.jpg"), "2.jpg", 100, 1000, 800, 600, "jpg", "k2.jpg", 5000, null, null, null, null, null, null, null, null, null, null),
            new PhotoUpsertRecord(f.Id, Path.Combine(dir, "3.jpg"), "3.jpg", 100, 1000, 800, 600, "jpg", null, 3000, null, null, null, null, null, null, null, null, null, null)
        ], []);

        var idx = repo.ListGridIndex(f.Id);
        Assert.Equal(3, idx.Count);
        Assert.Equal("k2.jpg", idx[0].ThumbKey); // taken_at = 5000 最新优先
        Assert.Equal(ThumbPaths.ComputeThumbFileName(Path.Combine(dir, "3.jpg")), idx[1].ThumbKey);
        Assert.Equal("k1.jpg", idx[2].ThumbKey);

        repo.UpdateRating(idx[0].Id, 4);
        repo.UpdateFavorite(idx[0].Id, true);
        var refreshed = repo.ListGridIndex(f.Id);
        Assert.Equal((byte)4, refreshed[0].Rating);
        Assert.True(refreshed[0].IsFavorite);

        var full = repo.GetPhotoById(idx[0].Id);
        Assert.NotNull(full);
        Assert.Equal("2.jpg", full!.Filename);
    }

    [Fact]
    public void LightboxComputeNaturalSize_PreservesPortraitThumbAspectRatio_WhenDbDimsUnrotated()
    {
        // 旧版数据库记录了未旋正的 4032×3024，而占位缩略图已是旋正后的 288×384 竖图
        var (natW, natH) = PhotoBooth.App.Controls.LightboxCanvasControl.ComputeNaturalSize(
            activeWidth: 288,
            activeHeight: 384,
            isFullRes: false,
            dbWidth: 4032,
            dbHeight: 3024);

        Assert.Equal(3024.0, natW, precision: 3);
        Assert.Equal(4032.0, natH, precision: 3);
        Assert.Equal(288.0 / 384.0, natW / natH, precision: 5);

        // 全分辨率解码完成后直接返回真实解码宽高
        var (fullW, fullH) = PhotoBooth.App.Controls.LightboxCanvasControl.ComputeNaturalSize(
            activeWidth: 3024,
            activeHeight: 4032,
            isFullRes: true,
            dbWidth: 4032,
            dbHeight: 3024);
        Assert.Equal(3024.0, fullW);
        Assert.Equal(4032.0, fullH);
    }

    [Fact]
    public void ReadOnly_RealOldPortraitJpg_DecodesWithOrientedPortraitDimensions()
    {
        const string realPath = @"D:\照片备份\手机内容\XR\2019_03_01_122814_02.JPG";
        if (!File.Exists(realPath)) return;

        var decoder = new WicImageDecoder();
        var decoded = decoder.Decode(realPath, maxLongEdge: null);
        Assert.NotNull(decoded);
        using (decoded!.Bitmap)
        {
            // 该照片原始像素 4032×3024 + EXIF Orientation=6，解码后必须旋正为 3024×4032 竖图
            Assert.Equal(3024, decoded.OriginalWidth);
            Assert.Equal(4032, decoded.OriginalHeight);
            Assert.Equal(3024, decoded.Bitmap.Width);
            Assert.Equal(4032, decoded.Bitmap.Height);
        }
    }
}
