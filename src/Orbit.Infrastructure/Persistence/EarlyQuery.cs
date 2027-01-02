using Dapper;

namespace Orbit.Infrastructure.Persistence;

/// <summary>与事务的固定开头一起发送的查询，排在取得写锁和数据库时间之后执行。</summary>
/// <param name="Keys">调用方传入的集合，之后凭同一个集合取得结果。</param>
/// <param name="Sql">查询语句，可以使用参数 cluster。</param>
/// <param name="Args">其余参数。</param>
/// <param name="Read">读取这段查询的全部结果。</param>
internal sealed record EarlyQuery(object Keys, string Sql, object Args, Func<SqlMapper.GridReader, Task<object>> Read);
