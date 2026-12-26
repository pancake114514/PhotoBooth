using System.Collections.Concurrent;
using PhotoBooth.Core.Models;

namespace PhotoBooth.Core.Services;

/// <summary>
/// 增量相册扫描器：支持单相册扫描、全部相册串行扫描、取消与等待退出、跳过隐藏/缓存目录、HEIC EXIF 增量回填。
/// </summary>
public sealed class FolderScanner
{
    private const int MaxDepth = 30;
    private const int BatchSize = 50;
    private static readonly HashSet<string> SkipDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules",
        ".git",
        "$RECYCLE.BIN",
        "System Volume Information"
    };

    private readonly SqliteRepository _repo;
    private readonly TwoTierThumbManager _thumbs;
    private readonly ConcurrentDictionary<long, Task> _running = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _ctsMap = new();
    private int _batchSeq;

    public event Action<ScanProgress>? ProgressChanged;

    public FolderScanner(SqliteRepository repo, TwoTierThumbManager thumbs)
    {
        _repo = repo;
        _thumbs = thumbs;
    }

    public Task ScanFolderAsync(long folderId, string dir)
    {
        return _running.GetOrAdd(folderId, _ =>
        {
            var cts = new CancellationTokenSource();
            _ctsMap[folderId] = cts;
            return RunScanAsync(folderId, dir, cts.Token).ContinueWith(_ =>
            {
                _running.TryRemove(folderId, out Task? _);
                if (_ctsMap.TryRemove(folderId, out var c)) c.Dispose();
            }, TaskScheduler.Default);
        });
    }

    public async Task ScanFoldersSequentialAsync(IReadOnlyList<long> folderIds)
    {
        var mySeq = Interlocked.Increment(ref _batchSeq);
        foreach (var id in folderIds)
        {
            if (Volatile.Read(ref _batchSeq) != mySeq) break;
            var folder = _repo.GetFolder(id);
            if (folder is null) continue;
            await ScanFolderAsync(folder.Id, folder.Path);
        }
    }

    public void CancelScan(long folderId)
    {
        if (_ctsMap.TryGetValue(folderId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
    }

    public void CancelAllScans()
    {
        Interlocked.Increment(ref _batchSeq);
        foreach (var cts in _ctsMap.Values)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    public async Task CancelScanAndWaitAsync(long folderId)
    {
        CancelScan(folderId);
        if (_running.TryGetValue(folderId, out var task))
        {
            try { await task; } catch { }
        }
    }

    public async Task CancelAllScansAndWaitAsync()
    {
        CancelAllScans();
        var tasks = _running.Values.ToArray();
        if (tasks.Length > 0)
        {
            try { await Task.WhenAll(tasks); } catch { }
        }
    }

    private async Task RunScanAsync(long folderId, string dir, CancellationToken ct)
    {
        var done = 0;
        try
        {
            Emit(new ScanProgress(folderId, "walking", 0, 0));
            var skipAbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(_thumbs.ThumbsDir)) skipAbs.Add(NormalizePath(_thumbs.ThumbsDir));
            if (!string.IsNullOrEmpty(_thumbs.PreviewsDir)) skipAbs.Add(NormalizePath(_thumbs.PreviewsDir));

            var files = await Task.Run(() =>
            {
                var list = new List<string>();
                Walk(dir, list, skipAbs, ct, 0);
                return list;
            }, CancellationToken.None);

            var total = files.Count;
            if (ct.IsCancellationRequested)
            {
                Emit(new ScanProgress(folderId, "done", 0, total, "扫描已取消"));
                return;
            }

            _repo.ScanBegin(folderId);
            Emit(new ScanProgress(folderId, "processing", 0, total));

            var existing = _repo.GetExistingRecords(folderId);
            var existingThumbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(_thumbs.ThumbsDir))
            {
                foreach (var f in Directory.EnumerateFiles(_thumbs.ThumbsDir))
                    existingThumbs.Add(Path.GetFileName(f));
            }

            var skipped = 0;
            var batchGate = new object();
            var pendingRecords = new List<PhotoUpsertRecord>(BatchSize);
            var pendingPatches = new List<ExifPatchRecord>();
            var pendingMarks = new List<string>(BatchSize);

            void FlushLocked()
            {
                if (pendingRecords.Count == 0 && pendingMarks.Count == 0 && pendingPatches.Count == 0) return;
                var recs = pendingRecords.ToArray();
                var patches = pendingPatches.ToArray();
                var marks = pendingMarks.ToArray();
                pendingRecords.Clear();
                pendingPatches.Clear();
                pendingMarks.Clear();
                _repo.FlushScanBatch(folderId, recs, marks, patches);
            }

            var concurrency = Math.Max(1, _thumbs.MaxConcurrency);
            var cursor = -1;
            var workers = Enumerable.Range(0, Math.Min(concurrency, Math.Max(1, total)))
                .Select(_ => Task.Run(async () =>
                {
                    while (true)
                    {
                        if (ct.IsCancellationRequested) return;
                        var i = Interlocked.Increment(ref cursor);
                        if (i >= total) return;
                        var filePath = files[i];
                        try
                        {
                            var fi = new FileInfo(filePath);
                            if (!fi.Exists || ct.IsCancellationRequested) continue;
                            var mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                            var hasPrev = existing.TryGetValue(filePath, out var prev);
                            var thumbExists = hasPrev && prev is not null &&
                                              !string.IsNullOrEmpty(prev.ThumbPath) &&
                                              existingThumbs.Contains(prev.ThumbPath);

                            if (hasPrev && prev is not null && prev.Mtime == mtime && prev.Size == fi.Length && thumbExists)
                            {
                                var ext = Path.GetExtension(filePath);
                                ExifPatchRecord? patch = null;
                                if (!prev.HasExif && (ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) || ext.Equals(".heif", StringComparison.OrdinalIgnoreCase)))
                                {
                                    var exif = ExifReader.Parse(filePath);
                                    if (ct.IsCancellationRequested) return;
                                    if (exif.HasUsefulData)
                                    {
                                        patch = new ExifPatchRecord(
                                            filePath, exif.TakenAt, exif.Make, exif.Model, exif.Lens,
                                            exif.FNumber, exif.Iso, exif.Exposure, exif.FocalLength,
                                            exif.GpsLat, exif.GpsLng, exif.GpsAlt);
                                    }
                                    else
                                    {
                                        Interlocked.Increment(ref skipped);
                                    }
                                }
                                else
                                {
                                    Interlocked.Increment(ref skipped);
                                }

                                lock (batchGate)
                                {
                                    if (patch is not null) pendingPatches.Add(patch);
                                    pendingMarks.Add(filePath);
                                    if (pendingMarks.Count >= BatchSize) FlushLocked();
                                }
                            }
                            else
                            {
                                var exif = ExifReader.Parse(filePath);
                                if (ct.IsCancellationRequested) return;
                                var thumb = await _thumbs.GenerateThumbAsync(filePath, urgent: false, ct);
                                if (ct.IsCancellationRequested) return;

                                var rec = new PhotoUpsertRecord(
                                    folderId,
                                    filePath,
                                    Path.GetFileName(filePath),
                                    fi.Length,
                                    mtime,
                                    thumb.Width,
                                    thumb.Height,
                                    Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant(),
                                    thumb.ThumbPath,
                                    exif.TakenAt,
                                    exif.Make,
                                    exif.Model,
                                    exif.Lens,
                                    exif.FNumber,
                                    exif.Iso,
                                    exif.Exposure,
                                    exif.FocalLength,
                                    exif.GpsLat,
                                    exif.GpsLng,
                                    exif.GpsAlt);

                                lock (batchGate)
                                {
                                    pendingRecords.Add(rec);
                                    pendingMarks.Add(filePath);
                                    if (pendingMarks.Count >= BatchSize) FlushLocked();
                                }
                            }
                        }
                        catch
                        {
                            // 单文件异常跳过
                        }

                        var d = Interlocked.Increment(ref done);
                        if (d % 5 == 0 || d == total)
                        {
                            Emit(new ScanProgress(folderId, "processing", d, total));
                        }
                    }
                })).ToArray();

            await Task.WhenAll(workers);
            lock (batchGate) FlushLocked();

            if (ct.IsCancellationRequested)
            {
                _repo.ScanAbort(folderId);
                Emit(new ScanProgress(folderId, "done", done, total, "扫描已取消"));
            }
            else
            {
                var removed = _repo.ScanEnd(folderId);
                if (removed.Count > 0) _thumbs.RemoveCacheFiles(removed);
                Emit(new ScanProgress(
                    folderId,
                    "done",
                    total,
                    total,
                    skipped > 0 ? $"跳过 {skipped} 张未变化的照片" : null));
            }
        }
        catch (Exception ex)
        {
            _repo.ScanAbort(folderId);
            Emit(new ScanProgress(folderId, "error", done, done, ex.Message));
        }
    }

    private static void Walk(string dir, List<string> outFiles, HashSet<string> skipAbs, CancellationToken ct, int depth)
    {
        if (depth >= MaxDepth || ct.IsCancellationRequested) return;
        IEnumerable<string> subDirs;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (ct.IsCancellationRequested) return;
                if (Constants.IsSupportedImage(file)) outFiles.Add(file);
            }
            subDirs = Directory.EnumerateDirectories(dir).ToList();
        }
        catch
        {
            return;
        }

        foreach (var sub in subDirs)
        {
            if (ct.IsCancellationRequested) return;
            var name = Path.GetFileName(sub);
            if (name.StartsWith('.') || SkipDirNames.Contains(name)) continue;
            if (skipAbs.Contains(NormalizePath(sub))) continue;
            Walk(sub, outFiles, skipAbs, ct, depth + 1);
        }
    }

    private static string NormalizePath(string p) =>
        Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private void Emit(ScanProgress p) => ProgressChanged?.Invoke(p);
}
