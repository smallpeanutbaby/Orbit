namespace Orbit.Client.Configuration;

/// <summary>空间内已发布配置的键数和 UTF-8 正文字节量。上限为零代表该项不限。</summary>
public sealed record ConfigQuota(string NamespaceId, long MaxKeys, long MaxBytes, long UsedKeys, long UsedBytes);
