namespace Orbit.Application.Streaming;

/// <summary>一次心跳核对的结果。</summary>
/// <param name="Alive">目录中的连接租约仍然有效。</param>
/// <param name="AccountVersion">动态账号当前的版本，账号不存在或未指定时为空。</param>
public sealed record ConnectionState(bool Alive, string? AccountVersion);
