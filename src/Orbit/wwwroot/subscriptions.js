'use strict';

// 订阅者列表只向管理员开放。筛选由服务端执行，翻页和刷新沿用同一组条件。
function subscriptionLink(text, filters) {
  const a = el('a','resource-link',text);
  a.href = '#subscriptions?' + new URLSearchParams(filters);
  return a;
}

function subscriptionRow(entry) {
  const app = el('strong','',entry.appId || '未声明应用');
  const client = el('div','resource-title',app,hint('客户端 · ' + (entry.clientId || '未声明')),
    hint('访问身份 · ' + entry.actor));
  const identity = el('div','resource-info',el('strong','',entry.name),hint('分组 · ' + entry.group),
    hint(entry.kind === 'service' ? '服务订阅' : '配置监听'));
  const timing = el('div','resource-info',el('span','tag',entry.protocol.toUpperCase()),
    hint('入口 · ' + entry.nodeId),hint('连接于 ' + time(entry.connectedAt)),hint('最近活动 · ' + time(entry.lastSeen)));
  return el('article','resource-row subscription-row',identity,client,timing);
}

function subscriptionFilters(current) {
  const form = el('form','filters subscription-filters');
  const kind = el('select');
  kind.name = 'kind';
  kind.setAttribute('aria-label','订阅类型');
  choose(kind,[['全部类型',''],['服务订阅','service'],['配置监听','config']],current.kind ?? '');
  form.append(kind);
  for (const [name,label] of [['group','分组'],['name','服务名或配置键'],['appId','应用编码']]) {
    const input = el('input');
    Object.assign(input,{type:'search',name,placeholder:label,value:current[name] ?? '',maxLength:200});
    input.setAttribute('aria-label',label);
    form.append(input);
  }
  const submit = el('button','primary','查询');
  submit.type = 'submit';
  const go = query => {
    const next = '#subscriptions' + (query ? '?' + query : '');
    if (location.hash === next) refresh(true);
    else location.hash = next;
  };
  form.append(submit,button('重置',() => go('')));
  form.onsubmit = event => {
    event.preventDefault();
    const query = new URLSearchParams();
    for (const [key,value] of new FormData(form)) if (value.trim()) query.set(key,value.trim());
    go(query.toString());
  };
  return form;
}

async function renderSubscriptions(board) {
  const seq = ++remoteRequest;
  const query = routeQuery();
  const current = Object.fromEntries(query);
  const number = Number(current.page || 1);
  const page = Number.isInteger(number) && number >= 1 && number <= 1000000 ? number : 1;
  if (!board.childElementCount) board.append(hint('正在读取客户端…'));
  try {
    const result = await api.subscriptions(ns.value,page,current);
    if (seq !== remoteRequest || !data) return;
    // 自动刷新期间替换结果，保留用户尚未提交的筛选和当前焦点。
    const form = board.querySelector('form') || subscriptionFilters(current);
    const rows = result.items.length ? el('div','resource-list',...result.items.map(subscriptionRow)) :
      smallEmpty('暂无匹配的连接','请确认客户端仍在订阅，或清空筛选条件。');
    const controls = el('div','actions');
    const next = delta => {
      query.set('page',page + delta);
      location.hash = 'subscriptions?' + query;
    };
    if (page > 1) controls.append(button('上一页',() => next(-1),''));
    if (page * result.pageSize < result.total) controls.append(button('下一页',() => next(1),''));
    const count = '第 ' + page + ' 页 · 共 ' + result.total + ' 条';
    const body = el('div','subscription-list',rows,el('footer','between',hint(count),controls));
    const existing = board.querySelector('.subscription-list');
    if (existing) existing.replaceWith(body);
    else board.replaceChildren(el('section','panel',form,
      el('p','muted subscription-note','筛选项均精确匹配。应用编码与客户端标识由客户端声明，访问身份取自登录凭据。'),body));
  } catch (error) {
    if (seq === remoteRequest && data) board.replaceChildren(el('section','panel',subscriptionFilters(current),
      el('div','error','读取连接失败 · ' + error.message,button('重试',() => refresh(true)))));
  }
}
