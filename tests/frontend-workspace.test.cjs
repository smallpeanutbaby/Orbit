'use strict';

// 这些用例复用控制台正在发送的请求和视图计算方法。只替换网络传输，不生成可用凭据。
const test = require('node:test');
const assert = require('node:assert/strict');
const {createOrbitApi} = require('../src/Orbit/wwwroot/api.js');
const {applicationNeighbors,matchingApplications} = require('../src/Orbit/wwwroot/applications.js');
const {distinctResources} = require('../src/Orbit/wwwroot/relations.js');
const {pageVisible,cloneTargets,canaryScope,describeTargets} = require('../src/Orbit/wwwroot/access.js');
const {groupServices,batchItems,attachOverrides,overridePatch} = require('../src/Orbit/wwwroot/services.js');
const {quotaValue} = require('../src/Orbit/wwwroot/config-tools.js');

function capture() {
  const calls = [];
  const api = createOrbitApi({
    getCluster: () => 'north',
    send: async (path,init) => {
      const url = new URL(path,'https://orbit.test');
      assert.equal(init.headers['X-Orbit-Cluster'],'north');
      calls.push({method:init.method,path:url.pathname,
        query:Object.fromEntries(url.searchParams),body:init.body && JSON.parse(init.body)});
      return init.method === 'DELETE' ? new Response(null,{status:204}) : Response.json({});
    }
  });
  return {api,calls};
}

const orders = {
  namespaceId:'prod',code:'orders',name:'订单中心',owner:'小周',team:'交易平台',version:'1.0',description:'',
  services:[{group:'trade',service:'checkout'}],configs:[{group:'public',key:'limits.yaml'}],
  accounts:['checkout-api'],dependsOn:['payment','missing']
};

test('应用保存仅提交声明字段，编辑和删除以读取时的状态标记为条件', async () => {
  const {api,calls} = capture();
  const previous = {...orders,stateTag:'saved-1',updatedAt:500,instances:[],token:'ignored'};
  await api.applications('prod');
  await api.application('prod','orders');
  await api.saveApplication(orders);
  await api.saveApplication(previous);
  await api.deleteApplication(previous);
  assert.deepEqual(calls.map(c => [c.method,c.path]),[
    ['GET','/api/v1/applications'],['GET','/api/v1/applications/orders'],
    ['PUT','/api/v1/applications'],['PUT','/api/v1/applications'],['DELETE','/api/v1/applications/orders']
  ]);
  assert.deepEqual(calls[1].query,{namespaceId:'prod'});
  assert.deepEqual(calls[2].body,orders);
  assert.deepEqual(calls[3].body,{...orders,expectedState:'saved-1'});
  assert.deepEqual(calls[4].query,{namespaceId:'prod',expectedState:'saved-1'});
});

test('拓扑保留双向依赖，隐藏未授权的节点和依赖边', () => {
  const payment = {code:'payment'},app = {code:'mobile'};
  const detail = {application:orders,dependents:['mobile','payment','missing']};
  assert.deepEqual(applicationNeighbors(detail,[orders,app,payment]),{
    upstream:[app,payment],downstream:[payment]
  });
});

test('应用检索覆盖业务标识和关联资源，团队筛选始终生效', () => {
  for (const term of [' Orders ','订单','小周','CHECKOUT','limits.yaml','平台']) {
    assert.deepEqual(matchingApplications([orders],term,'交易平台'),[orders]);
    assert.deepEqual(matchingApplications([orders],term,'结算'),[]);
  }
  assert.deepEqual(matchingApplications([orders],'checkout-api',''),[]);
});

test('同服务不同实例只提供一个关联选项，分组分隔符不能造成合并', () => {
  const first = {group:'A/B',service:'C'},second = {group:'A',service:'B/C'};
  const rows = [{...first,port:1234},{...first,port:2345},second];
  assert.deepEqual(distinctResources(rows,'service'),[first,second]);
  assert.deepEqual(distinctResources([{group:'G',key:'K',content:'ignored'}],'key'),[{group:'G',key:'K'}]);
});

