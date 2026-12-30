'use strict';

// 快捷搜索只读取当前角色的可见导航项。无需下载其他空间的数据，也不缓存搜索记录。
function matchingRoutes(routes, query) {
  const terms = query.trim().toLowerCase().split(/\s+/);
  return routes.filter(route => !route.hidden && terms.every(term =>
    [route.hash, route.title, route.description].some(text => text.toLowerCase().includes(term))));
}

function setupAppearance(dark = viewPreference('theme') === 'dark') {
  const toggle = byId('theme');
  function apply(dark) {
    document.documentElement.dataset.theme = dark ? 'dark' : 'light';
    toggle.title = dark ? tr('切换至浅色主题') : tr('切换至深色主题');
    toggle.setAttribute('aria-label',toggle.title);
    toggle.replaceChildren(icon(dark ? 'sun-icon' : 'moon-icon'));
  }
  apply(dark);
  toggle.onclick = () => {
    apply(document.documentElement.dataset.theme !== 'dark');
    viewPreference('theme',document.documentElement.dataset.theme);
  };
}

function setupNavigation() {
  const dialog = byId('switcher'), input = byId('jump-query');
  const results = byId('jump-options'), trigger = byId('jump');
  if (/Mac|iPhone|iPad/.test(navigator.platform)) trigger.querySelector('kbd').textContent = '⌘ K';

  function renderLinks() {
    const routes = Array.from(document.querySelectorAll('nav a'), a => ({
      hash:a.hash, title:a.title, hidden:a.hidden, description:pages()[a.hash.slice(1)][1],
      symbol:a.querySelector('svg')
    }));
    const links = matchingRoutes(routes,input.value).map(route => {
      const a = el('a','jump-option',route.symbol.cloneNode(true),route.title,icon('arrow'));
      a.href = route.hash;
      a.onclick = () => {
        dialog.close();
        toggleMenu(false);
      };
      return a;
    });
    results.replaceChildren(...links);
    if (!links.length) results.append(hint(tr('未找到可访问的页面')));
  }

  function open() {
    if (!data || byId('shell').hidden || document.querySelector('dialog[open]')) return;
    input.value = '';
    renderLinks();
    dialog.showModal();
    input.focus();
  }

  trigger.onclick = open;
  input.oninput = renderLinks;
  byId('jump-close').onclick = () => dialog.close();
  // 不抢占中文输入法的候选词按键。Tab 和 Escape 沿用浏览器原生对话框行为。
  dialog.onkeydown = event => {
    if (event.isComposing) return;
    const links = [...results.querySelectorAll('a')];
    if (!links.length) return;
    if (event.key === 'Enter' && event.target === input) {
      event.preventDefault();
      links[0].click();
    }
    if (!['ArrowDown','ArrowUp'].includes(event.key)) return;
    event.preventDefault();
    const index = links.indexOf(document.activeElement);
    const next = index + (event.key === 'ArrowDown' ? 1 : -1);
    (next < 0 || next >= links.length ? input : links[next]).focus();
  };
  window.addEventListener('keydown',event => {
    if (event.isComposing || !(event.ctrlKey || event.metaKey) || event.key.toLowerCase() !== 'k' ||
        !data || modal.open) return;
    event.preventDefault();
    if (dialog.open) dialog.close();
    else open();
  });
}

if (typeof module !== 'undefined' && module.exports) module.exports = {matchingRoutes};
else {
  setupAppearance();
  setupNavigation();
}
