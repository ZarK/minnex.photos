#!/usr/bin/env python3
"""Build derived-thumbnail expectations from real corpus media contracts."""

from __future__ import annotations

import base64
import hashlib
import json
import os
import shutil
import struct
import subprocess
import tempfile
import zipfile
from collections import Counter
from pathlib import Path
from typing import Any

import media_tools

ROOT = Path(__file__).resolve().parents[2]
MANIFEST_ROOT = ROOT / "testdata" / "manifests"
EXPECTED_ROOT = ROOT / "testdata" / "expected"
FIXTURE_ROOT = ROOT / "testdata" / "fixtures"
CORPUS_ROOT = ROOT / "testdata" / "corpora"
GENERATED_AT = "2026-08-13T00:00:00Z"
FACES_EXCLUSION = (
    "Face and biometric profiles do not require thumbnail expectations "
    "without visual-thumbnail coverage."
)
THUMBNAIL_TIERS = (
    ("small", 256, 82),
    ("medium", 512, 85),
    ("large", 1024, 88),
)
SUCCESS_DECODE_PATHS = {
    "libvips-still",
    "ffmpeg-heif",
    "raw-preview",
    "raw-full",
    "image-prep",
    "ffmpeg-keyframe",
}
RAW_FORMATS = {
    "3fr",
    "ari",
    "arq",
    "arw",
    "craw",
    "cr2",
    "cr3",
    "crm",
    "crw",
    "cs1",
    "dcr",
    "dng",
    "eip",
    "erf",
    "fff",
    "gpr",
    "iiq",
    "kdc",
    "mdc",
    "mef",
    "mos",
    "mrw",
    "nef",
    "nrw",
    "orf",
    "ori",
    "pef",
    "raf",
    "raw",
    "rw2",
    "rwl",
    "sr2",
    "sraw",
    "srf",
    "srw",
    "sti",
    "x3f",
}
FAST_STILL_FORMATS = {
    "apng",
    "gif",
    "jpe",
    "jpeg",
    "jpg",
    "ora",
    "png",
    "svg",
    "tif",
    "tiff",
    "webp",
}
ORIENTATION_SWAP = {5, 6, 7, 8, "5", "6", "7", "8"}
NEGATIVE_FAILURES = {
    "negative_zero_byte_jpg": "zero_byte",
    "negative_truncated_jpeg": "corrupt_truncated",
    "negative_wrong_extension_jpg": "wrong_extension",
    "negative_unsupported_raw": "unsupported_raw",
    "negative_unreadable_source": "source_unreadable",
    "negative_truncated_gif": "suspiciously_small",
    "negative_unsupported_noise_bin": "decode_failed",
    "negative_malformed_takeout_json": "not_applicable",
}
REQUIRED_NEGATIVE_FAILURES = {
    "corrupt_truncated",
    "zero_byte",
    "wrong_extension",
    "unsupported_raw",
    "source_unreadable",
    "suspiciously_small",
}
CANONICAL_FIELDS = (
    "captured_at",
    "captured_at_precision",
    "captured_at_timezone",
    "latitude",
    "longitude",
    "altitude",
    "camera_make",
    "camera_model",
    "lens_model",
    "width",
    "height",
    "dimensions",
    "duration_seconds",
    "orientation",
    "mime_type",
    "title",
    "description",
    "keywords",
    "display_name",
)


def read_json(path: Path) -> dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8"))


def write_json(path: Path, payload: dict[str, Any], *, indent: int | str = 2) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    rendered = json.dumps(payload, indent=indent, sort_keys=True, ensure_ascii=False) + "\n"
    temp_path = path.with_name(f".{path.name}.{os.getpid()}.tmp")
    try:
        with temp_path.open("w", encoding="utf-8", newline="\n") as handle:
            handle.write(rendered)
        os.replace(temp_path, path)
    finally:
        if temp_path.exists():
            temp_path.unlink(missing_ok=True)


def source_ref(item: dict[str, Any]) -> dict[str, Any]:
    return {
        "item_id": item["id"],
        "relative_path": item["relative_path"],
        "sha256": item["sha256"],
        "byte_size": item["byte_size"],
    }


def capability(item: dict[str, Any], name: str) -> dict[str, Any]:
    expected = item.get("expected")
    if not isinstance(expected, dict):
        return {}
    capabilities = expected.get("capabilities")
    if not isinstance(capabilities, dict):
        return {}
    entry = capabilities.get(name)
    return entry if isinstance(entry, dict) else {}


def thumbnail_capability_state(item: dict[str, Any]) -> str | None:
    state = capability(item, "thumbnail_generation").get("state")
    return state if isinstance(state, str) else None


def scaled_dimensions(width: int, height: int, max_dimension: int) -> tuple[int, int]:
    longest = max(width, height)
    if longest <= max_dimension:
        return width, height
    scale = max_dimension / longest
    return max(1, round(width * scale)), max(1, round(height * scale))


def orientation_case(width: int, height: int, orientation: Any) -> str:
    if orientation in ORIENTATION_SWAP:
        return "rotated"
    if width == height:
        return "square"
    if height > width:
        return "portrait"
    return "landscape"


