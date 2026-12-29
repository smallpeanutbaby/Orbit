'use strict';

// 纯文本处理，不依赖 DOM 或网络。调用方需保留服务端原文，不能只保存文本框内的显示值。
function configTextForPublish(original, input) {
  // 浏览器的多行输入会把 CRLF 和 CR 统一成 LF。未改正文时直接返回原字符串，
  // 避免一次无实际改动的保存改变内容摘要或额外生成版本。
  const edited = input.replace(/\r\n?/g, '\n');
  if (original === undefined) return edited;
  if (original.replace(/\r\n?/g, '\n') === edited) return original;

  // 已有文件只有一种换行风格时继续沿用。混合换行的文件被编辑后统一为 LF。
  const withoutPairs = original.replace(/\r\n/g, '');
  if (!/[\r\n]/.test(withoutPairs) && original.includes('\r\n')) return edited.replace(/\n/g, '\r\n');
  if (original.includes('\r') && !original.includes('\n')) return edited.replace(/\n/g, '\r');
  return edited;
}

// 按行对比当前正文与所选历史正文。差异方向与恢复操作一致，同时限制计算和渲染规模。
function compareConfigLines(before, after) {
  const lines = [];
  if (before === after) return {lines};
  const a = before.split('\n'), b = after.split('\n');
  // 剔除相同的首尾行，只对中间变更区间做差异计算。
  let start = 0, endA = a.length, endB = b.length;
  while (start < endA && start < endB && a[start] === b[start]) start++;
  while (endA > start && endB > start && a[endA-1] === b[endB-1]) { endA--; endB--; }
  const m = endA - start, n = endB - start;
  // 过大的矩阵或行数改为整体展示变更段，避免在主线程分配大量内存和节点。
  if (m + n > 4000 || m*n > 1000000) {
    if (m) lines.push({kind:'removed', text:a.slice(start,endA).join('\n')});
    if (n) lines.push({kind:'added', text:b.slice(start,endB).join('\n')});
    return {lines, blockStart:start+1};
  }
  // 表中每个单元记录从两侧当前位置到结尾的最长公共子序列长度。
  const lcs = Array.from({length:m+1}, () => new Uint16Array(n + 1));
  for (let i = m-1; i >= 0; --i) {
    for (let j = n-1; j >= 0; --j) {
      lcs[i][j] = a[start+i] === b[start+j] ? lcs[i+1][j+1] + 1 : Math.max(lcs[i][j+1], lcs[i+1][j]);
    }
  }
  // 沿最长公共子序列跳过相同行。删除行用当前版本行号，新增行用所选版本行号。
  let i = 0, j = 0;
  while (i < m || j < n) {
    if (i < m && j < n && a[start+i] === b[start+j]) {
      ++i; ++j;
    } else if (j === n || (i < m && lcs[i+1][j] >= lcs[i][j+1])) {
      lines.push({kind:'removed',number:start+i+1,text:a[start+i]});
      i++;
    } else {
      lines.push({kind:'added',number:start+j+1,text:b[start+j]});
      j++;
    }
  }
  return {lines};
}

// 浏览器使用同页脚本，Node 内置测试直接加载同一份实现，无需前端构建或转译。
if (typeof module !== 'undefined' && module.exports) {
  module.exports = {configTextForPublish, compareConfigLines};
}
