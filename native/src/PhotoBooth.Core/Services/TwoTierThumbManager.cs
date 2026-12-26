using System.Collections.Concurrent;
using PhotoBooth.Core.Models;
using SkiaSharp;

namespace PhotoBooth.Core.Services;

public sealed record ThumbGenResult(string? ThumbPath, int? Width, int? Height);

public sealed record CacheMigrateResult(
    bool Canceled,
    int MovedFiles,
    long MovedBytes,
    int SkippedCleanup,
    string? Error = null);

/// <summary>
/// 线程安全的非托管 SKImage 引用计数包装：
/// 避免 LRU 淘汰 Dispose() 时恰逢渲染线程正在 DrawImage 导致访问已释放原生内存崩溃。
/// </summary>
public sealed class SharedSkImage : IDisposable
{
    private readonly SKImage _image;
    private int _refCount = 1;

    public int Width { get; }
    public int Height { get; }
    public long EstimatedBytes { get; }

    public SharedSkImage(SKBitmap bitmap)
    {
        Width = bitmap.Width;
        Height = bitmap.Height;
        EstimatedBytes = bitmap.ByteCount > 0 ? bitmap.ByteCount : (long)bitmap.Width * bitmap.Height * 4L;
        _image = SKImage.FromBitmap(bitmap);
    }

    /// <summary>尝试增加引用计数；若已被释放返回 null</summary>
    public SKImage? TryAcquire(out bool acquired)
    {
        while (true)
        {
            var cur = Volatile.Read(ref _refCount);
            if (cur <= 0)
            {
                acquired = false;
                return null;
            }
            if (Interlocked.CompareExchange(ref _refCount, cur + 1, cur) == cur)
            {
                acquired = true;
                return _image;
            }
        }
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            _image.Dispose();
        }
    }

    public void Dispose() => Release();
}

/// <summary>
/// 字节上限可控的 SKImage LRU 缓存（显式释放非托管内存）
/// </summary>
public sealed class SkImageLruCache : IDisposable
{
    private readonly object _gate = new();
    private long _maxBytes;
    private readonly Dictionary<string, LinkedListNode<(string Key, SharedSkImage Value)>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, SharedSkImage Value)> _order = new();
    private long _currentBytes;

    public SkImageLruCache(long maxBytes)
    {
        _maxBytes = Math.Max(4 * 1024 * 1024, maxBytes);
    }

    public long MaxBytes
    {
        get { lock (_gate) return _maxBytes; }
    }

    /// <summary>按需抬高缓存下限，确保超大高分屏视口内全部可见缩略图永远不会被自身淘汰</summary>
    public void EnsureMinMaxBytes(long minBytes)
    {
        lock (_gate)
        {
            if (minBytes > _maxBytes) _maxBytes = minBytes;
        }
    }

    public SharedSkImage? TryGet(string key)
    {
        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var node)) return null;
            _order.Remove(node);
            _order.AddLast(node);
            return node.Value.Value;
        }
    }

    public void Put(string key, SharedSkImage img)
    {
        List<SharedSkImage>? evicted = null;
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _currentBytes -= existing.Value.Value.EstimatedBytes;
                _order.Remove(existing);
                _map.Remove(key);
                (evicted ??= []).Add(existing.Value.Value);
            }

            var node = _order.AddLast((key, img));
            _map[key] = node;
            _currentBytes += img.EstimatedBytes;

            while (_currentBytes > _maxBytes && _order.First is not null)
            {
                var oldest = _order.First;
                _order.RemoveFirst();
                _map.Remove(oldest.Value.Key);
                _currentBytes -= oldest.Value.Value.EstimatedBytes;
                (evicted ??= []).Add(oldest.Value.Value);
            }
        }

        if (evicted is not null)
        {
            foreach (var e in evicted) e.Release();
        }
    }

    public void Remove(string key)
    {
        SharedSkImage? removed = null;
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _map.Remove(key);
                _currentBytes -= node.Value.Value.EstimatedBytes;
                removed = node.Value.Value;
            }
        }
        removed?.Release();
    }

    public void Clear()
    {
        List<SharedSkImage> all;
        lock (_gate)
        {
            all = _order.Select(x => x.Value).ToList();
            _order.Clear();
            _map.Clear();
            _currentBytes = 0;
        }
        foreach (var img in all) img.Release();
    }

    public void Dispose() => Clear();
}

/// <summary>
/// 两级缩略图与缓存迁移总控：
/// - Tier 1: 单文件 96px 微缩略图库（micro-thumbs.db）+ 48MB 解码内存 LRU（猛拖瞬间出图）
/// - Tier 2: 384px 高清缩略图（兼容现有 thumbs/*.jpg）+ 160MB 解码内存 LRU
/// - 调度: 按 DiskIoMode 限制原图读取并发（hdd=2 / balanced=4 / ssd=min(CPU,8)）
/// </summary>
public sealed class TwoTierThumbManager : IDisposable
{
    public const int ThumbSize = 384;
    public const int ThumbQuality = 80;
    public const int MicroSize = 96;
    public const int MicroQuality = 72;

    private readonly IImageDecoder _decoder;
    private readonly MicroThumbStore _microStore = new();
    private readonly ThumbAtlasStore _atlasStore = new();
    private readonly SkImageLruCache _microMemCache = new(48L * 1024 * 1024);
    private readonly SkImageLruCache _hdMemCache = new(384L * 1024 * 1024);
    private readonly ConcurrentDictionary<string, Task<ThumbGenResult>> _genTasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LoadTicket> _loadingKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _missingHdKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, byte> _loadingAtlasPages = new();
    private readonly object _slotGate = new();
    private readonly Stack<WaitEntry> _urgentQueue = new();
    private readonly Queue<WaitEntry> _bgQueue = new();

    // 固定轻量化解码工作池：零逐图 Task.Run / CancellationTokenRegistration 分配；
    // 快拖 scrub 模式自动压低至 2 核低开销边拖边出图集/微缩略图，静止/松手立即恢复 4~8 核全速加载 384px 高清图
    private const int ScrubDecodeWorkers = 2;
    private readonly object _decodeGate = new();
    private readonly Queue<int> _atlasPageQueue = new();
    private readonly Queue<MicroBatchJob> _scrubBatchQueue = new();
    private readonly Queue<DecodeJob> _highDecodeQueue = new();
    private readonly Queue<DecodeJob> _lowDecodeQueue = new();
    private readonly SemaphoreSlim _decodeSignal = new(0);
    private readonly int _maxDecodeConcurrency = Math.Clamp(Environment.ProcessorCount / 2, 4, 8);
    private bool _workersStarted;
    private volatile bool _disposed;
    private volatile bool _scrubMode;
    private long _viewportGeneration = 1;

