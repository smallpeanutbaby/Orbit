'use strict';
// A single modal handles editing, confirmations, and historical previews.
function dialog(title, nodes, label, action, options = {}) {
  byId('toast').hidden = true;
  byId('modal-title').textContent = title;
  fields.replaceChildren(...nodes);
  byId('form-error').hidden = true;
  byId('submit').hidden = !action;
  byId('submit').textContent = label;
  byId('cancel').textContent = action ? '取消' : '关闭';
  byId('submit').classList.toggle('destructive', !!options.destructive);
  modal.classList.toggle('wide', !!options.wide);
  dialogAction = action;
  modal.showModal();
  fields.querySelector('input:not([readonly]),select,textarea:not([readonly])')?.focus();
}
function showError(error) {
  byId('form-error').textContent = error.message;
  byId('form-error').hidden = false;
  byId('form-error').scrollIntoView({block:'nearest'});
}
function field(label, name, value, options = {}) {
  const input = el(options.tag || 'input', options.css);
  if (options.choices) choose(input, options.choices.map(v => [v,v]), value);
  Object.assign(input, { name, value, required:true, autocomplete:'off', spellcheck:false }, options.attrs);
  return el('label','field',el('span','',label),input);
}
function pair(...nodes) { return el('div','pair',...nodes); }
function hint(text) { return el('p','muted',text); }
function check(label, name, checked) {
  const box = el('input');
  Object.assign(box, { type:'checkbox', name, checked });
  return el('label','check',box,label);
}
function namespaceDialog(item) {
  dialog(item ? '编辑命名空间' : '新建命名空间', [
    hint('服务端集群 · ' + cluster.value),
    field('命名空间 ID','id',item?.namespaceId || '',{attrs:{readOnly:!!item,maxLength:200,placeholder:'例如 staging'}}),
    field('描述','description',item?.description || '', {tag:'textarea',attrs:{rows:3,required:false,maxLength:400,placeholder:'环境或项目用途（选填）'}})
  ], item ? '保存' : '创建并切换', async values => {
    const namespaceId = values.id.trim();
    if (!namespaceId) throw new Error('请输入命名空间 ID。');
    if (!item && Array.from(ns.options).some(o => o.value === namespaceId)) throw new Error('命名空间已存在。');
    await request('/api/namespaces', {namespaceId,description:values.description.trim()}, 'POST');
    if (!item) {
      ns.add(new Option(namespaceId,namespaceId));
      ns.value = namespaceId;
      resetData();
    }
    return item ? '命名空间已更新' : '已切换到 ' + namespaceId;
  });
}
function removeNamespace(item) {
  const {namespaceId} = item;
  dialog('确认删除命名空间？', [el('strong','',namespaceId),
    hint('只能删除空命名空间。请先确认其中没有需要保留的实例、配置或历史记录。')],
    '删除', async () => {
      await request('/api/namespaces',{namespaceId},'DELETE');
      if (namespaceId === ns.value) {
        ns.value = 'public';
        resetData();
      }
      return '命名空间已删除';
    }, {destructive:true});
}
function register(s) {
  const namespaceId = ns.value;
  dialog('注册实例', [
    hint('命名空间 · ' + namespaceId),
    pair(field('服务名称','serviceName',s?.name || '',{attrs:{readOnly:!!s,placeholder:'order-service'}}),
      field('分组','groupName',s?.group || group.value || 'DEFAULT_GROUP',{attrs:{readOnly:!!s}})),
    pair(field('IP 地址','ip','127.0.0.1'),field('端口','port','8080',{attrs:{type:'number',min:1,max:65535}})),
    pair(field('服务集群','clusterName',zone.value || 'DEFAULT'),field('权重','weight','1',{attrs:{type:'number',min:0,max:10000,step:'any'}})),
    field('元数据 · JSON 对象','metadata','{}',{tag:'textarea',attrs:{rows:2}}),
    pair(check('启用实例','enabled',true),check('临时实例','ephemeral',false)),
    hint('默认注册持久实例。临时实例需由客户端持续发送心跳，超时后会被自动移除。')
  ], '注册', async values => {
    let meta;
    try { meta = JSON.parse(values.metadata); } catch { throw new Error('元数据的 JSON 格式有误。'); }
    if (!meta || typeof meta !== 'object' || Array.isArray(meta)) throw new Error('请填写 JSON 对象。');
    await request(instanceUrl,{...values, namespaceId, createOnly:true, enabled: !!values.enabled, ephemeral: !!values.ephemeral}, 'POST');
    expanded.add(JSON.stringify([values.groupName.trim(),values.serviceName.trim()]));
    resetFilters();
    return '实例已注册';
  });
}
function editHost(h) {
  const {serviceName,groupName,clusterName,ip,port} = h;
  const namespaceId = ns.value;
  dialog('编辑实例', [
    el('strong','',serviceName + ' · ' + address(h)),
    hint([namespaceId,groupName,clusterName].join(' / ')),
    pair(field('权重','weight',h.weight,{attrs:{type:'number',min:0,max:10000,step:'any'}}),
         check('启用实例','enabled',h.enabled)),
    field('元数据 · JSON 对象','metadata',JSON.stringify(h.metadata,null,2),
          {tag:'textarea',attrs:{rows:5}}),
    h.ephemeral ? hint('临时实例的健康状态由心跳决定。') : check('标记为健康','healthy',h.healthy)
  ], '保存修改', async values => {
    const fields = {namespaceId,serviceName,groupName,clusterName,ip,port,
      enabled:!!values.enabled,weight:values.weight,metadata:values.metadata};
    if (!h.ephemeral) fields.healthy = !!values.healthy;
    await request(instanceUrl,fields,'PUT');
    return '实例已更新';
  });
}
function hostDetails(h) {
  dialog('实例详情', [
    el('strong','',h.serviceName + ' · ' + address(h)),
    hint('分组 ' + h.groupName + ' · 集群 ' + h.clusterName + ' · 权重 ' + h.weight),
    hint((h.enabled ? '已启用' : '已禁用') + ' · ' + (h.healthy ? '健康' : '不健康') + ' · ' +
      (h.ephemeral ? '最近心跳 ' + time(h.lastBeat) : '持久实例')),
    field('元数据','metadata',JSON.stringify(h.metadata,null,2),{tag:'textarea',attrs:{readOnly:true,rows:6}})
  ]);
}
function removeHost(h) {
  const { serviceName,groupName,clusterName,ip,port,ephemeral } = h;
  const namespaceId = ns.value;
  dialog('确认注销实例？', [el('strong','',serviceName + ' · ' + address(h)),
    hint([namespaceId,groupName,clusterName].join(' / ') + ' 下的此实例将从服务列表移除。')], '注销', async () => {
      await request(instanceUrl,{namespaceId,serviceName,groupName,clusterName,ip,port,ephemeral}, 'DELETE');
      return '实例已注销';
    }, {destructive:true});
}
function configDialog(c) {
  if (!canWrite()) {
    dialog('查看配置', [
      el('strong','',c.dataId),hint([ns.value,c.group,c.type,'版本 ' + c.revision].join(' / ')),
      field('配置内容','content',c.content,{tag:'textarea',css:'content',attrs:{readOnly:true}})
    ], '', null, {wide:true});
    return;
  }
  const tenant = ns.value;
  const types = [...new Set(['text','json','yaml','properties','xml','html',c?.type || 'text'])];
  dialog(c ? '编辑配置' : '新建配置', [
    hint('命名空间 · ' + tenant + (c ? '　版本 ' + c.revision : '')),
    pair(field('Data ID','dataId', c?.dataId || '', {attrs:{readOnly:!!c,placeholder:'application.yaml'}}),
      field('分组','group',c?.group || group.value || 'DEFAULT_GROUP',{attrs:{readOnly:!!c}})),
    field('配置类型','type', c?.type || 'text',{tag:'select',choices:types}),
    field('配置内容','content', c?.content || '',{tag:'textarea',css:'content',attrs:{required:false}})
  ], '发布配置', async values => {
    await request(configUrl, {...values,tenant,expectedRevision:c?.revision ?? 0},'POST');
    resetFilters();
    return '配置已发布';
  }, {wide:true});
}
function removeConfig(c) {
  const {dataId,group,revision:expectedRevision} = c;
  const tenant = ns.value;
  dialog('确认删除配置？', [el('strong','',dataId),hint('将删除 ' + tenant + ' / ' + group + ' 下的当前配置。历史版本仍会保留。')],
    '删除', async () => {
      await request(configUrl,{tenant,dataId,group,expectedRevision},'DELETE');
      return '配置已删除';
    }, {destructive:true});
}

