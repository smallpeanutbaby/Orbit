namespace Orbit.UnitTests.Support;

/// <summary>请求对象在每次尝试后释放，测试仅保留发送时的字段快照。</summary>
internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Auth, string? Body, string? MediaType,
    string? CacheControl = null);
