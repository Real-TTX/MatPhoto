/* MatPhoto: photos into albums. One picker for all of it – "Verschieben nach …" of the grid and the viewer, "Zusammenführen mit …" of an album, "Liegt in" of its
   edit page –: the albums used last, those of the same days, then all, newest first, with a search field and "Neues Album". What moved is said in a short message
   with a link to the album and "Rückgängig". Photos move a few at a time, so the page shows how far it is and no request runs for minutes. */
import { t, tn, el, icon, request, toast } from './util.js';

/** So many photos go in one request. */
const PIECE = 50;
const GROUPS = { recent: 'Albums.Recent', days: 'Albums.SameDays', holds: 'Albums.Holds', all: 'Albums.All' };

const failure = e => e.body?.error || (e.status === 0 ? t('Grid.Offline') : t('Grid.Failed'));

function openDialog(dialog) {
  // a message still shown would lie over the buttons of the dialog
  for (const x of document.querySelectorAll('.mat-toast .mat-alert__close')) x.click();
  document.body.append(dialog);
  window.MatUi.refresh?.(dialog);
  window.MatUi.dialog.open(dialog);
}

const head = (ico, title, id) => el('div', { class: 'mat-dialog__head' }, icon(ico), el('h2', { class: 'mat-dialog__title', id, text: title }),
  el('button', { type: 'button', class: 'mat-btn mat-btn--ghost mat-btn--icon mat-dialog__close', 'data-dialog-close': '', 'aria-label': t('Common.Close') }, icon('x')));

const row = (dataset, lead, title, text) => el('li', { class: 'mat-item' },
  el('button', { type: 'button', class: 'mat-item__main', dataset },
    el('span', { class: 'mat-item__lead' }, el('span', { class: 'md-thumb' }, lead)),
    el('span', { class: 'mat-item__body' }, el('span', { class: 'mat-item__title', text: title }), text ? el('span', { class: 'mat-item__text', text }) : null)));

/** The picture of an album in the picker: its cover, else its sign. */
function cover(album) {
  if (!album.coverId || !album.coverHash) return icon(album.id ? 'album' : 'folder');
  const img = el('img', { src: `/media/${album.coverId}/thumb?v=${album.coverHash.slice(0, 12)}`, alt: '', loading: 'lazy', decoding: 'async' });
  img.addEventListener('error', () => img.replaceWith(icon('album')), { once: true });
  return img;
}

/**
 * The picker. <ask> is what the albums are for (/live/albums/choices); <choose> does what the person chose – an album of the list, `{ new }` (storage, parent, date,
 * title, and a <photo> of its library), `{ top: true }` or `{ folder }` – and answers why it could not (the dialog stays) or nothing. <top> offers the top of the library, <folder> a new
 * folder by its name. Answers whether something was done.
 */
