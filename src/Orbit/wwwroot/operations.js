'use strict';

// 跨页保留服务端游标。切换空间、集群或页面时失效在途请求并重置页码。
let remoteRequest = 0, cursors = [undefined], auditKeyword = '';
function resetRemotePage() {
  ++remoteRequest;
  cursors = [undefined];
  auditKeyword = '';
  resetApplications();
  byId('board').replaceChildren();
}

function retireDialog(node) {
  dialog(tr('退役离线节点'),[el('strong','',node.nodeId),hint(tr('确认此节点已停止运行。退役后将从当前集群的成员列表移除。'))],
    tr('确认退役'),async () => {
      await api.retire(node.nodeId);
      return tr('离线节点已退役');
    },{destructive:true});
}

// 迁出后节点不再接收长连接，数量降到 0 时可以停止。重启会自动恢复接收。
function drainDialog(node, draining) {
  const text = draining
    ? tr('该节点的长连接会分批改连其他节点，就绪检查返回 503，不再接收新的连接。普通请求照常处理。长连接降到 0 后可以停止节点，重启后自动恢复接收。')
    : tr('该节点重新接收长连接，就绪检查恢复正常。已经迁走的连接不会自动迁回，需要时使用平衡连接。');
  dialog(draining ? tr('迁出连接') : tr('恢复接收'),[el('strong','',node.nodeId),hint(text)],draining ? tr('开始迁出') : tr('恢复接收'),async () => {
    await api.drain(node.nodeId,draining);
    return draining ? tr('节点将在几秒内开始迁出连接') : tr('节点将在几秒内恢复接收');
  });
}

function balanceDialog() {
  dialog(tr('平衡连接'),[hint(tr('连接数高于平均值的节点请多余的客户端改连其他节点。客户端需要填写多个节点地址，或者通过负载均衡访问。'))],
    tr('开始平衡'),async () => {
      const {items} = await api.balance();
      const count = items.reduce((total,item) => total + item.move,0);
      return count ? tr('正在迁移的长连接：') + count : tr('各节点的连接数已经平衡');
    });
}

// 入口进程的告警不随管理员切换的数据集群改变，标题始终标明来源。
async function renderAlerts(board) {
  const container = el('div','alerts');
  board.append(container);
  try {
    const result = await api.alerts();
    if (!container.isConnected) return;
    const list = el('div','alert-list');
    for (const item of result.items) list.append(el('div','alert-line',
      el('strong','',item.key),el('span','',problemText(item.message))));
    if (!result.items.length) list.append(hint(tr('当前没有活动告警。')));
    container.append(panel(tr('入口告警 · ') + data.entryCluster + ' / ' + result.nodeId,
      el('span','status ' + (result.ready ? 'ok' : 'bad'),result.ready ? tr('已就绪') : tr('未就绪')), list));
  } catch (error) {
    if (container.isConnected) container.append(hint(tr('告警读取失败 · ') + error.message));
  }
}

// 审计的关键词仅作用于当前服务端分页，不改变游标的边界。
function auditList(items) {
  const input = el('input');
  Object.assign(input,{type:'search',value:auditKeyword,placeholder:tr('在本页搜索操作、目标或操作人')});
  input.setAttribute('aria-label',input.placeholder);
  const list = el('div','timeline');
  input.oninput = () => {
    auditKeyword = input.value;
    const keyword = auditKeyword.trim().toLowerCase();
    const filtered = items.filter(e => [e.action,eventTitles().get(e.action),e.actor,e.target]
      .some(value => String(value || '').toLowerCase().includes(keyword)));
    list.replaceChildren(...filtered.map(e => eventRow(e)));
    if (!filtered.length) list.append(hint(tr('本页没有匹配记录。')));
  };
  input.oninput();
  return el('div','audit-list',el('div','filters',el('div','search',icon('search-icon'),input)),list);
}

// 每一页单独加载。过期响应不覆盖当前页，自动刷新期间保持用户正在操作的表单和搜索框。
async function renderRemotePage(board) {
  const seq = ++remoteRequest;
  const cursor = cursors.at(-1);
  const current = cursors.length;
  const requests = {
    accounts: async () => {
      const [accounts,roles] = await Promise.all([api.accounts(),api.roles()]);
      return {...accounts,roles:roles.items};
    },
    events: () => api.audit(ns.value,cursor),
    archive: () => api.archive(ns.value,current),
    releases: () => api.releases(ns.value,cursor)
  };
  if (!board.childElementCount) board.append(hint(tr('正在读取…')));
  try {
    const result = await requests[page]();
    if (seq !== remoteRequest || !data || board.contains(document.activeElement) && document.activeElement.matches('input,select')) return;
    const rows = result.items;
    const row = {accounts:accountRow,archive:archiveRow,releases:releaseRow}[page];
    const content = !rows.length ? smallEmpty(tr('暂无记录'),tr('当前范围内没有可显示的数据。')) :
      page === 'events' ? auditList(rows) : el('div','resource-list',...rows.map(row));
    const next = page === 'events' ? result.nextBefore : page === 'archive' ?
      (current * 50 < result.total ? current + 1 : null) :
      page === 'releases' && rows.length === 50 ? rows.at(-1).id : null;
    const move = forward => {
      if (forward) cursors.push(next);
      else cursors.pop();
      board.replaceChildren();
      renderRemotePage(board);
    };
    const controls = el('div','actions');
    if (current > 1) controls.append(button(tr('上一页'),() => move(false),''));
    if (next != null) controls.append(button(tr('下一页'),() => move(true),''));
    const footer = el('footer','between',el('span','',tr('第 {0} 页 · 本页 {1} 条',current,rows.length)),controls);
    board.replaceChildren(el('section','panel',content,footer));
    if (page === 'accounts') board.append(rolePanel(result.roles));
  } catch (error) {
    if (seq === remoteRequest && data)
      board.replaceChildren(el('div','error',tr('读取失败 · ') + error.message,
        button(tr('重试'),() => { board.replaceChildren(); renderRemotePage(board); })));
  }
}

// 共识状态由服务端报告。不能通过在线节点数量自行推算写入资格。
async function renderConsensus(board) {
  const target = el('div','alerts');
  board.append(target);
  try {
    const state = await api.consensus();
    if (!target.isConnected) return;
    const title = tr('写入共识 · ') + state.clusterId;
    const origin = tr('请求入口 · ') + data.entryCluster + ' / ' + state.nodeId;
    if (!state.enabled) {
      target.append(panel(title,el('span','tag',tr('未启用')),el('div','alert-list',hint(origin + tr('　目标集群未启用 etcd 多数派写入。')))));
      return;
    }
    const leader = state.leaderId && state.leaderId !== '0' ? state.leaderId : tr('暂未确认');
    const summary = el('div','alert-list',hint(origin + tr('　数据库确认修订 · ') + state.confirmed),
      hint(tr('etcd 领导节点 · ') + leader + tr('　任期 · ') + state.term + tr('　法定票数 · ') + state.quorum));
    const members = el('div','voter-list');
    for (const member of state.members) members.append(el('span','status ' + (member.online ? 'ok' : 'bad'),
      member.nodeId + (member.online ? tr(' · 在线') : tr(' · 未探测到'))));
    summary.append(members);
    target.append(panel(title,el('span','status ' + (state.writable ? 'ok' : 'bad'),
      state.writable ? tr('可写') : tr('暂停写入')),summary));
  } catch (error) {
    if (target.isConnected) target.append(hint(tr('共识状态读取失败 · ') + error.message));
  }
}
