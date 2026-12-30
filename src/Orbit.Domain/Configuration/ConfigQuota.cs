using System.Text;
using Orbit.Domain.Common;

namespace Orbit.Domain.Configuration;

/// <summary>按命名空间限制当前稳定版的键数和 UTF-8 正文字节数。零代表该维度不设限。</summary>
public sealed record ConfigQuota(string NamespaceId, long MaxKeys, long MaxBytes, long UsedKeys, long UsedBytes)
{
    /// <summary>配置上限不能低于现有用量。数值须能在浏览器内精确往返。</summary>
    public ConfigQuota Check()
    {
        const long maximum = 9_007_199_254_740_991;
        if (MaxKeys is < 0 or > maximum || MaxBytes is < 0 or > maximum)
            throw Fault.Invalid("配额须为非负安全整数，0 表示不限。");
        if (UsedKeys < 0 || UsedBytes < 0) throw new InvalidDataException("配置用量异常，请核对配额。");
        if (MaxKeys > 0 && UsedKeys > MaxKeys) throw new Fault(ErrorCode.QuotaExceeded, "配置数量超过命名空间配额。");
        if (MaxBytes > 0 && UsedBytes > MaxBytes) throw new Fault(ErrorCode.QuotaExceeded, "配置正文总字节数超过命名空间配额。");
        return this;
    }

    /// <summary>空正文占一个键，删除则同时归还键和原文字节。换密钥与历史裁剪不影响用量。</summary>
    public ConfigQuota Replace(string? before, string? after)
    {
        static int Bytes(string? value) => value is null ? 0 : Encoding.UTF8.GetByteCount(value);
        return (this with
        {
            UsedKeys = UsedKeys - (before is null ? 0 : 1) + (after is null ? 0 : 1),
            UsedBytes = UsedBytes - Bytes(before) + Bytes(after)
        }).Check();
    }
}