// Build a line diff from the current content to the candidate revision.
// Bound both the LCS work and the number of DOM nodes for large configuration files.
function lineDiff(before, after) {
  const changes = el('div','diff');
  if (before === after) return hint('所选版本与当前配置内容相同。');
  const a = before.split('\n'), b = after.split('\n');
  let start = 0, endA = a.length, endB = b.length;
  while (start < endA && start < endB && a[start] === b[start]) start++;
  while (endA > start && endB > start && a[endA-1] === b[endB-1]) { endA--; endB--; }
  const m = endA - start, n = endB - start;
  if (m + n > 4000 || m*n > 1000000) {
    changes.append(hint('变更范围较大，从第 ' + (start + 1) + ' 行开始。以下对比完整变更段。'));
    if (m) changes.append(el('pre','removed','− ' + a.slice(start,endA).join('\n− ')));
    if (n) changes.append(el('pre','added','+ ' + b.slice(start,endB).join('\n+ ')));
    return changes;
  }
  const lcs = Array.from({length:m+1}, () => new Uint16Array(n + 1));
  for (let i = m-1; i >= 0; --i) {
    for (let j = n-1; j >= 0; --j) {
      lcs[i][j] = a[start+i] === b[start+j] ? lcs[i+1][j+1] + 1 : Math.max(lcs[i][j+1], lcs[i+1][j]);
    }
  }
  let i = 0, j = 0;
  while (i < m || j < n) {
    if (i < m && j < n && a[start+i] === b[start+j]) {
      ++i; ++j;
    } else if (j === n || (i < m && lcs[i+1][j] >= lcs[i][j+1])) {
      changes.append(el('pre','removed','− ' + (start+i+1) + '  ' + a[start+i].replace(/\r$/, '␍')));
      i++;
    } else {
      changes.append(el('pre','added','+ ' + (start+j+1) + '  ' + b[start+j].replace(/\r$/, '␍')));
      j++;
    }
  }
  return changes;
}

