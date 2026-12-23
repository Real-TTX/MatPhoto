/* MatPhoto – the review of an import: the actions of the files, the selection and its bar, two albums into one, and the viewer.
   A review may hold hundreds of albums and thousands of files. The page brings their cards and the files as one block of data ([data-review-files],
   ReviewModel.FilesJson); a file is an object here, its tiles are made when its strip comes near the window. The form sends the albums as one value (GroupsJson)
   instead of four fields each: a server takes only so many fields. */
import { t, el, icon, request } from './util.js';
import { pickAlbum } from './album-picker.js';

const review = document.querySelector('[data-import-review]');
const importToken = location.pathname.split('/').pop();
const url = (kind, id) => `/import/${importToken}/${kind}/${id}`;
const canSkip = review?.dataset.canSkip === '1';

// ---- the files -------------------------------------------------------------------------------------------------------------------------

/**
 * A file: its id, name, "when · camera · place", whether it is a video or a Live Photo (one tile; its video goes the same way), whether it has a picture, the
 * rule that fits it with its action, the strip it is in and its tiles (in its album and, when a rule names it, under Aussortieren).
 */
class ImportFile {
  constructor([id, name, date, place, flags, rule], data, strip) {
    this.id = id;
    this.name = name;
    this.sub = [date, data.places[place]].filter(Boolean).join(' · ');
    this.video = !!(flags & 1);
    this.thumb = !!(flags & 2);
    this.live = !!(flags & 4);
    [this.rule, this.ruleAction] = data.rules[rule] || [];
    this.strip = strip;
    this.tiles = [];
  }

  /** The card of the album it is in (a file already in the library: none). */
  get group() { return this.strip.group; }

  /**
   * What its tiles show: its own action – the person's reject (reject-own) as a reject –, empty or keep as its album; a reject its rule gave (the rule's action,
   * not taken back) waits with an album skipped, so it shows as the album. As MatPhoto's ImportService.Imports and Discards decide the run.
   */
  get shown() {
    const fate = fates[this.id] || '';
    if (fate === 'reject-own') return 'reject';
    return fate === 'reject' && this.ruleAction === 'reject' && this.group?.dataset.action === 'skip' ? '' : fate;
  }
}

const fateField = review?.querySelector('[data-item-fates]');
const fates = parse(fateField?.value) || {};
const files = new Map();
const strips = [];
let dirty = false;
let leaving = false;

function parse(json) {
  try { return JSON.parse(json || 'null'); } catch { return null; }
}

/** The tiles of a file show its action, and their names say it. */
function paint(file) {
  const fate = file.shown;
  for (const tile of file.tiles) {
    tile.dataset.fate = fate;
    const own = ['reject', 'discard', 'skip'].includes(fate) ? t('Import.Marked.' + fate) : null;
    tile.querySelector('.md-strip__open').setAttribute('aria-label', [file.name, file.live ? 'Live Photo' : null, own].filter(Boolean).join(' · '));
  }
}

function setFate(file, fate) {
  if ((fates[file.id] || '') === fate) return;
  fates[file.id] = fate;
  if (fateField) fateField.value = JSON.stringify(fates);
  paint(file);
  dirty = true;
}

/**
 * The action given to a file; in the viewer the same action again is "Wie das Album" – a file a rule had given an action then leaves Aussortieren (keep), one a
 * rule only suggests stays there. Importieren takes a file a rule names out of Aussortieren (the server does so for import), and Ablehnen of a file its rule
 * rejects is the person's own (reject-own): an album skipped holds neither back – MatPhoto imports them.
 */
function nextFate(file, fate, toggle) {
  if (fate === '' || (toggle && file.shown === fate)) return ['reject', 'discard'].includes(file.ruleAction) ? 'keep' : '';
  return fate === 'reject' && file.ruleAction === 'reject' ? 'reject-own' : fate;
}

/**
 * The files of an album, of a reason of Aussortieren (the same files again) or those already in the library: the first ones, "+N" shows the rest. Its tiles are
 * made once it comes near the window; until then it keeps their place.
 */
class Strip {
  constructor(node, kind, first) {
    this.node = node;
    this.kind = kind;
    this.group = kind === 'group' ? node.closest('[data-group]') : null;
    this.first = first;
    this.files = [];
    this.made = false;
  }

  /** The files before "+N". */
  get visible() { return this.files.slice(0, this.first); }

