// 生成官网到 site/dist。首页来自 home.mjs，文档来自仓库的 docs 目录。
// SITE_URL 是部署后的根地址，用于分享卡片和语言标注。
// REPOSITORY_URL 只在仓库公开时提供。缺省时页面不出现仓库链接，指向源码的链接只保留文字。
import { createHash } from 'node:crypto';
import { cpSync, existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import hljs from 'highlight.js';
import MarkdownIt from 'markdown-it';
import { home } from './home.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.dirname(here);
const dist = path.join(here, 'dist');
const siteUrl = (process.env.SITE_URL ?? '').replace(/\/$/, '');
const repository = (process.env.REPOSITORY_URL ?? '').replace(/\/$/, '');
const privateRepository = 'https://github.com/smallpeanutbaby/Orbit';
const version = readFileSync(path.join(root, 'Directory.Build.props'), 'utf8').match(/<Version>([\d.]+)</)[1];

// 只发布面向使用者的文档。工程复查和测试手册面向贡献者，留在仓库中。
const groups = [
  { zh: '开始', en: 'Get started', pages: [
    ['quickstart', '快速入门', 'Quick start'], ['concepts', '核心概念', 'Core concepts'], ['console', '控制台', 'Console']] },
  { zh: '接入', en: 'Integrate', pages: [
    ['hosting', 'IConfiguration 与依赖注入', 'IConfiguration and DI'], ['client', 'C# 客户端', 'C# client'],
    ['gateways', 'YARP 与 Ocelot 网关', 'YARP and Ocelot'],
    ['sdks', '其他语言 SDK', 'Other SDKs'], ['api', 'HTTP API', 'HTTP API'], ['errors', '错误码', 'Error codes']] },
  { zh: '功能', en: 'Features', pages: [
    ['discovery', '服务发现', 'Service discovery'], ['applications', '应用中心', 'Applications'], ['releases', '配置发布', 'Configuration releases'],
    ['streams', '订阅与监听', 'Subscriptions'], ['capacity', '克隆与配额', 'Cloning and quotas'],
    ['identity', '账号与授权', 'Accounts and access']] },
  { zh: '部署', en: 'Deploy', pages: [
    ['deployment', '部署方式', 'Deployment'], ['compose', 'Docker Compose 多节点', 'Docker Compose'],
    ['settings', '服务端参数', 'Server settings']] },
  { zh: '数据库', en: 'Databases', pages: [
    ['databases', '选择数据库', 'Choose a database'], ['sqlite', 'SQLite', 'SQLite'],
    ['postgresql', 'PostgreSQL', 'PostgreSQL'], ['mysql', 'MySQL', 'MySQL'], ['sqlserver', 'SQL Server', 'SQL Server']] },
  { zh: '运维', en: 'Operate', pages: [
    ['operations', '运行手册', 'Operations guide'], ['troubleshooting', '故障排查', 'Troubleshooting'],
    ['consensus', '写入共识', 'Write consensus'],
    ['recovery', '备份与切主', 'Backups and failover'], ['upgrade', '升级', 'Upgrade'],
    ['performance', '性能记录', 'Performance']] },
  { zh: '深入了解', en: 'Learn more', pages: [
    ['architecture', '架构', 'Architecture'], ['comparison', '功能对照', 'Feature comparison']] },
];
const pages = groups.flatMap(group => group.pages.map(([name]) => name));
/** 页面对应的源文件，不含语言后缀。Compose 说明与部署文件放在一起。 */
const sourceOf = name => name === 'compose' ? 'deploy/README' : 'docs/' + name;
const text = {
  zh: { code: 'zh-CN', other: 'English', docs: '文档', menu: '全部文档', toc: '本页内容', copy: '复制', copied: '已复制',
    skip: '跳到正文', missing: '页面不存在', back: '回到首页',
    nav: [['trace', '排查'], ['canary', '灰度'], ['integrate', '接入'], ['deploy', '部署']] },
  en: { code: 'en', other: '简体中文', docs: 'Docs', menu: 'All guides', toc: 'On this page', copy: 'Copy', copied: 'Copied',
    skip: 'Skip to content', missing: 'Page not found', back: 'Go to the home page',
    nav: [['trace', 'Troubleshoot'], ['canary', 'Canary'], ['integrate', 'Integrate'], ['deploy', 'Deploy']] },
};

const escape = value => value.replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);
const highlight = (code, language) => hljs.getLanguage(language)
  ? hljs.highlight(code, { language }).value : escape(code);
