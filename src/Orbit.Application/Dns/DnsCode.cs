namespace Orbit.Application.Dns;

/// <summary>答复的结果。</summary>
public enum DnsCode
{
    /// <summary>名称存在，可能没有所查类型的记录。</summary>
    NoError = 0,
    /// <summary>请求格式错误。</summary>
    FormatError = 1,
    /// <summary>暂时无法读取服务，解析器会改用下一个服务器。</summary>
    ServerFailure = 2,
    /// <summary>名称不存在。</summary>
    NameError = 3,
    /// <summary>不支持的操作。</summary>
    NotImplemented = 4,
    /// <summary>不属于服务名后缀，或者请求过多。</summary>
    Refused = 5,
    /// <summary>不支持的扩展版本。</summary>
    BadVersion = 16
}
