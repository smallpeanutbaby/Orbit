'use strict';

// 使用 Node 内置的测试运行器和 Web API。注入请求函数后，无需启动服务或安装外部依赖。
const test = require('node:test');
const assert = require('node:assert/strict');
const {createOrbitApi} = require('../src/Orbit/wwwroot/api.js');

// 每个测试独立记录调用参数与会话状态，模拟响应按请求先后顺序消耗。
function fixture(...responses) {
  const calls = [];
  const state = {cluster:'', expired:false};
  const api = createOrbitApi({
    getCluster: () => state.cluster,
    onUnauthorized: () => { state.expired = true; },
    send: async (path, init) => {
      const url = new URL(path, 'https://orbit.test');
      const query = Object.fromEntries(url.searchParams);
      const body = init.body === undefined ? undefined : JSON.parse(init.body);
      calls.push({method:init.method, path:url.pathname, query, body, headers:init.headers});
      assert.equal(init.credentials, 'same-origin');
      assert.equal(init.headers['X-Orbit'], 'console');
      assert.equal(init.headers['Content-Type'], body ? 'application/json' : undefined);
      if (body) assert.deepEqual(query, {});
      assert.ok(responses.length, '出现未预期的额外请求');
      return responses.shift();
    }
  });
  return {api, calls, state};
}
const empty = () => new Response(null, {status:204});
const instance = {namespaceId:'lab', group:'core', service:'orders', zone:'east', ip:'::1', port:8081};
const key = {namespaceId:'lab', group:'core', key:'订单 & 费率+.yaml'};

test('登录与退出使用同一会话资源，凭据只放在登录请求体', async () => {
  const account = {username:'writer', role:'writer'};
  const {api,calls} = fixture(Response.json(account), empty());
  const credentials = {username:'writer',password:'测试值'};
  assert.deepEqual(await api.login(credentials),account);
  assert.equal(await api.logout(),undefined);
  assert.deepEqual(calls.map(c => [c.method,c.path,c.body,c.query]), [
    ['POST','/api/v1/session',credentials,{}],
    ['DELETE','/api/v1/session',undefined,{}]
  ]);
});

test('初次读取不指定集群，切换后选择在请求发送时生效', async () => {
  const {api,calls,state} = fixture(Response.json({clusterId:'alpha'}),Response.json([]),Response.json({}));
  assert.deepEqual(await api.overview('public'),{clusterId:'alpha'});
  assert.equal(calls[0].headers['X-Orbit-Cluster'],undefined);
  state.cluster = 'alpha';
  assert.deepEqual(await api.clusters(),[]);
  state.cluster = 'beta';
  await api.overview('演练 & 测试');
  assert.deepEqual(calls.map(c => [c.method,c.path,c.query,c.headers['X-Orbit-Cluster']]), [
    ['GET','/api/v1/overview',{namespaceId:'public'},undefined],
    ['GET','/api/v1/clusters',{},'alpha'],
    ['GET','/api/v1/overview',{namespaceId:'演练 & 测试'},'beta']
  ]);
});

test('命名空间保存与删除接受空的 204 响应', async () => {
  const {api,calls} = fixture(empty(),empty());
  await api.saveNamespace('lab','演练');
  await api.deleteNamespace('lab');
  assert.deepEqual(calls.map(c => [c.method,c.path,c.body,c.query]), [
    ['PUT','/api/v1/namespaces',{namespaceId:'lab',description:'演练'},{}],
    ['DELETE','/api/v1/namespaces',undefined,{namespaceId:'lab'}]
  ]);
});

test('注册发送原生 JSON，局部修改与注销都使用快照中的设置标记', async () => {
  const input = {...instance,weight:1.5,enabled:true,ephemeral:false,metadata:{version:'1.0'}};
  const snapshot = {...input,healthy:true,stateTag:'state-1',lastBeat:3};
  const patch = {weight:0,enabled:false};
  const {api,calls} = fixture(Response.json(snapshot,{status:201}),Response.json({...snapshot,...patch}),empty());
  assert.deepEqual(await api.registerInstance(input), snapshot);
  await api.updateInstance(snapshot,patch);
  await api.deleteInstance(snapshot);
  assert.deepEqual(calls.map(c => [c.method,c.path]), [
    ['POST','/api/v1/instances'],['PATCH','/api/v1/instances'],['DELETE','/api/v1/instances']
  ]);
  assert.deepEqual(calls[0].body,input);
  assert.deepEqual(calls[1].body,{...instance,...patch,expectedState:'state-1'});
  assert.deepEqual(calls[2].query,{...instance,port:'8081',expectedState:'state-1'});
  assert.equal(calls[2].body,undefined);
});

test('未提供实例标记时不向查询参数中写入空值', async () => {
  const {api,calls} = fixture(empty());
  await api.deleteInstance(instance);
  assert.deepEqual(calls[0].query,{...instance,port:'8081'});
});

test('历史按配置键提取 items，恢复保留原始换行与现有版本检查，删除不传正文', async () => {
  const content = 'size: 5\r\n';
  const old = {...key,format:'yaml',content,revision:1,modifiedAt:5000};
  const current = {...old,revision:9,content:'size: 10\r\n'};
  const {api,calls} = fixture(Response.json({items:[current,old]}),Response.json({...old,revision:10}),empty());
  const history = await api.configHistory(current);
  assert.deepEqual(history,[current,old]);
  const saved = await api.publishConfig(history[1],current.revision);
  await api.deleteConfig(saved);
  assert.deepEqual(calls.map(c => [c.method,c.path,c.body,c.query]), [
    ['GET','/api/v1/configs/history',undefined,key],
    ['PUT','/api/v1/configs',{...key,format:'yaml',content,expectedRevision:9},{}],
    ['DELETE','/api/v1/configs',undefined,{...key,expectedRevision:'10'}]
  ]);
});

test('配置新建保留版本 0，冲突返回服务端问题详情', async () => {
  const detail = '已有同名配置';
  const {api,calls} = fixture(Response.json({status:409,detail},{status:409}));
  await assert.rejects(api.publishConfig({...key,format:'text',content:''},0),{status:409,message:detail});
  assert.equal(calls[0].body.expectedRevision,0);
  assert.equal(calls[0].body.content,'');
});

test('登录失败留在表单内，读取快照时会话过期触发重新登录', async () => {
  const denied = () => Response.json({status:401,detail:'请登录'},{status:401});
  const {api,state} = fixture(denied(),denied());
  await assert.rejects(api.login({username:'reader',password:'测试值'}),{status:401});
  assert.equal(state.expired,false);
  await assert.rejects(api.overview('public'),{status:401});
  assert.equal(state.expired,true);
});
