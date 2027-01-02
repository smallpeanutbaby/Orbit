using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Orbit.Infrastructure.Database;

namespace Orbit.Infrastructure.Persistence;

/// <summary>
/// 一次事务内所有仓储共用的 SQL 执行环境。连接和事务由 OrbitStore 管理，仓储不能自行提交。
/// 不需要返回结果的写入先记下，随下一条查询或在提交之前一起发送，减少与数据库的往返。
/// 每条业务命令复用相同的取消令牌，超时为 15 秒。启动和备库恢复要读完整张表，改用更长的 <see cref="MaintenanceSeconds"/>。
/// </summary>
internal sealed partial class SqlSessionContext(DbConnection db, DbTransaction tx, SqlDialect dialect,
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

    // 已经记下、尚未发送的写入。
    private readonly StringBuilder _posted = new();
    private DynamicParameters _postedArgs = new();
    private int _statements, _postedParameters, _postedChars;

    // SQL Server 一条命令最多 2100 个参数，给一起发送的查询留一半。其余数据库的限制宽松得多。
    private int MaxParameters => Dialect.Engine == Engine.SqlServer ? 1000 : 8000;

    // 一次发送的文本总量。正文较大时分几次发送，不超过 MySQL 对单次请求大小的限制。
    private const int MaxChars = 512 * 1024;

    /// <summary>绑定事务、命令超时和取消令牌，确保仓储内的所有查询随调用方一同结束。已经记下的写入排在前面。</summary>
    private CommandDefinition Command(string sql, object? args)
    {
        var text = _prologue + _posted + sql;
        _prologue = "";
        if (_posted.Length > 0)
        {
            var all = new DynamicParameters(args);
            all.AddDynamicParams(_postedArgs);
            args = all;
            _posted.Clear();
            _postedArgs = new();
            _postedParameters = _postedChars = 0;
        }
        return new(text, args, tx, commandTimeout: seconds, cancellationToken: cancel);
    }

    /// <summary>执行变更并返回驱动报告的影响行数。</summary>
    public async Task<int> Execute(string sql, object? args = null)
    {
        // 影响行数会累加同一命令中的全部语句，所以先单独发送记下的写入。
        await Flush();
        return await db.ExecuteAsync(Command(sql, args));
    }

    /// <summary>
    /// 记下一条不需要返回结果的写入。之后的查询能看到它的效果，执行失败时由后面的查询或提交抛出错误。
    /// </summary>
    /// <param name="sql">不含末尾的分号。</param>
    /// <param name="args">参数名和值，数组用于集合条件。</param>
    public async Task Post(string sql, params (string Name, object? Value)[] args)
    {
        // SQLite 与服务在同一进程内，没有往返可省，合在一起反而要为每条语句重复绑定全部参数。
        if (Dialect.Engine == Engine.SQLite)
        {
            var values = new DynamicParameters();
            foreach (var (name, value) in args) values.Add(name, value);
            await db.ExecuteAsync(Command(sql, values));
            return;
        }
        var parameters = args.Sum(arg => arg.Value is Array list ? list.Length : 1);
        var chars = args.Sum(arg => (arg.Value as string)?.Length ?? 0);
        if (_postedParameters + parameters > MaxParameters || _postedChars + chars > MaxChars) await Flush();
        // 几条写入合在一起发送，参数名须加上序号以免重复。@@ROWCOUNT 等系统变量保持不变。
        var prefix = $"w{_statements++}_";
        _posted.Append(ParameterMark().Replace(sql, "@" + prefix)).Append("; ");
        foreach (var (name, value) in args) _postedArgs.Add(prefix + name, value);
        _postedParameters += parameters;
        _postedChars += chars;
    }

    [GeneratedRegex(@"(?<!@)@(?=\w)")]
    private static partial Regex ParameterMark();

    /// <summary>
    /// 用一次往返发送已经记下的写入、执行检查并提交。只用于 PostgreSQL：一次发送的语句中有一条出错，
    /// 后面的都不再执行，包括提交，其余数据库没有同样的保证。
    /// </summary>
    /// <param name="check">不允许提交时出错的查询，可以使用参数 cluster。</param>
    public Task Commit(string check) => db.ExecuteAsync(Command(check + "; COMMIT", new { cluster = Cluster }));

    /// <summary>立即发送已经记下的写入。提交之前必须调用。</summary>
    public async Task Flush()
    {
        if (_posted.Length > 0) await db.ExecuteAsync(Command("", null));
    }

    /// <summary>用尽量少的语句按顺序插入多行，与 <see cref="Post"/> 一样延后发送。target 为表名和列名，由内部代码指定，每行的值与列一一对应。</summary>
    public async Task Insert(string target, IEnumerable<object?[]> rows)
    {
        var (args, lines, chars) = (new List<(string, object?)>(), new List<string>(), 0);
        foreach (var row in rows)
        {
            var size = row.Sum(value => (value as string)?.Length ?? 0);
            if (lines.Count > 0 && (args.Count + row.Length > MaxParameters || chars + size > MaxChars)) await Send();
            var names = row.Select((_, n) => $"p{args.Count + n}").ToArray();
            lines.Add("(" + string.Join(',', names.Select(name => "@" + name)) + ")");
            args.AddRange(names.Zip(row));
            chars += size;
        }
        if (lines.Count > 0) await Send();

        async Task Send()
        {
            await Post($"INSERT INTO {target} VALUES {string.Join(',', lines)}", [.. args]);
            args.Clear();
            lines.Clear();
            chars = 0;
        }
    }

    /// <summary>一次往返执行几条查询，按顺序读取各自的结果。</summary>
    public Task<SqlMapper.GridReader> QueryMany(string sql, object args) => db.QueryMultipleAsync(Command(sql, args));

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
        if (_scopes.Add(guard)) await Execute(LockStatement, new { cluster = Cluster, guard });
    }

    /// <summary>
    /// 事务的固定开头，用一次往返取得作用域锁、目标集群的发布策略和数据库时间。
    /// 各条语句依次执行，后面的语句在取得锁之后才开始，不会用到等锁之前的策略、时间和内容。
    /// </summary>
    /// <param name="guard">作用域，为空时不加锁，也不读取策略。</param>
    /// <param name="early">已经知道要读取的内容，结果由 <see cref="Take"/> 取得。</param>
    public async Task<(string? Policy, long Now)> Enter(string? guard, EarlyQuery? early = null)
    {
        if (guard is null && early is null) return (null, await Scalar<long>(Dialect.Clock));
        var args = new DynamicParameters(new { cluster = Cluster, guard });
        if (early is not null) args.AddDynamicParams(early.Args);
        if (guard is not null) _scopes.Add(guard);
        await using var results = await QueryMany((guard is null ? "" : $"{LockStatement}; {PolicyQuery}; ") + Dialect.Clock +
            (early is null ? "" : "; " + early.Sql), args);
        if (guard is not null && Dialect.ForUpdate.Length > 0) await results.ReadAsync<string>();
        var policy = guard is null ? null : (await results.ReadAsync<string>()).SingleOrDefault();
        var now = await results.ReadSingleAsync<long>();
        if (early is not null) _early = (early.Keys, await early.Read(results));
        return (policy, now);
    }

    private (object Keys, object Result)? _early;

    /// <summary>取得已经随固定开头读取的结果，没有时返回空。之后的写入可能改变内容，所以只能取一次。</summary>
    public T? Take<T>(object keys) where T : class
    {
        if (_early is not { } early || !ReferenceEquals(early.Keys, keys)) return null;
        _early = null;
        return (T)early.Result;
    }

    private const string PolicyQuery = "SELECT release_policy FROM orbit_profiles WHERE cluster_id=@cluster";

    // 锁行长期保留。事务提交或回滚会释放锁，删除锁行反而可能破坏并发写入的互斥关系。
    private string LockStatement => Dialect.InsertOnce(
        "INSERT INTO orbit_guards(cluster_id,scope_id) VALUES(@cluster,@guard)", "scope_id",
        "orbit_guards", "cluster_id=@cluster AND scope_id=@guard") +
        (Dialect.ForUpdate.Length == 0 ? "" : $"; SELECT scope_id FROM orbit_guards WHERE cluster_id=@cluster AND scope_id=@guard{Dialect.ForUpdate}");

    // 空串表示集群作用域。需要两把锁时先取集群锁，再取命名空间锁，避免互相等待。
    private readonly HashSet<string> _scopes = [];

    /// <summary>入群时需在锁内重新核对部署策略，避免与离线变更竞态。</summary>
    internal bool ClusterLocked => _scopes.Contains("");
}
