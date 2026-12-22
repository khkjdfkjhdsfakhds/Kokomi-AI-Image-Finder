import assert from 'node:assert/strict';
import { join } from 'node:path';
import { withChrome } from './chrome.mjs';

const args = process.argv.slice(2);
if (args[0] === '--release') {
  const [url, home, expectedCountText] = args.slice(1);
  const expectedCount = Number(expectedCountText || 0);
  await withChrome(join(home, 'chrome-release'), async ({ send, evaluate, wait, click }) => {
    await send('Page.navigate', { url });
    await wait('document.body?.dataset?.platform === "macos"', 'macOS UI initialization');
    await wait('!isScanning && document.querySelectorAll("#grid .card").length >= ' + expectedCount, 'release grid cards');
    await wait('Array.from(document.querySelectorAll("#grid .thumb-box img")).every(img => img.complete && img.naturalWidth > 0)', 'release thumbnails');
    await click('#grid .card[data-id]');
    await wait('!!selectedItem && document.querySelector("#sideImg")?.complete && document.querySelector("#sideImg")?.naturalWidth > 0', 'release side image');
    const meta = await evaluate('document.querySelector("#sideMeta")?.textContent || ""');
    assert.ok(meta.includes('生成工具：'), `expected populated sideMeta in release mode: ${meta}`);
    console.log('PASS packaged Chrome release smoke render, thumbnails, and side panel');
  });
  process.exit(0);
}

