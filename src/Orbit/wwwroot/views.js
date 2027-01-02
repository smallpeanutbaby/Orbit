'use strict';

// 按当前页面和角色显示可用操作。概览与节点使用独立面板，其余页面共用筛选和列表区域。
function render() {
  if (!data) return;
  const add = {applications:tr('新建应用'), overview:tr('注册实例'), services:tr('注册实例'), configs:tr('新建配置'), namespaces:tr('新建命名空间'), accounts:tr('新建账号')};
  const canCreate = ['namespaces','accounts','applications'].includes(page) ?
    isAdmin() && !(page === 'applications' && routeQuery().has('code')) :
    writable(page === 'configs' ? 'config' : 'service');
  byId('create').hidden = !add[page] || !canCreate;
  byId('quota').hidden = page !== 'configs' || !isAdmin();
  byId('import-config').hidden = page !== 'configs' || !writable('config') || data.requireApproval;
  byId('export-config').hidden = page !== 'configs' || !readable();
  byId('create').querySelector('span').textContent = add[page] || '';
  byId('secondary').hidden = page !== 'overview' || !writable('config');
  document.querySelector('.stats').hidden = !['overview','services'].includes(page);
  const board = byId('board');
  const remote = ['applications','subscriptions','accounts','releases','archive','events'].includes(page);
  if (!remote) board.replaceChildren();
  if (page === 'overview') dashboard(board);
  if (page === 'nodes') nodeView(board);
  if (page === 'configs' && data.requireApproval)
    board.append(el('p','policy-note',icon('shield'),
      tr('已启用强制审批。新建、编辑、恢复和删除都要提交申请，由其他有审批权限的账号批准。')));
  const list = document.querySelector('.list');
  list.hidden = !['services','configs','namespaces'].includes(page);
  if (page === 'applications') return renderApplications(board);
  if (page === 'subscriptions') return renderSubscriptions(board);
  if (remote) return renderRemotePage(board);
  if (!list.hidden) return renderList();
}

// 面板中的“查看全部”链接沿用侧栏的页面片段，不重新加载文档。
function link(text, target) {
  const a = el('a','more',text, icon('arrow'));
  a.href = '#' + target;
  return a;
}
// 统一仪表板和节点区块的标题、右侧入口及正文布局。
function panel(title, detail, ...content) {
  const header = el('div','panel-title',el('h2','',title));
  if (detail) header.append(detail);
  return el('section','panel',header,...content);
}
// 使用 SVG 命名空间构造图表元素，属性由图形参数和统计值生成。
function svgNode(tag, values) {
  const node = document.createElementNS('http://www.w3.org/2000/svg',tag);
  for (const [attribute,value] of Object.entries(values)) node.setAttribute(attribute,value);
  return node;
}
// 小型面板缺少记录时提供原因和下一步提示，不填充模拟数据。
function smallEmpty(title, description) {
  return el('div','small-empty',icon('layers'),el('strong','',title),hint(description));
}

