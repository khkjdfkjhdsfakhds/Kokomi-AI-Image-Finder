import assert from 'node:assert/strict';
import { join } from 'node:path';
import { withChrome } from './chrome.mjs';

const [url, home, scrambled, ordinary, disguised] = process.argv.slice(2);
await withChrome(join(home, 'chrome'), async ({ send, evaluate, wait, click }) => {
  await send('Page.navigate', { url });
  await wait('document.querySelectorAll("#grid .card").length >= 2 && currentItems.some(item => item.name === "隐写.jpg")', 'library grid');
  const gridCount = await evaluate('currentItems.length');
  const id = await evaluate('currentItems.find(item => item.name === "隐写.jpg").id');
  const selector = `#grid .card[data-id="${id}"]`;
  await click(selector);
  await wait(`dragInfoCache.has(${id})`, 'drag-out metadata');
  const download = await evaluate(`(() => {
    const card = document.querySelector(${JSON.stringify(selector)});
    const data = new DataTransfer();
    card.dispatchEvent(new DragEvent('dragstart', { bubbles: true, dataTransfer: data }));
    card.dispatchEvent(new DragEvent('dragend', { bubbles: true, dataTransfer: data }));
    return data.getData('DownloadURL');
  })()`);
  assert.ok(download.startsWith('image/png:隐写.png:'), download);
  const response = await fetch(download.slice('image/png:隐写.png:'.length));
  assert.ok(response.ok && response.headers.get('content-disposition').startsWith('attachment;'));
  const { readFile } = await import('node:fs/promises');
  assert.deepEqual(Buffer.from(await response.arrayBuffer()), await readFile(disguised));

  const data = { items: [], files: [scrambled, ordinary], dragOperationsMask: 1 };
  for (const type of ['dragEnter', 'dragOver', 'drop'])
    await send('Input.dispatchDragEvent', { type, x: 240, y: 300, data });
  await wait('dropMode && dropList.length === 2 && selectedItem.untomato', 'two-file Chrome drop with Tomato restoration');
  await wait('document.querySelector("#lightbox").classList.contains("with-info") && document.querySelector("#sideDetail").textContent.includes("test character")', 'recovered prompt in open sidebar');
  await send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'ArrowRight', code: 'ArrowRight', windowsVirtualKeyCode: 39 });
  await send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'ArrowRight', code: 'ArrowRight', windowsVirtualKeyCode: 39 });
  await wait('dropIdx === 1 && document.querySelector("#lightbox").classList.contains("with-info")', 'arrow paging keeps drop no-meta sidebar open by default');
  await click('#lbInfoBtn');
  await wait('!document.querySelector("#lightbox").classList.contains("with-info") && localStorage.getItem("tf_drop_nometa_info") === "0"', 'closing no-meta sidebar remembers preference');
  await send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'ArrowLeft', code: 'ArrowLeft', windowsVirtualKeyCode: 37 });
  await send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'ArrowLeft', code: 'ArrowLeft', windowsVirtualKeyCode: 37 });
  await wait('dropIdx === 0 && document.querySelector("#lightbox").classList.contains("with-info") && !document.querySelector("#lbNoMetaHint").classList.contains("show")', 'metadata image reopens sidebar and hides hint');
  await send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'ArrowRight', code: 'ArrowRight', windowsVirtualKeyCode: 39 });
  await send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'ArrowRight', code: 'ArrowRight', windowsVirtualKeyCode: 39 });
  await wait('dropIdx === 1 && !document.querySelector("#lightbox").classList.contains("with-info") && document.querySelector("#lbNoMetaHint").classList.contains("show") && document.querySelector("#lbNoMetaHint").textContent.includes("无元数据")', 'returning to no-meta image keeps remembered closed state and shows hint');
  assert.equal(await evaluate('currentItems.length'), gridCount);
  console.log('PASS real Chrome multi-file drop, recovered sidebar, no-meta hint preference, arrow navigation and metadata-bearing DownloadURL');
});
