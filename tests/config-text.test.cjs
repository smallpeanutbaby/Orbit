'use strict';

// 从仓库根目录执行 node --test tests/config-text.test.cjs，直接验证控制台使用的文本处理函数。
const test = require('node:test');
const assert = require('node:assert/strict');
const {configTextForPublish, compareConfigLines} = require('../src/Orbit/wwwroot/config-text.js');

test('浏览器统一换行后原样发布，逐字保留原内容、行尾空格和末尾空行', () => {
  for (const source of ['', '单行', 'a\nb\n', 'a\r\nb\r\n', 'a\rb', 'a \r\nb\nc\r\n\r\n']) {
    const displayed = source.replace(/\r\n?/g, '\n');
    assert.equal(configTextForPublish(source, displayed), source);
  }
});

test('编辑已有配置时沿用原来的单一换行风格', () => {
  for (const newline of ['\r\n','\r','\n']) {
    assert.equal(configTextForPublish('a' + newline + 'b', 'a\n新增\nb\n'),
      ['a','新增','b',''].join(newline));
  }
  assert.equal(configTextForPublish('a\r\n', 'a'), 'a');
});

test('新建配置或改写混合换行时统一使用 LF', () => {
  assert.equal(configTextForPublish(undefined, 'a\r\nb\rc\n'), 'a\nb\nc\n');
  assert.equal(configTextForPublish('a\r\nb\nc', 'a\r\nb\n修改'), 'a\nb\n修改');
});

test('相同内容无差异，插入和删除末尾空行均可见', () => {
  assert.deepEqual(compareConfigLines('abc', 'abc').lines, []);
  assert.deepEqual(compareConfigLines('a', 'a\n').lines, [{kind:'added', number:2, text:''}]);
  assert.deepEqual(compareConfigLines('a\n', 'a').lines, [{kind:'removed', number:2, text:''}]);
});

test('只输出差异行，删除行号来自当前版本，新增行号来自所选版本', () => {
  const {lines} = compareConfigLines('相同\n旧值\n保持\n末行', '相同\n新值\n保持\n追加\n末行');
  assert.deepEqual(lines, [
    {kind:'removed', number:2, text:'旧值'},
    {kind:'added', number:2, text:'新值'},
    {kind:'added', number:4, text:'追加'}
  ]);
});

test('CRLF 和 LF 字节不同，在历史对比中保留差异', () => {
  assert.deepEqual(compareConfigLines('a\r\nb', 'a\nb').lines, [
    {kind:'removed', number:1, text:'a\r'},
    {kind:'added', number:1, text:'a'}
  ]);
});

test('超出矩阵容量时按块返回，仍保留两边完整变更区间', () => {
  const before = Array(1001).fill('old').join('\n');
  const after = Array(1001).fill('new').join('\n');
  const changes = compareConfigLines('top\n'+before+'\nend', 'top\n'+after+'\nend');
  assert.equal(changes.blockStart, 2);
  assert.deepEqual(changes.lines, [{kind:'removed', text:before}, {kind:'added', text:after}]);
});

test('仅新增大量行时同样限制行数，避免生成数千个 DOM 节点', () => {
  const added = Array(4001).fill('x').join('\n');
  const changes = compareConfigLines('first', 'first\n' + added);
  assert.equal(changes.blockStart, 2);
  assert.deepEqual(changes.lines, [{kind:'added',text:added}]);
});
