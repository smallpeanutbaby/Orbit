'use strict';

// 这里负责会话、数据和导航，editor.js 管理弹窗，views.js 负责展示。
const byId = id => document.getElementById(id);
const ns = byId('namespace'), group = byId('group'), search = byId('search');
const configGroup = byId('config-group');
const modal = byId('modal'), editor = byId('editor'), fields = byId('fields');
// data 是当前命名空间的快照，services 是按分组和服务名归并的实例，clusters 是可见服务端集群。
let data, services = [], clusters = [], page, requestId = 0, toastTimer;
// 所有表单复用一个对话框。提交期间锁住保存和关闭动作，避免重复写入。
let saving = false, dialogAction = null;
// 保留已展开的服务行，后台刷新时无需重新点开。切换数据范围时清空。
const expanded = new Set();

// 将业务文本作为文本节点插入，不把服务名、元数据或配置内容拼接成 HTML。
function el(tag, css, ...items) {
  const node = document.createElement(tag);
  if (css) node.className = css;
  node.append(...items);
  return node;
}
// 图标引用来自页面内预定义的符号，不依赖外部资源。
function icon(name) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  const use = document.createElementNS(svg.namespaceURI, 'use');
  use.setAttribute('href', '#' + name);
  svg.setAttribute('aria-hidden', 'true');
  svg.append(use);
  return svg;
}
// 动态操作按钮默认不提交表单，提交动作只交给共享表单处理。
function button(text, handler, css = 'link') {
  const b = el('button', css, text);
  b.type = 'button';
  b.onclick = handler;
  return b;
}
// 仅当选项发生改变时重建下拉列表。旧值失效时回到首项，避免筛选条件悬空。
function choose(select, choices, selected) {
  if (JSON.stringify(Array.from(select.options, o => [o.text, o.value])) !== JSON.stringify(choices)) {
    select.replaceChildren(...choices.map(([label, value]) => new Option(label, value)));
  }
  select.value = selected;
  if (select.selectedIndex === -1) select.selectedIndex = 0;
}
// 新提示接管关闭计时器，上一条提示的定时器不会提前隐藏当前结果。
function toast(message) {
  clearTimeout(toastTimer);
  byId('toast').textContent = message;
  byId('toast').hidden = false;
  toastTimer = setTimeout(() => byId('toast').hidden = true, 3000);
}
// 时间戳来自服务端，按浏览器所在时区显示。IPv6 地址用方括号分隔端口。
const time = ms => new Date(ms).toLocaleString(document.documentElement.lang, { hour12: false });
const address = host => (host.ip.includes(':') ? '[' + host.ip + ']' : host.ip) + ':' + host.port;

// cluster 切换服务端数据范围，zone 只筛选业务实例所属的可用区。
const cluster = byId('cluster'), zone = byId('zone'), healthFilter = byId('health-filter');
// 页面键与导航链接的哈希片段保持一致，同时提供页面标题和说明。
const pages = localized(() => ({
  overview: [tr('运行概览'), tr('当前命名空间的资源、健康状态与变更记录')],
  applications: [tr('应用中心'), tr('管理应用归属、关联资源与上下游依赖')],
  subscriptions: [tr('订阅与监听'), tr('服务订阅与配置监听的活跃客户端')],
  services: [tr('服务发现'), tr('按分组、可用区与健康状态筛选实例')],
  configs: [tr('配置中心'), tr('管理配置、对比版本与回滚变更')],
  nodes: [tr('集群节点'), tr('节点状态、心跳与写入共识')],
  namespaces: [tr('命名空间'), tr('按环境或项目隔离当前集群内的服务与配置')],
  accounts: [tr('账号与授权'), tr('管理当前集群的人员、服务账号和资源权限')],
  releases: [tr('发布审批'), tr('核对申请内容与当前版本，审批灰度或全量变更')],
  archive: [tr('配置回收站'), tr('按保留的历史版本找回已删除配置')],
  events: [tr('操作审计'), tr('当前命名空间的操作记录')]
}));
// 前端权限只决定可见操作，服务端仍会独立校验每次请求。
const isAdmin = () => data?.role === 'admin';
const writable = (kind, target) => hasAccess(data, kind, 'write', target);
const readable = target => hasAccess(data, 'config', 'read', target);
let pageIndex = 0, pending = false, localCluster, lastSync;
const login = byId('login'), loginForm = byId('login-form');
// 按发送时的选择设置集群，首次请求留空，待快照返回本机所属集群。
const api = createOrbitApi({
  getCluster: () => cluster.value, tr, problemText,
  onUnauthorized: () => showLogin(data ? tr('会话已过期，请重新登录。') : '')
});

