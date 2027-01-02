using System.Text.Json.Serialization;

namespace Orbit.Application.Streaming;

/// <summary>客户端收到的修订号与当前内容的关系。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RevisionState>))]
public enum RevisionState
{
    /// <summary>与正式版相同。</summary>
    [JsonStringEnumMemberName("current")]
    Current,

    /// <summary>是正在灰度的版本。</summary>
    [JsonStringEnumMemberName("canary")]
    Canary,

    /// <summary>既不是正式版，也不是正在灰度的版本。刚发布后的几秒内是正常的。</summary>
    [JsonStringEnumMemberName("behind")]
    Behind
}
