// Shared plumbing for the end-to-end checks: start the app and a headless browser, then drive a page over the
// Chrome DevTools Protocol with Node's built-in fetch and WebSocket (Node 22+). Nothing to npm install.

import { execFileSync, spawn } from 'node:child_process';
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

export const projectDir = resolve(dirname(fileURLToPath(import.meta.url)), '../..');
const windows = process.platform === 'win32';
const sleep = ms => new Promise(r => setTimeout(r, ms));

export function findBrowser() {
  const candidates = [
    process.env.BROWSER_PATH,
    'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    'C:/Program Files/Microsoft/Edge/Application/msedge.exe',
    'C:/Program Files/Google/Chrome/Application/chrome.exe',
    '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
    '/usr/bin/microsoft-edge', '/usr/bin/google-chrome', '/usr/bin/chromium',
  ];
  const found = candidates.find(p => p && existsSync(p));
  if (!found) throw new Error('No Chromium-based browser found. Set BROWSER_PATH to msedge or chrome.');
  return found;
}

async function waitForHttp(url, ms, what) {
  for (const end = Date.now() + ms; Date.now() < end; await sleep(250)) {
    try { if ((await fetch(url)).ok) return; } catch { /* not up yet */ }
  }
  throw new Error(`${what} did not respond at ${url} within ${ms / 1000}s`);
}

function killTree(child) {
  if (windows) {
    try { execFileSync('taskkill', ['/T', '/F', '/PID', String(child.pid)], { stdio: 'ignore' }); } catch { /* already gone */ }
  } else {
    try { process.kill(-child.pid, 'SIGKILL'); } catch { /* already gone */ }
  }
}

/** `dotnet run` against a given root on a given port (no launch profile: plain HTTP, no browser window). */
export async function startApp({ port, root, stateDirectory = mkdtempSync(join(tmpdir(), 'tp-e2e-state-')) }) {
  const child = spawn('dotnet', [
    'run', '--project', join(projectDir, 'TestProject.csproj'), '--no-launch-profile', '--',
    `--urls=http://127.0.0.1:${port}`, `--FileBrowser:RootPath=${root}`,
    // Saved folder totals go next to the temporary root, never into the user's app-data folder.
    `--FolderStats:StateDirectory=${stateDirectory}`,
  ], { cwd: projectDir, stdio: ['ignore', 'pipe', 'pipe'], detached: !windows, env: { ...process.env, ASPNETCORE_ENVIRONMENT: 'Development' } });
  let log = '';
  child.stdout.on('data', d => { log += d; });
  child.stderr.on('data', d => { log += d; });
  const url = `http://127.0.0.1:${port}`;
  try {
    await waitForHttp(`${url}/`, 180_000, 'The app');
  } catch (e) {
    killTree(child);
    throw new Error(`${e.message}\n--- dotnet output ---\n${log}`);
  }
  return { url, stop: () => killTree(child) };
}

/** Headless Chromium with remote debugging and a throwaway profile (never the user's own browser session). */
export async function startBrowser({ port }) {
  const profile = mkdtempSync(join(tmpdir(), 'tp-e2e-profile-'));
  const child = spawn(findBrowser(), [
    '--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
    `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`, 'about:blank',
  ], { stdio: 'ignore', detached: !windows });
  await waitForHttp(`http://127.0.0.1:${port}/json/version`, 30_000, 'The browser');
  return {
    port,
    stop: async () => {
      killTree(child);
      for (let i = 0; i < 10; i++) {        // the profile stays locked for a moment after the browser exits
        try { rmSync(profile, { recursive: true, force: true }); return; } catch { await sleep(300); }
      }
    },
  };
}

