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

// 一次只导出一页，输出结构可以直接导入空空间。文件含可读正文，不在浏览器存储中留副本。
function exportDialog() {
  dialog('导出配置',[
    el('strong','',ns.value),
    hint('每页最多 100 条，仅导出有权读取正文的配置。文件含明文配置，请妥善保管。'),
    field('导出页码','page','1',{attrs:{type:'number',min:1,max:1000000}})
  ],'下载 JSON',async values => {
    const result = await api.exportPage(ns.value,Number(values.page));
    if (!result.items.length) throw new Error('此页没有可导出的配置。');
    const payload = JSON.stringify({namespaceId:result.namespaceId,items:result.items}, null, 2);
    const url = URL.createObjectURL(new Blob([payload],{type:'application/json'}));
    const a = el('a');
    a.href = url;
    a.download = 'orbit-' + ns.value + '-' + values.page + '.json';
    a.click();
    setTimeout(() => URL.revokeObjectURL(url),30000);
    return '已导出 ' + result.items.length + ' 条，共 ' + result.total + ' 条';
  });
}

// 选择文件时显示来源和目标。只提交允许的字段，缺少版本时默认仅创建，避免意外覆盖。
function importDialog() {
  const file = field('选择 JSON 文件','bundle','',{attrs:{type:'file',accept:'.json,application/json'}});
  const input = file.querySelector('input');
  const summary = hint('每批最多 100 条。默认仅新建，覆盖已有配置需在文件中指定对应的正修订号。');
  let items;
  input.onchange = async () => {
    const selected = input.files[0];
    items = undefined;
    if (!selected) return;
    try {
      const document = JSON.parse(await selected.text());
      if (input.files[0] !== selected) return;
      if (!Array.isArray(document.items) || document.items.length < 1 || document.items.length > 100)
        throw new Error('条目数必须在 1 到 100 之间。');
      const parsed = document.items.map(({group,key,format,content,expectedRevision = 0}) => {
        if (![group,key,format,content].every(v => typeof v === 'string') ||
            !Number.isSafeInteger(expectedRevision) || expectedRevision < 0)
          throw new Error('请检查配置键、分组、格式、正文和修订号。');
        return {group,key,format,content,expectedRevision};
      });
      items = parsed;
      summary.textContent = '来源 ' + (document.namespaceId || '未指定') + ' · 共 ' + items.length +
        ' 条，含 ' + items.filter(item => item.expectedRevision > 0).length + ' 条覆盖操作。';
    } catch (error) {
      summary.textContent = error instanceof SyntaxError ? 'JSON 格式不正确。' : error.message;
    }
  };
  dialog('导入配置',[el('strong','','目标命名空间 · ' + ns.value),file,summary],'确认导入',async () => {
    if (!items) throw new Error('请先选择有效的配置文件。');
    const result = await api.importConfigs(ns.value,items);
    return '已导入 ' + result.imported + ' 条配置';
  });
}
