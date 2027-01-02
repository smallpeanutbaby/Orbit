package io.github.smallpeanutbaby.orbit;

/**
 * 一条配置。
 *
 * @param capturedAt 不为 null 时，内容是服务端在数据库中断前保留的副本或本地快照，值为取得内容的 Unix 毫秒时间
 * @param local      内容来自本地应急文件，此时 revision 由内容计算，不能用于更新或删除
 */
public record Config(String namespace, String group, String key, String format, String content,
                     long revision, long modifiedAt, Long capturedAt, boolean local) {

    /** 建立一条来自 Orbit 的配置。 */
    public Config(String namespace, String group, String key, String format, String content, long revision, long modifiedAt, Long capturedAt) {
        this(namespace, group, key, format, content, revision, modifiedAt, capturedAt, false);
    }
}