def correct_dimensions(
    width: int, height: int, orientation: Any
) -> tuple[int, int, str]:
    if orientation in ORIENTATION_SWAP:
        return height, width, "orientation-swap"
    if orientation in {1, "1", None}:
        return width, height, "none"
    return width, height, "orientation-preserve"


def load_thumbnail_fixtures() -> dict[str, dict[str, Any]]:
    fixtures: dict[str, dict[str, Any]] = {}
    thumb_root = EXPECTED_ROOT / "thumbnails"
    if not thumb_root.is_dir():
        return fixtures
    for path in thumb_root.glob("*.json"):
        if path.name.endswith(".expected.json"):
            continue
        payload = read_json(path)
        artifact = payload.get("parsed_json")
        if not isinstance(artifact, dict):
            continue
        source = artifact.get("source")
        if isinstance(source, dict) and isinstance(source.get("item_id"), str):
            fixtures[source["item_id"]] = artifact
    return fixtures


def load_fingerprint_decode_paths() -> dict[str, str]:
    paths: dict[str, str] = {}
    fingerprint_root = EXPECTED_ROOT / "fingerprints"
    if not fingerprint_root.is_dir():
        return paths
    for path in fingerprint_root.glob("*.json"):
        payload = read_json(path)
        artifact = payload.get("parsed_json")
        if not isinstance(artifact, dict):
            continue
        source = artifact.get("source")
        decode_path = artifact.get("decode_path")
        if (
            isinstance(source, dict)
            and isinstance(source.get("item_id"), str)
            and isinstance(decode_path, str)
        ):
            paths[source["item_id"]] = decode_path
    return paths


def load_resolution_items(profile: str) -> dict[str, dict[str, Any]]:
    path = EXPECTED_ROOT / "resolution" / f"{profile}.expected.json"
    if not path.is_file():
        return {}
    payload = read_json(path)
    items: dict[str, dict[str, Any]] = {}
    for item in payload.get("items", []):
        if isinstance(item, dict) and isinstance(item.get("source"), dict):
            item_id = item["source"].get("item_id")
            if isinstance(item_id, str):
                items[item_id] = item
    return items


def item_duration(
    item: dict[str, Any], resolution: dict[str, Any] | None
) -> float | None:
    if resolution is not None:
        value = (resolution.get("canonical_fields") or {}).get("duration_seconds")
        if isinstance(value, (int, float)) and not isinstance(value, bool):
            return float(value)
    expected = item.get("expected")
    if isinstance(expected, dict):
        value = expected.get("duration_seconds")
        if isinstance(value, (int, float)) and not isinstance(value, bool):
            return float(value)
    return None


def parse_positive_int(value: Any) -> int | None:
    if isinstance(value, bool) or not isinstance(value, int) or value <= 0:
        return None
    return value


def load_exiftool_fixture_dimensions(
    item: dict[str, Any],
) -> tuple[int, int] | None:
    item_id = item.get("id")
    sha256 = item.get("sha256")
    if not isinstance(item_id, str) or not isinstance(sha256, str):
        return None
    fixture_path = FIXTURE_ROOT / "exiftool" / f"{item_id}.{sha256}.json"
    if not fixture_path.is_file():
        return None
    payload = read_json(fixture_path)
    parsed = payload.get("parsed_json")
    record = (
        parsed[0]
        if isinstance(parsed, list) and parsed and isinstance(parsed[0], dict)
        else (parsed if isinstance(parsed, dict) else None)
    )
    if record is None:
        return None
    image_size = record.get("Composite:ImageSize")
    if isinstance(image_size, str):
        parts = image_size.replace("x", " ").split()
        if len(parts) == 2 and parts[0].isdigit() and parts[1].isdigit():
            width, height = int(parts[0]), int(parts[1])
            if width > 0 and height > 0:
                return width, height
    for group in ("Composite", "File", "FlashPix", "CanonRaw", "MIFF", "MNG"):
        width = parse_positive_int(record.get(f"{group}:ImageWidth"))
        height = parse_positive_int(record.get(f"{group}:ImageHeight"))
        if width is not None and height is not None:
            return width, height
    return None


