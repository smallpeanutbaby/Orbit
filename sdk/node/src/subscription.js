const pause = (ms, signal) => new Promise(resolve => {
  if (signal.aborted) return resolve();
  const done = () => { clearTimeout(timer); signal.removeEventListener('abort',done); resolve(); };
  const timer = setTimeout(done,ms);
  signal.addEventListener('abort',done,{once:true});
});

// 节点重启时所有订阅者同时断开，首次重连就要在较长的范围内错开，避免同时取回完整列表。
const firstDelay = 2000, maxDelay = 10_000;

/** 一个后台订阅。断线后自动重连，期间保持最后收到的内容不变。 */
export class Subscription {
  error = null;
  #stop = new AbortController();
  #onError;

  constructor(onError) { this.#onError = onError ?? (error => console.error('Orbit 订阅出错',error)); }

  get closed() { return this.#stop.signal.aborted; }

  /** 停止订阅，之后不再开始新的回调。 */
  close() { this.#stop.abort(); }

  /** 回调中的异常只影响这一次通知，订阅继续。 */
  async notify(handler, ...values) {
    if (this.#stop.signal.aborted) return;
    try { await handler(...values); } catch (error) { this.#onError(error); }
  }

  /** receive 处理事件，disconnected 在每次断线后调用。prepare 在首次连接前执行，ended 在订阅因错误结束时执行。 */
  async run(transport, path, query, {receive,disconnected,prepare,ended}) {
    const {signal} = this.#stop;
    await prepare?.();
    for (let delay = firstDelay; !signal.aborted; delay = Math.min(maxDelay,delay * 2)) {
      try {
        for await (const [name,data] of transport.events(path,query,signal)) {
          if (signal.aborted) return;
          await receive(name,data);
          delay = firstDelay;
        }
      } catch (error) {
        if (signal.aborted) return;
        if (!error.retryable) {
          await ended?.(error);
          this.error = error;
          this.close();
          this.#onError(error);
          return;
        }
        if (error.moveWithin === undefined) transport.preferNext();
        await disconnected();
        if (error.moveWithin !== undefined) {
          await pause(Math.random() * Math.min(maxDelay,error.moveWithin),signal);
          // 循环末尾会加倍。
          delay = firstDelay / 2;
          continue;
        }
      }
      await pause(100 + Math.random() * (delay - 100),signal);
    }
  }
}

const place = item => JSON.stringify([item.zone,item.ip,item.port]);

/** 把事件流转换为可以持续用于转发的实例列表。 */
export class ServiceView {
  #deliver;
  #graceMs;
  #shown = null;
  #live = [];
  #retained = [];
  #lost = false;
  #deadline = 0;
  #protect;
  #protecting = false;

  constructor(deliver, graceMs, protect) { [this.#deliver,this.#graceMs,this.#protect] = [deliver,graceMs,protect]; }

  /** 已经有可以使用的列表。 */
  get known() { return this.#shown !== null; }

  /** 列表与注册中心一致，连接没有断开，没有等待重新注册的实例，也没有启用推空保护。 */
  get settled() { return !this.#lost && !this.#retained.length && !this.#protecting; }

  /** 启动时使用快照中的列表，效果与断线前收到过它相同。 */
  async restore(items) {
    this.#shown = items;
    await this.#deliver([...items]);
  }

  lose() { this.#lost = this.#shown !== null; }

  receive(live) {
    if (this.#lost) {
      // 注册中心停机期间无法续约，恢复后的第一份列表会缺少仍在运行、尚未重新注册的实例。
      this.#lost = false;
      this.#retained = this.#shown;
      this.#deadline = performance.now() + this.#graceMs;
    }
    this.#live = live;
    const known = new Set(live.map(place));
    this.#retained = this.#retained.filter(item => !known.has(place(item)));
    return this.settle();
  }

  /** 宽限期内没有重新出现的实例确实已经下线。每次收到事件时检查，包括 ping。 */
  async settle() {
    if (this.#retained.length && performance.now() >= this.#deadline) this.#retained = [];
    const current = [...this.#live,...this.#retained];
    // 推空保护：全部实例同时消失时，多半是注册中心或网络的问题，继续使用最后一份列表。
    const protecting = Boolean(this.#protect && !current.length && this.#shown?.length);
    if (protecting && !this.#protecting) console.warn(`收到空的实例列表，推空保护继续使用最后的 ${this.#shown.length} 个实例`);
    this.#protecting = protecting;
    if (protecting) return;
    // 状态标记包含地址和全部设置，健康状态会随时间变化，单独比较。
    const same = this.#shown?.length === current.length &&
      current.every((item,i) => item.stateTag === this.#shown[i].stateTag && item.healthy === this.#shown[i].healthy);
    if (same) return;
    this.#shown = current;
    await this.#deliver([...current]);
  }
}

/** 按模式订阅的全部服务，每个服务各有一份列表。 */
export class ServiceFamily {
  #deliver;
  #graceMs;
  #protect;
  #views = new Map();
  #names = new Set();

  constructor(deliver, graceMs, protect) { [this.#deliver,this.#graceMs,this.#protect] = [deliver,graceMs,protect]; }

  receive(service, live) {
    let view = this.#views.get(service);
    if (!view) this.#views.set(service,view = new ServiceView(items => this.#deliver(service,items),this.#graceMs,this.#protect));
    return view.receive(live);
  }

  /** 名称列表之外的服务已经没有实例。刚重新连接时，它们可能只是尚未重新注册。 */
  async keep(names) {
    this.#names = new Set(names);
    for (const [service,view] of this.#views) if (!this.#names.has(service)) await view.receive([]);
    await this.settle();
  }

  async settle() {
    for (const [service,view] of [...this.#views]) {
      await view.settle();
      if (view.settled && !this.#names.has(service)) this.#views.delete(service);
    }
  }

  lose() { for (const view of this.#views.values()) view.lose(); }
}
