#!/usr/bin/env python3
"""Builds the photo regression corpus (roadmap step W2.98) from the import-10k COCO photos.

The photos are public COCO 2017 pictures of the import-10k corpus. The copies get test dates and GPS positions from
`testdata/regression/trips-and-pets.csv`: a home town and four trips (Bergen, Lisbon and Porto after a flight to
Portugal, Rome after a flight to Italy, and a road trip through five towns in Scotland, one a day), so that trips form. `testdata/regression/pets.json` lists the files that show
a cat or a dog, which the corpus spreads over the trips and the home town.

Usage: build-regression-corpus.py <import-10k photos folder> <output folder>
The output folder holds `coco/<file>.jpg`: copies, with the test metadata written by exiftool. The originals stay as
they are.
"""
import csv
import re
import shutil
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
CSV = ROOT / "testdata" / "regression" / "trips-and-pets.csv"


def main() -> int:
    if len(sys.argv) != 3:
        print(__doc__)
        return 2
    photos, out = Path(sys.argv[1]), Path(sys.argv[2])
    rows = list(csv.DictReader(CSV.open(encoding="utf-8")))
    (out / "coco").mkdir(parents=True, exist_ok=True)
    for row in rows:
        # A row names a file in the output's coco folder, never a path that leaves it.
        if not re.fullmatch(r"coco/\d+\.jpg", row["SourceFile"]):
            print(f"not a corpus file name: {row['SourceFile']}")
            return 1
        source = photos / "coco_2017" / Path(row["SourceFile"]).name
        if not source.exists():
            print(f"missing {source}")
            return 1
        shutil.copyfile(source, out / row["SourceFile"])
    prepared = out / "trips-and-pets.csv"
    with prepared.open("w", newline="", encoding="utf-8") as handle:
        writer = csv.DictWriter(handle, fieldnames=list(rows[0].keys()))
        writer.writeheader()
        for row in rows:
            writer.writerow({**row, "SourceFile": (out / row["SourceFile"]).as_posix()})
    subprocess.run(["exiftool", f"-csv={prepared}", "-overwrite_original", "-q", "-q", str(out / "coco")], check=True)
    prepared.unlink()
    print(f"{len(rows)} photos written to {out}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