  make() {
    if (this.made) return;
    this.made = true;
    const rest = this.files.length - this.first;
    const more = rest > 0 ? el('button', { type: 'button', class: 'md-strip__more', dataset: { stripMore: '' }, 'aria-label': t('Import.ShowAll', this.files.length), title: t('Import.ShowAll', this.files.length),
      onclick: () => { this.all(); this.files[this.first]?.tiles.at(-1)?.querySelector('.md-strip__open')?.focus({ preventScroll: true }); } }, '+' + rest) : null;
    this.node.replaceChildren(...this.visible.map(f => tileOf(f, this.kind)), ...(more ? [more] : []));
    this.node.style.minHeight = '';
  }

  all() {
    this.make();
    const more = this.node.querySelector('[data-strip-more]');
    if (!more) return;
    more.replaceWith(...this.files.slice(this.first).map(f => tileOf(f, this.kind)));
  }
}

/** A tile: the picture opens the file, the box selects it; "group" in its album, "copy" under Aussortieren, "duplicate" already in the library. */
function tileOf(file, kind) {
  const tile = el('div', { class: 'md-strip__item', id: kind === 'group' ? 'Item' + file.id : null,
    dataset: { importItem: file.id, kind, sub: file.sub, ...(file.ruleAction ? { ruleAction: file.ruleAction } : {}) } },
  el('button', { type: 'button', class: 'md-strip__open', title: file.name, 'aria-label': file.name, onclick: e => open(file, e) },
    file.thumb ? el('img', { src: url('thumb', file.id), alt: '', loading: 'lazy', decoding: 'async', draggable: 'false' }) : icon(file.video ? 'video' : 'image'),
    file.video ? el('span', { class: 'md-strip__badge' }, icon('play')) : file.live ? el('span', { class: 'md-strip__badge md-strip__badge--live', title: 'Live Photo' }, icon('live')) : null,
    kind === 'duplicate' ? null : el('span', { class: 'md-strip__fate', 'aria-hidden': 'true' }, icon('x-circle'), icon('trash'), icon('clock'))),
  kind === 'group' ? el('input', { type: 'checkbox', class: 'md-strip__check', dataset: { select: '' }, 'aria-label': t('Import.Select', file.name) }) : null);
  file.tiles.push(tile);
  if (kind === 'duplicate') { if (file.live) tile.querySelector('.md-strip__open').setAttribute('aria-label', `${file.name} · Live Photo`); } else paint(file);
  if (kind === 'group' && selected.has(file)) mark(file, true);
  return tile;
}

// ---- the selection -----------------------------------------------------------------------------------------------------------------------
// Files are selected by their box (Shift: a range, Ctrl or Cmd on the picture: one more); the bar gives them an action or moves them.

const bar = review?.querySelector('[data-review-selbar]');
const selected = new Set();
let anchor = null;
const coarse = matchMedia('(pointer: coarse)');
const groupTile = file => file.tiles.find(x => x.dataset.kind === 'group');

function mark(file, on) {
  if (on) selected.add(file); else selected.delete(file);
  const tile = groupTile(file);
  if (!tile) return;
  tile.classList.toggle('is-selected', on);
  tile.querySelector('[data-select]').checked = on;
}

/** Selects the file, or takes it out; with Shift every file from the one before to this one, also those behind "+N": their strips open, so what is chosen is seen. */
function select(file, on, range) {
  if (range && anchor && anchor !== file) {
    const albums = strips.filter(s => s.kind === 'group');
    const all = albums.flatMap(s => s.files);
    const [a, b] = [all.indexOf(anchor), all.indexOf(file)];
    const between = new Set(a < 0 || b < 0 ? [file] : all.slice(Math.min(a, b), Math.max(a, b) + 1));
    for (const strip of albums) if (strip.files.findLastIndex(f => between.has(f)) >= strip.first) strip.all();
    for (const f of between) mark(f, true);
  } else {
    mark(file, on);
  }
  anchor = file;
  refresh();
}

function refresh() {
  review.classList.toggle('has-selection', selected.size > 0);
  if (!bar) return;
  bar.hidden = selected.size === 0;
  bar.querySelector('[data-sel-count]').textContent = t('Import.Selected', selected.size);
}

function clear() {
  for (const file of [...selected]) mark(file, false);
  anchor = null;
  refresh();
}

