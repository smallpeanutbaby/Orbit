package io.github.smallpeanutbaby.orbit;

import com.google.gson.Gson;
import com.google.gson.JsonObject;
import com.google.gson.JsonParseException;
import com.google.gson.JsonPrimitive;
import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.UncheckedIOException;
import java.net.ConnectException;
import java.net.URI;
import java.net.URLEncoder;
import java.net.http.HttpClient;
import java.net.http.HttpRequest;
import java.net.http.HttpResponse;
import java.nio.charset.StandardCharsets;
import java.time.Duration;
import java.util.Base64;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.ScheduledThreadPoolExecutor;
import java.util.concurrent.ThreadLocalRandom;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.TimeoutException;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.BiConsumer;
import java.util.function.Consumer;
import java.util.function.Function;
import java.util.stream.Collectors;
import java.util.zip.GZIPInputStream;

/** 按顺序尝试各节点，并记住最近成功的一个。 */
final class Transport {
    static final String API = "/api/v1";
    static final String INSTANCES = API + "/instances";
    static final String HEARTBEAT = INSTANCES + "/heartbeat";
    static final String CONNECTION = INSTANCES + "/connection";
    static final Gson JSON = new Gson();

    // 服务端每隔几秒发送一次 ping，超过这个时间没有任何数据说明连接已经失效。
    private static final Duration STREAM_TIMEOUT = Duration.ofSeconds(18);
    private static final Set<Integer> OUTAGE = Set.of(502, 503, 504);
    // 节点可以用内存中 1 秒内核对过的内容响应这些读取。刚写入或收到通知后，其他节点可能还没有发现这次变更，
    // 这段时间内要求当前内容，否则可能读到旧内容后不再收到通知。
    private static final Set<String> RECENT = Set.of(API + "/configs", API + "/services/instances");
    private static final long SETTLE = TimeUnit.SECONDS.toNanos(2);
    private static final ScheduledExecutorService WATCHDOG = watchdog();

    final List<String> nodes;
    private final String authorization;
    private final Duration timeout;
    private final HttpClient http;
    private final AtomicInteger preferred = new AtomicInteger();
    private volatile long changed = System.nanoTime() - SETTLE;

    Transport(List<String> nodes, String username, String password, Duration timeout) {
        this.nodes = nodes.stream().map(Transport::root).distinct().toList();
        if (this.nodes.isEmpty()) throw new IllegalArgumentException("至少需要一个节点地址。");
        this.authorization = authorization(username, password);
        this.timeout = timeout;
        // 不跟随重定向，避免把密码带到其他地址。
        var builder = HttpClient.newBuilder().version(HttpClient.Version.HTTP_1_1).connectTimeout(timeout)
            .followRedirects(HttpClient.Redirect.NEVER);
        // 默认每个请求要在几个线程之间交接，耗时和处理器占用明显增加。收发都不阻塞，可以直接在网络线程完成。
        // TLS 握手要核对证书，可能较慢，仍然使用默认的线程池。
        if (this.nodes.stream().noneMatch(node -> node.startsWith("https:"))) builder.executor(Runnable::run);
        this.http = builder.build();
    }

    private static String authorization(String username, String password) {
        var hasUsername = username != null && !username.isEmpty();
        if (hasUsername != (password != null && !password.isEmpty())) throw new IllegalArgumentException("账号和密码须同时提供。");
        return hasUsername ? "Basic " + Base64.getEncoder().encodeToString((username + ":" + password).getBytes(StandardCharsets.UTF_8)) : null;
    }

    /** 响应正文和服务端副本的时间，取自数据库时 capturedAt 为 null。 */
    record Reply(JsonObject body, Long capturedAt) {
    }

    /** 节点请客户端改连其他节点，应在 within 毫秒内重新连接。 */
    static final class Moved extends RuntimeException {
        private static final long serialVersionUID = 1L;
        final long within;

        Moved(long within) {
            super("节点请客户端改连其他节点。", null, false, false);
            this.within = within;
        }
    }

    /** 离开 used 节点。随机选择另一个，避免全部集中到列表中的下一个。同一客户端的其他连接已经换过时跟随它。 */
    private void leave(int used) {
        if (nodes.size() == 1) return;
        preferred.compareAndSet(used, (used + ThreadLocalRandom.current().nextInt(1, nodes.size())) % nodes.size());
    }

