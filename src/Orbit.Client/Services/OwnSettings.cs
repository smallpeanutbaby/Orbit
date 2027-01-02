namespace Orbit.Client.Services;

/// <summary>应用自己提交的设置，不含管理员的覆盖。</summary>
public sealed record OwnSettings(double Weight, bool Enabled, IReadOnlyDictionary<string, string> Metadata);
