'use strict';

const byId = id => document.getElementById(id);
const ns = byId('namespace'), group = byId('group'), search = byId('search');
const modal = byId('modal'), editor = byId('editor'), fields = byId('fields');
const instanceUrl = '/nacos/v1/ns/instance', configUrl = '/nacos/v1/cs/configs';
let data, services = [], showingConfigs = false, requestId = 0, toastTimer;
let saving = false, dialogAction = null;
const expanded = new Set();

// Server values only enter text nodes or native form controls.
function el(tag, css, ...items) {
  const node = document.createElement(tag);
  if (css) node.className = css;
  node.append(...items);
  return node;
}
function icon(name) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  const use = document.createElementNS(svg.namespaceURI, 'use');
  use.setAttribute('href', '#' + name);
  svg.setAttribute('aria-hidden', 'true');
  svg.append(use);
  return svg;
}
function button(text, handler, css = 'link') {
  const b = el('button', css, text);
  b.type = 'button';
  b.onclick = handler;
  return b;
}
function choose(select, choices, selected) {
  if (JSON.stringify(Array.from(select.options, o => [o.text, o.value])) !== JSON.stringify(choices)) {
    select.replaceChildren(...choices.map(([label, value]) => new Option(label, value)));
  }
  select.value = selected;
  if (select.selectedIndex === -1) select.selectedIndex = 0;
}
function toast(message) {
  clearTimeout(toastTimer);
  byId('toast').textContent = message;
  byId('toast').hidden = false;
  toastTimer = setTimeout(() => byId('toast').hidden = true, 3000);
}
const time = ms => new Date(ms).toLocaleString('zh-CN', { hour12: false });
const address = host => (host.ip.includes(':') ? '[' + host.ip + ']' : host.ip) + ':' + host.port;

async function request(path, values, method = 'GET') {
  const params = new URLSearchParams(values);
  const hasBody = method === 'POST' || method === 'PUT';
  const response = await fetch(path + (hasBody ? '' : '?' + params), {
    method, headers: { 'X-Orbit': 'console' }, cache:'no-store',
    body: hasBody ? params : undefined, signal: AbortSignal.timeout(15000)
  });
  if (!response.ok) throw new Error((await response.text()).slice(0, 500) || 'HTTP ' + response.status);
  if (method === 'GET') return response.json();
  const result = (await response.text()).trim();
  if (!['ok', 'true'].includes(result)) throw new Error(result || '提交失败，请刷新重试。');
}

async function refresh(force = false) {
  const id = ++requestId;
  const namespaceId = ns.value;
  try {
    const next = await request('/api/overview', { namespaceId });
    if (id !== requestId) return;
    byId('connection').hidden = true;
    byId('synced').textContent = '更新于 ' + new Date().toLocaleTimeString('zh-CN', {hour12:false});
    byId('synced').className = 'live';
    byId('create').disabled = false;
    if (!force && JSON.stringify(next) === JSON.stringify(data)) return;
    data = next;
    const names = [...new Set(['public', ...data.namespaces, namespaceId])];
    choose(ns, names.map(n => [n, n]), namespaceId);
    const map = new Map();
    for (const host of data.instances) {
      const key = JSON.stringify([host.groupName, host.serviceName]);
      if (!map.has(key)) map.set(key, { key, name:host.serviceName, group:host.groupName, hosts:[] });
      map.get(key).hosts.push(host);
    }
    services = Array.from(map.values());
    byId('services-count').textContent = services.length;
    byId('hosts-count').textContent = data.instances.length;
    byId('healthy-count').textContent = data.instances.filter(h => h.healthy).length;
    byId('configs-count').textContent = data.configs.length;
    render();
  } catch (error) {
    if (id !== requestId) return;
    byId('synced').textContent = '刷新失败';
    byId('synced').className = '';
    byId('connection').textContent = '无法更新数据，请确认服务可用后刷新。' + error.message;
    byId('connection').hidden = false;
    if (!data) byId('results').replaceChildren();
  }
}

function switchNamespace(name) {
  if (!Array.from(ns.options).some(o => o.value === name)) ns.add(new Option(name, name));
  ns.value = name;
  data = undefined;
  services = [];
  expanded.clear();
  search.value = group.value = '';
  document.querySelectorAll('.stats strong').forEach(n => n.textContent = '—');
  byId('create').disabled = true;
  byId('empty').hidden = true;
  byId('total').textContent = '—';
  byId('results').replaceChildren(el('div','empty','正在获取数据…'));
  refresh(true);
}