    private int _maxConcurrency = 4;
    private int _activeWorkers;
    private volatile bool _migrating;
    private volatile bool _migrationCancelRequested;
    private CancellationTokenSource? _backfillCts;
    private CancellationTokenSource? _atlasCts;
    private Func<IReadOnlyList<string>>? _orderedKeyProvider;

    private sealed class LoadTicket(CancellationToken ct, long generation)
    {
        public CancellationToken Ct { get; } = ct;
        public long Generation { get; } = generation;
    }

    private sealed class MicroBatchJob(List<string> keys, long generation)
    {
        public List<string> Keys { get; } = keys;
        public long Generation { get; } = generation;
    }

    private sealed class DecodeJob(
        string thumbKey,
        string? originalPath,
        bool loadHd,
        bool highPriority,
        CancellationToken ct,
        long generation,
        string dedupKey,
        LoadTicket ticket)
    {
        public string ThumbKey { get; } = thumbKey;
        public string? OriginalPath { get; } = originalPath;
        public bool LoadHd { get; } = loadHd;
        public bool HighPriority { get; } = highPriority;
        public CancellationToken Ct { get; } = ct;
        public long Generation { get; } = generation;
        public string DedupKey { get; } = dedupKey;
        public LoadTicket Ticket { get; } = ticket;
    }

    private sealed class WaitEntry
    {
        public TaskCompletionSource<bool> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration Reg { get; set; }
        public bool Granted;
        public bool Canceled;
    }

    public string CacheBaseDir { get; private set; } = "";
    public string ThumbsDir { get; private set; } = "";
    public string PreviewsDir { get; private set; } = "";
    public string DefaultCacheDir { get; private set; } = "";
    public bool IsMigrating => _migrating;
    public int MaxConcurrency => _maxConcurrency;

    /// <summary>某张缩略图刚异步加载/生成进入内存 LRU，通知 UI 局部重绘</summary>
    public event Action<string>? ThumbnailReady;

    public TwoTierThumbManager(IImageDecoder decoder)
    {
        _decoder = decoder;
    }

    public (string ActiveDir, bool FellBack) InitWithFallback(string preferredDir, string defaultDir)
    {
        DefaultCacheDir = Path.GetFullPath(defaultDir);
        var trimmed = preferredDir.Trim();
        if (!string.IsNullOrEmpty(trimmed) && Path.IsPathFullyQualified(trimmed))
        {
            try
            {
                Initialize(trimmed);
                return (CacheBaseDir, false);
            }
            catch
            {
                Initialize(DefaultCacheDir);
                return (CacheBaseDir, true);
            }
        }

        Initialize(DefaultCacheDir);
        return (CacheBaseDir, false);
    }

    public void Initialize(string baseDir)
    {
        StopBackfill();
        StopAtlasTasks();
        var resolved = Path.GetFullPath(baseDir);
        var nextThumbs = Path.Combine(resolved, "thumbs");
        var nextPreviews = Path.Combine(resolved, "previews");
        Directory.CreateDirectory(nextThumbs);
        Directory.CreateDirectory(nextPreviews);
        _microStore.Open(resolved);
        _atlasStore.Open(resolved);

        CacheBaseDir = resolved;
        ThumbsDir = nextThumbs;
        PreviewsDir = nextPreviews;
        if (string.IsNullOrEmpty(DefaultCacheDir)) DefaultCacheDir = resolved;

        _microMemCache.Clear();
        _hdMemCache.Clear();
        _missingHdKeys.Clear();
        _loadingAtlasPages.Clear();
    }

    /// <summary>确保 HD LRU 足以容纳当前视口及周边缓冲卡片（单张 384×512 约 0.78MB，上限 768MB），防止预取反噬可见区</summary>
    public void EnsureHdCacheForTiles(int tileCount)
    {
        if (tileCount <= 0) return;
        const long bytesPerTile = 850L * 1024L;
        const long maxCapBytes = 768L * 1024L * 1024L;
        var needed = Math.Min(maxCapBytes, (long)tileCount * bytesPerTile);
        _hdMemCache.EnsureMinMaxBytes(needed);
    }

    public bool IsHdUnavailable(string thumbKey) => _missingHdKeys.ContainsKey(thumbKey);

    public long CurrentViewportGeneration => Volatile.Read(ref _viewportGeneration);

    /// <summary>O(1) 递增视口代次：瞬间丢弃队列中全部过时的旧视口解码任务，零对象分配与回调开销</summary>
    public long AdvanceViewportGeneration()
    {
        var next = Interlocked.Increment(ref _viewportGeneration);
        lock (_decodeGate)
        {
            _scrubBatchQueue.Clear();
        }
        return next;
    }

    /// <summary>切换快拖模式：快拖期限制为 2 核低开销边拖边解微缩略图；退出快拖立即唤醒全核极速补齐 HD</summary>
    public void SetScrubMode(bool scrubbing)
    {
        var prev = _scrubMode;
        _scrubMode = scrubbing;
        if (prev && !scrubbing && !_disposed)
        {
            int pending;
            lock (_decodeGate)
            {
                pending = _highDecodeQueue.Count + _lowDecodeQueue.Count;
            }
            if (pending > 0)
            {
                ReleaseDecodeSignals(Math.Min(pending, _maxDecodeConcurrency));
            }
        }
    }

    /// <summary>
    /// 快拖模式批量微缩略图通道：
    /// - 若键已在图集（atlas.db）中：常驻内存直接 0 开销命中，未在内存的仅触发 1 次整页图集解码（1 次解 256 张）；
    /// - 尚未编入图集的新照片才回退到 micro-thumbs.db 单次 GetBatch（最多 2 核低开销）。
    /// </summary>
    public void RequestMicroBatch(IReadOnlyList<string> keys, long generation)
    {
        if (keys.Count == 0 || _migrating || _disposed) return;
        if (generation != CurrentViewportGeneration) return;

        List<string>? missingMicro = null;
        HashSet<int>? missingAtlasPages = null;
        for (var i = 0; i < keys.Count; i++)
        {
            var k = keys[i];
            if (string.IsNullOrEmpty(k)) continue;
            if (_hdMemCache.TryGet(k) is not null) continue;

            var (atlasImg, _, missingPageId) = _atlasStore.TryGetTile(k);
            if (atlasImg is not null) continue;
            if (missingPageId >= 0)
            {
                (missingAtlasPages ??= []).Add(missingPageId);
                continue;
            }

            if (_microMemCache.TryGet(k) is not null) continue;
            (missingMicro ??= new List<string>(keys.Count)).Add(k);
        }

        if (missingAtlasPages is not null)
        {
            foreach (var pid in missingAtlasPages) RequestAtlasPage(pid);
        }

        if (missingMicro is null || missingMicro.Count == 0) return;

        EnsureDecodeWorkersStarted();

        // 拆成每批 24 张，2 个核并行消化且中途一旦换代立刻中止，避免单批占用过久
        const int batchSize = 24;
        var addedBatches = 0;
        lock (_decodeGate)
        {
            if (generation != CurrentViewportGeneration || _disposed) return;
            // 丢弃旧代次的批处理请求
            while (_scrubBatchQueue.Count > 0 && _scrubBatchQueue.Peek().Generation != generation)
            {
                _scrubBatchQueue.Dequeue();
            }
            for (var i = 0; i < missingMicro.Count; i += batchSize)
            {
                var len = Math.Min(batchSize, missingMicro.Count - i);
                _scrubBatchQueue.Enqueue(new MicroBatchJob(missingMicro.GetRange(i, len), generation));
                addedBatches++;
            }
        }

        if (addedBatches > 0)
        {
            ReleaseDecodeSignals(Math.Min(addedBatches, ScrubDecodeWorkers));
        }
    }

