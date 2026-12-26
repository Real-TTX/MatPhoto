/* MatPhoto – "Verbessern": the few sliders most photos need and a row of looks under the photo (an Editor, in the viewer).
   What it sets is the development of the photo (its XMP sidecar) – the same values MatPhoto Desktop has in "Verbessern" and "Bearbeiten"; a look is only a set of them.
   The pictures while somebody tries are drafts of the server (/media/{id}/draft?s=…): one at a time, always the newest values, stored nowhere. "Fertig" saves the
   values that changed; every other one – also the crop and the turn – stays as it is. */
import { t, el, icon, lang, request, toast } from './util.js';

/** The sliders in the order of MatPhoto Desktop's page: the field of the development, its name, its range; `line`: a line above it. */
const SLIDERS = [
  { field: 'enhance', name: 'Viewer.Tone.Enhance', min: 0, max: 100, step: 1 },
  { field: 'sky', name: 'Viewer.Tone.Sky', min: 0, max: 100, step: 1, line: true },
  { field: 'goldenHour', name: 'Viewer.Tone.GoldenHour', min: 0, max: 100, step: 1 },
  { field: 'dehaze', name: 'Viewer.Tone.Dehaze', min: -100, max: 100, step: 1 },
  { field: 'foliage', name: 'Viewer.Tone.Foliage', min: 0, max: 100, step: 1 },
  { field: 'exposure', name: 'Viewer.Tone.Exposure', min: -5, max: 5, step: 0.05, line: true },
  { field: 'vignette', name: 'Viewer.Tone.Vignette', min: -100, max: 100, step: 1 },
];
/** The turn and the crop: no look and no "Zurücksetzen" touches them. */
const GEOMETRY = ['rotation', 'flipHorizontal', 'angle', 'cropLeft', 'cropTop', 'cropRight', 'cropBottom'];
const TILE_EDGE = 240;
const DRAG_EDGE = 800;

/** Lightroom writes a colour noise reduction of 25 beside every RAW: up to there it draws nothing and is no tone. */
const isIdle = (field, value) => !value || (field === 'colorNoiseReduction' && value <= 25);

/** The tone of a development without its turn and crop: every value that does something. */
export function toneOf(develop) {
  const tone = {};
  for (const [field, value] of Object.entries(develop)) if (!GEOMETRY.includes(field) && !isIdle(field, value)) tone[field] = value;
  return tone;
}

const sameTone = (a, b) => { const x = toneOf(a), y = toneOf(b); return Object.keys(x).length === Object.keys(y).length && Object.keys(x).every(f => x[f] === y[f]); };

export class PhotoEditor {
  /** <state>: { develop, looks } of the server; `picture`: what the viewer shows now, until the first draft is there. */
  constructor({ id, state, picture, onSaved, onClose }) {
    this.id = id;
    this.original = state.develop;
    this.draft = { ...state.develop };
    this.looks = [{ key: 'original', name: t('Viewer.Look.Original'), develop: {} }, ...state.looks];
    this.onSaved = onSaved;
    this.onClose = onClose;
    this.urls = new Set();
    this.gone = new AbortController();
    this.node = this.buildPanel();
    this.view = this.buildView(picture);
    this.show();
    this.start();
  }

  get dirty() { return this.changed().length > 0; }

  changed() { return Object.keys(this.draft).filter(f => this.draft[f] !== this.original[f]); }

  destroy() {
    this.gone.abort();
    this.size?.disconnect();
    clearTimeout(this.settle);
    for (const url of this.urls) URL.revokeObjectURL(url);
    this.urls.clear();
  }

  /** Whether unsaved changes may go: none, or the person says so. */
  async mayLeave() {
    return !this.dirty || await window.MatUi.confirm(t('Viewer.DiscardChanges'), { danger: true, ok: t('Viewer.Discard') });
  }

  // ---- the page ----

