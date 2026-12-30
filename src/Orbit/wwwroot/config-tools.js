'use strict';

// 在选择目标环境时带上源分组和键。跨环境重命名只改变目标，不改写源，整个流程不提交正文。
function cloneDialog(source, targets) {
  const destination = optionField('目标命名空间','namespaceId',targets.map(id => [id,id]),targets[0]);
  const groupField = field('目标分组','group',source.group,{attrs:{maxLength:200}});
  const keyField = field('目标配置键','key',source.key,{attrs:{maxLength:200}});
  const status = hint('默认只新建。需要覆盖时，先检查目标并确认版本。');
  const preview = el('div','clone-preview',status);
  const read = () => ({
    namespaceId:destination.querySelector('select').value,
    group:groupField.querySelector('input').value.trim(),key:keyField.querySelector('input').value.trim()
  });
  let verified, seq = 0;
  // 在途检查只对触发时的目标有效。任何输入变更都使已确认的覆盖版本作废。
  const invalidate = () => {
    seq++;
    verified = undefined;
    preview.replaceChildren(status);
    byId('form-error').hidden = true;
  };
  destination.oninput = groupField.oninput = keyField.oninput = invalidate;
  const target = () => {
    const t = read();
    if (!t.key || !t.group) throw new Error('请填写目标分组和配置键。');
    if (t.namespaceId === source.namespaceId && t.group === source.group && t.key === source.key)
      throw new Error('请选择另一个命名空间，或修改目标分组或键。');
    if (!writable('config',t)) throw new Error('没有目标配置的写入权限。');
    return t;
  };
  const checkTarget = button('检查目标',async () => {
    invalidate();
    const request = seq;
    try {
      const t = target();
      preview.replaceChildren(hint('正在读取目标版本…'));
      const current = await api.config(t).catch(error => {
        if (error.status === 404) return null;
        throw error;
      });
      if (request !== seq || !modal.open || !preview.isConnected) return;
      if (!current) {
        preview.replaceChildren(hint('目标不存在。本次仅创建，若提交前已被创建，操作将失败。'));
        return;
      }
      const original = await api.config(source);
      if (request !== seq || !modal.open || !preview.isConnected) return;
      if (original.revision !== source.revision) throw new Error('源版本已变化，请刷新后重新克隆。');
      verified = current;
      preview.replaceChildren(hint('目标 v' + current.revision + '（' + current.format + '）→ 来源 v' +
        source.revision + '（' + source.format + '）'),lineDiff(current.content,original.content),
        check('确认覆盖目标版本 v' + current.revision,'overwrite',false));
    } catch (error) {
      if (request === seq && modal.open && preview.isConnected) { preview.replaceChildren(status); showError(error); }
    }
  },'');
  dialog('克隆配置',[el('strong','',source.key + ' · v' + source.revision),
    hint('来源 · ' + source.namespaceId + ' / ' + source.group + '　仅复制正式版的内容和格式。'),
    destination,pair(groupField,keyField),checkTarget,preview],
    data.requireApproval ? '申请克隆' : '确认克隆',async values => {
      const t = target();
      if (verified && !values.overwrite) throw new Error('请确认覆盖目标版本，或修改目标。');
      if (verified && (verified.namespaceId !== t.namespaceId || verified.key !== t.key || verified.group !== t.group))
        throw new Error('目标已变化，请重新检查。');
      const result = await api.cloneConfig(source,t,verified?.revision ?? 0);
      return result.approvalId ? '已提交申请 #' + result.approvalId + '，请前往 ' + t.namespaceId + ' 审批' :
        '已克隆到 ' + t.namespaceId + ' · v' + result.revision;
    },{wide:true});
}

function quotaValue(raw, used) {
  if (!/^\d+$/.test(raw) || !Number.isSafeInteger(Number(raw)))
    throw new Error('请输入有效的非负整数。');
  const value = Number(raw);
  if (value && value < used) throw new Error('上限不能低于当前用量，填 0 可解除限制。');
  return value;
}

function usage(label, used, max) {
  const summary = el('div','between',el('strong','',label),
    hint(used.toLocaleString('zh-CN') + ' / ' + (max ? max.toLocaleString('zh-CN') : '不限')));
  if (!max) return summary;
  const progress = el('progress');
  progress.setAttribute('aria-label',label);
  Object.assign(progress,{max,value:used});
  return el('div','quota-usage',summary,progress);
}

async function quotaDialog() {
  const namespaceId = ns.value;
  const loading = hint('正在读取空间用量…');
  dialog('配置容量',[loading]);
  try {
    const quota = await api.quota(namespaceId);
    if (!modal.open || !loading.isConnected) return;
    const attrs = {type:'number',min:0,max:Number.MAX_SAFE_INTEGER,step:1};
    dialog('配置容量 · ' + namespaceId,[
      hint('统计当前正式版的键数和 UTF-8 正文字节数。历史版本不占用此配额。'),
      usage('配置数量',quota.usedKeys,quota.maxKeys),usage('正文总量（字节）',quota.usedBytes,quota.maxBytes),
      pair(field('数量上限','maxKeys',quota.maxKeys,{attrs}),field('字节上限','maxBytes',quota.maxBytes,{attrs})),
      hint('任一上限填 0 表示该项不限。删除配置会释放用量。')
    ],'保存配额',async values => {
      await api.saveQuota(namespaceId,quotaValue(values.maxKeys,quota.usedKeys),quotaValue(values.maxBytes,quota.usedBytes));
      return '配置容量已更新';
    });
  } catch (error) {
    if (modal.open && loading.isConnected) { loading.textContent = '无法读取容量。'; showError(error); }
  }
}

if (typeof module !== 'undefined' && module.exports) module.exports = {quotaValue};
