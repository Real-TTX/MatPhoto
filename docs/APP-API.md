# The API for apps (ThixPhoto)

MatPhoto serves the API that the desktop app **ThixPhoto** codes against: `<MatPhoto>/api/apps/v1/`. The contract is ThixPhoto's
`docs/MATPHOTO-API.md` (repository Real-TTX/ThixPhoto); this note says how MatPhoto implements it and what it adds to the web. The iOS app **MatPhoto for iOS**
(repository MatPhotoMobile; until 11.12.2026 a part of the repository MatMobile) uses the same API and the additions of the section [MatPhoto for iOS](#matphoto-for-ios-favourites-people-the-import-explore-decided-2026-12-07): the heart, the
people, the smart import and Explore – and the backup of the phone ([below](#matphoto-for-ios-the-backup-of-a-device-built-2026-12-07), `docs/DEVICE-BACKUP.md`).

## Signing in a device

1. ThixPhoto calls `POST device/start` `{ client, deviceName }` and shows the `userCode` (`WXYZ-1234`). It opens `verificationUrl`
   (`/Account/Apps/Link?code=…`, behind MatPhoto's own sign-in, also through MatIdentity).
2. The person sees the code and the name of the device and chooses **Erlauben** or **Ablehnen**.
3. ThixPhoto polls `POST device/poll` `{ deviceCode }` every 5 s: **428** while it waits, **200** `{ token, accountName }` once, **400** when it was denied,
   has expired (10 minutes) or the token was fetched already.

The token (`mpa_…`) is a bearer token for `/api/apps/v1` only (never for the pages or `/live`), with the rights of the person: a library is a library storage they
may see, `canWrite` is the role Editor (a read-only storage is never writable), every change of a Viewer is **403**, what they may not see is **404**. Only the
SHA-256 of the token is kept. **Settings → Geräte** (`/Account/Devices`; the old address `/Account/Apps` leads there) lists the phones that back up with their
connection and the other connected apps with the time they were last used, and disconnects them at once. Errors are `{ "message", "field" }` in German.

## Where things are

| Part | Code |
|---|---|
| Endpoints | `Services/Apps/AppApiEndpoints.cs` (thin), business layer `Services/Apps/AppLibrary.cs` (+ `AppLibrary.People.cs`, `AppLibrary.Import.cs`, `AppLibrary.Explore.cs`) |
| Favourites, people, import, Explore | `LibraryService.SetFavoriteAsync`/`ExploreAsync`/`IdsAsync`, `Faces/PeopleService.cs`, `Faces/FaceCrops.cs`, `ImportService.cs` + `ImportWorker.cs`; the trigger of the migration `FavoriteRevision` |
| The backup of a device, the import folders | `Services/Apps/AppLibrary.Backup.cs` (the shapes), `Services/Library/BackupService.cs` (devices, files, sorting, discarding, the automatic sorting), `Services/Library/ImportFolders.cs` (the import folder of a library and its folders); migration `DeviceBackup` |
| Sign-in, tokens, the bearer authentication | `Services/Apps/AppAccess.cs` (`AppAccess`, `AppTokenHandler`), pages `Pages/Account/Devices` (+ `DeviceRemove`), `Pages/Account/AppLink` |
| Marks and development | `Services/Library/Marks.cs` (`PhotoMarks`, `DevelopSettings`, `MarkFilter`), `MarkService.cs`, `XmpSidecar.cs` |
| Developed pictures | `Services/Library/DevelopEngine.cs` (ThixPhoto's pipeline on ImageMagick pixels), `DevelopRenderer.cs` (cache, on demand) |
| A photo in an editor and its copy | `Services/Apps/AppApiEndpoints.Edited.cs` (`developed`, `edited`), business layer `Services/Library/EditedCopies.cs` (the same for MatPixel in the browser), `PictureExif.cs`; table `EditedCopy` |
| Trash, moves, albums by path | `TrashService.cs`, `MediaActions.MoveAsync`, `AlbumService.CreateAtAsync/RenameAtAsync/TrashAtAsync` (a rename is `AlbumService.MoveAsync`, the move of the web too) |
| Change feed | the sequence `LibraryRevision` and the triggers of the migration `AppApi` (`MediaRevisionDevelopHash`: also the key of the developed pictures) |
| Sidecars read again (the update), one photo on demand | `MarkService.SyncAsync` (the scan, `SidecarFailures`), `MarkService.ReadIfUnreadAsync` (`GET media/{id}`), `LibraryScanner.DueAsync` |
| Keys of the developed pictures made again at the start | `MarkService.RekeyAsync` (`DevelopSettings.KeyRevision`, `SystemSetting.DevelopKeys`) |
| Tests | `tests/MatPhoto.Tests/AppApiTests.cs` (the contract, read with the shapes of ThixPhoto's client), `MarksTests.cs` |

## The marks live in the sidecar

Ratings (0–5, −1 = rejected), flags (`pick`/`reject`), colour labels, keywords (`Familie|Julius`), title, caption, creator and copyright, and the development, are
written into the XMP sidecar beside the file (`IMG_2041.JPG.xmp`) with the property names of ThixPhoto's FORMAT.md (`xmp:Rating`, `xmp:Label`, `thixphoto:Flag`,
`dc:subject` + `lr:hierarchicalSubject`, `crs:Exposure2012` …, `thixphoto:Rotation`/`Crop*`). Every other property of the file stays (a sidecar of Lightroom keeps
its tone curve); a sidecar of Lightroom (`IMG_2041.xmp`) is read when there is no own one. The write is atomic (a hidden temporary file, then renamed). The record
of the photo keeps a copy for queries; **the file is the truth**: every scan reads the sidecars that are new, changed or gone, so marks set by ThixPhoto in a folder
library on the same NAS (or by Lightroom) appear in MatPhoto. A sidecar moves with its photo (another album, the trash and back). A record remembers the version
of the reader that read its sidecar (`Media.SidecarReader`); when MatPhoto learns to read more properties (`XmpSidecar.ReaderVersion`), the next scan reads every
sidecar once more, changed or not (version 2: Lightroom's texture, grain, noise reduction and split toning of files read before), and what reads differently
comes through the change feed. That scan does not wait for the interval of the library: the first look of the scanner after the start (15 s) scans every library
with such a sidecar, also one that is scanned only by hand, and the library stays due until no such sidecar is left in it (a scan somebody starts counts too):
after a scan that failed (the NAS not mounted yet, gone while the sidecars are read: that fails the scan) or could not read them all it is scanned again 5,
15, 60 minutes later, then every hour, while the storage is not known to be unreachable – at most 5 scans in a run of MatPhoto (a scan that fails every
time, a folder whose listing always fails, then waits for the next scan or start). Every scan that cannot read such a sidecar counts it
(`Media.SidecarFailures`): another program holds it open or locked (SMB sharing violation, WebDAV 423: `StorageError.Locked`), an error of the file or the
server, no permission (another user's file; FTP: a 550 that says "denied", "permission" or "not allowed", and any 550 to RETR of a file SIZE has just found –
vsftpd's "Failed to open file."), gone since the listing. A read in between starts again from 0; **three in a row** make the record count as read by the
reader of now, so neither the re-read nor any start waits for it any more, but its development stays **unconfirmed** (`developRead` false) until a read
of the sidecar succeeds: every scan that runs anyway tries it, and so does `GET media/{id}`.

`media` and `changes` answer the records as they are and never read a file. **One photo**, `GET libraries/{lib}/media/{id}` (the Media of a page; 404 when
the library has no such photo), reads the sidecar of a photo whose development is not confirmed first (an older reader read it, or scans could not) and
saves the record at once, with the key of its developed pictures: an app asks for it before it copies a development or opens a photo to develop it, so it
never starts from the old reading (a copy of it, pasted onto another photo, would erase there what the reader learnt). Any error of that read (a lock, the
storage gone or known to be unreachable, an error of the file) answers the record as it is, with `developRead` false; a change made while the sidecar was
read (a `PUT`, the web) wins over that read – a move or a rename made meanwhile leaves the old reading, again with `developRead` false; a photo that went
into the trash or became the video of a Live Photo meanwhile is **404**, as for a page. The endpoint is an addition to version 1 of the contract: an older
MatPhoto answers 404, and an app then works with what it has.

**`developRead`** (in every Media: pages, the change feed, one photo, the answers of changes) is false when the development of the record is not what its
sidecar says as MatPhoto reads it now – an older reader's reading not read again yet, or a sidecar scans could not read. An app copies no such development
and starts no preset from it (it would erase, wherever it is pasted, what the reader learnt); it asks `GET media/{id}` again later. The change feed carries a
photo whose development becomes unconfirmed by failed reads or confirmed again; one that became unconfirmed by an update of MatPhoto (a new reader) is not
in it – `GET media/{id}` answers how it is now. An older MatPhoto sends no `developRead`: read.

Setting marks writes into the storage, so it needs the role Editor; everybody who sees a photo sees its marks. `PUT …/marks` changes only the marks: the
development stays as the sidecar has it, and the answer shows it (ThixPhoto sends `develop` only when its development differs from that one).

## People are shared through the sidecars (decided 2026-12-04)

ThixPhoto finds and names faces itself in a folder library; MatPhoto finds them on the server. Both keep the **names in the sidecar** as MWG face regions
(`mwg-rs:Regions`, ThixPhoto's FORMAT.md "Gesichter und Personen": the centre and size of the box, 0 … 1 of the photo upright and undeveloped, `mwg-rs:Name`,
ThixPhoto's `thixphoto:NotNames` for "not this person") – so a library on a NAS that MatPhoto scans and ThixPhoto opens as a folder shows the same people
in both, and Lightroom and digiKam read them too. The features of the faces and the people without a name stay in each app (biometric data, never in a file).

- **Reading**: the scan reads the regions with the marks (`XmpSidecar.ReaderVersion` 3: every sidecar is read once more after the update) into
  `Media.FaceRegions`; `PeopleSidecars.ApplyAsync` (in `FaceWorker`, also while the recognition is off) puts each region on the face found there
  (overlapping by 30 %), else makes a face without features; a name is a person (made when nobody has it – a name joins people), confirmed; a region that
  left the file takes the name from its face.
- **Writing**: naming, joining, moving a face, "not this person", forgetting, and the grouping putting a face to a named person mark the photos
  (`Media.FaceRegionsWanted`); `PeopleSidecars.WriteAsync` writes the regions of their named faces (and the names they are not) into their sidecars – by
  the server, like a scan reads them (a read-only storage keeps the names in the database). Any person who sees a face may still name it, as before.
- **The API** carries the regions in `marks.faces` (x, y from the top left, width, height, name, notNames), read only: `PUT …/marks` and the web's marks keep
  the faces the sidecar has (`MarkService.WriteAsync` writes faces only for `PeopleSidecars`); a change of them raises the revision (the trigger counts
  `FaceRegions`) and the `version`. ThixPhoto uses **no people endpoints**: it shows the names of a MatPhoto library (page Personen, the person filter)
  and leaves naming to MatPhoto – a second recognition on the client and a second way to name would only give two truths. MatPhoto for iOS names through the
  people endpoints of the server (below), which are MatPhoto's own naming, as the web's.

## The development is rendered by the server

`PUT …/develop` stores the settings in the sidecar; the thumbnail, the preview and a developed download are made from the original with ThixPhoto's pipeline
(geometry; noise reduction; Verstärken; white balance and exposure in linear light, tone curve, colour with foliage, sky, golden hour and split toning, vignette;
texture, clarity, glow, sharpening, grain – `DevelopEngine`, the constants of ThixPhoto's engine), kept in the cache under a key of the content and the settings
(the picture as it was stays under its own key). They are made right after the change and otherwise when they are first asked for. `original` is always the
untouched file (with ranges).

`develop` in a Media and the body of `PUT …/develop` (camelCase; every field is optional – what a client leaves out (or sends as `null`) keeps the value the
sidecar has, a photo without a development starts from 0 and the crop 0, 0, 1, 1 – so a client that knows fewer tools keeps working and erases none of the
others; values out of range are brought back, sliders are rounded to whole numbers, the straightening and the crop to five decimals, as ThixPhoto keeps them;
names the development does not have are left out; a body that is no object, has more than 200 names, names a field twice (in any case: `exposure` and
`Exposure`), has a value of the wrong kind or JSON that is no text (an escaped lone surrogate, `"\uDC00"`, in a name or in a number written as text) is
**400** with the field):

| Field | Range | Sidecar |
|---|---|---|
| `exposure` | −5 … +5 (hundredths) | `crs:Exposure2012` |
| `contrast`, `highlights`, `shadows`, `whites`, `blacks` | −100 … +100 | `crs:Contrast2012`, `crs:Highlights2012`, `crs:Shadows2012`, `crs:Whites2012`, `crs:Blacks2012` |
| `temperature`, `tint`, `vibrance`, `saturation`, `clarity`, `dehaze`, `vignette` | −100 … +100 | `crs:IncrementalTemperature`, `crs:IncrementalTint`, `crs:Vibrance`, `crs:Saturation`, `crs:Clarity2012`, `crs:Dehaze`, `crs:PostCropVignetteAmount` |
| `sharpness` | 0 … 150 | `crs:Sharpness` |
| `grayscale` | bool | `crs:ConvertToGrayscale` |
| `texture` (Struktur) | −100 … +100 | `crs:Texture` |
| `grain` (Korn) | 0 … 100 | `crs:GrainAmount` |
| `noiseReduction`, `colorNoiseReduction` (Rauschen, Farbrauschen) | 0 … 100 | `crs:LuminanceSmoothing`, `crs:ColorNoiseReduction` |
| `shadowHue`, `highlightHue` (Farbstimmung) | 0 … 360 | `crs:SplitToningShadowHue`, `crs:SplitToningHighlightHue` |
| `shadowSaturation`, `highlightSaturation` | 0 … 100 | `crs:SplitToningShadowSaturation`, `crs:SplitToningHighlightSaturation` |
| `toningBalance` | −100 … +100 | `crs:SplitToningBalance` |
| `enhance`, `sky`, `goldenHour`, `foliage`, `glow` (Verstärken, Himmel, Goldene Stunde, Laub, Leuchten: ThixPhoto's own) | 0 … 100 | `thixphoto:Enhance`, `thixphoto:Sky`, `thixphoto:GoldenHour`, `thixphoto:Foliage`, `thixphoto:Glow` |
| `rotation` (0 … 3), `flipHorizontal`, `angle` (−45 … +45), `cropLeft`, `cropTop`, `cropRight`, `cropBottom` (0 … 1) | | `thixphoto:Rotation`, `thixphoto:FlipHorizontal`, `thixphoto:Angle`, `thixphoto:Crop*` |

### "Verbessern": the looks and the drafts (built 2026-12-26)

The page "Verbessern" (a few sliders and a row of looks) of the web viewer and of MatPhoto for iOS. It sets the fields above and nothing else; a look is a set
of their values, not a field. A library with **`canDevelop`: true** (`GET libraries`; an Editor) has both addresses, an older MatPhoto sends none.

- **`GET libraries/{lib}/media/{id}/develop`** → `{ "develop": { every field above with its value }, "looks": [{ "key": "auto", "name": "Automatisch",
  "develop": { every field } }] }` – the development as the sidecar says it (read first when its reading is not confirmed). The keys `auto`, `crisp`,
  `dramatic-sky`, `golden-hour`, `clear-view`, `cinema`, `bw-classic` and their values are those of MatPhoto Desktop (`PhotoToneService.Looks` here,
  `LookService` there: change both). A look replaces every tone field and leaves `rotation`, `flipHorizontal`, `angle` and the crop as they are.
- **`GET libraries/{lib}/media/{id}/draft?edge=1280&s={"sky":50}`** → a JPEG of at most `edge` pixels (80 … 2048, 1280 when it is left out) with the tone of
  `s` (the fields that are not 0, as JSON, percent-encoded; none: the photo without a tone – "before") on the turn and the crop the photo has; what `s` says of
  those is left out. Made from the preview in the cache, never from the original, in 20 to 200 ms, two at once; stored nowhere (`no-store`). An app asks for
  one at a time and always for the newest values. **400** `s` (no tone, more than 4000 characters), **404** without a preview.
- **403** for a Viewer, **400** `develop` for a video. Saved is with `PUT …/develop`: only the fields that changed.

The web has the same without the library in the address: `GET` and `POST /live/media/{id}/develop` (the `POST` answers the detail of the viewer), `GET
/media/{id}/draft`; never on a shared link.

A value is written only when it is not its default; what cannot be negative is written without a sign (`crs:GrainAmount="30"`), the other sliders with one
(`crs:Texture="-20"`), as Adobe does. The key of the developed pictures (`Media.DevelopHash`) takes the tools that came with ThixPhoto's Verstärken, Himmel,
Farbstimmung … only when one of them is used, like ThixPhoto's stamp: photos developed before keep their key and their cached pictures.

The engine draws as ThixPhoto's: Lightroom's colour noise reduction of 25 (what it writes into the sidecar of every RAW) is the zero line – 0 to 25 draw nothing
and count nothing in the key, above it the amount is (value − 25) / 75. Alone it is no development (as ThixPhoto): a RAW whose sidecar has nothing else has
`develop` null and no developed pictures; the value stays in the sidecar and comes with a development made on top of it. The radii of the noise reduction follow the long edge of the whole picture of the render
before it is turned and cropped (made for 4000 px: the noise is as large as the pixels of the photo, however much a crop keeps), the cells of the grain the long
edge of the part that is shown (1/1600 of it), so a thumbnail looks like the full size made smaller. A development with noise reduction, grain or foliage, which
the engine draws otherwise than when the new tools came, has a key with the revision of the engine: its cached pictures are made again, every other key stays.
The keys are made apart from reading the sidecars again: the first start of a MatPhoto with another revision of the keys (`DevelopSettings.KeyRevision`,
kept in `SystemSetting.DevelopKeys`) gives every record the key of its stored development, also the photos in the trash and those whose sidecar is not
read again yet or cannot be read (`MarkService.RekeyAsync`, before the scanner and the endpoints run); a photo restored from the trash gets it too.

## The change feed

Every change that an app shows – a photo added, moved, renamed, trashed or restored, what was read from its file, its marks or development, the key of its
developed pictures (`DevelopHash`: the engine draws a tool otherwise, migration `MediaRevisionDevelopHash`); an album made, renamed or trashed; a list
changed – takes the next number of the PostgreSQL sequence `LibraryRevision` (triggers on `Media`, `Album`, `Collection`, so the scan, imports and the web
count as well as the API; faces and thumbnails do not). A heart set or taken away (a row of `MediaFavorite` coming or going: the web, the API) gives its photo
the next number too (migration `FavoriteRevision`). The revision of a library is the largest of its rows. `changes?since=` answers the photos changed
since (with their album, so a move is a change), the ids gone, the albums new or renamed and whether a collection changed; `albumsChanged` says whether any album did,
also one that is gone, which no name tells: the app reads its albums again (an older MatPhoto sends none). The `version` of a photo is a
fingerprint of the file, the marks, the development and the key of its developed pictures (a photo without a development keeps the version it had before the
key was part of it). `pictureVersion` is a fingerprint of its pictures only (16 hex digits of the key of its developed pictures, or of the content of a photo
without a development – the key `thumb` and `preview` are made by): it changes when the server draws the photo otherwise – a new file, another development,
the engine draws a tool otherwise – and never with the marks. An app keeps the thumbnail and the preview it fetched by `pictureVersion` (by `version` every
star would fetch them again); an older MatPhoto sends none. When the developed picture of a photo cannot be made just now (its original cannot be read for
the moment, the NAS does not answer in time …), `thumb` and `preview` answer the picture as it is, with the header **`X-MatPhoto-Picture: undeveloped`** and
`Cache-Control: no-store` (no ETag): an app shows it but never keeps it under the `pictureVersion` of the developed one, and asks again the next time. The
web does the same (`/media/{id}/thumb|preview`, the pages of a link), and its service worker keeps no `no-store` answer.

## Albums by path

An album is a folder, named by its path in the library (`2024/2024.07.14 Sommer am See`); albums lie in albums by their paths alone (`Urlaube/2023 Italien` lies
in `Urlaube`). `albums/rename` is the same move as the page of an album in the web (`AlbumService.MoveAsync`): another name, another folder or another album
of the same library, or both in one step; the folders above the new path are made, the photos and the albums below keep their ids and come through the change
feed with their new paths. The answers stay: the top of a library 400 (`path`), a path that is not valid or lies below the album itself 400 (`newPath`), an album
or a folder of that name there 409 (`newPath`; another album of that path in another case too – on a storage that tells the case apart it is another folder,
and two albums of one path would stop every scan), the storage refusing 500 with its words (`newPath`), a Viewer 403, an album that is not there 404. Also 409
(`newPath`): the library still knows albums or photos below the new path (a folder moved or deleted outside MatPhoto and not scanned since: their records and
the moved ones would share paths), or the storage spells the album's own folder otherwise than its record (`fest` for `Fest` on an SMB share: the move would
take the other album). A folder of the new path above the album that is there is taken as the storage spells it (`Urlaube` for `urlaube/x`: SMB and Windows
ignore the case, and the records must say what a scan lists). `albums` (create) answers 409 (`path`) for a folder that is there under another spelling, and
`albums/trash` refuses (500, `path`) an album whose folder the storage spells otherwise – it would trash the other album. A part of a path may be of any
length a dated title makes (121 characters and more: the web makes them, the list shows them) up to 255 bytes in UTF-8, what every file system takes – or
of up to 120 characters of any letters, as always; a longer part (more than 255 characters, which no file system takes, or more than 120 characters and 255
bytes) is 400 on its field (`path`, `newPath`, `albumPath`), never handed to the storage. **Nothing goes into a folder a scan skips** – hidden ones, the
NAS's own, the trash, and those the library's storage excludes (`Storage.ExcludeFolders`, e.g. `Backup`): the album or the photos would be gone after the next
scan, so `albums/rename` (`newPath`), `albums` (`path`), `media/move` and the upload (`albumPath`) answer 400 for such a path. A rename, a create, a trash,
`media/move`, `trash/restore` and the upload are finished once they began, also when the app stops waiting (the records follow the files; when the database
cannot save them, a moved album's folder goes back and the answer is 500), and no scan that listed the library meanwhile drops their records
(`LibraryChanges`). `media/trash`, `media/move` and `trash/restore` of many photos hold the library for one photo at a time: an upload or another change
meanwhile waits for one photo, not for the whole batch (an upload would run into the app's timeout); a scan holds it while it compares its listing with the
records (seconds) and then for a part of its new records at a time (500), never for all of them (a first scan of a large NAS writes hundreds of thousands). A `media/move` whose album is trashed while it runs, or
one of whose photos is, says so (500, "Das wurde inzwischen geändert.") for those photos; an album moved meanwhile is followed. A folder the album left that holds nothing now and is no album (an emptied year folder) is removed, upwards – only where the protocol
removes a folder alone and refuses one that is not empty (local folder, SFTP, FTP, SMB; never WebDAV, whose DELETE takes everything inside); nothing that holds
anything is ever touched, nor the folder where another storage begins (a source of imports inside the library – also one that names the NAS by another name
or address, or a local folder linked into the library, or one that may begin in the home of an SFTP/FTP account); the folders made for a move the storage refused go again. `albums` (create) answers 409 also when a
rename or a scan put an album at that path while it waited for the library (the album there is another one).

**`GET libraries/{lib}/media?album=<path>&cursor=&limit=`** (since 26.12.2026) → `{ "items": [Media …], "next": "…" | null, "revision": 4711, "album":
"2024/2024.07.14 Sommer am See", "total": 214 }`: only the photos that lie directly in that album (never those of the albums in it), newest first – by the date
they are sorted by, then by their id –, a page at a time as `media` (`limit` as there; `cursor` is the `next` of the page before, for the same album: a photo that comes
or goes meanwhile moves no page). `album` is the path as the albums of this API write it (percent-encoded; `album=` alone: the photos at the top of the library) and
comes back as the library has it, `total` counts all photos of the album. Rejected photos and videos are in it as in `media`; a Viewer may read it. **404**: no such
album. Without `album` the answer is the one of before, without `album` and `total`; an older MatPhoto ignores the parameter and answers the whole library – an app
that finds no `album` in the answer has to look through that itself.

**`POST libraries/{lib}/albums/merge`** `{ "from": "2025/Oma", "into": "2025/2025.05.03 Oma 80" }` (since 23.12.2026; an older MatPhoto: 404) →
`{ "path": "2025/2025.05.03 Oma 80", "photoCount": 214, "moved": 12, "removed": true }`: every photo of `from` – the rejected ones too, a Live Photo with its
video – goes into `into` as `media/move` moves it (a name taken gets ` (2)`), the albums inside it go along (one of a name that is there already is merged with
that one), then the empty album goes; `removed` false: something MatPhoto does not know lies in its folder, the album stays. Both are albums of one library.
**404**: one of them is not there; **403**: a Viewer; **400** `from`: the top; **400** `into`: the same album, one inside it, or the top; **500**: photos that could
not move stay in `from`, the message names them, a second call goes on. It is finished once it began, also when the app stops waiting: with many photos, look at the albums again instead of trusting a timeout.

**`media/move`** answers every photo with **`from`** (since 23.12.2026): the path of the album it came from, `""` for the top of the library. The undo of a move is
a move of the photos of one `from` back into it (`albumPath` = `from`, also `""`); a name that got ` (2)` keeps it.

## Trash and collections

What MatPhoto moves into `.matphoto-trash/` (the web, the API, a trashed album) is recorded, so `trash` lists it and `trash/restore` puts it back with its id,
favourites, lists and marks – into its album where that is now (an album renamed or moved meanwhile: `originalPath` follows it; not that of a photo of an
earlier album trashed at the same path, nor of an album trashed on its own in that earlier album – also when an older album was moved to that path and on –, which go back where they were and bring back those albums). A trashed album lists its
photos only; a photo restored brings back the album trashed and the albums between it and the photo, with their records (the change feed shows them again), and
once the album is back the albums in it without photos with their folders – only the albums that trash took, never one trashed before or after it or the
old record of a folder the NAS renamed meanwhile. `media/trash`, `media/move` and `trash/restore` look for the files where their records are when they begin
(an album moved while they waited for the library: the photo goes from, or comes back into, the place the move put it; `albums/rename` and `albums/trash` of an album whose parent album moved meanwhile move or trash it from where it is now – a rename in the folder it lay in
renames it where it is now, a move into an album that moved meanwhile follows that album – also a move into another folder of the album the app's album lies
in when that album moved while the request looked: `Urlaube/Tag 3` renamed to `Urlaube/Tag 4/Tag 3` goes into `Reisen/Urlaube/Tag 4` when Urlaube went
into Reisen, also while the request looks the folder up one level after the other (no 500; a folder gone meanwhile that no album took along answers 409) and
with a folder named in another case than the storage spells it, `urlaube/Tag 4/Tag 3` –, and one into an album trashed meanwhile answers 409 (`newPath`); a folder a move or a trash took away is never made again at its old place). **`trash/empty` deletes the files for good** – the one place MatPhoto deletes, only what it moved there itself and only when an Editor
asks for it (files trashed before this version are not recorded and stay). Once begun it goes on to its end, also when the app leaves; what the devices had
backed up of these photos is gone on purpose and never asked for again (`backup/known`: `there`).

## Uploads: duplicates and sidecars

Every Media carries **`contentHash`**: the SHA-256 of the file as MatPhoto's indexer makes it (`Media.ContentHash`, 64 lowercase hex digits; a video up to
64 MB of the whole file, a larger one of its 8-byte size, the first 4 MB and the last 4 MB; empty when unknown). ThixPhoto's import makes the same hash.

`POST libraries/{lib}/media` (multipart: `albumPath`, `modified`, `file`, optional `duplicates` and `sidecar`; text fields anywhere, `sidecar` after `file`;
`AppApiEndpoints.UploadAsync`, `AppLibrary.ImportAsync`):

- **Duplicates.** After the file is indexed, a photo of the same library with the same `ContentHash` and `Size` (not in the trash, not the video of a Live
  Photo) is looked for while the library is held (two uploads of one file make one photo). Found, nothing is written (no folder, no `IMG (2).jpg`, no sidecar):
  the answer is that photo, **200** with the usual Media, and the header **`X-MatPhoto-Duplicate: true`**. The text field **`duplicates`** = `skip` (the
  default, also for any other value) or `keep`: `keep` writes the file as before (the person chose to import the duplicate).
- **Sidecar.** The file part **`sidecar`** (sent after `file`; its file name does not matter – `IMG_1.JPG.xmp` or Adobe's `IMG_1.xmp`) is the XMP sidecar of
  the file: at most 2 MB (`AppLibrary.MaxSidecarBytes`) and XML the safe reader takes (`XmpSidecar.Read`: no DTD), else **400** with field `sidecar`. It
  is written beside the new file under MatPhoto's name (`<file name>.xmp`, `XmpSidecar.SidecarOf`) and its marks and development go into the record as a
  scan reads them (`MarkService.ApplySidecar`, with the size and time of the sidecar): the answer carries them and the next scan finds the sidecar read. A
  duplicate without `keep` ignores it. An older MatPhoto skips a second file part, so a client may always send it.

A collection of ThixPhoto is a MatPhoto list that belongs to the library (`Collection.StorageId`, its id is the GUID of the device, `Collection.Uid`): it shows
under Lists in the web too; a smart one (`smartFilter`) shows every photo of its library that matches. A list made in the web belongs to no library: the apps
get it with its photos of the library asked (and an empty one in every library), and change it like their own.

## A photo in an editor: `developed` and `edited` (built 2026-12-26)

An app that opens a photo in an image editor on the computer (MatPhoto Desktop with MatPixel) gets the picture and brings the finished copy back. The original never
changes. Additions to version 1; an older MatPhoto answers **404** without `message` to both.

- **`GET libraries/{lib}/media/{id}/developed`** → the photo in full size as it is shown. A JPEG, PNG or WebP without a development is the file itself, byte for byte
  (`image/jpeg`, `image/png`, `image/webp`; it may be turned by its EXIF orientation); every other one – a photo with a development, HEIC, TIFF, a RAW … – a JPEG of
  quality 95, upright, sRGB, made for this request (seconds for a large photo; one at a time on the server, kept nowhere). A RAW gives the JPEG of its camera only when that has
  at least 90 % of the long edge of the sensor, else its sensor data developed. `ETag` is `"<pictureVersion>"`, `Cache-Control: private, no-cache`: with
  `If-None-Match` an unchanged picture is **304**, before anything is made. A Viewer may. **404** for a video; **422** when the photo cannot be drawn; **500** when the
  storage does not answer.
- **`POST libraries/{lib}/media/{id}/edited?copy=<id>`** with the picture as the raw body (`Content-Type: image/jpeg` or `image/png`; the bytes decide, not the
  header) → **200** with the Media of the copy.
  - Without `copy` a new photo in the album the original lies in now, named `<name without ending> (bearbeitet).jpg` or `.png` (a name that is taken gets ` (2)`). It has the
    date, the camera and the position of the original in its EXIF (written into the file without encoding the picture again; orientation 1, no thumbnail) and its title,
    caption, keywords, creator and copyright in a sidecar of its own; no development, no stars, flag, colour, heart or faces.
  - `copy` is the id of the copy an earlier call for this photo answered: its file is replaced where it is now (renamed or moved meanwhile), the id, the album and the marks
    stay; a PNG after a JPEG changes the ending. A copy that is gone (deleted, in the trash), that somebody else changed since, or an id that is no copy of this photo:
    nothing is touched, a new copy is made – so an app keeps the id of every answer for the next save.
  - **403** a Viewer or a read-only library; **404** for a video or a photo that is gone; **400** `file` no whole JPEG or PNG; **413** `file` more than an upload may have; **507**
    `space`; **408** the body broke off. It is finished once the body is there, also when the app stops waiting.

Both come through the change feed as any new or changed photo. The web has the same with **MatPixel** in the browser: see [below](#in-the-web).

## Videos (decided 2026-12-05)

What is set on a video – the range (`thixphoto:TrimStart`, `TrimEnd`), the cover picture (`PosterTime`), the sound removed (`Mute`), the turn and the mirror
(`Rotation`, `FlipHorizontal`) – lives in its sidecar as ThixPhoto's `docs/FORMAT.md` ("Videos") says: seconds with a point and at most three decimals, read by
one strict reader in both apps (`XmpSidecar.ParseSeconds`: the text trimmed matches `^[0-9]{1,5}(\.[0-9]{1,9})?$` – leading zeros count as digits –,
rounded half away from zero to the millisecond; anything else – a sign, an exponent, a comma, NaN, more digits – and more than a day is absent, never an
error), in attribute or element form from any description; a change of marks or of the development leaves the four as they are, byte for byte, and only a
video edit writes them (`XmpSidecar.ReaderVersion` 4 read every sidecar once more). A video reads Adobe's `IMG_0001.xmp` only when no photo of its name lies
beside it (a Live Photo: it belongs to the photo). The reading rules are ThixPhoto's (`VideoEdit.Range`, `PosterMs`, the same table in both apps' tests).

The contract is ThixPhoto's `docs/MATPHOTO-API.md` ("Videos"); MatPhoto implements:

- **Media**: `durationMs` (null for a photo) and `video` – `{ durationMs, width, height, frameRate, videoCodec, audioCodec, trimStartMs, trimEndMs, posterTimeMs,
  mute, rotation, flipHorizontal, play }`, `width`/`height` upright (the shape of the pixels and the file's own turn applied), before the turn a person set;
  `play` is `direct`, `browser`, `ready`, `pending`, `failed` or `none`. A video has no `develop` (its turn and mirror are in `video`). `version` changes with an
  edit (the change-feed trigger counts `VideoEdit` and `DurationMs`), `pictureVersion` only when the tile changes (the turn, the mirror, the cover picture: the
  key `VideoEdit.KeyOf`; not the sound, not a trim that leaves the poster).
- **`PUT …/media/{id}/video`** `{ trimStartMs?, trimEndMs?, posterTimeMs?, mute?, rotation?, flipHorizontal? }`: a field left out keeps its value, `null` clears
  `trimEndMs` (to the end) and `posterTimeMs` (automatic) and is 400 for any other field; 400 with the field for a time below 0 or above a day, an end less than
  0.1 s after the start (checked on the merged edit), a turn outside 0–3, a wrong type, a name twice, and a photo (`field: "video"`); a Viewer 403, a video of a
  Live Photo or of somebody else 404. Answers the media. **`PUT …/develop`** of a video: 400 `{ message: "Videos werden über …/video bearbeitet.", field: "develop" }`.
- **`GET|HEAD …/media/{id}/play`**: the original (`X-MatPhoto-Play: original`) or its rendition (`rendition`) with ranges; 202 `{ state: "pending", phase,
  progress, queue }` with `Retry-After` while it is made (a GET asks for it, a HEAD does not); `?r=1` asks for the rendition of a video whose `play` is
  `browser` (HEVC …) and that the device could not play – any other video answers as without it; 503 while it waits after a failure of its storage; 422
  `{ message, field: "play" }`; 404 for a photo.
- **`GET|HEAD …/media/{id}/render`**: the frame-exact MP4 of the edit as it is now (`… (bearbeitet).mp4`, attachment; without an edit the whole video as an MP4),
  202 while it is made (`Retry-After`), 503 while it waits after a timeout or a storage failure, 422 `{ message, field: "render" }` when ffmpeg failed (tried
  again 5, 15, 60 minutes later) or the server cannot make one (no ffmpeg or no H.264 encoder), 404 for a photo and for a sound alone whose sound is removed
  (it would hold nothing). Viewers may play and render; only Editors edit. The answer of `PUT …/video` waits at most 5 s for the new cover picture.

The server makes the tile of an edited video (its cover picture, turned and mirrored, from the rendition when it has one), the render (from the original, keyed
by `video-render-1|content|size|time|start|end|mute|rotation|flip|EncoderRevision`) and the pictures of its timeline (`/media/{id}/strip`, the web's seek bar).
A link of a trimmed or muted video plays its render and never gives its original, its timeline pictures or the picture of the whole video (the visitor gets
nothing that was cut or silenced: its preview is the edited cover picture whatever version the address asks for, 503 while it is made; its ZIP has the render
as "… (bearbeitet).mp4" once it is made, else leaves the video out; without ffmpeg it does not play). With the length of a video unknown (a WebM without one)
an end set counts as a trim.

## MatPhoto for iOS: favourites, people, the import, Explore (decided 2026-12-07)

MatPhoto for iOS (repository MatPhotoMobile) shows and sets the hearts, shows and names the people the server found, runs the smart import of a folder of a storage and
shows Explore. Every rule is the web's: the endpoints call the business layer of the pages (`LibraryService`, `PeopleService`, `ImportService`), so an
account may do through the app exactly what it may do in the web. Ids are strings, dates ISO 8601 (`takenDate`, `startDate`, `endDate` local without a zone
as in a Media; `createDate`, `finishedDate` UTC with the zone), errors `{ message, field }` in German. Tests: `AppApiTests` (the last four).

### Favourites

- **Every Media** (pages, `changes`, one photo, the answers of `marks`, `develop`, `video`, `media/move`, `trash/restore`, the upload and `favorite`) carries
  **`favorite`**: whether the account of the token gave the photo its heart. It is no part of `version` (the version is the same for every account) nor of
  `pictureVersion`. An older MatPhoto sends none.
- **`PUT libraries/{lib}/media/{id}/favorite`** `{ "favorite": true }` → the Media. Personal: a Viewer may (the web's `LibraryService.SetFavoriteAsync`).
  **404** for a photo the library has not or the account does not see; **400** `{ message, field: "favorite" }` for a body that is no object, has no
  `favorite`, names it twice (in any case) or whose value is no `true`/`false` (also a body that is no JSON).
- **The change feed**: a heart set or taken away – in the app or in the web – gives the photo the next revision (the trigger `FavoriteRevision` on
  `MediaFavorite`), so `changes?since=` brings the photo with its new `favorite`. Every account that sees the photo gets it in its feed, with its own heart.

### People

The people are found and grouped on the server (`Services/Faces`) and are the same for the whole installation; a person exists for an account only on the
photos it may see, and whoever sees a face of a person may name it, hide it, join it and name its faces – a Viewer too (a name changes no file the account
could not change), as in the web.

- **`GET people`** → `[{ "id": "12", "name": "Lena" | null, "photoCount": 34, "coverFaceId": "881" | null, "hidden": false }]` – as the page People lists them:
  named first, then the most photos (the people without a name too); `photoCount` counts the photos the account sees, `coverFaceId` is a face it may see.
  **`?hidden=true`** answers every person, the hidden ones included (each says `hidden`); without it the hidden ones are left out. `[]` while the recognition
  is switched off (Administration → System → People; the web page also hides them when the models are missing – the API asks the switch alone) or nothing was
  found.
- **`GET people/{id}`** → that object; **404** when the account sees no face of the person (also an unknown or a joined one). The person of a name stays
  readable while the recognition is off, as the web's page of a person.
- **`GET people/{id}/media`** → `[{ "library": "1", "id": "47" }]` – the photos of the person the account sees, newest first (`library` = the id of the library
  of the API, the storage); 404 as above.
- **`GET faces/{faceId}/picture`** → the JPEG of the web (`FaceCrops`: square, 192 px, cut from the preview; `Cache-Control: private, max-age=31536000,
  immutable`); **404** when the face is on a photo the account may not see, or the preview is not made yet.
- **`PUT people/{id}`** `{ "name": "Lena", "hidden": false }` – both optional: a name left out or `null` stays, an empty one takes the name away (the person
  asks "who is this?" again), `hidden` left out stays. A name another person has (in any case) **joins** the two, as the web does: the answer is the person
  that remains (the other one, with this one's faces; this id answers 404 from then on). **404**: the account sees no face of the person. **403**
  `{ field: "name" }`: the name is that of a person the account sees no face of (it would join them; nothing is changed, `hidden` neither). **400**
  `{ field: "name" }`: a name longer than 200 characters (spaces at the ends and doubled ones do not count; the web cuts it, the app is told), or no text;
  `{ field: "hidden" }`: no `true`/`false`.
- **`GET libraries/{lib}/media/{id}/people`** → `[{ "faceId": "881", "personId": "12" | null, "name": "Lena" | null, "x": 0.2, "y": 0.3, "width": 0.1,
  "height": 0.12 }]` – the faces on the photo as the info of the web's viewer shows them, left to right: each person once (not the hidden ones), and the six
  largest faces of nobody (`personId` null: "who is this?"); a person without a name has `personId` and `name` null. The box is relative to the photo upright
  and undeveloped, 0 … 1 from the top left (five decimals). 404 for a photo the library has not.
- **`PUT faces/{faceId}/person`** `{ "name": "Lena" }` → the list of the face's photo (as `…/people`): the face goes to the person of that name – a name nobody
  has makes a person –, confirmed, and is never put back by the grouping (`PeopleService.AssignAsync`, the viewer's "who is this?"). **400**
  `{ field: "name" }` for an empty name, one longer than 200 characters or a body that is not readable; **404** when the account may not see the face.
- **`POST faces/{faceId}/ignore`** → `{ "ok": true }`: "nobody to name" – the face leaves its person and is not shown any more (a person left without faces is
  gone); 404 as above.

### The smart import

The import of a folder of a storage (the inbox a phone syncs to, a card), as the pages Import, Review and History do it; the analysis and the run are the
`ImportWorker`'s (the API wakes it). An import exists only for the account that started it (404 for any other).

- **`GET import/sources`** → `{ "sources": [{ "id": "3", "name": "NAS Eingang", "canMove": true }], "targets": [{ "id": "1", "name": "Familie" }] }` –
  `sources`: every storage the account may read (libraries too: a folder of a library imported into it sorts it in place), `canMove`: it is Editor there and
  the storage is not read-only; `targets`: the libraries it may import into (Editor, not read-only). **403** `{ message: "Du darfst nicht importieren: Es gibt
  keine Bibliothek, die du ändern darfst.", field: null }` when there is none (the web shows no import page then).
- **`GET import/sources/{storage}/folders?path=`** → `[{ "name": "2026", "path": "Eingang/2026" }]` – the folders in `path` (empty: the top), by name, without
  those a scan skips (the web's folder picker). **404** for a storage the account may not read, **400** `{ field: "path" }` for a path outside the storage
  (`..`), **500** `{ message: <the storage's words>, field: "path" }` when the storage fails (also a folder that is not there).
- **`POST import`** `{ "storage": "3", "path": "Eingang", "move": true }` → `{ "token": "<32 hex digits>", "reopened": false }`
  (`ImportService.StartFromStorageAsync`; the analysis starts at once). `move` left out = copy; into the library it comes from, the files are always moved.
  A folder of an import folder that an import of the account is not done with (collecting, analysing, in review) answers that import with
  **`reopened: true`** – never a second import of the same files. **403** as `sources`; **400** with `field`: `storage` (no storage the account may read, or
  no id), `move` (it may read the storage but not move out of it: copy instead), `path` (outside the storage); a body of the wrong kind names the field too
  (`{ "storage": 3 }`: `storage`).
- **`GET import/{token}`** → the import as the review page shows it:
  `{ "token", "state": "collecting|analyzing|review|importing|done|failed|cancelled", "source": { "kind": "storage|upload", "storage": "3" | null, "name",
  "path" | null, "move" }, "total", "done", "imported", "skipped", "failed", "message" | null, "target": { "library": "1" | null, "folder", "yearFolders" }, "groups": [{ "id",
  "position", "name", "startDate", "endDate", "place", "reason": "time|place|folder|screenshots|nodate|trip|day|month", "reasonText" (the German words of the page),
  "include", "existingAlbum": { "id", "library", "path" } | null, "itemCount", "items": [{ "id", "fileName", "kind": "photo|video", "takenDate", "city",
  "duplicate", "state": "pending|ready|imported|skipped|failed", "error" }] }], "albumChoices": [{ "id", "library", "path", "name", "startDate" }],
  "duplicates": [Item], "unreadable": [Item], "inPlace" }`. `place` (the town most files of the album were taken in, else the country) and `city` are words
  to show, in German ("München", "Deutschland"; since 16.12.2026 – MatPhoto stores the names of GeoNames, "Munich"). The duplicates (in the library already, or twice in this import) are never in a group: they are
  in **`duplicates`** (`duplicate` true), the files that could not be read in **`unreadable`**; `skipped` counts the duplicates. `albumChoices` (the albums of
  the libraries the account may change near the dates of the import) only while the state is `review`. An import of the web's upload has `source.kind`
  `upload`, `storage` and `path` null and the name "Dieses Gerät". `inPlace`: a library sorted in place (the files are moved within it, the albums go to its
  top). The app polls while the state is `analyzing` or `importing` (`done` counts the files read or imported).
  Since 15.12.2026 (an older MatPhoto sends none of them): **`inbox`** (the files lie in an import folder), **`canSkip`** (a file not imported stays where
  it is; false only for an upload into the data volume – there a file not imported is gone: offer no per-file skip and call the group action "Nicht
  importieren"), **`waiting`** (the files of a done import that still wait in the import folder: skipped, switched off, not readable) and per Item
  **`hasThumb`**; an Item's `fate` may be **`skip`**.
  Since 23.12.2026 (docs/DEVICE-BACKUP.md, "Which albums"): the reasons **`trip`**, **`day`** and **`month`** (the backup of a device and imports over more than
  60 days) – an app shows `reasonText` and treats a `reason` it does not know as `time`; **`target.yearFolders`** (new albums go into
  `<folder>/<year>/<name>`; suggested when the library has them there already or more than 12 albums are new; false from an older MatPhoto); an
  `existingAlbum` is suggested in every import, not only in place;
  `done`/`total` while `analyzing` count files, for "3.200 von 7.900 · noch 12 Minuten" (the app measures the time itself).
  **A Live Photo is one Item** with **`live`** true: its photo. The video is in no list (`items`, `duplicates`, `unreadable`, `cleanup`, `failures`) and not
  in `itemCount`; every fate, move and merge takes both. The id of the video, which an app may still have, is accepted: `move` moves both, `decide` lets the
  photo decide (a fate sent for the video alone changes nothing). While it works (`analyzing`,
  `importing`) `total` and `done` count files; the numbers of a result – `total`, `imported`, `skipped`, `failed`, `rejected`, `discarded`, `waiting`, here and in
  `import/history` – count photos like the review: a Live Photo is one (imports done before 23.12.2026 keep their number of files).
  **`version`** (a text to compare, nothing more): another one after every change of the review. Sent back with `decide`, `move` or `merge` (`"version": "…"`),
  a review somebody changed meanwhile – the other phone, the browser – is refused with **409** `{ "message": "Der Import wurde inzwischen geändert.", "field":
  "version" }`, nothing saved: `GET` it again and show it. Left out (or null) nothing is checked, as before. `field` null of a 409 stays "it is not in review".
  **`albumChoices`** also has the ten albums the account used last (moved into, imported into) whatever their dates, each with **`recent`** true/false.
  A done import has **`albums`** `[{ "library", "path", "name", "count", "cover" }]` – each album made or filled, `count` its photos and videos of this import (a
  Live Photo once), `cover` the id of an Item to show (`import/{token}/items/{cover}/thumb`) – and **`failures`**, the Items it could not import with their
  `error` (they stay where they are; in an import folder they wait again). The album itself is there after the scan that follows the import (it reads the new files first, then lists the library): listen to
  `changes`. An album folder that cannot be made fails the files of that album only. All these are empty lists, not null, before.
- **`GET import/{token}/items/{id}/thumb`** → the JPEG thumbnail the review page shows (`Cache-Control: private, max-age=3600`); 404 when there is none (yet).
- **`GET import/{token}/items/{id}/preview`** → the JPEG preview (the viewer of the review shows it large; as the web's `/import/{token}/preview/{item}`);
  404 when there is none (a file not readable) or for another account's import.
- **`POST import/{token}/decide`** `{ "target": { "library": "1", "folder": "" }, "groups": [{ "id": "5", "name": "2026.12.24 Weihnachten", "include": true,
  "existingAlbum": null | "77" }], "start": true }` → the import (as `GET`). What is left out stays as it is: `target` or one of its parts, a group (it is
  decided as it is), a group's `name` or `include`; `existingAlbum` null or left out is a new folder. Since 23.12.2026 an `existingAlbum` may also be
  `{ "library": "1", "path": "2024/2024.07.14 Gardasee" }` or the object of the answer (`{ "id", … }`): any album of a library the account may change, not
  only the `albumChoices`. Without `start` (or `false`) the decisions are saved
  ("Für später speichern"; `target.yearFolders` true/false since 23.12.2026, left out it stays as it is), with `start: true` the import runs. **404** for an import of another account; **409** when it waits for no decision (it is not in
  `review`: analysed, importing, done, cancelled). **400** with the first refusal of the review page and its `field`:
  - `target.library` – no library the account may change while a group needs one (`Bitte einen Speicher wählen, den du ändern darfst.`), or no id;
  - `target.folder` – a folder outside the storage;
  - **`group:<id>`** (the id of the group, e.g. `group:5`) – a group switched on without a name (`Bitte das Album benennen.`), or an `existingAlbum` that
    cannot take photos (no album of a library the account may change, the top of a storage, no id: `Dieses Album kann keine Fotos aufnehmen.`);
  - `groups` – `start` with nothing to import or discard (`Wähle mindestens ein Album oder Foto zum Importieren.`; an import without any group – every file
    a duplicate or unreadable – starts and cleans up, and so does an import of an import folder, `inbox` true: what it does not import waits there, left to
    the person), or a group without a valid id.
  **A refused request saves nothing** (since 15.12.2026; before, the names, include and the target were saved). Every decision keeps the review alive (the
  housekeeping cancels a review a week after its last change, never one of an import folder). To move files or merge albums after unsaved edits, send them first (`start: false`). A
  decision holds the import while it saves (as `move` and `merge` do): a `cancel`, `move` or `merge` meanwhile waits for it, and whichever came first wins –
  a decision after a cancel is 409, a cancel after a start 409, a decision after a merge is saved on the groups the merge left.
- **`POST import/{token}/move`** `{ "items": ["12", "13"], "group": "5" }` → the import (as `GET`): the files go into group 5. With **`"group": null`** (or
  left out) and **`"name": "Oma 80"`** (optional) they become a new group, placed right after the group of the first file and named `name`, else as the
  analysis names them (the date of the first and the town most were taken in). A file keeps its own `fate` and `rule`; one without follows its new group.
  Every group touched gets `startDate`, `endDate`, `place` and `reason` (`time`/`place`) anew and keeps its name; a group left empty is gone; the positions
  are 1..n again – all in one save. **400** `items` (none, not a list, or a file that is no file of a group of this import: duplicates and unreadable files
  cannot be moved), `group` (no group of this import), `name` (no text); **409** `Api.Error.ImportNotReview` when it is not in `review`; **404** for another
  account's import.
- **`POST import/{token}/merge`** `{ "group": "7", "into": "5" }` → the import: every file of group 7 goes into group 5 (as `move`), group 7 is gone; group 5
  keeps its name, album and `include`. **400** `group` (no group of this import, or the same as `into`), `into` (no group of this import); 409 and 404 as `move`.
- **`POST import/{token}/cancel`** → `{ "ok": true }`; the import is `cancelled` (an upload's files go) – also during the analysis, which then stops and
  never puts it into review. **409** while it runs or when it is done, 404 for another account's.
- **`GET import/history`** → `[{ "token", "source", "state", "total", "imported", "skipped", "failed", "createDate", "finishedDate" | null, "automatic",
  "path" | null, "library" | null }]`, newest first (at most 1000, as the page) – `source` is the name of the storage, or "Dieses Gerät" for an upload of the
  web; `automatic`: started by the automatic sorting of a device (an older MatPhoto sends none). Since 16.12.2026 also `path`: the folder imported, relative
  to its storage (`"Imports/Backup Anna iPhone"`, `""` for its top; an upload of the web into an import folder: its folder there; null for an upload into
  the data volume), and `library`: the id of the library the files go into (null while none is chosen) – MatPhoto Desktop names a row by the folder and
  lists only the rows of its library (an older MatPhoto sends neither).
- **`GET import/waiting`** → `[{ "library": "1", "libraryName": "Familie", "path": "Imports/Backup Anna iPhone", "name": "Backup Anna iPhone", "kind":
  "web|device|other", "device": "7" | null, "deviceName": "iPhone" | null, "count": 128, "bytes": 51234567, "owned": true }]` – what waits for the account in
  the import folders of the libraries it may import into (Editor), the top of the page Import ("Wartet auf dich"): its web uploads (`web`), the backups of its
  devices (`device`; a device removed and its folder kept: `device` with `device` null) and – for an administrator – the folders nobody owns (`other`, `owned`
  false). `count`/`bytes`: the photos and videos no import that has not ended holds; by library and name. Since 15.12.2026 each row also has
  **`review`** (the token of the account's import that is not done with the folder – collecting, analysing, in review –, else null: the apps offer "Weiter
  prüfen") and **`held`** (the files an import holds); a folder whose files are all held by such a review is listed too, with `count` 0 (an older app that
  filters `count > 0` leaves it out). A web upload left unfinished (its page closed while it sent: `collecting`) is analysed by MatPhoto itself 30 minutes
  after its last file, so its review never waits on an upload that never ends. Since 23.12.2026 a device's row also has **`periods`**
  `[{ "year": 2026, "count": 4200, "review": "<token>" | null, "held": 0 }]` – the years of what waits, the newest first, each sorted for itself with
  `backup/sort { "year" }` (`review`: the open import of that year alone) – and **`autoSort`** true/false; both null for the other folders, and an older
  MatPhoto sends neither. `count` and `held` of a device's row, too, count a Live Photo once (`counts.waiting` of the Device counts files). A device's folder is
  counted from its records, the others by a look at the storage (a storage known to be unreachable is left out). **Starting one** is `POST import`
  `{ "storage": "<library>", "path": "<path>" }` (always moved, whatever `move` says; a device may use `backup/sort`): a path in the import folder of a library
  is refused on `path` when it is the import folder itself (`Der Importordner selbst ist keine Quelle …`) or a folder of somebody else (`… gehört jemand
  anderem.`), on `move` for a Viewer; its files are grouped by time and place (its folders name no album) and moved within the library.

### Explore

- **`GET explore`** → `{ "places": [Card], "countries": [Card], "types": [Card], "cameras": [Card], "years": [Card], "people": [Person] }` – what the web page
  Explore shows the account (`LibraryService.ExploreAsync`: the 48 towns and countries, the 24 cameras with the most photos, the types that have photos in the
  order of the page, every year newest first), and the 12 people with the most photos (named first; `[]` while the recognition is switched off). **Card** =
  `{ "scope": "place:DE/Munich", "title": "München", "subtitle": "Deutschland" | null, "count": 31, "icon": "map-pin", "cover": { "library": "1", "id": "47" }
  | null }` – `scope` is the text of `explore/media` (`place:DE`, `place:DE/Hamburg`, `camera:<model>`, `year:2023`, a type: `videos`, `screenshots`,
  `selfies`, `panoramas`, `live`, `animated`, `raw`, `nodate`, `noplace`), `title`/`subtitle` the German words of the page (a camera's subtitle is its make; a place by the German name GeoNames knows –
  the scope keeps the stored one, `place:DE/Munich`, since 16.12.2026),
  `icon` the name of the web's icon, `cover` the photo on the web's card (the one of the card read last, the highest id) – null while it has no thumbnail yet.
  **`?all=true`** (since 8.12.2026): every town, country and camera (up to 2,000 each, `LibraryService.ExploreAllLimit`), the same order – the page "all
  places" of the iOS app; types, years and people as without it. An older MatPhoto ignores the parameter and answers the cards with the most photos.
- **`GET explore/media?scope=<scope>`** → `[{ "library": "1", "id": "47" }]`, newest first – the photos of the scope as the view page of Explore shows them
  (`MediaScope.Parse`, `LibraryService.QueryAsync`), in one array (ids only): the scopes of the cards, **`favorites`** (the account's hearts) and
  `person:<id>`. **400** `{ field: "scope" }` for a scope that cannot be read (`year:abc`) or is none of these (`album:…`, `list:…`, `search:…`, `all`, none);
  **404** for `person:<id>` of a person the account sees no photo of. A place or camera nobody has answers `[]`.

## MatPhoto for iOS: the backup of a device (built 2026-12-07)

The concept is `docs/DEVICE-BACKUP.md`. Every library that is not read-only has an **import folder** (`Storage.ImportPath`, `Imports` by default; Administration
→ Storages → a library → tab Import): MatPhoto never scans it (nothing of it in the timeline, Explore, the search, the duplicates; no album, move, upload or
import target may lie in it: 400 on the field, as for a folder a scan skips). Below it MatPhoto makes one folder per source and keeps whose it is
(`ImportFolder`): `Imports/2026.12.07 Anna Web` (the web uploads of a person on a day) and `Imports/Backup Anna iPhone` (a device). A phone backs up into its
folder; sorting it is the smart import above (`import/{token}`), moving the files within the storage. Code: `AppLibrary.Backup.cs`, `BackupService.cs`,
`ImportFolders.cs`; tests: `AppApiTests` (the last three, and `AppApiTests.Backup.cs`: no photo lost), `LibraryDbTests` (the import folder).

**Every `backup/*` call names the device by the header `X-Mat-Device: <deviceId>`** (the id the app made once and keeps in its keychain: 1 to 100 visible
ASCII characters, no spaces). Without it, or with another text: **400** `{ message, field: "device" }`. The device is made at its first call of any
`backup/*` (named and with the app of its connection – `deviceName`/`client` of the sign-in –, no library); the same id keeps the same device, also after a
new sign-in (it takes the connection it calls with). A device is the person's: the same id of another person is another device, and nobody sees another
person's device or files (404 / 400 `items`). Ids are strings (an id of a request may also be a number), times ISO 8601 UTC with the zone. Errors
`{ message, field }` in German.

- **Device** = `{ "id": "7", "name": "iPhone", "app": "matmobile", "library": "1" | null, "folder": "Imports/Backup Anna iPhone" | null, "counts": {
  "backedUp": 130, "waiting": 8, "imported": 100 }, "lastBackup": "2026-12-07T10:15:00+00:00" | null, "autoSort": true, "selection": { … } | null,
  "current": true }` – `folder` is its folder in its library (made when the library is set; renaming the device keeps it), `counts.backedUp` = the files the
  server has of it (waiting + imported + there already) in the libraries the person may change – it goes down when files are gone or a library was removed:
  the app then asks `known` again –, `lastBackup` its last `files`; besides the concept `app`, `selection` (as the device sent it) and
  `current` (the device of the header).
- **`GET backup/device`** → the Device (made at the first call).
- **`PUT backup/device`** and **`PATCH backup/device`** `{ "name"?, "app"?, "library"?, "selection"?, "autoSort"? }` → the Device. Both alike: a part left out
  keeps what the device has (so PUT, too, never clears what it does not send). `name` 1–120 characters, `app` 1–40 (control characters taken out, trimmed),
  `library` the id of a library (a string or a number; `null`: none), `selection` an object or `null` – `albums` null (all photos) or a list (of strings or
  objects, at most 1000), `videos`, `screenshots`, `wifiOnly` true/false, `since` null or a date (`2024-01-01` or a moment), `notBackedUp` null or what the device never backs up
  (docs/INBOX-RULES.md, step 2: `albums` – names of albums of Photos, at most 1000 –, `photos` – ids of single photos of Photos, at most 5000, each up
  to 200 characters –, `photoCount`, `hidden` true/false; a field of the wrong kind: 400 `selection.notBackedUp`), other names kept as sent, at most
  400,000 characters (16,000 before 10.12.2026: an older MatPhoto answers 400 `selection` to a long list) –, `autoSort` true/false (a new device
  has it **on** since 23.12.2026, one there before keeps what it had: an app that asks its person sends their choice; switched on, MatPhoto starts with what
  waits already within a minute). **400** with the field for a value of the wrong kind (`name`, `app`, `library`, `autoSort`,
  `selection`, `selection.videos`, `selection.since` …) or a name sent twice in any case; **404** `{ field: "library" }` for a library the account may not
  see, **403** `{ field: "library" }` without the role Editor on it (or a read-only one), **409** `{ field: "library" }` when it has no import folder –
  nothing is changed then. Another library makes the device's folder there; the files waiting in the one before stay there (Import → Wartet auf dich).
- **`GET backup/devices`** → `[Device]`, the person's devices by name (`current` marks the one of the header).
- **`POST backup/known`** `{ "items": [{ "asset": "…", "resource": "photo|video|pairedVideo", "hash": "<64 hex>"?, "size": 123? }] }` (at most 1000; `[]`
  answers `[]`) → `[{ "asset", "resource", "state": "unknown|waiting|imported|there", "mediaId": "47" | null, "library": "1" | null }]` in the order asked.
  Looked up by the device's ids first (this device, then another device of the person: a second app on the same phone), else by the content hash (any case)
  and the size when sent: a photo of the libraries the person may change (`there` with its photo – the photo of a Live Photo for its video – and its library), a
  file of their devices (its state; one of another device only while it is there). Told so of a file it never sent, the device relies on it as if it had
  sent it: it counts in `counts`, and the file stays when the other device is removed. `unknown` also for a file the server lost: the app sends it again. A
  discarded file answers `there` (never asked for again); `imported` has its `mediaId` once a scan recorded the photo
  (by where the import put it, else by its content), and so has a file that was `there` as the twin of a waiting file once that one is in the library. **400** `{ field: "items" }` for more than 1000, an item without asset (1–200 characters) or with
  another resource, a hash that is not 64 hex digits, a size below 0; a body of the wrong kind names its field too.
- **`POST backup/files`** multipart, the text fields **`asset`**, **`resource`** (`photo`, `video`, `pairedVideo`), **`takenDate`**, **`modified`** (ISO 8601,
  both optional; without a zone they count as UTC), since 23.12.2026 **`favorite`** (`true`|`false`, optional: once an import made a photo of the library of
  it, the photo gets the heart of the account – once; a photo that was there already keeps what it has) and **`albums`** (optional: a JSON list of the names
  of the person's own albums of the phone it is in, `["Ostsee"]`; an album suggested for a trip, a day or a place whose photos are mostly in one of them is
  named after it with its date, "2025.08.12 Ostsee"; an older MatPhoto ignores both) and the file part **`file`** (its file name is the name it keeps; one file per request, the parts in any
  order) → the backup item **`{ "id", "asset", "resource", "fileName", "state": "waiting|there", "path": "Imports/Backup Anna iPhone/2026/2026.12/IMG_1234.HEIC"
  | null, "library": "1" | null, "mediaId": "47" | null, "size", "hash", "takenDate" | null }`** (200). The file is hashed with MatPhoto's rule
  (`contentHash` of a Media): a photo of the libraries the person may change with that hash and size is **not written** (`there`, `mediaId`, `path` null), nor a file
  waiting at one of their devices (`there`, the `path` of that file), each only when that file is really there; else it goes into the device's folder, `<YYYY>/<YYYY.MM>/` of `takenDate` (else
  `modified`, else now) in the time zone of the person, under its name (a name taken: `IMG_1234 (2).HEIC`), the photo and the `pairedVideo` of one asset under
  one base name in one folder (the one that came first names both: `IMG_1234 (2).HEIC` + `IMG_1234 (2).MOV`), with `takenDate` (else `modified`) as the time
  of the file where the storage lets MatPhoto set it (a local folder). **The same asset and resource sent again** (a retry of the background upload) answers
  its item as it is now – also `imported` or `discarded` – and writes nothing, unless its file is gone: then it is stored anew under the same id. A file is
  written under a hidden name and gets its own when it is whole; once its body has arrived it is stored, also when the app is gone. **400**: `asset` (none, more than 200 characters), `resource`, `file` (no
  file part, a name MatPhoto takes no photo or video of, not multipart), `takenDate`/`modified` (not a moment), `favorite`, `albums` (no list of texts); **409** `{ field: "library" }`: the device has
  no library, or it has no import folder; **403** without the role Editor on it; **413** `{ field: "file" }` above the largest upload of the installation;
  **507** `{ message: "Auf dem Server ist kein Platz mehr.", field: "space" }`: the data volume or the library is full, said before the body is read where the
  server knows it (nothing is wrong with the file: send it later; `POST …/media` answers the same); **500** `{ field: "file" }` with the words of the storage.
- **`GET backup/waiting?cursor=&limit=`** → `{ "items": [BackupItem], "next": "<cursor>" | null, "total": 128 }` – the waiting files of the device, newest first
  (by `takenDate`, else when they came; then by id), `limit` 1–1000 (200), `next` the cursor of the next page, `total` all waiting.
- **`GET backup/waiting/{id}/thumb`** → the JPEG thumbnail (`Cache-Control: private, max-age=3600`; from the cache by the hash, else made once from the file
  as the analysis makes it); **404** for a file that is not waiting at this device or has no picture (a video without ffmpeg).
- **`POST backup/sort`** `{ "items"?: ["12", 13] }` or, since 23.12.2026, `{ "year": 2026 }` (an empty body: all) → **`{ "token": "<32 hex>", "reopened": false }`** of an import of exactly those
  waiting files (all: those of the device's library, else of the library where most wait) that no import that has not ended holds – files skipped before
  too; then `import/{token}` as every import (`source.kind` `storage`, `source.path` the device's folder, `move` true; the target the library, its top – or
  the default folder of the imports when it is the default library of the installation). **When an import of the account is not done with the device's
  folder** (collecting, analysing, in review) – all files asked, or files given that it holds all – it answers that one with **`reopened: true`** (200;
  before 15.12.2026: 409). **400** `{ field: "items" }`: an id that is no waiting file of the device, files of two libraries, an empty list; **409**
  `{ field: "items" }`: nothing waits (in that year), or a running import holds all of them; **400** `{ field: "year" }`: no year, or a year together with
  `items`. A year is that of the folders of the backup (`2026/2026.12`: when the photos were taken); its open review is answered again (`reopened`) and
  keeps no other year from being sorted (an older MatPhoto ignores `year` and sorts all: ask `import/waiting` for `periods` first); **403** without the role Editor on the library.
- **`POST backup/discard`** `{ "items": ["12"] }` → `{ "ok": true, "discarded": 2 }` – each file (and a sidecar beside it) goes into `.matphoto-trash/<stamp>/…`
  of its storage – the only copy another device of the person relies on goes into the folder of that one and waits there – and is marked: `known` answers `there`, `files` writes it never again. **400** `{ field: "items" }` for no list or an id that is no waiting
  file of the device, **409** `{ field: "items" }` when an import holds one, **403** without the role Editor; the month and year folders left empty go.

**After an import of an import folder** the device's files it imported are `imported` in the library they went to (an album of another library too; their
`mediaId` once a scan recorded them), the files the library had already (a duplicate of the library, or twice in the import and the other imported) go into
the trash of the storage and are `there`, the files skipped, switched off or not readable stay `waiting` in the device's folder; the month and year folders
left empty go into the trash, the folder of a device stays (a web upload's folder goes once empty). A run that fails halfway settles the files it moved or
discarded before it failed (`imported`, `discarded`), and a run the server was stopped in goes on where it was; the others wait – those it did not reach for the next automatic sorting too.

**Automatic sorting** (`autoSort`, on for a new device since 23.12.2026; `Services/Library/AutoSorting.cs`): the background worker looks every minute and starts
the next portion of each device, one after the other – whole months, the newest first, up to about 1,500 files –, also while the phone still uploads other
months: a month is taken once nothing came for it for 30 minutes, a day once it is over (at 4 in the morning, time zone of the installation). The next portion
waits for the scan that shows the albums of the last one (30 minutes at most). Files whose import failed rest 1, 2, 4 … 24 hours, those of the other months go
on; a device whose import cannot start at all (no Editor any more, a read-only library) is tried hourly. The suggestions are imported as they are
(`ImportService.DecideAsync`; refused, it waits for the person in its review, with the reason in `message`). The history marks it (`automatic`). It
never takes a file an import left waiting on purpose (`BackupItem.SkippedDate`: a review skipped it, switched its album off or discarded it – also when the
trash refused it, but not as a rule discarded it: the automatic sorting does the same –, or nobody could read it); a sort the person starts takes those too.
A file a run did not reach (it failed halfway) or could not move waits without it, an automatic run's too: the next automatic sorting tries it again.

**The web** (the same import folders): an upload of the page Import goes into `Imports/<date> <person> Web` of the library chosen (the default library of the
installation preselected; the files are on the storage at once, with the time of the device and their folder below the web folder, a sidecar beside its
file), then the analysis and the review as before (a folder of the upload still names its album); a cancelled upload's files stay and wait, and after its
import ran a later upload of the day goes into `… (2)`. A library without an import folder takes the uploads into the data volume as before.

## Rejected photos: the moment, Explore, the scope `rejected` (built 2026-12-09)

Step 1 of `docs/INBOX-RULES.md`: a rejected photo (`marks.flag` `reject`) is no memory. Its sidecar carries **`thixphoto:RejectedAt`** – the moment of the
rejection, ISO 8601 UTC to the second (`2026-12-09T10:15:00Z`), written by the write that turns the flag to reject (also through `xmp:Rating −1`), kept while the
flag stays reject, removed when it leaves reject. A reject without it (Lightroom's, or of before) is rejected all the same and never trashed by the timer.
`XmpSidecar.ReaderVersion` 5: every sidecar is read once more for it.

- **Media**: `marks.rejectedAt` – `"2026-12-09T10:15:00Z"` while the flag is reject and the sidecar has the moment, else `null` (an older MatPhoto sends
  none). It is part of `version` (a photo without it keeps its fingerprint) and comes through the change feed. **Read only**: `PUT …/marks` with flag
  `reject` sets it as the web does – the server alone decides the moment from the flag the sidecar has; a `rejectedAt` the body carries (the iOS app sends every
  mark it has) is ignored, never a 400. `media` and `changes` keep answering **every** photo, the rejected ones too (the apps' indexes need them).
- **`GET libraries`** → each library also has **`rejectedTrashDays`**: 0 (off, the default), 7, 30 or 90 – after so many days from `rejectedAt` MatPhoto
  moves a rejected photo into the recorded trash by itself (Administration → Storages → a library, tab General; hourly, restorable through `trash`). The apps
  show it read-only.
- **`GET explore`** and **`GET explore/media`** leave the rejected photos out: no count, no year, no cover, no photo of a card, of a person or of the
  favourites. The people (`people`, `people/{id}`, `people/{id}/media`) count and show them without the rejected photos too.
- **`GET explore/media?scope=rejected`** → `[{ "library", "id" }]`: every rejected photo of every library the account sees, newest first (the view
  Abgelehnt of the web). *Alle in den Papierkorb* of an app is the trash it has: `POST libraries/{lib}/media/trash` with those ids.
- **`POST libraries/{lib}/trash/restore`**: a photo that comes back still rejected (with a moment) gets `rejectedAt` = now – sidecar and record, as the web's
  restore and ThixPhoto do –, so the timer does not trash it again at its next pass; a reject without a moment stays without one.

## The rules of the inbox and the fates of the review (built 2026-12-10)

Step 3 of `docs/INBOX-RULES.md` (the format of the rules is there, "Step 3 – what the three apps share").

- **`GET libraries/{lib}/inbox-rules`** → `{ "version": 1, "rules": [{ "name", "enabled", "when": { "kinds": [], "sources": [], "cameras": [], "aspects": [],
  "from": "YYYY-MM-DD" | null, "to": … | null }, "then": "suggest|reject|discard" }], "custom", "canChange" }` – `custom` false: the library has none of its own
  and the default is answered (screenshots suggested); `canChange`: the account is Editor of the library (or an administrator) and it is not read-only. 404
  for a library the account does not see.
- **`PUT libraries/{lib}/inbox-rules`** `{ "rules": [...] }` (the list as `GET` answers it; `"rules": null` = back to the default; `[]` = none) → as
  `GET`. **400** with the first error and its field: `rules` (no list, more than 50), `rules[2].when.kinds` (a kind not known, more than 20 entries, an
  empty or too long text), `rules[2].when.aspects`, `…sources`, `…cameras`, `rules[2].when.from`/`to` (no `YYYY-MM-DD`; `to` before `from` on
  `to`), `rules[2].when` (no condition), `rules[2].then`, `rules[2].name`, `rules[2].enabled`. **403** for a Viewer or a read-only library.
- Step 4 (built 2026-12-10): a rule's `when` may also have **`similar`** (`loose`, `normal`, `strict`: alike the rejected and discarded photos of the
  library) and **`contents`** (words of what a picture shows); 400 `rules[2].when.similar` for another value. `GET` and `PUT` answer **`imageModel`**
  `{ "enabled", "available", "done", "total" }` (the image model of the library: switched on, its files on the server, how many photos it has looked at);
  `PUT` takes **`imageModel`** true/false, with or without `rules` (400 `imageModel` for another value, 403 for a Viewer).
- **`GET import/{token}`**: every Item also has **`fate`** (`import`, `reject`, `discard`, `skip` or `null`: as its group) and **`rule`** (`null`, or
  `{ "reason": "Bildschirmfotos", "then": "suggest|reject|discard", "dismissed": false }` – the rule of the inbox that fits it; a rule that rejects or discards
  gave it that fate at the analysis); every group **`fate`** (`import`, `reject`, `discard`; `include` false is "switched off"); the import
  **`cleanup`** (the ids of the files of *Aussortieren*: a rule fits them and they were not taken back out), **`rejected`** and **`discarded`** (the files
  the run rejected and discarded). An item's `state` may be **`discarded`**.
- **`POST import/{token}/decide`**: a group also takes **`fate`**; the body takes **`items`** `[{ "id": "12", "fate": "reject" | "discard" | "import" |
  "skip" | null, "dismissed": true }]` – only the files named change, `fate` null = as its group, `dismissed` true takes a file out of *Aussortieren* (false
  puts it back, left out leaves it). **`skip`** (since 15.12.2026; an older MatPhoto answers 400 `item:<id>`): the file is neither imported nor discarded –
  it stays where it is, in an import folder it waits again (a group is skipped with `include: false`; a group's `fate` stays import, reject or discard). In a
  group switched off, a file's own `import` or `reject` imports it all the same – into the album of its group, which then needs a name; a fate a rule gave
  waits with the group. A group whose files are all skipped or discarded needs no name. **400** `items` for a file that is no file of a group of this import, `item:<id>` for a fate
  not known or `skip` where `canSkip` is false (`Überspringen ist hier nicht möglich …`), `group:<id>` for a fate not known (`skip` too: `Unbekannte
  Aktion.`). `start` with nothing to import or discard is refused (`groups`).
- The run: a file *Ablehnen* goes into its album with the flag reject and `rejectedAt` in its sidecar (the scan reads it); a file *Verwerfen* of an import
  folder or a folder moved goes into `.matphoto-trash`, its backup item is `discarded` (`backup/known` answers `there`, an upload again
  `discarded`); copied, it is left out. The automatic sorting of a device takes the fates the rules gave.

## In the web

The viewer shows and sets the marks (stars, pick/reject, colour, keywords with suggestions, title, caption; keys 0–5, P, X, U, 6–9 like Lightroom – P, X and U
also in the grid on the selection or the tile with the focus); the selection
sets stars, flag, colour or a keyword for many photos at once; tiles show the marks; every grid has a filter (stars, flag, colour, kept in the address); the search
finds keywords, titles and captions. A developed photo is shown developed everywhere and can be downloaded developed. An Editor improves a photo in the viewer
("Verbessern", the wand or E: seven sliders, the looks under the photo, before and after with Y, back to the original). A video is edited in the viewer ("Video
bearbeiten", an Editor: the range with two handles and I/O, the turn, the mirror, the sound, the cover picture with T, back to the original; `POST /live/media/{id}/video`
sends the fields that changed) and downloaded as the original, edited ("Bearbeitet (MP4)") or – one no browser plays – "Als MP4".

**"In MatPixel öffnen"** (the palette in the viewer; since 26.12.2026): shown when the capability `image.edit` is connected (MatPixel's `docs/EDIT.md`; `Services/Library/ImageEditService.cs`),
for a photo an Editor may change, never on a shared link. `POST /live/media/{id}/edit` starts a session at MatPixel with the key of the connection and answers `{ "url" }`, which a
new tab opens. MatPixel's server then reads the photo with `GET /api/v1/edit/{id}/content` and saves the copy with `PUT /api/v1/edit/{id}/copy` → `{ "name", "place", "url" }`
(`Services/Library/EditEndpoints.cs`), both with the token of the session as a bearer token (protected, seven days; the right of the person is checked at every request). Errors there are
`{ "error" }` in the language of the session: 401 no token of this photo or over, 403 the right is gone, 404 the photo is gone, and those of `edited` above.
