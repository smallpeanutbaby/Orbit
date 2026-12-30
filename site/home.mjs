// 官网首页。zh 和 en 的键保持一致，界面示例沿用控制台截图中的演示数据。
// 中文标题用 <wbr> 标出可以换行的位置，避免从词中间断开。
const copy = {
  zh: {
    title: 'Orbit · .NET 服务发现与配置发布平台',
    description: 'Orbit 把 .NET 应用的负责人、服务实例、配置和发布记录放在一个控制台里，支持审批、灰度与回滚。',
    headline: '面向 .NET 的<wbr>服务发现与<wbr>配置发布平台',
    lead: '应用的负责人、服务实例、配置和发布记录都在一个控制台里。实例异常时，可以从上游调用方一路查到最近一次配置变更。',
    start: '快速入门',
    code: '查看接入代码',
    stack: '服务端 {version} · ASP.NET Core 10 · SQLite / PostgreSQL / MySQL / SQL\u00a0Server',
    art: '行星周围的轨道上有五个服务，其中 order-service 有一个实例异常',
    ready: '可用',
    shot: '运行概览，按服务和可用区显示可用实例数、服务端节点和近期操作',
    trace: 'order-service 少了一个<wbr>可用实例，怎么查',
    demo: '以下界面使用演示数据。',
    steps: [
      ['谁在调用它', '应用中心记录每个应用的负责人、团队和上下游依赖。打开订单中心，就能看到会员中心、商家工作台和在线商城可能受影响。'],
      ['哪个可用区出了问题', '运行概览按服务和可用区汇总实例。order-service 在 cn-east-b 的实例没有通过健康检查，另外两个可用区正常。'],
      ['最近改过什么', '每次发布都留下修订号、提交人、审批人和差异。cn-east-b 的实例命中了 10% 灰度，连接池上限变成了 2。撤销灰度后，它会读回原来的 20。'],
    ],
    callers: ['会员中心', '商家工作台', '在线商城'],
    current: ['订单中心', '负责人 陈嘉 · 交易平台'],
    dependencies: ['支付网关', '仓储中心', '消息中心'],
    graph: ['上游应用', '当前应用', '下游依赖'],
    service: '服务',
    release: ['灰度中', '基线 v5 · 提交人 lin.chen · 审批人 admin · 灰度 10%', '删除', '新增'],
    canary: '灰度时，哪些客户端<wbr>先拿到新配置',
    canaryText: '分桶由配置键和客户端标识算出，同一个标识在任何节点上结果都一样。下面的 60 个客户端使用与服务端相同的算法，拖动比例看看谁会命中。',
    percentage: '灰度比例',
    hits: ['60 个客户端中有 ', ' 个读到新值 ', '，其余仍读到 ', '。'],
    canaryNote: '客户端较少时，实际比例会和设定值有偏差。没有标识的请求始终读稳定版。',
    flow: [
      ['提交', '带上当前修订号。基线已经过期时提交会被拒绝，不会覆盖别人的改动。'],
      ['批准', '启用审批后，由另一个人核对差异再批准。'],
      ['灰度', '命中的客户端读到候选版，其余客户端继续读稳定版。'],
      ['全量或撤销', '全量后写入历史，之后可以回滚。撤销后所有客户端回到原修订。'],
    ],
    integrate: '在现有 .NET 应用里<wbr>接入',
    calls: [
      ['AddConfig', '配置合并到 IConfiguration。发布新版本后，IOptionsMonitor 自动取得新值，应用无需重启。'],
      ['AddRegistration', '应用开始监听后注册实例，正常退出时先注销。异常退出的实例由服务端按租约回收。'],
      ['AddOrbitDiscovery', 'HttpClient 直接用服务名调用，按权重选择实例。连接无法建立时换一个重试，最多尝试三个。'],
    ],
    choices: [
      ['ASP.NET Core 或 Worker 应用', 'Orbit.Extensions', 'hosting'],
      ['只需要 SDK，不引入第三方依赖', 'Orbit.Client', 'client'],
      ['YARP 网关', 'Orbit.Yarp', 'gateways'],
      ['Ocelot 网关', 'Orbit.Ocelot', 'gateways'],
      ['其他语言', 'HTTP API', 'api'],
    ],
    choiceHead: ['你的项目', '使用'],
    deploy: '单机用 SQLite，<wbr>多台主机再换<wbr>共享数据库',
    modes: [
      ['单机', '一个进程加一个本地数据库文件，控制台随服务端启动。', 'settings', '服务端参数'],
      ['多节点', '节点共享 PostgreSQL、MySQL 或 SQL Server。需要第三方确认写入身份时，可以加一组 etcd。', 'consensus', '写入共识'],
      ['异地备库', '加密快照定时同步到独立的数据库。同步是异步的，提升备库前要隔离旧主并核对复制进度。', 'recovery', '备份与切主'],
    ],
    boxes: { app: '业务应用', node: 'Orbit', a: 'Orbit A', b: 'Orbit B', sqlite: 'SQLite', shared: '共享数据库', primary: '主库', standby: '备库', etcd: 'etcd（可选）', snapshot: '加密快照' },
    limits: '能力与限制',
    limitHead: ['模块', '可以做什么', '需要注意'],
    rows: [
      ['applications', '应用中心', '负责人、团队、版本、上下游、关联服务与配置', '拓扑只展示已声明的直接依赖'],
      ['api', '服务发现', '临时租约、持久实例、主动探活、权重与可用区筛选', '服务由实例汇总得出，不能预建空服务'],
      ['releases', '配置发布', '修订号并发控制、差异对比、审批、灰度、回滚与恢复', '灰度按客户端标识分桶，每个键同时只有一个候选'],
      ['streams', '订阅与监听', '服务和配置 SSE、配置长轮询、活跃订阅目录', '重连后恢复当前状态，不保证逐条回放事件'],
      ['capacity', '配置迁移', '跨空间克隆、配额、批量导入与导出', '大文件可以拆分，每份独立提交'],
      ['identity', '访问控制', '个人及服务账号、凭据轮换、按资源授权和审计', '授权直接关联账号，没有可复用的角色'],
    ],
  },
  en: {
    title: 'Orbit · Service discovery and configuration releases for .NET',
    description: 'Orbit keeps application owners, service instances, configuration and release history for .NET apps in one console, with approvals, canaries and rollback.',
    headline: 'Service discovery and configuration releases for .NET',
    lead: 'Application owners, service instances, configuration and release history share one console. When an instance fails, you can go from its callers to the last configuration change.',
    start: 'Quick start',
    code: 'See the code',
    stack: 'Server {version} · ASP.NET Core 10 · SQLite / PostgreSQL / MySQL / SQL\u00a0Server',
    art: 'Five services orbit a planet. One instance of order-service is failing',
    ready: 'available',
    shot: 'Dashboard with available instances by service and zone, server nodes and recent activity',
    trace: 'order-service has lost an instance. Where do you look?',
    demo: 'These views use demo data.',
    steps: [
      ['Who calls it', 'Applications records the owner, team and dependencies of each app. Open Orders and you can see that Customers, Merchant portal and Storefront may be affected.'],
      ['Which zone is failing', 'The dashboard groups instances by service and zone. The order-service instance in cn-east-b is failing its health check. The other two zones are fine.'],
      ['What changed last', 'Every release keeps its revision, author, reviewer and diff. The cn-east-b instance fell into a 10% canary that cut its connection pool to 2. Cancel the canary and it reads the original 20 again.'],
    ],
    callers: ['Customers', 'Merchant portal', 'Storefront'],
    current: ['Orders', 'Owner Jia Chen · Commerce'],
    dependencies: ['Payment gateway', 'Warehouse', 'Notifications'],
    graph: ['Callers', 'This application', 'Dependencies'],
    service: 'Service',
    release: ['Canary', 'Baseline v5 · Author lin.chen · Reviewer admin · 10% of clients', 'Removed', 'Added'],
    canary: 'Which clients get the new configuration first',
    canaryText: 'The configuration key and client ID determine the bucket, so a client gets the same result from every node. These 60 clients use the same algorithm as the server. Drag the percentage to see who is included.',
    percentage: 'Canary percentage',
    hits: ['', ' of 60 clients read the new ', '. The rest still read ', '.'],
    canaryNote: 'With few clients, the actual share can differ from the percentage you set. Requests without a client ID always read the stable version.',
    flow: [
      ['Submit', 'Include the current revision. If the baseline is out of date, the change is rejected and nobody’s work is overwritten.'],
      ['Approve', 'With approvals enabled, a second person reviews the diff and approves it.'],
      ['Canary', 'Included clients read the candidate. Everyone else stays on the stable version.'],
      ['Promote or cancel', 'Promoting adds the release to history, so you can roll back later. Canceling returns every client to the original revision.'],
    ],
    integrate: 'Add Orbit to an existing .NET app',
    calls: [
      ['AddConfig', 'Merges configuration into IConfiguration. IOptionsMonitor picks up each new release without a restart.'],
      ['AddRegistration', 'Registers the instance once the app is listening and deregisters it on a normal exit. After a crash, the server removes it when its lease expires.'],
      ['AddOrbitDiscovery', 'Lets HttpClient call a service by name and picks instances by weight. If a connection cannot be established, it tries another, up to three in total.'],
    ],
    choices: [
      ['ASP.NET Core or Worker app', 'Orbit.Extensions', 'hosting'],
      ['SDK only, no third-party dependencies', 'Orbit.Client', 'client'],
      ['YARP gateway', 'Orbit.Yarp', 'gateways'],
      ['Ocelot gateway', 'Orbit.Ocelot', 'gateways'],
      ['Another language', 'HTTP API', 'api'],
    ],
    choiceHead: ['Your project', 'Use'],
    deploy: 'Start with SQLite, then share a database across hosts',
    modes: [
      ['Single host', 'One process and one local database file. The console starts with the server.', 'settings', 'Server settings'],
      ['Multiple nodes', 'Nodes share PostgreSQL, MySQL or SQL Server. Add an etcd group if a third party must verify the active writer.', 'consensus', 'Write consensus'],
      ['Remote standby', 'Encrypted snapshots are copied to a separate database on a schedule. Copies are asynchronous, so isolate the old primary and check replication progress before you promote the standby.', 'recovery', 'Backups and failover'],
    ],
    boxes: { app: 'Your apps', node: 'Orbit', a: 'Orbit A', b: 'Orbit B', sqlite: 'SQLite', shared: 'Shared database', primary: 'Primary', standby: 'Standby', etcd: 'etcd (optional)', snapshot: 'Encrypted snapshots' },
    limits: 'Features and limits',
    limitHead: ['Area', 'What you can do', 'Limits'],
    rows: [
      ['applications', 'Applications', 'Track owners, teams, versions, dependencies, services and configuration', 'The graph shows only the direct dependencies you declare'],
      ['api', 'Service discovery', 'Register ephemeral or persistent instances, run health checks, set weights and filter by zone', 'Services are derived from instances, so you cannot create an empty one'],
      ['releases', 'Configuration releases', 'Check revisions, review diffs, approve canaries, roll back and restore', 'Canaries are assigned by client ID, with one active candidate per key'],
      ['streams', 'Subscriptions', 'Stream services and configuration over SSE, long-poll configuration and list active subscriptions', 'Reconnecting restores the current state and may skip events in between'],
      ['capacity', 'Configuration transfers', 'Clone across namespaces, set quotas, and import or export in bulk', 'Large imports can be split into files, and each file commits on its own'],
      ['identity', 'Access control', 'Manage user and service accounts, rotate credentials, grant access by resource and audit changes', 'Grants apply directly to accounts. There are no reusable roles'],
    ],
  },
};

