using System.Data.Common;
using Dapper;
using Orbit.Infrastructure.Database;

namespace Orbit.Infrastructure.Schema;

/// <summary>应用资料按集群、空间、编码分区，关联和并发标记随同一份资料原子替换。</summary>
internal static class ApplicationSchema
{
    internal static Task Ensure(DbConnection db, DbTransaction? tx, SqlDialect sql) =>
        db.ExecuteAsync(sql.CreateTable("orbit_applications", $"""
                cluster_id VARCHAR(100) NOT NULL, ns VARCHAR(200) NOT NULL,
                app_code VARCHAR(64) NOT NULL, profile {sql.Body} NOT NULL,
                PRIMARY KEY (cluster_id,ns,app_code)
            """), transaction: tx);
}
