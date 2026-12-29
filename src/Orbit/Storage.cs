using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Orbit;

/// <summary>一个数据目录由一个进程使用。所有 SQLite 操作在同一把锁内完成。</summary>
public sealed class Storage : IDisposable
{
    private readonly object _gate = new();
    private readonly FileStream _lease;
    private readonly SqliteConnection _db;

    public Storage(Settings settings)
    {
        Directory.CreateDirectory(settings.DataDirectory);
        _lease = new FileStream(Path.Combine(settings.DataDirectory, "server.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(settings.DataDirectory, "orbit.db"),
            Pooling = false
        }.ToString());
        _db.Open();
        using var sql = Command("""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = FULL;
            CREATE TABLE IF NOT EXISTS instances (
                id TEXT PRIMARY KEY, payload TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS revisions (
                revision INTEGER PRIMARY KEY AUTOINCREMENT,
                ns TEXT NOT NULL, grp TEXT NOT NULL, data_id TEXT NOT NULL,
                kind TEXT NOT NULL, content TEXT, modified INTEGER NOT NULL, md5 TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS by_config
                ON revisions(ns,grp,data_id,revision DESC);
            """);
        sql.ExecuteNonQuery();
    }

    private SqliteCommand Command(string text, ConfigKey? key = null)
    {
        var command = _db.CreateCommand();
        command.CommandText = text;
        if (key is { } k)
        {
            command.Parameters.AddWithValue("$ns", k.NamespaceId);
            command.Parameters.AddWithValue("$grp", k.Group);
            command.Parameters.AddWithValue("$id", k.DataId);
        }
        return command;
    }

    public List<Instance> LoadInstances()
    {
        lock (_gate)
        {
            using var sql = Command("SELECT payload FROM instances");
            using var rows = sql.ExecuteReader();
            var result = new List<Instance>();
            while (rows.Read())
                result.Add(JsonSerializer.Deserialize<Instance>(rows.GetString(0))
                           ?? throw new InvalidDataException("无法读取持久实例。"));
            return result;
        }
    }

    public void WriteInstance(InstanceKey key, Instance? value)
    {
        lock (_gate)
        {
            using var sql = Command(value is null
                ? "DELETE FROM instances WHERE id=$id"
                : "INSERT OR REPLACE INTO instances(id,payload) VALUES($id,$body)");
            sql.Parameters.AddWithValue("$id", JsonSerializer.Serialize(new[]
                {key.Service.NamespaceId, key.Service.GroupName, key.Service.ServiceName,
                 key.ClusterName, key.Ip, key.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}));
            if (value is not null)
                sql.Parameters.AddWithValue("$body", JsonSerializer.Serialize(value));
            sql.ExecuteNonQuery();
        }
    }

    // NULL 表示删除记录。先找出每个键的最后版本再排除 NULL，避免重启时恢复已删除的值。
    public List<ConfigVersion> LoadVersions(ConfigKey? history = null)
    {
        lock (_gate)
        {
            using var sql = Command("""
                SELECT ns,grp,data_id,kind,content,revision,modified,md5
                FROM revisions WHERE content IS NOT NULL AND
                """ + (history is null
                    ? " revision IN (SELECT MAX(revision) FROM revisions GROUP BY ns,grp,data_id)"
                    : " ns=$ns AND grp=$grp AND data_id=$id ORDER BY revision DESC"), history);
            using var rows = sql.ExecuteReader();
            var result = new List<ConfigVersion>();
            while (rows.Read())
                result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2),
                    rows.GetString(3), rows.GetString(4), rows.GetInt64(5),
                    rows.GetInt64(6), rows.GetString(7)));
            return result;
        }
    }

    public long Append(ConfigKey key, string kind, string? content, long modified, string md5)
    {
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            using var append = Command("""
                INSERT INTO revisions(ns,grp,data_id,kind,content,modified,md5)
                VALUES($ns,$grp,$id,$kind,$body,$now,$md5) RETURNING revision
                """, key);
            append.Transaction = transaction;
            append.Parameters.AddWithValue("$kind", kind);
            append.Parameters.AddWithValue("$body", (object?)content ?? DBNull.Value);
            append.Parameters.AddWithValue("$now", modified);
            append.Parameters.AddWithValue("$md5", md5);
            var revision = (long)append.ExecuteScalar()!;
            using var trim = Command("""
                DELETE FROM revisions WHERE revision IN (
                    SELECT revision FROM revisions WHERE ns=$ns AND grp=$grp AND data_id=$id
                    ORDER BY revision DESC LIMIT -1 OFFSET 30
                )
                """, key);
            trim.Transaction = transaction;
            trim.ExecuteNonQuery();
            transaction.Commit();
            return revision;
        }
    }

    public void Dispose()
    {
        _db.Dispose();
        _lease.Dispose();
    }
}
