package io.github.smallpeanutbaby.orbit;

import java.time.Duration;
import java.util.Map;
import java.util.function.Consumer;

/** 要注册的实例。各方法返回新对象，原对象不变。 */
public record InstanceOptions(String service, String ip, int port, String zone, double weight,
                              Map<String, String> metadata, Duration takeoverTimeout, Consumer<Exception> onError) {

    public InstanceOptions {
        metadata = Map.copyOf(metadata);
    }

    /** 可用区为 DEFAULT，权重为 1，最多等待旧租约 60 秒。 */
    public static InstanceOptions of(String service, String ip, int port) {
        return new InstanceOptions(service, ip, port, "DEFAULT", 1, Map.of(), Duration.ofSeconds(60), null);
    }

    public InstanceOptions withZone(String value) {
        return new InstanceOptions(service, ip, port, value, weight, metadata, takeoverTimeout, onError);
    }

    public InstanceOptions withWeight(double value) {
        return new InstanceOptions(service, ip, port, zone, value, metadata, takeoverTimeout, onError);
    }

    public InstanceOptions withMetadata(Map<String, String> value) {
        return new InstanceOptions(service, ip, port, zone, weight, value, takeoverTimeout, onError);
    }

    /** 进程崩溃后马上重启时，等待旧租约过期的最长时间。零表示不等待。 */
    public InstanceOptions withTakeoverTimeout(Duration value) {
        return new InstanceOptions(service, ip, port, zone, weight, metadata, value, onError);
    }

    /** 地址被其他进程占用、权限失效等原因使续约停止时调用。省略时写入日志。 */
    public InstanceOptions withOnError(Consumer<Exception> value) {
        return new InstanceOptions(service, ip, port, zone, weight, metadata, takeoverTimeout, value);
    }
}
