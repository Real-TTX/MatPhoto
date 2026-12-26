/* MatPhoto – the photo grid and the viewer.
   The grid: the months of a scope (/live/timeline) stand one under the other with a height that is estimated until the month is loaded (/live/items); only the months
   near the screen hold their tiles (a library of 100,000 photos is a few hundred elements in the page). Inside a month the days have their head, the photos lie in
   justified rows (the height of a row follows its photos, so nothing is cropped more than needed). The selection: a tick on a tile, Shift for a range, a long press
   on a touch screen. The viewer: the preview of the cache, the original of a video (with ranges), the next and the previous photo loaded ahead, swipe, keys, zoom,
   the info panel, favourites, lists, "Verschieben nach …" (album-picker.js), the trash. On the page of a link (/s/{token}) the same grid and viewer read from the link, without selection, favourites,
   lists and the trash, and download only when the link allows it. */
import { t, tn, el, icon, request, toast } from './util.js';
import { moveToAlbum, moveToTrash } from './album-picker.js';
import { VideoPlayer, VideoEditor, downloadRendered } from './video.js';
import { PhotoEditor } from './enhance.js';

const GAP = 4;
const SIZES = { s: 120, m: 190, l: 280 };
const PHONE = 600;
const sizeKey = 'md-grid-size';
// the switch "Abgelehnte ausblenden" of the albums and lists, remembered on this device
const hideRejectedKey = 'md-hide-rejected';

const reduceMotion = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;
// the addresses: of the library, or of a link for people without an account (/s/{token}/…, set by the grid of such a page)
let base = '';
const thumbUrl = item => `${base}/media/${item.i}/thumb?v=${item.k}`;
const previewUrl = item => `${base}/media/${item.i}/preview?v=${item.k}`;
const originalUrl = id => `${base}/media/${id}/original`;
const lang = () => document.documentElement.lang || 'en';

// the marks of a photo (written into the XMP sidecar beside the file): the colours and flags as the server numbers them on a tile (c, p)
const LABELS = ['none', 'red', 'yellow', 'green', 'blue', 'purple'];
const FLAGS = ['none', 'pick', 'reject'];

/** The filter of a grid as the address keeps it (?r=3&flag=pick&label=red): at least so many stars, a flag, a colour. */
function readFilter() {
  const q = new URLSearchParams(location.search);
  return { r: q.get('r') || '', flag: q.get('flag') || '', label: q.get('label') || '' };
}

/** The marks on a tile: the colour, the flag, the stars. */
function tileMarks(item) {
  if (!item.r && !item.p && !item.c) return null;
  return el('span', { class: 'md-tile__marks' },
    item.c ? el('span', { class: `md-label md-label--${LABELS[item.c]}`, title: t('Grid.Label.' + LABELS[item.c]) }) : null,
    item.p ? el('span', { class: 'md-tile__flag', title: item.p === 1 ? t('Grid.Picked') : t('Grid.Rejected') }, icon(item.p === 1 ? 'check-circle' : 'x-circle')) : null,
    item.r ? el('span', { class: 'md-tile__stars', 'aria-label': t('Grid.Stars', item.r), text: '★'.repeat(item.r) }) : null);
}

function duration(ms) {
  const s = Math.round(ms / 1000);
  const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), r = s % 60;
  return (h ? h + ':' + String(m).padStart(2, '0') : m) + ':' + String(r).padStart(2, '0');
}

function dayLabel(iso) {
  const d = new Date(iso.slice(0, 10) + 'T12:00:00');
  const now = new Date();
  const opts = { weekday: 'short', day: 'numeric', month: 'short' };
  if (d.getFullYear() !== now.getFullYear()) opts.year = 'numeric';
  return d.toLocaleDateString(lang(), opts);
}

/** The rows of justified photos for a width: each row as high as needed to fill it, at most the target height (the last row keeps the target). */
function justify(items, width, target) {
  const rows = [];
  let row = [], sum = 0;
  for (const item of items) {
    const ratio = item.w > 0 && item.h > 0 ? Math.min(Math.max(item.w / item.h, 0.4), 5) : 1;
    row.push({ item, ratio });
    sum += ratio;
    const height = (width - GAP * (row.length - 1)) / sum;
    if (height <= target) {
      rows.push({ cells: row, height });
      row = [];
      sum = 0;
    }
  }
  if (row.length) rows.push({ cells: row, height: Math.min(target, (width - GAP * (row.length - 1)) / sum), last: true });
  return rows;
}

class PhotoGrid {
  constructor(root) {
    this.root = root;
    this.scope = root.dataset.scope || 'all';
    this.listId = root.dataset.list || '';
    this.days = root.dataset.days !== '0';
    // the page of a link: read from the link, nothing to select, mark or move
    this.share = root.dataset.share || '';
    this.canDownload = !this.share || root.dataset.download === '1';
    if (this.share) base = `/s/${encodeURIComponent(this.share)}`;
    this.canvas = root.querySelector('[data-grid-canvas]');
    this.status = root.querySelector('[data-grid-status]');
    this.scroller = root.closest('.mat-main') || document.scrollingElement;
    this.sections = [];
    this.selected = new Set();
    this.anchor = null;
    this.width = 0;
    this.size = localStorage.getItem(sizeKey) || 'm';
    this.viewer = null;
    this.frame = 0;
    this.filter = this.share ? { r: '', flag: '', label: '' } : readFilter();
    // an album and a list show their rejected photos dimmed, unless the switch hides them (the other grids leave them out on the server)
    this.keepsRejected = /^(album|list):/.test(this.scope);
    this.hideRejected = this.keepsRejected && !this.share && localStorage.getItem(hideRejectedKey) === '1';
    this.selectionBar = new SelectionBar(this, root.querySelector('[data-selbar]'));
    if (!this.share) this.filterBar();
    this.wire();
    this.start();
  }

  /** The part of the address of /live/timeline and /live/items that filters by the marks. */
  get filterQuery() {
    const f = this.filter;
    return (f.r ? `&r=${encodeURIComponent(f.r)}` : '') + (f.flag ? `&flag=${encodeURIComponent(f.flag)}` : '') + (f.label ? `&label=${encodeURIComponent(f.label)}` : '')
      + (this.hideRejected ? '&rejected=hide' : '');
  }

  /**
   * Whether the grid shows a photo of this flag (1 pick, 2 reject): a rejected photo is no memory (docs/INBOX-RULES.md) – the timeline, the favourites, Explore,
   * the people and the search leave it out, an album and a list show it dimmed (or not, with the switch), the view Abgelehnt shows only those. A grid filtered
   * by a flag keeps what it shows until it is read again.
   */
  keeps(flag) {
    if (this.filter.flag) return true;
    if (this.scope === 'rejected') return flag === 2;
    return flag !== 2 || (this.keepsRejected && !this.hideRejected);
  }

  /** The filter above the grid: stars, flag, colour (kept in the address, so a link and the back button keep it). */
  filterBar() {
    const select = (name, label, options) => {
      const s = el('select', { class: 'mat-select mat-select--sm', name, 'aria-label': label, title: label }, options.map(([value, text]) => el('option', { value, text })));
      s.value = this.filter[name];
      s.addEventListener('change', () => this.setFilter({ ...this.filter, [name]: s.value }));
      return s;
    };
    const bar = el('div', { class: 'md-gridfilter', role: 'group', 'aria-label': t('Grid.Filter') }, icon('filter'),
      select('r', t('Grid.Rating'), [['', t('Grid.AnyRating')], ...[1, 2, 3, 4, 5].map(n => [String(n), '★'.repeat(n) + (n < 5 ? ' ' + t('Grid.OrMore') : '')])]),
      select('flag', t('Grid.Flag'), [['', t('Grid.AnyFlag')], ['pick', t('Grid.Picked')], ['reject', t('Grid.Rejected')], ['none', t('Grid.Unflagged')]]),
      select('label', t('Grid.Label'), [['', t('Grid.AnyLabel')], ...LABELS.slice(1).map(l => [l, t('Grid.Label.' + l)]), ['none', t('Grid.NoLabel')]]));
    if (this.keepsRejected) {
      const box = el('input', { type: 'checkbox', name: 'hideRejected' });
      box.checked = this.hideRejected;
      box.addEventListener('change', () => {
        localStorage.setItem(hideRejectedKey, box.checked ? '1' : '0');
        this.hideRejected = box.checked;
        this.setFilter(this.filter);
      });
      bar.append(el('label', { class: 'mat-check md-gridfilter__check' }, box, el('span', { class: 'mat-check__text', text: t('Grid.HideRejected') })));
    }
    this.status.before(bar);
  }

  /** Shows the grid with another filter: the months are read again. */
  async setFilter(filter, height) {
    this.filter = filter;
    const url = new URL(location.href);
    for (const key of ['r', 'flag', 'label']) {
      if (filter[key]) url.searchParams.set(key, filter[key]); else url.searchParams.delete(key);
    }
    history.replaceState(history.state, '', url);
    for (const s of this.sections) s.node?.remove();
    this.sections = [];
    this.selected.clear();
    this.selectionBar.update();
    this.root.querySelector('[data-grid-empty]').hidden = true;
    this.root.querySelector('[data-grid-scrubber]')?.setAttribute('hidden', '');
    this.status.replaceChildren(el('span', { class: 'mat-spinner mat-spinner--sm', 'aria-hidden': 'true' }), el('span', { text: t('Grid.Loading') }));
    this.status.hidden = false;
    this.measure();
    if (height) this.canvas.style.height = height;
    await this.start();
  }

  /** Reads the grid again where it stands (photos came back into it or went): the place on the page stays. */
  async reload() {
    const top = this.scroller.scrollTop;
    const part = this.root.closest('[data-grid-part]');
    if (part) part.hidden = false;
    const height = this.canvas.style.height;
    await this.setFilter(this.filter, height);
    if (!this.sections.length) this.canvas.style.height = '0px';
    this.scroller.scrollTop = top;
    this.render();
  }