/** One page, driven over CDP, plus a tiny check/report API. */
export async function connect(debugPort) {
  const target = (await (await fetch(`http://127.0.0.1:${debugPort}/json/list`)).json()).find(t => t.type === 'page');
  const ws = new WebSocket(target.webSocketDebuggerUrl);
  await new Promise((resolve, reject) => { ws.addEventListener('open', resolve, { once: true }); ws.addEventListener('error', reject, { once: true }); });

  let nextId = 0;
  const pending = new Map();
  const loads = [];
  ws.addEventListener('message', e => {
    const m = JSON.parse(e.data);
    if (m.method === 'Page.loadEventFired') loads.splice(0).forEach(r => r());
    pending.get(m.id)?.(m);
    pending.delete(m.id);
  });
  const send = (method, params = {}) => new Promise(r => { const id = ++nextId; pending.set(id, r); ws.send(JSON.stringify({ id, method, params })); });

  await send('Page.enable');
  // --window-size doesn't reach the tab in headless mode (it renders at 500x320, below the phone breakpoint).
  await send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
  // Headless Edge can mark the tab hidden partway through a run (observed: visibilityState 'hidden', so no frames,
  // so requestAnimationFrame never fires and content-visibility rows never paint). Keep it focused and in front.
  await send('Emulation.setFocusEmulationEnabled', { enabled: true });

  const page = {
    failures: 0,
    send,
    close: () => ws.close(),

    /** Runs `body` as an async function in the page and returns its (JSON) result. */
    async evaluate(body) {
      const r = await send('Runtime.evaluate', { expression: `(async () => { ${body} })()`, awaitPromise: true, returnByValue: true });
      if (r.result.exceptionDetails) throw new Error(r.result.exceptionDetails.exception?.description ?? 'evaluation failed');
      return r.result.result.value;
    },
    async waitFor(expression, what, ms = 5000) {
      for (const end = Date.now() + ms; Date.now() < end; await sleep(50)) {
        if (await page.evaluate(`return Boolean(${expression})`)) return;
      }
      throw new Error(`timed out waiting for ${what} (url: ${await page.evaluate('return location.search')})`);
    },
    /** Navigate and wait for the NEW document's load event (Page.navigate returns before it). */
    async goto(url) {
      const loaded = new Promise(r => loads.push(r));
      await send('Page.navigate', { url });
      await loaded;
    },
    /**
     * Trusted key press (isTrusted), so the browser's own handling applies (Esc closing a dialog, Enter submitting a
     * form). Enter must carry text "
": without it the browser treats it as a non-character key and doesn't submit.
     */
    async key(key) {
      const text = key === 'Enter' ? String.fromCharCode(13) : undefined;
      for (const type of ['keyDown', 'keyUp'])
        await send('Input.dispatchKeyEvent', { type, key, code: key, windowsVirtualKeyCode: key === 'Escape' ? 27 : key === 'Enter' ? 13 : 0, text: type === 'keyDown' ? text : undefined });
    },
    async type(text) { await send('Input.insertText', { text }); },
    async clickAt(x, y) {
      for (const type of ['mousePressed', 'mouseReleased']) await send('Input.dispatchMouseEvent', { type, x, y, button: 'left', clickCount: 1 });
    },
    /**
     * Trusted click at the element's centre, once that point really hits the element. Rows use
     * content-visibility:auto, so a just-rendered row's contents only become hit-testable after the next frame:
     * a person can't click inside that gap, a script can. Fails (never hangs) if it doesn't settle in 3s.
     */
    async clickOn(selector) {
      if (await page.evaluate('return document.visibilityState') !== 'visible') await send('Page.bringToFront');
      let last = 'not checked';
      for (const end = Date.now() + 3000; Date.now() < end; await sleep(50)) {
        const [x, y, hit] = await page.evaluate(`
          await Promise.race([new Promise(r => requestAnimationFrame(r)), new Promise(r => setTimeout(r, 200))]);
          const el = document.querySelector(${JSON.stringify(selector)});
          if (!el) return [0, 0, 'no element matches the selector'];
          const r = el.getBoundingClientRect(), x = r.x + r.width / 2, y = r.y + r.height / 2;
          const top = document.elementFromPoint(x, y);
          return [x, y, el.contains(top) ? null : (top ? top.tagName + '.' + top.className : 'nothing')];`);
        if (!hit) { await page.clickAt(x, y); return; }
        last = hit;
      }
      throw new Error(`clicking ${selector} would hit ${last} instead`);
    },
    /** Puts real files into an <input type=file>; the page's own change handler runs. */
    async setFiles(selector, files) {
      const doc = await send('DOM.getDocument');
      const { result: { nodeId } } = await send('DOM.querySelector', { nodeId: doc.result.root.nodeId, selector });
      await send('DOM.setFileInputFiles', { nodeId, files });
    },
    check(name, ok, detail = '') {
      if (!ok) page.failures++;
      console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? `  — ${detail}` : ''}`);
    },
  };
  return page;
}
