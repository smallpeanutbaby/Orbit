using System.Text.Json.Serialization;

namespace Orbit.Application.Operations;

/// <summary>超出流量上限时的处理。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TrafficMode>))]
public enum TrafficMode
{
    /// <summary>不检查。</summary>
    Off,

    /// <summary>照常处理，只统计超出的次数，用于确定合适的上限。</summary>
    Observe,

    /// <summary>拒绝超出的请求和连接，返回 429。</summary>
    Enforce
}
