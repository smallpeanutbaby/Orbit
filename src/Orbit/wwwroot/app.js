'use strict';

const byId = id => document.getElementById(id);
const ns = byId('namespace'), group = byId('group'), search = byId('search');
const modal = byId('modal'), editor = byId('editor'), fields = byId('fields');
const instanceUrl = '/nacos/v1/ns/instance', configUrl = '/nacos/v1/cs/configs';
let data, services = [], clusters = [], page, requestId = 0, toastTimer;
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

const cluster = byId('cluster'), zone = byId('zone'), healthFilter = byId('health-filter');
const pages = {
  overview: ['运行概览', '查看当前命名空间的资源与健康状态'],
  services: ['服务发现', '按服务分组管理实例，展开服务可查看端点与健康状态'],
  configs: ['配置中心', '管理当前命名空间的配置，查看版本差异或恢复历史内容'],
  nodes: ['集群节点', '选择服务端集群，查看节点状态与最近心跳'],
  namespaces: ['命名空间', '按环境或项目隔离当前集群内的服务与配置'],
  events: ['操作审计', '查看当前命名空间内最近的变更记录']
};
const isAdmin = () => data?.role === 'admin';
const canWrite = () => isAdmin() || data?.role === 'writer';
let pageIndex = 0, pending = false, localCluster;
const login = byId('login'), loginForm = byId('login-form');

function resetData() {
  ++requestId;
  data = undefined;
  services = [];
  expanded.clear();
  resetFilters();
  byId('board').replaceChildren();
  byId('results').replaceChildren();
  document.querySelector('.stats').hidden = document.querySelector('.list').hidden = true;
  byId('create').hidden = byId('secondary').hidden = byId('add-ns').hidden = true;
  byId('synced').className = '';
  byId('synced').textContent = '连接中';
}
function showLogin(message = '') {
  if (modal.open) modal.close();
  modal.returnValue = '';
  fields.replaceChildren();
  dialogAction = null;
  resetData();
  clusters = [];
  localCluster = undefined;
  choose(ns, [['public','public']], 'public');
  choose(cluster, [['—','']], '');
  byId('shell').hidden = byId('toast').hidden = true;
  byId('startup').hidden = true;
  login.hidden = false;
  loginForm.reset();
  byId('login-error').textContent = message;
  byId('login-error').hidden = !message;
  loginForm.elements.username.focus();
}
loginForm.onsubmit = async event => {
  event.preventDefault();
  byId('sign-in').disabled = true;
  byId('login-error').hidden = true;
  try {
    await request('/api/login', Object.fromEntries(new FormData(loginForm)), 'POST');
    loginForm.reset();
    login.hidden = true;
    byId('startup').hidden = false;
    await refresh(true);
  } catch (error) {
    byId('login-error').textContent = error.message;
    byId('login-error').hidden = false;
    loginForm.elements.password.select();
  } finally {
    byId('sign-in').disabled = false;
  }
};
byId('logout').onclick = async () => {
  try {
    await request('/api/logout', {}, 'POST');
    showLogin();
    toggleMenu(false);
  } catch (error) {
    if (login.hidden) toast('退出失败，' + error.message);
  }
};
async function request(path, values = {}, method = 'GET') {
  const params = new URLSearchParams(values);
  const hasBody = method === 'POST' || method === 'PUT';
  const headers = {'X-Orbit': 'console'};
  if (cluster.value) headers['X-Orbit-Cluster'] = cluster.value;
  const response = await fetch(path + (hasBody || !params.size ? '' : '?' + params), {
    method, headers, cache:'no-store', credentials:'same-origin',
    body: hasBody ? params : undefined, signal:AbortSignal.timeout(15000)
  });
  if (response.status === 401 && path !== '/api/login') showLogin(data ? '会话已过期，请重新登录。' : '');
  if (response.status === 429) throw new Error('请求过于频繁，请稍后再试。');
  if (!response.ok) throw new Error((await response.text()).slice(0, 500) || '请求失败 · HTTP ' + response.status);
  if (method === 'GET' || path === '/api/login') return response.json();
  if (path === '/api/logout') return;
  const result = (await response.text()).trim();
  if (!['ok','true'].includes(result)) throw new Error(result || '提交失败，请刷新重试。');
}

