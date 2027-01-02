import {randomUUID} from 'node:crypto';
import {setTimeout as sleep} from 'node:timers/promises';
import {OrbitError} from './errors.js';
import {api, heartbeat} from './transport.js';

const path = api + '/instances';
const connection = path + '/connection';
const owner = 'orbit.registration';
// 服务端默认在断开 2 秒后移除实例，首次重连必须在此之前完成。
const firstDelay = 500, maxDelay = 10_000;
// 服务端版本较旧时不必频繁尝试，升级后会自动连上。
const unsupportedDelay = 30_000;

export function parseInstance({namespaceId,lastBeat,...row}) {
  return Object.freeze({namespace:namespaceId,...row,address:row.ip.includes(':') ? `[${row.ip}]:${row.port}` : `${row.ip}:${row.port}`});
}

/** 托管一个临时实例：心跳、断线恢复、代表实例的连接和注销。 */
export class Registration {
  error = null;
  instance;
  #transport;
  #address;
  #payload;
  #onError;
  #stop = new AbortController();
  #running;
  #linked;
  #connected = false;
  // 提前结束心跳的等待，以及换用新的代次重新连接。
  #wake = new AbortController();
  #change = new AbortController();

  constructor(transport, address, {weight = 1,metadata = {},removeOnDisconnect = false}, onError) {
    this.#linked = removeOnDisconnect;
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
    if (this.#linked) void this.#link();
    return this;
  }

  /** 设置 removeOnDisconnect 后，代表实例的连接目前是否正常。没有连接时实例按租约过期。 */
  get connected() { return this.#connected; }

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
      try { await sleep(delay,undefined,{signal:this.#wake.signal}); } catch { if (this.#stop.signal.aborted) return; }
      this.#wake = new AbortController();
      try {
        delay = await this.#renew();
        retry = 250;
        longest = Math.min(5000,Math.max(1000,delay));
      } catch (error) {
        if (!(error instanceof OrbitError) || !error.retryable) {
          this.error = error;
          this.#onError(error);
          this.#change.abort();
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
        try { await this.#register(); } catch (conflict) {
          if (conflict.status !== 409 || !await this.#stillOwned()) throw conflict;
          return 500;
        }
        // 重新注册后代次已经改变，之前的连接不再有效。
        this.#change.abort();
        return 100;
      }
      if (error.status === 409 && await this.#refresh()) return 50;
      throw error;
    }
  }

  // 保持一条代表实例的连接，让注册中心尽快发现进程退出。连接断开只是提示，续约是否继续仍由心跳决定。
  async #link() {
    let delay = firstDelay,warned = false;
    while (!this.#stop.signal.aborted && !this.error) {
      const {signal} = this.#change = new AbortController();
      let pause,moved = false;
      try {
        for await (const _ of this.#transport.events(connection,{...this.#address,registration:this.instance.metadata[owner]},signal)) {
          this.#connected = true;
          warned = false;
          delay = firstDelay;
        }
      } catch (error) {
        moved = error.moveWithin !== undefined;
        const unsupported = error.status === 404 && error.code !== 'instance_not_found';
        if (moved) pause = Math.random() * Math.min(maxDelay,error.moveWithin);
        else if (this.#connected) pause = Math.random() * firstDelay;
        else if (!signal.aborted) {
          // 权限错误和地址冲突由心跳报告，这里只需隔一段时间再试。
          this.#transport.preferNext();
          pause = unsupported ? unsupportedDelay : Math.random() * delay;
          delay = Math.min(maxDelay,delay * 2);
          if (unsupported && !warned) console.warn('服务端版本较旧，不支持连接断开后立即移除实例，进程崩溃后仍按租约过期。');
          warned ||= unsupported;
        }
      }
      this.#connected = false;
      if (signal.aborted) continue;
      try { await sleep(pause,undefined,{signal}); } catch { continue; }
      // 连接一时建立不起来时，先续约一次表明进程仍在运行。
      if (!moved) this.#wake.abort();
    }
  }

  // 收到 404 之后又因地址已占用而不能注册，多半是回答 404 的节点登记落后。仍是自己的注册时继续续约。
  async #stillOwned() {
    try {
      const latest = await this.#read();
      if (latest.metadata[owner] !== this.instance.metadata[owner]) return false;
      this.instance = latest;
    } catch (error) {
      if (error.status !== 404) throw error;
    }
    return true;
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
    for (const controller of [this.#stop,this.#wake,this.#change]) controller.abort();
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
