import assert from 'node:assert/strict';
import { copyFileSync, readdirSync, unlinkSync, utimesSync } from 'node:fs';
import { join } from 'node:path';
import { withChrome } from './chrome.mjs';

const [url, home, scrollLibOrSlice, newImageSrc, extraArg, arg5, arg6, arg7] = process.argv.slice(2);
const slice = (scrollLibOrSlice === '--qq-privacy' || scrollLibOrSlice === '--multi-account' || scrollLibOrSlice === '--per-library-filters' || scrollLibOrSlice === '--return-position' || scrollLibOrSlice === '--option-a-ui' || scrollLibOrSlice === '--t4-multi-ui' || scrollLibOrSlice === '--t5-slice4-p1' || scrollLibOrSlice === '--t5-slice4-p2' || scrollLibOrSlice === '--t9-timeline-ui' || scrollLibOrSlice === '--t10-item17-18' || scrollLibOrSlice === '--placeholder-ui') ? scrollLibOrSlice : '';
const scrollLib = slice ? '' : scrollLibOrSlice;
const singleFolderArg = slice === '--multi-account' ? newImageSrc : '';
const libBArg = slice === '--per-library-filters' ? extraArg : '';
await withChrome(join(home, 'chrome'), async ({ send, evaluate, wait, click, navigate, reload }) => {
  // Fixtures that predate the v2 defaults supply the source they used to open with.
  if (['', '--option-a-ui', '--placeholder-ui', '--t10-item17-18'].includes(slice)) {
    const cfg = await (await fetch(url + '/api/config')).json();
    const source = slice === '--option-a-ui' ? 'ai' : 'all';
    const key = 'tf_library_state:' + cfg.last_folder;
    const state = { folder: cfg.last_folder, source };
    await send('Page.addScriptToEvaluateOnNewDocument', { source: `
      if (!sessionStorage.seeded) {
        localStorage.setItem(${JSON.stringify(key)}, ${JSON.stringify(JSON.stringify(state))});
        if (${JSON.stringify(slice === '' && !!scrollLib)}) {
          const folder = ${JSON.stringify(scrollLib)};
          localStorage.setItem('tf_library_state:' + folder, JSON.stringify({ folder, source: 'all' }));
        }
        sessionStorage.seeded = '1';
      }
    ` });
  }
  const settlePageImages = async (label) => {
    // Masonry offsets depend on every thumbnail above the anchor, including offscreen ones.
    await evaluate("document.querySelectorAll('#grid .card img[loading=lazy]').forEach(img => { img.loading = 'eager'; })");
    await wait("Array.from(document.querySelectorAll('#grid .card img')).every(img => img.complete && img.naturalWidth > 0)", label);
    await evaluate('layoutMasonry()');
  };
  await navigate(url);
  if (slice === '--return-position') {
    const oriDir = newImageSrc;
    const targetName = extraArg;
    const stagedDir = arg5;
    const otherLib = arg6;
    await wait('currentItems.length === 24 && !isScanning && document.querySelectorAll("#grid .card").length === 24', 'initial page 1 of 60-image library');
    // Ensure masonry mode with fixed 3 columns so Page 2 has plenty of vertical scroll room
    await evaluate(`(() => {
      document.querySelector('#colsSelect').value = '3';
      document.querySelector('#colsSelect').dispatchEvent(new Event('change'));
    })()`);
    const scrollToTargetOnPage = async (pageNum, name, withSelect = true) => {
      await evaluate(`gotoPage(${pageNum})`);
      await wait(`currentPage === ${pageNum} && currentItems.some(x => x.name === ${JSON.stringify(name)}) && document.querySelectorAll("#grid .card").length === currentItems.length`, `page ${pageNum} rendered`);
      await settlePageImages('page images loaded');
      const pos = await evaluate(`(() => {
        const wrap = document.querySelector('.gallery-wrap');
        const idx = currentItems.findIndex(x => x.name === ${JSON.stringify(name)});
        if (idx < 0) return null;
        const it = currentItems[idx];
        const el = document.querySelector('#grid .card[data-id="' + it.id + '"]');
        if (!el) return null;
        if (${withSelect ? 'true' : 'false'}) selectCard(idx, el, true);
        else clearSelection();
        const wt = wrap.getBoundingClientRect().top;
        const targetOffset = 140;
        const curTop = el.getBoundingClientRect().top - wt;
        wrap.scrollTop = Math.max(0, Math.min(wrap.scrollHeight - wrap.clientHeight, wrap.scrollTop + curTop - targetOffset));
        const afterTop = el.getBoundingClientRect().top - wt;
        return { id: it.id, off: afterTop, scrollTop: wrap.scrollTop, page: currentPage };
      })()`);
      assert.ok(pos && pos.id > 0 && pos.scrollTop > 20, `expected scrolled target on page ${pageNum}: ${JSON.stringify(pos)}`);
      return pos;
    };
    const assertRestored = async (expectedPage, pos, label) => {
      await wait(`currentPage === ${expectedPage} && selectedItem && selectedItem.id === ${pos.id} && document.querySelector('#grid .card.active[data-id="${pos.id}"]')`, `${label}: page & selection restored`);
      await settlePageImages(`${label}: images settled`);
      const after = await evaluate(`(() => {
        const wrap = document.querySelector('.gallery-wrap');
        const el = document.querySelector('#grid .card[data-id="${pos.id}"]');
        return {
          page: currentPage,
          selectedId: selectedItem ? selectedItem.id : null,
          activeId: Number(document.querySelector('#grid .card.active')?.dataset.id || 0),
          off: el ? el.getBoundingClientRect().top - wrap.getBoundingClientRect().top : null,
          scrollTop: wrap.scrollTop
        };
      })()`);
      assert.equal(after.page, expectedPage, `${label}: page`);
      assert.equal(after.selectedId, pos.id, `${label}: selectedItem`);
      assert.equal(after.activeId, pos.id, `${label}: active card`);
      assert.ok(after.off !== null && Math.abs(after.off - pos.off) <= 4, `${label}: viewport offset expected=${pos.off}, actual=${after.off}`);
    };

    // 1. QQ badge click + clear
    let pos = await scrollToTargetOnPage(2, targetName);
    await click(`#grid .card[data-id="${pos.id}"] .qq-badge`);
    await wait('document.querySelector("#qqInput").value === "900000001" && currentPage === 1', 'QQ badge filtered');
    await click('#qqInput + .clr-x');
    await assertRestored(2, pos, 'QQ badge click + clear');

    // 2. QQ A -> QQ B -> clear (consecutive same-dimension switch preserves original entry snapshot)
    pos = await scrollToTargetOnPage(2, targetName);
    await click(`#grid .card[data-id="${pos.id}"] .qq-badge`);
    await wait('document.querySelector("#qqInput").value === "900000001" && currentPage === 1', 'QQ A filtered');
    await evaluate(`(() => {
      const inp = document.querySelector('#qqInput');
      inp.value = '900000002';
      inp.dispatchEvent(new Event('input', { bubbles: true }));
    })()`);
    await wait('document.querySelector("#qqInput").value === "900000002" && currentItems.length === 20', 'QQ B filtered');
    await click('#qqInput + .clr-x');
    await assertRestored(2, pos, 'QQ A -> QQ B -> clear');

    // 3. Model filter + clear
    pos = await scrollToTargetOnPage(2, targetName);
    await click(`#grid .card[data-id="${pos.id}"] .card-model`);
    await wait('document.querySelector("#modelFilter").value !== "" && currentPage === 1', 'Model filtered');
    await evaluate(`(() => {
      const m = document.querySelector('#modelFilter');
      m.value = '';
      m.dispatchEvent(new Event('change'));
    })()`);
    await assertRestored(2, pos, 'Model filter + clear');

    // 4. Group filter + clear
    await scrollToTargetOnPage(2, targetName);
    await click(`#grid .card[data-id="${pos.id}"]`);
    pos = await scrollToTargetOnPage(2, targetName);
    await evaluate(`(() => {
      const g = document.querySelector('#groupFilter');
      g.value = '800000001';
      g.dispatchEvent(new Event('change'));
    })()`);
    await wait('document.querySelector("#groupFilter").value === "800000001" && currentItems.length > 0 && currentPage === 1', 'Group filtered');
    await evaluate(`(() => {
      const g = document.querySelector('#groupFilter');
      g.value = '';
      g.dispatchEvent(new Event('change'));
    })()`);
    await assertRestored(2, pos, 'Group filter + clear');

    // 5. Similar search + exit
    await scrollToTargetOnPage(2, targetName);
    await click(`#grid .card[data-id="${pos.id}"]`);
    pos = await scrollToTargetOnPage(2, targetName);
    await evaluate('startSimilar(selectedItem)');
    await wait('!!similarState && !!document.querySelector("#similarBar .sb-exit") && currentPage === 1', 'Similar search active');
    await click('#similarBar .sb-exit');
    await assertRestored(2, pos, 'Similar search + exit');

    // 5b. Star-only toggle on/off (with and without selection)
    pos = await scrollToTargetOnPage(2, targetName);
    await click(`#grid .card[data-id="${pos.id}"] .star-badge`);
    await wait(`selectedItem && selectedItem.id === ${pos.id} && selectedItem.starred === true`, 'starred target card');
    await click('#btnStarOnly');
    await wait('starOnly === true && currentPage === 1 && currentItems.some(x => x.id === ' + pos.id + ')', 'star-only enabled');
    await click('#btnStarOnly');
    await assertRestored(2, pos, 'Star-only toggle on + off');

    // No-selection scroll-only restore across Star-only
    pos = await scrollToTargetOnPage(2, targetName, false);
    await click('#btnStarOnly');
    await wait('starOnly === true && currentPage === 1');
    await click('#btnStarOnly');
    await wait(`starOnly === false && currentPage === 2 && !selectedItem && document.querySelector('#grid .card[data-id="${pos.id}"]')`, 'no-selection star-only return');
    await settlePageImages('no-selection star-only return: images settled');
    const noSelOff = await evaluate(`document.querySelector('#grid .card[data-id="${pos.id}"]').getBoundingClientRect().top - document.querySelector('.gallery-wrap').getBoundingClientRect().top`);
    assert.ok(Math.abs(noSelOff - pos.off) <= 4, `no-selection viewport offset expected=${pos.off}, actual=${noSelOff}`);

    // 5c. Search prompt type + clear
    pos = await scrollToTargetOnPage(2, targetName);
    await evaluate(`(() => {
      const inp = document.querySelector('#promptInput');
      inp.value = 'prompt_5';
      inp.dispatchEvent(new Event('input', { bubbles: true }));
    })()`);
    await wait('document.querySelector("#promptInput").value === "prompt_5" && currentPage === 1 && currentItems.length > 0 && currentItems.length < 24', 'search prompt filtered');
    await click('#promptInput + .clr-x');
    await assertRestored(2, pos, 'Search prompt type + clear');

    // 5d. Checked-only enter + exit
    pos = await scrollToTargetOnPage(2, targetName);
    await click(`#grid .card[data-id="${pos.id}"] .sel-box`);
    await wait(`checkedIds.has(${pos.id}) && document.querySelector('#selBar').style.display !== 'none'`);
    await evaluate('toggleOnlyChecked()');
    await wait(`onlyChecked === true && currentPage === 1 && currentItems.length === 1 && currentItems[0].id === ${pos.id}`, 'checked-only active');
    await evaluate('toggleOnlyChecked()');
    await assertRestored(2, pos, 'Checked-only enter + exit');
    await evaluate('clearChecked()');

    // 6. Background new-image insertion during drill shifts target from Page 2 to Page 3, jump_id finds Page 3!
    pos = await scrollToTargetOnPage(2, targetName);
    const verBeforeInsert = await evaluate('lastDataVersion');
    await click(`#grid .card[data-id="${pos.id}"] .qq-badge`);
    await wait('document.querySelector("#qqInput").value === "900000001" && currentPage === 1', 'QQ filtered before live insert');
    const stagedFiles = readdirSync(stagedDir).filter(f => f.endsWith('.png'));
    const nowSec = Date.now() / 1000 + 600;
    for (let j = 0; j < stagedFiles.length; j++) {
      const dest = join(oriDir, stagedFiles[j]);
      copyFileSync(join(stagedDir, stagedFiles[j]), dest);
      utimesSync(dest, nowSec + j, nowSec + j);
    }
    await wait(`lastDataVersion > ${verBeforeInsert} && lastSourceStats.all >= 85`, 'watcher ingested 25 new images during drill');
    await click('#qqInput + .clr-x');
    await assertRestored(3, pos, 'Live insert shifts target to Page 3 and restores offset');

    // 7. Deleted-card clamped fallback: drill from Page 4 (last page), delete all Page 4 items, exit clamps to Page 3 + proportional scroll
    const totalPagesNow = await evaluate('totalPagesNow()');
    assert.equal(totalPagesNow, 4, '85 items at 24/page = 4 pages');
    await evaluate(`gotoPage(4)`);
    await wait('currentPage === 4 && currentItems.length === 13', 'Page 4 rendered');
    const page4Items = await evaluate('currentItems.map(x => ({ id: x.id, path: x.path, qq: x.sender_qq }))');
    const p4Target = page4Items.find(x => x.qq) || page4Items[4];
    const p4Anchor = await evaluate(`(() => {
      layoutMasonry();
      const wrap = document.querySelector('.gallery-wrap');
      const maxS = Math.max(0, wrap.scrollHeight - wrap.clientHeight);
      wrap.scrollTop = Math.round(maxS * 0.5);
      return { scrollTop: wrap.scrollTop, maxS, ratio: maxS > 0 ? wrap.scrollTop / maxS : 0 };
    })()`);
    assert.ok(p4Anchor.scrollTop > 10, 'Page 4 scrolled before drill');
    await evaluate(`(() => { const idx = currentItems.findIndex(x => x.id === ${p4Target.id}); selectCard(idx, document.querySelector('#grid .card[data-id="${p4Target.id}"]'), true); })()`);
    await click(`#grid .card[data-id="${p4Target.id}"] .qq-badge`);
    await wait('document.querySelector("#qqInput").value !== "" && currentPage === 1', 'drilled from Page 4');
    const verBeforeDelete = await evaluate('lastDataVersion');
    for (const item of page4Items) unlinkSync(item.path);
    await wait(`lastDataVersion > ${verBeforeDelete} && lastSourceStats.all === 72`, 'watcher removed deleted Page 4 items');
    await click('#qqInput + .clr-x');
    await wait('document.querySelector("#qqInput").value === "" && currentPage === 3 && totalPagesNow() === 3', 'clamped back to Page 3 after Page 4 disappeared');
    const p3After = await evaluate(`(() => {
      const wrap = document.querySelector('.gallery-wrap');
      const maxS = Math.max(0, wrap.scrollHeight - wrap.clientHeight);
      return { scrollTop: wrap.scrollTop, maxS, selected: selectedItem };
    })()`);
    assert.equal(p3After.selected, null, 'deleted card must not stay selected');
    assert.ok(p3After.scrollTop > 10 && Math.abs((p3After.scrollTop / Math.max(1, p3After.maxS)) - p4Anchor.ratio) <= 0.15,
      `proportional fallback scroll expected ratio ~${p4Anchor.ratio}, got ${JSON.stringify(p3After)}`);

    // 8. User wheel cancels anchor adjustment + snapshots cleared on Reset / Preset / Library switch
    pos = await scrollToTargetOnPage(3, targetName);
    await click(`#grid .card[data-id="${pos.id}"] .card-model`);
    await wait('document.querySelector("#modelFilter").value !== "" && currentPage === 1', 'model drill for wheel cancel');
    await evaluate(`(() => {
      const m = document.querySelector('#modelFilter');
      m.value = '';
      m.dispatchEvent(new Event('change'));
    })()`);
    await wait(`currentPage === 3 && selectedItem && selectedItem.id === ${pos.id}`, 'returned to Page 3');
    await evaluate(`(() => {
      const wrap = document.querySelector('.gallery-wrap');
      wrap.dispatchEvent(new WheelEvent('wheel', { deltaY: -80, bubbles: true }));
      wrap.scrollTop = 12;
      layoutMasonry();
    })()`);
    await new Promise(r => setTimeout(r, 350));
    assert.equal(await evaluate('document.querySelector(".gallery-wrap").scrollTop'), 12,
      'user wheel must immediately cancel masonry anchor re-adjustment');

    // Explicit snapshot clear checks: Reset button, Preset apply, Library switch
    await click(`#grid .card[data-id="${pos.id}"] .qq-badge`);
    await wait('document.querySelector("#qqInput").value !== ""');
    await click('button[onclick="resetFilters()"]');
    await wait('document.querySelector("#qqInput").value === "" && currentPage === 1', 'global reset goes to Page 1 without restoring drill snapshot');

    // Preset apply clears snapshots
    await evaluate(`(() => {
      const inp = document.querySelector('#promptInput'); inp.value = 'prompt_'; inp.dispatchEvent(new Event('input'));
    })()`);
    await wait('currentItems.length > 0 && document.querySelector("#promptInput").value === "prompt_"');
    await evaluate(`(() => { const s = document.querySelector('#presetSelect'); s.value = '__save'; s.dispatchEvent(new Event('change')); })()`);
    await wait('!!document.querySelector("#choiceBody input[data-fid=name]")');
    await evaluate(`document.querySelector('#choiceBody input[data-fid=name]').value = '测试返回预设'`);
    await click('#choiceFoot button.primary');
    await wait('document.querySelector("#presetSelect").textContent.includes("测试返回预设")');
    await click('#promptInput + .clr-x');
    await wait('document.querySelector("#promptInput").value === "" && totalMatched === 72');
    pos = await scrollToTargetOnPage(3, targetName);
    await click(`#grid .card[data-id="${pos.id}"] .qq-badge`);
    await wait('document.querySelector("#qqInput").value !== ""');
    await evaluate(`(() => { const s = document.querySelector('#presetSelect'); s.value = '0'; s.dispatchEvent(new Event('change')); })()`);
    await wait('document.querySelector("#promptInput").value === "prompt_" && currentPage === 1');
    await click('#qqInput + .clr-x');
    await wait('document.querySelector("#qqInput").value === "" && totalMatched === 47 && currentPage === 1', 'preset apply cleared qq snapshot so clearing qq stays on Page 1');

    // Library switch clears snapshots
    await click('#promptInput + .clr-x');
    await wait('document.querySelector("#promptInput").value === "" && totalMatched === 72');
    pos = await scrollToTargetOnPage(3, targetName);
    await click(`#grid .card[data-id="${pos.id}"] .qq-badge`);
    await wait('document.querySelector("#qqInput").value !== ""');
    await click('#ffTrigger');
    await click(`.ff-item[title=${JSON.stringify(otherLib)}]`);
    await wait('!isScanning && document.querySelector("#folderInput").value === ' + JSON.stringify(otherLib));
    await click('#ffTrigger');
    await click(`.ff-item[title=${JSON.stringify(oriDir.replace(/\/[^/]+\/Ori$/, ""))}]`);
    await wait('!isScanning && document.querySelector("#folderInput").value.endsWith("nt_data/Pic") && document.querySelector("#qqInput").value !== ""', 'switched back to first library with qq filter retained');
    await click('#qqInput + .clr-x');
    await wait('document.querySelector("#qqInput").value === "" && currentPage === 1', 'library switch cleared qq drill snapshot so clearing qq stays on Page 1');

    console.log('PASS Chrome drill-return position state machine across all 4 dimensions, live insert, clamped fallback, wheel cancel, and resets');
    return;
  }
  if (slice === '--per-library-filters') {
    await wait('currentItems.length === 4 && !isScanning && document.querySelector("#originFilter") && getComputedStyle(document.querySelector("#originFilter")).display !== "none"', 'initial QQ library A loaded');
    // Set Library A non-star sort first, then enable starOnly (should remember non-star sort too) + origin + date + selection
    await evaluate(`(() => {
      const s = document.querySelector('#sortSelect');
      s.value = 'size_asc';
      s.dispatchEvent(new Event('change'));
    })()`);
    await wait('document.querySelector("#sortSelect").value === "size_asc"');
    await evaluate(`(() => {
      const o = document.querySelector('#originFilter');
      o.value = 'ori';
      o.dispatchEvent(new Event('change'));
      const d = document.querySelector('#dateFilter');
      d.value = '2';
      d.dispatchEvent(new Event('change'));
    })()`);
    await wait('currentItems.length === 2 && currentItems.every(it => it.origin_tag === "ori")', 'Library A origin + recent 3 days filtered');
    await click('#btnStarOnly');
    await wait('starOnly === true && document.querySelector("#btnStarOnly").classList.contains("active") && document.querySelector("#sortSelect").value === "star_new" && currentItems.length === 2', 'Library A starOnly enabled');
    const targetCardId = await evaluate('currentItems.find(it => it.name.startsWith("a2222")).id');
    await click(`#grid .card[data-id="${targetCardId}"]`);
    await wait('document.querySelector("#sideTitle").textContent === "a2222222222222222222222222222222.png"', 'Library A card selected');

    // Switch to Library B and set distinct global-polluting filters
    await click('#ffTrigger');
    await click(`.ff-item[title=${JSON.stringify(libBArg)}]`);
    await wait('currentItems.length === 2 && !isScanning && document.querySelector("#folderInput").value === ' + JSON.stringify(libBArg), 'switched to QQ library B');
    await evaluate(`(() => {
      const o = document.querySelector('#originFilter');
      o.value = 'thumb';
      o.dispatchEvent(new Event('change'));
      const d = document.querySelector('#dateFilter');
      d.value = '6';
      d.dispatchEvent(new Event('change'));
      const s = document.querySelector('#sortSelect');
      s.value = 'size_desc';
      s.dispatchEvent(new Event('change'));
    })()`);
    await wait('currentItems.length === 1 && currentItems[0].origin_tag === "thumb" && document.querySelector("#sortSelect").value === "size_desc"', 'Library B distinct filters active');

    // Switch back to Library A, then force a real Page.reload()
    await click('#ffTrigger');
    await click(`.ff-item[title=${JSON.stringify(newImageSrc)}]`);
    await wait('!isScanning && document.querySelector("#folderInput").value === ' + JSON.stringify(newImageSrc) + ' && document.querySelector("#sideTitle").textContent === "a2222222222222222222222222222222.png"', 'switched back to Library A');

    await reload();
    await wait('!isScanning && typeof currentItems !== "undefined" && document.querySelectorAll("#grid .card").length === 2 && document.querySelector("#sideTitle")?.textContent === "a2222222222222222222222222222222.png"', 'Library A reloaded');
    const retained = await evaluate(`({
      origin: document.querySelector('#originFilter').value,
      date: document.querySelector('#dateFilter').value,
      sort: document.querySelector('#sortSelect').value,
      starOnly: document.querySelector('#btnStarOnly').classList.contains('active'),
      sideTitle: document.querySelector('#sideTitle').textContent,
      names: currentItems.map(it => it.name)
    })`);
    assert.equal(retained.origin, 'ori', 'originFilter retained after Page.reload');
    assert.equal(retained.date, '2', 'dateFilter retained after Page.reload');
    assert.equal(retained.starOnly, true, 'starOnly retained after Page.reload');
    assert.equal(retained.sort, 'star_new', 'star sort retained after Page.reload');
    assert.equal(retained.sideTitle, 'a2222222222222222222222222222222.png', 'selected card retained after Page.reload');
    assert.deepEqual(retained.names.slice().sort(), [
      'a1111111111111111111111111111111.png',
      'a2222222222222222222222222222222.png'
    ]);

    // Turning starOnly off must restore Library A's non-star sort ('size_asc'), not Library B's ('size_desc')
    await click('#btnStarOnly');
    await wait('starOnly === false && !document.querySelector("#btnStarOnly").classList.contains("active")', 'starOnly toggled off');
    assert.equal(await evaluate('document.querySelector("#sortSelect").value'), 'size_asc',
      'applyStarSortMode must preserve per-library non-star sort instead of falling back to Library B global tf_sort');

    // Verify macOS copy has no Windows-specific UI residue (while offline banner / modals are inspected)
    const macUiCopy = await evaluate(`(() => {
      setConnState(false);
      const out = {
        btnTiefseeTitle: document.querySelector('#btnTiefsee')?.title || '',
        btnTiefseeText: document.querySelector('#btnTiefsee')?.textContent || '',
        sideOpenTitle: document.querySelector('#sideDdOpen .split-main')?.title || '',
        sideOpenPopTitles: Array.from(document.querySelectorAll('#sideDdOpen .side-pop button')).map(b => b.title + '|' + b.textContent).join(' ; '),
        lbExternalTitle: document.querySelector('#lbExternal')?.title || '',
        lbExternalText: document.querySelector('#lbExternal')?.textContent || '',
        qceGuideTitle: document.querySelector('button[onclick*="openGuide(\\'qce\\')"]')?.title || '',
        qceModalText: document.querySelector('#qceModal')?.textContent || '',
        qceDirPlaceholder: document.querySelector('#qceDirInput')?.placeholder || '',
        helpHtml: document.querySelector('#helpModal')?.innerHTML || '',
        helpText: document.querySelector('#helpModal')?.textContent || '',
        bannerText: document.querySelector('#appBanners')?.textContent || '',
        selTip: document.querySelector('.sel-tip')?.textContent || ''
      };
      setConnState(true);
      return out;
    })()`);
    for (const [k, v] of Object.entries(macUiCopy)) {
      assert.doesNotMatch(v, /Windows|Tiefsee\.exe|Tiefsee4|开始菜单|资源管理器|napiLoader\.bat|launcher\.bat|D:\\\\QCE|两个版本有什么区别/, `macOS copy leakage in ${k}: ${v}`);
    }
    assert.doesNotMatch(macUiCopy.helpText, /\bCtrl\b/, 'helpModal must show ⌘ instead of Ctrl on macOS');
    assert.match(macUiCopy.helpHtml, /khkjdfkjhdsfakhds\/Kokomi-AI-Image-Finder/, 'helpModal must link to macOS fork repository');
    assert.ok(await evaluate('!!document.querySelector("button.help-btn")'), 'prominent help button present');
    assert.doesNotMatch(macUiCopy.bannerText, /开始菜单/, 'offline banner must not tell macOS users to open Start Menu');
    console.log('PASS Chrome per-library filter retention across switch, Page.reload, and macOS copy cleanup');
    return;
  }
  if (slice === '--multi-account') {
    await wait('document.querySelectorAll("#grid .card").length === 1 && currentItems[0].name === "single_only.png"', 'initial single folder');
    await evaluate('openGuide("qq")');
    await wait('!!document.querySelector("#btnGuideQqAll")', 'unified all-QQ-accounts preset in guide');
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
    await click('#btnGuideQqAll');
    await click('#btnScan');
    await wait('currentItems.length === 3 && !isScanning && document.querySelectorAll("#grid .card").length === 3', 'unified multi-account grid');
    assert.equal(await evaluate('window.__gridClearedDuringSwitch'), true, 'switching from single folder to unified library must clear stale cards');
    assert.equal(await evaluate('document.querySelector("#folderInput").value'), '全部 QQ 账号');
    await wait('document.querySelector("#accountFilter") && getComputedStyle(document.querySelector("#accountFilter")).display !== "none" && document.querySelectorAll("#accountFilter option").length === 3', 'account filter options populated');
    const acctAOpt = await evaluate('Array.from(document.querySelectorAll("#accountFilter option")).find(o => o.value.includes("aaaa"))?.value');
    assert.ok(acctAOpt, 'Account A option present');
    await evaluate(`(() => { const s = document.querySelector('#accountFilter'); s.value = ${JSON.stringify(acctAOpt)}; s.dispatchEvent(new Event('change')); })()`);
    await wait('currentItems.length === 2 && currentItems.some(it => it.name === "c3333333333333333333333333333333.png" && it.source === "novelai")', 'account filter isolates Account A including cross-account Ori');
    await evaluate(`(() => { const s = document.querySelector('#accountFilter'); s.value = ""; s.dispatchEvent(new Event('change')); })()`);
    await wait('currentItems.length === 3', 'clearing account filter restores all 3 cards');
    await evaluate(`(() => {
      window.__gridClearedBackToSingle = false;
      const obs = new MutationObserver(() => {
        if (document.querySelectorAll("#grid .card").length === 0 &&
            document.querySelector("#emptyHint")?.style.display === "block") {
          window.__gridClearedBackToSingle = true;
        }
      });
      obs.observe(document.querySelector("#grid"), { childList: true });
    })()`);
    await click('#ffTrigger');
    await click(`.ff-item[title=${JSON.stringify(singleFolderArg)}]`);
    await wait('currentItems.length === 1 && currentItems[0].name === "single_only.png" && !isScanning', 'switched back to single folder');
    assert.equal(await evaluate('window.__gridClearedBackToSingle'), true, 'switching back to single folder must clear stale cards');
    assert.equal(await evaluate('getComputedStyle(document.querySelector("#accountFilter")).display'), 'none', 'accountFilter hidden in single-folder mode');
    await click('#ffTrigger');
    await click('.ff-item[title="全部 QQ 账号"]');
    await wait('currentItems.length === 3 && !isScanning', 'switched back to unified library via folder_favs');
    console.log('PASS Chrome multi-account onboarding, account filter, and clean library switching');
    return;
  }
  if (slice === '--option-a-ui') {
    await wait('currentItems.length === 3 && !isScanning && document.querySelectorAll("#grid .card").length === 3', 'Option A legacy ai source filter grid loaded');
    assert.equal(await evaluate('document.querySelector("#chkAiOnly").checked'), true, 'chkAiOnly checked');
    assert.equal(await evaluate('document.querySelector("#sourceFilter").value'), 'ai', 'stored ai source survives the upgrade');
    const animOpt = await evaluate('document.querySelector("#sourceFilter option[value=anim]")?.textContent || ""');
    assert.match(animOpt, /\(1\)/, `resumeOrScan must sync anim_count immediately, got: ${animOpt}`);

    // Toggle #chkAiOnly off -> zero-rescan switch to 'all' showing plain_card.png!
    const verBefore = await evaluate('lastDataVersion');
    await click('#optTrigger');
    await click('#chkAiOnly');
    await wait('document.querySelector("#sourceFilter").value === "all" && currentItems.some(x => x.name === "plain_card.png") && !isScanning', 'chkAiOnly off reveals non-AI with zero rescan');
    assert.equal(await evaluate('lastDataVersion'), verBefore, 'toggling chkAiOnly on macOS must not trigger rescan');

    // Tomato keeps recovered model filtering available.
    await evaluate(`(() => { const s = document.querySelector('#sourceFilter'); s.value = 'tomato'; s.dispatchEvent(new Event('change')); })()`);
    await wait('currentItems.length === 1 && currentItems[0].name === "tomato_card.png" && document.querySelector("#modelFilter").disabled === false', 'source=tomato filter works directly');

    // Click tomato card -> toggle markNotTomato & toggleManualTomato -> _dims refreshes cleanly.
    await click('#grid .card[data-id]');
    await wait('document.querySelector("#sideMeta").textContent.includes("512 × 512")', 'tomato dims loaded');
    await click('#sideTomato a[onclick="markNotTomato()"]');
    await wait('selectedItem && !selectedItem.tomato && document.querySelector("#sideMeta").textContent.includes("512 × 512")', 'markNotTomato keeps/refreshes _dims');
    await click('#sideImg');
    await wait('lbOpen && document.querySelector("#lbTomatoFix")', 'lightbox opened for toggleManualTomato');
    await click('#lbTomatoFix');
    await wait('selectedItem && selectedItem.tomato && document.querySelector("#sideMeta").textContent.includes("512 × 512")', 'toggleManualTomato keeps/refreshes _dims');

    console.log('PASS Chrome Option A sourceFilter ai/tomato/all, zero-rescan ai_only toggle, anim_count sync, and Tomato _dims refresh');
    return;
  }
  if (slice === '--t4-multi-ui') {
    const acctA = newImageSrc, acctB = extraArg, acctC = arg5;
    await wait('currentItems.length === 2 && !isScanning && currentLibKind === "qq_single"', 'initial qq_single (Pic+File, 2 roots) loaded');
    assert.equal(await evaluate('getComputedStyle(document.querySelector("#accountFilter")).display'), 'none', 'qq_single with 2 roots must hide #accountFilter');
    // Check guide modal also exposes custom multi-QQ button
    await evaluate('openGuide("qq")');
    await wait('!!document.querySelector("#btnGuideQqMulti")', 'guide exposes custom multi-QQ button');
    await click('#guideModal .x');
    // Open custom multi-QQ picker from saved-library dropdown
    await click('#ffTrigger');
    await wait('!!document.querySelector("#btnFfQqMulti")', 'dropdown exposes custom multi-QQ button');
    await click('#btnFfQqMulti');
    await wait('document.querySelectorAll("input[data-multi-acct]").length === 3', 'custom multi-QQ picker lists all 3 local accounts');
    // Selecting 1 account leaves submit disabled
    await click(`input[data-multi-acct=${JSON.stringify(acctA)}]`);
    assert.equal(await evaluate('document.querySelector("#btnGuideCreateMultiQq").disabled'), true, 'must require >= 2 selected accounts');
    // Select Account B (leave C unchecked) and enter custom name
    await click(`input[data-multi-acct=${JSON.stringify(acctB)}]`);
    await wait('document.querySelector("#btnGuideCreateMultiQq").disabled === false', 'submit enabled when 2 accounts checked');
    await evaluate(`(() => { const i = document.querySelector('#multiQqNameInput'); i.value = '测试双号精选'; i.dispatchEvent(new Event('input')); })()`);
    await click('#btnGuideCreateMultiQq');
    await wait('currentLibKind === "qq_multi" && !isScanning && currentItems.length === 3', 'custom qq_multi opens with A+B only (no C)');
    assert.ok(await evaluate('currentItems.every(it => !it.path.includes("cccc3333"))'), 'Account C must not leak into A+B qq_multi');
    await wait('getComputedStyle(document.querySelector("#accountFilter")).display !== "none"', 'accountFilter visible for qq_multi');
    const optVals = await evaluate('Array.from(document.querySelectorAll("#accountFilter option")).map(o => o.value).filter(Boolean)');
    assert.deepEqual(optVals.sort(), [acctA, acctB].sort(), 'accountFilter shows only selected A & B');
    // Apply per-library filter on qq_multi
    await evaluate(`(() => { const s = document.querySelector('#accountFilter'); s.value = ${JSON.stringify(acctB)}; s.dispatchEvent(new Event('change')); })()`);
    await wait('currentItems.length === 1 && currentItems[0].account === ' + JSON.stringify(acctB), 'accountFilter isolates Account B');
    await evaluate(`(() => { const i = document.querySelector('#promptInput'); i.value = 'bravo'; i.dispatchEvent(new Event('input')); })()`);
    await wait('currentItems.length === 1 && currentItems[0].name === "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.png"', 'qq_multi filter applied');
    // Switch to qq_single A via real dropdown click -> filters must NOT leak; switch back to qq_multi -> restores filter & Account B!
    await click('#ffTrigger');
    await click('.ff-item[data-lib-kind="qq_single"]');
    await wait('currentLibKind === "qq_single" && !isScanning && currentItems.length === 2', 'switched back to qq_single');
    assert.equal(await evaluate('document.querySelector("#promptInput").value'), '', 'qq_multi prompt filter isolated from qq_single');
    await click('#ffTrigger');
    await click('.ff-item[data-lib-kind="qq_multi"]');
    await wait('currentLibKind === "qq_multi" && !isScanning && document.querySelector("#promptInput").value === "bravo" && document.querySelector("#accountFilter").value === ' + JSON.stringify(acctB), 'qq_multi restores isolated filter state by library_id');
    await reload();
    await wait('currentLibKind === "qq_multi" && !isScanning && document.querySelector("#promptInput")?.value === "bravo" && currentItems.length === 1', 'reload restores qq_multi and isolated filter');
    console.log('PASS Chrome native custom qq_multi picker (guide & dropdown), >=2 guard, zero 3rd-account leakage, and per-library_id filter isolation');
    return;
  }
  if (slice === '--t5-slice4-p1') {
    const srcPath = newImageSrc;
    const dstPath = extraArg;
    await wait('currentPage === 1 && !isScanning && currentItems.length === 20 && document.querySelectorAll("#grid .card").length === 20', 'Page 1 initial snapshot loaded');
    const stBefore = await evaluate('api("/api/scan_status")');
    assert.equal(stBefore.reconciling, true, `expected reconciling=true before dropping live file: ${JSON.stringify(stBefore)}`);
    const t0 = Date.now();
    copyFileSync(srcPath, dstPath);
    const future = new Date(Date.now() + 5000);
    utimesSync(dstPath, future, future);
    await wait(
      'currentPage === 1 && currentItems[0]?.name === "live_page1.png" && Number(document.querySelector("#grid .card")?.dataset?.id || 0) === currentItems[0]?.id',
      'live_page1.png auto-appeared at top of Page 1 without refresh'
    );
    const elapsedMs = Date.now() - t0;
    assert.ok(elapsedMs <= 10000, `expected Page 1 auto-appear within 10s, took ${elapsedMs}ms`);
    const stMid = await evaluate('api("/api/scan_status")');
    assert.ok((stMid.watch_version || 0) >= 1 && (stMid.watch_added || 0) >= 1, `expected watcher publish during/before reconcile: ${JSON.stringify(stMid)}`);
    await wait('api("/api/scan_status").then(s => !s.reconciling)', 'reconcile finished cleanly');
    const topAfter = await evaluate('currentItems[0]?.name');
    assert.equal(topAfter, 'live_page1.png', 'reconcile completion must preserve newly watched Page 1 card');
    console.log(`PASS Chrome Page 1 auto-appear during active reconcile in ${elapsedMs}ms`);
    return;
  }
  if (slice === '--t5-slice4-p2') {
    const srcPath = newImageSrc;
    const dstPath = extraArg;
    await wait('currentPage === 1 && !isScanning && currentItems.length === 20 && document.querySelectorAll("#grid .card").length === 20', 'Page 1 snapshot before Page 2');
    await evaluate('gotoPage(2)');
    await wait('currentPage === 2 && document.querySelectorAll("#grid .card").length > 0 && document.querySelectorAll("#grid .card").length === currentItems.length', 'Page 2 rendered');
    const stBefore = await evaluate('api("/api/scan_status")');
    assert.equal(stBefore.reconciling, true, `expected reconciling=true on Page 2 before dropping live file: ${JSON.stringify(stBefore)}`);
    const beforeIds = await evaluate('Array.from(document.querySelectorAll("#grid .card")).map(e => Number(e.dataset.id))');
    const t0 = Date.now();
    copyFileSync(srcPath, dstPath);
    const future = new Date(Date.now() + 8000);
    utimesSync(dstPath, future, future);
    await wait(
      'currentPage === 2 && !!document.querySelector("#noticeBar .notice-bar")?.textContent?.includes("新收录")',
      'Page 2 top notice bar appeared automatically without refresh'
    );
    const elapsedMs = Date.now() - t0;
    assert.ok(elapsedMs <= 10000, `expected Page 2 notice bar within 10s, took ${elapsedMs}ms`);
    const afterIds = await evaluate('Array.from(document.querySelectorAll("#grid .card")).map(e => Number(e.dataset.id))');
    assert.deepEqual(afterIds, beforeIds, 'Page 2 grid cards must not be shuffled/reloaded by live watcher');
    await wait('api("/api/scan_status").then(s => !s.reconciling)', 'reconcile finished after Page 2 banner');
    const stillNotice = await evaluate('document.querySelector("#noticeBar .notice-bar")?.textContent || ""');
    assert.match(stillNotice, /新收录/, 'notice bar must remain intact after reconcile completes');
    const finalIds = await evaluate('Array.from(document.querySelectorAll("#grid .card")).map(e => Number(e.dataset.id))');
    assert.deepEqual(finalIds, beforeIds, 'reconcile completion must not disrupt Page 2');
    console.log(`PASS Chrome Page 2 notice bar without disruption during active reconcile in ${elapsedMs}ms`);
    return;
  }
  if (slice === '--placeholder-ui') {
    await wait('!isScanning && currentItems.length === 4 && lastSourceStats.filtered === 3', 'initial 4 images scanned with 3 placeholder hits');
    await click('#optTrigger');
    await wait('document.querySelector("#optPop").style.display !== "none" && document.querySelector("#phStatus").textContent.includes("命中 3 张")', 'options menu shows placeholder hit count');
    await click('#chkPhFilter');
    await wait('phInfo.filter === true && currentItems.length === 1 && currentItems[0].name === "real_nai.png"', 'enabling ph_filter hides placeholder images from all');
    await evaluate(`(() => { const s = document.querySelector('#sourceFilter'); s.value = 'filtered'; s.dispatchEvent(new Event('change')); })()`);
    await wait('currentItems.length === 3 && document.querySelector("#modelFilter").disabled === true', 'filtered source lists 3 placeholder hits and disables model filter');
    const cleanedId = await evaluate('currentItems.find(x => x.name === "cleaned_model.png").id');
    await click(`#grid .card[data-id="${cleanedId}"]`);
    await wait('document.querySelector("#sidePh").style.display === "block" && document.querySelector("#sidePh").textContent.includes("Cleaned 占位")', 'sidebar shows matched placeholder rule');
    await click('#sidePh button[onclick*="phMarkException(true)"]');
    await wait('document.querySelector("#sidePh .armed")', 'placeholder exception confirmation');
    await new Promise(resolve => setTimeout(resolve, 450));
    await click('#sidePh button[onclick*="phMarkException(true)"]');
    await wait('lastSourceStats.filtered === 2 && lastSourceStats.all === 2 && currentItems.length === 2', 'marking not-placeholder updates filtered list and counts');
    await evaluate(`(() => { const s = document.querySelector('#sourceFilter'); s.value = 'all'; s.dispatchEvent(new Event('change')); })()`);
    await wait(`currentItems.length === 2 && currentItems.some(x => x.id === ${cleanedId})`, 'exception image visible in all');
    await click(`#grid .card[data-id="${cleanedId}"]`);
    await wait('document.querySelector("#sidePh").classList.contains("exc") && document.querySelector("#sidePh").textContent.includes("撤销")', 'sidebar shows exception notice with undo');

    // Open rule editor modal, create a rule, verify live preview, save, then verify modal list updates
    await evaluate('openPhModal()');
    await wait('document.querySelector("#phModal").style.display === "flex" && document.querySelectorAll("#phBody .ph-rule").length >= 6', 'placeholder rules modal lists rules');
    await click('#phFoot button[onclick="phEditRule(-1)"]');
    await wait('!!document.querySelector("#phName")', 'rule editor opened');
    await evaluate(`(() => {
      const nm = document.querySelector('#phName'); nm.value = 'UiTestBlue'; nm.dispatchEvent(new Event('input'));
      const sel = document.querySelector('#phConds select:nth-child(2)'); sel.value = 'contains_any'; sel.dispatchEvent(new Event('change'));
    })()`);
    await evaluate(`(() => {
      const ta = document.querySelector('#phConds textarea'); ta.value = 'blue sky'; ta.dispatchEvent(new Event('input'));
    })()`);
    await wait('document.querySelector("#phPreview").textContent.includes("当前图库命中 1 张") && document.querySelectorAll("#phPreview .ph-thumbs img").length === 1', 'live preview matches 1 image with thumbnail');
    await click('#phFoot button.primary');
    await wait('document.querySelector("#phBody").textContent.includes("UiTestBlue") && currentItems.length === 1', 'saved custom rule hides matched image in UI');
    await click('#phFoot button[onclick="closePhModal()"]');
    console.log('PASS Chrome placeholder filter UI, filtered source, exception mark/undo, rule editor and live preview');
    return;
  }
  if (slice === '--t10-item17-18') {
    const libA = newImageSrc;
    const libB = extraArg;
    const imgTarget = arg5;
    const replacementSrc = arg6;
    const [qceStaged, exportsDir] = (arg7 || '').split('|');

    // 17a) Side panel full refresh on watcher/QCE update without re-clicking
    await wait('typeof isScanning !== "undefined" && !isScanning && currentItems.length >= 25', 'LibA initial scan loaded');
    const targetName = 'a1111111111111111111111111111701.png';
    await evaluate(`(() => {
      const idx = currentItems.findIndex(x => x.name === ${JSON.stringify(targetName)});
      const card = document.querySelector('#grid .card[data-id="' + currentItems[idx].id + '"]');
      selectCard(idx, card);
    })()`);
    await wait('document.querySelector("#sideTitle")?.textContent === ' + JSON.stringify(targetName), 'target selected');
    await wait('document.querySelector("#sideSource")?.textContent?.includes("没有这张图的来源记录")', 'initial no-source shown');
    const beforeSrc = await evaluate('document.querySelector("#sideImg").src');
    const beforeDragKey = await evaluate('dragKey(selectedItem)');
    await evaluate('fetchDragInfo(selectedItem)');
    await wait(`dragInfoCache.has(${JSON.stringify(beforeDragKey)})`, 'dragInfo cached before update');
    await evaluate(`dragInfoCache.get(${JSON.stringify(beforeDragKey)}).fixtureStale = true`);

    // Mutate file on disk (new NovelAI PNG + mtime/size) AND copy QCE JSON + sync
    copyFileSync(replacementSrc, imgTarget);
    const futureSec = Math.floor(Date.now() / 1000) + 120;
    utimesSync(imgTarget, futureSec, futureSec);
    const qceOut = join(exportsDir, 'late_sync_17.json');
    copyFileSync(qceStaged, qceOut);
    const oldSyncSec = Math.floor(Date.now() / 1000) - 10;
    utimesSync(qceOut, oldSyncSec, oldSyncSec);
    const syncRes = await evaluate('api("/api/sync_qce_now", {})');
    assert.ok(syncRes.files >= 1, JSON.stringify(syncRes));

    await wait(`(() => {
      if (typeof bgSyncCheck === 'function') bgSyncCheck();
      return !!document.querySelector('#sideSource .src-person[data-qq="910088"]') &&
        document.querySelector("#sideModelPill")?.textContent === "nai-diffusion-4-5-full" &&
        document.querySelector("#sideSource")?.textContent?.includes("首发") &&
        document.querySelector("#sideDetail")?.textContent?.includes("blue_sky") &&
        document.querySelector("#sideMeta")?.textContent?.includes("发送时间");
    })()`, '17a side panel full refresh (qq, model, source, detail, time_source) without re-clicking', 15000);
    const afterSrc = await evaluate('document.querySelector("#sideImg").src');
    assert.notEqual(afterSrc, beforeSrc, '17a #sideImg.src must refresh when mtime/size changes');
    assert.ok(await evaluate(`!dragInfoCache.get(${JSON.stringify(beforeDragKey)})?.fixtureStale`), 'stale drag information invalidated');

    // 18b) pendingDrillRestore preserved across superseding bgSyncCheck query
    await evaluate(`(() => {
      const ps = document.querySelector('#pageSizeSelect');
      ps.innerHTML += '<option value="20">20</option>';
      ps.value = '20';
      ps.dispatchEvent(new Event('change'));
      const cs = document.querySelector('#colsSelect');
      cs.value = '3';
      cs.dispatchEvent(new Event('change'));
    })()`);
    await wait('currentItems.length === 20', 'page size 20 loaded');
    await evaluate('gotoPage(2)');
    await wait('currentPage === 2 && currentItems.length === 12', 'moved to Page 2');
    await settlePageImages('Page 2 thumbs loaded');
    const drillTargetName = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbb1702.png';
    const pos = await evaluate(`(() => {
      layoutMasonry();
      const wrap = document.querySelector('.gallery-wrap');
      const itIdx = currentItems.findIndex(x => x.name === ${JSON.stringify(drillTargetName)});
      const it = itIdx >= 0 ? currentItems[itIdx] : null;
      const el = it ? document.querySelector('#grid .card[data-id="' + it.id + '"]') : null;
      if (!el) return null;
      selectCard(itIdx, el, true);
      const wt = wrap.getBoundingClientRect().top;
      wrap.scrollTop = Math.max(0, wrap.scrollTop + (el.getBoundingClientRect().top - wt) - 120);
      return { id: it.id, off: el.getBoundingClientRect().top - wt };
    })()`);
    assert.ok(pos && pos.id > 0, 'found drill target on Page 2');
    await click(`#grid .card[data-id="${pos.id}"] .qq-badge`);
    await wait('document.querySelector("#qqInput").value !== "" && currentPage === 1', 'entered QQ drill on Page 1');

    // Intercept next non-keepScroll /api/query to hold 350ms while bgSyncCheck supersedes it with keepScroll
    await evaluate(`(() => {
      const origFetch = window.fetch.bind(window);
      let delayedOnce = false;
      window.__drillRaceDone = false;
      window.fetch = async (input, init) => {
        const u = typeof input === 'string' ? input : (input && input.url) || '';
        if (!delayedOnce && u.includes('/api/query')) {
          delayedOnce = true;
          const p = origFetch(input, init);
          setTimeout(() => { lastDataVersion = Math.max(0, lastDataVersion - 1); bgSyncCheck(); }, 40);
          await new Promise(r => setTimeout(r, 350));
          window.fetch = origFetch;
          window.__drillRaceDone = true;
          return p;
        }
        return origFetch(input, init);
      };
    })()`);
    await click('#qqInput + .clr-x');
    await wait('window.__drillRaceDone && currentPage === 2 && selectedItem && selectedItem.id === ' + pos.id, '18b drill restore survived superseding bgSyncCheck', 15000);
    await evaluate('layoutMasonry()');
    const restoredOff = await evaluate(`(() => {
      const wrap = document.querySelector('.gallery-wrap');
      const el = document.querySelector('#grid .card[data-id="${pos.id}"]');
      return el ? el.getBoundingClientRect().top - wrap.getBoundingClientRect().top : null;
    })()`);
    assert.ok(restoredOff !== null && Math.abs(restoredOff - pos.off) <= 6, `18b offset mismatch: ${pos.off} vs ${restoredOff}`);

    // 18a) bgSyncCheck external library switch adopts LibB instead of clobbering LibB saved filters with LibA filters
    await evaluate(`(() => {
      const f = document.querySelector('#folderInput');
      f.value = ${JSON.stringify(libB)};
      startScan({ kind: 'qq_single' });
    })()`);
    await wait('!isScanning && document.querySelector("#folderInput").value === ' + JSON.stringify(libB), 'opened LibB');
    const libBId = await evaluate('currentLibId');
    await evaluate(`(() => {
      const p = document.querySelector('#promptInput');
      p.value = 'beta_saved_filter';
      p.dispatchEvent(new Event('input', { bubbles: true }));
    })()`);
    await wait('currentItems.length === 1 && !restorePending', 'LibB filter saved');

    await evaluate(`(() => {
      const f = document.querySelector('#folderInput');
      f.value = ${JSON.stringify(libA)};
      startScan({ kind: 'qq_single' });
    })()`);
    await wait('!isScanning && document.querySelector("#folderInput").value === ' + JSON.stringify(libA), 'switched Tab 1 back to LibA');
    await evaluate(`(() => {
      const p = document.querySelector('#promptInput');
      p.value = 'alpha_tab_a_filter';
      p.dispatchEvent(new Event('input', { bubbles: true }));
    })()`);
    await wait('document.querySelector("#promptInput").value === "alpha_tab_a_filter"', 'Tab 1 LibA filter active');

    // Simulate Tab B switching backend to LibB without Tab 1 calling startScan
    await evaluate(`api('/api/scan', { folder: ${JSON.stringify(libB)}, kind: 'qq_single', recursive: true, wait: true })`);
    await wait(`api('/api/scan_status').then(s => !s.scanning && s.folder === ${JSON.stringify(libB)})`, 'backend switched to LibB');
    await evaluate('bgSyncCheck()');
    await wait('document.querySelector("#folderInput").value === ' + JSON.stringify(libB) + ' && document.querySelector("#promptInput").value === "beta_saved_filter"', '18a Tab 1 adopted LibB and restored LibB filter');
    const savedLibB = await evaluate(`JSON.parse(localStorage.getItem('tf_library_state:id:' + ${JSON.stringify(libBId)}) || '{}')`);
    assert.equal(savedLibB.prompt, 'beta_saved_filter', '18a LibB saved filter clobbered by LibA: ' + JSON.stringify(savedLibB));
    console.log('PASS Items 17a & 18 side panel full refresh, external bgSyncCheck library adoption, and concurrent drill-restore preservation');
    return;
  }

  if (slice === '--t9-timeline-ui') {
    const [mChat, mQqMonth, mMtime, mQ0] = [newImageSrc, extraArg, arg5, arg6];
    await wait('currentItems.length === 4 && !isScanning && document.querySelectorAll("#grid .card").length === 4', 'Ticket 09 timeline UI grid loaded');
    const clickByMd5 = async md5 => {
      const id = await evaluate(`currentItems.find(it => it.name === ${JSON.stringify(md5 + '.png')})?.id`);
      assert.ok(id > 0, `expected item for ${md5}`);
      await click(`#grid .card[data-id="${id}"]`);
      await wait(`selectedItem && selectedItem.id === ${id} && document.querySelector("#sideBody").dataset.itemId === ${JSON.stringify(String(id))}`, `selected ${md5}`);
    };

    await clickByMd5(mChat);
    await wait('document.querySelector("#sideSource")?.textContent?.includes("首发")', 'sideSource loaded for chat');
    const chatMeta = await evaluate('document.querySelector("#sideMeta").textContent');
    const chatSrc = await evaluate('document.querySelector("#sideSource").textContent');
    assert.match(chatMeta, /发送时间：2026-11-10 12:34/, `expected 发送时间 in sideMeta: ${chatMeta}`);
    assert.match(chatSrc, /首发.*2026-11-10 12:34/, `expected matching 首发 date in sideSource: ${chatSrc}`);

    await clickByMd5(mQqMonth);
    const qqMeta = await evaluate('document.querySelector("#sideMeta").textContent');
    assert.match(qqMeta, /估算时间：2026-11-30 23:59（按 QQ 月份目录估算）/, `expected qq_month hint: ${qqMeta}`);

    await clickByMd5(mMtime);
    await wait('document.querySelector("#sideSource")?.textContent?.includes("没有这张图的来源记录")', 'sideSource loaded for mtime');
    const mtimeMeta = await evaluate('document.querySelector("#sideMeta").textContent');
    assert.match(mtimeMeta, /估算时间：2026-11-15 12:20（按文件修改时间估算）/, `expected mtime hint: ${mtimeMeta}`);

    await clickByMd5(mQ0);
    await wait('document.querySelector("#sideSource")?.textContent?.includes("被引原发者") && document.querySelector("#sideSource")?.textContent?.includes("时间未知")', 'sideSource loaded for quote-zero');
    const q0Meta = await evaluate('document.querySelector("#sideMeta").textContent');
    const q0Src = await evaluate('document.querySelector("#sideSource").textContent');
    assert.match(q0Meta, /估算时间：2026-11-30 23:59（按 QQ 月份目录估算）/, `expected qq_month fallback for q0: ${q0Meta}`);
    assert.match(q0Src, /时间未知/, `expected 时间未知 for missing origTime in sideSource: ${q0Src}`);
    assert.doesNotMatch(q0Src, /·\s*$/, `sideSource must not have trailing separator: ${q0Src}`);

    console.log('PASS Chrome timeline labels (发送时间 / 按 QQ 月份目录估算 / 按文件修改时间估算 / 时间未知) and 首发 alignment');
    return;
  }
  if (slice === '--qq-privacy') {
    await wait('document.querySelector("#guideModal")?.style?.display === "flex"', 'first-run guide');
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
  const sideMetaGeom = await evaluate(`(() => {
    const k = document.querySelector('#sideMeta .src-k');
    const b = document.querySelector('#sideMeta .meta-body');
    const a = document.querySelector('#sideMeta .src-act');
    if (!k || !b || !a || !a.querySelector('svg')) return null;
    const kr = k.getBoundingClientRect();
    const br = b.getBoundingClientRect();
    const ar = a.getBoundingClientRect();
    return {
      kText: k.textContent,
      aText: a.textContent.trim(),
      kr: { left: kr.left, right: kr.right, top: kr.top, bottom: kr.bottom, width: kr.width },
      br: { left: br.left, right: br.right, top: br.top, bottom: br.bottom, width: br.width },
      ar: { left: ar.left, right: ar.right, top: ar.top, bottom: ar.bottom, width: ar.width }
    };
  })()`);
  assert.ok(sideMetaGeom, 'expected #sideMeta .src-k, .meta-body, and icon-only .src-act');
  assert.equal(sideMetaGeom.kText, '文件');
  assert.equal(sideMetaGeom.aText, '', '#sideMeta .src-act must render icon-only without overlapping text');
  assert.ok(sideMetaGeom.br.left >= sideMetaGeom.kr.right - 1,
    `meta-body (${sideMetaGeom.br.left}) overlaps src-k (${sideMetaGeom.kr.right})`);
  assert.ok(sideMetaGeom.ar.width > 0 && sideMetaGeom.ar.width <= 24 && sideMetaGeom.br.right <= sideMetaGeom.ar.left + 1,
    `meta-body (${sideMetaGeom.br.right}) overlaps src-act (${sideMetaGeom.ar.left})`);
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
  await reload();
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
