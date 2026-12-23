# XMP DerivedFrom and OriginalDocumentID test fixtures

## Provenance and how the files were made

Every image and `.xmp` sidecar file in this directory is an unmodified real output written by one of two real authoring tool families (Adobe Photoshop / Lightroom Classic and darktable), sourced from permissive public test repositories and Wikimedia Commons with zero personal data. No XMP tags were synthesized or edited after acquisition.

Every `.exiftool.json` file holds the exact output of:

```text
exiftool -json -a -G1:4 -n --FileModifyDate --FileAccessDate --FileInodeChangeDate --FilePermissions --FileCreateDate <file>
```

### Editor 1 — Adobe Photoshop / Lightroom Classic (structured `xmpMM:DerivedFrom`)

- `photoshop-cs5-derived.jpg`: verbatim copy of `jpg/issue 121.jpg` from `https://github.com/drewnoakes/metadata-extractor-images` (commit `7b56b649039c57903bcd5cbe9846ab81eb518ec4`, README free-use licence: "You are free to use these media files however you wish."). Written by `Adobe Photoshop CS5 Macintosh` / `Adobe Illustrator CS5`; carries `DocumentID`, `InstanceID`, `OriginalDocumentID`, `DerivedFromDocumentID`, `DerivedFromInstanceID`, and `DerivedFromOriginalDocumentID`.
- `photoshop-cs6-derived-no-origid.jpg`: verbatim copy of `jpg/Photoshop (3).jpg` from `https://github.com/drewnoakes/metadata-extractor-images` (commit `7b56b649039c57903bcd5cbe9846ab81eb518ec4`, free-use licence; placeholder metadata strings `"Test author string for metadata-extractor"`). Written by `Adobe Photoshop CS6 (Windows)`; carries `DocumentID`, `InstanceID`, `DerivedFromDocumentID`, and `DerivedFromInstanceID` **without** `OriginalDocumentID` (negative counterexample proving structured `DerivedFrom` without `OriginalDocumentID` states nothing).
- `lightroom-9.4-original.xmp`: verbatim copy of `src/fixtures/hdr-on-lightroom-9.4.xmp` from `https://github.com/skymanbp/autoshade` (MIT licence, commit `55a4b80039ee369e2e3f9a27a874a442deb82abe`). Written by `Adobe Lightroom 9.4 (Windows)` / `Adobe Photoshop Camera Raw 15.5.1 (Windows)` for a Sony `ILCE-7RM4A` RAW; carries `DocumentID`, `InstanceID`, and `OriginalDocumentID` with **no** `DerivedFrom` (saved original).
- `lightroom-classic-9.1-derived.xmp`: verbatim copy of `src/commonTest/resources/com/ashampoo/xmp/sample_4.xmp` from `https://github.com/Ashampoo/xmpcore` (BSD-3-Clause licence, commit `d6dc04efbd3a407f2eea340790fc386abb9da13b`). Written by `Adobe Photoshop Lightroom Classic 9.1 (Macintosh)` on CR2-to-JPEG export; carries `OriginalDocumentID`, `DerivedFromDocumentID`, and `DerivedFromOriginalDocumentID` without `DerivedFromInstanceID`.
- `lightroom-classic-8.3.1-derived.xmp`: verbatim copy of `src/commonTest/resources/com/ashampoo/xmp/sample_6.xmp` from `https://github.com/Ashampoo/xmpcore` (BSD-3-Clause licence, commit `d6dc04efbd3a407f2eea340790fc386abb9da13b`). Written by `Adobe Photoshop Lightroom Classic 8.3.1 (Windows)` on TIFF-to-JPEG export; carries `OriginalDocumentID`, `DerivedFromDocumentID`, `DerivedFromInstanceID`, and `DerivedFromOriginalDocumentID`.

### Editor 2 — darktable (plain-text `xmpMM:DerivedFrom` without `OriginalDocumentID`)

- `darktable-2.6-derived.jpg`: verbatim copy of `File:Ice_on_shrub_-_Flickr_-_mpardo.photo.jpg` from Wikimedia Commons (`https://commons.wikimedia.org/wiki/File:Ice_on_shrub_-_Flickr_-_mpardo.photo.jpg`, SHA-1 `9d6e52aa7de8e2dba91c11c2245b3f8243e0cef7`, CC0 1.0 Public Domain Dedication, Michael Pardo, zero GPS). Written by `darktable 2.6.0` (`XMP Core 4.4.0-Exiv2`); carries plain-text `XMP-xmpMM:DerivedFrom = IMGP6628.DNG` and darktable edit history with **no** `OriginalDocumentID`, `DocumentID`, or `InstanceID`.
- `darktable-sidecar.xmp`: verbatim copy of `assets/sqrl_php_logo_draft.png.xmp` from `https://github.com/trianglman/sqrl` (MIT licence, commit `457500bb484c637a155058951e4982058273ac78`). Written by `darktable` (`XMP Core 4.4.0-Exiv2`); carries plain-text `XMP-xmpMM:DerivedFrom = sqrl_php_logo_draft.png` with **no** `OriginalDocumentID` (when sitting beside `sqrl_php_logo_draft.png` itself, this self-referential sidecar must not mark the original file as edited).

## What the files hold