  /** A tile changed (an edited video: its poster, its shape, its length). */
  setItem(id, change) {
    for (const item of this.flat()) if (item.i === id) Object.assign(item, change);
    this.redraw();
  }

  /** Changes the marks of photos in the grid (after the viewer or the selection set them). */
  setMarks(ids, change) {
    const set = new Set(ids);
    const gone = [];
    for (const item of this.flat()) {
      if (!set.has(item.i)) continue;
      if (change.rating !== undefined) item.r = change.rating;
      if (change.flag !== undefined) item.p = Math.max(0, FLAGS.indexOf(change.flag));
      if (change.label !== undefined) item.c = Math.max(0, LABELS.indexOf(change.label));
      if (!this.keeps(item.p)) gone.push(item.i);
    }
    // rejected (or no longer rejected in the view Abgelehnt): out of this grid
    if (gone.length) this.remove(gone); else this.redraw();
  }

  /** The keys of Lightroom on the selection, or on the photo whose tile has the focus: P pick, X reject, U neither. */
  async flagKey(key) {
    const flag = { p: 'pick', x: 'reject', u: 'none' }[key.toLowerCase()];
    const focused = document.activeElement?.closest?.('.md-tile');
    const ids = this.selected.size ? [...this.selected] : focused && this.canvas.contains(focused) ? [Number(focused.dataset.id)] : [];
    if (!flag || !ids.length) return false;
    try {
      const data = await request('POST', '/live/media/marks', { ids, flag });
      // what could not be changed stays: read the grid again to know exactly
      if (data.refused || data.errors?.length) this.setFilter(this.filter); else this.setMarks(ids, { flag });
      toast(data.message, data.refused ? 'warning' : 'success');
    } catch (e) {
      toast(e.body?.error || (e.status === 0 ? t('Grid.Offline') : t('Grid.Failed')), 'danger');
    }
    return true;
  }

  get target() {
    const height = SIZES[this.size] || SIZES.m;
    return window.innerWidth < PHONE ? Math.round(height * 0.62) : height;
  }

  async start() {
    try {
      const data = await request('GET', `${base}/live/timeline?scope=${encodeURIComponent(this.scope)}${this.filterQuery}`);
      this.status.hidden = true;
      if (!data.buckets.length) {
        this.showEmpty();
        return;
      }
      this.sections = data.buckets.map(b => ({ key: b.k, label: b.label, year: b.y, count: b.n, items: null, rows: null, top: 0, height: 0, node: null, loading: null }));
      this.measure();
      this.scrubber();
      this.render();
      this.openFromHash();
    } catch (e) {
      this.status.replaceChildren(icon('alert'), el('span', { text: e.status === 0 ? t('Grid.Offline') : t('Grid.Failed') }));
    }
  }

  wire() {
    const schedule = () => { if (!this.frame) this.frame = requestAnimationFrame(() => { this.frame = 0; this.render(); }); };
    // the page scrolls in its main area (the app) or as a whole (the page of a link): then the events come to the window
    (this.scroller === document.scrollingElement ? window : this.scroller).addEventListener('scroll', schedule, { passive: true });
    new ResizeObserver(() => { const w = this.canvas.clientWidth; if (w && Math.abs(w - this.width) > 1) { this.measure(); this.render(); } }).observe(this.canvas);
    document.addEventListener('md:grid-size', e => { this.size = e.detail; this.measure(); this.render(); });
    window.addEventListener('popstate', () => { if (!location.hash.startsWith('#m') && this.viewer) this.viewer.close(true); else this.openFromHash(); });
    window.addEventListener('online', () => { if (!this.sections.length) this.start(); });

    this.canvas.addEventListener('click', e => this.onClick(e));
    this.canvas.addEventListener('keydown', e => {
      if (e.key === ' ' && e.target.closest('.md-tile')) { e.preventDefault(); this.toggle(Number(e.target.closest('.md-tile').dataset.id), e.shiftKey); }
    });
    // P, X, U (Lightroom's keys) and M (Verschieben nach …) on the selection or the tile with the focus – not while the viewer, a dialog or a field has them
    document.addEventListener('keydown', e => {
      if (this.share || e.ctrlKey || e.metaKey || e.altKey || this.viewer?.isOpen || document.querySelector('dialog[open]')) return;
      if (e.target.closest?.('input, textarea, select, [contenteditable="true"]') || !/^[pxum]$/i.test(e.key)) return;
      if (!this.selected.size && !e.target.closest?.('.md-tile')) return;
      e.preventDefault();
      if (/m/i.test(e.key)) this.move(this.selected.size ? [...this.selected] : [Number(e.target.closest('.md-tile').dataset.id)]);
      else this.flagKey(e.key);
    });
    // a long press selects on a touch screen
    let timer = 0, pressed = null;
    this.canvas.addEventListener('pointerdown', e => {
      if (e.pointerType !== 'touch' || this.share) return;
      const tile = e.target.closest('.md-tile');
      if (!tile) return;
      pressed = tile;
      timer = setTimeout(() => { this.toggle(Number(tile.dataset.id), false); tile.dataset.pressed = '1'; navigator.vibrate?.(15); }, 450);
    });
    const cancel = () => { clearTimeout(timer); };
    this.canvas.addEventListener('pointerup', cancel);
    this.canvas.addEventListener('pointermove', e => { if (pressed && (Math.abs(e.movementX) + Math.abs(e.movementY)) > 6) cancel(); });
    this.canvas.addEventListener('pointercancel', cancel);
    this.canvas.addEventListener('contextmenu', e => { if (e.target.closest('.md-tile') && matchMedia('(pointer: coarse)').matches) e.preventDefault(); });
  }

  onClick(e) {
    const check = e.target.closest('[data-tile-check]');
    const tile = e.target.closest('.md-tile');
    const dayAll = e.target.closest('[data-day-select]');
    if (dayAll) {
      e.preventDefault();
      const ids = JSON.parse(dayAll.dataset.daySelect);
      const all = ids.every(id => this.selected.has(id));
      ids.forEach(id => all ? this.selected.delete(id) : this.selected.add(id));
      this.refreshSelection();
      return;
    }
    if (!tile) return;
    e.preventDefault();
    const id = Number(tile.dataset.id);
    if (tile.dataset.pressed) { delete tile.dataset.pressed; return; }
    if (!this.share && (check || e.shiftKey || e.ctrlKey || e.metaKey || this.selected.size > 0)) {
      this.toggle(id, e.shiftKey);
      return;
    }
    this.open(id);
  }

  /** "Verschieben nach …": the photos leave the grid of the album they were in, every other grid shows them as before. Answers the album, or null. */
  async move(ids) {
    const done = await moveToAlbum(ids, () => this.reload());
    if (!done) return null;
    if (this.scope.startsWith('album:') && this.scope !== `album:${done.album.id}`) this.remove(done.ids);
    this.clearSelection();
    return done;
  }

  /** Every photo between two months is loaded, so a range leaves none out. Answers false when some could not be. */
  async loadBetween(from, to) {
    const at = id => this.sections.findIndex(s => s.items?.some(x => x.i === id));
    const a = at(from), b = at(to);
    if (a < 0 || b < 0) return false;
    const missing = this.sections.slice(Math.min(a, b), Math.max(a, b) + 1).filter(s => !s.items);
    if (missing.length) this.selectionBar.loading();
    for (const s of missing) await (s.loading || this.load(s));
    return missing.every(s => s.items);
  }

  async toggle(id, range) {
    if (this.share) return;
    if (range && this.anchor !== null) {
      if (!(await this.loadBetween(this.anchor, id))) toast(t('Grid.RangeMissing'), 'warning');
      const flat = this.flat();
      const a = flat.findIndex(x => x.i === this.anchor), b = flat.findIndex(x => x.i === id);
      if (a >= 0 && b >= 0) {
        for (let i = Math.min(a, b); i <= Math.max(a, b); i++) this.selected.add(flat[i].i);
      }
    } else if (this.selected.has(id)) {
      this.selected.delete(id);
    } else {
      this.selected.add(id);
    }
    this.anchor = id;
    this.refreshSelection();
  }

  refreshSelection() {
    this.root.classList.toggle('is-selecting', this.selected.size > 0);
    for (const tile of this.canvas.querySelectorAll('.md-tile')) {
      const on = this.selected.has(Number(tile.dataset.id));
      tile.classList.toggle('is-selected', on);
      tile.querySelector('[data-tile-check]')?.setAttribute('aria-pressed', on ? 'true' : 'false');
    }
    this.selectionBar.update();
  }

  clearSelection() {
    this.selected.clear();
    this.anchor = null;
    this.refreshSelection();
  }

  /** Every loaded photo in the order of the grid. */
  flat() {
    return this.sections.flatMap(s => s.items || []);
  }

  // ---- layout ----------------------------------------------------------------------------------------------------------

  measure() {
    this.width = this.canvas.clientWidth || this.root.clientWidth;
    let top = 0;
    for (const s of this.sections) {
      s.top = top;
      if (s.items) this.layout(s);
      else s.height = this.estimate(s);
      top += s.height;
      if (s.node) s.node.style.top = s.top + 'px';
    }
    this.canvas.style.height = top + 'px';
  }

  estimate(s) {
    const perRow = Math.max(1, Math.floor(this.width / (this.target * 1.3)));
    const rows = Math.ceil(s.count / perRow);
    const head = s.key === 'all' ? 0 : 56;
    const days = this.days && s.key !== 'all' ? Math.min(s.count, Math.ceil(s.count / 6)) * 36 : 0;
    return head + days + rows * (this.target + GAP);
  }

