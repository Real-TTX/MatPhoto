# Imports on the storage and device backup – concept

> Status: **built in MatPhoto** (7.12.2026; approved as written, second version): the import folder per library, devices and backup items (migration
> `DeviceBackup`), the API `backup/*` and `import/waiting` (`docs/APP-API.md`, "MatPhoto for iOS: the backup of a device"), the automatic sorting, Konto → Geräte,
> Administration → Geräte, the tab Import of a library, Import → Wartet auf dich. MatPhoto for iOS and the test stack are next.
>
> Decided while building: the entity of the import folders is `ImportFolder` (`ImportSource` is the kind of an import). The migration switches `Imports` on for
> every library that is not read-only – not where albums lie in a folder `Imports` already or the default folder of the imports of the installation is
> there (it stays off; the administrator names one on the tab Import, which refuses a folder with albums). The review of a web upload still names albums by
> the folders of the upload (as today); a folder chosen later under *Wartet auf dich* is grouped by time and place. After an import of an import folder the
> files the library has already go into the trash (they would wait for ever). `PUT backup/device` keeps what it leaves out, as `PATCH`. The answers carry a
> little more than the table (`app`, `selection`, `current` of a device; `library` of `known`; the whole backup item). Removing a device also disconnects it.
> `backup/sort` sorts the files of one library at a time.
>
> 15.12.2026: sorting in the review – skip a file, move photos, merge albums – and *Weiter prüfen* (`reopened`, `import/waiting` with `review`/`held`);
> `BackupItem.SkippedDate` keeps the automatic sorting away from what a person skipped (below, "Sorting into albums").
>
> 23.12.2026: albums as a person would make them (below, "Which albums"), the first backup sorted by itself in portions or year by year, automatic sorting on
> for a new device, the date of the phone for files without one of their own.

## Goal

1. **Everything that is imported lies on the storage of its library from the first moment** – a web upload as much as the backup of a phone – in a folder
   **Imports** of the library that MatPhoto manages and never shows as albums. Nothing waits in MatPhoto's data volume any more.
2. A phone or tablet backs up its photos **into MatPhoto as a first-class function** (an API of its own), into its own folder below *Imports*.
3. Whatever lies in *Imports* goes into the albums **through the smart import of the web**: the same analysis (time, place, duplicates), the same review of
   the suggested albums, the same history – in the web and in the app. Because source and target are the same storage, sorting is **moving within the
   storage** (a rename, no copy).
4. Several people back up and import side by side; each one sees only their own.

## The folder Imports of a library

- **Per library** (Administration → Storages → a library, tab *Import*): *Import folder* – a folder of the library, by default `Imports`. Empty = no
  import folder: that library takes imports the way it does today (uploads in the data volume).
- MatPhoto **never scans it** as albums (as if it were listed in *excluded folders*: nothing of it in the timeline, explore, search, duplicates).
- Below it MatPhoto makes **one folder per import source** and manages it:

| Folder | What |
|---|---|
| `Imports/2026.12.07 Matthias Web` | the files a person uploaded in the web on that day (a second upload that day goes into the same folder until it is imported; after that `… (2)`) |
| `Imports/Backup Matthias iPhone` | the backup of one device of one person (name of the person + name of the device); below it `2026/2026.12/` so no folder gets too large |

  The names are those of MatPhoto's folders (`AlbumNames`, no characters a NAS refuses). Files keep the names they came with (`IMG_1234.HEIC`, a name taken
  gets ` (2)`) and the time they were taken as the time of the file; Live Photos keep photo and video under the same base name; an XMP sidecar sent along
  lies beside its file.
- Which import folder belongs to whom is kept in the database (`ImportSource`: library, folder, person, kind `web`|`device`, device) – a folder that someone
  makes by hand in *Imports* belongs to nobody and is offered only to administrators.
- A folder left empty after its import goes (as the folders an import leaves today); a device folder stays. The month folders in it are removed only by the step
  of the storage that refuses a folder with anything in it (WebDAV has none, there they stay): the phone may be sending a photo into one at that moment.