// 切换集群卡片会改变服务端数据范围。节点表只列出当前集群的成员。
function nodeView(board) {
  const cards = el('div','cluster-cards');
  for (const c of clusters) {
    const count = c.onlineNodes + ' / ' + c.totalNodes + tr(' 在线');
    const active = c.clusterId === cluster.value;
    const pick = button('',() => switchCluster(c.clusterId),'panel cluster-card');
    pick.setAttribute('aria-pressed',String(active));
    pick.append(icon('cluster-icon'),el('div','',el('strong','',c.clusterId),hint(count)),
      active ? el('span','tag',tr('当前')) : icon('arrow'));
    cards.append(pick);
  }
  const current = data.nodes.filter(n => n.online).length + ' / ' + data.nodes.length + tr(' 在线');
  const detail = el('div','panel-actions',el('span','muted',current));
  // 连接数只有 0.0.7 起的节点上报，至少两个节点能迁移时才有平衡的意义。
  if (data.nodes.filter(n => n.online && n.streams != null && !n.draining).length > 1)
    detail.append(button(tr('平衡连接'),balanceDialog,'link'));
  detail.append(button(tr('运行设置'),runtimeDialog,'link'));
  const nodes = panel(tr('节点列表'),detail,nodeTable(data.nodes,false));
  board.append(cards, nodes);
  renderConsensus(board);
  renderAlerts(board);
}
// 概览与集群详情共用节点表，紧凑视图省略节点地址。
function nodeTable(nodes, compact) {
  if (!nodes.length) return smallEmpty(tr('暂无节点'),tr('当前集群没有节点信息'));
  const list = el('div','node-list');
  const cols = compact ? [tr('节点 ID'),tr('状态'),tr('版本'),tr('最近心跳')] : [tr('节点 ID'),tr('地址'),tr('状态'),tr('长连接'),tr('版本'),tr('最近心跳')];
  const css = 'row nodes' + (compact ? ' brief' : '');
  list.append(el('div',css+' titles',...cols.map(c => el('span','',c))));
  for (const node of nodes) {
    const name = el('div','node-name',el('strong','',node.nodeId));
    // 不同集群可能复用节点 ID，标识接入节点时同时核对集群。
    if (node.clusterId === localCluster && node.nodeId === data.nodeId) name.append(el('span','tag',tr('本机')));
    const row = el('div',css,name);
    if (!compact) row.append(el('span','mono',node.address || '—'));
    const [state,text] = !node.online ? ['bad',tr('离线')] : node.draining ? ['pending',tr('正在迁出')] : ['ok',tr('在线')];
    row.append(el('div','',el('span','status ' + state,text)));
    if (!compact) {
      const streams = el('span','muted',node.streams ?? '—');
      // 手机上不显示表头，由样式把名称放在数字前面。
      streams.dataset.label = tr('长连接');
      row.append(streams);
    }
    row.append(
      el('span','muted',node.version || '—'),el('time','',node.lastSeen > 0 ? time(node.lastSeen) : '—'));
    if (!compact && !node.online)
      name.append(button(tr('退役'),() => retireDialog(node),'link danger'));
    else if (!compact && node.draining)
      name.append(button(tr('恢复接收'),() => drainDialog(node,false),'link'));
    else if (!compact && node.streams != null)
      name.append(button(tr('迁出连接'),() => drainDialog(node,true),'link'));
    list.append(row);
  }
  return list;
}

// 审计展示和关键字匹配共用同一组操作名称。未知事件保留原始动作名。
const eventTitles = localized(() => (new Map(Object.entries({
  'application.create':tr('新建应用'),'application.update':tr('编辑应用'),'application.delete':tr('删除应用'),
  'config.clone':tr('克隆配置'),'config.quota':tr('调整配置容量'),
  'config.publish':tr('发布配置'), 'config.delete':tr('删除配置'), 'config.describe':tr('修改配置说明'),
  'release.submit':tr('提交申请'), 'release.approve':tr('批准申请'), 'release.promote':tr('全量发布'),
  'release.reject':tr('驳回申请'), 'release.cancel':tr('撤销申请'),
  'account.create':tr('创建账号'), 'account.update':tr('更新账号'), 'account.rotate':tr('更换密码'),
  'account.revoke':tr('撤销密码'), 'role.create':tr('新建角色'), 'role.update':tr('编辑角色'), 'role.delete':tr('删除角色'),
  'node.retire':tr('退役节点'), 'node.drain':tr('迁出节点连接'), 'node.resume':tr('恢复节点接收'), 'node.balance':tr('平衡节点连接'),
  'runtime.change':tr('修改运行设置'), 'runtime.reset':tr('恢复启动设置'),
  'instance.register':tr('注册实例'), 'instance.update':tr('更新实例'), 'instance.delete':tr('注销实例'),
  'instance.override':tr('保存运维设置'), 'instance.restore':tr('恢复应用的设置'),
  'instance.deregister':tr('注销实例'), 'instance.expire':tr('实例过期'), 'instance.disconnect':tr('断线后移除实例'),
  'service.update':tr('保存服务设置'), 'service.delete':tr('移除服务设置'),
  'namespace.create':tr('创建命名空间'), 'namespace.update':tr('编辑命名空间'), 'namespace.delete':tr('删除命名空间')
}))));
// 概览优先显示操作目标，完整审计页额外显示动作标识和处理节点。
function eventRow(e, compact = false) {
  const kind = e.action.split('.')[0];
  const glyph = {application:'apps',config:'config',instance:'network',service:'network',namespace:'layers',account:'shield',role:'shield',release:'publish',node:'servers',runtime:'servers'}[kind] || 'clock';
  const title = eventTitles().get(e.action) || e.action;
  const target = el('span','event-target',e.target);
  target.title = e.target;
  const actor = el('span','actor',e.actor || '—');
  const date = el('time','',compact ? new Date(e.createdAt).toLocaleString(document.documentElement.lang,{
    month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit',hour12:false
  }) : time(e.createdAt));
  date.title = time(e.createdAt);
  const body = el('div','event-body',el('div','event-header',el('strong','',title),date),target,actor);
  if (!compact) body.append(el('span','muted',e.nodeId ? e.action + ' · ' + e.nodeId : e.action));
  return el('div','event',el('i','event-icon ' + glyph,icon(glyph)),body);
}