  /** The rows and heads of a loaded month, as boxes relative to the month. */
  layout(s) {
    const blocks = [];
    let y = 0;
    if (s.key !== 'all') {
      blocks.push({ kind: 'month', y, h: 48 });
      y += 56;
    }
    const groups = this.days && s.key !== 'all' ? groupByDay(s.items) : [{ day: null, items: s.items }];
    for (const g of groups) {
      if (g.day) {
        blocks.push({ kind: 'day', y, h: 32, day: g.day, ids: g.items.map(x => x.i) });
        y += 36;
      }
      for (const row of justify(g.items, this.width, this.target)) {
        let x = 0;
        const h = Math.floor(row.height);
        for (const cell of row.cells) {
          const w = row.last ? Math.floor(cell.ratio * h) : Math.floor(cell.ratio * row.height);
          blocks.push({ kind: 'tile', x, y, w, h, item: cell.item });
          x += w + GAP;
        }
        // the last cell of a full row takes the pixels the rounding left
        const lastTile = blocks[blocks.length - 1];
        if (!row.last && lastTile && lastTile.kind === 'tile') lastTile.w = Math.max(1, this.width - lastTile.x);
        y += h + GAP;
      }
      y += 8;
    }
    s.blocks = blocks;
    s.height = y + 16;
  }

  // ---- render ----------------------------------------------------------------------------------------------------------

  render() {
    if (!this.sections.length) return;
    const view = this.viewport();
    const margin = window.innerHeight * 1.5;
    for (const s of this.sections) {
      const near = s.top + s.height > view.top - margin && s.top < view.bottom + margin;
      if (near) {
        if (!s.items && !s.loading) this.load(s);
        if (s.items && !s.node) this.draw(s);
      } else if (s.node) {
        s.node.remove();
        s.node = null;
      }
    }
    this.markScrubber(view);
  }

  /** What of the canvas is in view, in its own coordinates: from the lower edge of the bar that sticks to the top of the scroller to its bottom. */
  viewport() {
    const top = this.edge() - this.canvas.getBoundingClientRect().top;
    return { top: top + this.covered(), bottom: top + this.scroller.clientHeight };
  }

  /** The top of the scroller in the window (0 when the page itself scrolls: the page of a link). */
  edge() {
    return this.scroller === document.scrollingElement ? 0 : this.scroller.getBoundingClientRect().top;
  }

  /** The height the bar that sticks to the top of the scroller covers (the top bar, the head of the page of a link). */
  covered() {
    const bar = this.scroller.querySelector('.mat-topbar, .md-share-head');
    return bar && getComputedStyle(bar).position === 'sticky' ? bar.offsetHeight : 0;
  }

  /**
   * The scroll position that puts the point <y> of the canvas at the top of what is in view, just below that bar. Measured on the screen: offsetTop counts
   * from the grid (it is positioned), not from the scroller, and leaves out whatever lies above the grid – the albums inside an album, the head of a person.
   */
  scrollFor(y) {
    return this.scroller.scrollTop + this.canvas.getBoundingClientRect().top - this.edge() + y - this.covered();
  }

  async load(s) {
    s.loading = (async () => {
      const items = [];
      try {
        while (items.length < s.count) {
          const data = await request('GET', `${base}/live/items?scope=${encodeURIComponent(this.scope)}&bucket=${s.key}&offset=${items.length}&limit=1000${this.filterQuery}`);
          items.push(...data.items);
          if (data.items.length < 1000) break;
        }
      } catch (e) {
        s.loading = null;
        if (e.status === 0) toast(t('Grid.Offline'), 'warning');
        return;
      }
      s.items = items;
      s.count = items.length;
      const before = s.height;
      const view = this.viewport();
      this.measure();
      // a month above the screen that changed its height moves what is shown: keep it in place
      if (s.top + before < view.top) this.scroller.scrollTop += s.height - before;
      this.render();
      this.viewer?.grew();
    })();
    return s.loading;
  }

  draw(s) {
    const node = el('div', { class: 'md-month', role: 'presentation', dataset: { key: s.key } });
    node.style.top = s.top + 'px';
    node.style.height = s.height + 'px';
    for (const b of s.blocks) {
      if (b.kind === 'month') {
        const head = el('h2', { class: 'md-month__title', text: s.label });
        head.style.top = b.y + 'px';
        node.append(head);
      } else if (b.kind === 'day') {
        const head = el('div', { class: 'md-day' },
          this.share ? null : el('button', { type: 'button', class: 'md-day__check', 'aria-label': t('Grid.SelectDay', dayLabel(b.day)), dataset: { daySelect: JSON.stringify(b.ids) } }, icon('check')),
          el('span', { class: 'md-day__title', text: dayLabel(b.day) }));
        head.style.top = b.y + 'px';
        node.append(head);
      } else {
        node.append(this.tile(b));
      }
    }
    s.node = node;
    this.canvas.append(node);
  }

  tile(b) {
    const item = b.item;
    const on = this.selected.has(item.i);
    const label = (item.v ? t('Grid.Video') : t('Grid.Photo')) + ', ' + new Date(item.d).toLocaleString(lang(), { dateStyle: 'medium', timeStyle: 'short' });
    const node = el('a', { class: 'md-tile' + (on ? ' is-selected' : '') + (item.t ? '' : ' is-missing') + (item.p === 2 ? ' is-rejected' : ''), href: `#m${item.i}`, role: 'listitem', draggable: 'false', 'aria-label': label, dataset: { id: item.i } },
      item.t ? el('img', { src: thumbUrl(item), alt: '', loading: 'lazy', decoding: 'async', draggable: 'false' }) : icon(item.v ? 'video' : 'image', 'md-tile__placeholder'),
      this.share ? null : el('span', { class: 'md-tile__check', role: 'button', tabindex: '-1', 'aria-pressed': on ? 'true' : 'false', 'aria-label': t('Grid.Select'), dataset: { tileCheck: '1' } }, icon('check')),
      item.v ? el('span', { class: 'md-tile__badge' }, icon('play'), el('span', { text: duration(item.v) })) : null,
      item.l ? el('span', { class: 'md-tile__badge md-tile__badge--live', title: 'Live' }, icon('live')) : null,
      item.f ? el('span', { class: 'md-tile__fav', 'aria-label': t('Grid.IsFavorite') }, icon('heart')) : null,
      this.share ? null : tileMarks(item));
    node.style.left = b.x + 'px';
    node.style.top = b.y + 'px';
    node.style.width = b.w + 'px';
    node.style.height = b.h + 'px';
    const img = node.querySelector('img');
    if (img) img.addEventListener('error', () => { img.remove(); node.classList.add('is-missing'); node.prepend(icon(item.v ? 'video' : 'image', 'md-tile__placeholder')); }, { once: true });
    return node;
  }

  /** Redraws the months that are shown (after favourites or the trash changed what is in them). */
  redraw() {
    for (const s of this.sections) {
      if (s.node) { s.node.remove(); s.node = null; }
    }
    this.measure();
    this.render();
  }

  /** Takes photos out of the grid (the trash, off a list). */
  remove(ids) {
    const gone = new Set(ids);
    for (const s of this.sections) {
      if (!s.items) continue;
      const before = s.items.length;
      s.items = s.items.filter(x => !gone.has(x.i));
      s.count -= before - s.items.length;
    }
    this.sections = this.sections.filter(s => s.count > 0 || !s.items);
    ids.forEach(id => this.selected.delete(id));
    this.redraw();
    this.selectionBar.update();
    if (!this.sections.length) this.showEmpty();
  }

  /**
   * Shows that the grid has no photos (none loaded, or the last ones went into the trash). With a filter it says that nothing matches and keeps the filter to
   * change – the album or the library still has photos, and the empty state would speak of one without any. Without a filter, where the grid is one part of
   * a page (`data-grid-part`: the photos of an album with albums inside), it takes that part away: the page is not empty, and "This album is empty" under its
   * albums would say it is.
   */
  showEmpty() {
    this.root.querySelector('[data-grid-scrubber]')?.setAttribute('hidden', '');
    if (this.filterQuery) {
      this.status.replaceChildren(icon('filter'), el('span', { text: t('Grid.NoMatch') }));
      this.status.hidden = false;
      return;
    }
    const part = this.root.closest('[data-grid-part]');
    if (part) part.hidden = true;
    else this.root.querySelector('[data-grid-empty]').hidden = false;
  }

  setFavorite(ids, on) {
    const set = new Set(ids);
    for (const item of this.flat()) if (set.has(item.i)) item.f = on ? 1 : 0;
    this.redraw();
  }

  // ---- the years at the right edge ---------------------------------------------------------------------------------------

  scrubber() {
    const nav = this.root.querySelector('[data-grid-scrubber]');
    if (!nav || this.scope.startsWith('list:')) return;
    const years = [];
    for (const s of this.sections) if (!years.length || years[years.length - 1].year !== s.year) years.push({ year: s.year, section: s });
    if (years.length < 2) return;
    nav.replaceChildren(...years.map(y => el('button', { type: 'button', class: 'md-scrubber__year', text: String(y.year), dataset: { key: y.section.key },
      onclick: () => { this.scroller.scrollTo({ top: this.scrollFor(y.section.top) - 8, behavior: reduceMotion() ? 'auto' : 'smooth' }); } })));
    nav.hidden = false;
  }

  markScrubber(view) {
    const nav = this.root.querySelector('[data-grid-scrubber]');
    if (!nav || nav.hidden) return;
    // the month at the top of the view; a month of which only the space below its last row (16) is left there is over – a year of the bar puts its month 8 below the edge
    const current = this.sections.find(s => s.top + s.height > view.top + 16) || this.sections[0];
    for (const b of nav.children) b.classList.toggle('is-active', Number(b.textContent) === current.year);
  }

  // ---- the viewer ------------------------------------------------------------------------------------------------------

  openFromHash() {
    const match = /^#m(\d+)$/.exec(location.hash);
    if (match) this.open(Number(match[1]), true);
  }

