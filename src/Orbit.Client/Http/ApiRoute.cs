using System.Globalization;

namespace Orbit.Client.Http;

/// <summary>集中管理 API 根路径，查询参数按原始值编码一次。</summary>
internal static class ApiRoute
{
    internal const string Applications = "/api/v1/applications";
    internal const string Instances = "/api/v1/instances";
    internal const string Heartbeat = Instances + "/heartbeat";
    internal const string Subscriptions = "/api/v1/subscriptions";
    internal const string Services = "/api/v1/services";
    internal const string ServiceSettings = Services + "/settings";
    internal const string Configs = "/api/v1/configs";

    internal static string Query(string path, params (string Name, object? Value)[] fields)
    {
        var parts = fields.Where(field => field.Value is not null)
            .Select(field => field.Name + "=" + Uri.EscapeDataString(Format(field.Value!)));
        return path + "?" + string.Join("&", parts);
    }

    private static string Format(object value) => value switch
    {
        bool flag => flag ? "true" : "false",
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()!
    };
}
