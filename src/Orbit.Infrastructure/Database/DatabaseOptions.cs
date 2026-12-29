using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace Orbit.Infrastructure.Database;

public enum Engine { SQLite, PostgreSQL, MySQL }

public sealed class DatabaseOptions
{
    public Engine Engine { get; }
    public string DirectoryPath { get; }
    private readonly string _connection;

    public DatabaseOptions(string provider, string? connectionString, string directory)
    {
        Engine = provider.Trim().ToLowerInvariant() switch
        {
            "sqlite" => Engine.SQLite,
            "postgresql" or "pgsql" or "postgres" => Engine.PostgreSQL,
            "mysql" => Engine.MySQL,
            _ => throw new ArgumentException("Orbit:Provider 必须是 SQLite、PostgreSQL 或 MySQL。")
        };
        DirectoryPath = directory;
        if (Engine == Engine.SQLite)
        {
            if (!string.IsNullOrWhiteSpace(connectionString))
                throw new ArgumentException("使用 SQLite 时，请通过 Orbit:DataDirectory 指定数据库目录。");
            _connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "orbit.db"),
                Pooling = true, DefaultTimeout = 12
            }.ToString();
        }
        else _connection = !string.IsNullOrWhiteSpace(connectionString) ? connectionString :
            throw new ArgumentException("请设置 Orbit__ConnectionString。");
    }

    internal DbConnection Create() => Engine switch
    {
        Engine.PostgreSQL => new NpgsqlConnection(_connection),
        Engine.MySQL => new MySqlConnection(_connection),
        _ => new SqliteConnection(_connection)
    };
}
