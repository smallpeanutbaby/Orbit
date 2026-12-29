using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Primitives;

namespace Orbit.Http;

/// <summary>v1 HTTP 接口允许使用查询字符串或表单。重复且不一致的参数一律拒绝。</summary>
public sealed class Inputs
{
    public const string DefaultGroup = "DEFAULT_GROUP";
    private readonly Dictionary<string, string> _fields = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<Inputs> Read(HttpRequest request)
    {
        var input = new Inputs();
        void Merge(IEnumerable<KeyValuePair<string, StringValues>> fields)
        {
            foreach (var (key, values) in fields)
                foreach (var value in values)
                {
                    if (input._fields.TryGetValue(key, out var old) && old != value)
                        throw Fault.Invalid($"参数 {key} 出现了不同的值。");
                    input._fields[key] = value ?? "";
                }
        }
        Merge(request.Query);
        if (request.HasFormContentType)
            Merge(await request.ReadFormAsync(request.HttpContext.RequestAborted));
        else if (request.ContentLength > 0)
            throw new ApiError(415, "请使用 application/x-www-form-urlencoded 表单。");
        return input;
    }

    public string? Get(string key) => _fields.GetValueOrDefault(key);

    public string Required(string key) => Get(key)
        ?? throw Fault.Invalid($"缺少参数 {key}。");

    public static string Name(string? value, string field, string? fallback = null)
    {
        value = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > 200 || value.Any(char.IsControl))
            throw Fault.Invalid($"{field} 不能为空，最长 200 个字符且不能含控制字符。");
        return value;
    }

    public string NamespaceId
    {
        get
        {
            if (Get("namespaceId") is { } id && Get("tenant") is { } tenant && id != tenant)
                throw Fault.Invalid("请求中的 namespaceId 与 tenant 不一致。");
            return Name(Get("namespaceId") ?? Get("tenant"), "namespaceId", "public");
        }
    }

    public ConfigKey Config() => new(NamespaceId, Name(Get("group"), "group", DefaultGroup),
        Name(Get("dataId"), "dataId"));

    public bool Flag(string key, bool fallback)
    {
        if (Get(key) is not { } value) return fallback;
        return bool.TryParse(value, out var b) ? b : throw Fault.Invalid($"{key} 只能为 true 或 false。");
    }

    public int Number(string key, int fallback, int min, int max)
    {
        if (Get(key) is not { } value) return fallback;
        return int.TryParse(value, out var n) && n >= min && n <= max
            ? n : throw Fault.Invalid($"{key} 的范围为 {min} 到 {max}。");
    }

    public long? ExpectedRevision()
    {
        if (Get("expectedRevision") is not { } value) return null;
        return long.TryParse(value, out var n) && n >= 0
            ? n : throw Fault.Invalid("expectedRevision 必须为非负整数。");
    }

    public ServiceKey Service()
    {
        var service = Name(Get("serviceName"), "serviceName");
        var group = Get("groupName");
        var parts = service.Split("@@", StringSplitOptions.None);
        if (parts.Length == 2)
        {
            if (!string.IsNullOrWhiteSpace(group) && group != parts[0])
                throw Fault.Invalid("groupName 与 serviceName 的前缀不一致。");
            group = Name(parts[0], "groupName");
            service = Name(parts[1], "serviceName");
        }
        group = Name(group, "groupName", DefaultGroup);
        if (parts.Length > 2 || group.Contains('@') || service.Contains('@') ||
            group.Contains('#') || service.Contains('#'))
            throw Fault.Invalid("服务名与分组不能包含 @ 或 #，可用 分组@@服务名 指定服务。");
        return new(NamespaceId, group, service);
    }

    public InstanceKey Host(bool heartbeat = false)
    {
        if (heartbeat && Get("beat") is { } body)
        {
            using var beat = JsonDocument.Parse(body);
            if (beat.RootElement.ValueKind != JsonValueKind.Object)
                throw Fault.Invalid("beat 必须是 JSON 对象。");
            foreach (var field in new[] {"ip", "port", "cluster", "clusterName", "serviceName"})
                if (beat.RootElement.TryGetProperty(field, out var property))
                    _fields.TryAdd(field, property.ToString());
        }
        var cluster = Name(Get("clusterName") ?? Get("cluster"), "clusterName", "DEFAULT");
        if (cluster.Contains(',') || cluster.Contains('#'))
            throw Fault.Invalid("集群名不能包含逗号或 #。");
        var raw = Required("ip").Trim();
        if (!IPAddress.TryParse(raw, out var ip) || (!raw.Contains(':') && raw != ip.ToString()))
            throw Fault.Invalid("请填写有效的 IPv4 或 IPv6 地址。");
        var port = Number("port", 0, 1, 65535);
        if (port == 0) throw Fault.Invalid("缺少参数 port。");
        return new(Service(), cluster, ip.ToString(), port);
    }

    public double Weight(double fallback)
    {
        if (Get("weight") is not { } value) return fallback;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var weight)
            && weight is >= 0 and <= 10000) return weight;
        throw Fault.Invalid("权重必须在 0 到 10000 之间。");
    }

    public Dictionary<string, string>? Metadata()
    {
        if (Get("metadata") is not { } raw) return null;
        if (string.IsNullOrWhiteSpace(raw)) return new();
        if (Encoding.UTF8.GetByteCount(raw) > 16384)
            throw Fault.Invalid("元数据不能超过 16 KiB。");
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw Fault.Invalid("元数据必须是 JSON 对象。");
        var result = new Dictionary<string, string>();
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                throw Fault.Invalid("元数据值必须是简单类型。");
            result[p.Name] = p.Value.ToString();
        }
        return result;
    }
}
