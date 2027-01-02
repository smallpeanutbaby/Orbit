using Orbit.Domain.Auditing;
using Orbit.Domain.Naming;

namespace Orbit.Application.Outage;

/// <summary>核对时先读到的变更位置。根据它决定需要重新读取哪些内容。</summary>
/// <param name="Now">读取时的数据库时间。</param>
/// <param name="Spaces">保存过实例或设置的命名空间。</param>
/// <param name="Silent">已经失联、尚未移除的临时实例和它们的最后心跳。</param>
/// <param name="Marks">各命名空间的最后一次变更。</param>
/// <param name="Changes">上次核对之后的变更。无法逐条核对时对应空值。</param>
internal sealed record RegistryHead(long Now, List<string> Spaces, Dictionary<InstanceKey, long> Silent,
    Dictionary<string, ChangeMark> Marks, Dictionary<string, List<CommittedChange>?> Changes);
