# Google Takeout edited-version test fixtures

## Provenance and how the files were made

The Google Takeout sidecar JSON files in this directory are unmodified Google Takeout exports from the osxphotos test suite (`https://github.com/RhetTbull/osxphotos`, MIT licence, Rhet Turnbull, commit `96af394764c65b90b5b14c2aeead307a14219281`), containing zero personal data or private account exports:

- `IMG_4547.jpg.supplemental-metadata.json`: verbatim copy of `tests/test-images/IMG_4547.jpg.supplemental-metadata.json` (`.supplemental-metadata.json` Takeout naming form; public park location `Elder Park, Adelaide, Australia`, UTF-8 directional isolates, no `people`).
- `IMG_3984.jpeg.json`: verbatim copy of `tests/test-images/Takeout/Google Photos/Same Name/IMG_3984.jpeg.json` (classic `.json` Takeout naming form; description `Flowering Tree`, all-zero `geoData`/`geoDataExif`, `googlePhotosOrigin.webUpload.computerUpload`, UTF-8 U+202F timestamp spacing, no `people`).
- `wedding.jpg.json`: verbatim copy of `tests/test-images/Takeout/Google Photos/Photos from 2019/wedding.jpg.json` (classic `.json` Takeout naming form; description `Bride Wedding day`, test person tag `Maria` matching `Fixtures/osxphotos/real-26.1/wedding.jpg.osxphotos.json`, all-zero `geoData`/`geoDataExif`).
- `Tulips.jpg.json`: verbatim copy of `tests/test-images/Takeout/Google Photos/Photos from 2019/Tulips.jpg.json` (classic `.json` Takeout naming form for an unedited control photo; description `Tulips in a flower shop`, all-zero `geoData`/`geoDataExif`, no `people`).

To keep the repository compact, the original media files are copied at test time from the public test corpora (never duplicated here), and the `-edited` JPEG files are compact cropped/filtered derivatives of those same public corpus images written with ImageMagick 7.1.2-30 Q16-HDRI x64:

- `IMG_4547.jpg` (copied at test time from `standard/photos/coco_2017/val2017/000000540502.jpg`) and `IMG_4547-edited.jpg` (`-strip -crop 320x214+160+106 +repage -modulate 105,135,100 -quality 88`)
- `IMG_3984.jpeg` (copied at test time from `standard/photos/coco_2017/val2017/000000350148.jpg`) and `IMG_3984-edited.jpeg` (`-strip -crop 288x384+96+128 +repage -colorspace Gray -sigmoidal-contrast 7,50% -quality 88`)
- `wedding.jpg` (copied at test time from `extended-formats/photos/burkardt_data/jpg/underwater_bmx.jpg`) and `wedding-edited.jpg` (`-strip -crop 400x267+100+80 +repage -sepia-tone 75% -quality 88`)
- `Tulips.jpg` (copied at test time from `extended-formats/photos/burkardt_data/jpg/underwater_bmx.jpg`; unedited control with no `-edited` counterpart)
- `file-list.txt`: the complete list of original, edited, and sidecar file names in the export folder.

## What the files hold

| Source | File | Key or name | Value | What it identifies |
| --- | --- | --- | --- | --- |
| `takeout_json` | `IMG_4547.jpg` | `IMG_4547.jpg.supplemental-metadata.json` | `IMG_4547.jpg.supplemental-metadata.json` | Takeout supplemental sidecar beside the original |
| `takeout_json` | `IMG_4547-edited.jpg` | `IMG_4547.jpg.supplemental-metadata.json` | `IMG_4547.jpg.supplemental-metadata.json` | Original's Takeout supplemental sidecar beside the `-edited` file (detected only; contributes no candidates or person names) |
| `takeout_json` | `IMG_3984.jpeg` | `IMG_3984.jpeg.json` | `IMG_3984.jpeg.json` | Classic Takeout JSON sidecar beside the original |
| `takeout_json` | `IMG_3984-edited.jpeg` | `IMG_3984.jpeg.json` | `IMG_3984.jpeg.json` | Original's classic Takeout JSON sidecar beside the `-edited` file (detected only; contributes no candidates or person names) |
| `takeout_json` | `wedding.jpg` | `wedding.jpg.json` | `wedding.jpg.json` | Classic Takeout JSON sidecar carrying `people` (`Maria`) beside the original |
| `takeout_json` | `wedding-edited.jpg` | `wedding.jpg.json` | `wedding.jpg.json` | Original's Takeout JSON sidecar beside the `-edited` file (detected only; contributes zero candidates and zero person names) |
| `takeout_json` | `Tulips.jpg` | `Tulips.jpg.json` | `Tulips.jpg.json` | Classic Takeout JSON sidecar beside an unedited photo (no `-edited` file; produces no version statement) |
