namespace Orbit.Client.Http;

/// <summary>服务端报告的本机身份。不能用管理员可切换的业务视图推断实际集群。</summary>
internal sealed record NodeIdentity(string ClusterId, string NodeId, string Version);
