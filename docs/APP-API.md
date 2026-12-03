# The API for apps (ThixPhoto)

MatPhoto serves the API that the desktop app **ThixPhoto** codes against: `<MatPhoto>/api/apps/v1/`. The contract is ThixPhoto's
`docs/MATPHOTO-API.md` (repository Real-TTX/ThixPhoto); this note says how MatPhoto implements it and what it adds to the web.

## Signing in a device

1. ThixPhoto calls `POST device/start` `{ client, deviceName }` and shows the `userCode` (`WXYZ-1234`). It opens `verificationUrl`
   (`/Account/Apps/Link?code=…`, behind MatPhoto's own sign-in, also through MatIdentity).
2. The person sees the code and the name of the device and chooses **Erlauben** or **Ablehnen**.
3. ThixPhoto polls `POST device/poll` `{ deviceCode }` every 5 s: **428** while it waits, **200** `{ token, accountName }` once, **400** when it was denied,
   has expired (10 minutes) or the token was fetched already.

The token (`mpa_…`) is a bearer token for `/api/apps/v1` only (never for the pages or `/live`), with the rights of the person: a library is a library storage they
may see, `canWrite` is the role Editor (a read-only storage is never writable), every change of a Viewer is **403**, what they may not see is **404**. Only the
SHA-256 of the token is kept. **Settings → Verbundene Apps** (`/Account/Apps`) lists the devices with the time they were last used and disconnects them at once.
Errors are `{ "message", "field" }` in German.

## Where things are

| Part | Code |
|---|---|
| Endpoints | `Services/Apps/AppApiEndpoints.cs` (thin), business layer `Services/Apps/AppLibrary.cs` |
| Sign-in, tokens, the bearer authentication | `Services/Apps/AppAccess.cs` (`AppAccess`, `AppTokenHandler`), pages `Pages/Account/Apps`, `Pages/Account/AppLink` |
| Marks and development | `Services/Library/Marks.cs` (`PhotoMarks`, `DevelopSettings`, `MarkFilter`), `MarkService.cs`, `XmpSidecar.cs` |
| Developed pictures | `Services/Library/DevelopEngine.cs` (ThixPhoto's pipeline on ImageMagick pixels), `DevelopRenderer.cs` (cache, on demand) |
| Trash, moves, albums by path | `TrashService.cs`, `MediaActions.MoveAsync`, `AlbumService.CreateAtAsync/RenameAtAsync/TrashAtAsync` |
| Change feed | the sequence `LibraryRevision` and the triggers of the migration `AppApi` (`MediaRevisionDevelopHash`: also the key of the developed pictures) |
| Sidecars read again (the update), one photo on demand | `MarkService.SyncAsync` (the scan), `MarkService.ReadIfOutdatedAsync` (`GET media/{id}`), `LibraryScanner.DueAsync` |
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
after a scan that failed (the NAS not mounted yet, gone while the sidecars are read: that fails the scan) or could not read them all (another program holds a
sidecar open or locked – SMB sharing violation, WebDAV 423: `StorageError.Locked`, read again) it is scanned again 5, 15, 60 minutes later, then every hour,
while the storage is not known to be unreachable. A sidecar MatPhoto may not read (another user's file; FTP: a 550 that says "denied", "permission" or "not
allowed") counts as read and gets the key of the engine of now, so it does not make every start scan its library; every scan that runs anyway tries it again.

`media` and `changes` answer the records as they are and never read a file. **One photo**, `GET libraries/{lib}/media/{id}` (the Media of a page; 404 when
the library has no such photo), reads the sidecar of a photo an older reader read first and saves the record at once, with the key of its developed pictures:
an app asks for it before it copies a development or opens a photo to develop it, so it never starts from the old reading (a copy of it, pasted onto another
photo, would erase there what the reader learnt). Any error of that read (a lock, the storage gone or known to be unreachable, an error of the file) answers
the record as it is; a change made while the sidecar was read (a `PUT`, the web) wins over that read. The endpoint is an addition to version 1 of the
contract: an older MatPhoto answers 404, and an app then works with what it has.

Setting marks writes into the storage, so it needs the role Editor; everybody who sees a photo sees its marks. `PUT …/marks` changes only the marks: the
development stays as the sidecar has it, and the answer shows it (ThixPhoto sends `develop` only when its development differs from that one).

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

A value is written only when it is not its default; what cannot be negative is written without a sign (`crs:GrainAmount="30"`), the other sliders with one
(`crs:Texture="-20"`), as Adobe does. The key of the developed pictures (`Media.DevelopHash`) takes the tools that came with ThixPhoto's Verstärken, Himmel,
Farbstimmung … only when one of them is used, like ThixPhoto's stamp: photos developed before keep their key and their cached pictures.

The engine draws as ThixPhoto's: Lightroom's colour noise reduction of 25 (what it writes into the sidecar of every RAW) is the zero line – 0 to 25 draw nothing
and count nothing in the key, above it the amount is (value − 25) / 75. Alone it is no development (as ThixPhoto): a RAW whose sidecar has nothing else has
`develop` null and no developed pictures; the value stays in the sidecar and comes with a development made on top of it. The radii of the noise reduction follow the long edge of the whole picture of the render
before it is turned and cropped (made for 4000 px: the noise is as large as the pixels of the photo, however much a crop keeps), the cells of the grain the long
edge of the part that is shown (1/1600 of it), so a thumbnail looks like the full size made smaller. A development with noise reduction, grain or foliage, which
the engine draws otherwise than when the new tools came, has a key with the revision of the engine: its cached pictures are made again (the record gets the key
when the scan reads its sidecar again), every other key stays.

## The change feed

Every change that an app shows – a photo added, moved, renamed, trashed or restored, what was read from its file, its marks or development, the key of its
developed pictures (`DevelopHash`: the engine draws a tool otherwise, migration `MediaRevisionDevelopHash`); an album made, renamed or trashed; a list
changed – takes the next number of the PostgreSQL sequence `LibraryRevision` (triggers on `Media`, `Album`, `Collection`, so the scan, imports and the web
count as well as the API; faces and thumbnails do not). The revision of a library is the largest of its rows. `changes?since=` answers the photos changed
since (with their album, so a move is a change), the ids gone, the albums new or renamed and whether a collection changed. The `version` of a photo is a
fingerprint of the file, the marks, the development and the key of its developed pictures (a photo without a development keeps the version it had before the
key was part of it). `pictureVersion` is a fingerprint of its pictures only (16 hex digits of the key of its developed pictures, or of the content of a photo
without a development – the key `thumb` and `preview` are made by): it changes when the server draws the photo otherwise – a new file, another development,
the engine draws a tool otherwise – and never with the marks. An app keeps the thumbnail and the preview it fetched by `pictureVersion` (by `version` every
star would fetch them again); an older MatPhoto sends none.

## Trash and collections

What MatPhoto moves into `.matphoto-trash/` (the web, the API, a trashed album) is recorded, so `trash` lists it and `trash/restore` puts it back with its id,
favourites, lists and marks. **`trash/empty` deletes the files for good** – the one place MatPhoto deletes, only what it moved there itself and only when an Editor
asks for it (files trashed before this version are not recorded and stay).

A collection of ThixPhoto is a MatPhoto list that belongs to the library (`Collection.StorageId`, its id is the GUID of the device, `Collection.Uid`): it shows
under Lists in the web too; a smart one (`smartFilter`) shows every photo of its library that matches.

## In the web

The viewer shows and sets the marks (stars, pick/reject, colour, keywords with suggestions, title, caption; keys 0–5, P, X, U, 6–9 like Lightroom); the selection
sets stars, flag, colour or a keyword for many photos at once; tiles show the marks; every grid has a filter (stars, flag, colour, kept in the address); the search
finds keywords, titles and captions. A developed photo is shown developed everywhere and can be downloaded developed.