// 各页面的列顺序与下方行渲染函数对应。审计使用时间线，不设置表头。
const columns = localized(() => ({
  services:[tr('服务名称'),tr('分组'),tr('可用区'),tr('实例数'),tr('健康实例'),tr('操作')],
  configs:[tr('配置键'),tr('分组'),tr('格式'),tr('版本'),tr('更新时间'),tr('操作')],
  namespaces:[tr('命名空间 ID'),tr('描述'),tr('操作')]
}));
// 按当前页面选取数据源。命名空间列表与顶部选择器使用相同的服务端数据。
function listData() {
  if (page === 'namespaces') return namespaceList(data);
  return services;
}
// 从未筛选的列表去重并排序，保留仍有效的当前选项。
function fillFilter(control, label, values) {
  const choices = [...new Set(values)].sort().map(value => [value,value]);
  choose(control,[[label,''],...choices],control.value);
}
// 在浏览器中筛选当前快照。各页匹配字段不同，配置由服务端搜索。
function filteredItems(items) {
  const keyword = search.value.trim().toLowerCase();
  const matches = value => String(value || '').toLowerCase().includes(keyword);
  if (page === 'namespaces') return items.filter(n => [n.namespaceId,n.description].some(matches));
  const grouped = items.filter(s => !group.value || group.value === s.group);
  const result = [];
  for (const s of grouped) {
    // 可用区和状态筛选作用于单个实例，只把仍有匹配地址的服务交给列表。
    const hosts = s.hosts.filter(h => {
      if (zone.value && h.zone !== zone.value) return false;
      if (healthFilter.value === 'ok' && !h.healthy) return false;
      if (healthFilter.value === 'bad' && h.healthy) return false;
      if (healthFilter.value === 'off' && h.enabled) return false;
      if (healthFilter.value === 'ready' && !available(h)) return false;
      if (healthFilter.value === 'unavailable' && available(h)) return false;
      return !keyword || [s.name,address(h),h.zone].some(matches);
    });
    // 还没有实例的服务只能按名称查找。
    const vacant = !s.hosts.length && !zone.value && !healthFilter.value && (!keyword || matches(s.name));
    if (hosts.length || vacant) result.push({...s,hosts});
  }
  return result;
}
// 翻页使用从零开始的内部索引，展示时换算为从一开始的页码。
function pagination(totalPages) {
  const pager = byId('pager');
  pager.replaceChildren();
  if (totalPages < 2) return;
  const move = delta => {
    pageIndex += delta;
    renderList();
    document.querySelector('.filters').scrollIntoView({block:'nearest'});
  };
  const prev = button(tr('上一页'),() => move(-1),'');
  const next = button(tr('下一页'),() => move(1),'');
  prev.disabled = pageIndex <= 0;
  next.disabled = pageIndex >= totalPages-1;
  pager.append(prev,(pageIndex + 1) + ' / ' + totalPages,next);
}
// 同步筛选控件、表头、分页、计数和空状态。服务发现与配置中心共用分组筛选。
function renderList() {
  if (!Object.hasOwn(columns(),page)) return;
  const items = page === 'configs' ? [] : listData();
  const isService = page === 'services';
  configGroup.hidden = searchScope.hidden = page !== 'configs';
  byId('config-tools').hidden = true;
  search.placeholder = {
    services:tr('搜索服务名、IP 或可用区'), configs:searchScope.value === 'content' ? tr('搜索正文，区分大小写') : tr('搜索配置键'),
    namespaces:tr('搜索命名空间 ID 或描述')
  }[page];
  group.hidden = !isService;
  zone.hidden = healthFilter.hidden = !isService;
  if (isService) fillFilter(group,tr('全部分组'),items.map(item => item.group));
  if (isService) fillFilter(zone,tr('全部可用区'),data.instances.map(h => h.zone));
  const cols = byId('cols');
  cols.className = 'row titles ' + page;
  cols.hidden = false;
  cols.replaceChildren(...columns()[page].map(l => el('span','',l)));
  if (page === 'configs') return loadCatalog();
  const filtered = filteredItems(items);
  const pageSize = 15, totalPages = Math.ceil(filtered.length / pageSize);
  // 删除最后一页的记录后回退到仍然存在的页，空结果保持第一页索引。
  pageIndex = Math.max(0,Math.min(pageIndex,totalPages-1));
  const current = filtered.slice(pageIndex * pageSize, (pageIndex + 1) * pageSize);
  showRows(current, filtered.length, totalPages);
}

