#!/usr/bin/env python3
"""Build the text reader's expectations from independent references.

pixels:   OpenCV's bilinear resizes, cubic perspective warps and polygon fills of a synthetic
          picture, and its convex hulls, minimum-area rectangles and rectangle corners of point sets
          (testdata/expected/ai/text-reading-pixels).
readings: the reference pipeline's lines (text_reading_reference.py) for public corpus photos that
          OpenCV and libvips decode alike (testdata/expected/ai/text-reading-references.json). The
          photos are the ones the file already names, or those listed with --pictures.

Needs numpy, OpenCV and ONNX Runtime, and for readings the PP-OCRv6 models (--models, the folder
that holds PP-OCRv6_small_det_onnx, PP-OCRv6_medium_rec_onnx and PP-LCNet_x1_0_textline_ori_onnx).
"""

from __future__ import annotations

import argparse
import json
import random
from pathlib import Path

import cv2
import numpy as np

import text_reading_reference as reference

ROOT = Path(__file__).resolve().parents[2]
PIXELS = ROOT / "testdata" / "expected" / "ai" / "text-reading-pixels"
READINGS = ROOT / "testdata" / "expected" / "ai" / "text-reading-references.json"


def build_pixels(out: Path) -> None:
    out.mkdir(parents=True, exist_ok=True)
    rng = np.random.RandomState(20260929)
    h, w = 97, 211
    y, x = np.mgrid[0:h, 0:w]
    picture = np.zeros((h, w, 3), np.float64)
    picture[:, :, 0] = 40 + 150 * x / w
    picture[:, :, 1] = 200 - 120 * y / h
    picture[:, :, 2] = 128 + 60 * np.sin(x / 7.0) * np.cos(y / 5.0)
    picture += rng.normal(0, 18, picture.shape)
    # Dark strokes like letters: bars, a ring and a diagonal.
    picture[20:70, 30:36] = 20
    picture[20:26, 30:70] = 25
    cv2.circle(picture, (120, 48), 22, (15, 30, 10), 5)
    cv2.line(picture, (150, 85), (200, 10), (240, 240, 240), 4)
    picture = np.clip(np.round(picture), 0, 255).astype(np.uint8)
    cv2.imwrite(str(out / "source.png"), picture)

    manifest = {"source": "source.png", "resizes": [], "warps": []}
    for rw, rh in [(160, 80), (105, 48), (263, 121), (37, 19), (211, 48), (48, 97), (400, 30)]:
        name = f"resize-{rw}x{rh}.png"
        cv2.imwrite(str(out / name), cv2.resize(picture, (rw, rh)))
        manifest["resizes"].append({"file": name})

    def rotated(cx, cy, bw, bh, degrees):
        points = sorted(list(cv2.boxPoints(((cx, cy), (bw, bh), degrees))), key=lambda p: p[0])
        a, d = (0, 1) if points[1][1] > points[0][1] else (1, 0)
        b, c = (2, 3) if points[3][1] > points[2][1] else (3, 2)
        return [points[a], points[b], points[c], points[d]]

    quads = [
        rotated(100.3, 50.7, 120.0, 30.5, 15.0),  # a turned line inside the picture
        rotated(190.0, 20.0, 80.0, 24.0, -8.0),  # a line past the top right corner
        rotated(60.25, 48.5, 18.0, 75.0, 80.0),  # a standing line
        [[10.0, 12.0], [180.0, 18.0], [175.0, 60.0], [14.0, 52.0]],  # a quadrilateral in perspective
    ]
    for k, quad in enumerate(quads):
        points = np.array(quad, np.float32)
        width = int(max(np.linalg.norm(points[0] - points[1]), np.linalg.norm(points[2] - points[3])))
        height = int(max(np.linalg.norm(points[0] - points[3]), np.linalg.norm(points[1] - points[2])))
        target = np.float32([[0, 0], [width, 0], [width, height], [0, height]])
        transform = cv2.getPerspectiveTransform(points, target)
        crop = cv2.warpPerspective(picture, transform, (width, height), borderMode=cv2.BORDER_REPLICATE, flags=cv2.INTER_CUBIC)
        name = f"warp-{k}.png"
        cv2.imwrite(str(out / name), crop)
        manifest["warps"].append({"file": name, "corners": [[float(p[0]), float(p[1])] for p in np.array(quad, np.float32)]})
    (out / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8", newline="\n")

    # Triangles and quadrilaterals with whole-pixel corners inside or on the edge of their mask, as
    # the box score fills them; each mask row as its runs of filled pixels.
    generator = random.Random(20260929)
    polygons = []
    while len(polygons) < 300:
        ph, pw = generator.randint(2, 30), generator.randint(2, 90)
        count = generator.choice([3, 4, 4, 4])
        points = [(generator.randint(0, pw - 1), generator.randint(0, ph - 1)) for _ in range(count)]
        hull = cv2.convexHull(np.array(points, np.int32), clockwise=bool(generator.getrandbits(1))).reshape(-1, 2)
        if len(hull) < 3:
            continue
        mask = np.zeros((ph, pw), np.uint8)
        cv2.fillPoly(mask, hull.reshape(1, -1, 2), 1)
        runs = []
        for row in mask:
            edges = np.flatnonzero(np.diff(np.concatenate([[0], row, [0]])))
            runs.append(edges.reshape(-1, 2).tolist())
        polygons.append({"width": pw, "height": ph, "points": hull.tolist(), "runs": runs})
    (out / "polygon-masks.json").write_text(json.dumps({"polygons": polygons}, separators=(",", ":")) + "\n", encoding="utf-8", newline="\n")

    # Point sets the way the text reader boxes them, with OpenCV's convex hull, minimum-area rectangle
    # and rectangle corners, all in single precision: whole-pixel region points, the whole-pixel
    # corners of turned boxes, single-precision corners (as they are and truncated) and loose points.
    generator = random.Random(20260930)
    sets = []

    def add(points, integer):
        array = np.array(points, np.int32 if integer else np.float32)
        hull = cv2.convexHull(array, clockwise=False, returnPoints=True).reshape(-1, 2)
        rectangle = cv2.minAreaRect(array)
        sets.append({
            "integer": integer,
            "points": array.tolist(),
            "hull": hull.tolist(),
            "rectangle": [float(np.float32(value)) for value in (*rectangle[0], *rectangle[1], rectangle[2])],
            "corners": cv2.boxPoints(rectangle).tolist(),
        })

    def turned_box():
        center = (generator.uniform(20, 900), generator.uniform(20, 700))
        size = (generator.uniform(4, 400), generator.uniform(3, 60))
        return cv2.boxPoints((center, size, generator.uniform(-90, 0)))

    add([(5, 5)], True)
    add([(3, 4), (9, 4), (6, 4)], True)
    add([(2, 1), (2, 8)], True)
    add([(1, 1), (4, 4), (2, 2), (4, 4)], True)
    add([(0, 0), (10, 0), (10, 5), (0, 5)], True)
    add([(0.0, 0.0), (12.5, 0.0), (12.5, 3.25), (0.0, 3.25)], False)
    while len(sets) < 400:
        kind = len(sets) % 4
        if kind == 0:
            w, h = generator.randint(2, 200), generator.randint(2, 60)
            add([(generator.randint(0, w), generator.randint(0, h)) for _ in range(generator.randint(3, 60))], True)
        elif kind == 1:
            add([(int(round(float(x))), int(round(float(y)))) for x, y in turned_box()], True)
        elif kind == 2:
            corners = turned_box()
            truncate = generator.random() < 0.5
            add([(float(np.trunc(x)), float(np.trunc(y))) if truncate else (float(x), float(y)) for x, y in corners], False)
        else:
            add([(generator.uniform(0, 300), generator.uniform(0, 100)) for _ in range(generator.randint(3, 20))], False)
    (out / "rectangles.json").write_text(json.dumps({"rectangles": sets}, separators=(",", ":")) + "\n", encoding="utf-8", newline="\n")


def build_readings(models: str, pictures: list[str]) -> None:
    reader = reference.Reader(models, "cpu")
    entries = []
    for path in pictures:
        image = cv2.imdecode(np.fromfile(str(ROOT / path), np.uint8), cv2.IMREAD_COLOR)
        unturned = cv2.imdecode(np.fromfile(str(ROOT / path), np.uint8), cv2.IMREAD_COLOR | cv2.IMREAD_IGNORE_ORIENTATION)
        if max(image.shape[:2]) > 1024 or image.shape != unturned.shape or not np.array_equal(image, unturned):
            raise SystemExit(f"{path} must be at most 1024 px and carry no orientation, so both decoders read the same pixels")
        reading = reader.read(image)
        entries.append({
            "path": path,
            "lines": [{"box": line["box"], "text": line["text"], "score": line["score"], "turned": line["flip"], "p180": line["p180"]} for line in reading["lines"]],
        })
    document = {
        "models": "PP-OCRv6_small_det_onnx@28fe5895, PP-LCNet_x1_0_textline_ori_onnx@7fdcf3cf, PP-OCRv6_medium_rec_onnx@50c7eaca, CPU",
        "pictures": entries,
    }
    # One line of the file per text line, so a change of the reference reads as a short diff.
    parts = ["{", f' "models": {json.dumps(document["models"])},', ' "pictures": [']
    for index, entry in enumerate(document["pictures"]):
        parts.append(f'  {{"path": {json.dumps(entry["path"])}, "lines": [')
        parts += [f"   {json.dumps(line, ensure_ascii=False)}" + ("," if k < len(entry["lines"]) - 1 else "") for k, line in enumerate(entry["lines"])]
        parts.append("  ]}" + ("," if index < len(document["pictures"]) - 1 else ""))
    parts += [" ]", "}"]
    READINGS.write_text("\n".join(parts) + "\n", encoding="utf-8", newline="\n")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("what", choices=["pixels", "readings"])
    parser.add_argument("--models", help="the pp-ocrv6 models folder, for readings")
    parser.add_argument("--pictures", help="a file of repository-relative photo paths, for readings")
    args = parser.parse_args()
    if args.what == "pixels":
        build_pixels(PIXELS)
        return
    if not args.models:
        raise SystemExit("readings need --models")
    if args.pictures:
        pictures = [line.strip() for line in Path(args.pictures).read_text(encoding="utf-8").splitlines() if line.strip()]
    else:
        pictures = [entry["path"] for entry in json.loads(READINGS.read_text(encoding="utf-8"))["pictures"]]
    build_readings(args.models, pictures)


if __name__ == "__main__":
    main()