const program = `using Orbit.Extensions;

var builder = WebApplication.CreateBuilder(args);

builder.AddOrbit()
    .AddConfig("orders.json", section: "Orders")
    .AddRegistration("orders", port: 8080);

builder.Services.Configure<OrderSettings>(
    builder.Configuration.GetSection("Orders"));

builder.Services.AddHttpClient("inventory")
    .AddOrbitDiscovery("inventory");`;

const satellites = [
  ['order-service', 2, 3, 'down', 470, 86, 'start'],
  ['stock-service', 2, 3, 'pause', 48, 206, 'start'],
  ['checkout-api', 3, 3, 'on', 548, 262, 'end'],
  ['payment-gateway', 3, 3, 'on', 150, 474, 'start'],
  ['user-center', 2, 2, 'on', 486, 452, 'start'],
];

function planet(t) {
  return `<svg class="planet" viewBox="0 0 680 580" role="img" aria-label="${t.art}">
  <defs>
    <radialGradient id="halo"><stop stop-color="#3f8cff" stop-opacity=".75"/><stop offset=".55" stop-color="#3f7dff" stop-opacity=".3"/><stop offset="1" stop-color="#3f7dff" stop-opacity="0"/></radialGradient>
    <radialGradient id="ball" cx=".74" cy=".84" r=".95"><stop stop-color="#06174c"/><stop offset=".46" stop-color="#0d267c"/><stop offset=".72" stop-color="#174ed1"/><stop offset=".88" stop-color="#368aff"/><stop offset=".97" stop-color="#7beeff"/><stop offset="1" stop-color="#e4fffe"/></radialGradient>
    <linearGradient id="arc"><stop stop-color="#7fb4ff" stop-opacity=".1"/><stop offset=".55" stop-color="#b4e5ff"/><stop offset=".82" stop-color="#66deff"/><stop offset="1" stop-color="#cbdcff" stop-opacity=".25"/></linearGradient>
    <clipPath id="disk"><circle r="142"/></clipPath>
  </defs>
  <g transform="translate(330 300) rotate(-20)" fill="none">
    <circle r="300" fill="url(#halo)"/>
    <g stroke="url(#arc)"><ellipse rx="420" ry="236" opacity=".45"/><ellipse rx="336" ry="176" stroke-dasharray="3 7" opacity=".7"/><ellipse rx="244" ry="92" stroke-width="1.6"/></g>
    <circle r="142" fill="url(#ball)"/>
    <g clip-path="url(#disk)" stroke="#91cdff" opacity=".25"><ellipse rx="82" ry="142"/><ellipse rx="124" ry="142"/><path d="M0-142V142M-142 0Q0 108 142 0M-124 70Q0 154 124 70M-124-70Q0 24 124-70M-82-116Q0-72 82-116"/></g>
    <g stroke="url(#arc)"><path d="M-244 0a244 92 0 0 0 488 0" stroke-width="9" opacity=".18"/><path d="M-244 0a244 92 0 0 0 488 0" stroke-width="3"/></g>
  </g>
  ${satellites.map(([name, ready, total, state, x, y, anchor]) => `<g class="satellite ${state}" transform="translate(${x} ${y})">
    <circle class="ring" r="19"/><circle class="dot" r="10"/>
    <text x="${anchor === 'end' ? 0 : 30}" y="${anchor === 'end' ? 44 : -2}" ${anchor === 'end' ? 'text-anchor="middle"' : ''}>${name}<tspan x="${anchor === 'end' ? 0 : 30}" dy="23">${ready} / ${total} ${t.ready}</tspan></text></g>`).join('')}
</svg>`;
}

