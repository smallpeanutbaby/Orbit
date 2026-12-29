'use strict';

// Orbit 控制台只在此处定义 HTTP 资源和传输规则。调用方传入当前集群与会话过期处理，
// 模块不读取页面元素。请求函数也可由测试注入，以检查发出的请求。
function createOrbitApi({ getCluster, onUnauthorized, send = globalThis.fetch.bind(globalThis) }) {
  const root = '/api/v1';

  // 读取、删除通过查询参数定位资源。其他写入使用 JSON，保留数字、布尔值和元数据对象。
  async function request(method, path, fields = {}) {
    const body = method !== 'GET' && method !== 'DELETE';
    const query = body ? '' : new URLSearchParams(fields).toString();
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
      const fallback = response.status === 429 ? '请求过于频繁，请稍后再试。' : '请求失败 · HTTP ' + response.status;
      const error = new Error(problem?.detail || problem?.title || fallback);
      error.status = response.status;
      throw error;
    }
    // 删除和命名空间保存返回空响应。其他成功请求返回 JSON，包括新建实例的 201。
    if (response.status === 204) return;
    return response.json();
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
    overview: namespaceId => request('GET', '/overview', {namespaceId}),
    clusters: () => request('GET', '/clusters'),
    saveNamespace: (namespaceId,description) => request('PUT', '/namespaces', {namespaceId,description}),
    deleteNamespace: namespaceId => request('DELETE', '/namespaces', {namespaceId}),

    // 注册仅创建新实例。局部更新保留未指定的属性，注销携带同一份设置标记。
    registerInstance: instance => request('POST', '/instances', instance),
    updateInstance: (instance,patch) => request('PATCH', '/instances', {...patch,...instanceTarget(instance)}),
    deleteInstance: instance => request('DELETE', '/instances', instanceTarget(instance)),

    // 恢复历史也使用发布操作。版本检查针对当前配置，不能使用待恢复的历史版本号。
    publishConfig: (config,expectedRevision) => request('PUT', '/configs', {
      ...configTarget(config), format:config.format, content:config.content, expectedRevision
    }),
    deleteConfig: config => request('DELETE', '/configs', {
      ...configTarget(config), expectedRevision:config.revision
    }),
    configHistory: async config => (await request('GET', '/configs/history', configTarget(config))).items
  });
}

// 命令行测试直接使用同一份请求实现，不需要启动浏览器或前端构建工具。
if (typeof module !== 'undefined' && module.exports) module.exports = {createOrbitApi};
