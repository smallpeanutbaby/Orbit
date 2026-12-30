'use strict';

// 页面只保留显示偏好。切换空间或导航时清空，避免将上一空间的筛选套在新资源上。
let applicationSearch = '', applicationTeam = '', applicationTab = 'services';
function resetApplications() {
  applicationSearch = applicationTeam = '';
  applicationTab = 'services';
}

function matchingApplications(items, keyword, team) {
  const query = keyword.trim().toLowerCase();
  return items.filter(app => (!team || app.team === team) && (!query ||
    [app.name,app.code,app.owner,app.team,...app.services.map(s => s.service),...app.configs.map(c => c.key)]
      .some(value => value?.toLowerCase().includes(query))));
}

// 图只显示直接关系。一个应用可以同时处于上游与下游，保留两个方向，不展开循环依赖。
// 服务端已按访问权限裁剪可见的应用，不用资源名称推断缺失的节点。
function applicationNeighbors(detail, items) {
  const index = new Map(items.map(x => [x.code,x]));
  const resolve = list => list.map(code => index.get(code)).filter(Boolean);
  return {upstream:resolve(detail.dependents),downstream:resolve(detail.application.dependsOn)};
}

function appLink(app, css, ...children) {
  const a = el('a',css,...children);
  a.href = '#applications?code=' + encodeURIComponent(app.code);
  a.title = app.name + ' · ' + app.code;
  return a;
}

function appBadge(app) {
  // 颜色只区分应用，不代表运行状态。相同编码在卡片与拓扑中使用同一颜色。
  const tint = [...app.code].reduce((n,c) => n + c.charCodeAt(0),0) % 5;
  return el('i','app-badge tint-' + tint,icon('apps'));
}

function appCard(app) {
  const info = el('div','app-identity',el('strong','',app.name),el('span','mono',app.code));
  const stats = el('div','app-stats',
    el('span','',icon('network'),app.services.length + ' 个服务'),
    el('span','',icon('config'),app.configs.length + ' 条配置'),
    el('span','',icon('arrow'),app.dependsOn.length + ' 个依赖'));
  return appLink(app,'panel app-card',el('div','app-heading',appBadge(app),info,icon('chevron')),
    el('div','between',hint([app.team,app.owner].filter(Boolean).join(' · ')),el('span','tag',app.version || '未标版本')),
    stats);
}

function appCatalog(items) {
  const input = el('input');
  Object.assign(input,{type:'search',value:applicationSearch,placeholder:'搜索名称、编码、负责人、服务或配置键'});
  input.setAttribute('aria-label',input.placeholder);
  const teams = el('select');
  teams.setAttribute('aria-label','按团队筛选');
  fillFilter(teams,'所有团队',items.map(app => app.team).filter(Boolean));
  if ([...teams.options].some(option => option.value === applicationTeam)) teams.value = applicationTeam;
  const total = el('span','muted');
  const grid = el('div','app-catalog');
  function filter() {
    applicationSearch = input.value;
    applicationTeam = teams.value;
    const filtered = matchingApplications(items,applicationSearch,applicationTeam);
    total.textContent = '共 ' + filtered.length + ' 个应用';
    grid.replaceChildren(...filtered.map(appCard));
    if (!filtered.length)
      grid.append(el('div','panel',items.length ? smallEmpty('没有匹配的应用','请更换团队或搜索词。') :
        smallEmpty('暂无可见应用',isAdmin() ? '点击“新建应用”，选择本空间内的服务和配置。' : '请联系管理员确认应用关联和资源授权。')));
  }
  input.oninput = teams.onchange = filter;
  filter();
  return el('div','app-browser',el('div','filters panel',el('div','search',icon('search-icon'),input),teams,
    button('重置',() => { input.value = teams.value = ''; filter(); }),total),grid);
}

// 左右列使用相同的行高并垂直居中。坐标按行数归一，容器改变宽度时无需重新测量 DOM。
function relationLines(count, reverse) {
  const height = Math.max(1,count) * 76;
  const svg = svgNode('svg',{class:'flow-wires',viewBox:'0 0 100 ' + height,
    preserveAspectRatio:'none','aria-hidden':'true'});
  for (let i = 0; i < count; i++) {
    const y = i * 76 + 38;
    const start = reverse ? y : height / 2;
    const end = reverse ? height / 2 : y;
    svg.append(svgNode('path',{d:'M0 ' + start + ' C48 ' + start + ' 52 ' + end + ' 98 ' + end,
      'vector-effect':'non-scaling-stroke'}));
    svg.append(svgNode('path',{d:'M92 ' + (end - 4) + ' L98 ' + end + ' L92 ' + (end + 4),
      'vector-effect':'non-scaling-stroke'}));
  }
  return svg;
}

function applicationFlow(app, {upstream,downstream}) {
  const point = a => [appBadge(a),el('div','app-identity',el('strong','',a.name),el('span','mono',a.code))];
  const side = (list,empty,upstream) => {
    const column = el('div','flow-points',...list.map(a => appLink(a,'flow-point',...point(a))));
    // 各侧独立决定自身连线高度。一侧只有一条记录时，也要与另一侧的中线对齐。
    if (list.length) column.append(relationLines(list.length,upstream));
    else column.append(el('span','muted',empty));
    return column;
  };
  const graph = el('div','flow-canvas',
    el('div','flow-axis',el('span','','上游应用 · ' + upstream.length),el('span','','当前应用'),
      el('span','','下游依赖 · ' + downstream.length)),
    el('div','flow-map',side(upstream,'暂无上游',true),
      el('div','flow-point current',...point(app)),
      side(downstream,'暂无依赖',false)));
  return panel('依赖拓扑',hint('箭头从调用方指向被依赖方 · 按应用声明绘制'),el('div','flow-scroll',graph));
}

