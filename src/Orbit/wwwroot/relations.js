'use strict';

// 分组与名称是独立字段，不能用可出现在资源名中的斜线或冒号拼成主键。
function distinctResources(items, key) {
  const seen = new Set(), unique = [];
  for (const item of items) {
    const id = JSON.stringify([item.group,item[key]]);
    if (seen.has(id)) continue;
    seen.add(id);
    unique.push({group:item.group,[key]:item[key]});
  }
  return unique;
}

// 既可选取已有资源，也可为尚未上线的资源手工填入定位信息。
function resourceBindings(title, key, existing, catalog) {
  const label = key === 'service' ? tr('服务名') : tr('配置键');
  const rows = el('div','binding-rows');
  const options = distinctResources(catalog,key);
  const select = el('select');
  select.setAttribute('aria-label',tr('选择已有') + title);
  choose(select,[[tr('选择已有') + title,''],...options.map((item,i) => [item.group + ' / ' + item[key],String(i)])],'');
  function add(item) {
    const row = el('div','binding-row',
      field(tr('分组'),'group',item?.group || 'DEFAULT_GROUP'),
      field(label,key,item?.[key] || ''),
      button(tr('移除'),() => row.remove(),'link danger'));
    rows.append(row);
    if (!item) row.querySelector('[name=' + key + ']').focus();
  }
  select.onchange = () => {
    if (select.value !== '') add(options[Number(select.value)]);
    select.value = '';
  };
  existing.forEach(add);
  const read = () => {
    const entries = [...rows.children].map(row =>
      Object.fromEntries([...row.querySelectorAll('input')].map(input => [input.name,input.value.trim()])));
    if (entries.some(item => !item.group || !item[key])) throw new Error(tr('请填写{0}分组和{1}。',title,label));
    if (entries.length > 64) throw new Error(title + tr('最多关联 64 项。'));
    if (distinctResources(entries,key).length !== entries.length) throw new Error(tr('请移除重复的{0}。',title));
    return entries;
  };
  const element = el('div','bindings',el('strong','',tr('关联') + title),
    el('div','between',select,button(tr('手动添加'),() => add(),'')),rows);
  return {element,read};
}

function multipleChoices(label, options, current, empty) {
  const list = el('div','binding-checks');
  for (const [value,text] of options) {
    const entry = check(text,'choice',current.includes(value));
    entry.querySelector('input').value = value;
    list.append(entry);
  }
  const read = () => [...list.querySelectorAll('input:checked')].map(input => input.value);
  return {read,element:el('div','bindings',el('strong','',label),list.childElementCount ? list : hint(empty))};
}

// 在表单打开时读取资源目录和可关联的服务账号。不随自动刷新重建用户正在编辑的字段。
async function applicationDialog(app) {
  const namespaceId = ns.value;
  const pending = hint(tr('正在读取可关联的资源…'));
  const title = app ? tr('编辑应用') : tr('新建应用');
  dialog(title,[pending]);
  try {
    const [snapshot,catalog,accounts] = await Promise.all([
      api.overview(namespaceId),api.applications(namespaceId),data.authEnabled ? api.accounts() : {items:[]}
    ]);
    if (!modal.open || !pending.isConnected) return;
    const services = resourceBindings(tr('服务'),'service',app?.services || [],snapshot.instances);
    const configs = resourceBindings(tr('配置'),'key',app?.configs || [],snapshot.configs);
    const dependencies = multipleChoices(tr('依赖的应用'),catalog.items.filter(x => x.code !== app?.code)
      .map(x => [x.code,x.name + ' · ' + x.code]),app?.dependsOn || [],tr('请先在本空间创建下游应用。'));
    const credentials = multipleChoices(tr('关联服务账号'),accounts.items.filter(x => x.kind === 'service')
      .map(x => [x.username,x.username]),app?.accounts || [],tr('可前往“账号与授权”创建服务账号。'));
    const form = [
      hint(tr('命名空间 · ') + namespaceId + tr('　应用编码创建后不可修改。')),
      pair(field(tr('应用编码'),'code',app?.code || '',{attrs:{readOnly:!!app,maxLength:64,
        placeholder:tr('如 order-center'),pattern:'[a-z0-9][a-z0-9._\\-]{0,63}',
        title:tr('仅限小写英文、数字、点、下划线或连字符，首字符须为字母或数字')}}),
      field(tr('应用名称'),'name',app?.name || '',{attrs:{maxLength:120,placeholder:tr('如订单中心')}})),
      pair(field(tr('负责人'),'owner',app?.owner || '',{attrs:{maxLength:120}}),
        field(tr('所属团队（选填）'),'team',app?.team || '',{attrs:{maxLength:120,required:false}})),
      field(tr('版本（选填）'),'version',app?.version || '',{attrs:{maxLength:120,required:false,placeholder:tr('如 1.2.0')}}),
      field(tr('说明（选填）'),'description',app?.description || '',{tag:'textarea',attrs:{rows:2,maxLength:500,required:false}}),
      hint(tr('服务仅能归属一个应用。配置可以共享。可手工添加尚未上线的资源。')),
      services.element,configs.element,dependencies.element
    ];
    if (data.authEnabled) form.push(credentials.element,hint(tr('关联账号仅供查询，不会变更资源访问权限。')));
    dialog(title,form,app ? tr('保存应用') : tr('创建应用'),async values => {
      const payload = {namespaceId,stateTag:app?.stateTag,services:services.read(),configs:configs.read(),
        dependsOn:dependencies.read(),accounts:data.authEnabled ? credentials.read() : app?.accounts || []};
      for (const key of ['code','name','owner','team','version','description']) payload[key] = values[key].trim();
      await api.saveApplication(payload);
      resetApplications();
      return app ? tr('应用信息已保存') : tr('应用已创建');
    },{wide:true});
  } catch (error) {
    if (modal.open && pending.isConnected) { pending.textContent = tr('无法读取应用资源。'); showError(error); }
  }
}

function deleteApplication(app) {
  dialog(tr('删除应用？'),[el('strong','',app.name + ' · ' + app.code),
    hint(tr('该操作会移除应用及其关联，保留服务实例、配置和账号。若其他应用仍依赖它，需先解除依赖。'))],
  tr('删除应用'),async () => {
    await api.deleteApplication(app);
    history.replaceState(null,'','#applications');
    resetApplications();
    return tr('应用已删除');
  },{destructive:true});
}

if (typeof module !== 'undefined' && module.exports) module.exports = {distinctResources};
