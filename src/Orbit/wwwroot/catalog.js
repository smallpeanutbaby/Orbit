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
async function fetchCatalog(api, scope, index, filter, current) {
  const page = await api.catalog(scope, index + 1, catalogSize, filter);
  if (!current()) return null;
  const totalPages = Math.ceil(page.total / catalogSize);
  if (index >= totalPages && totalPages > 0)
    return fetchCatalog(api, scope, totalPages - 1, filter, current);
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
    const result = await fetchCatalog(api, ns.value, pageIndex, {group:configGroup.value,[searchScope.value]:search.value}, current);
    if (!result) return;
    pageIndex = result.index;
    showRows(result.items, result.total, result.totalPages);
    renderConfigTools(result.items);
  } catch (error) {
    if (!current()) return;
    byId('config-tools').hidden = true;
    results.replaceChildren(el('div','error',tr('读取配置列表失败 · ') + error.message,button(tr('重试'),loadCatalog)));
    byId('empty').hidden = true;
    byId('pager').replaceChildren();
    byId('total').textContent = tr('读取失败');
  } finally {
    if (current()) results.removeAttribute('aria-busy');
  }
}

// 勾选项跨页保留，同时记住列表中显示的修订号。提交时由服务端核对，其他人改过的配置不会被删掉。
const selectedConfigs = new Map();
// 列表重建后由操作栏替换，勾选任意一行时更新数量和按钮。
let syncSelection = () => {};
const configId = c => JSON.stringify([c.group,c.key]);
const deletable = c => !data.requireApproval && writable('config',c);

function configCheckbox(c) {
  const id = configId(c);
  if (selectedConfigs.has(id)) selectedConfigs.set(id,c);
  const box = el('input');
  Object.assign(box,{type:'checkbox',checked:selectedConfigs.has(id)});
  box.setAttribute('aria-label',tr('选择配置 {0}',c.group + ' / ' + c.key));
  box.onchange = () => {
    if (box.checked) selectedConfigs.set(id,c); else selectedConfigs.delete(id);
    syncSelection();
  };
  return box;
}

function renderConfigTools(items) {
  const tools = byId('config-tools');
  const rows = items.filter(deletable);
  tools.hidden = !rows.length && !selectedConfigs.size;
  if (tools.hidden) return;
  const all = el('input');
  Object.assign(all,{type:'checkbox',disabled:!rows.length});
  const count = el('span','muted');
  const clear = button(tr('取消选择'),() => { selectedConfigs.clear(); syncSelection(); });
  const remove = button(tr('删除所选'),removeConfigs,'link danger');
  syncSelection = () => {
    const picked = rows.filter(c => selectedConfigs.has(configId(c))).length, total = selectedConfigs.size;
    all.checked = picked > 0 && picked === rows.length;
    all.indeterminate = picked > 0 && !all.checked;
    count.textContent = total > batchLimit ? tr('已选 {0} 个，每次最多操作 {1} 个',total,batchLimit) : tr('已选 {0} 个',total);
    clear.hidden = !total;
    remove.disabled = !total || total > batchLimit;
    byId('results').querySelectorAll('input[data-config]').forEach(box => { box.checked = selectedConfigs.has(box.dataset.config); });
  };
  all.onchange = () => {
    for (const c of rows) if (all.checked) selectedConfigs.set(configId(c),c); else selectedConfigs.delete(configId(c));
    syncSelection();
  };
  tools.replaceChildren(el('label','check',all,tr('全选本页')),count,el('div','actions',clear,remove));
  syncSelection();
}

function removeConfigs() {
  const items = [...selectedConfigs.values()], namespaceId = ns.value;
  dialog(tr('确认删除 {0} 个配置？',items.length),[
    el('div','batch-targets',...items.map(c => el('span','tag',c.group + ' / ' + c.key + ' · v' + c.revision))),
    hint(tr('命名空间 · ') + namespaceId),
    hint(tr('任何一个在此期间被修改或删除时，全部保留。删除后可以在配置回收站找回。'))
  ],tr('删除所选'),async () => {
    const {deleted} = await api.deleteConfigs(namespaceId,items);
    selectedConfigs.clear();
    return tr('已删除 {0} 个配置',deleted);
  },{destructive:true});
}

if (typeof module !== 'undefined' && module.exports) module.exports = {fetchCatalog};
