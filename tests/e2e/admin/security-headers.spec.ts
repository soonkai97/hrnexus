import { expect, test } from '@playwright/test';

// What the web server sends with every page. The weekly ZAP scan accepts inline styles (rule 10055), and that rule also covers every
// other weakness in the policy, so the exact policy is held here: loosening it must fail a test, not disappear into an accepted finding.
const CSP =
  "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; font-src 'self' data:; img-src 'self' data: blob:; " +
  "connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'; object-src 'none'";

const COMMON: Record<string, string> = {
  'x-content-type-options': 'nosniff',
  'x-frame-options': 'DENY',
  'referrer-policy': 'strict-origin-when-cross-origin',
  'cross-origin-opener-policy': 'same-origin',
  'cross-origin-resource-policy': 'same-origin',
  server: 'nginx',
};

test.describe('Web server headers', () => {
  test('every kind of response carries the security headers and hides the server version', async ({
    request,
  }) => {
    const script = /src="(main-[^"]+\.js)"/.exec(await (await request.get('/')).text())![1];
    for (const path of [
      '/',
      '/staff',
      '/maintenance.html',
      '/api/health',
      `/${script}`,
      '/ngsw.json',
    ]) {
      const res = await request.get(path);
      expect(res.status(), path).toBe(200);
      expect(res.headers(), path).toMatchObject(COMMON);
    }
  });

  test('the app page is sent with the strict content policy and is never stored', async ({
    request,
  }) => {
    for (const path of ['/', '/staff', '/index.html']) {
      const headers = (await request.get(path)).headers();
      expect(headers['content-security-policy'], path).toBe(CSP);
      expect(headers['cache-control'], path).toContain('no-store');
    }
    expect((await request.get('/maintenance.html')).headers()['cache-control']).toBe('no-store');
  });

  test('files named by their content are kept for a year, but not the update files or a missing file', async ({
    request,
  }) => {
    const html = await (await request.get('/')).text();
    const script = /src="(main-[^"]+\.js)"/.exec(html)![1];
    const style = /href="(styles-[^"]+\.css)"/.exec(html)![1];
    for (const file of [script, style])
      expect((await request.get(`/${file}`)).headers()['cache-control'], file).toContain(
        'immutable',
      );
    for (const file of ['ngsw.json', 'ngsw-worker.js'])
      expect((await request.get(`/${file}`)).headers()['cache-control'] ?? '', file).not.toContain(
        'immutable',
      );

    // A file asked for during a release may be missing for a moment; remembering that for a year would break the app for that person.
    const missing = await request.get('/main-ABCDEFGH.js');
    expect(missing.status()).toBe(404);
    expect(missing.headers()['cache-control'] ?? '').not.toContain('immutable');
  });

  test('the font comes from the app itself and no other site is contacted', async ({
    page,
    baseURL,
  }) => {
    const elsewhere: string[] = [];
    page.on('request', (r) => {
      if (r.url().startsWith('http') && new URL(r.url()).origin !== new URL(baseURL!).origin)
        elsewhere.push(r.url());
    });
    await page.goto('/auth/login');
    await expect(page.locator('input').first()).toBeVisible();
    const loaded = await page.evaluate(async () => {
      await document.fonts.ready;
      const family = getComputedStyle(document.body).fontFamily.split(',')[0].replace(/["']/g, '');
      return [...document.fonts].some(
        (f) => f.family.replace(/["']/g, '') === family && f.status === 'loaded',
      );
    });
    expect(loaded, 'the first font of the page is loaded').toBe(true);
    expect(elsewhere).toEqual([]);
  });
});
