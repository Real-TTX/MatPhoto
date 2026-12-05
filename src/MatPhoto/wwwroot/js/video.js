/* MatPhoto – the player of a video in the viewer.
   The poster at once, then the way the server names (the detail's video.play): the original where it plays in this browser (direct; browser when canPlayType
   knows its codecs), else the rendition MatPhoto makes – while it is made a ring with how far it is (a GET of the play address with a range of one byte, every
   second: 202 says how far, 206 that it is there, 422 that it failed). A video the browser cannot play after all asks for a rendition (?r=1); only when that
   fails too it says so, with the download. An own bar instead of the browser's: play, time, timeline, sound, speed, loop, picture in picture, full screen; it
   hides 2.5 s into playing and comes back when the pointer moves or a control gets the focus. Keys (from the viewer): Space/K, J/L ±10 s, , and . a frame,
   Home/End, M, Shift+F. */
import { t, el, icon, lang, request } from './util.js';

const SPEEDS = [0.5, 0.75, 1, 1.25, 1.5, 2];
const sound = { muted: sessionStorage.getItem('md-video-muted') === '1', volume: Number(sessionStorage.getItem('md-video-volume') || 1) };

/** 0:06, 12:40, 1:02:03 */
export function clock(seconds) {
  const s = Math.max(0, Math.floor(Number.isFinite(seconds) ? seconds : 0));
  const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), r = String(s % 60).padStart(2, '0');
  return h ? `${h}:${String(m).padStart(2, '0')}:${r}` : `${m}:${r}`;
}

/** The range shown of a video in ms (ThixPhoto's and MatPhoto's reading rules): an end at or behind the duration is the duration, a range under 0.1 s is none. */
export function videoRange(edit, durationMs) {
  const duration = durationMs > 0 ? durationMs : Infinity;
  const end = edit.trimEndMs != null && edit.trimEndMs < duration ? edit.trimEndMs : duration;
  const start = Math.max(0, edit.trimStartMs || 0);
  return end - start < 100 ? [0, duration] : [start, end];
}

/** The cover picture that counts: the one set inside the range, else 1 s after the start of a range of more than 2 s, else its start. */
export function posterMs(edit, durationMs) {
  const [start, end] = videoRange(edit, durationMs);
  if (edit.posterTimeMs != null && edit.posterTimeMs >= start && edit.posterTimeMs < end) return edit.posterTimeMs;
  return end - start > 2000 ? start + 1000 : start;
}

export class VideoPlayer {
  /** poster: the address of the preview; download: the address of the original to download, or null (a link without downloads). */
  constructor({ poster, download }) {
    this.download = download;
    this.alive = true;
    this.timer = 0;
    this.idle = 0;
    this.rendition = false;
    // what is set on the video (the range, the turn, the mirror, the sound removed): applied while it plays
    this.range = { start: 0, end: Infinity };
    this.turn = { rotation: 0, flip: false };
    this.silenced = false;
    this.looping = false;
    this.mediaTime = null;
    this.poster = el('img', { class: 'md-player__poster', alt: '', src: poster || null, draggable: 'false', hidden: !poster });
    this.video = el('video', { class: 'md-player__video', playsinline: true, preload: 'metadata', hidden: true });
    this.video.muted = sound.muted;
    this.video.volume = Math.min(1, Math.max(0, sound.volume));
    this.wait = el('div', { class: 'md-player__wait', role: 'status', 'aria-live': 'polite', hidden: true },
      el('div', { class: 'md-player__ring', 'aria-hidden': 'true' }), el('p', { class: 'md-player__wait-text' }), el('p', { class: 'md-player__wait-more' }));
    this.note = el('div', { class: 'md-viewer__note md-player__note', role: 'alert', hidden: true });
    this.bar = this.controls();
    this.tip = el('div', { class: 'md-player__tip', hidden: true, 'aria-hidden': 'true' }, el('div', { class: 'md-player__tip-frame' }), el('span'));
    this.node = el('div', { class: 'md-player' }, this.poster, this.video, this.wait, this.note, this.bar, this.tip);
    this.events();
  }

  // ---- the bar ------------------------------------------------------------------------------------------------------------------

