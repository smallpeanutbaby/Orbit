'use strict';

// 空规则代表部署角色。动态账号只匹配当前空间的授权，多条规则取并集。
// 未指定分组或名称时用于判断是否展示资源入口，实际提交仍须按目标精确匹配。
function hasAccess(profile, resource, access, target = {}) {
  if (!profile) return false;
  if (!profile.grants?.length)
    return access !== 'write' || profile.role === 'admin' || profile.role === 'writer';
  const levels = {metadata: 1, read: 2, approve: 2, write: 3};
  const name = resource === 'service' ? target.service ?? target.name : target.key;
  return profile.grants.some(rule =>
    rule.namespaceId === (target.namespaceId ?? profile.namespaceId) &&
    rule.resource === resource && levels[rule.access] >= levels[access] &&
    (!target.group || rule.group === '*' || rule.group === target.group) &&
    (!name || rule.name === '*' || rule.name === name));
}

// 审批权限与写入权限相互独立，可以同时授予。部署账号中只有 admin 能审批。
function mayApprove(profile, target) {
  if (!profile.grants?.length) return profile.role === 'admin';
  return profile.grants.some(rule => rule.access === 'approve' && rule.namespaceId === target.namespaceId &&
    (rule.group === '*' || rule.group === target.group) && (rule.name === '*' || rule.name === target.key));
}

// 后端独立校验所有请求。这些约束只控制导航可见性和客户端交互提示。
function pageVisible(profile, page) {
  if (!profile) return false;
  switch (page) {
    case 'accounts': return profile.authEnabled === true && profile.role === 'admin';
    case 'subscriptions':
    case 'nodes':
    case 'events': return profile.role === 'admin';
    case 'services': return hasAccess(profile, 'service', 'read');
    case 'configs': return hasAccess(profile, 'config', 'metadata');
    case 'releases':
    case 'archive': return hasAccess(profile, 'config', 'read');
    default: return true;
  }
}

// 可见操作与申请状态共同决定按钮。提交者不能批准自己的申请。
function releaseActions(profile, release) {
  const actions = [];
  const pending = release.status === 'pending', canary = release.status === 'canary';
  const approver = mayApprove(profile, release);
  if (approver && profile.username !== release.author) {
    if (pending) actions.push('approve', 'reject');
    if (canary) actions.push('promote');
  }
  if ((pending || canary) && (approver || hasAccess(profile, 'config', 'write', release)) &&
      (profile.username === release.author || profile.username === release.reviewer))
    actions.push('cancel');
  return actions;
}

// 克隆需要源正文读权限。目标空间单独检查写权限，避免误用源空间的角色。
function cloneTargets(profile, source, ids) {
  if (!hasAccess(profile,'config','read',source)) return [];
  const allowed = ids.filter(namespaceId => hasAccess(profile,'config','write',{namespaceId}));
  // 有其他可写空间时优先跨环境克隆。仅有当前空间时仍可复制到新的分组或键。
  return allowed.filter(id => id !== source.namespaceId).concat(allowed.filter(id => id === source.namespaceId));
}

// 把表单中的灰度范围转换为请求字段。标签写作 region=hz|sh, env=test，同名标签可以有多个值。
function canaryScope({percentage,priority,targetIps = '',targetLabels = ''}, tr = text => text) {
  const list = (text,separator) => text.split(separator).map(item => item.trim()).filter(Boolean);
  const ips = list(targetIps,/[,，\s]/), labels = {};
  for (const item of list(targetLabels,/[,，]/)) {
    const [name,...rest] = item.split('=');
    const values = list(rest.join('='),'|');
    if (!name.trim() || !values.length) throw new Error(tr('标签写法为 名称=值，多个值用竖线分隔。'));
    labels[name.trim()] = [...labels[name.trim()] || [],...values];
  }
  const share = Number(percentage || 0), targeted = ips.length + Object.keys(labels).length > 0;
  if (!share && !targeted) throw new Error(tr('请填写灰度比例，或指定 IP、标签。'));
  return {percentage:share,targets:targeted ? {ips,labels} : undefined,priority:priority ? Number(priority) : undefined};
}

function describeTargets({ips,labels}) {
  return [...ips,...Object.entries(labels).map(([name,values]) => name + '=' + values.join('|'))].join('  ');
}

if (typeof module !== 'undefined' && module.exports)
  module.exports = {hasAccess, pageVisible, releaseActions, mayApprove, cloneTargets, canaryScope, describeTargets};
