namespace Orbit.Domain.Naming;

/// <summary>应用注册或修改实例时自己提交的设置，不含管理员的覆盖。</summary>
public sealed record OwnSettings(double Weight, bool Enabled, Dictionary<string, string> Metadata)
{
    /// <summary>取出一个尚未被覆盖的实例的设置。</summary>
    public static OwnSettings Of(Instance host) => new(host.Weight, host.Enabled, host.Metadata);
}
