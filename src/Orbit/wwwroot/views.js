'use strict';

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

function link(text, target) {
  const a = el('a','more',text, icon('arrow'));
  a.href = '#' + target;
  return a;
}
function panel(title, detail, ...content) {
  const header = el('div','panel-title',el('h2','',title));
  if (detail) header.append(detail);
  return el('section','panel',header,...content);
}
function svgNode(tag, values) {
  const node = document.createElementNS('http://www.w3.org/2000/svg',tag);
  for (const [attribute,value] of Object.entries(values)) node.setAttribute(attribute,value);
  return node;
}
function ring(healthy, total) {
  const percent = total ? healthy / total : 0;
  const label = total ? Number((100*percent).toFixed(1)) + '%' : '—';
  const chart = svgNode('svg',{viewBox:'0 0 124 124','aria-hidden':'true'});
  const circle = {cx:62,cy:62,r:53,'stroke-width':11,fill:'none'};
  chart.append(svgNode('circle',{...circle,stroke:total ? '#f58a84' : '#edf0f6'}));
  if (healthy) chart.append(svgNode('circle',{...circle,stroke:'#16b499',transform:'rotate(-90 62 62)',
    pathLength:100,'stroke-dasharray':(percent * 100) + ' 100'}));
  return el('div','donut',chart,el('div','',el('strong','',label),el('span','muted','健康率')));
}
function bar(n, total) {
  const svg = svgNode('svg',{class:'bar',viewBox:'0 0 100 6',preserveAspectRatio:'none','aria-hidden':'true'});
  svg.append(svgNode('rect',{width:100,height:6,fill:'#f58a84'}));
  if (n) svg.append(svgNode('rect',{width:100*n/total,height:6,fill:'#16b499'}));
  return svg;
}
function smallEmpty(title, description) {
  return el('div','small-empty',icon('layers'),el('strong','',title),hint(description));
}
function available(host) {
  return host.healthy && host.enabled && host.weight > 0;
}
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
  const groups = new Map();
  for (const host of data.instances) {
    const key = host.clusterName;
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
  const distribution = panel('服务集群分布',el('span','muted','健康 / 总实例'),
    groups.size ? zones : smallEmpty('暂无服务集群','注册实例后可查看各服务集群的健康情况'));
  const events = panel('最近操作',link('全部记录','events'),data.events.length ?
    el('div','timeline compact',...data.events.slice(0,5).map(e => eventRow(e, true))) :
    smallEmpty('暂无操作','当前命名空间的变更会显示在这里'));
  const servers = panel('服务端节点',link('节点详情','nodes'),nodeTable(data.nodes.slice(0,5),true));
  const left = el('div','dashboard-main',el('div','chart-grid',health,distribution),servers);
  board.append(el('div','dashboard',left,events));
}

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
function nodeTable(nodes, compact) {
  if (!nodes.length) return smallEmpty('暂无节点','当前集群没有节点信息');
  const list = el('div','node-list');
  const cols = compact ? ['节点 ID','状态','版本','最近心跳'] : ['节点 ID','地址','状态','版本','最近心跳'];
  const css = 'row nodes' + (compact ? ' brief' : '');
  list.append(el('div',css+' titles',...cols.map(c => el('span','',c))));
  for (const node of nodes) {
    const name = el('div','node-name',el('strong','',node.nodeId));
    if (node.clusterId === localCluster && node.nodeId === data.nodeId) name.append(el('span','tag','本机'));
    const row = el('div',css,name);
    if (!compact) row.append(el('span','mono',node.address || '—'));
    row.append(el('div','',el('span','status ' + (node.online ? 'ok' : 'bad'),node.online ? '在线' : '离线')),
      el('span','muted',node.version || '—'),el('time','',node.lastSeen > 0 ? time(node.lastSeen) : '—'));
    list.append(row);
  }
  return list;
}

const eventTitles = new Map(Object.entries({
  'config.publish':'发布配置', 'config.delete':'删除配置',
  'instance.register':'注册实例', 'instance.update':'更新实例', 'instance.delete':'注销实例',
  'instance.deregister':'注销实例', 'instance.expire':'实例过期',
  'namespace.create':'创建命名空间', 'namespace.update':'编辑命名空间', 'namespace.delete':'删除命名空间'
}));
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

