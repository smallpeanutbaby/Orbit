'use strict';

// 配置正文只在查看时读取。即使新的请求更快完成，过期响应也不能替换另一个表单。
async function openConfig(item) {
  const pending = hint(tr('正在读取配置…'));
  dialog(tr('配置详情'),[pending]);
  try {
    const config = await api.config(item);
    if (modal.open && pending.isConnected) configDialog({...config,description:item.description || ''});
  } catch (error) {
    if (modal.open && pending.isConnected) { pending.textContent = tr('读取配置失败。'); showError(error); }
  }
}

// 灰度仅适用于已有配置。新建、删除和恢复可以申请审批，但必须一次全量发布。
function releaseFields(canary, remove = false) {
  if (!data.authEnabled) return hint(tr('提交后直接生效。启用认证后可以使用审批和灰度。'));
  const options = [[tr('全量审批'),'review']];
  if (!data.requireApproval) options.unshift([remove ? tr('直接删除') : tr('直接发布'),'direct']);
  if (canary) options.push([tr('灰度审批'),'canary']);
  const method = optionField(tr('发布方式'),'method',options,options[0][1]);
  // 提交人不能处理自己的申请，选择审批时说明由谁批准。
  const note = hint(tr('提交后不会立即生效，须由其他有审批权限的账号批准。'));
  const select = method.querySelector('select');
  const explain = () => { note.hidden = select.value === 'direct'; };
  if (!canary) {
    select.onchange = explain;
    explain();
    return el('div','release-fields',method,note);
  }
  const percent = field(tr('灰度比例（%）'),'percentage','10',{attrs:{type:'number',min:0,max:99}});
  const ips = field(tr('指定 IP 或网段'),'targetIps','',{attrs:{required:false,placeholder:'10.0.1.8, 10.0.3.0/24'}});
  const labels = field(tr('指定标签'),'targetLabels','',{attrs:{required:false,placeholder:'region=hz|sh, env=test'}});
  const priority = field(tr('优先级'),'priority','50',{attrs:{type:'number',min:1,max:100}});
  const scope = el('div','canary-scope',pair(ips,labels),priority,
    hint(tr('同一配置可以同时灰度多个版本，优先级数值大的先判断。只有一个灰度时保持默认即可。')),
    hint(tr('指定的客户端直接生效，比例再从其余客户端中选取。应用须设置 clientId 或标签才参与灰度。')));
  select.onchange = () => {
    explain();
    const off = select.value !== 'canary';
    percent.hidden = scope.hidden = off;
    for (const input of [percent,ips,labels,priority].map(item => item.querySelector('input'))) input.disabled = off;
  };
  select.onchange();
  return el('div','release-fields',pair(method,percent),scope,note);
}

// 列表只显示数量，详情列出全部指定的地址和标签。
function canarySummary({percentage,targets,priority}) {
  const parts = [];
  if (targets?.ips.length) parts.push(tr('{0} 个地址',targets.ips.length));
  if (targets && Object.keys(targets.labels).length) parts.push(tr('{0} 个标签',Object.keys(targets.labels).length));
  if (percentage) parts.push(percentage + '%');
  // 只有一个灰度时通常使用默认优先级，不必显示。
  return tr('灰度 ') + parts.join(' + ') + (priority === 50 ? '' : tr(' · 优先级 {0}',priority));
}

const statusNames = localized(() => ({pending:tr('待审批'),canary:tr('灰度中'),published:tr('已发布'),rejected:tr('已驳回'),cancelled:tr('已撤销')}));
const actionTitles = localized(() => ({approve:tr('批准申请'),reject:tr('驳回申请'),cancel:tr('撤销申请'),promote:tr('全量发布')}));

function releaseRow(item) {
  const summary = item.delete ? tr('删除') : item.percentage === 100 ? tr('全量') : canarySummary(item);
  return el('article','resource-row',
    el('div','resource-title',el('strong','',item.key),hint('#' + item.id + ' · ' + item.group + ' · ' + summary)),
    el('div','resource-info',el('span','status ' + item.status,statusNames()[item.status] || item.status),
      hint(item.author + ' · ' + time(item.createdAt))),
    button(tr('查看申请'),() => reviewDialog(item)));
}

async function reviewDialog(item) {
  const pending = hint(tr('正在比对正式版本…'));
  dialog(tr('发布申请'),[pending]);
  try {
    const [detail,current] = await Promise.all([api.release(item),api.config(item).catch(error => {
      if (error.status !== 404) throw error;
      return null;
    })]);
    if (!pending.isConnected || !modal.open) return;
    const stale = (current?.revision ?? 0) !== detail.expectedRevision;
    const nodes = [el('strong','',detail.key + ' · ' + statusNames()[detail.status]),
      hint([detail.namespaceId,detail.group,tr('基线 v') + detail.expectedRevision,tr('提交人 ') + detail.author,
        tr('审批人 ') + (detail.reviewer || tr('待定'))].join(' / '))];
    if (detail.delete) nodes.push(el('strong','danger',tr('此申请将删除当前配置。')));
    else nodes.push(field(tr('候选内容 · ') + detail.format + ' · ' + (detail.percentage === 100 ? tr('全量') : canarySummary(detail)),'content',
      detail.content,{tag:'textarea',css:'content',attrs:{readOnly:true}}));
    if (detail.targets) nodes.push(hint(tr('指定客户端 · ') + describeTargets(detail.targets)));
    if (current) nodes.push(hint(tr('当前正式版 v{0} 与候选版的差异',current.revision)),
      lineDiff(current.content, detail.content || ''));
    const choices = releaseActions(data,detail).filter(action => !stale || !['approve','promote'].includes(action));
    if (stale && ['pending','canary'].includes(detail.status)) nodes.push(hint(tr('正式版已经变化，请撤销或驳回此申请。')));
    if (choices.includes('promote')) nodes.push(hint(tr('全量发布后，此配置的其他灰度会自动结束。')));
    if (choices.length) nodes.push(optionField(tr('处理方式'),'decision',
      [[tr('选择处理方式'),''],...choices.map(a => [actionTitles()[a],a])],''));
    dialog(tr('发布申请 #') + detail.id,nodes,tr('确认处理'),choices.length ? async values => {
      await api.decide(detail,values.decision);
      return tr('已完成处理 · ') + actionTitles()[values.decision];
    } : null,{wide:true});
  } catch (error) {
    if (modal.open && pending.isConnected) { pending.textContent = tr('无法加载申请。'); showError(error); }
  }
}