    void preferNext() {
        preferred.updateAndGet(index -> (index + 1) % nodes.size());
    }

    Reply request(String method, String path, Map<String, ?> query, Object body) {
        try {
            return open(method, path, query, body, timeout, HttpResponse.BodyHandlers.ofByteArray(), response -> {
                var text = new String(response.body(), StandardCharsets.UTF_8);
                var captured = response.headers().firstValue("X-Orbit-Captured-At").map(Long::valueOf).orElse(null);
                return new Reply(text.isEmpty() ? new JsonObject() : JSON.fromJson(text, JsonObject.class), captured);
            });
        } finally {
            // 结果不明的写入也可能已经生效。
            if (!method.equals("GET") && !path.equals(HEARTBEAT)) changed = System.nanoTime();
        }
    }

    /**
     * 逐个处理事件，包括 ping。只会以异常结束，连接断开时为可以重试的错误。
     *
     * @param opened 接收已建立的连接，关闭它可以立即停止订阅
     */
    void events(String path, Map<String, ?> query, Consumer<AutoCloseable> opened, BiConsumer<String, JsonObject> receive) {
        var response = open("GET", path, query, null, STREAM_TIMEOUT, HttpResponse.BodyHandlers.ofInputStream(), value -> value);
        var used = preferred.get();
        opened.accept(response.body());
        var idle = expire(response.body(), STREAM_TIMEOUT);
        try (var reader = new BufferedReader(new InputStreamReader(unpacked(response), StandardCharsets.UTF_8))) {
            var name = "";
            var data = new StringBuilder();
            var move = -1L;
            for (String line; (line = reader.readLine()) != null; ) {
                if (line.startsWith("event:")) name = line.substring(6).trim();
                else if (line.startsWith("data:")) data.append(data.isEmpty() ? "" : "\n").append(line.substring(5));
                else if (line.matches("retry: ?\\d{1,9}")) move = Long.parseLong(line.substring(6).trim());
                else if (line.isEmpty() && !data.isEmpty()) {
                    if (name.equals("denied")) throw new OrbitException(403, "permission_denied", "订阅授权已失效。", null);
                    // 处理通知的时间不计入网络超时。
                    idle.cancel(false);
                    if (!name.equals("ping")) changed = System.nanoTime();
                    receive.accept(name, JSON.fromJson(data.toString(), JsonObject.class));
                    if (move >= 0) {
                        leave(used);
                        throw new Moved(move);
                    }
                    idle = expire(response.body(), STREAM_TIMEOUT);
                    name = "";
                    data.setLength(0);
                }
            }
            throw new OrbitException(0, null, "订阅连接已断开。", null);
        } catch (IOException | JsonParseException error) {
            throw new OrbitException(0, null, "订阅连接已断开。", error);
        } finally {
            idle.cancel(false);
        }
    }

    private static InputStream unpacked(HttpResponse<InputStream> response) throws IOException {
        if (!response.headers().firstValue("Content-Encoding").orElse("").equalsIgnoreCase("gzip")) return response.body();
        return new GZIPInputStream(response.body(), 8192) {
            // 默认实现总是返回 1，InputStreamReader 会因此一直等到缓冲区写满，不能及时交出事件。
            @Override
            public int available() {
                return 0;
            }
        };
    }

