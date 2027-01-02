import {OrbitError} from './errors.js';
import {Gate, Overrides} from './overrides.js';
import {parseInstance, Registration} from './registration.js';
import {Snapshots} from './snapshots.js';
import {ServiceFamily, ServiceView, Subscription} from './subscription.js';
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
  #protect;
  #overrides;

  constructor({nodes,username,password,namespace = 'public',group = 'DEFAULT_GROUP',clientId,labels,appId,timeoutMs = 5000,snapshotDir,
    emptyProtection = false,overrideFile}) {
    this.#transport = new Transport(nodes,username,password,timeoutMs);
    this.#scope = ({namespace:ns = namespace,group:g = group} = {}) => ({namespaceId:ns,group:g});
    this.#reader = {clientId,labels:labelText(labels)};
    this.#appId = appId;
    this.#protect = emptyProtection;
    if (snapshotDir) this.#snapshots = new Snapshots(snapshotDir,this.#transport.nodes,username,password);
    if (overrideFile) this.#overrides = new Overrides(overrideFile);
  }

  async getConfig(key, options) {
    const address = this.#config(key,options);
    return this.#overrides?.current.matching('configs',address,key).get(key.trim()) ?? this.#liveConfig(address);
  }

  async #liveConfig(address) {
    const {data,capturedAt} = await this.#read('config',address,query => this.#fetchConfig(query));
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
    const gate = new Gate(this.#overrides,{find:content => content.matching('configs',address,key),
      deliver:(_,config) => subscription.notify(handler,config),closed:() => subscription.closed});
    let delivered = null;
    const deliver = async config => {
      const revision = config?.revision ?? 0;
      if (revision === delivered) return;
      delivered = revision;
      await gate.live(key.trim(),config);
    };
    const receive = async (name,data) => {
      if (name === 'config' && data.revision !== delivered) await deliver(await this.#announced(key,data.revision,scope));
    };
    // 启动时数据库不可用则先使用服务端保留的副本或本地快照，订阅继续在后台重连。
    const disconnected = async () => {
      if (delivered !== null) return;
      try {
        const config = await this.#find(key,scope);
        if (config) await deliver(config);
      } catch (error) { if (!(error instanceof OrbitError)) throw error; }
    };
    const prepare = async () => {
      await gate.start();
      // 启用快照时先读取一次，节点没有响应也能尽快用快照启动，不必等到订阅超时。
      if (this.#snapshots) await disconnected();
    };
    subscription.run(this.#transport,configs + '/stream',{...address,appId:this.#appId},
      {receive,disconnected,prepare,ended:error => this.#forget('config',address,error)});
    return subscription;
  }

  async #find(key, scope) {
    try { return await this.#liveConfig(this.#config(key,scope)); }
    catch (error) { if (error.status === 404) return null; throw error; }
  }

  // 读取刚收到通知的版本，修订号为零表示已经删除。
  async #announced(key, revision, scope) {
    if (!revision) {
      await this.#forget('config',this.#config(key,scope));
      return null;
    }
    const config = await this.#find(key,scope);
    if (config?.capturedAt && config.revision !== revision) throw new OrbitError(0,null,'只读到了旧副本，稍后重试。');
    return config;
  }

  watchConfigs(pattern, handler, {onError,...scope} = {}) {
    const subscription = new Subscription(onError),delivered = new Map();
    const gate = new Gate(this.#overrides,{find:content => content.matching('configs',this.#scope(scope),pattern),
      deliver:(key,config) => subscription.notify(handler,key,config),closed:() => subscription.closed});
    const update = async (key,revision) => {
      if (revision === (delivered.get(key) ?? 0)) return;
      let config = null;
      try { config = await this.#announced(key,revision,scope); }
      // 只是这个配置不再允许读取，按删除通知，其余配置继续监听。
      catch (error) { if (error.status !== 403) throw error; }
      const known = delivered.delete(key);
      if (config) delivered.set(key,config.revision);
      if (config || known) await gate.live(key,config);
    };
    const receive = async (name,data) => {
      if (name === 'config') return update(data.key,data.revision);
      if (name !== 'configs') return;
      const current = new Map(data.items.map(item => [item.key,item.revision]));
      // 断线期间删除的配置不在列表中。
      for (const key of [...delivered.keys()]) if (!current.has(key)) await update(key,0);
      let failure;
      for (const [key,revision] of current) {
        try { await update(key,revision); }
        catch (error) {
          // 一个配置损坏时先通知其余配置，再重新连接。服务端不可用时不必逐个尝试。
          if (error.status !== 500) throw error;
          failure = error;
        }
      }
      await gate.synced(current.keys());
      if (failure) throw failure;
    };
    const ended = async error => { for (const key of delivered.keys()) await this.#forget('config',this.#config(key,scope),error); };
    subscription.run(this.#transport,configs + '/stream',{...this.#scope(scope),pattern,...this.#reader,appId:this.#appId},
      {receive,disconnected:() => {},prepare:() => gate.start(),ended});
    return subscription;
  }

  register({service,ip,port,zone = 'DEFAULT',weight,metadata,takeoverTimeoutMs = 60000,onError,removeOnDisconnect,...scope}) {
    const address = {...this.#scope(scope),service,zone,ip,port};
    return new Registration(this.#transport,address,{weight,metadata,removeOnDisconnect},onError).start(takeoverTimeoutMs);
  }

  async discover(service, options) {
    const local = this.#localServices(this.#overrides?.current,service,options)?.get(service.trim());
    if (local) return local;
    const {data} = await this.#read('service',this.#service(service,options),query => this.#transport.request('GET',services + '/instances',{query}));
    return data.items.map(parseInstance);
  }

  #localServices(content, name, options) {
    if (!content) return;
    const {zones,availableOnly = true,...scope} = options ?? {};
    const usable = item => (!zones?.length || zones.includes(item.zone)) && (!availableOnly || item.weight > 0);
    return new Map([...content.matching('services',this.#scope(scope),name)].map(([service,items]) => [service,items.filter(usable)]));
  }

  watchService(service, handler, {onError,reconnectGraceMs = 10000,...options} = {}) {
    const subscription = new Subscription(onError);
    const gate = new Gate(this.#overrides,{find:content => this.#localServices(content,service,options),
      deliver:(_,items) => subscription.notify(handler,items),closed:() => subscription.closed});
    const view = new ServiceView(items => gate.live(service.trim(),items),reconnectGraceMs,this.#protect);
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
    const prepare = async () => {
      await gate.start();
      if (!this.#snapshots) return;
      // 节点没有响应时尽快使用快照，不必等到订阅超时。
      try { await this.#transport.request('GET',api + '/identity'); }
      catch (error) { if (error.retryable) await disconnected(); }
    };
    subscription.run(this.#transport,services + '/stream',{...address,appId:this.#appId,clientId:this.#reader.clientId},
      {receive,disconnected,prepare,ended:error => this.#forget('service',address,error)});
    return subscription;
  }

  watchServices(pattern, handler, {onError,reconnectGraceMs = 10000,...options} = {}) {
    const subscription = new Subscription(onError);
    const gate = new Gate(this.#overrides,{find:content => this.#localServices(content,pattern,options),
      deliver:(name,items) => subscription.notify(handler,name,items),closed:() => subscription.closed,gone:[]});
    const family = new ServiceFamily((name,items) => gate.live(name,items),reconnectGraceMs,this.#protect);
    const receive = async (name,data) => {
      if (name === 'service') return family.receive(data.service,data.items.map(parseInstance));
      if (name === 'services') {
        await family.keep(data.names);
        return gate.synced(data.names);
      }
      if (name === 'ping') return family.settle();
    };
    subscription.run(this.#transport,services + '/stream',
      {...this.#selection(options),pattern,appId:this.#appId,clientId:this.#reader.clientId},{receive,disconnected:() => family.lose(),prepare:() => gate.start()});
    return subscription;
  }

  #service(service, options) { return {...this.#selection(options),service}; }

  #selection({zones,availableOnly = true,...scope} = {}) {
    return {...this.#scope(scope),zones:zones?.length ? zones.join(',') : undefined,availableOnly};
  }

  static pick(instances) {
    const usable = instances.filter(item => item.enabled && item.weight > 0);
    let point = Math.random() * usable.reduce((sum,item) => sum + item.weight,0);
    return usable.find(item => (point -= item.weight) < 0) ?? usable.at(-1) ?? null;
  }
}

function parseConfig({namespaceId,...row}, capturedAt) {
  return Object.freeze({namespace:namespaceId,...row,capturedAt,local:false});
}

function labelText(labels = {}) {
  for (const text of Object.entries(labels).flat())
    if (typeof text !== 'string' || !text || text.length > 64 || text !== text.trim() || /[,=]/.test(text))
      throw new TypeError('标签名和值应为 1 到 64 个字符，不能有首尾空白、逗号或等号。');
  return Object.entries(labels).sort(([a],[b]) => a < b ? -1 : 1).map(pair => pair.join('=')).join(',') || undefined;
}