  async open(id, fromHash) {
    if (!this.viewer) this.viewer = new Viewer(this);
    // back or forward to another photo while a video is edited: its changes go only when the person says so
    const shown = this.viewer.node.hidden ? null : this.viewer.id;
    if (fromHash && shown !== null && shown !== id && !(await this.viewer.mayLeave())) {
      history.pushState({ viewer: shown }, '', `#m${shown}`);
      return;
    }
    if (!fromHash) history.pushState({ viewer: id }, '', `#m${id}`);
    this.viewer.show(id);
  }

  /** The photo next to <id> in the grid (direction 1 or -1), loading the next month when needed. */
  async neighbour(id, direction) {
    let flat = this.flat();
    let at = flat.findIndex(x => x.i === id);
    if (at < 0) return null;
    let next = flat[at + direction];
    if (next) return next;
    const index = this.sections.findIndex(s => s.items && s.items.some(x => x.i === id));
    const other = this.sections[index + direction];
    if (!other) return null;
    if (!other.items) await (other.loading || this.load(other));
    flat = this.flat();
    at = flat.findIndex(x => x.i === id);
    return flat[at + direction] || null;
  }

  item(id) {
    return this.flat().find(x => x.i === id) || null;
  }

  /** Brings the tile of a photo into the screen (when the viewer closes). */
  reveal(id) {
    for (const s of this.sections) {
      const b = s.blocks?.find(x => x.kind === 'tile' && x.item.i === id);
      if (b) {
        const view = this.viewport();
        if (s.top + b.y < view.top || s.top + b.y + b.h > view.bottom) this.scroller.scrollTop = this.scrollFor(s.top + b.y) - (view.bottom - view.top) / 3;
        requestAnimationFrame(() => this.canvas.querySelector(`.md-tile[data-id="${id}"]`)?.focus({ preventScroll: true }));
        return;
      }
    }
  }
}

function groupByDay(items) {
  const groups = [];
  for (const item of items) {
    const day = item.d.slice(0, 10);
    if (!groups.length || groups[groups.length - 1].day !== day) groups.push({ day, items: [] });
    groups[groups.length - 1].items.push(item);
  }
  return groups;
}

// ---- the selection --------------------------------------------------------------------------------------------------------

class SelectionBar {
  constructor(grid, bar) {
    this.grid = grid;
    this.bar = bar;
    if (!bar) return;
    bar.querySelector('[data-sel-clear]').addEventListener('click', () => grid.clearSelection());
    bar.addEventListener('click', e => {
      const button = e.target.closest('[data-sel-action]');
      if (button) this.run(button.dataset.selAction);
    });
    document.addEventListener('keydown', e => {
      if (e.key === 'Escape' && grid.selected.size && !document.querySelector('dialog[open]') && !grid.viewer?.isOpen) grid.clearSelection();
    });
  }

  update() {
    if (!this.bar) return;
    const n = this.grid.selected.size;
    this.bar.hidden = n === 0;
    this.bar.querySelector('[data-sel-count]').textContent = n === 1 ? t('Grid.SelectedOne') : t('Grid.Selected', n);
  }

  /** While the months of a range are read. */
  loading() {
    if (this.bar) this.bar.querySelector('[data-sel-count]').textContent = t('Grid.Loading');
  }

  async run(action) {
    const ids = [...this.grid.selected];
    if (!ids.length) return;
    try {
      if (action === 'favorite') {
        const allFavorites = ids.every(id => this.grid.item(id)?.f);
        await request('POST', '/live/media/favorite', { ids, on: !allFavorites });
        this.grid.setFavorite(ids, !allFavorites);
        toast(allFavorites ? t('Grid.Unfavorited', ids.length) : t('Grid.Favorited', ids.length), 'success');
      } else if (action === 'move') {
        await this.grid.move(ids);
      } else if (action === 'list') {
        if (await addToList(ids)) this.grid.clearSelection();
      } else if (action === 'marks') {
        await markDialog(this.grid, ids);
      } else if (action === 'unlist') {
        const data = await request('POST', `/live/lists/${this.grid.listId}/remove`, { ids });
        toast(data.message, 'success');
        this.grid.remove(ids);
      } else if (action === 'trash') {
        const ok = await window.MatUi.confirm(tn('Grid.TrashAsk', ids.length), { danger: true, ok: t('Grid.Trash'), title: t('Grid.Trash') });
        if (!ok) return;
        const done = await moveToTrash(ids, () => this.grid.reload());
        // what could not be moved stays: read the grid again to know exactly
        if (done.complete) this.grid.remove(ids); else if (done.moved) this.grid.reload();
      }
    } catch (e) {
      toast(e.body?.error || (e.status === 0 ? t('Grid.Offline') : t('Grid.Failed')), 'danger');
    }
  }
}

/** The dialog "Add to list": the lists of the person (and the shared ones), and a new list by its name. Answers true when the photos were added. */
export async function addToList(ids) {
  let lists = [];
  try {
    lists = (await request('GET', '/live/lists')).lists;
  } catch {
    toast(t('Grid.Failed'), 'danger');
    return false;
  }
  return new Promise(resolve => {
    const name = el('input', { class: 'mat-input', id: 'md-newlist', name: 'name', autocomplete: 'off', maxlength: '120', placeholder: t('Lists.NewName') });
    const items = lists.map(l => el('li', { class: 'mat-item' },
      el('button', { type: 'button', class: 'mat-item__main', dataset: { list: l.id } },
        el('span', { class: 'mat-item__lead' }, (() => { const i = icon('list'); if (l.colour) i.dataset.colour = l.colour; return i; })()),
        el('span', { class: 'mat-item__body' }, el('span', { class: 'mat-item__title', text: l.name })))));
    const dialog = el('dialog', { class: 'mat-dialog mat-dialog--sm', 'aria-labelledby': 'md-addlist-t' },
      el('div', { class: 'mat-dialog__head' }, icon('list-plus'), el('h2', { class: 'mat-dialog__title', id: 'md-addlist-t', text: t('Grid.AddToListTitle', ids.length) }),
        el('button', { type: 'button', class: 'mat-btn mat-btn--ghost mat-btn--icon mat-dialog__close', 'data-dialog-close': '', 'aria-label': t('Common.Close') }, icon('x'))),
      el('div', { class: 'mat-dialog__body' },
        lists.length ? el('ul', { class: 'mat-itemlist md-listpick' }, items) : el('p', { class: 'md-muted', text: t('Lists.None') }),
        el('form', { class: 'md-newlist', dataset: { newList: '1' } },
          el('div', { class: 'mat-field' }, el('label', { class: 'mat-label', for: 'md-newlist', text: t('Lists.New') }), el('div', { class: 'mat-row' }, name,
            el('button', { type: 'submit', class: 'mat-btn mat-btn--secondary' }, icon('plus'), el('span', { text: t('Lists.Create') })))))),
      el('div', { class: 'mat-dialog__foot' }, el('div', { class: 'mat-btn-row mat-btn-row--plain' },
        el('button', { type: 'button', class: 'mat-btn mat-btn--secondary', 'data-dialog-close': '', text: t('Common.Cancel') }))));
    let done = false;
    const add = async (listId, listName) => {
      try {
        const data = await request('POST', `/live/lists/${listId}/add`, { ids });
        toast(data.message + (listName ? ' · ' + listName : ''), 'success');
        done = true;
        window.MatUi.dialog.close(dialog);
      } catch (e) {
        toast(e.body?.error || t('Grid.Failed'), 'danger');
      }
    };
    dialog.addEventListener('click', e => {
      const b = e.target.closest('[data-list]');
      if (b) add(b.dataset.list, b.textContent);
    });
    dialog.querySelector('[data-new-list]').addEventListener('submit', async e => {
      e.preventDefault();
      if (!name.value.trim()) { name.focus(); return; }
      try {
        const created = await request('POST', '/live/lists', { name: name.value });
        await add(created.id, created.name);
      } catch (err) {
        toast(err.body?.error || t('Grid.Failed'), 'danger');
      }
    });
    dialog.addEventListener('close', () => { resolve(done); setTimeout(() => dialog.remove(), 0); });
    document.body.append(dialog);
    window.MatUi.refresh?.(dialog);
    window.MatUi.dialog.open(dialog);
  });
}

/**
 * The dialog "Rate" of the selection: stars, a flag, a colour and a keyword for every selected photo at once (each click is saved; photos the person may only look
 * at stay as they are).
 */
