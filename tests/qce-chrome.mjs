import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { withChrome } from './chrome.mjs';

const [url, home, phase] = process.argv.slice(2);

await withChrome(join(home, 'chrome-qce-' + phase), async ({ send, evaluate, wait, click }) => {
  await send('Page.navigate', { url });
  await wait('document.body.dataset.platform === "macos"', 'macOS UI initialization');
  if (phase !== 'qr_preview') {
    await wait('document.querySelector("#qceTriggerText")?.textContent.includes("运行中")', 'QCE running status');
  }

  if (phase === 'qr_preview') {
    await wait(`(() => {
      const pop = document.querySelector('#qcePop');
      const trig = document.querySelector('#qceTrigger');
      const box = document.querySelector('#qceQrBox');
      const img = document.querySelector('#qceQrImg');
      if (!pop || pop.style.display === 'none' || pop.offsetWidth <= 0) return false;
      if (!trig || !trig.classList.contains('open')) return false;
      if (!box || box.style.display === 'none' || box.offsetWidth <= 0) return false;
      if (!img || !img.complete || img.naturalWidth <= 0) return false;
      const src = img.getAttribute('src') || '';
      return src.includes('/api/qce/qr?v=');
    })()`, 'inline QR preview auto-open and image load');

    const firstState = await evaluate(`(() => ({
      src: document.querySelector('#qceQrImg')?.getAttribute('src') || '',
      cap: document.querySelector('#qceQrCap')?.textContent || '',
      subDisplay: document.querySelector('#qceQrSub')?.style.display || '',
      subText: document.querySelector('#qceQrSub')?.textContent || '',
      jobText: document.querySelector('#qceJob')?.textContent || '',
    }))()`);
    assert.ok(firstState.src.includes('/api/qce/qr?v='), firstState);
    assert.ok(firstState.cap.includes('请用手机 QQ 扫码登录'), firstState);
    assert.notEqual(firstState.subDisplay, 'none', firstState);
    assert.equal(firstState.subText.trim(), '原快登凭据已失效，需手机重扫一次', firstState);
    assert.equal(firstState.jobText.includes('/qrcode.png'), false, firstState);

    // Manual close must NOT be overridden on subsequent status polls for the same qr_mtime
    await click('#qceTrigger');
    await wait('document.querySelector("#qcePop").style.display === "none"', 'manual QR popup close');
    await delay(1100);
    const stayedClosed = await evaluate('document.querySelector("#qcePop").style.display === "none"');
    assert.equal(stayedClosed, true, 'manually closed QR popup must stay closed for same qr_mtime');

    // Notify Python to bump qrcode.png (new image & mtime) -> must auto-reopen with new ?v=
    await writeFile(join(home, 'qr_ready_refresh.flag'), '1');
    await wait(`(() => {
      const pop = document.querySelector('#qcePop');
      const trig = document.querySelector('#qceTrigger');
      const box = document.querySelector('#qceQrBox');
      const img = document.querySelector('#qceQrImg');
      const src = img?.getAttribute('src') || '';
      return pop && pop.style.display !== 'none' && pop.offsetWidth > 0
        && trig && trig.classList.contains('open')
        && box && box.style.display !== 'none' && box.offsetWidth > 0
        && src.includes('/api/qce/qr?v=') && src !== ${JSON.stringify(firstState.src)}
        && img.complete && img.naturalWidth > 0;
    })()`, 'refreshed QR code auto-reopen and image reload');

    // Notify Python to activate QCE online -> QR box must hide and popup must auto-close
    await writeFile(join(home, 'qr_ready_activate.flag'), '1');
    await wait(`(() => {
      const pop = document.querySelector('#qcePop');
      const trig = document.querySelector('#qceTrigger');
      const box = document.querySelector('#qceQrBox');
      const img = document.querySelector('#qceQrImg');
      return box && box.style.display === 'none'
        && (!img || !img.hasAttribute('src'))
        && pop && pop.style.display === 'none'
        && trig && !trig.classList.contains('open');
    })()`, 'QR box hidden and popup auto-closed after login', 20000);
    console.log('PASS Chrome inline QCE QR preview auto-open, reload, manual-close persistence, and auto-close');
    return;
  }

  if (phase === 'skipped') {
    await click('#qceTrigger');
    await wait('document.querySelector("#qcePop").offsetWidth > 0', 'QCE menu open');
    await click('#btnQceUpdate');
    await wait('document.querySelector("#syncHint").textContent.includes("一键更新完成")', 'skipped update finished');
    const modalVisible = await evaluate('document.querySelector("#choiceModal").style.display !== "none"');
    const modalTitle = await evaluate('document.querySelector("#choiceTitle")?.textContent || ""');
    assert.equal(modalVisible, false, 'skipped group must NOT show choiceModal: ' + modalTitle);
    console.log('PASS Chrome QCE quiet group skipped does not trigger failure alert');
    return;
  }

  if (phase === 'unavailable') {
    await click('#qceTrigger');
    await wait('document.querySelector("#qcePop").offsetWidth > 0', 'QCE menu open');
    await click('#btnQceUpdate');
    await wait('document.querySelector("#syncHint").textContent.includes("一键更新完成")', 'unavailable update finished');
    await wait('document.querySelector("#choiceModal").style.display === "flex"', 'unavailable group shows choiceModal failure alert');
    const modalTitle = await evaluate('document.querySelector("#choiceTitle")?.textContent || ""');
    const modalBody = await evaluate('document.querySelector("#choiceBody")?.textContent || ""');
    assert.equal(modalTitle, '部分群没有导出成功', modalTitle);
    assert.ok(modalBody.includes('999888'), modalBody);
    console.log('PASS Chrome QCE unavailable group status triggers failure alert');
    return;
  }

  if (phase === 'modal_backfill') {
    await evaluate('openQceSettings()');
    await wait('document.querySelector("#qceModal").style.display === "flex"', 'QCE modal open');
    await wait('!!document.querySelector("#grpList input[data-code=\'910003\']")', 'group checkboxes loaded');
    // Uncheck 910002, check 910003, set days=7, enable friends & check 910020, do NOT click Save!
    await evaluate(`(() => {
      const g2 = document.querySelector("#grpList input[data-code='910002']");
      if (g2.checked) g2.click();
      const g3 = document.querySelector("#grpList input[data-code='910003']");
      if (!g3.checked) g3.click();
      const days = document.querySelector("#qceNewDays");
      days.value = "7";
      days.dispatchEvent(new Event("change"));
      const inc = document.querySelector("#qceIncludeFriends");
      if (!inc.checked) inc.click();
    })()`);
    await wait('!!document.querySelector("#friendList input[data-code=\'910020\']")', 'friend checkboxes loaded');
    await evaluate(`(() => {
      const f20 = document.querySelector("#friendList input[data-code='910020']");
      if (!f20.checked) f20.click();
    })()`);
    // Click modal backfill directly without clicking Save first
    await click('#btnModalBackfill');
    await wait('document.querySelector("#qceModal").style.display === "none"', 'modal closed after backfill click');
    await wait('document.querySelector("#syncHint").textContent.includes("一键更新完成")', 'modal backfill finished', 35000);
    console.log('PASS Chrome #btnModalBackfill auto-saves modified groups, friends, and days before running backfill');
    return;
  }

  if (phase === 'storage_trim') {
    await evaluate('openQceSettings()');
    await wait('document.querySelector("#qceModal").style.display === "flex"', 'QCE modal open');
    await wait('!!document.querySelector("#btnTrimResourcesLog") && document.querySelector("#btnTrimResourcesLog").offsetWidth > 0', 'resources.jsonl warning and trim button visible');
    await click('#btnTrimResourcesLog');
    await wait('document.querySelector("#syncHint").textContent.includes("清理") || document.querySelector("#syncHint").textContent.includes("resources.jsonl")', 'trim feedback shown');
    await wait('!document.querySelector("#btnTrimResourcesLog") || document.querySelector("#btnTrimResourcesLog").offsetWidth === 0', 'resources.jsonl warning cleared after trim');
    console.log('PASS Chrome QCE modal surfaces resources.jsonl redline warning and trims via button');
    return;
  }

  if (phase === 'modal_recleanse') {
    await evaluate('openQceSettings()');
    await wait('document.querySelector("#qceModal").style.display === "flex"', 'QCE modal open');
    await wait('!!document.querySelector("#grpList input[data-code=\'910003\']")', 'group checkboxes loaded');
    await wait('!!document.querySelector("#btnModalRecleanse")', 'recleanse button visible');
    await evaluate(`(() => {
      const g2 = document.querySelector("#grpList input[data-code='910002']");
      if (g2.checked) g2.click();
      const g3 = document.querySelector("#grpList input[data-code='910003']");
      if (!g3.checked) g3.click();
    })()`);
    await click('#btnModalRecleanse');
    await wait('document.querySelector("#qceModal").style.display === "none"', 'modal closed after recleanse click');
    await wait('document.querySelector("#syncHint").textContent.includes("一键更新完成")', 'modal recleanse finished');
    console.log('PASS Chrome #btnModalRecleanse auto-saves settings and runs transactional recleanse');
    return;
  }

  throw new Error('Unknown phase: ' + phase);
});
