'use strict';
// 一个原生对话框承载编辑、只读预览和删除确认。每次打开都重置上一操作的按钮与错误状态。
function dialog(title, nodes, label, action, options = {}) {
  byId('toast').hidden = true;
  byId('modal-title').textContent = title;
  fields.replaceChildren(...nodes);
  byId('form-error').hidden = true;
  byId('submit').hidden = !action;
  byId('submit').textContent = label;
  byId('cancel').textContent = action ? tr('取消') : tr('关闭');
  byId('submit').classList.toggle('destructive', !!options.destructive);
  modal.classList.toggle('wide', !!options.wide);
  dialogAction = action;
  modal.showModal();
  fields.querySelector('input:not([readonly]),select,textarea:not([readonly])')?.focus();
}
// 将校验失败或服务端冲突显示在表单内，保留仍可编辑的内容。
function showError(error) {
  byId('form-error').textContent = error.message;
  byId('form-error').hidden = false;
  byId('form-error').scrollIntoView({block:'nearest'});
}
// 统一创建带标签的输入框、多行文本或下拉框，具体页面可覆盖只读、范围等约束。
function field(label, name, value, options = {}) {
  const input = el(options.tag || 'input', options.css);
  if (options.choices) choose(input, options.choices.map(v => [v,v]), value);
  Object.assign(input, { name, value, required:true, autocomplete:'off', spellcheck:false }, options.attrs);
  return el('label','field',el('span','',label),options.css === 'content' ? numbered(input) : input);
}
// 配置正文不折行，行号可与内容逐行对应。只在行数变化时重建行号，滚动位置跟随文本框。
function numbered(input) {
  const gutter = el('span','line-numbers');
  gutter.setAttribute('aria-hidden','true');
  let count = 0;
  const follow = () => { gutter.scrollTop = input.scrollTop; };
  const update = () => {
    const next = input.value.split('\n').length;
    if (next !== count) gutter.textContent = Array.from({length:count = next},(_,i) => i + 1).join('\n');
    follow();
  };
  input.addEventListener('input',update);
  input.addEventListener('scroll',follow);
  update();
  return el('span','numbered',gutter,input);
}
// 标签显示中文，提交时保持协议要求的原始值。
function optionField(label,name,entries,value,disabled = false) {
  const select = el('select');
  choose(select,entries,value);
  Object.assign(select,{name,required:true,disabled});
  return el('label','field',el('span','',label),select);
}
// 并排字段在窄屏下由样式切换为纵向排列。
function pair(...nodes) { return el('div','pair',...nodes); }
// 提供当前作用域、字段用途或确认操作的补充说明。
function hint(text) { return el('p','muted',text); }
// 未勾选项不会进入 FormData，提交时要显式转换为布尔值。
function check(label, name, checked) {
  const box = el('input');
  Object.assign(box, { type:'checkbox', name, checked });
  return el('label','check',box,label);
}
// 新建和修改共用接口。编辑时锁定 ID，只允许更新描述。
function namespaceDialog(item) {
  dialog(item ? tr('编辑命名空间') : tr('新建命名空间'), [
    hint(tr('服务端集群 · ') + cluster.value),
    field(tr('命名空间 ID'),'namespaceId',item?.namespaceId || '',{attrs:{readOnly:!!item,maxLength:200,placeholder:tr('例如 staging')}}),
    field(tr('描述'),'description',item?.description || '', {tag:'textarea',attrs:{rows:3,required:false,maxLength:400,placeholder:tr('环境或项目用途（选填）')}})
  ], item ? tr('保存') : tr('创建并切换'), async values => {
    const namespaceId = values.namespaceId.trim();
    if (!namespaceId) throw new Error(tr('请输入命名空间 ID。'));
    if (!item && Array.from(ns.options).some(o => o.value === namespaceId)) throw new Error(tr('命名空间已存在。'));
    await api.saveNamespace(namespaceId, values.description.trim());
    // 新建成功后自动切换范围，复用表单提交完成后的统一刷新。
    if (!item) {
      ns.add(new Option(namespaceId,namespaceId));
      ns.value = namespaceId;
      resetData();
    }
    return item ? tr('命名空间已更新') : tr('已切换到 ') + namespaceId;
  });
}
// 服务端负责判断空间是否为空。删除选中的空间时将控制台切回 public。
function removeNamespace(item) {
  const {namespaceId} = item;
  dialog(tr('确认删除命名空间？'), [el('strong','',namespaceId),
    hint(tr('只能删除空命名空间。配置历史、回收站和已结束的发布申请会一并永久删除，操作审计保留。'))],
    tr('删除'), async () => {
      await api.deleteNamespace(namespaceId);
      if (namespaceId === ns.value) {
        ns.value = 'public';
        resetData();
      }
      return tr('命名空间已删除');
    }, {destructive:true});
}
// 服务端要求元数据是字符串字典，拒绝数组、嵌套对象和非字符串值，避免静默改变类型。
function parseMetadata(text) {
  let value;
  try { value = JSON.parse(text); } catch { throw new Error(tr('元数据的 JSON 格式有误。')); }
  if (!value || typeof value !== 'object' || Array.isArray(value) ||
      Object.values(value).some(v => typeof v !== 'string')) {
    throw new Error(tr('元数据必须是 JSON 对象，所有值都要使用双引号包围的字符串。'));
  }
  if (Object.hasOwn(value,'orbit.registration')) throw new Error(tr('orbit.registration 由托管客户端与服务端维护，请移除该字段。'));
  return value;
}

