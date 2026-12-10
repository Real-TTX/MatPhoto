# The image model of the inbox – the test before step 4

> Test of 10.12.2026 for the open decision of [INBOX-RULES.md](INBOX-RULES.md): which small image + text model (ONNX, CPU) serves "ähnlich wie abgelehnte
> Fotos" (picture against picture) and "Inhalt (AI)" (word against picture) in MatPhoto's server and in ThixPhoto, how fast it is on ve-docker-2 and on a
> laptop, and what it costs. It includes the model pair the branch `feature/image-model` already uses.

## Recommendation

**One model for both apps and both rules: Google's SigLIP 2 base (patch 16, 224 px), Apache 2.0**: the picture model in fp16 and the text model in
q4f16 (or fp16), from `onnx-community/siglip2-base-patch16-224-ONNX`. **Swap the pair of `feature/image-model`** (OpenAI's CLIP ViT-B/32 int8 with the
multilingual DistilBERT text model of sentence-transformers) before it goes to dev.

- **"Inhalt" is where CLIP fails.** On the library, the branch's rule (the word against six neutral German captions, softmax ×100, p ≥ 0.5) fits
  116 of 3,396 photos for *Zähler*. In a random 20 of those 116 there is no meter, and in CLIP's top 20 for *Zähler* there is none either. Its fits are
  screenshots, text and dark or blurred photos. The rule would also fit 203 photos for *Kassenzettel*, 164 for *Dokument* and 410 for *Bildschirmfoto*.
  A rule that rejects or discards cannot work like that.
  - SigLIP 2's top 20 for the German word *Zähler* starts with seven real meters (electricity and gas), followed by meter cabinets and displays.
  - SigLIP 2 gives its own calibrated probability (sigmoid loss, no neutral captions needed). At p ≥ 0.1 it fits exactly those 7 photos.
  - Its top 20 for *Bildschirmfoto* are all screenshots, against about 15 of 20 for CLIP B/32 with the multilingual text model.
- **"Ähnlich" is better too.** At precision 1.0 SigLIP 2 finds 63 % of the examples with every example known, against 39 % for CLIP. The branch's
  thresholds 0.86 / 0.90 / 0.93 are far too strict for CLIP: they find only 24 / 13 / 13 % (with 5 examples 11 / 7 / 7 %).
- **German works.** The top 20 of a German word and of its English "a photo of a …" share 40 % with SigLIP 2, against 10 % with CLIP alone. CLIP with
  the multilingual text model also reaches 39 % on average, but it misses *Zähler*, *Heizung* and *Typenschild* completely (overlap 0).
- **The price:**
  - **Speed:** 0.29 s a photo on ve-docker-2 against 0.10 s for CLIP. A backfill of the library (3,396 photos) takes 16.5 min against 6.
  - **Memory:** about 0.7 GB of peak memory while embedding, against 0.2 GB.
  - **Download:** about 633 MB against 227 MB. The text model alone is 443 MB, because Gemma's vocabulary has 256,000 words.
  - **Embeddings:** 768 numbers instead of 512.
- **Do not use the int8 files of SigLIP 2.** They change the picture embeddings far too much (cosine 0.81–0.88 to fp32), and the agreement between German
  and English halves (0.40 → 0.21). fp16 is identical to fp32 (cosine 1.000) at half the download.

