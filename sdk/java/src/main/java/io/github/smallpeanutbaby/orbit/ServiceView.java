package io.github.smallpeanutbaby.orbit;

import java.time.Duration;
import java.util.ArrayList;
import java.util.List;
import java.util.function.Consumer;

/** 把事件流转换为可以持续用于转发的实例列表。只在订阅线程中使用。 */
final class ServiceView {
    private final Consumer<List<Instance>> deliver;
    private final Duration grace;
    private List<Instance> shown;
    private List<Instance> live = List.of();
    private List<Instance> retained = List.of();
    private boolean lost;
    private long deadline;

    ServiceView(Consumer<List<Instance>> deliver, Duration grace) {
        this.deliver = deliver;
        this.grace = grace;
    }

    /** 已经有可以使用的列表。 */
    boolean known() {
        return shown != null;
    }

    /** 列表与注册中心一致，连接没有断开，也没有等待重新注册的实例。 */
    boolean settled() {
        return !lost && retained.isEmpty();
    }

    /** 启动时使用快照中的列表，效果与断线前收到过它相同。 */
    void restore(List<Instance> items) {
        shown = items;
        deliver.accept(items);
    }

    void lose() {
        lost = shown != null;
    }

    void receive(List<Instance> items) {
        if (lost) {
            // 注册中心停机期间无法续约，恢复后的第一份列表会缺少仍在运行、尚未重新注册的实例。
            lost = false;
            retained = shown;
            deadline = System.nanoTime() + grace.toNanos();
        }
        live = items;
        retained = retained.stream().filter(old -> items.stream().noneMatch(old::sameAddress)).toList();
        settle();
    }

    /** 宽限期内没有重新出现的实例确实已经下线。每次收到事件时检查，包括 ping。 */
    void settle() {
        if (!retained.isEmpty() && System.nanoTime() - deadline >= 0) retained = List.of();
        var current = new ArrayList<>(live);
        current.addAll(retained);
        if (current.equals(shown)) return;
        shown = List.copyOf(current);
        deliver.accept(shown);
    }
}
