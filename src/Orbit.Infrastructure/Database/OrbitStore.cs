using Microsoft.Data.Sqlite;
using Orbit.Infrastructure.Schema;
using System.Data;

namespace Orbit.Infrastructure.Database;

public sealed class OrbitStore(DatabaseOptions options, Deployment server) : IOrbitStore, IDisposable
{
    private readonly SqlDialect _dialect = new(options.Engine);
    private FileStream? _exclusive;

    public async Task Initialize(CancellationToken cancel)
    {
        if (options.Engine == Engine.SQLite)
        {
            Directory.CreateDirectory(options.DirectoryPath);
            if (server.Standalone)
                _exclusive = new FileStream(Path.Combine(options.DirectoryPath, "server.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        await using var db = options.Create();
        await db.OpenAsync(cancel);
        await new Migrator(_dialect, server).Run(db, cancel);
    }

    public Task<T> Read<T>(string cluster, Func<IReadSession, Task<T>> query, CancellationToken cancel) =>
        Run(cluster, false, null, query, cancel);

    public Task<T> Write<T>(string cluster, string? guard, Func<IWriteSession, Task<T>> command, CancellationToken cancel) =>
        Run(cluster, true, guard, command, cancel);

    private async Task<T> Run<T>(string cluster, bool write, string? guard, Func<SqlSession, Task<T>> work, CancellationToken cancel)
    {
        await using var db = options.Create();
        await db.OpenAsync(cancel);
        await using var tx = db is SqliteConnection sqlite
            ? sqlite.BeginTransaction(deferred: !write)
            : await db.BeginTransactionAsync(write ? IsolationLevel.ReadCommitted : IsolationLevel.RepeatableRead, cancel);

        var session = new SqlSession(db, tx, _dialect, cluster, write, cancel);
        if (guard is not null) await session.LockScope(guard);
        await session.Start(server);
        var result = await work(session);
        await tx.CommitAsync(cancel);
        return result;
    }

    public void Dispose() => _exclusive?.Dispose();
}
