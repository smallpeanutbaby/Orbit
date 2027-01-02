package io.github.smallpeanutbaby.orbit;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.NoSuchFileException;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;

/** 读取应急文件，最多每秒检查一次。文件不存在表示没有开启，之后出现时自动读取。 */
final class Overrides {
    private static final System.Logger LOG = System.getLogger(Overrides.class.getName());
    private static final long INTERVAL = 1000;
    private static final int MAX_SIZE = 16 * 1024 * 1024;

    // data 为 null 表示文件不存在或无法读取。
    private record Reading(byte[] data) {
        boolean same(byte[] other) {
            return Arrays.equals(data, other);
        }
    }

    private final Path path;
    private final List<Gate<?>> gates = new ArrayList<>();
    private volatile OverrideContent content = OverrideContent.NONE;
    private Reading accepted;
    // 文件可能正在写入，连续两次读到相同的内容才认定它确实无效或已经删除。
    private Reading suspect;
    private Reading rejected;
    private long checked = System.nanoTime();
    private boolean watching;

    Overrides(Path path) throws IOException {
        this.path = path.toAbsolutePath();
        accepted = new Reading(load());
        if (accepted.data != null) content = OverrideContent.parse(accepted.data);
        if (content.active) report();
    }

    synchronized OverrideContent current() {
        if (System.nanoTime() - checked >= INTERVAL * 1_000_000) {
            checked = System.nanoTime();
            check();
        }
        return content;
    }

    private byte[] load() throws IOException {
        try (var input = Files.newInputStream(path)) {
            var data = input.readNBytes(MAX_SIZE + 1);
            OverrideContent.require(data.length <= MAX_SIZE, "大小", "不能超过 16 MiB");
            return data;
        } catch (NoSuchFileException missing) {
            return null;
        }
    }

    private void check() {
        byte[] data = null;
        var next = OverrideContent.NONE;
        Exception problem = null;
        try {
            data = load();
            if (accepted.same(data)) {
                suspect = null;
                rejected = null;
                return;
            }
            if (data != null) next = OverrideContent.parse(data);
        } catch (IOException | IllegalArgumentException failure) {
            problem = failure;
        }
        if (data == null || problem != null) {
            var settled = suspect != null && suspect.same(data);
            suspect = new Reading(data);
            if (!settled) return;
        }
        if (problem != null) {
            // 同样的错误只报告一次。
            if (rejected == null || !rejected.same(data))
                LOG.log(System.Logger.Level.ERROR, "本地应急文件 {0} 无法使用，保持原来的状态。{1}", path, problem.getMessage());
            rejected = new Reading(data);
            return;
        }
        var previous = content;
        content = next;
        accepted = new Reading(data);
        suspect = null;
        rejected = null;
        if (previous.active || next.active) report();
    }

    private void report() {
        if (content.active)
            LOG.log(System.Logger.Level.WARNING, "正在使用本地应急文件 {0}，包含 {1} 个服务和 {2} 个配置", path, content.services.size(), content.configs.size());
        else LOG.log(System.Logger.Level.WARNING, "本地应急文件已经关闭，恢复使用 Orbit 中的内容");
    }

    /** 文件变化后通知各个订阅。没有订阅时不保留线程。 */
    void watch(Gate<?> gate) {
        synchronized (gates) {
            gates.add(gate);
            if (watching) return;
            watching = true;
        }
        var thread = new Thread(this::run, "orbit-override");
        thread.setDaemon(true);
        thread.start();
    }

    private void run() {
        while (true) {
            try {
                Thread.sleep(INTERVAL);
            } catch (InterruptedException ignored) {
                // 这个线程只由自己结束。
            }
            List<Gate<?>> active;
            synchronized (gates) {
                gates.removeIf(Gate::closed);
                watching = !gates.isEmpty();
                if (!watching) return;
                active = List.copyOf(gates);
            }
            var latest = current();
            for (var gate : active) gate.refresh(latest);
        }
    }
}