function changePage() {
  showingConfigs = location.hash === '#configs';
  document.title = 'Orbit · ' + (showingConfigs ? '配置中心' : '服务发现');
  document.querySelectorAll('nav a').forEach(a => {
    if ((a.hash === '#configs') === showingConfigs) a.setAttribute('aria-current','page');
    else a.removeAttribute('aria-current');
  });
  search.value = group.value = '';
  byId('heading').textContent = showingConfigs ? '配置列表' : '服务列表';
  byId('create').querySelector('span').textContent = showingConfigs ? '新建配置' : '注册实例';
  search.placeholder = showingConfigs ? '搜索 Data ID 或配置类型' : '搜索服务名、IP 或集群';
  const labels = showingConfigs ? ['Data ID','分组','类型','更新时间','操作']
                                : ['服务名称','分组','实例数','健康实例','操作'];
  byId('cols').classList.toggle('configs', showingConfigs);
  byId('cols').replaceChildren(...labels.map(l => el('span','',l)));
  render();
}
function render() {
  if (!data) return;
  const items = showingConfigs ? data.configs : services;
  const groups = [...new Set(items.map(s => s.group))].sort();
  choose(group, [['全部分组',''], ...groups.map(g => [g,g])], group.value);
  const keyword = search.value.trim().toLowerCase();
  const filtered = items.filter(s => {
    if (group.value && group.value !== s.group) return false;
    if (!keyword) return true;
    const haystack = showingConfigs ? [s.dataId, s.type] : [s.name,...s.hosts.flatMap(h => [address(h), h.clusterName])];
    return haystack.some(text => text.toLowerCase().includes(keyword));
  });
  byId('results').replaceChildren(...filtered.map(showingConfigs ? configRow : serviceRow));
  byId('total').textContent = '共 ' + filtered.length + (showingConfigs ? ' 条配置' : ' 个服务');
  byId('empty').hidden = filtered.length > 0;
  if (filtered.length) return;
  const filteredOut = !!(keyword || group.value);
  byId('empty-title').textContent = filteredOut ? '没有匹配结果' : (showingConfigs ? '暂无配置' : '暂无注册服务');
  byId('empty-hint').textContent = filteredOut ? '试试其他关键词或分组。' : showingConfigs
    ? '发布第一条配置后，可以在这里查看内容与历史版本。'
    : '通过控制台或 HTTP 接口注册实例后，服务会显示在这里。';
  byId('empty-action').textContent = filteredOut ? '清除筛选' : (showingConfigs ? '发布第一条配置' : '注册第一个实例');
  byId('empty-action').onclick = () => {
    if (!filteredOut) return create();
    search.value = group.value = '';
    render();
  };
}

function serviceRow(s) {
  const healthy = s.hosts.filter(h => h.healthy).length;
  const name = button('', () => {
    if (expanded.has(s.key)) expanded.delete(s.key);
    else expanded.add(s.key);
    const replacement = serviceRow(s);
    article.replaceWith(replacement);
    replacement.querySelector('button').focus({preventScroll:true});
  }, 'service-name');
  name.append(icon('chevron'), s.name);
  name.setAttribute('aria-expanded', String(expanded.has(s.key)));
  const count = el('span', '', String(s.hosts.length));
  count.dataset.label = '实例';
  const status = el('span', 'status ' + (healthy === s.hosts.length ? 'ok' : 'bad'), healthy + ' / ' + s.hosts.length);
  status.title = '健康实例 / 总实例';
  const row = el('div','row', el('div','',name), el('span','muted',s.group), count, status,
    el('div','actions',button('添加实例',() => register(s))));
  const article = el('article','',row);
  if (expanded.has(s.key)) article.append(el('div','hosts',...s.hosts.map(hostRow)));
  return article;
}
function hostRow(host) {
  return el('div', 'host',
    el('span', 'address', address(host)),
    el('span', 'status ' + (host.healthy ? 'ok' : 'bad'), host.healthy ? '健康' : '不健康'),
    el('span', 'cluster', '集群 ' + host.clusterName),
    el('span', 'muted', host.enabled ? '权重 ' + host.weight : '已禁用'),
    el('span','muted', host.ephemeral ? '临时' : '持久'),
    el('div','actions',button('详情',() => hostDetails(host)),button('编辑',() => editHost(host)),button('注销',() => removeHost(host),'link danger')));
}
function configRow(c) {
  return el('article','',el('div','row configs',
    el('div','',button(c.dataId, () => configDialog(c), 'service-name')),
    el('span','muted', c.group), el('span','tag',c.type.toUpperCase()), el('time','',time(c.modifiedAt)),
    el('div','actions',button('编辑',() => configDialog(c)), button('历史',() => historyDialog(c)),
      button('删除',() => removeConfig(c),'link danger'))));
}

