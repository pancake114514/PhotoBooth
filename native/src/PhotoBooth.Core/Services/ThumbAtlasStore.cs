using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace PhotoBooth.Core.Services;

public readonly record struct AtlasSlot(int PageId, int Slot);

/// <summary>
/// 单文件 64×64 RGB565 纹理图集库（atlas.db）：
/// - 每页 1024×1024（16×16 = 256 张居中裁切的 64px 微缩略图），磁盘 JPEG ~90KB/页，2 万张仅 ~80 页 (~7.5MB)；
/// - 解码到内存采用 SKColorType.Rgb565（2 字节/像素，仅 2MB/页），2 万张全库仅 ~160MB 即可 100% 常驻内存/显存；
/// - 狂拖进度条时 0 磁盘 I/O、0 SQLite 查询、0 JPEG 解码、0 单图纹理上传，直接按 UV 矩形批绘满屏缩略图。
/// </summary>
public sealed class ThumbAtlasStore : IDisposable
{
    public const int CellSize = 64;
    public const int GridCols = 16;
    public const int GridRows = 16;
    public const int SlotsPerPage = GridCols * GridRows; // 256
    public const int PagePixelSize = CellSize * GridCols; // 1024
    public const int PageJpegQuality = 82;

    private readonly object _dbGate = new();
    private readonly ConcurrentDictionary<string, AtlasSlot> _index = new(StringComparer.Ordinal);
    private readonly SkImageLruCache _pageMemCache = new(256L * 1024 * 1024); // 可同时常驻 128 页 = 32,768 张
    private SqliteConnection? _conn;
    private string _dbPath = "";

    public string DbPath => _dbPath;
    public int IndexedCount => _index.Count;

    public static SKRect GetSourceRect(int slot)
    {
        var col = slot % GridCols;
        var row = slot / GridCols;
        // 0.5px 内缩防止双线性采样在 16×16 图集相邻格之间发生边缘渗色
        var x = col * CellSize + 0.5f;
        var y = row * CellSize + 0.5f;
        return new SKRect(x, y, x + CellSize - 1f, y + CellSize - 1f);
    }