// 从服务行添加时沿用并锁定服务名和分组。控制台默认创建持久实例，不代发心跳。
function register(s) {
  const namespaceId = ns.value;
  dialog(tr('注册实例'), [
    hint(tr('命名空间 · ') + namespaceId),
    pair(field(tr('服务名称'),'service',s?.name || '',{attrs:{readOnly:!!s,placeholder:'order-service'}}),
      field(tr('分组'),'group',s?.group || group.value || 'DEFAULT_GROUP',{attrs:{readOnly:!!s}})),
    pair(field(tr('IP 地址'),'ip','127.0.0.1'),field(tr('端口'),'port','8080',{attrs:{type:'number',min:1,max:65535}})),
    pair(field(tr('可用区'),'zone',zone.value || 'DEFAULT'),field(tr('权重'),'weight','1',{attrs:{type:'number',min:0,max:10000,step:'any'}})),
    field(tr('元数据 · JSON 字符串字典'),'metadata','{}',{tag:'textarea',attrs:{rows:2}}),
    pair(check(tr('启用实例'),'enabled',true),check(tr('临时实例'),'ephemeral',false)),
    hint(tr('默认注册持久实例。临时实例需由客户端持续发送心跳，超时后会被自动移除。'))
  ], tr('注册'), async values => {
    // 表单控件返回字符串。构建 JSON 时按接口要求显式转换端口、权重和复选框。
    await api.registerInstance({
      namespaceId, service:values.service.trim(), group:values.group.trim(), zone:values.zone.trim(),
      ip:values.ip.trim(), port:Number(values.port), weight:Number(values.weight),
      enabled:!!values.enabled, ephemeral:!!values.ephemeral, metadata:parseMetadata(values.metadata)
    });
    expanded.add(JSON.stringify([values.group.trim(),values.service.trim()]));
    resetFilters();
    return tr('实例已注册');
  });
}
// 实例由命名空间、分组、服务、可用区和地址定位，编辑时只变更可写属性。
function editHost(h) {
  const {service,group,zone} = h;
  const namespaceId = ns.value;
  // 保留字段在实例详情中可见。编辑器只提交业务键，避免直接改动托管状态。
  const {'orbit.registration':registration,...business} = h.metadata;
  dialog(tr('编辑实例'), [
    el('strong','',service + ' · ' + address(h)),
    hint([namespaceId,group,zone].join(' / ')),
    pair(field(tr('权重'),'weight',h.weight,{attrs:{type:'number',min:0,max:10000,step:'any'}}),
         check(tr('启用实例'),'enabled',h.enabled)),
    field(tr('业务元数据 · JSON 字符串字典'),'metadata',JSON.stringify(business,null,2),
          {tag:'textarea',attrs:{rows:5}}),
    ...(registration ? [hint(tr('托管标识由服务端保留，清空业务元数据不会影响标识。'))] : []),
    ...(h.ephemeral ? [hint(tr('临时实例的健康状态由心跳决定。')),...lastingNote([h])] : [check(tr('标记为健康'),'healthy',h.healthy)])
  ], tr('保存修改'), async values => {
    const next = {
      enabled:!!values.enabled, weight:Number(values.weight), metadata:parseMetadata(values.metadata)
    };
    // 临时实例的修改另存为运维设置，只提交改动的部分。健康状态由心跳决定，只有持久实例才能标记。
    if (h.ephemeral) {
      const patch = overridePatch(h,next);
      if (Object.keys(patch).length) await api.batchInstances('override',batchItems([h],patch));
    } else await api.updateInstance(h,{...next,healthy:!!values.healthy});
    return tr('实例已更新');
  });
}
// 以只读方式显示实例属性和格式化元数据，临时实例额外展示最近心跳。
function hostDetails(h) {
  dialog(tr('实例详情'), [
    el('strong','',h.service + ' · ' + address(h)),
    hint(tr('分组 ') + h.group + tr(' · 可用区 ') + h.zone + tr(' · 权重 ') + h.weight),
    hint((h.enabled ? tr('已启用') : tr('已禁用')) + ' · ' + (h.healthy ? tr('健康') : tr('不健康')) + ' · ' +
      (h.ephemeral ? tr('最近心跳 ') + time(h.lastBeat) : tr('持久实例'))),
    ...(h.override ? [hint(tr('运维设置') + '：' + overrideFacts(h.override).join(' · '))] : []),
    field(tr('元数据'),'metadata',JSON.stringify(h.metadata,null,2),{tag:'textarea',attrs:{readOnly:true,rows:6}})
  ]);
}
// 注销只针对当前选中的地址与可用区。保留完整定位信息，防止同名服务混淆。
function removeHost(h) {
  const {service,group,zone} = h;
  const namespaceId = ns.value;
  dialog(tr('确认注销实例？'), [el('strong','',service + ' · ' + address(h)),
    hint([namespaceId,group,zone].join(' / ') + tr(' 下的此实例将从服务列表移除。'))], tr('注销'), async () => {
      // 与编辑共用实例键和 expectedState 校验，防止在确认期间误删已被修改的实例。
      await api.deleteInstance(h);
      return tr('实例已注销');
    }, {destructive:true});
}
// 只读成员可查看原文。写入时固定现有配置的键和分组，防止编辑时意外创建另一条配置。
function configDialog(c) {
  if (!writable('config',c)) {
    dialog(tr('查看配置'), [
      el('strong','',c.key),hint([ns.value,c.group,c.format,tr('版本 ') + c.revision].join(' / ')),
      ...(c.description ? [hint(c.description)] : []),
      field(tr('配置内容'),'content',c.content,{tag:'textarea',css:'content',attrs:{readOnly:true}})
    ], '', null, {wide:true});
    return;
  }
  const namespaceId = ns.value;
  const formats = [...new Set(['text','json','yaml','properties','xml','html',c?.format || 'text'])];
  // 说明只能保存到已经存在的配置。强制审批时新建的配置要等批准后才存在，届时再填写。
  const describable = c || !data.requireApproval;
  dialog(c ? tr('编辑配置') : tr('新建配置'), [
    hint(tr('命名空间 · ') + namespaceId + (c ? tr('　版本 ') + c.revision : '')),
    pair(field(tr('配置键'),'key', c?.key || '', {attrs:{readOnly:!!c,placeholder:'application.yaml'}}),
      field(tr('分组'),'group',c?.group || configGroup.value.trim() || 'DEFAULT_GROUP',{attrs:{readOnly:!!c}})),
    field(tr('配置格式'),'format', c?.format || 'text',{tag:'select',choices:formats}),
    ...(describable ? [field(tr('说明'),'description',c?.description || '',{attrs:{required:false,maxLength:400,placeholder:tr('用途、负责人等（选填）')}})] : []),
    field(tr('配置内容'),'content', c?.content || '',{tag:'textarea',css:'content',attrs:{required:false}}),
    releaseFields(!!c)
  ], tr('提交配置'), async values => {
    // 新建传 0 以要求该键尚不存在，编辑传打开表单时的版本号，避免覆盖其他人的新提交。
    const content = configTextForPublish(c?.content, values.content);
    // 没有改动的说明不提交，避免覆盖别人刚保存的内容。
    const description = values.description?.trim() === (c?.description || '') ? undefined : values.description;
    // 只改了说明时不发布，也不提交申请。
    if (c && description !== undefined && content === c.content && values.format === c.format) {
      await api.describeConfig(c,description);
      return tr('配置说明已保存');
    }
    if (values.method && values.method !== 'direct') {
      if (!c && description) throw new Error(tr('新建配置需要审批时，请在批准后再填写说明。'));
      await api.propose({...values,content,namespaceId}, c?.revision ?? 0,
        values.method === 'canary' ? canaryScope(values,tr) : undefined);
      // 说明不需要审批，申请提交成功后直接保存。
      if (c && description !== undefined) await api.describeConfig(c,description);
      return tr('申请已提交，请在发布审批中查看');
    }
    await api.publishConfig({...values,description,content,namespaceId}, c?.revision ?? 0);
    resetFilters();
    return tr('配置已发布');
  }, {wide:true});
}
// 删除使用与编辑相同的版本检查，服务端按历史保留策略处理旧版本。
function removeConfig(c) {
  const {key,group} = c;
  const namespaceId = ns.value;
  dialog(tr('确认删除配置？'), [el('strong','',key),hint(tr('将删除 {0} / {1} 下的当前配置。历史版本仍会保留。',namespaceId,group)),releaseFields(false,true)],
    tr('确认提交'), async values => {
      if (values.method && values.method !== 'direct') {
        await api.propose(c, c.revision, undefined, true);
        return tr('删除申请已提交');
      }
      await api.deleteConfig(c);
      return tr('配置已删除');
    }, {destructive:true});
}

