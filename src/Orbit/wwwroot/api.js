'use strict';

// Orbit 控制台只在此处定义 HTTP 资源和传输规则。调用方传入当前集群与会话过期处理，
// 模块不读取页面元素。请求函数也可由测试注入，以检查发出的请求。
function createOrbitApi({ getCluster, onUnauthorized, tr = value => value, problemText = value => value, send = globalThis.fetch.bind(globalThis) }) {
  const root = '/api/v1';

  // 读取、删除通过查询参数定位资源。其他写入使用 JSON，保留数字、布尔值和元数据对象。
  async function request(method, path, fields = {}, options = {}) {
    const body = method !== 'GET' && method !== 'DELETE' && !options.queryOnly;
    const values = Object.entries(fields).filter(([,value]) => value !== undefined && value !== null);
    const query = body ? '' : new URLSearchParams(values).toString();
    const headers = {Accept:'application/json, application/problem+json', 'X-Orbit':'console'};
    const clusterId = getCluster();
    if (clusterId) headers['X-Orbit-Cluster'] = clusterId;
    if (body) headers['Content-Type'] = 'application/json';
    const response = await send(root + path + (query ? '?' + query : ''), {
      method, headers, credentials:'same-origin', cache:'no-store',
      body: body ? JSON.stringify(fields) : undefined,
      signal: AbortSignal.timeout(15000)
    });

    // 登录请求自身的 401 由登录表单提示，已登录用户的 401 才切回登录页。
    if (!response.ok) {
      if (response.status === 401 && path !== '/session') onUnauthorized();
      const problem = await response.json().catch(() => null);
      const fallback = response.status === 429 ? tr('请求过于频繁，请稍后再试。') : tr('请求失败 · HTTP ') + response.status;
      const error = new Error(problemText(problem?.detail || problem?.title, response.status) || fallback);
      error.status = response.status;
      throw error;
    }
    // 删除和命名空间保存返回空响应。其他成功请求返回 JSON，包括新建实例的 201。
    if (response.status === 204) return;
    const result = await response.json();
    if (options.exportPage) return {...result, total:Number(response.headers.get('X-Orbit-Total'))};
    return result;
  }

  // 仅发送定位实例所需的字段。读取快照中的设置标记供编辑和注销共同校验，
  // 避免把最近心跳等服务端维护的状态作为可写属性提交。
  function instanceTarget(instance) {
    const {namespaceId, group, service, zone, ip, port, stateTag} = instance;
    const key = {namespaceId, group, service, zone, ip, port};
    if (stateTag) key.expectedState = stateTag;
    return key;
  }

  // 历史、发布和删除共用同一配置键。查询参数中不包含配置正文。
  function configTarget(config) {
    const {namespaceId, group, key} = config;
    return {namespaceId, group, key};
  }

  return Object.freeze({
    // 登录态、当前范围的快照及管理范围。
    login: ({username,password}) => request('POST', '/session', {username,password}),
    logout: () => request('DELETE', '/session'),
    identity: () => request('GET', '/identity'),
    consensus: () => request('GET', '/consensus'),
    alerts: () => request('GET', '/alerts'),
    audit: (namespaceId,before) => request('GET', '/audit', {namespaceId,before,pageSize:50}),
    drain: (nodeId,draining) => request('POST', '/nodes/drain', {nodeId,draining}),
    balance: () => request('POST', '/nodes/balance'),
    runtime: () => request('GET', '/runtime-settings'),
    saveRuntime: settings => request('PUT', '/runtime-settings', settings),
    resetRuntime: nodeId => request('DELETE', '/runtime-settings', {nodeId:nodeId || undefined}),
    retire: nodeId => request('DELETE', '/nodes', {nodeId}),
    overview: (namespaceId,compact = false) => request('GET', '/overview', {namespaceId,compact:compact || undefined}),
    clusters: () => request('GET', '/clusters'),
    saveNamespace: (namespaceId,description) => request('PUT', '/namespaces', {namespaceId,description}),
    deleteNamespace: namespaceId => request('DELETE', '/namespaces', {namespaceId}),

    // 应用编码在命名空间内唯一。写入与删除只提交文档字段和条件版本。
    applications: namespaceId => request('GET', '/applications', {namespaceId}),
    application: (namespaceId,code) => request('GET', '/applications/' + encodeURIComponent(code), {namespaceId}),
    saveApplication: ({namespaceId,code,name,owner,team,version,description,services,configs,dependsOn,accounts,stateTag}) =>
      request('PUT', '/applications', {namespaceId,code,name,owner,team,version,description,services,configs,
        dependsOn,accounts,expectedState:stateTag}),
    deleteApplication: ({namespaceId,code,stateTag}) => request('DELETE', '/applications/' + encodeURIComponent(code),
      {namespaceId,expectedState:stateTag}),
    subscriptions: (namespaceId,page,{kind,group,name,appId}) => request('GET', '/subscriptions', {
      namespaceId,page,pageSize:50,kind:kind || undefined,group:group || undefined,
      name:name || undefined,appId:appId || undefined
    }),

    // 账号变更以读取时的版本为条件。密码仅在创建账号和更换密码时返回一次。
    accounts: () => request('GET', '/accounts'),
    createAccount: ({username,kind,grants,roles}) => request('POST', '/accounts', {username,kind,grants,roles}),
    roles: () => request('GET', '/roles'),
    createRole: ({name,description,grants}) => request('POST', '/roles', {name,description,grants}),
    updateRole: ({name,version},description,grants) =>
      request('PUT', '/roles/' + encodeURIComponent(name), {version,description,grants}),
    deleteRole: ({name,version}) => request('DELETE', '/roles/' + encodeURIComponent(name), {version}),
    updateAccount: ({username,version},enabled,grants,roles) =>
      request('PUT', '/accounts/' + encodeURIComponent(username), {enabled,grants,roles,version}),
    rotate: ({username,version}) => request('POST', '/accounts/' + encodeURIComponent(username) + '/rotate', {version}),
    revoke: ({username,version}) => request('POST', '/accounts/' + encodeURIComponent(username) + '/revoke', {version}),

    // 注册仅创建新实例。局部更新保留未指定的属性，注销携带同一份设置标记。
    registerInstance: instance => request('POST', '/instances', instance),
    updateInstance: (instance,patch) => request('PATCH', '/instances', {...patch,...instanceTarget(instance)}),
    deleteInstance: instance => request('DELETE', '/instances', instanceTarget(instance)),
    batchInstances: (action,items) => request('POST', '/instances/batch', {action,items}),
    saveService: settings => request('PUT', '/services/settings', settings),
    resetService: target => request('DELETE', '/services/settings', target),

    // 概览仅含元数据，进入编辑、历史和审批时才请求正文。
    config: c => request('GET', '/configs', configTarget(c)),
    // 正文按原文查找，保留首尾空格。
    catalog: (namespaceId,page,pageSize,{group,key,content} = {}) => request('GET','/configs/list',
      {namespaceId,page,pageSize,group:group?.trim() || undefined,key:key?.trim() || undefined,
        content:content?.trim() ? content : undefined}),
    quota: namespaceId => request('GET','/configs/quota',{namespaceId}),
    saveQuota: (namespaceId,maxKeys,maxBytes) => request('PUT','/configs/quota',{namespaceId,maxKeys,maxBytes}),
    cloneConfig: (source,target,expectedRevision = 0) => request('POST','/configs/clone',{
      ...configTarget(source),sourceRevision:source.revision,targetNamespaceId:target.namespaceId,
      targetGroup:target.group,targetKey:target.key,expectedRevision
    }),
    archive: (namespaceId,page) => request('GET', '/configs/list', {namespaceId,deleted:true,page,pageSize:50}),
    restore: (c,revision,expectedRevision) => request('POST', '/configs/restore',
      {...configTarget(c),revision,expectedRevision}),
    exportPage: (namespaceId,page,pageSize = 100) => request('GET', '/configs/export',
      {namespaceId,page,pageSize}, {exportPage:true}),
    importConfigs: (namespaceId,items) => request('POST', '/configs/import', {namespaceId,items}),
    propose: (c,expectedRevision,{percentage,targets,priority} = {percentage:100},remove = false) => request('POST', '/configs/releases', {
      ...configTarget(c),format:c.format,content:remove ? undefined : c.content,expectedRevision,percentage,targets,priority,delete:remove
    }),
    releases: (namespaceId,before) => request('GET', '/configs/releases', {namespaceId,before}),
    release: ({id,namespaceId}) => request('GET', '/configs/releases/' + id, {namespaceId}),
    decide: ({id,namespaceId},action) =>
      request('POST', '/configs/releases/' + id + '/' + action, {namespaceId}, {queryOnly:true}),
    publishConfig: (config,expectedRevision) => request('PUT', '/configs', {
      ...configTarget(config), format:config.format, content:config.content, expectedRevision, description:config.description
    }),
    describeConfig: (config,description) => request('PUT', '/configs/description', {...configTarget(config),description}),
    deleteConfigs: (namespaceId,items) => request('POST', '/configs/delete',
      {namespaceId,items:items.map(({group,key,revision}) => ({group,key,expectedRevision:revision}))}),
    deleteConfig: config => request('DELETE', '/configs', {
      ...configTarget(config), expectedRevision:config.revision
    }),
    configHistory: async config => (await request('GET', '/configs/history', configTarget(config))).items
  });
}

// 命令行测试直接使用同一份请求实现，不需要启动浏览器或前端构建工具。
if (typeof module !== 'undefined' && module.exports) module.exports = {createOrbitApi};
