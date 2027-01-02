using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Orbit.Domain.Common;

namespace Orbit.Domain.Naming;

/// <summary>null 表示保留原属性。Metadata 替换业务元数据，托管租约的代次由服务端单独维护。</summary>
public sealed record InstancePatch(
    double? Weight,
    bool? Enabled,
    bool? Healthy,
    bool? Ephemeral,
    Dictionary<string, string>? Metadata)
{
    /// <summary>保存注册代次的元数据键，由服务端签发。</summary>
    public const string RegistrationKey = "orbit.registration";
    internal static readonly JsonSerializerOptions SizeOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    // 代次参与 StateTag，但不用于认证。每次新建都重新签发，复制旧元数据不能复用已删除实例的标记。
    internal Dictionary<string, string> ResolveMetadata(Instance? prior, bool ephemeral)
    {
        if (Metadata is null && prior is not null && prior.Ephemeral == ephemeral) return prior.Metadata;
        if (Metadata?.Values.Any(v => v is null) == true) throw Fault.Invalid("metadata 的值必须为字符串。");
        var result = new Dictionary<string, string>(Metadata ?? prior?.Metadata ?? [], StringComparer.Ordinal);
        if (prior is null)
        {
            if (result.ContainsKey(RegistrationKey))
            {
                if (!ephemeral) throw Fault.Invalid("持久实例不使用托管租约。");
                result[RegistrationKey] = Guid.NewGuid().ToString("N");
            }
        }
        else
        {
            var previous = prior.Metadata.GetValueOrDefault(RegistrationKey);
            if (result.TryGetValue(RegistrationKey, out var supplied) && supplied != previous)
                throw new Fault(ErrorCode.InstanceRegistrationLocked, "不能修改实例的托管租约代次。");
            // 显式清空元数据只清除业务字段。转换持久性会终结原租约，切回临时也不能恢复旧代次。
            if (prior.Ephemeral && ephemeral && previous is not null) result[RegistrationKey] = previous;
            else result.Remove(RegistrationKey);
        }
        // 验证最终写入的字典，避免省略保留字段后合并结果超限。
        if (JsonSerializer.SerializeToUtf8Bytes(result, SizeOptions).Length > 16 * 1024)
            throw new Fault(ErrorCode.MetadataTooLarge, "元数据不能超过 16 KiB。");
        return result;
    }
}
