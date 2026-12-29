using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Orbit.Domain.Naming;

namespace Orbit.Http.Naming;

/// <summary>注册或编辑时提交的实例设置。缺省字段由领域层按操作类型决定使用默认值或保留旧值。</summary>
internal sealed record InstanceCommand(string? Service, string? Ip, int Port, string? NamespaceId = null,
    string? Group = null, string? Zone = null, double? Weight = null, bool? Enabled = null,
    bool? Healthy = null, bool? Ephemeral = null, Dictionary<string, string>? Metadata = null,
    string? ExpectedState = null) : InstanceAddress(Service, Ip, Port, NamespaceId, Group, Zone)
{
    // 仅用于计算规范化 JSON 字节数，避免将中文按六字节转义文本计算。
    private static readonly JsonSerializerOptions SizeOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    internal InstancePatch Patch()
    {
        if (Metadata is not null)
        {
            if (Metadata.Values.Any(v => v is null)) throw Fault.Invalid("metadata 的值必须为字符串。");
            if (JsonSerializer.SerializeToUtf8Bytes(Metadata, SizeOptions).Length > 16 * 1024)
                throw new Fault(Failure.TooLarge, "元数据不能超过 16 KiB。");
        }
        return new(Weight, Enabled, Healthy, Ephemeral, Metadata);
    }
}
