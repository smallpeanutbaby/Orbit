namespace Orbit.Application.Streaming;

/// <summary>收到同一修订号的连接数。</summary>
/// <param name="Revision">修订号，配置不存在时为 0。按模式监听和还没有通知过的连接为空。</param>
/// <param name="Clients">连接数。</param>
/// <param name="State">与当前内容的关系，修订号为空时为空。</param>
public sealed record RevisionCount(long? Revision, long Clients, RevisionState? State = null);