const zones = [
  ['order-service', ['on', 'down', 'on']],
  ['stock-service', ['on', 'on', 'pause']],
  ['checkout-api', ['on', 'on', 'on']],
  ['payment-gateway', ['on', 'on', 'on']],
];

// 服务名和可用区名含连字符，窄屏上不从中间断开。
const names = value => value.replace(/order-service|cn-east-b/g, '<span class="name">$&</span>');

export function home(lang, { base, version, size, highlight, bucket }) {
  const t = copy[lang];
  const suffix = lang === 'en' ? '.en' : '';
  const doc = name => `docs/${name}.html`;
  const clients = Array.from({ length: 60 }, (_, i) => bucket(`shop-${String(i + 1).padStart(2, '0')}`));
  const initial = 20;
  const hits = clients.filter(value => value < initial).length;
  const box = (key, kind = '') => `<span class="box ${kind}">${t.boxes[key]}</span>`;
  const diagrams = [
    `${box('app')}<i></i>${box('node', 'node')}<i></i>${box('sqlite', 'data')}`,
    `${box('app')}<i class="split"></i><span class="pair">${box('a', 'node')}${box('b', 'node')}</span><i class="mesh"></i><span class="pair">${box('shared', 'data')}${box('etcd', 'optional')}</span>`,
    `${box('node', 'node')}<i></i>${box('primary', 'data')}<i class="dashed"><small>${t.boxes.snapshot}</small></i>${box('standby', 'data')}`,
  ];
  const figures = [
    `<div class="graph"><div><b>${t.graph[0]}</b>${t.callers.map(name => `<span>${name}</span>`).join('')}</div>
      <svg viewBox="0 0 60 150" preserveAspectRatio="none" aria-hidden="true"><path d="M0 25C34 25 26 75 60 75M0 75H60M0 125C34 125 26 75 60 75"/></svg>
      <div class="current"><b>${t.graph[1]}</b><span><strong>${t.current[0]}</strong><small>${t.current[1]}</small></span></div>
      <svg viewBox="0 0 60 150" preserveAspectRatio="none" aria-hidden="true"><path d="M60 25C26 25 34 75 0 75M60 75H0M60 125C26 125 34 75 0 75"/></svg>
      <div><b>${t.graph[2]}</b>${t.dependencies.map(name => `<span>${name}</span>`).join('')}</div></div>`,
    `<table class="zones"><thead><tr><th>${t.service}</th><th>cn-east-a</th><th>cn-east-b</th><th>cn-east-c</th></tr></thead><tbody>${zones.map(([name, cells]) =>
      `<tr><th>${name}</th>${cells.map(state => `<td><span class="${state}">${state === 'on' ? 1 : 0} / 1</span></td>`).join('')}</tr>`).join('')}</tbody></table>`,
    `<div class="release"><p><strong>order-service.yaml</strong> <mark>${t.release[0]}</mark></p><p>${t.release[1]}</p>
      <pre><span>  database:</span>
<del aria-label="${t.release[2]}">-   maxPoolSize: 20</del>
<ins aria-label="${t.release[3]}">+   maxPoolSize: 2</ins>
<span>    timeoutMs: 1500</span></pre></div>`,
  ];
  return {
    title: t.title,
    description: t.description,
    body: `<main id="main">
<section class="hero">
  <div class="intro"><h1>${t.headline}</h1><p>${t.lead}</p>
    <p class="actions"><a class="button" href="docs/index.html">${t.start}</a><a class="button quiet" href="#integrate">${t.code}</a></p>
    <p class="stack">${t.stack.replace('{version}', version)}</p></div>
  ${planet(t)}
</section>
<div class="screen"><picture><source media="(prefers-color-scheme: dark)" srcset="${base}images/dark${suffix}.png"><img src="${base}images/overview${suffix}.png" ${size(`overview${suffix}.png`)} alt="${t.shot}"></picture></div>
<section class="band" id="trace"><h2>${t.trace}</h2><p class="note">${t.demo}</p>
  <ol class="trace">${t.steps.map(([title, body], i) => `<li><div><h3>${title}</h3><p>${names(body)}</p></div><div class="figure">${figures[i]}</div></li>`).join('')}</ol>
</section>
<section class="band night" id="canary"><div class="canary">
  <div><h2>${t.canary}</h2><p>${t.canaryText}</p>
    <label for="percentage">${t.percentage} <output for="percentage" id="percentage-value">${initial}%</output></label>
    <input type="range" id="percentage" min="1" max="99" value="${initial}">
    <p class="result" aria-live="polite">${t.hits[0]}<strong id="hits">${hits}</strong>${t.hits[1]}<code>limit: 20</code>${t.hits[2]}<code>limit: 10</code>${t.hits[3]}</p>
    <p class="fine">${t.canaryNote}</p></div>
  <ul class="clients" aria-label="shop-01 … shop-60">${clients.map((value, i) => `<li data-bucket="${value}" class="${value < initial ? 'hit' : ''}" title="shop-${String(i + 1).padStart(2, '0')}">${String(i + 1).padStart(2, '0')}</li>`).join('')}</ul>
</div>
<ol class="flow">${t.flow.map(([title, body]) => `<li><h3>${title}</h3><p>${body}</p></li>`).join('')}</ol>
</section>
<section class="band" id="integrate"><h2>${t.integrate}</h2>
  <div class="integrate"><div class="code"><pre><code>${highlight(program, 'csharp')}</code></pre></div>
  <dl>${t.calls.map(([name, body]) => `<dt><code>${name}</code></dt><dd>${body}</dd>`).join('')}</dl></div>
  <table class="choices"><thead><tr>${t.choiceHead.map(name => `<th>${name}</th>`).join('')}</tr></thead><tbody>${t.choices.map(([when, name, page]) => `<tr><td>${when}</td><td><a href="${doc(page)}">${name}</a></td></tr>`).join('')}</tbody></table>
</section>
<section class="band tint" id="deploy"><h2>${t.deploy}</h2>
  <div class="modes">${t.modes.map(([title, body, page, label], i) => `<article><div class="diagram">${diagrams[i]}</div><h3>${title}</h3><p>${body}</p><p><a href="${doc(page)}">${label}</a></p></article>`).join('')}</div>
</section>
<section class="band" id="limits"><h2>${t.limits}</h2>
  <table class="limits"><thead><tr>${t.limitHead.map(name => `<th>${name}</th>`).join('')}</tr></thead><tbody>${t.rows.map(([page, name, can, limit]) => `<tr><th><a href="${doc(page)}">${name}</a></th><td>${can}</td><td>${limit}</td></tr>`).join('')}</tbody></table>
</section>
</main>`,
  };
}