  controls() {
    const button = (name, label, ico, extra = {}) => el('button', { type: 'button', class: 'md-player__btn', 'aria-label': label, title: label, dataset: { p: name }, ...extra }, icon(ico));
    this.playButton = button('play', t('Viewer.Play'), 'play');
    this.time = el('span', { class: 'md-player__time', text: '0:00 / 0:00' });
    this.seek = el('input', { type: 'range', class: 'md-player__seek', min: '0', max: '0', step: 'any', value: '0', 'aria-label': t('Viewer.Timeline') });
    this.muteButton = button('mute', t('Viewer.Mute'), 'speaker', { 'aria-pressed': 'false' });
    this.volume = el('input', { type: 'range', class: 'md-player__volume', min: '0', max: '1', step: '0.05', value: String(this.video.volume), 'aria-label': t('Viewer.Volume') });
    this.speedButton = el('button', { type: 'button', class: 'md-player__btn md-player__speed', 'aria-label': t('Viewer.Speed'), title: t('Viewer.Speed'), dataset: { p: 'speed' }, text: '1×' });
    this.loopButton = button('loop', t('Viewer.Loop'), 'repeat', { 'aria-pressed': 'false' });
    const pip = document.pictureInPictureEnabled ? button('pip', t('Viewer.PictureInPicture'), 'pip', { class: 'md-player__btn md-player__desktop' }) : null;
    const bar = el('div', { class: 'md-player__bar', hidden: true },
      this.playButton,
      button('back', t('Viewer.FrameBack'), 'chevron-left', { class: 'md-player__btn md-player__desktop' }),
      button('forward', t('Viewer.FrameForward'), 'chevron-right', { class: 'md-player__btn md-player__desktop' }),
      this.time, this.seek, this.muteButton, this.volume, this.speedButton, this.loopButton, pip,
      button('full', t('Viewer.Fullscreen'), 'maximize'));
    this.sync();
    return bar;
  }

  events() {
    const v = this.video;
    this.bar.addEventListener('click', e => {
      const b = e.target.closest('[data-p]');
      if (b) this.act(b.dataset.p);
    });
    v.addEventListener('click', () => this.act('play'));
    v.addEventListener('loadedmetadata', () => { this.bounds(); if (v.currentTime < this.range.start) v.currentTime = this.range.start + 0.001; this.layout(); this.sync(); });
    v.addEventListener('timeupdate', () => { this.hold(); this.sync(); });
    v.addEventListener('durationchange', () => { this.bounds(); this.sync(); });
    v.addEventListener('resize', () => this.layout());
    window.addEventListener('resize', this.relayout = () => this.layout());
    this.watchFrames();
    v.addEventListener('play', () => { this.sync(); this.rest(); });
    v.addEventListener('pause', () => { this.sync(); this.wake(); });
    v.addEventListener('ended', () => { if (this.looping) { v.currentTime = this.range.start + 0.001; v.play().catch(() => {}); } this.sync(); this.wake(); });
    v.addEventListener('volumechange', () => {
      if (this.silenced) { if (!v.muted) v.muted = true; this.sync(); return; }
      sound.muted = v.muted;
      sound.volume = v.volume;
      sessionStorage.setItem('md-video-muted', v.muted ? '1' : '0');
      sessionStorage.setItem('md-video-volume', String(v.volume));
      this.sync();
    });
    v.addEventListener('error', () => this.failed());
    this.seek.addEventListener('input', () => { v.currentTime = Number(this.seek.value); this.sync(); });
    this.seek.addEventListener('pointermove', e => this.preview(e));
    this.seek.addEventListener('pointerleave', () => { this.tip.hidden = true; });
    this.seek.addEventListener('pointerdown', e => this.preview(e));
    this.seek.addEventListener('pointerup', () => { this.tip.hidden = true; });
    this.volume.addEventListener('input', () => { v.volume = Number(this.volume.value); v.muted = v.volume === 0; });
    this.node.addEventListener('pointermove', () => this.wake());
    this.node.addEventListener('focusin', () => this.wake());
    // the keys of a slider stay with it (the viewer would turn the page)
    this.bar.addEventListener('keydown', e => { if (e.target.matches('input[type="range"]')) e.stopPropagation(); });
  }

  /** Shows the bar, and hides it again 2.5 s later while it plays. */
  wake() {
    this.node.classList.remove('is-idle');
    this.rest();
  }

  rest() {
    clearTimeout(this.idle);
    if (this.video.paused || this.bar.contains(document.activeElement) && document.activeElement?.matches('input')) return;
    this.idle = setTimeout(() => { if (!this.video.paused) this.node.classList.add('is-idle'); }, 2500);
  }

  sync() {
    const v = this.video;
    const playing = !v.paused && !v.ended;
    this.playButton.setAttribute('aria-label', playing ? t('Viewer.Pause') : t('Viewer.Play'));
    this.playButton.title = this.playButton.getAttribute('aria-label');
    this.playButton.querySelector('use')?.setAttribute('href', playing ? '#mat-i-pause' : '#mat-i-play');
    const { start, end } = this.span();
    const now = clock(Math.max(0, v.currentTime - start)), all = clock(end - start);
    this.time.textContent = `${now} / ${all}`;
    this.seek.value = String(v.currentTime || 0);
    this.seek.setAttribute('aria-valuetext', t('Viewer.TimeOf', now, all));
    this.seek.style.setProperty('--md-seek', `${end > start ? (100 * (v.currentTime - start)) / (end - start) : 0}%`);
    const silent = this.silenced || v.muted || v.volume === 0;
    this.muteButton.disabled = this.silenced;
    this.muteButton.setAttribute('aria-pressed', silent ? 'true' : 'false');
    this.muteButton.setAttribute('aria-label', this.silenced ? t('Viewer.SoundRemoved') : silent ? t('Viewer.Unmute') : t('Viewer.Mute'));
    this.muteButton.title = this.muteButton.getAttribute('aria-label');
    this.muteButton.querySelector('use')?.setAttribute('href', silent ? '#mat-i-speaker-off' : '#mat-i-speaker');
    this.volume.value = String(silent ? 0 : v.volume);
    this.speedButton.textContent = `${String(v.playbackRate).replace('.', lang() === 'de' ? ',' : '.')}×`;
    this.loopButton.setAttribute('aria-pressed', this.looping ? 'true' : 'false');
  }

