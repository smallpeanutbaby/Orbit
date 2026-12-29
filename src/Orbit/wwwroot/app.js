'use strict';

// 这里负责会话、数据和导航，editor.js 管理弹窗，views.js 负责展示。
const byId = id => document.getElementById(id);
const ns = byId('namespace'), group = byId('group'), search = byId('search');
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
const time = ms => new Date(ms).toLocaleString('zh-CN', { hour12: false });
const address = host => (host.ip.includes(':') ? '[' + host.ip + ']' : host.ip) + ':' + host.port;

// cluster 切换服务端数据范围，zone 只筛选业务实例所属的可用区。
const cluster = byId('cluster'), zone = byId('zone'), healthFilter = byId('health-filter');
// 页面键与导航链接的哈希片段保持一致，同时提供页面标题和说明。
const pages = {
  overview: ['运行概览', '查看当前命名空间的资源与健康状态'],
  services: ['服务发现', '按服务分组管理实例，展开服务可查看端点与健康状态'],
  configs: ['配置中心', '管理当前命名空间的配置，查看版本差异或恢复历史内容'],
  nodes: ['集群节点', '选择服务端集群，查看节点状态与最近心跳'],
  namespaces: ['命名空间', '按环境或项目隔离当前集群内的服务与配置'],
  events: ['操作审计', '查看当前命名空间内最近的变更记录']
};
// 前端权限只决定可见操作，服务端仍会独立校验每次请求。
const isAdmin = () => data?.role === 'admin';
const canWrite = () => isAdmin() || data?.role === 'writer';
let pageIndex = 0, pending = false, localCluster;
const login = byId('login'), loginForm = byId('login-form');
// 按发送时的选择设置集群，首次请求留空，待快照返回本机所属集群。
const api = createOrbitApi({
  getCluster: () => cluster.value,
  onUnauthorized: () => showLogin(data ? '会话已过期，请重新登录。' : '')
});

// 先递增请求序号使旧响应失效，再清除上一范围的行、筛选条件和操作入口。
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
// 退出或会话失效时关闭表单，丢弃编辑内容与作用域，等待下一次登录。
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
    if (login.hidden) toast('退出失败，' + error.message);
  }
};
// 下拉选项和管理列表来自同一份服务端快照，不能用浏览器之前选中的 ID 补写已删除的空间。
function namespaceList(snapshot) {
  const details = new Map(snapshot.namespaceDetails.map(n => [n.namespaceId,n.description]));
  const ids = new Set(['public', ...snapshot.namespaces, ...details.keys()]);
  return Array.from(ids, namespaceId => ({namespaceId, description:details.get(namespaceId) || ''}));
}

// 获取命名空间快照和集群清单。快速切换时，仅最后一次发起的刷新可更新页面。
async function refresh(force = false) {
  if (!login.hidden) return;
  const id = ++requestId;
  const namespaceId = ns.value;
  pending = true;
  byId('refresh-list').classList.add('busy');
  try {
    // 首次不指定集群，从响应记住实际接入的集群，用于识别节点列表中的“本机”。
    const next = await api.overview(namespaceId);
    if (id !== requestId) return;
    if (!cluster.value) localCluster = next.clusterId;
    const spaces = namespaceList(next);
    const choices = spaces.map(({namespaceId:id}) => [id,id]);
    if (!spaces.some(space => space.namespaceId === namespaceId)) {
      // 已删除或最后一条临时数据过期。旧快照不能用于 public，先清空页面再按新范围请求。
      // 刷新期间若用户刚打开了表单，不在编辑过程中切换目标，等关闭窗口后的下一次刷新。
      if (modal.open) return;
      choose(ns, choices, 'public');
      toast('命名空间 ' + namespaceId + ' 已不在列表中，已切换到 public。');
      return switchNamespace('public');
    }
    const inventory = await api.clusters();
    if (id !== requestId) return;
    byId('connection').hidden = true;
    byId('synced').textContent = '更新于 ' + new Date().toLocaleTimeString('zh-CN',{hour12:false});
    byId('synced').className = 'live';
    const nodeViewActive = page === 'nodes' || page === 'overview';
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
    cluster.title = '服务端集群 · ' + cluster.value;
    choose(ns, choices, namespaceId);
    ns.title = '命名空间 · ' + ns.value;
    // 同名服务在不同分组下分别统计。用数组编码复合键，避免名称中分隔符造成歧义。
    const map = new Map();
    for (const host of data.instances) {
      const key = JSON.stringify([host.group, host.service]);
      if (!map.has(key)) map.set(key, { key, name:host.service, group:host.group, hosts:[] });
      map.get(key).hosts.push(host);
    }
    services = Array.from(map.values());
    applyProfile();
    render();
  } catch (error) {
    if (id !== requestId) return;
    // 同一范围内刷新失败时保留上次快照，用显式错误状态提醒数据可能已经过期。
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
// 把身份、版本、存储类型和命名空间总数写入固定区域，不受表格的局部筛选影响。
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
// 各服务端集群的命名空间集合独立，切换后先进入默认公共空间。
function switchCluster(id) {
  cluster.value = id;
  choose(ns, [['public','public']], 'public');
  switchNamespace('public');
}
// 切换作用域时清除之前展开的实例和筛选条件。创建操作另在服务端确认成功后加入选项。
function switchNamespace(name) {
  ns.value = name;
  ns.title = '命名空间 · ' + ns.value;
  resetData();
  return refresh(true);
}
// 同步窄屏侧栏、遮罩和辅助技术使用的展开状态。
function toggleMenu(open) {
  byId('sidebar').classList.toggle('open', open);
  byId('shade').hidden = !open;
  byId('menu').setAttribute('aria-expanded', String(open));
}
// 导航仅改变视图，复用当前快照。未知片段回到概览，并移除上个页面的筛选。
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

// 清空当前视图的各项筛选并重置到第一页。
function resetFilters() {
  pageIndex = 0;
  search.value = group.value = zone.value = healthFilter.value = '';
}
// 输入或切换条件后从第一页展示匹配结果，无需重新请求全部数据。
function updateList() {
  pageIndex = 0;
  if (data) renderList();
}
// 主操作随当前页面变化。概览保留注册实例和新建配置两个入口。
const create = () => {
  if (page === 'namespaces') return namespaceDialog();
  if (page === 'configs') return configDialog();
  register();
};
// 静态元素只绑定一次事件，列表内的动态按钮由各行的渲染函数绑定。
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
// 页面脚本均就绪后再启动。后台标签页、未关闭的弹窗和未结束的刷新会暂停自动轮询。
window.addEventListener('DOMContentLoaded', () => {
  changePage();
  refresh();
  setInterval(() => {
    if (byId('auto').checked && !document.hidden && !modal.open && !pending) refresh();
  }, 5000);
});
