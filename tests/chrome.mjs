import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { access, readFile } from 'node:fs/promises';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

export async function until(check, label, timeout = 15000) {
  const expires = Date.now() + timeout;
  while (Date.now() < expires) {
    const result = await check();
    if (result) return result;
    await delay(75);
  }
  throw new Error('Timed out waiting for ' + label);
}

export async function withChrome(profile, visit, extraArgs = []) {
  const executable = process.env.KOKOMI_CHROME ||
    '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome';
  await access(executable);
  const browser = spawn(executable, ['--headless=new', '--disable-gpu', '--no-first-run',
    '--disable-background-networking', '--no-default-browser-check', '--remote-debugging-port=0',
    '--user-data-dir=' + profile, ...extraArgs, 'about:blank'], { stdio: ['ignore', 'ignore', 'pipe'] });
  const exit = once(browser, 'exit');
  let stderr = '';
  browser.stderr.on('data', chunk => { stderr = (stderr + chunk).slice(-4000); });
  let ws;
  try {
    const port = await until(async () => {
      if (browser.exitCode !== null) throw new Error('Chrome exited: ' + stderr);
      const active = await readFile(join(profile, 'DevToolsActivePort'), 'utf8').catch(() => '');
      return active.split('\n')[0];
    }, 'isolated Chrome DevTools');
    const targets = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json();
    ws = new WebSocket(targets.find(target => target.type === 'page').webSocketDebuggerUrl);
    await once(ws, 'open');
    const events = [];
    const loadedDocuments = new Set();
    const pending = new Map();
    let id = 0;
    ws.addEventListener('message', event => {
      const message = JSON.parse(event.data);
      if (message.method === 'Runtime.exceptionThrown') events.push(message.params.exceptionDetails);
      if (message.method === 'Page.lifecycleEvent' && message.params.name === 'DOMContentLoaded') {
        loadedDocuments.add(message.params.loaderId);
      }
      if (!pending.has(message.id)) return;
      const { resolve, reject, timer } = pending.get(message.id);
      pending.delete(message.id);
      clearTimeout(timer);
      if (message.error) reject(new Error(message.error.message));
      else resolve(message.result);
    });
    const send = (method, params = {}) => new Promise((resolve, reject) => {
      const next = ++id;
      const timer = setTimeout(() => {
        pending.delete(next);
        reject(new Error('Chrome timed out on ' + method));
      }, 15000);
      pending.set(next, { resolve, reject, timer });
      ws.send(JSON.stringify({ id: next, method, params }));
    });
    const evaluate = async expression => {
      const result = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
      if (result.exceptionDetails) throw new Error(result.exceptionDetails.exception?.description || result.exceptionDetails.text);
      return result.result.value;
    };
    const wait = (expression, label, timeout) => until(() => evaluate(expression), label, timeout);
    const navigate = async url => {
      const { loaderId, errorText } = await send('Page.navigate', { url });
      if (errorText) throw new Error(errorText);
      if (loaderId) await until(() => loadedDocuments.has(loaderId), 'the new document to load');
    };
    const reload = async () => {
      const currentLoader = async () => (await send('Page.getFrameTree')).frameTree.frame.loaderId;
      const previous = await currentLoader();
      await send('Page.reload');
      await until(async () => {
        const loader = await currentLoader();
        return loader !== previous && loadedDocuments.has(loader);
      }, 'the reloaded document to load');
    };
    const click = async selector => {
      await wait('!!document.querySelector(' + JSON.stringify(selector) + ')', selector);
      await evaluate('document.querySelector(' + JSON.stringify(selector) + ').click()');
    };
    await send('Runtime.enable');
    await send('Page.enable');
    await send('Page.setLifecycleEventsEnabled', { enabled: true });
    await visit({ send, evaluate, wait, click, navigate, reload });
    if (events.length) throw new Error('Uncaught browser exceptions: ' + JSON.stringify(events));
  } finally {
    ws?.close();
    if (browser.exitCode === null) browser.kill('SIGTERM');
    await exit;
  }
}
