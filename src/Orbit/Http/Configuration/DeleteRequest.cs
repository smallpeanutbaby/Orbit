using Orbit.Domain.Configuration;

namespace Orbit.Http.Configuration;

/// <summary>批量删除。每项都要写明读取到的修订号，避免删掉别人刚修改的内容。</summary>
internal sealed record DeleteRequest(string? NamespaceId, DeleteItem?[]? Items)
{
    internal Change[] Changes(string ns)
    {
        if (Items is not { Length: >= 1 and <= 100 }) throw Fault.Invalid("每批需包含 1 至 100 项。");
        return Items.Select(item => item is { ExpectedRevision: > 0 }
            ? new Change(new ConfigAddress(item.Key, ns, item.Group).Identity(), "text", null, item.ExpectedRevision)
            : throw Fault.Invalid("批量删除的每一项都需要大于 0 的 expectedRevision。")).ToArray();
    }
}