    public void Open(string baseDir)
    {
        lock (_dbGate)
        {
            CloseUnlocked();
            Directory.CreateDirectory(baseDir);
            _dbPath = Path.Combine(baseDir, "atlas.db");
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Shared
            };
            _conn = new SqliteConnection(csb.ToString());
            _conn.Open();

            ExecUnlocked("PRAGMA journal_mode = WAL;");
            ExecUnlocked("PRAGMA synchronous = NORMAL;");
            ExecUnlocked("PRAGMA temp_store = MEMORY;");
            ExecUnlocked("PRAGMA cache_size = -16000;");
            ExecUnlocked("PRAGMA mmap_size = 67108864;");
            ExecUnlocked("""
                CREATE TABLE IF NOT EXISTS atlas_pages (
                  page_id INTEGER PRIMARY KEY,
                  data BLOB NOT NULL,
                  used_slots INTEGER NOT NULL,
                  updated_at INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS atlas_index (
                  key TEXT PRIMARY KEY,
                  page_id INTEGER NOT NULL,
                  slot INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_atlas_page ON atlas_index(page_id);
                """);

            LoadIndexUnlocked();
        }
    }

    private void LoadIndexUnlocked()
    {
        _index.Clear();
        _pageMemCache.Clear();
        if (_conn is null) return;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT key, page_id, slot FROM atlas_index";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            _index[r.GetString(0)] = new AtlasSlot(r.GetInt32(1), r.GetInt32(2));
        }
    }

    public void Close()
    {
        lock (_dbGate)
        {
            CloseUnlocked();
        }
    }

    private void CloseUnlocked()
    {
        _index.Clear();
        _pageMemCache.Clear();
        if (_conn is not null)
        {
            try { ExecUnlocked("PRAGMA wal_checkpoint(TRUNCATE);"); } catch { }
            _conn.Dispose();
            _conn = null;
            SqliteConnection.ClearAllPools();
        }
    }

    public void Dispose()
    {
        Close();
        _pageMemCache.Dispose();
    }

    private void ExecUnlocked(string sql)
    {
        if (_conn is null) return;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ---------- 零锁热路径查询 ----------

    public bool ContainsKey(string key) => _index.ContainsKey(key);

    public bool TryGetSlot(string key, out AtlasSlot slot) => _index.TryGetValue(key, out slot);

    /// <summary>同步零锁读取图集页与 UV 裁切框；未在内存中返回 (null, default, pageId) 供按需解码</summary>
    public (SharedSkImage? PageImage, SKRect SourceRect, int MissingPageId) TryGetTile(string key)
    {
        if (!_index.TryGetValue(key, out var slot)) return (null, default, -1);
        var pageKey = PageCacheKey(slot.PageId);
        var img = _pageMemCache.TryGet(pageKey);
        if (img is null) return (null, default, slot.PageId);
        return (img, GetSourceRect(slot.Slot), -1);
    }

    public bool IsPageInMemory(int pageId) => _pageMemCache.TryGet(PageCacheKey(pageId)) is not null;

    /// <summary>按需将整张 1024×1024 图集页解码为 RGB565 放入常驻内存（单次解码立得 256 张图）</summary>
    public bool TryLoadPageIntoMemory(int pageId)
    {
        var cacheKey = PageCacheKey(pageId);
        if (_pageMemCache.TryGet(cacheKey) is not null) return false;

        byte[]? blob;
        lock (_dbGate)
        {
            if (_conn is null) return false;
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT data FROM atlas_pages WHERE page_id = $pid";
            cmd.Parameters.AddWithValue("$pid", pageId);
            blob = cmd.ExecuteScalar() as byte[];
        }
        if (blob is null || blob.Length == 0) return false;

        using var bmp = DecodeToRgb565(blob);
        if (bmp is null) return false;

        // 动态确保图集页缓存足够容纳全库页数（上限 384MB ≈ 192 页 ≈ 49,000 张照片）
        var estimatedAllPagesBytes = Math.Min(384L * 1024 * 1024, (long)(Math.Max(1, (_index.Count + SlotsPerPage - 1) / SlotsPerPage) + 4) * (PagePixelSize * PagePixelSize * 2L));
        _pageMemCache.EnsureMinMaxBytes(estimatedAllPagesBytes);

        _pageMemCache.Put(cacheKey, new SharedSkImage(bmp));
        return true;
    }

    public List<int> GetAllPageIds()
    {
        lock (_dbGate)
        {
            var ids = new List<int>();
            if (_conn is null) return ids;
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT page_id FROM atlas_pages ORDER BY page_id ASC";
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetInt32(0));
            return ids;
        }
    }

    /// <summary>
    /// 批量将一批已解码缩略图拼入 1024×1024 图集页并原子落盘（复用最后一页空槽，满 256 格自动开新页）。
    /// 返回本次成功写入的条数。
    /// </summary>
    public int AppendBatch(IReadOnlyList<(string Key, SKBitmap Bitmap)> items)
    {
        if (items.Count == 0) return 0;

        // 过滤已在图集中的键
        var pending = new List<(string Key, SKBitmap Bitmap)>(items.Count);
        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.Key) || item.Bitmap.Width <= 0 || item.Bitmap.Height <= 0) continue;
            if (_index.ContainsKey(item.Key)) continue;
            pending.Add(item);
        }
        if (pending.Count == 0) return 0;

        var writtenTotal = 0;
        var cursor = 0;

        while (cursor < pending.Count)
        {
            int pageId;
            int startSlot;
            byte[]? existingBlob = null;

            lock (_dbGate)
            {
                if (_conn is null) return writtenTotal;
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "SELECT page_id, used_slots, data FROM atlas_pages ORDER BY page_id DESC LIMIT 1";
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    var lastPageId = r.GetInt32(0);
                    var used = r.GetInt32(1);
                    if (used < SlotsPerPage)
                    {
                        pageId = lastPageId;
                        startSlot = used;
                        existingBlob = r.GetValue(2) as byte[];
                    }
                    else
                    {
                        pageId = lastPageId + 1;
                        startSlot = 0;
                    }
                }
                else
                {
                    pageId = 0;
                    startSlot = 0;
                }
            }

            var capacity = SlotsPerPage - startSlot;
            var take = Math.Min(capacity, pending.Count - cursor);
            var addedSlots = new List<(string Key, int Slot)>(take);

            // 在 1024×1024 RGB565 画布上绘制已有半页 + 新槽位（锁外完成全部图像合成与 JPEG 编码，不阻塞读取）
            using var sheetBmp = new SKBitmap(new SKImageInfo(PagePixelSize, PagePixelSize, SKColorType.Rgb565, SKAlphaType.Opaque));
            using (var canvas = new SKCanvas(sheetBmp))
            {
                canvas.Clear(new SKColor(0x1a, 0x1a, 0x1c));
                if (existingBlob is { Length: > 0 })
                {
                    using var prevBmp = DecodeToRgb565(existingBlob);
                    if (prevBmp is not null)
                    {
                        canvas.DrawBitmap(prevBmp, 0, 0);
                    }
                }

                using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium };
                for (var i = 0; i < take; i++)
                {
                    var (key, srcBmp) = pending[cursor + i];
                    var slot = startSlot + i;
                    var col = slot % GridCols;
                    var row = slot / GridCols;
                    var dst = new SKRect(col * CellSize, row * CellSize, (col + 1) * CellSize, (row + 1) * CellSize);

                    float sw = srcBmp.Width;
                    float sh = srcBmp.Height;
                    var crop = Math.Min(sw, sh);
                    var sx = (sw - crop) / 2f;
                    var sy = (sh - crop) / 2f;
                    var src = new SKRect(sx, sy, sx + crop, sy + crop);

                    canvas.DrawBitmap(srcBmp, src, dst, paint);
                    addedSlots.Add((key, slot));
                }
                canvas.Flush();
            }

            byte[]? encodedJpeg;
            using (var img = SKImage.FromBitmap(sheetBmp))
            using (var encoded = img.Encode(SKEncodedImageFormat.Jpeg, PageJpegQuality))
            {
                encodedJpeg = encoded?.ToArray();
            }
            if (encodedJpeg is null || encodedJpeg.Length == 0)
            {
                cursor += take;
                continue;
            }

            var nextUsed = startSlot + take;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            lock (_dbGate)
            {
                if (_conn is null) return writtenTotal;
                using var tx = _conn.BeginTransaction();
                using (var pageCmd = _conn.CreateCommand())
                {
                    pageCmd.Transaction = tx;
                    pageCmd.CommandText = """
                        INSERT INTO atlas_pages (page_id, data, used_slots, updated_at)
                        VALUES ($pid, $data, $used, $t)
                        ON CONFLICT(page_id) DO UPDATE SET
                            data = excluded.data,
                            used_slots = excluded.used_slots,
                            updated_at = excluded.updated_at
                        """;
                    pageCmd.Parameters.AddWithValue("$pid", pageId);
                    pageCmd.Parameters.AddWithValue("$data", encodedJpeg);
                    pageCmd.Parameters.AddWithValue("$used", nextUsed);
                    pageCmd.Parameters.AddWithValue("$t", nowMs);
                    pageCmd.ExecuteNonQuery();
                }

                using (var idxCmd = _conn.CreateCommand())
                {
                    idxCmd.Transaction = tx;
                    idxCmd.CommandText = """
                        INSERT INTO atlas_index (key, page_id, slot)
                        VALUES ($k, $pid, $slot)
                        ON CONFLICT(key) DO UPDATE SET
                            page_id = excluded.page_id,
                            slot = excluded.slot
                        """;
                    var pK = idxCmd.Parameters.Add("$k", SqliteType.Text);
                    var pP = idxCmd.Parameters.Add("$pid", SqliteType.Integer);
                    var pS = idxCmd.Parameters.Add("$slot", SqliteType.Integer);
                    pP.Value = pageId;
                    foreach (var (key, slot) in addedSlots)
                    {
                        pK.Value = key;
                        pS.Value = slot;
                        idxCmd.ExecuteNonQuery();
                    }
                }
                tx.Commit();
            }

            // 同步更新内存索引与 RGB565 图集缓存，立即可用于渲染
            foreach (var (key, slot) in addedSlots)
            {
                _index[key] = new AtlasSlot(pageId, slot);
            }
            _pageMemCache.Put(PageCacheKey(pageId), new SharedSkImage(sheetBmp));

            writtenTotal += take;
            cursor += take;
        }

        return writtenTotal;
    }

    public void RemoveKeys(IEnumerable<string> keys)
    {
        var list = keys as IList<string> ?? keys.ToList();
        if (list.Count == 0) return;

        foreach (var k in list) _index.TryRemove(k, out _);

        lock (_dbGate)
        {
            if (_conn is null) return;
            using var tx = _conn.BeginTransaction();
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM atlas_index WHERE key = $k";
            var pK = cmd.Parameters.Add("$k", SqliteType.Text);
            foreach (var k in list)
            {
                pK.Value = k;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void Clear()
    {
        _index.Clear();
        _pageMemCache.Clear();
        lock (_dbGate)
        {
            if (_conn is null) return;
            ExecUnlocked("DELETE FROM atlas_index;");
            ExecUnlocked("DELETE FROM atlas_pages;");
            ExecUnlocked("VACUUM;");
        }
    }

    public (int KeyCount, int PageCount, long Bytes) GetStats()
    {
        lock (_dbGate)
        {
            if (_conn is null || string.IsNullOrEmpty(_dbPath)) return (0, 0, 0);
            int keyCount;
            int pageCount;
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM atlas_index";
                keyCount = Convert.ToInt32(cmd.ExecuteScalar());
            }
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM atlas_pages";
                pageCount = Convert.ToInt32(cmd.ExecuteScalar());
            }
            long bytes = 0;
            foreach (var p in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            {
                try
                {
                    var fi = new FileInfo(p);
                    if (fi.Exists) bytes += fi.Length;
                }
                catch { }
            }
            return (keyCount, pageCount, bytes);
        }
    }

    public static SKBitmap? DecodeToRgb565(ReadOnlySpan<byte> jpegBytes)
    {
        if (jpegBytes.IsEmpty) return null;
        try
        {
            using var skData = SKData.CreateCopy(jpegBytes);
            using var codec = SKCodec.Create(skData);
            if (codec is null) return null;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0) return null;

            // 优先直接由 libjpeg-turbo 解码为 16-bit RGB565（省一半内存与显存带宽）
            var rgb565Info = new SKImageInfo(info.Width, info.Height, SKColorType.Rgb565, SKAlphaType.Opaque);
            var rgbBmp = new SKBitmap(rgb565Info);
            var res = codec.GetPixels(rgb565Info, rgbBmp.GetPixels());
            if (res == SKCodecResult.Success || res == SKCodecResult.IncompleteInput)
            {
                return rgbBmp;
            }
            rgbBmp.Dispose();

            // 兼容回退：先解默认像素格式再转绘到 RGB565
            var bgraInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var bgraBmp = new SKBitmap(bgraInfo);
            res = codec.GetPixels(bgraInfo, bgraBmp.GetPixels());
            if (res != SKCodecResult.Success && res != SKCodecResult.IncompleteInput) return null;

            var converted = new SKBitmap(rgb565Info);
            using (var canvas = new SKCanvas(converted))
            {
                canvas.DrawBitmap(bgraBmp, 0, 0);
                canvas.Flush();
            }
            return converted;
        }
        catch
        {
            return null;
        }
    }

    private static string PageCacheKey(int pageId) => "A:" + pageId;
}
