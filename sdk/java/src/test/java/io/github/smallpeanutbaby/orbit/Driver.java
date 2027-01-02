package io.github.smallpeanutbaby.orbit;

import com.google.gson.Gson;
import com.google.gson.GsonBuilder;
import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStreamReader;
import java.io.PrintStream;
import java.nio.charset.StandardCharsets;
import java.nio.file.Path;
import java.time.Duration;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.function.Consumer;

/** 由 tests/sdks.py 启动。逐行读取 JSON 命令，把结果和通知逐行写到标准输出。 */
final class Driver {
    private static final Gson JSON = new GsonBuilder().serializeNulls().create();
    private static final PrintStream OUT = new PrintStream(System.out, true, StandardCharsets.UTF_8);
    private static final Map<String, AutoCloseable> HANDLES = new HashMap<>();

    private Driver() {
    }

    private record Options(String[] nodes, String username, String password, String namespace, String group, String clientId,
                           Map<String, String> labels, String snapshotDir, boolean emptyProtection, String overrideFile) {
    }

    private record Command(int id, String op, String name, String key, String content, String format, Long expected, String service,
                           String[] zones, String ip, int port, String zone, Double weight, Map<String, String> metadata,
                           double grace, double takeover, int times, String path, boolean linked) {
    }

    private static synchronized void write(Map<String, Object> row) {
        OUT.println(JSON.toJson(row));
    }

    private static void event(String event, String name, Object value) {
        var row = new HashMap<String, Object>(Map.of("event", event, "name", name));
        row.put("value", value);
        write(row);
    }

    private static Object config(Config value) {
        return Map.of("content", value.content(), "revision", value.revision(), "format", value.format(), "copied", value.capturedAt() != null,
            "local", value.local());
    }

    private static Object instances(List<Instance> items) {
        return items.stream().map(item -> Map.of("address", item.address(), "zone", item.zone(), "weight", item.weight(),
            "healthy", item.healthy())).toList();
    }

    private static Map<String, Object> failure(Exception error) {
        var row = new HashMap<String, Object>();
        row.put("status", error instanceof OrbitException problem ? problem.status() : -1);
        row.put("code", error instanceof OrbitException problem ? problem.code() : error.toString());
        return row;
    }

    private static Consumer<Exception> report(String name) {
        return error -> {
            var row = failure(error);
            row.putAll(Map.of("event", "error", "name", name));
            write(row);
        };
    }

    private static Object run(OrbitClient client, Command c) throws Exception {
        switch (c.op) {
            case "get":
                return config(client.getConfig(c.key));
            case "put":
                return config(client.putConfig(c.key, c.content, c.format == null ? "text" : c.format, c.expected));
            case "delete":
                client.deleteConfig(c.key, null);
                return null;
            case "discover":
                return instances(client.discover(c.zones == null ? ServiceQuery.of(c.service) : ServiceQuery.of(c.service).withZones(c.zones)));
            case "pick":
                var found = client.discover(c.service);
                var counts = new HashMap<String, Integer>();
                for (var i = 0; i < c.times; i++) counts.merge(Instance.pick(found).orElseThrow().address(), 1, Integer::sum);
                return counts;
            case "watch":
                HANDLES.put(c.name, client.watchConfig(c.key, value -> event("config", c.name, value.map(Driver::config).orElse(null)), report(c.name)));
                return null;
            case "follow":
                var query = ServiceQuery.of(c.service).withReconnectGrace(Duration.ofMillis((long) (c.grace * 1000)));
                HANDLES.put(c.name, client.watchService(query, items -> event("service", c.name, instances(items)), report(c.name)));
                return null;
            case "watchAll":
                HANDLES.put(c.name, client.watchConfigs(c.key, (key, value) ->
                    event("config", c.name, Arrays.asList(key, value.map(Driver::config).orElse(null))), report(c.name)));
                return null;
            case "followAll":
                var services = ServiceQuery.of(c.service).withReconnectGrace(Duration.ofMillis((long) (c.grace * 1000)));
                HANDLES.put(c.name, client.watchServices(services, (service, items) ->
                    event("service", c.name, List.of(service, instances(items))), report(c.name)));
                return null;
            case "register":
                var options = InstanceOptions.of(c.service, c.ip, c.port).withOnError(report(c.name))
                    .withTakeoverTimeout(Duration.ofMillis((long) (c.takeover * 1000))).withRemoveOnDisconnect(c.linked);
                if (c.zone != null) options = options.withZone(c.zone);
                if (c.weight != null) options = options.withWeight(c.weight);
                if (c.metadata != null) options = options.withMetadata(c.metadata);
                HANDLES.put(c.name, client.register(options));
                return null;
            case "check":
                try {
                    OrbitClient.builder("http://127.0.0.1").overrideFile(Path.of(c.path)).build();
                    return null;
                } catch (IllegalArgumentException error) {
                    return error.getMessage();
                }
            case "close":
                HANDLES.remove(c.name).close();
                return null;
            default:
                throw new IllegalArgumentException(c.op);
        }
    }

    public static void main(String[] args) throws IOException {
        var input = new BufferedReader(new InputStreamReader(System.in, StandardCharsets.UTF_8));
        var options = JSON.fromJson(input.readLine(), Options.class);
        var builder = OrbitClient.builder(options.nodes).credentials(options.username, options.password).scope(options.namespace, options.group)
            .clientId(options.clientId).timeout(Duration.ofSeconds(2));
        if (options.labels != null) options.labels.forEach(builder::label);
        if (options.snapshotDir != null) builder.snapshots(Path.of(options.snapshotDir));
        if (options.overrideFile != null) builder.overrideFile(Path.of(options.overrideFile));
        var client = builder.emptyProtection(options.emptyProtection).build();
        write(Map.of("event", "ready"));
        for (String line; (line = input.readLine()) != null; ) {
            var command = JSON.fromJson(line, Command.class);
            var row = new HashMap<String, Object>(Map.of("id", command.id));
            try {
                row.put("result", run(client, command));
            } catch (Exception error) {
                row.put("error", failure(error));
            }
            write(row);
        }
    }
}
