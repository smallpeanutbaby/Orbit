using Orbit.Application.Abstractions;
using Orbit.Domain.Common;
using Orbit.Domain.Namespaces;

namespace Orbit.Application.Namespaces;

/// <summary>管理命名空间的生命周期。变更与所属应用、实例、配置使用同一命名空间的写入锁。</summary>
public sealed class NamespaceService(IOrbitStore store)
{
    /// <summary>在目标空间写锁内检查和保存描述，或删除非默认的空空间。删除时清除配置历史与已结束的申请，保留操作审计。</summary>
    public Task<bool> SetSpace(UserScope scope, Space space, bool remove, CancellationToken cancel) =>
        store.Write(scope.ClusterId, space.NamespaceId, async db =>
        {
            var ns = space.NamespaceId;
            if (space.Description.Length > 400 || space.Description.Contains('\0'))
                throw Fault.Invalid("命名空间描述最长 400 个字符，不能包含空字符。");
            // 显式保存描述前，应用资料、配置、配额或实例也可能已让该空间出现在列表中。
            var exists = (await db.Spaces()).Any(s => s.NamespaceId == ns);
            if (remove)
            {
                if (ns == "public") throw new Fault(ErrorCode.NamespaceProtected, "不能删除默认命名空间。");
                if (!exists) throw new Fault(ErrorCode.NamespaceNotFound, "命名空间不存在。");
                if (await db.ContainsData(ns))
                    throw new Fault(ErrorCode.NamespaceNotEmpty, "请先清空该命名空间中的应用、服务、配置与活动申请。");
                await db.DropSpace(ns);
            }
            else await db.PutSpace(space);
            await db.Audit(ns, remove ? "namespace.delete" : exists ? "namespace.update" : "namespace.create",
                ns, scope.Actor);
            return true;
        }, cancel);
}
