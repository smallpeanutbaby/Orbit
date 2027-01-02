package io.github.smallpeanutbaby.orbit;

import com.google.gson.JsonElement;
import com.google.gson.JsonObject;
import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.file.Path;
import java.time.Duration;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Optional;
import java.util.TreeMap;
import java.util.concurrent.atomic.AtomicLong;
import java.util.concurrent.atomic.AtomicReference;
import java.util.function.BiConsumer;
import java.util.function.Consumer;
import java.util.function.ObjLongConsumer;
import java.util.function.Supplier;
import java.util.stream.Collectors;
import java.util.stream.StreamSupport;

/** 访问一个 Orbit 集群，可以在多个线程中共用。 */
public final class OrbitClient {
    private static final String CONFIGS = Transport.API + "/configs";
    private static final String SERVICES = Transport.API + "/services";
    private static final String IDENTITY = Transport.API + "/identity";

    private final Transport transport;
    private final Map<String, Object> scope;
    private final Map<String, Object> reader;
    private final String appId;
    private final Snapshots snapshots;
    private final boolean protect;
    private final Overrides overrides;

    private OrbitClient(Transport transport, Map<String, Object> scope, Map<String, Object> reader, String appId, Snapshots snapshots,
                        boolean protect, Overrides overrides) {
        this.transport = transport;
        this.scope = scope;
        this.reader = reader;
        this.appId = appId;
        this.snapshots = snapshots;
        this.protect = protect;
        this.overrides = overrides;
    }

    /** 开始建立客户端。nodes 为同一集群的一个或多个根地址。 */
    public static Builder builder(String... nodes) {
        return new Builder(List.of(nodes));
    }

    /** 返回使用其他命名空间和分组的客户端，与当前客户端共用连接。 */
    public OrbitClient in(String namespace, String group) {
        return new OrbitClient(transport, Map.of("namespaceId", namespace, "group", group), reader, appId, snapshots, protect, overrides);
    }

    /**
     * 读取配置，不存在时抛出 status 为 404 的异常。所有节点都连不上数据库时返回服务端保留的副本，
     * 连不上任何节点时返回本地快照。
     */
    public Config getConfig(String key) {
        var local = overrides == null ? null : overrides.current().configs(scope, key).get(key.strip());
        return local != null ? local : liveConfig(key);
    }

    private Config liveConfig(String key) {
        var query = configQuery(key);
        return config(read("config", query, () -> fetchConfig(query)));
    }

    private Transport.Reply read(String kind, Map<String, Object> query, Supplier<Transport.Reply> fetch) {
        return snapshots == null ? fetch.get() : snapshots.read(kind, query, fetch);
    }

    private Map<String, Object> configQuery(String key) {
        var query = query(Map.of("key", key));
        query.putAll(reader);
        return query;
    }

