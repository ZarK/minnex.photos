# osxphotos test records

`real-26.1` and `real-27.0` are the `PhotoInfo.asdict()` records of the test libraries of the osxphotos project
(https://github.com/RhetTbull/osxphotos, MIT licence, Rhet Turnbull, commit e1ebfa4e551cd05c10e16cc8eb2c5ccf27d8ca5c, files
`tests/test-Test-26.1.json` and `tests/test-Test-27.0_DevBeta.json`), one file per photo. Each file is as the exporter writes it: the record
plus `schema`, `exported_file` and `exported_variant`; the `path*` and `library` keys (the project author's computer) are removed.
The photos they describe are the project's own test photos (people, places and albums are the project's test data).

`generated` holds records made from one real record by changing the fields that the project's libraries do not exercise: bursts, a named pet,
a caption, favourite, rating, screenshot and source app. They prove only what the reader does with those fields, not what osxphotos writes for them.
`edited-variant.osxphotos.json` is made from `real-26.1/wedding.jpg.osxphotos.json` with `exported_variant` set to `edited`; it proves only what the reader does with the variant.
