package io.github.smallpeanutbaby.orbit;

/**
 * 一条配置。
 *
 * @param capturedAt 不为 null 时，内容来自服务端在数据库中断前保留的副本，值为 Unix 毫秒时间
 */
public record Config(String namespace, String group, String key, String format, String content,
                     long revision, long modifiedAt, Long capturedAt) {
}