| Source | File | Key or name | Value | What it identifies |
| --- | --- | --- | --- | --- |
| `file` | `photoshop-cs5-derived.jpg` | `XMP-xmpMM:DocumentID` | `xmp.did:01801174072068118F62F5D4009E84F4` | Derived file document id (`document_id`) |
| `file` | `photoshop-cs5-derived.jpg` | `XMP-xmpMM:InstanceID` | `xmp.iid:02801174072068118F62F5D4009E84F4` | Derived file instance id (`instance_id`) |
| `file` | `photoshop-cs5-derived.jpg` | `XMP-xmpMM:OriginalDocumentID` | `xmp.did:01801174072068118F62F5D4009E84F4` | Original lineage id (`original_document_id`) |
| `file` | `photoshop-cs5-derived.jpg` | `XMP-xmpMM:DerivedFromDocumentID` | `xmp.did:01801174072068118F62F5D4009E84F4` | Parent document id (`derived_from_document_id`) |
| `file` | `photoshop-cs5-derived.jpg` | `XMP-xmpMM:DerivedFromInstanceID` | `xmp.iid:01801174072068118F62F5D4009E84F4` | Parent instance id (`derived_from_instance_id`) |
| `file` | `photoshop-cs6-derived-no-origid.jpg` | `XMP-xmpMM:DocumentID` | `xmp.did:F5B4A8B41E8211E5A0FBC1C720F8BFA3` | Derived file document id (`document_id`) |
| `file` | `photoshop-cs6-derived-no-origid.jpg` | `XMP-xmpMM:InstanceID` | `xmp.iid:F5B4A8B31E8211E5A0FBC1C720F8BFA3` | Derived file instance id (`instance_id`) |
| `file` | `photoshop-cs6-derived-no-origid.jpg` | `XMP-xmpMM:DerivedFromDocumentID` | `xmp.did:F5B4A8B21E8211E5A0FBC1C720F8BFA3` | Parent document id without `OriginalDocumentID` (`derived_from_document_id`; states nothing) |
| `file` | `photoshop-cs6-derived-no-origid.jpg` | `XMP-xmpMM:DerivedFromInstanceID` | `xmp.iid:F5B4A8B11E8211E5A0FBC1C720F8BFA3` | Parent instance id without `OriginalDocumentID` (`derived_from_instance_id`; states nothing) |
| `xmp_sidecar` | `lightroom-9.4-original.xmp` | `XMP-xmpMM:DocumentID` | `73605D6B60E984EF771391D98CE4DA0D` | Saved RAW sidecar document id (`document_id`) |
| `xmp_sidecar` | `lightroom-9.4-original.xmp` | `XMP-xmpMM:InstanceID` | `xmp.iid:fe83ff6e-f7cf-064e-9a6f-e71bc32a6c39` | Saved RAW sidecar instance id (`instance_id`) |
| `xmp_sidecar` | `lightroom-9.4-original.xmp` | `XMP-xmpMM:OriginalDocumentID` | `73605D6B60E984EF771391D98CE4DA0D` | Saved RAW sidecar root document id (`original_document_id`; no `DerivedFrom`, so not derived) |
| `xmp_sidecar` | `lightroom-classic-9.1-derived.xmp` | `XMP-xmpMM:DocumentID` | `xmp.did:61d558ea-ab7f-469a-8e30-064f02333d6c` | Derived Lightroom export document id (`document_id`) |
| `xmp_sidecar` | `lightroom-classic-9.1-derived.xmp` | `XMP-xmpMM:InstanceID` | `xmp.iid:61d558ea-ab7f-469a-8e30-064f02333d6c` | Derived Lightroom export instance id (`instance_id`) |
| `xmp_sidecar` | `lightroom-classic-9.1-derived.xmp` | `XMP-xmpMM:OriginalDocumentID` | `D749B1BD13ECB96B04E98B6E2C04E2ED` | Original RAW lineage id (`original_document_id`) |
| `xmp_sidecar` | `lightroom-classic-9.1-derived.xmp` | `XMP-xmpMM:DerivedFromDocumentID` | `D749B1BD13ECB96B04E98B6E2C04E2ED` | Parent document id without `DerivedFromInstanceID` (`derived_from_document_id`) |
| `xmp_sidecar` | `lightroom-classic-8.3.1-derived.xmp` | `XMP-xmpMM:DocumentID` | `xmp.did:ce2000f3-5b24-1346-bf4e-cd945cb900a8` | Derived Lightroom export document id (`document_id`) |
| `xmp_sidecar` | `lightroom-classic-8.3.1-derived.xmp` | `XMP-xmpMM:InstanceID` | `xmp.iid:ce2000f3-5b24-1346-bf4e-cd945cb900a8` | Derived Lightroom export instance id (`instance_id`) |
| `xmp_sidecar` | `lightroom-classic-8.3.1-derived.xmp` | `XMP-xmpMM:OriginalDocumentID` | `F44F7718D2EE77F231D30D6F8BD43643` | Original RAW lineage id (`original_document_id`) |
| `xmp_sidecar` | `lightroom-classic-8.3.1-derived.xmp` | `XMP-xmpMM:DerivedFromDocumentID` | `adobe:docid:photoshop:402c59b6-9b47-284c-bf69-c29ff9849814` | Parent document id (`derived_from_document_id`) |
| `xmp_sidecar` | `lightroom-classic-8.3.1-derived.xmp` | `XMP-xmpMM:DerivedFromInstanceID` | `xmp.iid:5ed51343-dc41-7a4d-bbc9-d779a5a42cf5` | Parent instance id (`derived_from_instance_id`) |
| `file` | `darktable-2.6-derived.jpg` | `XMP-xmpMM:DerivedFrom` | `IMGP6628.DNG` | Plain-text parent filename written by darktable (`derived_from`; no `OriginalDocumentID`, links same-folder `IMGP6628.DNG` when present) |
| `xmp_sidecar` | `darktable-sidecar.xmp` | `XMP-xmpMM:DerivedFrom` | `sqrl_php_logo_draft.png` | Plain-text parent filename in a darktable `.xmp` sidecar (`derived_from`; no `OriginalDocumentID`) |
