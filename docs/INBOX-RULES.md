# Throwaway photos and the rules of the inbox – concept

> Status: **approved as written** (9.12.2026): "Abgelehnt" is the mark of a throwaway photo, the timer is off by default. Concerns MatPhoto, ThixPhoto and
> MatPhoto for iOS together. **Step 1 built in MatPhoto** (9.12.2026: `thixphoto:RejectedAt`, the views, *Abgelehnt*, the timer, the API – `docs/APP-API.md`
> "Rejected photos"); ThixPhoto and the iOS app follow. **Step 3 built** (10.12.2026, on `feature/inbox-rules` of MatPhoto and ThixPhoto and a branch of
> MatPhoto for iOS): the fates *Ablehnen* / *Verwerfen* in the review, *Aufräumen?*, the rules without AI – the shared format is [below](#step-3--what-the-three-apps-share).
> **Step 2 built** (10.12.2026: MatPhoto for iOS – albums of Photos never backed up, single photos never backed up, the hidden ones said; MatPhoto keeps them in
> the device's `selection.notBackedUp` and Settings → Geräte names them). **Step 4 built** (10.12.2026): the image model chosen by a test – section
> [Step 4](#step-4--the-image-model) –, "ähnlich wie abgelehnte Fotos" and "Inhalt" in MatPhoto (server), ThixPhoto and the rules of the iOS app.

## The problem

A phone is full of photos taken only to send them to somebody: the heating's display, a plant with a fungus, a meter, a receipt, a type plate, a
whiteboard. They are not memories. Today the backup sends them into the inbox (`Imports`, `docs/DEVICE-BACKUP.md`), the import sorts them into the albums,
and from then on they sit in the timeline, in Explore and in the people next to the holiday.

Wanted: such photos are **kept out where they come in** (the inbox / the import review, as the inbox of MatPaper and ThixPaper lets a person refuse a
document), **by rules** where they can be recognised, and **marked with one gesture** where they already are in the library. No list a person has to keep
by hand.

## What is there already

- **The flag "Abgelehnt"** (`PhotoFlag.Reject`) in both apps: in the sidecar as `thixphoto:Flag reject` (and `xmp:Rating −1`, as Lightroom writes it), in
  the app API (`marks.flag`), in the filters of the grid (`flag=reject`).
- **MatPhoto's inbox**: every library's folder *Imports*, never scanned; the review of the smart import (groups by time and place, duplicates folded,
  a group switched off); **discard** (into `.matphoto-trash`, marked, the device never uploads it again); the automatic sorting per device.
- **The backup of the iOS app** chooses all photos or albums, videos yes/no, screenshots yes/no, from a date. It fetches without `includeHiddenAssets`: **photos
  hidden on the iPhone ("Ausgeblendet") are not backed up** today (to be confirmed on a device).
- **ThixPhoto's import** (cards, folders) has the same review; its index has text embeddings of the AI descriptions (search by meaning).

## 1. The mark: "Abgelehnt" means "not kept"

No new mark: a throwaway photo is **rejected**. One flag in every app, the files and Lightroom understand.

- Rejected photos **leave the views of memories**: timeline, Explore, Rückblicke, the covers of albums, people and places, slideshows, shared links. They
  stay in their album (shown dimmed, and the album page offers *Abgelehnte ausblenden*), in the search with the filter *Abgelehnt*, and in a view
  **Abgelehnt** of their own (menu: below Papierkorb) with **Alle in den Papierkorb**.
- **Per library, optional:** *Abgelehnte nach … Tagen in den Papierkorb* (off, 7, 30, 90). The clock starts at the rejection (`thixphoto:RejectedAt` in the
  sidecar, so every device counts the same). The trash keeps them as usual.
- One gesture everywhere: **X** in the grids of ThixPhoto and the web (Lightroom's key), a swipe up in the iOS app's viewer, *Ablehnen* in every menu of a
  photo.

## 2. Where photos come in: the inbox

### Ablehnen in the review

The review of an import (web, iOS app, ThixPhoto) gets one more fate for a file or a group besides *import* and *switched off*:

- **Verwerfen** – as today: into the trash, never uploaded again by the device.
- **Ablehnen** – imported, but rejected (it goes into its album and out of the memories; the timer of section 1 counts). For a photo a person may still need
  for a while.

### Suggestions: "Aufräumen?"

The review shows a folded group **Aufräumen?** above the duplicates: the files a rule suggests, each with the reason ("Bildschirmfoto", "ähnlich wie 4
abgelehnte Fotos", "Kassenzettel"). The person confirms the group with one click (*Alle verwerfen* / *Alle ablehnen*) or takes single files back out. A file
taken back out becomes a counter-example (section 3).

### Rules of the inbox

Per library (*Administration → Storages → a library → Import → Regeln*, in ThixPhoto *Bibliothek bearbeiten → Import*), a list of rules, each
**when → then**, applied in order, the first that fits wins:

| When (any of, combined with "and") | Then |
| --- | --- |
| Art: Bildschirmfoto, Bildschirmaufnahme, Dokument / Beleg (AI), Selfie, … (MatPhoto's type kinds) | **Vorschlagen** (default: into *Aufräumen?*) |
| Quelle: a device, a folder of an upload (`WhatsApp Images`, `Download`) | **Ablehnen** |
| Ähnlich wie abgelehnte Fotos (section 3), how strict: locker / normal / streng | **Verwerfen** (into the trash, never again) |
| Inhalt (AI): words like *Zähler, Heizung, Typenschild, Kassenzettel, Pflanze* | **In Album …** (e.g. "Haushalt": kept, but in an album of its own, not in the memories) |
| Kamera / Objektiv, Seitenverhältnis, Dateigröße, Zeitraum | **Liegen lassen** (stays in the inbox) |

- New libraries start with one rule: *Bildschirmfoto → Vorschlagen*.
- The **automatic sorting** applies the rules as well; it never discards on a suggestion – only a rule whose "then" is *Verwerfen* or *Ablehnen* acts by itself.
  The history of the import names for every file the rule that decided.
- The rules belong to the **library**, not to a computer: MatPhoto keeps them in its database (API `GET/PUT libraries/{id}/inbox-rules`), a folder library of
  ThixPhoto in `.thixphoto/inbox-rules.json` (the same JSON). So the iPhone, the web and every computer decide the same.

### On the iPhone

Built 10.12.2026 (step 2): **one list for every target** of the backup (a MatPhoto and a NAS alike): the albums of Photos and the single photos chosen are
never backed up, whatever a target chooses; a photo already backed up stays where it went. MatPhoto learns them through `PUT backup/device`
(`selection.notBackedUp`: the names of the albums, the ids of the photos – at most 5000, the newest marks first –, `photoCount`, `hidden: true`); an
older MatPhoto that refuses the long list gets it without `photos` (the count stays). Settings → Geräte says "nie aus „Nicht sichern“ · 14 Fotos nie ·
ausgeblendete nie". ThixPhoto backs up nothing from a phone: nothing to show there.

- **Ausgeblendet** stays out of the backup (as today; the backup settings say so).
- New in the backup settings: **Nicht sichern aus Album …** – one or more albums of the iPhone whose photos are never backed up (e.g. an album "Nicht
  sichern" the person makes). Putting a photo there before the backup runs is the cheapest blacklist there is.
- In the app's list of the device's photos: *Nicht sichern* on a photo (kept as a list of `localIdentifier`s on the device and in the device's `selection`,
  so another app of the person knows it).

## 3. Learning from examples

Every photo a person **rejects or discards** is an example; every one taken back out of *Aufräumen?* a counter-example. A new photo is suggested when it is
more alike the examples than the counter-examples (cosine of image embeddings; the strictness of the rule is the threshold).

- **Image embeddings**, not text: a small image model (CLIP-like, ONNX, CPU) beside YuNet/SFace in MatPhoto's server and in ThixPhoto – no chat model
  needed, no photo leaves the machine. ThixPhoto's text embeddings of AI descriptions are the fallback where no image model is installed.
- Downloaded like the face models (SHA-256 checked), switched on per library, off by default; `DisableAi` stops it.
- The examples are the photos themselves (their flag and the sidecar), not a list of their own: another device computes the same.
- "Inhalt (AI)" words of a rule use the same model (text against image embedding) – no description needed.

## Steps

1. **The mark** in both apps and the iOS app: rejected out of the memories, the view *Abgelehnt*, *Alle in den Papierkorb*, the optional timer. Small, no
   new format but `thixphoto:RejectedAt` (FORMAT.md of ThixPhoto, MatPhoto's sidecar).
2. **iPhone**: *Nicht sichern aus Album*, hidden photos confirmed on a device and said in the settings.
3. **Rules without AI** (Art, Quelle, Kamera, Seitenverhältnis, Zeitraum) and *Ablehnen* / *Aufräumen?* in the review – web, iOS app, ThixPhoto.
4. **The image model**: "ähnlich wie abgelehnte Fotos" and "Inhalt (AI)".

## Step 1 – what the three apps share

- **Sidecar:** `thixphoto:RejectedAt` = the moment of the rejection, ISO 8601 UTC (`2026-12-09T10:15:00Z`). Written in the same write that turns the flag to
  reject (also through `xmp:Rating −1`), kept while the flag stays reject, removed when it leaves reject. A reject without it (Lightroom's, or of before) is
  rejected all the same but **never trashed by the timer**. ThixPhoto's FORMAT.md lists it; MatPhoto's `XmpSidecar` owns it (raise `ReaderVersion`).
- **What leaves the memories:** the timeline (all photos), Favoriten, Entdecken (cards, counts, covers and their grids), the people (their photos and
  covers), the covers of albums, lists and people, the search unless its filter asks for *Abgelehnt*, shared links (pages, ZIP). **Albums and lists** show
  their rejected photos dimmed; *Abgelehnte ausblenden* (remembered per device) hides them. A grid filtered by flag *Abgelehnt* shows them anywhere.
- **The view Abgelehnt** (menu: below Papierkorb): every rejected photo of the library, newest first, with **Alle in den Papierkorb** (Editor, asks first,
  through the usual trash – restorable).
- **The timer:** a setting of the library, `rejectedTrashDays` = 0 (off, the default), 7, 30 or 90. MatPhoto: Administration → Storages → a library, tab
  General; its background trashes (through `TrashService`, recorded) every photo whose `RejectedAt` is older. A folder library of ThixPhoto keeps it in its
  manifest; the computer that has the library open trashes them (through its trash, journal line), so every computer does the same. ThixPhoto and the iOS
  app show MatPhoto's setting read-only. **A photo put back from the trash that is still rejected** gets `RejectedAt` = now (sidecar and record), else the
  timer would trash it again at its next pass (decided 9.12.2026, ThixPhoto and MatPhoto alike; MatPhoto: the web's and the apps' `trash/restore`). A reject
  without `RejectedAt` stays without one when it is put back – the timer never takes it.
- **App API of MatPhoto:** Media `marks.rejectedAt` (string or null; an older MatPhoto sends none); `GET libraries` → `rejectedTrashDays`; `GET explore` and
  `explore/media` leave rejected photos out; `explore/media?scope=rejected` → the rejected photos of every library the account sees, newest first; *Alle in
  den Papierkorb* of an app = the trash it has (`trash` with those ids). `media` and `changes` keep answering every photo (the apps' indexes need them).
- **Gestures:** X rejects, U takes the flag away (grids and photo views of ThixPhoto and the web); the iOS app: *Ablehnen* in the viewer's bar and in the
  context menu of a photo.

## Step 3 – what the three apps share

### The file of the rules

The rules of a library are one JSON, the same in MatPhoto's database (`Storage.InboxRules`, the API `GET/PUT libraries/{id}/inbox-rules`) and in a folder
library of ThixPhoto (`.thixphoto/inbox-rules.json`, written atomically like the manifest):

```json
{
  "version": 1,
  "rules": [
    { "name": "", "enabled": true, "when": { "kinds": ["screenshots"] }, "then": "suggest" },
    { "name": "Kassenzettel", "enabled": true, "when": { "sources": ["WhatsApp"], "aspects": ["tall"] }, "then": "discard" },
    { "name": "", "enabled": true, "when": { "cameras": ["Nokia"], "from": "2009-01-01", "to": "2011-12-31" }, "then": "reject" }
  ]
}
```

- **`when`** – every condition named must fit; a list fits when one of its entries fits; at least one condition (a rule without one is refused):
  - `kinds`: MatPhoto's type kinds of Explore – `videos`, `screenshots`, `selfies`, `panoramas`, `live`, `animated`, `raw`, `nodate` (only the date
    of the file), `noplace` (a photo without a place, no screenshot). An app that cannot tell a kind (ThixPhoto has no selfies, panoramas, Live Photos,
    animations) lets that entry fit nothing.
  - `sources`: words of the folder the file came from, compared without the case – the folder of an upload (`WhatsApp Images`), the folder of a phone's backup
    (`Imports/Backup Anna iPhone/…`), the folder of a card (`DCIM/100CANON`).
  - `cameras`: words of the camera model, without the case; a file without a camera model fits none.
  - `aspects`: the ratio of width to height as shown – `square` 0.9 … 1/0.9, `portrait` below 0.9, `landscape` above 1/0.9, `tall` 1:2 and taller (a
    phone's screenshot, a receipt), `wide` 2:1 and wider. A file of unknown size fits none.
  - `from`, `to`: the day it was taken (`YYYY-MM-DD`, inclusive); a file whose date is only that of the file fits none.
- **`then`**: `suggest` (into *Aufräumen?*, the person decides), `reject` (the file's fate *Ablehnen*), `discard` (its fate *Verwerfen*).
- `name` (at most 100 characters) is the reason the review shows; empty: the app says the conditions ("Bildschirmfotos · aus „WhatsApp“"). `enabled` false
  keeps a rule without applying it.
- Applied in order, the first enabled rule that fits wins. At most 50 rules, 20 entries a list, 100 characters a text. Unknown properties are left alone (a
  later version may add some). **No rules of its own** (no file, `null` in the database) means the default: `[{ "when": { "kinds": ["screenshots"] },
  "then": "suggest" }]`; an empty list means none.
- Who changes them: in MatPhoto an Editor of the library or an administrator (web: *Import → Regeln des Eingangs*, linked from the tab Import of a storage and
  from *Aufräumen?*; API: `PUT`), in ThixPhoto whoever may write the library (*Bibliothek bearbeiten → Import*).

### The fates in the review

- A **group** has a fate: *Importieren*, *Importieren, aber ablehnen*, *Verwerfen*, or it is switched off (*Auslassen*). A **file** may have a fate of its own
  (`null`: as its group) – given in the viewer of the review (X rejects, Delete discards, U takes it away) or by a rule.
- **Ablehnen**: the file goes into its album as every file does and its sidecar gets the flag reject with `thixphoto:RejectedAt` = the moment of the run.
- **Verwerfen**: a file the import would move (an import folder, a phone's backup, a folder moved or sorted in place) goes into the trash of its storage
  (MatPhoto: `.matphoto-trash/<stamp>/…`; ThixPhoto: the trash of the system, with its sidecars, when it moves the card; copying leaves it there) and a phone never uploads it
  again (MatPhoto: its backup item is `discarded`); a file that is copied (a card) is just not imported. A discarded file acts whether its group is switched
  on or not.
- **Aufräumen?** (folded, above the duplicates): every file of a group a rule fits, by reason, with what the rule does; *Alle verwerfen*, *Alle ablehnen*,
  *Alle behalten* set the fate of all of them; a file taken back out (*Behalten*, `dismissed`) leaves the group and is imported as its group says – the
  counter-example of step 4.
- **The automatic sorting** (MatPhoto's of a phone) takes the fates as the rules gave them: a rule that rejects or discards acts by itself, one that suggests
  does not (the file is imported as usual). The history says how many files were rejected and discarded.
- The rules applied are kept with the import (MatPhoto: `ImportSession.InboxRules`), so its reasons stay what they were when the library's rules change.

### In MatPhoto's web

![Aufräumen? in the review: receipts discarded by a rule, screenshots suggested](images/inbox-main-import-cleanup.png)

![The fate of one photo in the viewer of the review](images/inbox-main-import-viewer-fate.png)

![The rules of the inbox of a library](images/inbox-main-inbox-rules.png)

![The import done: rejected and discarded counted](images/inbox-main-import-done-fates.png)

![Aufräumen? on a phone, dark](images/inbox-mobile-import-cleanup-dark.png)

## Step 4 – the image model

### The model: SigLIP 2 base (10.12.2026)

A first pair – CLIP ViT-B/32 int8 for pictures with the multilingual text encoder of sentence-transformers – was built and went live, then a test on the
real library ([INBOX-MODEL-TEST.md](INBOX-MODEL-TEST.md)) replaced it the same day: its "Inhalt" fitted large parts of a library that held none of the word
(116 of 3,396 photos for *Zähler*, none a meter), and its thresholds found few alike photos. **Now: Google's SigLIP 2 base patch16-224** (Apache 2.0; the
ONNX of onnx-community, revision `dedd1e35`): the picture model in fp16 (186 MB, the same embeddings as fp32, 0.3 s a photo on ve-docker-2, about 0.7 GB
while it runs), the text model in q4f16 (443 MB, cosine 0.996 to fp32, loaded only to embed a rule's words and let go a minute after), Gemma's SentencePiece
(4 MB) – 768 numbers. The picture is squashed to 224 × 224 (no crop), its values −1 … 1; a word is lower-cased, ends with Gemma's end token and is padded
with 0 to 64 tokens (SigLIP pools the last one). MobileCLIP is left out (research licence), so is jina-clip-v2 (non-commercial). Every embedding carries the
model it was made by (MatPhoto: `Media.EmbeddingModel`); a swap makes them again (the migration `ImageModelSiglip2` emptied CLIP's).

### How it decides

- **"Ähnlich wie abgelehnte Fotos"** (`when.similar`: `loose` 0.78, `normal` 0.82, `strict` 0.86 – SigLIP 2's; two unrelated photos have 0.57): the cosine of the file to the nearest example reaches
  the threshold and is higher than to the nearest counter-example. Examples: the photos of the library with the flag reject and the files of its imports
  that were discarded (each with its embedding, the newest 2000); counter-examples: the files taken back out of *Aufräumen?*.
- **"Inhalt"** (`when.contents`: words): SigLIP's own probability that the picture shows the word, `1 / (1 + exp(−(112.68 · cos − 16.772)))`, at least
  0.1 (the test: exactly the 7 meters of 3,396 photos for *Zähler*). It is cautious: a German word reaches less than its English "a photo of a …" (a
  waterfall: 0.02 against 0.3) – a rule fits few files, and those it fits show the word.
- **Per library, off by default** (MatPhoto: `Storage.ImageModel`, the page Regeln des Eingangs and `PUT inbox-rules { imageModel }`; ThixPhoto:
  Bibliothek bearbeiten › Import, on this computer – its files are downloaded then –, `DisableAi` stops it). Without it – or without the model's files – a rule of the image model fits no file; the
  other conditions of the rule are not enough on their own.
- MatPhoto looks at every photo of such a library once (from the preview of its cache, newest first, two threads) and at the files of an import at
  its analysis; ThixPhoto at the files of its import and, for "ähnlich", at the rejected photos of a folder library. ThixPhoto keeps no counter-examples
  (its review is not kept), and for a MatPhoto library it decides only "Inhalt" (MatPhoto's examples stay on the server).

## Decisions

- **"Abgelehnt" is the mark of a throwaway photo** (decided 9.12.2026): one gesture, Lightroom understands it. A photo culled with *Abgelehnt* in Lightroom
  leaves the timeline too – that is what Lightroom's reject means as well.
- The timer is **off** by default.
- MatPhoto's web shows *Abgelehnt* below *Duplikate* (built 9.12.2026) and *Papierkorb* below it (23.12.2026). X in the web's viewer always rejects (Lightroom's key;
  before it switched the reject off again), U takes the flag away; in the grid P, X and U act on the selection or the tile with the focus (X selected a tile before).
- The image model is SigLIP 2 base (the user, 10.12.2026, after [INBOX-MODEL-TEST.md](INBOX-MODEL-TEST.md)); the first pair (CLIP) was swapped the same day.
