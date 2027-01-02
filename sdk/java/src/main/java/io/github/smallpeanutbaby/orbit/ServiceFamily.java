package io.github.smallpeanutbaby.orbit;

import java.time.Duration;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.BiConsumer;

/** 按模式订阅的全部服务，每个服务各有一份列表。只在订阅线程中使用。 */
final class ServiceFamily {
    private final BiConsumer<String, List<Instance>> deliver;
    private final Duration grace;
    private final boolean protect;
    private final Map<String, ServiceView> views = new HashMap<>();
    private Set<String> names = Set.of();

    ServiceFamily(BiConsumer<String, List<Instance>> deliver, Duration grace, boolean protect) {
        this.deliver = deliver;
        this.grace = grace;
        this.protect = protect;
    }

    void receive(String service, List<Instance> live) {
        views.computeIfAbsent(service, name -> new ServiceView(items -> deliver.accept(name, items), grace, protect)).receive(live);
    }

    /** 名称列表之外的服务已经没有实例。刚重新连接时，它们可能只是尚未重新注册。 */
    void keep(Set<String> current) {
        names = current;
        views.forEach((service, view) -> {
            if (!names.contains(service)) view.receive(List.of());
        });
        settle();
    }

    void settle() {
        views.values().forEach(ServiceView::settle);
        views.entrySet().removeIf(item -> item.getValue().settled() && !names.contains(item.getKey()));
    }

    void lose() {
        views.values().forEach(ServiceView::lose);
    }
}
