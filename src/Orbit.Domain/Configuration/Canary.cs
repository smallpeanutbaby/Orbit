using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Orbit.Domain.Configuration;

/// <summary>同一键和客户端在各节点得到相同的判断结果。监听只需读取这些元数据，无需解密候选正文。</summary>
public sealed record Canary(ConfigKey Key, long Id, int Percentage, long ExpectedRevision, CanaryTargets? Targets = null)
{
    /// <summary>灰度游标使用 JavaScript 安全整数的高位区间。游标只作相等判断，切回稳定版时数值会减小。</summary>
    public long Revision => (1L << 52) + Id;

    /// <summary>指定的客户端直接命中，其余按标识分桶。稳定版变化后自动停止命中旧候选。</summary>
    public bool Matches(ConfigReader reader, long stableRevision)
    {
        if (ExpectedRevision != stableRevision || reader.IsAnonymous) return false;
        if (Targets?.Matches(reader) == true) return true;
        return Percentage > 0 && reader.ClientId is { } clientId && InBucket(clientId);
    }

    // 使用显式字节顺序避免分桶随机器或进程变化。
    private bool InBucket(string clientId)
    {
        var seed = JsonSerializer.SerializeToUtf8Bytes(new[] { Key.NamespaceId, Key.Group, Key.Name, clientId });
        var bucket = BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(seed)) % 100;
        return bucket < Percentage;
    }
}
