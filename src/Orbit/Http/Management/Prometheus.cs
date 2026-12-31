using System.Globalization;
using System.Text;
using Orbit.Application.Operations;
using Orbit.Application.Outage;

namespace Orbit.Http.Management;

/// <summary>输出 Prometheus 文本格式。指标不使用 URL、用户或资源名作标签。</summary>
internal static class Prometheus
{
    internal static IResult Render(RuntimeMetrics metrics, NodeWorker worker, OutageMirror mirror)
    {
        var text = new StringBuilder();
        void Metric(string name, string type, long value) =>
            text.Append($"# TYPE orbit_{name} {type}\norbit_{name} {value}\n");
        void Histogram(string name, DurationHistogram histogram)
        {
            var key = $"orbit_{name}_seconds";
            text.Append($"# TYPE {key} histogram\n");
            long total = 0;
            foreach (var (upper, count) in histogram.Read())
            {
                var le = upper?.ToString(CultureInfo.InvariantCulture) ?? "+Inf";
                text.Append($"{key}_bucket{{le=\"{le}\"}} {count}\n");
                total = count;
            }
            text.Append($"{key}_sum {histogram.Seconds.ToString(CultureInfo.InvariantCulture)}\n{key}_count {total}\n");
        }
        Metric("ready", "gauge", worker.Ready ? 1 : 0);
        Metric("alerts", "gauge", metrics.Alerts.Length);
        Metric("memory_bytes", "gauge", Environment.WorkingSet);
        foreach (var name in new[] { "requests", "server_errors", "conflicts", "login_failures", "renewal_failures",
            "probe_success", "probe_failure", "backup_success", "backup_failure", "outage_reads" })
            Metric(name + "_total", "counter", metrics.Total(name));
        if (mirror.Age is { } age)
        {
            var (held, omitted) = mirror.Count();
            Metric("outage_copy_age_seconds", "gauge", (long)age.TotalSeconds);
            Metric("outage_copy_configs", "gauge", held);
            Metric("outage_copy_omitted", "gauge", omitted);
        }
        Histogram("database", metrics.Database);
        Histogram("connection", metrics.Connect);
        Histogram("watch", metrics.Watch);
        return Results.Text(text.ToString(), "text/plain; version=0.0.4; charset=utf-8");
    }
}