    public void SetDiskIoMode(string mode)
    {
        var ssdMax = Math.Clamp(Environment.ProcessorCount, 4, 8);
        var next = mode switch
        {
            "hdd" => 2,
            "ssd" => ssdMax,
            _ => 4
        };
        List<WaitEntry>? woken;
        lock (_slotGate)
        {
            _maxConcurrency = next;
            woken = CollectWakeWaitersUnlocked();
        }
        CompleteWokenEntries(woken);
    }

    // ---------- 渲染侧即时读取与分级异步预加载 ----------

    /// <summary>同步零阻塞从内存 LRU 取图（优先 384px 高清，未命中回退 96px 微缩略图）</summary>
    public (SharedSkImage? Image, bool IsHd) TryGetMemoryImage(string thumbKey)
    {
        var hd = _hdMemCache.TryGet(thumbKey);
        if (hd is not null) return (hd, true);
        var micro = _microMemCache.TryGet(thumbKey);
        if (micro is not null) return (micro, false);
        return (null, false);
    }

    /// <summary>
    /// 网格渲染热路径专用零锁查图：
    /// 1. 优先命中 384px 高清 LRU（SourceRect = null，居中裁切绘制）；
    /// 2. 次优命中 64×64 RGB565 纹理图集页（返回整页 SKImage + UV SourceRect，零解码零上传）；
    /// 3. 回退 96px 微缩略图 LRU；若图集页尚未解码到内存则附带 MissingAtlasPageId 供单页按需唤醒。
    /// </summary>
    public (SharedSkImage? Image, SKRect? SourceRect, bool IsHd, int MissingAtlasPageId) TryGetRenderImage(string thumbKey)
    {
        var hd = _hdMemCache.TryGet(thumbKey);
        if (hd is not null) return (hd, null, true, -1);

        var (atlasPage, srcRect, missingPageId) = _atlasStore.TryGetTile(thumbKey);
        if (atlasPage is not null) return (atlasPage, srcRect, false, -1);

        var micro = _microMemCache.TryGet(thumbKey);
        if (micro is not null) return (micro, null, false, missingPageId);

        return (null, null, false, missingPageId);
    }

    public int AtlasIndexedCount => _atlasStore.IndexedCount;

    /// <summary>按需将单张 1024×1024 图集页解码进常驻内存（1 次解码立得 256 张图）</summary>
    public void RequestAtlasPage(int pageId)
    {
        if (pageId < 0 || _migrating || _disposed) return;
        if (_atlasStore.IsPageInMemory(pageId)) return;
        if (!_loadingAtlasPages.TryAdd(pageId, 0)) return;

        EnsureDecodeWorkersStarted();
        lock (_decodeGate)
        {
            if (_disposed)
            {
                _loadingAtlasPages.TryRemove(pageId, out _);
                return;
            }
            _atlasPageQueue.Enqueue(pageId);
        }
        ReleaseDecodeSignals(1);
    }

    /// <summary>
    /// 请求把某张缩略图加载到内存：
    /// 1. 屏幕内可见卡片（highPriority=true）先从单文件 micro-thumbs.db 秒出 96px，随即高优加载 384px 高清替换；
    /// 2. 屏幕外预取卡片（highPriority=false）走低优通道，不抢占首屏可见卡片解码带宽，且直接加载 HD 跳过无意义 micro 解码；
    /// 3. 若磁盘无缓存且传入原图路径，按 urgent LIFO 优先级按需重建并同时落盘两级缓存。
    /// </summary>
    public void RequestLoad(
        string thumbKey,
        string? originalPath,
        bool loadHd,
        CancellationToken ct,
        bool highPriority = true,
        long generation = 0)
    {
        if (string.IsNullOrEmpty(thumbKey) || _migrating || _disposed || ct.IsCancellationRequested) return;
        if (generation > 0 && generation != CurrentViewportGeneration) return;
        if (loadHd && _hdMemCache.TryGet(thumbKey) is not null) return;
        if (!loadHd && (_hdMemCache.TryGet(thumbKey) is not null || _microMemCache.TryGet(thumbKey) is not null)) return;

        var dedupKey = loadHd ? "H:" + thumbKey : "M:" + thumbKey;
        var ticket = new LoadTicket(ct, generation);
        while (true)
        {
            if (_loadingKeys.TryAdd(dedupKey, ticket)) break;
            if (!_loadingKeys.TryGetValue(dedupKey, out var existing)) continue;
            var existingStale = existing.Ct.IsCancellationRequested ||
                                (existing.Generation > 0 && existing.Generation != CurrentViewportGeneration);
            if (!existingStale) return;
            if (_loadingKeys.TryUpdate(dedupKey, ticket, existing)) break;
        }

        EnsureDecodeWorkersStarted();

        var job = new DecodeJob(thumbKey, originalPath, loadHd, highPriority, ct, generation, dedupKey, ticket);
        lock (_decodeGate)
        {
            if (_disposed)
            {
                _loadingKeys.TryRemove(new KeyValuePair<string, LoadTicket>(dedupKey, ticket));
                return;
            }
            if (highPriority) _highDecodeQueue.Enqueue(job);
            else _lowDecodeQueue.Enqueue(job);
        }

        ReleaseDecodeSignals(1);
    }

    private void EnsureDecodeWorkersStarted()
    {
        if (_workersStarted) return;
        lock (_decodeGate)
        {
            if (_workersStarted || _disposed) return;
            _workersStarted = true;
            for (var id = 0; id < _maxDecodeConcurrency; id++)
            {
                var workerId = id;
                _ = Task.Run(() => DecodeWorkerLoopAsync(workerId));
            }
        }
    }