// 差异算法只返回行和方向。这里负责本地化、行号与可视化，原文一律通过文本节点插入。
function lineDiff(before, after) {
  const {lines,blockStart} = compareConfigLines(before, after);
  if (!lines.length) return hint(tr('所选版本与当前配置内容相同。'));
  const changes = el('div','diff');
  if (blockStart) changes.append(hint(tr('变更范围较大，从第 {0} 行开始。以下对比完整变更段。',blockStart)));
  for (const line of lines) {
    const prefix = line.kind === 'removed' ? '− ' : '+ ';
    const visible = line.text.replace(/\r$/gm, '␍');
    const text = blockStart ? visible.split('\n').join('\n' + prefix) : line.number + '  ' + visible;
    changes.append(el('pre',line.kind,prefix + text));
  }
  return changes;
}

// 载入同一配置键的可恢复版本。用打开历史窗口时的当前版本做差异比较和提交检查。
async function historyDialog(c, deleted = false) {
  const {key,group} = c;
  const namespaceId = ns.value;
  const loader = hint(tr('加载历史版本…'));
  dialog(tr('配置历史'),[loader]);
  try {
    const [history,active] = await Promise.all([api.configHistory(c),deleted ? null : api.config(c)]);
    const revision = active?.revision ?? 0;
    const canRestore = writable('config',c);
    // 历史请求结束时用户可能已关闭窗口或开始其他编辑，不能覆盖新表单。
    if (!loader.isConnected || !modal.open) return;
    if (!history.length) { loader.textContent = tr('暂无历史版本。'); return; }
    const selector = el('select');
    const preview = el('textarea','content');
    preview.readOnly = true;
    preview.spellcheck = false;
    const diff = el('div','field');
    const selected = () => history[selector.selectedIndex];
    history.forEach(h => selector.add(new Option(tr('版本 ') + h.revision + ' · ' + time(h.modifiedAt) +
      ' · ' + h.format + (h.revision === revision ? tr('（当前）') : ''), String(h.revision))));
    // 选择当前版本时隐藏差异和恢复操作。只读角色也可以切换历史查看差异。
    selector.onchange = () => {
      preview.value = selected().content;
      preview.dispatchEvent(new Event('input'));
      const current = selected().revision === revision;
      byId('submit').hidden = current || !canRestore;
      diff.hidden = current;
      if (!current) diff.replaceChildren(el('span','',tr('内容差异 · 当前版本 → 所选版本')), lineDiff(active?.content || '', selected().content));
    };
    dialog(tr('配置历史'), [el('strong','',key),hint(namespaceId + ' / ' + group),
      el('label','field',el('span','',tr('历史版本')),selector), el('label','field',el('span','',tr('版本内容')),numbered(preview)),
      diff, hint(canRestore ? tr('恢复时将所选内容与格式重新发布为新版本。') : tr('只读成员可以查看差异。'))],
      data.requireApproval ? tr('申请恢复') : tr('恢复此版本'), async () => {
      // 恢复直接重新发布历史格式和原始内容，保留现有历史顺序，不回写旧版本号。
      const {format,content} = selected();
      if (data.requireApproval) {
        await api.propose({...c,format,content}, revision, 100);
        return tr('恢复申请已提交');
      }
      await api.restore(c,selected().revision,revision);
      return tr('所选配置已重新发布');
    }, {wide:true});
    selector.onchange();
  } catch (error) {
    if (loader.isConnected && modal.open) { loader.textContent = tr('获取配置历史失败。'); showError(error); }
  }
}

// 统一接收表单提交。成功时关闭并刷新，失败时展示错误，最终解除提交锁。
editor.onsubmit = async event => {
  event.preventDefault();
  if (saving || !dialogAction || byId('submit').hidden) return;
  saving = true;
  byId('submit').disabled = true;
  byId('form-error').hidden = true;
  try {
    const message = await dialogAction(Object.fromEntries(new FormData(editor)));
    if (typeof message === 'function') {
      // 创建账号或更换密码后直接替换弹窗，避免关闭事件误删新展示的凭据。
      message();
      refresh(true);
    } else {
      modal.close();
      if (message) { toast(message); refresh(true); }
    }
  } catch (error) {
    showError(error);
  } finally {
    saving = false;
    byId('submit').disabled = false;
  }
};
// 请求尚未结束时拦截 Esc 和按钮关闭，避免共享弹窗被其他动作复用。
modal.oncancel = e => { if (saving) e.preventDefault(); };
byId('dismiss').onclick = byId('cancel').onclick = () => { if (!saving) modal.close(); };

// 关闭时清除敏感表单内容和持有原始响应的回调。
modal.addEventListener('close', () => {
  if (modal.open) return;
  fields.replaceChildren();
  dialogAction = null;
});
