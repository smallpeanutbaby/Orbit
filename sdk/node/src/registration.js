import {randomUUID} from 'node:crypto';
import {setTimeout as sleep} from 'node:timers/promises';
import {OrbitError} from './errors.js';
import {api, heartbeat} from './transport.js';

const path = api + '/instances';
const owner = 'orbit.registration';

export function parseInstance({namespaceId,lastBeat,...row}) {
  return Object.freeze({namespace:namespaceId,...row,address:row.ip.includes(':') ? `[${row.ip}]:${row.port}` : `${row.ip}:${row.port}`});
}

/** 托管一个临时实例：心跳、断线恢复和注销。 */
export class Registration {
  error = null;
  instance;
  #transport;
  #address;
  #payload;
  #onError;
  #stop = new AbortController();
  #running;

  constructor(transport, address, {weight = 1,metadata = {}}, onError) {
    this.#transport = transport;
    this.#address = address;
    if (owner in metadata) throw new TypeError(owner + ' 是托管实例的保留字段。');
    // 服务端用保留键 orbit.registration 为每次注册分配代次，用来区分自己和之后占用同一地址的进程。
    this.#payload = {...address,weight,ephemeral:true,metadata:{...metadata,[owner]:randomUUID().replaceAll('-','')}};
    this.#onError = onError ?? (error => console.error('Orbit 实例续约已停止',error));
  }

  async start(takeoverMs) {
    const deadline = performance.now() + takeoverMs;
    for (let failed = 1;;) {
      try {
        await this.#register();
        break;
      } catch (error) {
        // 单个节点可能断开了数据库，换一个节点再试。上次注册其实已经生效时会返回 409。
        if (error.retryable) {
          this.#transport.preferNext();
          if (failed++ >= this.#transport.nodes.length) throw error;
          continue;
        }
        // 上次进程崩溃时留下的租约到期后才能重新注册。持久实例不会过期，不必等待。
        if (error.code !== 'instance_exists' || !await this.#waitVacant(deadline)) throw error;
      }
    }
    this.#running = this.#run();
    return this;
  }

  async #register() {
    this.instance = parseInstance((await this.#transport.request('POST',path,{body:this.#payload})).data);
  }

  async #read() { return parseInstance((await this.#transport.request('GET',path,{query:this.#address})).data); }

  async #waitVacant(deadline) {
    while (performance.now() < deadline) {
      await sleep(Math.min(1000,Math.max(50,deadline - performance.now())));
      try {
        if (!(await this.#read()).ephemeral) return false;
      } catch (error) {
        if (error.status === 404) return true;
        if (!error.retryable) throw error;
        this.#transport.preferNext();
      }
    }
    return false;
  }

  async #run() {
    // 租约较短时，恢复后也要赶在失联之前续约，因此重试间隔不超过正常的续约间隔。
    let delay = 0,retry = 250,longest = 5000;
    while (!this.#stop.signal.aborted) {
      try { await sleep(delay,undefined,{signal:this.#stop.signal}); } catch { return; }
      try {
        delay = await this.#renew();
        retry = 250;
        longest = Math.min(5000,Math.max(1000,delay));
      } catch (error) {
        if (!(error instanceof OrbitError) || !error.retryable) {
          this.error = error;
          this.#onError(error);
          return;
        }
        this.#transport.preferNext();
        delay = retry / 2 + Math.random() * retry / 2;
        retry = Math.min(longest,retry * 2);
      }
    }
  }

  async #renew() {
    try {
      const body = {...this.#address,expectedState:this.instance.stateTag};
      return (await this.#transport.request('POST',heartbeat,{body})).data.intervalMs;
    } catch (error) {
      if (error.status === 404) {
        // 租约确实不存在时才重新注册。地址已被其他进程占用时返回 409，续约随之停止。
        await this.#register();
        return 100;
      }
      if (error.status === 409 && await this.#refresh()) return 50;
      throw error;
    }
  }

  // 设置被管理员修改后换用新的状态标记。代次不同说明地址已被其他进程占用。
  async #refresh() {
    const latest = await this.#read();
    if (latest.metadata[owner] !== this.instance.metadata[owner] || latest.stateTag === this.instance.stateTag) return false;
    this.instance = latest;
    return true;
  }

  /** 停止续约并注销。注销失败时，实例在租约到期后自动移除。 */
  async close() {
    if (this.#stop.signal.aborted) return;
    this.#stop.abort();
    await this.#running;
    try {
      if (!await this.#remove() && await this.#refresh()) await this.#remove();
    } catch (error) {
      // 404 表示实例已经过期或被移除。
      if (error.status !== 404) throw error;
    }
  }

  // 按最近的状态标记注销，设置刚被修改时返回 false。
  async #remove() {
    try {
      await this.#transport.request('DELETE',path,{query:{...this.#address,expectedState:this.instance.stateTag}});
      return true;
    } catch (error) {
      if (error.status !== 409) throw error;
      return false;
    }
  }
}