function showRows(current, total, totalPages) {
  const row = {services:serviceRow,configs:configRow,namespaces:namespaceRow}[page];
  const results = byId('results');
  results.className = '';
  results.replaceChildren(...current.map(item => row(item)));
  const units = {services:'共 {0} 个服务',configs:'共 {0} 条配置',namespaces:'共 {0} 个命名空间'};
  byId('total').textContent = tr(units[page],total);
  pagination(totalPages);
  byId('empty').hidden = total > 0;
  if (total) return;
  // 区分没有数据与没有匹配项，分别提供新建入口或清空筛选入口。
  const filteredOut = !!(search.value.trim() || group.value || configGroup.value.trim() || zone.value || healthFilter.value);
  const emptyLabels = {
    services:[tr('暂无注册服务'),tr('注册实例后可在这里查看服务与健康状态。'),tr('注册第一个实例')],
    configs:[tr('暂无配置'),tr('发布配置后可在这里查看版本与内容。'),tr('发布第一条配置')],
    namespaces:[tr('暂无命名空间'),tr('新建命名空间以隔离不同环境。'),tr('新建命名空间')]
  };
  const [title,description,action] = filteredOut ?
    [tr('没有匹配结果'),tr('试试其他关键词或筛选条件。'),tr('清除筛选')] : emptyLabels[page];
  byId('empty-title').textContent = title;
  byId('empty-hint').textContent = description;
  byId('empty-action').hidden = !action || (!filteredOut && byId('create').hidden);
  byId('empty-action').textContent = action;
  byId('empty-action').onclick = filteredOut ? byId('clear').onclick : create;
}

