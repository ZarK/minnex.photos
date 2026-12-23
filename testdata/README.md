# Minnex.Photos Test Data

`testdata/` contains the source registry, attribution artifacts, manifests,
corpora, fixtures, and expected outputs used by the shared E2E harness.

The checked-in source of truth for upstream datasets is
`testdata/sources/sources.yaml`. Validate changes with:

```bash
python3 scripts/testdata/validate-sources.py
```

## Approved Source Policy

Positive corpus media must be real photographic, animated, or video content.
Empty files, corrupt files, truncated files, generated color blocks, and other
synthetic artifacts are allowed only in the negative corpus or low-level unit
tests.

Approved sources must satisfy these rules:

- They provide real media bytes or deterministic derived-real media from real
  media.
- They can be downloaded or selected reproducibly by test media setup scripts.
- Every selected item can record source URL or landing URL, dataset name,
  license, attribution, citation key, redistribution policy, and SHA-256.
- Any source with biometric data, research-video terms, or other gated use
  requires an explicit setup flag before materialization.
- Normal test execution must run offline; network access belongs only in setup
  and update commands.

## Offline Test Environment

`setup-testdata.py` records the environment that normal API, IPC, and UI tests
must use in each profile's `.setup-state.json`:

```bash
MINNEX_TESTDATA_ROOT=/absolute/path/to/testdata/corpora/<profile>
MINNEX_TOOL_MODE=fixture
MINNEX_DISABLE_NETWORK=1
```

When `MINNEX_DISABLE_NETWORK=1` is present, test-data tooling refuses network
downloads so accidental upstream fetches fail immediately. Local `file://` setup
inputs remain allowed for deterministic validation and fixture tests.

Tests launch the engine through the test host,
`sidecar/Minnex.Photos.Sidecar.TestHost`. With `MINNEX_TOOL_MODE=fixture` it must
also get `MINNEX_TOOL_FIXTURE_ROOT` pointing at `testdata/fixtures`, so the
fixture-backed exiftool/ffprobe adapters resolve recorded tool output by media
SHA-256; `MINNEX_ENABLE_REFERENCE_STAGES=1` adds the reference stages, and
`MINNEX_PROCESSING_PROFILE` is the profile the engine reports. The engine the app
launches reads none of these: it always uses the real local tools and the
production stages.

## Local Media Toolchain Setup

Corpus setup and fixture refresh commands use real local media tools before
normal offline fixture-mode tests consume the materialized files. Install the
toolchain once on a development machine, then verify it with:

```bash
python3 scripts/testdata/doctor-media-tools.py
```

Windows with Scoop:

```powershell
scoop install exiftool ffmpeg imagemagick libvips libwebp libavif
```

macOS with Homebrew:

```bash
brew install exiftool ffmpeg imagemagick vips webp libavif
```

Ubuntu/Linux CI:

```bash
sudo apt-get update
sudo apt-get install -y --no-install-recommends libimage-exiftool-perl ffmpeg imagemagick libvips-tools webp libavif-bin
```

`setup-testdata.py`, `materialize-derived-media.py`, and `refresh-fixtures.py`
all use the shared media-tool capability model. Missing tools fail before
downloads, conversions, fixture refreshes, or setup-state writes begin. The
successful setup state records the media tool versions that affect generated
fixtures and derived media.

The shared E2E harness exposes the same contract through
`setupCorpus(profile)` in `tests/e2e/harness/corpus-helper.ts`. The helper runs
`scripts/testdata/setup-testdata.py`, reads the selected profile manifest, and
returns a `CorpusHandle` containing the materialized corpus root, manifest paths,
manifest item IDs, and the environment variables that downstream API, IPC, and
UI tests must pass to the application under test.

## Source Selection Artifacts

Pinned source selections live under `testdata/selections/` and are validated by
matching scripts in `scripts/testdata/`. They record dataset IDs, source URLs,
licenses, attribution, byte hashes, and selector evidence before later corpus tasks
assemble full corpus manifests.

- `open_images_v7_standard.json` selects 20 Open Images V7 validation images for
  the Standard corpus: 10 with person evidence, 10 without human/person evidence,
  all with localized narratives, human-verified labels, object boxes, source
  attribution, and pinned SHA-256 values.
- `coco_2017_standard.json` selects 20 COCO 2017 `val2017` images for the
  Standard corpus with 68 distinct object categories, 100 captions, image-level
  license/provenance metadata, and pinned SHA-256 values.
