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
    trace: 'order-service 少了一个<wbr>可用实例，怎么查',
    demo: '界面截自 {version} 版控制台，使用演示数据。',
    steps: [
      ['先看哪个可用区出了问题', '运行概览按服务和可用区汇总实例。order-service 在 cn-east-b 的可用数是 0\u00a0/\u00a01，另外两个可用区正常。', '运行概览，order-service 在 cn-east-b 没有可用实例'],
      ['找到具体地址', '展开服务可以看到每个实例的健康状态。10.21.1.12:8080 显示不健康。', '服务发现，展开 order-service 后 10.21.1.12:8080 显示不健康'],
      ['确认会影响谁', '订单中心的上游有会员中心、商家工作台和在线商城，可以先通知这三个应用的负责人。', '订单中心的依赖拓扑，左侧是三个上游应用'],
      ['查最近改过什么', 'checkout.yaml 正在灰度 10%，连接池上限从 20 改成了 2。撤销灰度后，命中的客户端会读回 20。', '发布申请，差异显示 maxPoolSize 从 20 改为 2'],
    ],
    systems: ['稳定版', '候选版'],
    canary: '灰度时，哪些客户端<wbr>先拿到新配置',
    canaryText: '分桶由配置键和客户端标识算出，同一个标识在任何节点上结果都一样。下面的 60 个客户端使用与服务端相同的算法，拖动比例看看谁会命中。',
    percentage: '灰度比例',
    hits: ['60 个客户端中有 ', ' 个读到新值 ', '，其余仍读到 ', '。'],
    canaryNote: '客户端较少时，实际比例会和设定值有偏差。也可以指定 IP 网段或标签，让某几台机器先用。',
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
      ['Java、Go、Python 或 Node.js 应用', '其他语言 SDK', 'sdks'],
    ],
    choose: '按项目选择',
    deploy: '单机用 SQLite，<wbr>多台主机再换<wbr>共享数据库',
    modes: [
      ['单机', '一个进程加一个本地数据库文件，控制台随服务端启动。', ['deployment', '部署方式'], ['sqlite', 'SQLite']],
      ['多节点', '节点共享 PostgreSQL、MySQL 或 SQL Server。数据库中断时，应用仍能从节点内存中读取配置，默认最长 30 分钟。需要第三方确认写入身份时，可以加一组 etcd。', ['databases', '选择数据库'], ['consensus', '写入共识']],
      ['异地备库', '加密快照定时同步到独立的数据库。同步是异步的，提升备库前要隔离旧主并核对复制进度。', ['recovery', '备份与切主']],
    ],
    bodies: { shared: ['共享', '数据库'], primary: ['主库'], standby: ['备库'], etcd: 'etcd（可选）', snapshot: '加密快照' },
    finish: ['先在自己电脑上跑起来', '准备好 .NET 10 SDK。快速入门会启动服务端，注册一个实例，再发布一条配置并监听它的变化。'],
    limits: '能力与限制',
    limitHead: ['模块', '可以做什么', '需要注意'],
    rows: [
      ['applications', '应用中心', '负责人、团队、版本、上下游、关联服务与配置', '拓扑只展示已声明的直接依赖'],
      ['discovery', '服务发现', '临时租约、持久实例、主动探活、权重、保护阈值与批量管理', '每次订阅指定一个服务，不能按名称模式订阅'],
      ['releases', '配置发布', '修订号并发控制、差异对比、审批、按比例或按 IP、标签灰度、回滚与恢复', '每个键同时只有一个灰度候选'],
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
    trace: 'order-service has lost an instance. Where do you look?',
    demo: 'Screens from the {version} console, with demo data.',
    steps: [
      ['See which zone is failing', 'The overview groups instances by service and zone. order-service has 0\u00a0of\u00a01 instances available in cn-east-b. The other two zones are fine.', 'Overview, with no available order-service instance in cn-east-b'],
      ['Find the address', 'Expand the service to see the health of each instance. 10.21.1.12:8080 is marked unhealthy.', 'Service discovery, with 10.21.1.12:8080 marked unhealthy under order-service'],
      ['Check who is affected', 'Customers, Merchant portal and Storefront all call Orders, so you know which owners to contact first.', 'Dependency graph for Orders, with its three callers on the left'],
      ['Look at the last change', 'checkout.yaml has a 10% canary that cuts the connection pool from 20 to 2. Cancel it and the included clients read 20 again.', 'Release request, with a diff that changes maxPoolSize from 20 to 2'],
    ],
    systems: ['Stable', 'Candidate'],
    canary: 'Which clients get the new configuration first',
    canaryText: 'The configuration key and client ID determine the bucket, so a client gets the same result from every node. These 60 clients use the same algorithm as the server. Drag the percentage to see who is included.',
    percentage: 'Canary percentage',
    hits: ['', ' of 60 clients read the new ', '. The rest still read ', '.'],
    canaryNote: 'With few clients, the actual share can differ from the percentage you set. You can also target IP ranges or labels to start with certain machines.',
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
      ['Java, Go, Python or Node.js app', 'Other SDKs', 'sdks'],
    ],
    choose: 'Pick what fits your project',
    deploy: 'Start with SQLite, then share a database across hosts',
    modes: [
      ['Single host', 'One process and one local database file. The console starts with the server.', ['deployment', 'Deployment'], ['sqlite', 'SQLite']],
      ['Multiple nodes', 'Nodes share PostgreSQL, MySQL or SQL Server. If the database goes down, apps can still read configuration from node memory, for up to 30 minutes by default. Add an etcd group if a third party must verify the active writer.', ['databases', 'Choose a database'], ['consensus', 'Write consensus']],
      ['Remote standby', 'Encrypted snapshots are copied to a separate database on a schedule. Copies are asynchronous, so isolate the old primary and check replication progress before you promote the standby.', ['recovery', 'Backups and failover']],
    ],
    bodies: { shared: ['Shared', 'database'], primary: ['Primary'], standby: ['Standby'], etcd: 'etcd (optional)', snapshot: 'Encrypted snapshots' },
    finish: ['Run it on your own machine first', 'You need the .NET 10 SDK. The quick start launches the server, registers an instance, then publishes a configuration and watches it change.'],
    limits: 'Features and limits',
    limitHead: ['Area', 'What you can do', 'Limits'],
    rows: [
      ['applications', 'Applications', 'Track owners, teams, versions, dependencies, services and configuration', 'The graph shows only the direct dependencies you declare'],
      ['discovery', 'Service discovery', 'Register ephemeral or persistent instances, run health checks, set weights and protection thresholds, and change instances in bulk', 'A subscription names one service. You cannot subscribe by name pattern'],
      ['releases', 'Configuration releases', 'Check revisions, review diffs, approve changes, run canaries by percentage, IP or label, roll back and restore', 'Each key has one active canary candidate'],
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

// 卫星依次为名称、可用数、总数、状态、轨道和相位。相位经过计算，公转一周内标签互不重叠。
// 内圈会绕到行星背后，外圈始终在行星外侧。
const orbits = [[35, 17], [46, 36]];
const satellites = [
  ['order-service', 2, 3, 'down', 1, .812],
  ['stock-service', 2, 3, 'pause', 0, .437],
  ['checkout-api', 3, 3, 'on', 1, .258],
  ['payment-gateway', 3, 3, 'on', 0, .999],
  ['user-center', 2, 2, 'on', 1, .645],
];

// 各图共用的渐变，在页面开头定义一次。
const paints = `<svg class="paints" width="0" height="0" aria-hidden="true"><defs>
  <radialGradient id="ball" cx=".84" cy=".1" r="1.08"><stop stop-color="#b5e7ff"/><stop offset=".12" stop-color="#6db6ff"/><stop offset=".3" stop-color="#3677f5"/><stop offset=".52" stop-color="#1c48cb"/><stop offset=".76" stop-color="#10267c"/><stop offset="1" stop-color="#080f3a"/></radialGradient>
  <radialGradient id="teal" cx=".84" cy=".1" r="1.08"><stop stop-color="#c9fff0"/><stop offset=".12" stop-color="#7debd2"/><stop offset=".36" stop-color="#2bb8a4"/><stop offset=".7" stop-color="#0d5668"/><stop offset="1" stop-color="#082a48"/></radialGradient>
  <radialGradient id="halo"><stop offset=".42" stop-color="#4b8dff" stop-opacity=".62"/><stop offset=".56" stop-color="#3a6dff" stop-opacity=".22"/><stop offset="1" stop-color="#3a6dff" stop-opacity="0"/></radialGradient>
  <linearGradient id="rim" x1=".95" y1=".05" x2=".3" y2=".8"><stop stop-color="#f1fdff"/><stop offset=".4" stop-color="#7cc4ff" stop-opacity=".7"/><stop offset=".75" stop-color="#7cc4ff" stop-opacity="0"/></linearGradient>
  <linearGradient id="path"><stop stop-color="#86b4ff" stop-opacity=".12"/><stop offset=".5" stop-color="#b9dcff" stop-opacity=".85"/><stop offset="1" stop-color="#86b4ff" stop-opacity=".2"/></linearGradient>
</defs></svg>`;

function sky(t) {
  const [near, far] = orbits.map(([rx, ry]) => [rx * 6.4, ry * 6]);
  const r = 172;
  const lines = Array.from({ length: 5 }, (_, i) => {
    const y = -128 + i * 64, half = Math.sqrt(r * r - y * y);
    return `M${-half} ${y}Q0 ${y + 50 - Math.abs(y) / 8} ${half} ${y}`;
  }).join('');
  return `<div class="sky" role="img" aria-label="${t.art}"><div class="plane">
  <svg class="back" viewBox="-320 -300 640 600" aria-hidden="true"><circle r="360" fill="url(#halo)"/>
    <g fill="none" stroke="url(#path)"><ellipse rx="${near[0]}" ry="${near[1]}" stroke-width="1.6"/><ellipse rx="${far[0]}" ry="${far[1]}" stroke-dasharray="2 7" stroke-linecap="round" stroke-width="1.8"/></g></svg>
  <svg class="body" viewBox="-320 -300 640 600" aria-hidden="true"><clipPath id="disk"><circle r="${r}"/></clipPath>
    <circle r="${r}" fill="url(#ball)"/>
    <g clip-path="url(#disk)" fill="none"><path d="${lines}" stroke="#bfe2ff" stroke-opacity=".2"/><g stroke="#bfe2ff" stroke-opacity=".17"><ellipse rx="60" ry="${r}"/><ellipse rx="120" ry="${r}"/><path d="M0-${r}V${r}"/></g>
      <circle r="${r}" stroke="url(#rim)" stroke-width="20" opacity=".16"/><circle r="${r}" stroke="url(#rim)" stroke-width="8" opacity=".28"/></g>
    <circle r="${r - .8}" fill="none" stroke="url(#rim)" stroke-width="1.8"/>
    <path d="M${near[0]} 0A${near[0]} ${near[1]} 0 0 1 ${-near[0]} 0" fill="none" stroke="url(#path)" stroke-width="2.4"/></svg>
  ${satellites.map(([name, ready, total, state, orbit, phase]) => {
    const [rx, ry] = orbits[orbit];
    const angle = phase * 2 * Math.PI;
    return `<span class="satellite ${state}${orbit ? '' : ' inner'}" style="--rx:${rx}%;--ry:${ry}%;--at:${phase};--x:${(50 + rx * Math.cos(angle)).toFixed(1)}%;--y:${(50 + ry * Math.sin(angle)).toFixed(1)}%;--z:${orbit || phase < .5 ? 3 : 1}"><span><i></i><b>${name}</b><small>${ready} / ${total} ${t.ready}</small></span></span>`;
  }).join('')}
</div></div>`;
}

// 截图上要看的位置，按截图宽高的百分比。mark 是高亮框，由 screenshots.mjs 输出，view 是窄屏上取景的起点和宽度。
// 英文服务列表的表头多一行，所以两种语言的高亮框分开记录。
const shots = [
  ['overview', { mark: [42.9, 48.4, 6.3, 4.7], view: [17.2, 35.4, 33.5] }],
  ['services', { mark: { zh: [19, 81.2, 77.6, 7.9], en: [19, 83.5, 77.6, 7.9] }, view: [18.4, 51, 41] }],
  ['topology', { mark: [21.3, 53.8, 18.4, 25.6], view: [19.4, 43.8, 33.5] }],
  ['canary', { mark: [25.1, 58.8, 49.7, 8.5], view: [24.2, 41, 33.5] }],
];

// 60 个客户端排成三圈，返回相对舞台的位置。稳定版和候选版用同一组位置。
const seats = [[12, 11.2], [20, 15.8], [28, 20.4]].flatMap(([count, radius], ring) => Array.from({ length: count }, (_, i) => {
  const angle = (i + ring / 3) / count * 2 * Math.PI;
  return [25 + radius * Math.cos(angle), radius * Math.sin(angle)].map(value => value.toFixed(2));
}));

/** 部署示意图。行星是数据库，卫星是 Orbit 节点。 */
function systems(t) {
  const label = (x, y, lines, kind = '') => `<text class="${kind}" x="${x}" y="${y - (lines.length - 1) * 9}">${lines.map((line, i) => `<tspan x="${x}" dy="${i ? 18 : 0}">${line}</tspan>`).join('')}</text>`;
  const planet = (x, y, r, lines, paint = 'ball') => `<circle cx="${x}" cy="${y}" r="${r * 1.9}" fill="url(#halo)" opacity=".55"/><circle cx="${x}" cy="${y}" r="${r}" fill="url(#${paint})"/><circle cx="${x}" cy="${y}" r="${r - .6}" fill="none" stroke="url(#rim)" stroke-width="1.4"/>${label(x, y + 5, lines, 'core')}`;
  const orbit = (x, y, rx, ry, draw) => `<g transform="translate(${x} ${y}) rotate(-14)" class="orbit"><path d="M${-rx} 0A${rx} ${ry} 0 0 1 ${rx} 0"/></g>${draw}<g transform="translate(${x} ${y}) rotate(-14)" class="orbit"><path d="M${rx} 0A${rx} ${ry} 0 0 1 ${-rx} 0"/></g>`;
  const moon = (x, y, name, kind = '') => `<g class="moon ${kind}"><circle cx="${x}" cy="${y}" r="9"/>${label(x, y + 29, [name])}</g>`;
  const { shared, primary, standby, etcd, snapshot } = t.bodies;
  return [
    orbit(180, 104, 126, 44, planet(180, 104, 50, ['SQLite'])) + moon(103, 158, 'Orbit'),
    orbit(180, 104, 142, 50, planet(180, 104, 50, shared)) + moon(76, 160, 'Orbit A') + moon(284, 122, 'Orbit B') + moon(186, 192, etcd, 'optional'),
    `<path class="copy" d="M124 76C168 36 214 36 254 78m-13-3 13 3 2-13"/>${label(190, 32, [snapshot], 'note')}` + orbit(100, 116, 88, 32, planet(100, 116, 42, primary)) + moon(62, 158, 'Orbit') + planet(282, 116, 36, standby, 'teal'),
  ].map(content => `<svg viewBox="0 0 360 232" aria-hidden="true">${content}</svg>`);
}

// 服务名、可用区名和地址不从中间断开。
const names = value => value.replace(/order-service|cn-east-b|checkout\.yaml|10\.21\.1\.12:8080/g, '<span class="name">$&</span>');
const areas = ['box-icon', 'network', 'publish', 'broadcast', 'layers', 'users-icon'];

export function home(lang, { base, version, highlight, bucket, icon }) {
  const t = copy[lang];
  const doc = name => `docs/${name}.html`;
  const clients = Array.from({ length: 60 }, (_, i) => bucket(`shop-${String(i + 1).padStart(2, '0')}`));
  const initial = 20;
  const hits = clients.filter(value => value < initial).length;
  const diagrams = systems(t);
  return {
    title: t.title,
    description: t.description,
    body: `${paints}<main id="main">
<section class="hero">
  <div class="intro"><h1>${t.headline}</h1><p>${t.lead}</p>
    <p class="actions"><a class="button" href="docs/index.html">${t.start}</a><a class="button quiet" href="#integrate">${t.code}</a></p>
    <p class="stack">${t.stack.replace('{version}', version)}</p></div>
  ${sky(t)}
</section>
<section class="band" id="trace"><h2>${t.trace}</h2>
  <ol class="trace">${t.steps.map(([title, body, alt], i) => {
    const [name, { mark, view }] = shots[i];
    const [left, top, width, height] = mark[lang] ?? mark;
    return `<li><input type="radio" name="step" id="step-${name}"${i ? '' : ' checked'}><div class="step"><h3><label for="step-${name}">${title}</label></h3><p>${names(body)}</p></div>
    <figure><div class="view" style="--x:${view[0]}%;--y:${view[1]}%;--w:${view[2]}"><img src="${base}images/${name}.${lang}.webp" width="1440" height="900" alt="${alt}"${i ? ' loading="lazy"' : ''}><i style="left:${left}%;top:${top}%;width:${width}%;height:${height}%"></i></div></figure></li>`;
  }).join('')}</ol>
  <p class="note">${t.demo.replace('{version}', version)}</p>
</section>
<section class="band" id="canary"><div class="canary">
  <div><h2>${t.canary}</h2><p>${t.canaryText}</p>
    <label for="percentage">${t.percentage} <output for="percentage" id="percentage-value">${initial}%</output></label>
    <input type="range" id="percentage" min="1" max="99" value="${initial}" style="--p:${initial}">
    <p class="result" aria-live="polite">${t.hits[0]}<strong id="hits">${hits}</strong>${t.hits[1]}<code>limit: 20</code>${t.hits[2]}<code>limit: 10</code>${t.hits[3]}</p>
    <p class="fine">${t.canaryNote}</p></div>
  <div class="systems" aria-hidden="true">
    ${t.systems.map((name, i) => `<div class="core"><strong ${i ? 'data-hits' : 'data-rest'}>${i ? hits : clients.length - hits}</strong></div>`).join('')}
    ${clients.map((value, i) => `<i data-bucket="${value}" class="${value < initial ? 'hit' : ''}" style="--x:${seats[i][0]};--y:${seats[i][1]}" title="shop-${String(i + 1).padStart(2, '0')}"></i>`).join('')}
    ${t.systems.map((name, i) => `<p>${name} <code>limit: ${i ? 20 : 10}</code></p>`).join('')}
  </div>
</div>
<ol class="flow">${t.flow.map(([title, body]) => `<li><h3>${title}</h3><p>${body}</p></li>`).join('')}</ol>
</section>
<section class="band" id="integrate"><h2>${t.integrate}</h2>
  <div class="integrate"><div class="code"><p>Program.cs</p><pre><code>${highlight(program, 'csharp')}</code></pre></div>
  <dl>${t.calls.map(([name, body]) => `<div><dt><code>${name}</code></dt><dd>${body}</dd></div>`).join('')}</dl></div>
  <h3 class="choose">${t.choose}</h3>
  <ul class="choices">${t.choices.map(([when, name, page]) => `<li><a href="${doc(page)}"><b>${name}</b><span>${when}</span></a></li>`).join('')}</ul>
</section>
<section class="band" id="deploy"><h2>${t.deploy}</h2>
  <div class="modes">${t.modes.map(([title, body, ...links], i) => `<article>${diagrams[i]}<h3>${title}</h3><p>${body}</p><p>${links.map(([page, label]) => `<a href="${doc(page)}">${label}</a>`).join(' · ')}</p></article>`).join('')}</div>
</section>
<section class="band" id="limits"><h2>${t.limits}</h2>
  <table class="limits"><thead><tr>${t.limitHead.map(name => `<th>${name}</th>`).join('')}</tr></thead><tbody>${t.rows.map(([page, name, can, limit], i) => `<tr><th><a href="${doc(page)}">${icon(areas[i])}${name}</a></th><td>${can}</td><td>${limit}</td></tr>`).join('')}</tbody></table>
</section>
<section class="finish"><h2>${t.finish[0]}</h2><p>${t.finish[1]}</p><p class="actions"><a class="button" href="docs/index.html">${t.start}</a></p></section>
</main>`,
  };
}