/** A click on a picture: large; with Shift, Ctrl or Cmd it selects, and so does a tap once photos are selected (as the photo apps do). */
function open(file, e) {
  const tile = e.currentTarget.closest('[data-import-item]');
  if (tile.dataset.kind === 'group' && (e.shiftKey || e.ctrlKey || e.metaKey || (selected.size > 0 && coarse.matches))) {
    select(file, !selected.has(file), e.shiftKey);
    return;
  }
  // through the files of the albums, or through those already in the library
  const list = strips.filter(s => (s.kind === 'duplicate') === (tile.dataset.kind === 'duplicate') && s.kind !== 'copy').flatMap(s => s.files);
  (viewer ||= new ImportViewer()).show(list, list.indexOf(file), tile);
}
let viewer = null;

// ---- the albums ------------------------------------------------------------------------------------------------------------------------------

const groups = review ? [...review.querySelectorAll('[data-group]')] : [];
const titleOf = group => group?.querySelector('[data-group-title]')?.textContent.trim() || '';
const field = (group, name) => group.querySelector(`input[name$=".${name}"]`);

/** Sends the form to one of its hidden buttons: the server saves the review, then does it. */
function send(button, fields) {
  for (const [name, value] of Object.entries(fields)) review.querySelector(`input[name="${name}"]`).value = value;
  review.requestSubmit(review.querySelector(`[data-do="${button}"]`));
}
const moveFiles = (list, target) => { if (list.length) send('move', { MoveItems: list.map(f => f.id).join(','), MoveTo: target }); };

/** The albums of the review as the items of a menu (without the one the files are in). */
function albumItems(without, choose) {
  return groups.filter(g => g !== without).map(g => el('button', { type: 'button', class: 'mat-menu__item', role: 'menuitem', dataset: { album: g.dataset.group }, onclick: () => choose(g.dataset.group) },
    icon('album'), el('span', { text: titleOf(g) })));
}
const newAlbum = (text, choose) => el('button', { type: 'button', class: 'mat-menu__item', role: 'menuitem', dataset: { album: 'new' }, onclick: () => choose('new') }, icon('album-plus'), el('span', { text }));
const separator = () => el('div', { class: 'mat-menu__sep', role: 'separator' });