    /** @param limit 每个节点从发送请求到取得结果的时间，订阅只计算到响应头 */
    private <B, T> T open(String method, String path, Map<String, ?> query, Object body, Duration limit,
                          HttpResponse.BodyHandler<B> handler, Function<HttpResponse<B>, T> reader) {
        var target = path + (query == null ? "" : "?" + encode(query));
        // 只重发读取和续约。其他写入可能已经生效，由调用方核对后再决定。
        var repeat = method.equals("GET") || path.equals(HEARTBEAT);
        var start = preferred.get();
        OrbitException failure = null;
        for (var attempt = 0; attempt < nodes.size(); attempt++) {
            var index = (start + attempt) % nodes.size();
            var request = HttpRequest.newBuilder(URI.create(nodes.get(index) + target));
            if (authorization != null) request.header("Authorization", authorization);
            if (path.endsWith("/stream")) request.header("Accept-Encoding", "gzip");
            if (method.equals("GET") && RECENT.contains(path) && System.nanoTime() - changed >= SETTLE) request.header("Cache-Control", "max-age=1");
            if (body == null) request.method(method, HttpRequest.BodyPublishers.noBody());
            else request.header("Content-Type", "application/json").method(method, HttpRequest.BodyPublishers.ofString(JSON.toJson(body)));
            try {
                var response = exchange(request.build(), limit, handler);
                if (response.statusCode() / 100 != 2) throw problem(response.statusCode(), response.body());
                var result = reader.apply(response);
                preferred.set(index);
                return result;
            } catch (OrbitException error) {
                // 被限流的请求没有执行，写入也可以换一个节点。
                if (error.status() != 429 && (!repeat || !OUTAGE.contains(error.status()))) throw error;
                failure = error;
            } catch (IOException | TimeoutException | JsonParseException | NumberFormatException error) {
                // 代理可能用 200 返回登录页，内容不是 JSON 时同样换一个节点。
                failure = new OrbitException(0, null, "节点 " + nodes.get(index) + " 没有返回有效响应。", error);
                // 连接都没有建立时，写入一定没有生效，可以换一个节点。
                if (!repeat && !(error instanceof ConnectException)) throw failure;
            }
        }
        throw failure;
    }

    private <B> HttpResponse<B> exchange(HttpRequest request, Duration limit, HttpResponse.BodyHandler<B> handler)
        throws IOException, TimeoutException {
        var pending = http.sendAsync(request, handler);
        try {
            return pending.get(limit.toMillis(), TimeUnit.MILLISECONDS);
        } catch (ExecutionException error) {
            if (error.getCause() instanceof IOException cause) throw cause;
            throw new IOException(error.getCause());
        } catch (InterruptedException error) {
            Thread.currentThread().interrupt();
            throw new OrbitException(0, null, "请求已中断。", error);
        } finally {
            pending.cancel(true);
        }
    }

    private static OrbitException problem(int status, Object content) {
        JsonObject body = null;
        try {
            var bytes = content instanceof InputStream stream ? beginning(stream) : (byte[]) content;
            body = JSON.fromJson(new String(bytes, StandardCharsets.UTF_8), JsonObject.class);
        } catch (IOException | JsonParseException ignored) {
            // 代理可能返回纯文本，保留状态码即可。
        }
        var detail = text(body, "detail");
        return new OrbitException(status, text(body, "code"), detail == null ? "请求未完成。" : detail, null);
    }

    // 订阅被拒绝时读取原因，正文停滞时由定时任务关闭连接。
    private static byte[] beginning(InputStream stream) throws IOException {
        var idle = expire(stream, STREAM_TIMEOUT);
        try (stream) {
            return stream.readNBytes(65536);
        } finally {
            idle.cancel(false);
        }
    }

    private static String text(JsonObject body, String name) {
        return body != null && body.get(name) instanceof JsonPrimitive value ? value.getAsString() : null;
    }

    private static String root(String node) {
        var uri = URI.create(node);
        var path = uri.getPath();
        if (!("http".equals(uri.getScheme()) || "https".equals(uri.getScheme())) || uri.getHost() == null ||
            !(path == null || path.isEmpty() || path.equals("/")) || uri.getQuery() != null || uri.getUserInfo() != null)
            throw new IllegalArgumentException("节点地址须为 HTTP(S) 根地址：" + node);
        return uri.getScheme() + "://" + uri.getAuthority();
    }

    private static String encode(Map<String, ?> query) {
        return query.entrySet().stream().filter(pair -> pair.getValue() != null)
            .map(pair -> pair.getKey() + "=" + URLEncoder.encode(pair.getValue().toString(), StandardCharsets.UTF_8))
            .collect(Collectors.joining("&"));
    }

    private static ScheduledFuture<?> expire(InputStream stream, Duration limit) {
        return WATCHDOG.schedule(() -> {
            try {
                stream.close();
            } catch (IOException error) {
                throw new UncheckedIOException(error);
            }
        }, limit.toMillis(), TimeUnit.MILLISECONDS);
    }

    private static ScheduledExecutorService watchdog() {
        var executor = new ScheduledThreadPoolExecutor(1, work -> {
            var thread = new Thread(work, "orbit-timeout");
            thread.setDaemon(true);
            return thread;
        });
        executor.setRemoveOnCancelPolicy(true);
        return executor;
    }
}
