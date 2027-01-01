using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Orbit.Domain.Configuration;

/// <summary>同一键和客户端在各节点得到相同的判断结果。监听只需读取这些元数据，无需解密候选正文。</summary>
/// <param name="Key">配置键。</param>
/// <param name="Id">申请编号。</param>
/// <param name="Percentage">按客户端标识选取的比例。</param>
/// <param name="ExpectedRevision">批准时的正式版修订号。</param>
/// <param name="Targets">指定的客户端。</param>
/// <param name="Priority">同一配置有多个候选时，数值大的先判断。</param>
public sealed record Canary(ConfigKey Key, long Id, int Percentage, long ExpectedRevision, CanaryTargets? Targets = null,
    int Priority = Canary.DefaultPriority)
{
    /// <summary>没有填写时的优先级，处于中间，便于以后在它之前或之后加入其他候选。</summary>
    public const int DefaultPriority = 50;

    /// <summary>灰度游标使用 JavaScript 安全整数的高位区间。游标只作相等判断，切回稳定版时数值会减小。</summary>
    public long Revision => (1L << 52) + Id;

    /// <summary>指定的客户端直接命中，其余按标识分桶。稳定版变化后自动停止命中旧候选。</summary>
    public bool Matches(ConfigReader reader, long stableRevision)
    {
        if (ExpectedRevision != stableRevision || reader.IsAnonymous) return false;
        if (Targets?.Matches(reader) == true) return true;
        return Percentage > 0 && reader.ClientId is { } clientId && InBucket(clientId);
    }

    /// <summary>此候选的所有客户端是否都会先命中另一个优先级更高的候选。只比较比例和指定范围，不展开具体客户端。</summary>
    internal bool IsCoveredBy(Canary earlier) =>
        Percentage <= earlier.Percentage && (Targets is null || Targets.Equals(earlier.Targets));

    // 同一配置的候选共用分桶，因此比例小的范围总是包含在比例大的范围内。使用显式字节顺序避免分桶随机器或进程变化。
    private bool InBucket(string clientId)
    {
        var seed = JsonSerializer.SerializeToUtf8Bytes(new[] { Key.NamespaceId, Key.Group, Key.Name, clientId });
        var bucket = BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(seed)) % 100;
        return bucket < Percentage;
    }
}
