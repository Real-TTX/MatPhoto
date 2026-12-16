/* MatPhoto – the import.
   The start page: files of the device (chosen, a whole folder, or dropped; folders that are dropped are walked) are sent one after the other, three at a time, to
   /live/import/{token}/files with their folder (it helps to name the album) – into the import folder of the library chosen –; then the analysis starts and the
   review page follows. A folder of a storage is chosen by its path with a small browser of its folders. The review page: the actions of the files, the selection
   and its bar, the viewer; while the import works, its progress (asked every two seconds), then the page again. */
import { t, tn, el, icon, request, token, toast, debounce } from './util.js';

const PARALLEL = 3;
const media = /\.(jpe?g|jpe|png|gif|webp|avif|bmp|heic|heif|tiff?|jxl|dng|cr2|cr3|nef|arw|orf|rw2|raf|pef|srw|mp4|m4v|mov|webm|mkv|avi|mts|m2ts|3gp|wmv)$/i;
const sidecar = /\.xmp$/i;

// ---- upload --------------------------------------------------------------------------------------------------------------------

const upload = document.querySelector('[data-import-upload]');
if (upload) {
  const drop = upload.querySelector('[data-drop]');
  const progress = upload.querySelector('[data-progress]');
  const text = upload.querySelector('[data-progress-text]');
  const bar = upload.querySelector('[data-progress-bar]');
  const errors = upload.querySelector('[data-progress-errors]');
  const max = Number(upload.dataset.max || 0);
  let busy = false;

  const pick = input => input.addEventListener('change', () => { start([...input.files].map(f => ({ file: f, path: f.webkitRelativePath || f.name }))); input.value = ''; });
  pick(upload.querySelector('[data-pick-files]'));
  pick(upload.querySelector('[data-pick-folder]'));

  for (const type of ['dragenter', 'dragover']) drop.addEventListener(type, e => { e.preventDefault(); drop.classList.add('is-over'); });
  drop.addEventListener('dragleave', () => drop.classList.remove('is-over'));
  drop.addEventListener('drop', async e => {
    e.preventDefault();
    drop.classList.remove('is-over');
    const entries = [...(e.dataTransfer.items || [])].map(i => i.webkitGetAsEntry?.()).filter(Boolean);
    const files = entries.length ? await walk(entries) : [...e.dataTransfer.files].map(f => ({ file: f, path: f.name }));
    start(files);
  });

  async function start(all) {
    if (busy) return;
    // the photos and videos, and their XMP sidecars (first: they wait in the import until the run puts them beside their files)
    const files = all.filter(f => (media.test(f.file.name) || sidecar.test(f.file.name)) && !f.file.name.startsWith('.'))
      .sort((a, b) => sidecar.test(b.file.name) - sidecar.test(a.file.name));
    const skipped = all.length - files.length;
    if (!files.some(f => media.test(f.file.name))) { toast(t('Import.NoMedia'), 'warning'); return; }
    busy = true;
    drop.hidden = true;
    progress.hidden = false;
    errors.replaceChildren();
    let session;
    try {
      // into the import folder of the library chosen (several: the radios; one: the hidden field)
      const library = (upload.querySelector('[name="UploadLibrary"]:checked') || upload.querySelector('input[type="hidden"][name="UploadLibrary"]'))?.value || null;
      session = (await request('POST', '/live/import', { library })).token;
    } catch (e) {
      fail(e);
      return;
    }

    let done = 0, sent = 0, failed = 0;
    const total = files.reduce((n, f) => n + f.file.size, 0);
    const show = () => {
      text.textContent = t('Import.Uploading', done + failed, files.length, size(sent), size(total));
      bar.dataset.value = String(Math.round(100 * sent / Math.max(1, total)));
      bar.style.setProperty('--mat-meter', bar.dataset.value + '%');
      bar.parentElement.setAttribute('aria-valuenow', bar.dataset.value);
    };
    show();
    const queue = [...files];
    const worker = async () => {
      while (queue.length) {
        const item = queue.shift();
        if (max > 0 && item.file.size > max) { failed++; note(item.file.name, t('Import.TooLarge')); continue; }
        try {
          await send(session, item, loaded => { sent += loaded; show(); });
          done++;
        } catch (e) {
          failed++;
          note(item.file.name, e.message || t('Grid.Failed'));
        }
        show();
      }
    };
    await Promise.all(Array.from({ length: PARALLEL }, worker));
    if (!done) { busy = false; text.textContent = t('Import.NothingSent'); drop.hidden = false; return; }
    text.textContent = t('Import.Starting');
    try {
      await request('POST', `/live/import/${session}/analyze`);
      location.href = `/Import/Review/${session.replaceAll('-', '')}`;
    } catch (e) {
      fail(e);
    }
    if (skipped) toast(tn('Import.Skipped', skipped), 'info');
  }

  function send(session, item, onProgress) {
    return new Promise((resolve, reject) => {
      const xhr = new XMLHttpRequest();
      let last = 0;
      xhr.open('POST', `/live/import/${session}/files`);
      xhr.setRequestHeader('RequestVerificationToken', token());
      xhr.setRequestHeader('X-File-Name', encodeURIComponent(item.file.name));
      xhr.setRequestHeader('X-Relative-Path', encodeURIComponent(item.path));
      xhr.setRequestHeader('X-File-Modified', String(item.file.lastModified || 0));
      xhr.setRequestHeader('Content-Type', 'application/octet-stream');
      xhr.upload.onprogress = e => { onProgress(e.loaded - last); last = e.loaded; };
      xhr.onload = () => {
        onProgress(item.file.size - last);
        if (xhr.status >= 200 && xhr.status < 300) resolve();
        else {
          let message = '';
          try { message = JSON.parse(xhr.responseText).error; } catch { /* no JSON */ }
          reject(new Error(message || 'HTTP ' + xhr.status));
        }
      };
      xhr.onerror = () => reject(new Error(t('Grid.Offline')));
      xhr.send(item.file);
    });
  }

  function note(name, message) {
    errors.append(el('li', {}, icon('alert'), el('span', { text: `${name}: ${message}` })));
  }

  function fail(e) {
    busy = false;
    drop.hidden = false;
    text.textContent = e.body?.error || (e.status === 0 ? t('Grid.Offline') : t('Grid.Failed'));
  }
}

