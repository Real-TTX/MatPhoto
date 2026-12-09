# Throwaway photos and the rules of the inbox – concept

> Status: **approved as written** (9.12.2026): "Abgelehnt" is the mark of a throwaway photo, the timer is off by default. Concerns MatPhoto, ThixPhoto and
> MatMobile together. Nothing built yet; the image model of step 4 is chosen by a test first.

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
- **MatMobile's backup** chooses all photos or albums, videos yes/no, screenshots yes/no, from a date. It fetches without `includeHiddenAssets`: **photos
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

## Decisions

- **"Abgelehnt" is the mark of a throwaway photo** (decided 9.12.2026): one gesture, Lightroom understands it. A photo culled with *Abgelehnt* in Lightroom
  leaves the timeline too – that is what Lightroom's reject means as well.
- The timer is **off** by default.
- Open: the image model (size versus quality on the CPU of ve-docker-2 and a laptop) – a test with the photos of the library before step 4.