def measure_source_dimensions(
    profile: str, item: dict[str, Any]
) -> tuple[int, int] | None:
    relative_path = item.get("relative_path")
    if not isinstance(relative_path, str):
        return None
    source_path = ROOT / "testdata" / "corpora" / profile / relative_path
    if not source_path.is_file():
        return None
    item_format = str(item.get("format") or "").lower()
    if item_format == "ora":
        try:
            with zipfile.ZipFile(source_path, "r") as archive:
                for member in ("mergedimage.png", "Thumbnails/thumbnail.png"):
                    if member in archive.namelist():
                        header = archive.read(member)[:24]
                        if len(header) >= 24 and header[:8] == b"\x89PNG\r\n\x1a\n":
                            width, height = struct.unpack(">II", header[16:24])
                            if width > 0 and height > 0:
                                return width, height
        except (OSError, zipfile.BadZipFile, struct.error):
            return None
    if item_format == "ari":
        try:
            header = source_path.read_bytes()[:40]
            if len(header) >= 32 and header[:4] == b"ARRI":
                if header[4:8] == b"\x12\x34\x56\x78":
                    endian = "<"
                elif header[4:8] == b"\x78\x56\x34\x12":
                    endian = ">"
                else:
                    return None
                width, height = struct.unpack(f"{endian}II", header[20:28])
                if width > 0 and height > 0:
                    return width, height
        except (OSError, struct.error):
            return None
    if item_format == "eip":
        exiftool = shutil.which("exiftool")
        if exiftool is not None:
            try:
                with zipfile.ZipFile(source_path, "r") as archive:
                    for member in archive.namelist():
                        ext = Path(member).suffix.lstrip(".").lower()
                        if ext in RAW_FORMATS and ext != "eip":
                            raw_bytes = archive.read(member)
                            result = subprocess.run(
                                [exiftool, "-s3", "-Composite:ImageSize", "-"],
                                input=raw_bytes,
                                check=False,
                                capture_output=True,
                                timeout=30,
                            )
                            parts = result.stdout.decode("utf-8", errors="replace").replace("x", " ").split()
                            if result.returncode == 0 and len(parts) == 2 and parts[0].isdigit() and parts[1].isdigit():
                                width, height = int(parts[0]), int(parts[1])
                                if width > 0 and height > 0:
                                    return width, height
            except (OSError, zipfile.BadZipFile, subprocess.TimeoutExpired):
                pass
    if item_format in RAW_FORMATS:
        dcraw_emu = shutil.which("dcraw_emu") or str(ROOT / "build" / "local-sidecar" / "tools" / "dcraw_emu")
        if Path(dcraw_emu).is_file():
            try:
                with tempfile.TemporaryDirectory(prefix="minnex-raw-dim-") as temp_dir:
                    out_ppm = Path(temp_dir) / "probe.ppm"
                    result = subprocess.run(
                        [dcraw_emu, "-q", "0", "-Z", str(out_ppm), str(source_path)],
                        check=False,
                        capture_output=True,
                        timeout=60,
                    )
                    if result.returncode == 0 and out_ppm.is_file():
                        head = out_ppm.read_bytes()[:64].decode("ascii", errors="replace")
                        tokens = [tok for tok in head.split() if not tok.startswith("#")]
                        if len(tokens) >= 3 and tokens[0] in {"P5", "P6"} and tokens[1].isdigit() and tokens[2].isdigit():
                            width, height = int(tokens[1]), int(tokens[2])
                            if width > 0 and height > 0:
                                return width, height
            except (OSError, subprocess.TimeoutExpired):
                pass
    if item_format in {"j2c", "exr"}:
        ffprobe = shutil.which("ffprobe")
        if ffprobe is not None:
            try:
                result = subprocess.run(
                    [
                        ffprobe,
                        "-v",
                        "error",
                        "-select_streams",
                        "v:0",
                        "-show_entries",
                        "stream=width,height",
                        "-of",
                        "csv=p=0:s=x",
                        str(source_path),
                    ],
                    check=False,
                    capture_output=True,
                    text=True,
                    timeout=30,
                )
                parts = result.stdout.strip().split("x")
                if result.returncode == 0 and len(parts) == 2:
                    width, height = int(parts[0]), int(parts[1])
                    if width > 0 and height > 0:
                        return width, height
            except (OSError, ValueError, subprocess.TimeoutExpired):
                pass
    magick = shutil.which("magick")
    if magick is None:
        return None
    magick_input = f"dcm:{source_path}[0]" if item_format == "dcm" else f"{source_path}[0]"
    try:
        result = subprocess.run(
            [
                magick,
                magick_input,
                "-auto-orient",
                "-format",
                "%w %h",
                "info:",
            ],
            check=False,
            capture_output=True,
            text=True,
            timeout=30,
        )
    except (OSError, subprocess.TimeoutExpired):
        return None
    parts = result.stdout.strip().split()
    if result.returncode != 0 or len(parts) != 2:
        return None
    try:
        width = int(parts[0])
        height = int(parts[1])
    except ValueError:
        return None
    if width <= 0 or height <= 0:
        return None
    return width, height


def dimensions_for(
    item: dict[str, Any],
    resolution: dict[str, Any] | None,
    thumbnail_fixture: dict[str, Any] | None,
    profile: str,
) -> tuple[int, int, int, int, Any] | None:
    if thumbnail_fixture is not None:
        source_dimensions = thumbnail_fixture.get("source_dimensions")
        if isinstance(source_dimensions, dict):
            width = source_dimensions.get("width")
            height = source_dimensions.get("height")
            if (
                isinstance(width, int)
                and isinstance(height, int)
                and width > 0
                and height > 0
            ):
                return width, height, width, height, None
    orientation = None
    width = None
    height = None
    if resolution is not None:
        fields = resolution.get("canonical_fields") or {}
        width = fields.get("width")
        height = fields.get("height")
        orientation = fields.get("orientation")
    expected = item.get("expected")
    if isinstance(expected, dict):
        if not isinstance(width, int):
            width = expected.get("width")
        if not isinstance(height, int):
            height = expected.get("height")
    if isinstance(width, int) and isinstance(height, int) and width > 0 and height > 0:
        corrected_width, corrected_height, _applied = correct_dimensions(
            width, height, orientation
        )
        return width, height, corrected_width, corrected_height, orientation
    exiftool_dims = load_exiftool_fixture_dimensions(item)
    if exiftool_dims is not None:
        width, height = exiftool_dims
        corrected_width, corrected_height, _applied = correct_dimensions(
            width, height, orientation
        )
        return width, height, corrected_width, corrected_height, orientation
    measured = measure_source_dimensions(profile, item)
    if measured is not None:
        width, height = measured
        return width, height, width, height, orientation
    return None


