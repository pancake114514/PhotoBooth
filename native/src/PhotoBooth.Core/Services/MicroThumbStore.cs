using Microsoft.Data.Sqlite;

namespace PhotoBooth.Core.Services;

/// <summary>
/// 单文件 96px 微缩略图包（micro-thumbs.db）：
/// 1.7 万张仅约 28-35MB，通过 SQLite mmap 常驻内存页缓存，彻底消除机械硬盘快拖滚动条时的随机寻道卡顿。
/// </summary>
public sealed class MicroThumbStore : IDisposable
{
    private readonly object _gate = new();
    private SqliteConnection? _conn;
    private string _dbPath = "";

    public string DbPath => _dbPath;

    public void Open(string baseDir)
    {
        lock (_gate)
        {
            CloseUnlocked();
            Directory.CreateDirectory(baseDir);
            _dbPath = Path.Combine(baseDir, "micro-thumbs.db");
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
            ExecUnlocked("PRAGMA cache_size = -32000;");
            ExecUnlocked("PRAGMA mmap_size = 134217728;");
            ExecUnlocked("""
                CREATE TABLE IF NOT EXISTS micro_thumbs (
                  key TEXT PRIMARY KEY,
                  data BLOB NOT NULL,
                  updated_at INTEGER NOT NULL
                );
                """);
        }
    }

    public void Close()
    {
        lock (_gate)
        {
            CloseUnlocked();
        }
    }

    private void CloseUnlocked()
    {
        if (_conn is not null)
        {
            try { ExecUnlocked("PRAGMA wal_checkpoint(TRUNCATE);"); } catch { }
            _conn.Dispose();
            _conn = null;
            SqliteConnection.ClearAllPools();
        }
    }

    public void Dispose() => Close();

    private void ExecUnlocked(string sql)
    {
        if (_conn is null) return;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public byte[]? Get(string key)
    {
        lock (_gate)
        {
            if (_conn is null) return null;
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT data FROM micro_thumbs WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as byte[];
        }
    }

    public HashSet<string> GetAllKeys()
    {
        lock (_gate)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (_conn is null) return set;
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT key FROM micro_thumbs";
            using var r = cmd.ExecuteReader();
            while (r.Read()) set.Add(r.GetString(0));
            return set;
        }
    }

    public void Put(string key, byte[] data)
    {
        if (data.Length == 0) return;
        lock (_gate)
        {
            if (_conn is null) return;
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO micro_thumbs (key, data, updated_at) VALUES ($k, $d, $t)
                ON CONFLICT(key) DO UPDATE SET data = excluded.data, updated_at = excluded.updated_at
                """;
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$d", data);
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.ExecuteNonQuery();
        }
    }

    public void PutBatch(IReadOnlyList<(string Key, byte[] Data)> items)
    {
        if (items.Count == 0) return;
        lock (_gate)
        {
            if (_conn is null) return;
            using var tx = _conn.BeginTransaction();
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO micro_thumbs (key, data, updated_at) VALUES ($k, $d, $t)
                ON CONFLICT(key) DO UPDATE SET data = excluded.data, updated_at = excluded.updated_at
                """;
            var pK = cmd.Parameters.Add("$k", SqliteType.Text);
            var pD = cmd.Parameters.Add("$d", SqliteType.Blob);
            var pT = cmd.Parameters.Add("$t", SqliteType.Integer);
            pT.Value = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var (key, data) in items)
            {
                if (data.Length == 0) continue;
                pK.Value = key;
                pD.Value = data;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void RemoveKeys(IEnumerable<string> keys)
    {
        lock (_gate)
        {
            if (_conn is null) return;
            using var tx = _conn.BeginTransaction();
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM micro_thumbs WHERE key = $k";
            var pK = cmd.Parameters.Add("$k", SqliteType.Text);
            foreach (var k in keys)
            {
                pK.Value = k;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_conn is null) return;
            ExecUnlocked("DELETE FROM micro_thumbs;");
            ExecUnlocked("VACUUM;");
        }
    }

    public (int Count, long Bytes) GetStats()
    {
        lock (_gate)
        {
            if (_conn is null || string.IsNullOrEmpty(_dbPath)) return (0, 0);
            int count;
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM micro_thumbs";
                count = Convert.ToInt32(cmd.ExecuteScalar());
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
            return (count, bytes);
        }
    }
}
