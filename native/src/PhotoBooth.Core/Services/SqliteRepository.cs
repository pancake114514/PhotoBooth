using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using PhotoBooth.Core.Models;

namespace PhotoBooth.Core.Services;

public sealed record ExistingPhotoRecord(long Mtime, long Size, string? ThumbPath, bool HasExif);

public sealed record PhotoUpsertRecord(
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
    double? GpsAlt
);

public sealed record ExifPatchRecord(
    string Path,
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
);

public sealed record UserMetaBackupItem(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("filename")] string? Filename,
    [property: JsonPropertyName("rating")] int Rating,
    [property: JsonPropertyName("favorite")] bool Favorite
);

public sealed record UserMetaBackupPayload(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("exportedAt")] string ExportedAt,
    [property: JsonPropertyName("items")] List<UserMetaBackupItem> Items
);

/// <summary>
/// 100% 兼容 Electron 版 photobooth.db（schema v3）的 SQLite 数据访问层
/// </summary>
public sealed class SqliteRepository : IDisposable
{
    private const int SchemaVersion = 3;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS folders (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          path TEXT NOT NULL UNIQUE,
          name TEXT NOT NULL,
          added_at INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS photos (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          folder_id INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
          path TEXT NOT NULL UNIQUE,
          filename TEXT NOT NULL,
          size INTEGER,
          mtime INTEGER,
          width INTEGER,
          height INTEGER,
          format TEXT,
          thumb_path TEXT,
          taken_at INTEGER,
          make TEXT,
          model TEXT,
          lens TEXT,
          fnumber REAL,
          iso INTEGER,
          exposure TEXT,
          focal_length REAL,
          gps_lat REAL,
          gps_lng REAL,
          gps_alt REAL,
          rating INTEGER NOT NULL DEFAULT 0,
          favorite INTEGER NOT NULL DEFAULT 0,
          created_at INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_photos_folder ON photos(folder_id);
        CREATE INDEX IF NOT EXISTS idx_photos_taken ON photos(taken_at);
        CREATE INDEX IF NOT EXISTS idx_photos_folder_taken ON photos(folder_id, taken_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS idx_photos_effective_time ON photos(COALESCE(taken_at, mtime) DESC, id DESC);
        CREATE INDEX IF NOT EXISTS idx_photos_folder_effective_time ON photos(folder_id, COALESCE(taken_at, mtime) DESC, id DESC);
        CREATE INDEX IF NOT EXISTS idx_photos_folder_name ON photos(folder_id, filename COLLATE NOCASE, id);
        CREATE INDEX IF NOT EXISTS idx_photos_thumb_path ON photos(thumb_path);
        CREATE INDEX IF NOT EXISTS idx_photos_gps ON photos(gps_lat, gps_lng);
        CREATE INDEX IF NOT EXISTS idx_photos_rating ON photos(rating, favorite);
        """;

    private const string PhotoColumns = """
        id, folder_id, path, filename, size, mtime, width, height,
        format, thumb_path, taken_at, make, model, lens, fnumber, iso,
        exposure, focal_length, gps_lat, gps_lng, gps_alt, rating, favorite
        """;

    private readonly object _gate = new();
    private readonly SqliteConnection _conn;

    public string DbPath { get; }

    public SqliteRepository(string dbPath)
    {
        DbPath = Path.GetFullPath(dbPath);
        var dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _conn = new SqliteConnection(csb.ToString());
        _conn.Open();

        ExecNonQuery("PRAGMA journal_mode = WAL;");
        ExecNonQuery("PRAGMA foreign_keys = ON;");
        ExecNonQuery("PRAGMA temp_store = MEMORY;");
        ExecNonQuery("PRAGMA cache_size = -32000;");
        ExecNonQuery("PRAGMA mmap_size = 268435456;");
        ExecNonQuery(SchemaSql);

        var curVer = ExecScalarInt("PRAGMA user_version;");
        if (curVer < SchemaVersion)
        {
            ExecNonQuery($"PRAGMA user_version = {SchemaVersion};");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _conn.Dispose();
        }
    }

    private void ExecNonQuery(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private int ExecScalarInt(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // ---------- Folders ----------

    public List<FolderItem> ListFolders()
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT f.id, f.path, f.name,
                       (SELECT COUNT(*) FROM photos p WHERE p.folder_id = f.id) AS photoCount
                FROM folders f
                ORDER BY f.added_at
                """;
            using var reader = cmd.ExecuteReader();
            var list = new List<FolderItem>();
            while (reader.Read())
            {
                list.Add(new FolderItem(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3)));
            }
            return list;
        }
    }