def decode_path_for(
    item: dict[str, Any],
    fingerprint_path: str | None,
    status: str,
    profile: str | None = None,
) -> str | None:
    if status == "not_applicable":
        return None
    if status == "failed":
        return "failed"
    item_format = str(item.get("format") or "").lower()
    if item.get("kind") == "video":
        return "ffmpeg-keyframe"
    if fingerprint_path in SUCCESS_DECODE_PATHS:
        return fingerprint_path
    if item_format in media_tools.HEIF_FORMATS:
        relative_path = item.get("relative_path")
        source = (
            CORPUS_ROOT / profile / relative_path
            if profile and isinstance(relative_path, str)
            else None
        )
        return media_tools.heif_decode_path(source, item_format)
    if item_format == "ari":
        return "raw-full"
    if item_format in RAW_FORMATS:
        return "raw-preview"
    if item_format in FAST_STILL_FORMATS:
        return "libvips-still"
    strategy = capability(item, "thumbnail_generation").get("strategy")
    if strategy in {"raw-preview", "embedded-preview"}:
        return "raw-preview"
    if strategy in {"ffmpeg-keyframe", "representative-frame"}:
        return "ffmpeg-keyframe"
    if strategy in {"image-decode", "decoded-image"}:
        return "libvips-still"
    return "image-prep"


def status_for(item: dict[str, Any]) -> tuple[str, str | None]:
    item_id = item["id"]
    if item_id in NEGATIVE_FAILURES:
        reason = NEGATIVE_FAILURES[item_id]
        if reason == "not_applicable":
            return "not_applicable", None
        if reason == "suspiciously_small":
            return "generated", "suspiciously_small"
        return "failed", reason
    if item.get("media_class") == "negative" and item.get("kind") != "sidecar":
        return "failed", "decode_failed"
    if item.get("kind") == "sidecar":
        return "not_applicable", None
    state = thumbnail_capability_state(item)
    if state == "not_applicable":
        return "not_applicable", None
    if state == "blocked":
        return "failed", "render_required"
    if item.get("byte_size") == 0:
        return "failed", "zero_byte"
    return "generated", None


def artifact_rows(
    item: dict[str, Any],
    decode_path: str,
    width: int,
    height: int,
) -> list[dict[str, Any]]:
    shard = item["id"][:2]
    lineage = source_ref(item)
    artifacts: list[dict[str, Any]] = []
    for name, max_dimension, quality in THUMBNAIL_TIERS:
        tier_width, tier_height = scaled_dimensions(width, height, max_dimension)
        artifacts.append(
            {
                "id": f"{item['id']}_{name}",
                "size_tier": name,
                "format": "jpeg",
                "width": tier_width,
                "height": tier_height,
                "quality": quality,
                "max_dimension": max_dimension,
                "artifact_class": "derived_thumbnail",
                "decode_path": decode_path,
                "encode_path": "libvips-jpeg",
                "source_lineage": lineage,
                "path": f"thumbnails/{shard}/{item['id']}_{name}.jpg",
            }
        )
    return artifacts


def build_item(
    item: dict[str, Any],
    resolution: dict[str, Any] | None,
    thumbnail_fixture: dict[str, Any] | None,
    fingerprint_path: str | None,
    profile: str,
) -> dict[str, Any]:
    status, failure_reason = status_for(item)
    decode_path = decode_path_for(item, fingerprint_path, status, profile)
    dims = dimensions_for(item, resolution, thumbnail_fixture, profile)
    warnings: list[str] = []
    orientation = None
    source_width = source_height = corrected_width = corrected_height = None
    if dims is not None:
        source_width, source_height, corrected_width, corrected_height, orientation = (
            dims
        )
        if max(corrected_width, corrected_height) < 32:
            warnings.append("suspiciously_small_decoded_image")
            if failure_reason is None and status == "generated":
                failure_reason = "suspiciously_small"
    duration = item_duration(item, resolution)
    if (
        status == "generated"
        and item.get("kind") == "video"
        and duration is not None
        and duration <= 1.0
    ):
        warnings.append("short_video_first_frame_fallback")

    payload: dict[str, Any] = {
        "source": source_ref(item),
        "thumbnail_status": status,
        "decode_path": decode_path,
        "encode_path": "libvips-jpeg" if status == "generated" else None,
        "artifact_class": "derived_thumbnail" if status == "generated" else None,
        "failure_reason": failure_reason if status != "not_applicable" else None,
        "warning_expectations": warnings,
        "artifacts": [],
        "corrected_aspect_ratio": None,
        "source_dimensions": None,
        "corrected_dimensions": None,
        "orientation_applied": None,
        "orientation_case": None,
        "thumbnail_path_template": None,
    }
    if status == "generated" and dims is not None:
        payload.update(
            {
                "corrected_aspect_ratio": round(corrected_width / corrected_height, 6),
                "source_dimensions": {"width": source_width, "height": source_height},
                "corrected_dimensions": {
                    "width": corrected_width,
                    "height": corrected_height,
                },
                "orientation_applied": (
                    "auto-orient-first-frame-or-keyframe"
                    if thumbnail_fixture is not None
                    else correct_dimensions(source_width, source_height, orientation)[2]
                ),
                "orientation_case": orientation_case(
                    corrected_width, corrected_height, orientation
                ),
                "thumbnail_path_template": (
                    f"thumbnails/{item['id'][:2]}/{item['id']}_{{size}}.jpg"
                ),
                "artifacts": artifact_rows(
                    item,
                    decode_path or "libvips-still",
                    corrected_width,
                    corrected_height,
                ),
            }
        )
    elif status == "generated":
        payload.update(
            {
                "thumbnail_status": "failed",
                "decode_path": "failed",
                "encode_path": None,
                "artifact_class": None,
                "failure_reason": "decode_failed",
            }
        )
    return payload