  buildPanel() {
    this.rows = SLIDERS.map(s => {
      const id = `md-tone-${s.field}`;
      const value = el('output', { class: 'md-tone__value', for: id });
      const input = el('input', { type: 'range', class: 'mat-range', id, min: s.min, max: s.max, step: s.step });
      const label = el('label', { for: id, text: t(s.name), title: t('Viewer.Tone.ResetOne') });
      input.addEventListener('input', () => this.set({ [s.field]: Number(input.value) }, true));
      input.addEventListener('change', () => this.finish());
      label.addEventListener('dblclick', e => { e.preventDefault(); this.set({ [s.field]: 0 }); });
      return { ...s, input, value, node: el('div', { class: 'md-tone__row' + (s.line ? ' md-tone__row--line' : '') }, el('div', { class: 'md-tone__name' }, label, value), input) };
    });
    const button = (label, ico, onclick, extra = {}) => el('button', { type: 'button', class: 'mat-btn mat-btn--secondary mat-btn--sm', onclick, ...extra }, icon(ico), el('span', { text: label }));
    this.compareButton = button(t('Viewer.Compare'), 'compare', () => this.compare(), { 'aria-pressed': 'false', title: t('Viewer.CompareKey') });
    this.resetButton = button(t('Viewer.ResetTone'), 'restore', () => this.look(this.looks[0]));
    this.doneButton = el('button', { type: 'button', class: 'mat-btn mat-btn--primary mat-btn--sm', text: t('Viewer.Done'), onclick: () => this.save() });
    const node = el('div', { class: 'md-tone' },
      el('div', { class: 'md-tone__head' },
        el('h2', { text: t('Viewer.Improve') }),
        el('button', { type: 'button', class: 'mat-btn mat-btn--ghost mat-btn--sm', text: t('Common.Cancel'), onclick: () => this.cancel() }),
        this.doneButton),
      el('div', { class: 'md-tone__rows' }, this.rows.map(r => r.node)),
      el('div', { class: 'md-tone__foot' }, this.resetButton, this.compareButton));
    // the keys of the page while a slider has the focus (the viewer leaves the keys of a field alone)
    node.addEventListener('keydown', e => {
      if (e.target.matches('input') && !/^Arrow|^Page|^Home$|^End$/.test(e.key) && this.key(e)) { e.preventDefault(); e.stopPropagation(); }
    });
    return node;
  }

  buildView(picture) {
    this.after = el('img', { class: 'md-tone__img', alt: '', draggable: 'false', src: picture });
    this.before = el('img', { class: 'md-tone__img md-tone__img--before', alt: '', draggable: 'false', hidden: true });
    this.line = el('div', { class: 'md-tone__line', role: 'slider', tabindex: '0', 'aria-label': t('Viewer.Compare'), 'aria-valuemin': '0', 'aria-valuemax': '100', hidden: true }, el('span', {}, icon('flip')));
    this.labels = [el('span', { class: 'md-tone__badge md-tone__badge--before', text: t('Viewer.Before'), hidden: true }), el('span', { class: 'md-tone__badge md-tone__badge--after', text: t('Viewer.After'), hidden: true })];
    this.photo = el('div', { class: 'md-tone__photo' }, this.after, this.before, ...this.labels, this.line);
    this.tiles = this.looks.map(look => {
      const img = el('img', { alt: '', draggable: 'false', decoding: 'async' });
      return { look, img, node: el('button', { type: 'button', class: 'md-look', 'aria-pressed': 'false', dataset: { look: look.key }, onclick: () => this.look(look) }, el('span', { class: 'md-look__picture' }, img), el('span', { class: 'md-look__name', text: look.name })) };
    });
    this.split = 0.5;
    this.drag();
    this.after.addEventListener('load', () => this.place());
    this.size = new ResizeObserver(() => this.place());
    this.size.observe(this.photo);
    return el('div', { class: 'md-tone__view' }, this.photo, el('div', { class: 'md-looks', role: 'group', 'aria-label': t('Viewer.Looks') }, this.tiles.map(x => x.node)));
  }

