// 本地应急文件。Orbit 不可用时，运维在文件中写入服务地址和配置并打开开关，应用不用重启就改用其中的内容。
import {createHash} from 'node:crypto';
import {closeSync, fstatSync, openSync, readFileSync} from 'node:fs';
import {resolve} from 'node:path';
import {parseInstance} from './registration.js';

const intervalMs = 1000, maxSize = 16 * 1024 * 1024;
// 修订号由内容计算，内容改变时随之改变。取值大于服务端分配的修订号，仍能精确表示。
const firstRevision = 2 ** 52;

const require = (valid, at, rule) => { if (!valid) throw new TypeError(`本地应急文件的 ${at} ${rule}。`); };
const isObject = value => typeof value === 'object' && value !== null && !Array.isArray(value);
const hash = text => createHash('sha256').update(text).digest();

function text(item, name, at, missing) {
  const value = item[name];
  if (value == null && missing !== undefined) return missing;
  require(typeof value === 'string' && value.trim(),`${at}.${name}`,'必须是非空字符串');
  return value.trim();
}

function items(parent, name, prefix = '') {
  const rows = parent[name] ?? [];
  require(Array.isArray(rows),prefix + name,'必须是数组');
  return rows.map((item,index) => {
    const at = `${prefix}${name}[${index}]`;
    require(isObject(item),at,'必须是对象');
    return [item,at];
  });
}

const scope = (item, at) => ({namespaceId:text(item,'namespaceId',at,'public'),group:text(item,'group',at,'DEFAULT_GROUP')});

function instance(item, at, owner) {
  const ip = text(item,'ip',at),port = item.port,weight = item.weight ?? 1,metadata = item.metadata ?? {};
  require(Number.isInteger(port) && port > 0 && port <= 65535,at + '.port','必须是 1 到 65535 的整数');
  require(Number.isFinite(weight) && weight >= 0,at + '.weight','必须是不小于零的数字');
  require(isObject(metadata) && Object.values(metadata).every(value => typeof value === 'string'),at + '.metadata','必须是值为字符串的对象');
  const zone = text(item,'zone',at,'DEFAULT');
  const stateTag = 'local-' + hash(JSON.stringify([zone,ip,port,weight,Object.entries(metadata).sort()])).toString('hex');
  return parseInstance({...owner,zone,ip,port,weight,enabled:true,healthy:true,ephemeral:false,metadata,stateTag});
}

function config(item, at, owner) {
  const {content} = item,key = text(item,'key',at);
  require(content != null,at + '.content','不能省略');
  // JSON 配置可以直接写成对象或数组，不必转义成字符串。
  const nested = typeof content === 'object';
  require(nested || typeof content === 'string',at + '.content','必须是字符串、对象或数组');
  require(nested || item.format != null,at + '.format','不能省略，须与 Orbit 中的格式相同');
  const format = text(item,'format',at,'json');
  require(!nested || format === 'json',at + '.format','在 content 为对象或数组时只能是 json');
  const body = nested ? JSON.stringify(content) : content;
  const {namespaceId,group} = owner;
  return Object.freeze({namespace:namespaceId,group,key,format,content:body,
    revision:firstRevision + hash(format + '\n' + body).readUIntBE(0,6),modifiedAt:0,capturedAt:null,local:true});
}

/** 文件的内容。各语言的 SDK 使用相同的格式和默认值。 */
class Content {
  active = false;
  services = [];
  configs = [];

  static parse(data) {
    let root;
    try { root = JSON.parse(data.toString('utf8').replace(/^\uFEFF/,'')); }
    catch (error) {
      // 原来的消息可能包含正文，只保留位置。
      const position = /position (\d+)/.exec(error.message)?.[1];
      throw new TypeError(`本地应急文件不是有效的 JSON${position ? `，第 ${position} 个字符附近有误` : ''}。`);
    }
    require(isObject(root),'根节点','必须是对象');
    require(root.enabled == null || typeof root.enabled === 'boolean','enabled','必须是 true 或 false');
    // 开关关闭时也检查全部内容，提前发现错误，不必等到故障时才知道文件不能使用。
    const content = new Content();
    for (const [item,at] of items(root,'services')) {
      const owner = {...scope(item,at),service:text(item,'service',at)};
      require(item.instances != null,at + '.instances','不能省略，没有可用的实例时写空数组');
      content.#add(content.services,owner,owner.service,items(item,'instances',at + '.').map(([row,place]) => instance(row,place,owner)),at,'服务');
    }
    for (const [item,at] of items(root,'configs')) {
      const owner = scope(item,at),value = config(item,at,owner);
      content.#add(content.configs,owner,value.key,value,at,'配置');
    }
    content.active = root.enabled === true;
    return content.active ? content : none;
  }

  #add(table, owner, name, value, at, kind) {
    require(!table.some(row => row.name === name && row.group === owner.group && row.namespaceId === owner.namespaceId),at,`与前面的${kind} ${name} 重复`);
    table.push({namespaceId:owner.namespaceId,group:owner.group,name,value});
  }

  /** 名称符合模式的内容，只有星号有特殊含义。没有星号时只匹配这一个名称。 */
  matching(kind, {namespaceId,group}, name) {
    if (!this.active) return new Map();
    const parts = name.trim().split('*').map(part => part.replace(/[.+?^${}()|[\]\\]/g,'\\$&'));
    const pattern = new RegExp(`^${parts.join('.*')}$`,'s');
    return new Map(this[kind].filter(row => row.namespaceId === namespaceId && row.group === group && pattern.test(row.name))
      .map(row => [row.name,row.value]));
  }
}

const none = new Content();

