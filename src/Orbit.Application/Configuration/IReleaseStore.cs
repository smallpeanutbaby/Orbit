using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>发布申请与配置共用事务及命名空间锁。所有查询均限定当前服务端集群。</summary>
public interface IReleaseStore : IReleaseQueries
{
    /// <summary>添加不可变的提案并返回数据库生成的编号。</summary>
    Task<ConfigRelease> Add(ConfigRelease proposal);

    /// <summary>仅变更状态、审核人及最后处理时间，禁止重新提交正文。</summary>
    Task Update(ConfigRelease release);
}
