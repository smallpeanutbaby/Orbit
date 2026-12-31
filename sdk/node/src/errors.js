/** 请求失败。status 为 HTTP 状态码，0 表示没有收到响应。 */
export class OrbitError extends Error {
  constructor(status, code, message, cause) {
    super(`${message}（${code ? status + ' ' + code : status}）`,cause && {cause});
    this.name = 'OrbitError';
    this.status = status;
    this.code = code;
  }

  // 后台任务遇到网络故障、限流和服务端临时错误时继续重试，其余错误需要处理后才能恢复。
  get retryable() {
    return [0,408,429,499].includes(this.status) || this.status >= 500;
  }
}