## Backing up a device

- **Device**: one installation of an app on a phone or tablet, signed in with the device sign-in. It names itself with a stable id it makes once
  (`deviceId`, kept in the keychain) and a name (`iPhone`); connecting it again keeps the device. It belongs to the person of its token.
- The person chooses on the device **into which library** it backs up (one where they are Editor – the import folder is there) and **what** it backs up:
  all photos or the chosen albums of the phone, videos yes/no, screenshots yes/no, from a date, only over Wi-Fi. MatPhoto keeps that choice to show it.
- Before it uploads the device asks what MatPhoto knows already (`POST backup/known`, by its own ids of the files and, when it sends them, by content
  hash): a reinstalled app or a second app on the same phone uploads nothing twice.
- Each file goes up on its own (`POST backup/files`, multipart, through the background upload of iOS). MatPhoto hashes it: a file the person's libraries or
  their import folders have already is **not written** (*was there already*, with the photo it is); otherwise it goes into
  `Imports/Backup <person> <device>/<YYYY>/<YYYY.MM>/`. Every file is kept per device (*backup item*: the device's id of it, hash, size, path, and what
  became of it: *waiting*, *imported* into which photo, *there already*, *discarded*).
- With a file the phone may say whether it is a **favourite** (`favorite`) and in which of the person's own **albums** it is (`albums`): the photo an import
  makes of it gets the heart of the account at the next scan, once (`BackupService.FavoritesAsync`: a heart taken away stays away), and a trip or a day most of
  whose photos share one album of the phone is named after it, date and name (`ImportAnalysis.SuggestAsync`). The albums of the months and of the screenshots
  and an album that is there keep their names.

## "I have it" means the file is there

- Only a library the person **may change** counts as their backup: one they may only see can lose its photos without them. A library removed from MatPhoto
  takes its backup items along (not the discarded ones): the phone sends the files again.
- A waiting file is **looked at before the server relies on it**: the same photo sent again, the twin of another device. A photo of the library counts when
  its file is there. A photo in the trash counts too – it was put there on purpose –, and once the trash is emptied it is *discarded*: never asked for again.
- **An empty file is none** (the power went before the disk had its bytes; only FTP and WebDAV, which may name no size, are believed), and **an open review
  proves nothing**: only an import that runs may have moved a file that is not at its place.
- **A copy goes into the trash only beside its photo**: at the end of a run, a file the library had already is trashed when the photo of the library – or its twin the
  run imported – is there at that moment. Else it is the last one, and waits for the next sorting. A photo sorted into **another storage** leaves the first one for
  good only when the new storage names the size of the copy (FTP and WebDAV may not): else the file goes into the trash.
- **Once a day, after a scan**, MatPhoto looks after everything the devices have in a library (`BackupService.CheckAsync`): a file somebody put into an album
  by hand becomes *imported*, one that is gone loses its item – the numbers of the device go down, `known` answers *unknown*, the iPhone sends it again. So a
  photo deleted on the NAS outside MatPhoto comes back from the phone; deleted in MatPhoto it does not.
- **A storage that does not answer, or a share that is not mounted and looks empty, proves nothing.** A file counts as missing only when the hidden file
  `.matphoto-place` lies in the import folder (written once everything known was found) or something MatPhoto knew before that file is there. A disk replaced
  by an empty one looks like a share that is not mounted: remove the library and add it again.
- **Removing a device, discarding a file, a rule that discards**: the only copy another device of the person relies on is not trashed, it moves into the
  folder of that device and waits there. A device that asked `known` and was told "I have it" from another device's file relies on it as one that sent it: it gets
  its record.
- A file is written under a hidden name (`.matphoto-….tmp`) and gets its own when it is whole; a part left by a server that was stopped goes after a day.

## Sorting into albums = the smart import of the web