- `raw_pixls_us_extended_formats.json` selects 31 CC0 raw.pixls.us camera
  originals for the Extended Formats corpus (with one documented per-file
  CC BY-NC-SA 4.0 exception for the local-download Mamiya ZD `.mef` sample).
  The selection covers 33 represented RAW extensions including `.ari`, `.iiq`,
  `.kdc`, `.mdc`, `.nrw`, `.ori`, `.sr2`, `.srf`, `.sti`, and `.x3f` plus Canon
  C-RAW/sRAW mode aliases; `cs1` is recorded as unavailable in the upstream
  raw.pixls.us repository.
- `inria_holidays_retrieval.json` selects INRIA Holidays same-scene groups and
  Copydays near-copy groups for duplicate and visual-similarity assertions.
- `stanford_mvs_retrieval.json` selects Stanford Mobile Visual Search
  query/reference groups for phone-camera retrieval, product, document,
  landmark, and video-frame assertions.
- `wikimedia_commons_standard.json` selects 8 Wikimedia Commons files for the
  Standard corpus: 5 animated GIFs and 3 WebM videos, all with Commons page IDs,
  per-file author/license attribution, Commons SHA-1 values, and pinned SHA-256
  hashes and byte sizes.
- `wikimedia_commons_extended_formats.json` selects 4 Wikimedia Commons files
  for the Extended Formats corpus: still WebP, animated WebP, APNG source media,
  and native-real OGV video with Commons page IDs, per-file attribution, Commons
  SHA-1 values, and pinned SHA-256 hashes and byte sizes.
- `pets_commons.json` selects 266 Wikimedia Commons pictures of 20 individual cats and dogs (10 each, 10 to 14
  pictures per animal) from the Commons categories of single named animals, for tests of finding animals in photos
  and of telling pets apart. Every file records its Commons file page, its licence and a SHA-256 and size of the
  stored bytes. The author of a file was not recorded: read it from the file page before a picture is shown or
  passed on. The download address is the Commons `Special:FilePath` address at a width of 1024, so the bytes it
  returns can differ from the pinned ones.
- `lfw_faces.json` selects 12 Labeled Faces in the Wild original JPEGs for the
  gated Faces corpus: 7 identities, including 5 multi-image identity groups and
  2 singleton identities. It pins archive members and SHA-256 values while
  keeping biometric image bytes out of the repository.
- The `extended-formats.manifest.json` includes editor/authoring native-real
  fixtures from pinned Krita and GIMP Git commits: KRA baseline, animation, and
  transparency probes; XCF legacy/mask/compositing probes; a Krita `.abr` brush
  set; and PSD group, mask, CMYK 16-bit, 32-bit depth, grayscale, indexed-color, and text-layer
  fixtures. These GPL-3.0-or-later source-tree files declare metadata-only vs
  image-decode support explicitly so editor formats do not overclaim normal photo
  thumbnail, AI, color, or face capabilities.
- The same manifest also includes one native-real GoPro RAW `.gpr` fixture from a
  pinned GoPro GPR SDK Git commit under Apache-2.0-or-MIT terms.
- The same manifest also includes one native-real Windows animated cursor `.ani`
  fixture from a pinned Capitaine Cursors Git commit under LGPL-3.0-or-later
  terms.
- The same manifest also includes native-real Radiance `.hdr` and OpenEXR `.exr`
  panoramas from official Poly Haven CC0 HDRI download URLs, plus a native-real
  MIT-licensed DICOM `.dcm` fixture from a pinned `pydicom` Git commit and
  deterministic derived-real `.ora`, `.eip`, `.cin`, `.dpx`, `.farbfeld`, `.ff`,
  `.j2c`, `.pcd`, `.qoi`, `.dvr-ms`, `.ismv`, `.ogm`, and `.wtv` samples.
- The same manifest also includes four codec-image native-real fixtures from
  pinned libheif and JPEG XL conformance Git commits: `.heic`, `.heif`, `.avif`,
  and `.jxl`.
- The same manifest deepens codec/raster capability profiles with pinned
  libheif, JPEG XL conformance, and TwelveMonkeys fixtures covering AVIF alpha
  and metadata, uncompressed/tiled HEIF, JPEG XL alpha/animation/CMYK/grayscale
  and progressive cases, WebP animation/lossless-alpha/ICC, TIFF/TIF CMYK,
  alpha, floating-point, GeoTIFF metadata, JPEG CMYK/grayscale/embedded
  thumbnails, and representative BMP/TGA/PCX/PCT/ICO/ICNS variants. These
  technical fixtures assert decode, metadata, dimensions, thumbnail/AI-resize
  eligibility, profile/bit-depth/alpha signals, and content hashing, but they do
  not claim stable AI object, scene, color, or face assertions.
