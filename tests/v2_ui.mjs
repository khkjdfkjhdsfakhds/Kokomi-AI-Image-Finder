import assert from 'node:assert/strict';
import { readFileSync, readdirSync, writeFileSync, renameSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { withChrome } from './chrome.mjs';

const [url, home] = process.argv.slice(2);
if (process.argv[4] === '--tomato') {
  await withChrome(join(home, 'chrome-tomato'), async ({ send, evaluate, wait, navigate }) => {
    await send('Page.addScriptToEvaluateOnNewDocument', { source: "localStorage.setItem('tf_tip_lan_v1', '1')" });
    await navigate(url);
    await wait('!isScanning && !firstLoadPending && document.querySelector("#sourceFilter")', 'Tomato library ready');
    await evaluate(`(() => {
      const source = document.querySelector('#sourceFilter');
      source.value = 'tomato';
      source.dispatchEvent(new Event('change'));
    })()`);
    await wait("facetCache.get('tomato')?.families?.some(f => f.family === 'NAI V4.5 Curated')", 'recovered model facets');
    assert.equal(await evaluate("document.querySelector('#modelFilter').disabled"), false);
    assert.ok(await evaluate("Array.from(document.querySelector('#modelFilter').options).some(o => o.value === 'NAI V4.5 Curated')"));
    assert.ok(await evaluate("currentItems.some(i => i.name === 'recovered.png' && i.source === 'novelai')"));
  });
  console.log('PASS A8 selecting Tomato enables recovered Layer 2 model options');
  process.exit(0);
}
const config = await (await fetch(url + '/api/config')).json();
const ai = config.folder_favs.find(f => f.path === join(home, 'ai'));
const seed = {
  ['tf_library_state:' + join(home, 'novelai')]: { folder: join(home, 'novelai'), source: 'novelai' },
  ['tf_library_state:id:' + ai.library_id]: { library_id: ai.library_id, source: 'ai' },
  tf_last_state: { folder: join(home, 'all'), source: 'all' }
};
await withChrome(join(home, 'chrome'), async ({ send, evaluate, wait, click, navigate }) => {
  await send('Page.addScriptToEvaluateOnNewDocument', { source: `
    if (!sessionStorage.seeded) {
      Object.entries(${JSON.stringify(seed)}).forEach(([key, value]) => localStorage.setItem(key, JSON.stringify(value)));
      localStorage.setItem('tf_tip_lan_v1', '1');
      sessionStorage.seeded = '1';
    }
    window.requests = [];
    const realFetch = window.fetch.bind(window);
    window.fetch = async (route, init) => {
      requests.push([route, init?.body ? JSON.parse(init.body) : null]);
      if (route === '/api/pick_export_dir') return Response.json({ path: ${JSON.stringify(join(home, 'export'))} });
      if (route === '/api/open_filtered_tiefsee') return Response.json({ ok: true, viewer_app: 'Preview', total: 2 });
      if (route === '/api/takoma_import') return Response.json({
        copied: true, focused: true, opened: false, clipboard_intact: true, hint: '在 Takoma 按 ⌘V'
      });
      if (route === '/api/autostart' && init?.method === 'POST')
        return Response.json({ error: '已安装的应用受到保护', enabled: false });
      const response = await realFetch(route, init);
      if (route === '/api/lan/status' && sessionStorage.ask) {
        const status = await response.json();
        return Response.json({ ...status, ask: { ask_at: Date.now(), ask_seq: Number(sessionStorage.ask),
          unconsumed: true, ask_name: 'Fixture phone' } });
      }
      return response;
    };
  ` });
  await navigate(url);
  await wait('document.querySelectorAll("#grid .card").length === 1 && !isScanning', 'first library loaded');
  const setSource = source => evaluate(`(() => {
    const select = document.querySelector('#sourceFilter');
    select.value = ${JSON.stringify(source)};
    select.dispatchEvent(new Event('change'));
  })()`);
  for (const source of ['all', 'ai', 'novelai', 'fresh']) {
    if (source !== 'all') {
      const folder = JSON.stringify(join(home, source));
      await evaluate(`switchFolderFav(folderFavs.findIndex(f => f.path === ${folder}))`);
      await wait(`lastScannedFolder === ${folder} && !isScanning && !firstLoadPending && document.querySelector('#grid .card')`, 'library switched');
    }
    assert.equal(await evaluate('document.querySelector("#sourceFilter").value'), source === 'fresh' ? 'meta' : source);
  }
  assert.equal(await evaluate("localStorage.getItem('tf_src_meta')"), '1');
  assert.equal(await evaluate("document.querySelector('#btnDateGroup').classList.contains('active')"), false);
  const scanStatus = () => evaluate('api("/api/scan_status")');
  await wait('api("/api/scan_status").then(s => !s.reconciling && !s.scanning)', 'fresh library settled');
  const before = await scanStatus();
  const scans = await evaluate("requests.filter(([route]) => route === '/api/scan').length");
  for (const source of ['all', 'ai', 'novelai', 'meta']) {
    await setSource(source);
    await wait(`requests.some(([route, body]) => route === '/api/query' && body.source === ${JSON.stringify(source)})`, 'source query sent');
  }
  assert.equal(await evaluate("requests.filter(([route]) => route === '/api/scan').length"), scans);
  const after = await scanStatus();
  assert.equal(after.scan_count ?? after.version, before.scan_count ?? before.version);
  await click('#viewTrigger');
  assert.equal(await evaluate("document.querySelector('#viewPop').style.display"), '');
  assert.equal(await evaluate("document.querySelector('#pageInputTop').value"), '1');
  await click('#viewTrigger');
  console.log('PASS legacy Library sources, fresh v2 defaults, zero source-switch scans, Display menu and top pagination');

  await click("#grid .card[data-id]");
  const selected = await evaluate('selectedItem.id');
  await evaluate('toggleStarSelected()');
  await wait('document.querySelector("#grid .card.active").classList.contains("starred")', 'star outline');
  assert.equal(await evaluate('getComputedStyle(document.querySelector("#grid .card.active"), "::after").borderTopStyle'), 'dashed');
  await click('#starScopeTrigger');
  await wait('document.querySelector("#starScopePop").textContent.includes("全部图库")', 'star scopes rendered');
  await evaluate(`setStarScope(${JSON.stringify(join(home, 'ai'))})`);
  await wait('currentItems.some(it => it.foreign || it.lib) && starOnly', 'foreign star query');
  await click('#btnStarOnly');
  await wait(`selectedItem?.id === ${selected} && !starOnly`, 'star view restores selection');

  for (const kind of ['same', 'prompt']) {
    await evaluate(`startSpecial(${JSON.stringify(kind)}, selectedItem)`);
    await wait('document.querySelector("#similarBar .sb-exit")', kind + ' browse');
    const wireKey = kind === 'same' ? 'same_image_to' : 'same_prompt_to';
    assert.ok(await evaluate(`requests.some(([route, body]) => route === '/api/query' && body.${wireKey} === ${selected})`));
    await click('#similarBar .sb-exit');
    await wait(`selectedItem?.id === ${selected} && !similarState`, kind + ' restores selection');
  }
  const rule = { name: 'Fixture rule', enabled: true, conditions: [{ field: 'positive', op: 'contains_any', value: 'blue hair' }] };
  await evaluate(`phSee(${JSON.stringify(rule)}, 'list')`);
  await wait('document.querySelector("#similarBar").textContent.includes("Fixture rule")', 'placeholder rule browse');
  assert.ok(await evaluate("requests.some(([route, body]) => route === '/api/query' && body.ph_rule?.name === 'Fixture rule')"));
  await evaluate('exitSimilar()');
  await wait(`selectedItem?.id === ${selected} && !similarState`, 'rule view restores selection');
  await click('#btnTakoma');
  await wait('document.body.textContent.includes("在 Takoma 按 ⌘V")', 'Takoma paste hint');

  await click('button[onclick="batchExport(false)"]');
  await click('#choiceFoot button.primary');
  await wait('document.body.textContent.includes("复制完成")', 'batch copy completed');
  assert.equal(readdirSync(join(home, 'export')).length, 2);
  assert.ok(await evaluate('requests.some(([route, body]) => route === "/api/batch_export" && body.manifest_id && body.same_one === false)'));
  await click('#tfMenu .js-browse-all');
  await wait('requests.some(([route, body]) => route === "/api/open_filtered_tiefsee" && body.manifest_id)', 'viewer gets target manifest');

  const arm = async () => {
    await click('#btnDeleteSelected');
    await wait('document.querySelector("#btnDeleteSelected").classList.contains("armed")', 'delete armed after target manifest');
    await delay(450);
  };
  await arm();
  assert.equal((await scanStatus()).trash_count, 0);
  await click('#btnDeleteSelected');
  await wait('api("/api/scan_status").then(s => s.trash_count === 1)', 'confirmed soft delete');
  assert.ok(await evaluate('requests.some(([route, body]) => route === "/api/delete_images" && body.manifest_id && body.expected_physical_count === 1)'));
  await setSource('trash');
  await wait('document.querySelector("#grid .trash-badge")', 'trash countdown');
  await click('#grid .card');
  await click('#sideTrash a');
  await wait('api("/api/scan_status").then(s => s.trash_count === 0)', 'restored');

  await setSource('meta');
  await wait('document.querySelector("#grid .card")', 'restored image visible');
  await click('#grid .card');
  const file = await evaluate('selectedItem.path');
  await arm();
  const replacement = join(home, 'replacement.png');
  writeFileSync(replacement, readFileSync(file));
  renameSync(replacement, file);
  await click('#btnDeleteSelected');
  await wait('document.body.textContent.includes("刷新列表后重新确认")', '409 shown to user');
  assert.equal((await scanStatus()).trash_count, 0);
  console.log('PASS star outline, Library scope, related views, Takoma hint, Trash, manifest and stale-target rejection');

  await click('#optTrigger');
  await click('#chkAutoStart');
  await wait('document.body.textContent.includes("已安装的应用受到保护") && !document.querySelector("#chkAutoStart").checked', 'launch at login refusal restored toggle');
  await evaluate('closeOptMenu(); openLanModal()');
  await wait('document.querySelector("#lanBody .lan-switch input")', 'Phone Access settings');
  await click('#lanBody .lan-switch input');
  await wait('document.querySelector("#lanBody .lan-code") && document.querySelector("#lanBody .lan-qr svg")', 'pairing code and QR');
  await evaluate('lanNewCode()');
  assert.ok(await evaluate('requests.some(([route]) => route === "/api/lan/pairing")'));
  await evaluate("closeLanModal(); sessionStorage.ask = '1'");
  await navigate(url + '/?lan=ask');
  await wait('document.querySelector("#pairAskModal").style.display === "flex"', 'pair ask deep link');
  await evaluate("closePairAsk(); sessionStorage.ask = '2'; window.dispatchEvent(new CustomEvent('kokomi:pair-ask'))");
  await wait('document.querySelector("#pairAskModal").style.display === "flex"', 'native pair ask event');
  const status = await evaluate('api("/api/lan/status")');
  const paired = await fetch(status.urls[0].replace(/\/$/, '') + '/api/lan/pair', {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ code: status.code })
  });
  assert.equal(paired.status, 200);
  await wait('document.querySelector("#pairAskModal").style.display === "none"', 'pair ask auto-closes');
  await evaluate('openLanModal()');
  await click('#lanBody .lan-dev button');
  await wait('api("/api/lan/status").then(s => s.devices.length === 0)', 'paired device removed');
  console.log('PASS Launch-at-Login guard UI, LAN QR/code and both pair-ask entry points');
});
