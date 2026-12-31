'use strict';

// 页面只保留显示偏好。切换空间或导航时清空，避免将上一空间的筛选套在新资源上。
let applicationSearch = '', applicationTeam = '', applicationOrder = '', applicationTab = 'services';
function resetApplications() {
  applicationSearch = applicationTeam = applicationOrder = '';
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

// 只按完整的编码片段选择图标，避免把 display 当作 pay。未命中时仍使用通用包图标。
// 图形与颜色仅帮助辨认应用，不代表运行状态、授权或服务类型。
const badgeFamilies = [
  ['cart-icon',0,['order','orders','cart','checkout']],
  ['wallet-icon',1,['wallet','payment','payments','pay','billing']],
  ['users-icon',2,['user','users','account','customer','member','identity']],
  ['bell-icon',4,['message','messaging','notify','notification','notifications']],
  ['store-icon',3,['store','shop','storefront','mall']],
  ['briefcase-icon',5,['office','merchant','business','admin']],
  ['search-icon',2,['search','indexer']],
  ['layers',1,['catalog','product','products']],
  ['box-icon',4,['inventory','warehouse','stock']],
  ['network',0,['gateway','proxy','router']]
];

function badgeStyle(code) {
  const words = code.split(/[-_.]/);
  const family = badgeFamilies.find(([, ,keys]) => keys.some(key => words.includes(key)));
  if (family) return {symbol:family[0],tint:family[1]};
  const tint = [...code].reduce((n,c) => n + c.charCodeAt(0),0) % 6;
  return {symbol:'apps',tint};
}

function appBadge(app) {
  const {symbol,tint} = badgeStyle(app.code);
  return el('i','app-badge tint-' + tint,icon(symbol));
}

function appCard(app) {
  const info = el('div','app-identity',el('strong','',app.name),el('span','mono',app.code));
  const stat = (symbol,label,items) => el('span','',icon(symbol),label,el('b','',String(items.length)));
  const stats = el('div','app-stats',stat('network',tr('服务'),app.services),
    stat('config',tr('配置'),app.configs),stat('arrow',tr('依赖'),app.dependsOn));
  const owner = el('span','app-owner',icon('users-icon'),[app.team,app.owner].filter(Boolean).join(' · '));
  return appLink(app,'panel app-card',el('div','app-heading',appBadge(app),info,icon('chevron')),
    el('div','between',owner,el('span','tag',app.version || tr('未标版本'))),stats);
}

// 两种密度共用同一组应用链接，切换时保留搜索、筛选与键盘焦点，无需重新取数。
function layoutControl(grid) {
  const control = el('div','catalog-layout');
  control.setAttribute('role','group');
  control.setAttribute('aria-label',tr('应用视图'));
  function select(list) {
    grid.classList.toggle('as-list',list);
    cards.setAttribute('aria-pressed',String(!list));
    rows.setAttribute('aria-pressed',String(list));
  }
  function option(name,label,symbol) {
    const item = button('',() => {
      select(name === 'list');
      viewPreference('catalog',name);
    },'');
    item.title = label;
    item.setAttribute('aria-label',label);
    item.append(icon(symbol));
    return item;
  }
  const cards = option('cards',tr('卡片视图'),'grid');
  const rows = option('list',tr('列表视图'),'rows-icon');
  control.append(cards,rows);
  select(viewPreference('catalog') === 'list');
  return control;
}

// 排序作用于查询结果的副本。同分时用应用编码保证两轮自动刷新之间的顺序稳定。
function orderedApplications(items, order) {
  if (!order) return items;
  const score = app => order === 'recent' ? app.updatedAt : app.services.length;
  return [...items].sort((a,b) => score(b) - score(a) || a.code.localeCompare(b.code));
}

function appCatalog(items) {
  const input = el('input');
  Object.assign(input,{type:'search',value:applicationSearch,placeholder:tr('搜索应用、负责人、服务或配置键')});
  input.setAttribute('aria-label',input.placeholder);
  const teams = el('select');
  teams.setAttribute('aria-label',tr('按团队筛选'));
  fillFilter(teams,tr('所有团队'),items.map(app => app.team).filter(Boolean));
  if ([...teams.options].some(option => option.value === applicationTeam)) teams.value = applicationTeam;
  const order = el('select');
  order.setAttribute('aria-label',tr('应用排序'));
  choose(order,[[tr('按编码排序'),''],[tr('最近更新'),'recent'],[tr('服务数从多到少'),'services']],applicationOrder);
  const total = el('span','muted');
  total.setAttribute('aria-live','polite');
  const grid = el('div','app-catalog');
  function filter() {
    applicationSearch = input.value;
    applicationTeam = teams.value;
    applicationOrder = order.value;
    const filtered = orderedApplications(matchingApplications(items,applicationSearch,applicationTeam),applicationOrder);
    total.textContent = tr('共 {0} 个应用',filtered.length);
    grid.replaceChildren(...filtered.map(appCard));
    if (!filtered.length)
      grid.append(el('div','panel',items.length ? smallEmpty(tr('没有匹配的应用'),tr('请更换团队或搜索词。')) :
        smallEmpty(tr('暂无可见应用'),isAdmin() ? tr('点击“新建应用”，选择本空间内的服务和配置。') : tr('请联系管理员确认应用关联和资源授权。'))));
  }
  input.oninput = teams.onchange = order.onchange = filter;
  filter();
  return el('div','app-browser',el('div','filters panel',el('div','search',icon('search-icon'),input),teams,order,
    button(tr('重置'),() => { input.value = teams.value = order.value = ''; filter(); }),total,layoutControl(grid)),grid);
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
    el('div','flow-axis',el('span','',tr('上游应用 · ') + upstream.length),el('span','',tr('当前应用')),
      el('span','',tr('下游依赖 · ') + downstream.length)),
    el('div','flow-map',side(upstream,tr('暂无上游'),true),
      el('div','flow-point current',...point(app)),
      side(downstream,tr('暂无依赖'),false)));
  return panel(tr('依赖拓扑'),hint(tr('按应用声明绘制 · 箭头指向被依赖方')),el('div','flow-scroll',graph));
}