export async function pickAlbum({ title, ico = 'folder', ask, choose, top = false, folder = false }) {
  let choices;
  try {
    choices = await request('POST', '/live/albums/choices', ask);
  } catch (e) {
    toast(failure(e), 'danger');
    return false;
  }

  return new Promise(resolve => {
    const search = el('input', { class: 'mat-input', type: 'search', id: 'md-album-search', autocomplete: 'off', placeholder: t('Albums.Search'), 'aria-label': t('Albums.Search') });
    const list = el('ul', { class: 'mat-itemlist md-albumpick__list', 'aria-label': t('Albums.All') });
    const error = el('p', { class: 'mat-error md-albumpick__error', role: 'alert', hidden: true });
    const body = el('div', { class: 'mat-dialog__body md-albumpick' });
    const foot = el('div', { class: 'mat-btn-row mat-btn-row--plain' });
    const dialog = el('dialog', { class: 'mat-dialog mat-dialog--sm', 'aria-labelledby': 'md-albumpick-t' }, head(ico, title, 'md-albumpick-t'), body, el('div', { class: 'mat-dialog__foot' }, foot));
    let done = false, busy = false;

    const run = async choice => {
      if (busy) return;
      busy = true;
      dialog.classList.add('is-busy');
      dialog.setAttribute('aria-busy', 'true');
      let why;
      try { why = await choose(choice); } catch (e) { why = failure(e); }
      busy = false;
      dialog.classList.remove('is-busy');
      dialog.removeAttribute('aria-busy');
      if (why) {
        error.textContent = why;
        error.hidden = false;
        return;
      }
      done = true;
      window.MatUi.dialog.close(dialog);
    };

    const fill = () => {
      const words = search.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
      const items = [];
      if (choices.new) {
        items.push(row({ make: '1' }, icon('album-plus'), search.value.trim() ? t('Albums.NewNamed', search.value.trim()) : t('Albums.New'), null));
      }
      if (top && !words.length) items.push(row({ top: '1' }, icon('folder'), t('Albums.Top'), null));
      const shown = choices.albums.map((album, at) => ({ album, at })).filter(({ album }) => {
        const text = `${album.name} ${album.path} ${album.line}`.toLowerCase();
        return words.every(w => text.includes(w));
      });
      let group = '';
      for (const { album, at } of shown) {
        // the found ones stand without the heads: the search asks for a name
        if (!words.length && album.group !== group) {
          group = album.group;
          items.push(el('li', { class: 'mat-itemlist__divider', role: 'presentation', text: t(GROUPS[group]) }));
        }
        items.push(row({ at }, cover(album), album.name, album.line));
      }
      if (!shown.length && (words.length || !items.length)) items.push(el('li', { class: 'mat-itemlist__empty', text: t('Albums.NoMatch') }));
      if (folder) items.push(row({ folder: '1' }, icon('plus'), t('Albums.NewFolder'), null));
      list.replaceChildren(...items);
      list.scrollTop = 0;
    };

    const showList = () => {
      error.hidden = true;
      body.replaceChildren(search, error, list);
      foot.replaceChildren(el('button', { type: 'button', class: 'mat-btn mat-btn--secondary', 'data-dialog-close': '', text: t('Common.Cancel') }));
      fill();
    };

    /** The form of a new album (a name; the date and the folder are suggested) or of a new folder. */
    const showForm = kind => {
      error.hidden = true;
      const named = search.value.trim();
      const isAlbum = kind === 'album';
      const name = el('input', { class: 'mat-input', id: 'md-album-name', name: 'title', autocomplete: 'off', maxlength: isAlbum ? '110' : '1000', value: named || (isAlbum ? choices.new.title : '') });
      const date = isAlbum ? el('input', { class: 'mat-input', id: 'md-album-date', type: 'date', name: 'date', value: choices.new.date || '' }) : null;
      const form = el('form', { class: 'mat-form', id: 'md-album-form', novalidate: true },
        el('div', { class: 'mat-field' }, el('label', { class: 'mat-label', for: 'md-album-name', text: t('Albums.Name') }), name),
        isAlbum ? el('div', { class: 'mat-field' }, el('label', { class: 'mat-label', for: 'md-album-date', text: t('Albums.Date') }), date) : null,
        isAlbum ? el('p', { class: 'mat-hint', text: t('Albums.GoesInto', [choices.new.storage, choices.new.parent].filter(Boolean).join(' / ')) }) : null);
      form.addEventListener('submit', e => {
        e.preventDefault();
        if (!name.value.trim() && !date?.value) { name.focus(); return; }
        run(isAlbum ? { photo: choices.new.photo, new: { storage: choices.new.storageId, parent: choices.new.parent, date: date.value, title: name.value.trim() } } : { folder: name.value.trim() });
      });
      body.replaceChildren(form, error);
      foot.replaceChildren(
        el('button', { type: 'button', class: 'mat-btn mat-btn--secondary', onclick: () => { showList(); search.focus(); }, text: t('Albums.Back') }),
        el('button', { type: 'submit', form: 'md-album-form', class: 'mat-btn mat-btn--primary' }, icon('check'), el('span', { text: t(isAlbum ? 'Albums.MakeAndMove' : 'Albums.Take') })));
      name.focus();
      name.select();
    };

    list.addEventListener('click', e => {
      const b = e.target.closest('button');
      if (!b) return;
      if (b.dataset.make) showForm('album');
      else if (b.dataset.folder) showForm('folder');
      else if (b.dataset.top) run({ top: true });
      else run(choices.albums[Number(b.dataset.at)]);
    });
    search.addEventListener('input', fill);
    // the arrows walk through the list, Enter in the search takes the first album found
    dialog.addEventListener('keydown', e => {
      if (e.key === 'Enter' && e.target === search) {
        e.preventDefault();
        if (search.value.trim()) list.querySelector('[data-at]')?.click();
        return;
      }
      if ((e.key !== 'ArrowDown' && e.key !== 'ArrowUp') || !(e.target === search || list.contains(e.target))) return;
      const buttons = [...list.querySelectorAll('button')];
      const at = buttons.indexOf(e.target.closest('button')) + (e.key === 'ArrowDown' ? 1 : -1);
      e.preventDefault();
      if (at < 0) search.focus(); else buttons[Math.min(at, buttons.length - 1)]?.focus();
    });
    dialog.addEventListener('close', () => { resolve(done); setTimeout(() => dialog.remove(), 0); });
    showList();
    openDialog(dialog);
    // on a touch screen the keyboard would cover the albums
    if (matchMedia('(pointer: coarse)').matches) list.querySelector('button')?.focus({ preventScroll: true }); else search.focus();
  });
}