async function historyDialog(c) {
  const {dataId,group,revision:expectedRevision} = c;
  const tenant = ns.value;
  const loader = hint('加载历史版本…');
  dialog('配置历史',[loader]);
  try {
    const history = await request('/api/history',{namespaceId:tenant,group,dataId});
    if (!loader.isConnected || !modal.open) return;
    if (!history.length) { loader.textContent = '暂无历史版本。'; return; }
    const selector = el('select');
    const preview = el('textarea','content');
    preview.readOnly = true;
    preview.spellcheck = false;
    const diff = el('div','field');
    const selected = () => history[selector.selectedIndex];
    history.forEach(h => selector.add(new Option('版本 ' + h.revision + ' · ' + time(h.modifiedAt) +
      ' · ' + h.type + (h.revision === expectedRevision ? '（当前）' : ''), String(h.revision))));
    selector.onchange = () => {
      preview.value = selected().content;
      const current = selected().revision === expectedRevision;
      byId('submit').hidden = current || !canWrite();
      diff.hidden = current;
      if (!current) diff.replaceChildren(el('span','','内容差异 · 当前版本 → 所选版本'), lineDiff(c.content, selected().content));
    };
    dialog('配置历史', [el('strong','',dataId),hint(tenant + ' / ' + group),
      el('label','field',el('span','','历史版本'),selector), el('label','field',el('span','','版本内容'),preview),
      diff, hint(canWrite() ? '恢复时将所选内容与类型重新发布为新版本。' : '只读成员可以查看差异。')], '恢复此版本', async () => {
      const {type,content} = selected();
      await request(configUrl,{tenant,dataId,group,type,content,expectedRevision},'POST');
      return '所选配置已重新发布';
    }, {wide:true});
    selector.onchange();
  } catch (error) {
    if (loader.isConnected && modal.open) { loader.textContent = '获取配置历史失败。'; showError(error); }
  }
}

editor.onsubmit = async event => {
  event.preventDefault();
  if (saving || !dialogAction || byId('submit').hidden) return;
  saving = true;
  byId('submit').disabled = true;
  byId('form-error').hidden = true;
  try {
    const message = await dialogAction(Object.fromEntries(new FormData(editor)));
    modal.close();
    if (message) { toast(message); refresh(true); }
  } catch (error) {
    showError(error);
  } finally {
    saving = false;
    byId('submit').disabled = false;
  }
};
modal.oncancel = e => { if (saving) e.preventDefault(); };
byId('dismiss').onclick = byId('cancel').onclick = () => { if (!saving) modal.close(); };