  /** The sliders, the look and the buttons as the draft says. */
  show() {
    for (const r of this.rows) {
      const value = this.draft[r.field] || 0;
      if (Number(r.input.value) !== value) r.input.value = value;
      const text = this.text(r, value);
      r.value.textContent = text;
      r.input.setAttribute('aria-valuetext', text);
      // the filled part of the track begins at 0, also in the middle of it
      const at = v => (100 * (Math.min(r.max, Math.max(r.min, v)) - r.min)) / (r.max - r.min);
      r.input.style.setProperty('--md-from', `${Math.min(at(0), at(value))}%`);
      r.input.style.setProperty('--md-to', `${Math.max(at(0), at(value))}%`);
      r.node.classList.toggle('is-set', value !== 0);
    }
    for (const x of this.tiles || []) x.node.setAttribute('aria-pressed', sameTone(x.look.develop, this.draft) ? 'true' : 'false');
    this.resetButton.disabled = sameTone(this.draft, {});
  }

  text(row, value) {
    const digits = row.step < 1 ? 2 : 0;
    return (value > 0 && row.min < 0 ? '+' : '') + value.toLocaleString(lang(), { minimumFractionDigits: digits, maximumFractionDigits: digits });
  }

  // ---- changes ----

  /** Other values: shown at once, the photo as soon as the server has it. <dragging>: a slider moves, a small draft is there sooner. */
  set(part, dragging) {
    this.draft = { ...this.draft, ...part };
    this.show();
    this.edge = dragging ? DRAG_EDGE : null;
    clearTimeout(this.settle);
    if (dragging) this.settle = setTimeout(() => this.finish(), 350);
    this.update();
  }

  /** The slider rests: the photo in full. */
  finish() {
    clearTimeout(this.settle);
    this.edge = null;
    this.update();
  }

  /** A look replaces the tone as a whole; the turn and the crop stay. */
  look(look) {
    const next = {};
    for (const field of Object.keys(this.draft)) {
      if (!GEOMETRY.includes(field) && !(isIdle(field, this.draft[field]) && isIdle(field, look.develop[field]))) next[field] = look.develop[field] ?? (typeof this.draft[field] === 'boolean' ? false : 0);
    }
    this.set(next);
    this.tiles.find(x => x.look === look).node.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  }

  // ---- the pictures ----

  address(tone, edge) {
    const text = JSON.stringify(tone);
    return `/media/${this.id}/draft?edge=${edge}${text === '{}' ? '' : '&s=' + encodeURIComponent(text)}`;
  }

  /** The edge of a draft that fills the screen, in steps, so a page of another size asks for the same again. */
  fullEdge() {
    const box = this.photo.getBoundingClientRect();
    return Math.min(1600, Math.max(640, Math.ceil((Math.max(box.width, box.height) * Math.min(2, window.devicePixelRatio || 1)) / 160) * 160));
  }

  async fetchDraft(tone, edge) {
    const response = await fetch(this.address(tone, edge), { credentials: 'same-origin', cache: 'no-store', signal: this.gone.signal });
    if (!response.ok) throw new Error('HTTP ' + response.status);
    const url = URL.createObjectURL(await response.blob());
    this.urls.add(url);
    return url;
  }

  swap(img, url) {
    const old = img.src;
    img.src = url;
    if (this.urls.delete(old)) URL.revokeObjectURL(old);
  }

  /** One draft at a time: what was changed meanwhile is asked for when it is there, only the newest. */
  async update() {
    if (this.running) return;
    this.running = true;
    try {
      while (!this.gone.signal.aborted) {
        const tone = toneOf(this.draft);
        const edge = this.edge || this.fullEdge();
        const want = this.address(tone, edge);
        if (want === this.shown) break;
        const url = await this.fetchDraft(tone, edge);
        this.shown = want;
        this.swap(this.after, url);
        this.failed = false;
      }
    } catch (e) {
      if (e.name !== 'AbortError' && !this.failed) {
        this.failed = true;
        toast(t('Viewer.DraftFailed'), 'danger');
      }
    } finally {
      this.running = false;
    }
  }