def excluded_profiles() -> dict[str, str]:
    return {"faces": FACES_EXCLUSION}


def summary_for(
    profile: str,
    corpus: dict[str, Any],
    items: list[dict[str, Any]],
    extra: dict[str, Any] | None = None,
) -> dict[str, Any]:
    statuses = Counter(item["thumbnail_status"] for item in items)
    decode_paths = Counter(
        item["decode_path"]
        for item in items
        if isinstance(item.get("decode_path"), str)
    )
    orientation = {
        case: [
            item["source"]["item_id"]
            for item in items
            if item.get("orientation_case") == case
        ]
        for case in ("landscape", "portrait", "square", "rotated")
    }
    artifact_count = sum(len(item.get("artifacts") or []) for item in items)
    summary: dict[str, Any] = {
        "item_count": len(corpus.get("items") or items),
        "generated_count": statuses.get("generated", 0),
        "failed_count": statuses.get("failed", 0),
        "not_applicable_count": statuses.get("not_applicable", 0),
        "artifact_count": artifact_count,
        "decode_path_distribution": dict(sorted(decode_paths.items())),
        "orientation_coverage": orientation,
        "cache_miss_uses_same_generator": True,
        "separate_artifacts_per_source_file": True,
    }
    if extra:
        summary.update(extra)
    return summary


def build_item_profile(profile: str) -> dict[str, Any]:
    corpus = read_json(MANIFEST_ROOT / f"{profile}.manifest.json")
    resolution_by_id = load_resolution_items(profile)
    thumbnail_fixtures = load_thumbnail_fixtures()
    fingerprint_paths = load_fingerprint_decode_paths()
    items = [
        build_item(
            item,
            resolution_by_id.get(item["id"]),
            thumbnail_fixtures.get(item["id"]),
            fingerprint_paths.get(item["id"]),
            profile,
        )
        for item in corpus["items"]
        if isinstance(item, dict)
    ]
    extra: dict[str, Any] = {}
    if profile == "extended-formats":
        extra["fallback_expectations"] = [
            {
                "id": "raw_preview_missing_uses_full_decode",
                "when": "raw_embedded_preview_missing",
                "decode_path": "raw-full",
                "warning": "raw_preview_missing_using_full_decode",
            },
            {
                "id": "heic_platform_codec_uses_image_prep",
                "when": "heic_libheif_unavailable",
                "decode_path": "image-prep",
                "warning": "heic_image_prep_fallback",
            },
            {
                "id": "long_tail_render_required_fails_item",
                "when": "editor_vector_render_required",
                "decode_path": "failed",
                "warning": None,
            },
        ]
        extra["rotated_item_ids"] = [
            item["source"]["item_id"]
            for item in items
            if item.get("orientation_case") == "rotated"
        ]
    if profile == "video":
        extra["fallback_expectations"] = [
            {
                "id": "short_video_uses_first_frame",
                "when": "duration_seconds_at_or_below_keyframe_seek",
                "decode_path": "ffmpeg-keyframe",
                "decode_source": {
                    "seek_seconds": 0,
                    "fallback_from_seconds": 1,
                },
            }
        ]
        extra["failed_keyframe_item_ids"] = [
            item["source"]["item_id"]
            for item in items
            if item["thumbnail_status"] == "failed"
        ]
    if profile == "negative":
        extra["failure_coverage"] = {
            reason: [
                item["source"]["item_id"]
                for item in items
                if item.get("failure_reason") == reason
            ]
            for reason in sorted(REQUIRED_NEGATIVE_FAILURES)
        }
    if profile == "standard":
        extra["orientation_cases_required"] = ["landscape", "portrait", "square"]
    return {
        "$schema": "expected-output-manifest.schema.json",
        "schema_version": 1,
        "corpus_id": profile,
        "family": "thumbnails",
        "generated_at": GENERATED_AT,
        "description": thumbnail_description(profile),
        "source_manifest": f"testdata/manifests/{profile}.manifest.json",
        "summary": summary_for(profile, corpus, items, extra),
        "items": items,
        "excluded_profiles": excluded_profiles(),
    }


