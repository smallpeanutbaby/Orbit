'use strict';

// 配置目录每次只查一页。输入防抖期间立即作废旧请求，避免旧结果覆盖新的筛选条件。
let catalogRequest = 0, catalogTimer;
const catalogSize = 15;

function invalidateCatalog() {
  clearTimeout(catalogTimer);
  ++catalogRequest;
}

function scheduleCatalog() {
  invalidateCatalog();
  pageIndex = 0;
  catalogTimer = setTimeout(updateList,250);
}

// 服务端页码从 1 开始，前端从 0 开始。删除末页最后一条后再请求新的末页。
async function fetchCatalog(api, scope, index, group, key, current) {
  const page = await api.catalog(scope, index + 1, catalogSize, group, key);
  if (!current()) return null;
  const totalPages = Math.ceil(page.total / catalogSize);
  if (index >= totalPages && totalPages > 0)
    return fetchCatalog(api, scope, totalPages - 1, group, key, current);
  return {items:page.items, total:page.total, totalPages, index:totalPages ? index : 0};
}

async function loadCatalog() {
  invalidateCatalog();
  const id = catalogRequest;
  const current = () => page === 'configs' && data && catalogRequest === id;
  const results = byId('results');
  results.setAttribute('aria-busy','true');
  if (!results.childElementCount) {
    byId('empty').hidden = true;
    byId('total').textContent = tr('正在读取…');
    byId('pager').replaceChildren();
  }
  try {
    const result = await fetchCatalog(api, ns.value, pageIndex, configGroup.value, search.value, current);
    if (!result) return;
    pageIndex = result.index;
    showRows(result.items, result.total, result.totalPages);
  } catch (error) {
    if (!current()) return;
    results.replaceChildren(el('div','error',tr('读取配置列表失败 · ') + error.message,button(tr('重试'),loadCatalog)));
    byId('empty').hidden = true;
    byId('pager').replaceChildren();
    byId('total').textContent = tr('读取失败');
  } finally {
    if (current()) results.removeAttribute('aria-busy');
  }
}

if (typeof module !== 'undefined' && module.exports) module.exports = {fetchCatalog};