function markDialog(grid, ids) {
  return new Promise(resolve => {
    const send = async change => {
      try {
        const data = await request('POST', '/live/media/marks', { ids, ...change });
        toast(data.message, data.refused || data.errors?.length ? 'warning' : 'success');
        if (data.errors?.length) window.MatUi.alert(data.errors.join('\n'), { title: t('Grid.MarksErrors') });
        if (data.refused || data.errors?.length) grid.setFilter(grid.filter); // read again what really changed
        else grid.setMarks(ids, change);
      } catch (e) {
        toast(e.body?.error || t('Grid.Failed'), 'danger');
      }
    };
    const row = (title, buttons) => el('div', { class: 'md-markrow' }, el('h3', { class: 'md-markrow__title', text: title }), el('div', { class: 'md-markrow__buttons' }, buttons));
    const keyword = el('input', { class: 'mat-input', id: 'md-sel-keyword', name: 'keyword', autocomplete: 'off', maxlength: '200', list: 'md-keywords-sel', placeholder: t('Viewer.AddKeyword') });
    const keywords = el('datalist', { id: 'md-keywords-sel' });
    keyword.addEventListener('focus', () => fillKeywords(keywords), { once: true });
    const dialog = el('dialog', { class: 'mat-dialog mat-dialog--sm', 'aria-labelledby': 'md-marks-t' },
      el('div', { class: 'mat-dialog__head' }, icon('star'), el('h2', { class: 'mat-dialog__title', id: 'md-marks-t', text: t('Grid.MarksTitle', ids.length) }),
        el('button', { type: 'button', class: 'mat-btn mat-btn--ghost mat-btn--icon mat-dialog__close', 'data-dialog-close': '', 'aria-label': t('Common.Close') }, icon('x'))),
      el('div', { class: 'mat-dialog__body md-marks-dialog' },
        row(t('Grid.Rating'), [0, 1, 2, 3, 4, 5].map(n => el('button', { type: 'button', class: 'mat-btn mat-btn--secondary mat-btn--sm', onclick: () => send({ rating: n }),
          text: n === 0 ? t('Grid.NoStars') : '★'.repeat(n) }))),
        row(t('Grid.Flag'), [['pick', 'check-circle', t('Grid.Picked')], ['reject', 'x-circle', t('Grid.Rejected')], ['none', 'minus', t('Grid.Unflagged')]].map(([flag, ico, text]) =>
          el('button', { type: 'button', class: 'mat-btn mat-btn--secondary mat-btn--sm', onclick: () => send({ flag }) }, icon(ico), el('span', { text })))),
        row(t('Grid.Label'), LABELS.map(label => el('button', { type: 'button', class: 'mat-btn mat-btn--secondary mat-btn--sm', onclick: () => send({ label }) },
          label === 'none' ? icon('minus') : el('span', { class: `md-label md-label--${label}` }), el('span', { text: label === 'none' ? t('Grid.NoLabel') : t('Grid.Label.' + label) })))),
        el('form', { class: 'md-newlist', dataset: { addKeyword: '1' } },
          el('div', { class: 'mat-field' }, el('label', { class: 'mat-label', for: 'md-sel-keyword', text: t('Viewer.Keywords') }), el('div', { class: 'mat-row' }, keyword, keywords,
            el('button', { type: 'submit', class: 'mat-btn mat-btn--secondary' }, icon('tag'), el('span', { text: t('Viewer.Add') })))))),
      el('div', { class: 'mat-dialog__foot' }, el('div', { class: 'mat-btn-row mat-btn-row--plain' },
        el('button', { type: 'button', class: 'mat-btn mat-btn--primary', 'data-dialog-close': '', text: t('Common.Close') }))));
    dialog.querySelector('[data-add-keyword]').addEventListener('submit', async e => {
      e.preventDefault();
      const value = keyword.value.trim();
      if (!value) { keyword.focus(); return; }
      await send({ keyword: value });
      keyword.value = '';
    });
    dialog.addEventListener('close', () => { resolve(); setTimeout(() => dialog.remove(), 0); });
    document.body.append(dialog);
    window.MatUi.refresh?.(dialog);
    window.MatUi.dialog.open(dialog);
  });
}

/** The keywords there are, as suggestions of a field (read once per page). */
let knownKeywords = null;
async function fillKeywords(datalist) {
  if (!knownKeywords) {
    try { knownKeywords = (await request('GET', '/live/keywords')).keywords; } catch { knownKeywords = []; }
  }
  datalist.replaceChildren(...knownKeywords.map(k => el('option', { value: k })));
}

// ---- the viewer -----------------------------------------------------------------------------------------------------------

class Viewer {
  constructor(grid) {
    this.grid = grid;
    this.id = null;
    this.detail = null;
    this.zoom = 1;
    this.pan = { x: 0, y: 0 };
    this.cache = new Map();
    this.slideshow = 0;
    this.build();
  }

  get isOpen() { return !this.node.hidden; }

  build() {
    const button = (name, label, ico, extra = {}) => el('button', { type: 'button', class: 'md-viewer__btn', 'aria-label': label, title: label, dataset: { v: name }, ...extra }, icon(ico));
    const share = !!this.grid.share;
    this.title = el('div', { class: 'md-viewer__title' }, el('strong', { 'data-v-title': '' }), el('small', { 'data-v-sub': '' }));
    this.favButton = button('favorite', t('Viewer.Favorite'), 'heart', { 'aria-pressed': 'false' });
    this.infoButton = button('info', t('Viewer.Info'), 'info', { 'aria-pressed': 'false' });
    this.moveButton = button('move', t('Grid.Move'), 'folder', { hidden: true });
    this.trashButton = button('trash', t('Grid.Trash'), 'trash');
    this.pixelButton = button('pixel', t('Viewer.OpenInPixel'), 'palette', { hidden: true });
    this.editedButton = button('edited', t('Viewer.DownloadEdited'), 'sliders', { hidden: true });
    this.videoEditButton = button('videoedit', t('Viewer.EditVideo'), 'edit', { hidden: true });
    this.improveButton = button('improve', t('Viewer.Improve'), 'wand', { hidden: true });
    this.liveButton = el('button', { type: 'button', class: 'md-viewer__live', dataset: { v: 'live' }, hidden: true }, icon('live'), el('span', { text: 'LIVE' }));
    this.stage = el('div', { class: 'md-viewer__stage' });
    this.info = el('aside', { class: 'md-viewer__info', 'aria-label': t('Viewer.Info'), hidden: true });
    this.prev = el('button', { type: 'button', class: 'md-viewer__nav md-viewer__nav--prev', 'aria-label': t('Viewer.Previous'), dataset: { v: 'prev' } }, icon('chevron-left'));
    this.next = el('button', { type: 'button', class: 'md-viewer__nav md-viewer__nav--next', 'aria-label': t('Viewer.Next'), dataset: { v: 'next' } }, icon('chevron-right'));
    this.node = el('div', { class: 'md-viewer', role: 'dialog', 'aria-modal': 'true', 'aria-label': t('Viewer.Label'), hidden: true, tabindex: '-1' },
      el('header', { class: 'md-viewer__bar' },
        button('close', t('Viewer.Close'), 'back'),
        this.title,
        el('div', { class: 'md-viewer__actions' },
          this.liveButton,
          button('slideshow', t('Viewer.Slideshow'), 'slideshow', { 'aria-pressed': 'false' }),
          this.zoomButton = button('zoom', t('Viewer.Zoom'), 'zoom-in'),
          // a visitor of a link marks nothing, puts nothing on a list and moves nothing; downloads only when the link allows them
          share ? null : this.favButton,
          share ? null : this.moveButton,
          share ? null : button('list', t('Grid.AddToList'), 'list-plus'),
          this.grid.canDownload ? button('download', t('Viewer.Download'), 'download') : null,
          share ? null : this.improveButton,
          share ? null : this.editedButton,
          share ? null : this.videoEditButton,
          share ? null : this.pixelButton,
          share ? null : this.trashButton,
          this.infoButton)),
      el('div', { class: 'md-viewer__body' }, this.stage, this.prev, this.next, this.info));
    // the info panel opens as it was left (on a wide screen)
    if (localStorage.getItem('md-viewer-info') === '1' && window.innerWidth > 900) {
      this.info.hidden = false;
      this.infoButton.setAttribute('aria-pressed', 'true');
    }

    document.body.append(this.node);
    this.node.addEventListener('click', e => {
      const b = e.target.closest('[data-v]');
      if (b) this.action(b.dataset.v);
    });
    this.node.addEventListener('keydown', e => this.key(e));
    this.swipe();
  }

  async show(id) {
    this.id = id;
    if (this.node.hidden) {
      this.returnFocus = document.activeElement;
      this.node.hidden = false;
      document.documentElement.classList.add('md-viewer-open');
      this.node.focus({ preventScroll: true });
    }
    this.resetZoom();
    const item = this.grid.item(id);
    this.paint(item);
    this.preload();
    try {
      const detail = await request('GET', `${base}/live/media/${id}`);
      if (this.id !== id) return;
      this.detail = detail;
      this.describe(detail);
      if (!item) this.paint(null, detail);
      else if (this.player && detail.type === 'video') this.player.start(detail.video, originalUrl(id));
    } catch (e) {
      if (e.status === 404) { toast(t('Viewer.Gone'), 'warning'); this.close(); }
    }
  }

  /** The picture of a photo, the player of a video. */
  paint(item, detail) {
    const id = this.id;
    const k = item?.k || detail?.hash;
    const isVideo = item ? !!item.v : detail?.type === 'video';
    this.closeEditor();
    this.player?.destroy();
    this.player = null;
    this.stage.replaceChildren();
    this.liveButton.hidden = !(item?.l || detail?.live);
    this.zoomButton.hidden = isVideo;
    if (isVideo) {
      // the poster at once; the way into the browser comes with the detail (video.js)
      this.player = new VideoPlayer({ poster: k ? `${base}/media/${id}/preview?v=${k}` : null, download: this.grid.canDownload ? originalUrl(id) + '?download=true' : null });
      this.stage.append(this.player.node);
      if (detail) this.player.start(detail.video, originalUrl(id));
      return;
    }
    const img = el('img', { class: 'md-viewer__img', alt: '', draggable: 'false', decoding: 'async' });
    if (item) {
      // the tile first (it is in the cache of the browser), the preview over it as soon as it is there
      img.src = thumbUrl(item);
      const full = this.cache.get(id) || this.load(item);
      full.then(src => { if (this.id === id && src) img.src = src; });
    } else if (k) {
      img.src = `${base}/media/${id}/preview?v=${k}`;
    }
    img.addEventListener('error', () => { if (this.id === id) this.stage.replaceChildren(el('div', { class: 'md-viewer__missing' }, icon('image'), el('p', { text: t('Viewer.NoPreview') }))); }, { once: true });
    this.stage.append(img);
  }

  load(item) {
    const promise = new Promise(resolve => {
      const image = new Image();
      image.decoding = 'async';
      image.onload = () => resolve(image.src);
      image.onerror = () => resolve(null);
      image.src = previewUrl(item);
    });
    this.cache.set(item.i, promise);
    if (this.cache.size > 24) this.cache.delete(this.cache.keys().next().value);
    return promise;
  }

  /** The next two and the previous photo are loaded ahead, so turning the page shows them at once. */
  async preload() {
    const id = this.id;
    const next = await this.grid.neighbour(id, 1);
    const prev = await this.grid.neighbour(id, -1);
    if (this.id !== id) return;
    this.prev.hidden = !prev;
    this.next.hidden = !next;
    for (const item of [next, prev]) if (item && !item.v && !this.cache.has(item.i)) this.load(item);
    if (next) {
      const after = await this.grid.neighbour(next.i, 1);
      if (after && !after.v && !this.cache.has(after.i)) this.load(after);
    }
  }

