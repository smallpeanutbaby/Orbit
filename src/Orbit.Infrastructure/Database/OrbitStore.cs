using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Orbit.Application.Operations;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Infrastructure.Consensus;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Schema;

namespace Orbit.Infrastructure.Database;

/// <summary>
/// 管理数据库初始化和事务边界。每次读写为指定集群建立独立的会话，
/// 在回调完成且提交成功后才向应用层返回结果。
/// </summary>
public sealed class OrbitStore(DatabaseOptions options, Deployment server, ConfigProtection protection, RuntimeMetrics metrics,
    IWriteConsensus consensus) : IOrbitStore, IDisposable
{
    /// <summary>提交成功后才唤醒本进程的订阅者，跨节点由共享主题读取循环收敛。</summary>
    public Orbit.Application.Streaming.StreamSignal Streams { get; } = new();

    private readonly SqlDialect _dialect = new(options.Engine);

    // 主机重启后数据库可能晚于本进程就绪。超过此时限仍连不上时退出，由部署平台决定是否重启。
    private static readonly TimeSpan ConnectLimit = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestDelay = TimeSpan.FromSeconds(5);

    private const int ReadAttempts = 3;

    // 本节点最近一次续约成功的时刻，零表示尚未加入集群。
    private long _renewed;

    // 独占性取决于打开的文件句柄。进程退出后即使 server.lock 仍在，也可以重新取得锁。
    private FileStream? _exclusive;

    /// <summary>在节点加入集群之前创建本地目录、取得单机锁并执行数据库迁移。数据库尚未就绪时先等待。</summary>
    /// <param name="waiting">每次准备重试前调用，参数为失败原因和重试间隔。</param>
    /// <param name="cancel">取消等待和尚未完成的迁移。</param>
    public async Task Initialize(Action<Exception, TimeSpan> waiting, CancellationToken cancel)
    {
        if (options.Engine == Engine.SQLite)
        {
            PrivateDirectory.Create(options.DirectoryPath);
            if (server.Standalone)
                _exclusive = new FileStream(Path.Combine(options.DirectoryPath, "server.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        await using var db = await Connect(waiting, cancel);
        await new Migrator(_dialect, server, protection).Run(db, cancel, quorum: consensus.Group);
        await options.DetectSnapshot(db, cancel);
    }

    // 只重试建立连接。迁移一旦开始，任何错误都直接结束启动。
    private async Task<DbConnection> Connect(Action<Exception, TimeSpan> waiting, CancellationToken cancel)
    {
        var started = Stopwatch.GetTimestamp();
        for (var delay = TimeSpan.FromMilliseconds(500); ; delay = delay * 2 < LongestDelay ? delay * 2 : LongestDelay)
        {
            var db = options.Create();
            try
            {
                await db.OpenAsync(cancel);
                return db;
            }
            catch (Exception error)
            {
                // SqlClient 的连接池会在失败后的一段时间内直接返回上次的错误，清空后才会真正重连。
                if (db is SqlConnection pooled) SqlConnection.ClearPool(pooled);
                await db.DisposeAsync();
                if (!ConnectionFailure.IsTemporary(error) || Stopwatch.GetElapsedTime(started) + delay > ConnectLimit) throw;
                waiting(error, delay);
            }
            await Task.Delay(delay, cancel);
        }
    }

    /// <summary>让一次查询中的多次读取使用同一事务快照和租约判断时刻。</summary>
    public async Task<T> Read<T>(string cluster, Func<IReadSession, Task<T>> query, CancellationToken cancel)
    {
        // 没有开启快照隔离的 SQL Server 用锁保证读取一致，可能与写入互相等待。读取没有副作用，可以直接重来。
        for (var attempt = 1; ; attempt++)
        {
            try { return await Run(cluster, false, null, query, cancel); }
            catch (DbException error) when (attempt < ReadAttempts && ConnectionFailure.IsDeadlock(error)) { }
        }
    }

    /// <inheritdoc />
    // 连接中途断开时，MySqlConnector 会直接抛出 EndOfStreamException。
    public bool IsUnavailable(Exception error) =>
        error is EndOfStreamException || error is DbException && !ConnectionFailure.IsDeadlock(error);

    /// <summary>
    /// 在同一事务中执行变更与审计。guard 为命名空间名时串行化该空间的写入，
    /// 空串用于节点管理，null 用于只需锁定目标实例的心跳。
    /// </summary>
    public Task<T> Write<T>(string cluster, string? guard, Func<IWriteSession, Task<T>> command, CancellationToken cancel,
        WriteTargets? targets = null) => Run(cluster, true, guard, command, cancel, targets);

    /// <summary>按数据库能力选择隔离方式。回调异常或取消时，释放未提交的事务并向上抛出错误。</summary>
    private async Task<T> Run<T>(string cluster, bool write, string? guard, Func<SqlSession, Task<T>> work, CancellationToken cancel,
        WriteTargets? targets = null)
    {
        using var span = RuntimeMetrics.Activities.StartActivity(write ? "store.write" : "store.read");
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await Execute(cluster, write, guard, work, targets, cancel);
        }
        // 停止执行中的命令时，SqlClient 报告的是数据库错误。统一成取消，调用方才不会当作故障记录。
        catch (DbException error) when (cancel.IsCancellationRequested)
        {
            span?.SetStatus(ActivityStatusCode.Error);
            throw new OperationCanceledException("数据库访问已取消。", error, cancel);
        }
        catch (Exception)
        {
            span?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
        finally { metrics.Database.Record(started); }
    }

    // 连接、锁和 SQL 的生命周期统一限定在该方法内，包括取消和异常路径。
    private async Task<T> Execute<T>(string cluster, bool write, string? guard, Func<SqlSession, Task<T>> work,
        WriteTargets? targets, CancellationToken cancel)
    {
        // SqlClient 建立连接和开始事务时会同步等待网络。先让出调用方的线程，调用方设置的等待时限才有效。
        if (_dialect.Engine == Engine.SqlServer) await Task.Yield();
        // 确认超时期间会一直持有写锁。多数派中断时在锁外探测，避免节点续约等写入轮流占锁。
        var ready = write ? await consensus.Ready(cluster, cancel) : 0;
        using var turn = write ? await options.EnterWrite(cancel) : null;
        await using var db = options.Create();
        var started = Stopwatch.GetTimestamp();
        try { await db.OpenAsync(cancel); }
        finally { metrics.Connect.Record(started); }
        // SQLite 写事务提前申请写权限，避免先读后写时升级锁。外部库的写事务搭配显式行锁，
        // 让等锁结束后的业务查询可以读到前一个写入者已提交的结果。
        await using var tx = new StoreTransaction(db is SqliteConnection sqlite
            ? sqlite.BeginTransaction(deferred: !write)
            : await db.BeginTransactionAsync(write ? IsolationLevel.ReadCommitted : options.ReadIsolation, cancel));

        var context = new SqlSessionContext(db, tx.Current, _dialect, cluster, write, cancel, protection);
        var own = cluster == server.ClusterId;
        // 续约时刻须早于本次读取的快照，否则会漏掉快照中还没有顺延的租约。
        var renewed = Interlocked.Read(ref _renewed);
        // 在取得作用域锁之后取数据库时间，避免将等锁前的旧时间写入租约。
        var (policy, now) = await context.Enter(guard, Early(context, guard, targets));
        if (guard is not null) ClusterProfile.VerifyWrite(policy, server, protection);
        var session = await SqlSession.Open(context, server, now, () => own &&
            (renewed == 0 || Stopwatch.GetElapsedTime(renewed).TotalMilliseconds >= server.OutageAfterMs));
        var result = await work(session);
        try
        {
            if (write && await ConsensusRepository.TryCommit(context, consensus)) tx.MarkCommitted();
            else
            {
                if (write) await ConsensusRepository.Confirm(context, consensus, cancel, ready: ready);
                await context.Flush();
                await tx.CommitAsync(cancel);
            }
        }
        catch (Exception) when (write)
        {
            // 没有收到确认的提交可能已经生效，内存中的旧内容同样不能继续使用。
            Streams.Notify(cluster, guard, session.Changes);
            throw;
        }
        if (own && session.NodeSaved) Interlocked.Exchange(ref _renewed, started);
        if (write) Streams.Notify(cluster, guard, session.Changes);
        return result;
    }

    // SQLite 在进程内执行，没有往返可省，合在一起反而要为每条语句重复绑定全部参数。
    private static EarlyQuery? Early(SqlSessionContext context, string? guard, WriteTargets? targets) =>
        context.Dialect.Engine == Engine.SQLite ? null : targets switch
        {
            { Instances: { Length: > 0 } instances } => InstanceRepository.Early(context, instances),
            { FreeInstances: { Length: > 0 } instances } => InstanceRepository.Early(context, instances, free: true),
            { Configs: { Length: > 0 } configs } => ConfigRepository.Early(context, guard!, configs),
            _ => null
        };

    /// <summary>释放单机 SQLite 的独占句柄。每次请求的连接由对应的事务方法释放。</summary>
    public void Dispose() => _exclusive?.Dispose();
}
