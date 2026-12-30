using System.Data.Common;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace Orbit.Infrastructure.Database;

/// <summary>校验数据库参数，保存连接信息并按需创建连接。构造时不会访问数据库。</summary>
public sealed class DatabaseOptions
{
    /// <summary>解析提供程序名称及别名后得到的驱动类型。</summary>
    public Engine Engine { get; }

    /// <summary>SQLite 数据文件与单机锁文件所在的目录。外部数据库不使用此路径。</summary>
    public string DirectoryPath { get; }

    // 连接字符串可能含凭据，不对外公开，也不把它写入诊断信息。
    private readonly string _connection;

    private const int LockSeconds = 12;
    private readonly WriteQueue? _writes;

    /// <summary>SQLite 由数据目录确定文件位置，外部数据库要求提供连接字符串。</summary>
    /// <exception cref="ArgumentException">驱动名称未知，或连接字符串与所选驱动不匹配。</exception>
    public DatabaseOptions(string provider, string? connectionString, string directory)
    {
        Engine = provider.Trim().ToLowerInvariant() switch
        {
            "sqlite" => Engine.SQLite,
            "postgresql" or "pgsql" or "postgres" => Engine.PostgreSQL,
            "mysql" => Engine.MySQL,
            "sqlserver" or "mssql" => Engine.SqlServer,
            _ => throw new ArgumentException("Orbit:Provider 必须是 SQLite、PostgreSQL、MySQL 或 SqlServer。")
        };
        DirectoryPath = directory;
        if (Engine == Engine.SQLite)
        {
            // 固定文件名沿用旧版本布局，使升级检查和单机文件锁始终作用于同一目录。
            if (!string.IsNullOrWhiteSpace(connectionString))
                throw new ArgumentException("使用 SQLite 时，请通过 Orbit:DataDirectory 指定数据库目录。");
            _connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "orbit.db"),
                Pooling = true, DefaultTimeout = LockSeconds
            }.ToString();
            _writes = new(TimeSpan.FromSeconds(LockSeconds));
        }
        else
        {
            _connection = !string.IsNullOrWhiteSpace(connectionString) ? connectionString :
                throw new ArgumentException("请设置 Orbit__ConnectionString。");
            // Npgsql 默认先尝试 Kerberos 加密，需要查询 DNS。DNS 不可用时每条新连接要多等十几秒。
            // 相同的参数以后出现的为准，连接字符串中的设置仍然优先。
            if (Engine == Engine.PostgreSQL) _connection = "GSS Encryption Mode=Disable;" + _connection;
        }
    }

    /// <summary>
    /// 在打开写事务之前调用，并在事务释放之后释放返回值。SQLite 按顺序排队，外部数据库由行锁协调，直接返回空值。
    /// </summary>
    internal async Task<IDisposable?> EnterWrite(CancellationToken ct) => _writes is null ? null : await _writes.Enter(ct);

    /// <summary>返回未打开的连接。调用方负责打开和释放，不能在并发的事务间共享。</summary>
    internal DbConnection Create() => Engine switch
    {
        Engine.PostgreSQL => new NpgsqlConnection(_connection),
        Engine.MySQL => new MySqlConnection(_connection),
        Engine.SqlServer => new Microsoft.Data.SqlClient.SqlConnection(_connection),
        _ => new SqliteConnection(_connection)
    };
}
