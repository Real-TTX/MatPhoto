# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code: update it whenever architecture, interfaces or conventions change.

## What MatPhoto is

A photo library in the browser (like the photo apps people know) that leaves the photos where they are: on **storages** – folders of the server (bind mounts of a
NAS below `/storage`) and shares over **SMB, WebDAV, SFTP, FTP** (the providers of MatFile/MatDrive). A storage that is a *library* is **scanned** (sync, every
`ScanIntervalMinutes`): every folder with photos or videos is an **album** – the album IS the folder, its name is human readable (`2023.11.09 Hochzeit Julius`, the
pattern `AlbumDateFormat`), renaming the album renames the folder. **Lists** (`Collection`) link photos of any album for a project, links only. **Shared links** (`Share`, `/s/{token}`) show one album or list to people without an account. Thumbnails and previews
are made once (ImageMagick via Magick.NET: JPEG, HEIC, PNG, WebP, AVIF, TIFF, RAW; ffmpeg for videos) and kept in the **cache**: the data volume or a folder of a
storage (the NAS), keyed by the content hash. **Explore** makes automatic albums: places (offline reverse geocoding with GeoNames, `Resources/Geo`), types
(videos, screenshots, selfies, panoramas, Live Photos, animations, RAW, no date, no place), years, cameras. **Duplicates**: the same file (SHA-256) and similar pictures
(64-bit dHash). The **smart import** (upload or a folder of a storage) reads every file, marks duplicates and suggests albums by time, place and source folder; the
person checks the names and MatPhoto copies or moves the files into folders. Nothing is ever deleted for good: "delete" moves into `.matphoto-trash/` of the storage.

Part of the Mat family on **MatPlatform 2.4** (MatDesign `docs/APP-MODEL.md`): MatPhoto **consumes** `identity.oidc` (sign-in through **MatIdentity**) and
`mail.smtp` (**MatSMTP**), both optional; it **contributes** the launcher Photos (quick actions Import, Albums, Explore, Favourites) and two admin widgets. **People**:
faces are found and grouped into people on the server itself (YuNet + SFace of the OpenCV model zoo with ONNX Runtime, CPU only; off until an administrator switches
it on). Other AI features are not part of it yet. **Apps**: the desktop app **ThixPhoto** works on MatPhoto libraries through the API for apps
(`/api/apps/v1`, device sign-in, bearer tokens; contract: ThixPhoto's `docs/MATPHOTO-API.md`, notes in `docs/APP-API.md`). **Marks** (stars, pick/reject,
colour, keywords, title, caption) and a non-destructive **development** live in the XMP sidecar beside each file and are shown, set and filtered in the web too.

Stack: ASP.NET Core on **.NET 10**, C#, **Razor Pages**, EF Core + **PostgreSQL**, the **MatUi** toolkit of MatDesign (`wwwroot/matui`, release **0.13.0**,
bundled from `origin/main`: never edit by hand), plain JavaScript ES modules without a build step. Magick.NET (ImageMagick), MetadataExtractor (EXIF/XMP/QuickTime),
ffmpeg/ffprobe in the image, SMBLibrary, SSH.NET, FluentFTP. Docker-first. Web port **4830** (pgAdmin 4831, local Postgres 4832). UI languages: English and German
(catalog in `Resources/Texts/*.json`, German with "du"). Accent: orchid `#b81f8a` (white text 5.8:1).

## Build / run / test