  act(name) {
    const v = this.video;
    switch (name) {
      case 'play': if (v.paused || v.ended) v.play().catch(() => {}); else v.pause(); break;
      case 'mute': if (this.silenced) break; v.muted = !(v.muted || v.volume === 0); if (!v.muted && v.volume === 0) v.volume = 1; break;
      case 'speed': v.playbackRate = SPEEDS[(SPEEDS.indexOf(v.playbackRate) + 1) % SPEEDS.length] || 1; this.sync(); break;
      case 'loop': this.looping = !this.looping; this.sync(); break;
      case 'back': this.frame(-1); break;
      case 'forward': this.frame(1); break;
      case 'pip': if (document.pictureInPictureElement) document.exitPictureInPicture().catch(() => {}); else v.requestPictureInPicture?.().catch(() => {}); break;
      case 'full':
        if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
        else this.node.requestFullscreen?.().catch(() => {});
        break;
    }
  }

  /** One frame back or on (paused), by the frame rate of the file. */
  frame(direction) {
    const v = this.video;
    v.pause();
    const step = 1 / (this.fps || 30);
    const { start, end } = this.span();
    v.currentTime = Math.min(end - step / 2, Math.max(start, v.currentTime + direction * step));
  }

  /** The keys of a video (the viewer asks first); true when it was one. */
  key(e) {
    if (this.video.hidden || e.ctrlKey || e.metaKey || e.altKey) return false;
    // a button with the focus does what it says itself
    if ((e.key === ' ' || e.key === 'Enter') && e.target.closest?.('button, a')) return false;
    const v = this.video;
    switch (e.key) {
      case ' ': case 'k': case 'K': this.act('play'); break;
      case 'j': case 'J': v.currentTime = Math.max(this.span().start, v.currentTime - 10); break;
      case 'l': case 'L': v.currentTime = Math.min(this.span().end, v.currentTime + 10); break;
      case ',': this.frame(-1); break;
      case '.': this.frame(1); break;
      case 'Home': v.currentTime = this.span().start + 0.001; break;
      case 'End': v.currentTime = this.span().end; break;
      case 'm': case 'M': this.act('mute'); break;
      case 'F': if (e.shiftKey) this.act('full'); else return false; break;
      default: return false;
    }
    this.wake();
    return true;
  }

  /** Whether it plays now (the slideshow waits for its end). */
  get playing() { return !this.video.hidden && !this.video.paused && !this.video.ended; }

  // ---- what is set on the video ---------------------------------------------------------------------------------------------------

  /**
   * Applies an edit (the detail's video.edit, or the draft of the edit mode): the range is held while it plays (start a millisecond after the frame, pause or
   * loop at the end), the turn and the mirror by CSS (turned first, then mirrored – CSS applies right to left), the sound removed is muted. durationMs: the
   * length of the file.
   */
  setEdit(edit, durationMs) {
    const [start, end] = videoRange(edit || {}, durationMs);
    this.range = { start: start / 1000, end: end === Infinity ? Infinity : end / 1000 };
    this.turn = { rotation: (((edit?.rotation || 0) % 4) + 4) % 4, flip: !!edit?.flipHorizontal };
    this.silenced = !!edit?.mute;
    if (this.silenced) this.video.muted = true;
    else this.video.muted = sound.muted;
    this.bounds();
    this.layout();
    this.hold();
    this.sync();
  }

  /** The range in seconds as far as the file is known. */
  span() {
    const duration = Number.isFinite(this.video.duration) ? this.video.duration : this.range.end;
    return { start: Math.min(this.range.start, duration || 0), end: Math.min(this.range.end, duration || Infinity) };
  }

  bounds() {
    const { start, end } = this.span();
    this.seek.min = String(start);
    this.seek.max = String(Number.isFinite(end) ? end : start);
  }