    private Transport.Reply fetchConfig(Map<String, Object> query) {
        Transport.Reply best = null;
        for (var attempt = 0; attempt < transport.nodes.size(); attempt++) {
            Transport.Reply reply;
            try {
                reply = transport.request("GET", CONFIGS, query, null);
            } catch (OrbitException failure) {
                if (best != null && failure.retryable()) break;
                throw failure;
            }
            if (reply.capturedAt() == null) return reply;
            // 可能只有这个节点连不上数据库，先问其他节点。
            if (best == null || reply.capturedAt() > best.capturedAt()) best = reply;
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
        var config = config(transport.request("PUT", CONFIGS, null, body));
        if (snapshots != null) snapshots.drop("config", configQuery(key));
        return config;
    }

    /** 删除配置。expectedRevision 不为 null 时要求版本匹配。 */
    public void deleteConfig(String key, Long expectedRevision) {
        var query = query(Map.of("key", key));
        query.put("expectedRevision", expectedRevision);
        transport.request("DELETE", CONFIGS, query, null);
        if (snapshots != null) snapshots.drop("config", configQuery(key));
    }

    /** 监听配置，错误写入日志。 */
    public Subscription watchConfig(String key, Consumer<Optional<Config>> handler) {
        return watchConfig(key, handler, null);
    }

    /**
     * 在后台线程中监听配置，先通知当前内容，之后每次变化通知一次，删除或不存在时传入空值。
     * 启动时数据库不可用则先通知服务端保留的副本或本地快照，恢复后再通知变化。
     *
     * @param onError 订阅因权限等原因结束，或回调抛出异常时调用
     */
    public Subscription watchConfig(String key, Consumer<Optional<Config>> handler, Consumer<Exception> onError) {
        var subscription = new Subscription(onError);
        var gate = configGate(key, subscription, (name, config) -> subscription.deliver(handler, config));
        var delivered = new AtomicLong(-1);
        Consumer<Optional<Config>> deliver = config -> {
            var revision = config.map(Config::revision).orElse(0L);
            if (delivered.getAndSet(revision) != revision) gate.live(key.strip(), config);
        };
        var address = configQuery(key);
        var query = new HashMap<>(address);
        query.put("appId", appId);
        Runnable disconnected = () -> {
            if (delivered.get() >= 0) return;
            try {
                findConfig(key).ifPresent(config -> deliver.accept(Optional.of(config)));
            } catch (OrbitException ignored) {
                // 订阅会继续重连。
            }
        };
        Runnable prepare = () -> {
            gate.start();
            // 启用快照时先读取一次，节点没有响应也能尽快用快照启动，不必等到订阅超时。
            if (snapshots != null) disconnected.run();
        };
        subscription.start(transport, CONFIGS + "/stream", query, (name, data) -> {
            if (!name.equals("config")) return;
            var revision = data.get("revision").getAsLong();
            if (revision != delivered.get()) deliver.accept(announced(key, revision));
        }, disconnected, prepare, forget("config", address));
        return subscription;
    }

    private Gate<Optional<Config>> configGate(String pattern, Subscription subscription, BiConsumer<String, Optional<Config>> deliver) {
        return new Gate<>(overrides, subscription, content -> {
            var found = new HashMap<String, Optional<Config>>();
            content.configs(scope, pattern).forEach((key, config) -> found.put(key, Optional.of(config)));
            return found;
        }, deliver, Optional.empty());
    }

    private Gate<List<Instance>> serviceGate(ServiceQuery query, Subscription subscription, BiConsumer<String, List<Instance>> deliver) {
        return new Gate<>(overrides, subscription, content -> content.services(scope, query), deliver, List.of());
    }

    // 读取刚收到通知的版本，修订号为零表示已经删除。
    private Optional<Config> announced(String key, long revision) {
        if (revision == 0) {
            if (snapshots != null) snapshots.drop("config", configQuery(key));
            return Optional.empty();
        }
        var config = findConfig(key);
        if (config.isPresent() && config.get().capturedAt() != null && config.get().revision() != revision)
            throw new OrbitException(0, null, "只读到了旧副本，稍后重试。", null);
        return config;
    }

    // 按模式监听时，403 只表示这个配置不再允许读取，按删除通知，其余配置继续监听。
    private Optional<Config> allowed(String key, long revision) {
        try {
            return announced(key, revision);
        } catch (OrbitException failure) {
            if (failure.status() == 403) return Optional.empty();
            throw failure;
        }
    }

    /** 监听键名符合模式的全部配置，错误写入日志。 */
    public Subscription watchConfigs(String pattern, BiConsumer<String, Optional<Config>> handler) {
        return watchConfigs(pattern, handler, null);
    }

    /**
     * 监听键名符合模式的全部配置。先逐个通知已有的配置，之后新建、修改和删除时各通知一次，删除时传入空值。
     * 断线重连后补发期间的变化。需要服务端 0.0.6 或更高版本。
     *
     * @param pattern 包含星号的键名，例如 app-*.json
     * @param onError 订阅因权限等原因结束，或回调抛出异常时调用
     */
    public Subscription watchConfigs(String pattern, BiConsumer<String, Optional<Config>> handler, Consumer<Exception> onError) {
        var subscription = new Subscription(onError);
        var gate = configGate(pattern, subscription, (key, config) ->
            subscription.deliver(current -> handler.accept(key, current), config));
        var delivered = new HashMap<String, Long>();
        ObjLongConsumer<String> update = (key, revision) -> {
            if (revision == delivered.getOrDefault(key, 0L)) return;
            var config = allowed(key, revision);
            var known = delivered.remove(key) != null;
            config.ifPresent(current -> delivered.put(key, current.revision()));
            if (known || config.isPresent()) gate.live(key, config);
        };
        var query = query(Map.of("pattern", pattern));
        query.putAll(reader);
        query.put("appId", appId);
        subscription.start(transport, CONFIGS + "/stream", query, (name, data) -> {
            if (name.equals("config")) update.accept(data.get("key").getAsString(), data.get("revision").getAsLong());
            if (!name.equals("configs")) return;
            var current = new LinkedHashMap<String, Long>();
            for (var item : data.getAsJsonArray("items"))
                current.put(item.getAsJsonObject().get("key").getAsString(), item.getAsJsonObject().get("revision").getAsLong());
            // 断线期间删除的配置不在列表中。
            for (var key : List.copyOf(delivered.keySet())) if (!current.containsKey(key)) update.accept(key, 0);
            OrbitException damaged = null;
            for (var item : current.entrySet())
                try {
                    update.accept(item.getKey(), item.getValue());
                } catch (OrbitException failure) {
                    // 一个配置损坏时先通知其余配置，再重新连接。服务端不可用时不必逐个尝试。
                    if (failure.status() != 500) throw failure;
                    damaged = failure;
                }
            gate.synced(current.keySet());
            if (damaged != null) throw damaged;
        }, () -> { }, gate::start, failure -> delivered.keySet().forEach(key -> forget("config", configQuery(key)).accept(failure)));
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

    /** 按条件查询实例。启用快照后，Orbit 不可用时返回最后一次查询或监听到的列表。 */
    public List<Instance> discover(ServiceQuery service) {
        var local = overrides == null ? null : overrides.current().services(scope, service).get(service.service().strip());
        if (local != null) return local;
        var query = query(service);
        return instances(read("service", query, () -> transport.request("GET", SERVICES + "/instances", query, null)).body());
    }

    /** 监听可以接收流量的实例，错误写入日志。 */
    public Subscription watchService(String service, Consumer<List<Instance>> handler) {
        return watchService(ServiceQuery.of(service), handler, null);
    }

    /**
     * 在后台线程中监听实例列表，每次变化都通知完整列表，断线期间保持原来的列表。
     * 启用快照后，启动时 Orbit 不可用则先通知快照中的列表。
     *
     * @param onError 订阅因权限等原因结束，或回调抛出异常时调用
     */
    public Subscription watchService(ServiceQuery service, Consumer<List<Instance>> handler, Consumer<Exception> onError) {
        var subscription = new Subscription(onError);
        var gate = serviceGate(service, subscription, (name, items) -> subscription.deliver(handler, items));
        var view = new ServiceView(items -> gate.live(service.service().strip(), items), service.reconnectGrace(), protect);
        var address = query(service);
        var query = new HashMap<>(address);
        query.put("appId", appId);
        query.put("clientId", reader.get("clientId"));
        var unsaved = new AtomicReference<JsonObject>();
        Runnable disconnected = () -> {
            var saved = snapshots == null || view.known() ? null : snapshots.load("service", address);
            if (saved != null) view.restore(instances(saved.body()));
            view.lose();
        };
        subscription.start(transport, SERVICES + "/stream", query, (name, data) -> {
            if (name.equals("service")) {
                unsaved.set(data);
                view.receive(instances(data));
            } else {
                view.settle();
            }
            // 注册中心刚恢复时列表可能不完整，等实例重新注册或宽限期结束后再保存。
            if (snapshots != null && unsaved.get() != null && view.settled())
                snapshots.save("service", address, unsaved.getAndSet(null), snapshots.ticket());
        }, disconnected, () -> {
            gate.start();
            if (snapshots == null) return;
            // 节点没有响应时尽快使用快照，不必等到订阅超时。
            try {
                transport.request("GET", IDENTITY, null, null);
            } catch (OrbitException failure) {
                if (failure.retryable()) disconnected.run();
            }
        }, forget("service", address));
        return subscription;
    }

    /** 监听名称符合模式的全部服务中可以接收流量的实例，错误写入日志。 */
    public Subscription watchServices(String pattern, BiConsumer<String, List<Instance>> handler) {
        return watchServices(ServiceQuery.of(pattern), handler, null);
    }

    /**
     * 监听名称符合模式的全部服务，之后新出现的服务也会通知。每次传入服务名和它的完整实例列表，服务消失时列表为空。
     * 断线期间的处理与 watchService 相同，但不使用本地快照。需要服务端 0.0.6 或更高版本。
     *
     * @param services 服务名为包含星号的模式，例如 order-*
     * @param onError  订阅因权限等原因结束，或回调抛出异常时调用
     */
    public Subscription watchServices(ServiceQuery services, BiConsumer<String, List<Instance>> handler, Consumer<Exception> onError) {
        var subscription = new Subscription(onError);
        var gate = serviceGate(services, subscription, (service, items) ->
            subscription.deliver(list -> handler.accept(service, list), items));
        var family = new ServiceFamily(gate::live, services.reconnectGrace(), protect);
        var query = query(services);
        query.put("pattern", query.remove("service"));
        query.put("appId", appId);
        query.put("clientId", reader.get("clientId"));
        subscription.start(transport, SERVICES + "/stream", query, (name, data) -> {
            switch (name) {
                case "service" -> family.receive(data.get("service").getAsString(), instances(data));
                case "services" -> {
                    var names = StreamSupport.stream(data.getAsJsonArray("names").spliterator(), false)
                        .map(JsonElement::getAsString).collect(Collectors.toSet());
                    family.keep(names);
                    gate.synced(names);
                }
                case "ping" -> family.settle();
                default -> { }
            }
        }, family::lose, gate::start, failure -> { });
        return subscription;
    }

    // 不再允许访问的内容不能继续从快照读取。
    private Consumer<Exception> forget(String kind, Map<String, Object> query) {
        return failure -> {
            if (snapshots != null) snapshots.dropIfRevoked(kind, query, failure);
        };
    }

    private Optional<Config> findConfig(String key) {
        try {
            return Optional.of(liveConfig(key));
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
        private Path snapshots;
        private boolean protect;
        private Path overrides;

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

        /**
         * 本应用独占的目录。设置后保存加密的快照，Orbit 不可用时重启仍能读到最后的配置和实例列表。
         * 快照用密码加密，因此必须提供账号和密码。
         */
        public Builder snapshots(Path folder) {
            snapshots = folder;
            return this;
        }

        /** 开启推空保护。监听到的实例列表突然变空时继续使用最后一份，直到出现新的实例。默认关闭。 */
        public Builder emptyProtection(boolean enabled) {
            protect = enabled;
            return this;
        }

        /**
         * 本地应急文件，可以暂时不存在。Orbit 不可用时，运维在文件中写入服务地址和配置并打开开关，
         * 读取和监听就改用其中的内容。启动时文件已经存在但内容无效，build 抛出 IllegalArgumentException。
         */
        public Builder overrideFile(Path file) {
            overrides = file;
            return this;
        }

        /** 校验选项并建立客户端，不会立即连接服务端。 */
        public OrbitClient build() {
            var reader = new HashMap<String, Object>();
            reader.put("clientId", clientId);
            if (!labels.isEmpty())
                reader.put("labels", labels.entrySet().stream().map(pair -> pair.getKey() + "=" + pair.getValue()).collect(Collectors.joining(",")));
            var transport = new Transport(nodes, username, password, timeout);
            try {
                return new OrbitClient(transport, Map.of("namespaceId", namespace, "group", group), reader, appId,
                    snapshots == null ? null : new Snapshots(snapshots, transport.nodes, username, password), protect,
                    overrides == null ? null : new Overrides(overrides));
            } catch (IOException failure) {
                throw new UncheckedIOException("无法建立离线快照目录，或无法读取本地应急文件", failure);
            }
        }
    }
}
