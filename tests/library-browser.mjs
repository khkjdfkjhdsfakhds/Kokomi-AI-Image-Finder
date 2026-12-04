import assert from 'node:assert/strict';
import { join } from 'node:path';
import { withChrome } from './chrome.mjs';

const [url, home, slice] = process.argv.slice(2);
await withChrome(join(home, 'chrome'), async ({ send, evaluate, wait, click }) => {
  await send('Page.navigate', { url });
  if (slice === '--qq-privacy') {
    await wait('document.querySelector("#guideModal").style.display === "flex"', 'first-run guide');
    await click('#guideBody button[onclick=\'guideGo("qq")\']');
    await wait(`document.querySelector('#guideFoot button[onclick="guidePickQqRoot()"]') !== null`, 'QQ discovery results');
    const guidance = await evaluate('document.querySelector("#guideBody").textContent');
    assert.match(guidance, /权限.*QQ/);
    assert.match(guidance, /~\/Library\/Containers\/com\.tencent\.qq/);
    assert.match(guidance, /完全磁盘访问权限/);
    assert.doesNotMatch(guidance, /存储管理|Tencent Files/);
    const settings = '#qqFullDiskAccess';
    assert.equal(await evaluate(`document.querySelector('${settings}')?.textContent`),
      '打开完全磁盘访问权限设置', 'Full Disk Access Settings button');
    await click(settings);
    console.log('PASS macOS QQ onboarding explains the blocked container and Full Disk Access');
    return;
  }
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
  await evaluate(`(() => {
    window.__gridClearedDuringSwitch = false;
    const obs = new MutationObserver(() => {
      if (document.querySelectorAll("#grid .card").length === 0 &&
          document.querySelector("#emptyHint")?.style.display === "block") {
        window.__gridClearedDuringSwitch = true;
      }
    });
    obs.observe(document.querySelector("#grid"), { childList: true });
  })()`);
  await click('#ffTrigger');
  await click('.ff-item[title$="测试库乙"]');
  await wait('document.querySelector("#folderInput").value.endsWith("测试库乙") && !isScanning', 'second library');
  assert.equal(await evaluate('window.__gridClearedDuringSwitch'), true, 'switching library must clear stale cards');
  await click('#ffTrigger');
  await click('.ff-item[title$="测试库甲"]');
  await wait('document.querySelector("#promptInput").value === "青空" && document.querySelector("#sideTitle").textContent === "角色.png"', 'restored search and selection after library switch');
  await send('Page.reload');
  await wait('document.querySelector("#promptInput")?.value === "青空" && document.querySelector("#sideTitle")?.textContent === "角色.png"', 'restored search and selection after browser reload');
  console.log('PASS Chrome saved preset, library switch and reload restored search and selected image');
}, slice === '--qq-privacy' ? ['--use-mock-keychain'] : []);