// 展开状态按服务复合键保存。当前行统计的是满足所有筛选条件的实例。
function serviceRow(s) {
  const healthy = s.hosts.filter(h => h.healthy).length;
  const name = button('', () => {
    if (expanded.has(s.key)) expanded.delete(s.key);
    else expanded.add(s.key);
    // 只重绘被切换的行，并将焦点还给新的展开按钮，便于键盘操作。
    const replacement = serviceRow(s);
    article.replaceWith(replacement);
    replacement.querySelector('button').focus({preventScroll:true});
  },'service-name');
  name.append(icon('chevron'), s.name);
  name.setAttribute('aria-expanded',String(expanded.has(s.key)));
  const count = el('span','',String(s.hosts.length));
  count.dataset.label = tr('实例');
  const zones = [...new Set(s.hosts.map(h => h.zone))];
  const zoneLabel = el('span','muted',!zones.length ? '—' : zones.length === 1 ? zones[0] : tr('{0} 个可用区',zones.length));
  zoneLabel.title = zones.join(tr('、'));
  const state = !s.hosts.length ? '' : healthy === s.hosts.length ? 'ok' : 'bad';
  const status = el('span','status ' + state,s.hosts.length ? healthy + ' / ' + s.hosts.length : tr('暂无实例'));
  status.title = tr('健康实例 / 总实例');
  const actions = el('div','actions');
  actions.append(writable('service',s) ? button(tr('添加实例'),() => register(s)) :
    button(expanded.has(s.key) ? tr('收起实例') : tr('查看实例'),() => name.click()));
  if (writable('service',s)) actions.append(button(tr('设置'),() => serviceSettings(s)));
  if (isAdmin()) actions.append(subscriptionLink(tr('订阅者'),{kind:'service',group:s.group,name:s.name}));
  const title = el('div','',name);
  if (s.protected) title.append(el('span','tag',tr('保护中')));
  const row = el('div','row services',title,el('span','muted',s.group),zoneLabel,count,status,actions);
  const article = el('article','',row);
  if (expanded.has(s.key)) article.append(hostPanel(s));
  return article;
}
// 显示实例的地址、健康标记和启用状态，写入角色可以编辑或注销。
function overrideTag(item) {
  const tag = el('span','tag',tr('运维设置'));
  tag.title = overrideFacts(item).join('\n');
  return tag;
}
function hostRow(host) {
  const actions = el('div','actions',button(tr('详情'),() => hostDetails(host)));
  if (writable('service',host)) actions.append(button(tr('编辑'),() => editHost(host)),button(tr('注销'),() => removeHost(host),'link danger'));
  return el('div','host',
    el('span','address',address(host)),
    el('span','status ' + (host.healthy ? 'ok' : 'bad'),host.healthy ? tr('健康') : tr('不健康')),
    ...(host.override ? [overrideTag(host.override)] : []),
    el('span','cluster',tr('可用区 ') + host.zone),
    el('span','muted',host.enabled ? tr('权重 ') + host.weight : tr('已禁用')),
    el('span','muted',host.ephemeral ? tr('临时') : tr('持久')),actions);
}
// 配置行提供内容、版本历史及按角色显示的编辑和删除入口。
function configRow(c) {
  const mayEdit = writable('config',c);
  const actions = el('div','actions');
  const name = readable(c) ? button(c.key,() => openConfig(c),'service-name') : el('strong','',c.key);
  if (readable(c)) {
    actions.append(button(mayEdit ? tr('编辑') : tr('查看'),() => openConfig(c)),button(tr('历史'),() => historyDialog(c)));
    if (isAdmin()) actions.append(subscriptionLink(tr('监听者'),{kind:'config',group:c.group,name:c.key}));
    const targets = cloneTargets(data,c,Array.from(ns.options, o => o.value));
    if (targets.length) actions.append(button(tr('克隆'),() => cloneDialog(c,targets)));
    if (mayEdit) actions.append(button(tr('删除'),() => removeConfig(c),'link danger'));
  } else actions.append(el('span','muted',tr('仅元数据')));
  const title = el('div','config-title',name);
  if (c.description) title.append(el('span','muted',c.description));
  // 按正文搜索时显示第一处匹配，帮助判断是不是要找的配置。
  if (c.match) title.append(el('code','config-match',tr('第 {0} 行',c.match.line) + '　' + c.match.text));
  const cell = el('div','config-cell',title);
  if (deletable(c)) {
    const box = configCheckbox(c);
    box.dataset.config = configId(c);
    cell.prepend(box);
  }
  const format = el('span','tag',c.format.toUpperCase());
  format.dataset.format = c.format.toLowerCase();
  return el('article','',el('div','row configs',
    cell,el('span','muted',c.group),
    format,el('span','muted','v' + c.revision),el('time','',time(c.modifiedAt)),actions));
}
// 当前命名空间显示选中标记。默认 public 空间不能删除。
function namespaceRow(item) {
  const id = item.namespaceId;
  const name = el('div','node-name',el('strong','',id));
  const actions = el('div','actions');
  if (id === ns.value) name.append(el('span','tag',tr('当前')));
  else actions.append(button(tr('切换'),() => switchNamespace(id)));
  if (isAdmin()) {
    actions.append(button(tr('编辑'),() => namespaceDialog(item)));
    if (id !== 'public') actions.append(button(tr('删除'),() => removeNamespace(item),'link danger'));
  }
  // 只本地化系统预置的说明。编辑对话框和保存请求始终使用实际数据。
  const description = id === 'public' && item.description === '默认命名空间' ? tr('默认命名空间') : item.description;
  return el('article','',el('div','row namespaces',name,el('span','muted',description || '—'),actions));
}
