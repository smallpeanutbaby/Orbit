'use strict';

// 按当前页面和角色显示可用操作。概览与节点使用独立面板，其余页面共用筛选和列表区域。
function render() {
  if (!data) return;
  const add = {overview:'注册实例', services:'注册实例', configs:'新建配置', namespaces:'新建命名空间'};
  byId('create').hidden = !add[page] || !(page === 'namespaces' ? isAdmin() : canWrite());
  byId('create').querySelector('span').textContent = add[page] || '';
  byId('secondary').hidden = page !== 'overview' || !canWrite();
  document.querySelector('.stats').hidden = !['overview','services'].includes(page);
  const board = byId('board');
  board.replaceChildren();
  if (page === 'overview') dashboard(board);
  if (page === 'nodes') nodeView(board);
  const list = document.querySelector('.list');
  list.hidden = !['services','configs','namespaces','events'].includes(page);
  if (!list.hidden) renderList();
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
// 圆环按健康实例占比绘制。空命名空间没有可计算的比率，显示占位符。
function ring(healthy, total) {
  const percent = total ? healthy / total : 0;
  const label = total ? Number((100*percent).toFixed(1)) + '%' : '—';
  const chart = svgNode('svg',{viewBox:'0 0 124 124','aria-hidden':'true'});
  const circle = {cx:62,cy:62,r:53,'stroke-width':11,fill:'none'};
  chart.append(svgNode('circle',{...circle,stroke:total ? '#f58a84' : '#edf0f6'}));
  // 将周长归一为 100，绿色弧段长度直接对应百分比，从正上方顺时针绘制。
  if (healthy) chart.append(svgNode('circle',{...circle,stroke:'#16b499',transform:'rotate(-90 62 62)',
    pathLength:100,'stroke-dasharray':(percent * 100) + ' 100'}));
  return el('div','donut',chart,el('div','',el('strong','',label),el('span','muted','健康率')));
}
// 按可用区的健康占比叠加绿色条。调用方只为已有实例的可用区绘图。
function bar(n, total) {
  const svg = svgNode('svg',{class:'bar',viewBox:'0 0 100 6',preserveAspectRatio:'none','aria-hidden':'true'});
  svg.append(svgNode('rect',{width:100,height:6,fill:'#f58a84'}));
  if (n) svg.append(svgNode('rect',{width:100*n/total,height:6,fill:'#16b499'}));
  return svg;
}
// 小型面板缺少记录时提供原因和下一步提示，不填充模拟数据。
function smallEmpty(title, description) {
  return el('div','small-empty',icon('layers'),el('strong','',title),hint(description));
}
// 与服务端 Instance.IsAvailable 的可用性规则保持一致。健康但禁用或零权重的实例仍不可用。
function available(host) {
  return host.healthy && host.enabled && host.weight > 0;
}
// 概览基于完整命名空间快照汇总，服务列表中的搜索和筛选不会改变这些统计值。
function dashboard(board) {
  const count = data.instances.length;
  const healthy = data.instances.filter(h => h.healthy).length;
  const ready = data.instances.filter(available).length;
  const breakdown = el('div','breakdown');
  for (const [name, number, css] of [['健康',healthy,'green'],['不健康',count-healthy,'coral'],['可用',ready,'gray']]) {
    breakdown.append(el('div','',el('span','dot ' + css),name,el('b','',String(number))));
  }
  const health = panel('实例健康度',link('服务列表','services'),
    el('div','health-chart', ring(healthy,count),breakdown),hint('可用实例须健康、已启用且权重大于 0。'));
  // 这里按业务实例的可用区归并，可跨多个服务统计同名机房。
  const groups = new Map();
  for (const host of data.instances) {
    const key = host.zone;
    const item = groups.get(key) || {name:key, healthy:0, total:0};
    item.total++;
    if (host.healthy) item.healthy++;
    groups.set(key,item);
  }
  const zones = el('div','zone-list');
  for (const item of [...groups.values()].sort((a,b) => b.total - a.total)) {
    const label = el('span','zone-label',item.name);
    label.title = item.name;
    const row = el('div','zone-overview',label,bar(item.healthy,item.total),
      el('span','ratio',item.healthy + ' / ' + item.total));
    zones.append(row);
  }
  const distribution = panel('可用区分布',el('span','muted','健康 / 总实例'),
    groups.size ? zones : smallEmpty('暂无可用区','注册实例后可查看各可用区的健康情况'));
  // 概览仅取前五条操作和前五个节点，完整列表通过右上角入口访问。
  const events = panel('最近操作',link('全部记录','events'),data.events.length ?
    el('div','timeline compact',...data.events.slice(0,5).map(e => eventRow(e, true))) :
    smallEmpty('暂无操作','当前命名空间的变更会显示在这里'));
  const servers = panel('服务端节点',link('节点详情','nodes'),nodeTable(data.nodes.slice(0,5),true));
  const left = el('div','dashboard-main',el('div','chart-grid',health,distribution),servers);
  board.append(el('div','dashboard',left,events));
}

// 切换集群卡片会改变服务端数据范围。节点表只列出当前集群的成员。
function nodeView(board) {
  const cards = el('div','cluster-cards');
  for (const c of clusters) {
    const count = c.onlineNodes + ' / ' + c.totalNodes + ' 在线';
    const active = c.clusterId === cluster.value;
    const pick = button('',() => switchCluster(c.clusterId),'panel cluster-card');
    pick.setAttribute('aria-pressed',String(active));
    pick.append(icon('cluster-icon'),el('div','',el('strong','',c.clusterId),hint(count)),
      active ? el('span','tag','当前') : icon('arrow'));
    cards.append(pick);
  }
  const current = data.nodes.filter(n => n.online).length + ' / ' + data.nodes.length + ' 在线';
  const nodes = panel('节点列表',el('span','muted',current),nodeTable(data.nodes,false));
  board.append(cards,nodes);
}
// 概览与集群详情共用节点表，紧凑视图省略节点地址。
function nodeTable(nodes, compact) {
  if (!nodes.length) return smallEmpty('暂无节点','当前集群没有节点信息');
  const list = el('div','node-list');
  const cols = compact ? ['节点 ID','状态','版本','最近心跳'] : ['节点 ID','地址','状态','版本','最近心跳'];
  const css = 'row nodes' + (compact ? ' brief' : '');
  list.append(el('div',css+' titles',...cols.map(c => el('span','',c))));
  for (const node of nodes) {
    const name = el('div','node-name',el('strong','',node.nodeId));
    // 不同集群可能复用节点 ID，标识接入节点时同时核对集群。
    if (node.clusterId === localCluster && node.nodeId === data.nodeId) name.append(el('span','tag','本机'));
    const row = el('div',css,name);
    if (!compact) row.append(el('span','mono',node.address || '—'));
    row.append(el('div','',el('span','status ' + (node.online ? 'ok' : 'bad'),node.online ? '在线' : '离线')),
      el('span','muted',node.version || '—'),el('time','',node.lastSeen > 0 ? time(node.lastSeen) : '—'));
    list.append(row);
  }
  return list;
}

// 审计展示和关键字匹配共用同一组操作名称。未知事件保留原始动作名。
const eventTitles = new Map(Object.entries({
  'config.publish':'发布配置', 'config.delete':'删除配置',
  'instance.register':'注册实例', 'instance.update':'更新实例', 'instance.delete':'注销实例',
  'instance.deregister':'注销实例', 'instance.expire':'实例过期',
  'namespace.create':'创建命名空间', 'namespace.update':'编辑命名空间', 'namespace.delete':'删除命名空间'
}));
// 概览优先显示操作目标，完整审计页额外显示动作标识和处理节点。
function eventRow(e, compact = false) {
  const kind = e.action.split('.')[0];
  const glyph = {config:'config',instance:'network',namespace:'layers'}[kind] || 'clock';
  const title = eventTitles.get(e.action) || e.action;
  const target = el('span','event-target',e.target);
  target.title = e.target;
  const actor = el('span','actor',e.actor || '—');
  const date = el('time','',compact ? new Date(e.createdAt).toLocaleString('zh-CN',{
    month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit',hour12:false
  }) : time(e.createdAt));
  date.title = time(e.createdAt);
  const body = el('div','event-body',el('div','event-header',el('strong','',title),date),target,actor);
  if (!compact) body.append(el('span','muted',e.nodeId ? e.action + ' · ' + e.nodeId : e.action));
  return el('div','event',el('i','event-icon ' + glyph,icon(glyph)),body);
}

// 各页面的列顺序与下方行渲染函数对应。审计使用时间线，不设置表头。
const columns = {
  services:['服务名称','分组','可用区','实例数','健康实例','操作'],
  configs:['配置键','分组','格式','版本','更新时间','操作'],
  namespaces:['命名空间 ID','描述','操作'],
  events:[]
};
// 按当前页面选取数据源。命名空间列表与顶部选择器使用相同的服务端数据。
function listData() {
  if (page === 'configs') return data.configs;
  if (page === 'events') return data.events;
  if (page === 'namespaces') return namespaceList(data);
  return services;
}
// 从未筛选的列表去重并排序，保留仍有效的当前选项。
function fillFilter(control, label, values) {
  const choices = [...new Set(values)].sort().map(value => [value,value]);
  choose(control,[[label,''],...choices],control.value);
}
// 在浏览器中筛选当前快照。各页匹配字段不同，配置搜索不包含正文。
function filteredItems(items) {
  const keyword = search.value.trim().toLowerCase();
  const matches = value => String(value || '').toLowerCase().includes(keyword);
  if (page === 'events') return items.filter(e =>
    [e.action,eventTitles.get(e.action),e.actor,e.target].some(matches));
  if (page === 'namespaces') return items.filter(n => [n.namespaceId,n.description].some(matches));
  const grouped = items.filter(s => !group.value || group.value === s.group);
  if (page === 'configs') return grouped.filter(c => [c.key,c.format].some(matches));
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
    if (hosts.length) result.push({...s,hosts});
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
  const prev = button('上一页',() => move(-1),'');
  const next = button('下一页',() => move(1),'');
  prev.disabled = pageIndex <= 0;
  next.disabled = pageIndex >= totalPages-1;
  pager.append(prev,(pageIndex + 1) + ' / ' + totalPages,next);
}
// 同步筛选控件、表头、分页、计数和空状态。服务发现与配置中心共用分组筛选。
function renderList() {
  if (!Object.hasOwn(columns,page)) return;
  const items = listData();
  const isService = page === 'services';
  const hasGroups = isService || page === 'configs';
  search.placeholder = {
    services:'搜索服务名、IP 或可用区', configs:'搜索配置键或配置格式',
    namespaces:'搜索命名空间 ID 或描述', events:'搜索操作、目标或操作人'
  }[page];
  group.hidden = !hasGroups;
  zone.hidden = healthFilter.hidden = !isService;
  if (hasGroups) fillFilter(group,'全部分组',items.map(item => item.group));
  if (isService) fillFilter(zone,'全部可用区',data.instances.map(h => h.zone));
  const cols = byId('cols');
  cols.className = 'row titles ' + page;
  cols.hidden = page === 'events';
  cols.replaceChildren(...columns[page].map(l => el('span','',l)));
  const filtered = filteredItems(items);
  const pageSize = 15, totalPages = Math.ceil(filtered.length / pageSize);
  // 删除最后一页的记录后回退到仍然存在的页，空结果保持第一页索引。
  pageIndex = Math.max(0,Math.min(pageIndex,totalPages-1));
  const current = filtered.slice(pageIndex * pageSize, (pageIndex + 1) * pageSize);
  const row = {services:serviceRow,configs:configRow,namespaces:namespaceRow,events:eventRow}[page];
  const results = byId('results');
  results.className = page === 'events' && current.length ? 'timeline' : '';
  results.replaceChildren(...current.map(item => row(item)));
  const units = {services:' 个服务',configs:' 条配置',namespaces:' 个命名空间',events:' 条记录'};
  byId('total').textContent = '共 ' + filtered.length + units[page];
  pagination(totalPages);
  byId('empty').hidden = filtered.length > 0;
  if (filtered.length) return;
  // 区分没有数据与没有匹配项，分别提供新建入口或清空筛选入口。
  const filteredOut = !!(search.value.trim() || group.value || zone.value || healthFilter.value);
  const emptyLabels = {
    services:['暂无注册服务','注册实例后可在这里查看服务与健康状态。','注册第一个实例'],
    configs:['暂无配置','发布配置后可在这里查看版本与内容。','发布第一条配置'],
    events:['暂无操作记录','当前命名空间的变更会显示在这里。',''],
    namespaces:['暂无命名空间','新建命名空间以隔离不同环境。','新建命名空间']
  };
  const [title,description,action] = filteredOut ?
    ['没有匹配结果','试试其他关键词或筛选条件。','清除筛选'] : emptyLabels[page];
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
  count.dataset.label = '实例';
  const zones = [...new Set(s.hosts.map(h => h.zone))];
  const zoneLabel = el('span','muted',zones.length === 1 ? zones[0] : zones.length + ' 个可用区');
  zoneLabel.title = zones.join('、');
  const status = el('span','status ' + (healthy === s.hosts.length ? 'ok' : 'bad'),healthy + ' / ' + s.hosts.length);
  status.title = '健康实例 / 总实例';
  const actions = el('div','actions');
  actions.append(canWrite() ? button('添加实例',() => register(s)) :
    button(expanded.has(s.key) ? '收起实例' : '查看实例',() => name.click()));
  const row = el('div','row services',el('div','',name),el('span','muted',s.group),zoneLabel,count,status,actions);
  const article = el('article','',row);
  if (expanded.has(s.key)) article.append(el('div','hosts',...s.hosts.map(hostRow)));
  return article;
}
// 显示实例的地址、健康标记和启用状态，写入角色可以编辑或注销。
function hostRow(host) {
  const actions = el('div','actions',button('详情',() => hostDetails(host)));
  if (canWrite()) actions.append(button('编辑',() => editHost(host)),button('注销',() => removeHost(host),'link danger'));
  return el('div','host',
    el('span','address',address(host)),
    el('span','status ' + (host.healthy ? 'ok' : 'bad'),host.healthy ? '健康' : '不健康'),
    el('span','cluster','可用区 ' + host.zone),
    el('span','muted',host.enabled ? '权重 ' + host.weight : '已禁用'),
    el('span','muted',host.ephemeral ? '临时' : '持久'),actions);
}
// 配置行提供内容、版本历史及按角色显示的编辑和删除入口。
function configRow(c) {
  const actions = el('div','actions',
    button(canWrite() ? '编辑' : '查看',() => configDialog(c)),button('历史',() => historyDialog(c)));
  if (canWrite()) actions.append(button('删除',() => removeConfig(c),'link danger'));
  return el('article','',el('div','row configs',
    el('div','',button(c.key,() => configDialog(c),'service-name')),el('span','muted',c.group),
    el('span','tag',c.format.toUpperCase()),el('span','muted','v' + c.revision),el('time','',time(c.modifiedAt)),actions));
}
// 当前命名空间显示选中标记。默认 public 空间不能删除。
function namespaceRow(item) {
  const id = item.namespaceId;
  const name = el('div','node-name',el('strong','',id));
  const actions = el('div','actions');
  if (id === ns.value) name.append(el('span','tag','当前'));
  else actions.append(button('切换',() => switchNamespace(id)));
  if (isAdmin()) {
    actions.append(button('编辑',() => namespaceDialog(item)));
    if (id !== 'public') actions.append(button('删除',() => removeNamespace(item),'link danger'));
  }
  return el('article','',el('div','row namespaces',name,el('span','muted',item.description || '—'),actions));
}