const output = name => name === 'quickstart' ? 'index.html' : name + '.html';
// 与 GitHub 的标题锚点一致，文档里的 #链接 才能原样使用。
const slug = value => value.trim().toLowerCase().replace(/[^\p{L}\p{M}\p{N}\p{Pc}\- ]/gu, '').replaceAll(' ', '-');

/** 与服务端 Canary.Matches 相同的分桶，结果为 0 到 99。 */
const bucket = client => createHash('sha256')
  .update(JSON.stringify(['public', 'DEFAULT_GROUP', 'checkout', client])).digest().readUInt32BE(0) % 100;

/** 读取 PNG 尺寸并写入标签，图片加载前后页面不跳动。 */
function size(file) {
  const bytes = readFileSync(path.join(root, 'docs/images', file));
  return `width="${bytes.readUInt32BE(16)}" height="${bytes.readUInt32BE(20)}"`;
}

/** 沿用控制台的线性图标。 */
const shell = readFileSync(path.join(root, 'src/Orbit/wwwroot/index.html'), 'utf8');
const icon = name => `<svg class="icon" viewBox="0 0 24 24" aria-hidden="true">${shell.match(new RegExp(`<symbol id="${name}"[^>]*>(.*?)</symbol>`))[1]}</svg>`;

/** 首页的星空背景，可以平铺。固定种子，每次构建结果相同。 */
function stars(size = 1100, count = 150) {
  let seed = 20260;
  const random = () => (seed = seed * 48271 % 2147483647) / 2147483647;
  const dots = Array.from({ length: count }, () => {
    const bright = random() ** 5;
    return `<circle cx="${(random() * size).toFixed(1)}" cy="${(random() * size).toFixed(1)}" r="${(.5 + bright).toFixed(2)}" opacity="${(.22 + bright * .7).toFixed(2)}"/>`;
  });
  return `<svg xmlns="http://www.w3.org/2000/svg" width="${size}" height="${size}" fill="#dbe8ff">${dots.join('')}</svg>`;
}

function layout({ lang, title, description, body, base, file, kind }) {
  const t = text[lang];
  const homeUrl = base + (lang === 'en' ? 'en/' : '');
  const other = base + (lang === 'en' ? file : 'en/' + file);
  const absolute = prefix => `${siteUrl}/${prefix}${file}`.replace(/index\.html$/, '');
  const links = kind === 'home' ? t.nav.map(([id, label]) => `<a class="section" href="#${id}">${label}</a>`).join('') : '';
  return `<!doctype html>
<html lang="${t.code}" class="${kind}">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width">
<title>${escape(title)}</title>
<meta name="description" content="${escape(description)}">
<meta property="og:title" content="${escape(title)}">
<meta property="og:description" content="${escape(description)}">
${siteUrl ? `<meta property="og:image" content="${siteUrl}/images/overview${lang === 'en' ? '.en' : ''}.png">
<link rel="canonical" href="${absolute(lang === 'en' ? 'en/' : '')}">
<link rel="alternate" hreflang="zh-CN" href="${absolute('')}">
<link rel="alternate" hreflang="en" href="${absolute('en/')}">
` : ''}<link rel="icon" href="${base}mark.svg" type="image/svg+xml">
<link rel="stylesheet" href="${base}style.css">
</head>
<body>
<a class="skip" href="#main">${t.skip}</a>
<header class="top">
  <a class="brand" href="${homeUrl}index.html"><img src="${base}mark.svg" width="30" height="30" alt="">Orbit</a>
  <nav>${links}<a href="${homeUrl}docs/index.html"${kind === 'docs' ? ' aria-current="true"' : ''}>${t.docs}</a>
  ${repository ? `<a href="${repository}">GitHub</a>` : ''}<a class="language" lang="${lang === 'en' ? 'zh-CN' : 'en'}" href="${other}">${t.other}</a></nav>
</header>
${body}
<footer>
  <div class="groups">${groups.map(group => `<section><h2>${group[lang]}</h2><ul>${group.pages.map(([name, zh, en]) =>
    `<li><a href="${homeUrl}docs/${output(name)}">${lang === 'en' ? en : zh}</a></li>`).join('')}</ul></section>`).join('')}</div>
  <p>Orbit ${version}</p>
</footer>
<script src="${base}site.js"></script>
</body>
</html>
`;
}

