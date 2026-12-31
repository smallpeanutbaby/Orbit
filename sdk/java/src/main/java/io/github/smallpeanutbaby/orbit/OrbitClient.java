package io.github.smallpeanutbaby.orbit;

import com.google.gson.JsonElement;
import com.google.gson.JsonObject;
import java.time.Duration;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Optional;
import java.util.TreeMap;
import java.util.concurrent.atomic.AtomicLong;
import java.util.function.Consumer;
import java.util.stream.Collectors;
import java.util.stream.StreamSupport;

/** 访问一个 Orbit 集群，可以在多个线程中共用。 */
public final class OrbitClient {
    private static final String CONFIGS = Transport.API + "/configs";
    private static final String SERVICES = Transport.API + "/services";

    private final Transport transport;
    private final Map<String, Object> scope;
    private final Map<String, Object> reader;
    private final String appId;

    private OrbitClient(Transport transport, Map<String, Object> scope, Map<String, Object> reader, String appId) {
        this.transport = transport;
        this.scope = scope;
        this.reader = reader;
        this.appId = appId;
    }

    /** 开始建立客户端。nodes 为同一集群的一个或多个根地址。 */
    public static Builder builder(String... nodes) {
        return new Builder(List.of(nodes));
    }

    /** 返回使用其他命名空间和分组的客户端，与当前客户端共用连接。 */
    public OrbitClient in(String namespace, String group) {
        return new OrbitClient(transport, Map.of("namespaceId", namespace, "group", group), reader, appId);
    }

    /** 读取配置，不存在时抛出 status 为 404 的异常。所有节点都连不上数据库时返回服务端保留的副本。 */
    public Config getConfig(String key) {
        var query = query(Map.of("key", key));
        query.putAll(reader);
        Config best = null;
        for (var attempt = 0; attempt < transport.nodes.size(); attempt++) {
            Config config;
            try {
                config = config(transport.request("GET", CONFIGS, query, null));
            } catch (OrbitException failure) {
                if (best != null && failure.retryable()) break;
                throw failure;
            }
            if (config.capturedAt() == null) return config;
            // 可能只有这个节点连不上数据库，先问其他节点。
            if (best == null || config.capturedAt() > best.capturedAt()) best = config;
            transport.preferNext();
        }
        return best;
    }

    /** 发布纯文本配置，不检查版本。 */
    public Config putConfig(String key, String content) {
        return putConfig(key, content, "text", null);
    }

    /**
     * 发布配置。
     *
     * @param format           text、json、yaml、properties、xml 或 html
     * @param expectedRevision 为 0 时只允许新建，为正数时要求版本匹配，为 null 时不检查
     */
    public Config putConfig(String key, String content, String format, Long expectedRevision) {
        var body = query(Map.of("key", key, "content", content, "format", format));
        body.put("expectedRevision", expectedRevision);
        return config(transport.request("PUT", CONFIGS, null, body));
    }

    /** 删除配置。expectedRevision 不为 null 时要求版本匹配。 */
    public void deleteConfig(String key, Long expectedRevision) {
        var query = query(Map.of("key", key));
        query.put("expectedRevision", expectedRevision);
        transport.request("DELETE", CONFIGS, query, null);
    }

    /** 监听配置，错误写入日志。 */
    public Subscription watchConfig(String key, Consumer<Optional<Config>> handler) {
        return watchConfig(key, handler, null);
    }

    /**
     * 在后台线程中监听配置，先通知当前内容，之后每次变化通知一次，删除或不存在时传入空值。
     * 启动时数据库不可用则先通知服务端保留的副本，恢复后再通知变化。
     *
     * @param onError 订阅因权限等原因结束，或回调抛出异常时调用
     */
    public Subscription watchConfig(String key, Consumer<Optional<Config>> handler, Consumer<Exception> onError) {
        var subscription = new Subscription(onError);
        var delivered = new AtomicLong(-1);
        Consumer<Optional<Config>> deliver = config -> {
            var revision = config.map(Config::revision).orElse(0L);
            if (delivered.getAndSet(revision) != revision) subscription.deliver(handler, config);
        };
        var query = query(Map.of("key", key));
        query.putAll(reader);
        query.put("appId", appId);
        subscription.start(transport, CONFIGS + "/stream", query, (name, data) -> {
            if (!name.equals("config")) return;
            var revision = data.get("revision").getAsLong();
            if (revision == delivered.get()) return;
            var config = revision == 0 ? Optional.<Config>empty() : findConfig(key);
            if (config.isPresent() && config.get().capturedAt() != null && config.get().revision() != revision)
                throw new OrbitException(0, null, "只读到了旧副本，稍后重试。", null);
            deliver.accept(config);
        }, () -> {
            if (delivered.get() >= 0) return;
            try {
                findConfig(key).ifPresent(config -> deliver.accept(Optional.of(config)));
            } catch (OrbitException ignored) {
                // 订阅会继续重连。
            }
        });
        return subscription;
    }

    /** 注册实例并在后台续约。旧租约仍在时按选项等待。 */
    public Registration register(InstanceOptions options) {
        return new Registration(transport, scope, options);
    }

    /** 查询可以接收流量的实例。 */
    public List<Instance> discover(String service) {
        return discover(ServiceQuery.of(service));
    }

