/* MatPhoto: the folder field of an album (Albums/Edit) suggests the folders of the storage chosen above it (the page writes a datalist per storage, which names
   the storage), and the hint "The folder is called … and lies in NAS / 2023" follows what is typed: the name the date and the title, the place the storage chosen
   and the folder typed – the whole path the save makes, never a new place beside an old name; the form says whether the folder sent is one of the suggestions. */
(function () {
  'use strict';
  var input = document.getElementById('ParentFolder');
  if (!input) { return; }
  var place = document.querySelector('[data-album-place]');
  var name = document.querySelector('[data-album-name]');
  var date = document.getElementById('Date');
  var title = document.getElementById('Title');
  var radios = document.querySelectorAll('input[type="radio"][name="StorageId"]');
  var list = input.getAttribute('list');
  var months = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
  var days = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];

  function follow() {
    var chosen = document.querySelector('input[type="radio"][name="StorageId"]:checked');
    if (chosen) {
      list = 'album-folders-' + chosen.value;
      input.setAttribute('list', list);
    }

    show();
  }

  /* the folder as typed, its parts trimmed ("/" and empty: the top), after the name of the storage – as the page writes it */
  function show() {
    if (!place) { return; }
    var data = list ? document.getElementById(list) : null;
    var storage = data ? data.getAttribute('data-storage') || '' : '';
    var folder = input.value.replace(/\\/g, '/').split('/').map(function (part) { return part.trim(); })
      .filter(function (part) { return part.length > 0; }).join('/');
    place.textContent = folder.length ? storage + ' / ' + folder : storage;
  }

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

  /* when the form is sent: whether the folder is one of the suggestions of the storage chosen – a folder that was there when the page was made; gone by the
     time of the save (a move or a trash of another person), the server does not make it again at its old place */
  var offered = input.form ? input.form.querySelector('input[type="hidden"][name="ParentFolderOffered"]') : null;
  if (offered) {
    input.form.addEventListener('submit', function () {
      var data = list ? document.getElementById(list) : null;
      var value = input.value;
      offered.value = data && Array.prototype.some.call(data.options, function (option) { return option.value === value; }) ? 'true' : 'false';
    });
  }

  radios.forEach(function (radio) { radio.addEventListener('change', follow); });
  input.addEventListener('input', show);
  [date, title].forEach(function (field) {
    if (field) {
      field.addEventListener('input', naming);
      field.addEventListener('change', naming);
    }
  });
  follow();
  naming();
})();
