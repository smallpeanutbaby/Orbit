namespace Orbit.Domain.Naming;

/// <summary>在命名空间和分组内定位服务。各字段独立传递，服务名不承担分组编码职责。</summary>
public readonly record struct ServiceKey(string NamespaceId, string GroupName, string ServiceName);
