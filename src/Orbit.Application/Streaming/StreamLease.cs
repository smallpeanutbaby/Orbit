using Orbit.Application.Abstractions;
using Orbit.Domain.Streaming;

namespace Orbit.Application.Streaming;

/// <summary>一次长连接或长轮询持有一份目录租约，批量监听共用同一连接标识和生命周期。</summary>
public sealed record StreamLease(string Id, UserScope Scope, string NodeId, string Protocol, StreamClient Client,
    StreamTarget[] Targets);