test('连接列表与共识信息仅供管理员，精确匹配服务、配置与应用编码', async () => {
  for (const role of ['writer','reader','admin']) {
    for (const page of ['subscriptions','nodes']) assert.equal(pageVisible({role},page),role === 'admin');
    assert.equal(pageVisible({role},'applications'),true);
  }
  const {api,calls} = capture();
  await api.subscriptions('prod',1,{appId:'orders',kind:'',group:'',name:''});
  await api.subscriptions('lab',3,{kind:'config',group:'A+B',name:'超时&重试',namespaceId:'ignored',page:7});
  await api.consensus();
  assert.equal(calls[0].path,'/api/v1/subscriptions');
  assert.deepEqual(calls[0].query,{namespaceId:'prod',page:'1',pageSize:'50',appId:'orders'});
  assert.deepEqual(calls[1].query,{namespaceId:'lab',page:'3',pageSize:'50',kind:'config',group:'A+B',name:'超时&重试'});
  assert.equal(calls[2].path,'/api/v1/consensus');
});

const source = {namespaceId:'dev',group:'trade',key:'time.yaml',revision:42,content:'ignored'};
test('克隆分别判断源读取和目标写入权限，优先列出其他环境', () => {
  const config = {resource:'config',group:'*',name:'*'};
  const profile = {role:'writer',namespaceId:'dev',grants:[
    {...config,namespaceId:'dev',access:'read'}, {...config,namespaceId:'stage',access:'write'},
    {...config,namespaceId:'prod',access:'metadata'}
  ]};
  const spaces = ['dev','stage','prod'];
  assert.deepEqual(cloneTargets(profile,source,spaces),['stage']);
  profile.grants[0].access = 'metadata';
  assert.deepEqual(cloneTargets(profile,source,spaces),[]);
  assert.deepEqual(cloneTargets({role:'admin'},source,spaces),['stage','prod','dev']);
  assert.deepEqual(cloneTargets({role:'admin',requireApproval:true},source,spaces),['stage','prod','dev']);
  assert.deepEqual(cloneTargets({role:'reader'},source,spaces),[]);
});

test('克隆不传配置正文，保留源修订，覆盖时显式指定目标版本', async () => {
  const {api,calls} = capture();
  const target = {namespaceId:'stage',group:'app',key:'timeout.yaml',content:'old'};
  await api.cloneConfig(source,target);
  await api.cloneConfig(source,target,8);
  assert.equal(calls[0].path,'/api/v1/configs/clone');
  assert.deepEqual(calls[0].body,{namespaceId:'dev',group:'trade',key:'time.yaml',sourceRevision:42,
    targetNamespaceId:'stage',targetGroup:'app',targetKey:'timeout.yaml',expectedRevision:0});
  assert.deepEqual(calls[1].body,{...calls[0].body,expectedRevision:8});
});

test('配置容量允许解除上限，拒绝低于用量、空输入或超过整数精度的配额', async () => {
  for (const invalid of ['','5','-1','1.5','abc','9007199254740992']) assert.throws(() => quotaValue(invalid,7));
  assert.equal(quotaValue('0',7),0);
  assert.equal(quotaValue('7',7),7);
  const {api,calls} = capture();
  await api.quota('prod');
  await api.saveQuota('prod',0,5000);
  assert.equal(calls[0].path,'/api/v1/configs/quota');
  assert.deepEqual(calls[0].query,{namespaceId:'prod'});
  assert.deepEqual(calls[1].body,{namespaceId:'prod',maxKeys:0,maxBytes:5000});
});

test('应用图标只匹配完整的编码片段，未知类型使用稳定的通用图标', () => {
  const {badgeStyle} = require('../src/Orbit/wwwroot/applications.js');
  for (const code of ['trade-pay','pay.web','edge_pay_v2']) {
    assert.deepEqual(badgeStyle(code),badgeStyle('payment'));
  }
  assert.equal(badgeStyle('display').symbol,'apps');
  const code = 'custom-service-2';
  assert.deepEqual(badgeStyle(code),badgeStyle(code));
  assert.ok(badgeStyle(code).tint >= 0 && badgeStyle(code).tint < 6);
});

test('应用排序不改变原目录，更新时间与服务数相同时按编码稳定排序', () => {
  const {orderedApplications} = require('../src/Orbit/wwwroot/applications.js');
  const rows = [{code:'c',updatedAt:3,services:[]},{code:'a',updatedAt:3,services:[1]},{code:'b',updatedAt:1,services:[1,2]}];
  const codes = order => orderedApplications(rows,order).map(row => row.code);
  assert.deepEqual(codes('recent'),['a','c','b']);
  assert.deepEqual(codes('services'),['b','a','c']);
  assert.deepEqual(codes(''),['c','a','b']);
});

