'use strict';

// 配置正文只在查看时读取。即使新的请求更快完成，过期响应也不能替换另一个表单。
async function openConfig(item) {
  const pending = hint('正在读取配置…');
  dialog('配置详情',[pending]);
  try {
    const config = await api.config(item);
    if (modal.open && pending.isConnected) configDialog(config);
  } catch (error) {
    if (modal.open && pending.isConnected) { pending.textContent = '读取配置失败。'; showError(error); }
  }
}

// 灰度仅适用于已有配置。新建、删除和恢复可以申请审批，但必须一次全量发布。
function releaseFields(canary, remove = false) {
  if (!data.authEnabled || isAdmin()) {
    return hint('管理员直接提交生效。如需复核或灰度，请由另一个有写权限的成员提交申请。');
  }
  const options = [['全量审批','review']];
  if (!data.requireApproval) options.unshift([remove ? '直接删除' : '直接发布','direct']);
  if (canary) options.push(['灰度审批','canary']);
  const method = optionField('发布方式','method',options,options[0][1]);
  if (!canary) return method;
  const percent = field('灰度比例（%）','percentage','10',{attrs:{type:'number',min:1,max:99}});
  const select = method.querySelector('select');
  select.onchange = () => {
    percent.hidden = percent.querySelector('input').disabled = select.value !== 'canary';
  };
  select.onchange();
  return pair(method,percent);
}

const statusNames = {pending:'待审批',canary:'灰度中',published:'已发布',rejected:'已驳回',cancelled:'已撤销'};
const actionTitles = {approve:'批准申请',reject:'驳回申请',cancel:'撤销申请',promote:'全量发布'};

function releaseRow(item) {
  const summary = item.delete ? '删除' : item.percentage === 100 ? '全量' : '灰度 ' + item.percentage + '%';
  return el('article','resource-row',
    el('div','resource-title',el('strong','',item.key),hint('#' + item.id + ' · ' + item.group + ' · ' + summary)),
    el('div','resource-info',el('span','status ' + item.status,statusNames[item.status] || item.status),
      hint(item.author + ' · ' + time(item.createdAt))),
    button('查看申请',() => reviewDialog(item)));
}

async function reviewDialog(item) {
  const pending = hint('正在比对正式版本…');
  dialog('发布申请',[pending]);
  try {
    const [detail,current] = await Promise.all([api.release(item),api.config(item).catch(error => {
      if (error.status !== 404) throw error;
      return null;
    })]);
    if (!pending.isConnected || !modal.open) return;
    const stale = (current?.revision ?? 0) !== detail.expectedRevision;
    const nodes = [el('strong','',detail.key + ' · ' + statusNames[detail.status]),
      hint([detail.namespaceId,detail.group,'基线 v' + detail.expectedRevision,'提交人 ' + detail.author,
        '审批人 ' + (detail.reviewer || '待定')].join(' / '))];
    if (detail.delete) nodes.push(el('strong','danger','此申请将删除当前配置。'));
    else nodes.push(field('候选内容 · ' + detail.format + ' · ' + detail.percentage + '%','content',
      detail.content,{tag:'textarea',css:'content',attrs:{readOnly:true}}));
    if (current) nodes.push(hint('当前正式版 v' + current.revision + ' 与候选版的差异'),
      lineDiff(current.content, detail.content || ''));
    const choices = writable('config',detail) ? releaseActions(data,detail)
      .filter(action => !stale || !['approve','promote'].includes(action)) : [];
    if (stale && ['pending','canary'].includes(detail.status)) nodes.push(hint('正式版已经变化，请撤销或驳回此申请。'));
    if (choices.length) nodes.push(optionField('处理方式','decision',
      [['选择处理方式',''],...choices.map(a => [actionTitles[a],a])],''));
    dialog('发布申请 #' + detail.id,nodes,'确认处理',choices.length ? async values => {
      await api.decide(detail,values.decision);
      return '已完成处理 · ' + actionTitles[values.decision];
    } : null,{wide:true});
  } catch (error) {
    if (modal.open && pending.isConnected) { pending.textContent = '无法加载申请。'; showError(error); }
  }
}

function archiveRow(item) {
  return el('article','resource-row',
    el('div','resource-title',el('strong','',item.key),hint(item.group)),
    el('div','resource-info',el('span','tag',item.format),hint(time(item.modifiedAt))),
    readable(item) ? button('查看历史',() => historyDialog(item,true)) : hint('仅元数据'));
}

// 文件只在点击下载时生成。每份保持原顺序和版本条件，下载本身不会改写目标空间。
function downloadConfigFile(namespaceId, items, suffix) {
  const payload = JSON.stringify({namespaceId,items});
  const url = URL.createObjectURL(new Blob([payload],{type:'application/json'}));
  const a = el('a');
  a.href = url;
  a.download = 'orbit-' + namespaceId + '-' + suffix + '.json';
  a.click();
  setTimeout(() => URL.revokeObjectURL(url),30000);
}

