// End-to-end walk through MatPhoto with Playwright's headless shell (playwright-core): register, storage, scan, grid, viewer, favourite, list, albums, explore, search,
// duplicates, the import of a folder waiting in the import folder (its review: an album skipped, a photo moved, a new album of a selection, a merge, the viewer,
// the warning before leaving, Enter in a field, Wie das Album, a refused move, a reject the import rules gave – it acts in an album imported, waits with an
// album skipped, and Importieren imports it out of that album; the run and what still waits), a phone in dark mode. Run against a fresh local stack with fresh sample photos:
//   npm i playwright-core; node tests/e2e/walk.js [folder for the screenshots]
// MATPHOTO_URL (default http://localhost:4830), MATPHOTO_STORAGE (the sample folder as the server sees it, default /storage/sample) and MATPHOTO_SAMPLE (the same
// folder on this disk, default ./sample-data): its Inbox is moved into the import folder (Imports/Kamera) before the first scan – it waits there for the import.
const { chromium } = require('playwright-core');
const fs = require('fs');
const path = require('path');
const BASE = process.env.MATPHOTO_URL || 'http://localhost:4830';
const STORAGE = process.env.MATPHOTO_STORAGE || '/storage/sample';
const SAMPLE = process.env.MATPHOTO_SAMPLE || path.join(__dirname, '..', '..', 'sample-data');
const OUT = process.argv[2] || path.join(__dirname, 'shots');
fs.mkdirSync(OUT, { recursive: true });
const errors = [];
const log = (...a) => console.log(...a);
const check = (ok, what) => { if (!ok) errors.push('check failed: ' + what); log(ok ? 'ok' : 'FAILED', what); };

// the inbox of the samples waits in the import folder of the library (never scanned): Wartet auf dich → Einsortieren
const inbox = path.join(SAMPLE, 'Inbox'), waiting = path.join(SAMPLE, 'Imports', 'Kamera');
if (fs.existsSync(inbox) && !fs.existsSync(waiting)) {
  fs.mkdirSync(path.dirname(waiting), { recursive: true });
  fs.renameSync(inbox, waiting);
}

