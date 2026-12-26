// "Verbessern" in the web viewer with Playwright's headless shell (playwright-core): opens a photo, tries a look and a slider, compares, asks before dropping changes,
// saves, looks at the photo again, resets it; then a phone, upright and on its side. Run against a local stack (registers the first account or signs in as it,
// adds the sample folder as a storage when there is none):
//   npm i playwright-core; node tests/e2e/improve.js [folder for the screenshots]
// MATPHOTO_URL (default http://localhost:4830), MATPHOTO_STORAGE (the sample folder as the server sees it, default /storage/sample), MATPHOTO_PHOTO (a part of
// the file name of the photo to open; none: the first photo).
const { chromium } = require('playwright-core');
const fs = require('fs');
const path = require('path');
const BASE = process.env.MATPHOTO_URL || 'http://localhost:4830';
const STORAGE = process.env.MATPHOTO_STORAGE || '/storage/sample';
const PHOTO = process.env.MATPHOTO_PHOTO || '';
const OUT = process.argv[2] || path.join(__dirname, 'shots');
fs.mkdirSync(OUT, { recursive: true });
const errors = [];
const check = (ok, what) => { if (!ok) errors.push('check failed: ' + what); console.log(ok ? 'ok' : 'FAILED', what); };

(async () => {
  const browser = await chromium.launch({ ...__launchTarget('msedge'), headless: true });
  const context = await browser.newContext({ viewport: { width: 1440, height: 900 }, locale: 'de-DE', serviceWorkers: 'block' });
  context.setDefaultTimeout(15000);
  const page = await context.newPage();
  const watch = p => {
    p.on('pageerror', e => errors.push('pageerror ' + e.message));
    p.on('console', m => { if (m.type() === 'error') errors.push('console ' + m.text()); });
    p.on('response', r => { if (r.status() >= 400) errors.push('HTTP ' + r.status() + ' ' + r.url()); });
  };
  watch(page);
  const shot = async (name, p = page) => { await p.screenshot({ path: path.join(OUT, name + '.png') }); console.log('shot', name); };

  // ---- an account and a library ----
  await page.goto(BASE + '/Account/Register');
  if (await page.locator('input[name="DisplayName"]').count()) await page.fill('input[name="DisplayName"]', 'Ada Admin');
  else await page.goto(BASE + '/Account/Login');
  await page.fill('input[name="Email"]', 'admin@example.com');
  await page.fill('input[name="Password"]', 'Start12345');
  await Promise.all([page.waitForNavigation(), page.locator('form:has(input[name="Password"]) button[type="submit"]').first().click()]);
  const scans = async () => (await (await page.request.get(BASE + '/live/scans')).json()).scans;
  if (!(await scans()).length) {
    await page.goto(BASE + '/Admin/Storages/Edit');
    await page.fill('input[name="Name"]', 'Beispiel-NAS');
    await page.locator('input[name="Kind"][value="Local"]').check({ force: true });
    await page.fill('input#RootPath', STORAGE);
    await Promise.all([page.waitForNavigation(), page.locator('.md-btn-row button[type="submit"]').first().click()]);
    await page.locator('input[name="Everyone"][value="Editor"]').check({ force: true });
    await Promise.all([page.waitForNavigation(), page.locator('form[action*="Everyone"] button[type="submit"]').click()]);
  }
  for (let i = 0; i < 90 && !(await scans()).some(s => s.phase === 'done'); i++) await page.waitForTimeout(1000);

  // ---- the photo ----
  const timeline = await (await page.request.get(BASE + '/live/timeline')).json();
  let id = 0;
  for (const bucket of timeline.buckets) {
    const items = (await (await page.request.get(`${BASE}/live/items?bucket=${bucket.k ?? bucket.key}`)).json()).items.filter(x => !x.v);
    for (const item of items) {
      if (id) break;
      const d = await (await page.request.get(`${BASE}/live/media/${item.i}`)).json();
      if (d.canDevelop && d.name.includes(PHOTO)) id = item.i;
    }
    if (id) break;
  }
  check(id > 0, 'a photo to improve');
  await page.goto(`${BASE}/Photos#m${id}`);
  await page.waitForSelector('.md-viewer:not([hidden]) .md-viewer__img');
  const button = page.locator('[data-v="improve"]');
  await button.waitFor();
  await page.waitForTimeout(600);
  await shot('improve-viewer');

  // ---- the page ----
  const drafts = [];
  page.on('requestfinished', async r => { if (r.url().includes('/draft')) drafts.push({ url: r.url(), ms: Math.round(r.timing().responseEnd) }); });
  await button.click();
  await page.waitForSelector('.md-tone');
  await page.waitForFunction(() => [...document.querySelectorAll('.md-look img')].every(i => i.src && i.complete && i.naturalWidth));
  check(await page.locator('.md-look').count() === 8, 'the original and seven looks');
  check(await page.locator('.md-look[data-look="original"]').getAttribute('aria-pressed') === 'true', 'nothing is set: the original is marked');
  check(await page.locator('.md-tone__row').count() === 7, 'seven sliders');
  console.log('drafts', drafts.map(d => `${/edge=(\d+)/.exec(d.url)[1]}px ${d.ms} ms`).join(', '));
  await shot('improve-original');

  const full = () => page.waitForFunction(() => { const e = document.querySelector('.md-tone__img'); return e.src.startsWith('blob:') && e.complete; });
  await page.locator('.md-look[data-look="dramatic-sky"]').click();
  await page.waitForTimeout(1500);
  await full();
  check(await page.locator('#md-tone-sky').inputValue() === '70', 'a look sets the sliders');
  check(await page.locator('.md-look[data-look="dramatic-sky"]').getAttribute('aria-pressed') === 'true', 'the look is marked');
  await shot('improve-look');
  await page.emulateMedia({ colorScheme: 'dark' });
  await page.waitForTimeout(300);
  await shot('improve-look-dark');
  await page.emulateMedia({ colorScheme: 'light' });

  // a slider: many changes, few drafts; the last one counts
  drafts.length = 0;
  await page.evaluate(async () => {
    const slider = document.getElementById('md-tone-exposure');
    for (let i = 1; i <= 20; i++) { slider.value = i * 0.05; slider.dispatchEvent(new Event('input', { bubbles: true })); await new Promise(r => setTimeout(r, 25)); }
    slider.dispatchEvent(new Event('change', { bubbles: true }));
  });
  await page.waitForTimeout(1500);
  check(drafts.length > 0 && drafts.length < 20, `one draft at a time while a slider moves (${drafts.length})`);
  check(decodeURIComponent(drafts.at(-1).url).includes('"exposure":1') && !drafts.at(-1).url.includes('edge=800'), 'the last draft has the last value in full');
  check(await page.locator('.md-look[aria-pressed="true"]').count() === 0, 'other values: no look is marked');
  check((await page.locator('.md-tone__row:has(#md-tone-exposure) output').textContent()) === '+1,00', 'the exposure in the numbers of the page');

  await page.keyboard.press('y');
  await page.waitForTimeout(900);
  check(await page.locator('.md-tone__line').isVisible(), 'Y: before and after');
  await shot('improve-compare');
  await page.keyboard.press('y');

  // Escape asks, and staying keeps the values
  await page.locator('#md-tone-exposure').focus();
  await page.keyboard.press('Escape');
  await page.waitForSelector('.mat-modal, dialog[open]');
  await page.locator('.mat-modal button, dialog[open] button').filter({ hasText: 'Abbrechen' }).first().click();
  check(await page.locator('#md-tone-exposure').inputValue() === '1', 'staying keeps the values');

  // ---- saved ----
  const before = (await (await page.request.get(`${BASE}/live/media/${id}`)).json()).hash;
  await page.locator('.md-tone__head .mat-btn--primary').click();
  await page.waitForSelector('.md-tone', { state: 'detached' });
  const saved = await (await page.request.get(`${BASE}/live/media/${id}`)).json();
  check(saved.developed && saved.hash !== before, 'the photo has a development');
  const state = await (await page.request.get(`${BASE}/live/media/${id}/develop`)).json();
  check(state.develop.sky === 70 && state.develop.exposure === 1 && state.develop.cropRight === 1, 'the values are in the sidecar');
  await page.waitForFunction(() => document.querySelector('.md-viewer__img')?.src.includes('/preview?v='), null, { timeout: 30000 });
  check((await page.locator('.md-viewer__img').getAttribute('src')).includes(saved.hash), 'the viewer shows the new development');
  check(await page.evaluate(k => [...document.querySelectorAll('.md-tile img')].some(i => i.src.includes(k)), saved.hash), 'and so does its tile');
  await page.waitForTimeout(500);
  await shot('improve-saved');

  // ---- a phone ----
  const phone = await context.newPage();
  watch(phone);
  await phone.setViewportSize({ width: 390, height: 844 });
  await phone.emulateMedia({ colorScheme: 'dark' });
  await phone.goto(`${BASE}/Photos#m${id}`);
  await phone.locator('[data-v="improve"]').click();
  await phone.waitForSelector('.md-tone');
  await phone.waitForFunction(() => [...document.querySelectorAll('.md-look img')].every(i => i.src && i.complete && i.naturalWidth));
  const boxes = await phone.evaluate(() => ['.md-tone__photo', '.md-looks', '.md-viewer__info'].map(s => { const b = document.querySelector(s).getBoundingClientRect(); return [Math.round(b.top), Math.round(b.bottom)]; }));
  check(boxes[0][1] <= boxes[1][0] + 1 && boxes[1][1] <= boxes[2][0] + 1 && boxes[0][1] - boxes[0][0] > 200, 'phone: the photo, the looks and the sliders one under the other ' + JSON.stringify(boxes));
  check(await phone.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'phone: nothing is wider than the screen');
  await shot('improve-phone', phone);
  await phone.setViewportSize({ width: 844, height: 390 });
  await phone.waitForTimeout(700);
  await shot('improve-phone-side', phone);
  await phone.setViewportSize({ width: 390, height: 844 });

  // back to the photo as it was
  await phone.locator('.md-tone__foot .mat-btn').first().click();
  await phone.waitForTimeout(600);
  await phone.locator('.md-tone__head .mat-btn--primary').click();
  await phone.waitForSelector('.md-tone', { state: 'detached' });
  check((await (await phone.request.get(`${BASE}/live/media/${id}`)).json()).hash === before, 'reset: the photo as it was');

  await browser.close();
  if (errors.length) { console.log('\nERRORS\n' + errors.join('\n')); process.exit(1); }
  console.log('\nall good');
})().catch(e => { console.error(e); if (errors.length) console.log(errors.join('\n')); process.exit(1); });

// The browser of this run: on Windows Playwright's own headless shell, never Edge or Chrome – at start-up they check for a blank Windows password by signing in
// without one, a fresh profile does so every time, and ten failed sign-ins lock the account. Elsewhere the channel it was given.
function __launchTarget(channel) {
  if (process.platform !== 'win32') return channel ? { channel } : {};
  const fs = process.getBuiltinModule('fs'), path = process.getBuiltinModule('path');
  const custom = process.env.PLAYWRIGHT_BROWSERS_PATH;
  const root = custom && custom !== '0' ? custom : path.join(process.env.LOCALAPPDATA || '', 'ms-playwright');
  const shells = fs.existsSync(root) ? fs.readdirSync(root).filter(d => d.startsWith('chromium_headless_shell-')) : [];
  shells.sort((a, b) => Number(b.split('-')[1]) - Number(a.split('-')[1]));
  for (const d of shells) {
    const exe = path.join(root, d, 'chrome-headless-shell-win64', 'chrome-headless-shell.exe');
    if (fs.existsSync(exe)) return { executablePath: exe };
  }
  throw new Error(`No Playwright headless shell under ${root}: run "npx playwright-core install chromium-headless-shell" (never Edge or Chrome on Windows).`);
}