- The same manifest also includes four long-tail raster/icon native-real
  fixtures from a pinned TwelveMonkeys ImageIO Git commit: `.cur`, `.ico`,
  `.icns`, and `.pcx`.
- The same manifest also includes eight long-tail raster/vector native-real
  fixtures from a pinned ImageMagick Git commit: `.bmp`, `.wbmp`, `.tga`,
  `.dcx`, `.jp2`, `.jpc`, `.svg`, and `.wmf`.
- The same manifest now includes long-tail native-real fixtures from
  pinned TwelveMonkeys and ImageMagick commits for `.dds`, `.sgi`, `.pict`,
  `.psb`, Netpbm `.pam`/`.pbm`/`.pgm`/`.ppm`/`.pnm`/`.pfm`, `.miff`, `.mng`,
  `.jng`, `.fpx`, `.fits`, `.xpm`, `.xbm`, `.wpg`, `.viff`, `.rle`, `.j2k`,
  `.jbig`, `.cgm`, `.eps`, `.ps`, `.tim`, `.avs`, `.dib`, and `.xwd`. These
  rows require manifest-backed magic/container detection so extension-renamed
  collision files cannot satisfy positive coverage.
- The same manifest also includes common-raster fixtures from John Burkardt's
  LGPL data files and ImageMagick's pinned Git fixtures: native-real `.jpg`,
  `.png`, and `.tiff`, plus derived-real extension aliases for `.jpeg`, `.jpe`,
  and `.tif`.
- The same manifest also includes Wikimedia Commons WebP/APNG fixtures:
  native-real still and animated `.webp` files, plus a derived-real `.apng`
  extension alias copied from a native-real animated PNG source served upstream
  with a `.png` filename.
- The same manifest also includes Wikimedia Commons video fixtures: native-real
  `.webm` and `.ogv` sources plus deterministic derived-real `.mkv`, `.3gp`,
  `.3g2`, `.mp4`, `.m4v`, `.mov`, `.qt`, `.avi`, `.mpg`, `.wmv`, and `.asf`
  outputs materialized with pinned FFmpeg commands.
  Video source coverage keeps those derived outputs bounded to container and ffprobe
  temporal metadata assertions; they are not evidence of native camera/provider
  behavior. Remaining temporal containers such as `.mts`, `.m2ts`, `.ts`,
  `.vob`, `.rm`, `.rmvb`, `.flv`, `.f4v`, `.f4p`, `.mxf`, and `.lrv` are
  recorded in `difficult_formats` with researched owner/provider intake paths until
  license-clear native-real media or source-clear deterministic recipes are
  promoted.
- The same manifest also includes LibreOffice, ImageMagick, and TwelveMonkeys
  native-real vector/metafile/PICT fixtures from pinned Git commits: EMF line,
  text, gradient, and embedded-raster/EMF+ cases; WMF text and embedded-DIB cases;
  SVG path/logo, gradient/transform, and viewBox/chart cases; PCT metadata and
  raster-decode cases; and PICT 16-bit, 32-bit, and QuickTime-compressed JPEG/PNG
  variants. Render-blocked rows stay metadata-only until a deterministic full
  renderer is introduced.

Validate the source selections with:

```bash
python3 scripts/testdata/select-openimages.py
python3 scripts/testdata/select-coco.py
python3 scripts/testdata/select-raw-pixls.py
python3 scripts/testdata/select-inria.py
python3 scripts/testdata/select-stanford-mvs.py
python3 scripts/testdata/select-wikimedia.py
python3 scripts/testdata/select-wikimedia.py --selection testdata/selections/wikimedia_commons_extended_formats.json
python3 scripts/testdata/select-lfw.py
python3 scripts/testdata/select-research-videos.py
```

Selectors validate offline by default. Their `--verify-downloads` modes may use
network access during explicit setup/update workflows only, and must fail closed
when `MINNEX_DISABLE_NETWORK=1` is set.

## Corpus Manifest Schema

Corpus manifests live under `testdata/manifests/*.manifest.json` and declare
their schema with:

```json
{
  "$schema": "corpus-manifest.schema.json"
}
```

The schema itself is checked in at
`testdata/manifests/corpus-manifest.schema.json`. It defines the structural
contract for corpus profile identity, per-item IDs and safe relative paths,
media classes, source/provenance fields, SHA-256 and byte-size pins, structured
capability expectations, item-level group references, and deterministic
`derived_real` conversion metadata. JSON Schema covers the reusable structural
contract; runtime validators still enforce document-wide rules such as unique
item IDs, case-insensitive path collisions, and `derived_from` references that
resolve to another item in the same manifest.

