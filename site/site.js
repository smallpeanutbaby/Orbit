// 灰度演示。每个客户端的分桶在构建时算好，这里只比较比例。
const range = document.querySelector('#percentage');
range?.addEventListener('input', () => {
  const clients = document.querySelectorAll('.systems [data-bucket]');
  let hits = 0;
  for (const client of clients) {
    const hit = Number(client.dataset.bucket) < range.valueAsNumber;
    client.classList.toggle('hit', hit);
    hits += hit;
  }
  range.style.setProperty('--p', range.value);
  document.querySelector('#percentage-value').textContent = range.value + '%';
  for (const target of document.querySelectorAll('#hits, [data-hits]')) target.textContent = hits;
  document.querySelector('[data-rest]').textContent = clients.length - hits;
});

// 文档代码块的复制按钮。非安全上下文没有剪贴板接口，此时不显示。
const guide = document.querySelector('.guide main');
if (guide && navigator.clipboard) {
  for (const block of guide.querySelectorAll('.code')) {
    const button = document.createElement('button');
    button.type = 'button';
    button.textContent = guide.dataset.copy;
    button.addEventListener('click', async () => {
      await navigator.clipboard.writeText(block.querySelector('code').textContent);
      button.textContent = guide.dataset.copied;
      setTimeout(() => { button.textContent = guide.dataset.copy; }, 1500);
    });
    block.append(button);
  }
}
