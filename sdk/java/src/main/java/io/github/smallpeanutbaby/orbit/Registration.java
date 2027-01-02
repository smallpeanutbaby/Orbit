package io.github.smallpeanutbaby.orbit;

import java.time.Duration;
import java.util.HashMap;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ThreadLocalRandom;
import java.util.function.BooleanSupplier;
import java.util.function.Consumer;

/** 已注册的实例，在后台续约。用 try-with-resources 或 {@link #close()} 保证退出时注销。 */
public final class Registration implements AutoCloseable {
    private static final System.Logger LOG = System.getLogger(Registration.class.getName());
    private static final String OWNER = "orbit.registration";
    // 服务端默认在断开 2 秒后移除实例，首次重连必须在此之前完成。
    private static final long FIRST_DELAY = 500;
    private static final long MAX_DELAY = 10_000;
    // 服务端版本较旧时不必频繁尝试，升级后会自动连上。
    private static final long UNSUPPORTED_DELAY = 30_000;

    private final Transport transport;
    private final Map<String, Object> address;
    private final Map<String, Object> payload;
    private final Consumer<Exception> onError;
    private final Thread thread;
    private volatile Instance instance;
    private volatile Exception error;
    private volatile boolean connected;
    private boolean closed;
    // 提前结束心跳的等待。
    private boolean woken;
    // 代次已经改变，要重新连接。
    private boolean outdated;
    private AutoCloseable connection;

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
        if (!options.removeOnDisconnect()) return;
        var link = new Thread(this::link, "orbit-connection");
        link.setDaemon(true);
        link.start();
    }

    /** 设置 removeOnDisconnect 后，代表实例的连接目前是否正常。没有连接时实例按租约过期。 */
    public boolean connected() {
        return connected;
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
        while (waitForBeat(delay)) {
            try {
                delay = renew();
                retry = 250;
                longest = Math.min(5000, Math.max(1000, delay));
            } catch (RuntimeException failure) {
                if (!(failure instanceof OrbitException problem && problem.retryable())) {
                    error = failure;
                    if (onError != null) onError.accept(failure);
                    else LOG.log(System.Logger.Level.ERROR, "Orbit 实例续约已停止", failure);
                    relink();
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
                try {
                    register();
                } catch (OrbitException conflict) {
                    if (conflict.status() != 409 || !stillOwned()) throw conflict;
                    return 500;
                }
                relink();
                return 100;
            }
            if (failure.status() == 409 && refresh()) return 50;
            throw failure;
        }
    }

    // 保持一条代表实例的连接，让注册中心尽快发现进程退出。连接断开只是提示，续约是否继续仍由心跳决定。
    private void link() {
        long delay = FIRST_DELAY;
        var warned = false;
        while (!stopped()) {
            synchronized (this) {
                outdated = false;
            }
            var query = new HashMap<>(address);
            query.put("registration", instance.metadata().get(OWNER));
            long pause;
            var planned = false;
            try {
                transport.events(Transport.CONNECTION, query, this::connect, (name, data) -> connected = true);
                pause = 0;
            } catch (Transport.Moved moved) {
                planned = true;
                pause = ThreadLocalRandom.current().nextLong(Math.min(MAX_DELAY, moved.within) + 1);
            } catch (RuntimeException failure) {
                if (connected) {
                    delay = FIRST_DELAY;
                    warned = false;
                    pause = ThreadLocalRandom.current().nextLong(FIRST_DELAY);
                } else {
                    // 权限错误和地址冲突由心跳报告，这里只需隔一段时间再试。
                    transport.preferNext();
                    var unsupported = failure instanceof OrbitException problem && problem.status() == 404
                        && !"instance_not_found".equals(problem.code());
                    pause = unsupported ? UNSUPPORTED_DELAY : ThreadLocalRandom.current().nextLong(delay);
                    delay = Math.min(MAX_DELAY, delay * 2);
                    if (unsupported && !warned)
                        LOG.log(System.Logger.Level.WARNING, "服务端版本较旧，不支持连接断开后立即移除实例，进程崩溃后仍按租约过期。");
                    warned |= unsupported;
                }
            }
            connected = false;
            // 连接一时建立不起来时，先续约一次表明进程仍在运行。
            if (waitToConnect(pause) && !planned) wake();
        }
    }

    private boolean stopped() {
        synchronized (this) {
            return closed || error != null;
        }
    }

    private synchronized void connect(AutoCloseable opened) {
        connection = opened;
        if (closed || outdated || error != null) disconnect();
    }

    /** 重新注册后代次已经改变，之前的连接不再有效。停止续约时同样断开连接。 */
    private synchronized void relink() {
        outdated = true;
        notifyAll();
        disconnect();
    }

    private void disconnect() {
        try {
            if (connection != null) connection.close();
        } catch (Exception ignored) {
            // 连接本来就要断开。
        }
        connection = null;
    }

    private synchronized void wake() {
        woken = true;
        notifyAll();
    }

    /** 返回 false 表示应立即重新连接或者已经停止。 */
    private synchronized boolean waitToConnect(long millis) {
        return pause(millis, () -> outdated) && !outdated;
    }

    private synchronized boolean waitForBeat(long millis) {
        var running = pause(millis, () -> woken);
        woken = false;
        return running;
    }

    /** 收到 404 之后又因地址已占用而不能注册，多半是回答 404 的节点登记落后。仍是自己的注册时继续续约。 */
    private boolean stillOwned() {
        try {
            var latest = read();
            if (!instance.metadata().get(OWNER).equals(latest.metadata().get(OWNER))) return false;
            instance = latest;
        } catch (OrbitException failure) {
            if (failure.status() != 404) throw failure;
        }
        return true;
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
            disconnect();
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

    private boolean pause(long millis) {
        return pause(millis, () -> false);
    }

    /** 等待指定时间，提前满足条件时立即返回。已经关闭时返回 false。 */
    private synchronized boolean pause(long millis, BooleanSupplier ready) {
        var deadline = System.nanoTime() + millis * 1_000_000;
        try {
            for (long left; !closed && !ready.getAsBoolean() && (left = (deadline - System.nanoTime()) / 1_000_000) > 0; ) wait(left);
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
            return false;
        }
        return !closed;
    }
}
