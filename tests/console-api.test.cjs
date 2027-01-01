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

test('首次读取由服务端选择授权范围，分页审计保留命名空间和数字游标', async () => {
  const {api,calls} = fixture(Response.json({namespaceId:'dev'}), Response.json({items:[]}),
    Response.json({items:[]}), Response.json({}), empty());
  const scope = await api.overview();
  await api.audit(scope.namespaceId);
  await api.audit(scope.namespaceId,49);
  await api.alerts();
  await api.retire('edge-1');
  assert.deepEqual(calls.map(c => [c.method,c.path,c.query]), [
    ['GET','/api/v1/overview',{}],
    ['GET','/api/v1/audit',{namespaceId:'dev',pageSize:'50'}],
    ['GET','/api/v1/audit',{namespaceId:'dev',pageSize:'50',before:'49'}],
    ['GET','/api/v1/alerts',{}],
    ['DELETE','/api/v1/nodes',{nodeId:'edge-1'}]
  ]);
});

test('账号更改以版本为条件，轮换和撤销时不重发凭据', async () => {
  const profile = {username:'svc-api',kind:'service',version:7,hasCredential:true,
    grants:[{namespaceId:'ops',resource:'config',group:'*',name:'api',access:'read'}]};
  const {api,calls} = fixture(Response.json({account:profile,token:'once'}),Response.json(profile),
    Response.json({}),Response.json(profile));
  const issued = await api.createAccount(profile);
  assert.equal(issued.token,'once');
  await api.updateAccount(profile,false,profile.grants);
  await api.rotate(profile);
  await api.revoke(profile);
  assert.deepEqual(calls.map(c => [c.method,c.path,c.body]), [
    ['POST','/api/v1/accounts',{username:'svc-api',kind:'service',grants:profile.grants}],
    ['PUT','/api/v1/accounts/svc-api',{version:7,grants:profile.grants,enabled:false}],
    ['POST','/api/v1/accounts/svc-api/rotate',{version:7}],
    ['POST','/api/v1/accounts/svc-api/revoke',{version:7}]
  ]);
});

test('角色变更提交当前版本，账号可以只绑定角色', async () => {
  const grants = [{namespaceId:'shop',resource:'config',group:'*',name:'*',access:'write'}];
  const role = {name:'order-editor',description:'订单',grants,version:'v1',accounts:['lin']};
  const {api,calls} = fixture(Response.json({items:[role]}),Response.json(role,{status:201}),Response.json(role),
    new Response(null,{status:204}),Response.json({}),Response.json({}));
  await api.roles();
  await api.createRole(role);
  await api.updateRole(role,'新说明',grants);
  await api.deleteRole(role);
  await api.createAccount({username:'lin',kind:'person',grants:[],roles:['order-editor']});
  await api.updateAccount({username:'lin',version:'v2'},true,grants,[]);
  assert.deepEqual(calls.map(c => [c.method,c.path + (c.query.version ? '?version=' + c.query.version : ''),c.body]), [
    ['GET','/api/v1/roles',undefined],
    ['POST','/api/v1/roles',{name:'order-editor',description:'订单',grants}],
    ['PUT','/api/v1/roles/order-editor',{version:'v1',description:'新说明',grants}],
    ['DELETE','/api/v1/roles/order-editor?version=v1',undefined],
    ['POST','/api/v1/accounts',{username:'lin',kind:'person',grants:[],roles:['order-editor']}],
    ['PUT','/api/v1/accounts/lin',{version:'v2',enabled:true,grants,roles:[]}]
  ]);
});

