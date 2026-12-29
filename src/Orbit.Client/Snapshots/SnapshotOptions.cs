namespace Orbit.Client.Snapshots;

/// <summary>本地只读降级策略。密钥由应用从机密存储提供，SDK 不将它写入磁盘。</summary>
public sealed class SnapshotOptions
{
    internal string Folder { get; }
    internal byte[] Secret { get; }
    internal TimeSpan MaxAge { get; }
    internal TimeProvider Clock { get; }

    /// <summary>创建按采集时间过期的加密快照。应用负责隔离目录访问权限并管理密钥轮换。</summary>
    /// <param name="directory">本应用独占的本地目录，禁止使用网站静态资源目录。</param>
    /// <param name="key">32 字节随机密钥。重启后读取旧快照需提供相同密钥。</param>
    /// <param name="maxAge">允许使用离线快照的最大时长，到达此时间即失效。</param>
    /// <param name="clock">用于计算快照有效期的时钟，默认系统 UTC。</param>
    public SnapshotOptions(string directory, ReadOnlySpan<byte> key, TimeSpan maxAge, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (key.Length != 32) throw new ArgumentException("快照需要 32 字节密钥。", nameof(key));
        if (maxAge <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(maxAge));
        Folder = Path.GetFullPath(directory);
        Secret = key.ToArray();
        MaxAge = maxAge;
        Clock = clock ?? TimeProvider.System;
    }
}
