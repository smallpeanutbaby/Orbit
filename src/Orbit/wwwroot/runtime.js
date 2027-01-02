'use strict';

// 运行设置整体保存。界面只编辑本程序的日志级别，通过接口设置的其他类别原样保留。
const limitFields = ['connections','connectionsPerIp','readsPerSecond','registrationsPerSecond','managementPerSecond','requestsPerIpPerSecond'];

function runtimeBody(values, current) {
  const logLevels = {...current?.logLevels};
  delete logLevels.Orbit;
  if (values.level) logLevels.Orbit = values.level;
  const count = Object.keys(logLevels).length;
  return {
    ...(values.nodeId ? {nodeId:values.nodeId} : {}),
    ...(count ? {logLevels} : {}), ...(count && values.minutes ? {logMinutes:Number(values.minutes)} : {}),
    ...(values.mode ? {limits:{mode:values.mode,...Object.fromEntries(limitFields.map(name => [name,Number(values[name] || 0)]))}} : {}),
    ...(values.grace ? {disconnectGraceMs:Number(values.grace)} : {}),
    ...(values.pauseChecks ? {healthChecks:false} : {}), ...(values.pauseCache ? {readCache:false} : {})
  };
}

const limitNames = typeof localized === 'undefined' ? null : localized(() => [tr('每个节点的长连接'),tr('每个 IP 的长连接'),tr('每秒读取'),tr('每秒注册和修改'),tr('每秒其他请求'),tr('每个 IP 每秒的请求')]);

function runtimeFields(view, scope) {
  const node = view.nodes.find(item => item.nodeId === scope);
  const current = scope ? node.settings : view.cluster;
  const state = scope
    ? !node.online ? tr('节点离线，启动后生效') : node.applied == null ? tr('节点的版本不支持运行设置，请先升级') : node.applied ? tr('节点已生效') : tr('节点将在几秒内生效')
    : tr('已生效的在线节点：{0} / {1}',view.nodes.filter(item => item.online && item.applied).length,view.nodes.filter(item => item.online).length);
  const limits = current?.limits;
  const numbers = el('div','runtime-limits',...limitFields.map((name,index) => field(limitNames()[index],name,String(limits?.[name] ?? view.startup.limits[name]),
    {attrs:{type:'number',min:0,max:1000000,step:1}})));
  const mode = optionField(tr('流量上限'),'mode',[[tr('使用启动设置'),''],[tr('不限制'),'Off'],[tr('只统计'),'Observe'],[tr('超出时拒绝'),'Enforce']],limits?.mode || '');
  const select = mode.querySelector('select');
  select.required = false;
  const follow = () => { numbers.hidden = !['Observe','Enforce'].includes(select.value); };
  select.onchange = follow;
  follow();
  const level = optionField(tr('日志级别'),'level',[[tr('使用启动设置'),''],[tr('调试，记录每个请求'),'Debug'],[tr('信息'),'Information'],[tr('警告'),'Warning'],[tr('错误'),'Error']],
    current?.logLevels?.Orbit || '');
  const minutes = optionField(tr('日志级别保持'),'minutes',[[tr('30 分钟'),'30'],[tr('2 小时'),'120'],[tr('24 小时'),'1440'],[tr('一直有效'),'']],
    current?.logLevels && !current.logsUntil ? '' : '30');
  for (const item of [level,minutes]) item.querySelector('select').required = false;
  const reset = button(tr('恢复启动设置'),async () => {
    try {
      await api.resetRuntime(scope);
      modal.close();
      toast(tr('将在几秒内恢复启动设置'));
    } catch (error) { showError(error); }
  },'link danger');
  const changed = current && ['logLevels','limits','disconnectGraceMs','healthChecks','readCache'].some(name => current[name] != null);
  return [
    hint(state + (changed ? ' · ' + tr('{0} 于 {1} 修改',current.actor,time(current.updatedAt)) : '')),
    pair(level,minutes),
    ...(current?.logsUntil ? [hint(tr('当前的日志级别保持到 {0}',time(current.logsUntil)))] : []),
    mode,numbers,
    field(tr('断线后移除实例的等待时间（毫秒）'),'grace',current?.disconnectGraceMs == null ? '' : String(current.disconnectGraceMs),
      {attrs:{type:'number',min:0,max:60000,step:1,required:false,placeholder:tr('启动设置为 {0}，填 0 表示不提前移除',view.startup.disconnectGraceMs)}}),
    check(tr('暂停检查持久实例的健康状态'),'pauseChecks',current?.healthChecks === false),
    check(tr('暂停使用读取内存，全部读取数据库'),'pauseCache',current?.readCache === false),
    ...(changed ? [reset] : [])
  ];
}

async function runtimeDialog() {
  let view;
  try { view = await api.runtime(); }
  catch (error) { toast(error.message); return; }
  const body = el('div','runtime-fields');
  const scope = optionField(tr('应用到'),'nodeId',[[tr('全部节点'),''],...view.nodes.map(node => [node.nodeId,node.nodeId])],'');
  const select = scope.querySelector('select');
  select.required = false;
  const render = () => body.replaceChildren(...runtimeFields(view,select.value));
  select.onchange = render;
  render();
  dialog(tr('运行设置'),[
    scope,hint(tr('不用重启节点，几秒内生效，重启后仍然有效。没有修改的项使用节点的启动设置，单个节点的设置优先于全部节点的设置。')),body
  ],tr('保存'),async values => {
    const current = values.nodeId ? view.nodes.find(node => node.nodeId === values.nodeId).settings : view.cluster;
    await api.saveRuntime(runtimeBody(values,current));
    return tr('运行设置已保存，几秒内生效');
  });
}

if (typeof module !== 'undefined' && module.exports) module.exports = {runtimeBody};