/** Does <step> again and again until it answers false, with a dialog that says how far it is and "Anhalten" – only when it takes longer than a moment. */
async function longWork(title, total, step) {
  const fill = el('div', { class: 'mat-meter__fill' });
  const count = el('p', { class: 'md-muted', 'aria-live': 'polite' });
  let stopped = false;
  const stop = el('button', { type: 'button', class: 'mat-btn mat-btn--secondary', text: t('Albums.Stop'), onclick: () => { stopped = true; stop.disabled = true; } });
  const dialog = el('dialog', { class: 'mat-dialog mat-dialog--sm md-working', 'aria-labelledby': 'md-working-t' },
    el('div', { class: 'mat-dialog__head' }, icon('folder'), el('h2', { class: 'mat-dialog__title', id: 'md-working-t', text: title })),
    el('div', { class: 'mat-dialog__body' }, el('div', { class: 'mat-meter' }, fill), count),
    el('div', { class: 'mat-dialog__foot' }, el('div', { class: 'mat-btn-row mat-btn-row--plain' }, stop)));
  dialog.addEventListener('cancel', e => { e.preventDefault(); stopped = true; stop.disabled = true; });
  const show = done => {
    fill.style.setProperty('--mat-meter', `${total ? Math.min(100, Math.round(done / total * 100)) : 0}%`);
    count.textContent = t('Albums.Progress', Math.min(done, total).toLocaleString(document.documentElement.lang), total.toLocaleString(document.documentElement.lang));
  };
  show(0);
  const timer = setTimeout(() => openDialog(dialog), 700);
  // leaving the page would end it halfway: the browser asks first
  const stay = e => e.preventDefault();
  addEventListener('beforeunload', stay);
  try {
    let done = 0, more = true;
    while (more && !stopped) {
      const answer = await step();
      more = answer !== false;
      if (more) { done += answer; show(done); }
    }
  } finally {
    removeEventListener('beforeunload', stay);
    clearTimeout(timer);
    if (dialog.open) window.MatUi.dialog.close(dialog);
    dialog.remove();
  }
}

const pieces = (ids, size = PIECE) => Array.from({ length: Math.ceil(ids.length / size) }, (_, i) => ids.slice(i * size, (i + 1) * size));

/** What did not move, once each, in a dialog of its own. */
function tellErrors(errors) {
  const unique = [...new Set(errors)];
  if (unique.length) window.MatUi.alert(unique.slice(0, 20).join('\n') + (unique.length > 20 ? '\n…' : ''), { title: t('Albums.NotAll') });
}

/**
 * "Verschieben nach …": asks for the album and moves the photos into it. <undone> runs after "Rückgängig". Answers the ids that moved and the album they are in
 * now, or null when nothing moved.
 */
export async function moveToAlbum(ids, undone) {
  let album = null;
  const moved = [], errors = [];
  let there = 0, elsewhere = 0, made = false;
  let waiting = pieces(ids);
  const take = step => {
    album = { id: step.albumId, name: step.album };
    made = made || step.made;
    moved.push(...step.moved);
    errors.push(...step.errors);
    there += step.there;
    elsewhere += step.elsewhere;
  };
  const chosen = await pickAlbum({
    title: tn('Albums.MoveTitle', ids.length),
    ask: { for: 'photos', ids },
    choose: async choice => {
      // one of its library goes first: of photos of several libraries the first ones may all lie in another
      if (choice.new) waiting = pieces([choice.photo, ...ids.filter(id => id !== choice.photo)]);
      const first = choice.new ? { ids: waiting[0], new: choice.new } : { ids: waiting[0], album: choice.id };
      try { take(await request('POST', '/live/media/move', first)); } catch (e) { return failure(e); }
      waiting.shift();
      return null;
    },
  });
  if (!chosen) return null;
  try {
    if (waiting.length) {
      await longWork(tn('Albums.Moving', ids.length), ids.length - PIECE, async () => {
        const piece = waiting.shift();
        if (!piece) return false;
        take(await request('POST', '/live/media/move', { ids: piece, album: album.id }));
        return piece.length;
      });
    }
  } catch (e) {
    errors.push(failure(e));
  }

  const parts = [moved.length ? t(moved.length === 1 ? 'Albums.Moved.One' : 'Albums.Moved', moved.length.toLocaleString(document.documentElement.lang), album.name) : t('Albums.NothingMoved')];
  if (there) parts.push(tn('Albums.There', there));
  if (elsewhere) parts.push(tn('Albums.Elsewhere', elsewhere));
  toast(parts.join(' '), errors.length || elsewhere ? 'warning' : moved.length ? 'success' : 'info', moved.length ? [
    { text: t('Albums.Open'), href: `/Albums/View/${album.id}` },
    { text: t('Albums.Undo'), run: () => undoMove(album, made, moved, undone) },
  ] : []);
  tellErrors(errors);
  return moved.length ? { ids: moved.map(m => m.id), album } : null;
}

