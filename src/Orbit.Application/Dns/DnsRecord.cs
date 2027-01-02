namespace Orbit.Application.Dns;

/// <summary>一条记录。</summary>
/// <param name="Name">所属的名称，为空表示与所查名称相同。</param>
/// <param name="Type">记录类型。</param>
/// <param name="Data">按协议编码的内容。</param>
public readonly record struct DnsRecord(string? Name, DnsType Type, byte[] Data);