Every positive corpus item declares `expected.capabilities`. Each capability is
`required`, `allowed`, `not_applicable`, or `blocked`; required entries must
include concrete `source` and `assertion` text for downstream tests, while
blocked/non-applicable/allowed entries must explain why no stable assertion is
made. Legacy loose flags such as `expected.assertion_scopes`, `thumbnail`,
`fingerprint`, and `discovered` are intentionally rejected so later pipeline tests consume
one capability contract.

Sidecar items use `kind: sidecar` and `media_class: native_real`. They declare a
`fixture` object with `encoding` (`utf-8` or `base64`), deterministic `content`,
`sha256`, and `byte_size` instead of a `download` recipe. Setup materializes the
fixture bytes directly into the corpus tree, so sidecar files are reproducible
without network access and can be verified by SHA-256 like any other corpus item.
Sidecar visual/pixel capabilities (thumbnail, AI resize, perceptual hash, color,
object/scene, face) are `not_applicable` because sidecars do not contain
raster image data.

Generated scale-corpus clones record `expected.scale_template_item_id`,
`expected.scale_template_relative_path`, and
`expected.scale_template_expectation_ref`. The generated manifest stores each
template expectation once in `scale_template_expectations`, so large filesystem
scale runs preserve the real template capability contract without duplicating the
full `expected.capabilities` matrix on every generated item. Runtime validators
and the E2E harness resolve those references before downstream tests consume the
capability expectations; harness readers parse each shared template capability
matrix once and reuse it for generated clones. Generated filesystem scale
manifests include `scale_manifest_bounds` so large local runs record the compact
expectation byte count and duplicated template expectation bytes avoided. Use
`--scale-mode db` for the default 1M query/grid scale path; filesystem 1M runs
are local stress tests only.

Validate the schema artifact, checked-in manifest references, checked-in
manifest payloads, and document-wide item invariants with:

```bash
python3 scripts/testdata/validate-corpus-manifest-schema.py
```

## Format Coverage Contract

The complete media-format target matrix is checked in as
`testdata/manifests/format-coverage.json` and declared with:

```json
{
  "$schema": "format-coverage.schema.json"
}
```

Every supported extension from the target media matrix has exactly one state:
`covered_native_real`, `covered_derived_real`, `covered_negative_only`,
`blocked_external_source`, or `missing`. The contract is intentionally separate
from `*.manifest.json` corpus payloads so the corpus tracks complete format intent
before every `extended-formats` item is materialized. Rows marked
`blocked_external_source` are visible gated gaps; they do not grant positive
decode, metadata, thumbnail, or fingerprint assertions. Rows marked `missing`
are development-only and fail the normal corpus validation gate.

Each coverage row also declares the same `capabilities` matrix used by corpus
items. Positive coverage must be manifest-backed, and the row must summarize the
states from its `evidence.item_ids`; the validator fails stale summaries so
adding a new format item requires updating both the item-level expectation and
the aggregate format contract in the same change. RAW mode aliases such as
`.craw` and `.sraw` declare `evidence.mode_alias_of` while still pointing at the
manifest item whose capabilities they aggregate.

Editor, authoring, vector, metafile, and legacy PICT/PCT items express support
depth through `metadata_profile`, per-capability `strategy`, and row
`assertion_limits`:

- Metadata-only/probe-only profiles such as `editor_authoring_probe`,
  `vector_metafile_probe`, and `legacy_pict_metadata_only_probe` may require
  discovery, magic/container detection, metadata extraction, dimensions, and
  structural tags only. Pixel-derived capabilities stay `blocked` with
  `strategy: "render-required"`.
- Embedded-preview or image-decode profiles such as `raw_preview_only` and
  `legacy_pict_image_decode_probe` may require thumbnails or AI-resize inputs
  only when deterministic preview/decoder pixels exist. Technical fixtures do
  not assert stable object/scene, color, or face results.
- Codec-gated profiles such as `legacy_pict_quicktime_probe` use
  `strategy: "quicktime-codec-required"` to prove QuickTime-compressed PICT
  container/opcode metadata while keeping thumbnail, AI resize, perceptual hash,
  color, object/scene, and face capabilities `blocked` until deterministic
  codec decode support exists for embedded JPEG/PNG payloads.
- Full-render support is reserved for future sandboxed renderers and must be
  declared with `strategy: "full-render"` on the specific pixel-derived
  capabilities it enables.

The optional `difficult_formats` object records researched hard-to-source or
collision-prone extensions while keeping their coverage state
`blocked_external_source`. Each entry lists the research trail and expected
drop-in intake path so later source additions do not require a new corpus
architecture. Entries also list the exact source families or search lanes that
were checked so false extension-collision samples do not get promoted later
without new evidence.

