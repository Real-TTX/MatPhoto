/* MatPhoto: the menu of an album ("Zusammenführen mit …"), and what the page before said (util.js shows it). */
import { mergeAlbum } from './album-picker.js';

const merge = document.querySelector('[data-album-merge]');
merge?.addEventListener('click', () => mergeAlbum(Number(merge.dataset.albumMerge), merge.dataset.name, Number(merge.dataset.count) || 0, merge.dataset.shared === '1'));
