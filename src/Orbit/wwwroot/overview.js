'use strict';

// 与服务端 Instance.IsAvailable 的可用性规则保持一致。健康但禁用或零权重的实例仍不可用。
function available(host) {
  return host.healthy && host.enabled && host.weight > 0;
}
// 健康检查和可用性是不同维度。健康实例未启用或权重为零时也不接收流量。
// 每个实例只归入一种状态，避免环图重复计数。分组和明细均使用同一份可见快照。
function availability(hosts) {
  const totals = {ready:0,paused:0,failed:0,total:hosts.length};
  for (const h of hosts) {
    if (available(h)) totals.ready++;
    else if (h.healthy) totals.paused++;
    else totals.failed++;
  }
  return totals;
}

function availabilityStates() {
  return [
    ['ready',tr('可用')],['paused',tr('禁用或零权重')],['failed',tr('不健康')]
  ];
}

function readinessChart(summary) {
  const legend = el('div','readiness-legend');
  const svg = svgNode('svg',{viewBox:'0 0 132 132','aria-hidden':'true'});
  const circle = {cx:66,cy:66,r:54,'stroke-width':13,fill:'none',pathLength:100,'stroke-linecap':'butt'};
  if (!summary.total) svg.append(svgNode('circle',{...circle,stroke:'#edf0f6'}));
  let start = 0;
  for (const [key,label] of availabilityStates()) {
    const count = summary[key];
    legend.append(el('div',key,el('i',''),el('span','',label),el('strong','',String(count))));
    if (!count) continue;
    const arc = count * 100 / summary.total;
    svg.append(svgNode('circle',{...circle,class:key,transform:'rotate(-90 66 66)',
      'stroke-dasharray':arc + ' 100','stroke-dashoffset':-start}));
    start += arc;
  }
  const rate = summary.total ? Number((100 * summary.ready / summary.total).toFixed(1)) + '%' : '—';
  const dial = el('div','readiness-dial',svg,el('div','',el('strong','',rate),el('span','muted',tr('可用率'))));
  return panel(tr('实例状态'),hint(tr('{0} 个实例',summary.total)),el('div','readiness',dial,legend));
}

// 同一区域可能部署多个实例。每格直接显示可用实例数与总数，
// 点击时始终展开真实地址，不将实例总数或地区名称当作唯一定位依据。
function zoneCell(service, zone, hosts) {
  if (!hosts?.length) return el('td','zone-none','—');
  const totals = availability(hosts);
  const title = service.group + ' / ' + service.name + ' · ' + zone;
  const description = availabilityStates().map(([key,label]) => label + ' ' + totals[key]).join(tr('，'));
  const open = () => {
    if (hosts.length === 1) return hostDetails(hosts[0]);
    const rows = hosts.map(host => {
      const state = available(host) ? tr('可用') : !host.healthy ? tr('不健康') : host.enabled ? tr('零权重') : tr('禁用');
      return el('div','between',button(address(host),() => hostDetails(host)),hint(state));
    });
    dialog(tr('可用区实例'),[el('strong','',title),...rows]);
  };
  const cell = button('',open,'zone-cell');
  cell.title = title + ' · ' + description;
  cell.setAttribute('aria-label',cell.title);
  // 同时提供数字和状态图标，无法分辨颜色时也能看出每个区域的可用比例。
  const state = totals.failed ? 'failed' : totals.paused ? 'paused' : 'ready';
  cell.classList.add(state);
  const count = totals.ready + ' / ' + totals.total;
  cell.append(el('span','zone-value',icon(state + '-symbol'),count));
  return el('td','',cell);
}

// 先按服务和可用区分别统计。若不同分组中出现同名服务，保留各自的行并显式标注分组。
function serviceDistribution(items) {
  const groups = new Map(), occurrences = new Map();
  const rows = items.map(service => {
    occurrences.set(service.name,(occurrences.get(service.name) || 0) + 1);
    const hosts = new Map();
    for (const host of service.hosts) {
      const zone = host.zone;
      if (!hosts.has(zone)) hosts.set(zone,[]);
      hosts.get(zone).push(host);
      const aggregate = groups.get(zone) ?? {name:zone,total:0,ready:0};
      aggregate.total++;
      if (available(host)) aggregate.ready++;
      groups.set(zone,aggregate);
    }
    return {service,hosts,...availability(service.hosts)};
  });
  const order = (a,b) => (b.total - b.ready) - (a.total - a.ready) || b.total - a.total;
  rows.sort(order);
  const zones = [...groups.values()].sort((a,b) => a.name.localeCompare(b.name));
  return {rows,zones,occurrences};
}