function archiveRow(item) {
  return el('article','resource-row',
    el('div','resource-title',el('strong','',item.key),hint(item.group)),
    el('div','resource-info',el('span','tag',item.format),hint(time(item.modifiedAt))),
    readable(item) ? button(tr('查看历史'),() => historyDialog(item,true)) : hint(tr('仅元数据')));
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
  const bytes = value => value.toLocaleString(document.documentElement.lang) + tr(' 字节');
  const summary = el('div','clone-preview',
    hint(tr('导入请求 · ') + bytes(plan.bytes) + ' / ' + bytes(configImportLimit)));
  const split = plan.bytes > configImportLimit;
  if (importing && !split) return summary;
  if (split) summary.append(hint(tr('超过 1 MiB。请按顺序下载并逐份导入。每份单独提交，后续失败不会撤销已导入的文件。')));
  plan.parts.forEach(({items,bytes:size},index) => {
    const order = index + 1;
    const label = (split ? tr('第 {0} 份 · ', order) : '') + items.length + tr(' 条 · ') + bytes(size);
    const download = button(tr('下载 JSON'),() => downloadConfigFile(plan.namespaceId,items,
      split ? suffix + '-part-' + order : suffix),'');
    summary.append(el('div','between',hint(label),download));
    // 单条正文如果包含大量需转义字符，转成 JSON 后也可能超限。仍允许下载以留存数据。
    if (size > configImportLimit)
      summary.append(hint(tr('这一条单独提交也超过 1 MiB。请先缩小正文，此文件只能用于备份。')));
  });
  return summary;
}

function exportDialog(page = 1, pageSize = 100) {
  const namespaceId = ns.value;
  dialog(tr('导出配置'),[
    el('strong','',namespaceId),
    hint(tr('只导出有权读取的正式版本。文件包含明文配置，请妥善保管。')),
    pair(field(tr('页码'),'page',page,{attrs:{type:'number',min:1,max:1000000}}),
      field(tr('每页条数'),'pageSize',pageSize,{attrs:{type:'number',min:1,max:100}})),
    hint(tr('连续导出时请保持每页条数不变。预览会按 1 MiB 请求上限划分文件。'))
  ],tr('预览导出'),async values => {
    const number = Number(values.page), size = Number(values.pageSize);
    const result = await api.exportPage(namespaceId,number,size);
    if (!result.items.length) throw new Error(tr('此页没有可导出的配置。'));
    const plan = planConfigTransfer(namespaceId,result.items,tr);
    const pages = Math.ceil(result.total / size);
    const actions = el('div','actions',button(tr('修改分页'),() => exportDialog(number,size)));
    if (number < pages) actions.append(button(tr('下一页'),() => exportDialog(number + 1,size)));
    return () => dialog(tr('导出预览'),[
      el('strong','',tr('{0} · 第 {1} / {2} 页，共 {3} 条',namespaceId,number,pages,result.total)),
      hint(tr('大小按当前命名空间计算，导入时会按目标空间重新核对。')),
      transferSummary(plan,'page-' + number,false),actions
    ]);
  });
}

// 切换文件时使旧计划立即失效，避免在异步读取新文件期间提交上一份内容。
function importDialog() {
  const namespaceId = ns.value;
  const file = field(tr('选择 JSON 文件'),'bundle','',{attrs:{type:'file',accept:'.json,application/json'}});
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
    preview.append(hint(tr('正在核对配置与请求大小…')));
    const current = () => modal.open && input.isConnected && input.files[0] === selected;
    try {
      const source = JSON.parse(await selected.text());
      if (!current()) return;
      const plan = planConfigTransfer(namespaceId,source?.items,tr);
      const overrides = source.items.filter(item => item.expectedRevision > 0).length;
      preview.replaceChildren(
        hint(tr('来源 {0} · {1} 条，含 {2} 条覆盖操作。',source.namespaceId || tr('未指定'),source.items.length,overrides)),
        transferSummary(plan,'import',true));
      if (plan.bytes <= configImportLimit) {
        items = plan.parts[0].items;
        byId('submit').hidden = false;
      }
    } catch (error) {
      if (current()) preview.replaceChildren(hint(error instanceof SyntaxError ? tr('JSON 格式不正确。') : error.message));
    }
  };
  dialog(tr('导入配置'),[el('strong','',tr('目标命名空间 · ') + namespaceId),file,
    hint(tr('每批最多 100 条。默认仅新建，覆盖时需在文件中填写目标的当前修订号。')),preview],
    tr('确认导入'),async () => {
      if (!items) throw new Error(tr('请先选择有效的配置文件。'));
      const result = await api.importConfigs(namespaceId,items);
      return tr('已导入 {0} 条配置',result.imported);
    });
  byId('submit').hidden = true;
}