  grew() {
    if (this.isOpen) this.preload();
  }

  describe(d) {
    this.node.querySelector('[data-v-title]').textContent = d.title;
    this.node.querySelector('[data-v-sub]').textContent = d.name;
    this.favButton.setAttribute('aria-pressed', d.favorite ? 'true' : 'false');
    this.favButton.classList.toggle('is-on', d.favorite);
    this.trashButton.hidden = this.moveButton.hidden = !d.canEdit;
    this.pixelButton.hidden = !d.pixel;
    // a video: its edits are made in the edit mode, its downloads are in the menu of the download
    this.editedButton.hidden = !d.developed || d.type === 'video';
    this.videoEditButton.hidden = !d.video?.canEdit;
    this.improveButton.hidden = !d.canDevelop;
    // the edit mode keeps the place of the info until it closes
    if (this.editor) return;
    this.info.replaceChildren(...[
      el('h2', { class: 'md-viewer__info-title', text: t('Viewer.Info') }),
      this.marksSection(d),
      this.peopleSection(d),
      el('ul', { class: 'md-facts' }, d.rows.map(r => el('li', { class: 'md-fact' },
        icon(r.icon),
        el('div', { class: 'md-fact__body' },
          r.href ? el('a', { href: r.href, class: 'md-fact__value', text: r.value }) : el('span', { class: 'md-fact__value', text: r.value }),
          el('small', { class: 'md-fact__label', text: r.secondary || r.label }))))),
      d.lists.length ? el('div', { class: 'md-viewer__lists' }, el('h3', { text: t('Lists.Title') }),
        el('div', { class: 'mat-chips' }, d.lists.map(l => el('a', { class: 'mat-chip', href: `/Lists/View/${l.id}` }, el('span', { class: 'mat-chip__text', text: l.name }))))) : null].filter(Boolean));
  }

  /**
   * The marks of the photo (the XMP sidecar beside the file, the same as ThixPhoto and Lightroom read): stars, pick or reject, a colour, keywords, title and caption.
   * An Editor of the storage sets them here (and with the keys 0–5, P, X, U, 6–9); everybody else sees them.
   */
  marksSection(d) {
    const m = d.marks;
    if (!m) return null;
    const edit = d.canEdit;
    const any = m.rating || m.flag !== 'none' || m.label !== 'none' || m.keywords.length || m.title || m.caption;
    if (!edit && !any) return null;
    const stars = el('div', { class: 'md-marks__stars', role: 'group', 'aria-label': t('Grid.Rating') }, [1, 2, 3, 4, 5].map(n =>
      el('button', { type: 'button', class: 'md-star' + (n <= m.rating ? ' is-on' : ''), disabled: !edit, 'aria-label': t('Grid.Stars', n), 'aria-pressed': n === m.rating ? 'true' : 'false',
        onclick: () => this.setMarks({ rating: m.rating === n ? 0 : n }) }, icon('star'))));
    const flag = (name, ico, label) => el('button', { type: 'button', class: 'md-flag md-flag--' + name + (m.flag === name ? ' is-on' : ''), disabled: !edit, 'aria-label': label, title: label,
      'aria-pressed': m.flag === name ? 'true' : 'false', onclick: () => this.setMarks({ flag: m.flag === name ? 'none' : name }) }, icon(ico));
    const flags = el('div', { class: 'md-marks__flags', role: 'group', 'aria-label': t('Grid.Flag') }, flag('pick', 'check-circle', t('Grid.Picked')), flag('reject', 'x-circle', t('Grid.Rejected')));
    const labels = el('div', { class: 'md-marks__labels', role: 'group', 'aria-label': t('Grid.Label') }, LABELS.slice(1).map(name =>
      el('button', { type: 'button', class: `md-label md-label--${name}` + (m.label === name ? ' is-on' : ''), disabled: !edit, 'aria-label': t('Grid.Label.' + name), title: t('Grid.Label.' + name),
        'aria-pressed': m.label === name ? 'true' : 'false', onclick: () => this.setMarks({ label: m.label === name ? 'none' : name }) })));
    const chips = el('div', { class: 'mat-chips md-marks__keywords' }, m.keywords.map(k => el('span', { class: 'mat-chip' },
      el('span', { class: 'mat-chip__text', text: k.split('|').join(' › ') }),
      edit ? el('button', { type: 'button', class: 'mat-chip__x', 'aria-label': t('Viewer.RemoveKeyword', k), onclick: () => this.setMarks({ keywords: m.keywords.filter(x => x !== k) }) }, icon('x')) : null)));
    let add = null;
    if (edit) {
      const input = el('input', { class: 'mat-input mat-input--sm', id: 'md-keyword', name: 'keyword', autocomplete: 'off', maxlength: '200', list: 'md-keywords', placeholder: t('Viewer.AddKeyword'), 'aria-label': t('Viewer.AddKeyword') });
      const list = el('datalist', { id: 'md-keywords' });
      input.addEventListener('focus', () => fillKeywords(list), { once: true });
      add = el('form', { class: 'md-marks__add' }, input, list, el('button', { type: 'submit', class: 'mat-btn mat-btn--ghost mat-btn--icon mat-btn--sm', 'aria-label': t('Viewer.Add') }, icon('plus')));
      add.addEventListener('submit', e => {
        e.preventDefault();
        const value = input.value.trim();
        if (value && !m.keywords.includes(value)) this.setMarks({ keywords: [...m.keywords, value] });
      });
    }
    const text = (name, label, value, multi) => {
      if (!edit) return value ? el('p', { class: 'md-marks__text' + (multi ? '' : ' md-marks__title'), text: value }) : null;
      const field = el(multi ? 'textarea' : 'input', { class: multi ? 'mat-textarea md-marks__caption' : 'mat-input mat-input--sm', name, rows: multi ? '2' : null, maxlength: multi ? '4000' : '500',
        placeholder: label, 'aria-label': label });
      field.value = value;
      field.addEventListener('change', () => this.setMarks({ [name]: field.value }));
      return field;
    };
    return el('div', { class: 'md-marks' },
      el('div', { class: 'md-marks__row' }, stars, flags),
      labels,
      text('title', t('Viewer.Title'), m.title, false),
      text('caption', t('Viewer.Caption'), m.caption, true),
      m.keywords.length || edit ? el('div', { class: 'md-marks__kw' }, chips, add) : null);
  }

  /** Saves a change of the marks of the photo shown (the sidecar is written by the server) and shows it on its tile. */
  async setMarks(change) {
    const id = this.id;
    const current = this.detail?.marks;
    if (!current || !this.detail.canEdit) return;
    // the panel is drawn again: the field that had the focus is gone (the keys of the viewer must go on working)
    const field = this.info.contains(document.activeElement) ? document.activeElement.getAttribute('name') : null;
    try {
      const data = await request('POST', `/live/media/${id}/marks`, { ...current, ...change });
      if (this.id !== id) return;
      this.detail.marks = data.marks;
      this.describe(this.detail);
      const again = field === 'keyword' ? this.info.querySelector('input[name="keyword"]') : null;
      if (again) again.focus();
      else if (!this.node.contains(document.activeElement)) this.node.focus({ preventScroll: true });
      if (change.keywords) knownKeywords = null;
      const marks = { rating: data.marks.rating, flag: data.marks.flag, label: data.marks.label };
      if (this.grid.item(id) && !this.grid.keeps(Math.max(0, FLAGS.indexOf(data.marks.flag)))) {
        // rejected in a grid of memories (or taken back in the view Abgelehnt): it leaves the grid, the viewer goes on with the next photo
        const next = (await this.grid.neighbour(id, 1)) || (await this.grid.neighbour(id, -1));
        this.grid.setMarks([id], marks);
        toast(data.marks.flag === 'reject' ? t('Grid.RejectedGone') : t('Grid.UnrejectedGone'), 'success');
        this.leave(next);
        return;
      }
      this.grid.setMarks([id], marks);
    } catch (e) {
      toast(e.body?.error || t('Grid.Failed'), 'danger');
    }
  }

  /**
   * The faces on the photo (when the recognition is on): a person links to all their photos; the pencil says who it is – a name another person has puts the face
   * there, a new name makes a person, "nobody" hides the face (someone in the background).
   */
  peopleSection(d) {
    if (!d.people?.length) return null;
    const form = el('form', { class: 'md-viewer__name', hidden: true });
    const list = el('div', { class: 'md-viewer__people-list' }, d.people.map(p => {
      const face = el('img', { src: `/faces/${p.face}/thumb`, alt: '', loading: 'lazy' });
      const label = el('span', { text: p.name });
      const main = p.id
        ? el('a', { class: 'md-viewer__person-main', href: `/People/View/${p.id}` }, face, label)
        : el('span', { class: 'md-viewer__person-main' }, face, label);
      const edit = el('button', { type: 'button', class: 'md-viewer__person-edit', 'aria-label': t('Viewer.WhoIsThis'), title: t('Viewer.WhoIsThis') }, icon('edit'));
      edit.addEventListener('click', () => this.nameFace(form, p));
      return el('div', { class: 'md-viewer__person' + (p.named ? '' : ' is-unnamed') + (p.id ? '' : ' is-unknown') }, main, edit);
    }));
    return el('div', { class: 'md-viewer__people' }, el('h3', { text: t('Viewer.People') }), list, form);
  }