const columns = {
  services:['服务名称','分组','服务集群','实例数','健康实例','操作'],
  configs:['Data ID','分组','类型','版本','更新时间','操作'],
  namespaces:['命名空间 ID','描述','操作'],
  events:[]
};
function listData() {
  if (page === 'configs') return data.configs;
  if (page === 'events') return data.events;
  if (page === 'namespaces') {
    const details = new Map(data.namespaceDetails.map(n => [n.namespaceId,n.description]));
    return Array.from(ns.options, o => ({namespaceId:o.value,description:details.get(o.value) || ''}));
  }
  return services;
}
function fillFilter(control, label, values) {
  const choices = [...new Set(values)].sort().map(value => [value,value]);
  choose(control,[[label,''],...choices],control.value);
}
function filteredItems(items) {
  const keyword = search.value.trim().toLowerCase();
  const matches = value => String(value || '').toLowerCase().includes(keyword);
  if (page === 'events') return items.filter(e =>
    [e.action,eventTitles.get(e.action),e.actor,e.target].some(matches));
  if (page === 'namespaces') return items.filter(n => [n.namespaceId,n.description].some(matches));
  const grouped = items.filter(s => !group.value || group.value === s.group);
  if (page === 'configs') return grouped.filter(c => [c.dataId,c.type].some(matches));
  const result = [];
  for (const s of grouped) {
    const hosts = s.hosts.filter(h => {
      if (zone.value && h.clusterName !== zone.value) return false;
      if (healthFilter.value === 'ok' && !h.healthy) return false;
      if (healthFilter.value === 'bad' && h.healthy) return false;
      if (healthFilter.value === 'off' && h.enabled) return false;
      if (healthFilter.value === 'ready' && !available(h)) return false;
      if (healthFilter.value === 'unavailable' && available(h)) return false;
      return !keyword || [s.name,address(h),h.clusterName].some(matches);
    });
    if (hosts.length) result.push({...s,hosts});
  }
  return result;
}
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
function renderList() {
  if (!Object.hasOwn(columns,page)) return;
  const items = listData();
  const isService = page === 'services';
  const hasGroups = isService || page === 'configs';
  search.placeholder = {
    services:'搜索服务名、IP 或服务集群', configs:'搜索 Data ID 或配置类型',
    namespaces:'搜索命名空间 ID 或描述', events:'搜索操作、目标或操作人'
  }[page];
  group.hidden = !hasGroups;
  zone.hidden = healthFilter.hidden = !isService;
  if (hasGroups) fillFilter(group,'全部分组',items.map(item => item.group));
  if (isService) fillFilter(zone,'全部服务集群',data.instances.map(h => h.clusterName));
  const cols = byId('cols');
  cols.className = 'row titles ' + page;
  cols.hidden = page === 'events';
  cols.replaceChildren(...columns[page].map(l => el('span','',l)));
  const filtered = filteredItems(items);
  const pageSize = 15, totalPages = Math.ceil(filtered.length / pageSize);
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

function serviceRow(s) {
  const healthy = s.hosts.filter(h => h.healthy).length;
  const name = button('', () => {
    if (expanded.has(s.key)) expanded.delete(s.key);
    else expanded.add(s.key);
    const replacement = serviceRow(s);
    article.replaceWith(replacement);
    replacement.querySelector('button').focus({preventScroll:true});
  },'service-name');
  name.append(icon('chevron'), s.name);
  name.setAttribute('aria-expanded',String(expanded.has(s.key)));
  const count = el('span','',String(s.hosts.length));
  count.dataset.label = '实例';
  const clusterNames = [...new Set(s.hosts.map(h => h.clusterName))];
  const serviceCluster = el('span','muted',clusterNames.length === 1 ? clusterNames[0] : clusterNames.length + ' 个集群');
  serviceCluster.title = clusterNames.join('、');
  const status = el('span','status ' + (healthy === s.hosts.length ? 'ok' : 'bad'),healthy + ' / ' + s.hosts.length);
  status.title = '健康实例 / 总实例';
  const actions = el('div','actions');
  actions.append(canWrite() ? button('添加实例',() => register(s)) :
    button(expanded.has(s.key) ? '收起实例' : '查看实例',() => name.click()));
  const row = el('div','row services',el('div','',name),el('span','muted',s.group),serviceCluster,count,status,actions);
  const article = el('article','',row);
  if (expanded.has(s.key)) article.append(el('div','hosts',...s.hosts.map(hostRow)));
  return article;
}
function hostRow(host) {
  const actions = el('div','actions',button('详情',() => hostDetails(host)));
  if (canWrite()) actions.append(button('编辑',() => editHost(host)),button('注销',() => removeHost(host),'link danger'));
  return el('div','host',
    el('span','address',address(host)),
    el('span','status ' + (host.healthy ? 'ok' : 'bad'),host.healthy ? '健康' : '不健康'),
    el('span','cluster','集群 ' + host.clusterName),
    el('span','muted',host.enabled ? '权重 ' + host.weight : '已禁用'),
    el('span','muted',host.ephemeral ? '临时' : '持久'),actions);
}
function configRow(c) {
  const actions = el('div','actions',
    button(canWrite() ? '编辑' : '查看',() => configDialog(c)),button('历史',() => historyDialog(c)));
  if (canWrite()) actions.append(button('删除',() => removeConfig(c),'link danger'));
  return el('article','',el('div','row configs',
    el('div','',button(c.dataId,() => configDialog(c),'service-name')),el('span','muted',c.group),
    el('span','tag',c.type.toUpperCase()),el('span','muted','v' + c.revision),el('time','',time(c.modifiedAt)),actions));
}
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
