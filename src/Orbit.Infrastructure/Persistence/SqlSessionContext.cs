using System.Data.Common;
using Dapper;
using Orbit.Infrastructure.Database;

namespace Orbit.Infrastructure.Persistence;

/// <summary>
/// 一次事务内所有仓储共用的 SQL 执行环境。连接和事务由 OrbitStore 管理，仓储不能自行提交。
/// 每条业务命令复用相同的取消令牌，超时为 15 秒。启动和备库恢复要读完整张表，改用更长的 <see cref="MaintenanceSeconds"/>。
/// </summary>
internal sealed class SqlSessionContext(DbConnection db, DbTransaction tx, SqlDialect dialect,
    string cluster, bool write, CancellationToken cancel, ConfigProtection? protection = null,
    int seconds = SqlSessionContext.CommandSeconds)
{
    /// <summary>由宿主提供的配置正文密钥环，旧库导入阶段可省略。</summary>
    public ConfigProtection Protection { get; } = protection ?? new ConfigProtection(null);

    /// <summary>目标服务端集群。管理员切换集群后可能与接收请求的节点不同。</summary>
    public string Cluster { get; } = cluster;

    /// <summary>当前连接使用的 SQL 方言。</summary>
    public SqlDialect Dialect { get; } = dialect;

    /// <summary>只有写入前的单行读取需要保留更新锁，普通查询沿用事务快照。</summary>
    public string RowLock { get; } = write ? dialect.ForUpdate : "";

    /// <summary>写前读取的 SQL Server 锁提示必须紧跟表名。</summary>
    public string UpdateHint { get; } = write ? dialect.UpdateHint : "";

    // 与写事务的第一条命令一起发送，不增加往返。连接归还后由连接池重置。
    private string _prologue = write ? dialect.LimitLockWait(CommandSeconds) : "";

    private const int CommandSeconds = 15;

    /// <summary>整表核对、重新加密和替换备库数据的单条命令超时。历史版本很多且数据库缓存为空时，一次读取可能需要几分钟。</summary>
    internal const int MaintenanceSeconds = 1800;

    /// <summary>绑定事务、命令超时和取消令牌，确保仓储内的所有查询随调用方一同结束。</summary>
    private CommandDefinition Command(string sql, object? args)
    {
        var text = _prologue + sql;
        _prologue = "";
        return new(text, args, tx, commandTimeout: seconds, cancellationToken: cancel);
    }

    /// <summary>执行变更并返回驱动报告的影响行数。</summary>
    public Task<int> Execute(string sql, object? args = null) => db.ExecuteAsync(Command(sql, args));

    // SQL Server 一条语句最多 2100 个参数。
    private const int MaxParameters = 2000;

    /// <summary>用尽量少的语句按顺序插入多行。target 为表名和列名，由内部代码指定，每行的值与列一一对应。</summary>
    public async Task Insert(string target, IEnumerable<object[]> rows)
    {
        foreach (var chunk in rows.Chunk(MaxParameters / target.Split(',').Length))
        {
            var values = new DynamicParameters();
            var lines = chunk.Select((row, i) => "(" + string.Join(',', row.Select((value, n) =>
            {
                values.Add($"p{i}_{n}", value);
                return $"@p{i}_{n}";
            })) + ")");
            await Execute($"INSERT INTO {target} VALUES {string.Join(',', lines)}", values);
        }
    }

    /// <summary>读取首行首列，适用于查询数据库时间、存在性和历史裁剪边界。</summary>
    public Task<T?> Scalar<T>(string sql, object? args = null) => db.ExecuteScalarAsync<T>(Command(sql, args));

    /// <summary>在会话结束前完整读取结果，避免回调外继续访问已释放的连接。</summary>
    public async Task<List<T>> Query<T>(string sql, object? args = null) =>
        (await db.QueryAsync<T>(Command(sql, args))).AsList();

    /// <summary>按唯一键查询。无匹配时返回默认值，多行匹配则暴露数据一致性错误。</summary>
    public Task<T?> One<T>(string sql, object args) => db.QuerySingleOrDefaultAsync<T>(Command(sql, args));

    /// <summary>按集群和作用域取得事务锁，即使目标业务记录尚未创建也能串行化写入。</summary>
    public async Task LockScope(string guard)
    {
        if (!_scopes.Add(guard)) return;
        var p = new { cluster = Cluster, guard };
        await Execute(Dialect.InsertOnce(
            "INSERT INTO orbit_guards(cluster_id,scope_id) VALUES(@cluster,@guard)", "scope_id",
            "orbit_guards", "cluster_id=@cluster AND scope_id=@guard"), p);
        // 锁行长期保留。事务提交或回滚会释放锁，删除锁行反而可能破坏并发写入的互斥关系。
        if (Dialect.Engine is not (Engine.SQLite or Engine.SqlServer))
            await Scalar<string>(
                "SELECT scope_id FROM orbit_guards WHERE cluster_id=@cluster AND scope_id=@guard FOR UPDATE", p);
    }

    // 空串表示集群作用域。需要两把锁时先取集群锁，再取命名空间锁，避免互相等待。
    private readonly HashSet<string> _scopes = [];

    /// <summary>入群时需在锁内重新核对部署策略，避免与离线变更竞态。</summary>
    internal bool ClusterLocked => _scopes.Contains("");
}
