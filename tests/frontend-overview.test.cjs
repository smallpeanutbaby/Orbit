'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const {availability,serviceDistribution} = require('../src/Orbit/wwwroot/overview.js');

const ready = {healthy:true,enabled:true,weight:1,zone:'east'};
const failed = {...ready,healthy:false};
const paused = {...ready,enabled:false};

test('实例状态互斥，不健康且已禁用的端点只计入不健康', () => {
  const hosts = [ready,failed,paused,{...ready,weight:0},{...failed,enabled:false}];
  assert.deepEqual(availability(hosts),{total:5,ready:1,paused:2,failed:2});
  assert.deepEqual(availability([]),{total:0,ready:0,paused:0,failed:0});
});

test('同名服务分组独立，区域只汇总本区的实际实例，优先呈现有不可用实例的行', () => {
  const {rows,zones,occurrences} = serviceDistribution([
    {name:'orders',group:'a',hosts:[ready,{...ready,zone:'west'}]},
    {name:'orders',group:'b',hosts:[paused,failed]}
  ]);
  assert.equal(occurrences.get('orders'),2);
  assert.deepEqual(zones,[{name:'east',total:3,ready:1},{name:'west',total:1,ready:1}]);
  assert.equal(rows[0].service.group,'b');
  assert.deepEqual(rows[0].hosts.get('east'),[paused,failed]);
  assert.equal(rows[0].hosts.has('west'),false);
  assert.equal(rows[1].ready,2);
});