// 关联允许先于实际部署。未找到服务或配置时仍显示声明，避免空部署被误解为关联丢失。
function applicationService(s, instances) {
  const hosts = instances.filter(h => h.group === s.group && h.service === s.service);
  const healthy = hosts.filter(h => h.healthy).length;
  const actions = el('div','actions');
  if (isAdmin()) actions.append(subscriptionLink('订阅者',{kind:'service',group:s.group,name:s.service}));
  if (writable('service',s)) actions.append(button('添加实例',() => register({group:s.group,name:s.service})));
  const head = el('div','resource-row',
    el('div','resource-title',el('strong','',s.service),hint(s.group)),
    el('span','status ' + (!hosts.length ? '' : healthy === hosts.length ? 'ok' : 'bad'),
      hosts.length ? '健康 ' + healthy + ' / ' + hosts.length : '暂无实例'),actions);
  const section = el('article','app-service',head);
  if (hosts.length) section.append(el('div','hosts',...hosts.map(hostRow)));
  return section;
}

function applicationConfig(ref, configs) {
  const current = configs.find(c => c.group === ref.group && c.key === ref.key);
  if (current) return configRow(current);
  return el('article','resource-row',el('div','resource-title',el('strong','',ref.key),hint(ref.group)),hint('暂无正式版本'));
}

function applicationCredential(account) {
  const status = !account.enabled ? '已禁用' : account.hasCredential ? '已启用' : '待轮换';
  return el('article','resource-row',el('strong','',account.username),
    el('span','status ' + (status === '已启用' ? 'ok' : ''),status),link('账号与授权','accounts'));
}

function applicationResources(detail) {
  const {application:app,instances,configs,releases,accounts} = detail;
  const tabs = [
    ['services','服务与实例',app.services,s => applicationService(s,instances)],
    ['configs','关联配置',app.configs,c => applicationConfig(c,configs)],
    ['releases','近期发布',releases,releaseRow]
  ];
  if (pageVisible(data,'accounts')) tabs.push(['accounts','服务账号',accounts,applicationCredential]);
  const choices = el('div','app-tabs');
  const content = el('div','app-resources');
  function activate(tab) {
    const [key,label,items,renderer] = tab;
    applicationTab = key;
    for (const b of choices.children) b.setAttribute('aria-pressed',String(b.dataset.tab === key));
    content.replaceChildren(...items.map(renderer));
    if (!items.length) content.append(smallEmpty('暂无' + label,key === 'releases' ?
      '此处只展示关联配置的审批记录。' : '当前应用下没有相关的可见资源。'));
  }
  for (const tab of tabs) {
    const b = button(tab[1],() => activate(tab),'');
    b.append(el('span','',String(tab[2].length)));
    b.dataset.tab = tab[0];
    choices.append(b);
  }
  activate(tabs.find(tab => tab[0] === applicationTab) || tabs[0]);
  return el('section','panel',choices,content);
}

function applicationProfile(detail, items) {
  const app = detail.application;
  const actions = el('div','actions');
  if (isAdmin()) actions.append(subscriptionLink('订阅与监听',{appId:app.code}),
    button('编辑应用',() => applicationDialog(app),''),button('删除',() => deleteApplication(app),'link danger'));
  const back = link('应用列表','applications');
  back.prepend(icon('chevron'));
  const info = el('div','app-summary',back,
    el('div','between',el('div','app-heading',appBadge(app),el('div','app-identity',
      el('h2','',app.name),el('span','mono',app.code)),...(app.version ? [el('span','tag',app.version)] : [])),actions),
    el('div','app-details',hint('负责人 · ' + app.owner),hint('团队 · ' + (app.team || '未设置')),
      hint('更新于 ' + time(app.updatedAt))));
  if (app.description) info.append(el('p','app-description',app.description));
  return el('div','app-profile',el('section','panel',info),applicationFlow(app,applicationNeighbors(detail,items)),
    applicationResources(detail));
}

async function renderApplications(board) {
  const seq = ++remoteRequest;
  const code = routeQuery().get('code');
  if (!board.childElementCount) board.append(hint('正在加载应用…'));
  try {
    if (code !== null && !/^[a-z0-9][a-z0-9._-]{0,63}$/.test(code)) throw new Error('应用编码无效。');
    const [catalog,detail] = await Promise.all([api.applications(ns.value),code && api.application(ns.value,code)]);
    if (seq !== remoteRequest || !data || board.contains(document.activeElement) &&
        document.activeElement.matches('input,select')) return;
    board.replaceChildren(detail ? applicationProfile(detail,catalog.items) : appCatalog(catalog.items));
  } catch (error) {
    if (seq === remoteRequest && data) board.replaceChildren(el('div','error','加载应用失败 · ' + error.message,
      code ? link('返回应用列表','applications') : button('重试',() => refresh(true))));
  }
}

if (typeof module !== 'undefined' && module.exports)
  module.exports = {applicationNeighbors,matchingApplications};
