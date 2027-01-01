using Orbit.Domain.Identity;
using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>只读事务允许查看已授权的发布申请和灰度状态，不提供任何写操作。</summary>
public interface IReleaseQueries
{
    /// <summary>按命名空间及编号取得含正文的申请。</summary>
    Task<ConfigRelease?> Find(string ns, long id);

    /// <summary>按编号倒序分页显示申请，分页游标为上一页最后一项编号。</summary>
    Task<List<ReleaseSummary>> List(string ns, long? before, Permissions permissions);

    /// <summary>读取命名空间内正在灰度的申请，包含正文。</summary>
    Task<List<ConfigRelease>> Active(string ns);

    /// <summary>批量查找处于灰度状态的配置，供单键读取、监听和写冲突检查使用。</summary>
    Task<List<Canary>> Canaries(ConfigKey[] keys);

    /// <summary>查找命名空间内全部灰度，不读取正文，供按模式监听使用。</summary>
    Task<List<Canary>> Canaries(string ns);
}
