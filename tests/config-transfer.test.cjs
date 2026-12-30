'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const {planConfigTransfer, configImportLimit} = require('../src/Orbit/wwwroot/config-text.js');
const {createOrbitApi} = require('../src/Orbit/wwwroot/api.js');

function fixture() {
  const requests = [];
  const api = createOrbitApi({getCluster:() => 'east',send:async (path,options) => {
    requests.push({url:new URL(path,'https://orbit.test'),...options});
    return Response.json({items:[]},{headers:{'X-Orbit-Total':'24'}});
  }});
  return {api,requests};
}
function entry(key,content) {
  return {key,group:'DEFAULT_GROUP',format:'text',content};
}

test('导出页码和页长传入目录 API，省略页长时保留 100 条的默认值', async () => {
  const {api,requests} = fixture();
  const output = await api.exportPage('dev',3,8);
  await api.exportPage('test',1);
  assert.equal(output.total,24);
  assert.deepEqual(Object.fromEntries(requests[0].url.searchParams),{namespaceId:'dev',page:'3',pageSize:'8'});
  assert.equal(requests[1].url.searchParams.get('pageSize'),'100');
});

test('请求大小逐字节匹配目标空间的真实请求，保留版本与换行，去掉额外字段', async () => {
  const {api,requests} = fixture();
  const rows = [
    {...entry('中文','正文📦\r\n\t\\"'),namespaceId:'dev',skip:'ignored'},
    {...entry('empty',''),expectedRevision:42}
  ];
  const plan = planConfigTransfer('测试空间',rows);
  const items = plan.parts[0].items;
  assert.equal(items[0].content,rows[0].content);
  assert.equal(items[0].expectedRevision,0);
  assert.equal(items[1].expectedRevision,42);
  assert.ok(!('namespaceId' in items[0]) && !('skip' in items[0]));
  await api.importConfigs(plan.namespaceId,items);
  assert.equal(plan.bytes,Buffer.byteLength(requests[0].body));
  assert.equal(plan.parts[0].bytes,plan.bytes);
});

test('五份 220 KiB 文本在导出预览中按原顺序分成两份可回灌文件', async () => {
  const {api,requests} = fixture();
  const rows = Array.from({length:5},(_,i) => entry(String(i),'x'.repeat(220 * 1024)));
  const plan = planConfigTransfer('prod',rows);
  assert.ok(plan.bytes > configImportLimit);
  assert.deepEqual(plan.parts.map(p => p.items.length),[4,1]);
  assert.deepEqual(plan.parts.flatMap(p => p.items.map(i => i.key)),['0','1','2','3','4']);
  for (const part of plan.parts) {
    await api.importConfigs(plan.namespaceId,part.items);
    assert.equal(part.bytes,Buffer.byteLength(requests.at(-1).body));
    assert.ok(part.bytes <= configImportLimit);
  }
});

test('恰好 1 MiB 时可原批提交，目标空间增加 1 字节后重新拆分', () => {
  const rows = [entry('a','x'.repeat(256*1024)),entry('b','x'.repeat(256*1024)),
    entry('c','x'.repeat(256*1024)),entry('d','')];
  rows[3].content = 'x'.repeat(configImportLimit - planConfigTransfer('a',rows).bytes);
  const exact = planConfigTransfer('a',rows);
  assert.equal(exact.bytes,1024 * 1024);
  assert.equal(exact.parts.length,1);
  const bigger = planConfigTransfer('ab',rows);
  assert.equal(bigger.bytes,exact.bytes+1);
  assert.equal(bigger.parts.length,2);
});

test('单条配置因 JSON 转义后超限时独立标记，前后两份仍可导入', () => {
  const plan = planConfigTransfer('dev',[entry('a',''),entry('b','\u0001'.repeat(200000)),entry('c','')]);
  assert.deepEqual(plan.parts.map(p => p.bytes > configImportLimit),[false,true,false]);
});

test('拒绝重复键和无效条目，避免分批改变原来需要整批拒绝的输入', () => {
  const row = entry('upload','ok');
  for (const rows of [null,[],[null],Array(101).fill(row),[row,row],[{...row,content:null}],
    [{...row,expectedRevision:-1}],[{...row,expectedRevision:Number.MAX_SAFE_INTEGER+1}]]) {
    assert.throws(() => planConfigTransfer('lab',rows));
  }
  assert.equal(planConfigTransfer('lab',[row,{...row,group:'other'}]).parts[0].items.length,2);
});
