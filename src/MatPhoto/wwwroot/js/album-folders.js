/* MatPhoto: the place of an album on its page Albums/Edit is chosen in the picker of the albums ("Liegt in"; the last entry makes a new folder by its name), and the
   hint "The folder is called … and lies in NAS / 2023" follows what is chosen and typed: the name the date and the title, the place the storage and the folder –
   the whole path the save makes, never a new place beside an old name. */
import { pickAlbum } from './album-picker.js';
import { t } from './util.js';

(function () {
  var button = document.querySelector('[data-place]');
  if (!button) { return; }
  var form = button.closest('form');
  var input = form.querySelector('input[name="ParentFolder"]');
  var offered = form.querySelector('input[name="ParentFolderOffered"]');
  var storages = JSON.parse(button.getAttribute('data-storages') || '{}');
  var place = document.querySelector('[data-album-place]');
  var name = document.querySelector('[data-album-name]');
  var date = document.getElementById('Date');
  var title = document.getElementById('Title');
  var radios = document.querySelectorAll('input[type="radio"][name="StorageId"]');
  var months = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
  var days = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];

  function storage() {
    var chosen = document.querySelector('input[type="radio"][name="StorageId"]:checked');
    return chosen ? chosen.value : Object.keys(storages)[0] || '';
  }

  /* the folder chosen (its parts trimmed, empty: the top) on the button, and after the name of the storage in the hint – as the page writes it */
  function show() {
    var folder = input.value.replace(/\\/g, '/').split('/').map(function (part) { return part.trim(); })
      .filter(function (part) { return part.length > 0; }).join('/');
    button.querySelector('[data-place-text]').textContent = folder || t('Albums.Top');
    if (place) { place.textContent = folder ? (storages[storage()] || '') + ' / ' + folder : storages[storage()] || ''; }
  }

  function set(folder, wasOffered) {
    input.value = folder;
    offered.value = wasOffered ? 'true' : 'false';
    show();
    return null;
  }

  button.addEventListener('click', function () {
    var album = Number(button.getAttribute('data-album')) || null;
    pickAlbum({
      title: t('Albums.PlaceTitle'), top: true, folder: true,
      ask: { for: 'place', storage: Number(storage()), album: album },
      choose: function (choice) { return Promise.resolve(choice.top ? set('', true) : choice.folder ? set(choice.folder, false) : set(choice.path, true)); }
    }).then(function () { button.focus(); });
  });

  function pad(value, width) {
    var text = String(value);
    while (text.length < width) { text = '0' + text; }
    return text;
  }

  /* a day (2023-11-09) in the pattern of the installation, as .NET writes it: yyyy, yy, MM, M, MMM, MMMM, dd, d, ddd, dddd; the rest as it is (. - _ space) */
  function formatDate(iso, format) {
    var m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(iso);
    if (!m) { return ''; }
    var y = Number(m[1]), mo = Number(m[2]), d = Number(m[3]);
    var weekday = new Date(Date.UTC(y, mo - 1, d)).getUTCDay();
    return format.replace(/y+|M+|d+/g, function (token) {
      var n = token.length;
      if (token[0] === 'y') { return n <= 2 ? pad(y % 100, n) : pad(y, n); }
      if (token[0] === 'M') { return n <= 2 ? pad(mo, n) : n === 3 ? months[mo - 1].slice(0, 3) : months[mo - 1]; }
      return n <= 2 ? pad(d, n) : n === 3 ? days[weekday].slice(0, 3) : days[weekday];
    });
  }

  /* a title as every file system takes it (AlbumNames.Clean): no forbidden characters, one space at a time, no dot or space at the end, at most 120 characters */
  function clean(text) {
    var cleaned = text.replace(/[\\/:*?"<>|\x00-\x1F]/g, ' ').replace(/\s{2,}/g, ' ').trim().replace(/[. ]+$/, '');
    if (cleaned.length > 120) { cleaned = cleaned.slice(0, 120).replace(/[. ]+$/, ''); }
    return cleaned;
  }

  /* the name of the folder after the save (AlbumNames.NameFor): its own while the date and the title are those it has, else the date and the title */
  function naming() {
    if (!name) { return; }
    var day = date ? date.value : '';
    var text = title ? title.value : '';
    if (name.hasAttribute('data-folder') && day === (name.getAttribute('data-date') || '') && text.trim() === (name.getAttribute('data-title') || '')) {
      name.textContent = name.getAttribute('data-folder');
      return;
    }

    var prefix = day ? formatDate(day, name.getAttribute('data-format') || 'yyyy.MM.dd') : '';
    var cleaned = clean(text);
    name.textContent = prefix && cleaned ? prefix + ' ' + cleaned : prefix || cleaned;
  }

  /* another storage has other folders: its top */
  radios.forEach(function (radio) { radio.addEventListener('change', function () { set('', true); }); });
  [date, title].forEach(function (field) {
    if (field) {
      field.addEventListener('input', naming);
      field.addEventListener('change', naming);
    }
  });
  show();
  naming();
})();
