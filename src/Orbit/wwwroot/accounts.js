'use strict';

// 账号列表不展示密码。每项变更都带回列表中的版本，冲突后需重新打开对话框。
function accountRow(account) {
  const status = !account.enabled ? tr('已禁用') : account.hasCredential ? tr('已启用') : tr('需要新密码');
  const actions = el('div','actions',button(tr('编辑权限'),() => accountDialog(account)));
  if (account.enabled) actions.append(button(tr('更换密码'),() => credentialDialog(account, true)));
  if (account.hasCredential) actions.append(button(tr('撤销密码'),() => credentialDialog(account, false),'link danger'));
  const rules = [...account.grants,...account.roleGrants];
  const detail = el('div','resource-info',el('span','status ' + (account.enabled && account.hasCredential ? 'ok' : ''),status),
    hint(grantScopes(rules)));
  if (account.roles.length) detail.append(hint(tr('角色 · ') + account.roles.join(tr('、'))));
  return el('article','resource-row',
    el('div','resource-title',el('strong','',account.username),
      hint((account.kind === 'person' ? tr('个人账号') : tr('服务账号')) + ' · ' + tr('{0} 条规则',rules.length))),
    detail,actions);
}

const grantScopes = grants => [...new Set(grants.map(g => g.namespaceId))].join(tr('、'));

// 账号对话框从最近一次读取的列表中选择角色。角色有变化时，服务端按提交时的内容授权。
let customRoles = [];
function rolePanel(roles) {
  customRoles = roles;
  return panel(tr('角色'),button(tr('新建角色'),() => roleDialog(),''),roles.length ?
    el('div','resource-list',...roles.map(roleRow)) :
    smallEmpty(tr('还没有角色'),tr('多个账号需要相同的权限时，先建一个角色，再到账号中选择。以后只改角色，所有账号一起生效。')));
}

function roleRow(role) {
  const actions = el('div','actions',button(tr('编辑角色'),() => roleDialog(role)));
  if (!role.accounts.length) actions.append(button(tr('删除'),() => deleteRoleDialog(role),'link danger'));
  const shown = role.accounts.slice(0,6).join(tr('、'));
  const users = !role.accounts.length ? tr('暂无账号使用') :
    role.accounts.length > 6 ? tr('{0} 等 {1} 个账号',shown,role.accounts.length) : shown;
  return el('article','resource-row',
    el('div','resource-title',el('strong','',role.name),hint(role.description || tr('{0} 条规则',role.grants.length))),
    el('div','resource-info',el('span','',users),hint(grantScopes(role.grants))),actions);
}

function roleDialog(role) {
  // 授权规则中已有名为 name 的输入框，角色名使用不同的字段名。
  const grants = grantEditor(role?.grants);
  dialog(role ? tr('编辑角色') : tr('新建角色'),[
    field(tr('角色名'),'role',role?.name || '',{attrs:{readOnly:!!role,maxLength:64,
      pattern:'[a-z0-9][a-z0-9._\\-]{0,63}',placeholder:tr('如 order-editor')}}),
    field(tr('说明'),'description',role?.description || '',{attrs:{required:false,maxLength:400}}),
    ...(role?.accounts.length ? [hint(tr('保存后，使用此角色的 {0} 个账号立即按新权限执行。已登录的人需要重新登录。',role.accounts.length))] : []),
    el('div','between',el('strong','',tr('资源授权')),grants.add),
    hint(tr('多条规则取并集。分组和名称填 * 表示全部。仅元数据权限不允许查看配置正文。')),
    grants.rows
  ],role ? tr('保存角色') : tr('创建角色'),async values => {
    if (role) await api.updateRole(role,values.description,grants.read());
    else await api.createRole({name:values.role,description:values.description,grants:grants.read()});
    return tr('角色已保存');
  },{wide:true});
}

function deleteRoleDialog(role) {
  dialog(tr('删除角色'),[el('strong','',role.name),hint(tr('没有账号使用此角色。删除后可以用同一名称重新创建。'))],
    tr('删除角色'),async () => {
      await api.deleteRole(role);
      return tr('角色已删除');
    },{destructive:true});
}

// 密码只在创建账号或更换密码后展示，关闭对话框立即移除文本节点。
function passwordDialog(result) {
  dialog(tr('保存账号和密码'),[
    hint(tr('密码只显示这一次，请现在保存。关闭后无法再次查看，只能更换。')),
    field(tr('用户名'),'username',result.account.username,{attrs:{readOnly:true}}),
    field(tr('密码'),'password',result.token,{tag:'textarea',attrs:{rows:3,readOnly:true}}),
    hint(result.account.kind === 'service'
      ? tr('在应用中填写这组用户名和密码。.NET 应用使用环境变量 OrbitClient__Username 和 OrbitClient__Password。服务账号不能登录控制台。')
      : tr('用这组用户名和密码登录控制台。'))
  ]);
  fields.querySelector('textarea').select();
}