/** The files of dropped folders (with their path, which names the album). */
async function walk(entries) {
  const files = [];
  const read = entry => new Promise(resolve => {
    if (entry.isFile) {
      entry.file(file => { files.push({ file, path: entry.fullPath.replace(/^\//, '') }); resolve(); }, () => resolve());
      return;
    }
    const reader = entry.createReader();
    const all = [];
    const next = () => reader.readEntries(async batch => {
      if (!batch.length) { for (const child of all) await read(child); resolve(); return; }
      all.push(...batch);
      next();
    }, () => resolve());
    next();
  });
  for (const entry of entries) await read(entry);
  return files;
}

function size(bytes) {
  const units = ['B', 'KB', 'MB', 'GB'];
  let v = bytes, u = 0;
  while (v >= 1024 && u < units.length - 1) { v /= 1024; u++; }
  return (u === 0 ? v : v.toFixed(v < 10 ? 1 : 0)) + ' ' + units[u];
}

// ---- a folder of a storage ---------------------------------------------------------------------------------------------------------

const storageForm = document.querySelector('[data-import-storage]');
if (storageForm) {
  const box = storageForm.querySelector('[data-folders]');
  const path = storageForm.querySelector('[name="SourcePath"]');
  const movable = (storageForm.querySelector('[data-movable]')?.dataset.movable || '').split(',').filter(Boolean);
  const moveField = storageForm.querySelector('[data-movable]');
  const current = () => storageForm.querySelector('[name="SourceStorageId"]:checked')?.value;

  async function browse() {
    const id = current();
    if (!id || !box) return;
    if (moveField) moveField.hidden = !movable.includes(id);
    box.setAttribute('aria-busy', 'true');
    try {
      const data = await request('GET', `/live/storages/${id}/folders?path=${encodeURIComponent(path.value)}`);
      const items = [];
      if (data.path) {
        const parent = data.path.includes('/') ? data.path.slice(0, data.path.lastIndexOf('/')) : '';
        items.push(el('button', { type: 'button', class: 'mat-chip', dataset: { path: parent } }, icon('arrow-up'), el('span', { class: 'mat-chip__text', text: '..' })));
      }
      for (const f of data.folders.slice(0, 60)) items.push(el('button', { type: 'button', class: 'mat-chip', dataset: { path: f.path } }, icon('folder'), el('span', { class: 'mat-chip__text', text: f.name })));
      box.removeAttribute('aria-busy');
      box.replaceChildren(
        el('p', { class: 'mat-hint', text: tn('Import.FolderHas', data.files) }),
        el('div', { class: 'mat-chips' }, items));
    } catch (e) {
      box.removeAttribute('aria-busy');
      box.replaceChildren(el('p', { class: 'mat-error', text: e.body?.error || t('Grid.Failed') }));
    }
  }

  box?.addEventListener('click', e => {
    const b = e.target.closest('[data-path]');
    if (!b) return;
    path.value = b.dataset.path;
    browse();
  });
  storageForm.addEventListener('change', e => { if (e.target.name === 'SourceStorageId') { path.value = ''; browse(); } });
  // while typing (not on change: a change comes with the click on Analyse, and a list that is drawn again moves the button away)
  path?.addEventListener('input', debounce(browse, 400));
  browse();
}

// ---- the review --------------------------------------------------------------------------------------------------------------------
// The albums the analysis suggests, each a card: its name (the heading follows the field), the album it goes into, its action. A file may have an action of
// its own (Importieren, Ablehnen, Verwerfen, Überspringen; none: as its album – "Wie das Album") – the hidden field ItemFates carries them to the server,
// every tile of the file (in its album and under Aussortieren) shows what the run does with it (MatPhoto's ImportService.Imports/Discards: a reject its
// rule gave waits with an album skipped, the person's own action does not), and its name says it. Files are selected by their box (Shift: a range, Ctrl
// or Cmd on the picture: one more); the bar of the selection gives them an action or moves them (the form is posted: the server saves it, then moves).
// Nothing is saved before the form is sent: leaving the page with changes asks first.

const review = document.querySelector('[data-import-review]');
const fateField = review?.querySelector('[data-item-fates]');
const fates = (() => { try { return JSON.parse(fateField?.value || '{}'); } catch { return {}; } })();
const canSkip = review?.dataset.canSkip === '1';
let dirty = false;
let leaving = false;

/** The tiles of a file: in its album and, when a rule names it, under Aussortieren. */
const tilesOf = id => review.querySelectorAll(`[data-import-item="${id}"]:not([data-kind="duplicate"])`);

/** The card of the album a file is in (also for its copy under Aussortieren). */
const albumOfFile = id => review.querySelector(`[data-kind="group"][data-import-item="${id}"]`)?.closest('[data-group]');

/**
 * What a tile shows of a file's fate (ReviewModel.ShownFate): its own action – the person's reject (reject-own) as a reject –, empty or keep as its album; a
 * reject its rule gave (the rule's action, not taken back) waits with an album skipped, so it shows as the album.
 */
function shown(tile, fate) {
  if (fate === 'reject-own') return 'reject';
  const ruleGave = fate === 'reject' && tile.dataset.ruleAction === 'reject';
  return ruleGave && albumOfFile(tile.dataset.importItem)?.dataset.action === 'skip' ? '' : fate;
}

/** The tiles of a file show its fate, and their names say it. */
function paint(id) {
  const fate = fates[id] || '';
  for (const tile of tilesOf(id)) {
    const shows = shown(tile, fate);
    tile.dataset.fate = shows;
    const open = tile.querySelector('.md-strip__open');
    if (open) open.setAttribute('aria-label', ['reject', 'discard', 'skip'].includes(shows) ? `${tile.dataset.name} · ${t('Import.Marked.' + shows)}` : tile.dataset.name);
  }
}

function setFate(id, fate) {
  if ((fates[id] || '') === fate) return;
  fates[id] = fate || '';
  if (fateField) fateField.value = JSON.stringify(fates);
  paint(id);
  dirty = true;
}

/** "Wie das Album": the file follows its album again; one a rule had given an action leaves Aussortieren (keep), one a rule only suggests stays there. */
const asAlbum = tile => ['reject', 'discard'].includes(tile.dataset.ruleAction) ? 'keep' : '';

/**
 * The action given to a file; in the viewer the same action again is "as the album". Importieren takes a file a rule names out of Aussortieren (the server
 * does so for import), and Ablehnen of a file its rule rejects is the person's own (reject-own): an album skipped holds neither back – MatPhoto imports them.
 */
function nextFate(tile, fate, toggle) {
  const current = tile.dataset.fate || '';
  if (fate === '' || (toggle && current === fate)) return asAlbum(tile);
  return fate === 'reject' && tile.dataset.ruleAction === 'reject' ? 'reject-own' : fate;
}

/** The album a tile of an album is in: its card, its heading and its action. */
const groupOf = tile => tile.closest('[data-group]');
const titleOf = group => group?.querySelector('[data-group-title]')?.textContent.trim() || '';

function moveFiles(ids, target) {
  const field = review.querySelector('[data-move-items]');
  const button = review.querySelector(`[data-move-to="${target}"]`);
  if (!field || !button || !ids.length) return;
  field.value = ids.join(',');
  leaving = true;
  review.requestSubmit(button);
}

if (review) {
  // the heading of a card and its name in every menu follow the field; an album chosen hides the name (the album keeps its own)
  const label = (group, text) => {
    group.querySelector('[data-group-title]').textContent = text;
    for (const n of review.querySelectorAll(`[data-group-label="${group.dataset.group}"]`)) n.textContent = text;
  };
  const albumOf = group => {
    const input = group.querySelector('input[name$=".Album"]');
    return input?.value && input.value !== 'new' ? (input.closest('.mat-picker')?.querySelector('.mat-picker__value')?.textContent.trim() || '') : '';
  };
  review.addEventListener('input', e => {
    if (e.target.matches('[data-select]')) return;
    dirty = true;
    const group = e.target.closest('[data-group]');
    if (group && e.target.matches('[data-group-name]') && !albumOf(group)) label(group, e.target.value.trim());
  });
  review.addEventListener('change', e => {
    if (e.target.matches('[data-select]')) return;
    dirty = true;
    const group = e.target.closest('[data-group]');
    if (!group) return;
    if (e.target.name?.endsWith('.Fate')) {
      group.dataset.action = e.target.value;
      // a reject its rule gave waits with the album skipped, and acts again when it is not
      for (const tile of group.querySelectorAll('[data-kind="group"][data-rule-action="reject"]')) paint(tile.dataset.importItem);
    }
    if (e.target.name?.endsWith('.Album')) {
      const album = albumOf(group);
      const field = group.querySelector('[data-group-name-field]');
      if (field) field.hidden = !!album;
      label(group, album || group.querySelector('[data-group-name]')?.value.trim() || '');
    }
  });
  review.addEventListener('submit', () => { leaving = true; });
  window.addEventListener('beforeunload', e => {
    if (dirty && !leaving) { e.preventDefault(); e.returnValue = ''; }
  });

  // ---- the selection
  const bar = review.querySelector('[data-review-selbar]');
  const count = bar?.querySelector('[data-sel-count]');
  const selected = new Set();
  let anchor = null;
  const visible = () => [...review.querySelectorAll('[data-kind="group"]')].filter(tile => !tile.hidden);
  const coarse = matchMedia('(pointer: coarse)');

  const mark = (tile, on) => {
    const id = tile.dataset.importItem;
    if (on) selected.add(id); else selected.delete(id);
    tile.classList.toggle('is-selected', on);
    const box = tile.querySelector('[data-select]');
    if (box) box.checked = on;
  };
  const range = (from, to) => {
    const all = visible();
    const a = all.indexOf(from), b = all.indexOf(to);
    if (a < 0 || b < 0) { mark(to, true); return; }
    for (const tile of all.slice(Math.min(a, b), Math.max(a, b) + 1)) mark(tile, true);
  };
  const refresh = () => {
    review.classList.toggle('has-selection', selected.size > 0);
    if (!bar) return;
    bar.hidden = selected.size === 0;
    count.textContent = t('Import.Selected', selected.size);
    review.querySelector('[data-move-items]').value = [...selected].join(',');
    // the album every file chosen is in already is no place to move them to
    const groups = new Set([...selected].map(id => groupOf(review.querySelector(`[data-kind="group"][data-import-item="${id}"]`))?.dataset.group));
    for (const item of bar.querySelectorAll('[data-move-to]')) {
      item.hidden = groups.size === 1 && groups.has(item.dataset.moveTo);
    }
  };
  const clear = () => { for (const id of [...selected]) for (const tile of review.querySelectorAll(`[data-kind="group"][data-import-item="${id}"]`)) mark(tile, false); anchor = null; refresh(); };

  review.addEventListener('click', e => {
    const box = e.target.closest('[data-select]');
    if (box) {
      const tile = box.closest('[data-import-item]');
      if (e.shiftKey && anchor && anchor !== tile) range(anchor, tile); else mark(tile, box.checked);
      anchor = tile;
      refresh();
      return;
    }
    const open = e.target.closest('.md-strip__open');
    const tile = open?.closest('[data-kind="group"]');
    // a finger: once photos are selected, a tap on a picture selects it or takes it out (as the photo apps do) instead of showing it large
    if (tile && (e.shiftKey || e.ctrlKey || e.metaKey || (selected.size > 0 && coarse.matches))) {
      e.preventDefault();
      e.stopImmediatePropagation();
      if (e.shiftKey && anchor) range(anchor, tile); else mark(tile, !selected.has(tile.dataset.importItem));
      anchor = tile;
      refresh();
    }
  }, true);
  bar?.addEventListener('click', e => {
    if (e.target.closest('[data-sel-clear]')) { clear(); return; }
    const action = e.target.closest('[data-sel-fate]')?.dataset.selFate;
    if (action === undefined) return;
    for (const id of selected) {
      const tile = review.querySelector(`[data-kind="group"][data-import-item="${id}"]`);
      if (tile) setFate(id, nextFate(tile, action, false));
    }
    clear();
  });
  document.addEventListener('keydown', e => {
    if (e.key !== 'Escape' || !selected.size || document.documentElement.classList.contains('md-viewer-open')) return;
    if (document.querySelector('.mat-menu:not([hidden]), dialog[open]')) return;
    clear();
  });
}

// ---- looking at the files of an import ------------------------------------------------------------------------------------------------
// A click on a file shows it large, on black like the viewer of the grid: the preview of the cache (a video plays from its original), the next and the previous
// file loaded ahead, the arrow keys and a swipe go through the files of the albums (a file already in the library: through those), Escape or a swipe down
// closes. The viewer gives a file of an album its action (U, X, Delete, S) and moves it into another album. "+N" shows the rest of a strip.

const tiles = [...document.querySelectorAll('[data-import-item]')];
if (tiles.length) {
  const importToken = location.pathname.split('/').pop();
  const url = (kind, id) => `/import/${importToken}/${kind}/${id}`;
  let viewer = null;

  document.addEventListener('click', e => {
    const more = e.target.closest('[data-strip-more]');
    if (more) {
      for (const tile of more.closest('[data-import-strip]').querySelectorAll('[data-import-item][hidden]')) tile.hidden = false;
      more.remove();
      return;
    }
    const open = e.target.closest('.md-strip__open');
    const tile = open?.closest('[data-import-item]');
    if (!tile) return;
    // the files of the albums (a copy under Aussortieren shows its file there); a file already in the library among those
    const kind = tile.dataset.kind === 'duplicate' ? 'duplicate' : 'group';
    const list = [...document.querySelectorAll(`[data-kind="${kind}"]`)];
    const target = kind === 'group' ? list.find(x => x.dataset.importItem === tile.dataset.importItem) : tile;
    (viewer ||= new ImportViewer(url)).show(list, Math.max(0, list.indexOf(target)), tile);
  });
}

class ImportViewer {
  constructor(url) {
    this.url = url;
    this.list = [];
    this.index = -1;
    this.cache = new Map();
    const button = (name, label, ico) => el('button', { type: 'button', class: 'md-viewer__btn', 'aria-label': label, title: label, dataset: { v: name } }, icon(ico));
    const fateButton = (fate, label, ico, key) => el('button', { type: 'button', class: 'md-viewer__fate', 'aria-pressed': 'false', title: key ? `${label} (${key})` : label, dataset: { fate } }, icon(ico), el('span', { text: label }));
    this.name = el('strong');
    this.sub = el('small');
    this.stage = el('div', { class: 'md-viewer__stage' });
    this.prev = el('button', { type: 'button', class: 'md-viewer__nav md-viewer__nav--prev', 'aria-label': t('Viewer.Previous'), dataset: { v: 'prev' } }, icon('chevron-left'));
    this.next = el('button', { type: 'button', class: 'md-viewer__nav md-viewer__nav--next', 'aria-label': t('Viewer.Next'), dataset: { v: 'next' } }, icon('chevron-right'));
    this.menu = el('div', { class: 'mat-menu md-viewer__menu', id: 'md-viewer-move', role: 'menu', 'aria-label': t('Import.MoveTo'), hidden: true });
    this.move = el('button', { type: 'button', class: 'md-viewer__fate', 'aria-haspopup': 'menu', 'aria-expanded': 'false', title: t('Import.MoveTo'), dataset: { menuToggle: 'md-viewer-move' } },
      icon('arrow-right'), el('span', { text: t('Import.MoveTo') }));
    this.node = el('div', { class: 'md-viewer md-viewer--import', role: 'dialog', 'aria-modal': 'true', 'aria-label': t('Viewer.Label'), hidden: true, tabindex: '-1' },
      el('header', { class: 'md-viewer__bar' },
        button('close', t('Import.Back'), 'back'),
        el('div', { class: 'md-viewer__title' }, this.name, this.sub),
        el('div', { class: 'md-viewer__actions' }, button('download', t('Viewer.Download'), 'download'))),
      el('div', { class: 'md-viewer__body' }, this.stage, this.prev, this.next),
      this.tools = el('div', { class: 'md-viewer__tools', role: 'group', 'aria-label': t('Import.FateLabel') },
        this.fateBar = el('div', { class: 'md-viewer__fates' },
          fateButton('import', t('Import.FateImport'), 'check', 'U'), fateButton('reject', t('Import.FateReject'), 'x-circle', 'X'),
          fateButton('discard', t('Import.FateDiscard'), 'trash', t('Import.KeyDelete')), canSkip ? fateButton('skip', t('Import.FateSkip'), 'clock', 'S') : null,
          fateButton('', t('Import.FateAsAlbum'), 'restore')),
        this.move, this.menu));
    document.body.append(this.node);
    this.node.addEventListener('click', e => {
      const target = e.target.closest('[data-move-target]');
      if (target) { moveFiles([this.tile.dataset.importItem], target.dataset.moveTarget); return; }
      const f = e.target.closest('[data-fate]');
      if (f && this.fateBar.contains(f)) { this.decide(f.dataset.fate); return; }
      const b = e.target.closest('[data-v]');
      if (!b) return;
      if (b.dataset.v === 'close') this.close();
      else if (b.dataset.v === 'prev') this.go(-1);
      else if (b.dataset.v === 'next') this.go(1);
      else if (b.dataset.v === 'download') {
        const a = el('a', { href: this.url('original', this.tile.dataset.importItem), download: this.tile.dataset.name || '' });
        document.body.append(a);
        a.click();
        a.remove();
      }
    });
    this.node.addEventListener('keydown', e => {
      if (e.target.closest('.mat-menu')) return; // the menu of "Verschieben nach …" has its own keys
      if (e.key === 'Escape') { e.preventDefault(); this.close(); }
      else if (e.key === 'ArrowRight') { e.preventDefault(); this.go(1); }
      else if (e.key === 'ArrowLeft') { e.preventDefault(); this.go(-1); }
      // Lightroom's keys: X rejects, U imports; Delete discards, S skips
      else if (this.decidable && !e.ctrlKey && !e.metaKey && !e.altKey) {
        const fate = { x: 'reject', X: 'reject', u: 'import', U: 'import', Delete: 'discard', s: canSkip ? 'skip' : null, S: canSkip ? 'skip' : null }[e.key];
        if (fate) { e.preventDefault(); this.decide(fate); }
      }
    });
    this.swipe();
  }

  get tile() { return this.list[this.index]; }

  get decidable() { return this.tile?.dataset.kind === 'group'; }

  show(list, index, from) {
    if (index < 0 || index >= list.length) return;
    this.list = list;
    this.index = index;
    if (this.node.hidden) {
      this.returnFocus = from?.querySelector('.md-strip__open') || document.activeElement;
      this.node.hidden = false;
      document.documentElement.classList.add('md-viewer-open');
      this.node.focus({ preventScroll: true });
    }
    const tile = this.tile;
    const id = tile.dataset.importItem;
    this.name.textContent = tile.dataset.name || '';
    this.sub.textContent = [t('Import.Position', index + 1, list.length), this.decidable ? titleOf(groupOf(tile)) : null, tile.dataset.rule, tile.dataset.sub].filter(Boolean).join(' · ');
    this.showFate();
    this.prev.hidden = index === 0;
    this.next.hidden = index === list.length - 1;
    this.stage.replaceChildren();
    if (tile.dataset.video === '1') {
      const video = el('video', { class: 'md-viewer__video', controls: true, autoplay: true, playsinline: true, preload: 'metadata', src: this.url('original', id) });
      if (tile.dataset.thumb === '1') video.poster = this.url('preview', id);
      video.addEventListener('error', () => this.stage.append(el('p', { class: 'md-viewer__note', text: t('Viewer.VideoUnsupported') })), { once: true });
      this.stage.append(video);
    } else if (tile.dataset.thumb === '1') {
      // the thumbnail first (the browser has it), the preview over it as soon as it is there
      const img = el('img', { class: 'md-viewer__img', alt: '', draggable: 'false', decoding: 'async', src: this.url('thumb', id) });
      this.load(id).then(src => { if (src && this.tile === tile) img.src = src; });
      this.stage.append(img);
    } else {
      this.stage.append(el('div', { class: 'md-viewer__missing' }, icon('image'), el('p', { text: t('Viewer.NoPreview') })));
    }
    for (const n of [index + 1, index - 1, index + 2]) {
      const other = list[n];
      if (other && other.dataset.thumb === '1' && other.dataset.video !== '1') this.load(other.dataset.importItem);
    }
  }

  decide(fate) {
    const tile = this.tile;
    if (!this.decidable) return;
    setFate(tile.dataset.importItem, nextFate(tile, fate, true));
    this.showFate();
  }

  /** The action of the file shown: its own pressed (none: Wie das Album); without one, the action of its album marked. The other albums to move it to. */
  showFate() {
    const tile = this.tile;
    this.tools.hidden = !this.decidable;
    if (!this.decidable) return;
    const group = groupOf(tile);
    const own = tile.dataset.fate === 'keep' ? '' : tile.dataset.fate || '';
    const inherited = own ? null : group?.dataset.action || 'import';
    for (const b of this.fateBar.querySelectorAll('[data-fate]')) {
      b.setAttribute('aria-pressed', String(b.dataset.fate === own));
      b.classList.toggle('is-inherited', b.dataset.fate === inherited);
    }
    const others = [...document.querySelectorAll('[data-group]')].filter(g => g !== group);
    this.menu.replaceChildren(
      ...others.map(g => el('button', { type: 'button', class: 'mat-menu__item', role: 'menuitem', dataset: { moveTarget: g.dataset.group } }, icon('album'), el('span', { text: titleOf(g) }))),
      others.length ? el('div', { class: 'mat-menu__sep', role: 'separator' }) : null,
      el('button', { type: 'button', class: 'mat-menu__item', role: 'menuitem', dataset: { moveTarget: 'new' } }, icon('album-plus'), el('span', { text: t('Import.NewAlbum') })));
  }

  load(id) {
    if (!this.cache.has(id)) {
      this.cache.set(id, new Promise(resolve => {
        const image = new Image();
        image.decoding = 'async';
        image.onload = () => resolve(image.src);
        image.onerror = () => resolve(null);
        image.src = this.url('preview', id);
      }));
      if (this.cache.size > 24) this.cache.delete(this.cache.keys().next().value);
    }
    return this.cache.get(id);
  }

  go(direction) {
    this.show(this.list, this.index + direction);
  }

  close() {
    if (this.node.hidden) return;
    this.node.hidden = true;
    if (!this.menu.hidden) this.move.click(); // the toolkit opened the menu of "Verschieben nach …": it closes it too
    this.stage.replaceChildren();
    document.documentElement.classList.remove('md-viewer-open');
    // the file that was shown last, in its strip (shown, if it waited behind "+N")
    const tile = this.tile;
    if (tile?.hidden) tile.closest('[data-import-strip]')?.querySelector('[data-strip-more]')?.click();
    tile?.scrollIntoView({ block: 'nearest' });
    (tile?.querySelector('.md-strip__open') || this.returnFocus)?.focus?.({ preventScroll: true });
  }

  swipe() {
    let start = null;
    this.stage.addEventListener('pointerdown', e => {
      if (e.target.closest('video')) return;
      start = { x: e.clientX, y: e.clientY };
      this.stage.setPointerCapture(e.pointerId);
    });
    this.stage.addEventListener('pointermove', e => {
      const img = start && this.stage.querySelector('img');
      if (!img) return;
      const dx = e.clientX - start.x, dy = e.clientY - start.y;
      img.style.transform = Math.abs(dx) > Math.abs(dy) ? `translateX(${dx}px)` : dy > 0 ? `translateY(${dy}px) scale(${Math.max(0.8, 1 - dy / 1200)})` : '';
    });
    const end = e => {
      if (!start) return;
      const dx = e.clientX - start.x, dy = e.clientY - start.y;
      start = null;
      const img = this.stage.querySelector('img');
      if (img) img.style.transform = '';
      if (Math.abs(dx) > 60 && Math.abs(dx) > Math.abs(dy)) this.go(dx < 0 ? 1 : -1);
      else if (dy > 120) this.close();
    };
    this.stage.addEventListener('pointerup', end);
    this.stage.addEventListener('pointercancel', end);
  }
}

// ---- the progress of an import -----------------------------------------------------------------------------------------------------

const status = document.querySelector('[data-import-status]');
if (status) {
  const text = status.querySelector('[data-progress-text]');
  const bar = status.querySelector('[data-progress-bar]');
  const id = status.dataset.importStatus;
  const shown = status.dataset.state;
  const tick = async () => {
    try {
      const s = await request('GET', `/live/import/${id}/status`);
      // done or in review – or the upload this page shows went on into its analysis: the page as it stands now
      if (!['collecting', 'analyzing', 'importing'].includes(s.state) || (shown === 'collecting') !== (s.state === 'collecting')) { location.reload(); return; }
      if (!text || !bar) { setTimeout(tick, 2000); return; }
      const percent = s.total ? Math.round(100 * s.done / s.total) : 0;
      text.textContent = t(s.state === 'importing' ? 'Import.ImportingNow' : 'Import.AnalyzingNow', s.done, s.total);
      bar.dataset.value = String(percent);
      bar.style.setProperty('--mat-meter', percent + '%');
    } catch {
      // offline for a moment: the next tick tries again
    }
    setTimeout(tick, 2000);
  };
  bar?.style.setProperty('--mat-meter', (bar.dataset.value || '0') + '%');
  setTimeout(tick, 1500);
}
