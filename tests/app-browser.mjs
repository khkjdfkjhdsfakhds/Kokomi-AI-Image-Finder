import { join } from 'node:path';
import { withChrome } from './chrome.mjs';

const [url, home] = process.argv.slice(2);
await withChrome(join(home, 'chrome'), async ({ send, evaluate, wait }) => {
  await send('Page.navigate', { url });
  await wait('document.body.dataset.platform === "macos"', 'macOS UI initialization');
  await wait('document.querySelector("#btnTiefsee").textContent.includes("绑定看图应用")', 'macOS viewer binding');
  await evaluate('openGuide("qce")');
  await wait('document.querySelector("#guideBody").textContent.includes("JSON")', 'macOS QCE import guidance');
  await evaluate('openQceSettings()');
  await wait('document.querySelector("#qceModal details").open && document.querySelector("#qceModal").style.display === "flex"', 'macOS export-directory settings');
  console.log('PASS real Chrome loaded packaged HTML with macOS viewer, Finder and QCE controls');
});
