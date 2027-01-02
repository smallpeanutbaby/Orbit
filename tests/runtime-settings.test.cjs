'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const {runtimeBody} = require(__dirname + '/../src/Orbit/wwwroot/runtime.js');
const {createOrbitApi} = require(__dirname + '/../src/Orbit/wwwroot/api.js');

test('没有修改的项不提交，由节点使用启动设置', () => {
  const empty = {nodeId:'',level:'',minutes:'30',mode:'',grace:'',connections:'5'};
  assert.deepEqual(runtimeBody(empty,null),{});
  assert.deepEqual(runtimeBody({...empty,nodeId:'n1',level:'Debug',grace:'0',pauseChecks:'on',pauseCache:'on'},null),
    {nodeId:'n1',logLevels:{Orbit:'Debug'},logMinutes:30,disconnectGraceMs:0,healthChecks:false,readCache:false});
  assert.deepEqual(runtimeBody({...empty,mode:'Observe',readsPerSecond:'200',connections:''},null).limits,
    {mode:'Observe',connections:0,connectionsPerIp:0,readsPerSecond:200,registrationsPerSecond:0,managementPerSecond:0,requestsPerIpPerSecond:0});
});

test('保留通过接口设置的其他日志类别', () => {
  const current = {logLevels:{Orbit:'Debug',Npgsql:'Information'}};
  assert.deepEqual(runtimeBody({level:'',minutes:''},current),{logLevels:{Npgsql:'Information'}});
  assert.deepEqual(runtimeBody({level:'Error',minutes:''},current),{logLevels:{Orbit:'Error',Npgsql:'Information'}});
});

test('读取、保存和恢复使用当前集群', async () => {
  const calls = [];
  const api = createOrbitApi({getCluster:() => 'blue',send:async (path,options) => {
    calls.push([options.method,path,options.body,options.headers['X-Orbit-Cluster']]);
    return new Response(null,{status:204});
  }});
  await api.runtime();
  await api.saveRuntime({readCache:false});
  await api.resetRuntime('');
  await api.resetRuntime('n1');
  assert.deepEqual(calls,[['GET','/api/v1/runtime-settings',undefined,'blue'],['PUT','/api/v1/runtime-settings','{"readCache":false}','blue'],
    ['DELETE','/api/v1/runtime-settings',undefined,'blue'],['DELETE','/api/v1/runtime-settings?nodeId=n1',undefined,'blue']]);
});