test('申请保留原始正文、比例和基线，删除申请省略正文，审批参数通过查询串传递', async () => {
  const config = {...key,format:'text',content:'hello\r\n',revision:8};
  const {api,calls} = fixture(Response.json(config),Response.json({}),Response.json({}),Response.json({}));
  await api.config(config);
  await api.propose(config,8,{percentage:10,targets:{ips:['10.0.1.8'],labels:{}}});
  await api.propose(config,8,undefined,true);
  await api.decide({namespaceId:'lab',id:20}, 'promote');
  assert.deepEqual(calls[0].query,key);
  assert.deepEqual(calls[1].body,{...key,format:'text',content:'hello\r\n',expectedRevision:8,percentage:10,
    targets:{ips:['10.0.1.8'],labels:{}},delete:false});
  assert.deepEqual(calls[2].body,{...key,format:'text',expectedRevision:8,percentage:100,delete:true});
  assert.equal(calls[3].method,'POST');
  assert.equal(calls[3].path,'/api/v1/configs/releases/20/promote');
  assert.deepEqual(calls[3].query,{namespaceId:'lab'});
  assert.equal(calls[3].body,undefined);
});

test('导入仅使用选定的目标空间，回收站找回要求当前键不存在', async () => {
  const items = [{group:'core',key:'yaml',content:'',format:'text',expectedRevision:0}];
  const {api,calls} = fixture(Response.json({namespaceId:'from',items},{headers:{'X-Orbit-Total':'242'}}),
    Response.json({imported:1}),Response.json({}),Response.json({}));
  const output = await api.exportPage('from',3);
  assert.equal(output.total,242);
  await api.importConfigs('to',output.items);
  await api.archive('to',1);
  await api.restore(key,12,0);
  assert.deepEqual(calls[0].query,{namespaceId:'from',page:'3',pageSize:'100'});
  assert.deepEqual(calls[1].body,{namespaceId:'to',items});
  assert.deepEqual(calls[2].query,{namespaceId:'to',page:'1',pageSize:'50',deleted:'true'});
  assert.deepEqual(calls[3].body,{...key,expectedRevision:0,revision:12});
});

const {hasAccess,pageVisible,releaseActions,mayApprove} = require('../src/Orbit/wwwroot/access.js');

test('跨资源授权按目标判断，元数据账号不显示配置正文和高权限导航', () => {
  const user = {username:'ops',role:'writer',namespaceId:'lab',grants:[
    {namespaceId:'lab',resource:'config',group:'core',name:'*',access:'metadata'},
    {namespaceId:'lab',resource:'service',group:'*',name:'orders',access:'write'},
    {namespaceId:'prod',resource:'config',group:'*',name:'*',access:'write'}
  ]};
  assert.equal(pageVisible(user,'configs'),true);
  for (const page of ['accounts','nodes','events','releases','archive']) assert.equal(pageVisible(user,page),false);
  assert.equal(hasAccess(user,'config','read',key),false);
  assert.equal(hasAccess(user,'config','write',key),false);
  assert.equal(hasAccess(user,'service','write',instance),true);
  assert.equal(hasAccess(user,'service','write',{...instance,service:'another'}),false);
  assert.equal(hasAccess(user,'config','write',{...key,namespaceId:'prod'}),true);
  assert.equal(pageVisible({role:'admin',authEnabled:false},'accounts'),false);
  assert.equal(pageVisible({role:'admin',authEnabled:true},'accounts'),true);
});

test('发布审批排除作者和已结束的申请，灰度审核人允许全量发布和撤销', () => {
  const admin = {role:'admin',username:'admin'};
  const release = {author:'writer',status:'pending'};
  assert.deepEqual(releaseActions(admin,release),['approve','reject']);
  assert.deepEqual(releaseActions(admin,{...release,author:'admin'}),['cancel']);
  assert.deepEqual(releaseActions(admin,{...release,status:'canary',reviewer:'admin'}),['promote','cancel']);
  assert.deepEqual(releaseActions(admin,{...release,status:'published'}),[]);
});