async function undoMove(album, made, moved, undone) {
  let back = 0;
  const errors = [];
  const waiting = pieces(moved);
  try {
    await longWork(t('Albums.Undo'), moved.length, async () => {
      const piece = waiting.shift();
      if (!piece) return false;
      // the album made for them goes with the last ones
      const data = await request('POST', '/live/media/move/undo', { album: album.id, made: made && !waiting.length, photos: piece });
      back += data.moved;
      errors.push(...data.errors);
      return piece.length;
    });
  } catch (e) {
    errors.push(failure(e));
  }
  toast(tn('Albums.Undone', back), back < moved.length ? 'warning' : 'success');
  tellErrors(errors);
  undone?.();
}

/** Photos into the trash, a few at a time; "Rückgängig" puts them back. Answers how many went, and whether some stayed. */
export async function moveToTrash(ids, undone) {
  let moved = 0, refused = 0;
  const errors = [], gone = [];
  const waiting = pieces(ids);
  try {
    await longWork(t('Grid.Trash'), ids.length, async () => {
      const piece = waiting.shift();
      if (!piece) return false;
      const data = await request('POST', '/live/media/trash', { ids: piece });
      moved += data.moved;
      refused += data.refused;
      errors.push(...data.errors);
      gone.push(...piece);
      return piece.length;
    });
  } catch (e) {
    errors.push(failure(e));
  }
  const parts = [moved ? tn('Grid.Trashed', moved) : t('Albums.NothingMoved')];
  if (refused) parts.push(tn('Grid.TrashRefused', refused));
  toast(parts.join(' '), refused || errors.length ? 'warning' : 'success', moved ? [{
    text: t('Albums.Undo'),
    run: async () => {
      let back = 0;
      const failed = [];
      try {
        for (const piece of pieces(gone)) {
          const data = await request('POST', '/live/media/restore', { ids: piece });
          back += data.moved;
          failed.push(...data.errors);
        }
      } catch (e) { failed.push(failure(e)); }
      toast(tn('Albums.Undone', back), back < moved ? 'warning' : 'success');
      tellErrors(failed);
      undone?.();
    },
  }] : []);
  tellErrors(errors);
  return { moved, complete: moved > 0 && !refused && !errors.length && gone.length === ids.length };
}

/**
 * "Zusammenführen mit …": asks for the other album and once more before it does it (nothing takes two albums apart again; a link to a shared one stops working),
 * then opens the other one.
 */
export async function mergeAlbum(id, name, count, shared = false) {
  let into = null;
  const chosen = await pickAlbum({
    title: t('Albums.MergeTitle', name),
    ask: { for: 'merge', album: id },
    choose: async choice => { into = choice; return null; },
  });
  if (!chosen || !into) return;
  const question = [t('Albums.MergeConfirm', name, into.name), shared && t('Albums.MergeShared')].filter(Boolean).join(' ');
  if (!(await window.MatUi.confirm(question, { ok: t('Albums.Merge'), title: t('Albums.Merge') }))) return;
  let moved = 0, after = 0, last = null;
  const errors = [];
  try {
    await longWork(t('Albums.MergeTitle', name), count, async () => {
      if (last?.done) return false;
      last = await request('POST', `/live/albums/${id}/merge`, { into: into.id, after });
      after = last.after;
      moved += last.moved;
      errors.push(...last.errors);
      return last.moved;
    });
  } catch (e) {
    errors.push(failure(e));
  }
  const unique = [...new Set(errors)];
  if (last?.done && !last.stays) {
    toast.next(t(moved === 1 ? 'Albums.Merged.One' : 'Albums.Merged', moved.toLocaleString(document.documentElement.lang), into.name), 'success');
    location.href = `/Albums/View/${into.id}`;
    return;
  }
  // stopped, or something stays in the album: say what, then the album as it is now
  await window.MatUi.alert([tn('Albums.MergedSome', moved), ...(last?.done && !unique.length ? [t('Albums.MergeStays')] : unique.slice(0, 20))].join('\n'), { title: t('Albums.NotAll') });
  location.reload();
}