def thumbnail_description(profile: str) -> str:
    return {
        "standard": "Derived thumbnail expectations for every successful standard-corpus media item.",
        "extended-formats": "Format-specific thumbnail decode, fallback, and failure expectations.",
        "video": "Video keyframe and short-video fallback thumbnail expectations.",
        "realworld": "Real-world import thumbnail expectations with one artifact set per source file.",
        "negative": "Negative thumbnail failure expectations for corrupt, empty, unsupported, and unreadable media.",
    }[profile]


def build_retrieval_profile() -> dict[str, Any]:
    corpus = read_json(MANIFEST_ROOT / "retrieval.manifest.json")
    groups = read_json(MANIFEST_ROOT / "retrieval.groups.json")
    isolation = []
    for group in groups.get("duplicate_groups", []):
        members = [
            member for member in group.get("members", []) if isinstance(member, str)
        ]
        isolation.append(
            {
                "group_id": group["id"],
                "library_items_per_source_file": True,
                "cross_file_value_harvesting": False,
                "distinct_thumbnail_artifacts": True,
                "member_ids": members,
                "artifact_id_prefixes": [f"{member_id}_" for member_id in members],
            }
        )
    for group in groups.get("similarity_groups", []):
        members = [
            member for member in group.get("members", []) if isinstance(member, str)
        ]
        isolation.append(
            {
                "group_id": group["id"],
                "library_items_per_source_file": True,
                "cross_file_value_harvesting": False,
                "distinct_thumbnail_artifacts": True,
                "member_ids": members,
                "artifact_id_prefixes": [f"{member_id}_" for member_id in members],
            }
        )
    item_ids = [item["id"] for item in corpus["items"] if isinstance(item, dict)]
    shard_prefixes = sorted({item_id[:2] for item_id in item_ids})
    return {
        "$schema": "expected-output-manifest.schema.json",
        "schema_version": 1,
        "corpus_id": "retrieval",
        "family": "thumbnails",
        "generated_at": GENERATED_AT,
        "description": "Visually related or byte-similar retrieval files still receive separate thumbnail artifacts.",
        "source_manifest": "testdata/manifests/retrieval.manifest.json",
        "source_group_manifest": "testdata/manifests/retrieval.groups.json",
        "summary": {
            "item_count": len(item_ids),
            "generated_count": len(item_ids),
            "failed_count": 0,
            "not_applicable_count": 0,
            "artifact_count": len(item_ids) * 3,
            "shard_prefix_count": len(shard_prefixes),
            "separate_artifacts_per_source_file": True,
            "cache_miss_uses_same_generator": True,
            "duplicate_fusion_count": 0,
        },
        "isolation_expectations": isolation,
        "excluded_profiles": excluded_profiles(),
    }


def template_decode_path(template: dict[str, Any]) -> str | None:
    state = thumbnail_capability_state(template)
    if state == "not_applicable":
        return None
    return decode_path_for(template, None, "generated")


def build_import_10k_profile() -> dict[str, Any]:
    corpus = read_json(MANIFEST_ROOT / "import-10k.manifest.json")
    templates = []
    generated_items = 0
    skipped_items = 0
    for template in corpus.get("scale_template_expectations") or []:
        status, failure_reason = status_for(
            {
                "id": template["item_id"],
                "kind": "sidecar"
                if str(template.get("relative_path", "")).endswith(".json")
                else "image",
                "format": Path(template["relative_path"]).suffix.lstrip(".").lower(),
                "expected": template.get("expected"),
                "media_class": "native_real",
                "byte_size": 1,
            }
        )
        if template["item_id"] == "template_sidecar_json":
            status, failure_reason = "not_applicable", None
        decode_path = (
            template_decode_path(template)
            if status == "generated"
            else (None if status == "not_applicable" else "failed")
        )
        templates.append(
            {
                "item_id": template["item_id"],
                "relative_path": template["relative_path"],
                "thumbnail_status": status,
                "decode_path": decode_path,
                "encode_path": "libvips-jpeg" if status == "generated" else None,
                "artifact_class": "derived_thumbnail"
                if status == "generated"
                else None,
                "failure_reason": failure_reason,
                "size_tiers": ["small", "medium", "large"]
                if status == "generated"
                else [],
            }
        )
    template_status = {
        entry["item_id"]: entry["thumbnail_status"] for entry in templates
    }
    shard_prefixes = set()
    failed_items = 0
    for item in corpus["items"]:
        if not isinstance(item, dict):
            continue
        shard_prefixes.add(str(item["id"])[:2])
        expected = item.get("expected") or {}
        template_id = expected.get("scale_template_expectation_ref")
        if isinstance(template_id, str) and template_id in template_status:
            status = template_status[template_id]
        else:
            status, _reason = status_for(item)
        if item.get("kind") == "sidecar":
            status = "not_applicable"
        if status == "generated":
            generated_items += 1
        elif status == "failed":
            failed_items += 1
        else:
            skipped_items += 1
    return {
        "$schema": "expected-output-manifest.schema.json",
        "schema_version": 1,
        "corpus_id": "import-10k",
        "family": "thumbnails",
        "generated_at": GENERATED_AT,
        "description": "Compact thumbnail expectations for generated high-count import records.",
        "source_manifest": "testdata/manifests/import-10k.manifest.json",
        "summary": {
            "item_count": len(corpus["items"]),
            "generated_count": generated_items,
            "failed_count": failed_items,
            "not_applicable_count": skipped_items,
            "artifact_count": generated_items * 3,
            "shard_prefix_count": len(shard_prefixes),
            "template_fixture_strategy": "scale_template_expectation_ref",
            "template_reference_count": len(templates),
            "high_count_summary_bounded": True,
            "separate_artifacts_per_source_file": True,
            "cache_miss_uses_same_generator": True,
        },
        "template_expectations": templates,
        "excluded_profiles": excluded_profiles(),
    }


