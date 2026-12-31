package io.github.smallpeanutbaby.orbit;

import java.time.Duration;
import java.util.List;

/** 要查询或监听的服务。各方法返回新对象，原对象不变。 */
public record ServiceQuery(String service, List<String> zones, boolean availableOnly, Duration reconnectGrace) {

    public ServiceQuery {
        zones = List.copyOf(zones);
    }

    /** 不限可用区，只返回可以接收流量的实例。保护阈值生效时也会包含不健康的实例。 */
    public static ServiceQuery of(String service) {
        return new ServiceQuery(service, List.of(), true, Duration.ofSeconds(10));
    }

    /** 只返回这些可用区中的实例。 */
    public ServiceQuery withZones(String... value) {
        return new ServiceQuery(service, List.of(value), availableOnly, reconnectGrace);
    }

    /** 为 false 时也返回停用、权重为零和不健康的实例。 */
    public ServiceQuery withAvailableOnly(boolean value) {
        return new ServiceQuery(service, zones, value, reconnectGrace);
    }

    /** 只用于监听。重新连接后，原有实例在此时间内没有重新出现才移除，默认 10 秒。 */
    public ServiceQuery withReconnectGrace(Duration value) {
        return new ServiceQuery(service, zones, availableOnly, value);
    }
}