// 授权规则的名称和分组可用单独的星号表示任意值。空间始终取一个具体 ID。
// 绑定了角色的账号可以没有自己的规则，由调用方通过 read(true) 说明。
function grantEditor(existing) {
  const rows = el('div','grant-list');
  function add(g = {namespaceId:ns.value,resource:'config',group:'*',name:'*',access:'read'}) {
    const type = optionField(tr('资源'),'resource', [[tr('配置'),'config'],[tr('服务'),'service']],g.resource);
    const access = optionField(tr('权限'),'access', [[tr('仅元数据'),'metadata'],[tr('读取'),'read'],[tr('读取和审批'),'approve'],[tr('读写'),'write']],g.access);
    const rule = el('div','grant-rule',
      field(tr('命名空间','scope'),'namespaceId',g.namespaceId),type,
      field(tr('分组'),'group',g.group),field(tr('名称'),'name',g.name),access,
      button(tr('移除'),() => rule.remove(),'link danger'));
    const adjust = () => {
      const select = access.querySelector('select');
      const service = type.querySelector('select').value === 'service';
      const configOnly = ['metadata','approve'];
      for (const option of select.options) option.disabled = service && configOnly.includes(option.value);
      if (service && configOnly.includes(select.value)) select.value = 'read';
    };
    type.querySelector('select').onchange = adjust;
    adjust();
    rows.append(rule);
  }
  if (existing) existing.forEach(add);
  else add();
  const read = optional => {
    if (!rows.children.length && !optional || rows.children.length > 64) throw new Error(optional === undefined ?
      tr('请设置 1 到 64 条授权规则。') : tr('请选择角色，或添加 1 到 64 条授权规则。'));
    return Array.from(rows.children, row =>
      Object.fromEntries(Array.from(row.querySelectorAll('input,select'), input => [input.name,input.value.trim()])));
  };
  return {rows, read, add:button(tr('添加规则'),() => add(),'')};
}

function accountDialog(account) {
  // 已有角色时新账号不预填规则，避免选了角色后仍带着一条多余的授权。
  const grants = grantEditor(account?.grants || (customRoles.length ? [] : undefined));
  const roles = multipleChoices(tr('角色'),customRoles.map(role => [role.name,role.name]),account?.roles || [],
    tr('还没有角色。可以直接添加授权规则，也可以先在页面下方新建角色。'));
  dialog(account ? tr('编辑账号权限') : tr('新建账号'), [
    pair(field(tr('用户名'),'username',account?.username || '',{attrs:{readOnly:!!account,maxLength:64,
      pattern:'[a-z0-9][a-z0-9._\\-]{0,63}',placeholder:tr('如 ops-team')}}),
      optionField(tr('账号类型'),'kind',[[tr('个人账号'),'person'],[tr('服务账号'),'service']],account?.kind || 'person',!!account)),
    ...(account ? [check(tr('启用账号'),'enabled',account.enabled),
      hint(tr('禁用后密码和会话立即失效。重新启用后需要更换密码。'))] : []),
    roles.element,
    el('div','between',el('strong','',customRoles.length ? tr('单独授权') : tr('资源授权')),grants.add),
    ...(customRoles.length ? [hint(tr('单独授权与角色中的规则取并集。只使用角色时可以留空。'))] : []),
    hint(tr('多条规则取并集。分组和名称填 * 表示全部。仅元数据权限不允许查看配置正文。')),
    hint(tr('审批不包含写入。需要同时修改和审批时，为同一配置各加一条规则。')),
    grants.rows
  ],account ? tr('保存权限') : tr('创建并生成密码'),async values => {
    if (account) {
      await api.updateAccount(account, !!values.enabled, grants.read(roles.read().length), roles.read());
      return tr('账号权限已更新');
    }
    const result = await api.createAccount({username:values.username,kind:values.kind,
      grants:grants.read(roles.read().length),roles:roles.read()});
    return () => passwordDialog(result);
  },{wide:true});
}

function credentialDialog(account, rotate) {
  const label = rotate ? tr('更换密码') : tr('撤销密码');
  dialog(label,[el('strong','',account.username),
    hint(tr('现有密码和会话立即失效。') + (rotate ? tr('新密码只显示一次，请妥善保存。') : tr('如需恢复使用，请更换密码。')))],
    label, async () => {
      if (rotate) {
        const result = await api.rotate(account);
        return () => passwordDialog(result);
      }
      await api.revoke(account);
      return tr('账号密码已撤销');
    },{destructive:true});
}
