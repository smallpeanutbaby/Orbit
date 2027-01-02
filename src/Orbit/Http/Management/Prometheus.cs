using Orbit.Dns;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Orbit.Application.Caching;
using Orbit.Application.Naming;
using Orbit.Application.Operations;
using Orbit.Application.Outage;
using Orbit.Application.Streaming;

namespace Orbit.Http.Management;

/// <summary>输出 Prometheus 文本格式。指标不使用 URL、用户或资源名作标签。</summary>
internal static class Prometheus
{
    internal static IResult Render(RuntimeMetrics metrics, NodeWorker worker, OutageMirror mirror, ReadCache cache,
        TrafficControl traffic, OpenStreams streams, RegistryOutage outage, InstanceConnections connections, ServerOptions settings)
    {
        var text = new StringBuilder();
        void Metric(string name, string type, long value) =>
            text.Append($"# TYPE orbit_{name} {type}\norbit_{name} {value}\n");
        void Series(string key, DurationHistogram histogram, string label = "")
        {
            long total = 0;
            foreach (var (upper, count) in histogram.Read())
            {
                var le = upper?.ToString(CultureInfo.InvariantCulture) ?? "+Inf";
                text.Append($"{key}_bucket{{{(label == "" ? "" : label + ",")}le=\"{le}\"}} {count}\n");
                total = count;
            }
            var labels = label == "" ? "" : $"{{{label}}}";
            text.Append($"{key}_sum{labels} {histogram.Seconds.ToString(CultureInfo.InvariantCulture)}\n{key}_count{labels} {total}\n");
        }
        void Histogram(string name, DurationHistogram histogram)
        {
            text.Append($"# TYPE orbit_{name}_seconds histogram\n");
            Series($"orbit_{name}_seconds", histogram);
        }
        // kind 只有 config 和 service 两个取值，不会随资源数量增加。
        (string Label, PushMetrics Push)[] kinds =
            [("kind=\"config\"", metrics.ConfigPush), ("kind=\"service\"", metrics.ServicePush)];
        void Pushes(string name, string type, Func<PushMetrics, long> value)
        {
            text.Append($"# TYPE orbit_{name} {type}\n");
            foreach (var (label, push) in kinds) text.Append($"orbit_{name}{{{label}}} {value(push)}\n");
        }
        Metric("ready", "gauge", worker.Ready ? 1 : 0);
        Metric("draining", "gauge", streams.IsDraining ? 1 : 0);
        Metric("alerts", "gauge", metrics.Alerts.Length);
        Metric("instance_connections", "gauge", connections.Count);
        Metric("memory_bytes", "gauge", Environment.WorkingSet);
        foreach (var name in new[] { "requests", "server_errors", "conflicts", "login_failures", "renewal_failures",
            "probe_success", "probe_failure", "backup_success", "backup_failure", "outage_reads", "instance_disconnects" })
            Metric(name + "_total", "counter", metrics.Total(name));
        if (mirror.Age is { } age)
        {
            var (held, omitted) = mirror.Count();
            Metric("outage_copy_age_seconds", "gauge", (long)age.TotalSeconds);
            Metric("outage_copy_configs", "gauge", held);
            Metric("outage_copy_omitted", "gauge", omitted);
        }
        var registry = outage.Status();
        Metric("outage_registry_serving", "gauge", registry.IsServing ? 1 : 0);
        Metric("outage_registry_unsaved", "gauge", registry.Unsaved);
        Metric("outage_registry_rejected_total", "counter", registry.Rejected);
        Metric("unreachable_peers", "gauge", registry.Unreachable.Count);
        if (settings.DnsEndpoints.Length > 0)
        {
            text.Append("# TYPE orbit_dns_queries_total counter\n");
            foreach (var result in DnsWorker.Results)
                text.Append($"orbit_dns_queries_total{{result=\"{result}\"}} {metrics.Total("dns_" + result)}\n");
        }
        text.Append("# TYPE orbit_limited_total counter\n");
        foreach (var kind in Enum.GetValues<TrafficKind>())
        {
            var (observed, rejected) = traffic.Total(kind);
            var label = JsonNamingPolicy.SnakeCaseLower.ConvertName(kind.ToString());
            text.Append($"orbit_limited_total{{kind=\"{label}\",action=\"observed\"}} {observed}\n");
            text.Append($"orbit_limited_total{{kind=\"{label}\",action=\"rejected\"}} {rejected}\n");
        }
        var (items, bytes) = cache.Measure();
        Metric("read_cache_hits_total", "counter", cache.Hits);
        Metric("read_cache_misses_total", "counter", cache.Misses);
        Metric("read_cache_items", "gauge", items);
        Metric("read_cache_bytes", "gauge", bytes);
        Histogram("database", metrics.Database);
        Histogram("connection", metrics.Connect);
        Histogram("watch", metrics.Watch);
        Pushes("push_connections", "gauge", push => push.Connections);
        Pushes("pushes_total", "counter", push => push.Sent);
        Pushes("push_failures_total", "counter", push => push.Failed);
        Pushes("push_bytes_total", "counter", push => push.Bytes);
        text.Append("# TYPE orbit_push_seconds histogram\n");
        foreach (var (label, push) in kinds) Series("orbit_push_seconds", push.Latency, label);
        return Results.Text(text.ToString(), "text/plain; version=0.0.4; charset=utf-8");
    }
}