// 先递增请求序号使旧响应失效，再清除上一范围的行、筛选条件和操作入口。
function resetData() {
  ++requestId;
  data = undefined;
  services = [];
  expanded.clear();
  resetFilters();
  resetRemotePage();
  byId('board').replaceChildren();
  byId('results').replaceChildren();
  document.querySelector('.stats').hidden = document.querySelector('.list').hidden = true;
  for (const name of ['create','secondary','add-ns','quota','export-config','import-config']) byId(name).hidden = true;
  byId('synced').className = '';
  byId('synced').textContent = tr('连接中');
}
// 退出或会话失效时关闭表单，丢弃编辑内容与作用域，等待下一次登录。
function showLogin(message = '') {
  if (byId('switcher').open) byId('switcher').close();
  if (modal.open) modal.close();
  modal.returnValue = '';
  fields.replaceChildren();
  dialogAction = null;
  clearResourceRoute();
  resetData();
  clusters = [];
  localCluster = undefined;
  choose(ns, [['—','']], '');
  choose(cluster, [['—','']], '');
  byId('shell').hidden = byId('toast').hidden = true;
  byId('startup').hidden = true;
  byId('auto').checked = false;
  login.hidden = false;
  loginForm.reset();
  byId('login-error').textContent = message;
  byId('login-error').hidden = !message;
  loginForm.elements.username.focus();
}
// 登录后沿用服务端写入的会话 Cookie。角色令牌不写入浏览器本地存储。
loginForm.onsubmit = async event => {
  event.preventDefault();
  byId('sign-in').disabled = true;
  byId('login-error').hidden = true;
  try {
    await api.login(Object.fromEntries(new FormData(loginForm)));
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
// 服务端确认退出后再显示登录页。网络错误时保留提示，让用户可以重试。
byId('logout').onclick = async () => {
  try {
    await api.logout();
    showLogin();
    toggleMenu(false);
  } catch (error) {
    if (login.hidden) toast(tr('退出失败，') + error.message);
  }
};
// 下拉选项和管理列表来自同一份服务端快照，不能用浏览器之前选中的 ID 补写已删除的空间。
function namespaceList(snapshot) {
  const details = new Map(snapshot.namespaceDetails.map(n => [n.namespaceId,n.description]));
  // 固定角色可以访问尚无资源且未显式创建的公共空间。动态账户只能使用授权列表。
  const ids = new Set(snapshot.grants?.length ? [] : ['public']);
  for (const id of [...snapshot.namespaces, ...details.keys()]) ids.add(id);
  // 资源授权可以先于空间创建。尚无数据的授权空间仍应允许首次写入。
  for (const grant of snapshot.grants || []) ids.add(grant.namespaceId);
  return Array.from(ids, namespaceId => ({namespaceId, description:details.get(namespaceId) || ''}));
}

// 获取命名空间快照和集群清单。快速切换时，仅最后一次发起的刷新可更新页面。
async function refresh(force = false) {
  if (!login.hidden) return;
  const id = ++requestId;
  const namespaceId = ns.value || undefined;
  pending = true;
  byId('refresh-list').classList.add('busy');
  try {
    // 首次不指定集群，从响应记住实际接入的集群，用于识别节点列表中的“本机”。
    // 已加载授权的分页视图在定时刷新时只更新当前页。手动刷新还会重新核对角色与可见空间。
    if (!force && data && ['configs','accounts','archive','events','releases'].includes(page)) {
      await render();
      if (id === requestId) markSynced();
      return;
    }
    const next = await api.overview(namespaceId,!['overview','services'].includes(page));
    if (id !== requestId) return;
    if (!cluster.value) localCluster = next.clusterId;
    const spaces = namespaceList(next);
    const choices = spaces.map(({namespaceId:id}) => [id,id]);
    if (namespaceId && !spaces.some(space => space.namespaceId === namespaceId)) {
      // 已删除或最后一条临时数据过期。旧快照不能用于 public，先清空页面再按新范围请求。
      // 刷新期间若用户刚打开了表单，不在编辑过程中切换目标，等关闭窗口后的下一次刷新。
      if (modal.open) return;
      choose(ns, [['—','']], '');
      toast(tr('命名空间已移除，正在返回默认范围。'));
      return switchNamespace('');
    }
    const [inventory, identity] = await Promise.all([api.clusters(), api.identity()]);
    next.requireApproval = identity.requireApproval;
    next.entryCluster = identity.clusterId;
    if (id !== requestId) return;
    markSynced();
    const nodeViewActive = !['services','configs','namespaces'].includes(page);
    // 普通列表不展示节点心跳。仅节点状态变化时更新缓存，避免重建用户正在操作的列表。
    if (!force && data && !nodeViewActive && JSON.stringify({...next,nodes:null}) === JSON.stringify({...data,nodes:null})
        && JSON.stringify(inventory) === JSON.stringify(clusters)) {
      data = next;
      return;
    }
    data = next;
    clusters = inventory;
    const ids = [...new Set([data.clusterId, ...clusters.map(c => c.clusterId)])];
    choose(cluster, ids.map(id => [id,id]), data.clusterId);
    cluster.title = tr('服务端集群 · ') + cluster.value;
    choose(ns, choices, next.namespaceId);
    ns.title = tr('命名空间 · ') + ns.value;
    // 同名服务在不同分组下分别统计。用数组编码复合键，避免名称中分隔符造成歧义。
    const map = new Map();
    for (const host of data.instances) {
      const key = JSON.stringify([host.group, host.service]);
      if (!map.has(key)) map.set(key, { key, name:host.service, group:host.group, hosts:[] });
      map.get(key).hosts.push(host);
    }
    services = Array.from(map.values());
    applyProfile();
    if (!pageVisible(data, page)) {
      history.replaceState(null, '', '#overview');
      changePage();
    } else await render();
  } catch (error) {
    if (id !== requestId) return;
    // 同一范围内刷新失败时保留上次快照，用显式错误状态提醒数据可能已经过期。
    byId('synced').textContent = tr('刷新失败');
    byId('synced').className = '';
    byId('connection').textContent = tr('无法更新数据，请确认服务可用后刷新。') + error.message;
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
function markSynced() {
  lastSync = new Date();
  byId('connection').hidden = true;
  byId('synced').textContent = tr('更新于 ') + lastSync.toLocaleTimeString(document.documentElement.lang,{hour12:false});
  byId('synced').className = 'live';
}
// 把身份、版本、存储类型和命名空间总数写入固定区域，不受表格的局部筛选影响。
function applyProfile() {
  const roles = {admin:tr('管理员'), writer:tr('读写成员'), reader:tr('只读成员')};
  byId('user').textContent = data.authEnabled ? data.username : tr('本地会话');
  byId('avatar').title = byId('user').textContent;
  byId('role').textContent = data.authEnabled ? (roles[data.role] || data.role) : tr('未启用认证');
  byId('avatar').textContent = data.authEnabled ? Array.from(data.username || 'O')[0].toUpperCase() : 'O';
  byId('logout').hidden = !data.authEnabled;
  byId('provider').textContent = data.provider;
  byId('version').textContent = String(data.version).replace(/^v?/, 'v');
  byId('services-count').textContent = services.length;
  byId('hosts-count').textContent = data.instances.length;
  byId('healthy-count').textContent = data.instances.filter(h => h.healthy).length;
  byId('configs-count').textContent = data.configs.length;
  byId('add-ns').hidden = !isAdmin();
  document.querySelectorAll('nav a').forEach(a => a.hidden = !pageVisible(data, a.hash.slice(1)));
  document.querySelectorAll('.stats a').forEach(a => {
    const allowed = pageVisible(data,a.hash.slice(1));
    a.setAttribute('aria-disabled', String(!allowed));
    a.tabIndex = allowed ? 0 : -1;
  });
}
// 各服务端集群的命名空间集合独立，切换后先进入默认公共空间。
function switchCluster(id) {
  cluster.value = id;
  choose(ns, [['—','']], '');
  switchNamespace('');
}
// 切换作用域时清除之前展开的实例和筛选条件。创建操作另在服务端确认成功后加入选项。
function switchNamespace(name) {
  clearResourceRoute();
  ns.value = name;
  ns.title = tr('命名空间 · ') + ns.value;
  resetData();
  return refresh(true);
}
// 仅持久化界面偏好，不记录身份或资源名称。隐私模式禁用存储时保持当前页可用。
function viewPreference(key, value) {
  try {
    if (value === undefined) return localStorage.getItem('orbit.ui.' + key);
    localStorage.setItem('orbit.ui.' + key, value);
  } catch { return null; }
}

// 桌面窄栏与移动端抽屉互不影响。导航保留可访问名称，鼠标停留时显示对应标题。
function setupRail(compact = viewPreference('rail') === 'compact') {
  const toggle = byId('rail-toggle');
  for (const item of document.querySelectorAll('nav a')) {
    item.title = item.textContent.trim();
    item.setAttribute('aria-label', item.title);
  }
  function setCompact(compact) {
    document.documentElement.classList.toggle('compact-rail',compact);
    toggle.title = compact ? tr('展开侧栏') : tr('收起侧栏');
    toggle.setAttribute('aria-label',toggle.title);
    toggle.setAttribute('aria-expanded',String(!compact));
  }
  setCompact(compact);
  toggle.onclick = () => {
    const compact = toggle.getAttribute('aria-expanded') === 'true';
    setCompact(compact);
    viewPreference('rail',compact ? 'compact' : 'full');
  };
}

// 同步窄屏侧栏、遮罩和辅助技术使用的展开状态。
function toggleMenu(open) {
  byId('sidebar').classList.toggle('open', open);
  byId('shade').hidden = !open;
  byId('menu').setAttribute('aria-expanded', String(open));
}
// 链接中的应用编码和订阅筛选只用于当前空间。切换集群、空间或账号时回到列表。
function routeQuery() {
  return new URLSearchParams(location.hash.split('?')[1]);
}
function clearResourceRoute() {
  if (page && location.hash.includes('?')) history.replaceState(null,'','#' + page);
}
function updatePageTitle() {
  const [title,subtitle] = pages()[page];
  document.title = 'Orbit · ' + title;
  byId('heading').textContent = title;
  byId('subheading').textContent = subtitle;
}
// 导航时按目标页面重载对应快照，防止把精简快照中的占位数组误作完整的资源统计。
function changePage() {
  const key = location.hash.slice(1).split('?')[0];
  page = Object.hasOwn(pages(), key) && (!data || pageVisible(data,key)) ? key : 'overview';
  resetRemotePage();
  byId('shell').dataset.page = page;
  updatePageTitle();
  document.querySelectorAll('nav a').forEach(a => {
    if (a.hash === '#' + page) a.setAttribute('aria-current', 'page');
    else a.removeAttribute('aria-current');
  });
  toggleMenu(false);
  if (data || pending) {
    resetData();
    refresh(true);
  }
  window.scrollTo(0, 0);
}

// 清空当前视图的各项筛选并重置到第一页。
function resetFilters() {
  invalidateCatalog();
  pageIndex = 0;
  search.value = group.value = configGroup.value = zone.value = healthFilter.value = '';
}
// 服务及空间列表本地筛选，配置键与分组由服务端筛选并分页。
function updateList() {
  pageIndex = 0;
  if (data) renderList();
}
// 主操作随当前页面变化。概览保留注册实例和新建配置两个入口。
const create = () => {
  if (page === 'namespaces') return namespaceDialog();
  if (page === 'configs') return configDialog();
  if (page === 'accounts') return accountDialog();
  if (page === 'applications') return applicationDialog();
  register();
};
// 静态元素只绑定一次事件，列表内的动态按钮由各行的渲染函数绑定。
byId('create').onclick = create;
byId('secondary').onclick = () => configDialog();
byId('quota').onclick = () => quotaDialog();
byId('export-config').onclick = () => exportDialog();
byId('import-config').onclick = () => importDialog();
byId('add-ns').onclick = () => namespaceDialog();
// 静态文案在首个响应到达前绑定，避免把业务数据误作翻译键。
const localizeShell = bindShellLanguage(document);
localizeShell(viewPreference('language'));
for (const button of document.querySelectorAll('[data-language]')) {
  button.onclick = switchLanguage;
}

// 只更新文案和当前视图。保持登录信息、集群、命名空间、筛选和展开状态，避免重新导航。
function switchLanguage() {
  const next = document.documentElement.lang === 'en' ? 'zh-CN' : 'en';
  localizeShell(next);
  viewPreference('language',next);
  setupAppearance(document.documentElement.dataset.theme === 'dark');
  setupRail(document.documentElement.classList.contains('compact-rail'));
  updatePageTitle();
  byId('toast').hidden = true;
  if (!login.hidden) {
    byId('login-error').hidden = true;
    return;
  }
  if (!byId('connection').hidden) {
    refresh(true);
    return;
  }
  if (!data) return;
  applyProfile();
  cluster.title = tr('服务端集群 · ') + cluster.value;
  ns.title = tr('命名空间 · ') + ns.value;
  if (lastSync) byId('synced').textContent = tr('更新于 ') + lastSync.toLocaleTimeString(next,{hour12:false});
  // 订阅列表平时会复用筛选表单，切换语言时连同表单一起重建并保留未提交的条件。
  const filters = page === 'subscriptions' && byId('board').querySelector('form');
  if (filters) {
    const values = new FormData(filters);
    const translated = subscriptionFilters(Object.fromEntries(values));
    filters.replaceWith(translated);
    byId('board').querySelector('.subscription-note').textContent = subscriptionNote();
  }
  render();
}
setupRail();
byId('menu').onclick = () => toggleMenu(true);
byId('close-menu').onclick = byId('shade').onclick = () => toggleMenu(false);
byId('refresh-list').onclick = () => refresh(true);
byId('clear').onclick = () => { resetFilters(); updateList(); };
byId('sidebar').addEventListener('click', e => { if (e.target.closest('a')) toggleMenu(false); });
window.addEventListener('keydown', e => { if (e.key === 'Escape') toggleMenu(false); });
ns.onchange = () => switchNamespace(ns.value);
cluster.onchange = () => switchCluster(cluster.value);
group.onchange = zone.onchange = healthFilter.onchange = updateList;
search.oninput = configGroup.oninput = () => page === 'configs' ? scheduleCatalog() : updateList();
byId('auto').onchange = () => { if (byId('auto').checked && !pending) refresh(); };
window.addEventListener('hashchange', changePage);
// 页面脚本均就绪后再启动。后台标签页、未关闭的弹窗和未结束的刷新会暂停自动轮询。
window.addEventListener('DOMContentLoaded', () => {
  changePage();
  refresh();
  setInterval(() => {
    if (byId('auto').checked && !document.hidden && !document.querySelector('dialog[open]') && !pending) refresh();
  }, 5000);
});