  /** Keeps the time inside the range: never before its start, at its end a pause or (looping) its start again. */
  hold() {
    const v = this.video;
    if (!v.getAttribute('src') || !Number.isFinite(v.duration)) return;
    const { start, end } = this.span();
    if (v.currentTime < start - 0.0005) v.currentTime = start + 0.001;
    else if (end < v.duration - 0.0005 && v.currentTime >= end - 0.0005) {
      if (this.looping) v.currentTime = start + 0.001;
      else { v.pause(); v.currentTime = Math.max(start, end - 0.0005); }
    }
  }

  /** The frames as the browser shows them (requestVideoFrameCallback where there is one): the end is held to the frame, an edit snaps to the frame shown. */
  watchFrames() {
    const v = this.video;
    if (!('requestVideoFrameCallback' in HTMLVideoElement.prototype)) return;
    const next = (now, meta) => {
      if (!this.alive) return;
      this.mediaTime = meta.mediaTime;
      if (!v.paused) this.hold();
      v.requestVideoFrameCallback(next);
    };
    v.requestVideoFrameCallback(next);
  }

  /** The time of the frame shown (snapped to the frame rate where the browser does not say it). */
  frameTime() {
    const v = this.video;
    if (v.paused && this.mediaTime !== null && Math.abs(this.mediaTime - v.currentTime) < 0.25) return this.mediaTime;
    const fps = this.fps || 30;
    return Math.round(v.currentTime * fps) / fps;
  }

  /** The box of the video: turned by a quarter it fits the stage with its sides swapped (object-fit cannot do that). */
  layout() {
    const v = this.video;
    const { rotation, flip } = this.turn;
    v.style.transform = `${flip ? 'scaleX(-1) ' : ''}rotate(${rotation * 90}deg)`;
    if (rotation % 2 === 0 || !v.videoWidth || !v.videoHeight) {
      v.style.width = '';
      v.style.height = '';
      return;
    }
    const aspect = v.videoWidth / v.videoHeight;
    const width = Math.min(this.node.clientHeight, this.node.clientWidth * aspect);
    v.style.width = `${Math.floor(width)}px`;
    v.style.height = `${Math.floor(width / aspect)}px`;
  }

  /** The pictures of the timeline (the detail's video.strip): one above the pointer on the seek bar, as it would be shown there. */
  setStrip(strip) {
    this.strip = strip ? { ...strip } : null;
    if (this.strip) {
      const frame = this.tip.firstChild;
      const size = () => {
        frame.style.width = `${this.strip.width}px`;
        frame.style.height = `${this.strip.height}px`;
      };
      frame.style.backgroundImage = `url("${this.strip.url}")`;
      size();
      // the size of a tile as the JPEG has it (ten in a row): ffmpeg's rounding, whatever the server reckoned
      const current = this.strip;
      const image = new Image();
      image.onload = () => {
        if (this.strip !== current || !image.naturalWidth) return;
        current.width = image.naturalWidth / current.columns;
        size();
      };
      image.src = current.url;
    }
  }

  preview(e) {
    const { start, end } = this.span();
    if (!Number.isFinite(end) || end <= start) return;
    const box = this.seek.getBoundingClientRect();
    const share = Math.min(1, Math.max(0, (e.clientX - box.left) / box.width));
    const at = start + share * (end - start);
    const frame = this.tip.firstChild;
    frame.hidden = !this.strip;
    if (this.strip) {
      const index = Math.min(this.strip.count - 1, Math.floor((at * 1000) / this.strip.intervalMs));
      frame.style.backgroundPosition = `-${(index % this.strip.columns) * this.strip.width}px -${Math.floor(index / this.strip.columns) * this.strip.height}px`;
    }
    this.tip.lastChild.textContent = clock(at - start);
    this.tip.hidden = false;
    const node = this.node.getBoundingClientRect();
    const width = this.tip.offsetWidth;
    this.tip.style.left = `${Math.min(node.width - width - 4, Math.max(4, e.clientX - node.left - width / 2))}px`;
  }

  // ---- the way into the browser ------------------------------------------------------------------------------------------------

  /** Starts with the video of the detail (null: the server sent nothing – the original as before). */
  start(info, original) {
    this.fps = info?.frameRate || 0;
    this.setEdit(info?.edit, info?.durationMs);
    this.setStrip(info?.strip);
    const play = info?.play;
    if (!play) { this.load(original, true); return; }
    this.url = play.url;
    switch (play.state) {
      case 'direct': this.load(play.url, false); break;
      case 'browser': if (this.canPlay(play)) this.load(play.url, false); else this.prepare(play.url + '?r=1'); break;
      case 'ready': this.load(play.url, true); break;
      case 'failed': this.fail(); break;
      default: this.prepare(play.url); break;
    }
  }

  canPlay(play) {
    const type = play.codecs ? `${play.mime}; codecs="${play.codecs}"` : play.mime;
    return this.video.canPlayType(type) !== '';
  }

