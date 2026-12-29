namespace Orbit.Client.Http;

/// <summary>未分页的服务实例列表与配置历史共用的 JSON 列表结构。</summary>
internal sealed record ItemList<T>(T[] Items);
