package io.github.smallpeanutbaby.orbit;

import com.google.gson.Gson;
import com.google.gson.JsonElement;
import com.google.gson.JsonObject;
import com.google.gson.JsonParseException;
import com.google.gson.stream.JsonReader;
import com.google.gson.stream.JsonToken;
import java.io.IOException;
import java.io.StringReader;
import java.math.BigDecimal;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HexFormat;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;
import java.util.function.BiConsumer;
import java.util.regex.Pattern;
import java.util.stream.Collectors;

/** 本地应急文件的内容。各语言的 SDK 使用相同的格式和默认值。 */
final class OverrideContent {
    /** 文件不存在，或者没有打开开关。 */
    static final OverrideContent NONE = new OverrideContent();

    // 修订号由内容计算，内容改变时随之改变。取值大于服务端分配的修订号。
    private static final long FIRST_REVISION = 1L << 52;
    private static final Gson JSON = new Gson();

    private record Place(String namespace, String group, String name) {
    }

    final Map<Place, List<Instance>> services = new HashMap<>();
    final Map<Place, Config> configs = new HashMap<>();
    boolean active;

    private OverrideContent() {
    }

    /** 内容不符合格式时抛出异常，消息指出位置，不包含正文。 */
    static OverrideContent parse(byte[] data) {
        var text = new String(data, StandardCharsets.UTF_8);
        var root = object(read(text.startsWith("\uFEFF") ? text.substring(1) : text), "根节点");
        var content = new OverrideContent();
        var enabled = find(root, "enabled");
        require(enabled == null || enabled.isJsonPrimitive() && enabled.getAsJsonPrimitive().isBoolean(), "enabled", "必须是 true 或 false");
        // 开关关闭时也检查全部内容，提前发现错误，不必等到故障时才知道文件不能使用。
        each(root, "services", "", content::addService);
        each(root, "configs", "", content::addConfig);
        content.active = enabled != null && enabled.getAsBoolean();
        return content.active ? content : NONE;
    }

    private static JsonElement read(String text) {
        var reader = new JsonReader(new StringReader(text));
        try {
            var root = JSON.getAdapter(JsonElement.class).read(reader);
            if (reader.peek() != JsonToken.END_DOCUMENT) throw new IOException();
            return root;
        } catch (IOException | JsonParseException | IllegalStateException | NumberFormatException failure) {
            // 原来的消息可能包含正文，只保留位置。
            throw new IllegalArgumentException("本地应急文件不是有效的 JSON，" + reader.getPath() + " 附近有误。");
        }
    }

    private void addService(JsonObject item, String at) {
        var place = place(item, "service", at);
        require(find(item, "instances") != null, at + ".instances", "不能省略，没有可用的实例时写空数组");
        var instances = new ArrayList<Instance>();
        each(item, "instances", at + ".", (row, position) -> instances.add(instance(row, position, place)));
        require(services.putIfAbsent(place, List.copyOf(instances)) == null, at, "与前面的服务 " + place.name + " 重复");
    }

    private static Instance instance(JsonObject item, String at, Place place) {
        var ip = text(item, "ip", at, null);
        var port = number(item, "port", at, "必须是 1 到 65535 的整数");
        require(port != null && port.signum() > 0 && port.compareTo(BigDecimal.valueOf(65535)) <= 0 && port.stripTrailingZeros().scale() <= 0,
            at + ".port", "必须是 1 到 65535 的整数");
        var load = number(item, "weight", at, "必须是不小于零的数字");
        var weight = load == null ? 1 : load.doubleValue();
        require(weight >= 0 && Double.isFinite(weight), at + ".weight", "必须是不小于零的数字");
        var zone = text(item, "zone", at, "DEFAULT");
        var metadata = new TreeMap<String, String>();
        var entries = find(item, "metadata");
        if (entries != null) {
            require(entries.isJsonObject(), at + ".metadata", "必须是值为字符串的对象");
            for (var entry : entries.getAsJsonObject().entrySet()) {
                require(isText(entry.getValue()), at + ".metadata", "必须是值为字符串的对象");
                metadata.put(entry.getKey(), entry.getValue().getAsString());
            }
        }
        var tag = HexFormat.of().formatHex(hash(JSON.toJson(List.of(zone, ip, port.intValueExact(), weight, metadata))));
        return new Instance(place.namespace, place.group, place.name, zone, ip, port.intValueExact(), weight, true, true, false,
            Map.copyOf(metadata), "local-" + tag);
    }