    /** 按条件查询实例。 */
    public List<Instance> discover(ServiceQuery service) {
        return instances(transport.request("GET", SERVICES + "/instances", query(service), null).body());
    }

    /** 监听可以接收流量的实例，错误写入日志。 */
    public Subscription watchService(String service, Consumer<List<Instance>> handler) {
        return watchService(ServiceQuery.of(service), handler, null);
    }

    /**
     * 在后台线程中监听实例列表，每次变化都通知完整列表，断线期间保持原来的列表。
     *
     * @param onError 订阅因权限等原因结束，或回调抛出异常时调用
     */
    public Subscription watchService(ServiceQuery service, Consumer<List<Instance>> handler, Consumer<Exception> onError) {
        var subscription = new Subscription(onError);
        var view = new ServiceView(items -> subscription.deliver(handler, items), service.reconnectGrace());
        var query = query(service);
        query.put("appId", appId);
        query.put("clientId", reader.get("clientId"));
        subscription.start(transport, SERVICES + "/stream", query, (name, data) -> {
            if (name.equals("service")) view.receive(instances(data));
            else view.settle();
        }, view::lose);
        return subscription;
    }

    private Optional<Config> findConfig(String key) {
        try {
            return Optional.of(getConfig(key));
        } catch (OrbitException failure) {
            if (failure.status() == 404) return Optional.empty();
            throw failure;
        }
    }

    private Map<String, Object> query(Map<String, ?> fields) {
        var query = new HashMap<String, Object>(scope);
        query.putAll(fields);
        return query;
    }

    private Map<String, Object> query(ServiceQuery service) {
        var query = query(Map.of("service", service.service(), "availableOnly", service.availableOnly()));
        if (!service.zones().isEmpty()) query.put("zones", String.join(",", service.zones()));
        return query;
    }

    private static Config config(Transport.Reply reply) {
        var row = reply.body();
        return new Config(row.get("namespaceId").getAsString(), row.get("group").getAsString(), row.get("key").getAsString(),
            row.get("format").getAsString(), row.get("content").getAsString(), row.get("revision").getAsLong(),
            row.get("modifiedAt").getAsLong(), reply.capturedAt());
    }

    private static List<Instance> instances(JsonObject body) {
        return StreamSupport.stream(body.getAsJsonArray("items").spliterator(), false)
            .map(JsonElement::getAsJsonObject).map(OrbitClient::instance).toList();
    }

    static Instance instance(JsonObject row) {
        var metadata = row.getAsJsonObject("metadata").entrySet().stream()
            .collect(Collectors.toUnmodifiableMap(Map.Entry::getKey, pair -> pair.getValue().getAsString()));
        return new Instance(row.get("namespaceId").getAsString(), row.get("group").getAsString(), row.get("service").getAsString(),
            row.get("zone").getAsString(), row.get("ip").getAsString(), row.get("port").getAsInt(), row.get("weight").getAsDouble(),
            row.get("enabled").getAsBoolean(), row.get("healthy").getAsBoolean(), row.get("ephemeral").getAsBoolean(),
            metadata, row.get("stateTag").getAsString());
    }

    /** 建立客户端的选项，只有节点地址必须提供。 */
    public static final class Builder {
        private final List<String> nodes;
        private final Map<String, String> labels = new TreeMap<>();
        private String username;
        private String password;
        private String namespace = "public";
        private String group = "DEFAULT_GROUP";
        private String clientId;
        private String appId;
        private Duration timeout = Duration.ofSeconds(5);

        private Builder(List<String> nodes) {
            this.nodes = new ArrayList<>(nodes);
        }

        /** 管理员为应用创建的账号和密码。 */
        public Builder credentials(String username, String password) {
            this.username = username;
            this.password = password;
            return this;
        }

        /** 默认命名空间和分组，省略时为 public 和 DEFAULT_GROUP。 */
        public Builder scope(String namespace, String group) {
            this.namespace = namespace;
            this.group = group;
            return this;
        }

        /** 灰度标识，应在重启后保持不变。 */
        public Builder clientId(String value) {
            clientId = value;
            return this;
        }

        /** 灰度标签，例如 region=hz。 */
        public Builder label(String name, String value) {
            for (var text : List.of(name, value))
                if (text.isEmpty() || text.length() > 64 || !text.equals(text.strip()) || text.contains(",") || text.contains("="))
                    throw new IllegalArgumentException("标签名和值应为 1 到 64 个字符，不能有首尾空白、逗号或等号。");
            labels.put(name, value);
            return this;
        }

        /** 所属应用的编码，显示在控制台的订阅列表中。 */
        public Builder appId(String value) {
            appId = value;
            return this;
        }

        /** 单个节点的请求超时，默认 5 秒。 */
        public Builder timeout(Duration value) {
            timeout = value;
            return this;
        }

        /** 校验选项并建立客户端，不会立即连接服务端。 */
        public OrbitClient build() {
            var reader = new HashMap<String, Object>();
            reader.put("clientId", clientId);
            if (!labels.isEmpty())
                reader.put("labels", labels.entrySet().stream().map(pair -> pair.getKey() + "=" + pair.getValue()).collect(Collectors.joining(",")));
            return new OrbitClient(new Transport(nodes, username, password, timeout), Map.of("namespaceId", namespace, "group", group), reader, appId);
        }
    }
}
