package io.github.smallpeanutbaby.orbit;

import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.BiConsumer;
import java.util.function.Function;

/**
 * 一个订阅的出口。文件中有内容时通知文件中的内容，同时记住 Orbit 的最新内容，关闭开关后立即恢复。
 * 按模式订阅时各个名称互不影响。没有设置应急文件时直接通知。
 */
final class Gate<T> {
    private final Overrides overrides;
    private final Subscription subscription;
    private final Function<OverrideContent, Map<String, T>> find;
    private final BiConsumer<String, T> deliver;
    private final T gone;

    private OverrideContent content = OverrideContent.NONE;
    private Map<String, T> local = Map.of();
    private final Map<String, T> live = new HashMap<>();
    // Orbit 中存在的名称，只用于按模式订阅，收到列表之前为 null。
    private Set<String> names;
    // 已经从文件中移除，还没有收到 Orbit 的内容，此前继续使用文件中的内容。
    private final Set<String> waiting = new HashSet<>();

    /**
     * 建立出口。
     *
     * @param gone 表示内容不存在的值
     */
    Gate(Overrides overrides, Subscription subscription, Function<OverrideContent, Map<String, T>> find, BiConsumer<String, T> deliver, T gone) {
        this.overrides = overrides;
        this.subscription = subscription;
        this.find = find;
        this.deliver = deliver;
        this.gone = gone;
    }

    boolean closed() {
        return subscription.closed();
    }

    void start() {
        if (overrides == null) return;
        refresh(overrides.current());
        overrides.watch(this);
    }

    synchronized void refresh(OverrideContent current) {
        if (current == content) return;
        content = current;
        var previous = local;
        local = find.apply(current);
        waiting.addAll(previous.keySet());
        waiting.removeAll(local.keySet());
        local.forEach((key, value) -> {
            if (!value.equals(previous.get(key))) deliver.accept(key, value);
        });
        settle();
    }

    /** Orbit 中的内容有变化。 */
    void live(String key, T value) {
        if (overrides == null) {
            deliver.accept(key, value);
            return;
        }
        synchronized (this) {
            live.put(key, value);
            if (names != null) {
                if (value.equals(gone)) {
                    names.remove(key);
                    live.remove(key);
                } else {
                    names.add(key);
                }
            }
            if (local.containsKey(key)) return;
            waiting.remove(key);
            deliver.accept(key, value);
        }
    }

    /** 收到了 Orbit 中全部的名称。 */
    void synced(Set<String> current) {
        if (overrides == null) return;
        synchronized (this) {
            names = new HashSet<>(current);
            settle();
        }
    }

    private void settle() {
        for (var key : List.copyOf(waiting)) {
            if (!live.containsKey(key) && (names == null || names.contains(key))) continue;
            waiting.remove(key);
            deliver.accept(key, live.getOrDefault(key, gone));
        }
    }
}