    private void addConfig(JsonObject item, String at) {
        var place = place(item, "key", at);
        var content = find(item, "content");
        require(content != null, at + ".content", "不能省略");
        // JSON 配置可以直接写成对象或数组，不必转义成字符串。
        var nested = content.isJsonObject() || content.isJsonArray();
        require(nested || isText(content), at + ".content", "必须是字符串、对象或数组");
        require(nested || find(item, "format") != null, at + ".format", "不能省略，须与 Orbit 中的格式相同");
        var format = text(item, "format", at, "json");
        require(!nested || format.equals("json"), at + ".format", "在 content 为对象或数组时只能是 json");
        var text = nested ? content.toString() : content.getAsString();
        var revision = FIRST_REVISION + (ByteBuffer.wrap(hash(format + "\n" + text)).getLong() >>> 16);
        require(configs.putIfAbsent(place, new Config(place.namespace, place.group, place.name, format, text, revision, 0, null, true)) == null,
            at, "与前面的配置 " + place.name + " 重复");
    }

    /** 名称符合模式的配置，只有星号有特殊含义。没有星号时只匹配这一个名称。 */
    Map<String, Config> configs(Map<String, Object> scope, String pattern) {
        return matching(configs, scope, pattern);
    }

    /** 名称符合模式的服务，实例的筛选条件与服务端查询相同。 */
    Map<String, List<Instance>> services(Map<String, Object> scope, ServiceQuery query) {
        var found = matching(services, scope, query.service());
        found.replaceAll((name, items) -> items.stream().filter(item ->
            (query.zones().isEmpty() || query.zones().contains(item.zone())) && (item.weight() > 0 || !query.availableOnly())).toList());
        return found;
    }

    private static <T> Map<String, T> matching(Map<Place, T> table, Map<String, Object> scope, String pattern) {
        if (table.isEmpty()) return new HashMap<>();
        var parts = pattern.strip().split("\\*", -1);
        var regex = Pattern.compile(List.of(parts).stream().map(Pattern::quote).collect(Collectors.joining(".*")), Pattern.DOTALL);
        return table.entrySet().stream()
            .filter(item -> item.getKey().namespace.equals(scope.get("namespaceId")) && item.getKey().group.equals(scope.get("group"))
                && regex.matcher(item.getKey().name).matches())
            .collect(Collectors.toMap(item -> item.getKey().name, Map.Entry::getValue, (left, right) -> left, HashMap::new));
    }

    private static Place place(JsonObject item, String name, String at) {
        return new Place(text(item, "namespaceId", at, "public"), text(item, "group", at, "DEFAULT_GROUP"), text(item, name, at, null));
    }

    private static void each(JsonObject parent, String name, String prefix, BiConsumer<JsonObject, String> accept) {
        var rows = find(parent, name);
        if (rows == null) return;
        require(rows.isJsonArray(), prefix + name, "必须是数组");
        var index = 0;
        for (var row : rows.getAsJsonArray()) {
            var at = prefix + name + "[" + index++ + "]";
            accept.accept(object(row, at), at);
        }
    }

    private static JsonObject object(JsonElement value, String at) {
        require(value.isJsonObject(), at, "必须是对象");
        return value.getAsJsonObject();
    }

    private static String text(JsonObject item, String name, String at, String missing) {
        var value = find(item, name);
        if (value == null && missing != null) return missing;
        require(isText(value) && !value.getAsString().isBlank(), at + "." + name, "必须是非空字符串");
        return value.getAsString().strip();
    }

    private static BigDecimal number(JsonObject item, String name, String at, String rule) {
        var value = find(item, name);
        if (value == null) return null;
        require(value.isJsonPrimitive() && value.getAsJsonPrimitive().isNumber(), at + "." + name, rule);
        try {
            return value.getAsBigDecimal();
        } catch (NumberFormatException failure) {
            throw new IllegalArgumentException("本地应急文件的 " + at + "." + name + " " + rule + "。");
        }
    }

    private static boolean isText(JsonElement value) {
        return value != null && value.isJsonPrimitive() && value.getAsJsonPrimitive().isString();
    }

    private static JsonElement find(JsonObject item, String name) {
        var value = item.get(name);
        return value == null || value.isJsonNull() ? null : value;
    }

    private static byte[] hash(String text) {
        try {
            return MessageDigest.getInstance("SHA-256").digest(text.getBytes(StandardCharsets.UTF_8));
        } catch (NoSuchAlgorithmException impossible) {
            throw new IllegalStateException(impossible);
        }
    }

    static void require(boolean valid, String at, String rule) {
        if (!valid) throw new IllegalArgumentException("本地应急文件的 " + at + " " + rule + "。");
    }
}