  /** Plays what came: the original (rendition false) or a rendition; an error of either goes to failed(). */
  load(url, rendition) {
    if (!this.alive) return;
    this.rendition = rendition;
    this.source = url;
    this.wait.hidden = true;
    this.video.src = url;
    this.video.hidden = false;
    this.bar.hidden = false;
    this.video.play().then(() => { this.poster.hidden = true; }).catch(() => { /* the browser wants a click first */ });
    this.video.addEventListener('loadeddata', () => { this.poster.hidden = true; }, { once: true });
  }

  /**
   * The original did not play here: the rendition (?r=1). A rendition that does not play is asked for once more – it may have been taken out of the full cache
   * since the detail said it was there –, then it is the end.
   */
  failed() {
    if (!this.alive || !this.video.getAttribute('src')) return;
    const source = this.source;
    this.video.removeAttribute('src');
    this.video.load();
    if (!this.rendition && this.url) {
      this.originalFailed = true;
      this.prepare(this.url + '?r=1');
    } else if (this.url && !this.askedAgain) {
      this.askedAgain = true;
      this.prepare(source);
    } else {
      this.fail();
    }
  }

  /**
   * Asks for the rendition and shows how far it is until it is there (a range of one byte: 202 says how far, 206 that it is there and the header which one
   * came). It asks as often as the server says (Retry-After), more seldom while nothing moves, and gives up after a quarter of an hour; a storage that does not
   * answer just now (503) is said at once.
   */
  async prepare(url) {
    if (!this.alive) return;
    clearTimeout(this.timer);
    if (!this.waiting) {
      this.waiting = { since: Date.now(), delay: 1000, last: '' };
      this.video.hidden = true;
      this.bar.hidden = true;
      this.poster.hidden = !this.poster.getAttribute('src');
      this.wait.hidden = false;
      this.progress({ phase: 'queued', progress: 0, queue: 0 });
    }
    const again = (ms) => {
      if (Date.now() - this.waiting.since > 15 * 60 * 1000) { this.stop(t('Viewer.VideoTakesLong')); return; }
      this.timer = setTimeout(() => this.prepare(url), ms);
    };
    let response;
    try {
      response = await fetch(url, { headers: { Range: 'bytes=0-0' }, credentials: 'same-origin', cache: 'no-store' });
    } catch {
      if (this.alive) again(this.waiting.delay = Math.min(10000, this.waiting.delay * 2));
      return;
    }
    if (!this.alive) return;
    const after = Math.max(1, Number(response.headers.get('Retry-After')) || 1) * 1000;
    if (response.status === 202) {
      const state = await response.json().catch(() => ({}));
      this.progress(state);
      const now = `${state.phase}/${state.progress}/${state.queue}`;
      this.waiting.delay = now === this.waiting.last ? Math.min(10000, this.waiting.delay * 1.5) : after;
      this.waiting.last = now;
      again(Math.max(after, this.waiting.delay));
    } else if (response.status === 503) {
      this.stop(t('Viewer.VideoUnreachable'));
    } else if (response.ok) {
      this.waiting = null;
      const original = response.headers.get('X-MatPhoto-Play') === 'original';
      // a video of before may turn out to be one the browser plays as it is; the original that did not play here comes back only as the end
      if (original && this.originalFailed) this.fail();
      else this.load(url, !original);
    } else {
      this.fail();
    }
  }

  progress(state) {
    const percent = state.phase === 'convert' ? state.progress || 0 : 0;
    this.wait.style.setProperty('--md-ring', `${percent}%`);
    this.wait.querySelector('.md-player__wait-text').textContent = t('Viewer.VideoPreparing', percent);
    const more = state.phase === 'copy' ? t('Viewer.VideoCopying', state.progress || 0) : state.phase === 'queued' && state.queue > 0 ? t('Viewer.VideoQueued', state.queue) : '';
    this.wait.querySelector('.md-player__wait-more').textContent = more;
  }

  /** It cannot be played: what happened, and the download when there is one. */
  fail(text) {
    this.stop(text || (this.url ? t('Viewer.VideoFailed') : t('Viewer.VideoUnsupported')));
  }

  stop(text) {
    if (!this.alive) return;
    clearTimeout(this.timer);
    this.waiting = null;
    this.wait.hidden = true;
    this.video.hidden = true;
    this.bar.hidden = true;
    this.poster.hidden = !this.poster.getAttribute('src');
    this.note.replaceChildren(icon('video'), el('p', { text }),
      this.download ? el('a', { class: 'mat-btn mat-btn--secondary', href: this.download, download: '' }, icon('download'), el('span', { text: t('Viewer.Download') })) : null);
    this.note.hidden = false;
  }

  /** Stops it for good (the viewer goes on to another photo): no more downloading or asking. */
  destroy() {
    this.alive = false;
    clearTimeout(this.timer);
    clearTimeout(this.idle);
    window.removeEventListener('resize', this.relayout);
    this.video.pause();
    this.video.removeAttribute('src');
    this.video.load();
    if (document.pictureInPictureElement === this.video) document.exitPictureInPicture().catch(() => {});
  }
}