// 超限时只提供按大小拆分的下载，绝不把一次提交静默改成多个独立事务。
function transferSummary(plan, suffix, importing) {
  const bytes = value => value.toLocaleString('zh-CN') + ' 字节';
  const summary = el('div','clone-preview',
    hint('导入请求 · ' + bytes(plan.bytes) + ' / ' + bytes(configImportLimit)));
  const split = plan.bytes > configImportLimit;
  if (importing && !split) return summary;
  if (split) summary.append(hint('超过 1 MiB。请按顺序下载并逐份导入。每份单独提交，后续失败不会撤销已导入的文件。'));
  plan.parts.forEach(({items,bytes:size},index) => {
    const order = index + 1;
    const label = (split ? '第 ' + order + ' 份 · ' : '') + items.length + ' 条 · ' + bytes(size);
    const download = button('下载 JSON',() => downloadConfigFile(plan.namespaceId,items,
      split ? suffix + '-part-' + order : suffix),'');
    summary.append(el('div','between',hint(label),download));
    // 单条正文如果包含大量需转义字符，转成 JSON 后也可能超限。仍允许下载以留存数据。
    if (size > configImportLimit)
      summary.append(hint('这一条单独提交也超过 1 MiB。请先缩小正文，此文件只能用于备份。'));
  });
  return summary;
}

function exportDialog(page = 1, pageSize = 100) {
  const namespaceId = ns.value;
  dialog('导出配置',[
    el('strong','',namespaceId),
    hint('只导出有权读取的正式版本。文件包含明文配置，请妥善保管。'),
    pair(field('页码','page',page,{attrs:{type:'number',min:1,max:1000000}}),
      field('每页条数','pageSize',pageSize,{attrs:{type:'number',min:1,max:100}})),
    hint('连续导出时请保持每页条数不变。预览会按 1 MiB 请求上限划分文件。')
  ],'预览导出',async values => {
    const number = Number(values.page), size = Number(values.pageSize);
    const result = await api.exportPage(namespaceId,number,size);
    if (!result.items.length) throw new Error('此页没有可导出的配置。');
    const plan = planConfigTransfer(namespaceId,result.items);
    const pages = Math.ceil(result.total / size);
    const actions = el('div','actions',button('修改分页',() => exportDialog(number,size)));
    if (number < pages) actions.append(button('下一页',() => exportDialog(number + 1,size)));
    return () => dialog('导出预览',[
      el('strong','',namespaceId + ' · 第 ' + number + ' / ' + pages + ' 页，共 ' + result.total + ' 条'),
      hint('大小按当前命名空间计算，导入时会按目标空间重新核对。'),
      transferSummary(plan,'page-' + number,false),actions
    ]);
  });
}

// 切换文件时使旧计划立即失效，避免在异步读取新文件期间提交上一份内容。
function importDialog() {
  const namespaceId = ns.value;
  const file = field('选择 JSON 文件','bundle','',{attrs:{type:'file',accept:'.json,application/json'}});
  const input = file.querySelector('input');
  const preview = el('div','clone-preview');
  preview.setAttribute('aria-live','polite');
  let items;
  input.onchange = async () => {
    const selected = input.files[0];
    items = undefined;
    byId('submit').hidden = byId('form-error').hidden = true;
    preview.replaceChildren();
    if (!selected) return;
    preview.append(hint('正在核对配置与请求大小…'));
    const current = () => modal.open && input.isConnected && input.files[0] === selected;
    try {
      const source = JSON.parse(await selected.text());
      if (!current()) return;
      const plan = planConfigTransfer(namespaceId,source?.items);
      const overrides = source.items.filter(item => item.expectedRevision > 0).length;
      preview.replaceChildren(
        hint('来源 ' + (source.namespaceId || '未指定') + ' · ' + source.items.length + ' 条，含 ' + overrides + ' 条覆盖操作。'),
        transferSummary(plan,'import',true));
      if (plan.bytes <= configImportLimit) {
        items = plan.parts[0].items;
        byId('submit').hidden = false;
      }
    } catch (error) {
      if (current()) preview.replaceChildren(hint(error instanceof SyntaxError ? 'JSON 格式不正确。' : error.message));
    }
  };
  dialog('导入配置',[el('strong','','目标命名空间 · ' + namespaceId),file,
    hint('每批最多 100 条。默认仅新建，覆盖时需在文件中填写目标的当前修订号。'),preview],
    '确认导入',async () => {
      if (!items) throw new Error('请先选择有效的配置文件。');
      const result = await api.importConfigs(namespaceId,items);
      return '已导入 ' + result.imported + ' 条配置';
    });
  byId('submit').hidden = true;
}