// 优先展示有不可用实例的服务。行列都按页渲染。定时刷新保持翻页位置，切换范围后重置。
let matrixScope, firstService = 0, firstZone = 0;
function serviceMatrix(items) {
  const target = pageVisible(data,'services') ? link(tr('服务列表'),'services') : null;
  const scope = JSON.stringify([data.clusterId,data.namespaceId,data.username]);
  if (scope !== matrixScope || !items.length) {
    firstService = firstZone = 0;
    matrixScope = scope;
  }
  if (!items.length) return panel(tr('服务分布'),target,
    smallEmpty(tr('暂无可见服务'),tr('注册实例后可按可用区查看实例状态。')));
  const {rows,zones,occurrences} = serviceDistribution(items);
  const matrix = el('div','service-matrix');
  const serviceSize = 8, zoneSize = 3;
  firstService = Math.min(firstService,Math.floor((rows.length - 1) / serviceSize) * serviceSize);
  firstZone = Math.min(firstZone,Math.floor((zones.length - 1) / zoneSize) * zoneSize);
  function draw() {
    const slice = zones.slice(firstZone,firstZone + zoneSize);
    const table = el('table','');
    table.setAttribute('aria-label',tr('各服务在可用区内的实例状态'));
    const labels = el('tr','',el('th','',tr('服务名称')));
    for (const zone of slice) {
      const name = el('span','',zone.name);
      name.title = zone.name;
      labels.append(el('th','',name,el('small','',zone.ready + ' / ' + zone.total,el('span','ratio-label',tr(' 可用')))));
    }
    labels.append(el('th','',tr('可用'),el('span','ratio-label',tr(' / 总数'))));
    const body = el('tbody','');
    for (const item of rows.slice(firstService,firstService + serviceSize)) {
      const {service,hosts,ready,total} = item;
      const name = el('span','',service.name);
      name.title = service.group + ' / ' + service.name;
      const heading = el('th','',name);
      if (occurrences.get(service.name) > 1) heading.append(el('small','muted',service.group));
      const row = el('tr','',heading);
      for (const zone of slice) row.append(zoneCell(service,zone.name,hosts.get(zone.name)));
      const severity = item.failed ? 'failed' : item.paused ? 'paused' : '';
      row.append(el('td','service-ratio ' + severity,el('strong','',String(ready)),' / ' + total));
      body.append(row);
    }
    table.append(el('thead','',labels),body);
    const foot = el('div','matrix-foot');
    function steps(label,start,size,total,set) {
      if (total <= size) return;
      const prev = button('‹',() => { set(start - size); draw(); },'');
      const next = button('›',() => { set(start + size); draw(); },'');
      prev.disabled = start === 0;
      next.disabled = start + size >= total;
      prev.setAttribute('aria-label',tr('上一页') + ' · ' + label);
      next.setAttribute('aria-label',tr('下一页') + ' · ' + label);
      foot.append(el('div','',label,prev,(1 + start / size) + ' / ' + Math.ceil(total / size),next));
    }
    steps(tr('服务'),firstService,serviceSize,rows.length,n => firstService = n);
    steps(tr('可用区'),firstZone,zoneSize,zones.length,n => firstZone = n);
    matrix.replaceChildren(el('div','matrix-scroll',table),foot);
  }
  draw();
  return panel(tr('服务分布'),target,matrix);
}

// 初始空间没有服务和配置，展示可用入口，不把演示数据混入实际快照。
// 即使只有应用资料、尚未部署实例，也允许直接进入应用中心。
function startPanel() {
  const links = el('div','start-links');
  for (const [key,symbol,description] of [
    ['applications','apps',tr('维护负责人、关联服务与依赖')],
    ['services','network',tr('注册实例，查看可用区与端点')],
    ['configs','config',tr('发布配置，跟踪版本与变更')]
  ]) {
    if (!pageVisible(data,key)) continue;
    const row = el('a','start-link',el('i','',icon(symbol)),
      el('div','',el('strong','',pages()[key][0]),hint(description)),icon('chevron'));
    row.href = '#' + key;
    links.append(row);
  }
  return panel(tr('工作区入口'),null,links);
}

function dashboard(board) {
  const matrix = !services.length && !data.configs.length ? startPanel() : serviceMatrix(services.filter(s => s.hosts.length));
  const health = readinessChart(availability(data.instances));
  const left = el('div','overview-column',matrix);
  const right = el('div','overview-column',health);
  if (isAdmin()) {
    left.append(panel(tr('服务端节点'),link(tr('节点详情'),'nodes'),nodeTable(data.nodes.slice(0,5),true)));
    const activity = data.events.length ?
      el('div','timeline compact',...data.events.slice(0,5).map(e => eventRow(e,true))) :
      smallEmpty(tr('暂无操作'),tr('当前命名空间的变更会显示在这里。'));
    right.append(panel(tr('最近操作'),link(tr('全部记录'),'events'),activity));
  }
  board.append(el('div','overview-board',left,right));
}

if (typeof module !== 'undefined' && module.exports) module.exports = {availability,serviceDistribution};