def update_standard_corpus_fields(payload: dict[str, Any]) -> None:
    manifest_path = MANIFEST_ROOT / "standard.manifest.json"
    manifest = read_json(manifest_path)
    by_id = {item["source"]["item_id"]: item for item in payload["items"]}
    for item in manifest["items"]:
        expectation = by_id[item["id"]]
        expected = item.setdefault("expected", {})
        expected["corrected_aspect_ratio"] = expectation["corrected_aspect_ratio"]
        expected["orientation_case"] = expectation["orientation_case"]
        expected["thumbnail_decode_path"] = expectation["decode_path"]
        expected["thumbnail_dimensions"] = {
            "source": expectation["source_dimensions"],
            "corrected": expectation["corrected_dimensions"],
            "small": {
                "width": expectation["artifacts"][0]["width"],
                "height": expectation["artifacts"][0]["height"],
            },
            "medium": {
                "width": expectation["artifacts"][1]["width"],
                "height": expectation["artifacts"][1]["height"],
            },
            "large": {
                "width": expectation["artifacts"][2]["width"],
                "height": expectation["artifacts"][2]["height"],
            },
        }
    manifest_path.write_text(
        json.dumps(manifest, indent=2, ensure_ascii=False) + "\n",
        encoding="utf-8",
    )