// A single modal handles editing, confirmations, and historical previews.
function dialog(title, nodes, label, action, options = {}) {
  byId('modal-title').textContent = title;
  fields.replaceChildren(...nodes);
  byId('form-error').hidden = true;
  byId('submit').hidden = !action;
  byId('submit').textContent = label;
  byId('cancel').textContent = action ? '取消' : '关闭';
  byId('submit').classList.toggle('destructive', !!options.destructive);
  modal.classList.toggle('wide', !!options.wide);
  dialogAction = action;
  modal.showModal();
  fields.querySelector('input:not([readonly]),select,textarea:not([readonly])')?.focus();
}
function showError(error) {
  byId('form-error').textContent = error.message;
  byId('form-error').hidden = false;
  byId('form-error').scrollIntoView({block:'nearest'});
}
function field(label, name, value, options = {}) {
  const input = el(options.tag || 'input', options.css);
  if (options.choices) choose(input, options.choices.map(v => [v,v]), value);
  Object.assign(input, { name, value, required:true, autocomplete:'off', spellcheck:false }, options.attrs);
  return el('label','field',el('span','',label),input);
}
function pair(...nodes) { return el('div','pair',...nodes); }
function hint(text) { return el('p','muted',text); }
function check(label, name, checked) {
  const box = el('input');
  Object.assign(box, { type:'checkbox', name, checked });
  return el('label','check',box,label);
}
function namespaceDialog() {
  dialog('切换命名空间', [
    field('命名空间 ID','id','',{attrs:{placeholder:'例如 staging'}}),
    hint('可以直接切换到新的命名空间。写入首条配置或实例后，它会保留在下拉列表中。')
  ], '切换', values => {
    if (!values.id.trim()) throw new Error('请输入命名空间 ID。');
    switchNamespace(values.id.trim());
  });
}
function register(s) {
  const namespaceId = ns.value;
  dialog('注册实例', [
    hint('命名空间 · ' + namespaceId),
    pair(field('服务名称','serviceName',s?.name || '',{attrs:{readOnly:!!s,placeholder:'order-service'}}),
      field('分组','groupName',s?.group || group.value || 'DEFAULT_GROUP',{attrs:{readOnly:!!s}})),
    pair(field('IP 地址','ip','127.0.0.1'),field('端口','port','8080',{attrs:{type:'number',min:1,max:65535}})),
    pair(field('集群','clusterName','DEFAULT'),field('权重','weight','1',{attrs:{type:'number',min:0,step:'any'}})),
    field('元数据 · JSON 对象','metadata','{}',{tag:'textarea',attrs:{rows:2}}),
    pair(check('启用实例','enabled',true),check('临时实例','ephemeral',false)),
    hint('默认注册持久实例。临时实例需由客户端持续发送心跳，超时后会被自动移除。')
  ], '注册', async values => {
    let meta;
    try { meta = JSON.parse(values.metadata); } catch { throw new Error('元数据的 JSON 格式有误。'); }
    if (!meta || typeof meta !== 'object' || Array.isArray(meta)) throw new Error('请填写 JSON 对象。');
    await request(instanceUrl,{...values, namespaceId, createOnly:true, enabled: !!values.enabled, ephemeral: !!values.ephemeral}, 'POST');
    expanded.add(JSON.stringify([values.groupName.trim(),values.serviceName.trim()]));
    search.value = group.value = '';
    return '实例已注册';
  });
}
function editHost(h) {
  const {serviceName,groupName,clusterName,ip,port} = h;
  const namespaceId = ns.value;
  dialog('编辑实例', [
    el('strong','',serviceName + ' · ' + address(h)),
    hint([namespaceId,groupName,clusterName].join(' / ')),
    pair(field('权重','weight',h.weight,{attrs:{type:'number',min:0,max:10000,step:'any'}}),
         check('启用实例','enabled',h.enabled)),
    field('元数据 · JSON 对象','metadata',JSON.stringify(h.metadata,null,2),
          {tag:'textarea',attrs:{rows:5}}),
    h.ephemeral ? hint('临时实例的健康状态由心跳决定。') : check('标记为健康','healthy',h.healthy)
  ], '保存修改', async values => {
    const fields = {namespaceId,serviceName,groupName,clusterName,ip,port,
      enabled:!!values.enabled,weight:values.weight,metadata:values.metadata};
    if (!h.ephemeral) fields.healthy = !!values.healthy;
    await request(instanceUrl,fields,'PUT');
    return '实例已更新';
  });
}
function hostDetails(h) {
  dialog('实例详情', [
    el('strong','',h.serviceName + ' · ' + address(h)),
    hint('分组 ' + h.groupName + ' · 集群 ' + h.clusterName + ' · 权重 ' + h.weight),
    hint((h.enabled ? '已启用' : '已禁用') + ' · ' + (h.healthy ? '健康' : '不健康') + ' · ' +
      (h.ephemeral ? '最近心跳 ' + time(h.lastBeat) : '持久实例')),
    field('元数据','metadata',JSON.stringify(h.metadata,null,2),{tag:'textarea',attrs:{readOnly:true,rows:6}})
  ]);
}
function removeHost(h) {
  const { serviceName,groupName,clusterName,ip,port,ephemeral } = h;
  const namespaceId = ns.value;
  dialog('确认注销实例？', [el('strong','',serviceName + ' · ' + address(h)),
    hint([namespaceId,groupName,clusterName].join(' / ') + ' 下的此实例将从服务列表移除。')], '注销', async () => {
      await request(instanceUrl,{namespaceId,serviceName,groupName,clusterName,ip,port,ephemeral}, 'DELETE');
      return '实例已注销';
    }, {destructive:true});
}
function configDialog(c) {
  const tenant = ns.value;
  const types = [...new Set(['text','json','yaml','properties','xml','html',c?.type || 'text'])];
  dialog(c ? '编辑配置' : '新建配置', [
    hint('命名空间 · ' + tenant + (c ? '　版本 ' + c.revision : '')),
    pair(field('Data ID','dataId', c?.dataId || '', {attrs:{readOnly:!!c,placeholder:'application.yaml'}}),
      field('分组','group',c?.group || group.value || 'DEFAULT_GROUP',{attrs:{readOnly:!!c}})),
    field('配置类型','type', c?.type || 'text',{tag:'select',choices:types}),
    field('配置内容','content', c?.content || '',{tag:'textarea',css:'content',attrs:{required:false}})
  ], '发布配置', async values => {
    await request(configUrl, {...values,tenant,expectedRevision:c?.revision ?? 0},'POST');
    search.value = group.value = '';
    return '配置已发布';
  }, {wide:true});
}
function removeConfig(c) {
  const {dataId,group,revision:expectedRevision} = c;
  const tenant = ns.value;
  dialog('确认删除配置？', [el('strong','',dataId),hint('将删除 ' + tenant + ' / ' + group + ' 下的当前配置。历史版本仍会保留。')],
    '删除', async () => {
      await request(configUrl,{tenant,dataId,group,expectedRevision},'DELETE');
      return '配置已删除';
    }, {destructive:true});
}

