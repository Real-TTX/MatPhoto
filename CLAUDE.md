# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code: update it whenever architecture, interfaces or conventions change.

## What MatPhoto is

A photo library in the browser (like the photo apps people know) that leaves the photos where they are: on **storages** – folders of the server (bind mounts of a
NAS below `/storage`) and shares over **SMB, WebDAV, SFTP, FTP** (the providers of MatFile/MatDrive). A storage that is a *library* is **scanned** (sync, every
`ScanIntervalMinutes`, and after an import – its new files first, so its albums open at once; one of the size of a photo already known may be that photo, moved, and waits for the listing of all right after): every folder with photos or videos is an **album** – the album IS the folder, its name is human readable (`2023.11.09 Hochzeit Julius`, the
pattern `AlbumDateFormat`), renaming the album renames the folder, and albums lie in albums by their folders (an album moves into another one). **Lists** (`Collection`) link photos of any album for a project, links only. **Shared links** (`Share`, `/s/{token}`) show one album or list to people without an account. Thumbnails and previews
are made once (ImageMagick via Magick.NET: JPEG, HEIC, PNG, WebP, AVIF, TIFF, RAW; ffmpeg for videos) and kept in the **cache**: the data volume or a folder of a
storage (the NAS), keyed by the content hash. **Explore** makes automatic albums: places (offline reverse geocoding with GeoNames, `Resources/Geo`), types
(videos, screenshots, selfies, panoramas, Live Photos, animations, RAW, no date, no place), years, cameras. **Duplicates**: the same file (SHA-256) and similar pictures
(64-bit dHash). The **smart import** (upload or a folder of a storage) reads every file, marks duplicates and suggests albums by time, place and source folder; the
person checks the names and MatPhoto copies or moves the files into folders. Every library has an **import folder** (`Imports`, never scanned): web uploads and the
**backups of phones** (MatPhoto for iOS, `docs/DEVICE-BACKUP.md`) lie there on the storage until the smart import sorts them into albums (moving within the storage).
Nothing is ever deleted for good: "delete" moves into `.matphoto-trash/` of the storage.
**Videos** play in every browser: what no browser plays (the 3GP of an old phone, AVI, WMV, MTS …) is converted by ffmpeg into an MP4 kept in the cache, in the
background after a scan or at once when somebody plays it; the viewer has a player of its own.

Part of the Mat family on **MatPlatform 2.4** (MatDesign `docs/APP-MODEL.md`): MatPhoto **consumes** `identity.oidc` (sign-in through **MatIdentity**) and
`mail.smtp` (**MatSMTP**) and `image.edit` (**MatPixel**: "In MatPixel öffnen" in the viewer), all optional; it **contributes** the launcher Photos (quick actions Import, Albums, Explore, Favourites) and two admin widgets. **People**:
faces are found and grouped into people on the server itself (YuNet + SFace of the OpenCV model zoo with ONNX Runtime, CPU only; off until an administrator switches
it on); the names are MWG face regions in the sidecars, shared with ThixPhoto, Lightroom and digiKam (`PeopleSidecars`, `docs/APP-API.md`). Other AI features are not part of it yet. **Apps**: the desktop app **ThixPhoto** works on MatPhoto libraries through the API for apps
(`/api/apps/v1`, device sign-in, bearer tokens; contract: ThixPhoto's `docs/MATPHOTO-API.md`, notes in `docs/APP-API.md`), and so does the iOS app
**MatPhoto for iOS** (repository MatPhotoMobile) with its additions (the heart, the people, the smart import of a storage folder, Explore, the backup of the phone: `docs/APP-API.md` "MatPhoto for iOS"). **Marks** (stars, pick/reject,
colour, keywords, title, caption) and a non-destructive **development** live in the XMP sidecar beside each file and are shown, set and filtered in the web too.

Stack: ASP.NET Core on **.NET 10**, C#, **Razor Pages**, EF Core + **PostgreSQL**, the **MatUi** toolkit of MatDesign (`wwwroot/matui`, release **0.13.0**,
bundled from `origin/main`: never edit by hand), plain JavaScript ES modules without a build step. Magick.NET (ImageMagick), MetadataExtractor (EXIF/XMP/QuickTime),
ffmpeg/ffprobe in the image, SMBLibrary, SSH.NET, FluentFTP. Docker-first. Web port **4830** (pgAdmin 4831, local Postgres 4832). UI languages: English and German
(catalog in `Resources/Texts/*.json`, German with "du"). Accent: orchid `#b81f8a` (white text 5.8:1).

## Build / run / test