  /** The little form under the faces: the name (the names there are suggested), save, "nobody", cancel. */
  async nameFace(form, p) {
    const id = this.id;
    if (!this.names) {
      try { this.names = (await request('GET', '/live/people/names')).names; } catch { this.names = []; }
    }
    const input = el('input', { class: 'mat-input', id: 'md-face-name', name: 'name', autocomplete: 'off', maxlength: '200', list: 'md-face-names', value: p.current || '', placeholder: t('Viewer.NamePlaceholder') });
    const cancel = el('button', { type: 'button', class: 'mat-btn mat-btn--ghost mat-btn--sm', text: t('Common.Cancel') });
    const nobody = el('button', { type: 'button', class: 'mat-btn mat-btn--ghost mat-btn--sm', title: t('Viewer.NobodyHint') }, icon('eye-off'), el('span', { text: t('Viewer.Nobody') }));
    form.replaceChildren(
      el('img', { class: 'md-viewer__name-face', src: `/faces/${p.face}/thumb`, alt: '' }),
      el('div', { class: 'mat-field' },
        el('label', { class: 'mat-label', for: 'md-face-name', text: t('Viewer.WhoIsThis') }),
        input,
        el('datalist', { id: 'md-face-names' }, this.names.map(n => el('option', { value: n }))),
        el('span', { class: 'mat-hint', text: t('Viewer.NameHint') })),
      el('div', { class: 'mat-btn-row mat-btn-row--plain' },
        el('button', { type: 'submit', class: 'mat-btn mat-btn--primary mat-btn--sm' }, icon('check'), el('span', { text: t('Viewer.SaveName') })), nobody, cancel));
    form.hidden = false;
    input.focus();
    input.select();
    const refresh = async message => {
      toast(message, 'success');
      this.names = null;
      if (this.id !== id) return;
      try { this.detail = await request('GET', `${base}/live/media/${id}`); this.describe(this.detail); } catch { /* the next photo shows it */ }
    };
    cancel.onclick = () => { form.hidden = true; form.replaceChildren(); };
    nobody.onclick = async () => {
      try { await refresh((await request('POST', `/live/faces/${p.face}/ignore`, {})).message); } catch (e) { toast(e.body?.error || t('Grid.Failed'), 'danger'); }
    };
    form.onsubmit = async e => {
      e.preventDefault();
      if (!input.value.trim()) { input.focus(); return; }
      try { await refresh((await request('POST', `/live/faces/${p.face}/name`, { name: input.value })).message); } catch (err) { toast(err.body?.error || t('Grid.Failed'), 'danger'); }
    };
  }

  async action(name) {
    const id = this.id;
    switch (name) {
      case 'close': this.close(); break;
      case 'prev': this.go(-1); break;
      case 'next': this.go(1); break;
      case 'info': {
        const open = this.info.hidden;
        this.info.hidden = !open;
        this.infoButton.setAttribute('aria-pressed', open ? 'true' : 'false');
        localStorage.setItem('md-viewer-info', open ? '1' : '0');
        break;
      }
      case 'favorite': {
        const on = !(this.detail?.favorite);
        try {
          await request('POST', '/live/media/favorite', { ids: [id], on });
          if (this.detail) this.detail.favorite = on;
          this.favButton.setAttribute('aria-pressed', on ? 'true' : 'false');
          this.favButton.classList.toggle('is-on', on);
          this.grid.setFavorite([id], on);
        } catch { toast(t('Grid.Failed'), 'danger'); }
        break;
      }
      case 'list': await addToList([id]); this.show(id); break;
      case 'pixel': {
        // the tab opens with the click (a browser blocks one that opens later), the server says where it goes
        const tab = window.open('', '_blank');
        if (tab) tab.opener = null;
        try {
          const { url } = await request('POST', `/live/media/${id}/edit`);
          if (tab) tab.location.replace(url); else window.location.assign(url);
        } catch (e) {
          tab?.close();
          toast(e.body?.error || t('Grid.Failed'), 'danger');
        }
        break;
      }
      case 'edited': {
        // the photo with its development, in full size (made by the server; the original stays as it is)
        const a = el('a', { href: `/media/${id}/developed`, download: '' });
        document.body.append(a);
        a.click();
        a.remove();
        break;
      }
      case 'download': {
        // a video edited, or one no browser plays as it is: the original or the MP4 MatPhoto makes
        const video = this.detail?.video;
        // a link of a trimmed or muted video gives only its edited MP4 (its whole file is not the visitor's)
        if (this.grid.share && video?.linkRenders) {
          if (video.developed) downloadRendered(video.developed, this.stage);
          else toast(t('Viewer.RenderFailed'), 'danger');
          break;
        }
        if (video?.developed && (video.edited || video.convertible)) { this.downloadMenu(video); break; }
        this.downloadOriginal();
        break;
      }
      case 'videoedit': this.openEditor(); break;
      case 'improve': this.improve(); break;
      case 'trash': {
        const ok = await window.MatUi.confirm(t('Grid.TrashAsk.One'), { danger: true, ok: t('Grid.Trash'), title: t('Grid.Trash') });
        if (!ok || !(await moveToTrash([id], () => this.grid.reload())).moved) return;
        const next = (await this.grid.neighbour(id, 1)) || (await this.grid.neighbour(id, -1));
        this.grid.remove([id]);
        this.leave(next);
        break;
      }
      case 'move': {
        if (!this.detail?.canEdit) return;
        // read before the photo leaves the grid of its album
        const next = (await this.grid.neighbour(id, 1)) || (await this.grid.neighbour(id, -1));
        const done = await this.grid.move([id]);
        if (!done || this.id !== id) return;
        if (this.grid.item(id)) this.show(id); else this.leave(next);
        break;
      }
      case 'zoom': this.toggleZoom(); break;
      case 'live': this.playLive(); break;
      case 'slideshow': this.toggleSlideshow(); break;
    }
  }

  /** The photo shown left the grid: on to <next>, or the viewer closes. */
  leave(next) {
    if (next) { history.replaceState({ viewer: next.i }, '', `#m${next.i}`); this.show(next.i); } else this.close();
  }

  async go(direction) {
    const item = await this.grid.neighbour(this.id, direction);
    if (!item) return;
    history.replaceState({ viewer: item.i }, '', `#m${item.i}`);
    this.show(item.i);
  }

  downloadOriginal() {
    const a = el('a', { href: originalUrl(this.id) + '?download=true', download: this.detail?.name || '' });
    document.body.append(a);
    a.click();
    a.remove();
  }

  /** The menu of the download of a video: the original, or the MP4 MatPhoto makes (edited: "Bearbeitet (MP4)", else "Als MP4"). */
  downloadMenu(video) {
    this.node.querySelector('.md-menu')?.remove();
    const anchor = this.node.querySelector('[data-v="download"]');
    const close = () => { menu.remove(); document.removeEventListener('pointerdown', outside, true); };
    const outside = e => { if (!menu.contains(e.target)) close(); };
    const item = (text, ico, run) => el('button', { type: 'button', role: 'menuitem', class: 'md-menu__item', onclick: () => { close(); run(); } }, icon(ico), el('span', { text }));
    const menu = el('div', { class: 'md-menu', role: 'menu' },
      item(t('Viewer.DownloadOriginal'), 'download', () => this.downloadOriginal()),
      item(video.edited ? t('Viewer.DownloadEditedVideo') : t('Viewer.DownloadMp4'), 'video', () => downloadRendered(video.developed, this.stage)));
    menu.addEventListener('keydown', e => { if (e.key === 'Escape') { e.stopPropagation(); close(); anchor?.focus(); } });
    const box = anchor.getBoundingClientRect();
    menu.style.top = `${box.bottom + 4}px`;
    menu.style.right = `${Math.max(8, window.innerWidth - box.right)}px`;
    this.node.append(menu);
    document.addEventListener('pointerdown', outside, true);
    menu.querySelector('button').focus();
  }

  /** The edit mode of a video (an Editor): in the place of the info (a sheet on a phone). */
  openEditor() {
    const video = this.detail?.video;
    if (!video?.canEdit || !this.player || this.editor) return;
    const id = this.id;
    this.infoWasHidden = this.info.hidden;
    const editor = new VideoEditor({
      player: this.player, video, id,
      // only its own edit mode: a save that answers late never closes the edit mode of another video
      onClose: () => { if (this.editor === editor) this.closeEditor(); },
      onSaved: detail => {
        const v = detail.video;
        const turned = (v.edit.rotation || 0) % 2 === 1;
        this.grid.setItem?.(id, { k: detail.hash, w: turned ? detail.height : detail.width, h: turned ? detail.width : detail.height, v: Math.max(1, v.trimmedMs || 1) });
        if (this.id !== id) return;
        this.detail = detail;
        this.describe(detail);
        this.player.setEdit(v.edit, v.durationMs);
        toast(t('Viewer.VideoSaved'), 'success');
      },
    });
    this.editor = editor;
    this.info.replaceChildren(editor.node);
    this.info.hidden = false;
    this.node.classList.add('is-editing');
    this.editor.node.querySelector('.md-vedit__handle')?.focus();
  }

  /** "Verbessern" (an Editor): the sliders in the place of the info (under the photo on a phone), the photo with the looks below it on the stage. */
  async improve() {
    if (!this.detail?.canDevelop || this.editor || this.opening) return;
    const id = this.id;
    this.opening = true;
    let state;
    try {
      state = await request('GET', `/live/media/${id}/develop`);
    } catch (e) {
      toast(e.body?.error || t('Grid.Failed'), 'danger');
      return;
    } finally {
      this.opening = false;
    }
    if (this.id !== id || !this.isOpen || this.editor) return;
    this.stopSlideshow();
    this.resetZoom();
    this.infoWasHidden = this.info.hidden;
    const shown = this.stage.querySelector('img')?.src || '';
    // only its own page: a save that answers late never touches the photo shown then
    const leave = () => { if (this.editor !== editor) return false; this.closeEditor(); this.paint(this.grid.item(id), this.detail); return true; };
    const editor = new PhotoEditor({
      id, state, picture: shown,
      onClose: leave,
      onSaved: (detail, picture) => {
        this.cache.delete(id);
        this.grid.setItem?.(id, { k: detail.hash });
        if (this.editor === editor) this.detail = detail;
        if (!leave()) return;
        // the last draft until the picture of the new development is there (the server makes it from the original)
        const img = this.stage.querySelector('.md-viewer__img');
        if (img) {
          img.src = picture;
          this.cache.get(id)?.then(() => URL.revokeObjectURL(picture));
        }
        toast(t('Viewer.PhotoSaved'), 'success');
      },
    });
    this.editor = editor;
    this.info.replaceChildren(editor.node);
    this.info.setAttribute('aria-label', t('Viewer.Improve'));
    this.info.hidden = false;
    this.stage.replaceChildren(editor.view);
    this.node.classList.add('is-editing', 'is-improving');
    this.node.classList.remove('is-bare');
    this.node.focus({ preventScroll: true });
  }

