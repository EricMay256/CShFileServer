// Performance measurements on a large generated root:   node tools/perf/measure.mjs [--files 100000]
// Builds (once, then reused) a stress root in the temp folder:
//   big/   N files in one folder (default 100,000)
//   tree/  4 levels x 10 folders wide (11,110 folders) with 2 files in each
// then starts the app on it and reports server times and payload sizes, and client render costs in headless
// Edge/Chrome (User Timing marks the component records). Needs the same things as tools/e2e/run.mjs.

import { existsSync, mkdirSync, writeFileSync, readdirSync } from 'node:fs';
import { request } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { connect, startApp, startBrowser } from '../e2e/lib.mjs';

const files = Number(process.argv[process.argv.indexOf('--files') + 1] || 100_000) || 100_000;
const root = join(tmpdir(), `tp-perf-root-${files}`);
const ms = t => `${t.toFixed(0)} ms`;
const kb = n => n >= 1024 * 1024 ? `${(n / 1024 / 1024).toFixed(1)} MB` : `${(n / 1024).toFixed(0)} KB`;

function buildRoot() {
  const big = join(root, 'big');
  if (existsSync(big) && readdirSync(big).length === files) return false;
  console.log(`Creating ${files.toLocaleString()} files in ${big} (once; reused by later runs)…`);
  mkdirSync(big, { recursive: true });
  for (let i = 0; i < files; i++) writeFileSync(join(big, `file-${String(i).padStart(6, '0')}.txt`), 'x'.repeat(i % 100));
  const level = (dir, depth) => {
    for (let i = 0; i < 10; i++) {
      const sub = join(dir, `d${depth}-${i}`);
      mkdirSync(sub, { recursive: true });
      writeFileSync(join(sub, 'a.txt'), 'aa');
      writeFileSync(join(sub, `needle-${depth}-${i}.log`), 'nnnn');
      if (depth < 4) level(sub, depth + 1);
    }
  };
  level(join(root, 'tree'), 1);
  return true;
}

/** GET with Accept-Encoding, counting the bytes actually sent (node:http doesn't decompress). */
function get(url, encoding) {
  return new Promise((resolve, reject) => {
    const start = performance.now();
    const req = request(url, { headers: { 'Accept-Encoding': encoding ?? 'identity' } }, res => {
      let bytes = 0;
      res.on('data', chunk => { bytes += chunk.length; });
      res.on('end', () => resolve({ status: res.statusCode, bytes, ms: performance.now() - start, encoding: res.headers['content-encoding'] ?? 'none' }));
    });
    req.on('error', reject);
    req.end();
  });
}

const median = values => [...values].sort((a, b) => a - b)[Math.floor(values.length / 2)];

async function server(baseUrl) {
  console.log('\n# Server');
  for (const [label, path] of [['listing of big/ (100k entries)', 'api/files?path=big'], ['search "needle" in tree/ (11k folders)', 'api/files/search?path=tree&q=needle&limit=1000']]) {
    await get(`${baseUrl}/${path}`);                                    // warm up (JIT, disk cache)
    const runs = [];
    for (let i = 0; i < 5; i++) runs.push(await get(`${baseUrl}/${path}`));
    const br = await get(`${baseUrl}/${path}`, 'br');
    console.log(`${label}: median ${ms(median(runs.map(r => r.ms)))} | ${kb(runs[0].bytes)} raw, ${kb(br.bytes)} brotli`);
  }
}

async function client(page, baseUrl) {
  console.log('\n# Client (headless browser, 1280x900)');
  const renders = `performance.getEntriesByName('fb:render').map(e => e.duration)`;
  const t0 = performance.now();
  await page.goto(`${baseUrl}/?open=1&path=big`);
  await page.waitFor(`document.querySelector('.status')?.textContent.includes('files')`, 'big listing', 120_000);
  const total = performance.now() - t0;
  const first = await page.evaluate(`return {
    render: ${renders}.at(-1), rows: document.querySelectorAll('.rows .row').length,
    nodes: document.getElementsByTagName('*').length, heapMB: performance.memory ? performance.memory.usedJSHeapSize / 1048576 : null }`);
  console.log(`open big/: ${ms(total)} from navigation to rendered | render ${ms(first.render)} | ${first.rows.toLocaleString()} rows in the DOM, ${first.nodes.toLocaleString()} elements${first.heapMB ? `, JS heap ${first.heapMB.toFixed(0)} MB` : ''}`);

  const before = await page.evaluate(`return ${renders}.length`);
  await page.clickOn('button[data-sort=size]');
  await page.waitFor(`${renders}.length > ${before}`, 'resort', 60_000);
  console.log(`re-sort by size: render ${ms(await page.evaluate(`return ${renders}.at(-1)`))}`);

  const scroll = await page.evaluate(`
    const t = document.querySelector('.table'); const start = performance.now(); let frames = 0;
    await new Promise(done => { const step = () => { t.scrollTop += 400; frames++; frames < 60 ? requestAnimationFrame(step) : done(); }; requestAnimationFrame(step); });
    return (performance.now() - start) / frames;`);
  console.log(`scrolling: ${scroll.toFixed(1)} ms per frame over 60 frames (16.7 = 60 fps)`);

  const selectStart = await page.evaluate(`
    const t = performance.now(); document.querySelector('.select-all').click();
    return performance.now() - t;`);
  console.log(`select all: ${ms(selectStart)}`);
}

buildRoot();
const app = await startApp({ port: 5198, root });
const browser = await startBrowser({ port: 9338 });
let page;
try {
  await server(app.url);
  page = await connect(browser.port);
  await client(page, app.url);
} finally {
  page?.close();
  await browser.stop();
  app.stop();
}
