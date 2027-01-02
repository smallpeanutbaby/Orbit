namespace Orbit.Application.Abstractions;

/// <summary>以回调限定事务生命周期。回调内等待所有数据操作完成，不能向外返回会话或延迟查询。</summary>
public interface IOrbitStore
{
    /// <summary>在指定集群内读取一致快照，供组合查询使用。</summary>
    Task<T> Read<T>(string cluster, Func<IReadSession, Task<T>> query, CancellationToken cancel);

    /// <summary>错误来自数据库访问时返回真，业务校验和冲突返回假。</summary>
    bool IsUnavailable(Exception error);

    /// <summary>在同一事务内执行写操作及审计。guard 为 null 时不加作用域锁，为空串时锁集群操作，其他值锁命名空间。</summary>
    Task<T> Write<T>(string cluster, string? guard, Func<IWriteSession, Task<T>> command, CancellationToken cancel,
        WriteTargets? targets = null);
}
