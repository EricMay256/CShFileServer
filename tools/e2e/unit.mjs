// The client unit tests (wwwroot/tests), run in the real browser: the DOM tests that `node --test` has to skip.

export default async function unit(page, { baseUrl }) {
  await page.goto(`${baseUrl}/tests/`);
  await page.waitFor(`document.body.dataset.done === 'true'`, 'the client test page to finish', 30_000);
  const result = await page.evaluate(`return {
    summary: document.getElementById('summary').textContent,
    failed: [...document.querySelectorAll('li.fail')].map(li => li.textContent),
  }`);
  page.check(`client unit tests in the browser: ${result.summary}`, result.failed.length === 0, result.failed.join(' | '));
}
