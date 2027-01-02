namespace Orbit.Application.Naming;

/// <summary>检查一个端点能否正常工作。调用方负责限制时间。</summary>
public interface IEndpointProbe
{
    /// <summary>正常时返回空，否则返回可以显示给管理员的原因，不包含密码和服务端原文。</summary>
    Task<string?> Check(CancellationToken cancel);
}