What the swap costs is under [What step 4 needs](#what-step-4-needs).

## What was tested

**Data:** the real library of photo.schmoldt.it, read-only on ve-docker-2 in a throwaway `mcr.microsoft.com/dotnet/sdk:10.0` container.
- The photos were MatPhoto's preview JPEGs from the cache of the data volume, mounted `:ro`. The database was only read, through `SELECT`s.
- The set had 3,396 different photos:
  - 2,974 of the library: camera photos from 2006 to 2015, holidays mostly;
  - 422 of the iPhone's backup that wait in the import (Sep to Dec 2026).
- No photo, embedding or file name left the machine. Only the contact sheets did (see below).

**Labels:** there are **no rejected photos** yet (`Flag`/`RejectedAt`: 0), so the tests use the traits MatPhoto recognised as labels:
- 14 screenshots (PNG at the iPhone's screen size);
- 5 selfies;
- 19 panoramas.

The library holds many more screenshots without the trait (JPEGs of messengers, among others). This has two effects:
- **Every precision below is a lower bound**: some "false" suggestions are screenshots.
- The P@20 of the text query *Bildschirmfoto* against the trait is useless as a measure (SigLIP 2: 0 by the trait, 20/20 by eye). The text queries were
  judged with contact sheets instead.

**Candidates** (official repositories or the well-known ONNX exports, each file checked against its SHA-256 = Hugging Face's LFS hash):

| Model | Source (revision) | Licence | Dim. | Multilingual |
| --- | --- | --- | --- | --- |
| CLIP ViT-B/32 (OpenAI) | `Xenova/clip-vit-base-patch32` @6b7c5237 | MIT | 512 | no (English) |
| CLIP ViT-B/32 + multilingual text (the branch's pair) | the above + `sentence-transformers/clip-ViT-B-32-multilingual-v1` @58edf8ca | MIT + Apache 2.0 | 512 | yes (text only) |
| MobileCLIP S0 / S2 (Apple) | `Xenova/mobileclip_s0` @757d59c9, `Xenova/mobileclip_s2` @0c311c62 | **Apple ML Research licence: research only** (current LICENSE_MODELS and HF card `apple-amlr`); unusable in the apps | 512 | no |
| **SigLIP 2 B/16-224 (Google)** | `onnx-community/siglip2-base-patch16-224-ONNX` @dedd1e35 | **Apache 2.0** | 768 | yes |

Left out:
- jina-clip-v2: CC BY-NC 4.0, not for the apps, and 3.4 GB.
- MobileCLIP 2: research licence.
- nomic-embed-vision: its text side is English only.

### Files, sizes, SHA-256

| File | Bytes | SHA-256 |
| --- | ---: | --- |
| clip `onnx/vision_model.onnx` (fp32) | 351,685,709 | fd6e1402a588279d1723c7534d4bcba5bc0b14b47dfab0e46f8c47b8270d7d40 |
| clip `onnx/vision_model_int8.onnx` (the branch's) | 88,648,877 | 0ab0c1b3ace708e539633af1744d5a95247fe4e14d3e08ff197ef82a6cb9bd93 |
| clip `onnx/vision_model_quantized.onnx` (uint8) | 89,117,001 | 583fd1110a514667812fee7d684952aaf82a99b959760c8d7dca7e0ab9839299 |
| clip `onnx/text_model.onnx` | 254,058,553 | 3f6571f5bad13a97c469c1622e1cfc4d9aef78b79fdbfcff804ca357bfada8cc |
| clip `onnx/text_model_quantized.onnx` | 64,504,507 | 73baab855d406190da9faa498cfedf65f15cf309f4cc7385b7b032e6d08e5c3a |
| clip `vocab.json` / `merges.txt` | 862,328 / 524,619 | 5047b556… / 9fd691f7… |
| multilingual `onnx/model.onnx` (fp32) | 539,049,415 | ca09969eb6e0f36fb1622654d1b47ac2025f576794f48b249a50b78d4b70373f |
| multilingual `onnx/model_quint8_avx2.onnx` (the branch's) | 135,377,779 | fbc8fbeaa5237d96bd1bf430057c70d34de8334a463e933a5faa305f6caeed9c |
| multilingual `2_Dense/model.safetensors` / `vocab.txt` | 1,572,984 / 995,526 | d12568dc… / fe0fda7c… |
| mobileclip_s0 `vision_model.onnx` / `text_model.onnx` | 45,543,630 / 169,807,789 | 17d3c037… / f6e9bd57… |
| mobileclip_s2 `vision_model.onnx` / `text_model.onnx` | 143,020,962 / 253,894,023 | d28b92d7… / ff82e945… |
| **siglip2 `onnx/vision_model_fp16.onnx`** | **186,039,516** | **a1959f7bd3993a607e48839f6d01e25b876fe76afda301b028b78eef68aabd95** |
| siglip2 `onnx/vision_model.onnx` (fp32) | 371,807,752 | c0573e3f4140c3a7c4e9cc5912bd6b26a033b46a6a8e8af26cbea262b163bcad |
| siglip2 `onnx/vision_model_q4.onnx` | 63,267,466 | 03e61be280fb24114facd87a1e1e6b2b654aad49845686da2f930c72740914aa |
| siglip2 `onnx/vision_model_quantized.onnx` / `_int8` (do not use) | 94,553,333 | 5f2b401c… / 0dd31785… |
| **siglip2 `onnx/text_model_q4f16.onnx`** | **442,779,433** | **596e67924c3d4b15d30f7532d892da13cfe26fbc229b4442a911bfce16498154** |
| siglip2 `onnx/text_model_fp16.onnx` | 564,862,230 | 711da56ada0a4aa11c7dd3320df741081a3cae4f0ae1b5e5c6d5b294738d0eb0 |
| siglip2 `onnx/text_model.onnx` (fp32) | 1,129,469,657 | baf12d941beabafafb14f7b4adb38dc15be18681b964a84410ec53d9d65e6293 |
| siglip2 `onnx/text_model_quantized.onnx` (int8) | 283,438,275 | 3a0603d3a00c05a80a6ded4743c16aaac7b1e62cdcc7e362e7ce418659b96400 |
| **siglip2 `tokenizer.model`** (Gemma SentencePiece) | **4,241,003** | **61a7b147390c64585d6c3543dd6fc636906c9af3865a5548f27f31aee1d4c8e2** |

Download URLs with the revision pinned: `https://huggingface.co/<repo>/resolve/<revision>/<file>`. The revisions are
`dedd1e35000301332db9d8d769b3c0f9d5af72ad` (siglip2), `6b7c523703ae26e39be4b03774966f8571c7f523` (clip) and `58edf8cada9e398793dca955574a48cbb7f18be2`
(multilingual).

**Faithfulness of the smaller files**: the mean cosine to the fp32 embedding of the same picture.

| Model | File | Measured on | Mean cosine (min) |
| --- | --- | --- | --- |
| CLIP | `int8` (the branch's) | the library | **0.980** (0.856) |
| CLIP | `quantized` | the library | 0.945 (0.739) |
| SigLIP 2 | `quantized` | the library | 0.814 (0.514) |
| SigLIP 2 | `int8` | 89 non-private pictures (screenshots of the docs) | 0.876 |
| SigLIP 2 | `q4` | 89 non-private pictures | 0.968 |
| SigLIP 2 | **`fp16`** | 89 non-private pictures | **1.000** |
| SigLIP 2 text | `fp16` | 30 queries | 1.000 |
| SigLIP 2 text | `q4f16` | 30 queries | **0.996** |
| SigLIP 2 text | `int8` / `uint8` | 30 queries | 0.963 |

## Speed and memory

The benchmark was a .NET 10 console:
- Microsoft.ML.OnnxRuntime 1.32.0 and Magick.NET-Q8 15.1.0, as in the apps.
- Threads like `FaceEngine`: `clamp(cores / 2, 1, 4)` = 4.
- The JPEG decoder scaled down by the hint `jpeg:size`.

**Per photo** means decode + preprocessing + inference of one preview. **Peak** is the peak working set of the process.

**ve-docker-2** (QEMU virtual CPU, 8 vCPUs, **only SSE4.2, no AVX/AVX2/FMA**, 7.8 GB RAM, about 3.4 GB available), all 3,396 previews:

| Picture model | File | Inference median | Per photo | Peak | Whole library |
| --- | --- | ---: | ---: | ---: | ---: |
| CLIP B/32 | fp32 | 69 ms | 103 ms | 664 MB | 5.8 min |
| CLIP B/32 | int8 (the branch's) | 63 ms | 105 ms | 201 MB | 6.0 min |
| CLIP B/32 | quantized | 54 ms | 89 ms | 204 MB | 5.0 min |
| MobileCLIP S0 | fp32 | 48 ms | 82 ms | 187 MB | 4.6 min |
| MobileCLIP S2 | fp32 | 147 ms | 183 ms | 355 MB | 10.3 min |
| MobileCLIP S2 | int8 (40 previews) | 317 ms | 370 ms | 179 MB | – |
| **SigLIP 2** | fp32 | 260 ms | **291 ms** | 708 MB | **16.5 min** |
| **SigLIP 2** | fp16 (40 previews) | 277 ms | **315 ms** | 661 MB | – |
| SigLIP 2 | q4 (40 previews) | 315 ms | 350 ms | 199 MB | – |
| SigLIP 2 | quantized | 200 ms | 232 ms | 233 MB | 13.1 min |

**Text models on ve-docker-2**, per word, once per rule and then cached:

| Text model | File | Per word | Peak |
| --- | --- | ---: | ---: |
| CLIP | int8 | 43 ms | 182 MB |
| Multilingual | quint8 | 7 ms | 304 MB |
| SigLIP 2 | q4f16 | 139 ms | 928 MB |
| SigLIP 2 | fp16 | 88 ms | 1,058 MB |
| SigLIP 2 | int8 | 84 ms | 588 MB |

Load the text model only to embed a rule's words, keep the vectors and let it go.

The branch session measured 254 ms for CLIP on ve-docker-2 with two threads. With the four threads of the face engine it is 105 ms.

**pc-terminal** (AMD Ryzen 9 7940HX, a laptop CPU), synthetic 2048 × 1536 JPEGs (the content does not change the time), 4 threads (1 thread):

| Picture model | File | Per photo | Inference | Peak |
| --- | --- | ---: | ---: | ---: |
| CLIP B/32 | fp32 | 63 ms (90) | 41 ms | 426 MB |
| CLIP B/32 | int8 (the branch's) | 31 ms (63) | 15 ms | 165 MB |
| MobileCLIP S0 | fp32 | 40 ms (59) | 12 ms | 139 MB |
| MobileCLIP S2 | fp32 | 53 ms (154) | 35 ms | 314 MB |
| **SigLIP 2** | fp32 | **114 ms (322)** | 75 ms | 454 MB |
| **SigLIP 2** | fp16 | – | 77 ms | 597 MB |
| SigLIP 2 | quantized | 66 ms (203) | 51 ms | 193 MB |

- The int8 files of MobileCLIP are slower than fp32 (ConvInteger): 93 / 234 ms.
- Text on pc-terminal: SigLIP 2 q4f16 30 ms a word, fp16 29 ms, fp32 27 ms (1.9 GB peak); multilingual quint8 2 ms.
- A laptop needs about 0.1–0.3 s a photo with SigLIP 2, so an import of 1,000 photos takes 2–5 minutes in the background.

**Tip for ve-docker-2:** its VM shows the CPU as "QEMU Virtual CPU" without AVX. A CPU type `host` in Proxmox would probably make ONNX Runtime (faces and
this model) two to four times faster. Not changed, only noticed.

## Quality

### (b) "Inhalt (AI)": word against picture

The queries:
- *Zähler, Heizung, Typenschild, Kassenzettel, Pflanze, Bildschirmfoto, Whiteboard, Dokument*, plus *Selfie* and *Panorama* as controls;
- each in German as the bare word (`de`), in English as the bare word (`en`) and as "a photo of a …." (`enp`).

**Judged by eye on five contact sheets** (the rest is for the user, see [Contact sheets](#contact-sheets)):

| Sheet | Precision of the top 20 |
| --- | --- |
| SigLIP 2, *Bildschirmfoto* (de), top 20 | 20/20 screenshots |
| CLIP B/32 + multilingual (fp32), *Bildschirmfoto* (de), top 20 | about 15/20 |
| SigLIP 2, *Zähler* (de), top 20 | 7 meters in the first 7 places; with meter cabinets and displays about 12/20 |
| The branch's pair, *Zähler* (de), top 20 | 0/20: rocks, trees, faces |
| The branch's rule "Inhalt", *Zähler* (de), random 20 of its 116 fits | 0/20 meters: screenshots, text, a traffic light |

**Agreement of German and English**: how many of the top 20 of the German word are also in the top 20 of "a photo of a …" (`de↔enp`), and of the English word
(`en↔enp`). The mean is over the eight words.

| Model | Zähler | Heizung | Typenschild | Kassenzettel | Pflanze | Bildschirmfoto | Whiteboard | Dokument | Mean de↔enp |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | ---: |
| CLIP B/32 | 0/19 | 0/15 | 1/15 | 0/10 | 1/15 | 0/7 | 14/14 | 0/10 | 0.10 |
| CLIP + multilingual (fp32) | 0/19 | 0/16 | 1/2 | 10/16 | 15/15 | 12/9 | 12/14 | 12/11 | 0.39 |
| the branch's pair (int8 + quint8) | 0/17 | 0/15 | 0/3 | 9/13 | 18/15 | 13/8 | 10/11 | 12/10 | 0.39 |
| MobileCLIP S0 | 0/17 | 0/13 | 5/17 | 0/17 | 9/17 | 6/5 | 14/14 | 0/9 | 0.21 |
| MobileCLIP S2 | 0/19 | 0/15 | 6/18 | 2/16 | 10/16 | 1/3 | 13/13 | 0/10 | 0.20 |
| **SigLIP 2 (fp32)** | **9/19** | 3/12 | **8/18** | 9/17 | 11/17 | 6/5 | 12/12 | 6/13 | **0.40** |
| SigLIP 2 quantized | 1/19 | 4/11 | 0/16 | 2/18 | 6/11 | 1/4 | 14/14 | 5/12 | 0.21 |

**How many photos a rule would fit** (of 3,396; the German word):

| Word | Branch rule, branch pair | Branch rule, SigLIP 2 | SigLIP 2's own p ≥ 0.1 | SigLIP 2's own p ≥ 0.5 |
| --- | ---: | ---: | ---: | ---: |
| Zähler | 116 | 56 | **7** (the 7 meters) | 2 |
| Heizung | 34 | 42 | 2 | 0 |
| Typenschild | 71 | 94 | 2 | 0 |
| Kassenzettel | 203 | 21 | 0 | 0 |
| Pflanze | 66 | 71 | 1 | 0 |
| Bildschirmfoto | 410 (12 of the 14 labelled) | 333 (14 of 14) | 70 (5 of 14) | 17 |
| Whiteboard | 66 | 19 | 4 | 2 |
| Dokument | 164 | 86 | 3 | 0 |

The branch's softmax against neutral captions makes every word fit something: whatever looks least like "people, landscape, animal, building, food". The
library has almost no receipts or whiteboards, so most of those fits are wrong. SigLIP's sigmoid probability is calibrated per pair: it fits little, and what it
fits matches the word.

The recall of p ≥ 0.1 is not known (there are no labels). For a rule that suggests, p ≥ 0.02 (cosine ≥ 0.114) is the looser choice.

### (a) "Ähnlich wie abgelehnte Fotos": picture against picture

The rule, as on the branch: the cosine to the **nearest example ≥ T** and **nearer than the nearest counter-example**.

- **Leave one out:** every labelled photo is judged against the other examples of its set.
- **Counter-examples:** the 10 normal photos closest to the examples in a first round, as if the person had taken them back out of *Aufräumen?*.
- **Examples:** "all" = every other photo of the set; "5" = only 5 examples, the mean of 20 draws.
- **Sets:** 14 screenshots, 5 selfies, 19 panoramas; "pooled" sums the three.
- Precision is a lower bound (see [Labels](#what-was-tested)).

| Model | T | Pooled, all: P / R | Pooled, 5: P / R | Screenshots, all: R |
| --- | --- | --- | --- | --- |
| **SigLIP 2 (fp32 = fp16)** | 0.78 *locker* | 0.77 / 0.71 | 0.95 / 0.38 | 0.79 |
| | **0.82 *normal*** | **1.00 / 0.63** | **1.00 / 0.33** | 0.79 |
| | 0.86 *streng* | 1.00 / 0.45 | 1.00 / 0.20 | 0.57 |
| CLIP B/32 int8 (the branch's) | 0.76 | 0.84 / 0.55 | 0.93 / 0.22 | 0.57 |
| | 0.80 | 1.00 / 0.39 | 1.00 / 0.14 | 0.50 |
| | 0.86 (the branch's *locker*) | 1.00 / 0.24 | 1.00 / 0.11 | 0.36 |
| | 0.90 (the branch's *normal*) | 1.00 / 0.13 | 1.00 / 0.07 | 0.21 |
| | 0.93 (the branch's *streng*) | 1.00 / 0.13 | 1.00 / 0.07 | 0.21 |
| CLIP B/32 fp32 | 0.78 | 1.00 / 0.47 | 0.98 / 0.20 | 0.57 |
| MobileCLIP S2 | 0.70 | 1.00 / 0.39 | 1.00 / 0.15 | 0.50 |

The typical cosine of two unrelated photos (median of random pairs; 99th percentile in brackets):

| Model | Median (99th percentile) |
| --- | --- |
| SigLIP 2 | 0.57 (0.85) |
| CLIP | 0.51 (0.83) |
| MobileCLIP | 0.22 (0.72) |

So a threshold belongs to its model and must change with it.

**Proposed thresholds with SigLIP 2:** *locker* 0.78, *normal* 0.82, *streng* 0.86. **If CLIP stays:** 0.76 / 0.80 / 0.84 instead of 0.86 / 0.90 / 0.93.

## The fallback and MatAi

**ThixPhoto's text embeddings of AI descriptions** were skipped, because they are not trivially available:
- MatPhoto's library has no descriptions (0 photos with a title, caption or keywords).
- ThixPhoto's descriptions live in the local index of a computer, not for this library.
- Making them needs a vision model for every photo, and the photos may not leave ve-docker-2.

**MatAi** (ai.rltx.de, its database read from a copy, nothing changed, no key made):
- **The live MatAi has no local route.** Its only profile is a ChatGPT account (cloud). The virtual models `vision` and `embed` exist but have **no route**;
  `default` and `fast` go to the ChatGPT account. So through the live MatAi no private photo may go anywhere.
- **The same API was tested against the local Ollama on pc-terminal** (gemma3 4B Q4_K_M, embeddinggemma), with non-private pictures only:

  | Request | Time |
  | --- | --- |
  | "Does it show Zähler, Heizung, …? JSON list" | 7–9 s a picture (330 prompt tokens) |
  | One-sentence description | 9–12 s a picture |
  | embeddinggemma of the description | 0.03 s |

  - **That is 100 to 300 times slower than an image embedding.** A phone's 100 photos would take 15 minutes instead of 30 seconds.
  - On abstract noise pictures the model answered *Pflanze* and *Whiteboard*: a yes/no list makes false positives too.
  - **ve-docker-2 cannot host gemma3 4B beside its stacks:** about 3.4 GB of free RAM and no AVX.
- **For true image embeddings MatAi would need a new kind of model:**
  - OpenAI's `/v1/embeddings`, and so MatAi's `embed`, take text only.
  - Ollama has no image embedding API.
  - MatAi would have to run the same ONNX model itself, with no gain over running it in the app.
- **Advice:** keep the embeddings in the apps, like the faces. MatAi with a local `vision` route (Ollama on pc-terminal or the NAS) could later write
  descriptions as a slow extra, never through a cloud profile.

## What step 4 needs

### With SigLIP 2, in both apps

- **Files** (pinned revision `dedd1e35…`, downloaded on demand and checked like the face models):
  - `vision_model_fp16.onnx` (186 MB): the same embeddings as fp32 at half the download; ve-docker-2 315 ms a photo.
  - `text_model_q4f16.onnx` (443 MB): cosine 0.996 to fp32; `text_model_fp16.onnx`, 565 MB, is exact.
  - `tokenizer.model` (4 MB).
  - Together 633 MB. "Ähnlich" alone needs only the picture model (186 MB). The text model can come when the first "Inhalt" rule is made.
- **Preprocessing:**
  - the preview (or any JPEG) with `jpeg:size` = 448 × 448, `AutoOrient`, RGB;
  - **resized to 224 × 224 without keeping the aspect** (bilinear, Magick `Triangle`), no crop;
  - `(x / 255 − 0.5) / 0.5`, CHW;
  - input `pixel_values`, output `pooler_output` (768), normalised.
- **Tokenizer:** Microsoft.ML.Tokenizers 2.0.1, `LlamaTokenizer.Create(tokenizer.model, addBeginOfSentence: false, addEndOfSentence: true)`.
  - The text is lower-cased, then padded with 0 to **64** tokens; the padding matters, because SigLIP pools the last position.
  - Input `input_ids` only; output `pooler_output` (768).
  - About 20 lines.
- **"Ähnlich":** *locker* 0.78, *normal* 0.82, *streng* 0.86, plus "nearer than the nearest counter-example".
- **"Inhalt":** SigLIP's own probability `p = 1 / (1 + exp(−(112.68 · cos − 16.772)))`, with no neutral captions. The scale and bias are
  `exp(logit_scale)` and `logit_bias` of `google/siglip2-base-patch16-224`.
  - A word fits at **p ≥ 0.1** (cos ≥ 0.129).
  - p ≥ 0.02 (cos ≥ 0.114) if a rule only suggests.
  - The bare word, German or English, lower-cased; no template needed.
- **Index columns:**
  - 768 float32 (3 KB a photo; half precision 1.5 KB) instead of 512;
  - **a column with the model's name** (e.g. `siglip2-b16-224`), so that a later swap knows what to compute again;
  - the backfill of the library: 16.5 minutes on ve-docker-2.

### What the swap costs on `feature/image-model`

- `ImageModel.cs` in both apps: the preprocessing, SentencePiece instead of WordPiece + dense layer, output `pooler_output`.
- 4 files and hashes become 3: `scripts/models.js`, the `Dockerfile` and ThixPhoto's `ImageModels`.
- `InboxContext`:
  - the thresholds;
  - "Inhalt" as a sigmoid instead of six neutral captions (drop `Neutral`).
- The migration: 768 instead of 512, plus the model's name.
- A larger download in the app: 633 MB instead of 227 MB.

### If CLIP stays anyway

- Lower the thresholds to 0.76 / 0.80 / 0.84.
- Do **not** offer "Inhalt" with this pair. It fits large parts of a library that holds none of the word, and the German words *Zähler*, *Heizung* and
  *Typenschild* find nothing.

### Tokenizers in general

Microsoft.ML.Tokenizers covers all three:
- **CLIP:** `BpeTokenizer` with `ByteLevel = true`, `EndOfWordSuffix = "</w>"`, `LowerCaseNormalizer`, `PreTokenizer.CreateWordOrPunctuation()`. It gives the
  same ids as a reference BPE of CLIP for every test phrase, umlauts included.
- **The multilingual text model:** `BertTokenizer` (cased).
- **Gemma (SigLIP 2):** `LlamaTokenizer`.
- **MobileCLIP** pads with 0 (`!`), not with `<|endoftext|>`: its text encoder is not causal everywhere. Padding with 49407 broke it.

## Contact sheets

- **Where:** `C:\Users\Matthias\Desktop\Development\MatPhoto-model-test\sheets\`, 116 JPEGs (9.4 MB). They are not in Git.
- **Layout:** each sheet holds 20 thumbnails with rank and score.
- **Names:** `<model>__<word>__<lang>.jpg`.
  - The models: `siglip2-b16`, `mlclip-b32-int8s` (the branch's pair), `clip-b32`, `mclip-s2`.
  - The languages: `de` = the German word, `enp` = "a photo of a …".
  - `…__de-fits.jpg` and `…__enp-fits.jpg` are a random 20 of what the branch's rule "Inhalt" fits.
  - `siglip2-b16__…-sig.jpg` are a random 20 of what SigLIP's p ≥ 0.1 fits; a word with no fit has no sheet.
- **Judging:** count per sheet how many tiles show the word. Five of them were looked at for this report.

## Clean-up

On ve-docker-2 these were removed: the container `inbox-model-test`, the work folder `~/inbox-model-test` (models, embeddings, sheets, a font) and the
NuGet cache inside the container. The image `mcr.microsoft.com/dotnet/sdk:10.0` stays (shared). **No model is kept on ve-docker-2:** all of them come again
from the pinned URLs above. The library and the database were only read.