/** 把 folder 目录中文档的链接换成站内地址。返回 null 表示访客打不开，只保留文字。 */
function resolve(href, lang, folder) {
  if (href.startsWith('#')) return href;
  if (/^[a-z]+:/i.test(href)) {
    return href.startsWith(privateRepository) ? repository && href.replace(privateRepository, repository) || null : href;
  }
  const [file, hash] = href.split('#');
  const target = path.posix.normalize(`${folder}/${decodeURI(file)}`);
  const suffix = hash ? '#' + hash : '';
  const base = lang === 'en' ? '../../' : '../';
  const guide = pages.find(name => sourceOf(name) === target.replace(/(\.en)?\.md$/, ''));
  if (guide) return output(guide) + suffix;
  if (/^README(\.en)?\.md$/.test(target)) return '../index.html';
  if (target.startsWith('docs/images/')) return base + target.slice('docs/'.length);
  if (/^docs\/openapi(\.en)?\.yaml$/.test(target)) return base + target;
  return repository ? `${repository}/blob/main/${target}${suffix}` : null;
}

const markdown = new MarkdownIt({ html: false });
markdown.core.ruler.push('orbit', state => {
  const { lang, headings, folder } = state.env;
  const used = new Map();
  for (let i = 0; i < state.tokens.length; i++) {
    const token = state.tokens[i];
    if (token.type === 'heading_open') {
      const label = state.tokens[i + 1].children.map(child => child.content).join('');
      const id = slug(label);
      const seen = used.get(id) ?? 0;
      used.set(id, seen + 1);
      token.attrSet('id', seen ? `${id}-${seen}` : id);
      headings.push({ level: token.tag, id: token.attrGet('id'), label });
    }
    if (token.type !== 'inline') continue;
    let dropped = false;
    token.children = token.children.filter(child => {
      if (child.type === 'link_open') {
        const href = resolve(child.attrGet('href'), lang, folder);
        dropped = href === null;
        if (!dropped) child.attrSet('href', href);
        return !dropped;
      }
      if (child.type === 'link_close') return !dropped;
      if (child.type === 'image') child.attrSet('src', resolve(child.attrGet('src'), lang, folder));
      return true;
    });
  }
});
const { rules } = markdown.renderer;
rules.table_open = () => '<div class="scroll"><table>';
rules.table_close = () => '</table></div>';
rules.image = (tokens, index) => {
  const token = tokens[index];
  const src = token.attrGet('src');
  return `<a class="shot" href="${src}"><img src="${src}" ${size(path.basename(src))} alt="${escape(token.content)}" loading="lazy"></a>`;
};
rules.fence = (tokens, index, options, env) => {
  const { content, info } = tokens[index];
  if (info.trim() === 'mermaid') {
    env.mermaid = true;
    return `<pre class="mermaid">${escape(content)}</pre>`;
  }
  return `<div class="code"><pre><code>${highlight(content, info.trim())}</code></pre></div>`;
};