    private void ReleaseDecodeSignals(int count)
    {
        if (count <= 0 || _disposed) return;
        try { _decodeSignal.Release(count); } catch (ObjectDisposedException) { }
    }

    private async Task DecodeWorkerLoopAsync(int workerId)
    {
        while (!_disposed)
        {
            var atlasPageId = -1;
            MicroBatchJob? batchJob = null;
            DecodeJob? singleJob = null;

            lock (_decodeGate)
            {
                if (_disposed) return;
                var curGen = CurrentViewportGeneration;

                // 快拖模式下仅允许前 2 个工作线程参与解码，把 CPU 占用牢牢压低
                if (!_scrubMode || workerId < ScrubDecodeWorkers)
                {
                    if (_atlasPageQueue.Count > 0)
                    {
                        atlasPageId = _atlasPageQueue.Dequeue();
                    }

                    if (atlasPageId < 0)
                    {
                        while (_scrubBatchQueue.Count > 0)
                        {
                            var cand = _scrubBatchQueue.Dequeue();
                            if (cand.Generation == curGen) { batchJob = cand; break; }
                        }
                    }

                    if (atlasPageId < 0 && batchJob is null)
                    {
                        while (_highDecodeQueue.Count > 0)
                        {
                            var cand = _highDecodeQueue.Dequeue();
                            if (IsJobStale(cand, curGen))
                            {
                                _loadingKeys.TryRemove(new KeyValuePair<string, LoadTicket>(cand.DedupKey, cand.Ticket));
                                continue;
                            }
                            singleJob = cand;
                            break;
                        }
                    }

                    if (atlasPageId < 0 && batchJob is null && singleJob is null && !_scrubMode)
                    {
                        while (_lowDecodeQueue.Count > 0)
                        {
                            var cand = _lowDecodeQueue.Dequeue();
                            if (IsJobStale(cand, curGen))
                            {
                                _loadingKeys.TryRemove(new KeyValuePair<string, LoadTicket>(cand.DedupKey, cand.Ticket));
                                continue;
                            }
                            singleJob = cand;
                            break;
                        }
                    }
                }
            }

            if (atlasPageId >= 0)
            {
                try
                {
                    if (!_migrating && !_disposed && _atlasStore.TryLoadPageIntoMemory(atlasPageId))
                    {
                        ThumbnailReady?.Invoke("");
                    }
                }
                catch { }
                finally
                {
                    _loadingAtlasPages.TryRemove(atlasPageId, out _);
                }
                continue;
            }

            if (batchJob is not null)
            {
                ProcessMicroBatchJob(batchJob);
                continue;
            }

            if (singleJob is not null)
            {
                await ProcessDecodeJobAsync(singleJob);
                continue;
            }

            try
            {
                await _decodeSignal.WaitAsync();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
    }

    private bool IsJobStale(DecodeJob job, long curGen) =>
        _migrating || _disposed || job.Ct.IsCancellationRequested || (job.Generation > 0 && job.Generation != curGen);

    private void ProcessMicroBatchJob(MicroBatchJob job)
    {
        try
        {
            if (_migrating || _disposed || job.Generation != CurrentViewportGeneration) return;

            var toFetch = new List<string>(job.Keys.Count);
            foreach (var k in job.Keys)
            {
                if (_hdMemCache.TryGet(k) is null && _microMemCache.TryGet(k) is null)
                {
                    toFetch.Add(k);
                }
            }
            if (toFetch.Count == 0) return;

            var blobs = _microStore.GetBatch(toFetch);
            if (blobs.Count == 0 || job.Generation != CurrentViewportGeneration) return;

            var decodedInChunk = 0;
            string? lastKey = null;
            foreach (var kv in blobs)
            {
                if (_migrating || _disposed || job.Generation != CurrentViewportGeneration) break;
                if (_hdMemCache.TryGet(kv.Key) is not null || _microMemCache.TryGet(kv.Key) is not null) continue;
                using var bmp = _decoder.DecodeBytes(kv.Value);
                if (bmp is null) continue;
                _microMemCache.Put(kv.Key, new SharedSkImage(bmp));
                lastKey = kv.Key;
                decodedInChunk++;
                if (decodedInChunk >= 12)
                {
                    decodedInChunk = 0;
                    ThumbnailReady?.Invoke(lastKey);
                }
            }
            if (decodedInChunk > 0 && lastKey is not null)
            {
                ThumbnailReady?.Invoke(lastKey);
            }
        }
        catch
        {
            // 批量微缩略图单批异常忽略
        }
    }

    private async Task ProcessDecodeJobAsync(DecodeJob job)
    {
        var thumbKey = job.ThumbKey;
        var ct = job.Ct;
        try
        {
            if (IsJobStale(job, CurrentViewportGeneration)) return;

            // 1. 仅屏幕内可见卡片或快拖纯 micro 阶段才先解 96px 微缩略图；屏幕外 HD 预取直接读高清图省去 SQLite 锁竞争
            var file = Path.Combine(ThumbsDir, thumbKey);
            var hdFileExists = job.LoadHd && File.Exists(file);
            if ((job.HighPriority || !hdFileExists) && _microMemCache.TryGet(thumbKey) is null)
            {
                var microBytes = _microStore.Get(thumbKey);
                if (microBytes is { Length: > 0 } && !IsJobStale(job, CurrentViewportGeneration))
                {
                    using var bmp = _decoder.DecodeBytes(microBytes);
                    if (bmp is not null)
                    {
                        _microMemCache.Put(thumbKey, new SharedSkImage(bmp));
                        ThumbnailReady?.Invoke(thumbKey);
                    }
                }
            }

            if (!job.LoadHd || IsJobStale(job, CurrentViewportGeneration)) return;

            // 2. 加载 384px 高清缩略图文件
            if (hdFileExists)
            {
                var bytes = await File.ReadAllBytesAsync(file, ct);
                if (IsJobStale(job, CurrentViewportGeneration)) return;
                using var bmp = _decoder.DecodeBytes(bytes);
                if (bmp is not null)
                {
                    _hdMemCache.Put(thumbKey, new SharedSkImage(bmp));
                    _missingHdKeys.TryRemove(thumbKey, out _);
                    // 若 micro-thumbs.db 尚缺此键，顺手补写（零额外原图 IO）
                    if (job.HighPriority && _microMemCache.TryGet(thumbKey) is null)
                    {
                        var microJpg = _decoder.EncodeJpeg(bmp, MicroSize, MicroQuality);
                        if (microJpg is { Length: > 0 }) _microStore.Put(thumbKey, microJpg);
                    }
                    ThumbnailReady?.Invoke(thumbKey);
                    return;
                }
            }

            // 3. 磁盘缓存缺失：按需从原图生成（带 LIFO 并发限制）
            if (!string.IsNullOrEmpty(job.OriginalPath) && File.Exists(job.OriginalPath))
            {
                var res = await GenerateThumbAsync(job.OriginalPath, urgent: true, ct);
                if (res.ThumbPath is not null && !IsJobStale(job, CurrentViewportGeneration))
                {
                    var regenerated = Path.Combine(ThumbsDir, res.ThumbPath);
                    if (File.Exists(regenerated))
                    {
                        var bytes = await File.ReadAllBytesAsync(regenerated, ct);
                        using var bmp = _decoder.DecodeBytes(bytes);
                        if (bmp is not null)
                        {
                            _hdMemCache.Put(thumbKey, new SharedSkImage(bmp));
                            _missingHdKeys.TryRemove(thumbKey, out _);
                            ThumbnailReady?.Invoke(thumbKey);
                            return;
                        }
                    }
                }
            }

            if (!IsJobStale(job, CurrentViewportGeneration) && !string.IsNullOrEmpty(job.OriginalPath))
            {
                _missingHdKeys.TryAdd(thumbKey, 0);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // 单张加载失败忽略
        }
        finally
        {
            _loadingKeys.TryRemove(new KeyValuePair<string, LoadTicket>(job.DedupKey, job.Ticket));
        }
    }

    private static void CompleteWokenEntries(List<WaitEntry>? woken)
    {
        if (woken is null) return;
        foreach (var entry in woken)
        {
            entry.Reg.Unregister();
            entry.Tcs.TrySetResult(true);
        }
    }

    // ---------- 缩略图生成（扫描 / 按需共用，双优先级调度） ----------

    public Task<ThumbGenResult> GenerateThumbAsync(string filePath, bool urgent = false, CancellationToken ct = default)
    {
        var thumbKey = ThumbPaths.ComputeThumbFileName(filePath);
        return _genTasks.GetOrAdd(thumbKey, _ => RunGenerateThumbAsync(filePath, thumbKey, urgent, ct));
    }

    private async Task<ThumbGenResult> RunGenerateThumbAsync(
        string filePath,
        string thumbKey,
        bool urgent,
        CancellationToken ct)
    {
        try
        {
            var acquired = await AcquireSlotAsync(urgent, ct);
            if (!acquired) return new ThumbGenResult(null, null, null);

            try
            {
                return await Task.Run(() =>
                {
                    if (ct.IsCancellationRequested) return new ThumbGenResult(null, null, null);
                    var decoded = _decoder.Decode(filePath, ThumbSize);
                    if (decoded is null) return new ThumbGenResult(null, null, null);

                    using (decoded.Bitmap)
                    {
                        var hdBytes = _decoder.EncodeJpeg(decoded.Bitmap, ThumbSize, ThumbQuality);
                        if (hdBytes is null || hdBytes.Length == 0)
                        {
                            return new ThumbGenResult(null, decoded.OriginalWidth, decoded.OriginalHeight);
                        }

                        var dest = Path.Combine(ThumbsDir, thumbKey);
                        AtomicWriteBytes(dest, hdBytes);

                        var microBytes = _decoder.EncodeJpeg(decoded.Bitmap, MicroSize, MicroQuality);
                        if (microBytes is { Length: > 0 })
                        {
                            _microStore.Put(thumbKey, microBytes);
                        }

                        return new ThumbGenResult(thumbKey, decoded.OriginalWidth, decoded.OriginalHeight);
                    }
                }, ct);
            }
            finally
            {
                ReleaseSlot();
            }
        }
        catch (OperationCanceledException)
        {
            return new ThumbGenResult(null, null, null);
        }
        catch
        {
            return new ThumbGenResult(null, null, null);
        }
        finally
        {
            _genTasks.TryRemove(thumbKey, out _);
        }
    }

    private Task<bool> AcquireSlotAsync(bool urgent, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromResult(false);
        WaitEntry entry;
        lock (_slotGate)
        {
            if (_activeWorkers < _maxConcurrency)
            {
                _activeWorkers++;
                return Task.FromResult(true);
            }

            entry = new WaitEntry();
            if (urgent) _urgentQueue.Push(entry);
            else _bgQueue.Enqueue(entry);
        }

        if (ct.CanBeCanceled)
        {
            var reg = ct.Register(static state =>
            {
                var (gate, e) = ((object, WaitEntry))state!;
                lock (gate)
                {
                    if (e.Granted || e.Canceled) return;
                    e.Canceled = true;
                }
                e.Tcs.TrySetResult(false);
            }, (_slotGate, entry));

            bool alreadyDone;
            lock (_slotGate)
            {
                alreadyDone = entry.Granted || entry.Canceled;
                if (!alreadyDone) entry.Reg = reg;
            }
            if (alreadyDone) reg.Unregister();
        }
        return entry.Tcs.Task;
    }

    private void ReleaseSlot()
    {
        List<WaitEntry>? woken;
        lock (_slotGate)
        {
            _activeWorkers--;
            woken = CollectWakeWaitersUnlocked();
        }
        CompleteWokenEntries(woken);
    }

    private List<WaitEntry>? CollectWakeWaitersUnlocked()
    {
        List<WaitEntry>? woken = null;
        while (_activeWorkers < _maxConcurrency)
        {
            WaitEntry? next = null;
            while (_urgentQueue.Count > 0)
            {
                var cand = _urgentQueue.Pop();
                if (!cand.Canceled) { next = cand; break; }
            }
            while (next is null && _bgQueue.Count > 0)
            {
                var cand = _bgQueue.Dequeue();
                if (!cand.Canceled) { next = cand; break; }
            }
            if (next is null) break;
            next.Granted = true;
            _activeWorkers++;
            (woken ??= []).Add(next);
        }
        return woken;
    }

    // ---------- 后台低优先级从现有 thumbs/*.jpg 极速回填 96px 微缩略图包 ----------

    public void StartBackfillMicroThumbs()
    {
        StopBackfill();
        if (_migrating || string.IsNullOrEmpty(ThumbsDir)) return;

        var cts = new CancellationTokenSource();
        _backfillCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                // 延迟 2.5 秒再扫描回填，把启动瞬间 100% 磁盘与 SQLite 带宽留给首屏可见高清缩略图
                await Task.Delay(2500, ct);
                if (!Directory.Exists(ThumbsDir)) return;
                var existingKeys = _microStore.GetAllKeys();
                var pendingFiles = Directory.EnumerateFiles(ThumbsDir, "*.jpg")
                    .Where(f => !existingKeys.Contains(Path.GetFileName(f)))
                    .ToList();
                if (pendingFiles.Count == 0) return;

                var batch = new ConcurrentBag<(string Key, byte[] Data)>();
                var parallelOpts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 6),
                    CancellationToken = ct
                };

                const int chunkSize = 200;
                for (var i = 0; i < pendingFiles.Count; i += chunkSize)
                {
                    ct.ThrowIfCancellationRequested();
                    var slice = pendingFiles.GetRange(i, Math.Min(chunkSize, pendingFiles.Count - i));
                    Parallel.ForEach(slice, parallelOpts, file =>
                    {
                        try
                        {
                            var bytes = File.ReadAllBytes(file);
                            using var bmp = _decoder.DecodeBytes(bytes, MicroSize);
                            if (bmp is null) return;
                            var micro = _decoder.EncodeJpeg(bmp, MicroSize, MicroQuality);
                            if (micro is { Length: > 0 })
                            {
                                batch.Add((Path.GetFileName(file), micro));
                            }
                        }
                        catch { }
                    });

                    if (!batch.IsEmpty && !ct.IsCancellationRequested)
                    {
                        var toWrite = new List<(string, byte[])>(batch.Count);
                        while (batch.TryTake(out var item)) toWrite.Add(item);
                        _microStore.PutBatch(toWrite);
                    }
                }

                // 回填完 micro-thumbs.db 后顺手补建新图集页
                if (!ct.IsCancellationRequested)
                {
                    StartAtlasWarmupAndBuild(_orderedKeyProvider, initialDelayMs: 500);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    public void StopBackfill()
    {
        var old = Interlocked.Exchange(ref _backfillCts, null);
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    // ---------- 64×64 RGB565 纹理图集后台预热与增量构建 ----------

    /// <summary>
    /// 启动图集后台预热与一次性构建：
    /// 1. 先低占用把已有 atlas.db 的全部 1024×1024 图集页解码成 RGB565 常驻内存（2 万张仅 ~80 页 / ~160MB，约 0.5 秒完成）；
    /// 2. 再把尚未编入图集的照片按浏览顺序每 256 张拼成一页落盘（持久化后下次启动跳过构建，仅需 0.5 秒预热）。
    /// </summary>
    public void StartAtlasWarmupAndBuild(Func<IReadOnlyList<string>>? orderedKeyProvider = null, int initialDelayMs = 1200)
    {
        if (orderedKeyProvider is not null) _orderedKeyProvider = orderedKeyProvider;
        StopAtlasTasks();
        if (_migrating || _disposed || string.IsNullOrEmpty(CacheBaseDir)) return;

        var cts = new CancellationTokenSource();
        _atlasCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                if (initialDelayMs > 0) await Task.Delay(initialDelayMs, ct);
                if (_migrating || _disposed || ct.IsCancellationRequested) return;

                // 阶段 1：温和预热已有图集页到 RGB565 常驻内存（单线程轻节拍，不与首屏 HD 争抢）
                var pageIds = _atlasStore.GetAllPageIds();
                var loadedAny = false;
                for (var i = 0; i < pageIds.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_migrating || _disposed) return;
                    if (_atlasStore.TryLoadPageIntoMemory(pageIds[i]))
                    {
                        loadedAny = true;
                    }
                    if ((i & 3) == 3) await Task.Delay(4, ct);
                }
                if (loadedAny && !ct.IsCancellationRequested)
                {
                    ThumbnailReady?.Invoke("");
                }

                // 阶段 2：按默认时间倒序收集尚未入图集的键，每 256 张打包成 1 页（低 CPU 2 核并发）
                var missingKeys = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var provider = _orderedKeyProvider;
                if (provider is not null)
                {
                    try
                    {
                        var ordered = provider();
                        for (var i = 0; i < ordered.Count; i++)
                        {
                            var k = ordered[i];
                            if (string.IsNullOrEmpty(k) || !seen.Add(k)) continue;
                            if (!_atlasStore.ContainsKey(k)) missingKeys.Add(k);
                        }
                    }
                    catch { }
                }

                // 补齐 micro-thumbs.db 中其他未覆盖的键
                foreach (var k in _microStore.GetAllKeys())
                {
                    if (seen.Add(k) && !_atlasStore.ContainsKey(k)) missingKeys.Add(k);
                }
                if (missingKeys.Count == 0) return;

                var parallelOpts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = 2,
                    CancellationToken = ct
                };

                for (var offset = 0; offset < missingKeys.Count; offset += ThumbAtlasStore.SlotsPerPage)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_migrating || _disposed) return;

                    var count = Math.Min(ThumbAtlasStore.SlotsPerPage, missingKeys.Count - offset);
                    var slice = missingKeys.GetRange(offset, count);
                    var microBlobs = _microStore.GetBatch(slice);

                    var decodedSlots = new SKBitmap?[count];
                    Parallel.For(0, count, parallelOpts, idx =>
                    {
                        var key = slice[idx];
                        if (microBlobs.TryGetValue(key, out var mBytes) && mBytes.Length > 0)
                        {
                            decodedSlots[idx] = _decoder.DecodeBytes(mBytes);
                            return;
                        }
                        var hdFile = Path.Combine(ThumbsDir, key);
                        if (File.Exists(hdFile))
                        {
                            try
                            {
                                var hdBytes = File.ReadAllBytes(hdFile);
                                decodedSlots[idx] = _decoder.DecodeBytes(hdBytes, ThumbAtlasStore.CellSize * 2);
                            }
                            catch { }
                        }
                    });

                    var pageItems = new List<(string Key, SKBitmap Bitmap)>(count);
                    try
                    {
                        for (var i = 0; i < count; i++)
                        {
                            if (decodedSlots[i] is { } bmp) pageItems.Add((slice[i], bmp));
                        }
                        if (pageItems.Count > 0 && !ct.IsCancellationRequested && !_migrating)
                        {
                            _atlasStore.AppendBatch(pageItems);
                            ThumbnailReady?.Invoke("");
                        }
                    }
                    finally
                    {
                        for (var i = 0; i < count; i++) decodedSlots[i]?.Dispose();
                    }

                    await Task.Delay(15, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    public void StopAtlasTasks()
    {
        var old = Interlocked.Exchange(ref _atlasCts, null);
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    // ---------- 缓存统计、清理与安全迁移 ----------

    public void RemoveCacheFiles(IEnumerable<string> photoPaths)
    {
        var keys = new List<string>();
        foreach (var p in photoPaths)
        {
            var key = ThumbPaths.ComputeThumbFileName(p);
            keys.Add(key);
            _microMemCache.Remove(key);
            _hdMemCache.Remove(key);
            TryDeleteFile(Path.Combine(ThumbsDir, key));
            TryDeleteFile(Path.Combine(PreviewsDir, key));
            TryDeleteFile(Path.Combine(PreviewsDir, ThumbPaths.ComputePreviewFileName(p)));
        }
        if (keys.Count > 0)
        {
            _microStore.RemoveKeys(keys);
            _atlasStore.RemoveKeys(keys);
        }
    }

    public StorageStats GetStorageStats(string dbPath)
    {
        var (tCount, tBytes) = MeasureDir(ThumbsDir);
        var (pCount, pBytes) = MeasureDir(PreviewsDir);
        var (mCount, mBytes) = _microStore.GetStats();
        var (_, _, aBytes) = _atlasStore.GetStats();
        long dbBytes = 0;
        foreach (var p in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
        {
            try { var fi = new FileInfo(p); if (fi.Exists) dbBytes += fi.Length; } catch { }
        }
        return new StorageStats(tBytes, tCount, mBytes + aBytes, mCount, pBytes, pCount, dbBytes, CacheBaseDir, DefaultCacheDir);
    }

    public void ClearPreviews()
    {
        if (_migrating) return;
        ClearDirFiles(PreviewsDir);
    }

    public void ClearThumbs()
    {
        if (_migrating) return;
        StopBackfill();
        StopAtlasTasks();
        _microMemCache.Clear();
        _hdMemCache.Clear();
        _missingHdKeys.Clear();
        _loadingAtlasPages.Clear();
        _microStore.Clear();
        _atlasStore.Clear();
        ClearDirFiles(ThumbsDir);
    }

    public static (bool Ok, string? Resolved, string? Error) ValidateCacheTargetDir(
        string targetDir,
        string currentBaseDir,
        IEnumerable<string> photoFolderPaths)
    {
        var trimmed = targetDir.Trim();
        if (string.IsNullOrEmpty(trimmed) || !Path.IsPathFullyQualified(trimmed))
            return (false, null, "请选择有效的绝对目录路径");

        var resolved = Path.GetFullPath(trimmed);
        var curBase = Path.GetFullPath(currentBaseDir);

        if (PathsEqual(resolved, curBase))
            return (false, null, "所选目录与当前缓存路径相同");

        var oldThumbs = Path.Combine(curBase, "thumbs");
        var oldPreviews = Path.Combine(curBase, "previews");
        var newThumbs = Path.Combine(resolved, "thumbs");
        var newPreviews = Path.Combine(resolved, "previews");
        if (IsSameOrChild(oldThumbs, resolved) || IsSameOrChild(oldPreviews, resolved) ||
            IsSameOrChild(newThumbs, oldThumbs) || IsSameOrChild(newPreviews, oldPreviews))
        {
            return (false, null, "目标目录与当前缓存子目录存在嵌套冲突，请选择其他目录");
        }

        foreach (var folder in photoFolderPaths)
        {
            if (IsSameOrChild(folder, resolved))
                return (false, null, "缓存目录不能位于已添加的相册文件夹内，否则缩略图会被重复扫描为照片");
        }

        try
        {
            Directory.CreateDirectory(resolved);
            var probe = Path.Combine(resolved, $".photobooth-write-test.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            TryDeleteFile(probe);
        }
        catch
        {
            return (false, null, "目标目录不可写，请检查磁盘权限或选择其他位置");
        }

        return (true, resolved, null);
    }

    public void CancelMigration()
    {
        if (_migrating) _migrationCancelRequested = true;
    }

    public async Task<CacheMigrateResult> MigrateCacheDirectoryAsync(
        string targetBaseDir,
        bool migrateFiles,
        Action<CacheMigrationProgress>? onProgress = null)
    {
        if (_migrating) return new CacheMigrateResult(false, 0, 0, 0, "已有缓存迁移任务正在进行中");
        _migrating = true;
        _migrationCancelRequested = false;
        StopBackfill();
        StopAtlasTasks();

        try
        {
            onProgress?.Invoke(new CacheMigrationProgress("preparing", 0, 0, 0, 0));
            var pending = _genTasks.Values.ToArray();
            if (pending.Length > 0) await Task.WhenAll(pending);

            var oldBase = CacheBaseDir;
            var oldThumbs = ThumbsDir;
            var oldPreviews = PreviewsDir;
            var oldMicroDb = _microStore.DbPath;
            var oldAtlasDb = _atlasStore.DbPath;
            var nextBase = Path.GetFullPath(targetBaseDir);
            var nextThumbs = Path.Combine(nextBase, "thumbs");
            var nextPreviews = Path.Combine(nextBase, "previews");

            if (!migrateFiles)
            {
                Initialize(nextBase);
                onProgress?.Invoke(new CacheMigrationProgress("done", 0, 0, 0, 0));
                return new CacheMigrateResult(false, 0, 0, 0);
            }

            // 先关闭 micro-thumbs.db 与 atlas.db 并做 WAL checkpoint，确保单文件完整可拷贝
            _microStore.Close();
            _atlasStore.Close();

            var entries = new List<(string Src, string Dest, long Size)>();
            long totalBytes = 0;

            void Collect(string srcDir, string destDir)
            {
                if (!Directory.Exists(srcDir)) return;
                foreach (var src in Directory.EnumerateFiles(srcDir))
                {
                    var name = Path.GetFileName(src);
                    if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var fi = new FileInfo(src);
                        entries.Add((src, Path.Combine(destDir, name), fi.Length));
                        totalBytes += fi.Length;
                    }
                    catch { }
                }
            }

            Collect(oldThumbs, nextThumbs);
            Collect(oldPreviews, nextPreviews);
            if (!string.IsNullOrEmpty(oldMicroDb) && File.Exists(oldMicroDb))
            {
                var fi = new FileInfo(oldMicroDb);
                entries.Add((oldMicroDb, Path.Combine(nextBase, "micro-thumbs.db"), fi.Length));
                totalBytes += fi.Length;
            }
            if (!string.IsNullOrEmpty(oldAtlasDb) && File.Exists(oldAtlasDb))
            {
                var fi = new FileInfo(oldAtlasDb);
                entries.Add((oldAtlasDb, Path.Combine(nextBase, "atlas.db"), fi.Length));
                totalBytes += fi.Length;
            }

            if (_migrationCancelRequested)
            {
                _microStore.Open(oldBase);
                _atlasStore.Open(oldBase);
                return new CacheMigrateResult(true, 0, 0, 0);
            }

            Directory.CreateDirectory(nextThumbs);
            Directory.CreateDirectory(nextPreviews);

            // 磁盘剩余空间检查
            var toCopy = new bool[entries.Count];
            long bytesNeeded = 0;
            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (File.Exists(e.Dest) && new FileInfo(e.Dest).Length == e.Size)
                {
                    toCopy[i] = false;
                    continue;
                }
                toCopy[i] = true;
                bytesNeeded += e.Size;
            }

            if (bytesNeeded > 0)
            {
                try
                {
                    var root = Path.GetPathRoot(nextBase);
                    if (!string.IsNullOrEmpty(root))
                    {
                        var di = new DriveInfo(root);
                        if (di.AvailableFreeSpace < bytesNeeded + 16L * 1024 * 1024)
                        {
                            _microStore.Open(oldBase);
                            _atlasStore.Open(oldBase);
                            var msg = $"目标磁盘剩余空间不足（可用 {FormatBytes(di.AvailableFreeSpace)}，迁移至少需要 {FormatBytes(bytesNeeded)}）";
                            onProgress?.Invoke(new CacheMigrationProgress("error", 0, entries.Count, 0, totalBytes, msg));
                            return new CacheMigrateResult(false, 0, 0, 0, msg);
                        }
                    }
                }
                catch { }
            }

            var total = entries.Count;
            var done = 0;
            long copiedBytes = 0;
            var lastEmit = 0L;
            string? fatalError = null;
            var cursor = -1;
            var concurrency = Math.Clamp(_maxConcurrency, 2, 6);

            onProgress?.Invoke(new CacheMigrationProgress("copying", 0, total, 0, totalBytes));

            var workers = Enumerable.Range(0, Math.Min(concurrency, Math.Max(1, total)))
                .Select(_ => Task.Run(() =>
                {
                    while (true)
                    {
                        if (_migrationCancelRequested || fatalError is not null) return;
                        var idx = Interlocked.Increment(ref cursor);
                        if (idx >= total) return;
                        var e = entries[idx];
                        if (toCopy[idx])
                        {
                            var tmp = $"{e.Dest}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                            try
                            {
                                File.Copy(e.Src, tmp, overwrite: true);
                                File.Move(tmp, e.Dest, overwrite: true);
                            }
                            catch (IOException ex)
                            {
                                TryDeleteFile(tmp);
                                if (!File.Exists(e.Src)) { /* 源文件消失跳过 */ }
                                else
                                {
                                    Interlocked.CompareExchange(ref fatalError, $"复制缓存文件失败：{ex.Message}", null);
                                    return;
                                }
                            }
                            catch (Exception ex)
                            {
                                TryDeleteFile(tmp);
                                Interlocked.CompareExchange(ref fatalError, $"复制缓存文件失败：{ex.Message}", null);
                                return;
                            }
                        }

                        var d = Interlocked.Increment(ref done);
                        var cb = Interlocked.Add(ref copiedBytes, e.Size);
                        var now = Environment.TickCount64;
                        var prev = Interlocked.Read(ref lastEmit);
                        if (d == total || (now - prev >= 60 && Interlocked.CompareExchange(ref lastEmit, now, prev) == prev))
                        {
                            onProgress?.Invoke(new CacheMigrationProgress("copying", d, total, cb, totalBytes));
                        }
                    }
                })).ToArray();

            await Task.WhenAll(workers);

            if (fatalError is not null)
            {
                _microStore.Open(oldBase);
                _atlasStore.Open(oldBase);
                onProgress?.Invoke(new CacheMigrationProgress("error", done, total, copiedBytes, totalBytes, fatalError));
                return new CacheMigrateResult(false, 0, 0, 0, fatalError);
            }
            if (_migrationCancelRequested)
            {
                _microStore.Open(oldBase);
                _atlasStore.Open(oldBase);
                return new CacheMigrateResult(true, 0, 0, 0);
            }

            // 全部复制成功 → 原子切换新目录
            Initialize(nextBase);

            // 清理旧目录已迁移文件
            onProgress?.Invoke(new CacheMigrationProgress("cleaning", total, total, totalBytes, totalBytes));
            var skippedCleanup = 0;
            foreach (var e in entries)
            {
                try
                {
                    if (File.Exists(e.Src)) File.Delete(e.Src);
                }
                catch
                {
                    skippedCleanup++;
                }
            }
            if (!string.IsNullOrEmpty(oldMicroDb))
            {
                TryDeleteFile(oldMicroDb + "-wal");
                TryDeleteFile(oldMicroDb + "-shm");
            }
            if (!string.IsNullOrEmpty(oldAtlasDb))
            {
                TryDeleteFile(oldAtlasDb + "-wal");
                TryDeleteFile(oldAtlasDb + "-shm");
            }
            if (!PathsEqual(oldBase, DefaultCacheDir))
            {
                TryDeleteEmptyDir(oldThumbs);
                TryDeleteEmptyDir(oldPreviews);
            }

            onProgress?.Invoke(new CacheMigrationProgress("done", total, total, totalBytes, totalBytes));
            return new CacheMigrateResult(false, total, totalBytes, skippedCleanup);
        }
        finally
        {
            _migrating = false;
            _migrationCancelRequested = false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        StopBackfill();
        StopAtlasTasks();
        lock (_decodeGate)
        {
            _atlasPageQueue.Clear();
            _scrubBatchQueue.Clear();
            _highDecodeQueue.Clear();
            _lowDecodeQueue.Clear();
        }
        try { _decodeSignal.Release(_maxDecodeConcurrency + 2); } catch { }
        _decodeSignal.Dispose();
        _microMemCache.Dispose();
        _hdMemCache.Dispose();
        _atlasStore.Dispose();
        _microStore.Dispose();
    }

    // ---------- Helpers ----------

    private static void AtomicWriteBytes(string dest, byte[] data)
    {
        var tmp = $"{dest}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, dest, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tmp);
            throw;
        }
    }

    private static (int Count, long Bytes) MeasureDir(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return (0, 0);
        var count = 0;
        long bytes = 0;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            try { bytes += new FileInfo(file).Length; count++; } catch { }
        }
        return (count, bytes);
    }

    private static void ClearDirFiles(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            TryDeleteFile(file);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteEmptyDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch { }
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsSameOrChild(string parent, string child)
    {
        var p = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var c = Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(p, c, StringComparison.OrdinalIgnoreCase) ||
               c.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static string FormatBytes(long? bytes)
    {
        if (bytes is null or < 0) return "—";
        var b = bytes.Value;
        if (b < 1024) return $"{b} B";
        if (b < 1024L * 1024) return $"{b / 1024.0:F1} KB";
        if (b < 1024L * 1024 * 1024) return $"{b / (1024.0 * 1024.0):F1} MB";
        return $"{b / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}
