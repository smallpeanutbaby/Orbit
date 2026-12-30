using Orbit.Domain.Applications;

namespace Orbit.Application.Applications;

/// <summary>应用资料的写入操作与空间内的归属检查和审计共用同一个事务。</summary>
public interface IApplicationStore : IApplicationQueries
{
    /// <summary>写入已经验证的完整资料和关联集合。</summary>
    Task Save(ManagedApplication app);

    /// <summary>仅删除应用资料，不级联删除被引用的业务资源。</summary>
    Task Delete(string ns, string code);
}
