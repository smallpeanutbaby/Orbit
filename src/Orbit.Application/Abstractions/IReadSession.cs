using Orbit.Application.Applications;
using Orbit.Application.Configuration;
using Orbit.Domain.Naming;

namespace Orbit.Application.Abstractions;

/// <summary>一次读取或写入看到的时钟、租约和各类查询。数据实现负责限定服务端集群。</summary>
public interface IReadSession : IInstanceQueries, IConfigQueries, IOperationsQueries
{
    /// <summary>本次事务中的发布申请及灰度查询。</summary>
    IReleaseQueries Releases { get; }

    /// <summary>只读应用目录及所属资源查询。</summary>
    IApplicationQueries Applications { get; }

    /// <summary>当前事务初始化时取得的数据库 Unix 毫秒值，避免节点系统时钟偏差。</summary>
    long Now { get; }

    /// <summary>数据库不可用，本次会话读写的是内存中的登记。此时只能处理临时实例。</summary>
    bool IsCopy => false;

    /// <summary>目标集群的实例租约，管理员跨集群时可能与入口节点的设置不同。</summary>
    LeasePolicy Lease { get; }
}
