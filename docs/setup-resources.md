# Setting up on another machine

The repository holds the code and the small data files the engine ships with (school calendars, vocabularies). The
models, the offline maps and the external tools are not in the repository. This page says where each one comes from
and where the engine looks for it.

Install the prerequisites in the [README](../README.md) first, then run `npm run doctor`.

## Models

The engine keeps what it needs to work in its own folder: `.minnex-photos` in the user's home folder on Windows, and
`Minnex.Photos` in the per-user application data folder on a Mac and on Linux. On Windows it is not in AppData, because
Windows gives a program started from a Store app its own copy of AppData.

The models are packs of Minnex Node, in its pack store (`MINNEX_PACKS_DIR`). Install them with
`minnex-node packs install <id>`: `siglip2-base-patch16-224`, `vit-base-sensitivity-detector`, `yunet-2023mar`,
`auraface-glintr100`, `mediapipe-face-landmarker`, `yolox-s-2022nov`, `dinov2-small`, `pp-ocrv6-small-det`, `pp-ocrv6-medium-rec`,
`pp-lcnet-x1-0-textline-ori` and `image-tag-labels`. Their manifests pin the size and SHA-256 of every file, and the engine checks them before
it loads a model. The table below tells where each model comes from.

| Folder | Files | Source | Licence |
| --- | --- | --- | --- |
| `siglip2-base-patch16-224/` | `vision_model.onnx`, `text_model.onnx`, `tokenizer.json`, `tokenizer_config.json`, `special_tokens_map.json`, `preprocessor_config.json`, `config.json` | [onnx-community/siglip2-base-patch16-224-ONNX](https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX) (from [google/siglip2-base-patch16-224](https://huggingface.co/google/siglip2-base-patch16-224)) | Apache-2.0 |
| `vit-base-sensitivity-detector/` | `model.onnx`, `config.json`, `preprocessor_config.json`; `model.fp16.onnx` is made from `model.onnx` with [`scripts/model-conversion/convert-float16.py`](../scripts/model-conversion/convert-float16.py) | [AdamCodd/vit-base-nsfw-detector](https://huggingface.co/AdamCodd/vit-base-nsfw-detector) (ONNX folder) | Apache-2.0 |
| `faces/` | `face_detection_yunet_2023mar.onnx` | [opencv_zoo face_detection_yunet](https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet) | MIT |
| `faces/` | `auraface-glintr100.onnx` (renamed from `glintr100.onnx`), `AuraFace-LICENSE.md` | [fal/AuraFace-v1](https://huggingface.co/fal/AuraFace-v1) | Apache-2.0 |
| `faces/` | `face_recognition_sface_2021dec.onnx` | [opencv_zoo face_recognition_sface](https://github.com/opencv/opencv_zoo/tree/main/models/face_recognition_sface) | Apache-2.0 |
| `faces/` | `face_landmarker.task` | [MediaPipe face landmarker, float16/1](https://storage.googleapis.com/mediapipe-models/face_landmarker/face_landmarker/float16/1/face_landmarker.task) | Apache-2.0 |
| `pets/` | `object_detection_yolox_2022nov.onnx`, `LICENSE` | [opencv/object_detection_yolox](https://huggingface.co/opencv/object_detection_yolox) (YOLOX-S, read for cats and dogs) | Apache-2.0 |
| `pets/` | `model.onnx` | [onnx-community/dinov2-small](https://huggingface.co/onnx-community/dinov2-small) (from [facebook/dinov2-small](https://huggingface.co/facebook/dinov2-small)), the embeddings of the animals' crops | Apache-2.0 |
| `pp-ocrv6/` | `PP-OCRv6_small_det_onnx/`, `PP-OCRv6_medium_rec_onnx/`, `PP-LCNet_x1_0_textline_ori_onnx/` (each with `inference.onnx` and `inference.yml`), `LICENSE` | [PaddlePaddle/PP-OCRv6_small_det_onnx](https://huggingface.co/PaddlePaddle/PP-OCRv6_small_det_onnx), [PaddlePaddle/PP-OCRv6_medium_rec_onnx](https://huggingface.co/PaddlePaddle/PP-OCRv6_medium_rec_onnx), [PaddlePaddle/PP-LCNet_x1_0_textline_ori_onnx](https://huggingface.co/PaddlePaddle/PP-LCNet_x1_0_textline_ori_onnx) | Apache-2.0 |
| `image-tag-labels` | `oidv7-class-descriptions.csv`, `oidv7-classes-trainable.txt`, `ram_tag_list.txt` | Open Images V7: [class descriptions](https://storage.googleapis.com/openimages/v7/oidv7-class-descriptions.csv), [trainable classes](https://storage.googleapis.com/openimages/v7/oidv7-classes-trainable.txt); [recognize-anything tag list](https://raw.githubusercontent.com/xinyu1205/recognize-anything/main/ram/data/ram_tag_list.txt) | CC BY 4.0; Apache-2.0 |

Notes:

- `faces/auraface-glintr100-dml.onnx` is used only with DirectML on Windows. A Mac does not need it.
- The `text-vectors` folder in the cache folder of Minnex Photos is a cache the
  engine makes at its first start. Copying them only saves that time.

## Offline maps and places

The maps and place data are packs of Minnex Node too. The engine asks Node where each one is, and builds its indexes
(`addresses.bin`, `place-names.bin`, `regions.bin`, `time-zones.bin`, `trails.bin`) in `geodata-index` in the cache
folder of Minnex Photos (`%LOCALAPPDATA%\Minnex\Photos\Cache`, `~/Library/Caches/Minnex/Photos` or
`~/.cache/minnex/photos`). Install them with `minnex-node packs install <id>`, then choose Check again where the app says a pack is missing; the engine reads the packs again without a restart.
[`GeodataService.cs`](../sidecar/Minnex.Photos.Sidecar/GeodataService.cs) describes what it reads.

| Pack | What | Source | Licence |
| --- | --- | --- | --- |
| `map-world-z8`, `map-nordics-z15` | World map and detailed map of the Nordics, made on this computer from the newest build | [Protomaps](https://docs.protomaps.com/basemaps/downloads) | OpenStreetMap, ODbL |
| `map-terrain-nordics-z12` | Terrain for hill shading | [Mapterhorn](https://mapterhorn.com/attribution) | See its attribution page |
| `map-assets` | Map fonts and sprites | [protomaps/basemaps-assets](https://github.com/protomaps/basemaps-assets) | See the repository |
| `places-no-addresses`, `places-no-names`, `places-no-trails` | Norwegian addresses, place names and trails | Kartverket on [Geonorge](https://kartkatalog.geonorge.no/) | CC BY 4.0 |
| `places-regions` | Regions and countries | [Natural Earth](https://www.naturalearthdata.com/) | Public domain |
| `places-time-zones` | Time-zone outlines | [timezone-boundary-builder](https://github.com/evansiroky/timezone-boundary-builder) | ODbL |

The groups of time-zone names (`timezone-names-1970.json`, from the same project) ship with the engine.

### Detailed map of the places abroad

No pack draws places outside the Nordics at street level, and naming gives a town or a spot only where a map at zoom
14 or more has labels. For the places with photos that no map pack draws at street level, the engine makes a detailed
map itself, the way the earlier `abroad-z15.pmtiles` was made: an extract of the newest
[Protomaps build](https://docs.protomaps.com/basemaps/downloads) at zoom 9 to 15, of about ±0.2° around each 0.2°
cell with photos ([`DetailedMaps.cs`](../sidecar/Minnex.Photos.Sidecar/DetailedMaps.cs)).

- The Library says how many places lack a detailed map and the size of their map, worked out from the index of the
  build on the map server, and downloads it only after the user chooses Download. Settings > Online can let new
  places be downloaded without asking. The map server sees which areas are asked for, not where each photo is.
- Only the tiles of those areas are read, by HTTP range requests. They are joined with the areas downloaded before in
  one archive, `detail-z15.pmtiles`, with `areas.json`, the list of its areas and the build each came from.
- It is kept in `detailed-maps` in the state folder of Minnex Photos, apart from every library, in a folder for each
  version. The photos in new areas are named again from it; the maps draw it with the map packs.
- With `MINNEX_DISABLE_NETWORK=1` nothing is offered or downloaded.

## External tools

The engine runs ExifTool, FFmpeg (`ffmpeg` and `ffprobe`) and ImageMagick (`magick`) for metadata, videos and some
image formats. Install them so they are on `PATH`, or set `MINNEX_EXTRACTION_EXIFTOOL_PATH`,
`MINNEX_EXTRACTION_FFPROBE_PATH`, `MINNEX_FINGERPRINT_FFMPEG_PATH` and `MINNEX_FINGERPRINT_MAGICK_PATH`. On macOS:

```bash
brew install exiftool ffmpeg imagemagick
```

libvips, SQLite and ONNX Runtime come with the engine's packages.

## A library from another machine

A library folder (its database and everything else in it) can be copied to another machine and opened there. Copy it
to `~/Minnex/Photos`, or set `MINNEX_PHOTOS_HOME` to the copied folder. The previews are in the cache folder of the first
machine, so the other machine makes them again, unless that library keeps its previews in the library folder (Settings >
Library > Keep the previews in the library folder): then they are copied with it, and their paths are stored relative
to the folder.

## Access from other devices

With `MINNEX_ALLOW_EXTERNAL_BINDING=1`, other devices open the library with an access key. The engine keeps the key in
the OS credential store (Windows Credential Manager, the macOS keychain, or the Secret Service through `secret-tool` on
Linux), never in the library folder. `Minnex.Photos.Sidecar access-key` prints it on this computer, and
`Minnex.Photos.Sidecar access-key renew` replaces it, after which every device must open the new link. A running engine
stops taking the old key, and the cookies made from it, within 5 seconds. A key an earlier
engine kept in the `access-key` file of the library folder moves into the store at the next start, so the devices that
have it keep working.