- **Build:** `dotnet build MatPhoto.slnx` (SDK 10, `global.json`). Expected: 0 warnings, 0 errors.
- **Tests:** `dotnet test`. Database tests run when `MATPHOTO_TEST_DB` is set (an administrator connection string, e.g.
  `Host=localhost;Port=4832;Username=matphoto;Password=matphoto;Database=postgres` while the local stack runs); each test creates, migrates and drops a database of its own.
  `LibraryDbTests`: scan, visibility, moves, album rename and trash, duplicates, lists, shared links (what a link shows, expiry, withdrawal), people (grouping, naming, joining, "not this person", forgetting). `RawTests`: every RAW extension is handed to LibRaw by its name; `Probe` with `MATPHOTO_RAW_PROBE=<folder of RAW files>` writes their previews into `out/` (size, time, brightness). `LibraryTests`: names, dates, places, scopes, the import suggestion, dHash,
  the indexer with a real JPEG. `TextCatalogTests` checks every text key of the server code and of the scripts (`t('Grid.X')` → `Js.Grid.X`) in English and German.
  `StorageRemoteTests` run against real SFTP/SMB/FTP/WebDAV servers when `MATPHOTO_TEST_STORAGES` is set (see the class).
  `AppApiTests`: every endpoint of the API for apps against its contract (MatPhoto in memory, answers read with the shapes and JSON options of ThixPhoto's
  client), the sign-in of a device, 401/403/404, sidecars written and read by the scan, the trash, uploads, collections, the filter of the web, the new develop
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
  only Lightroom's colour noise reduction 25 is not developed. The host of these tests runs no background service (they scan when they mean to).
  `StorageProviderTests`: the local folder as a location, the pool, the words of every error, a lock (SMB, WebDAV) is `Locked`, an FTP 550 is AccessDenied
  only when it says so – and always to RETR of a file SIZE found (a small FTP server on the loopback, vsftpd's "Failed to open file.").
  `MarksTests`: the sidecar format (names of FORMAT.md, foreign properties kept, −1 = rejected, no DTD, the new tools with Adobe's and ThixPhoto's names, unsigned
  where Adobe writes no sign; the owned properties against the reader version), the key of a development (one of before keeps it; Lightroom's colour noise
  reduction of 0 to 25 draws nothing and has one key, alone it is no development; noise reduction, grain and foliage get a new one), a develop change keeps
  what it leaves out (`DevelopSettings.Merge`: each field once, at most 200 names, linear, JSON that is no text refused with its field), crop and straightening
  to five decimals like ThixPhoto, the
  develop pipeline (turn, crop, straighten clockwise; every new tool in its direction: golden hour, sky, foliage, glow, grain, noise reduction, texture, split
  toning, Verstärken; a flat photo stays flat to its edges; noise reduction and grain alike at every size, the noise reduction by the whole picture and the grain
  by the part shown, the exact small blur; foliage into orange without an edge).
- **Run / test the app: always rebuild the container** (`./scripts/redeploy.ps1`, `-Clean` for empty volumes). CSS, JS and cshtml are baked into the image.
- **Sample photos:** `dotnet run --project tools/SampleData -- sample-data` (48 files with EXIF dates, GPS, cameras, screenshots, a duplicate, a panorama, an inbox).
  The local compose mounts `./sample-data` as `/storage/sample` (Administration → Storages → New → Local folder `/storage/sample`). `sample-data/` is not committed.
- **Test account (always):** `admin@example.com` / `Start12345` – the first account of a fresh stack (it becomes the administrator).
- **Real tests are end to end in a browser** (Playwright with the installed Edge, `channel: 'msedge'`): scan, grid, viewer (keys, swipe), favourites, lists, import
  (upload and storage folder), duplicates, a phone (390 px), dark mode.
- **Migrations:** `dotnet ef migrations add <Name> -p src/MatPhoto -o Data/Migrations` (local tool in `dotnet-tools.json`; a design-time factory exists). Applied at start-up.
- **Updating MatUi:** take the release of MatDesign (`origin/main`): the CSS is the parts of `src/MatUi/wwwroot/css` joined in the order of the first line of `matui.css`;
  `matui.js`, `matui.boot.js`, `matui-icons.svg` as they are. **MatPlatform:** `node tools/matplatform-copy.js ../MatPhoto/src/MatPhoto` in MatDesign.
- **Models of the face recognition:** `node scripts/models.js` downloads YuNet and SFace into `src/MatPhoto/models` (git-ignored; copied beside the app, the
  tests use them). The Dockerfile downloads them itself (`ADD --checksum`, readable for the app user). `FaceTests.Probe` with `MATPHOTO_FACE_PROBE=<folder of JPEGs>`
  draws the faces it finds into `out/` and prints how alike they are.
- **Places:** `node scripts/geonames.js <folder with the GeoNames dumps>` writes `Resources/Geo` (towns of 15,000+, without the parts of a town).
- **Logo:** `node scripts/logo.js` writes the SVGs (mark, favicon, maskable, mono, logo, logo-dark), `scripts/icons.ps1` the PNGs with Edge headless.
- Write files with the editor tools, not with shell heredocs that contain apostrophes or backslashes.

## Map

```
src/MatPhoto
  Program.cs                 composition root: services, cookie auth (+ MatIdentity), antiforgery header, razor conventions, rate limit, static files, endpoints
  Infrastructure.cs          HealthCheck (--healthcheck), Database.MigrateWithRetry, SecurityHeaders (CSP), MaintenanceService (InstanceService.CleanUpAsync every 6 h)
  Data/                      Entities.cs (User, UserSession, Storage(+StorageAccess), Album, Media (+ marks, Develop, DevelopHash, SidecarReader, SidecarFailures, Revision),
                             MediaFavorite, Collection(+Item; Uid, StorageId, SmartFilter for the collections of apps), Share, DuplicateDismissal, ImportSession/Group/Item,
                             Activity, SystemSetting (+ DevelopKeys), TrashItem, AppToken, DeviceLink), AppDbContext.cs, Migrations/ (AppApi: the sequence LibraryRevision
                             and its triggers; SidecarReader: every sidecar read again once; MediaRevisionDevelopHash: the trigger of Media also counts DevelopHash;
                             SidecarFailures: the failed reads of a sidecar, the revision of the keys, the trigger also counts a development becoming unconfirmed or confirmed)
  Services/Apps/             the API for apps: AppApiEndpoints (/api/apps/v1, thin), AppLibrary (business layer: libraries, pages with a cursor, one photo, the change feed,
                             collections, the upload), AppAccess (device sign-in, tokens, "Connected apps", AppTokenHandler: the bearer scheme, only for /api/apps/v1)
  Services/Storages/         the providers (like MatFile): IStorageProvider + Local/Smb/Sftp/Ftp/WebDav, PathGuard (every path), ConnectionPool, StorageConnections
                             (providers, secrets, reachability), StorageMonitor (check every 5 min), StorageAdmin (administrators: list, save with secrets encrypted – the administrator who adds a storage becomes its Editor –,
                             test, delete, access), StorageAccess (the role of a person; VisibleIdsAsync limits EVERY query of the library), StorageFolders, StorageErrors
  Services/Library/          THE business layer of the photos, static classes taking the AppDbContext and the person:
                             LibraryService (grids by MediaScope in month buckets, details, favourites, Explore, search), AlbumService (folders: list, create, rename,
                             trash; by path for the apps), CollectionService (lists), ShareService (links for people without an account), DuplicateService (exact + similar,
                             dismiss), MediaActions (trash, move), TrashService (recorded trash: list, restore, empty), MarkService (marks and development: sidecar first,
                             then the record; the scan's sync of sidecars), Marks (PhotoMarks, DevelopSettings with Merge, MarkFilter), XmpSidecar (FORMAT.md of
                             ThixPhoto; ReaderVersion), DevelopEngine (ThixPhoto's develop pipeline on Magick pixels, with its constants: geometry, noise reduction
                             with radii by the long edge of the whole picture before the crop and Lightroom's colour noise 25 as its zero, Verstärken, tone and colour
                             with sky/foliage/golden hour/split toning, texture, clarity, glow, sharpening, grain with cells by the long edge of the part shown),
                             DevelopRenderer (developed tile/preview on demand, cached by DevelopHash), ImportService (sessions, uploads,
                             Suggest, decisions), ActivityLog; the machinery: LibraryScanner (hosted: sync of the storages; from the start also every library with a
                             sidecar an older reader read, until none is left: again 5, 15, 60 minutes after a failed or incomplete scan, then hourly, at most 5 scans), MediaIndexer (hash, metadata, thumbnails;
                             large remote videos as head + tail), ImageRenderer (Magick.NET, dHash; a RAW is read by its format: the embedded camera JPEG turned by the EXIF orientation, LibRaw develops only when there is none), VideoTools (ffprobe/ffmpeg), MetadataReader (MetadataExtractor,
                             dates from names), GeoPlaces (offline towns), ThumbnailCache (data volume or a storage; memory LRU), LibrarySettings (settings in memory),
                             ImportWorker (hosted: analysis and run), MediaFormats, AlbumNames, MediaScope, LibraryEndpoints (/media/{id}/thumb|preview|original,
                             /import/{token}/thumb|preview|original/{item}: the review page shows the files large, /live/*, /s/{token}/live/timeline|items|media/{id},
                             /s/{token}/media/{id}/thumb|preview|original, /s/{token}/zip: the page of a link, without an account; a developed picture that cannot be
                             made now is answered undeveloped with `X-MatPhoto-Picture: undeveloped` and `no-store`, the API's pictures too)
  Services/Faces/           the people: FaceEngine (ONNX Runtime: YuNet finds faces in 640 × 640 with five points, the face is turned onto the ArcFace template
                             112 × 112, SFace makes 128 numbers of length 1), FaceGrouping (pure: a face joins the person of the most alike face ≥ 0.42, else 3 alike
                             faces ≥ 0.47 make a new person without a name), FaceWorker (hosted: previews of the cache, newest first, then grouping), FaceCrops
                             (round pictures of faces), PeopleService (business layer: list, name – a name another person has joins them –, merge, hide, "not this
                             person", forget, a face to a person by name (`AssignAsync`: the viewer's "who is this?", splitting a group on the page Edit; a new
                             name makes a person, the face is confirmed and the old person rejected) or to nobody (`IgnoreAsync`), stats, delete all; a person exists for a viewer only on photos they may see, who may then also name it)
  Services/Accounts|Auth/    profiles, user administration, sessions in the DB, MatIdentity sign-in, GDPR export/erase
  Services/                  InstanceService (numbers, settings, housekeeping), MenuService, Ui (icons, logo, bytes), ListModels (toolbar, pager), Dates, Assets
  MatPlatform/               copy of the shared package (MatDesign, 2.4.0). Never edit here.
  Platform/                  MatPhotoPlatform (tiles, settings, actions scanAll/checkStorages/cleanUp, launcher, widgets, health), MatPhotoIdentityUsers
  Controls/                  ONE code base per control: <md-field>, <md-buttons>, <md-table>, <md-tabs>/<md-tab>
  Pages/                     Photos (timeline), Explore (+View?scope=), People (Index, View/{id} with "who is this?", Edit/{id}), Albums (Index, View/{id}, Edit), Lists (Index, View/{id}, Edit), Shares (Index, Edit: the links of the person), Link (`/s/{token}`, anonymous, `_LayoutShare`), Favorites, Search,
                             Duplicates, Import (Index, Review/{token}, History), Account (+ Apps: "Verbundene Apps", Apps/Link: the code of a device), Admin (Users, Storages: Edit/Access, Scans, System with tabs, Connections,
                             Activity), About; Shared/_PhotoGrid (the grid of every photo page), _Cards, _GridZoom
  wwwroot/js/                photos.js (grid: buckets, justified rows, virtualisation, selection, the filter by marks, viewer with preload/swipe/zoom/slideshow and the marks), import.js (uploads, the viewer of the review page,
                             folders, progress), scans.js, util.js, offline.js, pwa.js; sw.js (shell cache, thumbnails cache-first – never a `no-store` answer –, grids network-first)
  wwwroot/css/app.css        accent + the styles of the app (prefix md-)
  Resources/Geo/             cities.tsv.gz + countries.tsv (GeoNames, CC BY 4.0: towns of 15,000 people or more)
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
lists or favourites; originals of photos and every download only with `AllowDownload` (a video always plays). The endpoints keep an open link 30 s in memory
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
comes to the apps, and the `version` of a photo with a development changes with it; `SidecarFailures` becoming more than 0 or 0 again too: `developRead`);
never write it from code.
**Trash**: everything MatPhoto moves into `.matphoto-trash/` is a `TrashItem` (restore puts it back with its record); `trash/empty` of the API is the only delete
for good, of recorded items only.

**Library**: a scan lists, adds new files at once (`ThumbState.Pending`, resumable), then indexes new/changed/pending files newest first (3 at a time); a new path with
the hash and size of a vanished record takes that record (favourites and lists survive moves). Live Photos: photo + video ≤ 5 s of the same name. Folders a NAS keeps
(`@eaDir`, `#recycle` …), hidden folders, `.matphoto-trash` and the cache folder are never scanned. **People**: `Media.FaceState` (Pending / Done / Failed; a changed file is looked at again), `Face` (box relative 0..1, `Embedding` real[128], `Clustered`,
`IsIgnored` = forgotten, `IsConfirmed`), `Person` (soft delete, `Name` null = "who is this?", `IsHidden`, `CoverFaceId`), `FaceRejection` ("not this person").
`SystemSetting.FacesEnabled` (off by default: biometric data). Scope `person:<id>`; the search finds names; the viewer info lists the people and the largest faces of
nobody (`/live/faces/{id}/name|ignore`, names from `/live/people/names`); a person left without faces is gone. A change of the cache place or the sizes sets every record to
`Pending` (they stay visible) and the next scans make the thumbnails again. **Import suggestion** (`ImportService.Suggest`): a folder a person named is ONE album
whatever the camera clock says (`AlbumNames.AlbumFolderOf`: day folders like `20100127` belong to their parent; device folders `DCIM`, `100CANON`, `WhatsApp Images`,
`Fotos`, years name no album); a year in the name becomes the first date of that year, else the name stays (`2008 Familie Olleck`). Only the rest goes by time and
place. Files of the import's source that are in the library are no duplicates of the library. **In place** (`ImportService.IsInPlace`: a folder of a library
imported into the same library, e.g. a NAS connected anew): the files are always moved, never copied; the target folder is the top, not `ImportFolder`; a folder that
is an album already is the group's album and a file in its album stays (no `name (2).jpg` beside itself). After every import that moved files the folders the files left that hold only what a
system leaves (`MediaFormats.IsLeftover`: `@eaDir`, `.DS_Store`, `Thumbs.db`) go into `.matphoto-trash/<date>/` (the source folder itself stays).

