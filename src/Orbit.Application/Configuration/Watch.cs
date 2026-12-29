using Orbit.Domain.Configuration;

namespace Orbit.Application.Configuration;

/// <summary>一次监听的配置键和客户端上次读取的修订号。0 表示客户端没有当前值。</summary>
public sealed record Watch(ConfigKey Key, long Revision);