async function refresh(force = false) {
  if (!login.hidden) return;
  const id = ++requestId;
  const namespaceId = ns.value;
  pending = true;
  byId('refresh-list').classList.add('busy');
  try {
    // Read the local cluster first. Explicit cluster selection applies to every later call.
    const next = await request('/api/overview', {namespaceId});
    if (id !== requestId) return;
    if (!cluster.value) localCluster = next.clusterId;
    const inventory = await request('/api/clusters');
    if (id !== requestId) return;
    byId('connection').hidden = true;
    byId('synced').textContent = '更新于 ' + new Date().toLocaleTimeString('zh-CN',{hour12:false});
    byId('synced').className = 'live';
    const nodeViewActive = page === 'nodes' || page === 'overview';
    // Node heartbeats alone should not replace focused list controls during a refresh.
    if (!force && data && !nodeViewActive && JSON.stringify({...next,nodes:null}) === JSON.stringify({...data,nodes:null})
        && JSON.stringify(inventory) === JSON.stringify(clusters)) {
      data = next;
      return;
    }
    data = next;
    clusters = inventory;
    const ids = [...new Set([data.clusterId, ...clusters.map(c => c.clusterId)])];
    choose(cluster, ids.map(id => [id,id]), data.clusterId);
    cluster.title = '服务端集群 · ' + cluster.value;
    const names = [...new Set(['public', ...data.namespaces, ...data.namespaceDetails.map(n => n.namespaceId), namespaceId])];
    choose(ns, names.map(n => [n,n]), namespaceId);
    ns.title = '命名空间 · ' + ns.value;
    const map = new Map();
    for (const host of data.instances) {
      const key = JSON.stringify([host.groupName, host.serviceName]);
      if (!map.has(key)) map.set(key, { key, name:host.serviceName, group:host.groupName, hosts:[] });
      map.get(key).hosts.push(host);
    }
    services = Array.from(map.values());
    applyProfile();
    render();
  } catch (error) {
    if (id !== requestId) return;
    byId('synced').textContent = '刷新失败';
    byId('synced').className = '';
    byId('connection').textContent = '无法更新数据，请确认服务可用后刷新。' + error.message;
    byId('connection').hidden = false;
  } finally {
    if (id === requestId && login.hidden) {
      byId('startup').hidden = true;
      byId('shell').hidden = false;
    }
    if (id === requestId || !login.hidden) {
      pending = false;
      byId('refresh-list').classList.remove('busy');
    }
  }
}
function applyProfile() {
  const roles = {admin:'管理员', writer:'读写成员', reader:'只读成员'};
  byId('user').textContent = data.authEnabled ? data.username : '本地会话';
  byId('role').textContent = data.authEnabled ? (roles[data.role] || data.role) : '未启用认证';
  byId('avatar').textContent = data.authEnabled ? Array.from(data.username || 'O')[0].toUpperCase() : 'O';
  byId('logout').hidden = !data.authEnabled;
  byId('provider').textContent = data.provider;
  byId('version').textContent = String(data.version).replace(/^v?/, 'v');
  byId('services-count').textContent = services.length;
  byId('hosts-count').textContent = data.instances.length;
  byId('healthy-count').textContent = data.instances.filter(h => h.healthy).length;
  byId('configs-count').textContent = data.configs.length;
  byId('add-ns').hidden = !isAdmin();
}
function switchCluster(id) {
  cluster.value = id;
  choose(ns, [['public','public']], 'public');
  switchNamespace('public');
}
function switchNamespace(name) {
  if (!Array.from(ns.options).some(o => o.value === name)) ns.add(new Option(name, name));
  ns.value = name;
  resetData();
  return refresh(true);
}
function toggleMenu(open) {
  byId('sidebar').classList.toggle('open', open);
  byId('shade').hidden = !open;
  byId('menu').setAttribute('aria-expanded', String(open));
}
function changePage() {
  const key = location.hash.slice(1);
  page = Object.hasOwn(pages, key) ? key : 'overview';
  const [title,subtitle] = pages[page];
  document.title = 'Orbit · ' + title;
  byId('heading').textContent = title;
  byId('subheading').textContent = subtitle;
  document.querySelectorAll('nav a').forEach(a => {
    if (a.hash === '#' + page) a.setAttribute('aria-current', 'page');
    else a.removeAttribute('aria-current');
  });
  toggleMenu(false);
  resetFilters();
  render();
  window.scrollTo(0, 0);
}

function resetFilters() {
  pageIndex = 0;
  search.value = group.value = zone.value = healthFilter.value = '';
}
function updateList() {
  pageIndex = 0;
  if (data) renderList();
}
const create = () => {
  if (page === 'namespaces') return namespaceDialog();
  if (page === 'configs') return configDialog();
  register();
};
byId('create').onclick = create;
byId('secondary').onclick = () => configDialog();
byId('add-ns').onclick = () => namespaceDialog();
byId('menu').onclick = () => toggleMenu(true);
byId('close-menu').onclick = byId('shade').onclick = () => toggleMenu(false);
byId('refresh-list').onclick = () => refresh(true);
byId('clear').onclick = () => { resetFilters(); updateList(); };
byId('sidebar').addEventListener('click', e => { if (e.target.closest('a')) toggleMenu(false); });
window.addEventListener('keydown', e => { if (e.key === 'Escape') toggleMenu(false); });
ns.onchange = () => switchNamespace(ns.value);
cluster.onchange = () => switchCluster(cluster.value);
search.oninput = group.onchange = zone.onchange = healthFilter.onchange = updateList;
window.addEventListener('hashchange', changePage);
window.addEventListener('DOMContentLoaded', () => {
  changePage();
  refresh();
  setInterval(() => {
    if (byId('auto').checked && !document.hidden && !modal.open && !pending) refresh();
  }, 5000);
});
