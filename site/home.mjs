// 官网首页。zh 和 en 的键保持一致，界面示例沿用控制台截图中的演示数据。
// 中文标题用 <wbr> 标出可以换行的位置，避免从词中间断开。
const copy = {
  zh: {
    title: 'Orbit · .NET 服务发现与配置发布平台',
    description: 'Orbit 把 .NET 应用的负责人、服务实例、配置和发布记录放在一个控制台里，支持审批、灰度与回滚。',
    headline: '面向 .NET 的<wbr>服务发现与<wbr>配置发布平台',
    lead: '应用的负责人、服务实例、配置和发布记录都在一个控制台里。实例异常时，可以从上游调用方一路查到最近一次配置变更。',
    start: '快速入门',
    guides: '部署方式',
    docker: ['用 Docker 启动', '打开 <a href="http://127.0.0.1:8848">127.0.0.1:8848</a>，用户名是 <code>admin</code>，密码用 <code>docker logs orbit</code> 查看。'],
    screen: '服务发现页面，列出各服务的分组、可用区和健康实例数，其中 order-service 有一个实例异常',
    stack: '服务端 {version} · ASP.NET Core 10 · SQLite / PostgreSQL / MySQL / SQL\u00a0Server',
    trace: 'order-service 少了一个<wbr>可用实例，怎么查',
    demo: '界面截自 {version} 版控制台，使用演示数据。',
    steps: [
      ['先看哪个可用区出了问题', '运行概览按服务和可用区汇总实例。order-service 在 cn-east-b 的可用数是 0\u00a0/\u00a01，另外两个可用区正常。', '运行概览，order-service 在 cn-east-b 没有可用实例'],
      ['找到具体地址', '展开服务可以看到每个实例的健康状态。10.21.1.12:8080 显示不健康。', '服务发现，展开 order-service 后 10.21.1.12:8080 显示不健康'],
      ['确认会影响谁', '订单中心的上游有会员中心、商家工作台和在线商城，可以先通知这三个应用的负责人。', '订单中心的依赖拓扑，左侧是三个上游应用'],
      ['查最近改过什么', 'checkout.yaml 正在灰度 10%，连接池上限从 20 改成了 2。撤销灰度后，命中的客户端会读回 20。', '发布申请，差异显示 maxPoolSize 从 20 改为 2'],
    ],
    canary: '灰度时，哪些客户端<wbr>先拿到新配置',
    canaryText: '分桶由配置键和客户端标识算出，同一个标识在任何节点上结果都一样。这 60 个客户端使用与服务端相同的算法，拖动比例看看谁会命中。',
    percentage: '灰度比例',
    values: ['稳定版', '候选版'],
    hits: ['60 个客户端中有 ', ' 个读到候选版。'],
    canaryNote: '客户端较少时，实际比例会和设定值有偏差。也可以指定 IP 网段或标签，让某几台机器先用。',
    flow: [
      ['提交', '带上当前修订号。基线已经过期时提交会被拒绝，不会覆盖别人的改动。'],
      ['批准', '启用审批后，由另一个人核对差异再批准。'],
      ['灰度', '命中的客户端读到候选版，其余客户端继续读稳定版。'],
      ['全量或撤销', '全量后写入历史，之后可以回滚。撤销后所有客户端回到原修订。'],
    ],
    integrate: '在现有 .NET 应用里<wbr>接入',
    calls: [
      '从 <code>appsettings.json</code> 的 <code>OrbitClient</code> 节读取服务端地址，用户名和密码用环境变量传入。',
      '配置合并到 <code>IConfiguration</code>，优先于应用自带的配置文件。',
      '应用开始监听后注册实例，正常退出时先注销。异常退出的实例由服务端按租约回收。',
      '发布新版本后，<code>IOptionsMonitor</code> 自动取得新值，应用无需重启。',
      '<code>HttpClient</code> 直接用服务名调用，按权重选择实例。连接无法建立时换一个重试，最多尝试三个。',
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
    parts: { host: '一台主机', shared: '共享数据库', primary: '主库', standby: '备库', etcd: 'etcd（可选）', snapshot: '加密快照' },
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
    guides: 'Deployment',
    docker: ['Start it with Docker', 'Open <a href="http://127.0.0.1:8848">127.0.0.1:8848</a> and sign in as <code>admin</code>. Run <code>docker logs orbit</code> to see the password.'],
    screen: 'The service discovery page lists the group, zones and healthy instances of each service. One order-service instance is failing',
    stack: 'Server {version} · ASP.NET Core 10 · SQLite / PostgreSQL / MySQL / SQL\u00a0Server',
    trace: 'order-service has lost an instance. Where do you look?',
    demo: 'Screens from the {version} console, with demo data.',
    steps: [
      ['See which zone is failing', 'The overview groups instances by service and zone. order-service has 0\u00a0of\u00a01 instances available in cn-east-b. The other two zones are fine.', 'Overview, with no available order-service instance in cn-east-b'],
      ['Find the address', 'Expand the service to see the health of each instance. 10.21.1.12:8080 is marked unhealthy.', 'Service discovery, with 10.21.1.12:8080 marked unhealthy under order-service'],
      ['Check who is affected', 'Customers, Merchant portal and Storefront all call Orders, so you know which owners to contact first.', 'Dependency graph for Orders, with its three callers on the left'],
      ['Look at the last change', 'checkout.yaml has a 10% canary that cuts the connection pool from 20 to 2. Cancel it and the included clients read 20 again.', 'Release request, with a diff that changes maxPoolSize from 20 to 2'],
    ],
    canary: 'Which clients get the new configuration first',
    canaryText: 'The configuration key and client ID determine the bucket, so a client gets the same result from every node. These 60 clients use the same algorithm as the server. Drag the percentage to see who is included.',
    percentage: 'Canary percentage',
    values: ['Stable', 'Candidate'],
    hits: ['', ' of 60 clients read the candidate.'],
    canaryNote: 'With few clients, the actual share can differ from the percentage you set. You can also target IP ranges or labels to start with certain machines.',
    flow: [
      ['Submit', 'Include the current revision. If the baseline is out of date, the change is rejected and nobody’s work is overwritten.'],
      ['Approve', 'With approvals enabled, a second person reviews the diff and approves it.'],
      ['Canary', 'Included clients read the candidate. Everyone else stays on the stable version.'],
      ['Promote or cancel', 'Promoting adds the release to history, so you can roll back later. Canceling returns every client to the original revision.'],
    ],
    integrate: 'Add Orbit to an existing .NET app',
    calls: [
      'Reads the server address from the <code>OrbitClient</code> section of <code>appsettings.json</code>. Pass the user name and password as environment variables.',
      'Merges configuration into <code>IConfiguration</code>, where it takes precedence over the app’s own files.',
      'Registers the instance once the app is listening and deregisters it on a normal exit. After a crash, the server removes it when its lease expires.',
      '<code>IOptionsMonitor</code> picks up each new release without a restart.',
      'Lets <code>HttpClient</code> call a service by name and picks instances by weight. If a connection cannot be established, it tries another, up to three in total.',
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
    parts: { host: 'One host', shared: 'Shared database', primary: 'Primary', standby: 'Standby', etcd: 'etcd (optional)', snapshot: 'Snapshots' },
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

// 接入代码分成几段。第一段旁边是文件名，其余各段的说明依次取自 calls。
const program = [
  `using Orbit.Extensions;

var builder = WebApplication.CreateBuilder(args);`,
  `builder.AddOrbit()`,
  `    .AddConfig("orders.json", section: "Orders")`,
  `    .AddRegistration("orders", port: 8080);`,
  `builder.Services.Configure<OrderSettings>(
    builder.Configuration.GetSection("Orders"));`,
  `builder.Services.AddHttpClient("inventory")
    .AddOrbitDiscovery("inventory");`,
];

const docker = version => `docker run -d --name orbit \\
  -p 127.0.0.1:8848:8848 \\
  -e Orbit__AllowRemote=true \\
  -v orbit-data:/var/lib/orbit \\
  hzt07240038/orbit:${version}`;

// 首屏截图背后的轨道，取自标志。依次为横半径和卫星所在的角度。
const orbits = [[420, 205], [640, 338], [860, 158], [1080, 22]];
const track = `<svg class="track" viewBox="-720 -300 1440 600" preserveAspectRatio="xMidYMid slice" aria-hidden="true"><g transform="rotate(-14)">${orbits.map(([rx, angle]) => {
  const ry = rx * .42, at = angle / 180 * Math.PI;
  return `<ellipse rx="${rx}" ry="${ry.toFixed(1)}"/><circle cx="${(rx * Math.cos(at)).toFixed(1)}" cy="${(ry * Math.sin(at)).toFixed(1)}" r="7"/>`;
}).join('')}</g></svg>`;

/** 部署示意图，依次为单机、多节点和异地备库。 */
function diagrams({ host, shared, primary, standby, etcd, snapshot }) {
  const text = (x, y, value, kind = '') => `<text x="${x}" y="${y}" class="${kind}">${value}</text>`;
  const node = (x, y, name, kind = '') => `<rect class="node ${kind}" x="${x - 48}" y="${y - 19}" width="96" height="38" rx="6"/>${text(x, y + 5, name)}`;
  const store = (x, y, name, kind = '') => `<g class="store ${kind}"><path d="M${x - 38} ${y - 26}v52a38 11 0 0 0 76 0v-52"/><ellipse cx="${x}" cy="${y - 26}" rx="38" ry="11"/></g>${text(x, y + 60, name)}`;
  const line = (path, kind = '') => `<path class="line ${kind}" d="${path}"/>`;
  return [
    `<rect class="host" x="34" y="28" width="292" height="150" rx="10"/>${text(180, 52, host, 'quiet')}` + line('M146 104H214') + node(98, 104, 'Orbit') + store(252, 104, 'SQLite'),
    line('M118 58H170V88H214M118 150H170V120H214') + line('M70 77V131', 'dashed') + node(70, 58, 'Orbit A') + node(70, 150, 'Orbit B') + `<rect x="18" y="94" width="104" height="20" class="gap"/>` + text(70, 109, etcd, 'quiet') + store(252, 104, shared),
    line('M106 104H126') + node(60, 104, 'Orbit') + store(164, 104, primary) + line('M210 104H262M255 98l7 6-7 6', 'copy') + text(236, 90, snapshot, 'quiet') + store(308, 104, standby, 'spare'),
  ].map(content => `<svg viewBox="0 0 360 200" aria-hidden="true">${content}</svg>`);
}

// 截图依次对应排查步骤。
const shots = ['overview', 'services', 'topology', 'canary'];
// 服务名、可用区名和地址不从中间断开。
const names = value => value.replace(/order-service|cn-east-b|checkout\.yaml|10\.21\.1\.12:8080/g, '<span class="name">$&</span>');

/** highlight 负责代码着色，bucket 计算灰度分桶，size 读取截图的宽和高。 */
export function home(lang, { base, version, highlight, bucket, size, copy: label, copied }) {
  const t = copy[lang];
  const doc = name => `docs/${name}.html`;
  const clients = Array.from({ length: 60 }, (_, i) => [String(i + 1).padStart(2, '0')]).map(([id]) => [id, bucket('shop-' + id)]);
  const initial = 20;
  const hits = clients.filter(([, value]) => value < initial).length;
  const pictures = diagrams(t.parts);
  // 截图按 2 倍缩放拍摄，跟随系统的深浅色。
  const picture = (name, alt, lazy = true) => {
    const file = theme => `images/${name}.${theme}.${lang}.webp`;
    const [width, height] = size(file('light')).map(value => value / 2);
    return { ratio: width / height, html: `<picture><source srcset="${base}${file('dark')}" media="(prefers-color-scheme:dark)"><img src="${base}${file('light')}" width="${width}" height="${height}" alt="${alt}"${lazy ? ' loading="lazy"' : ''}></picture>` };
  };
  return {
    title: t.title,
    description: t.description,
    body: `<main id="main" data-copy="${label}" data-copied="${copied}">
<section class="hero">
  <div class="intro"><h1>${t.headline}</h1><p>${t.lead}</p>
    <p class="actions"><a class="button" href="docs/index.html">${t.start}</a><a href="${doc('deployment')}">${t.guides}</a></p></div>
  <div class="try"><h2>${t.docker[0]}</h2><div class="code"><pre><code>${highlight(docker(version), 'bash')}</code></pre></div><p>${t.docker[1]}</p></div>
</section>
<div class="stage">${track}<div class="screen">${picture('console', t.screen, false).html}</div></div>
<p class="stack">${t.stack.replace('{version}', version)}</p>
<section class="band" id="trace"><h2>${t.trace}</h2>
  <ol class="trace">${t.steps.map(([title, body, alt], i) => {
    const { ratio, html } = picture(shots[i], alt);
    return `<li style="--ratio:${ratio.toFixed(3)}"><h3>${title}</h3><p>${names(body)}</p><figure>${html}</figure></li>`;
  }).join('')}</ol>
  <p class="note">${t.demo.replace('{version}', version)}</p>
</section>
<section class="band tint" id="canary"><div class="canary">
  <div><h2>${t.canary}</h2><p>${t.canaryText}</p>
    <label for="percentage">${t.percentage} <output for="percentage" id="percentage-value">${initial}%</output></label>
    <input type="range" id="percentage" min="1" max="99" value="${initial}" style="--p:${initial}">
    <p class="result" aria-live="polite">${t.hits[0]}<strong id="hits">${hits}</strong>${t.hits[1]}</p>
    <p class="fine">${t.canaryNote}</p></div>
  <div aria-hidden="true"><ul class="clients">${clients.map(([id, value]) => `<li data-bucket="${value}"${value < initial ? ' class="hit"' : ''}>${id}</li>`).join('')}</ul>
    <p class="legend">${t.values.map((name, i) => `<span${i ? ' class="hit"' : ''}>${name} <code>limit: ${i ? 20 : 10}</code></span>`).join('')}</p></div>
</div>
<ol class="flow">${t.flow.map(([title, body]) => `<li><h3>${title}</h3><p>${body}</p></li>`).join('')}</ol>
</section>
<section class="band" id="integrate"><h2>${t.integrate}</h2>
  <div class="code program">${program.map((part, i) => `<pre><code>${highlight(part, 'csharp')}</code></pre><p>${i ? t.calls[i - 1] : 'Program.cs'}</p>`).join('')}</div>
  <h3 class="choose">${t.choose}</h3>
  <ul class="choices">${t.choices.map(([when, name, page]) => `<li><span>${when}</span><a href="${doc(page)}">${name}</a></li>`).join('')}</ul>
</section>
<section class="band tint" id="deploy"><h2>${t.deploy}</h2>
  <div class="modes">${t.modes.map(([title, body, ...links], i) => `<article>${pictures[i]}<h3>${title}</h3><p>${body}</p><p>${links.map(([page, label]) => `<a href="${doc(page)}">${label}</a>`).join('')}</p></article>`).join('')}</div>
</section>
<section class="band" id="limits"><h2>${t.limits}</h2>
  <table class="limits"><thead><tr>${t.limitHead.map(name => `<th>${name}</th>`).join('')}</tr></thead><tbody>${t.rows.map(([page, name, can, limit]) => `<tr><th><a href="${doc(page)}">${name}</a></th><td>${can}</td><td>${limit}</td></tr>`).join('')}</tbody></table>
</section>
</main>`,
  };
}