if (review) {
  // ---- the strips
  const data = parse(document.querySelector('[data-review-files]')?.textContent) || { places: [], rules: [], groups: {}, copies: [], duplicates: [] };
  const stripAt = new Map();
  const near = new IntersectionObserver(entries => {
    for (const entry of entries) {
      if (!entry.isIntersecting) continue;
      near.unobserve(entry.target);
      stripAt.get(entry.target).make();
    }
  }, { root: review.closest('.mat-main'), rootMargin: '800px 0px' }); // the margin counts only around the box that scrolls
  for (const node of review.querySelectorAll('[data-import-strip]')) {
    const [kind, key] = node.dataset.importStrip.split(':');
    const strip = new Strip(node, kind, kind === 'group' ? 14 : 40);
    if (kind === 'copy') {
      strip.files = (data.copies[key] || []).map(id => files.get(id)).filter(Boolean);
    } else {
      strip.files = ((kind === 'group' ? data.groups[key] : data.duplicates) || []).map(row => new ImportFile(row, data, strip));
      if (kind === 'group') for (const f of strip.files) files.set(f.id, f);
    }
    strips.push(strip);
    stripAt.set(node, strip);
  }
  // until its tiles are there a strip keeps their place (measured once: every album is as wide as the first), so nothing jumps
  const columns = strips.length ? getComputedStyle(strips[0].node).gridTemplateColumns.split(' ') : [];
  const size = parseFloat(columns[0]) || 0;
  for (const strip of strips) {
    if (size && strip.kind === 'group') strip.node.style.minHeight = `${Math.ceil(Math.min(strip.files.length, strip.first + 1) / columns.length) * (size + 4) - 4}px`;
    near.observe(strip.node);
  }

  // back at the album a move or a merge ended in: its place is known only now
  if (location.hash.startsWith('#group-')) document.getElementById(location.hash.slice(1))?.scrollIntoView();
  // a file the server names in its summary: its tile may not be made yet (before the toolkit follows the link)
  document.addEventListener('click', e => {
    const id = Number(e.target.closest('[data-validation-summary] a[href^="#Item"]')?.getAttribute('href').slice(5));
    if (!files.has(id)) return;
    const { strip } = files.get(id);
    strip.make();
    if (!groupTile(files.get(id))) strip.all();
  }, true);

  // ---- the cards: the heading follows the name; an album chosen hides the name (the album keeps its own)
  const albumOf = group => {
    const input = field(group, 'Album');
    return input?.value && input.value !== 'new' ? (input.closest('.mat-picker')?.querySelector('.mat-picker__value')?.textContent.trim() || '') : '';
  };
  const label = (group, text) => { group.querySelector('[data-group-title]').textContent = text; };
  /** "Anderes Album …": every album the person may change, found by its name; until one is chosen the field says what it said before. */
  const otherAlbum = async (group, input) => {
    const { picker } = window.MatUi;
    picker.set(input, group.dataset.into);
    let album = null;
    await pickAlbum({ title: t('Import.IntoAlbum'), ask: { for: 'import', from: group.dataset.from, to: group.dataset.to }, choose: async choice => { album = choice; return null; } });
    if (!album) return;
    const option = picker.addOption(input, { value: album.id, name: album.name, description: album.line });
    const other = option?.parentElement?.querySelector('[data-value="other"]');
    if (other && option.nextElementSibling !== other) other.before(option);
    picker.set(input, album.id);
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
      for (const file of strips.find(s => s.group === group)?.files || []) if (file.ruleAction === 'reject') paint(file);
    }
    if (e.target.name?.endsWith('.Album')) {
      if (e.target.value === 'other') { otherAlbum(group, e.target); return; }
      group.dataset.into = e.target.value;
      const album = albumOf(group);
      group.querySelector('[data-group-name-field]').hidden = !!album;
      label(group, album || group.querySelector('[data-group-name]')?.value.trim() || '');
    }
  });

  // ---- the form: the albums in one value
  review.addEventListener('formdata', e => {
    for (const name of new Set([...e.formData.keys()].filter(k => k.startsWith('Groups[')))) e.formData.delete(name);
    e.formData.set('GroupsJson', JSON.stringify(groups.map(g => ({ id: Number(g.dataset.group), name: field(g, 'Name')?.value ?? '', album: field(g, 'Album')?.value ?? '', fate: field(g, 'Fate')?.value ?? '' }))));
  });
  review.addEventListener('submit', () => { leaving = true; });
  window.addEventListener('beforeunload', e => {
    if (dirty && !leaving) { e.preventDefault(); e.returnValue = ''; }
  });

  // ---- the menus: one of a card (Zusammenführen mit …) and one of the bar, filled when they open (before the toolkit opens them)
  let mergeFrom = null;
  document.addEventListener('click', e => {
    const opener = e.target.closest('[data-menu-toggle]');
    if (opener?.dataset.menuToggle === 'review-merge-menu') {
      // the one menu may be open at another card: close it there first, else this click would only close it
      const before = document.querySelector('[data-menu-toggle="review-merge-menu"][aria-expanded="true"]');
      if (before && before !== opener) before.click();
      mergeFrom = opener.closest('[data-group]');
      document.getElementById('review-merge-menu').querySelector('[data-items]').replaceChildren(...albumItems(mergeFrom, into => send('merge', { Merge: `${mergeFrom.dataset.group}:${into}` })));
    } else if (opener?.dataset.menuToggle === 'review-move-menu') {
      // the album every file chosen is in already is no place to move them to
      const from = new Set([...selected].map(f => f.group));
      const move = target => moveFiles([...selected], target);
      document.getElementById('review-move-menu').replaceChildren(newAlbum(t('Import.NewFromSelection'), move), separator(), ...albumItems(from.size === 1 ? [...from][0] : null, move));
    }
  }, true);

  // ---- the selection
  review.addEventListener('click', e => {
    const box = e.target.closest('[data-select]');
    if (box) select(files.get(Number(box.closest('[data-import-item]').dataset.importItem)), box.checked, e.shiftKey);
  });
  bar?.addEventListener('click', e => {
    if (e.target.closest('[data-sel-clear]')) { clear(); return; }
    const action = e.target.closest('[data-sel-fate]')?.dataset.selFate;
    if (action === undefined) return;
    for (const file of selected) setFate(file, nextFate(file, action, false));
    clear();
  });
  document.addEventListener('keydown', e => {
    if (e.key !== 'Escape' || !selected.size || document.documentElement.classList.contains('md-viewer-open')) return;
    if (document.querySelector('.mat-menu:not([hidden]), dialog[open]')) return;
    clear();
  });

  // ---- another device: the review as it is now, when somebody comes back to this page and it changed meanwhile
  const look = async () => {
    if (document.visibilityState !== 'visible' || leaving) return;
    try {
      const now = await request('GET', `/live/import/${importToken}/status`);
      if (now.version === review.querySelector('input[name="Version"]').value) return;
      if (!dirty) { location.reload(); return; }
      review.querySelector('[data-review-changed]').hidden = false;
    } catch {
      // offline for a moment: the server refuses a decision about an older review anyway
    }
  };
  document.addEventListener('visibilitychange', look);
  window.addEventListener('focus', look);
  window.addEventListener('pageshow', e => { if (e.persisted) { leaving = false; look(); } });
  review.querySelector('[data-review-reload]')?.addEventListener('click', () => { leaving = true; location.reload(); });
}

