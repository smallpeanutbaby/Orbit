import {OrbitError} from './errors.js';
import {parseInstance, Registration} from './registration.js';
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

  constructor({nodes,username,password,namespace = 'public',group = 'DEFAULT_GROUP',clientId,labels,appId,timeoutMs = 5000}) {
    this.#transport = new Transport(nodes,username,password,timeoutMs);
    this.#scope = ({namespace:ns = namespace,group:g = group} = {}) => ({namespaceId:ns,group:g});
    this.#reader = {clientId,labels:labelText(labels)};
    this.#appId = appId;
  }

  async getConfig(key, options) {
    const query = {...this.#scope(options),key,...this.#reader};
    let best;
    for (const _ of this.#transport.nodes) {
      let result;
      try { result = await this.#transport.request('GET',configs,{query}); }
      catch (error) {
        if (best && error.retryable) break;
        throw error;
      }
      const config = parseConfig(result.data,result.capturedAt);
      if (config.capturedAt === null) return config;
      // 可能只有这个节点连不上数据库，先问其他节点。
      if (!best || config.capturedAt > best.capturedAt) best = config;
      this.#transport.preferNext();
    }
    return best;
  }

  async putConfig(key, content, {format = 'text',expectedRevision,...scope} = {}) {
    const body = {...this.#scope(scope),key,content,format,expectedRevision};
    return parseConfig((await this.#transport.request('PUT',configs,{body})).data,null);
  }

  async deleteConfig(key, {expectedRevision,...scope} = {}) {
    await this.#transport.request('DELETE',configs,{query:{...this.#scope(scope),key,expectedRevision}});
  }

  watchConfig(key, handler, {onError,...scope} = {}) {
    const subscription = new Subscription(onError);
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
      const config = data.revision ? await read() : null;
      if (config?.capturedAt && config.revision !== data.revision) throw new OrbitError(0,null,'只读到了旧副本，稍后重试。');
      await deliver(config);
    };
    // 启动时数据库不可用则先使用服务端保留的副本，订阅继续在后台重连。
    const disconnected = async () => {
      if (delivered !== null) return;
      try {
        const config = await read();
        if (config) await deliver(config);
      } catch (error) { if (!(error instanceof OrbitError)) throw error; }
    };
    subscription.run(this.#transport,configs + '/stream',{...this.#scope(scope),key,appId:this.#appId,...this.#reader},receive,disconnected);
    return subscription;
  }

  register({service,ip,port,zone = 'DEFAULT',weight,metadata,takeoverTimeoutMs = 60000,onError,...scope}) {
    const address = {...this.#scope(scope),service,zone,ip,port};
    return new Registration(this.#transport,address,{weight,metadata},onError).start(takeoverTimeoutMs);
  }

  async discover(service, options) {
    const {data} = await this.#transport.request('GET',services + '/instances',{query:this.#service(service,options)});
    return data.items.map(parseInstance);
  }

  watchService(service, handler, {onError,reconnectGraceMs = 10000,...options} = {}) {
    const subscription = new Subscription(onError);
    const view = new ServiceView(items => subscription.notify(handler,items),reconnectGraceMs);
    const receive = (name,data) => name === 'service' ? view.receive(data.items.map(parseInstance)) : view.settle();
    subscription.run(this.#transport,services + '/stream',
      {...this.#service(service,options),appId:this.#appId,clientId:this.#reader.clientId},receive,() => view.lose());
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
