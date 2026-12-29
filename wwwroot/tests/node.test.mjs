// Node runner for the client tests: node --test wwwroot/tests/node.test.mjs   (Node 22+, no npm install)
// DOM tests are reported as skipped; run /tests/ in a browser for those.
import { test } from 'node:test';
import { tests } from './tests.js';

for (const t of tests) {
  test(`${t.group}: ${t.name}`, { skip: t.dom && 'needs a DOM: open /tests/ in a browser' }, t.fn);
}