// ---- looking at the files of an import ------------------------------------------------------------------------------------------------
// A click on a file shows it large, on black like the viewer of the grid: the preview of the cache (a video plays from its original), the next and the previous
// file loaded ahead, the arrow keys and a swipe go through the files of the albums (a file already in the library: through those), Escape or a swipe down
// closes. The viewer gives a file of an album its action (U, X, Delete, S) and moves it into another album.

class ImportViewer {
  constructor() {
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
    this.move.addEventListener('click', () => this.fillMenu()); // before the toolkit opens it (it listens at the document)
    this.node.addEventListener('click', e => {
      const f = e.target.closest('[data-fate]');
      if (f && this.fateBar.contains(f)) { this.decide(f.dataset.fate); return; }
      const b = e.target.closest('[data-v]');
      if (!b) return;
      if (b.dataset.v === 'close') this.close();
      else if (b.dataset.v === 'prev') this.go(-1);
      else if (b.dataset.v === 'next') this.go(1);
      else if (b.dataset.v === 'download') {
        const a = el('a', { href: url('original', this.file.id), download: this.file.name });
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

  get file() { return this.list[this.index]; }

  get decidable() { return !!this.file?.group; }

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
    const file = this.file;
    const id = file.id;
    this.name.textContent = file.name;
    this.sub.textContent = [t('Import.Position', index + 1, list.length), file.live ? 'Live Photo' : null, this.decidable ? titleOf(file.group) : null, file.rule, file.sub].filter(Boolean).join(' · ');
    this.showFate();
    this.prev.hidden = index === 0;
    this.next.hidden = index === list.length - 1;
    this.stage.replaceChildren();
    if (file.video) {
      const video = el('video', { class: 'md-viewer__video', controls: true, autoplay: true, playsinline: true, preload: 'metadata', src: url('original', id) });
      if (file.thumb) video.poster = url('preview', id);
      video.addEventListener('error', () => this.stage.append(el('p', { class: 'md-viewer__note', text: t('Viewer.VideoUnsupported') })), { once: true });
      this.stage.append(video);
    } else if (file.thumb) {
      // the thumbnail first (the browser has it), the preview over it as soon as it is there
      const img = el('img', { class: 'md-viewer__img', alt: '', draggable: 'false', decoding: 'async', src: url('thumb', id) });
      this.load(id).then(src => { if (src && this.file === file) img.src = src; });
      this.stage.append(img);
    } else {
      this.stage.append(el('div', { class: 'md-viewer__missing' }, icon('image'), el('p', { text: t('Viewer.NoPreview') })));
    }
    for (const n of [index + 1, index - 1, index + 2]) {
      const other = list[n];
      if (other && other.thumb && !other.video) this.load(other.id);
    }
  }

  decide(fate) {
    if (!this.decidable) return;
    setFate(this.file, nextFate(this.file, fate, true));
    this.showFate();
  }

  /** The action of the file shown: its own pressed (none: Wie das Album); without one, the action of its album marked. */
  showFate() {
    const file = this.file;
    this.tools.hidden = !this.decidable;
    if (!this.decidable) return;
    const own = file.shown === 'keep' ? '' : file.shown;
    const inherited = own ? null : file.group.dataset.action || 'import';
    for (const b of this.fateBar.querySelectorAll('[data-fate]')) {
      b.setAttribute('aria-pressed', String(b.dataset.fate === own));
      b.classList.toggle('is-inherited', b.dataset.fate === inherited);
    }
  }

  /** The albums to move the file to, when their menu opens. */
  fillMenu() {
    const move = target => moveFiles([this.file], target);
    this.menu.replaceChildren(newAlbum(t('Import.NewAlbum'), move), separator(), ...albumItems(this.file.group, move));
  }

  load(id) {
    if (!this.cache.has(id)) {
      this.cache.set(id, new Promise(resolve => {
        const image = new Image();
        image.decoding = 'async';
        image.onload = () => resolve(image.src);
        image.onerror = () => resolve(null);
        image.src = url('preview', id);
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
    // the file that was shown last, in its strip (made now if it was not, opened if the file waited behind "+N")
    const file = this.file;
    file.strip.make();
    if (!file.tiles.length) file.strip.all();
    const tile = file.tiles.find(x => x.dataset.kind !== 'copy');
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
