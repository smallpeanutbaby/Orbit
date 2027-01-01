using Orbit.Domain.Configuration;

namespace Orbit.Http.Configuration;

/// <summary>申请必须显式声明删除，避免漏写 content 时意外创建删除申请。</summary>
internal sealed record ReleaseRequest(string? Key, string? NamespaceId = null, string? Group = null,
    string? Format = null, string? Content = null, long? ExpectedRevision = null,
    int? Percentage = null, bool Delete = false, TargetsRequest? Targets = null, int? Priority = null) : ConfigAddress(Key, NamespaceId, Group)
{
    internal Change ToChange()
    {
        if (!Delete) return new PublishConfig(Key, Content, NamespaceId, Group, Format, ExpectedRevision).ToChange();
        if (Content is not null) throw Fault.Invalid("删除申请不能带正文。");
        return new Change(Identity(), "text", null, ExpectedRevision);
    }
}