  /** The photo first, then the looks one after the other. */
  async start() {
    await new Promise(resolve => requestAnimationFrame(resolve));
    await this.update();
    for (const x of this.tiles) {
      if (this.gone.signal.aborted) return;
      try { this.swap(x.img, await this.fetchDraft(toneOf(x.look.develop), TILE_EDGE)); } catch { /* the name alone says it, too */ }
    }
  }

  // ---- before and after ----

  async compare() {
    const on = this.before.hidden;
    if (on && !this.before.src) {
      try { this.before.src = await this.fetchDraft({}, this.fullEdge()); } catch { toast(t('Viewer.DraftFailed'), 'danger'); return; }
    }
    for (const node of [this.before, this.line, ...this.labels]) node.hidden = !on;
    this.compareButton.setAttribute('aria-pressed', on ? 'true' : 'false');
    this.place();
  }

  /** Where the photo lies in its box, the line on it and what is seen of "before". */
  place() {
    const box = this.photo.getBoundingClientRect();
    const { naturalWidth: w, naturalHeight: h } = this.after;
    if (!w || !box.width) return;
    const scale = Math.min(box.width / w, box.height / h);
    const width = w * scale, left = (box.width - width) / 2, top = (box.height - h * scale) / 2;
    this.rect = { left, width };
    const x = left + width * this.split;
    this.before.style.clipPath = `inset(0 ${Math.max(0, box.width - x)}px 0 0)`;
    Object.assign(this.line.style, { left: `${x}px`, top: `${top}px`, bottom: `${top}px` });
    for (const label of this.labels) label.style.top = `${top + 10}px`;
    this.labels[0].style.left = `${left + 10}px`;
    this.labels[1].style.right = `${left + 10}px`;
    this.line.setAttribute('aria-valuenow', String(Math.round(this.split * 100)));
  }

  drag() {
    const move = e => {
      if (!this.rect) return;
      this.split = Math.min(1, Math.max(0, (e.clientX - this.photo.getBoundingClientRect().left - this.rect.left) / this.rect.width));
      this.place();
    };
    this.photo.addEventListener('pointerdown', e => {
      if (this.line.hidden) return;
      e.preventDefault();
      this.photo.setPointerCapture(e.pointerId);
      move(e);
      const up = () => { this.photo.removeEventListener('pointermove', move); this.photo.removeEventListener('pointerup', up); this.photo.removeEventListener('pointercancel', up); };
      this.photo.addEventListener('pointermove', move);
      this.photo.addEventListener('pointerup', up);
      this.photo.addEventListener('pointercancel', up);
    });
    this.line.addEventListener('keydown', e => {
      const step = { ArrowLeft: -0.02, ArrowRight: 0.02, Home: -1, End: 1 }[e.key];
      if (!step) return;
      e.preventDefault();
      e.stopPropagation();
      this.split = Math.min(1, Math.max(0, this.split + step));
      this.place();
    });
  }

  // ---- the end ----

  /** The keys of the page (asked before the viewer's): Y, Esc; no other photo, no marks while editing. */
  key(e) {
    if (e.ctrlKey || e.metaKey || e.altKey) return false;
    if (e.key === 'y' || e.key === 'Y') { this.compare(); return true; }
    if (e.key === 'Escape') { this.cancel(); return true; }
    // the buttons and Tab go on working
    return !(e.key === 'Tab' || ((e.key === 'Enter' || e.key === ' ') && e.target.closest?.('button')));
  }

  async cancel() {
    if (await this.mayLeave()) this.onClose();
  }

  /** Fertig: the values that changed (what an app changed meanwhile in the others stays). */
  async save() {
    const change = Object.fromEntries(this.changed().map(f => [f, this.draft[f]]));
    if (!Object.keys(change).length) { this.onClose(); return; }
    this.doneButton.disabled = true;
    try {
      const detail = await request('POST', `/live/media/${this.id}/develop`, change);
      // the draft shown stays until the viewer has the picture
      this.urls.delete(this.after.src);
      this.onSaved(detail, this.after.src);
    } catch (e) {
      this.doneButton.disabled = false;
      toast(e.body?.error || t('Grid.Failed'), 'danger');
    }
  }
}