- The page **Import** of the web shows above *Upload* and *Folder of a storage* what waits for the person (*Wartet auf dich*): the folders of the import
  folders (*Backup Matthias iPhone – 128*, *2026.12.07 Matthias Web – 40*; **Einsortieren** starts the import of exactly the files waiting there, not
  those in a running import) and the reviews left open (**Weiter prüfen**: a folder whose files an open review holds, or another import in review).
- The **analysis and the review page are those of the web import**. Folders below *Imports* name no album (as `DCIM` or `WhatsApp Images` today): the files
  are grouped by the rules below ("Which albums"); duplicates are folded away; the person changes names, skips albums or puts one into an album there is.
  Importing **moves** the files from *Imports* into the album folders of the same storage.
- A web upload goes the same way: the files go into `Imports/<date> <person> Web` of the library chosen as the target (the default of the installation,
  changeable before the upload), then the analysis and the review start as today.
- The app does the same through the API: *Eingang: 128 Fotos → Einsortieren* starts the import of its device folder (`POST backup/sort`) and shows the
  review it already has.
- **Automatic sorting** (per device, on for a new one since 23.12.2026; a device there before keeps its choice): MatPhoto imports what waits by itself with its
  suggestions unchanged, in **portions of whole months** (up to about 1,500 files, a larger month alone), the newest first, one after the other. A month is
  taken once nothing came for it for 30 minutes – the phone may go on uploading others for weeks –, a day only once it is over (at 4 in the morning, time
  zone of the installation), so yesterday's photos are in their album in the morning. The next portion waits for the scan that shows the albums of the last
  one (30 minutes at most), or a trip over the turn of a month would become two albums; when the older portion brings the days the trip began, the album gets that
  day and the folder of its year (`2026/2026.01.01 Cuxhaven` → `2025/2025.12.29 Cuxhaven`, `AutoSorting.BeganEarlierAsync`) – a name a person gave it stays.
  Files whose import failed rest 1, 2, 4 … 24 hours and stop no other
  month. Both halves of a Live Photo are taken or none. Each portion is an import of the history like any other (*automatisch*). A server that restarts in
  the middle goes on with the portion where it was.
  One portion runs at a time **per library**, the device that waited longest first: two phones of a family that were on the same trip share its album. A
  storage that is gone – not reachable, or its folder there but not mounted – starts no portion and ends the one that runs; no file is to blame, all of them
  are tried again. A file that cannot be read waits for the person only after a second try. A photo from the future (the clock of a camera) counts as taken on
  the day it came.
- **Year by year** (`backup/sort { year }`, the rows of the years under *Wartet auf dich*): a review of a year has about 40 albums where the whole backup had
  hundreds. The open review of one year keeps no other year from being sorted, and a review holds its files: the automatic sorting never touches them.
- A file **skipped** in the review (*Überspringen*: per file, or its album switched off) stays where it is and waits again under *Wartet auf dich* (sorted
  later, or **discarded**: moved into `.matphoto-trash` and marked, so the device never uploads it again). Its backup item stays *waiting* and gets
  `SkippedDate` (migration `ImportSorting`, 15.12.2026) – so does a file the review discarded (also when the trash refused it; not one a rule discarded:
  the automatic sorting does the same) and a file the analysis could not read: the automatic sorting never takes such a file again (no import of a skipped
  or discarded photo within the hour, no hourly import of an unreadable file); a sort a person starts takes it, and the end of that run sets or clears it
  again. A run that fails halfway still records what became of the files it moved; the files it did not reach or could not move wait without
  `SkippedDate` – the automatic sorting tries them again later (1, 2, 4 … 24 hours). A review whose every album is skipped runs too ("0 importiert · 3 warten weiter").
- The review can be edited before it runs: photos move into another album or a new one (*Verschieben nach …*, *Neues Album aus Auswahl*), albums merge
  (*Zusammenführen mit …*); the dates and places follow (`ImportService.MoveItemsAsync`, `MergeGroupsAsync`; API `import/{token}/move|merge`).