// ---- the edit mode -----------------------------------------------------------------------------------------------------------------

const EDIT_FIELDS = ['trimStartMs', 'trimEndMs', 'posterTimeMs', 'mute', 'rotation', 'flipHorizontal'];
const DEFAULT_EDIT = { trimStartMs: 0, trimEndMs: null, posterTimeMs: null, mute: false, rotation: 0, flipHorizontal: false };

/**
 * "Video bearbeiten" (an Editor; never on a link): Kürzen with two handles over the whole video and "Anfang hier (I)" / "Ende hier (O)", Drehen und spiegeln,
 * Ton entfernen, Titelbild = the frame shown (T) or automatic, back to the original. Every change shows at once in the player; "Fertig" sends the fields that
 * changed (POST /live/media/{id}/video: what is left out keeps its value), "Abbrechen" (or Esc) asks before it drops changes. Times snap to the frames shown.
 * On a phone the sections are segments.
 */
export class VideoEditor {
  constructor({ player, video, id, onSaved, onClose }) {
    this.player = player;
    this.video = video;
    this.id = id;
    this.onSaved = onSaved;
    this.onClose = onClose;
    // a video without a length in its file (a WebM): the handles go by what the browser found
    this.lengthKnown = new AbortController();
    player.video.addEventListener('durationchange', () => { if (!this.video.durationMs) { this.player.setEdit(this.draft, this.duration); this.paint(); } }, { signal: this.lengthKnown.signal });
    this.original = { ...DEFAULT_EDIT, ...video.edit };
    this.draft = { ...this.original };
    this.node = this.build();
    this.segment('trim');
    this.paint();
  }

  /** The length in ms: the detail's, else what the browser found in the file (0 while it is not known). */
  get duration() {
    if (this.video.durationMs) return this.video.durationMs;
    const seconds = this.player.video.duration;
    return Number.isFinite(seconds) ? Math.round(seconds * 1000) : 0;
  }

  get dirty() { return EDIT_FIELDS.some(f => this.draft[f] !== this.original[f]); }

  /** The edit mode goes (its listeners with it). */
  destroy() { this.lengthKnown.abort(); }

  /** Whether unsaved changes may go: none, or the person says so. */
  async mayLeave() {
    return !this.dirty || await window.MatUi.confirm(t('Viewer.DiscardChanges'), { danger: true, ok: t('Viewer.Discard') });
  }

  build() {
    const button = (label, ico, onclick, extra = {}) => el('button', { type: 'button', class: 'mat-btn mat-btn--secondary mat-btn--sm', onclick, ...extra }, icon(ico), el('span', { text: label }));
    this.track = el('div', { class: 'md-vedit__track' });
    this.fill = el('div', { class: 'md-vedit__fill' });
    this.posterMark = el('div', { class: 'md-vedit__poster', title: t('Viewer.Poster') });
    this.startHandle = el('div', { class: 'md-vedit__handle md-vedit__handle--start', role: 'slider', tabindex: '0', 'aria-label': t('Viewer.TrimStart') });
    this.endHandle = el('div', { class: 'md-vedit__handle md-vedit__handle--end', role: 'slider', tabindex: '0', 'aria-label': t('Viewer.TrimEnd') });
    this.track.append(this.fill, this.posterMark, this.startHandle, this.endHandle);
    this.length = el('p', { class: 'md-vedit__length' });
    this.flipButton = button(t('Viewer.Flip'), 'flip', () => this.change({ flipHorizontal: !this.draft.flipHorizontal }), { 'aria-pressed': 'false' });
    this.muteButton = button(t('Viewer.RemoveSound'), 'speaker-off', () => this.change({ mute: !this.draft.mute }), { 'aria-pressed': 'false' });
    this.posterText = el('p', { class: 'md-vedit__hint', 'aria-live': 'polite' });
    this.linkNote = el('p', { class: 'md-vedit__hint md-vedit__link' }, icon('link'), el('span', { text: t('Viewer.LinkTrimmed') }));
    const section = (name, title, ...content) => el('section', { class: 'md-vedit__section', dataset: { segment: name } }, el('h3', { text: title }), ...content);
    const segments = el('div', { class: 'md-vedit__segments', role: 'tablist' },
      ['trim', 'turn', 'sound', 'poster'].map(name => el('button', { type: 'button', role: 'tab', class: 'md-vedit__segment', dataset: { show: name },
        text: t({ trim: 'Viewer.Trim', turn: 'Viewer.RotateFlip', sound: 'Viewer.Sound', poster: 'Viewer.Poster' }[name]), onclick: () => this.segment(name) })));
    const node = el('div', { class: 'md-vedit', dataset: { segment: 'trim' } },
      el('div', { class: 'md-vedit__head' },
        el('h2', { text: t('Viewer.EditVideo') }),
        el('button', { type: 'button', class: 'mat-btn mat-btn--ghost mat-btn--sm', text: t('Common.Cancel'), onclick: () => this.cancel() }),
        el('button', { type: 'button', class: 'mat-btn mat-btn--primary mat-btn--sm', text: t('Viewer.Done'), onclick: () => this.save() })),
      segments,
      section('trim', t('Viewer.Trim'), this.track, this.length,
        el('div', { class: 'md-vedit__row' }, button(t('Viewer.StartHere'), 'chevron-left', () => this.here('start')), button(t('Viewer.EndHere'), 'chevron-right', () => this.here('end')))),
      section('turn', t('Viewer.RotateFlip'), el('div', { class: 'md-vedit__row' },
        button(t('Viewer.RotateLeft'), 'rotate', () => this.change({ rotation: (this.draft.rotation + 3) % 4 })),
        button(t('Viewer.RotateRight'), 'rotate-right', () => this.change({ rotation: (this.draft.rotation + 1) % 4 })),
        this.flipButton)),
      section('sound', t('Viewer.Sound'), this.video.audioCodec ? this.muteButton : el('p', { class: 'md-vedit__hint', text: t('Viewer.NoSound') })),
      section('poster', t('Viewer.Poster'), el('div', { class: 'md-vedit__row' },
        button(t('Viewer.SetPoster'), 'image', () => this.poster()),
        button(t('Viewer.PosterAuto'), 'refresh', () => this.change({ posterTimeMs: null }))), this.posterText),
      el('div', { class: 'md-vedit__foot' }, button(t('Viewer.ResetVideo'), 'restore', () => this.change({ ...DEFAULT_EDIT })), this.linkNote));
    this.drag(this.startHandle, 'start');
    this.drag(this.endHandle, 'end');
    return node;
  }

