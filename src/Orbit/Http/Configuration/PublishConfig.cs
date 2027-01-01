using Orbit.Domain.Configuration;

namespace Orbit.Http.Configuration;

/// <summary>内容为空串仍表示发布。删除有独立的 HTTP 方法，不能用 null 代替。</summary>
internal sealed record PublishConfig(string? Key, string? Content, string? NamespaceId = null,
    string? Group = null, string? Format = null, long? ExpectedRevision = null, string? Description = null)
    : ConfigAddress(Key, NamespaceId, Group)
{
    internal Change ToChange() => new(Identity(), ApiInput.Name(Format, "format", "text").ToLowerInvariant(),
        Content ?? throw Fault.Invalid("缺少 content。"), ExpectedRevision, Description);
}
