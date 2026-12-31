package io.github.smallpeanutbaby.orbit;

import java.util.List;
import java.util.Map;
import java.util.Optional;
import java.util.concurrent.ThreadLocalRandom;

/** 一个服务实例。 */
public record Instance(String namespace, String group, String service, String zone, String ip, int port,
                       double weight, boolean enabled, boolean healthy, boolean ephemeral,
                       Map<String, String> metadata, String stateTag) {

    /** 可以直接用于拼接 URL 的地址，IPv6 带方括号。 */
    public String address() {
        return (ip.contains(":") ? "[" + ip + "]" : ip) + ":" + port;
    }

    /** 按权重随机选择一个实例，没有可选的实例时返回空。 */
    public static Optional<Instance> pick(List<Instance> instances) {
        var usable = instances.stream().filter(item -> item.enabled && item.weight > 0).toList();
        if (usable.isEmpty()) return Optional.empty();
        var point = ThreadLocalRandom.current().nextDouble() * usable.stream().mapToDouble(Instance::weight).sum();
        for (var item : usable) if ((point -= item.weight) < 0) return Optional.of(item);
        return Optional.of(usable.get(usable.size() - 1));
    }

    boolean sameAddress(Instance other) {
        return port == other.port && ip.equals(other.ip) && zone.equals(other.zone);
    }
}