The required `long_tail_research` object records long-tail candidate decisions
for the supportable long-tail formats discovered in TwelveMonkeys and ImageMagick.
Entries marked `supported_positive` must point at positive coverage rows with
manifest-backed evidence and a `format_signature` note. Entries marked
`recognized_negative_or_probe_only` or `out_of_scope` keep researched but unsafe
or provenance-limited candidates visible without expanding the supported product
matrix.

Validate the schema artifact, exact target matrix, one-state-per-extension
coverage, derived-real provenance requirements, and the human-readable format
coverage report with:

```bash
python3 scripts/testdata/validate-format-coverage.py
```

The test media corpus validation command is:

```bash
./scripts/validate-test-media-corpus.sh
```

It runs `scripts/testdata/validate-format-coverage-completeness.py`, which reuses the format
coverage validator without `--allow-missing`, prints counts by raster, animated,
RAW, vector/metafile, editor/authoring, video, and sidecar families, and fails
whenever any target extension is omitted or remains `missing`. The validation also
checks positive evidence provenance, pinned byte-size/SHA-256 fields,
derived-real source and generation metadata, and capability assertion
boundaries. When a profile is explicitly required with
`--require-materialized-profile` or existing local materializations are checked
with `--check-existing-materialized`, the validation verifies referenced corpus files
on disk by byte size and SHA-256.

## Group Manifest Schema

Group manifests declare expected duplicate, visual-similarity, and related-asset
groups as first-class test data. They live under
`testdata/manifests/*.groups.json` and declare their schema with:

```json
{
  "$schema": "group-manifest.schema.json"
}
```

The schema itself is checked in at
`testdata/manifests/group-manifest.schema.json`. It defines the reusable
structural contract for duplicate groups (`expected_canonical`), similarity
groups (`not_same_photo` pairs by `source.item_id`, and optional `expected_representative`), and related
asset groups (`representative`) used by duplicate, similarity, and related-asset assertions. JSON Schema covers
the object shape, typed IDs, group type enums, unique member lists, and
relationship-specific member-count constraints; runtime validators still enforce
cross-file rules such as member IDs resolving to corpus manifest items and
item-level `groups` backlinks matching the group manifest.

A duplicate group in a manifest is the expected set of file copies of one minnex item.

Sidecar source coverage adds related-asset group types for sidecar coverage:

- `sidecar_pair` — exactly two members: a primary media file and its sidecar.
- `apple_adjustment` — exactly two members: a primary media file and an Apple AAE
  adjustment sidecar.
- `sidecar_conflict` — three members: a primary media file and two sidecars that
  both claim it (e.g., two XMP files with the same base name).
- `video_proxy_thumbnail` — exactly two members: a video asset and a companion
  thumbnail/proxy sidecar that must not count as video media by itself.
- Existing `live_photo`, `raw_jpeg_pair`, `edited_original`, `burst`, and
  `spatial_pair` group types are the manifest-level hooks metadata fusion/visual similarity use once
  reviewed owner/provider samples exist for those relationships.

metadata extraction consumes sidecar items as companion files during metadata extraction. metadata resolution
uses each item's sidecar role, association strategy, extracted fields, and
conflict expectation to decide whether sidecar values override or lose to
embedded metadata. metadata fusion consumes related groups such as Live Photo, RAW+processed,
Apple adjustment, sidecar conflict, and video proxy relationships when fusing
assets. visual similarity can use burst/spatial relationship hints without treating sidecar
files as visual stack members.

Validate the schema artifact, checked-in group manifest references, checked-in
group payloads, and group-to-corpus cross references with:

```bash
python3 scripts/testdata/validate-group-manifest-schema.py
```

## Expected Output Manifest Schema

Profile-level Minnex-owned golden outputs for discovery through metadata resolution and duplicate detection through browsing live under
`testdata/expected/<family>/<profile>.expected.json` and declare their schema
with:

```json
{
  "$schema": "expected-output-manifest.schema.json"
}
```

fingerprinting/thumbnail generation fingerprint and thumbnail expected artifacts remain per-item JSON files
under `testdata/expected/fingerprints/` and
`testdata/expected/thumbnails/`.

