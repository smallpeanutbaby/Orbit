import {OrbitError} from './errors.js';

export const api = '/api/v1';
export const heartbeat = api + '/instances/heartbeat';
// 服务端每隔几秒发送一次 ping，超过这个时间没有任何数据说明连接已经失效。
const streamTimeout = 18000;
// 节点可以用内存中 1 秒内核对过的内容响应这些读取。刚写入或收到通知后，其他节点可能还没有发现这次变更，
// 这段时间内要求当前内容，否则可能读到旧内容后不再收到通知。
const recent = new Set([api + '/configs',api + '/services/instances']);
const settle = 2000;
// 连接都没有建立时，写入一定没有生效，可以换一个节点。
const neverSent = new Set(['ECONNREFUSED','ENOTFOUND','EAI_AGAIN','EHOSTUNREACH','ENETUNREACH','UND_ERR_CONNECT_TIMEOUT']);

/** 按顺序尝试各节点，并记住最近成功的一个。 */
export class Transport {
  constructor(nodes, username, password, timeoutMs) {
    this.nodes = [...new Set([nodes].flat().map(node => {
      const url = new URL(node);
      if (!/^https?:$/.test(url.protocol) || url.pathname !== '/' || url.search || url.hash || url.username)
        throw new TypeError('节点地址须为 HTTP(S) 根地址：' + node);
      return url.origin;
    }))];
    if (!this.nodes.length) throw new TypeError('至少需要一个节点地址。');
    if (!username !== !password) throw new TypeError('账号和密码须同时提供。');
    this.headers = username ? {authorization:'Basic ' + Buffer.from(`${username}:${password}`).toString('base64')} : {};
    this.timeoutMs = timeoutMs;
    this.preferred = 0;
    this.changed = -Infinity;
  }

  preferNext() { this.preferred = (this.preferred + 1) % this.nodes.length; }

  // 服务端请客户端离开 used 节点。随机选择另一个，避免全部集中到列表中的下一个。同一客户端的其他连接已经换过时跟随它。
  #leave(used) {
    const count = this.nodes.length;
    if (count > 1 && this.preferred === used) this.preferred = (used + 1 + Math.floor(Math.random() * (count - 1))) % count;
  }

  /** 返回响应正文和服务端副本的时间。 */
  async request(method, path, {query,body} = {}) {
    try {
      return await this.#open(method,path,query,body,() => AbortSignal.timeout(this.timeoutMs),async response => {
        const text = await response.text();
        const captured = response.headers.get('x-orbit-captured-at');
        return {data:text ? JSON.parse(text) : {},capturedAt:captured ? Number(captured) : null};
      });
    } finally {
      // 结果不明的写入也可能已经生效。
      if (method !== 'GET' && path !== heartbeat) this.changed = performance.now();
    }
  }

  /** 逐个返回事件，包括 ping。连接断开时抛出可以重试的错误，服务端请客户端改连时错误带有 moveWithin。signal 用于主动停止。 */
  async *events(path, query, signal) {
    const idle = new AbortController();
    const stop = () => idle.abort();
    signal.addEventListener('abort',stop,{once:true});
    let timer = setTimeout(stop,streamTimeout);
    try {
      const response = await this.#open('GET',path,query,undefined,() => idle.signal,async r => r);
      const decoder = new TextDecoder(),used = this.preferred;
      let rest = '',name = '',data = [],move = null;
      for await (const chunk of response.body) {
        rest += decoder.decode(chunk,{stream:true});
        const lines = rest.split('\n');
        rest = lines.pop();
        for (const line of lines.map(text => text.replace(/\r$/,''))) {
          if (line.startsWith('event:')) name = line.slice(6).trim();
          else if (line.startsWith('data:')) data.push(line.slice(5).replace(/^ /,''));
          else if (/^retry: ?\d+$/.test(line)) move = Number(line.slice(6));
          else if (!line && data.length) {
            if (name === 'denied') throw new OrbitError(403,'permission_denied','订阅授权已失效。');
            // 处理通知的时间不计入网络超时。
            clearTimeout(timer);
            if (name !== 'ping') this.changed = performance.now();
            yield [name,JSON.parse(data.join('\n'))];
            timer = setTimeout(stop,streamTimeout);
            name = '';
            data = [];
            if (move !== null) {
              this.#leave(used);
              throw Object.assign(new OrbitError(0,null,'节点请客户端改连其他节点。'),{moveWithin:move});
            }
          }
        }
      }
      throw new OrbitError(0,null,'订阅连接已断开。');
    } catch (error) {
      if (error instanceof OrbitError) throw error;
      throw new OrbitError(0,null,'订阅连接已断开。',error);
    } finally {
      clearTimeout(timer);
      signal.removeEventListener('abort',stop);
      idle.abort();
    }
  }

  async #open(method, path, query, body, limit, read) {
    const fields = Object.entries(query ?? {}).filter(([,value]) => value !== undefined && value !== null);
    const suffix = fields.length ? '?' + new URLSearchParams(fields.map(([name,value]) => [name,String(value)])) : '';
    const headers = {...this.headers,...body && {'content-type':'application/json'},
      ...method === 'GET' && recent.has(path) && performance.now() - this.changed >= settle && {'cache-control':'max-age=1'}};
    // 只重发读取和续约。其他写入可能已经生效，由调用方核对后再决定。
    const repeat = method === 'GET' || path === heartbeat;
    const start = this.preferred;
    let failure;
    for (let attempt = 0; attempt < this.nodes.length; attempt++) {
      const index = (start + attempt) % this.nodes.length;
      const signal = limit();
      try {
        // 不跟随重定向，避免把密码带到其他地址。
        const response = await fetch(this.nodes[index] + path + suffix,
          {method,headers,body:body && JSON.stringify(body),signal,redirect:'manual'});
        if (!response.ok) throw await problem(response);
        const result = await read(response);
        this.preferred = index;
        return result;
      } catch (error) {
        if (error instanceof OrbitError) {
          // 被限流的请求没有执行，写入也可以换一个节点。
          if (error.status !== 429 && (!repeat || ![502,503,504].includes(error.status))) throw error;
          failure = error;
        } else {
          failure = new OrbitError(0,null,`节点 ${this.nodes[index]} 没有返回有效响应：${error.cause?.message ?? error.message}`,error);
          if (!repeat && !neverSent.has(error.cause?.code)) throw failure;
        }
        // 主动停止时不再尝试其他节点。单个节点超时则换下一个，并重新计时。
        if (limit().aborted) throw failure;
      }
    }
    throw failure;
  }
}

async function problem(response) {
  let body;
  try { body = JSON.parse(await response.text()); } catch { /* 代理可能返回纯文本，保留状态码即可。 */ }
  return new OrbitError(response.status,body?.code ?? null,body?.detail ?? '请求未完成。');
}
