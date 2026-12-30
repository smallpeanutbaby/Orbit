'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const {matchingRoutes} = require('../src/Orbit/wwwroot/navigation.js');

const routes = [
  {title:'服务发现',hash:'#services',description:'按可用区筛选',hidden:false},
  {title:'应用中心',hash:'#applications',description:'管理关联服务',hidden:false},
  {title:'操作审计',hash:'#events',description:'查看服务变更',hidden:true}
];

test('快捷跳转按完整导航顺序匹配，支持中英文组合查询', () => {
  assert.deepEqual(matchingRoutes(routes,'  SeRvICes 可用区 '),[routes[0]]);
  assert.deepEqual(matchingRoutes(routes,'服务'),routes.slice(0,2));
  assert.deepEqual(matchingRoutes(routes,'服务   应用'),[routes[1]]);
});

test('隐藏页面不出现在空查询、标题、说明或路由查询中', () => {
  assert.deepEqual(matchingRoutes(routes,''),routes.slice(0,2));
  for (const term of ['操作','events','查看']) assert.deepEqual(matchingRoutes(routes,term),[]);
});