// 关联允许先于实际部署。未找到服务或配置时仍显示声明，避免空部署被误解为关联丢失。
function applicationService(s, instances) {
  const hosts = instances.filter(h => h.group === s.group && h.service === s.service);
  const healthy = hosts.filter(h => h.healthy).length;
  const actions = el('div','actions');
  if (isAdmin()) actions.append(subscriptionLink(tr('订阅者'),{kind:'service',group:s.group,name:s.service}));
  if (writable('service',s)) actions.append(button(tr('添加实例'),() => register({group:s.group,name:s.service})));
  const head = el('div','resource-row',
    el('div','resource-title',el('strong','',s.service),hint(s.group)),
    el('span','status ' + (!hosts.length ? '' : healthy === hosts.length ? 'ok' : 'bad'),
      hosts.length ? tr('健康 ') + healthy + ' / ' + hosts.length : tr('暂无实例')),actions);
  const section = el('article','app-service',head);
  if (hosts.length) section.append(el('div','hosts',...hosts.map(hostRow)));
  return section;
}

function applicationConfig(ref, configs) {
  const current = configs.find(c => c.group === ref.group && c.key === ref.key);
  if (current) return configRow(current);
  return el('article','resource-row',el('div','resource-title',el('strong','',ref.key),hint(ref.group)),hint(tr('暂无正式版本')));
}

function applicationCredential(account) {
  const status = !account.enabled ? tr('已禁用') : account.hasCredential ? tr('已启用') : tr('需要新密码');
  return el('article','resource-row',el('strong','',account.username),
    el('span','status ' + (account.enabled && account.hasCredential ? 'ok' : ''),status),link(tr('账号与授权'),'accounts'));
}

function applicationResources(detail) {
  const {application:app,instances,configs,releases,accounts} = detail;
  const tabs = [
    ['services',tr('服务与实例'),app.services,s => applicationService(s,instances)],
    ['configs',tr('关联配置'),app.configs,c => applicationConfig(c,configs)],
    ['releases',tr('近期发布'),releases,releaseRow]
  ];
  if (pageVisible(data,'accounts')) tabs.push(['accounts',tr('服务账号'),accounts,applicationCredential]);
  const choices = el('div','app-tabs');
  const content = el('div','app-resources');
  function activate(tab) {
    const [key,label,items,renderer] = tab;
    applicationTab = key;
    for (const b of choices.children) b.setAttribute('aria-pressed',String(b.dataset.tab === key));
    content.replaceChildren(...items.map(renderer));
    if (!items.length) content.append(smallEmpty(tr('暂无') + label,key === 'releases' ?
      tr('此处只展示关联配置的审批记录。') : tr('当前应用下没有相关的可见资源。')));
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
  if (isAdmin()) actions.append(subscriptionLink(tr('订阅与监听'),{appId:app.code}),
    button(tr('编辑应用'),() => applicationDialog(app),''),button(tr('删除'),() => deleteApplication(app),'link danger'));
  const back = link(tr('应用列表'),'applications');
  back.prepend(icon('chevron'));
  const info = el('div','app-summary',back,
    el('div','between',el('div','app-heading',appBadge(app),el('div','app-identity',
      el('h2','',app.name),el('span','mono',app.code)),...(app.version ? [el('span','tag',app.version)] : [])),actions),
    el('div','app-details',hint(tr('负责人 · ') + app.owner),hint(tr('团队 · ') + (app.team || tr('未设置'))),
      hint(tr('更新于 ') + time(app.updatedAt))));
  if (app.description) info.append(el('p','app-description',app.description));
  return el('div','app-profile',el('section','panel',info),applicationFlow(app,applicationNeighbors(detail,items)),
    applicationResources(detail));
}

async function renderApplications(board) {
  const seq = ++remoteRequest;
  const code = routeQuery().get('code');
  if (!board.childElementCount) board.append(hint(tr('正在加载应用…')));
  try {
    if (code !== null && !/^[a-z0-9][a-z0-9._-]{0,63}$/.test(code)) throw new Error(tr('应用编码无效。'));
    const [catalog,detail] = await Promise.all([api.applications(ns.value),code && api.application(ns.value,code)]);
    if (seq !== remoteRequest || !data || board.contains(document.activeElement) &&
        document.activeElement.matches('input,select')) return;
    board.replaceChildren(detail ? applicationProfile(detail,catalog.items) : appCatalog(catalog.items));
  } catch (error) {
    if (seq === remoteRequest && data) board.replaceChildren(el('div','error',tr('加载应用失败 · ') + error.message,
      code ? link(tr('返回应用列表'),'applications') : button(tr('重试'),() => refresh(true))));
  }
}

if (typeof module !== 'undefined' && module.exports)
  module.exports = {applicationNeighbors,matchingApplications,badgeStyle,orderedApplications};
