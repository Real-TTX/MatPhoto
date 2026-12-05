/* MatPhoto – the player of a video in the viewer.
   The poster at once, then the way the server names (the detail's video.play): the original where it plays in this browser (direct; browser when canPlayType
   knows its codecs), else the rendition MatPhoto makes – while it is made a ring with how far it is (a GET of the play address with a range of one byte, every
   second: 202 says how far, 206 that it is there, 422 that it failed). A video the browser cannot play after all asks for a rendition (?r=1); only when that
   fails too it says so, with the download. An own bar instead of the browser's: play, time, timeline, sound, speed, loop, picture in picture, full screen; it
   hides 2.5 s into playing and comes back when the pointer moves or a control gets the focus. Keys (from the viewer): Space/K, J/L ±10 s, , and . a frame,
   Home/End, M, Shift+F. */
import { t, el, icon, lang } from './util.js';

const SPEEDS = [0.5, 0.75, 1, 1.25, 1.5, 2];
const sound = { muted: sessionStorage.getItem('md-video-muted') === '1', volume: Number(sessionStorage.getItem('md-video-volume') || 1) };

/** 0:06, 12:40, 1:02:03 */
export function clock(seconds) {
  const s = Math.max(0, Math.floor(Number.isFinite(seconds) ? seconds : 0));
  const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), r = String(s % 60).padStart(2, '0');
  return h ? `${h}:${String(m).padStart(2, '0')}:${r}` : `${m}:${r}`;
}

export class VideoPlayer {
  /** poster: the address of the preview; download: the address of the original to download, or null (a link without downloads). */
  constructor({ poster, download }) {
    this.download = download;
    this.alive = true;
    this.timer = 0;
    this.idle = 0;
    this.rendition = false;
    this.poster = el('img', { class: 'md-player__poster', alt: '', src: poster || null, draggable: 'false', hidden: !poster });
    this.video = el('video', { class: 'md-player__video', playsinline: true, preload: 'metadata', hidden: true });
    this.video.muted = sound.muted;
    this.video.volume = Math.min(1, Math.max(0, sound.volume));
    this.wait = el('div', { class: 'md-player__wait', role: 'status', 'aria-live': 'polite', hidden: true },
      el('div', { class: 'md-player__ring', 'aria-hidden': 'true' }), el('p', { class: 'md-player__wait-text' }), el('p', { class: 'md-player__wait-more' }));
    this.note = el('div', { class: 'md-viewer__note md-player__note', role: 'alert', hidden: true });
    this.bar = this.controls();
    this.node = el('div', { class: 'md-player' }, this.poster, this.video, this.wait, this.note, this.bar);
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
    v.addEventListener('loadedmetadata', () => { this.seek.max = String(v.duration || 0); this.sync(); });
    v.addEventListener('timeupdate', () => this.sync());
    v.addEventListener('durationchange', () => { this.seek.max = String(v.duration || 0); this.sync(); });
    v.addEventListener('play', () => { this.sync(); this.rest(); });
    v.addEventListener('pause', () => { this.sync(); this.wake(); });
    v.addEventListener('ended', () => { this.sync(); this.wake(); });
    v.addEventListener('volumechange', () => {
      sound.muted = v.muted;
      sound.volume = v.volume;
      sessionStorage.setItem('md-video-muted', v.muted ? '1' : '0');
      sessionStorage.setItem('md-video-volume', String(v.volume));
      this.sync();
    });
    v.addEventListener('error', () => this.failed());
    this.seek.addEventListener('input', () => { v.currentTime = Number(this.seek.value); this.sync(); });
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
    const now = clock(v.currentTime), all = clock(v.duration);
    this.time.textContent = `${now} / ${all}`;
    this.seek.value = String(v.currentTime || 0);
    this.seek.setAttribute('aria-valuetext', t('Viewer.TimeOf', now, all));
    this.seek.style.setProperty('--md-seek', `${v.duration ? (100 * v.currentTime) / v.duration : 0}%`);
    const silent = v.muted || v.volume === 0;
    this.muteButton.setAttribute('aria-pressed', silent ? 'true' : 'false');
    this.muteButton.setAttribute('aria-label', silent ? t('Viewer.Unmute') : t('Viewer.Mute'));
    this.muteButton.title = this.muteButton.getAttribute('aria-label');
    this.muteButton.querySelector('use')?.setAttribute('href', silent ? '#mat-i-speaker-off' : '#mat-i-speaker');
    this.volume.value = String(silent ? 0 : v.volume);
    this.speedButton.textContent = `${String(v.playbackRate).replace('.', lang() === 'de' ? ',' : '.')}×`;
    this.loopButton.setAttribute('aria-pressed', v.loop ? 'true' : 'false');
  }

  act(name) {
    const v = this.video;
    switch (name) {
      case 'play': if (v.paused || v.ended) v.play().catch(() => {}); else v.pause(); break;
      case 'mute': v.muted = !(v.muted || v.volume === 0); if (!v.muted && v.volume === 0) v.volume = 1; break;
      case 'speed': v.playbackRate = SPEEDS[(SPEEDS.indexOf(v.playbackRate) + 1) % SPEEDS.length] || 1; this.sync(); break;
      case 'loop': v.loop = !v.loop; this.sync(); break;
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
    v.currentTime = Math.min(v.duration || 0, Math.max(0, v.currentTime + direction * step));
  }

  /** The keys of a video (the viewer asks first); true when it was one. */
  key(e) {
    if (this.video.hidden || e.ctrlKey || e.metaKey || e.altKey) return false;
    // a button with the focus does what it says itself
    if ((e.key === ' ' || e.key === 'Enter') && e.target.closest?.('button, a')) return false;
    const v = this.video;
    switch (e.key) {
      case ' ': case 'k': case 'K': this.act('play'); break;
      case 'j': case 'J': v.currentTime = Math.max(0, v.currentTime - 10); break;
      case 'l': case 'L': v.currentTime = Math.min(v.duration || 0, v.currentTime + 10); break;
      case ',': this.frame(-1); break;
      case '.': this.frame(1); break;
      case 'Home': v.currentTime = 0; break;
      case 'End': v.currentTime = v.duration || 0; break;
      case 'm': case 'M': this.act('mute'); break;
      case 'F': if (e.shiftKey) this.act('full'); else return false; break;
      default: return false;
    }
    this.wake();
    return true;
  }

  /** Whether it plays now (the slideshow waits for its end). */
  get playing() { return !this.video.hidden && !this.video.paused && !this.video.ended; }

  // ---- the way into the browser ------------------------------------------------------------------------------------------------

  /** Starts with the video of the detail (null: the server sent nothing – the original as before). */
  start(info, original) {
    this.fps = info?.frameRate || 0;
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
    this.video.pause();
    this.video.removeAttribute('src');
    this.video.load();
    if (document.pictureInPictureElement === this.video) document.exitPictureInPicture().catch(() => {});
  }
}

