'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const {readFileSync, readdirSync} = require('node:fs');
const root = __dirname + '/../src/Orbit/wwwroot/';
const messages = require(root + 'messages.en.js');
const {tr, setLanguage, localized} = require(root + 'i18n.js');
const {englishProblem} = require(root + 'errors.en.js');
const {createOrbitApi} = require(root + 'api.js');

test('未知语言回退到中文，重复切换只在语言变化时重建文案', () => {
  const labels = localized(() => [tr('运行概览'),tr('应用中心')]);
  assert.equal(setLanguage('unknown'),'zh-CN');
  assert.deepEqual(labels(),['运行概览','应用中心']);
  setLanguage('en');
  assert.deepEqual(labels(),['Overview','Applications']);
  assert.equal(labels(),labels());
  setLanguage('zh-CN');
  assert.equal(labels()[0],'运行概览');
});

test('变量仅插入一次，不解释参数中的占位符或翻译与界面同名的业务数据', () => {
  setLanguage('en');
  assert.equal(tr('已提交申请 #{0}，请前往 {1} 审批',13,'应用中心 {0} $&'),
    'Request #13 submitted for review in 应用中心 {0} $&.');
  assert.equal(tr('共 {0} 个应用',0),'Applications · 0');
  assert.equal(tr('toString'),'toString');
  assert.equal(tr('unlisted'),'unlisted');
});

test('静态文案、辅助标签与动态文案均有英文译文，格式参数一一对应', () => {
  const read = name => readFileSync(root + name,'utf8');
  const keys = new Set();
  for (const name of readdirSync(root).filter(name => name.endsWith('.js'))) {
    for (const [,key] of read(name).matchAll(/\btr\('([^']+)'/g)) keys.add(key);
  }
  const html = read('index.html').replace(/<noscript>.*?<\/noscript>/g,'');
  for (const [,text,attr] of html.matchAll(/>([^<>]+)<|(?:title|aria-label|placeholder)="([^"]+)"/g)) {
    const key = (text || attr).trim();
    if (/[\u3400-\u9fff]/u.test(key)) keys.add(key);
  }
  for (const key of keys) assert.ok(messages[key],key);
  const args = text => (text.match(/\{\d+\}/g) || []).sort();
  for (const [key, value] of Object.entries(messages)) {
    assert.doesNotMatch(value, /[\u3400-\u9fff]/u, key);
    assert.deepEqual(args(key),args(value),key);
  }
});

test('服务端错误在控制台本地化，服务端状态码和业务正文不变', async () => {
  setLanguage('en');
  assert.equal(englishProblem('用户名或密码不正确。',401),'Incorrect username or password.');
  assert.equal(englishProblem('JSON 格式错误，行 4。',400),'Invalid JSON at line 4.');
  assert.equal(englishProblem('YAML 引用了未定义的锚点，行 2。',400),'YAML refers to an undefined anchor at line 2.');
  assert.match(englishProblem('新的冲突原因',409),/conflict/);
  assert.equal(englishProblem('持久实例探活失败 · redis 10.0.0.1:6379 · 无法连接'),'Persistent instance health check failed · redis 10.0.0.1:6379 · cannot connect');
  assert.equal(englishProblem('持久实例探活失败 · db 10.0.0.1:3306 · MySQL 1045'),'Persistent instance health check failed · db 10.0.0.1:3306 · MySQL 1045');
  const api = createOrbitApi({getCluster:()=>'',tr,problemText:englishProblem,
    send:async (path,options) => {
      assert.equal(JSON.parse(options.body).content,'用户名或密码不正确。');
      return Response.json({detail:'JSON 格式错误，行 4。'},{status:400});
    }});
  await assert.rejects(api.publishConfig({key:'a',group:'g',namespaceId:'public',format:'json',content:'用户名或密码不正确。'},0),
    {status:400,message:'Invalid JSON at line 4.'});
});
