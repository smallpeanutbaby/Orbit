package io.github.smallpeanutbaby.orbit;

import com.google.gson.JsonObject;
import java.util.Map;
import java.util.concurrent.ThreadLocalRandom;
import java.util.function.BiConsumer;
import java.util.function.Consumer;

/** 一个后台订阅。断线后自动重连，期间保持最后收到的内容不变。 */
public final class Subscription implements AutoCloseable {
    private static final System.Logger LOG = System.getLogger(Subscription.class.getName());

    // 节点重启时所有订阅者同时断开，首次重连就要在较长的范围内错开，避免同时取回完整列表。
    private static final long FIRST_DELAY = 2000;
    private static final long MAX_DELAY = 10_000;

    private final Consumer<Exception> onError;
    private Thread thread;
    private AutoCloseable connection;
    private volatile boolean closed;
    private volatile Exception error;

    Subscription(Consumer<Exception> onError) {
        this.onError = onError;
    }

    /** 使订阅结束的错误，例如权限失效。订阅仍在进行或正常关闭时为 null。 */
    public Exception error() {
        return error;
    }

    boolean closed() {
        return closed;
    }

    /** 停止订阅并断开连接，之后不再开始新的回调。 */
    @Override
    public void close() {
        synchronized (this) {
            closed = true;
            notifyAll();
            disconnect();
        }
    }

    /**
     * 在后台线程中运行。
     *
     * @param prepare 首次连接前执行
     * @param ended   订阅因错误结束时执行
     */
    void start(Transport transport, String path, Map<String, ?> query, BiConsumer<String, JsonObject> receive, Runnable disconnected,
               Runnable prepare, Consumer<Exception> ended) {
        thread = new Thread(() -> {
            prepare.run();
            run(transport, path, query, receive, disconnected);
            if (error != null) {
                ended.accept(error);
                report(error);
            }
        }, "orbit-watch");
        thread.setDaemon(true);
        thread.start();
    }

    /** 回调中的异常只影响这一次通知，订阅继续。 */
    <T> void deliver(Consumer<T> handler, T value) {
        if (closed) return;
        try {
            handler.accept(value);
        } catch (RuntimeException failure) {
            report(failure);
        }
    }

    private void report(Exception failure) {
        if (onError != null) onError.accept(failure);
        else LOG.log(System.Logger.Level.ERROR, "Orbit 订阅出错", failure);
    }

    private void run(Transport transport, String path, Map<String, ?> query, BiConsumer<String, JsonObject> receive, Runnable disconnected) {
        var delay = new long[] {FIRST_DELAY};
        while (!closed) {
            try {
                transport.events(path, query, this::connect, (name, data) -> {
                    delay[0] = FIRST_DELAY;
                    if (!closed) receive.accept(name, data);
                });
            } catch (Transport.Moved moved) {
                if (closed) return;
                disconnected.run();
                pause(1 + ThreadLocalRandom.current().nextLong(Math.min(MAX_DELAY, moved.within) + 1));
                continue;
            } catch (RuntimeException failure) {
                if (closed) return;
                if (!(failure instanceof OrbitException problem && problem.retryable())) {
                    error = failure;
                    closed = true;
                    return;
                }
                transport.preferNext();
                disconnected.run();
            }
            pause(ThreadLocalRandom.current().nextLong(100, delay[0]));
            delay[0] = Math.min(MAX_DELAY, delay[0] * 2);
        }
    }

    private synchronized void connect(AutoCloseable opened) {
        connection = opened;
        if (closed) disconnect();
    }

    private void disconnect() {
        try {
            if (connection != null) connection.close();
        } catch (Exception ignored) {
            // 连接本来就要断开。
        }
    }

    private synchronized void pause(long millis) {
        try {
            if (!closed) wait(millis);
        } catch (InterruptedException interrupted) {
            closed = true;
        }
    }
}
