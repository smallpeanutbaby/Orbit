'use strict';

// 浏览器只持久化语言代码。原始中文文案同时充当缺失翻译时的回退值。
// 参数按索引替换一次，配置值或名称中出现的占位符不会被递归解释。
const translations = typeof module !== 'undefined' && module.exports ? require('./messages.en.js') : englishMessages;
let uiLanguage = 'zh-CN';

function setLanguage(value) {
  uiLanguage = value === 'en' ? 'en' : 'zh-CN';
  return uiLanguage;
}

// 按语言缓存表头、审计动作等固定选项，避免逐行重建字典。
function localized(build) {
  let language, value;
  return () => {
    if (language !== uiLanguage) {
      value = build();
      language = uiLanguage;
    }
    return value;
  };
}

function tr(source, ...values) {
  if (source === '命名空间' && values[0] === 'scope' && uiLanguage === 'en') return 'Namespace';
  const text = uiLanguage === 'en' && Object.hasOwn(translations,source) ? translations[source] : source;
  return values.length ? text.replace(/\{(\d+)\}/g, (token, n) => values[n] ?? token) : text;
}

// 服务端原始错误只在控制台本地化，HTTP API 的错误结构与 SDK 行为保持不变。
function problemText(detail, status) {
  return uiLanguage === 'en' && detail ? englishProblem(detail,status) : detail;
}

// 只绑定首次加载时 HTML 自带的文本节点和辅助说明，不遍历运行时的应用、配置和实例数据。
// 保存的是原始文案与节点引用，切换语言时无需复写 HTML、输入值或已绑定的事件。
function bindShellLanguage(doc) {
  const labels = [];
  const nodes = doc.createTreeWalker(doc.body, NodeFilter.SHOW_TEXT);
  for (let node = nodes.nextNode(); node; node = nodes.nextNode()) {
    const key = node.data.trim();
    // 标题用复数，当前作用域选择器为单数。
    if (node.parentElement.matches('label[for=namespace]')) {
      labels.push(() => { node.data = tr('命名空间', 'scope'); });
      continue;
    }
    if (!Object.hasOwn(translations,key)) continue;
    const original = node.data;
    labels.push(() => { node.data = original.replace(key, () => tr(key)); });
  }
  for (const attribute of ['title','aria-label','placeholder']) {
    for (const element of doc.querySelectorAll('[' + attribute + ']')) {
      const key = element.getAttribute(attribute);
      if (Object.hasOwn(translations,key)) labels.push(() => element.setAttribute(attribute,tr(key)));
    }
  }
  return language => {
    doc.documentElement.lang = setLanguage(language);
    for (const update of labels) update();
    for (const button of doc.querySelectorAll('[data-language]')) {
      const english = uiLanguage === 'en';
      button.lang = english ? 'zh-CN' : 'en';
      button.title = english ? 'Switch to Simplified Chinese' : '切换到英文';
      button.textContent = english ? '简体中文' : 'English';
    }
  };
}

if (typeof module !== 'undefined' && module.exports) module.exports = {setLanguage,tr,localized};
