namespace Orbit.Infrastructure.Database;

/// <summary>连接工厂和 SQL 方言共用的数据库类型。每个服务进程启动时选定一种。</summary>
public enum Engine
{
    /// <summary>在本地数据目录使用 SQLite 文件。</summary>
    SQLite,

    /// <summary>通过 Npgsql 连接 PostgreSQL。</summary>
    PostgreSQL,

    /// <summary>通过 MySqlConnector 连接 MySQL。</summary>
    MySQL,

    /// <summary>通过 Microsoft.Data.SqlClient 连接 SQL Server。</summary>
    SqlServer
}