  segment(name) {
    this.node.dataset.segment = name;
    for (const b of this.node.querySelectorAll('.md-vedit__segment')) b.setAttribute('aria-selected', b.dataset.show === name ? 'true' : 'false');
  }

  /** A change of the draft: shown at once in the player. */
  change(part) {
    this.draft = { ...this.draft, ...part };
    this.player.setEdit(this.draft, this.duration);
    this.paint();
  }

  /** The time of a frame in ms (snapped: the frame shown, else the frame rate). */
  snap(ms) {
    const fps = this.video.frameRate || 30;
    return Math.max(0, Math.round((Math.round((ms / 1000) * fps) / fps) * 1000));
  }

  /** The handles, the length, the cover picture and the buttons as the draft says. */
  paint() {
    const total = this.duration || 1;
    const [start, end] = videoRange(this.draft, this.duration);
    const endMs = Number.isFinite(end) ? end : total;
    const pct = ms => `${Math.min(100, Math.max(0, (100 * ms) / total))}%`;
    this.startHandle.style.left = pct(start);
    this.endHandle.style.left = pct(endMs);
    this.fill.style.left = pct(start);
    this.fill.style.width = pct(endMs - start);
    this.posterMark.style.left = pct(posterMs(this.draft, this.duration));
    this.startHandle.setAttribute('aria-valuetext', clock(start / 1000));
    this.endHandle.setAttribute('aria-valuetext', clock(endMs / 1000));
    for (const [h, v] of [[this.startHandle, start], [this.endHandle, endMs]]) {
      h.setAttribute('aria-valuemin', '0');
      h.setAttribute('aria-valuemax', String(total));
      h.setAttribute('aria-valuenow', String(Math.round(v)));
    }
    this.length.textContent = endMs - start < total ? t('Viewer.Trimmed', clock((endMs - start) / 1000), clock(total / 1000)) : clock(total / 1000);
    this.flipButton.setAttribute('aria-pressed', this.draft.flipHorizontal ? 'true' : 'false');
    this.muteButton.setAttribute('aria-pressed', this.draft.mute ? 'true' : 'false');
    this.posterText.textContent = this.draft.posterTimeMs != null ? t('Viewer.PosterSet', clock(this.draft.posterTimeMs / 1000)) : t('Viewer.PosterAuto');
    const [s, e] = videoRange(this.draft, this.duration);
    this.linkNote.hidden = !(this.draft.mute || s > 0 || (Number.isFinite(e) && e < total));
  }

  /** Anfang/Ende hier: the frame shown. */
  here(which) {
    const ms = this.snap(this.player.frameTime() * 1000);
    this.set(which, ms);
  }

  set(which, ms) {
    const [start, end] = videoRange(this.draft, this.duration);
    const total = this.duration || Infinity;
    if (which === 'start') {
      const limit = (Number.isFinite(end) ? end : total) - 100;
      this.change({ trimStartMs: Math.max(0, Math.min(ms, limit)) });
    } else {
      const value = Math.max(start + 100, Math.min(ms, total));
      this.change({ trimEndMs: value >= total ? null : value });
    }
  }