/** 读取应急文件，最多每秒检查一次。文件不存在表示没有开启，之后出现时自动读取。 */
export class Overrides {
  #path;
  #content = none;
  #accepted;
  // 文件可能正在写入，连续两次读到相同的内容才认定它确实无效或已经删除。
  #suspect;
  #rejected;
  #checked = performance.now();
  #gates = new Set();
  #timer;

  constructor(path) {
    this.#path = resolve(path);
    this.#accepted = this.#load();
    if (this.#accepted !== null) this.#content = Content.parse(this.#accepted);
    if (this.#content.active) this.#report();
  }

  get current() {
    if (performance.now() - this.#checked >= intervalMs) {
      this.#checked = performance.now();
      this.#check();
    }
    return this.#content;
  }

  #load() {
    let file;
    try { file = openSync(this.#path,'r'); }
    catch (error) { if (error.code === 'ENOENT') return null; throw error; }
    try {
      require(fstatSync(file).size <= maxSize,'大小','不能超过 16 MiB');
      return readFileSync(file);
    } finally { closeSync(file); }
  }

  #check() {
    const same = (left, right) => left === right || Boolean(left && right && left.equals(right));
    let data,content,problem;
    try {
      data = this.#load();
      if (same(data,this.#accepted)) {
        this.#suspect = this.#rejected = undefined;
        return;
      }
      content = data === null ? none : Content.parse(data);
    } catch (error) { problem = error; }
    if (data === null || problem) {
      const settled = this.#suspect && same(this.#suspect.data,data);
      this.#suspect = {data};
      if (!settled) return;
    }
    if (problem) {
      // 同样的错误只报告一次。
      if (!this.#rejected || !same(this.#rejected.data,data)) console.error(`本地应急文件 ${this.#path} 无法使用，保持原来的状态。${problem.message}`);
      this.#rejected = {data};
      return;
    }
    const previous = this.#content;
    this.#content = content;
    this.#accepted = data;
    this.#suspect = this.#rejected = undefined;
    if (previous.active || content.active) this.#report();
  }

  #report() {
    const {active,services,configs} = this.#content;
    console.warn(active ? `正在使用本地应急文件 ${this.#path}，包含 ${services.length} 个服务和 ${configs.length} 个配置`
      : '本地应急文件已经关闭，恢复使用 Orbit 中的内容');
  }

  /** 文件变化后通知各个订阅。没有订阅时不保留定时器。 */
  watch(gate) {
    this.#gates.add(gate);
    this.#timer ??= setInterval(() => {
      const content = this.current;
      for (const item of this.#gates) {
        if (item.closed) this.#gates.delete(item);
        else item.refresh(content);
      }
      if (this.#gates.size) return;
      clearInterval(this.#timer);
      this.#timer = undefined;
    },intervalMs);
  }
}

/**
 * 一个订阅的出口。文件中有内容时通知文件中的内容，同时记住 Orbit 的最新内容，关闭开关后立即恢复。
 * 按模式订阅时各个名称互不影响。没有设置应急文件时直接通知。
 */
export class Gate {
  #overrides;
  #find;
  #deliver;
  #closed;
  #gone;
  #content = none;
  #local = new Map();
  #live = new Map();
  // Orbit 中存在的名称，只用于按模式订阅，收到列表之前为空值。
  #names;
  // 已经从文件中移除，还没有收到 Orbit 的内容，此前继续使用文件中的内容。
  #waiting = new Set();
  #turn = Promise.resolve();

  constructor(overrides, {find,deliver,closed,gone = null}) {
    [this.#overrides,this.#find,this.#deliver,this.#closed,this.#gone] = [overrides,find,deliver,closed,gone];
  }

  get closed() { return this.#closed(); }

  async start() {
    if (!this.#overrides) return;
    await this.refresh(this.#overrides.current);
    this.#overrides.watch(this);
  }

  // 前一次通知结束后才开始下一次，顺序与变化一致。通知中的异常已经由订阅处理。
  #next(action) { return this.#turn = this.#turn.then(action); }

  refresh(content) {
    return this.#next(async () => {
      if (content === this.#content) return;
      this.#content = content;
      const previous = this.#local;
      this.#local = this.#find(content);
      for (const key of previous.keys()) this.#waiting.add(key);
      for (const key of this.#local.keys()) this.#waiting.delete(key);
      for (const [key,value] of this.#local)
        if (!previous.has(key) || version(previous.get(key)) !== version(value)) await this.#deliver(key,value);
      await this.#settle();
    });
  }

  /** Orbit 中的内容有变化。 */
  live(key, value) {
    if (!this.#overrides) return this.#deliver(key,value);
    return this.#next(async () => {
      this.#live.set(key,value);
      if (this.#names) {
        if (version(value)) this.#names.add(key);
        else {
          this.#names.delete(key);
          this.#live.delete(key);
        }
      }
      if (this.#local.has(key)) return;
      this.#waiting.delete(key);
      await this.#deliver(key,value);
    });
  }

  /** 收到了 Orbit 中全部的名称。 */
  synced(names) {
    if (!this.#overrides) return;
    return this.#next(() => {
      this.#names = new Set(names);
      return this.#settle();
    });
  }

  async #settle() {
    for (const key of [...this.#waiting]) {
      if (!this.#live.has(key) && !(this.#names && !this.#names.has(key))) continue;
      this.#waiting.delete(key);
      await this.#deliver(key,this.#live.has(key) ? this.#live.get(key) : this.#gone);
    }
  }
}

// 用于比较两次内容是否相同，不存在的配置和空列表为空字符串。
const version = value => Array.isArray(value) ? value.map(item => item.stateTag).join() : String(value?.revision ?? '');
