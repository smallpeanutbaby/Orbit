using System.Data.Common;
using Dapper;
using Orbit.Infrastructure.Recovery;

namespace Orbit.Infrastructure.Schema;

/// <summary>核对运行所需的列和存储类型。发现结构漂移立即停止，不自动删列或改写用户数据。</summary>
internal static class SchemaCheck
{
    private static readonly HashSet<string> Numbers =
    [
        "step_id", "slot_id", "snapshot_at", "unhealthy_ms", "expire_ms", "standalone", "last_seen", "timeout_ms",
        "port", "enabled", "healthy", "ephemeral", "last_beat", "revision", "modified", "live", "event_id",
        "created_at", "release_id", "baseline", "percentage", "updated_at", "max_keys", "max_bytes", "used_keys", "used_bytes", "connected_at", "confirmed", "priority", "streams", "move_count"
    ];

    internal static async Task Validate(DbConnection db, DbTransaction? tx, CancellationToken ct)
    {
        SnapshotTable[] system =
        [
            new("orbit_streams", Orbit.Infrastructure.Streaming.StreamStore.Columns),
            new("orbit_schema", "step_id"),
            new("orbit_candidate", "slot_id,candidate_id"),
            new("orbit_profiles", "cluster_id,release_policy"),
            new("orbit_replica", "slot_id,role_name,source_id,snapshot_at"),
            new("orbit_clusters", "cluster_id,unhealthy_ms,expire_ms,standalone"),
            new("orbit_nodes", "cluster_id,node_id,address,version_text,last_seen,timeout_ms,session_id,streams,drain_session,move_count,peer_address"),
            new("orbit_guards", "cluster_id,scope_id")
        ];
        foreach (var table in system.Concat(SnapshotTable.Durable))
        {
            var sql = $"SELECT {table.Fields} FROM {table.Name} WHERE 1=0";
            await using var reader = await db.ExecuteReaderAsync(new CommandDefinition(sql, transaction: tx, cancellationToken: ct));
            for (var j = 0; j < reader.FieldCount; j++)
            {
                var name = reader.GetName(j);
                var type = reader.GetDataTypeName(j).ToUpperInvariant();
                var valid = Numbers.Contains(name) ? type.Contains("INT")
                    : SnapshotTable.IsDecimal(name) ? type.Contains("DOUBLE") || type is "REAL" or "FLOAT8" or "FLOAT"
                    : type.Contains("CHAR") || type.Contains("TEXT") || type == "STRING";
                if (!valid) throw new InvalidDataException($"不兼容的列类型 {table.Name}.{name} ({type})。");
            }
        }
    }
}
