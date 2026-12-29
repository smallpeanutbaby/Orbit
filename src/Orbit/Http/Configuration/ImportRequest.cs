using Orbit.Domain.Configuration;

namespace Orbit.Http.Configuration;

/// <summary>命名空间在批次外层指定，条目内同名字段若存在则必须相同。</summary>
internal sealed record ImportRequest(string? NamespaceId, PublishConfig?[]? Items)
{
    internal Change[] Changes(string ns)
    {
        if (Items is not { Length: >= 1 and <= 100 }) throw Fault.Invalid("每批需包含 1 至 100 项。");
        return Items.Select(item =>
        {
            if (item is null) throw Fault.Invalid("导入项不能为 null。");
            if (item.NamespaceId is not null && ApiInput.Namespace(item.NamespaceId) != ns)
                throw Fault.Invalid("导入项的命名空间与批次不一致。");
            // 对缺少版本的外部文件也采用仅新建策略，覆盖必须显式指定目标修订号。
            return (item with { NamespaceId = ns, ExpectedRevision = item.ExpectedRevision ?? 0 }).ToChange();
        }).ToArray();
    }
}
