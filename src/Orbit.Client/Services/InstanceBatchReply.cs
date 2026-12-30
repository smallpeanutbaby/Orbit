namespace Orbit.Client.Services;

/// <summary>批量操作的响应。注销时不返回实例。</summary>
internal sealed record InstanceBatchReply(int Count, ServiceInstance[] Items);
