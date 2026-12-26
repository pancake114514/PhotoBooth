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
        EstimatedBytes = (long)bitmap.Width * bitmap.Height * 4L;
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
    private readonly SkImageLruCache _microMemCache = new(48L * 1024 * 1024);
    private readonly SkImageLruCache _hdMemCache = new(384L * 1024 * 1024);
    private readonly ConcurrentDictionary<string, Task<ThumbGenResult>> _genTasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LoadTicket> _loadingKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _missingHdKeys = new(StringComparer.Ordinal);
    private readonly object _slotGate = new();
    private readonly Stack<WaitEntry> _urgentQueue = new();
    private readonly Queue<WaitEntry> _bgQueue = new();

    // 两级优先解码通道：屏幕内可见卡片始终先于屏幕外预取卡片解码 HD
    private readonly object _decodeGate = new();
    private readonly Queue<WaitEntry> _highDecodeQueue = new();
    private readonly Queue<WaitEntry> _lowDecodeQueue = new();
    private readonly int _maxDecodeConcurrency = Math.Clamp(Environment.ProcessorCount / 2, 4, 8);
    private int _activeDecoders;

    private int _maxConcurrency = 4;
    private int _activeWorkers;
    private volatile bool _migrating;
    private volatile bool _migrationCancelRequested;
    private CancellationTokenSource? _backfillCts;

    private sealed class LoadTicket(CancellationToken ct)
    {
        public CancellationToken Ct { get; } = ct;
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
        var resolved = Path.GetFullPath(baseDir);
        var nextThumbs = Path.Combine(resolved, "thumbs");
        var nextPreviews = Path.Combine(resolved, "previews");
        Directory.CreateDirectory(nextThumbs);
        Directory.CreateDirectory(nextPreviews);
        _microStore.Open(resolved);

        CacheBaseDir = resolved;
        ThumbsDir = nextThumbs;
        PreviewsDir = nextPreviews;
        if (string.IsNullOrEmpty(DefaultCacheDir)) DefaultCacheDir = resolved;

        _microMemCache.Clear();
        _hdMemCache.Clear();
        _missingHdKeys.Clear();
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
    /// 请求把某张缩略图加载到内存：
    /// 1. 屏幕内可见卡片（highPriority=true）先从单文件 micro-thumbs.db 秒出 96px，随即高优加载 384px 高清替换；
    /// 2. 屏幕外预取卡片（highPriority=false）走低优通道，不抢占首屏可见卡片解码带宽，且直接加载 HD 跳过无意义 micro 解码；
    /// 3. 若磁盘无缓存且传入原图路径，按 urgent LIFO 优先级按需重建并同时落盘两级缓存。
    /// </summary>
    public void RequestLoad(string thumbKey, string? originalPath, bool loadHd, CancellationToken ct, bool highPriority = true)
    {
        if (string.IsNullOrEmpty(thumbKey) || _migrating || ct.IsCancellationRequested) return;
        if (loadHd && _hdMemCache.TryGet(thumbKey) is not null) return;
        if (!loadHd && (_hdMemCache.TryGet(thumbKey) is not null || _microMemCache.TryGet(thumbKey) is not null)) return;

        var dedupKey = loadHd ? "H:" + thumbKey : "M:" + thumbKey;
        var ticket = new LoadTicket(ct);
        while (true)
        {
            if (_loadingKeys.TryAdd(dedupKey, ticket)) break;
            if (!_loadingKeys.TryGetValue(dedupKey, out var existing)) continue;
            // 若旧任务已取消但尚未退出 finally，用新票据覆盖，防止新视口的高清请求被误吞
            if (!existing.Ct.IsCancellationRequested) return;
            if (_loadingKeys.TryUpdate(dedupKey, ticket, existing)) break;
        }

        _ = Task.Run(async () =>
        {
            var gateEntered = false;
            try
            {
                if (ct.IsCancellationRequested || _migrating) return;
                gateEntered = await AcquireDecodeSlotAsync(highPriority, ct);
                if (!gateEntered || ct.IsCancellationRequested || _migrating) return;

                // 1. 仅屏幕内可见卡片或快拖纯 micro 阶段才先解 96px 微缩略图；屏幕外 HD 预取直接读高清图省去 SQLite 锁竞争
                var file = Path.Combine(ThumbsDir, thumbKey);
                var hdFileExists = loadHd && File.Exists(file);
                if ((highPriority || !hdFileExists) && _microMemCache.TryGet(thumbKey) is null)
                {
                    var microBytes = _microStore.Get(thumbKey);
                    if (microBytes is { Length: > 0 } && !ct.IsCancellationRequested)
                    {
                        using var bmp = _decoder.DecodeBytes(microBytes);
                        if (bmp is not null)
                        {
                            _microMemCache.Put(thumbKey, new SharedSkImage(bmp));
                            ThumbnailReady?.Invoke(thumbKey);
                        }
                    }
                }

                if (!loadHd || ct.IsCancellationRequested || _migrating) return;

                // 2. 加载 384px 高清缩略图文件
                if (hdFileExists)
                {
                    var bytes = await File.ReadAllBytesAsync(file, ct);
                    if (ct.IsCancellationRequested) return;
                    using var bmp = _decoder.DecodeBytes(bytes);
                    if (bmp is not null)
                    {
                        _hdMemCache.Put(thumbKey, new SharedSkImage(bmp));
                        _missingHdKeys.TryRemove(thumbKey, out _);
                        // 若 micro-thumbs.db 尚缺此键，顺手补写（零额外原图 IO）
                        if (highPriority && _microMemCache.TryGet(thumbKey) is null)
                        {
                            var microJpg = _decoder.EncodeJpeg(bmp, MicroSize, MicroQuality);
                            if (microJpg is { Length: > 0 }) _microStore.Put(thumbKey, microJpg);
                        }
                        ThumbnailReady?.Invoke(thumbKey);
                        return;
                    }
                }

                // 3. 磁盘缓存缺失：按需从原图生成（带 LIFO 并发限制）
                if (!string.IsNullOrEmpty(originalPath) && File.Exists(originalPath))
                {
                    var res = await GenerateThumbAsync(originalPath, urgent: true, ct);
                    if (res.ThumbPath is not null && !ct.IsCancellationRequested)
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

                if (!ct.IsCancellationRequested && !string.IsNullOrEmpty(originalPath))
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
                if (gateEntered) ReleaseDecodeSlot();
                _loadingKeys.TryRemove(new KeyValuePair<string, LoadTicket>(dedupKey, ticket));
            }
        });
    }

    private Task<bool> AcquireDecodeSlotAsync(bool highPriority, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromResult(false);
        WaitEntry entry;
        lock (_decodeGate)
        {
            if (_activeDecoders < _maxDecodeConcurrency)
            {
                _activeDecoders++;
                return Task.FromResult(true);
            }

            entry = new WaitEntry();
            if (highPriority) _highDecodeQueue.Enqueue(entry);
            else _lowDecodeQueue.Enqueue(entry);
        }

        // 在锁外注册 CancellationToken，彻底杜绝 Cancel() 与 ReleaseDecodeSlot() 之间的锁序死锁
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
            }, (_decodeGate, entry));

            bool alreadyDone;
            lock (_decodeGate)
            {
                alreadyDone = entry.Granted || entry.Canceled;
                if (!alreadyDone) entry.Reg = reg;
            }
            if (alreadyDone) reg.Unregister();
        }
        return entry.Tcs.Task;
    }

    private void ReleaseDecodeSlot()
    {
        List<WaitEntry>? woken = null;
        lock (_decodeGate)
        {
            _activeDecoders--;
            while (_activeDecoders < _maxDecodeConcurrency)
            {
                WaitEntry? next = null;
                while (_highDecodeQueue.Count > 0)
                {
                    var cand = _highDecodeQueue.Dequeue();
                    if (!cand.Canceled) { next = cand; break; }
                }
                while (next is null && _lowDecodeQueue.Count > 0)
                {
                    var cand = _lowDecodeQueue.Dequeue();
                    if (!cand.Canceled) { next = cand; break; }
                }
                if (next is null) break;
                next.Granted = true;
                _activeDecoders++;
                (woken ??= []).Add(next);
            }
        }
        // 在锁外非阻塞解绑 Reg 并唤醒等待者，绝对不会因 Dispose() 等待回调而与 UI 线程死锁
        CompleteWokenEntries(woken);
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
        if (keys.Count > 0) _microStore.RemoveKeys(keys);
    }

    public StorageStats GetStorageStats(string dbPath)
    {
        var (tCount, tBytes) = MeasureDir(ThumbsDir);
        var (pCount, pBytes) = MeasureDir(PreviewsDir);
        var (mCount, mBytes) = _microStore.GetStats();
        long dbBytes = 0;
        foreach (var p in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
        {
            try { var fi = new FileInfo(p); if (fi.Exists) dbBytes += fi.Length; } catch { }
        }
        return new StorageStats(tBytes, tCount, mBytes, mCount, pBytes, pCount, dbBytes, CacheBaseDir, DefaultCacheDir);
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
        _microMemCache.Clear();
        _hdMemCache.Clear();
        _missingHdKeys.Clear();
        _microStore.Clear();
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

        try
        {
            onProgress?.Invoke(new CacheMigrationProgress("preparing", 0, 0, 0, 0));
            var pending = _genTasks.Values.ToArray();
            if (pending.Length > 0) await Task.WhenAll(pending);

            var oldBase = CacheBaseDir;
            var oldThumbs = ThumbsDir;
            var oldPreviews = PreviewsDir;
            var oldMicroDb = _microStore.DbPath;
            var nextBase = Path.GetFullPath(targetBaseDir);
            var nextThumbs = Path.Combine(nextBase, "thumbs");
            var nextPreviews = Path.Combine(nextBase, "previews");

            if (!migrateFiles)
            {
                Initialize(nextBase);
                onProgress?.Invoke(new CacheMigrationProgress("done", 0, 0, 0, 0));
                return new CacheMigrateResult(false, 0, 0, 0);
            }

            // 先关闭 micro-thumbs.db 并做 WAL checkpoint，确保单文件完整可拷贝
            _microStore.Close();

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

            if (_migrationCancelRequested)
            {
                _microStore.Open(oldBase);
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
                onProgress?.Invoke(new CacheMigrationProgress("error", done, total, copiedBytes, totalBytes, fatalError));
                return new CacheMigrateResult(false, 0, 0, 0, fatalError);
            }
            if (_migrationCancelRequested)
            {
                _microStore.Open(oldBase);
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
        StopBackfill();
        _microMemCache.Dispose();
        _hdMemCache.Dispose();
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
