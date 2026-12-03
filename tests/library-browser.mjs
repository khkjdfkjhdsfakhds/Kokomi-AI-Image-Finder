import { join } from 'node:path';
import { withChrome } from './chrome.mjs';

const [url, home] = process.argv.slice(2);
await withChrome(join(home, 'chrome'), async ({ send, evaluate, wait, click }) => {
  await send('Page.navigate', { url });
  await wait('document.querySelectorAll("#grid .card").length === 5', 'first library grid');
  const card = '#grid .card[data-id]';
  await evaluate(`(() => {
    const input = document.querySelector('#promptInput');
    input.value = '青空';
    input.dispatchEvent(new Event('input'));
  })()`);
  await wait('document.querySelectorAll("#grid .card").length === 1', 'Chinese search');
  await evaluate(`(() => {
    const select = document.querySelector('#presetSelect');
    select.value = '__save'; select.dispatchEvent(new Event('change'));
  })()`);
  await wait('!!document.querySelector("#choiceBody input[data-fid=name]")', 'save preset dialog');
  await evaluate(`document.querySelector('#choiceBody input[data-fid=name]').value = '青空组合'`);
  await click('#choiceFoot button.primary');
  await wait('document.querySelector("#presetSelect").textContent.includes("青空组合")', 'saved preset');
  await evaluate(`(() => {
    const input = document.querySelector('#promptInput');
    input.value = ''; input.dispatchEvent(new Event('input'));
  })()`);
  await wait('document.querySelectorAll("#grid .card").length === 5', 'unfiltered results');
  await evaluate(`(() => {
    const select = document.querySelector('#presetSelect');
    select.value = '0'; select.dispatchEvent(new Event('change'));
  })()`);
  await wait('document.querySelectorAll("#grid .card").length === 1', 'saved preset results');
  await click(card);
  await wait('document.querySelector("#sideTitle").textContent === "角色.png"', 'selection');
  await click('#ffTrigger');
  await click('.ff-item[title$="测试库乙"]');
  await wait('document.querySelector("#folderInput").value.endsWith("测试库乙") && !isScanning', 'second library');
  await click('#ffTrigger');
  await click('.ff-item[title$="测试库甲"]');
  await wait('document.querySelector("#promptInput").value === "青空" && document.querySelector("#sideTitle").textContent === "角色.png"', 'restored search and selection after library switch');
  await send('Page.reload');
  await wait('document.querySelector("#promptInput")?.value === "青空" && document.querySelector("#sideTitle")?.textContent === "角色.png"', 'restored search and selection after browser reload');
  console.log('PASS Chrome saved preset, library switch and reload restored search and selected image');
});
