package io.github.smallpeanutbaby.orbit;

import com.google.gson.JsonObject;
import com.google.gson.JsonParseException;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.FileSystems;
import java.nio.file.Files;
import java.nio.file.NoSuchFileException;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.nio.file.attribute.FileAttribute;
import java.nio.file.attribute.PosixFilePermissions;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.HexFormat;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;
import java.util.function.Supplier;
import javax.crypto.Cipher;
import javax.crypto.Mac;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/**
 * 加密的本地快照，Orbit 完全不可用时，应用重启后仍能使用最后读到的内容。
 * 每个查询保存为一个文件，文件名和内容都不能看出配置键、服务名和值。
 */
final class Snapshots {
    private static final System.Logger LOG = System.getLogger(Snapshots.class.getName());
    private static final Set<Integer> OUTAGE = Set.of(0, 429, 502, 503, 504);
    private static final Set<Integer> REVOKED = Set.of(401, 403, 404);
    // 内容没有变化时，每分钟最多更新一次快照的时间。
    private static final long REFRESH_NANOS = 60_000_000_000L;
    private static final int NONCE = 12;

    private final Path folder;
    private final byte[] key;
    private final List<String> owner;
    private final SecureRandom random = new SecureRandom();
    // 每个文件最后一次变更的序号、内容摘要和写入时间。
    private final Map<String, State> written = new HashMap<>();
    private long last;

    private record State(long ticket, byte[] digest, long at) {
    }

    Snapshots(Path folder, List<String> nodes, String username, String password) throws IOException {
        if (password == null || password.isEmpty()) throw new IllegalArgumentException("离线快照用账号的密码加密，请提供账号和密码。");
        this.folder = folder.toAbsolutePath();
        var posix = FileSystems.getDefault().supportedFileAttributeViews().contains("posix");
        Files.createDirectories(this.folder, posix
            ? new FileAttribute<?>[] {PosixFilePermissions.asFileAttribute(PosixFilePermissions.fromString("rwx------"))}
            : new FileAttribute<?>[0]);
        this.key = sign(password.getBytes(StandardCharsets.UTF_8), "orbit-snapshot");
        this.owner = new ArrayList<>(nodes.stream().sorted().toList());
        this.owner.add(username);
    }

    /** 执行一次读取并保存结果。连不上 Orbit 时返回快照及其时间，无权访问或已不存在时删除快照。 */
    Transport.Reply read(String kind, Map<String, ?> query, Supplier<Transport.Reply> fetch) {
        var ticket = ticket();
        Transport.Reply reply;
        try {
            reply = fetch.get();
        } catch (OrbitException failure) {
            dropIfRevoked(kind, query, failure);
            var saved = OUTAGE.contains(failure.status()) ? load(kind, query) : null;
            if (saved == null) throw failure;
            return saved;
        }
        // 服务端的副本可能比本地快照旧，不保存。
        if (reply.capturedAt() == null) save(kind, query, reply.body(), ticket);
        return reply;
    }

    /** 在读取之前取得，用于避免较慢的旧结果覆盖后来的内容。 */
    synchronized long ticket() {
        return ++last;
    }

    synchronized void save(String kind, Map<String, ?> query, JsonObject value, long ticket) {
        var name = name(kind, query);
        try {
            var digest = MessageDigest.getInstance("SHA-256").digest(value.toString().getBytes(StandardCharsets.UTF_8));
            var known = written.get(name);
            if (known != null && (known.ticket > ticket || Arrays.equals(known.digest, digest) && System.nanoTime() - known.at < REFRESH_NANOS)) return;
            var content = new JsonObject();
            content.addProperty("capturedAt", System.currentTimeMillis());
            content.add("value", value);
            replace(name, content.toString().getBytes(StandardCharsets.UTF_8));
            written.put(name, new State(ticket, digest, System.nanoTime()));
        } catch (IOException | GeneralSecurityException failure) {
            // 磁盘故障不影响已经成功的读取。
            LOG.log(System.Logger.Level.WARNING, "无法保存 Orbit 离线快照", failure);
        }
    }

    private void replace(String name, byte[] plain) throws IOException, GeneralSecurityException {
        var nonce = new byte[NONCE];
        random.nextBytes(nonce);
        var sealed = cipher(Cipher.ENCRYPT_MODE, nonce, name).doFinal(plain);
        // 临时文件只有当前用户可以读写。写完后整体替换，进程中断不会留下半份快照。
        var temporary = Files.createTempFile(folder, "", null);
        try {
            var data = Arrays.copyOf(nonce, NONCE + sealed.length);
            System.arraycopy(sealed, 0, data, NONCE, sealed.length);
            Files.write(temporary, data);
            Files.move(temporary, folder.resolve(name), StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING);
        } finally {
            Files.deleteIfExists(temporary);
        }
    }

    /** 返回内容和取得内容的时间。文件不存在、已损坏或由其他账号写入时返回 null。 */
    Transport.Reply load(String kind, Map<String, ?> query) {
        var name = name(kind, query);
        try {
            var data = Files.readAllBytes(folder.resolve(name));
            if (data.length < NONCE) throw new IOException("快照不完整");
            var plain = cipher(Cipher.DECRYPT_MODE, Arrays.copyOf(data, NONCE), name).doFinal(data, NONCE, data.length - NONCE);
            var content = Transport.JSON.fromJson(new String(plain, StandardCharsets.UTF_8), JsonObject.class);
            return new Transport.Reply(content.getAsJsonObject("value"), content.get("capturedAt").getAsLong());
        } catch (NoSuchFileException missing) {
            return null;
        } catch (IOException | GeneralSecurityException | JsonParseException failure) {
            LOG.log(System.Logger.Level.WARNING, "无法读取 Orbit 离线快照：" + failure);
            return null;
        }
    }

    /** 删除快照，用于内容已经改变或不再允许访问。 */
    synchronized void drop(String kind, Map<String, ?> query) {
        var name = name(kind, query);
        written.put(name, new State(++last, null, 0));
        try {
            Files.deleteIfExists(folder.resolve(name));
        } catch (IOException failure) {
            LOG.log(System.Logger.Level.WARNING, "无法删除 Orbit 离线快照", failure);
        }
    }

    void dropIfRevoked(String kind, Map<String, ?> query, Exception failure) {
        if (failure instanceof OrbitException problem && REVOKED.contains(problem.status())) drop(kind, query);
    }

    private Cipher cipher(int mode, byte[] nonce, String name) throws GeneralSecurityException {
        var cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(mode, new SecretKeySpec(key, "AES"), new GCMParameterSpec(128, nonce));
        cipher.updateAAD(name.getBytes(StandardCharsets.UTF_8));
        return cipher;
    }

    private String name(String kind, Map<String, ?> query) {
        var address = new ArrayList<Object>(owner);
        address.add(kind);
        var fields = new TreeMap<String, String>();
        query.forEach((field, value) -> {
            if (value != null) fields.put(field, value.toString());
        });
        address.add(fields);
        return HexFormat.of().formatHex(sign(key, Transport.JSON.toJson(address))) + ".orbit";
    }

    private static byte[] sign(byte[] key, String text) {
        try {
            var mac = Mac.getInstance("HmacSHA256");
            mac.init(new SecretKeySpec(key, "HmacSHA256"));
            return mac.doFinal(text.getBytes(StandardCharsets.UTF_8));
        } catch (GeneralSecurityException impossible) {
            // 每个 Java 运行时都必须提供 HmacSHA256。
            throw new IllegalStateException(impossible);
        }
    }
}
