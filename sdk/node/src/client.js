import {OrbitError} from './errors.js';
import {parseInstance, Registration} from './registration.js';
import {Snapshots} from './snapshots.js';
import {ServiceView, Subscription} from './subscription.js';
import {api, Transport} from './transport.js';

export {OrbitError};

const configs = api + '/configs';
const services = api + '/services';

/** 访问一个 Orbit 集群。各选项的含义见 index.d.ts。 */
export class OrbitClient {
  #transport;
  #scope;
  #reader;
  #appId;
  #snapshots;

  constructor({nodes,username,password,namespace = 'public',group = 'DEFAULT_GROUP',clientId,labels,appId,timeoutMs = 5000,snapshotDir}) {
    this.#transport = new Transport(nodes,username,password,timeoutMs);
    this.#scope = ({namespace:ns = namespace,group:g = group} = {}) => ({namespaceId:ns,group:g});
    this.#reader = {clientId,labels:labelText(labels)};
    this.#appId = appId;
    if (snapshotDir) this.#snapshots = new Snapshots(snapshotDir,this.#transport.nodes,username,password);
  }

  async getConfig(key, options) {
    const {data,capturedAt} = await this.#read('config',this.#config(key,options),query => this.#fetchConfig(query));
    return parseConfig(data,capturedAt);
  }

  #config(key, scope) { return {...this.#scope(scope),key,...this.#reader}; }

  #read(kind, query, fetch) { return this.#snapshots ? this.#snapshots.read(kind,query,() => fetch(query)) : fetch(query); }

  // 内容已经改变或不再允许访问，快照不能继续使用。
  async #forget(kind, query, error) {
    if (!error || [401,403,404].includes(error.status)) await this.#snapshots?.drop(kind,query);
  }

  async #fetchConfig(query) {
    let best;
    for (const _ of this.#transport.nodes) {
      let result;
      try { result = await this.#transport.request('GET',configs,{query}); }
      catch (error) {
        if (best && error.retryable) break;
        throw error;
      }
      if (result.capturedAt === null) return result;
      // 可能只有这个节点连不上数据库，先问其他节点。
      if (!best || result.capturedAt > best.capturedAt) best = result;
      this.#transport.preferNext();
    }
    return best;
  }

  async putConfig(key, content, {format = 'text',expectedRevision,...scope} = {}) {
    const body = {...this.#scope(scope),key,content,format,expectedRevision};
    const {data} = await this.#transport.request('PUT',configs,{body});
    await this.#forget('config',this.#config(key,scope));
    return parseConfig(data,null);
  }

  async deleteConfig(key, {expectedRevision,...scope} = {}) {
    await this.#transport.request('DELETE',configs,{query:{...this.#scope(scope),key,expectedRevision}});
    await this.#forget('config',this.#config(key,scope));
  }

  watchConfig(key, handler, {onError,...scope} = {}) {
    const subscription = new Subscription(onError),address = this.#config(key,scope);
    let delivered = null;
    const deliver = async config => {
      const revision = config?.revision ?? 0;
      if (revision === delivered) return;
      delivered = revision;
      await subscription.notify(handler,config);
    };
    const read = async () => {
      try { return await this.getConfig(key,scope); }
      catch (error) { if (error.status === 404) return null; throw error; }
    };
    const receive = async (name,data) => {
      if (name !== 'config' || data.revision === delivered) return;
      if (!data.revision) await this.#forget('config',address);
      const config = data.revision ? await read() : null;
      if (config?.capturedAt && config.revision !== data.revision) throw new OrbitError(0,null,'只读到了旧副本，稍后重试。');
      await deliver(config);
    };
    // 启动时数据库不可用则先使用服务端保留的副本或本地快照，订阅继续在后台重连。
    const disconnected = async () => {
      if (delivered !== null) return;
      try {
        const config = await read();
        if (config) await deliver(config);
      } catch (error) { if (!(error instanceof OrbitError)) throw error; }
    };
    // 启用快照时先读取一次，节点没有响应也能尽快用快照启动，不必等到订阅超时。
    subscription.run(this.#transport,configs + '/stream',{...address,appId:this.#appId},
      {receive,disconnected,prepare:this.#snapshots && disconnected,ended:error => this.#forget('config',address,error)});
    return subscription;
  }

  register({service,ip,port,zone = 'DEFAULT',weight,metadata,takeoverTimeoutMs = 60000,onError,...scope}) {
    const address = {...this.#scope(scope),service,zone,ip,port};
    return new Registration(this.#transport,address,{weight,metadata},onError).start(takeoverTimeoutMs);
  }

  async discover(service, options) {
    const {data} = await this.#read('service',this.#service(service,options),query => this.#transport.request('GET',services + '/instances',{query}));
    return data.items.map(parseInstance);
  }

  watchService(service, handler, {onError,reconnectGraceMs = 10000,...options} = {}) {
    const subscription = new Subscription(onError);
    const view = new ServiceView(items => subscription.notify(handler,items),reconnectGraceMs);
    const address = this.#service(service,options);
    let unsaved;
    const receive = async (name,data) => {
      if (name === 'service') {
        unsaved = data;
        await view.receive(data.items.map(parseInstance));
      } else await view.settle();
      // 注册中心刚恢复时列表可能不完整，等实例重新注册或宽限期结束后再保存。
      if (this.#snapshots && unsaved && view.settled) {
        await this.#snapshots.save('service',address,unsaved,this.#snapshots.ticket());
        unsaved = undefined;
      }
    };
    const disconnected = async () => {
      const saved = view.known ? null : await this.#snapshots?.load('service',address);
      if (saved) await view.restore(saved.data.items.map(parseInstance));
      view.lose();
    };
    // 节点没有响应时尽快使用快照，不必等到订阅超时。
    const prepare = async () => {
      try { await this.#transport.request('GET',api + '/identity'); }
      catch (error) { if (error.retryable) await disconnected(); }
    };
    subscription.run(this.#transport,services + '/stream',{...address,appId:this.#appId,clientId:this.#reader.clientId},
      {receive,disconnected,prepare:this.#snapshots && prepare,ended:error => this.#forget('service',address,error)});
    return subscription;
  }

  #service(service, {zones,availableOnly = true,...scope} = {}) {
    return {...this.#scope(scope),service,zones:zones?.length ? zones.join(',') : undefined,availableOnly};
  }

  static pick(instances) {
    const usable = instances.filter(item => item.enabled && item.weight > 0);
    let point = Math.random() * usable.reduce((sum,item) => sum + item.weight,0);
    return usable.find(item => (point -= item.weight) < 0) ?? usable.at(-1) ?? null;
  }
}

function parseConfig({namespaceId,...row}, capturedAt) {
  return Object.freeze({namespace:namespaceId,...row,capturedAt});
}

function labelText(labels = {}) {
  for (const text of Object.entries(labels).flat())
    if (typeof text !== 'string' || !text || text.length > 64 || text !== text.trim() || /[,=]/.test(text))
      throw new TypeError('标签名和值应为 1 到 64 个字符，不能有首尾空白、逗号或等号。');
  return Object.entries(labels).sort(([a],[b]) => a < b ? -1 : 1).map(pair => pair.join('=')).join(',') || undefined;
}