def sha256_hex(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def ensure_negative_items() -> None:
    unsupported_raw = b"II*\x00CR\x02"
    unreadable = b"\x00"
    additions = [
        {
            "id": "negative_unsupported_raw",
            "relative_path": "photos/minnex_fixtures/negative/unsupported.cr2",
            "format": "cr2",
            "kind": "image",
            "data": unsupported_raw,
            "exif_error": "File format is not recognized",
        },
        {
            "id": "negative_unreadable_source",
            "relative_path": "photos/minnex_fixtures/negative/unreadable.jpg",
            "format": "jpg",
            "kind": "image",
            "data": unreadable,
            "exif_error": "File is empty or unreadable",
        },
    ]
    manifest_path = MANIFEST_ROOT / "negative.manifest.json"
    manifest = read_json(manifest_path)
    existing = {item["id"] for item in manifest["items"]}
    added: list[dict[str, Any]] = []
    for spec in additions:
        digest = sha256_hex(spec["data"])
        encoded = base64.b64encode(spec["data"]).decode("ascii")
        item = {
            "byte_size": len(spec["data"]),
            "fixture": {
                "byte_size": len(spec["data"]),
                "content": encoded,
                "encoding": "base64",
                "sha256": digest,
            },
            "format": spec["format"],
            "id": spec["id"],
            "kind": spec["kind"],
            "media_class": "negative",
            "relative_path": spec["relative_path"],
            "sha256": digest,
            "source": {
                "attribution": "Minnex.Photos test fixtures",
                "citation_key": "minnex_test_fixture",
                "dataset": "minnex_test_fixture",
                "landing_url": "https://github.com/ZarK/minnex.photos/issues/247",
                "license": "CC0-1.0",
                "license_name": "Creative Commons Zero v1.0 Universal",
                "redistribution": "download_by_script",
            },
        }
        if spec["id"] not in existing:
            manifest["items"].append(item)
            added.append({**spec, "item": item})
        else:
            added.append(
                {
                    **spec,
                    "item": next(
                        row for row in manifest["items"] if row["id"] == spec["id"]
                    ),
                }
            )
    if any(spec["id"] not in existing for spec in additions):
        manifest_path.write_text(
            json.dumps(manifest, indent="\t", ensure_ascii=False) + "\n",
            encoding="utf-8",
        )

    for spec in added:
        item = spec["item"]
        fixture_name = f"{item['id']}.{item['sha256']}.json"
        fixture_path = FIXTURE_ROOT / "exiftool" / fixture_name
        if not fixture_path.is_file():
            parsed = [
                {
                    "ExifTool:Error": spec["exif_error"],
                    "ExifTool:ExifToolVersion": 12.96,
                    "File:Directory": str(Path(item["relative_path"]).parent).replace(
                        "\\", "/"
                    ),
                    "File:FileName": Path(item["relative_path"]).name,
                    "File:FileSize": item["byte_size"],
                    "SourceFile": item["relative_path"],
                }
            ]
            write_json(
                fixture_path,
                {
                    "command": [
                        "exiftool",
                        "-json",
                        "-G",
                        "-n",
                        "--FileModifyDate",
                        "--FileAccessDate",
                        "--FileInodeChangeDate",
                        "--FilePermissions",
                        item["relative_path"],
                    ],
                    "exit_code": 1,
                    "parsed_json": parsed,
                    "schema_version": 1,
                    "source": source_ref(item),
                    "stderr": "",
                    "stdout": json.dumps(parsed, indent=2) + "\n",
                    "tool": "exiftool",
                    "tool_version": "12.96",
                },
            )
        update_negative_metadata(item)
        update_negative_resolution(item)


def null_resolution_item(item: dict[str, Any]) -> dict[str, Any]:
    values = {field: None for field in CANONICAL_FIELDS}
    values["display_name"] = Path(item["relative_path"]).stem
    values["captured_at_precision"] = "unknown"
    decisions = {}
    for field, value in values.items():
        if field == "display_name":
            decisions[field] = {
                "value": value,
                "selected_by": "derived:filename_cleanup",
                "selected_source": {
                    "source_category": "filename",
                    "source": "filename:cleanup",
                    "source_file": item["relative_path"],
                },
                "rejected_candidates": [],
                "conflict_status": "none",
                "warning_expectations": [],
            }
        elif field == "captured_at_precision":
            decisions[field] = {
                "value": value,
                "selected_by": "derived:captured_at_precision",
                "selected_source": {
                    "source_category": "derived",
                    "source": "derived:captured_at_precision",
                    "source_file": item["relative_path"],
                },
                "rejected_candidates": [],
                "conflict_status": "none",
                "warning_expectations": [],
            }
        else:
            decisions[field] = {
                "value": None,
                "selected_by": "no_valid_candidates",
                "selected_source": None,
                "rejected_candidates": [],
                "conflict_status": "none",
                "warning_expectations": [],
            }
    return {
        "source": source_ref(item),
        "canonical_fields": values,
        "resolution_expectations": decisions,
    }


def update_negative_metadata(item: dict[str, Any]) -> None:
    path = EXPECTED_ROOT / "metadata" / "negative.expected.json"
    payload = read_json(path)
    existing = {
        row["source"]["item_id"]
        for row in payload.get("items", [])
        if isinstance(row, dict)
    }
    if item["id"] in existing:
        return
    payload["items"].append(
        {
            "source": source_ref(item),
            "expected_tools": ["exiftool"],
            "raw_tool_fixture_refs": {
                "exiftool": {
                    "path": f"testdata/fixtures/exiftool/{item['id']}.{item['sha256']}.json",
                    "lookup": {
                        "sha256": item["sha256"],
                        "relative_path": item["relative_path"],
                    },
                    "lookup_order": ["sha256", "relative_path"],
                }
            },
            "normalized_field_expectations": {
                "tool_exit_code": 1,
                "embedded_source_families": [],
                "warning": "File is empty or unreadable"
                if item["id"] == "negative_unreadable_source"
                else "File format is not recognized",
            },
            "source_categories": [
                "exiftool",
                "filename",
                "filesystem",
                "folder",
                "negative_fixture",
                "tool_warning_or_failure",
            ],
        }
    )
    summary = payload["summary"]
    summary["item_count"] = len(payload["items"])
    summary["by_kind"] = dict(
        sorted(Counter(row_kind(payload, row) for row in payload["items"]).items())
    )
    summary["exiftool_items"] = sum(
        1 for row in payload["items"] if "exiftool" in row.get("expected_tools", [])
    )
    coverage = summary.setdefault("representative_coverage", {})
    coverage["unsupported_raw"] = ["negative_unsupported_raw"]
    coverage["unreadable_source"] = ["negative_unreadable_source"]
    warning = coverage.setdefault("warning_or_failure", [])
    for item_id in ("negative_unsupported_raw", "negative_unreadable_source"):
        if item_id not in warning:
            warning.append(item_id)
    path.write_text(json.dumps(payload, indent="\t") + "\n", encoding="utf-8")


def row_kind(payload: dict[str, Any], row: dict[str, Any]) -> str:
    item_id = row["source"]["item_id"]
    manifest = read_json(MANIFEST_ROOT / "negative.manifest.json")
    for item in manifest["items"]:
        if item["id"] == item_id:
            return str(item.get("kind"))
    return "image"


def update_negative_resolution(item: dict[str, Any]) -> None:
    path = EXPECTED_ROOT / "resolution" / "negative.expected.json"
    payload = read_json(path)
    existing = {
        row["source"]["item_id"]
        for row in payload.get("items", [])
        if isinstance(row, dict)
    }
    if item["id"] not in existing:
        payload["items"].append(null_resolution_item(item))
    payload["summary"]["asset_count"] = len(payload["items"])
    payload["summary"]["virtual_media_count"] = len(payload["items"])
    representatives = payload["summary"].setdefault("representative_item_ids", [])
    if item["id"] not in representatives:
        representatives.append(item["id"])
    write_json(path, payload)


def main() -> None:
    ensure_negative_items()
    output = EXPECTED_ROOT / "thumbnails"
    output.mkdir(parents=True, exist_ok=True)
    for profile in ("standard", "extended-formats", "video", "realworld", "negative"):
        payload = build_item_profile(profile)
        write_json(output / f"{profile}.expected.json", payload)
        if profile == "standard":
            update_standard_corpus_fields(payload)
    write_json(output / "retrieval.expected.json", build_retrieval_profile())
    write_json(output / "import-10k.expected.json", build_import_10k_profile())


if __name__ == "__main__":
    main()
