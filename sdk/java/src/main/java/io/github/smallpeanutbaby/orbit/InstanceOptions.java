package io.github.smallpeanutbaby.orbit;

import java.time.Duration;
import java.util.Map;
import java.util.function.Consumer;

/**
 * 要注册的实例。各方法返回新对象，原对象不变。
 *
 * @param removeOnDisconnect 多保持一条连接，进程崩溃后不必等到租约过期就移除实例
 */
public record InstanceOptions(String service, String ip, int port, String zone, double weight, Map<String, String> metadata,
                              Duration takeoverTimeout, Consumer<Exception> onError, boolean removeOnDisconnect) {

    public InstanceOptions {
        metadata = Map.copyOf(metadata);
    }

    /** 没有断线移除设置的版本使用的构造方法，此设置为关闭。 */
    public InstanceOptions(String service, String ip, int port, String zone, double weight, Map<String, String> metadata,
                           Duration takeoverTimeout, Consumer<Exception> onError) {
        this(service, ip, port, zone, weight, metadata, takeoverTimeout, onError, false);
    }

    /** 可用区为 DEFAULT，权重为 1，最多等待旧租约 60 秒。 */
    public static InstanceOptions of(String service, String ip, int port) {
        return new InstanceOptions(service, ip, port, "DEFAULT", 1, Map.of(), Duration.ofSeconds(60), null, false);
    }

    public InstanceOptions withZone(String value) {
        return new InstanceOptions(service, ip, port, value, weight, metadata, takeoverTimeout, onError, removeOnDisconnect);
    }

    public InstanceOptions withWeight(double value) {
        return new InstanceOptions(service, ip, port, zone, value, metadata, takeoverTimeout, onError, removeOnDisconnect);
    }

    public InstanceOptions withMetadata(Map<String, String> value) {
        return new InstanceOptions(service, ip, port, zone, weight, value, takeoverTimeout, onError, removeOnDisconnect);
    }

    /** 进程崩溃后马上重启时，等待旧租约过期的最长时间。零表示不等待。 */
    public InstanceOptions withTakeoverTimeout(Duration value) {
        return new InstanceOptions(service, ip, port, zone, weight, metadata, value, onError, removeOnDisconnect);
    }

    /** 地址被其他进程占用、权限失效等原因使续约停止时调用。省略时写入日志。 */
    public InstanceOptions withOnError(Consumer<Exception> value) {
        return new InstanceOptions(service, ip, port, zone, weight, metadata, takeoverTimeout, value, removeOnDisconnect);
    }

    /**
     * 多保持一条连接，进程崩溃后注册中心在几秒内移除实例，不必等到租约过期。默认关闭，需要服务端 0.0.7 或更高版本。
     * 机器断电或网络中断时没有断开信号，仍按租约过期。
     */
    public InstanceOptions withRemoveOnDisconnect(boolean value) {
        return new InstanceOptions(service, ip, port, zone, weight, metadata, takeoverTimeout, onError, value);
    }
}