const [url, home, secondLibrary, dropped] = args;
await withChrome(join(home, 'chrome'), async ({ send, evaluate, wait, click }) => {
  const key = async (key, code, windowsVirtualKeyCode) => {
    for (const type of ['keyDown', 'keyUp']) await send('Input.dispatchKeyEvent', { type, key, code, windowsVirtualKeyCode });
  };
  const card = async name => {
    await wait(`currentItems.some(item => item.name === ${JSON.stringify(name)})`, name + ' in grid');
    const id = await evaluate(`currentItems.find(item => item.name === ${JSON.stringify(name)}).id`);
    return `#grid .card[data-id="${id}"]`;
  };

  await send('Page.navigate', { url });
  await wait('document.body.dataset.platform === "macos"', 'macOS UI initialization');
  await wait('document.querySelector("#btnTiefsee").textContent.includes("绑定看图应用")', 'macOS viewer binding');
  assert.match(await evaluate('document.querySelector(\'button[onclick*="revealSelected"]\').title'), /Finder/);
  await wait('document.querySelector("#guideModal").style.display === "flex" && document.querySelector("#guideTitle").textContent.includes("选择要整理")', 'first-run onboarding');
  await click('#guideBody button[onclick=\'guideGo("qq")\']');
  await wait('document.querySelector("#guideBody").textContent.includes("macOS QQ 容器")', 'mock NTQQ container');
  await click('#guideFoot .primary');
  await wait('document.querySelector("#guideTitle").textContent.includes("选择要导入")', 'account selection');
  await click('#guideFoot .primary');
  await wait('document.querySelector("#guideTitle").textContent.includes("导入哪些月份") && document.querySelector("#guideBody").textContent.includes("2026-11")', 'month selection');
  await click('#guideFoot .primary');
  await click('#btnScan');
  await wait('document.querySelectorAll("#grid .card").length === 5 && Array.from(document.querySelectorAll("#grid .thumb-box img")).every(img => img.complete && img.naturalWidth > 0)', 'scanned thumbnails');
  console.log('PASS packaged Chrome onboarding, synthetic NTQQ scan and five loaded thumbnails');

  const character = await card('角色.png');
  await click(character);
  await wait('document.querySelector("#sideDetail").textContent.includes("red coat") && document.querySelector("#sideDetail").textContent.includes("A5")', 'NovelAI character prompts and position');
  await wait('document.querySelector("#sideMeta").textContent.includes("512 × 512")', 'side panel W x H dimensions');
  assert.ok(await evaluate('!!document.querySelector("#sourceFilter option[value=anim]")'), 'anim source option');
  assert.equal(await evaluate('document.querySelector("#sideDetail details.dfold").open'), false);
  await click(await card('long.png'));
  await wait('document.querySelector("#sideDetail .dtok.over")?.textContent.includes("520 tok")', 'red T5 over-limit indicator');
  await click(await card('comfy.png'));
  await wait('document.querySelector("#sideDetail .dtok")?.title.includes("CLIP")', 'CLIP token badge');
  console.log('PASS packaged Chrome prompt panel, W x H dimensions, collapsed negative, character position, T5 over-limit and CLIP');

  await click(character);
  await key('Enter', 'Enter', 13);
  await wait('lbOpen && document.querySelector("#lbImg").naturalWidth > 0 && lbView.natW > 0', 'lightbox image');
  await wait('document.querySelector("#lbRes")?.textContent === "512 × 512"', 'lightbox W x H dimensions');
  assert.ok(await evaluate('!!document.querySelector("#lbTomatoCopy") && !!document.querySelector("#lbTomatoFix")'), 'lightbox Tomato copy & unscramble actions');
  const zoom = await evaluate('lbView.scale');
  const center = await evaluate('(() => { const r = document.querySelector("#lbStage").getBoundingClientRect(); return {x: r.x + r.width / 2, y: r.y + r.height / 2}; })()');
  await send('Input.dispatchMouseEvent', { type: 'mouseWheel', ...center, deltaX: 0, deltaY: -140 });
  await wait(`lbView.scale > ${zoom}`, 'mouse-wheel zoom');
  const xBefore = await evaluate('lbView.tx');
  await send('Input.dispatchMouseEvent', { type: 'mousePressed', ...center, button: 'left', buttons: 1, clickCount: 1 });
  await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: center.x + 28, y: center.y + 12, button: 'left', buttons: 1 });
  await send('Input.dispatchMouseEvent', { type: 'mouseReleased', x: center.x + 28, y: center.y + 12, button: 'left', buttons: 0, clickCount: 1 });
  await wait(`lbView.tx !== ${xBefore}`, 'drag pan');
  const previous = await evaluate('selectedItem.id');
  const index = await evaluate('currentItems.findIndex(item => item.id === selectedItem.id)');
  assert.ok(index >= 0);
  await (index > 0 ? key('ArrowLeft', 'ArrowLeft', 37) : key('ArrowRight', 'ArrowRight', 39));
  await wait(`selectedItem.id !== ${previous}`, 'lightbox arrow paging');
  await click('#lbStar');
  await wait('document.querySelector("#lbStar").classList.contains("active")', 'lightbox star persisted');
  await key('Escape', 'Escape', 27);
  await wait('!lbOpen', 'lightbox closure');

  const data = { items: [], files: [dropped], dragOperationsMask: 1 };
  for (const type of ['dragEnter', 'dragOver', 'drop'])
    await send('Input.dispatchDragEvent', { type, x: 240, y: 300, data });
  await wait('dropMode && lbOpen && selectedItem.name === "包外拖入.png"', 'drag-in inspection');
  await wait('document.querySelector("#sideDetail").textContent.includes("独立拖入")', 'ad-hoc dropped metadata');
  assert.equal(await evaluate('currentItems.length'), 5);
  await key('Escape', 'Escape', 27);
  console.log('PASS packaged Chrome lightbox zoom, drag-pan, arrow paging, star and ad-hoc drag-in');

  const firstLibrary = await evaluate('document.querySelector("#folderInput").value');
  await evaluate(`(() => { const field = document.querySelector('#folderInput'); field.value = ${JSON.stringify(secondLibrary)}; field.focus(); })()`);
  await key('Enter', 'Enter', 13);
  await wait(`!isScanning && lastScannedFolder === ${JSON.stringify(secondLibrary)} &&
    document.querySelector('#sourceFilter').value === 'meta' && currentItems.length === 0`, 'fresh library defaults to metadata');
  await evaluate(`(() => {
    const source = document.querySelector('#sourceFilter');
    source.value = 'all';
    source.dispatchEvent(new Event('change'));
  })()`);
  await wait('currentItems.length === 1 && currentItems[0].name === "plain.png"', 'all sources shows the plain image');
  await click('#ffTrigger');
  await click(`.ff-item[title=${JSON.stringify(firstLibrary)}]`);
  await wait('currentItems.length === 5 && currentItems.filter(item => item.starred).length === 1', 'saved library switch and star persistence');
  await wait('document.querySelectorAll("#grid .card.starred").length === 1', 'always-on starred border class');

  await evaluate('openGuide("qce")');
  await wait('document.querySelector("#guideBody").textContent.includes("launcher-user.sh") && document.querySelector("#guideBody").textContent.includes("完全退出桌面 QQ")', 'macOS QCE setup guidance');
  await evaluate('openQceSettings()');
  await wait('document.querySelector("#qceModal details").open && document.querySelector("#qceModal").style.display === "flex"', 'macOS export-directory settings');
  console.log('PASS packaged Chrome multi-library switching, persistent star, Finder and macOS QCE controls');
});
