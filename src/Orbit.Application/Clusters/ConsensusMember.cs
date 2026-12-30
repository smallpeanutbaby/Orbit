namespace Orbit.Application.Clusters;

/// <summary>投票成员的 ID 以字符串返回，避免前端损失无符号 64 位整数精度。</summary>
public sealed record ConsensusMember(string NodeId, bool Online);