function guide(name, lang) {
  const t = text[lang];
  let source = readFileSync(path.join(root, sourceOf(name) + (lang === 'en' ? '.en.md' : '.md')), 'utf8');
  // 开头的语言切换和相关链接行已由页眉与侧栏提供。
  const start = source.search(/^## /m);
  source = source.slice(0, start).replace(/^(?:(?:\*\*[^*]+\*\*|\[[^\]]+\]\([^)]+\))(?: · |$))+$/gm, '') + source.slice(start);
  const folder = path.posix.dirname(sourceOf(name));
  const env = { lang, folder, headings: [], mermaid: false };
  const content = markdown.render(source, env);
  const title = env.headings[0].label;
  const description = source.split('\n').slice(1).find(line => /^[^#!\s|`\[-]/.test(line)) ?? title;
  const menu = groups.map(group => `<h2>${group[lang]}</h2><ul>${group.pages.map(([page, zh, en]) =>
    `<li><a href="${output(page)}"${page === name ? ' aria-current="page"' : ''}>${lang === 'en' ? en : zh}</a></li>`).join('')}</ul>`).join('');
  const toc = env.headings.filter(heading => heading.level === 'h2')
    .map(heading => `<li><a href="#${encodeURIComponent(heading.id)}">${escape(heading.label)}</a></li>`).join('');
  // 固定版本并校验内容。加载失败时保留可读的图表源码。
  const diagram = env.mermaid ? `<script src="https://cdn.jsdelivr.net/npm/mermaid@12.4.1/dist/mermaid.min.js" crossorigin="anonymous"
  integrity="sha384-z0cuOi4jvuyyFKlaE/uufTDT1IuX+FasUgwIYWcQpTQbzihEruzZs4waB7YMxREO"></script>
<script>window.mermaid?.initialize({ startOnLoad: true, theme: matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'neutral' })</script>` : '';
  return {
    title: `${title} · Orbit`,
    description: markdown.renderInline(description, { lang, folder, headings: [] }).replace(/<[^>]+>/g, '').replaceAll('&quot;', '"').replaceAll('&amp;', '&'),
    body: `<div class="guide">
<details class="menu" open><summary>${t.menu}</summary><nav>${menu}</nav></details>
<script>{
  const menu = document.querySelector('.menu');
  if (matchMedia('(max-width: 900px)').matches) menu.open = false;
  else menu.scrollTop = menu.querySelector('[aria-current]').offsetTop - menu.clientHeight / 2;
}</script>
<main id="main" data-copy="${t.copy}" data-copied="${t.copied}">${content}</main>
<aside><h2>${t.toc}</h2><ul>${toc}</ul></aside>
</div>
${diagram}`,
  };
}

function write(file, content) {
  mkdirSync(path.dirname(path.join(dist, file)), { recursive: true });
  writeFileSync(path.join(dist, file), content);
}

rmSync(dist, { recursive: true, force: true });
mkdirSync(dist);
for (const file of ['style.css', 'site.js']) cpSync(path.join(here, file), path.join(dist, file));
cpSync(path.join(root, 'src/Orbit/wwwroot/mark.svg'), path.join(dist, 'mark.svg'));
for (const folder of ['docs/images', 'site/images']) cpSync(path.join(root, folder), path.join(dist, 'images'), { recursive: true });
write('stars.svg', stars());
for (const file of ['openapi.yaml', 'openapi.en.yaml']) {
  mkdirSync(path.join(dist, 'docs'), { recursive: true });
  cpSync(path.join(root, 'docs', file), path.join(dist, 'docs', file));
}
for (const lang of ['zh', 'en']) {
  const prefix = lang === 'en' ? 'en/' : '';
  const base = lang === 'en' ? '../' : './';
  write(prefix + 'index.html', layout({ lang, base, file: 'index.html', kind: 'home',
    ...home(lang, { base, version, highlight, bucket, icon }) }));
  for (const name of pages) {
    write(`${prefix}docs/${output(name)}`, layout({ lang, base: base === './' ? '../' : '../../',
      file: 'docs/' + output(name), kind: 'docs', ...guide(name, lang) }));
  }
}
// 404 可能出现在任意深度，资源只能使用绝对地址。
const absoluteRoot = siteUrl ? new URL(siteUrl).pathname.replace(/\/?$/, '/') : '/';
write('404.html', layout({ lang: 'zh', base: absoluteRoot, file: 'index.html', kind: 'missing', title: `${text.zh.missing} · Orbit`,
  description: text.zh.missing, body: `<main id="main"><h1>${text.zh.missing} <span lang="en">${text.en.missing}</span></h1>
<p><a href="${absoluteRoot}">${text.zh.back}</a> · <a lang="en" href="${absoluteRoot}en/">${text.en.back}</a></p></main>` }));

// 站内链接、图片和锚点必须有效，发现问题时终止发布。
const html = readdirSync(dist, { recursive: true }).filter(file => file.endsWith('.html') && file !== '404.html');
const ids = new Map(html.map(file => [file, new Set([...readFileSync(path.join(dist, file), 'utf8')
  .matchAll(/ id="([^"]+)"/g)].map(match => match[1]))]));
const broken = [];
for (const file of html) {
  for (const [, link] of readFileSync(path.join(dist, file), 'utf8').matchAll(/(?:href|src|srcset)="([^"]+)"/g)) {
    if (/^[a-z]+:/i.test(link)) continue;
    const [target, hash] = link.split('#');
    const local = target ? path.normalize(path.join(path.dirname(file), target)) : file;
    if (!existsSync(path.join(dist, local))) broken.push(`${file} → ${link}`);
    else if (hash && !ids.get(local)?.has(decodeURIComponent(hash))) broken.push(`${file} → ${link}（锚点）`);
  }
}
if (broken.length) {
  console.error(`无效的站内链接：\n${broken.join('\n')}`);
  process.exit(1);
}
console.log(`已生成 ${html.length} 个页面，Orbit ${version}，仓库链接${repository ? '已开启' : '已隐藏'}`);
