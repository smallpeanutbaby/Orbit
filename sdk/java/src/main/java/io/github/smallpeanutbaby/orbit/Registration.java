package io.github.smallpeanutbaby.orbit;

import java.time.Duration;
import java.util.HashMap;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ThreadLocalRandom;
import java.util.function.Consumer;

/** 已注册的实例，在后台续约。用 try-with-resources 或 {@link #close()} 保证退出时注销。 */
public final class Registration implements AutoCloseable {
    private static final System.Logger LOG = System.getLogger(Registration.class.getName());
    private static final String OWNER = "orbit.registration";

    private final Transport transport;
    private final Map<String, Object> address;
    private final Map<String, Object> payload;
    private final Consumer<Exception> onError;
    private final Thread thread;
    private volatile Instance instance;
    private volatile Exception error;
    private boolean closed;

    Registration(Transport transport, Map<String, Object> scope, InstanceOptions options) {
        if (options.metadata().containsKey(OWNER)) throw new IllegalArgumentException(OWNER + " 是托管实例的保留字段。");
        this.transport = transport;
        this.onError = options.onError();
        address = new HashMap<>(scope);
        address.putAll(Map.of("service", options.service(), "zone", options.zone(), "ip", options.ip(), "port", options.port()));
        // 服务端用保留键 orbit.registration 为每次注册分配代次，用来区分自己和之后占用同一地址的进程。
        var metadata = new HashMap<>(options.metadata());
        metadata.put(OWNER, UUID.randomUUID().toString().replace("-", ""));
        payload = new HashMap<>(address);
        payload.putAll(Map.of("weight", options.weight(), "ephemeral", true, "metadata", metadata));
        acquire(options.takeoverTimeout());
        thread = new Thread(this::run, "orbit-heartbeat");
        thread.setDaemon(true);
        thread.start();
    }

    /** 最近一次注册或核对时的实例。 */
    public Instance instance() {
        return instance;
    }

    /** 使续约停止的错误，例如地址已被其他进程占用或权限失效。仍在续约或正常关闭时为 null。 */
    public Exception error() {
        return error;
    }

    private void acquire(Duration takeover) {
        var deadline = System.nanoTime() + takeover.toNanos();
        for (var failed = 1; ; ) {
            try {
                register();
                return;
            } catch (OrbitException failure) {
                // 单个节点可能断开了数据库，换一个节点再试。上次注册其实已经生效时会返回 409。
                if (failure.retryable()) {
                    transport.preferNext();
                    if (failed++ >= transport.nodes.size()) throw failure;
                    continue;
                }
                // 上次进程崩溃时留下的租约到期后才能重新注册。持久实例不会过期，不必等待。
                if (!"instance_exists".equals(failure.code()) || !waitVacant(deadline)) throw failure;
            }
        }
    }

    private void register() {
        instance = OrbitClient.instance(transport.request("POST", Transport.INSTANCES, null, payload).body());
    }

    private Instance read() {
        return OrbitClient.instance(transport.request("GET", Transport.INSTANCES, address, null).body());
    }

    private boolean waitVacant(long deadline) {
        for (long left; (left = (deadline - System.nanoTime()) / 1_000_000) > 0; ) {
            if (!pause(Math.min(1000, Math.max(50, left)))) return false;
            try {
                if (!read().ephemeral()) return false;
            } catch (OrbitException failure) {
                if (failure.status() == 404) return true;
                if (!failure.retryable()) throw failure;
                transport.preferNext();
            }
        }
        return false;
    }

    private void run() {
        long delay = 0;
        long retry = 250;
        // 租约较短时，恢复后也要赶在失联之前续约，因此重试间隔不超过正常的续约间隔。
        long longest = 5000;
        while (pause(delay)) {
            try {
                delay = renew();
                retry = 250;
                longest = Math.min(5000, Math.max(1000, delay));
            } catch (RuntimeException failure) {
                if (!(failure instanceof OrbitException problem && problem.retryable())) {
                    error = failure;
                    if (onError != null) onError.accept(failure);
                    else LOG.log(System.Logger.Level.ERROR, "Orbit 实例续约已停止", failure);
                    return;
                }
                transport.preferNext();
                delay = retry / 2 + ThreadLocalRandom.current().nextLong(retry / 2);
                retry = Math.min(longest, retry * 2);
            }
        }
    }

    private long renew() {
        var body = new HashMap<>(address);
        body.put("expectedState", instance.stateTag());
        try {
            return transport.request("POST", Transport.HEARTBEAT, null, body).body().get("intervalMs").getAsLong();
        } catch (OrbitException failure) {
            if (failure.status() == 404) {
                // 租约确实不存在时才重新注册。地址已被其他进程占用时返回 409，续约随之停止。
                register();
                return 100;
            }
            if (failure.status() == 409 && refresh()) return 50;
            throw failure;
        }
    }

    /** 设置被管理员修改后换用新的状态标记。代次不同说明地址已被其他进程占用。 */
    private boolean refresh() {
        var latest = read();
        if (!instance.metadata().get(OWNER).equals(latest.metadata().get(OWNER)) || latest.stateTag().equals(instance.stateTag()))
            return false;
        instance = latest;
        return true;
    }

    /** 按最近的状态标记注销，设置刚被修改时返回 false。 */
    private boolean remove() {
        var query = new HashMap<>(address);
        query.put("expectedState", instance.stateTag());
        try {
            transport.request("DELETE", Transport.INSTANCES, query, null);
            return true;
        } catch (OrbitException failure) {
            if (failure.status() != 409) throw failure;
            return false;
        }
    }

    /** 停止续约并注销。实例已被其他进程占用时不会误删。注销失败时，实例在租约到期后自动移除。 */
    @Override
    public void close() {
        synchronized (this) {
            if (closed) return;
            closed = true;
            notifyAll();
        }
        try {
            thread.join();
            if (!remove() && refresh()) remove();
        } catch (OrbitException failure) {
            // 404 表示实例已经过期或被移除。
            if (failure.status() != 404) throw failure;
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
        }
    }

    private synchronized boolean pause(long millis) {
        var deadline = System.nanoTime() + millis * 1_000_000;
        try {
            for (long left; !closed && (left = (deadline - System.nanoTime()) / 1_000_000) > 0; ) wait(left);
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
            return false;
        }
        return !closed;
    }
}