test('审批授权只作用于命中的配置，写入与审批互不包含', () => {
  const rule = {namespaceId:'lab',resource:'config',group:'core',name:'*',access:'approve'};
  const approver = {username:'li',role:'approver',namespaceId:'lab',grants:[rule]};
  const release = {...key,namespaceId:'lab',group:'core',author:'wang',status:'pending'};
  assert.equal(pageVisible(approver,'releases'),true);
  assert.equal(hasAccess(approver,'config','read',release),true);
  assert.equal(hasAccess(approver,'config','write',release),false);
  assert.deepEqual(releaseActions(approver,release),['approve','reject']);
  assert.deepEqual(releaseActions(approver,{...release,status:'canary',reviewer:'li'}),['promote','cancel']);
  assert.deepEqual(releaseActions(approver,{...release,status:'canary',reviewer:'admin'}),['promote']);
  for (const other of [{namespaceId:'prod'},{group:'other'}]) {
    assert.equal(mayApprove(approver,{...release,...other}),false);
    assert.deepEqual(releaseActions(approver,{...release,...other}),[]);
  }
  const writer = {...approver,role:'writer',grants:[{...rule,access:'write'}]};
  assert.deepEqual(releaseActions(writer,release),[]);
  assert.deepEqual(releaseActions(writer,{...release,author:'li'}),['cancel']);
  const both = {...writer,grants:[...writer.grants,rule]};
  assert.deepEqual(releaseActions(both,release),['approve','reject']);
  assert.deepEqual(releaseActions(both,{...release,author:'li'}),['cancel']);
  assert.deepEqual(releaseActions({role:'writer',username:'writer'},release),[]);
});

const {fetchCatalog} = require('../src/Orbit/wwwroot/catalog.js');

test('精简概览保留账号默认空间，目录按精确分组和键名子串请求服务端分页', async () => {
  const {api,calls} = fixture(Response.json({namespaceId:'lab'}),Response.json({items:[key],total:16}));
  const scope = await api.overview(undefined,true);
  const result = await fetchCatalog(api,scope.namespaceId,1,{group:' core ',key:' & 费率 '},() => true);
  assert.deepEqual(calls[0].query,{compact:'true'});
  assert.equal(calls[1].path,'/api/v1/configs/list');
  assert.deepEqual(calls[1].query,{namespaceId:'lab',page:'2',pageSize:'15',group:'core',key:'& 费率'});
  assert.deepEqual(result,{items:[key],total:16,totalPages:2,index:1});
});

test('删除末页最后一项后自动回到有效页，空筛选字段不会发送', async () => {
  const {api,calls} = fixture(Response.json({items:[],total:1}),Response.json({items:[key],total:1}));
  const current = await fetchCatalog(api,'lab',1,{group:'',key:' ',content:' '},() => true);
  assert.equal(current.index,0);
  assert.deepEqual(current.items,[key]);
  assert.deepEqual(calls.map(c => c.query),[
    {namespaceId:'lab',page:'2',pageSize:'15'},
    {namespaceId:'lab',page:'1',pageSize:'15'}
  ]);
});

test('正文按原文查找，批量删除带上列表中的修订号，说明与正文分开保存', async () => {
  const {api,calls} = fixture(Response.json({items:[],total:0}),Response.json({deleted:1}),Response.json({}));
  await fetchCatalog(api,'lab',0,{group:'',content:'  timeout: 3'},() => true);
  assert.deepEqual(calls[0].query,{namespaceId:'lab',page:'1',pageSize:'15',content:'  timeout: 3'});
  await api.deleteConfigs('lab',[{...key,namespaceId:'lab',revision:7,description:'不提交'}]);
  assert.equal(calls[1].path,'/api/v1/configs/delete');
  assert.deepEqual(calls[1].body,{namespaceId:'lab',items:[{group:key.group,key:key.key,expectedRevision:7}]});
  await api.describeConfig({...key,revision:7,content:'不提交'},'');
  assert.equal(calls[2].method,'PUT');
  assert.deepEqual(calls[2].body,{namespaceId:key.namespaceId,group:key.group,key:key.key,description:''});
});

test('筛选请求过期时停止自动回页，避免覆盖切换后的数据', async () => {
  const {api,calls} = fixture(Response.json({items:[],total:1}));
  assert.equal(await fetchCatalog(api,'lab',4,{},() => false),null);
  assert.equal(calls.length,1);
});
