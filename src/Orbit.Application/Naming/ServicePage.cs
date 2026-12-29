namespace Orbit.Application.Naming;

/// <summary>总数与本页数据都限定于账号可见的服务名，不包含已过期实例独占的服务。</summary>
public sealed record ServicePage(int Total, List<string> Items);
