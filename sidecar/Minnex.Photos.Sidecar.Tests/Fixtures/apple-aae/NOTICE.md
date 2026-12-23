# Apple Photos and iOS .AAE adjustment sidecar fixtures

## Provenance

These files are unmodified XML property-list `.AAE` adjustment sidecars from the osxphotos test suite (`https://github.com/RhetTbull/osxphotos`, MIT licence, Rhet Turnbull, commit `96af394764c65b90b5b14c2aeead307a14219281`). Every base64-encoded deflated `adjustmentData` payload has been audited and holds zero personal data (`faces: []`, no GPS, no names, no local paths).

- `IMG_3582.AAE`: verbatim copy of `tests/test-images/original_aae/IMG_3582.AAE` (`com.apple.Photos`, format version `1.11`, `adjustmentTimestamp: 2025-12-29T04:07:22Z`, `SmartBlackAndWhite` + `DepthEffect`).
- `IMG_O3582.AAE`: verbatim copy of `tests/test-images/original_aae/IMG_O3582.AAE` (`com.apple.camera`, format version `1.11`, `adjustmentTimestamp: 2025-05-26T14:27:06Z`, `DepthEffect`, `O`-stem original adjustment naming form).
- `IMG_1853.AAE`: verbatim copy of `tests/test-images/IMG_1853.AAE` (`com.apple.Photos`, format version `1.4`, `adjustmentTimestamp: 2024-06-01T22:19:30Z`, `LivePhotoKeyFrame`).