    public FolderItem? GetFolder(long id)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT f.id, f.path, f.name,
                       (SELECT COUNT(*) FROM photos p WHERE p.folder_id = f.id) AS photoCount
                FROM folders f
                WHERE f.id = $id
                """;
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            return new FolderItem(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3));
        }
    }

    public (string Kind, FolderItem Folder)? FindNestedFolderConflict(string dirPath)
    {
        var folders = ListFolders();
        foreach (var folder in folders)
        {
            if (IsStrictSubPath(dirPath, folder.Path)) return ("ancestor", folder);
            if (IsStrictSubPath(folder.Path, dirPath)) return ("descendant", folder);
        }
        return null;
    }

    public FolderItem AddFolder(string path, string name)
    {
        lock (_gate)
        {
            using (var ins = _conn.CreateCommand())
            {
                ins.CommandText = "INSERT OR IGNORE INTO folders (path, name, added_at) VALUES ($p, $n, $t)";
                ins.Parameters.AddWithValue("$p", path);
                ins.Parameters.AddWithValue("$n", name);
                ins.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                ins.ExecuteNonQuery();
            }

            using var sel = _conn.CreateCommand();
            sel.CommandText = "SELECT id FROM folders WHERE path = $p";
            sel.Parameters.AddWithValue("$p", path);
            var id = Convert.ToInt64(sel.ExecuteScalar());
            return GetFolder(id)!;
        }
    }

    public List<string> RemoveFolder(long id)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            var removed = new List<string>();
            using (var sel = _conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT path FROM photos WHERE folder_id = $id";
                sel.Parameters.AddWithValue("$id", id);
                using var r = sel.ExecuteReader();
                while (r.Read()) removed.Add(r.GetString(0));
            }
            using (var del = _conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM folders WHERE id = $id";
                del.Parameters.AddWithValue("$id", id);
                del.ExecuteNonQuery();
            }
            tx.Commit();
            return removed;
        }
    }

    // ---------- Photos ----------

    public PhotoPage ListPhotos(long? folderId, int offset, int limit, PhotoListOptions? opts = null)
    {
        opts ??= new PhotoListOptions();
        var safeOffset = Math.Max(0, offset);
        var safeLimit = Math.Clamp(limit, 1, 1000);
        var orderBy = opts.SortBy switch
        {
            SortBy.TakenAsc => "COALESCE(taken_at, mtime) ASC, id ASC",
            SortBy.Filename => "filename COLLATE NOCASE ASC, id ASC",
            _ => "COALESCE(taken_at, mtime) DESC, id DESC"
        };

        lock (_gate)
        {
            var (whereSql, parameters) = BuildFilterWhere(folderId, opts);
            var photos = new List<PhotoItem>(safeLimit);
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT {PhotoColumns} FROM photos WHERE {whereSql} ORDER BY {orderBy} LIMIT $lim OFFSET $off";
                AddParameters(cmd, parameters);
                cmd.Parameters.AddWithValue("$lim", safeLimit);
                cmd.Parameters.AddWithValue("$off", safeOffset);
                using var r = cmd.ExecuteReader();
                while (r.Read()) photos.Add(ReadPhoto(r));
            }

            if (opts.SkipCount)
            {
                return new PhotoPage(photos, -1);
            }

            using var cnt = _conn.CreateCommand();
            cnt.CommandText = $"SELECT COUNT(*) FROM photos WHERE {whereSql}";
            AddParameters(cnt, parameters);
            var total = Convert.ToInt32(cnt.ExecuteScalar());
            return new PhotoPage(photos, total);
        }
    }

    /// <summary>一次性读取当前筛选/排序下的全部轻量网格索引（2 万条约 10ms / 1.3MB），消除快拖时的 OFFSET 扫描</summary>
    public List<GridIndexItem> ListGridIndex(long? folderId, PhotoListOptions? opts = null)
    {
        opts ??= new PhotoListOptions();
        var orderBy = opts.SortBy switch
        {
            SortBy.TakenAsc => "COALESCE(taken_at, mtime) ASC, id ASC",
            SortBy.Filename => "filename COLLATE NOCASE ASC, id ASC",
            _ => "COALESCE(taken_at, mtime) DESC, id DESC"
        };

        lock (_gate)
        {
            var (whereSql, parameters) = BuildFilterWhere(folderId, opts);
            var list = new List<GridIndexItem>(1024);
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $"SELECT id, path, thumb_path, rating, favorite, COALESCE(taken_at, mtime), filename FROM photos WHERE {whereSql} ORDER BY {orderBy}";
            AddParameters(cmd, parameters);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetInt64(0);
                var key = r.IsDBNull(2) ? ThumbPaths.ComputeThumbFileName(r.GetString(1)) : r.GetString(2);
                var rating = (byte)Math.Clamp(r.GetInt32(3), 0, 5);
                var fav = r.GetInt32(4) == 1;
                var yearMonth = r.IsDBNull(5) ? 0 : TimestampToYearMonth(r.GetInt64(5));
                var initial = ComputeSortInitial(r.IsDBNull(6) ? null : r.GetString(6));
                list.Add(new GridIndexItem(id, key, rating, fav, yearMonth, initial));
            }
            return list;
        }
    }

    private static readonly long MinUnixMs = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
    private static readonly long MaxUnixMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    public static int TimestampToYearMonth(long tsMs)
    {
        if (tsMs <= 0 || tsMs < MinUnixMs || tsMs > MaxUnixMs) return 0;
        var dt = DateTimeOffset.FromUnixTimeMilliseconds(tsMs).ToLocalTime();
        return dt.Year * 100 + dt.Month;
    }

    public static char ComputeSortInitial(string? filename)
    {
        if (string.IsNullOrWhiteSpace(filename)) return '#';
        var span = filename.AsSpan().TrimStart();
        if (span.IsEmpty) return '#';
        var c = span[0];
        if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) return char.ToUpperInvariant(c);
        if (c >= '0' && c <= '9') return c;
        if (char.IsLetter(c)) return char.ToUpperInvariant(c);
        return '#';
    }

    /// <summary>按默认总览时间倒序返回全库缩略图键，供 64px 纹理图集按相邻浏览顺序打包</summary>
    public List<string> ListOrderedThumbKeys()
    {
        lock (_gate)
        {
            var list = new List<string>(2048);
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT path, thumb_path FROM photos ORDER BY COALESCE(taken_at, mtime) DESC, id DESC";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(r.IsDBNull(1) ? ThumbPaths.ComputeThumbFileName(r.GetString(0)) : r.GetString(1));
            }
            return list;
        }
    }

    public PhotoItem? GetPhotoById(long id)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $"SELECT {PhotoColumns} FROM photos WHERE id = $id LIMIT 1";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadPhoto(r) : null;
        }
    }

    public GpsPhotoList ListGpsPhotos(long? folderId, PhotoListOptions? opts = null)
    {
        opts ??= new PhotoListOptions();
        lock (_gate)
        {
            var (whereSql, parameters) = BuildFilterWhere(folderId, opts);
            var photos = new List<PhotoItem>();
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT {PhotoColumns} FROM photos WHERE {whereSql} AND gps_lat IS NOT NULL AND gps_lng IS NOT NULL";
                AddParameters(cmd, parameters);
                using var r = cmd.ExecuteReader();
                while (r.Read()) photos.Add(ReadPhoto(r));
            }

            using var cnt = _conn.CreateCommand();
            cnt.CommandText = $"SELECT COUNT(*) FROM photos WHERE {whereSql}";
            AddParameters(cnt, parameters);
            var total = Convert.ToInt32(cnt.ExecuteScalar());
            return new GpsPhotoList(photos, total);
        }
    }

    public void UpdateRating(long id, int rating)
    {
        var v = Math.Clamp(rating, 0, 5);
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE photos SET rating = $v WHERE id = $id";
            cmd.Parameters.AddWithValue("$v", v);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdateFavorite(long id, bool favorite)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE photos SET favorite = $v WHERE id = $id";
            cmd.Parameters.AddWithValue("$v", favorite ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    // ---------- Scan Support ----------

    public void ScanBegin(long folderId)
    {
        lock (_gate)
        {
            ExecNonQuery("CREATE TEMP TABLE IF NOT EXISTS tmp_scan (folder_id INTEGER, path TEXT);");
            using var del = _conn.CreateCommand();
            del.CommandText = "DELETE FROM tmp_scan WHERE folder_id = $fid";
            del.Parameters.AddWithValue("$fid", folderId);
            del.ExecuteNonQuery();
        }
    }

    public Dictionary<string, ExistingPhotoRecord> GetExistingRecords(long folderId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT path, mtime, size, thumb_path, make, taken_at, gps_lat FROM photos WHERE folder_id = $fid";
            cmd.Parameters.AddWithValue("$fid", folderId);
            using var r = cmd.ExecuteReader();
            var map = new Dictionary<string, ExistingPhotoRecord>(StringComparer.Ordinal);
            while (r.Read())
            {
                var path = r.GetString(0);
                var mtime = r.IsDBNull(1) ? 0L : r.GetInt64(1);
                var size = r.IsDBNull(2) ? 0L : r.GetInt64(2);
                var thumbPath = r.IsDBNull(3) ? null : r.GetString(3);
                var hasExif = !r.IsDBNull(4) || !r.IsDBNull(5) || !r.IsDBNull(6);
                map[path] = new ExistingPhotoRecord(mtime, size, thumbPath, hasExif);
            }
            return map;
        }
    }

    public void FlushScanBatch(
        long folderId,
        IReadOnlyList<PhotoUpsertRecord> records,
        IReadOnlyList<string> markedPaths,
        IReadOnlyList<ExifPatchRecord>? exifPatches = null)
    {
        if (records.Count == 0 && markedPaths.Count == 0 && (exifPatches is null || exifPatches.Count == 0)) return;
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (records.Count > 0)
            {
                using var upsert = _conn.CreateCommand();
                upsert.Transaction = tx;
                upsert.CommandText = """
                    INSERT INTO photos (folder_id, path, filename, size, mtime, width, height, format,
                      thumb_path, taken_at, make, model, lens, fnumber, iso, exposure, focal_length,
                      gps_lat, gps_lng, gps_alt, created_at)
                    VALUES ($folderId, $path, $filename, $size, $mtime, $width, $height, $format,
                      $thumbPath, $takenAt, $make, $model, $lens, $fnumber, $iso, $exposure, $focalLength,
                      $gpsLat, $gpsLng, $gpsAlt, $createdAt)
                    ON CONFLICT(path) DO UPDATE SET
                      folder_id = excluded.folder_id, filename = excluded.filename, size = excluded.size,
                      mtime = excluded.mtime, width = excluded.width, height = excluded.height,
                      format = excluded.format, thumb_path = excluded.thumb_path, taken_at = excluded.taken_at,
                      make = excluded.make, model = excluded.model, lens = excluded.lens,
                      fnumber = excluded.fnumber, iso = excluded.iso, exposure = excluded.exposure,
                      focal_length = excluded.focal_length, gps_lat = excluded.gps_lat,
                      gps_lng = excluded.gps_lng, gps_alt = excluded.gps_alt
                    """;
                foreach (var p in records)
                {
                    upsert.Parameters.Clear();
                    upsert.Parameters.AddWithValue("$folderId", p.FolderId);
                    upsert.Parameters.AddWithValue("$path", p.Path);
                    upsert.Parameters.AddWithValue("$filename", p.Filename);
                    upsert.Parameters.AddWithValue("$size", (object?)p.Size ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$mtime", (object?)p.Mtime ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$width", (object?)p.Width ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$height", (object?)p.Height ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$format", (object?)p.Format ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$thumbPath", (object?)p.ThumbPath ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$takenAt", (object?)p.TakenAt ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$make", (object?)p.Make ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$model", (object?)p.Model ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$lens", (object?)p.Lens ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$fnumber", (object?)p.FNumber ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$iso", (object?)p.Iso ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$exposure", (object?)p.Exposure ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$focalLength", (object?)p.FocalLength ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$gpsLat", (object?)p.GpsLat ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$gpsLng", (object?)p.GpsLng ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$gpsAlt", (object?)p.GpsAlt ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$createdAt", now);
                    upsert.ExecuteNonQuery();
                }
            }

            if (exifPatches is { Count: > 0 })
            {
                using var patchCmd = _conn.CreateCommand();
                patchCmd.Transaction = tx;
                patchCmd.CommandText = """
                    UPDATE photos SET
                      taken_at = $takenAt, make = $make, model = $model, lens = $lens,
                      fnumber = $fnumber, iso = $iso, exposure = $exposure, focal_length = $focalLength,
                      gps_lat = $gpsLat, gps_lng = $gpsLng, gps_alt = $gpsAlt
                    WHERE path = $path
                    """;
                foreach (var patch in exifPatches)
                {
                    patchCmd.Parameters.Clear();
                    patchCmd.Parameters.AddWithValue("$path", patch.Path);
                    patchCmd.Parameters.AddWithValue("$takenAt", (object?)patch.TakenAt ?? DBNull.Value);
                    patchCmd.Parameters.AddWithValue("$make", (object?)patch.Make ?? DBNull.Value);
                    patchCmd.Parameters.AddWithValue("$model", (object?)patch.Model ?? DBNull.Value);
                    patchCmd.Parameters.AddWithValue("$lens", (object?)patch.Lens ?? DBNull.Value);
                    patchCmd.Parameters.AddWithValue("$fnumber", (object?)patch.FNumber ?? DBNull.Value);
                    patchCmd.Parameters.AddWithValue("$iso", (object?)patch.Iso ?? DBNull.Value);
                    patchCmd.Parameters.AddWithValue("$exposure", (object?)patch.Exposure ?? DBNull.Value);
                    patchCmd.Parameters.AddWithValue("$focalLength", (object?)patch.FocalLength ?? DBNull.Value);
                    patchCmd.Parameters.AddWithValue("$gpsLat", (object?)patch.GpsLat ?? DBNull.Value);
                    patchCmd.Parameters.AddWithValue("$gpsLng", (object?)patch.GpsLng ?? DBNull.Value);
                    patchCmd.Parameters.AddWithValue("$gpsAlt", (object?)patch.GpsAlt ?? DBNull.Value);
                    patchCmd.ExecuteNonQuery();
                }
            }

            if (markedPaths.Count > 0)
            {
                using var markCmd = _conn.CreateCommand();
                markCmd.Transaction = tx;
                markCmd.CommandText = "INSERT INTO tmp_scan (folder_id, path) VALUES ($fid, $path)";
                var pFid = markCmd.Parameters.Add("$fid", SqliteType.Integer);
                var pPath = markCmd.Parameters.Add("$path", SqliteType.Text);
                pFid.Value = folderId;
                foreach (var mp in markedPaths)
                {
                    pPath.Value = mp;
                    markCmd.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }
    }

    public List<string> ScanEnd(long folderId)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            var removed = new List<string>();
            using (var sel = _conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = """
                    SELECT path FROM photos
                    WHERE folder_id = $fid AND path NOT IN (SELECT path FROM tmp_scan WHERE folder_id = $fid)
                    """;
                sel.Parameters.AddWithValue("$fid", folderId);
                using var r = sel.ExecuteReader();
                while (r.Read()) removed.Add(r.GetString(0));
            }
            if (removed.Count > 0)
            {
                using var del = _conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = """
                    DELETE FROM photos
                    WHERE folder_id = $fid AND path NOT IN (SELECT path FROM tmp_scan WHERE folder_id = $fid)
                    """;
                del.Parameters.AddWithValue("$fid", folderId);
                del.ExecuteNonQuery();
            }
            using (var clean = _conn.CreateCommand())
            {
                clean.Transaction = tx;
                clean.CommandText = "DELETE FROM tmp_scan WHERE folder_id = $fid";
                clean.Parameters.AddWithValue("$fid", folderId);
                clean.ExecuteNonQuery();
            }
            tx.Commit();
            return removed;
        }
    }

    public void ScanAbort(long folderId)
    {
        lock (_gate)
        {
            try
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "DELETE FROM tmp_scan WHERE folder_id = $fid";
                cmd.Parameters.AddWithValue("$fid", folderId);
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // tmp_scan 尚未创建时忽略
            }
        }
    }

    // ---------- Backup / Restore (100% 兼容 Electron v1 备份格式) ----------

    public List<UserMetaBackupItem> ExportUserMeta()
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT path, filename, rating, favorite FROM photos WHERE rating > 0 OR favorite = 1 ORDER BY path";
            using var r = cmd.ExecuteReader();
            var list = new List<UserMetaBackupItem>();
            while (r.Read())
            {
                list.Add(new UserMetaBackupItem(
                    r.GetString(0),
                    r.GetString(1),
                    Math.Clamp(r.GetInt32(2), 0, 5),
                    r.GetInt32(3) == 1));
            }
            return list;
        }
    }

    public static (List<UserMetaBackupItem>? Items, string? Error) ParseBackupJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (null, "备份文件格式无效：根节点必须是 JSON 对象");
            if (!doc.RootElement.TryGetProperty("version", out var vEl) || vEl.GetInt32() != 1 ||
                !doc.RootElement.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            {
                return (null, "不支持的备份文件格式或版本（需 version: 1 且包含 items 数组）");
            }

            var items = new List<UserMetaBackupItem>();
            foreach (var entry in itemsEl.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (!entry.TryGetProperty("path", out var pEl) || pEl.ValueKind != JsonValueKind.String) continue;
                var path = pEl.GetString();
                if (string.IsNullOrWhiteSpace(path)) continue;

                var rating = entry.TryGetProperty("rating", out var rEl) && rEl.TryGetInt32(out var rv)
                    ? Math.Clamp(rv, 0, 5)
                    : 0;
                var fav = entry.TryGetProperty("favorite", out var fEl) &&
                          (fEl.ValueKind == JsonValueKind.True || (fEl.ValueKind == JsonValueKind.Number && fEl.TryGetInt32(out var fv) && fv == 1));
                items.Add(new UserMetaBackupItem(path, null, rating, fav));
            }
            return (items, null);
        }
        catch
        {
            return (null, "读取或解析备份文件失败，请确认文件为有效的 JSON 格式");
        }
    }

    public (int Matched, int Total) ImportUserMeta(IReadOnlyList<UserMetaBackupItem> items)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE photos SET rating = $r, favorite = $f WHERE path = $p";
            var pR = cmd.Parameters.Add("$r", SqliteType.Integer);
            var pF = cmd.Parameters.Add("$f", SqliteType.Integer);
            var pP = cmd.Parameters.Add("$p", SqliteType.Text);
            var matched = 0;
            foreach (var item in items)
            {
                pR.Value = Math.Clamp(item.Rating, 0, 5);
                pF.Value = item.Favorite ? 1 : 0;
                pP.Value = item.Path;
                if (cmd.ExecuteNonQuery() > 0) matched++;
            }
            tx.Commit();
            return (matched, items.Count);
        }
    }

    // ---------- Helpers ----------

    private static (string WhereSql, List<(string Name, object Value)> Parameters) BuildFilterWhere(
        long? folderId,
        PhotoListOptions opts)
    {
        var clauses = new List<string>();
        var parameters = new List<(string, object)>();
        if (folderId.HasValue)
        {
            clauses.Add("folder_id = $fid");
            parameters.Add(("$fid", folderId.Value));
        }
        if (opts.FavoriteOnly)
        {
            clauses.Add("favorite = 1");
        }
        if (opts.ExactRating.HasValue)
        {
            clauses.Add("rating = $er");
            parameters.Add(("$er", opts.ExactRating.Value));
        }
        else if (opts.MinRating.HasValue)
        {
            clauses.Add("rating >= $mr");
            parameters.Add(("$mr", opts.MinRating.Value));
        }
        if (!string.IsNullOrWhiteSpace(opts.Search))
        {
            var escaped = opts.Search.Trim()
                .Replace("\\", "\\\\")
                .Replace("%", "\\%")
                .Replace("_", "\\_");
            clauses.Add("filename LIKE $search ESCAPE '\\'");
            parameters.Add(("$search", $"%{escaped}%"));
        }
        return (clauses.Count > 0 ? string.Join(" AND ", clauses) : "1 = 1", parameters);
    }

    private static void AddParameters(SqliteCommand cmd, List<(string Name, object Value)> parameters)
    {
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }
    }

    private static PhotoItem ReadPhoto(SqliteDataReader r) => new(
        Id: r.GetInt64(0),
        FolderId: r.GetInt64(1),
        Path: r.GetString(2),
        Filename: r.GetString(3),
        Size: r.IsDBNull(4) ? null : r.GetInt64(4),
        Mtime: r.IsDBNull(5) ? null : r.GetInt64(5),
        Width: r.IsDBNull(6) ? null : r.GetInt32(6),
        Height: r.IsDBNull(7) ? null : r.GetInt32(7),
        Format: r.IsDBNull(8) ? null : r.GetString(8),
        ThumbPath: r.IsDBNull(9) ? null : r.GetString(9),
        TakenAt: r.IsDBNull(10) ? null : r.GetInt64(10),
        Make: r.IsDBNull(11) ? null : r.GetString(11),
        Model: r.IsDBNull(12) ? null : r.GetString(12),
        Lens: r.IsDBNull(13) ? null : r.GetString(13),
        FNumber: r.IsDBNull(14) ? null : r.GetDouble(14),
        Iso: r.IsDBNull(15) ? null : r.GetInt32(15),
        Exposure: r.IsDBNull(16) ? null : r.GetString(16),
        FocalLength: r.IsDBNull(17) ? null : r.GetDouble(17),
        GpsLat: r.IsDBNull(18) ? null : r.GetDouble(18),
        GpsLng: r.IsDBNull(19) ? null : r.GetDouble(19),
        GpsAlt: r.IsDBNull(20) ? null : r.GetDouble(20),
        Rating: r.GetInt32(21),
        Favorite: r.GetInt32(22)
    );

    private static bool IsStrictSubPath(string child, string parent)
    {
        var c = Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var p = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(c, p, StringComparison.OrdinalIgnoreCase)) return false;
        return c.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
