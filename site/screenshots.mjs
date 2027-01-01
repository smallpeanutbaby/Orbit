// 用演示数据重新截取文档和官网中的控制台界面，覆盖 docs/images 与 site/images。
// 先执行 dotnet build Orbit.slnx -c Release，并准备 etcd 3.5 以上版本和 Playwright。
// 每种语言启动一个独立的 Orbit 和三个 etcd，数据放在临时目录，结束后删除。
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { existsSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const { chromium } = createRequire(import.meta.url)('playwright');
const root = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
const dll = path.join(root, 'src/Orbit/bin/Release/net10.0/Orbit.dll');
const etcd = process.env.ORBIT_ETCD ?? 'etcd';
const namespaceId = 'production';
const wait = ms => new Promise(done => setTimeout(done, ms));

// 服务依次为分组、名称、网段和可用区数量。
const services = [
  ['TRADE', 'checkout-api', '10.22.1', 3], ['MESSAGE', 'notify-worker', '10.26.1', 2],
  ['TRADE', 'order-service', '10.21.1', 3], ['PAYMENT', 'payment-gateway', '10.23.1', 3],
  ['CATALOG', 'product-api', '10.24.1', 2], ['CATALOG', 'search-api', '10.25.1', 2],
  ['INVENTORY', 'stock-service', '10.27.1', 3], ['MEMBER', 'user-center', '10.28.1', 2],
];
// 配置依次为分组、键、发布次数、正文，以及中英文的说明。正文随次数变化，历史中没有重复内容。
const configs = [
  ['TRADE', 'checkout.yaml', 1, () => 'database:\n  maxPoolSize: 20\n  timeoutMs: 1500\n',
    ['下单流程的连接池与超时', 'Connection pool and timeouts for checkout']],
  ['PAYMENT', 'payment.json', 3, n => `{\n  "retries": ${n},\n  "timeoutMs": 3000\n}\n`,
    ['支付渠道的重试与超时', 'Retries and timeouts for payment providers']],
  ['CATALOG', 'search.yaml', 5, n => `timeoutMs: ${1000 + n * 100}\nretries: 2\n`,
    ['商品搜索的超时与重试', 'Timeouts and retries for product search']],
  ['MESSAGE', 'notification.yaml', 6, n => `batchSize: ${n * 10}\n`,
    ['每批发送的消息数量', 'Messages sent in each batch']],
  ['INVENTORY', 'warehouse.yaml', 7, n => `reserveMinutes: ${n * 5}\n`,
    ['库存预留时长', 'How long inventory stays reserved']],
  ['TRADE', 'features.json', 8, n => `{\n  "couponLimit": ${n}\n}\n`,
    ['优惠券等功能开关', 'Coupons and other feature switches']],
  ['TRADE', 'gateway.yaml', 9, n => `rateLimit: ${n * 100}\n`,
    ['网关限流阈值', 'Gateway rate limits']],
  ['MEMBER', 'member.yaml', 10, n => `levels: ${n}\n`,
    ['会员等级数量', 'Number of member levels']],
];
// 应用依次为编码、版本、服务、配置、依赖，以及中英文的名称、团队、负责人和说明。被依赖的应用在前。
const applications = [
  ['payment', '3.8.1', ['PAYMENT/payment-gateway'], ['PAYMENT/payment.json'], [],
    ['支付网关', '支付平台', '顾临', '对接支付渠道，处理支付与退款。'], ['Payment gateway', 'Payments', 'Lin Gu', 'Connects payment providers and handles payments and refunds.']],
  ['warehouse', '1.7.5', ['INVENTORY/stock-service'], ['INVENTORY/warehouse.yaml'], [],
    ['仓储中心', '供应链', '林安', '管理库存与预留。'], ['Warehouse', 'Supply chain', 'An Lin', 'Manages inventory and reservations.']],
  ['notifications', '1.4.3', ['MESSAGE/notify-worker'], ['MESSAGE/notification.yaml'], [],
    ['消息中心', '基础平台', '汪恺', '发送短信、邮件和站内信。'], ['Notifications', 'Platform', 'Kai Wang', 'Sends text messages, email and in-app messages.']],
  ['catalog', '1.9.2', ['CATALOG/product-api'], ['TRADE/features.json'], ['warehouse'],
    ['商品中心', '商品平台', '倪辰', '维护商品资料与价格。'], ['Catalog', 'Products', 'Chen Ni', 'Maintains product data and prices.']],
  ['search', '2.7.0', ['CATALOG/search-api'], ['CATALOG/search.yaml'], ['catalog'],
    ['搜索服务', '商品平台', '杨晨', '提供商品搜索。'], ['Search', 'Products', 'Chen Yang', 'Provides product search.']],
  ['checkout', '2.4.0', ['TRADE/checkout-api', 'TRADE/order-service'], ['TRADE/checkout.yaml', 'TRADE/gateway.yaml'],
    ['payment', 'warehouse', 'notifications'],
    ['订单中心', '交易平台', '陈嘉', '处理下单、支付确认与库存预留，向商城和会员中心提供订单查询。'],
    ['Orders', 'Commerce', 'Jia Chen', 'Handles orders, confirms payments and reserves inventory for the storefront and customer portal.']],
  ['customer', '1.2.4', ['MEMBER/user-center'], ['MEMBER/member.yaml'], ['checkout'],
    ['会员中心', '用户平台', '叶安', '管理会员资料与等级。'], ['Customers', 'Accounts', 'An Ye', 'Manages member profiles and levels.']],
  ['storefront', '3.2.6', [], ['TRADE/gateway.yaml'], ['checkout', 'catalog', 'search'],
    ['在线商城', '交易平台', '顾小满', '面向消费者的商城前台。'], ['Storefront', 'Commerce', 'Xiaoman Gu', 'The shop that customers see.']],
  ['merchant', '2.2.0', [], ['TRADE/features.json'], ['checkout', 'catalog'],
    ['商家工作台', '交易平台', '李昕', '供商家管理商品与订单。'], ['Merchant portal', 'Commerce', 'Xin Li', 'Lets merchants manage products and orders.']],
];
// 订阅依次为账号、应用、客户端标识、类型、分组和资源。
const streams = [
  ['ops-bot', 'storefront', 'store-north-01', 'service', 'TRADE', 'checkout-api'],
  ['checkout-api', 'checkout', 'order-north-02', 'config', 'TRADE', 'checkout.yaml'],
  ['ops-bot', 'catalog', 'catalog-east-01', 'service', 'INVENTORY', 'stock-service'],
  ['checkout-api', 'payment', 'payments-east-03', 'config', 'PAYMENT', 'payment.json'],
  ['ops-bot', 'checkout', 'order-north-03', 'service', 'MESSAGE', 'notify-worker'],
];

/** 向系统申请空闲端口。 */
function freePort() {
  return new Promise((done, fail) => {
    const server = createServer().once('error', fail).listen(0, '127.0.0.1', () => {
      const { port } = server.address();
      server.close(() => done(port));
    });
  });
}

/** 启动 etcd 与 Orbit，写入演示数据，返回入口地址和清理函数。 */
async function start(lang) {
  const data = mkdtempSync(path.join(tmpdir(), 'orbit-shots-'));
  const admin = randomBytes(32).toString('hex');
  const children = [];
  const controller = new AbortController();
  const stop = async () => {
    controller.abort();
    await Promise.all(children.map(child => new Promise(done => child.exitCode === null ? child.once('exit', done).kill() : done())));
    rmSync(data, { recursive: true, force: true });
  };
  const run = (command, args, options) => {
    const child = spawn(command, args, { stdio: 'ignore', ...options });
    child.once('error', error => { throw error; });
    children.push(child);
  };
  const until = async (action, message) => {
    for (let i = 0; i < 100; i++) {
      if (await action().catch(() => false)) return;
      await wait(200);
    }
    throw new Error(message);
  };

  try {
    const ports = await Promise.all(Array.from({ length: 7 }, freePort));
    const local = port => `http://127.0.0.1:${port}`;
    const peers = [0, 1, 2].map(i => `node${i}=${local(ports[i])}`).join(',');
    for (const i of [0, 1, 2])
      run(etcd, ['--name', `node${i}`, '--data-dir', path.join(data, `etcd${i}`), '--initial-cluster', peers,
        '--listen-peer-urls', local(ports[i]), '--initial-advertise-peer-urls', local(ports[i]),
        '--listen-client-urls', local(ports[i + 3]), '--advertise-client-urls', local(ports[i + 3]), '--log-level', 'error']);
    await until(async () => (await fetch(local(ports[3]) + '/health')).ok, 'etcd 没有就绪');

    const base = local(ports[6]);
    run('dotnet', [dll], { cwd: path.join(root, 'src/Orbit'), env: { ...process.env, ASPNETCORE_URLS: base,
      Orbit__AdminToken: admin, Orbit__ClusterId: 'east-cn', Orbit__NodeId: 'hangzhou-01',
      Orbit__DataDirectory: path.join(data, 'orbit'), Orbit__KeyDirectory: path.join(data, 'keys'),
      Orbit__Consensus__Endpoints: [3, 4, 5].map(i => local(ports[i])).join(',') } });
    await until(async () => (await fetch(base + '/health')).ok, 'Orbit 没有就绪');

    const call = async (method, url, body, token = admin) => {
      const response = await fetch(base + '/api/v1' + url, { method, body: body && JSON.stringify(body),
        headers: { authorization: 'Bearer ' + token, 'content-type': 'application/json' } });
      if (!response.ok) throw new Error(`${method} ${url} 返回 ${response.status}：${await response.text()}`);
      return response.status === 204 ? null : response.json();
    };
    await seed(call, lang, (url, token) => fetch(base + '/api/v1' + url,
      { signal: controller.signal, headers: { authorization: 'Bearer ' + token, accept: 'text/event-stream' } })
      .then(async response => { for await (const _ of response.body); }).catch(() => { }));
    return { base, admin, stop };
  } catch (error) {
    await stop();
    throw error;
  }
}

/** 写入应用、实例、配置、发布申请和在线订阅。最后几步的顺序决定概览中的近期操作。 */
async function seed(call, lang, subscribe) {
  await call('PUT', '/namespaces', { namespaceId, description: lang === 'zh' ? '生产环境' : 'Production' });
  const tokens = {};
  const grant = (resource, access) => ({ namespaceId, group: '*', resource, name: '*', access });
  for (const [username, kind] of [['lin.chen', 'person'], ['kai', 'person'], ['ops-bot', 'service'], ['checkout-api', 'service']])
    tokens[username] = (await call('POST', '/accounts',
      { username, kind, grants: [grant('config', 'write'), grant('service', 'write')] })).token;

  for (const [group, service, network, zones] of services)
    for (let i = 0; i < zones; i++)
      await call('POST', '/instances', { namespaceId, group, service, ip: `${network}.${11 + i}`, port: 8080,
        zone: 'cn-east-' + 'abc'[i], ephemeral: false, healthy: !(service === 'order-service' && i === 1) }, tokens['ops-bot']);
  await call('PUT', '/services/settings', { namespaceId, group: 'TRADE', service: 'order-service', protectThreshold: .5,
    description: lang === 'zh' ? '订单查询与状态流转' : 'Order queries and status changes' });

  const revisions = {};
  const publish = async (group, key, content) => {
    const format = key.endsWith('.json') ? 'json' : 'yaml';
    const saved = await call('PUT', '/configs', { namespaceId, group, key, format, content, expectedRevision: revisions[key] ?? 0 }, tokens.kai);
    revisions[key] = saved.revision;
  };
  for (const [group, key, times, content, [zh, en]] of configs) {
    for (let n = 1; n <= times; n++) await publish(group, key, content(n));
    await call('PUT', '/configs/description', { namespaceId, group, key, description: lang === 'zh' ? zh : en }, tokens.kai);
  }

  for (const [code, version, owned, used, dependsOn, zh, en] of applications.slice(0, -1))
    await createApplication(call, lang, code, version, owned, used, dependsOn, zh, en);

  const propose = async (author, group, key, content, percentage) => (await call('POST', '/configs/releases', { namespaceId, group, key,
    format: key.endsWith('.json') ? 'json' : 'yaml', content, percentage, expectedRevision: revisions[key] }, tokens[author])).id;
  const decide = (id, action) => call('POST', `/configs/releases/${id}/${action}?namespaceId=${namespaceId}`);
  await decide(await propose('kai', 'PAYMENT', 'payment.json', '{\n  "retries": 3,\n  "timeoutMs": 5000\n}\n', 100), 'approve');
  await decide(await propose('lin.chen', 'CATALOG', 'search.yaml', 'timeoutMs: 1500\nretries: 3\n', 100), 'approve');
  await propose('kai', 'MESSAGE', 'notification.yaml', 'batchSize: 80\n', 25);
  const canary = await propose('lin.chen', 'TRADE', 'checkout.yaml', 'database:\n  maxPoolSize: 2\n  timeoutMs: 1500\n', 10);

  for (const [user, appId, clientId, kind, group, name] of streams) {
    const target = new URLSearchParams({ namespaceId, group, appId, clientId, [kind === 'service' ? 'service' : 'key']: name });
    subscribe(`/${kind === 'service' ? 'services' : 'configs'}/stream?${target}`, tokens[user]);
    await wait(300);
  }

  await createApplication(call, lang, ...applications.at(-1));
  await propose('lin.chen', 'INVENTORY', 'warehouse.yaml', 'reserveMinutes: 45\n', 100);
  await publish('MEMBER', 'member.yaml', 'levels: 12\n');
  await call('PATCH', '/instances', { namespaceId, group: 'INVENTORY', service: 'stock-service', ip: '10.27.1.13', port: 8080,
    zone: 'cn-east-c', enabled: false }, tokens['ops-bot']);
  await decide(canary, 'approve');
}

function createApplication(call, lang, code, version, owned, used, dependsOn, zh, en) {
  const [name, team, owner, description] = lang === 'zh' ? zh : en;
  const link = (value, kind) => { const [group, target] = value.split('/'); return { group, [kind]: target }; };
  return call('PUT', '/applications', { namespaceId, code, version, name, team, owner, description, dependsOn,
    services: owned.map(value => link(value, 'service')), configs: used.map(value => link(value, 'key')),
    accounts: code === 'checkout' ? ['checkout-api'] : [] });
}

/** 登录并进入演示空间。偏好项与控制台写入 localStorage 的名称一致。 */
async function open(browser, { base, admin }, lang, { theme = 'light', width = 1440, height = 920, scale = 1, ...views } = {}) {
  const context = await browser.newContext({ viewport: { width, height }, deviceScaleFactor: scale,
    locale: lang === 'zh' ? 'zh-CN' : 'en-US', timezoneId: 'Asia/Shanghai', reducedMotion: 'reduce' });
  await context.addInitScript(values => {
    for (const [key, value] of Object.entries(values)) localStorage.setItem('orbit.ui.' + key, value);
  }, { theme, language: lang, ...views });
  context.setDefaultTimeout(10000);
  const page = await context.newPage();
  await page.goto(base);
  await page.fill('#login-form [name=username]', 'admin');
  await page.fill('#login-form [name=password]', admin);
  await page.click('#sign-in');
  await page.waitForSelector('#login', { state: 'hidden' });
  await page.selectOption('#namespace', namespaceId);
  await page.waitForLoadState('networkidle');
  // 移开鼠标，否则停留处的行会高亮。
  await page.mouse.move(0, 0);
  await wait(300);
  return page;
}

/** 切换页面并等待数据加载，必要时展开服务或打开发布申请。 */
async function visit(page, hash, action) {
  await page.evaluate(value => { location.hash = value; }, hash);
  await page.waitForLoadState('networkidle');
  await wait(300);
  await action?.();
  await page.waitForLoadState('networkidle');
  await page.mouse.move(0, 0);
  await wait(300);
}

const expand = (page, service) => () => page.getByRole('button', { name: service, exact: true }).click();
const review = (page, key) => () => page.locator('.resource-row').filter({ hasText: key }).getByRole('button').click();

/** 官网使用 WebP。编码由空白页完成，控制台的内容安全策略不允许加载内嵌图片。 */
async function webp(browser, png) {
  const page = await browser.newPage();
  const encoded = await page.evaluate(async source => {
    const image = new Image();
    image.src = 'data:image/png;base64,' + source;
    await image.decode();
    const canvas = Object.assign(document.createElement('canvas'), { width: image.width, height: image.height });
    canvas.getContext('2d').drawImage(image, 0, 0);
    return canvas.toDataURL('image/webp', .82).split(',')[1];
  }, png.toString('base64'));
  await page.close();
  return Buffer.from(encoded, 'base64');
}

async function capture(browser, server, lang) {
  const suffix = lang === 'zh' ? '' : '.en';
  // 内容超出窗口时先增高窗口，侧栏才能延伸到底部。
  const save = async (page, name, whole = true) => {
    const { width, height } = page.viewportSize();
    const content = whole ? await page.evaluate(() => document.documentElement.scrollHeight) : height;
    await page.setViewportSize({ width, height: Math.max(height, content) });
    await page.screenshot({ path: path.join(root, 'docs/images', name + suffix + '.png') });
    await page.setViewportSize({ width, height });
  };

  const page = await open(browser, server, lang);
  for (const [name, hash, action, whole] of [
    ['overview', 'overview'], ['applications', 'applications'], ['services', 'services', expand(page, 'checkout-api')],
    ['configs', 'configs'], ['releases', 'releases'], ['subscriptions', 'subscriptions'], ['consensus', 'nodes'],
    ['canary', 'releases', review(page, 'checkout.yaml'), false],
  ]) {
    await visit(page, hash, action);
    await save(page, name, whole);
  }
  await page.context().close();

  const list = await open(browser, server, lang, { rail: 'compact', catalog: 'list' });
  await visit(list, 'applications');
  await save(list, 'application-list');
  await list.context().close();
  const detail = await open(browser, server, lang, { height: 1040 });
  await visit(detail, 'applications?code=checkout');
  await save(detail, 'topology', false);
  await detail.context().close();
  const mobile = await open(browser, server, lang, { width: 390, height: 900 });
  await visit(mobile, 'applications?code=checkout');
  await save(mobile, 'mobile', false);
  await mobile.context().close();
  const dark = await open(browser, server, lang, { theme: 'dark' });
  await save(dark, 'dark');
  await dark.context().close();

  // 官网首页的截图，深浅色各一套。首屏展示电脑和手机的整个窗口，其余只截与步骤有关的区域，在页面上接近原始大小。
  for (const theme of ['light', 'dark']) {
    const shoot = async (page, name, clip) => writeFileSync(path.join(root, 'site/images', `${name}.${theme}.${lang}.webp`),
      await webp(browser, await page.screenshot({ clip })));
    const wide = await open(browser, server, lang, { theme, width: 1360, height: 850, scale: 2 });
    await visit(wide, 'services');
    await shoot(wide, 'console');
    await wide.context().close();
    const phone = await open(browser, server, lang, { theme, width: 390, height: 800, scale: 2 });
    await visit(phone, 'applications?code=checkout');
    await shoot(phone, 'phone');
    await phone.context().close();

    const site = await open(browser, server, lang, { theme, rail: 'compact', width: 970, height: 1400, scale: 2 });
    const dialog = site.locator('dialog[open]');
    for (const [name, hash, action, margin, ...targets] of [
      ['overview', 'overview', null, -1, site.locator('.panel:has(.zone-cell)')],
      ['services', 'services', expand(site, 'order-service'), 0, site.locator('article:has(> .row.services)').filter({ hasText: /notify-worker|order-service|payment-gateway/ })],
      ['topology', 'applications?code=checkout', null, -1, site.locator('.panel:has(.flow-canvas)')],
      ['canary', 'releases', review(site, 'checkout.yaml'), 20, dialog.locator('.diff'), dialog.getByText('checkout.yaml').first()],
    ]) {
      await visit(site, hash, action);
      const boxes = (await Promise.all(targets.map(async target => Promise.all((await target.all()).map(item => item.boundingBox()))))).flat();
      const x = Math.min(...boxes.map(box => box.x)) - margin, y = Math.min(...boxes.map(box => box.y)) - margin;
      await shoot(site, name, { x, y, width: Math.max(...boxes.map(box => box.x + box.width)) + margin - x,
        height: Math.max(...boxes.map(box => box.y + box.height)) + margin - y });
    }
    await site.context().close();
  }
}

if (!existsSync(dll)) throw new Error('请先执行 dotnet build Orbit.slnx -c Release');
const browser = await chromium.launch();
try {
  // 一种语言失败时，等另一种结束并清理后再报告。
  const results = await Promise.allSettled(['zh', 'en'].map(async lang => {
    const server = await start(lang);
    try { await capture(browser, server, lang); } finally { await server.stop(); }
  }));
  for (const result of results) if (result.status === 'rejected') throw result.reason;
} finally {
  await browser.close();
}