(async () => {
  const browser = await chromium.launch({ ...__launchTarget('msedge'), headless: true });
  const context = await browser.newContext({ viewport: { width: 1440, height: 900 }, locale: 'de-DE' });
  const page = await context.newPage();
  page.on('pageerror', e => errors.push('pageerror ' + page.url() + ' ' + e.message));
  page.on('console', m => { if (m.type() === 'error') errors.push('console ' + page.url() + ' ' + m.text()); });
  page.on('response', r => { if (r.status() >= 500) errors.push('HTTP ' + r.status() + ' ' + r.url()); });
  const shot = async (name, p = page) => { await p.screenshot({ path: path.join(OUT, name + '.png') }); log('shot', name); };

  // register the first account (the administrator), or sign in
  await page.goto(BASE + '/Account/Register');
  if (await page.locator('input[name="DisplayName"]').count()) {
    await page.fill('input[name="DisplayName"]', 'Ada Admin');
    await page.fill('input[name="Email"]', 'admin@example.com');
    await page.fill('input[name="Password"]', 'Start12345');
    await Promise.all([page.waitForNavigation(), page.locator('form:has(input[name="Password"]) button[type="submit"]').first().click()]);
  }
  if (page.url().includes('/Account/Login') || page.url().includes('/Account/Register')) {
    await page.goto(BASE + '/Account/Login');
    await page.fill('input[name="Email"]', 'admin@example.com');
    await page.fill('input[name="Password"]', 'Start12345');
    await Promise.all([page.waitForNavigation(), page.locator('form:has(input[name="Password"]) button[type="submit"]').first().click()]);
  }
  log('signed in at', page.url());
  await shot('01-photos-empty');

  // the storage: the sample folder, everybody Editor
  await page.goto(BASE + '/Admin/Storages');
  if (!(await page.content()).includes('Beispiel-NAS')) {
    await page.goto(BASE + '/Admin/Storages/Edit');
    await page.fill('input[name="Name"]', 'Beispiel-NAS');
    await page.locator('input[name="Kind"][value="Local"]').check({ force: true });
    await page.fill('input#RootPath', STORAGE);
    await shot('02-storage-edit');
    await Promise.all([page.waitForNavigation(), page.locator('.md-btn-row button[type="submit"]').first().click()]);
    log('after create', page.url());
    await page.locator('input[name="Everyone"][value="Editor"]').check({ force: true });
    await Promise.all([page.waitForNavigation(), page.locator('form[action*="Everyone"] button[type="submit"]').click()]);
  }

  // wait for the scan
  let library = null;
  for (let i = 0; i < 90; i++) {
    const r = await page.request.get(BASE + '/live/scans');
    const j = await r.json();
    const s = j.scans.find(x => x.name === 'Beispiel-NAS');
    if (s && s.phase === 'done') { log('scan', s.result); library = s.id; break; }
    if (s && s.phase === 'failed') { errors.push('scan failed ' + s.result); break; }
    await page.waitForTimeout(2000);
  }
  await page.goto(BASE + '/Admin/Scans');
  await shot('03-scans');

  // the timeline
  await page.goto(BASE + '/Photos');
  await page.waitForSelector('.md-tile img', { timeout: 20000 });
  await page.waitForTimeout(1500);
  const tiles = await page.locator('.md-tile').count();
  log('tiles', tiles);
  await shot('04-photos');

  // the viewer: open, next, info, favourite
  await page.locator('.md-tile').first().click();
  await page.waitForSelector('.md-viewer:not([hidden]) .md-viewer__img');
  await page.waitForTimeout(800);
  await page.keyboard.press('ArrowRight');
  await page.waitForTimeout(800);
  await page.keyboard.press('i');
  await page.waitForSelector('.md-viewer__info:not([hidden]) .md-fact');
  await page.waitForTimeout(500);
  await shot('05-viewer-info');
  await page.keyboard.press('f');
  await page.waitForTimeout(500);
  await page.keyboard.press('Escape');
  await page.waitForTimeout(500);
  if (await page.locator('.md-viewer:not([hidden])').count()) errors.push('viewer did not close');

  // select two photos and put them on a new list
  await page.locator('.md-tile').nth(2).click({ modifiers: ['Control'] });
  await page.locator('.md-tile').nth(3).click();
  await page.waitForSelector('[data-selbar]:not([hidden])');
  await shot('06-selection');
  await page.locator('[data-sel-action="list"]').click();

  await page.waitForSelector('dialog[open] #md-newlist');
  await page.fill('#md-newlist', 'Girlande Max Geburtstag');
  await page.locator('dialog[open] [data-new-list] button[type="submit"]').click();
  await page.waitForTimeout(1000);

  // albums, an album, explore, favourites, the list, search, duplicates
  for (const [url, name] of [['/Albums', '07-albums'], ['/Explore', '09-explore'], ['/Favorites', '10-favorites'], ['/Lists', '11-lists'], ['/Search?q=Gardasee', '12-search'], ['/Duplicates', '13-duplicates'], ['/Admin/System?tab=thumbnails', '14-system']]) {
    await page.goto(BASE + url);
    await page.waitForTimeout(1500);
    await shot(name);
  }
  await page.goto(BASE + '/Albums');
  await page.locator('.md-card').first().click();
  await page.waitForSelector('.md-tile img');
  await page.waitForTimeout(800);
  await shot('08-album');

  // the import rules of the library: screenshots are rejected (the default only suggests them)
  await page.goto(`${BASE}/Import/Rules/${library}`);
  await page.locator('input[name="Rules[0].Then"][value="reject"]').check({ force: true });
  await Promise.all([page.waitForNavigation(), page.locator('.md-btn-row button[type="submit"]').first().click()]);
  check(await page.locator('input[name="Rules[0].Then"][value="reject"]').isChecked(), 'the import rule rejects screenshots');

  // the import: the folder waiting in the import folder, sorted into albums through its review
  await page.goto(BASE + '/Import');
  await page.waitForTimeout(800);
  await shot('15-import');
  const kamera = page.locator('section[aria-labelledby="import-waiting"] tr', { hasText: 'Kamera' });
  check(await kamera.count() === 1, 'Wartet auf dich lists the folder Kamera');
  await Promise.all([page.waitForNavigation(), kamera.locator('button[type="submit"]').click()]);
  for (let i = 0; i < 60 && !(await page.locator('.md-group').count()); i++) {
    await page.waitForTimeout(2000);
    if (!(await page.locator('[data-import-status]').count())) await page.reload();
  }
  const reviewUrl = page.url().split('#')[0];
  const groupsOf = () => page.locator('.md-group').evaluateAll(s => s.map(g => ({
    id: g.dataset.group, title: g.querySelector('[data-group-title]').textContent.trim(), action: g.dataset.action,
    files: JSON.parse(document.querySelector('[data-review-files]').textContent).groups[g.dataset.group].length })));
  // the tiles of an album are made when it comes near the window
  const ready = async (p = page) => {
    for (const strip of await p.locator('.md-group [data-import-strip]').all()) {
      await strip.scrollIntoViewIfNeeded();
      await strip.locator('.md-strip__item').first().waitFor();
    }
    await p.locator('.md-group').first().scrollIntoViewIfNeeded();
  };
  // a select of the toolkit (a picker): open it, choose
  const pick = async (id, value) => {
    const wrap = page.locator(`#${id}`).locator('xpath=ancestor::div[contains(concat(" ", @class, " "), " mat-picker ")][1]');
    await wrap.locator('.mat-picker__trigger').click();
    await wrap.locator(`.mat-picker__option[data-value="${value}"]`).click();
  };
  const submitted = async click => { await Promise.all([page.waitForNavigation(), click()]); await page.waitForSelector('.md-group'); await ready(); };
  await ready();
  let groups = await groupsOf();
  log('suggested', groups);
  const [munich, berlin] = groups.filter(g => g.files >= 6);
  const [screenshots, june] = groups.filter(g => g.files < 6);
  check(groups.length >= 4 && munich && berlin && screenshots && june, 'the analysis suggests the day in Munich, the zoo in Berlin and the screenshots of May and June');
  check(await page.locator('.md-strip__item:not([data-kind="duplicate"])').first().getAttribute('data-sub').then(s => !/Imports\//.test(s || '')), 'a tile names no internal path');

  // Enter in a field submits nothing (the form's first submit button is a disabled one – never the first item of a menu, a merge)
  for (const field of [page.locator('[data-group-name]:visible').first(), page.locator('input[name="TargetFolder"]')]) {
    await field.press('Enter');
    await page.waitForTimeout(800);
  }
  check(page.url().split('#')[0] === reviewUrl && (await groupsOf()).length === groups.length, 'Enter in a field of the review merges nothing and sends nothing');

  // skip the album of Berlin (it waits again after the run)
  await pick(`group-fate-${berlin.id}`, 'skip');
  check(await page.locator(`#group-${berlin.id}`).getAttribute('data-action') === 'skip', 'Überspringen marks the album');

  // a reject the rule gave (MatPhoto's ImportService.Imports): it acts in an album imported; with its album skipped the screenshot waits with it (shown as
  // the album); Ablehnen and Importieren make the action the person's own – the album skipped does not hold it back
  const ruled = g => page.locator(`#group-${g.id} [data-kind="group"][data-rule-action="reject"]`).first();
  const fatesPosted = async () => JSON.parse(await page.locator('[data-item-fates]').evaluate(e => e.value));
  const juneShot = ruled(june);
  const juneId = await juneShot.getAttribute('data-import-item');
  check(await ruled(screenshots).getAttribute('data-fate') === 'reject' && await juneShot.getAttribute('data-fate') === 'reject'
    && (await juneShot.locator('.md-strip__open').getAttribute('aria-label')).endsWith('· Abgelehnt'), 'a reject the rule gave shows in an album imported');
  await pick(`group-fate-${june.id}`, 'skip');
  check(await juneShot.getAttribute('data-fate') === '' && !(await juneShot.locator('.md-strip__open').getAttribute('aria-label')).includes('·'),
    'with its album skipped it waits with the album, not rejected');
  await juneShot.locator('.md-strip__open').click();
  await page.waitForSelector('.md-viewer:not([hidden])');
  check(await page.locator('.md-viewer__fate[data-fate=""][aria-pressed="true"]').count() === 1 && await page.locator('.md-viewer__fate.is-inherited[data-fate="skip"]').count() === 1,
    'the viewer shows it as its album: skipped');
  await page.keyboard.press('x');
  check(await juneShot.getAttribute('data-fate') === 'reject' && (await fatesPosted())[juneId] === 'reject-own', 'Ablehnen there is the person\'s own reject (reject-own)');
  await page.keyboard.press('u');
  check(await juneShot.getAttribute('data-fate') === 'import' && (await fatesPosted())[juneId] === 'import' && await page.locator('.md-viewer__fate[data-fate="import"][aria-pressed="true"]').count() === 1,
    'Importieren there imports it (import, not as the album skipped)');
  await page.keyboard.press('Escape');

  // the viewer: X rejects the photo shown, the button says so; it steps only through the files of the albums
  await page.locator(`#group-${munich.id} .md-strip__open`).first().click();
  await page.waitForSelector('.md-viewer:not([hidden]) .md-viewer__img');
  await page.keyboard.press('x');
  check(await page.locator('.md-viewer__fate[data-fate="reject"][aria-pressed="true"]').count() === 1, 'X rejects in the viewer');
  const viewerCount = await page.locator('.md-viewer__title small').textContent();
  check(viewerCount.includes(`von ${groups.reduce((n, g) => n + g.files, 0)}`), 'the viewer counts the files of the albums: ' + viewerCount);
  await page.waitForTimeout(600);
  await shot('web-review-viewer');
  await page.keyboard.press('Escape');

  // Ablehnen of a selection – the tile and its name say so –, then "Wie das Album": the photo follows its album again
  const third = page.locator(`#group-${munich.id} [data-kind="group"]`).nth(2);
  await third.locator('[data-select]').check();
  await page.locator('[data-review-selbar] [data-sel-fate="reject"]').click();
  check(await third.getAttribute('data-fate') === 'reject' && (await third.locator('.md-strip__open').getAttribute('aria-label')).endsWith('· Abgelehnt'),
    'Ablehnen marks the photo and its name says so');
  await third.locator('[data-select]').check();
  await page.locator('[data-review-selbar] [data-sel-fate=""]').click();
  check(await third.getAttribute('data-fate') === '' && !(await third.locator('.md-strip__open').getAttribute('aria-label')).includes('·'), 'Wie das Album lets it follow its album again');

  // one photo into the album of the screenshots: the selection and its bar; the form (the skip, the reject) is saved first
  const boxes = sel => page.locator(`#group-${sel} [data-select]`);
  await boxes(munich.id).nth(1).check();
  await page.waitForSelector('[data-review-selbar]:not([hidden])');
  await page.waitForTimeout(300);
  await shot('web-review-selection');
  await page.locator('[data-menu-toggle="review-move-menu"]').click();
  await submitted(() => page.locator(`#review-move-menu [data-album="${screenshots.id}"]`).click());
  groups = await groupsOf();
  check(groups.find(g => g.id === screenshots.id)?.files === screenshots.files + 1, 'the photo moved into the other album');
  check(groups.find(g => g.id === berlin.id)?.action === 'skip', 'the skip was saved before the move');
  check(await page.locator(`#group-${munich.id} [data-fate="reject"]`).count() === 1, 'the reject was saved before the move');
  check(await page.locator(`#group-${june.id} [data-import-item="${juneId}"]`).getAttribute('data-fate') === 'import' && groups.find(g => g.id === june.id)?.action === 'skip'
    && await ruled(screenshots).getAttribute('data-fate') === 'reject', 'the screenshot imported out of its album skipped was saved, the reject the rule gave the other one stays');

  // a new album of three photos (a box, then Shift on the third), then merged back into the album of Munich
  await boxes(munich.id).nth(0).check();
  await boxes(munich.id).nth(2).click({ modifiers: ['Shift'] });
  check(await page.locator('[data-sel-count]').textContent() === '3 ausgewählt', 'Shift selects a range');
  await page.locator('[data-menu-toggle="review-move-menu"]').click();
  await submitted(() => page.locator('#review-move-menu [data-album="new"]').click());
  const before = groups;
  groups = await groupsOf();
  const added = groups.find(g => !before.some(b => b.id === g.id));
  check(added && added.files === 3 && groups.length === before.length + 1, 'Neues Album aus Auswahl makes an album of the three');
  check(page.url().endsWith(`#group-${added?.id}`), 'the page shows the new album');
  await page.locator(`#group-${added.id} [data-menu-toggle="review-merge-menu"]`).click();
  await submitted(() => page.locator(`#review-merge-menu [data-album="${munich.id}"]`).click());
  groups = await groupsOf();
  check(groups.length === before.length && groups.find(g => g.id === munich.id)?.files === munich.files - 1, 'Zusammenführen mit merges the album back');

  // a move refused (into the import folder) is shown at ?handler=Move: the form still posts to the page itself, so Importieren starts the import
  await page.fill('input[name="TargetFolder"]', 'Imports/x');
  await boxes(munich.id).nth(0).check();
  await page.locator('[data-menu-toggle="review-move-menu"]').click();
  await submitted(() => page.locator(`#review-move-menu [data-album="${screenshots.id}"]`).click());
  const action = await page.locator('form[data-import-review]').getAttribute('action');
  check(page.url().includes('handler=Move') && await page.locator('[data-validation-summary]').count() === 1, 'a move into the import folder is refused on the page');
  check(action === new URL(reviewUrl).pathname, 'after a refusal the form posts to the page itself: ' + action);

  // the page Import goes on with the open review (the folder's files are all in it)
  await page.goto(BASE + '/Import');
  const goOn = page.locator('section[aria-labelledby="import-waiting"] tr', { hasText: 'Kamera' }).locator('a[href^="/Import/Review/"]');
  check(await goOn.count() === 1, 'Wartet auf dich offers Weiter prüfen for the open review');
  await Promise.all([page.waitForNavigation(), goOn.click()]);
  check(page.url().startsWith(reviewUrl), 'Weiter prüfen opens the review');

  // the review in light and dark, wide and on a phone (the page scrolls inside the layout: the window is made as tall as the page for the whole of it)
  const whole = async (p, name) => {
    const size = p.viewportSize();
    const height = await p.evaluate(() => Math.max(...[...document.querySelectorAll('body, body *')].map(e => e.scrollHeight)));
    await p.setViewportSize({ width: size.width, height: Math.min(height, 6000) });
    await p.waitForTimeout(400);
    await p.screenshot({ path: path.join(OUT, name + '.png') });
    await p.setViewportSize(size);
    log('shot', name);
  };
  await page.goto(reviewUrl);
  await ready();
  await page.evaluate(() => document.querySelectorAll('details').forEach(d => { d.open = true; }));
  await whole(page, 'web-review-desktop-light');
  await page.emulateMedia({ colorScheme: 'dark' });
  await whole(page, 'web-review-desktop-dark');
  await page.emulateMedia({ colorScheme: 'light' });
  for (const scheme of ['light', 'dark']) {
    const small = await browser.newContext({ viewport: { width: 390, height: 844 }, deviceScaleFactor: 2, isMobile: true, hasTouch: true, locale: 'de-DE', colorScheme: scheme, storageState: await context.storageState() });
    const p3 = await small.newPage();
    p3.on('pageerror', e => errors.push('phone pageerror ' + e.message));
    await p3.goto(reviewUrl);
    await ready(p3);
    await p3.waitForTimeout(600);
    await whole(p3, `web-review-phone-${scheme}`);
    if (scheme === 'light') {
      await p3.locator('.md-group [data-select]').nth(1).tap();
      await p3.waitForTimeout(400);
      await p3.screenshot({ path: path.join(OUT, 'web-review-phone-selection.png') });
      // a finger: the box is a 44 px corner, and once a photo is selected a tap on a picture selects it too (no viewer)
      const box = await p3.locator('.md-group [data-select]').nth(2).boundingBox();
      await p3.locator('.md-group [data-kind="group"] .md-strip__open').nth(2).tap({ position: { x: 52, y: 52 } });
      await p3.waitForTimeout(300);
      check(box.width >= 44 && box.height >= 44, 'the box to select is 44 px on a touch screen');
      check(await p3.locator('[data-sel-count]').textContent() === '2 ausgewählt' && !(await p3.locator('.md-viewer:not([hidden])').count()), 'a tap selects while photos are selected');
    }
    await small.close();
  }

  // a change asks before leaving; sending the form does not
  await page.fill(`#group-name-${munich.id}`, '2026.05.03 Ausflug München');
  check((await page.locator(`#group-title-${munich.id}`).textContent()).trim() === '2026.05.03 Ausflug München', 'the heading follows the name');
  let asked = false;
  page.once('dialog', d => { asked = d.type() === 'beforeunload'; d.dismiss(); });
  await page.locator('.mat-crumbs a, nav[aria-label] a[href="/Import/History"]').first().click().catch(() => {});
  await page.waitForTimeout(800);
  check(asked && page.url().startsWith(reviewUrl), 'leaving with a change asks first');

  // the run: the skipped album waits again
  await Promise.all([page.waitForNavigation(), page.locator('.md-btn-row button[type="submit"]').first().click()]);
  for (let i = 0; i < 60 && !(await page.locator('.mat-alert--success').count()); i++) { await page.waitForTimeout(2000); if (!(await page.locator('[data-import-status]').count())) await page.reload(); }
  const result = (await page.locator('.mat-alert--success .md-done').textContent()).replace(/\s+/g, ' ').trim();
  log('import', result);
  check(result.includes(`${berlin.files} warten weiter`) && result.includes('2 abgelehnt'), 'the result counts the files still waiting and the two rejected (a photo, the screenshot of May)');
  check(await page.locator('.md-card__title', { hasText: june.title }).count() === 1, 'the screenshot of June was imported out of its album skipped');
  check(await page.locator('.md-card__title', { hasText: '2026.05.03 Ausflug München' }).count() === 1, 'the card of the result names the album the files went into');
  await shot('web-review-done');
  await page.goto(BASE + '/Import');
  check(await page.locator('section[aria-labelledby="import-waiting"] tr', { hasText: 'Kamera' }).locator('td.mat-num').textContent().then(s => s.trim().startsWith(String(berlin.files))),
    'the skipped files wait again under Wartet auf dich');
  await shot('15b-import-waiting');

  // the phone and dark mode
  const phone = await browser.newContext({ viewport: { width: 390, height: 844 }, deviceScaleFactor: 2, isMobile: true, hasTouch: true, locale: 'de-DE', colorScheme: 'dark', storageState: await context.storageState() });
  const p2 = await phone.newPage();
  p2.on('pageerror', e => errors.push('phone pageerror ' + e.message));
  await p2.goto(BASE + '/Photos');
  await p2.waitForSelector('.md-tile img');
  await p2.waitForTimeout(1200);
  await shot('17-phone-photos', p2);
  await p2.locator('.md-tile').first().tap();
  await p2.waitForSelector('.md-viewer:not([hidden]) .md-viewer__img');
  await p2.waitForTimeout(1000);
  await shot('18-phone-viewer', p2);
  await p2.goto(BASE + '/Explore');
  await p2.waitForTimeout(1200);
  await shot('19-phone-explore', p2);

  await browser.close();
  log('ERRORS', errors.length);
  errors.forEach(e => log(' -', e));
})().catch(e => { console.error(e.message); errors.forEach(x => console.log(' -', x)); process.exit(1); });

// Never Edge or Chrome on Windows: Playwright gives every launch a fresh profile, and each such start
// counts as a failed Windows sign-in (ten lock the account). There Playwright's own headless shell
// (npx playwright-core install chromium-headless-shell); elsewhere (CI on Linux) the channel stays as it was.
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
