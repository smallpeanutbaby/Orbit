'use strict';

// 服务的归并、保护阈值和批量管理实例。
const batchLimit = 100;
// 按实例地址记录勾选项，列表自动刷新后仍然保留。
const selectedHosts = new Set();
const hostId = h => JSON.stringify([h.group,h.service,h.zone,h.ip,h.port]);

// 同名服务在不同分组下分别统计。用数组编码复合键，避免名称中分隔符造成歧义。
// 只保存了设置、还没有实例的服务也要列出。
function groupServices(instances, settings = []) {
  const map = new Map();
  const find = (group,name) => {
    const key = JSON.stringify([group,name]);
    if (!map.has(key)) map.set(key,{key,name,group,hosts:[],protectThreshold:0,description:'',saved:false});
    return map.get(key);
  };
  for (const host of instances) find(host.group,host.service).hosts.push(host);
  for (const {group,service,protectThreshold,description} of settings)
    Object.assign(find(group,service),{protectThreshold,description,saved:true});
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

// 展开服务后显示说明、批量操作和全部实例。
function hostPanel(s) {
  const rows = s.hosts.map(h => hostRow(h));
  const notes = [];
  if (s.description) notes.push(hint(s.description));
  if (s.protected) notes.push(hint(tr('健康实例低于 {0}%，保护已生效，调用方会同时得到不健康的实例。',Number((s.protectThreshold * 100).toFixed(4)))));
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
  batchDialog(s,hosts,title,[],tr('确认'),() => api.batchInstances('update',batchItems(hosts,patch)));
}
function batchWeight(s, hosts) {
  const weight = field(tr('权重'),'weight',String(hosts[0].weight),{attrs:{type:'number',min:0,max:10000,step:'any'}});
  batchDialog(s,hosts,tr('调整权重'),[weight],tr('保存修改'),
    values => api.batchInstances('update',batchItems(hosts,{weight:Number(values.weight)})));
}
function batchRemove(s, hosts) {
  batchDialog(s,hosts,tr('确认注销实例？'),[hint(tr('这些实例将从服务列表移除。'))],tr('注销'),
    () => api.batchInstances('remove',batchItems(hosts)),{destructive:true});
}

if (typeof module !== 'undefined' && module.exports) module.exports = {groupServices,isProtected,batchItems};
