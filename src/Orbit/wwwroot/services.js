'use strict';

// 服务的归并、保护阈值和批量管理实例。
const batchLimit = 100;
// 按实例地址记录勾选项，列表自动刷新后仍然保留。
const selectedHosts = new Set();
const hostId = h => JSON.stringify([h.group,h.service,h.zone,h.ip,h.port]);

// 同名服务在不同分组下分别统计。用数组编码复合键，避免名称中分隔符造成歧义。
// 只保存了设置、还没有实例的服务也要列出。
function groupServices(instances, settings = [], absent = []) {
  const map = new Map();
  const find = (group,name) => {
    const key = JSON.stringify([group,name]);
    if (!map.has(key)) map.set(key,{key,name,group,hosts:[],absent:[],protectThreshold:0,description:'',saved:false});
    return map.get(key);
  };
  for (const host of instances) find(host.group,host.service).hosts.push(host);
  for (const {group,service,protectThreshold,description} of settings)
    Object.assign(find(group,service),{protectThreshold,description,saved:true});
  for (const item of absent) find(item.group,item.service).absent.push(item);
  for (const service of map.values()) service.protected = isProtected(service.hosts,service.protectThreshold);
  return [...map.values()];
}

// 与服务端的判断一致。停用和权重为零的实例不参与计算。
function isProtected(hosts, threshold) {
  const serving = hosts.filter(h => h.enabled && h.weight > 0);
  return serving.filter(h => h.healthy).length < threshold * serving.length;
}

// 批量请求须携带读取时的设置标记，防止覆盖其他人刚做的修改。
function batchItems(hosts, patch = {}) {
  return hosts.map(({namespaceId,group,service,zone,ip,port,stateTag}) =>
    ({...patch,namespaceId,group,service,zone,ip,port,expectedState:stateTag}));
}

// 临时实例由应用反复注册，直接修改会在重新注册后丢失，所以另存为运维设置。持久实例直接修改。
const lastingAction = hosts => hosts.some(h => h.ephemeral) ? 'override' : 'update';
const lastingNote = hosts => hosts.some(h => h.ephemeral)
  ? [hint(tr('保存为运维设置，应用重启后仍然有效，直到选择“恢复应用的设置”。'))] : [];

// 运维设置按实例地址保存。实例暂时没有注册时单独列出，避免被遗忘。
function attachOverrides(hosts, overrides = []) {
  const live = new Map(hosts.map(h => [hostId(h),h]));
  const absent = [];
  for (const item of overrides) {
    const host = live.get(hostId(item));
    if (host) host.override = item; else absent.push(item);
  }
  return absent;
}

// 把编辑框中的完整设置换算为覆盖。应用提交的键可以改值，不能删除。
function overridePatch(host, {weight,enabled,metadata}) {
  const own = host.override?.own?.metadata || (host.override ? {} : host.metadata);
  const removed = Object.keys(own).filter(key => key !== 'orbit.registration' && !(key in metadata));
  if (removed.length) throw new Error(tr('不能删除应用提交的元数据：{0}',removed.join('、')));
  const patch = {};
  if (weight !== host.weight) patch.weight = weight;
  if (enabled !== host.enabled) patch.enabled = enabled;
  const changed = Object.fromEntries(Object.entries(metadata).filter(([key,value]) => own[key] !== value));
  if (JSON.stringify(changed) !== JSON.stringify(host.override?.metadata || {})) patch.metadata = changed;
  return patch;
}

// 列出一个实例被覆盖的字段，并与应用自己的值对照。
function overrideFacts({weight,enabled,metadata,own,actor,updatedAt}) {
  const state = value => value ? tr('启用') : tr('停用');
  const facts = [];
  if (weight != null) facts.push(tr('权重 {0}（应用 {1}）',weight,own ? own.weight : '—'));
  if (enabled != null) facts.push(tr('{0}（应用 {1}）',state(enabled),own ? state(own.enabled) : '—'));
  for (const [key,value] of Object.entries(metadata || {})) facts.push(key + '=' + value);
  facts.push(tr('{0} 于 {1} 保存',actor,time(updatedAt)));
  return facts;
}

// 设置保护阈值和说明。阈值按百分比填写，提交时换算。
function serviceSettings(s) {
  const target = {namespaceId:ns.value,group:s.group,service:s.name};
  const reset = button(tr('恢复默认设置'),async () => {
    try {
      await api.resetService(target);
      modal.close();
      toast(tr('已恢复默认设置'));
      await refresh(true);
    } catch (error) { showError(error); }
  },'link danger');
  dialog(tr('服务设置'),[
    el('strong','',s.name),
    hint([target.namespaceId,s.group].join(' / ')),
    field(tr('保护阈值（%）'),'threshold',String(Number((s.protectThreshold * 100).toFixed(4))),
      {attrs:{type:'number',min:0,max:100,step:'any'}}),
    hint(tr('健康实例的占比低于阈值时，调用方会同时得到不健康的实例，避免流量全部压到剩下的少数实例上。填 0 表示不保护。')),
    field(tr('说明'),'description',s.description,{attrs:{required:false,maxLength:400}}),
    ...(s.saved ? [reset] : [])
  ],tr('保存'),async values => {
    await api.saveService({...target,protectThreshold:Number(values.threshold) / 100,description:values.description});
    return tr('服务设置已保存');
  });
}