The schema itself is checked in at
`testdata/manifests/expected-output-manifest.schema.json`. It defines the
reusable wrapper for expected discovery, metadata, resolution, duplicates,
fusion, similarity, facets, and browsing outputs. The checked-in Standard corpus
currently records deterministic expectations for 32 items: 2 representative
COCO still images, 8 Wikimedia Commons animated-image and video items, and
11 duplicate fusion sets (22 COCO files under `photos/fusion_sets/`).
The expectations cover discovery totals, metadata fixture coverage, sparse metadata resolution
fields, the 11 duplicate and fusion groups (each with its expected file name and folder),
empty visual similarity group outputs, search facet counts, and the library browsing
default browsing scope. Runtime validation cross-checks item source references
against `standard.manifest.json`, group families against `standard.groups.json`,
and metadata fixture references against checked-in raw tool fixtures.
Expected records are keyed by stable `source.item_id` and source pins rather
than opaque runtime database identifiers such as `file_copy.id` or
`minnex_item.id`.

Validate the schema artifact and checked-in expected output manifests with:

```bash
python3 scripts/testdata/validate-expected-output-manifests.py
```

`setup-testdata.py` runs the corpus and group manifest validators as a preflight
for the selected profile before it creates corpus directories, downloads media,
or writes `.setup-state.json`. CI runs the same setup preflight with the
Standard profile via `./scripts/validate-test-media-corpus.sh`, so schema regressions fail
both local setup and pull-request validation before later discovery and browsing tests consume
the corpus.

## Raw Tool Fixture And Expected Output Refresh

Raw external-tool fixtures for materialized corpus manifests are refreshed with:

```bash
python3 scripts/testdata/refresh-fixtures.py --profile standard
```

The refresher reads `testdata/manifests/<profile>.manifest.json` and writes raw
external-tool fixtures under
`testdata/fixtures/<tool>/<item_id>.<sha256>.json`. Non-dry-run refreshes verify
every selected corpus file by SHA-256 and byte size before capturing fixtures.
Each wrapper captures the tool name, tool version, argv command, exit code,
stdout, stderr, parsed JSON when the tool emits JSON, source item identity,
source SHA-256, and capture timestamp. ExifTool capture uses the production
extraction arguments for images and videos: every tag with its precise group
and, for a repeated tag, its copy number (`-a -G1:4`, for example
`IFD0:Copy1:Make`), without the volatile filesystem pseudo-tags (`FileModifyDate`,
`FileAccessDate`, `FileInodeChangeDate`, `FilePermissions`, and
`FileCreateDate`), so raw fixtures remain stable across local materializations
of the same source bytes. FFprobe capture runs from
the corpus root with manifest-relative paths, so `format.filename` stays portable
instead of recording developer-specific absolute paths. ImageMagick identify
capture records the verbose text output with manifest-relative `Filename:` lines
and normalizes volatile permissions, dates, runtime metrics, line endings, and
ImageMagick build banner lines that depend on the local filesystem, capture run,
or host platform rather than the source media bytes.

Fingerprint and thumbnail artifact capture writes deterministic Minnex expected
output wrappers under `testdata/expected/fingerprints/` and
`testdata/expected/thumbnails/` instead of the raw fixture tree: the fingerprint
artifacts include source/content SHA-256, xxHash64, 9×8 dHash, 32×32-DCT pHash,
fingerprinting decode path, the four dHash segments used by later bucketed matching,
an explicit hash status (`complete` or `content_only`), the perceptual input
artifact class (`source_decode`, `embedded_preview`, `rendered_proxy`,
`video_keyframe`, or `none`), complete/partial read evidence, and expected warning
outcomes (`zero_byte_file`, `undecodable_media`, `keyframe_unavailable`,
`decode_fallback`, `decode_assertion_blocked`),
while the thumbnail artifacts include decoded dimensions, corrected aspect ratio,
thumbnail generation `{size}` path template, thumbnail decode path, and the small/medium/large
tier contract.

Fingerprint expectations are checked in for every fingerprint-kind item in the
`standard`, `extended-formats`, `video`, `realworld`, and `negative` profiles,
plus the representative retrieval subset pinned by
`testdata/expected/fingerprints/retrieval.selection.json` (byte-identical
duplicate pairs, Copydays re-encode/crop/strong attack variants, and Holidays
same-scene lookalikes). Items whose corpus capability contract marks
`perceptual_hash` as blocked or not applicable record `content_only`
expectations with a `decode_assertion_blocked` warning so no format overclaims
decode support. The video profile also includes a deterministic truncation of a
pinned UCF101 AVI whose expected outcome is content-only with a
`keyframe_unavailable` warning; it is a negative item and does not count as
positive perceptual-hash coverage. Generated import-10k and scale clones share bytes with their
template items, so the explicit test-harness fixture map resolves perceptual
expectations by content hash without duplicating expected-output files per
generated item. Regenerate the pinned retrieval subset with:

```bash
python scripts/testdata/refresh-fixtures.py --profile retrieval --tool fingerprints --items-file testdata/expected/fingerprints/retrieval.selection.json
```