async function historyDialog(c) {
  const {dataId,group,revision:expectedRevision} = c;
  const tenant = ns.value;
  const loader = hint('加载历史版本…');
  dialog('配置历史',[loader]);
  try {
    const history = await request('/api/history',{namespaceId:tenant,group,dataId});
    if (!loader.isConnected || !modal.open) return;
    if (!history.length) { loader.textContent = '暂无历史版本。'; return; }
    const selector = el('select');
    const preview = el('textarea','content');
    preview.readOnly = true;
    preview.spellcheck = false;
    const selected = () => history[selector.selectedIndex];
    history.forEach(h => selector.add(new Option('版本 ' + h.revision + ' · ' + time(h.modifiedAt) +
      ' · ' + h.type + (h.revision === expectedRevision ? '（当前）' : ''), String(h.revision))));
    selector.onchange = () => {
      preview.value = selected().content;
      byId('submit').hidden = selected().revision === expectedRevision;
    };
    dialog('配置历史', [el('strong','',dataId),hint(tenant + ' / ' + group),
      el('label','field',el('span','','历史版本'),selector), el('label','field',el('span','','版本内容'),preview),
      hint('恢复会将所选内容重新发布为新版本。')], '恢复此版本', async () => {
      const {type,content} = selected();
      await request(configUrl,{tenant,dataId,group,type,content,expectedRevision},'POST');
      return '所选配置已重新发布';
    }, {wide:true});
    selector.onchange();
  } catch (error) {
    if (loader.isConnected && modal.open) { loader.textContent = '获取配置历史失败。'; showError(error); }
  }
}

editor.onsubmit = async event => {
  event.preventDefault();
  if (saving || !dialogAction || byId('submit').hidden) return;
  saving = true;
  byId('submit').disabled = true;
  byId('form-error').hidden = true;
  try {
    const message = await dialogAction(Object.fromEntries(new FormData(editor)));
    modal.close();
    if (message) { toast(message); refresh(true); }
  } catch (error) {
    showError(error);
  } finally {
    saving = false;
    byId('submit').disabled = false;
  }
};
modal.oncancel = e => { if (saving) e.preventDefault(); };
byId('dismiss').onclick = byId('cancel').onclick = () => { if (!saving) modal.close(); };
const create = () => showingConfigs ? configDialog() : register();
byId('create').onclick = create;
byId('add-ns').onclick = namespaceDialog;
byId('refresh-list').onclick = () => refresh(true);
ns.onchange = () => switchNamespace(ns.value);
search.oninput = group.onchange = render;
window.addEventListener('hashchange',changePage);
setInterval(() => {
  if (byId('auto').checked && !document.hidden && !modal.open) refresh();
}, 5000);
changePage();
refresh();
