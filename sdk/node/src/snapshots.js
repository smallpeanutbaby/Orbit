import {createCipheriv, createDecipheriv, createHash, createHmac, randomBytes, randomUUID} from 'node:crypto';
import {mkdirSync} from 'node:fs';
import {readFile, rename, rm, writeFile} from 'node:fs/promises';
import {join, resolve} from 'node:path';

// 内容没有变化时，每分钟最多更新一次快照的时间。
const refreshMs = 60_000;
const outage = new Set([0,429,502,503,504]);
const revoked = new Set([401,403,404]);

/** 加密的本地快照。每个查询保存为一个文件，文件名和内容都不能看出配置键、服务名和值。 */
export class Snapshots {
  #folder;
  #key;
  #owner;
  #last = 0;
  // 每个文件最后一次变更的序号、内容摘要和写入时间。
  #written = new Map();
  // 文件操作逐个执行，删除之后不会再被较早的保存写回。
  #work = Promise.resolve();

  constructor(folder, nodes, username, password) {
    if (!password) throw new TypeError('离线快照用账号的密码加密，请提供账号和密码。');
    this.#folder = resolve(folder);
    mkdirSync(this.#folder,{recursive:true,mode:0o700});
    this.#key = createHmac('sha256',password).update('orbit-snapshot').digest();
    this.#owner = [[...nodes].sort(),username];
  }

  /** 执行一次读取并保存结果。连不上 Orbit 时返回快照及其时间，无权访问或已不存在时删除快照。 */
  async read(kind, query, fetch) {
    const ticket = this.ticket();
    let result;
    try { result = await fetch(); }
    catch (error) {
      if (revoked.has(error.status)) await this.drop(kind,query);
      const saved = outage.has(error.status) ? await this.load(kind,query) : null;
      if (!saved) throw error;
      return saved;
    }
    // 服务端的副本可能比本地快照旧，不保存。
    if (result.capturedAt === null) await this.save(kind,query,result.data,ticket);
    return result;
  }

  /** 在读取之前取得，用于避免较慢的旧结果覆盖后来的内容。 */
  ticket() { return ++this.#last; }

  save(kind, query, data, ticket) {
    const name = this.#name(kind,query),content = JSON.stringify(data);
    const digest = createHash('sha256').update(content).digest('hex');
    return this.#run('保存',async () => {
      const last = this.#written.get(name);
      if (last && (last.ticket > ticket || last.digest === digest && performance.now() - last.at < refreshMs)) return;
      const nonce = randomBytes(12),cipher = createCipheriv('aes-256-gcm',this.#key,nonce).setAAD(Buffer.from(name));
      const text = `{"capturedAt":${Date.now()},"value":${content}}`;
      const parts = [nonce,cipher.update(text,'utf8'),cipher.final(),cipher.getAuthTag()];
      // 写完后整体替换，进程中断不会留下半份快照。
      const temporary = join(this.#folder,randomUUID());
      try {
        await writeFile(temporary,Buffer.concat(parts),{mode:0o600,flag:'wx'});
        await rename(temporary,join(this.#folder,name));
      } catch (error) {
        await rm(temporary,{force:true});
        throw error;
      }
      this.#written.set(name,{ticket,digest,at:performance.now()});
    });
  }

  /** 返回内容和取得内容的时间。文件不存在、已损坏或由其他账号写入时返回 null。 */
  async load(kind, query) {
    const name = this.#name(kind,query);
    try {
      const data = await readFile(join(this.#folder,name));
      const cipher = createDecipheriv('aes-256-gcm',this.#key,data.subarray(0,12)).setAAD(Buffer.from(name)).setAuthTag(data.subarray(-16));
      const text = Buffer.concat([cipher.update(data.subarray(12,-16)),cipher.final()]).toString();
      const {capturedAt,value} = JSON.parse(text);
      return {data:value,capturedAt};
    } catch (error) {
      if (error.code !== 'ENOENT') console.warn('无法读取 Orbit 离线快照：' + error.message);
      return null;
    }
  }

  drop(kind, query) {
    const name = this.#name(kind,query),ticket = this.ticket();
    return this.#run('删除',async () => {
      this.#written.set(name,{ticket});
      await rm(join(this.#folder,name),{force:true});
    });
  }

  // 磁盘故障不影响已经成功的读取。
  #run(action, work) {
    return this.#work = this.#work.then(work).catch(error => console.warn(`无法${action} Orbit 离线快照：${error.message}`));
  }

  #name(kind, query) {
    const fields = Object.entries(query).filter(([,value]) => value !== undefined && value !== null).sort(([a],[b]) => a < b ? -1 : 1);
    return createHmac('sha256',this.#key).update(JSON.stringify([this.#owner,kind,fields])).digest('hex') + '.orbit';
  }
}