// 目前没有注册的地址也可能留有运维设置，重新注册后会立即生效。
function absentPanel(s) {
  const rows = s.absent.map(item => {
    const row = el('div','host',el('span','address',address(item)),el('span','status',tr('未注册')),
      el('span','override-facts',overrideFacts(item).join(' · ')));
    if (writable('service',item)) row.append(el('div','actions',button(tr('恢复'),() => batchRestore(s,[item]),'link danger')));
    return row;
  });
  return el('details','absent',el('summary','',tr('{0} 个未注册的地址留有运维设置',rows.length)),...rows);
}

// 展开服务后显示说明、批量操作和全部实例。
function hostPanel(s) {
  const rows = s.hosts.map(h => hostRow(h));
  const notes = [];
  if (s.description) notes.push(hint(s.description));
  if (s.protected) notes.push(hint(tr('健康实例低于 {0}%，保护已生效，调用方会同时得到不健康的实例。',Number((s.protectThreshold * 100).toFixed(4)))));
  if (s.absent.length) notes.push(absentPanel(s));
  if (!s.hosts.length) return el('div','hosts',...notes,hint(tr('暂无实例')));
  if (!writable('service',s) || s.hosts.length < 2) return el('div','hosts',...notes,...rows);

  const boxes = s.hosts.map((h,i) => {
    const box = el('input');
    Object.assign(box,{type:'checkbox',checked:selectedHosts.has(hostId(h))});
    box.setAttribute('aria-label',tr('选择实例 {0}',address(h)));
    box.onchange = () => {
      if (box.checked) selectedHosts.add(hostId(h)); else selectedHosts.delete(hostId(h));
      update();
    };
    rows[i].prepend(box);
    return box;
  });
  const all = el('input');
  all.type = 'checkbox';
  all.onchange = () => {
    boxes.forEach((box,i) => {
      box.checked = all.checked;
      if (all.checked) selectedHosts.add(hostId(s.hosts[i])); else selectedHosts.delete(hostId(s.hosts[i]));
    });
    update();
  };
  const chosen = () => s.hosts.filter(h => selectedHosts.has(hostId(h)));
  const actions = [
    button(tr('启用'),() => batchUpdate(s,chosen(),tr('启用实例'),{enabled:true})),
    button(tr('停用'),() => batchUpdate(s,chosen(),tr('停用实例'),{enabled:false})),
    button(tr('调整权重'),() => batchWeight(s,chosen())),
    button(tr('恢复应用的设置'),() => batchRestore(s,chosen())),
    button(tr('注销'),() => batchRemove(s,chosen()),'link danger')
  ];
  const count = el('span','muted');
  const update = () => {
    const number = chosen().length;
    all.checked = number === s.hosts.length;
    all.indeterminate = number > 0 && !all.checked;
    count.textContent = number > batchLimit ? tr('已选 {0} 个，每次最多操作 {1} 个',number,batchLimit) : tr('已选 {0} 个',number);
    for (const action of actions) action.disabled = !number || number > batchLimit;
  };
  update();
  const tools = el('div','host-tools',el('label','check',all,tr('全选')),count,el('div','actions',...actions));
  return el('div','hosts',...notes,tools,...rows);
}

// 确认框列出全部目标，完成后清空勾选。
function batchDialog(s, hosts, title, extra, label, send, options) {
  dialog(title,[
    el('strong','',s.name),
    hint([ns.value,s.group].join(' / ') + ' · ' + tr('已选 {0} 个',hosts.length)),
    el('div','batch-targets',...hosts.map(h => el('span','tag',address(h)))),
    ...extra
  ],label,async values => {
    await send(values);
    hosts.forEach(h => selectedHosts.delete(hostId(h)));
    return tr('已处理 {0} 个实例',hosts.length);
  },options);
}
function batchUpdate(s, hosts, title, patch) {
  batchDialog(s,hosts,title,lastingNote(hosts),tr('确认'),() => api.batchInstances(lastingAction(hosts),batchItems(hosts,patch)));
}
function batchWeight(s, hosts) {
  const weight = field(tr('权重'),'weight',String(hosts[0].weight),{attrs:{type:'number',min:0,max:10000,step:'any'}});
  batchDialog(s,hosts,tr('调整权重'),[weight,...lastingNote(hosts)],tr('保存修改'),
    values => api.batchInstances(lastingAction(hosts),batchItems(hosts,{weight:Number(values.weight)})));
}
// 撤销后恢复应用自己的值，没有运维设置的实例不变。
function batchRestore(s, hosts) {
  batchDialog(s,hosts,tr('恢复应用的设置？'),[hint(tr('撤销运维设置，权重、启用状态和元数据恢复为应用自己提交的值。'))],tr('恢复'),
    () => api.batchInstances('restore',batchItems(hosts)));
}
function batchRemove(s, hosts) {
  batchDialog(s,hosts,tr('确认注销实例？'),[hint(tr('这些实例将从服务列表移除。'))],tr('注销'),
    () => api.batchInstances('remove',batchItems(hosts)),{destructive:true});
}

if (typeof module !== 'undefined' && module.exports) module.exports = {groupServices,isProtected,batchItems,attachOverrides,overridePatch};
