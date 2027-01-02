// 由 tests/sdks.py 启动。逐行读取 JSON 命令，把结果和通知逐行写到标准输出。
import {createInterface} from 'node:readline';
import {OrbitClient, OrbitError} from '../src/client.js';

const write = row => process.stdout.write(JSON.stringify(row) + '\n');
const config = value => value && {content:value.content,revision:value.revision,format:value.format,copied:value.capturedAt !== null,local:value.local};
const instances = items => items.map(({address,zone,weight,healthy}) => ({address,zone,weight,healthy}));
const failure = error => ({status:error.status ?? -1,code:error.code ?? null});
const handles = new Map();
let client;

const operations = {
  get: async a => config(await client.getConfig(a.key)),
  put: async a => config(await client.putConfig(a.key,a.content,{format:a.format,expectedRevision:a.expected})),
  delete: a => client.deleteConfig(a.key),
  discover: async a => instances(await client.discover(a.service,{zones:a.zones})),
  pick: async a => {
    const found = await client.discover(a.service),counts = {};
    for (let i = 0; i < a.times; i++) {
      const {address} = OrbitClient.pick(found);
      counts[address] = (counts[address] ?? 0) + 1;
    }
    return counts;
  },
  watch: a => { handles.set(a.name,client.watchConfig(a.key,value => write({event:'config',name:a.name,value:config(value)}),{onError:report(a)})); },
  follow: a => { handles.set(a.name,client.watchService(a.service,items => write({event:'service',name:a.name,value:instances(items)}),
    {reconnectGraceMs:(a.grace ?? 10) * 1000,onError:report(a)})); },
  watchAll: a => { handles.set(a.name,client.watchConfigs(a.key,(key,value) => write({event:'config',name:a.name,value:[key,config(value)]}),
    {onError:report(a)})); },
  followAll: a => { handles.set(a.name,client.watchServices(a.service,(service,items) => write({event:'service',name:a.name,value:[service,instances(items)]}),
    {reconnectGraceMs:(a.grace ?? 10) * 1000,onError:report(a)})); },
  register: async a => { handles.set(a.name,await client.register({service:a.service,ip:a.ip,port:a.port,zone:a.zone,weight:a.weight,
    metadata:a.metadata,takeoverTimeoutMs:(a.takeover ?? 0) * 1000,onError:report(a),removeOnDisconnect:a.linked})); },
  check: a => {
    try { new OrbitClient({nodes:'http://127.0.0.1',overrideFile:a.path}); }
    catch (error) { return error.message; }
  },
  close: a => handles.get(a.name).close()
};
const report = ({name}) => error => write({event:'error',name,...failure(error)});

for await (const line of createInterface({input:process.stdin})) {
  const command = JSON.parse(line);
  if (!client) {
    client = new OrbitClient({...command,timeoutMs:2000});
    write({event:'ready'});
    continue;
  }
  try { write({id:command.id,result:await operations[command.op](command) ?? null}); }
  catch (error) {
    if (!(error instanceof OrbitError)) throw error;
    write({id:command.id,error:failure(error)});
  }
}
process.exit(0);
