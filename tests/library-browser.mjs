import assert from 'node:assert/strict';
import { copyFileSync } from 'node:fs';
import { join } from 'node:path';
import { withChrome } from './chrome.mjs';

const [url, home, scrollLibOrSlice, newImageSrc] = process.argv.slice(2);
const slice = scrollLibOrSlice === '--qq-privacy' ? '--qq-privacy' : '';
const scrollLib = slice ? '' : scrollLibOrSlice;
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
  assert.ok(await evaluate('!!document.querySelector("#promptInput + .clr-x") && !!document.querySelector("#qqInput + .clr-x")'), 'clear buttons inside clr-wrap');
  assert.notEqual(await evaluate('getComputedStyle(document.querySelector("#promptInput + .clr-x")).display'), 'none', 'prompt clear button visible when non-empty');
  await click('#promptInput + .clr-x');
  await wait('document.querySelector("#promptInput").value === "" && document.querySelectorAll("#grid .card").length === 5', 'clear button resets prompt and grid');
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
  if (scrollLib && newImageSrc) {
    await evaluate(`(() => {
      const f = document.querySelector('#folderInput');
      f.value = ${JSON.stringify(scrollLib)};
      startScan();
    })()`);
    await wait('currentItems.length === 36 && !isScanning && document.querySelectorAll("#grid .card").length === 36', 'scroll library scanned');
    await wait('document.querySelector(".gallery-wrap").scrollHeight > document.querySelector(".gallery-wrap").clientHeight + 120', 'scrollable gallery');
    const anchor = await evaluate(`(() => {
      const wrap = document.querySelector('.gallery-wrap');
      wrap.scrollTop = Math.min(wrap.scrollHeight - wrap.clientHeight, 260);
      const wt = wrap.getBoundingClientRect().top;
      for (const el of document.querySelectorAll('#grid .card')) {
        const r = el.getBoundingClientRect();
        if (r.top > wt + 10) return { id: el.dataset.id, off: r.top - wt, scrollTop: wrap.scrollTop };
      }
      return null;
    })()`);
    assert.ok(anchor && anchor.scrollTop >= 120, 'scrolled down before live update');
    copyFileSync(newImageSrc, join(scrollLib, '实时新图.png'));
    await wait('currentItems.some(item => item.name === "实时新图.png")', 'watcher delivered live new image');
    const after = await evaluate(`(() => {
      const wrap = document.querySelector('.gallery-wrap');
      const el = document.querySelector('#grid .card[data-id="' + ${JSON.stringify(anchor.id)} + '"]');
      return {
        scrollTop: wrap.scrollTop,
        off: el ? el.getBoundingClientRect().top - wrap.getBoundingClientRect().top : null
      };
    })()`);
    assert.ok(after.scrollTop >= 100 && after.off !== null && Math.abs(after.off - anchor.off) <= 3,
      `scroll position not preserved after live update: before=${JSON.stringify(anchor)}, after=${JSON.stringify(after)}`);
  }
  console.log('PASS Chrome saved preset, clear buttons, library switch, reload and live-update scroll preservation');
}, slice === '--qq-privacy' ? ['--use-mock-keychain'] : []);