- **Build:** `dotnet build MatPhoto.slnx` (SDK 10, `global.json`). Expected: 0 warnings, 0 errors.
- **Tests:** `dotnet test`. Database tests run when `MATPHOTO_TEST_DB` is set (an administrator connection string, e.g.
  `Host=localhost;Port=4832;Username=matphoto;Password=matphoto;Database=postgres` while the local stack runs); each test creates, migrates and drops a database of its own.
  `LibraryDbTests`: the places in the language of the person (Explore's cards and their scopes, the viewer's line and its link, German and English; the search
  by "München", "münch", "Bayern", "Deutschland", "Venetien" in either language; a country spelt otherwise by another dump still one card; nothing stored
  changed; the suggestions of the search – "Mailand", "mail", "Milan" suggest Milan as "Mailand"/"Milan" keyed and linked `place:IT/Milan`, none for another
  person –; the viewer's "Wien, Österreich" and "Vienna, Austria" of a region named as its town), scan, visibility, moves, album rename and trash, albums inside albums (a move into another album with its photos and albums, name and place
  in one save, the refusals and their fields – a folder of that name in another folder named with the folder and the name, the apps' text unchanged –, the top of a storage stays, the apps' rename is the same move, an emptied year folder goes and a folder with
  anything in it stays and so does one where another storage begins, the list at the top and a search of all, the page of an album with its crumbs and the
  albums inside, the folder suggestions, the year filter – a photo of that year, a print of 1962 in an album of 2023 offers 1962 and none of the years between –
  and the number of photos of everything in an album, the place unchanged saved without a look at the storage, a folder taken as the storage spells it –
  two spaces, another case – and the next scan finding every album, nothing into a folder the storage excludes – web and apps –, no change of case onto another
  album, no new album and no trash or move of a record the storage spells in another case, a dated title of 110 characters – the apps reach it by its path –,
  a move the storage refuses leaves no folder made for it, one the database cannot save puts the folder back, one the person leaves is finished, a move while a
  scan lists loses no record, no move onto the records of a folder gone outside MatPhoto, an album named by its date alone moves and a save keeps the name it
  has, an album with an emoji and an album inside moves into a folder a Mac named – `ü` as `u` and its dots – typed on a keyboard, the photos of an album with
  albums inside shown before a scan counts them, a trashed album without photos of its own comes back with the albums in it – records, description, the empty
  one with its folder – and a photo put back comes into its album where a move put it, a photo trashed while its album moves goes into the trash from where the
  move put it, one put back or moved by an app while its album moves goes from or comes into where the move put it, a new album where a move put one meanwhile
  is refused – web and apps –, a photo a scan reads while its album moves gets no second record at the old place, a photo moved on the NAS keeps its record when
  MatPhoto changes its new folder while a scan reads it, and when MatPhoto changes its new or its old folder while a scan lists (none deleted, none made twice),
  a trash, a restore and a move of photos hold the storage for one photo at a time (an upload or a new album meanwhile waits for one photo, not for all), a
  photo put back brings back only the albums its trash took – not an album trashed on its own before,
  not the old record of a folder the NAS renamed `kai` → `Kai`, whose place in the trash folder is the folder with photos of the trash on Windows and SMB –, a
  move of a new album leaves what an old album of its path took into the trash where it was (put back, it brings back the old album), also an album trashed
  on its own in the old one before it, and an album takes an album trashed in it along to the place of an album trashed later and on from there, an older
  album moved onto the place of a trashed album and on leaves what that one trashed on its own where it was (put back, its photo comes back there), a trash or
  a move of an album that waited for a move of the album it lies in goes from where that move put it (a rename of the apps, which sends the folder it read, is
  renamed in that album where the move put it, never pulled out into the old place made again), a move into an album that moved meanwhile follows it – web
  and apps, also into a plain folder in it, also with the folder typed in another case, also when that move committed after the request read its album and
  before it looked at the folder or between two levels of that look (a folder beside the album in the album both lie in goes where that album went, never made
  again at the top or in an album above that stayed; the apps get no 500) – and one into an album trashed meanwhile is refused with nothing made at its old
  place, a save of an edit page made before a move of the album is refused and the person chooses again, and so is a folder the page offered that a move
  or a trash took away since (web, a new album too), a
  scan writes its new records a part at a time (a change meanwhile waits for one part, not for all, and what it touched gets no record of that scan), an
  upload, a restore or a photo moved into an album while a scan writes or reads leaves none of the photos of the NAS in it out, a
  trash lets go of each photo once saved, and one the person leaves is finished with the numbers of its albums, a
  folder where another storage begins by another name of the NAS or through a link stays, and so does one where it may begin in the home of an SFTP/FTP account),
  the import folder (never scanned – no album, no move, not in the folder picker of the import –, a folder nobody owns offered to an administrator alone,
  left alone by an import of the library in place, its folders grouped by time and place and moved, the folders left empty gone; a web upload into it – on the
  storage at once with its sidecar and the time of the device, the same folder the same day, waiting after its import left a file and `(2)` then, nobody
  else's, chosen again and gone with its record –, the data volume for a library without one; named anew with its records and switched off),
  duplicates, lists, shared links (what a link shows, expiry, withdrawal), an import with the sidecars – own, Lightroom's in another case – and the times of
  the files (copied; moved: the sidecars leave the source; an upload with a sidecar of its folder and the time of the device), people (grouping – a person of two people and a person twice grouped anew once, the larger part keeping its number, a named one as it is –, naming, joining, "not this person", forgetting; names through the
  sidecars both ways: regions ThixPhoto wrote read by the scan, a face the grouping puts to a named person named in its sidecar, a name given in MatPhoto in
  every sidecar of the person with the regions of others kept, a star of the web keeping them, a name another app took away leaving the face without it). `RawTests`: every RAW extension is handed to LibRaw by its name; `Probe` with `MATPHOTO_RAW_PROBE=<folder of RAW files>` writes their previews into `out/` (size, time, brightness). `LibraryTests`: the places with their German names (`GeoPlaces`: München/Munich, Bayern, Deutschland, a town without one – Bussolengo –, a stored name
  two towns share with two German names as stored, English unchanged, a name GeoNames does not know as stored, the German names to search; the German name of
  today – Liberec, Esztergom, Olomouc, Pskow, "Kastilien und León", "Niedersachsen" –, never one in plain letters – Lanús, Mayagüez – and the stored name with
  the letters it lacks only where they are German – Meißen, Ibbenbüren; Ukmerge, Quebec as stored –, the fixes – Holubivka, Haltern am See, Sankt Augustin,
  Nouvelle-Aquitaine –; no word of an administration – Rødovre, Iloilo, Macerata, Ibiza, East Brunswick, "Mexiko-Stadt" kept; the regions Wien, Lissabon,
  Berlin, Aichi, Antioquia, Thimphu, Machakos, "Nghệ An Province" as stored, "Karlsbader Region", "Oblast Kiew" beside "Stadt Kiew", "Oblast Moskau" –, no
  ancient name or other place – Akhisar, Aydın, Xincheng, Qingnian, Gubin, Siwa –; no other spelling of the stored name, a test per rule – punctuation
  (Saint-Louis, King's Lynn, Lee's Summit, Sharm el-Sheikh, Montecatini-Terme; Sankt Petersburg, St. Pölten, St. Gallen kept), more words (Sutton Coldfield,
  Uccle, Wil, Montreuil, Palma, Mestre, Kushiro, the region Hamburg; Biel, Vitoria kept), marks (Osaka, Kyoto, Cadiz, Lankaran, Ciriè, Chisinau; Brügge,
  Namür, Meißen kept), the countries German renames no towns of (Meerut, Hoi An, Kaneohe, Acapulco de Juárez, Kalgoorlie, Waikato Region; Neu-Delhi,
  Mexiko-Stadt, Ho-Chi-Minh-Stadt, Kalifornien, Schottland, Neufundland und Labrador of the fixes), the doubtful ones fixed (Oświęcim – "Auschwitz" finds no
  town –, Baltiysk, Zelenogradsk, Lüshun, Samarkand, Bengasi, the regions of Gomel, Nairobi and Zhetysu as stored, Zentraljava) –, the German names German
  really says (München, Mailand, Rom, Lüttich, Brügge, Genf, Neuenburg, Siders, Straßburg, Nizza, Teheran, Täbris, Tokio, Kairo, Bagdad, Jaroslawl,
  Schytomyr, Petach Tikwa, Sankt Petersburg, Mexiko-Stadt, Neu-Delhi, Ho-Chi-Minh-Stadt, Etschmiadsin, Palmyra, Gallipoli); Bludenz and Vitebsk kept from the older dump; the line of the viewer – "Wien, Österreich", "Vienna, Austria", "Warna, Bulgarien",
  "Luxemburg" –) and the import
  naming its albums in German ("2026.05.03 München", the country when no town is near; the place stored as GeoNames names it), the edit page moves an album only when "Liegt in" was changed, a save keeps the name of the folder while its date and title stay, a path of the apps of any length a dated title makes and no part too long for a file system (more than 255 characters, or more than 120 and 255 bytes in UTF-8: 400, not the storage's 500), the line of an album in the suggestions of the search ("in Urlaube"), the card of an album says the number before the dates, a scan keeps the places changes touched while it runs however long it reads (`LibraryChanges`; a folder whose album record a change made covers only that record), names, dates, places, scopes, the import suggestion, dHash,
  the indexer with a real JPEG. `TextCatalogTests` checks every text key of the server code and of the scripts (`t('Grid.X')` → `Js.Grid.X`) in English and German,
  and that every text with a number (`Text.N`, `L.N`, `tn`) has its singular `.One` ("1 Datei"; the number written as the language writes it).
  `StorageRemoteTests` run against real SFTP/SMB/FTP/WebDAV servers when `MATPHOTO_TEST_STORAGES` is set (see the class).
  `AppApiTests.Backup.cs`: no photo of a backup lost or called backed up when it is not (a file gone, a share not mounted, a library removed or only seen,
  two devices, a copy that breaks off, a full disk, an import renamed, trashed or stopped underneath).
  `AppApiTests`: every endpoint of the API for apps against its contract (MatPhoto in memory, answers read with the shapes and JSON options of ThixPhoto's
  client), the sign-in of a device, 401/403/404, sidecars written and read by the scan, the trash, uploads (`contentHash` = SHA-256 of the
  file; a sidecar sent with it – Adobe's name – written as `<file>.xmp` with its marks and development in the answer and a scan agreeing; a duplicate answers
  the photo there with `X-MatPhoto-Duplicate: true` and writes nothing, `duplicates=keep` writes `(2)`; a sidecar that is no XMP, has a DTD or is over 2 MB: 400), collections, the filter of the web, the new develop
  tools (stored, another key; an older client without them keeps its key and erases none of them; a star keeps the development; a field named twice, far
  too many names or JSON that is no text: 400), every sidecar read again once after the reader learnt more (`XmpSidecar.ReaderVersion`; at the start such a
  library is scanned whatever its interval and stays due until none is left – after a failed or incomplete scan 5, 15, 60 minutes later, then hourly, at
  most 5 scans; a lock is read again, the storage gone while the sidecars are read fails the scan; every failed read of an outdated sidecar – a lock, an error,
  no permission, gone since the listing – is counted, a read in between starts again, three in a row make it read but unconfirmed (`developRead` false) until
  a scan or one photo reads it, and no start waits for it; pages and the change feed read no file, one photo (`GET media/{id}`) is read first – any error
  answers the record with `developRead` false, a change made meanwhile wins, a photo trashed or become a Live Photo's video meanwhile is 404 –, a copy pasted
  erases nothing), the key of a broken sidecar's development follows the engine, the start makes every key again once per `DevelopSettings.KeyRevision` (also
  in the trash; a restore too), a new key comes through the change feed with another version, `pictureVersion` changes with the pictures and never with the
  marks, a developed picture that cannot be made now is answered undeveloped with `X-MatPhoto-Picture: undeveloped` and `no-store` (API and link), a RAW with
  only Lightroom's colour noise reduction 25 is not developed. The iOS app's additions, read with its shapes: the heart (`favorite` in every Media, set and taken
  away – a Viewer too –, the `version` unchanged, in the change feed of the account and of the others with their own heart, the web's heart too, back from the
  trash with it, 400 on `favorite`, 404), the people (the list – named first, the hidden ones only with `?hidden=true`, `[]` while the recognition is off, only
  on the photos the account sees –, one, its photos newest first with their libraries, the picture of a face and its 404 for a photo the account may not see,
  the faces of a photo with their boxes, a name and hidden – a Viewer may, a name left out stays, the name of a person the account sees no face of 403 with
  nothing changed, a name joining two answers the one that remains, 400 on `name`/`hidden` –, a face named, "nobody to name"), the import (a folder of a
  storage with real files: sources and targets – 403 without a library to import into –, the folders, the refusals of the start on their fields, the analysis
  to the review with its groups, duplicates and album choices, the thumbnail, the refusals of the decision on `target.library`, `target.folder`, `group:<id>`
  and `groups`, saved, then started into an album there and a new one, the run to done with the files moved, 409 for a decision or a cancel while it runs, a
  cancelled import, the history newest first with the folder and the library of each import, another account's 404) and Explore (the cards with their covers – the 48 towns and 24 cameras with the most photos, every one with `?all=true` –, the words of a place in German
  – "München", "Deutschland" – with the scope as stored, `place:DE/Munich`, which finds its photos –, the people while the recognition is on, the
  photos of a year, a camera, a type, the favourites and a person newest first, 400 on `scope` for albums, lists, searches and what cannot be read), the rejected
  photos (`marks.rejectedAt` set by the server through `PUT …/marks` – one the body sends, also of another type, ignored, no 400 –, in the sidecar, the version
  and the change feed, gone with the flag; `rejectedTrashDays` of a library; Explore and its photos without them, `media` with them, `explore/media?scope=rejected`
  newest first) and the
  backup of a device (the header X-Mat-Device – 400 `device` without it –, the device made at its first call and kept by its id after a new sign-in, another
  person's of the same id another and invisible, `PUT`/`PATCH` and their 400/403/404/409 on their fields with nothing changed; `files` stored once – hashed,
  `YYYY/YYYY.MM` in the person's zone, the time of the file, `(2)`, the video of a Live Photo under the photo's base name, `there` for a photo of the library
  and for a waiting twin, a retry the same item –, its refusals, 409 without a library, 403 for a Viewer; `known` by the ids, by the hash in any case and the
  size, a second app of the person, nothing for another person, its 400s; the waiting files newest first a page at a time, their thumbnails and 404s;
  `discard` into the trash, `there` and never written again; removing a device with its folder kept – disconnected, waiting under `import/waiting`; `import/waiting`;
  `sort` → review → moved into its album within the storage, the device folder kept and its month folders gone, `imported` with its photo after a scan, the
  400/409s; the automatic sorting – not before 30 minutes, once, decided as suggested, `automatic` in the history); sorting in the review (15.12.2026): a file
  skipped or its album switched off or unreadable stays in the device folder, `waiting` (backup/waiting, import/waiting), with `SkippedDate` – the automatic
  sorting leaves it, a person's sort takes it –, an unreadable file of an automatic import once; `move`/`merge` (dates, place and reason anew – the place and a file's `city` in German, "München", stored "Munich" –, names kept, a
  new album after the album of the first file – named in German without a name: "2026.12.01 München" –, empty albums gone, positions, own fates kept, the refusals on `items`/`group`/`into`, 404, 409), the preview,
  `reopened` (backup/sort, POST import) and `review`/`held` (`LibraryDbTests`: an upload left unfinished is listed with its state and analysed by itself half
  an hour after its last file, not before); the fixes – a cancel during the analysis wins, *Alle verwerfen* leaves a file kept or skipped in the same
  request, a run failing halfway settles what it moved, an album of another library on the backup item and in `FileAsync`, a refused decision saves nothing,
  the album chosen offered, duplicates alone finished, no skip into the data volume; an automatic run failing halfway leaves what it did not reach to the
  next automatic sorting (only the unreadable file to the person), a discard the trash refuses (a locked share) waits for the person, a review skipping
  every album of an import folder runs ("0 importiert"; nothing chosen of another folder still refused) and a photo imported out of an album skipped is
  imported (its album named), a decision waits for a cancel or a merge holding the import and a cancel for a start – none overwrites the other, no 500;
  the analysis names its albums in the language of the person ("Ohne Datum" for a person with German from a server that speaks English; an account that
  follows the browser: the web's when the import started, the automatic sorting: the last import's; a new album of a move the same, whatever the request speaks).
  `BackupSortTests`: the backup of a phone on its way into albums – portions, years, a restart in the middle, never a photo lost, doubled or apart from its
  video –, the review by the API and by its page (a Live Photo as one, a review changed elsewhere refused with nothing saved, any album by its path, a folder
  that cannot be made, 400 albums with 7,000 files saved, merged and imported), a favourite and the albums of the phone.
  `AppApiTests.Pixel.cs`: "In MatPixel öffnen" against a fake MatPixel (no button without a connection or for a Viewer; the session with the key, the original read, two
  saves: a copy beside the original with its date, camera, place and words, then its file replaced; the album or the copy moved, renamed, changed by somebody, trashed;
  a name taken; the right taken, the library read-only, the account off: 403; another photo's token, one that is over: 401; no whole picture 400, too large 413) and the
  apps' `developed`/`edited`. `PictureExifTests`: the EXIF put into a JPEG and a PNG, the pixels unchanged. `AppApiTests.Albums.cs` also: `media?album=`.
  The host of these tests runs no background service (they scan,
  analyse and import when they mean to).
  `StorageProviderTests`: the local folder as a location, an empty folder removed alone (one with a hidden file stays), the pool, the words of every error, a lock (SMB, WebDAV) is `Locked`, an FTP 550 is AccessDenied
  only when it says so – and always to RETR of a file SIZE found (a small FTP server on the loopback, vsftpd's "Failed to open file.").
  `AlbumStepTests` (PostgreSQL): photos into albums and back (two of one name, one moved on meanwhile, an album renamed or trashed meanwhile, a name a page made up),
  a new album in the folder of its year and gone again, what the picker offers and in which order, a merge with albums inside, a sidecar, a rejected photo,
  `@eaDir`, a foreign file and a photo no scan saw, its refusals, an empty album in the list and its year, the page of the trash; every one refused to a Viewer; a Live Photo
  keeps its video and takes no clip of the album for one (both files get " (2)"), an album inside with two spaces merged, the emptying of what the page counted
  only – not what was trashed or put back meanwhile –, a photo whose sidecar the storage refuses waits in the trash with its record.
  `RejectedTests` (PostgreSQL): the moment of a rejection in the sidecar and the record (kept by a star, read back by the scan, gone with the flag, a
  selection), what leaves the memories (timeline, its head, favourites, a type, a year, a person, the search unless filtered by reject, Explore, the people, the
  covers of albums and lists – a chosen one too –, a link: its pages, pictures and ZIP) and what keeps it (album and list, hidden by the switch), the view
  Abgelehnt newest first and "Alle in den Papierkorb" (a Viewer refused, an Editor into the recorded trash, restorable), the timer (off by default, never a
  read-only library, only photos rejected longer ago with their moment, one taken back stays, the activity log; a photo it trashed and put back stays rejected with a new moment in record and sidecar and the next
  passes leave it, a Lightroom reject put back keeps no moment), the days of a library one of the choices.
  `ImageModelTests`: the JSON of `similar`/`contents`, similar against examples and counter-examples at SigLIP 2's thresholds, a word by SigLIP's sigmoid,
  the SentencePiece ids (64, the end token); with the model's files the model itself (two receipts alike, a receipt and colours not, a German word). `AppApiTests` also: the image model switched on (a
  Viewer 403), a receipt rejected and looked at, the next receipt discarded by "ähnlich", switched off nothing fits (skipped without the files).
  `InboxRulesTests` (unit): the JSON of the rules both ways and its refusals on their fields, the first enabled rule that fits, every condition and the
  lists, the shapes by the ratio, the kinds of Explore, the default, the reason, the fates the rules give. `AppApiTests` also: the rules of a library (the
  default, a Viewer reads and gets 403, 404 for somebody else, the refusals on their fields, saved in order), a backup sorted with them (reasons and fates in the
  review, *Aussortieren*, the refusals of a fate, a file rejected by the person and one taken back out, the run: discarded into the trash and its backup item
  `discarded`, rejected in the sidecar and the record after the scan), the automatic sorting (a rule that discards acts, one that suggests not), back to the default.
  `MarksTests`: the sidecar format (names of FORMAT.md, `thixphoto:RejectedAt` written, read, kept and removed, Lightroom's −1 without it, the face regions as Lightroom writes them read and as ThixPhoto writes them written – the centre,
  `stDim`, `thixphoto:NotNames`, a pet region kept, a star leaving them –, foreign properties kept, −1 = rejected, no DTD, the new tools with Adobe's and ThixPhoto's names, unsigned
  where Adobe writes no sign; the owned properties against the reader version), the key of a development (one of before keeps it; Lightroom's colour noise
  reduction of 0 to 25 draws nothing and has one key, alone it is no development; noise reduction, grain and foliage get a new one), a develop change keeps
  what it leaves out (`DevelopSettings.Merge`: each field once, at most 200 names, linear, JSON that is no text refused with its field), crop and straightening
  to five decimals like ThixPhoto, the
  develop pipeline (turn, crop, straighten clockwise; every new tool in its direction: golden hour, sky, foliage, glow, grain, noise reduction, texture, split
  toning, Verstärken; a flat photo stays flat to its edges; noise reduction and grain alike at every size, the noise reduction by the whole picture and the grain
  by the part shown, the exact small blur; foliage into orange without an edge).
  `VideoTests` (unit): the way of each video into the browser by its codecs, never its name (`VideoPlayback.Decide`: 3GP H.263/AMR, AVI MJPEG, WMV, MPEG-4, VP9
  profile 1, interlaced/10-bit/4:2:2 H.264, HEVC in MKV → Transcode; H.264 with PCM, AMR, AC-3 or in MKV/MTS → Remux; H.264 + AAC/MP3/none in the MP4 family →
  Direct; HEVC/VP8/VP9 0/AV1 in MP4/MOV/WebM with browser sound → Browser with its RFC 6381 codecs; sound alone; nothing readable → None), the size as shown
  (pixels of 12:11 made square, the file's turn), the arguments of ffmpeg (input only through `file` and the known demuxers, bwdif only for interlaced, `setsar`,
  never larger, at most 1920, `-fps_mode vfr -enc_time_base:v 1/90000`, a key frame every 2 s, copied AAC never filtered, a bitrate for openh264, two threads in
  the background), what a request to play gets (`VideoService.Choose`), the key of a rendition, the index first; **with a real ffmpeg** (`[FfmpegFact]`: skipped
  without ffmpeg on the PATH, a failure with `MATPHOTO_REQUIRE_FFMPEG=1`, which CI sets – it installs ffmpeg 6.1.1 of Ubuntu 24.04, the image's): the fixtures of
  `tests/MatPhoto.Tests/Fixtures/Video` (small synthetic files with `SHA256SUMS`, never a real video) – the 3GP made H.264 High 4:2:0 with AAC, the index first,
  a key frame at most every 2 s, as long as the original ±0.1 s, the first frame at 0 and every frame kept; 12:11 pixels kept (176 × 144 shown 192 × 144, the
  tile too); a WMV whose video starts at 0.046 s; the times of a variable frame rate; the AVI and the MOV with AAC copied (remux and conversion); an ffconcat
  list or an HLS playlist under a video's name read as nothing. `VideoDbTests` (PostgreSQL and ffmpeg): the scan decides the ways, the worker makes each
  rendition once (two records of one file share it), a changed file again; a shared link plays with ranges and without the right to download, a HEAD starts
  nothing, a GET 202 with `Retry-After`, `?r=1` the rendition of a video whose original plays, 404 outside the link, 422 with the reason; a file no video and a
  conversion that fails are failed until an administrator retries them, the background leaves them; a remote video is probed from its ends, copied whole only to
  be converted and the copies go, a storage that fails leaves it waiting (not failed); the cache kept to its size without a rendition played within a day, an
  evicted video made again when played (the background leaves it), a rendition no record has deleted (not one of the last hour); a rendition made for somebody
  counts as played, one of the background not, the background converts nothing past the size of the cache (and still probes), eviction never takes the one
  just made; a record probed again takes the ready rendition over (none reset, none made again over itself); the header says original or rendition, `?r=1` of
  a Direct video gets its original, of a Browser one a rendition, a video of before on a local storage is probed in the request and plays at once; a link
  gets no words of ffmpeg; any error of a storage leaves the video waiting (503 to somebody who plays it), one that does not answer holds every video of it
  and none of the others; a new place of the cache drops the renditions of the old one; an edit goes into the sidecar, the record, the key of the tile, the
  grid (the length of the range, the shape of the turn) and the revision, the sound alone changes no tile, a star keeps every video property; ThixPhoto's edit
  comes with the scan, Adobe's sidecar of a Live Photo stays the photo's; an edited video gets its turned cover picture, a link of a trimmed one plays only its
  render (its original, its strip and the picture of the whole video – any `?v=` – never, a download only with the right to it, as "… (bearbeitet).mp4", in
  the ZIP only once made); the strips come with the renditions and for a video that plays as it is, a new file makes them again, a remote video gets none
  copied for them; a failed render is answered for a while and forgotten by the retry, a render goes a day after its last use; a sound alone without its
  sound has no render; a star landing while a video is saved keeps the trim. `VideoEditTests` (unit): the strict reader of the times – the table ThixPhoto
  tests the same, an overflow and long texts absent –, the writer, both
  forms and every description, a change of marks keeping the four properties byte for byte, a photo ignoring them, the reading rules (the same inputs as
  ThixPhoto's `VideoEdit`), the key of the tile (not the sound), the merge and its refusals with their fields, Adobe's sidecar of a Live Photo, the render key,
  the arguments of the cover, the render and the strip, the width of a tile as ffmpeg rounds it, an end of a video of unknown length a trim, a file of the
  cache held a moment put in place; with a real ffmpeg (`VideoTests`) the cover at its time, turned, square, nothing behind the end, the
  render frame exact (25 frames for 0.5–1.5 s at 25 fps, the first at 0, turned, silent when muted), the strip ten in a row and 90 high, the shared fixtures
  (turned files upright, interlaced MTS, sound alone, VP8 WebM without a length, a truncated MOV, an empty file). `AppVideoApiTests`: `durationMs` and
  `video` (no `develop`), `PUT …/video` (merge, null, the 400s with their fields, 403, 404, a photo), `PUT …/develop` of a video 400, the version and the change
  feed, `pictureVersion` not with the sound, `play` (original, HEAD, 202, 404) and `render` (202, the edited MP4). The fixtures of `Fixtures/Video` are
  ThixPhoto's shared set (`tests/ThixPhoto.Tests/Fixtures/Video`, the same files and `SHA256SUMS`, its `make.sh`). Locally the LGPL build of BtbN (no libx264) converts with
  libopenh264; its folder on the PATH runs the real-ffmpeg tests.
- **Run / test the app: always rebuild the container** (`./scripts/redeploy.ps1`, `-Clean` for empty volumes). CSS, JS and cshtml are baked into the image.
- **Sample photos:** `dotnet run --project tools/SampleData -- sample-data` (40 files with EXIF dates 2024–2026, GPS, cameras, screenshots, a duplicate, a panorama, an inbox); with `--stock <folder>` the pictures are real photos of picsum.photos (Unsplash License, cached in that folder as `picsum-<id>.jpg`, downloaded when missing) – the README's screenshots are made so, without it they are drawn.
  The local compose mounts `./sample-data` as `/storage/sample` (Administration → Storages → New → Local folder `/storage/sample`). `sample-data/` is not committed.
- **Test account (always):** `admin@example.com` / `Start12345` – the first account of a fresh stack (it becomes the administrator).
- **Real tests are end to end in a browser** (Playwright's own headless shell via `__launchTarget()`): scan, grid, viewer (keys, swipe), favourites, lists, import
  (`tests/e2e/walk.js`: the samples' `Inbox` moved into `Imports/Kamera` before the first scan, *Einsortieren* from *Wartet auf dich*, the review – Enter
  in a field sends nothing, an album skipped, the viewer's X, Ablehnen of a selection and *Wie das Album*, a photo moved, a new album of a Shift range, a
  merge, a move refused and the form still posting to the page itself, a reject the import rules gave – shown in an album imported, waiting with an
  album skipped, Ablehnen and Importieren the person's own and imported out of it –, *Weiter prüfen*, the 44 px box and the tap that selects on a phone, the warning before
  leaving – the run with "… warten weiter", the card named by its album, and the folder waiting again; screenshots of the review light/dark, wide and 390
  px), duplicates, a phone (390 px), dark mode; `tests/e2e/improve.js`: "Verbessern", its pictures for the README with `MATPHOTO_PHOTO=104386` and the stock
  photos). `MATPHOTO_URL`,
  `MATPHOTO_STORAGE` (the sample folder as the server sees it) and `MATPHOTO_SAMPLE` (on this disk) let it run against MatPhoto started natively.
- **Migrations:** `dotnet ef migrations add <Name> -p src/MatPhoto -o Data/Migrations` (local tool in `dotnet-tools.json`; a design-time factory exists). Applied at start-up.
- **Updating MatUi:** take the release of MatDesign (`origin/main`): the CSS is the parts of `src/MatUi/wwwroot/css` joined in the order of the first line of `matui.css`;
  `matui.js`, `matui.boot.js`, `matui-icons.svg` as they are. **MatPlatform:** `node tools/matplatform-copy.js ../MatPhoto/src/MatPhoto` in MatDesign.
- **Models of the face recognition:** `node scripts/models.js` downloads YuNet and SFace into `src/MatPhoto/models` (git-ignored; copied beside the app, the
  tests use them). The Dockerfile downloads them itself (`ADD --checksum`, readable for the app user). `FaceTests.Probe` with `MATPHOTO_FACE_PROBE=<folder of JPEGs>`
  draws the faces it finds into `out/` and prints how alike they are.
- **Places:** the dumps of GeoNames (`cities15000.txt`, `admin1CodesASCII.txt`, `countryInfo.txt`, `alternateNamesV2.txt`) in one folder outside the repository;
  `node scripts/geonames-de.js <folder> <German names>` picks the German names out of `alternateNamesV2.txt` (800 MB, read line by line: language `de`, no
  colloquial, historic or ended name, of the best rank – a preferred one, a preferred short one above it: "Deutschland", a short one not preferred below: "USA" –;
  where several share it, mostly unmarked, all of them, the latest entry of GeoNames first), then `node scripts/geonames.js <folder> <German names>` writes
  `Resources/Geo`. **What is stored does not change with a dump:** it keeps the towns (name, position, country code, region) and the names of the countries
  that are in `Resources/Geo` – those of the dump of 17.11.2026, 31,822 towns: a town that fell under 15,000 people stays (Bludenz), one spelt anew keeps its name
  (Vitebsk, now "Viciebsk") – and only writes the German columns (a town found in the dump by country and name, else at its position; a region by country and
  name, else by its town); `--renew` takes the towns of the dump instead (15,000+, without the parts of a town and the records GeoNames marks as duplicates),
  which changes what MatPhoto stores of a new photo – note it here. The German name beside a stored name (`germanOf`): none where the stored name is one of
  those of the best rank (GeoNames lists it as German, the others are older exonyms: "Liberec", not "Reichenberg"), the stored name with the letters it lacks
  only where they are German ones ("Meißen" for "Meissen"; "Ukmerge" stays, not "Ukmergė"), none where one is the stored name in plain letters ("Lanus" for "Lanús"), with a word in brackets ("Naples (Florida)")
  or with the word of an administration before or after it, any case (`offices`: "Rødovre Kommune", "Iloilo City", "Provinz Macerata", "Ibiza-Stadt",
  "Municipio Tequila"; "Mexiko-Stadt" of Mexico City stays), else the latest that is not another one with a word in front ("Niedersachsen", not "Land
  Niedersachsen"); a region's is its plain name – the word before it or after a hyphen goes ("Wien", not "Bundesland Wien"; "Lissabon", "Thimphu" of
  "Thimphu-Distrikt", "Antioquia" of "Departamento de Antioquia"; one after a space only where the rest is the stored name without its own word, "Machakos" of
  "Machakos District", else it says which: "Karlsbader Region"), none where that is the stored one ("Präfektur Aichi", "Kanton Bern"), the stored one with the
  letters it lacks ("Nghệ An"), the word kept where another region of the country has that plain name ("Oblast Kiew" and "Stadt Kiew", "Oblast Moskau");
  then none for a town or region where it only spells the stored name otherwise (the countries' German names are real ones): **1.** only punctuation or an
  abbreviation differs – apostrophes, a hyphen or a space, "St."/"St"/"Saint"/"Ste." ("Saint-Louis", not "St. Louis"; "King's Lynn", "Sharm el-Sheikh";
  "Sankt" is German: "Sankt Petersburg" of Saint Petersburg stays), **2.** it holds the stored name and more, whole words without case and marks ("Royal
  Sutton Coldfield", "Uccle/Ukkel", "Wil SG", "Palma de Mallorca", "Mestre bei Venedig", "Kushiro-shi"; a shorter one the stored name holds stays: "Biel" of
  Biel/Bienne, "Vitoria"), **3.** only the marks of its letters differ and it adds more than ä ö ü ß ("Ōsaka", "Cádiz", "Québec", "Lənkəran", "Chișinău";
  "Brügge", "Meißen", "Namür" stay), **4.** a town or region of US, GB, IN, VN, MX, CA, AU, NZ, IE – German renames none of their towns, GeoNames' German names
  there are transliterations and spellings ("Merath" of Meerut, "Hội An", "Acapulco" of Acapulco de Juárez) – but for a real German name the fixes give
  ("Neu-Delhi", "Mexiko-Stadt", "Ho-Chi-Minh-Stadt", "Kalifornien", "Schottland", "Neufundland und Labrador"); `geonames.js` prints how many each rule left out.
  `scripts/geonames-de-fixes.tsv` corrects the rest before all rules (kind, code, stored name, German name or empty, why: "Kirowsk", "Haltern in Westfalen",
  "Neuguitanien", an ancient name – "Thyatira" of Akhisar, "Tralleis", "Nisibis" –, another place – "Kuqa" of Xincheng, "Linqing" of Qingnian, "Guben" of
  Gubin –, a name given up – "Allahabad", "Port Elizabeth" –, the name of a German camp or of a time before 1946 – never "Auschwitz" for Oświęcim, "Pillau",
  "Cranz" –, a spelling of another language or a romanization – "Qazax", "Samarqand", "Chainat", "Bur Sudan" –, a region with an English word – "Gomel
  Oblast", "Nairobi City County" – or in Indonesian – "Jawa Tengah": "Zentraljava" – …; found by reading every German name left). Without the German names the
  columns stay empty.
  ThixPhoto keeps a copy of both files (`src/MatPhoto.Core/Resources/Geo`, the same towns): its `GeoPlaces` reads the first columns and shows the names as
  stored until it has `CityName`/`RegionName`/`CountryName` too – copy the files there with that port.
- **Logo:** the ONE mark of the photo family (ThixPhoto, MatPhoto, the MatPhoto iOS app): the iris of a lens on a tile from evening orange to orchid – `scripts/logo.js` is a port of ThixPhoto's `tools/logo.js` (change both together). `node scripts/logo.js` writes the SVGs (mark, favicon, maskable, mono, logo, logo-dark), `cd scripts && npm install` once, then `node scripts/icons.js` the PNGs with resvg (never a browser: a headless Edge with a fresh profile locks the Windows account). The app's line glyph `mat-i-matphoto` in `wwwroot/img/app-icons.svg` is the aperture too; a new icon raises `VERSION` of `sw.js` (the shell cache holds them).
- Write files with the editor tools, not with shell heredocs that contain apostrophes or backslashes.

## Map

```
src/MatPhoto
  Program.cs                 composition root: services, cookie auth (+ MatIdentity), antiforgery header, razor conventions, rate limit, static files, endpoints
  Infrastructure.cs          HealthCheck (--healthcheck), Database.MigrateWithRetry, SecurityHeaders (CSP), MaintenanceService (InstanceService.CleanUpAsync every 6 h)
  Data/                      Entities.cs (User, UserSession, Storage(+StorageAccess), Album, Media (+ marks with RejectedAt, Develop, DevelopHash, SidecarReader, SidecarFailures, Revision),
                             MediaFavorite, EditedCopy (the copy an editor made of a photo, its session and the content written last), Collection(+Item; Uid, StorageId, SmartFilter for the collections of apps), Share, DuplicateDismissal, ImportSession/Group/Item,
                             Activity, SystemSetting (+ DevelopKeys, VideoPrepare, VideoCacheGb, FaceGrouping), TrashItem, AppToken, DeviceLink, ImportFolder (a folder of the
                             import folder of a library and whose it is: web | device), Device (a phone of a person by its X-Mat-Device id: library, selection – a text, with `notBackedUp` (INBOX-RULES step 2) up to 400,000 characters –,
                             AutoSort), BackupItem (a file of a device: asset + resource, hash, size, path, Waiting | Imported | There | Discarded, MediaId,
                             SkippedDate, Favorite and Albums: what the phone said of it);
                             Storage.ImportPath (the import folder, `Imports`), ImportSession.Inbox/Automatic; Media's videos: AudioCodec,
                             FrameRate, PlayMode, PlayState, PlayCodecs, PlayError, PlayBytes, PlayUsedDate), AppDbContext.cs, Migrations/ (AppApi: the sequence LibraryRevision
                             and its triggers; SidecarReader: every sidecar read again once; MediaRevisionDevelopHash: the trigger of Media also counts DevelopHash;
                             SidecarFailures: the failed reads of a sidecar, the revision of the keys, the trigger also counts a development becoming unconfirmed or confirmed;
                             AlbumNesting: the index IX_Album_StorageId_PathBytes, the paths of the albums in byte order; AlbumTrashedIn: `Album.TrashedInId`, the
                             album a record the trash of an album deleted lay in; Videos: the play of the videos, every video of before Pending for the worker to probe;
                             VideoEdits: `Media.VideoEdit`, `StripState`, the trigger also counts `VideoEdit` and `DurationMs`; FavoriteRevision: a row of
                             `MediaFavorite` coming or going gives its photo the next revision; DeviceBackup: ImportFolder, Device, BackupItem, the import folder
                             `Imports` for every library that is not read-only – not where albums lie in `Imports` or the default import folder is there; FaceQuality:
                             `Face.AlignError`, `SystemSetting.FaceGrouping`, every photo with faces looked at once more; RejectedAt: `Media.RejectedAt`,
                             `Storage.RejectedTrashDays`, the index of the rejected photos per library, the trigger also counts `RejectedAt`; InboxRules:
                             `Storage.InboxRules`, `ImportSession.InboxRules/RejectedCount/DiscardedCount`, `ImportGroup.Fate`, `ImportItem.Fate/RuleIndex/RuleDismissed`; DeviceSelectionText: `Device.Selection` a text without a length; ImageModel: `Storage.ImageModel`, `Media.ImageEmbedding` real[] + `EmbeddingState`, `ImportItem.ImageEmbedding`; ImageModelSiglip2: `Media.EmbeddingModel`, CLIP's embeddings emptied; ImportSorting: `BackupItem.SkippedDate`, `ImportItem.TargetStorageId`; BackupHints: `BackupItem.Favorite`, `BackupItem.Albums`; EditedCopy: the table)
  Services/Apps/             the API for apps: AppApiEndpoints (/api/apps/v1, thin), AppLibrary (business layer: libraries, pages with a cursor, one photo, the change feed,
                             the heart of the account, collections, the upload; the parts AppLibrary.People/Import/Explore/Backup: the iOS app's people, smart import,
                             Explore and the backup of a device – `backup/*` with the header X-Mat-Device, `import/waiting` – over PeopleService, ImportService,
                             LibraryService, BackupService and ImportFolders), AppAccess (device sign-in, tokens, the connections of Settings → Geräte,
                             AppTokenHandler: the bearer scheme, only for /api/apps/v1)
  Services/Storages/         the providers (like MatFile): IStorageProvider + Local/Smb/Sftp/Ftp/WebDav (RemoveEmptyFolderAsync: a folder alone, refused when not
                             empty – rmdir, RMDIR, RMD, SMB; WebDAV has none), PathGuard (every path), ConnectionPool, StorageConnections
                             (providers, secrets, reachability), StorageMonitor (check every 5 min), StorageAdmin (administrators: list, save with secrets encrypted – the administrator who adds a storage becomes its Editor –,
                             test, delete, access), StorageAccess (the role of a person; VisibleIdsAsync limits EVERY query of the library), StorageFolders, StorageErrors
  Services/Library/          THE business layer of the photos, static classes taking the AppDbContext and the person:
                             LibraryService (grids by MediaScope in month buckets, details, favourites, Explore, search, the towns the search suggests), AlbumService (folders: the list – the albums
                             at the top, a search of all –, the page of an album – its crumbs, the albums inside –, the folder suggestions, create, THE move – another
                             name and/or another folder or album, the web's save and the apps' rename –, trash; by path for the apps), CollectionService (lists), ShareService (links for people without an account), DuplicateService (exact + similar,
                             dismiss), EditedCopies (a photo out to an editor and its copy back in: web and apps), PictureExif (the EXIF put into that copy), ImageEditService (the session at
                             MatPixel and its token), EditEndpoints (/live/media/{id}/edit, /api/v1/edit/{id}/content|copy), MediaActions (trash, move), AlbumService.Choices (what the picker offers), AlbumService.Moves (a move, a new album of photos, "Rückgängig", a merge: the page
                             asks step by step, the apps' `albums/merge` – `MergeAtAsync`, by the paths – does all steps), TrashService (recorded trash: list, the page, restore, empty), RejectedService (the rejected photos: the view Abgelehnt, "Alle in den Papierkorb", the
                             timer of a library), InboxRules + InboxRuleService (the rules of the inbox of a library: JSON, match, reason, read and save), MarkService (marks and development: sidecar first,
                             then the record; the scan's sync of sidecars), Marks (PhotoMarks, DevelopSettings with Merge, MarkFilter), XmpSidecar (FORMAT.md of
                             ThixPhoto; ReaderVersion), DevelopEngine (ThixPhoto's develop pipeline on Magick pixels, with its constants: geometry, noise reduction
                             with radii by the long edge of the whole picture before the crop and Lightroom's colour noise 25 as its zero, Verstärken, tone and colour
                             with sky/foliage/golden hour/split toning, texture, clarity, glow, sharpening, grain with cells by the long edge of the part shown),
                             DevelopRenderer (developed tile/preview on demand, cached by DevelopHash; `DraftAsync`, the photo with a tone somebody tries), PhotoTone (the looks of
                             "Verbessern", who may develop a photo), ImportService (sessions, uploads – into the import folder of
                             the library chosen –, Suggest, decisions, the moves and merges of the review), ImportFolders (the import folder of a library: never scanned, `Holds`, the open review of a folder, its folders – the web
                             folder of a person and day, the folder of a device –, what waits for a person, the folders nobody owns, held files, the tab Import's
                             rename), AlbumSuggestions + ImportAnalysis + ImportNames (which albums, home, names of Live Photos), AutoSorting (the portions), BackupService (devices, `known`, a file stored once – hashed, `there`, `YYYY/YYYY.MM`, Live Photo pairs –, the waiting files,
                             sort, discard, the automatic sorting, removing a device), ActivityLog, LibraryChanges (a change of files and records of a library and its scan kept apart: the
                             change holds the storage, the scan leaves out what a change touched while it listed – the places kept while a scan that watches them runs, however long it
                             reads, and not longer; `Touch` a file or folder with everything in it, `TouchAlbum` only the record of the album of a folder); the machinery: LibraryScanner (hosted: sync of the storages; from the start also every library with a
                             sidecar an older reader read, until none is left: again 5, 15, 60 minutes after a failed or incomplete scan, then hourly, at most 5 scans), MediaIndexer (hash, metadata, thumbnails;
                             large remote videos as head + tail), ImageRenderer (Magick.NET, dHash; a RAW is read by its format: the embedded camera JPEG turned by the EXIF orientation, LibRaw develops only when there is none), VideoTools (ffprobe/ffmpeg: the facts
                             with the size as shown, a frame, the runs with a timeout, below normal priority and their progress; every input only through `file`
                             and the known demuxers), VideoPlayback (pure: the way of a video, `Decide`, and the arguments of its rendition), VideoWorker (hosted:
                             the renditions, the edited renders and the strips in two lanes), VideoCache (the renditions, renders and strips beside the thumbnails),
                             VideoEdit (what is set on a video, its reading rules and key; `VideoChanges.Merge`), VideoPosters (the tiles of edited videos), VideoService (business layer of the play: what a request
                             gets, the numbers, retry, eviction, the housekeeping), VideoEndpoints (/media/{id}/play, /s/{token}/media/{id}/play), MetadataReader (MetadataExtractor,
                             dates from names), GeoPlaces (offline towns; the name shown in the UI language – `CityName`/`RegionName`/`CountryName`, `Shown`, `Line` –, the stored
                             places of a German name for the search – `Matching`), ThumbnailCache (data volume or a storage; memory LRU), LibrarySettings (settings in memory),
                             ImportWorker (hosted: analysis and run; every minute the automatic sorting of the devices, hourly the timer of the rejected photos), MediaFormats, AlbumNames, MediaScope, LibraryEndpoints (/media/{id}/thumb|preview|original,
                             /import/{token}/thumb|preview|original/{item}: the review page shows the files large, /live/*, /s/{token}/live/timeline|items|media/{id},
                             /s/{token}/media/{id}/thumb|preview|original, /s/{token}/zip: the page of a link, without an account; a developed picture that cannot be
                             made now is answered undeveloped with `X-MatPhoto-Picture: undeveloped` and `no-store`, the API's pictures too)
  Services/Faces/           the people: FaceEngine (ONNX Runtime: YuNet finds faces in 640 × 640 with five points, the face is turned onto the ArcFace template
                             112 × 112, SFace makes 128 numbers of length 1; `AlignError`: how far the five points lie from the template once aligned – 2 to 4 for a face
                             looking ahead, much more turned aside or half hidden), FaceGrouping (pure, by the CENTRES of the people – never by one alike face, which
                             chained two women into one person of 386 faces: a face nobody decided about leaves its person below 0.45 to its centre; a face without a
                             person joins the person whose centre is most alike, 0.55 – 0.62 turned aside (AlignError > 8) or unsure (score < 0.86) – and 0.05 more
                             than the next; clear faces left over make new people by average linkage ≥ 0.55, 3 or more; people with centres ≥ 0.6 become one – never
                             two named, never a hidden one, never against a "not this person"; `Revision`), FaceWorker (hosted: previews of the cache, newest first –
                             a face found again where one was keeps its person –, then grouping; a new `FaceGrouping.Revision` groups the people nobody decided about –
                             no name, not hidden, no face confirmed – anew once, a new person mostly of one of them keeps its number), FaceCrops
                             (round pictures of faces), PeopleSidecars (the names in the sidecars: ApplyAsync – the regions a scan read onto the faces –, WriteAsync – the
                             photos whose names changed, `Media.FaceRegionsWanted` –, WantedAsync), PeopleService (business layer: list, name – a name another person has joins them –, merge, hide, "not this
                             person", forget, a face to a person by name (`AssignAsync`: the viewer's "who is this?", splitting a group on the page Edit; a new
                             name makes a person, the face is confirmed and the old person rejected) or to nobody (`IgnoreAsync`), stats, delete all; a person exists for a viewer only on photos they may see, who may then also name it)
  Services/Accounts|Auth/    profiles, user administration, sessions in the DB, MatIdentity sign-in, GDPR export/erase
  Services/                  InstanceService (numbers, settings, housekeeping), MenuService, Ui (icons, logo, bytes), ListModels (toolbar, pager), Dates, Assets
  MatPlatform/               copy of the shared package (MatDesign, 2.4.0). Never edit here.
  Platform/                  MatPhotoPlatform (tiles, settings, actions scanAll/checkStorages/cleanUp, launcher, widgets, health), MatPhotoIdentityUsers
  Controls/                  ONE code base per control: <md-field>, <md-buttons>, <md-table>, <md-tabs>/<md-tab>
  Pages/                     Photos (timeline), Explore (+View?scope=), People (Index, View/{id} with "who is this?", Edit/{id}), Albums (Index, View/{id}, Edit), Lists (Index, View/{id}, Edit), Shares (Index, Edit: the links of the person), Link (`/s/{token}`, anonymous, `_LayoutShare`), Favorites, Search,
                             Duplicates, Rejected (the view Abgelehnt: the scope `rejected`, "Alle in den Papierkorb"), Trash (the Papierkorb of all libraries: Wiederherstellen, Papierkorb leeren), Import (Index with "Wartet auf dich" on top – the folders of the import folders with *Einsortieren*, open reviews with *Weiter prüfen* (`ImportService.OpenAsync`) – and the library of an upload, Review/{token}: the review, History, Rules/{id}: the import rules), Account (+ Devices: the
                             phones that back up and the connected apps, Devices/Remove: what becomes of the folder, Apps: the old address, Apps/Link: the code of a
                             device), Admin (Users, Storages: Edit/Access/Import, Devices: every device and the folders nobody owns, Scans, System with tabs,
                             Connections, Activity), About; Shared/_PhotoGrid (the grid of every photo page), _Cards, _AlbumCards (the album list, the albums inside an album) and _AlbumCard (one card, also of the search), _GridZoom
  wwwroot/js/                video.js (the player of a video in the viewer: the poster, the way the detail names – the original, or the rendition with a ring while it
                             is made –, the fallback to a rendition, its own bar and keys; the range held, the turn by CSS, the sound removed, the pictures of the
                             timeline over the seek bar; `VideoEditor`, the edit mode; `downloadRendered`, the edited MP4), enhance.js (`PhotoEditor`, "Verbessern": the sliders, the looks, one draft at a time,
                             before/after), photos.js (grid: buckets, justified rows, virtualisation, selection, the filter by marks, viewer with preload/swipe/zoom/slideshow and the marks;
                             where the year bar and a closed viewer scroll to is measured on the screen against the scroller and its sticky bar – never `offsetTop`, which
                             counts from the grid and leaves out what lies above it), import.js (uploads, folders, progress, the done page following the scan), import-review.js (the
                             review: its files as data – `ReviewModel.FilesJson` –, tiles made when their strip comes near the window, the actions of the files
                             (`ItemFates`), the selection and its bar, the one merge menu, the headings following the fields, the albums as one value
                             (`GroupsJson`), the look at another device's changes, the warning before leaving, its viewer), scans.js, util.js, offline.js, pwa.js, album-picker.js (the one picker of the albums, `pickAlbum`:
                             search, *Neues Album …*, groups; `moveToAlbum`, `moveToTrash` and `mergeAlbum`, a few photos per request, with the message and
                             "Rückgängig"), album-page.js (the menu of an album), album-folders.js (the place of an album on its edit page: the picker, the hint
                             "Der Ordner heißt 2023.11.09 Hochzeit und liegt in NAS / 2023" following the date and the title – in the pattern of the
                             installation, its own name while they stay, as `AlbumNames.NameFor` –; the form says whether the folder sent is one of the
                             picker, `ParentFolderOffered`); sw.js (shell cache, thumbnails cache-first – never a `no-store` answer –, grids network-first)
  wwwroot/css/app.css        accent + the styles of the app (prefix md-)
  Resources/Geo/             cities.tsv.gz + countries.tsv (GeoNames, CC BY 4.0: towns of 15,000 people or more; their German names, regions and countries)
tools/SampleData             the sample photos of the local stack
tests/MatPhoto.Tests         unit + database tests
```

## Conventions

**Database (PostgreSQL)**: tables PascalCase and singular, key always `Id` BIGINT, every record has `CreateDate/CreateUserId/UpdateDate/UpdateUserId` (filled by
`AppDbContext.SaveChanges`), `UpdateState` (0 deleted, 1 created, 2 updated) for soft delete (`User`, `Storage`, `Album`, `Media`, `Collection`). The time a photo was
taken is `timestamp without time zone` (the wall clock of the camera). A `Token` (uuid) for a security key (`UserSession.Token`, `ImportSession.Token`).

**Security**: every query of photos goes through `StorageAccess.VisibleIdsAsync` (Viewer) / `WritableIdsAsync` (Editor); what a person may not see answers 404.
Administrators manage storages but see their photos only with a role like anybody else. Every change under `/live` needs the antiforgery header
`RequestVerificationToken`. Originals are served with their own CSP (sandbox), inline only for images and videos. Storage secrets are encrypted with DataProtection
(keys in the volume) and never leave `StorageAdmin`. Thumbnails are addressed with `?v=<hash>` and cached immutable; their bytes come only after the access check.
**Shared links** are the only way in without an account: every request under `/s/{token}` starts with `ShareService.OpenAsync` (32 characters of base64url, 24 random
bytes) and sees the album or list through the eyes of the person who made it (`LibraryService.QueryAsync` with their id) – dead when sharing is off
(`SystemSetting.SharingEnabled`), the link expired (`ExpiresDate`, their time zone) or was withdrawn (soft delete), they are switched off or may not see it any more.
A photo outside of it answers 404 (`ShareService.FileAsync`, the video of a Live Photo of it included). The visitor's viewer shows no place, folder, album, people,
lists or favourites; originals of photos and every download only with `AllowDownload` (a video always plays: `/s/{token}/media/{id}/play`, the original or its
rendition inline). The endpoints keep an open link 30 s in memory
(`LibraryEndpoints.ForgetShare` after a change); the page counts visits (not those of the person who made it), sends `noindex` and no referrer.

**Apps**: `/api/apps/v1` takes only the bearer token of `AppTokenHandler` (`mpa_…`, its SHA-256 in `AppToken`), never the cookie; the token never opens a page.
Its errors are JSON `{ message, field }` in German (the status pages stay out). A device signs in with a code the person allows on `/Account/Apps/Link`.
**Marks and development**: the XMP sidecar `IMG.JPG.xmp` is the truth (property names of ThixPhoto's FORMAT.md, foreign properties kept, written atomically;
Lightroom's `IMG.xmp` read when there is no own one); `MarkService` writes it first, then the copy on `Media`; the scan reads sidecars that changed, and every
one once more when `XmpSidecar.ReaderVersion` is higher than the record's `SidecarReader` (**the sidecar owns another property: raise the version**, else
unchanged sidecars never give it and a write drops it; the first look of `LibraryScanner` after the start scans such a library at once, whatever its interval,
and it stays due until no such sidecar is left in it (`MarkService.HasOutdatedAsync`; after a failed or incomplete scan 5, 15, 60 minutes later, then hourly,
while the storage is not known to be unreachable, at most `LibraryScanner.MaxRereadTries` = 5 scans per run); every failed read of such a sidecar by a scan
(a lock – `StorageError.Locked`: SMB sharing violation, WebDAV 423, never AccessDenied –, an error of the file, no permission, gone since the listing) is
counted in `Media.SidecarFailures` (0 after every read); after `MarkService.MaxSidecarFailures` = 3 in a row the record counts as read by the reader of now
(no start, no re-read waits for it), keeps its development and stays **unconfirmed** (`MarkService.IsRead`, `developRead` false in the API) until a read
succeeds – every scan that runs anyway tries it (no `SidecarModified`), and so does one photo asked for by an app; the storage failing while the sidecars
are read fails the scan; a page of photos and the change feed never read a file – one photo, `GET media/{id}` (`MarkService.ReadIfUnreadAsync`), reads an
unconfirmed sidecar first and saves the record at once, any error answering the record with `developRead` false, a change made meanwhile winning (a record
is written from a sidecar only while it is what was read, locked, `SaveReadingAsync`), a photo trashed or become the video of a Live Photo meanwhile 404);
a sidecar moves with its file. `pictureVersion` of the API (`AppLibrary.PictureVersionOf`: the key of the developed pictures or the content) changes with the
pictures, never with the marks; a picture that falls back to the undeveloped one because the developed one cannot be made now carries
`X-MatPhoto-Picture: undeveloped` and `Cache-Control: no-store` (API, web, links; the service worker keeps no `no-store` answer), so nobody keeps it under the
version of the developed one. `PUT …/develop` of the API merges: what the body leaves out keeps the value the sidecar has (`DevelopSettings.Merge`; a field
named twice, more than 200 names, a value of the wrong kind or JSON that is no text: 400 with the field); `PUT …/marks` keeps the development. Lightroom's colour
noise reduction up to 25 alone is no development (`DevelopSettings.ColorNoiseAmount`, as ThixPhoto; it stays in the sidecar). Setting marks needs Editor. A developed
photo has `Media.DevelopHash` (the key of its developed tile/preview in the cache, made on demand by
`DevelopRenderer`); the web asks `?v=<DevelopHash>` and gets it developed, an address with the content hash still gives the picture as it is. **The engine
draws a tool otherwise**: extend `DevelopSettings.CacheKey` only for developments that use it (`EngineRevision`), so the others keep their cached pictures,
and raise `EngineRevision` – `DevelopSettings.KeyRevision` contains it (raise that for any other new key of a stored development): at the start (`Database.MigrateWithRetryAsync` → `MarkService.RekeyAsync`, before the
scanner and the endpoints) every record – trashed ones too – gets the key of its stored development once per revision (`SystemSetting.DevelopKeys`), apart
from the sidecars read again; a restore from the trash makes the key again too. **Change feed**:
`Revision` of `Media`/`Album`/`Collection` is set by triggers from the sequence `LibraryRevision` (only for what an app shows, `DevelopHash` included: a new key
comes to the apps, and the `version` of a photo with a development changes with it; `SidecarFailures` becoming more than 0 or 0 again too: `developRead`;
a heart set or taken away – a row of `MediaFavorite`, trigger `FavoriteRevision` – too: every Media carries the `favorite` of the account that asks, never part
of `version`); never write it from code.
**"Verbessern"** (docs/APP-API.md, "the looks and the drafts"): the same page in the web viewer (`enhance.js`), MatPhoto Desktop and MatPhoto for iOS – seven
sliders and the looks, all of them fields of `DevelopSettings`; no look, no draft and no field of its own is stored. The looks are
`PhotoToneService.Looks`, a copy of MatPhoto Desktop's `LookService` (change both); the web and the apps get them from the server. While somebody tries, the
pictures are drafts (`DevelopRenderer.DraftAsync`: from the cached preview, on the stored turn and crop, `no-store`, a gate of its own so a scan never holds
them up); saving goes through `MarkService.SetAsync` with the fields that changed. Both edit modes of the viewer are `Viewer.editor` (`node`, `key`,
`mayLeave`, `destroy`).
**Rejected photos** (`docs/INBOX-RULES.md`, step 1): the flag reject means "not kept". The sidecar carries `thixphoto:RejectedAt` (ISO 8601 UTC to the second,
an owned property; `ReaderVersion` 5), copied into `Media.RejectedAt`: `MarkService` sets it in the write that turns the flag to reject (`PhotoMarks.Stamped`, from the
flag the sidecar has – web, selection, API; what a client sends as the moment never counts), keeps it while the flag stays reject, takes it away with the
reject; a reject without it (Lightroom's −1, or of before) stays rejected and is never trashed by the timer. A rejected photo leaves the memories
(`RejectedPhotos`, `LibraryService.QueryAsync`/`WithRejected`/`Kept`): the timeline and its numbers, the favourites, Explore (cards, numbers, covers, view pages
– web and apps), the people (`PeopleService.KeptFaces`: their numbers and covers; a person of rejected photos alone is not listed, their page still opens), the
search and the suggested places, the covers of albums and lists (also a chosen one), and shared links (`RejectedPhotos.Hidden`: pages, pictures, the ZIP); an
album and a list keep it (the tile dimmed, `is-rejected`) unless the switch "Abgelehnte ausblenden" of the grid (`localStorage` `md-hide-rejected`,
`?rejected=hide`) hides it; a grid filtered by the flag reject shows it anywhere (`RejectedFor`). The scope `rejected` is the page Abgelehnt (menu below
Duplikate, above Papierkorb) and `explore/media?scope=rejected` of the apps; `media` and `changes` of the API answer every photo. "Alle in den
Papierkorb" (`RejectedService.TrashAllAsync`, `POST /live/rejected/trash`) and the timer of a library (`Storage.RejectedTrashDays`: 0 off, 7, 30, 90; tab
General of a storage; `RejectedService.TrashExpiredAsync`, hourly in `ImportWorker`, never a read-only, switched-off or unreachable library) go through the
recorded trash (`MediaActions.TrashOfLibrariesAsync`, each photo read again once its storage is held – one taken back meanwhile stays), the timer with an
activity `rejected`. A photo put back from the trash that is still rejected gets the moment of now (`MarkService.RestampRejectedAsync` in
`TrashService.RestoreAsync`, web and apps: sidecar and record – the timer would else trash it again at its next pass; ThixPhoto alike); a reject without a
moment stays without one. Keys: X rejects, U takes the flag away, P picks – in the viewer and in the grid on the selection or the focused tile; a photo that leaves the
grid it is shown in goes out of it (the viewer goes on with the next one).
**A photo in an editor** (MatPixel's `docs/EDIT.md`, `docs/APP-API.md` "A photo in an editor"): `EditedCopies` is the one way out and back, for MatPixel in the browser
(`ImageEditService`, `EditEndpoints`) and the apps (`…/developed`, `…/edited`). Out: a JPEG, PNG or WebP without a development is the original itself, else a JPEG of quality
95 in full size, one at a time (`EditedCopies.One` beside the gate of `ImageRenderer`) and never cached; a RAW with `whole` (the camera's JPEG only at 90 % of the sensor, as
MatPhoto Desktop). Back: a new photo in the album of the original (`Edit.CopyName` in the language of the session, the apps' German) with the shot's EXIF and the words of the original,
never its development, stars or flag; the next save replaces the file of the copy `EditedCopy` remembers for the session (or that the app names) – only while its content is
the one written last, else a new copy: a file somebody made is never overwritten. The token (DataProtection, seven days) names photo, person, right, session, language and public
address; the right is read again at every request. The public address of the photo's page is `/Albums/View/{album}#m{id}`.
**Rules of the inbox and the fates of the review** (`docs/INBOX-RULES.md`, step 3; the JSON is ThixPhoto's `.thixphoto/inbox-rules.json`): a library keeps its
rules in `Storage.InboxRules` (null = the default, screenshots suggested; `InboxRules`: parse with the field of the first error, write, `Match` – the first enabled
rule that fits, every condition named, a list by one entry –, `Reason`; `InboxRuleService`: a person who sees the library reads them, its Editor or an
administrator changes them – page `/Import/Rules/{id}`, API `GET/PUT libraries/{lib}/inbox-rules`). The analysis applies the rules of the target library
(`ImportService.ApplyRules`, a copy in `ImportSession.InboxRules`): a file a rule fits has `ImportItem.RuleIndex` (it is in *Aussortieren* unless
`RuleDismissed`), a rule that rejects or discards gives it `ImportItem.Fate`. A group has `ImportGroup.Fate` (import, reject, discard; `Include` false = off),
a file a fate of its own (null: as its group, `ImportService.FateOf`). The run (`ImportWorker`) discards first – a file it would move into the trash of its
storage (`ImportFolders.TrashFileAsync`), its backup item `Discarded`; copied or in the data volume just left out; `ImportItemState.Discarded`, also of a
switched-off group – and writes the flag reject with the moment of the run into the sidecar of a file imported with the fate reject
(`MarkService.RejectFileAsync`; the scan reads it). `RejectedCount`/`DiscardedCount` of the session. The automatic sorting decides with the fates the rules
gave. The worker works in the language of the person an import is for (`ImportService.LanguageAsync`: the account's, else `ImportSession.Language` – the
web's when it was started –, else that of the person's last import – the automatic sorting –, else English): the names it suggests ("Ohne Datum",
"Bildschirmfotos", the town: "2026.05.03 München" – `ImportGroup.Place` keeps the name of GeoNames), the errors of the files and why it failed; a new album of a move is named so too.
The review page (`Pages/Import/Review`, 15.12.2026): the summary "{n} Dateien · {m} Alben" under the title; *Ziel* (Bibliothek – named, not
chosen, when there is one –, Neue Alben in); the albums by their kind (Reisen, Große Tage, Alben, Alltag, Bildschirmfotos, Ohne Datum: `ReviewModel.Sections`, no heading when there is one kind), a card per album – its name as the heading (the album chosen instead, when there is one), dates · place · count
(each part on one line, never "2" and "Dateien" apart), the strip of its files (made by import-review.js; the first 14, "+N" the rest; a Live Photo is one tile with a mark, its video goes the same way – `ImportItemView.LivePhotoId`/`LiveVideoId`, `ImportService.KeepTogether`; a box selects, Shift a range – also over "+N", those strips open –, Ctrl/Cmd on the picture one more; on a touch
screen the box is the 44 px corner of the tile, and once photos are selected a tap selects – `pointer: coarse`; a tile's name says its own action:
"IMG.jpg · Abgelehnt"), *Albumname* (hidden for an album chosen), *Album* (Neues Album =
`new`, the albums within a week of its photos – `AlbumLabels` with the path where names repeat –, and *Anderes Album …* = `other`, never saved: the picker of the
albums, `AlbumService.ForImportAsync`), *Aktion* (Importieren, Importieren und ablehnen,
Verwerfen, Überspringen = `Include` false; "Nicht importieren" where `CanSkip` is false), a menu *Zusammenführen mit …* (one for all cards, filled when it opens); the bar of the selection at the
bottom ("{n} ausgewählt", *Verschieben nach …* with *Neues Album aus Auswahl*, Überspringen, Ablehnen – the icon `x-circle` of Abgelehnt, `x` only closes –,
Verwerfen, Importieren, *Wie das Album*, Auswahl aufheben; on a phone two rows of 44 px buttons); *Verschieben* and *Zusammenführen* post the whole form (`OnPostMove`/`OnPostMerge`: decide with
start false, then `MoveItemsAsync`/`MergeGroupsAsync`, back to the album's anchor, errors on the page). The form posts to the page itself (`asp-page`, never the
handler a refused move, merge or save was rendered at), and its first submit button is a disabled one: Enter in a field submits nothing (it would press the
first item of a menu, a merge). The viewer steps through the files of the albums only (a duplicate through the duplicates) with Importieren (U), Ablehnen
(X), Verwerfen (Delete), Überspringen (S), *Wie das Album* and *Verschieben nach …*; a file's own action is pressed, its album's marked (*Wie das Album*: a
file a rule gave an action leaves *Aussortieren*, `keep`, as in MatPhoto Desktop). A tile shows what the run does (import-review.js `shown`:
MatPhoto's `ImportService.Imports`/`Discards`): a reject a rule gave waits with an album skipped (shown as the album), a discard it gave acts there too;
Importieren posts `import`, which takes a file a rule names out of *Aussortieren* (as the apps: imported out of an album skipped), and Ablehnen of a file its
rule rejects `reject-own` (the person's reject, out of *Aussortieren*, not held back by an album skipped). An upload not finished (collecting: the page that sent it was closed)
shows "{n} Dateien hochgeladen" with *Hochgeladene Dateien prüfen* (`OnPostAnalyze`) and *Import abbrechen*; the worker analyses it by itself 30 minutes
after its last file (`ImportService.StartAbandonedUploadsAsync`). Counts say "1 Datei", never "1 Dateien" (`L.N`/`Text.N`/`tn`: the key `.One` for one, a
test checks every key used so). Leaving with changes asks first
(`beforeunload`, not when the form is sent). The folded *Aussortieren · {n}* by reason with *Alle verwerfen / ablehnen / behalten*
(`ImportDecision.Cleanup`: after the fates of the same request, leaving every file whose fate or dismissal that request changed; saved, not started), the
folded "{n} schon vorhanden". **There is no limit on the number of albums**: the form sends them as one JSON value (`GroupsJson`, a form takes 1,024 fields). **Two
devices** (`ImportService.VersionOf`: when the review changed last; the hidden field `Version`, `version` in the API): a decision, a move or a merge about an older
review saves nothing and says so (409 on `version` for the apps, one that sends none works as before); the page looks when somebody comes back to it
(`/live/import/{token}/status`) and shows the review anew, or with changes of its own a hint with *Neu laden*. Done: "{n} importiert · {n} warten weiter" (link to
Import) and the other counts, the failed files with their reason, a card per album its files went into (`ImportView.Albums`), a link once the scan has read it (the
page follows by itself). An album folder that cannot be made fails only its own files. Cancel while it runs says so (no 404); the analysis can be cancelled from its progress. *Wartet auf dich* says of a folder
with an open import only "Wird hochgeladen" or "Wird analysiert" (`WaitingFolder.ReviewState`), never "Wartet auf dich" again.
**Sorting in the review** (15.12.2026): `ImportFate.Skip` is a file's own fate (a group is skipped with `Include` false): the run neither imports
nor discards it (`ImportService.Imports`/`Discards` decide for the worker and the checks; in a group switched off a file's own Importieren or Ablehnen
imports it all the same – never a fate its rule gave, `RuleGave`), it stays where it is; not where it would be lost (`ImportService.CanSkip`: an upload
into the data volume, `Item<id>` error). A group that imports nothing needs no name; start with nothing to import or discard is refused unless there is no
group at all (duplicates alone: the run cleans up) or the files lie in an import folder (`Inbox`: what is not imported waits there, the run settles it).
**A refused decision saves nothing** (`DecideAsync` reverts what it changed); every decision, move and merge touches the session (the housekeeping cancels a
review a week after its last change, never one of an import folder); a decision holds the session in review in a transaction as a move or a merge does (a conditional update first), and
`CancelAsync` is a conditional update too: a cancel, move, merge or start meanwhile waits, the first wins, none overwrites the other. `MoveItemsAsync` /
`MergeGroupsAsync` change the groups in one transaction holding the session in review (a conditional update of it): files move by `ImportGroupId`, the
groups touched get dates, place and reason anew (`Recount`; names stay, a new group is named by `Describe`), empty groups go, positions 1..n. The analysis
moves into review only while the session is still analysing (a cancel wins); a run that fails halfway settles the backup items it moved
(`BackupService.ImportedAsync` in its catch). `ImportItem.TargetStorageId` is the library a file went to (an album of another library). The run saves a file by looking at that file alone (`ImportWorker.SaveAsync`: a save that looks at 7,000 tracked files takes longer
than moving one).
**The image model of the inbox** (`docs/INBOX-RULES.md`, step 4, chosen by `docs/INBOX-MODEL-TEST.md`): `Services/Images/ImageModel` – Google's SigLIP 2
base patch16-224 (picture model fp16, text model q4f16 – loaded only for words and let go a minute after –, Gemma's SentencePiece through
Microsoft.ML.Tokenizers' `LlamaTokenizer`, 768 numbers; the picture squashed to 224 × 224, a word lower-cased and padded to 64 tokens), ONNX Runtime on the
CPU, loaded at its first use, available only with its three files beside the face models (`scripts/models.js`, the Dockerfile: pinned commits, SHA-256); `ImageEmbeddings`
(the switch of a library `Storage.ImageModel`, its state, `ContextAsync`: the examples – rejected photos, discarded import files – and the counter-examples –
files taken out of *Aussortieren*); `ImageEmbeddingWorker` (hosted: `Media.ImageEmbedding` from the preview of the cache, `EmbeddingState`, a changed file
again – `MediaIndexer`; `Media.EmbeddingModel` = `ImageModel.Name`: the worker makes an embedding of another model again once per start, the examples are
only of the model of now). The analysis embeds the files of an import of such a library (`ImportItem.ImageEmbedding`) and gives the rules an
`InboxContext`: `when.similar` (loose 0.78, normal 0.82, strict 0.86, nearer than every counter-example) and `when.contents` (SigLIP's own sigmoid,
`ImageModel.Probability`, ≥ 0.1). The page Importregeln has the switch with the progress and the two fields; the API `imageModel`.
**Photos into albums** (web): a photo lies in exactly one album, so there is one action, *Verschieben nach …* (the bar of the selection, the viewer, key M) – beside
*Zu einer Liste …*, which only links. The picker (`POST /live/albums/choices`, `AlbumService.ForPhotosAsync`) shows the albums used last (the `move` rows of the
activity log of the person, no table of its own), those of the same days (their date, or first to last photo over at most 14 days), then all, newest first; only
albums of the libraries the photos lie in and that the person may change. *Neues Album …* asks for a name alone: the day of the first photo, the town, and the
folder of its year where the library keeps such folders (`ParentFor`) are suggested. `POST /live/media/move` answers what moved with the album and the name
each photo had; the page keeps that and sends it back for "Rückgängig" (`/live/media/move/undo`: only photos still in that album, only into an album that is
there – renamed or moved meanwhile, it is found by its id –, only a name the move changed, `MediaActions.IsNameOf`; an album made for the move goes again when
it is empty). The trash of the grid and the viewer has "Rückgängig" too (`/live/media/restore`). *Zusammenführen mit …* (the menu of an album,
`AlbumService.MergeAsync`, 50 photos a request): the photos, then the albums inside (one of a name that is there is merged with it), then the folder – which
stays when it holds anything the library does not know (`RemoveIfEmptyAsync`); it has no "Rückgängig" and asks first. In the grid of the album they left, moved
photos go out; every other grid keeps them. A range with Shift loads the months between first; in the review it opens the strips it crosses.
Words: *Verschieben nach …*, *Zusammenführen mit …*, *Zu einer Liste …*, *Von der Liste nehmen*, *In den Papierkorb*, *Wiederherstellen*, *Papierkorb leeren*,
*Rückgängig*.

**Trash**: everything MatPhoto moves into `.matphoto-trash/` is a `TrashItem` (restore puts it back with its record); `trash/empty` of the API and *Papierkorb leeren* of
the page Papierkorb (asked once more with the number, `TrashService.EmptyAllAsync`: the libraries the person may change) are the only deletes for good, of
recorded items only. Where an item goes back follows a move of its album meanwhile (`MovePathsAsync` rewrites `OriginalPath` below the folder that
moved, and the paths of the records of the albums trashed in it): it comes back into its album where that is now, not into a new album at the old place. Only
what the trash took from the album that moves and the albums in it: an item by the album of its photo (the record of the photo keeps it), a deleted record
below by the album it lay in when its trash took it (`Album.TrashedInId`: the nearest album above the album trashed, not the top, the same for every record
that trash deleted; null for one a scan deleted) – it goes along when that album is the one that moves or one that goes along with it. Dates cannot tell this:
an album trashed in the one that moves while it lay elsewhere goes along (also from the place of an album trashed later and on from there), but what lay
at a place before an album came to it stays (an album trashed, a new one made at its path – or an older one moved there – and moved on: the old one's photos
go back to the old place and bring back the old record, its description and its albums – also an album trashed on its own in the old one before). The
trash of an album records only its photos (`<stamp> <name>` in the trash folder: `TrashService.TrashedAlbumOf` reads the album back from the paths); a photo
of it brings back the album trashed and every album between it and the photo – their records, with descriptions, covers and links; a folder between that was
no album stays none – and once the album trashed is back, the albums in it that hold no photo of the trash (an empty one has no item of its own, compared
without the case: SMB and Windows ignore it) come back with their folders out of the trash folder, only a folder spelt exactly as the record
(`ReviveAlbumsAsync`). Only the records that trash took: the trash of an album takes its moment once it holds the storage, to the second – the stamp of its
folder in the trash folder and the `UpdateDate` of every record it deletes (`TrashService.Moment`) –, and a photo put back brings back the deleted records of
exactly that time, never one deleted before or after (an album trashed on its own earlier, now a plain folder; the record a scan deleted when the NAS renamed
`kai` to `Kai`, whose place in the trash folder IS the folder `Kai` on SMB and Windows, with photos of the trash in it). Whether an album in it still has a
photo in the trash folder is read once per restore and counted down as the photos come back (`TrashService.InTrash`: read anew for each photo, a tree of
10,000 photos would read its paths 10,000 times). The trash, `media/move`, the restore, the trash of an album and the move of an album read their records once
they hold the storage (a move of their album – or of an album it lies in – before it changed their paths and the places the items go back to; an album moves
from where it is now, looked at again, and one trashed meanwhile is not found; the folder it lay in when the request read it stays the folder it lies in, and
another folder follows the nearest album it lies in or is – `Urlaube/Sommer` becomes `Reisen/Urlaube/Sommer` when Urlaube went into Reisen meanwhile –,
that album trashed meanwhile, the move is refused, 409 `Albums.Error.ParentGone`: nothing is made at the old place of a folder a move or a trash took away;
the request reads the album with the albums it lies in, in one look – `AlbumService.LookAsync`, repeatable read –, and the move looks at the records of the
folder named in one query with them: a move that committed in between took the album along, and a folder in an album both lie in – `Urlaube/Tag 4` beside
`Urlaube/Tag 3` – goes where that album went, never made again at the top or in an album above that stayed; the folder named is the folder `FolderAsync`
takes, whatever the case and the Unicode form it was typed in, also when it is gone – `urlaube/Tag 4` follows as `Urlaube/Tag 4` does: a part not on the
storage is compared by `SameName` (`AlbumService.Below`) and spelt as the records spell a folder of that name, `RecordSpellingAsync` –, and a folder the look
found one level above and that is gone when it looks into it – on a remote storage every level is a round trip – is followed where an album took it, else
refused, `Albums.Error.FolderGone` – web, apps (409) and a new album of the web –, never an error of the storage and never made again).

**Albums in albums**: there is no parent column – an album lies in the albums whose paths are folders above its path (`Urlaube/2023 Italien` in `Urlaube`), of the
same storage, not deleted; the top of a storage (Path "") is nobody's parent. The album list without a search shows only the albums in no other album (a card says
"3 Alben"), a search every album that matches (a card says which album it lies in); an album
without photos stays in the list (made and not filled yet, or emptied) at its own date, only the top of a storage without photos is left out;
the dates and the number of photos of a card (and the order by them) are those of everything in it, a year finds an album when it or an album below it has
a photo of that year (an `EXISTS` over the photos, the first and last day of an album only narrow down where to look), and the years offered are those of the
photos – the first and the last year of each album with photos, the years between only where it has photos (an album of scans from 1962 to 2024 offers
neither 1975 nor 1999). A card (`_AlbumCard`: the list, the albums inside an album, the
search page) says the number of photos before the dates (`AlbumText.Meta`: "2.345 Elemente · 12 Mai 2005 – 3 Aug. 2024") and puts "3 Alben" and "in
Urlaube" on lines of their own – a phone's card cuts a long line at its end, so what is cut is the end of the dates; the suggestions of the search say "in
Urlaube" too (`AlbumText.Line`). The page of an album shows its crumbs (the albums it lies in; on a phone, whose top bar hides the crumbs, a line "Liegt in Urlaube ›
Gardasee" on the page, `.md-album-in`, its links 44 px on a touch screen as the crumbs are – MOBILE-04) and the albums directly inside it (no album between); its head counts everything in it as its card does, and with albums
inside the heading of its photos counts its own; one without photos
of its own shows no grid and no share button (a link shows an album's own photos only) – decided by its photos, not by its count, which a scan writes at its
end (`AlbumPage.OwnPhotos`); with albums inside, its photos are one part of the page (`data-grid-part`): when the last of them goes into the trash, that part
goes, never "Dieses Album ist leer" under its albums – but when the last photos a filter by marks shows go, the grid says that nothing matches and keeps the
filter to change, on every grid page (the album has photos still); on a wide screen everything of a page beside the grid keeps clear of the year bar, as the
grid does (the albums inside above the photos); one with albums inside says, on its share button and on the page of its link, that the link leaves them out. **Queries below an album** use the range of paths in byte order: every path
below `a` lies between `a/` and `a0` (`EF.Functions.Collate(path, "C")` with `string.Compare`, the index `IX_Album_StorageId_PathBytes`); a correlated
`StartsWith` over all albums takes seconds for a few thousand albums – measure a new query against ~3,000 albums (and with `ANALYZE`d tables: without
statistics the list takes seconds anyway). **One move** (`AlbumService.MoveAsync`) for
the web's save (field "Liegt in": a button that opens the picker of the albums, with *Oberste Ebene* and *Neuer Ordner …*; a new name and a new place in one step) and the apps' `albums/rename` (its answers unchanged):
the folder it lies in now – exactly as shown, compared before anything is cleaned – is no move, is not checked and the storage is not even asked (a scan takes
names MatPhoto would not give: two spaces, a colon of a Linux share, a space at the end); the edit page sends the field only when it differs from the hidden
`ParentFolderShown` (a form without the field keeps the place). The page is older than any request: another folder chosen on a page that showed the album
elsewhere than it lies now (an album it lies in moved since; `AlbumInput.ParentShown`) is refused (`Albums.Error.MovedSince`) and the page shows where it lies
now, the person chooses again – a folder of the old page may be one that move took along –; a folder chosen in the picker (album-folders.js says so in
`ParentFolderOffered`, `AlbumInput.ParentOffered`) that is not there any more – a move or a trash took it away since – is refused (`Albums.Error.FolderGone`),
the create page too, never made again at its old place; a folder typed that is not there is made, as always. A save keeps the folder's own name while the date and the title are those it has
(`AlbumNames.NameFor`: a camera's `2023-11-09` moves as it is, it never becomes `2023.11.09`); the title is not required – a date alone names an album, the
server says when both are empty. Another folder is looked up part by part on the storage (`FolderAsync`, the create page too): a folder that is there is taken
as the storage spells it, whatever its name, whatever the case and the Unicode form it was typed in (`SameName`: SMB and Windows ignore the case, a Mac writes
`ü` as `u` and its dots; the records must say what a scan lists), a new one needs a clean name (`AlbumNames.Clean`). Never the top, into itself or below
itself, never a name or a folder a scan skips – also the storage's `ExcludeFolders`: the album and its photos would be gone after the next scan (the apps'
create, rename, `media/move` and upload refuse them too, `CleanPath(path, excluded)`; a part of any length up to 255 bytes in UTF-8, what every file system
takes, as a dated title of 110 characters makes it, or of up to 120 characters of any letters as always – longer is 400, never the storage's 500) –,
never onto another album (also one whose path differs only in the case) or a folder that is there, never where the library still knows albums or photos below
the target (a folder moved or deleted outside MatPhoto, not scanned since: two records of one path would stop every scan – `KnownBelowAsync`), never with a
record the storage spells otherwise (`OtherSpellingAsync`: the record `fest` would move the folder `Fest` of another album; the trash refuses it too, and a
new album – web and apps – is refused where a folder of its name is there in another spelling); errors on the field they are about (`ParentFolder` for the
place, `Title` for the name; a folder of that name in another folder says where and which – „In „Urlaube“ gibt es schon einen Ordner „Fest“.“,
`Albums.Error.ExistsIn`/`ExistsAtTop` –, as the place field holds a folder that is there and is no fault; under the name and for the apps' one path "a folder
of this name"); the activity log says "move from <old path>" or "rename from <old name>". **A move is one change**: the storage move and the
records hold the storage against the scan (`LibraryChanges`), and once the folder moved nothing stops before the records follow – one transaction with
`CancellationToken.None` (the person leaving the page, an app giving up), the description of the same save in it; when the database cannot save it, the folder
goes back and the save says so (`Albums.Error.NotSaved`); the trash of an album does the same. The folders made for a move that did not happen go again, the
folders the album left that hold nothing now and are no album go, upwards, both only by `IStorageProvider.RemoveEmptyFolderAsync` (a folder alone, refused
when it holds anything; WebDAV has none and keeps them) – nothing with anything in it is ever deleted, and never a folder where another storage of the same
place may begin or one above it (a source of imports inside the library: `StorageFolders.RootsInside`, looked up before the move holds the storage and for
10 s at most – the real path of a local storage on a dead network mount may not answer; then every folder stays –, a folder too many kept, never one too few: a local
folder by its path and its real path – links resolved –, an SMB share by its name whatever name or address its server is given, an SFTP/FTP folder by its
path on any server, compared without the case; an SFTP/FTP storage without a folder is the home of its account, wherever that lies: in such a library one at
`/home/max/Eingang` keeps `Eingang`, `max/Eingang` and `home/max/Eingang`, and one at the home of another account keeps every folder – `StoragesInside.Anywhere`;
two mounts of one NAS folder cannot be told). A new album – web and apps (409 on `path`) – looks for a record
of its path again once it holds the storage (a move or a scan may have put one there meanwhile). PostgreSQL cuts the paths of a moved folder by code
points (`MovePathsAsync` counts runes: an emoji is two UTF-16 units). The apps learn of a move through the change feed (the new path only: ThixPhoto keeps the
old album until its next full read of the albums).

**Library**: a scan lists, adds new files at once (`ThumbState.Pending`, resumable), then indexes new/changed/pending files newest first (3 at a time); a new path with
the hash and size of a vanished record takes that record (favourites and lists survive moves). **A scan and MatPhoto's own changes** (`LibraryChanges`): an
album made, moved or trashed, photos moved, trashed, put back or uploaded hold the storage while they change files and records, and name what they touched
– the files and folders they moved, wrote, trashed or put back (`Touch`: with everything below), and apart from them the folder of an album whose record they
made or brought back (`TouchAlbum`: a new album, an upload, a photo moved or put back into an album – only that record is kept from looking gone, the photos
copied there on the NAS stay the scan's, so one upload during a first scan of days leaves out none of them);
a scan notes the changes before it lists, holds the storage only while it compares its listing with the records (steps 2 and 3, seconds; then it writes the
records of the new files 500 at a time, each part while it holds the storage and none of a place a change touched since – `LibraryScanner.AddAsync`: a first
scan of a large NAS writes hundreds of thousands, and an upload of an app would give up waiting for all) and leaves out every
place a change touched meanwhile – the listing may show it before the change, and the moved album would look gone with every photo in it; the next scan sees
it as it is. A photo moved outside MatPhoto since the last scan whose old or new place a change touched meanwhile then waits for that scan too: a listed file
left out keeps every record that looks gone and has its size from being deleted, and a file of the size of a record left out is read first and not made a
second record of it when its content is that record's – the next scan matches the two by their content. Then it reads the new and changed files without holding the storage and writes each record while it holds it, not at all for a file a change
touched since the comparison (`LibraryScanner.SaveAsync`: a photo read at the old place of an album moved meanwhile would be a second record of a file that is
not there; the next scan reads it where it is) – and a file that may have moved there outside MatPhoto leaves the record it may be to that scan too (kept
out of what the scan deletes at its end: deleted, the photo would come back as a new record without its favourites, lists and people). The places a change
touched are kept for every scan that watches them (`LibraryChanges.Watch`, before it lists) until it ends, however long it reads – days for a first scan of a
large NAS –, and dropped once no running scan needs them. A change never waits for a listing or a reading, only for the comparison, one part of the new
records or one record written. The sidecars are read only of the photos listed where their records say. Every new such change takes the
storage with `LibraryChanges.BeginAsync` and touches what it moves (never a lock inside another); a change of many photos (trash, restore, `media/move`) takes it
for one photo at a time, reads that photo's records anew once it holds it and saves them before it lets go (and then lets go of what it tracked: every save
looks at everything tracked, thousands of photos would take minutes), and what reads the whole library (the Live Photo
pairs and the numbers of the albums, of an upload too) runs after it let go – another change or a scan waits for one photo, never for a batch; once begun it
is finished, the numbers too, whoever stops waiting (`CancellationToken.None`: a trash the person left would leave emptied albums with their old counts). Live Photos: photo + video ≤ 5 s of the same name. Folders a NAS keeps
(`@eaDir`, `#recycle` …), hidden folders, `.matphoto-trash` and the cache folder are never scanned. **People**: `Media.FaceState` (Pending / Done / Failed; a changed file is looked at again), `Face` (box relative 0..1, `Embedding` real[128], `Clustered`,
`IsIgnored` = forgotten, `IsConfirmed`), `Person` (soft delete, `Name` null = "who is this?", `IsHidden`, `CoverFaceId`), `FaceRejection` ("not this person").
`SystemSetting.FacesEnabled` (off by default: biometric data). The names live in the sidecars too (MWG regions, `Media.FaceRegions` = what the sidecar says,
`FaceRegionsApplied` = what the faces were brought in line with, `FaceRegionsWanted` = to be written; `PeopleSidecars` in `FaceWorker`, also while the
recognition is off); a change of marks never takes them away. Scope `person:<id>`; the search finds names; the viewer info lists the people and the largest faces of
nobody (`/live/faces/{id}/name|ignore`, names from `/live/people/names`); a person left without faces is gone. A change of the cache place or the sizes sets every record to
`Pending` (they stay visible) and the next scans make the thumbnails again. **Import suggestion** (`AlbumSuggestions`, pure logic, rules in `docs/DEVICE-BACKUP.md` "Which albums":
the backup of a device and imports over more than 60 days become trips, big days, `2026.12 Alltag` and `2026 Bildschirmfotos`; `ImportAnalysis` reads home and the
albums there are from the database; `ImportNames` gives both halves of a Live Photo one free name; the worker moves them together or not at all; all other imports: `ImportService.Suggest`): a folder a person named is ONE album
whatever the camera clock says (`AlbumNames.AlbumFolderOf`: day folders like `20100127` belong to their parent; device folders `DCIM`, `100CANON`, `WhatsApp Images`,
`Fotos`, years name no album); a year in the name becomes the first date of that year, else the name stays (`2008 Familie Olleck`). Only the rest goes by time and
place. Files of the import's source that are in the library are no duplicates of the library. **In place** (`ImportService.IsInPlace`: a folder of a library
imported into the same library, e.g. a NAS connected anew): the files are always moved, never copied; the target folder is the top, not `ImportFolder`; a folder that
is an album already is the group's album and a file in its album stays (no `name (2).jpg` beside itself). After every import that moved files the folders the files left that hold only what a
system leaves (`MediaFormats.IsLeftover`: `@eaDir`, `.DS_Store`, `Thumbs.db`) go into `.matphoto-trash/<date>/` (the source folder itself stays).
**Sidecars and times of an import** (`ImportWorker`): the XMP sidecar beside a file of a storage source (`IMG.JPG.xmp`, else Lightroom's `IMG.xmp`, any case
of `.xmp`) goes along under MatPhoto's name (`XmpSidecar.SidecarOf`), never over a sidecar there – its own one moved when the import moves, Lightroom's copied
and taken out of the source only when no file of its name is left beside it (a RAW and its JPEG share it); a file that stays in its album keeps its sidecar; a
sidecar that cannot go along stays, the file is imported all the same; the scan after the import reads the marks. A copy gets the time the source file had
(`item.FileModified`) where the target has a local path (`LocalPathOf`; other providers keep the time of the copy). An upload takes `.xmp` files too (the
picker's `accept`, `import.js`): they are kept in the staging folder by their folder and name (`ImportService.UploadedSidecarFile`, hashed; no item) and the run
puts the one of the same folder and name (`IMG.JPG.xmp` or `IMG.xmp`) beside the imported file; an uploaded file carries the time of the device
(`X-File-Modified`, `lastModified` in ms).

**The import folder and the backup of devices** (`docs/DEVICE-BACKUP.md`, `ImportFolders`, `BackupService`): a library that is not read-only has an import folder
(`Storage.ImportPath`, `Imports`; empty = none; `ImportFolders.PathOf` is the only place that decides) that is **never scanned** (`LibraryScanner` leaves its path
out, compared without the case) and that nothing of the library goes into – `ImportFolders.Holds(storage, path)` refuses it for a new album (web and apps), a
move of an album or of photos, an upload of the apps, the target folder of an import and the default import folder of the installation; the folder picker of
the import never offers it, and an import of a library folder above it never lists it. Below it, a folder per source with a record (`ImportFolder`: whose it is,
web | device): `Imports/<date> <first name> Web` (the uploads of a person on a day in their time zone; the same folder until an import of it ran, then
`… (2)`) and `Imports/Backup <first name> <device>` (made when a device chooses the library). A folder without a record belongs to nobody and is offered only to
administrators; a person sees only their own (`WaitingAsync`: the devices' folders counted from `BackupItem`, the others by a listing; never the files an
import that has not ended holds – `HeldAsync`). An import of a folder in it (`ImportSession.Inbox`: `CreateFromStorageAsync` with a path there – the owner, or an
administrator for one nobody owns –, `BackupService.SortAsync` with exactly the waiting files of a device, a web upload into it) is always moved within the
library and never "in place" (`IsInPlace` is false): the worker lists its files without the folders (`SourceFolder` null: grouped by time and place) and without
the held ones; after the run the files the library had already go into the trash (`FinishInboxAsync`), the backup items learn what became of their files
(`ImportedAsync`: imported where the import put them, `there`), the folders left empty go into the trash (the folder of a connected device stays, a web
folder goes) and a web folder counts as imported (`ClosedAsync`). A web upload with an import folder writes each file at once into the web folder (below it the
folder it came from; a name taken gets `(2)`, the time of the device; a sidecar under its own name beside it) – the data volume only without one. A device
(`Device`, by person and `X-Mat-Device`) is made at its first call of `backup/*`; a file is hashed with the indexer's rule (`MediaIndexer.HashFileAsync`) and not
written when a photo of a library the person may change or a waiting file of their devices has it – each looked at first –; else into `<device folder>/<YYYY>/<YYYY.MM>/` of `takenDate` in the person's
zone, the photo and video of a Live Photo under one base name; the same asset + resource again answers its item and writes nothing – unless its file is gone, then it is stored anew. **"I have it" only for a file that is
there** (`BackupService.Keeping.cs`, `docs/DEVICE-BACKUP.md`): `CheckAsync` after a scan, at most daily, lets go of the items whose file is gone (deleted,
so the device sends it again), only with a proof that the storage is the library and not an empty mount (`PlaceFile`, or something older that is there);
`HandOverAsync` before a waiting file goes into the trash; `EmptiedAsync` after the trash was emptied. Every file goes through
`ImportFolders.WriteWholeAsync`/`WriteFreeAsync` (a hidden `.matphoto-….tmp` – never `.part`, which Nextcloud refuses –, then its name) and is finished without the request's token; a full disk is
`StorageError.Full` (507, field `space`). The run of an import holds the storage per file (`LibraryChanges`), looks up the album anew, notes the planned
`TargetPath` before it moves (a run killed in between finds the file there) and gives the parts of a Live Photo one name. Discarding moves a file
into `.matphoto-trash/<stamp>/…` (`ImportFolders.TrashTargetAsync`: `<stamp>-2` when something of that path went there in the same second) and marks it; the
automatic sorting (`ImportWorker.AutoSortAsync` every minute, `AutoSorting.StartAsync`) starts an import of whole months of a device, up to 1,500 files, the newest
first, one portion after the other per library (`BusyAsync`: of all its devices; its files must be in `Media`, a scan already under way does not count; a month 30 minutes after its last upload, a day once it is over at 4 o'clock, failed files after 1, 2, 4 … 24 hours), `Automatic`, and the worker decides
it as suggested after the analysis; on for a new device; it never takes a backup item with `SkippedDate` (set by the end of a run for a
file left waiting on purpose – skipped, album switched off, discarded by the review also when the trash refused it but not as a rule discarded it,
unreadable, a copy of such a file; never one the run did not reach or could not move, an automatic run's neither: the automatic sorting tries it again
later; cleared or set again by every run that takes it). A storage gone during the analysis or the run ends the import (`ImportWorker.StillThereAsync`: reachable, and the
import folder in it), or each of its files would count as unreadable. A name in a device folder is free only when no waiting item has it (`WriteFreeAsync(taken)`:
the file may have moved into its album a moment ago). `BackupSortTests.Trouble`: all of this, and trips across portions and phones.
An import the person is not done with (`ImportFolders.Open`: collecting, analysing, review) is reopened instead of a second import of the same folder
(`OpenReviewAsync`: `BackupService.SortAsync`, `ImportService.StartFromStorageAsync` → `ImportStart.Reopened`; a year of a backup is a review of its own, `SourcePath` `<folder>/<year>`; the housekeeping never cancels a review of an import folder), and `WaitingAsync` lists its folder with
`Review`/`Held` (count 0 when it holds all). Removing a device (Settings → Geräte) disconnects it and sorts, keeps (the folder
stays the person's, without a device) or trashes its folder.

**Places** (`GeoPlaces`, `Resources/Geo`): what is stored are the names of GeoNames (English or the town's own) – `Media.City/Region/Country/CountryCode`,
`ImportItem.City/Country`, `ImportGroup.Place`, the keys `place:DE/Munich` of Explore and the apps; never a translated name. The name SHOWN follows the UI
language when it is shown: the German one of GeoNames for German, the stored one else (`CityName`/`RegionName` by the stored country code and name – a stored
name two towns of one country share with two German names shows as stored –, `CountryName` by the code: the data, never the culture of the system, whose
`RegionInfo` says "Germany" in a German UI; `Shown` for a town and country without a code, the files of an import: the country by its name). Shown so: the
viewer's info (`GeoPlaces.Line`: "München, Bayern, Deutschland"; a part named as one before it left out by the stored names, so "Vienna, Austria" is "Wien,
Österreich" and "Varna, Bulgaria" is "Warna, Bulgarien", never "Warna, Varna, Bulgarien"), Explore's cards and the title of a place, the suggestions of the search
(`LibraryService.SuggestPlacesAsync`: "Mailand" suggests Milan, `place:IT/Milan`), the review (a tile, the line of an
album, the done cards: `AlbumText.Places`) and the API (the titles and subtitles of Explore, an import file's `city`, an album's `place`: German, the API's
language). The import names its albums in the language it works in (`ImportService.Describe`/`PlaceName`: "2026.05.03 München" for a person with German).
The search finds a place by its German name too (`GeoPlaces.Matching`: the stored keys `CC/City`, `CC/Region` and the codes whose German name holds a word
of two letters or more). Explore counts a place by its key (code and town; a country by its code), so a name another dump spells otherwise makes no second
card. A newer dump changes none of the towns MatPhoto stores (`scripts/geonames.js` keeps them and adds only the German names); a name GeoNames does not know
(stored before, by another dump) is shown as stored.

**Videos in the browser**: the way of a video is decided by its codecs, never by its name (`VideoPlayback.Decide`, in the indexer – the facts of
`VideoTools.InfoAsync` – and in the worker for a record of before, `PlayMode.Unknown`): **Direct** (H.264 8 bit 4:2:0 progressive in MP4/MOV/3GP with AAC, MP3 or
no sound: the original, served as `video/mp4`), **Browser** (HEVC, VP8, VP9 profile 0/2, AV1 in MP4/MOV/WebM with sound a browser plays: the original where
`canPlayType` knows `Media.PlayCodecs`, else a rendition), **Remux** (H.264 in MKV/MTS/AVI or with PCM, AMR, AC-3 …: the video copied into an MP4), **Transcode**
(everything else: H.263, MPEG-4, WMV, MJPEG, interlaced or 10-bit H.264, HEVC in MKV, sound alone that is no AAC), **None** (nothing readable: Failed with the
reason). A rendition is an MP4 with its index first, H.264 High 4:2:0 (libx264 CRF 23 veryfast; openh264 with a bitrate where an LGPL ffmpeg has no x264), a key
frame every 2 s, AAC (copied when it is AAC-LC of at most two channels – never with a filter then), at most 1920 on the long side and never larger, the shape of
its pixels written (`setsar`, not resampled: 176 × 144 with 12:11 stays so, shown 192 × 144) and its timing 1:1 (`-fps_mode vfr -enc_time_base:v 1/90000`: a
phone's frame times exact, the start of a WMV's video too; never `-enc_time_base -1`, which 6.1 gets wrong). **The display size** of a video (`Media.Width/Height`,
the tile, the grid) is the size with the pixels made square, then turned as the file says. **ffmpeg reads only what it is given**: every input with
`-protocol_whitelist file -format_whitelist <the demuxers of the known containers>` (`VideoTools.InputArguments`) – an HLS playlist or an ffconcat list under a
video's name would read other files (another person's, another storage's) into a rendition –, temporary copies named by an id alone. `Media.PlayState`: None (no
rendition, none wanted now), Pending, Ready, Failed (`PlayError`), Evicted (taken out of the full cache: made again only when played, never by the background);
a new file, another key or another way sets Pending for Remux/Transcode/Unknown and None for the others (`MediaFacts.ApplyTo`). **`VideoWorker`**: one ffmpeg per
lane – the interactive lane for a video somebody plays (all threads), the background lane (two threads, below normal priority) for a video of more than
10 minutes somebody plays, then the videos of before (Unknown, newest first, probed only – of a remote video from a copy of its ends – until none is left), then,
unless `VideoPrepare` is None, the newest Pending of Remux/Transcode (Browser None too with All) that still fits into the cache (`VideoCacheGb` minus what is
there, its size counted; the background never takes a rendition out to make room for itself – it would make and take out in a circle); a video of before on a
local storage is probed in the request to play it (`ProbeNowAsync`: a Direct one plays at once); a file is made once (by its key; two records of one file share
it, one probed or made since takes a ready rendition over, `SaveFactsAsync` touches only the records still Unknown, and a ready rendition in the cache is never
made again over itself); a person or a link has at most two jobs waiting; a remote file is copied whole into `/data/tmp/video` only to be converted (when the
data volume has the copy, twice its size and 1 GB more besides what the other lane's job holds); the check of a rendition (ffprobe reads H.264, as long as the
original within 2 s or 2 %, the index first); a failed remux is converted once more. **What passes waits** 5, 15, 60 minutes (in memory, never Failed): any
error that is not ffmpeg's – a storage error, a library's own exception, no room in the data volume (`VideoWaitException`) –, the whole storage when it does
not answer (unreachable, a timeout, a share gone: the background passes over its videos and goes on with the others, reading past those that wait);
somebody who plays such a video meanwhile gets 503 with `Retry-After` (asking does not hurry it); the administration's retry forgets every wait
(`ForgetWaits`). Only ffmpeg failing or running out of its time (`FfmpegTimeoutException`) is Failed, until the file changes or an administrator retries
(System → Videos). **`VideoCache`**: `v/ab/<key>.mp4` beside the thumbnails (data volume or the storage of the cache – written under another name and renamed,
never over one being read), the key SHA-256 of `video-play-<EncoderRevision>|ContentHash|Size|FileModified` (the hash of a large video is only its ends; raise
`VideoPlayback.EncoderRevision` when the renditions are made otherwise); `PlayUsedDate` at most hourly, and at once for a rendition made for somebody who
plays it (whatever its lane: never played is taken out first); the cache kept to `VideoCacheGb` after every job made for somebody (never the one just made)
and every 6 h (`InstanceService.CleanUpAsync` → `VideoService.CleanUpAsync`): the never played and the least played first, never one played within 24 h (the
limit is soft then), an evicted record Evicted; renditions no ready record has go (not one of the last hour); a new place of the cache makes them again
there and deletes those of the old place (its folder `v`; the thumbnails there stay). **Play** (`GET|HEAD /media/{id}/play`, `/s/{token}/media/{id}/play`
without the right to download): the original (Direct, Browser) or the rendition with ranges, `X-MatPhoto-Play: original|rendition` says which; while it is
made 202 `{ state, phase: queued|copy|convert, progress, queue }` with `Retry-After: 2` (the queue 0 in the background lane: it has no place to tell) – a GET
asks the worker, a HEAD never does –, 503 `{ state: "unavailable" }` while it waits after a failure, 422 `{ state: "failed", error }` (a link gets no words of
ffmpeg, its detail neither); `?r=1` asks for the rendition of a Browser video the browser could not play after all (any other gets its original: a visitor
cannot make conversions). Without ffmpeg every video plays as its original, as before. The viewer (`video.js`) shows the poster at once, polls with `Range:
bytes=0-0` as `Retry-After` says (more seldom while nothing moves; after 15 minutes it says it takes longer, a 503 at once that the storage does not answer),
plays what the header says came, asks for the rendition when an original does not play and once more when a rendition does not (taken out of the cache
meanwhile), and only then says it cannot be played; the detail of `/live/media/{id}` has `video { durationMs, width, height, frameRate, videoCodec,
audioCodec, play { state, url, mime, codecs, error } }`.
**What is set on a video** (ThixPhoto's FORMAT.md "Videos", `docs/APP-API.md`): the four sidecar properties `thixphoto:TrimStart|TrimEnd|PosterTime|Mute` (seconds,
at most three decimals; the strict reader `XmpSidecar.ParseSeconds` – the shared rule `^[0-9]{1,5}(\.[0-9]{1,9})?$`, rounded half away from zero, anything
else and more than a day absent, never an exception –, both forms, any description; owned only by a video edit – `XmpSidecar.VideoProperties`, never
in `OwnedProperties`: a change of marks or of the development leaves them byte for byte; `ReaderVersion` 4) and the turn and mirror of the development, copied
into `Media.VideoEdit` (JSON of `VideoEdit`, ms) and `Media.Develop`; a photo ignores them. `MarkService.SetVideoAsync` (web `POST /live/media/{id}/video`, API
`PUT …/video`, which waits at most 5 s for the new tile) merges a change (`VideoChanges.Merge`: left out keeps, null clears the end and the poster, the 400s on
the merged edit), Editor only, never the video of a Live Photo; every read-modify-write of a sidecar holds it (`MarkService.HoldSidecarAsync`, keyed by storage
and path: a star landing while a video is saved keeps the trim); Adobe's `IMG_0001.xmp` is never a video's when a photo of its name lies beside it
(`XmpSidecar.PhotoBeside`: the scan's sync, a write, a read of one photo, a move, the trash, an import). The reading rules (`VideoEdit.Range`, `PosterMs`: a
range under 0.1 s is none, an end behind the file is its end, the poster inside the range or 1 s after its start) are ThixPhoto's; with the length unknown (a
WebM without one) an end set counts as a trim (`Trims`; the edit mode then takes the length the browser finds). **The key of a video's tile** is
`VideoEdit.KeyOf` (`video-1|content|rotation|flip|poster`, null for the tile of the unedited video) through `MarkService.KeyOf` – the one place every writer of
`DevelopHash` asks (indexer, sidecar read, write, restore, `RekeyAsync`; `KeyRevision` `…/video-1` rekeyed every video once); `VideoPosters` makes it (one
ffmpeg at a time, the rendition in the data volume or the original, the pixels made square, turned then mirrored, a poster behind the last frame the last frame,
failures waiting 5/15/60 minutes – not a cache that refused the result a moment, that is tried again at once; `DevelopRenderer` never reads a video). The grid
shows the length of the range and the shape of the turn. **The edited render** (`VideoPlayback.RenderArguments`: from the original, from the first frame at
least the start minus a millisecond, `setpts` to 0, as long as the range, turned, AAC 96k/160k or none, CRF 20) is a job of the worker (`CacheKind.Render`,
`r/ab/<key>.mp4`, the key `VideoPlayback.RenderKeyOf`; ffmpeg failing answered 422 for 5, 15, 60 minutes and forgotten by the administration's retry, a
timeout waits like any job; gone a day after its last use – `r-used/ab/<key>` in the data volume keeps that time, also for a cache on a storage);
`/media/{id}/developed` of a video, `/s/{token}/media/{id}/developed` (only with the right to download) and the API's `render` answer it like the play (200,
202, 503, 422; 422 at once without ffmpeg or an H.264 encoder, `VideoEndpoints.CanRender`; 404 for a sound alone whose sound is removed, `RendersNothing` – the
detail then offers no render). **A link of a trimmed or muted video** (`VideoService.LinkPlaysRender`) plays its render – nothing without ffmpeg – and gets
nothing of the whole file: its original, its strip and the picture of the whole video are 404 (its tile and preview are the edited cover picture whatever `?v=`
asks, 503 while it is made), its ZIP has the render as "… (bearbeitet).mp4" once it is made and else leaves the video out (`SharedFile.RenderKey`); the edit mode
says so. **The pictures of the timeline** (`CacheKind.Strip`, `b/ab/<key>.jpg`, `Media.StripState`; one every 2 s or more, ten in a row, 90 high, square, a
tile `trunc(90*dar/2)*2` wide as ffmpeg makes it – the player measures the JPEG): made with a rendition (from it, or from the file read for it), or by the
background lane after its conversions from a rendition in the data volume or a local original – never a remote file copied only for them; `/media/{id}/strip?v=`,
kept for good. The detail's `video` also has `trimmedMs`, `edit`, `edited`, `strip`, `canEdit`, `developed`, `convertible`, `linkRenders`. Whatever the cache
stores (thumbnails, renditions, renders, strips) is moved into place with a retry of a sharing violation (`ThumbnailCache.MoveIntoAsync`); `VideoTools` reads
what ffmpeg says when it is asked whether it is there and asks again after a timeout (never keeps a false of a busy start).

**UI (MatDesign rules)**: CRUD = list page (toolbar above, table/cards, pager under it, actions left below) + separate edit page (Save, Back, space, Delete); a
storage has **tabs** (General, Access, Import), System has tabs (General, Thumbnails, Import, Videos, People). The grid and the viewer are the special UI of the app (the viewer on black),
built on the toolkit. Icons via `Ui.Icon` (toolkit sprite + `wwwroot/img/app-icons.svg`). Every `td` has `data-label`. The version at the foot of the menu links to `/About`. The look is `airy` (`data-look` on `<html>` in every layout, MatDesign rule COLOR-12).

**Code**: Microsoft C# guidelines, file-scoped namespaces, `.editorconfig`. The business layer is static classes taking the `AppDbContext` and the person. No database
queries in page models or views beyond calling the business layer (the admin page Scans reads counts directly – keep it small). English identifiers and comments,
UI texts only in the catalog.

**Compose files**: no environment variables to set, no placeholders; a stack (`name:`) per file; `docker-compose.yml` (release), `.dev.yml` (nightly + pgAdmin),
`.local.yml` (build + pgAdmin + `./sample-data` as `/storage/sample`, subnet 10.253.83.0/24).

**Git**: commit under the user's name; never add a Claude/Anthropic co-author trailer or a "generated with" line (global rule of the user; it overrides any default). Branches:
`main` = release, `dev` = development. Versions: release `<major>.<minor>.<build>-<date>`, development `nightly-<build>-<date>`, local `local-<date>` (`Directory.Build.props`;
`.github/workflows/build.yml` builds, tests and pushes the image `ghcr.io/real-ttx/matphoto`).