test('灰度范围可以只指定客户端，也可以另加比例，写错的标签在提交前报错', () => {
  assert.deepEqual(canaryScope({percentage:'10'}),{percentage:10,targets:undefined,priority:undefined});
  assert.deepEqual(canaryScope({percentage:'0',priority:'80',targetIps:'10.0.1.8，10.0.3.0/24\n10.0.4.1',targetLabels:'region = hz | sh, env=test, region=bj'}),
    {percentage:0,targets:{ips:['10.0.1.8','10.0.3.0/24','10.0.4.1'],labels:{region:['hz','sh','bj'],env:['test']}},priority:80});
  for (const values of [{percentage:'0'},{percentage:''},{percentage:'5',targetLabels:'region'},{percentage:'5',targetLabels:'=hz'},{percentage:'5',targetLabels:'region=|'}])
    assert.throws(() => canaryScope(values));
  assert.equal(describeTargets({ips:['10.0.1.8'],labels:{region:['hz','sh']}}),'10.0.1.8  region=hz|sh');
});

test('没有实例但保存过设置的服务也会列出，健康占比低于阈值时标记为保护中', () => {
  const host = (port,healthy,enabled = true) => ({group:'shop',service:'orders',zone:'east',ip:'10.0.0.1',port,healthy,enabled,weight:1});
  const settings = {group:'shop',service:'orders',protectThreshold:0.5,description:'订单'};
  // 停用的实例不计入总数，因此这里是一半健康，恰好达到阈值。
  const [orders,billing] = groupServices([host(1,true),host(2,false),host(3,false,false)],
    [settings,{group:'shop',service:'billing',protectThreshold:1,description:''}]);
  assert.deepEqual([orders.name,orders.hosts.length,orders.protected],['orders',3,false]);
  assert.deepEqual([billing.hosts.length,billing.protected,billing.saved],[0,false,true]);
  assert.equal(groupServices([host(1,true),host(2,false),host(3,false)],[settings])[0].protected,true);
  assert.equal(groupServices([host(1,false)])[0].protected,false);
});

test('运维设置附在实例上，没有注册的地址单独列出，编辑时只提交与应用不同的部分', () => {
  const host = {group:'shop',service:'orders',zone:'east',ip:'10.0.0.1',port:80,healthy:true,weight:0,enabled:true,
    metadata:{version:'1',note:'排空','orbit.registration':'g'}};
  const own = {weight:5,enabled:true,metadata:{version:'1','orbit.registration':'g'}};
  const item = {group:'shop',service:'orders',zone:'east',ip:'10.0.0.1',port:80,weight:0,metadata:{note:'排空'},own,actor:'ops',updatedAt:1};
  const absent = attachOverrides([host],[item,{...item,ip:'10.0.0.9'}]);
  assert.equal(host.override,item);
  const [service] = groupServices([host],[],absent);
  assert.deepEqual([service.hosts.length,service.absent.map(h => h.ip)],[1,['10.0.0.9']]);

  const same = {weight:0,enabled:true,metadata:{version:'1',note:'排空'}};
  assert.deepEqual(overridePatch(host,same),{});
  assert.deepEqual(overridePatch(host,{...same,enabled:false,metadata:{version:'2'}}),{enabled:false,metadata:{version:'2'}});
  assert.deepEqual(overridePatch({...host,override:undefined},{...same,weight:3}),{weight:3});
  globalThis.tr = (text,...args) => text + args;
  assert.throws(() => overridePatch(host,{...same,metadata:{}}),/version/);
  delete globalThis.tr;
});

test('批量操作为每个实例携带读取时的设置标记，设置按完整的服务标识保存', async () => {
  const {api,calls} = capture();
  const host = {namespaceId:'prod',group:'shop',service:'orders',zone:'east',ip:'10.0.0.1',port:80,stateTag:'t1',lastBeat:5,metadata:{}};
  const target = {namespaceId:'prod',group:'shop',service:'orders'};
  await api.batchInstances('update',batchItems([host],{enabled:false}));
  await api.saveService({...target,protectThreshold:0.5,description:''});
  await api.resetService(target);
  assert.deepEqual(calls.map(c => [c.method,c.path]),[['POST','/api/v1/instances/batch'],
    ['PUT','/api/v1/services/settings'],['DELETE','/api/v1/services/settings']]);
  assert.deepEqual(calls[0].body,{action:'update',items:[{...target,zone:'east',ip:'10.0.0.1',port:80,enabled:false,expectedState:'t1'}]});
  assert.deepEqual(calls[2].query,target);
});