The internal artifact wrappers also record the ffmpeg and
ImageMagick versions used by the fixture generator. Use `--tool exiftool`,
`--tool ffprobe`, `--tool image-identify`, `--tool fingerprints`, or `--tool
thumbnails` to refresh a single family, `--dry-run` to inspect planned work and
tool-version freshness without verifying files or writing outputs, and `--force`
for an intentional recapture of already-current outputs.

The command never downloads media; it only shells out to local fixture-generation
tools against already materialized corpus files. Missing tools fail with install
guidance so normal fixture-mode tests remain runnable without the real binaries.

## Approved Sources

| Source ID | Source | Default profiles | Notes |
|-----------|--------|------------------|-------|
| `inria_holidays` | INRIA Holidays and Copydays | `standard`, `retrieval` | Retrieval, exact duplicate, near-duplicate, and visual-similarity groups. |
| `open_images_v7` | Open Images V7 | `standard` | Object labels, scene diversity, captions, and AI/content assertions. |
| `coco_2017` | COCO 2017 val2017 | `standard` | Object/category assertions and caption-backed visual diversity. |
| `stanford_mobile_visual_search` | Stanford Mobile Visual Search | `standard`, `retrieval` | Phone-camera retrieval, product, document, landmark, and cluttered query/reference cases. |
| `raw_pixls_us` | raw.pixls.us | `standard`, `extended-formats` | RAW camera originals, embedded previews, and RAW+JPEG pairing inputs. |
| `lfw` | Labeled Faces in the Wild | `faces` | Optional biometric face corpus. Requires `--accept-biometric-data`. |
| `wikimedia_commons` | Wikimedia Commons | `standard`, `extended-formats`, `video` | Freely licensed or public-domain animated images, videos, and odd media formats. |
| `poly_haven` | Poly Haven | `extended-formats` | CC0 HDRI assets from official Poly Haven download URLs. |
| `ucf101` | UCF101 | `video` | Optional research video corpus. Requires `--accept-research-video-terms`. |
| `hmdb51` | HMDB51 | `video` | Optional research video corpus. Requires `--accept-research-video-terms`. |
| `krita` | Krita | `extended-formats` | GPL-3.0-or-later editor/authoring test fixtures from pinned Krita Git commits. |
| `gimp` | GNU Image Manipulation Program | `extended-formats` | GPL-3.0-or-later editor/authoring test fixtures from pinned GIMP Git commits. |
| `gopro_gpr` | GoPro GPR SDK samples | `extended-formats` | Apache-2.0-or-MIT GoPro RAW samples from pinned GoPro GPR SDK Git commits. |
| `capitaine_cursors` | Capitaine Cursors | `extended-formats` | LGPL-3.0-or-later Windows animated cursor fixtures from pinned Git commits. |
| `libheif` | libheif | `extended-formats` | MIT/LGPL HEIF, HEIC, and AVIF sample files from pinned libheif Git commits. |
| `jpegxl_conformance` | JPEG XL conformance test bitstreams | `extended-formats` | BSD-3-Clause JPEG XL conformance bitstreams from pinned Git commits. |
| `twelvemonkeys` | TwelveMonkeys ImageIO test fixtures | `extended-formats` | BSD-3-Clause long-tail raster and icon fixtures from pinned TwelveMonkeys Git commits. |
| `imagemagick` | ImageMagick test fixtures | `extended-formats` | ImageMagick License long-tail raster and vector fixtures from pinned ImageMagick Git commits. |
| `burkardt_data` | John Burkardt data files | `extended-formats` | LGPL common raster samples and deterministic JPEG extension-alias sources. |
| `libreoffice` | LibreOffice test fixtures | `extended-formats` | MPL-2.0/LGPLv3+ PICT, vector, and metafile QA fixtures from pinned LibreOffice Git commits. |
| `owner_provider` | Owner/provider approved local intake | `extended-formats`, `realworld` | Local reviewed Apple/device and difficult-format files promoted from ignored intake drop zones with private paths stripped. |
| `minnex_test_fixture` | Minnex.Photos deterministic test fixtures | `extended-formats` | Repository-authored CC0 sidecar payloads materialized from manifest literals for deterministic association, conflict, orphan, and malformed sidecar coverage. |

## Research Video Selection Artifacts

The `testdata/selections/` JSON files pin the small source subsets that
setup/materialization tasks consume later. Validate the optional research video
subset with:

```bash
python3 scripts/testdata/select-research-videos.py
```

Live upstream checks for UCF101/HMDB51 are intentionally gated because these are
research video datasets:

```bash
python3 scripts/testdata/select-research-videos.py --accept-research-video-terms --verify-downloads
```

## Derived-Real Media Materialization

`setup-testdata.py` materializes native-real manifest items that declare a
`download` recipe by downloading into `.cache/minnex-testdata/downloads`,
verifying SHA-256 and byte size there, copying into
`testdata/corpora/<profile>`, and verifying the final file again. Network
downloads are refused when `MINNEX_DISABLE_NETWORK=1`; normal tests consume only
already-materialized corpus files.

Declared `derived_real` corpus items are generated by:

```bash
python3 scripts/testdata/materialize-derived-media.py --profile extended-formats
```

When a derived output is intentionally refreshed, stamp the checked-in manifest
with the converter version and new output hash:

```bash
python3 scripts/testdata/materialize-derived-media.py --profile extended-formats --update-manifest
```

In normal strict mode, the script is manifest-driven and idempotent: it verifies
the source file SHA-256, skips already-valid outputs, writes conversions through
same-directory temporary files, verifies the output SHA-256 and byte size, and
repairs tampered outputs on the next run. Conversion commands are stored as argument arrays with
`{source}` and `{output}` placeholders so setup never shells out through a
string command. Derived outputs must not collide with any manifest item path,
including case-insensitive collisions, and `derived_from.item_id` must resolve
to the source item declared in the same manifest.

The `--update-manifest` refresh path is intentionally separate from normal
setup: it always runs the declared conversion, captures the actual converter
version, computes the derived output SHA-256 and byte size, and writes those
pinned values back to the manifest for review. Normal setup then treats those
manifest fields as immutable verification data.

Deterministic conversion recipes for HEIC/HEIF/WebP/AVIF/APNG/MKV/WebM/3GP/3G2,
QuickTime/MP4-family, and legacy AVI/MPEG/WMV/ASF video outputs live in
`testdata/derived-recipes.json`.
The catalog is validated by:

```bash
python3 scripts/testdata/validate-derived-recipes.py
```

Each recipe declares `kind`, `source_kind`, a deterministic `command` array, a
`decode_verification` object containing a `tool` and deterministic argv
`command` list, optional `structural_verification` metadata for format-specific
container proofs, and `constraints` documenting tool requirements and known
determinism caveats. Concrete tool versions and output SHA-256 hashes are
stamped into corpus manifests by
`scripts/testdata/materialize-derived-media.py --update-manifest`.
Decoder-backend verification is run by
`scripts/testdata/materialize-derived-media.py` after conversion and on
already-valid skipped outputs. When `.setup-state.json` is present, such as
during `setup-testdata.py` runs, verification counts are recorded in the setup
state.

Animated WebP recipes additionally declare built-in WebP RIFF structural
verification so `gif2webp` output must contain the VP8X animation flag, an
`ANIM` chunk, and multiple `ANMF` frame chunks instead of merely being decodable
as a still WebP.

MKV outputs receive an additional deterministic Matroska normalization step:
the FFmpeg recipe disables CRC elements, then the materializer zeros volatile
SegmentUID, TrackUID, and TagTrackUID payloads before SHA-256 stamping. This
keeps MKV byte hashes stable without weakening decode verification.

## Rejected For Positive Media

The following sources or artifact classes are not allowed in positive media
corpora. They may still be useful in narrow parser, fixture, or negative tests
when labeled accordingly.

| Source or artifact | Product decision | Reason |
|--------------------|--------------|--------|
| ExifTool Meta Information Repository | Parser-conformance fixtures only | The repository intentionally replaces main JPEG image data to avoid copyright conflicts, so it violates the real-photo positive-media policy. |
| Extension-renamed sample files | Not used as positive media | They test extension matching rather than real format decoding. |
| Generated color blocks, QR codes, gradients, and blank images | Negative or unit tests only | They are useful for low-level algorithms but do not represent a real user media library. |
| Private user photo archives | Not used | private archive coverage must simulate private-archive messiness without private user data. |
| Unpinned web search results or hotlinked examples | Not used | Source drift and disappearing files would make setup non-reproducible. |

## Attribution Artifacts

source attribution is split across:

- `testdata/sources/sources.yaml` for source metadata, setup profiles, license
  model IDs, acceptance flags, and citation keys.
- `testdata/sources/citations.bib` for source-level citations.
- `testdata/sources/licenses/<source>.txt` for durable per-source license and
  attribution summaries.

Per-file attribution remains the responsibility of later source-selection and
manifest tasks. A selected corpus item must carry the specific file URL or
landing URL, author or attribution string, license, citation key, and pinned
SHA-256 in its manifest entry.