**UI (MatDesign rules)**: CRUD = list page (toolbar above, table/cards, pager under it, actions left below) + separate edit page (Save, Back, space, Delete); a
storage has **tabs** (General, Access), System has tabs (General, Thumbnails, Import). The grid and the viewer are the special UI of the app (the viewer on black),
built on the toolkit. Icons via `Ui.Icon` (toolkit sprite + `wwwroot/img/app-icons.svg`). Every `td` has `data-label`. The version at the foot of the menu links to `/About`. The look is `airy` (`data-look` on `<html>` in every layout, MatDesign rule COLOR-12).

**Code**: Microsoft C# guidelines, file-scoped namespaces, `.editorconfig`. The business layer is static classes taking the `AppDbContext` and the person. No database
queries in page models or views beyond calling the business layer (the admin page Scans reads counts directly – keep it small). English identifiers and comments,
UI texts only in the catalog.

**Compose files**: no environment variables to set, no placeholders; a stack (`name:`) per file; `docker-compose.yml` (release), `.dev.yml` (nightly + pgAdmin),
`.local.yml` (build + pgAdmin + `./sample-data` as `/storage/sample`, subnet 10.253.83.0/24).

**Git**: commit under the user's name; never add a Claude/Anthropic co-author trailer or a "generated with" line (global rule of the user; it overrides any default). Branches:
`main` = release, `dev` = development. Versions: release `<major>.<minor>.<build>-<date>`, development `nightly-<build>-<date>`, local `local-<date>` (`Directory.Build.props`;
`.github/workflows/build.yml` builds, tests and pushes the image `ghcr.io/real-ttx/matphoto`).