  /** A handle follows the pointer (and the arrows: a frame, with Shift a second); the player shows the frame there. */
  drag(handle, which) {
    const at = e => {
      const box = this.track.getBoundingClientRect();
      return this.snap(Math.min(1, Math.max(0, (e.clientX - box.left) / box.width)) * (this.duration || 0));
    };
    handle.addEventListener('pointerdown', e => {
      e.preventDefault();
      e.stopPropagation();
      handle.setPointerCapture(e.pointerId);
      this.player.video.pause();
      const move = ev => { const ms = at(ev); this.set(which, ms); this.player.video.currentTime = ms / 1000; };
      const up = () => { handle.removeEventListener('pointermove', move); handle.removeEventListener('pointerup', up); };
      handle.addEventListener('pointermove', move);
      handle.addEventListener('pointerup', up);
    });
    handle.addEventListener('keydown', e => {
      const step = e.shiftKey ? 1000 : 1000 / (this.video.frameRate || 30);
      const [start, end] = videoRange(this.draft, this.duration);
      const now = which === 'start' ? start : (Number.isFinite(end) ? end : this.duration);
      let ms = null;
      if (e.key === 'ArrowLeft' || e.key === 'ArrowDown') ms = now - step;
      else if (e.key === 'ArrowRight' || e.key === 'ArrowUp') ms = now + step;
      else if (e.key === 'Home') ms = 0;
      else if (e.key === 'End') ms = this.duration;
      if (ms === null) return;
      // the keys of a slider stay with it (the viewer would turn the page)
      e.preventDefault();
      e.stopPropagation();
      this.set(which, this.snap(ms));
      this.player.video.currentTime = (which === 'start' ? this.draft.trimStartMs : (this.draft.trimEndMs ?? this.duration)) / 1000;
    });
  }

  /** Titelbild = the frame shown. */
  poster() {
    const ms = this.snap(this.player.frameTime() * 1000);
    this.change({ posterTimeMs: ms });
  }

  /** The keys of the edit mode (asked before the player's): I, O, T, Esc. */
  key(e) {
    if (e.ctrlKey || e.metaKey || e.altKey || e.target.closest?.('input, textarea')) return false;
    switch (e.key) {
      case 'i': case 'I': this.here('start'); return true;
      case 'o': case 'O': this.here('end'); return true;
      case 't': case 'T': this.poster(); return true;
      case 'Escape': this.cancel(); return true;
      case 'ArrowLeft': case 'ArrowRight': return true; // no other photo while editing
      default: return false;
    }
  }

  async cancel() {
    if (!(await this.mayLeave())) return;
    this.player.setEdit(this.original, this.duration);
    this.onClose(null);
  }

  /** Fertig: the fields that changed (what an app changed meanwhile in the others stays). */
  async save() {
    const change = {};
    for (const f of EDIT_FIELDS) if (this.draft[f] !== this.original[f]) change[f] = this.draft[f];
    if (!Object.keys(change).length) { this.onClose(null); return; }
    try {
      const detail = await request('POST', `/live/media/${this.id}/video`, change);
      this.onClose(detail);
      this.onSaved(detail);
    } catch (e) {
      window.MatUi?.toast?.(e.body?.error || t('Grid.Failed'), { tone: 'danger' });
    }
  }
}

/**
 * A download that is made first (the edited MP4, or the whole video as one): asked for with a range of one byte as often as the server says, its progress
 * in a line over the stage, then fetched as a file. A link gets it only when it allows downloads (the server says so).
 */
export async function downloadRendered(url, stage) {
  const line = el('div', { class: 'md-render', role: 'status', 'aria-live': 'polite' });
  stage.append(line);
  const started = Date.now();
  try {
    for (;;) {
      let response;
      try {
        response = await fetch(url, { headers: { Range: 'bytes=0-0' }, credentials: 'same-origin', cache: 'no-store' });
      } catch {
        await new Promise(r => setTimeout(r, 3000));
        continue;
      }
      if (response.ok && response.status !== 202) {
        const a = el('a', { href: url, download: '' });
        document.body.append(a);
        a.click();
        a.remove();
        return;
      }
      if (response.status === 202) {
        const state = await response.json().catch(() => ({}));
        line.textContent = t('Viewer.Rendering', state.phase === 'convert' ? state.progress || 0 : 0);
        if (Date.now() - started > 30 * 60 * 1000) { window.MatUi?.toast?.(t('Viewer.VideoTakesLong'), { tone: 'warning' }); return; }
        await new Promise(r => setTimeout(r, Math.max(1, Number(response.headers.get('Retry-After')) || 2) * 1000));
        continue;
      }
      window.MatUi?.toast?.(response.status === 503 ? t('Viewer.VideoUnreachable') : t('Viewer.RenderFailed'), { tone: 'danger' });
      return;
    }
  } finally {
    line.remove();
  }
}
