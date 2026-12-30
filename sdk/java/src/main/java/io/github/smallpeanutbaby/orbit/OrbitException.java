package io.github.smallpeanutbaby.orbit;

/** 请求失败。程序按 {@link #code()} 判断原因，消息只供阅读。 */
public final class OrbitException extends RuntimeException {
    private static final long serialVersionUID = 1L;

    private final int status;
    private final String code;

    OrbitException(int status, String code, String message, Throwable cause) {
        super(message + "（" + status + (code == null ? "" : " " + code) + "）", cause);
        this.status = status;
        this.code = code;
    }

    /** HTTP 状态码，0 表示没有收到响应。 */
    public int status() {
        return status;
    }

    /** 稳定的错误码，例如 config_not_found。没有收到错误码时为 null。 */
    public String code() {
        return code;
    }

    /** 网络故障、限流和服务端临时错误为 true，后台任务会继续重试。其余错误需要处理后才能恢复。 */
    public boolean retryable() {
        return status == 0 || status == 408 || status == 429 || status == 499 || status >= 500;
    }
}