- **A Live Photo is one tile** with a mark (since 23.12.2026): every action, move and merge takes the photo and its video, the photo decides. A review of
  before with the two in different albums shows and imports them together (`ImportService.KeepTogether`).
- **Two devices** may have one review open. Each change makes it another version; a decision, move or merge about an older one is refused ("Der Import wurde
  inzwischen geändert.") and nothing is saved – nobody decides about albums they do not see.
- **What came of it**: the result names each album made or filled and every file that could not be imported, with the reason. An album folder that cannot
  be made (a file of its name lies there) fails the photos of this album only; they wait again. A storage that does not answer stops the run as before.
- **An open review is never a dead end**: sorting a device (or a folder of *Wartet auf dich*) while the person's import of it is not done answers that
  import (`reopened`); `import/waiting` lists the folder with that review (*Weiter prüfen*) even when it holds all of its files. The housekeeping never cancels
  it (its files lie in the library, nothing is won); only a forgotten upload into the data volume goes after 7 days, its files are deleted with it.

### Which albums

`AlbumSuggestions` (pure logic, `Services/Library/AlbumSuggestions.cs`). A backup is a life with a phone, not an event: until 23.12.2026 every pause of 8 hours
made an album, a backup of 20 months about 400. For **the backup of a device and every import over more than 60 days** (all others: time and place as before; a
folder a person named is an album in both):

| Reason | Album |
|---|---|
| `trip` | Days in a row away from home (at least half of the files with a place more than *Entfernung* – Administration → Bibliothek, 50 km – away), at most 2 days without photos in between, at least 5 files. Named after the first day and the town of at least 40 % of the days, else the country. |
| `day` | A big day at home: more files in a row than on 39 of 40 days of the person (about one day in six weeks), at least 30, at most 60. Date and town. |
| `month` | The rest of a month: `2026.12 Alltag`. |
| `screenshots` | `2026 Bildschirmfotos`. |

- **Home** is the circle of 25 km with photos on the most days, half a year around each day, counted over the library and the import together (one who moves has
  two). Fewer than 10 days with a place there: no home, no trips.
- **An album there is wins**: the same name (month, screenshots), an album whose photos away from home touch the trip, an album of that day at most 10 km away.
  Two that fit equally: none, a new one.
- **A Live Photo is one thing**: the device says which video belongs to which photo (`pairedVideo`); it is counted once, never split between two albums and gets
  one name. Everywhere else it is the short video of the same name.
- **A file without a date of its own** has the one of the phone (`BackupItem.TakenDate`, `DateSource.Device`) – in the review, for the time and place of the album
  and in the library (`LibraryScanner.TakeDeviceDateAsync`).
- **Folders per year** (`<target>/<year>/<name>`): suggested when the library has its albums there already or more than 12 are new, and by the automatic
  sorting for as long as its last portion did (the end of a backup goes where its beginning went); the switch *In Jahresordner* of
  the review, the automatic sorting follows the same rule. A folder of that name that is there is used.
- Names are in the language of the person who started the import; an album `2026.12 Everyday` takes the files of *Alltag* too.

## People, rights, privacy

- Every person sees **only their own import folders and devices** in MatPhoto (web and API). An administrator sees per device the numbers and the space
  (Administration → Geräte), and the folders of *Imports* that belong to nobody.
- Backing up and uploading need **Editor** on the library whose import folder takes the files (as uploading today); sorting needs Editor on the target
  library (as every import).
- The files lie on the storage: whoever may open that folder on the NAS itself sees them there – MatPhoto adds no protection beyond the NAS's own.
- Removing a device (Konto → Geräte) asks what becomes of its folder: sort it first, keep it, or put it into the trash.

## Web pages

| Page | What |
|---|---|
| Konto → **Geräte** | Each device of the person: name, app, library, last backup, what it backs up, photos backed up, **waiting** with *Einsortieren*, *automatisch einsortieren*, remove. Replaces *Verbundene Apps* (a device is shown with its connection). |
| **Import** | *Wartet auf dich* (the import folders of the person with their new files) above the upload and the storage folder; the review and the history as today. |
| Administration → Storages → a library → tab **Import** | The import folder of the library. |
| Administration → **Geräte** | Every device of every person with its numbers and space; the folders of *Imports* that belong to nobody. |

## API for apps (`/api/apps/v1/backup/…`; every call names the device by the header `X-Mat-Device: <deviceId>`)

| Request | Answer |
|---|---|
| `PUT backup/device` `{ name, app, library, selection: { albums, videos, screenshots, since, wifiOnly, notBackedUp: { albums, photos, photoCount, hidden } } }` | the device `{ id, name, library, folder, counts: { backedUp, waiting, imported }, lastBackup, autoSort }` (made at its first call, `autoSort` on; 409 `field: library` when the library has no import folder, 403 without Editor) |
| `GET backup/device` | the same |
| `PATCH backup/device` `{ autoSort?, library?, selection? }` | the same |
| `POST backup/known` `{ items: [{ asset, resource, hash?, size? }] }` (≤ 1000) | `[{ asset, resource, state: "unknown"\|"waiting"\|"imported"\|"there", mediaId? }]` |
| `POST backup/files` multipart: `asset`, `resource` (`photo`\|`video`\|`pairedVideo`), `takenDate`, `modified`, `file` | the backup item `{ id, state: "waiting"\|"there", path?, mediaId? }` (`there` writes nothing) |
| `GET backup/waiting?cursor=` | the files waiting, newest first |
| `GET backup/waiting/{id}/thumb` | JPEG |
| `POST backup/sort` `{ items?: [ids], year? }` | `{ token, reopened }` of the import (then `import/{token}` as today; `reopened`: the open review of these files) |
| `POST backup/discard` `{ items: [ids] }` | 200 – into the trash, never asked for again |
| `GET backup/devices` | the person's devices |
| `GET import/waiting` | the person's import folders with their new files (what the page Import shows on top), with `review`, `held`, `periods` (per year) and `autoSort` |

Errors are `{ message, field }` as everywhere.

## The iOS app (MatPhoto for iOS)

- **What is backed up**: all photos or *chosen albums* of the iPhone (the albums of Photos with their numbers), videos, screenshots, from a date, Wi-Fi only
  – for every target.
- A **MatPhoto target** = this device into a library (its import folder): the backup page shows *Wartet: 128 Fotos → Einsortieren* (the review the app has)
  and *automatisch einsortieren*. No album to choose any more.
- A **NAS target** (no server) writes `<folder>/Imports/Backup <device>/<YYYY>/<YYYY.MM>/` – the same layout, so a NAS folder of the app can later become a
  library whose MatPhoto (or ThixPhoto's import) sorts it.
- **Changing over**: a target of today (an album of a library) becomes the device of that library; what was uploaded stays where it is (an album
  *Kamerarolle* can be sorted with an import in place), what the app has done is not uploaded again (its ids go to `backup/known` once).

## Order of work

1. MatPhoto: the import folder per library (setting, never scanned, the folders it manages), web uploads into it, the page Import with *Wartet auf dich*,
   the in-place grouping of folders below *Imports* by time and place; then devices and backup items (entities, migration), the API `backup/*`, automatic
   sorting in the background worker, Konto → Geräte, Administration → Geräte; database and contract tests.
2. MatPhoto for iOS: device id, the choice of albums, the MatPhoto target onto `backup/*`, *Wartet / Einsortieren*, the NAS layout; tests.
3. Test stack, then live on photo.schmoldt.it.

## Decided by default (say if not)

- The import folder is `Imports` and is switched on for every library that is not read-only (an administrator can name another or switch it off).
- Sorting: by itself for a new device (since 23.12.2026), else with the review; *automatisch einsortieren* per device.
- A library without an import folder takes web uploads as today (data volume); devices need a library with an import folder.
