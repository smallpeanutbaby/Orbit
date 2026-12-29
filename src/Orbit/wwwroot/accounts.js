'use strict';

// 账号列表不展示令牌。每项变更都带回列表中的版本，冲突后需重新打开对话框。
function accountRow(account) {
  const status = !account.enabled ? '已禁用' : account.hasCredential ? '已启用' : '待轮换';
  const actions = el('div','actions',button('编辑权限',() => accountDialog(account)));
  if (account.enabled) actions.append(button('轮换令牌',() => credentialDialog(account, true)));
  if (account.hasCredential) actions.append(button('撤销',() => credentialDialog(account, false),'link danger'));
  const scopes = [...new Set(account.grants.map(g => g.namespaceId))];
  return el('article','resource-row',
    el('div','resource-title',el('strong','',account.username),
      hint((account.kind === 'person' ? '个人账号' : '服务账号') + ' · ' + account.grants.length + ' 条规则')),
    el('div','resource-info',el('span','status ' + (status === '已启用' ? 'ok' : ''),status),
      hint(scopes.join('、'))),actions);
}

// 令牌只在经明确操作创建或轮换后展示，关闭对话框立即移除文本节点。
function tokenDialog(result) {
  dialog('保存新令牌',[
    el('strong','',result.account.username),
    hint('仅展示一次。请现在保存到密钥管理器。关闭后只能通过轮换生成新令牌。'),
    field('访问令牌','token',result.token,{tag:'textarea',attrs:{rows:3,readOnly:true}}),
    hint(result.account.kind === 'service' ? '服务账号仅支持 Bearer 认证。' : '个人账号可使用令牌登录控制台。')
  ]);
  fields.querySelector('textarea').select();
}

// 授权规则的名称和分组可用单独的星号表示任意值。空间始终取一个具体 ID。
function grantEditor(existing) {
  const rows = el('div','grant-list');
  function add(g = {namespaceId:ns.value,resource:'config',group:'*',name:'*',access:'read'}) {
    const type = optionField('资源','resource', [['配置','config'],['服务','service']],g.resource);
    const access = optionField('权限','access', [['仅元数据','metadata'],['读取','read'],['读写','write']],g.access);
    const rule = el('div','grant-rule',
      field('命名空间','namespaceId',g.namespaceId),type,
      field('分组','group',g.group),field('名称','name',g.name),access,
      button('移除',() => rule.remove(),'link danger'));
    const adjust = () => {
      const select = access.querySelector('select');
      const service = type.querySelector('select').value === 'service';
      select.options[0].disabled = service;
      if (service && select.value === 'metadata') select.value = 'read';
    };
    type.querySelector('select').onchange = adjust;
    adjust();
    rows.append(rule);
  }
  if (existing) existing.forEach(add);
  else add();
  const read = () => {
    if (!rows.children.length || rows.children.length > 64) throw new Error('请设置 1 到 64 条授权规则。');
    return Array.from(rows.children, row =>
      Object.fromEntries(Array.from(row.querySelectorAll('input,select'), input => [input.name,input.value.trim()])));
  };
  return {rows, read, add:button('添加规则',() => add(),'')};
}

function accountDialog(account) {
  const grants = grantEditor(account?.grants);
  dialog(account ? '编辑账号权限' : '新建账号', [
    pair(field('用户名','username',account?.username || '',{attrs:{readOnly:!!account,maxLength:64,
      pattern:'[a-z0-9][a-z0-9._\\-]{0,63}',placeholder:'如 ops-team'}}),
      optionField('账号类型','kind',[['个人账号','person'],['服务账号','service']],account?.kind || 'person',!!account)),
    ...(account ? [check('启用账号','enabled',account.enabled),
      hint('禁用会撤销令牌和会话。重新启用后请轮换令牌。')] : []),
    el('div','between',el('strong','','资源授权'),grants.add),
    hint('多条规则取并集。分组和名称填 * 表示全部。仅元数据权限不允许查看配置正文。'),
    grants.rows
  ],account ? '保存权限' : '创建并生成令牌',async values => {
    if (account) {
      await api.updateAccount(account, !!values.enabled, grants.read());
      return '账号权限已更新';
    }
    const result = await api.createAccount({username:values.username,kind:values.kind,grants:grants.read()});
    return () => tokenDialog(result);
  },{wide:true});
}

function credentialDialog(account, rotate) {
  const label = rotate ? '轮换令牌' : '撤销凭据';
  dialog(label,[el('strong','',account.username),
    hint('现有令牌和会话将失效。' + (rotate ? '新令牌仅展示一次，请妥善保存。' : '如需恢复使用，请重新轮换令牌。'))],
    label, async () => {
      if (rotate) {
        const result = await api.rotate(account);
        return () => tokenDialog(result);
      }
      await api.revoke(account);
      return '账号凭据已撤销';
    },{destructive:true});
}
