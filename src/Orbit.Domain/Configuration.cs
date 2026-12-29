using System.Security.Cryptography;
using System.Text;

namespace Orbit.Domain;

public readonly record struct ConfigKey(string NamespaceId, string Group, string DataId);
public sealed record ConfigVersion(string NamespaceId, string Group, string DataId, string Type,
    string Content, long Revision, long ModifiedAt, string Md5);

public sealed record Change(ConfigKey Key, string Type, string? Content, long? ExpectedRevision)
{
    public bool ShouldApply(ConfigVersion? current)
    {
        if (ExpectedRevision.HasValue && ExpectedRevision.Value != (current?.Revision ?? 0))
            throw Fault.Conflict("配置已变化，请刷新后再提交。");
        if (Content is null) return current is not null;
        if (Content.Contains('\0')) throw Fault.Invalid("配置不能含空字符。");
        if (Encoding.UTF8.GetByteCount(Content) > 262144)
            throw new Fault(Failure.TooLarge, "配置不能超过 256 KiB。");
        if (Type is not ("text" or "json" or "properties" or "yaml" or "xml" or "html"))
            throw Fault.Invalid("不支持此配置类型。");
        return current?.Content != Content || current.Type != Type;
    }

    // v1 协议的内容变更标记，不作身份验证。
    public string Digest() => Content is null ? "" :
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(Content)));
}
