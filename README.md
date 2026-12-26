<p align="center"><img src="docs/logo/matphoto-logo.svg" alt="MatPhoto" width="260"></p>

# MatPhoto

Your photos and videos in the browser – like the photo apps people know – **straight from your own storage**: a folder of the server or a share of your NAS
(SMB, WebDAV, SFTP, FTP). The photos stay where they are; the albums are folders you can read without MatPhoto (`2023.11.09 Hochzeit Julius`). One container plus
PostgreSQL, part of the Mat family.

## Varianten

| | Repo |
|---|---|
| Web (Server, PWA) | **MatPhoto** (dieses Repo) |
| Desktop (Windows, macOS) | [MatPhotoDesktop](https://github.com/Real-TTX/MatPhotoDesktop) |
| iOS, später Android | [MatPhotoMobile](https://github.com/Real-TTX/MatPhotoMobile) (`ios/`, `android/`; gemeinsames Swift-Paket [MatKit](https://github.com/Real-TTX/MatKit)) |

## What it does

| | |
|---|---|
| **Storages as the library** | Folders of the server and shares of a NAS are scanned and kept in step (new, changed, moved and removed files). Folders a NAS keeps for itself (`@eaDir`, `#recycle` …) are left out. |
| **Albums are folders** | Every folder with photos is an album. A new album makes a folder, renaming it renames the folder, "delete" moves it into the trash. Albums lie in albums: an album moves into another one (or another folder) in one step, the album list shows the albums at the top, an album shows the albums inside it and the way it lies in. |
| **Photos into albums** | Choose photos and "Move to …": the albums used last and those of the same days come first, or a new album by its name. "Undo" puts them back. Two albums become one with "Merge with …". |
| **Trash** | What you delete waits in the trash (`.matphoto-trash` of the storage) until you put it back or empty it. |
| **Lists** | Photos of any album put together for a project ("Girlande Max Geburtstag") – links only, shared with everybody if you like. |
| **Shared links** | An album or a list for people without an account: a secret link with a title and a few words, a last day if you like, downloads (one by one and all as a ZIP) only when you allow them; withdrawn with one click. The visitors see the grid and the viewer without the place, the folder or the people (an original they download keeps what is in the file). An administrator can switch sharing off (*System → General*). |
| **The grid** | Every photo and video month by month and day by day in justified rows, endless scrolling (only what is near the screen is in the page), a year bar, selection of ranges and whole days. |
| **The viewer** | Full screen on black, the next photos loaded ahead, keys and swipes, zoom, slideshow, Live Photos, the info (date, camera, exposure, place, album). |
| **Videos in every browser** | A player of its own (timeline, sound, speed, loop, picture in picture, full screen, frame by frame, keys). What no browser plays – the 3GP of an old phone (H.263 + AMR), AVI, WMV, MTS, MPEG-4, HEVC where the browser has no HEVC – is converted by ffmpeg into an MP4 every browser plays: in the background after a scan, or at once when you play it (with how far it is). The original stays as it is; the conversions lie in the cache, least played go first (*System → Videos*). |
| **Improve photos** | The wand in the viewer: seven sliders most photos need (enhance, sky, golden hour, dehaze, foliage, exposure, vignette) and a row of looks under the photo, before and after with one key. Non-destructive: the values lie in the XMP sidecar, the same as in MatPhoto Desktop, and the original stays as it is. |
| **Edit videos** | Trim a video (two handles, "start here" and "end here"), turn and mirror it, remove its sound, choose its cover picture – non-destructively in the XMP sidecar beside it, as ThixPhoto writes it, so both apps show the same. Download the original, the edited MP4 or an MP4 of a video no browser plays. A shared link of a trimmed or muted video shows only the edited clip. |
| **Thumbnails and cache** | Made once with ImageMagick (JPEG, HEIC, PNG, WebP, AVIF, TIFF) and ffmpeg (videos); a camera RAW (DNG, CR2, CR3, NEF, ARW, ORF, RW2, RAF and older ones like CRW or RAW) shows the picture the camera put into it, developed with LibRaw only when it has none – kept in the data volume or a folder of a storage (your NAS), keyed by the content. |
| **People** | Faces are found and grouped into people on the server itself (YuNet and SFace of the OpenCV model zoo, ONNX Runtime on the CPU – no cloud, no graphics card): name them ("who is this?"), join two groups of the same person, take a face away or split a group by naming the faces ticked, search by name; the viewer shows who is on a photo and names a single face ("nobody" hides one in the background). Off until an administrator switches it on (*System → People*). |
| **Explore** | Automatic albums: places (found offline from the positions), videos, screenshots, selfies, panoramas, Live Photos, animations, RAW, years, cameras. |
| **Duplicates** | The same file twice and similar pictures (another size, a burst), side by side: keep one, the rest goes into the trash folder. |
| **Marks** | Stars, pick/reject, colour labels, keywords (`Familie › Julius`), title and caption – in the XMP sidecar beside the file (Lightroom and ThixPhoto read it), set in the viewer or for a whole selection, shown on the tiles, a filter on every grid. |
| **ThixPhoto** | The desktop app develops and organises a MatPhoto library through the API for apps (`/api/apps/v1`, [docs/APP-API.md](docs/APP-API.md)): sign in with a code you allow in the browser, disconnect under *Settings → Connected apps*. Its development is applied by the server to thumbnails, previews and a developed download; the original stays untouched. |
| **Smart import** | Upload files or whole folders, or name a folder of a storage (the inbox your phone syncs to): dates, places and duplicates are recognised, albums suggested by time, place and folder, then copied or moved. A library imported into itself (a NAS connected anew) is sorted in place: moved, never copied, and the folders left empty go into the trash folder. |
| **PWA** | Installable, works on phones (safe areas, no zoom on fields), the last grids and thumbnails offline. |

| | |
|---|---|
| ![The timeline: months and days in justified rows](docs/images/photos.png) | ![The viewer with the info: camera, place found offline, album folder](docs/images/viewer.png) |
| ![Explore: places, countries, types](docs/images/explore.png) | ![The import: albums suggested by time and place](docs/images/import.png) |
| ![Duplicates: the same file, side by side](docs/images/duplicates.png) | ![On a phone in dark mode](docs/images/phone-viewer.png) |

![Improving a photo: a look put on, its sliders beside the photo, the other looks below it](docs/images/improve.png)

![A camera AVI (MJPEG with PCM sound) converted for the browser, playing in its own player](docs/images/video.png)

![Editing a video: the clip trimmed, turned, its sound removed and a cover picture chosen](docs/images/video-edit.png)

## Run it

```bash
docker compose up -d              # release (branch main)  -> http://localhost:4830
```

The first account that registers is the administrator. Then **Administration → Storages → New storage**:

- a **share of the NAS**: SMB (host, share, user, password), WebDAV (address), SFTP or FTP – the password is kept encrypted;
- or a **folder of the server**: mount it into the container below `/storage` (e.g. `- /volume1/photo:/storage/photo` under `volumes:` of `web`) and choose
  *Local folder* `/storage/photo`.

The first scan starts at once (Administration → Scans shows how far it is). *Administration → System → Thumbnails* chooses where the cache lies (the data volume or
a folder of a storage), *→ Import* how new albums are named and grouped.

Who sees what is the tab **Access** of a storage: everybody may look at a new one, the administrator who added it is an *Editor* (import, albums, trash). Being an
administrator alone gives no role on the photos – the import needs an Editor of a library storage. A folder you only want to import from (the old photos you copy
in bit by bit) is a storage with *Scan* off: **Import → From a storage** reads it, *Move the files* empties it.

| File | Branch / image | Extra |
|---|---|---|
| `docker-compose.yml` | `main` → `:latest` | |
| `docker-compose.dev.yml` | `dev` → `:nightly` | pgAdmin on 4831 |
| `docker-compose.local.yml` | builds this folder | pgAdmin 4831, Postgres 4832, `./sample-data` as `/storage/sample` |

## Development

```bash
dotnet build MatPhoto.slnx                                  # 0 warnings
dotnet run --project tools/SampleData -- sample-data        # 40 sample photos with EXIF, GPS, screenshots, duplicates, an inbox (--stock <folder>: real photos of picsum.photos, Unsplash License)
./scripts/redeploy.ps1                                      # rebuilds and starts the local stack (-Clean: empty volumes)
node scripts/models.js                                     # the models of the face recognition (the image brings them itself)
MATPHOTO_TEST_DB="Host=localhost;Port=4832;Username=matphoto;Password=matphoto;Database=postgres" dotnet test   # with ffmpeg on the PATH: the conversions too
```

Versions: release `<major>.<minor>.<build>-<date>` (branch `main`), development `nightly-<build>-<date>` (branch `dev`), local `local-<date>`. The workflow
`.github/workflows/build.yml` builds, tests and pushes `ghcr.io/real-ttx/matphoto` for linux/amd64 and linux/arm64.

## The Mat family

MatPhoto speaks the platform contract of the family (MatPlatform 2.4, `/api`): sign-in through **MatIdentity** and mail through **MatSMTP** (both optional,
connected by **Mattiverse** or by their variables), the launcher *Photos* with quick actions, and the widgets *Library* and *Active users* for administrators.
With **MatPixel** connected, the viewer opens a photo there ("Open in MatPixel") and the finished copy comes back beside the original.
`MAT_PUBLIC_URL` fixes the public address. MatPhoto does its whole job without any variable.

## Not yet

- Crop, straighten, light and colour for videos; a still picture of a video saved as a photo.

## Credits

Places: [GeoNames](https://www.geonames.org) (CC BY 4.0), towns of 15,000 people or more and the German names of towns, regions and countries, read offline. Faces: [YuNet](https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet) (MIT) and
[SFace](https://github.com/opencv/opencv_zoo/tree/main/models/face_recognition_sface) (Apache 2.0) of the OpenCV model zoo, run with ONNX Runtime. ImageMagick (Magick.NET), MetadataExtractor, ffmpeg,
SMBLibrary, SSH.NET, FluentFTP, MatUi.