  closeEditor() {
    if (!this.editor) return;
    this.editor.destroy();
    this.editor = null;
    this.node.classList.remove('is-editing', 'is-improving');
    this.info.setAttribute('aria-label', t('Viewer.Info'));
    this.info.hidden = this.infoWasHidden;
    if (this.detail) this.describe(this.detail);
    this.node.focus({ preventScroll: true });
  }

  /** Whether the viewer may leave what it shows: no edit mode with changes, or the person drops them ("Änderungen verwerfen?"). */
  async mayLeave() {
    return !this.editor || await this.editor.mayLeave();
  }

  async close(fromHistory) {
    if (this.node.hidden) return;
    if (!(await this.mayLeave())) {
      // the back button took the address of the viewer: it gets it again
      if (fromHistory) history.pushState({ viewer: this.id }, '', `#m${this.id}`);
      return;
    }
    if (this.node.hidden) return;
    this.stopSlideshow();
    this.closeEditor();
    this.node.hidden = true;
    this.player?.destroy();
    this.player = null;
    this.stage.replaceChildren();
    document.documentElement.classList.remove('md-viewer-open');
    if (!fromHistory && location.hash.startsWith('#m')) history.back();
    this.grid.reveal(this.id);
  }

  key(e) {
    if (e.target.closest('input, textarea, select')) return;
    if (this.editor?.key(e)) { e.preventDefault(); return; }
    if (this.player?.key(e)) { e.preventDefault(); return; }
    if (e.key === 'Escape') { e.preventDefault(); if (this.zoom > 1) this.resetZoom(); else this.close(); }
    else if (e.key === 'ArrowRight') { e.preventDefault(); this.go(1); }
    else if (e.key === 'ArrowLeft') { e.preventDefault(); this.go(-1); }
    else if (e.key === 'i') this.action('info');
    else if (/^e$/i.test(e.key) && !e.ctrlKey && !e.metaKey && !e.altKey) this.improve();
    else if (e.key === 'f' && !this.grid.share) this.action('favorite');
    else if (/^m$/i.test(e.key) && !e.ctrlKey && !e.metaKey && !e.altKey) { if (!this.grid.share) { e.preventDefault(); this.action('move'); } }
    else if (this.detail?.canEdit && this.detail.marks && !e.ctrlKey && !e.metaKey && !e.altKey && this.markKey(e.key)) e.preventDefault();
    else if (e.key === 'z') this.toggleZoom();
    else if (e.key === ' ' && !this.stage.querySelector('video')) { e.preventDefault(); this.toggleSlideshow(); }
  }

  /** The keys of Lightroom: 0–5 stars, P pick (again: off), X reject, U neither, 6–9 red, yellow, green, blue (again: off). True when the key was one of them. */
  markKey(key) {
    const m = this.detail.marks;
    if (/^[0-5]$/.test(key)) this.setMarks({ rating: Number(key) });
    else if (key === 'p' || key === 'P') this.setMarks({ flag: m.flag === 'pick' ? 'none' : 'pick' });
    else if (key === 'x' || key === 'X') { if (m.flag !== 'reject') this.setMarks({ flag: 'reject' }); }
    else if (key === 'u' || key === 'U') this.setMarks({ flag: 'none' });
    else if (/^[6-9]$/.test(key)) {
      const label = LABELS[Number(key) - 5];
      this.setMarks({ label: m.label === label ? 'none' : label });
    } else return false;
    return true;
  }

  swipe() {
    let start = null;
    this.stage.addEventListener('pointerdown', e => {
      if (e.target.closest('video, .md-player, .md-tone__view')) return;
      start = { x: e.clientX, y: e.clientY, pan: { ...this.pan }, at: Date.now() };
      this.stage.setPointerCapture(e.pointerId);
    });
    this.stage.addEventListener('pointermove', e => {
      if (!start) return;
      const dx = e.clientX - start.x, dy = e.clientY - start.y;
      const img = this.stage.querySelector('img');
      if (this.zoom > 1 && img) {
        this.pan = { x: start.pan.x + dx, y: start.pan.y + dy };
        img.style.transform = `translate(${this.pan.x}px, ${this.pan.y}px) scale(${this.zoom})`;
      } else if (img && Math.abs(dx) > Math.abs(dy)) {
        img.style.transform = `translateX(${dx}px)`;
      } else if (img && dy > 0) {
        img.style.transform = `translateY(${dy}px) scale(${Math.max(0.8, 1 - dy / 1200)})`;
        this.node.style.setProperty('--md-viewer-dim', String(Math.max(0.3, 1 - dy / 400)));
      }
    });
    const end = e => {
      if (!start) return;
      const dx = e.clientX - start.x, dy = e.clientY - start.y;
      const quick = Date.now() - start.at < 300;
      start = null;
      const img = this.stage.querySelector('img');
      this.node.style.removeProperty('--md-viewer-dim');
      if (this.zoom > 1) return;
      if (img) img.style.transform = '';
      if (Math.abs(dx) > 60 && Math.abs(dx) > Math.abs(dy)) this.go(dx < 0 ? 1 : -1);
      else if (dy > 120) this.close();
      else if (quick && Math.abs(dx) < 6 && Math.abs(dy) < 6 && e.pointerType === 'touch') this.node.classList.toggle('is-bare');
    };
    this.stage.addEventListener('pointerup', end);
    this.stage.addEventListener('pointercancel', end);
    this.stage.addEventListener('dblclick', () => this.toggleZoom());
    this.stage.addEventListener('wheel', e => {
      if (!e.ctrlKey) return;
      e.preventDefault();
      if (e.deltaY < 0 && this.zoom === 1) this.toggleZoom();
      else if (e.deltaY > 0 && this.zoom > 1) this.resetZoom();
    }, { passive: false });
  }

  async toggleZoom() {
    const img = this.stage.querySelector('img');
    if (!img || this.player || this.editor) return;
    if (this.zoom > 1) { this.resetZoom(); return; }
    // the original where the browser can show it (full resolution), else the preview made larger
    if (this.detail?.browserCanShow && this.detail.type === 'photo' && this.detail.canDownload) img.src = originalUrl(this.id);
    this.zoom = 2.5;
    img.classList.add('is-zoomed');
    img.style.transform = `scale(${this.zoom})`;
  }

  resetZoom() {
    this.zoom = 1;
    this.pan = { x: 0, y: 0 };
    const img = this.stage.querySelector('img');
    if (img) { img.style.transform = ''; img.classList.remove('is-zoomed'); }
  }

  playLive() {
    const live = this.detail?.live;
    if (!live) return;
    const video = el('video', { class: 'md-viewer__video md-viewer__video--live', autoplay: true, muted: true, playsinline: true, src: originalUrl(live) });
    video.muted = true;
    video.addEventListener('ended', () => video.remove());
    video.addEventListener('error', () => video.remove());
    this.stage.append(video);
  }

  toggleSlideshow() {
    if (this.slideshow) { this.stopSlideshow(); return; }
    const button = this.node.querySelector('[data-v="slideshow"]');
    button.setAttribute('aria-pressed', 'true');
    this.slideshow = setInterval(async () => {
      if (this.player?.playing) return; // a video plays to its end first
      const next = await this.grid.neighbour(this.id, 1);
      if (!next) { this.stopSlideshow(); return; }
      history.replaceState({ viewer: next.i }, '', `#m${next.i}`);
      this.show(next.i);
    }, 4000);
  }

  stopSlideshow() {
    clearInterval(this.slideshow);
    this.slideshow = 0;
    this.node.querySelector('[data-v="slideshow"]')?.setAttribute('aria-pressed', 'false');
  }
}

// the size of the tiles (the buttons of the header bar), kept in the browser
document.addEventListener('click', e => {
  const b = e.target.closest('[data-grid-zoom]');
  if (!b) return;
  const order = ['s', 'm', 'l'];
  const current = localStorage.getItem(sizeKey) || 'm';
  const next = order[Math.min(2, Math.max(0, order.indexOf(current) + (b.dataset.gridZoom === 'in' ? 1 : -1)))];
  localStorage.setItem(sizeKey, next);
  document.dispatchEvent(new CustomEvent('md:grid-size', { detail: next }));
});

// the view Abgelehnt: "Alle in den Papierkorb" – asks first, then the recorded trash (restorable), then the page again
document.querySelector('[data-rejected-trash]')?.addEventListener('click', async e => {
  const button = e.currentTarget;
  const count = Number(button.dataset.count) || 0;
  const ok = await window.MatUi.confirm(t('Rejected.TrashAllConfirm', count), { danger: true, ok: t('Rejected.TrashAll'), title: t('Rejected.TrashAll') });
  if (!ok) return;
  button.disabled = true;
  try {
    const data = await request('POST', '/live/rejected/trash');
    toast(data.message, data.refused || data.errors?.length ? 'warning' : 'success');
    if (data.errors?.length) await window.MatUi.alert(data.errors.join('\n'), { title: t('Grid.TrashErrors') });
    location.reload();
  } catch (err) {
    button.disabled = false;
    toast(err.body?.error || (err.status === 0 ? t('Grid.Offline') : t('Grid.Failed')), 'danger');
  }
});

for (const root of document.querySelectorAll('[data-photo-grid]')) new PhotoGrid(root);
