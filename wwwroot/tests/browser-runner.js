// Browser runner for tests.js: every test, including the DOM ones. Served by `dotnet run` at /tests/, never published.
import { h } from '../js/dom.js';
import { run } from './tests.js';

const out = document.getElementById('out');
const summary = document.getElementById('summary');
const groups = new Map();

const results = await run(r => {
  if (!groups.has(r.group)) {
    const list = h('ul');
    out.append(h('h2', null, r.group), list);
    groups.set(r.group, list);
  }
  groups.get(r.group).append(h('li', { class: r.status },
    `${r.status === 'pass' ? '✓' : '✗'} ${r.name}`,
    r.error && h('pre', null, r.error.message)));
});

const passed = results.filter(r => r.status === 'pass').length;
summary.textContent = `${passed} / ${results.length} passing`;
summary.className = passed === results.length ? 'pass' : 'fail';
document.body.dataset.done = 'true';                       // lets a headless check know the run finished
if (window.__xss) summary.textContent += ' — XSS FIRED: a string was parsed as HTML';
