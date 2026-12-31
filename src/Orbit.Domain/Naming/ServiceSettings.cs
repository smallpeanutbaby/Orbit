using Orbit.Domain.Common;

namespace Orbit.Domain.Naming;

/// <summary>管理员为一个服务保存的设置。服务没有实例时也可以先保存。</summary>
/// <param name="Service">命名空间、分组和服务名。</param>
/// <param name="ProtectThreshold">保护阈值，0 到 1，为 0 时不保护。</param>
/// <param name="Description">用途说明。</param>
public sealed record ServiceSettings(ServiceKey Service, double ProtectThreshold, string Description)
{
    /// <summary>校验后建立设置。</summary>
    public static ServiceSettings Create(ServiceKey service, double protectThreshold, string? description)
    {
        if (!double.IsFinite(protectThreshold) || protectThreshold is < 0 or > 1)
            throw Fault.Invalid("保护阈值须在 0 到 1 之间。");
        var text = description?.Trim() ?? "";
        if (text.Length > 400 || text.Contains('\0')) throw Fault.Invalid("服务描述最长 400 个字符，不能包含空字符。");
        return new(service, protectThreshold, text);
    }

    /// <summary>
    /// 健康实例的占比低于阈值时返回真。多数实例同时失联，通常是网络或注册中心一侧的故障，
    /// 继续只返回剩下的少数实例会把它们压垮。
    /// </summary>
    /// <param name="healthy">健康且接收流量的实例数。</param>
    /// <param name="serving">启用且权重大于零的实例数，包含不健康的。</param>
    public bool Protects(int healthy, int serving) => healthy < ProtectThreshold * serving;
}
