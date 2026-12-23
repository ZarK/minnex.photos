#!/usr/bin/env python3
"""Build canonical metadata-resolution expectations from checked fixtures."""

from __future__ import annotations

import json
from pathlib import Path
import re
from typing import Any


ROOT = Path(__file__).resolve().parents[2]
MANIFEST_ROOT = ROOT / "testdata" / "manifests"
EXPECTED_ROOT = ROOT / "testdata" / "expected"
EXIFTOOL_FIXTURE_ROOT = ROOT / "testdata" / "fixtures" / "exiftool"
PROFILES = ("standard", "extended-formats", "video", "realworld", "negative")
CANONICAL_FIELDS = (
    "captured_at", "captured_at_precision", "captured_at_timezone", "latitude",
    "longitude", "altitude", "camera_make", "camera_model", "lens_model", "width",
    "height", "dimensions", "duration_seconds", "orientation", "mime_type", "title",
    "description", "keywords", "display_name",
)
# The exiftool keys (-a -G1:4, read without copy numbers) of each library field, in the order of the
# default resolution rules.
# Names, paths, file times and sidecar files are not part of these fixtures.
FIELD_KEYS = {
    "captured_at": (
        "Composite:SubSecDateTimeOriginal", "ExifIFD:DateTimeOriginal", "IFD0:DateTimeOriginal",
        "CanonRaw:DateTimeOriginal", "ExifIFD:CreateDate", "XMP-photoshop:DateCreated",
        "XMP-exif:DateTimeOriginal", "Composite:DateTimeCreated", "Composite:DateTimeOriginal",
        "XMP-exif:DateTimeDigitized", "Keys:CreationDate", "QuickTime:CreateDate",
        "RIFF:DateTimeOriginal", "Matroska:DateTimeOriginal", "ASF:CreationDate", "FlashPix:CreateDate",
        "IPTC:DateCreated", "XMP-xmp:CreateDate", "Composite:GPSDateTime", "IFD0:ModifyDate", "XMP-xmp:ModifyDate",
    ),
    "latitude": ("Composite:GPSLatitude", "XMP-exif:GPSLatitude"),
    "longitude": ("Composite:GPSLongitude", "XMP-exif:GPSLongitude"),
    "altitude": ("Composite:GPSAltitude",),
    "camera_make": ("IFD0:Make", "ExifIFD:Make", "CanonRaw:Make", "XMP-tiff:Make", "Keys:Make", "UserData:Make"),
    "camera_model": ("IFD0:Model", "ExifIFD:Model", "CanonRaw:Model", "XMP-tiff:Model", "Keys:Model", "UserData:Model"),
    "lens_model": ("ExifIFD:LensModel", "XMP-exifEX:LensModel", "XMP-aux:Lens", "Canon:LensModel"),
    "width": (
        "File:ImageWidth", "ExifIFD:ExifImageWidth", "PNG:ImageWidth", "GIF:ImageWidth", "RIFF:ImageWidth",
        "SubIFD:ImageWidth", "IFD0:ImageWidth",
    ),
    "height": (
        "File:ImageHeight", "ExifIFD:ExifImageHeight", "PNG:ImageHeight", "GIF:ImageHeight", "RIFF:ImageHeight",
        "SubIFD:ImageHeight", "IFD0:ImageHeight",
    ),
    "duration_seconds": ("QuickTime:Duration",),
    "orientation": ("IFD0:Orientation",),
    "mime_type": ("File:MIMEType",),
    "title": ("XMP-dc:Title", "IPTC:ObjectName"),
    "description": ("XMP-dc:Description", "IPTC:Caption-Abstract"),
    "keywords": ("XMP-dc:Subject", "IPTC:Keywords"),
}
# The decoded video stream comes before every exiftool size and duration (source, raw field path).
FFPROBE_SOURCES = {
    "width": ("ffprobe:streams.video.width", "streams.width"),
    "height": ("ffprobe:streams.video.height", "streams.height"),
    "duration_seconds": ("ffprobe:format.duration", "format.duration"),
}
# Dates these containers store in UTC by their specifications, and the GPS time.
UTC_DATE_KEYS = {"QuickTime:CreateDate", "Matroska:DateTimeOriginal", "ASF:CreationDate", "Composite:GPSDateTime"}
GROUP_CATEGORIES = {
    "Composite": "composite", "ExifIFD": "exif", "IFD0": "exif", "SubIFD": "exif", "CanonRaw": "makernotes", "Canon": "makernotes",
    "Keys": "quicktime", "QuickTime": "quicktime", "UserData": "quicktime", "RIFF": "riff",
    "Matroska": "matroska", "ASF": "asf", "FlashPix": "flashpix", "File": "file", "PNG": "png", "GIF": "gif", "IPTC": "iptc",
    "ffprobe": "container",
}
COPY_KEY = re.compile(r"^([^:]+):Copy(\d+):(.+)$")
TIFF_IMAGE_GROUP = re.compile(r"^(?:IFD0|SubIFD\d*)$")
TIFF_SIZE_TAGS = ("ImageWidth", "ImageHeight")
EXIFTOOL_DATE = re.compile(r"^(\d{4}):(\d{2}):(\d{2})(?: (\d{2}):(\d{2}):(\d{2})(?:\.\d+)?)?(Z|[+-]\d{2}:\d{2})?$")
DATE_ONLY = re.compile(r"^\d{4}[:-]\d{2}[:-]\d{2}$")
DERIVED_FIELDS = {"captured_at_precision", "captured_at_timezone", "dimensions"}
# Values of items without tool fixtures come from the metadata expectations.
EXPECTATION_FIELDS = {
    "captured_at": "created_at", "camera_make": "camera_make", "camera_model": "camera_model",
    "lens_model": "lens_model", "width": "width", "height": "height", "duration_seconds": "duration_seconds",
    "orientation": "orientation", "mime_type": "mime_type",
}


def read_json(path: Path) -> dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8"))


def category_for(key: str) -> str:
    group = key.split(":", 1)[0]
    return "xmp" if group.startswith("XMP-") else GROUP_CATEGORIES[group]


def normalized_datetime(value: Any, utc: bool) -> str | None:
    """An exiftool date as resolve stores it: ISO text with its offset; a UTC container date gets Z."""
    if not isinstance(value, str):
        return None
    match = EXIFTOOL_DATE.match(value.strip())
    if match is None or match.group(1) == "0000":
        return None
    year, month, day, hour, minute, second, zone = match.groups()
    text = f"{year}-{month}-{day}T{hour or '00'}:{minute or '00'}:{second or '00'}"
    if zone == "Z":
        return text + "+00:00"
    if zone:
        return text + zone
    return text + "Z" if utc and hour is not None else text


def expectation_datetime(value: Any) -> Any:
    if not isinstance(value, str) or len(value) < 19 or value[4:5] != ":":
        return value
    return f"{value[0:4]}-{value[5:7]}-{value[8:10]}T{value[11:19]}"


def timezone_of(captured_at: Any) -> str | None:
    if not isinstance(captured_at, str):
        return None
    if captured_at.endswith("Z") or captured_at.endswith("+00:00"):
        return "UTC"
    match = re.search(r"[+-]\d\d:\d\d$", captured_at)
    return match.group(0) if match else None


def capture_precision(captured_at: Any, source: dict[str, Any] | None, exiftool: tuple[str, dict[str, Any]] | None) -> str:
    """The precision of the capture date: a date-only tool value gives date, every other value datetime."""
    if not captured_at:
        return "unknown"
    raw = exiftool[1].get(source["raw_field"]) if exiftool is not None and source and source.get("raw_fixture") == exiftool[0] else None
    return "date" if isinstance(raw, str) and DATE_ONLY.match(raw.strip()) else "datetime"


def primary(row: dict[str, Any]) -> dict[str, Any]:
    """Each Group:Tag once, as resolve reads it: the occurrence without a copy number, else the lowest copy."""
    chosen: dict[str, tuple[int, Any]] = {}
    for key, value in row.items():
        match = COPY_KEY.match(key)
        name, copy = (f"{match.group(1)}:{match.group(3)}", int(match.group(2))) if match else (key, 0)
        if name not in chosen or copy < chosen[name][0]:
            chosen[name] = (copy, value)
    return {name: value for name, (_, value) in chosen.items()}


def tiff_main_image(row: dict[str, Any]) -> tuple[str, int, int] | None:
    """The largest image of IFD0 and the SubIFD groups, as the mapping reads it; IFD0 wins a tie."""
    sizes: dict[str, dict[str, Any]] = {}
    for key, value in row.items():
        group, _, tag = key.partition(":")
        if tag in TIFF_SIZE_TAGS and TIFF_IMAGE_GROUP.match(group):
            sizes.setdefault(group, {}).setdefault(tag, value)
    main = None
    for group, size in sizes.items():
        width, height = size.get("ImageWidth"), size.get("ImageHeight")
        if not all(isinstance(value, int) and not isinstance(value, bool) and value > 0 for value in (width, height)):
            continue
        if main is None or width * height > main[1] * main[2] or (group == "IFD0" and width * height == main[1] * main[2]):
            main = (group, width, height)
    return main


def raw_key(key: str, row: dict[str, Any]) -> str | None:
    """The fixture key a mapped key reads: the SubIFD size rows read the TIFF main image when it is
    a SubIFD image, and the IFD0 size rows only when it is not."""
    group, _, tag = key.partition(":")
    if group not in ("IFD0", "SubIFD") or tag not in TIFF_SIZE_TAGS:
        return key
    main = tiff_main_image(row)
    from_sub_ifd = main is not None and main[0] != "IFD0"
    if group == "SubIFD":
        return f"{main[0]}:{tag}" if from_sub_ifd else None
    return None if from_sub_ifd else key


def tool_fixtures(item: dict[str, Any] | None, sha256: str) -> tuple[tuple[str, dict[str, Any]] | None, tuple[str, dict[str, Any]] | None]:
    """The item's exiftool row and ffprobe document, each with its fixture path."""
    exiftool = ffprobe = None
    for tool, ref in (item or {}).get("raw_tool_fixture_refs", {}).items():
        parsed = read_json(ROOT / ref["path"]).get("parsed_json")
        if tool == "ffprobe" and isinstance(parsed, dict):
            ffprobe = (ref["path"], parsed)
        elif isinstance(parsed, list) and parsed and isinstance(parsed[0], dict):
            exiftool = (ref["path"], primary(parsed[0]))
    if exiftool is None and ffprobe is not None:
        # exiftool reads videos too; their exiftool fixtures are found by the file's SHA-256.
        for path in sorted(EXIFTOOL_FIXTURE_ROOT.glob(f"*.{sha256}.json")):
            parsed = read_json(path).get("parsed_json")
            if isinstance(parsed, list) and parsed and isinstance(parsed[0], dict):
                exiftool = (path.relative_to(ROOT).as_posix(), primary(parsed[0]))
                break
    return exiftool, ffprobe


def ffprobe_value(field: str, document: dict[str, Any]) -> Any:
    if field == "duration_seconds":
        value = (document.get("format") or {}).get("duration")
    else:
        stream = next((entry for entry in document.get("streams", []) if isinstance(entry, dict) and entry.get("codec_type") == "video"), None)
        value = (stream or {}).get(field)
    try:
        number = float(value)
    except (TypeError, ValueError):
        return None
    return int(number) if field in {"width", "height"} else number


def exiftool_value(field: str, key: str, value: Any) -> Any:
    if field == "captured_at":
        return normalized_datetime(value, key in UTC_DATE_KEYS)
    if isinstance(value, str):
        return value.strip() or None
    return value


def select(field: str, exiftool: tuple[str, dict[str, Any]] | None, ffprobe: tuple[str, dict[str, Any]] | None) -> tuple[Any, dict[str, Any] | None]:
    """The value and source that the default rules pick from the fixtures, first rule first."""
    if field in FFPROBE_SOURCES and ffprobe is not None:
        source, raw_field = FFPROBE_SOURCES[field]
        value = ffprobe_value(field, ffprobe[1])
        if value is not None:
            return value, {"source_category": "container", "source": source, "raw_fixture": ffprobe[0], "raw_field": raw_field}
    if exiftool is not None:
        for key in FIELD_KEYS.get(field, ()):
            raw = raw_key(key, exiftool[1])
            if raw is not None and raw in exiftool[1]:
                value = exiftool_value(field, key, exiftool[1][raw])
                if value is not None:
                    return value, {"source_category": category_for(key), "source": key, "raw_fixture": exiftool[0], "raw_field": raw}
    return None, None


def canonical_values(
        expectations: dict[str, Any],
        relative_path: str,
        exiftool: tuple[str, dict[str, Any]] | None,
        ffprobe: tuple[str, dict[str, Any]] | None) -> tuple[dict[str, Any], dict[str, dict[str, Any] | None]]:
    values: dict[str, Any] = {field: None for field in CANONICAL_FIELDS}
    sources: dict[str, dict[str, Any] | None] = {field: None for field in CANONICAL_FIELDS}
    for field in FIELD_KEYS:
        values[field], sources[field] = select(field, exiftool, ffprobe)
    if exiftool is None and ffprobe is None:
        for field, name in EXPECTATION_FIELDS.items():
            value = expectations.get(name)
            if value is not None:
                values[field] = expectation_datetime(value) if field == "captured_at" else value
                sources[field] = {"source_category": "metadata", "source": f"metadata:{field}"}
    values["display_name"] = Path(relative_path).stem
    values["captured_at_precision"] = capture_precision(values["captured_at"], sources["captured_at"], exiftool)
    values["captured_at_timezone"] = timezone_of(values["captured_at"])
    width, height = values["width"], values["height"]
    values["dimensions"] = {"width": width, "height": height} if isinstance(width, int) and isinstance(height, int) else None
    return values, sources


def decision(field: str, value: Any, source: dict[str, Any] | None, source_file: str) -> dict[str, Any]:
    if field == "display_name":
        return {"value": value, "selected_by": "derived:filename_cleanup", "selected_source": {"source_category": "filename", "source": "filename:cleanup", "source_file": source_file}, "rejected_candidates": [], "conflict_status": "none", "warning_expectations": []}
    if value is None:
        return {"value": None, "selected_by": "no_valid_candidates", "selected_source": None, "rejected_candidates": [], "conflict_status": "none", "warning_expectations": []}
    if field in DERIVED_FIELDS:
        return {"value": value, "selected_by": f"derived:{field}", "selected_source": {"source_category": "derived", "source": f"derived:{field}", "source_file": source_file}, "rejected_candidates": [], "conflict_status": "none", "warning_expectations": []}
    selected = dict(source or {"source_category": "metadata", "source": f"metadata:{field}"})
    selected["source_file"] = source_file
    return {"value": value, "selected_by": f"rule:{field}:{selected['source_category']}:{selected['source']}", "selected_source": selected, "rejected_candidates": [], "conflict_status": "none", "warning_expectations": []}


def build_profile(profile: str) -> dict[str, Any]:
    manifest = read_json(MANIFEST_ROOT / f"{profile}.manifest.json")
    metadata = read_json(EXPECTED_ROOT / "metadata" / f"{profile}.expected.json")
    metadata_by_id = {item["source"]["item_id"]: item for item in metadata.get("items", [])}
    items: list[dict[str, Any]] = []
    for manifest_item in manifest["items"]:
        item_id = manifest_item["id"]
        metadata_item = metadata_by_id.get(item_id)
        expectations = metadata_item.get("normalized_field_expectations", {}) if metadata_item else {}
        exiftool, ffprobe = tool_fixtures(metadata_item, manifest_item["sha256"]) if metadata_item else (None, None)
        values, sources = canonical_values(expectations, manifest_item["relative_path"], exiftool, ffprobe)
        decisions = {
            field: decision(field, value, sources[field], manifest_item["relative_path"])
            for field, value in values.items()
        }
        if profile == "extended-formats" and item_id == "gopro_gpr_fusion_gpbk7066" and exiftool is not None:
            rejected_value = normalized_datetime(exiftool[1].get("XMP-xmp:ModifyDate"), utc=False)
            if rejected_value is not None:
                # A modify date ranks below the capture date and never makes a capture-date conflict.
                decisions["captured_at"]["rejected_candidates"] = [{
                    "value": rejected_value, "source_category": "xmp",
                    "source": "XMP-xmp:ModifyDate", "source_file": manifest_item["relative_path"],
                    "raw_fixture": exiftool[0], "raw_field": "XMP-xmp:ModifyDate", "reason": "lower_priority_rule",
                }]
        items.append({
            "source": {
                "item_id": manifest_item["id"],
                "relative_path": manifest_item["relative_path"],
                "sha256": manifest_item["sha256"],
                "byte_size": manifest_item["byte_size"],
            },
            "canonical_fields": values,
            "resolution_expectations": decisions,
        })
    payload = {
        "$schema": "expected-output-manifest.schema.json", "schema_version": 1,
        "corpus_id": profile, "family": "resolution", "generated_at": "2026-08-12T00:00:00Z",
        "description": "Canonical metadata-resolution expectations derived from checked raw extraction fixtures.",
        "source_manifest": f"testdata/manifests/{profile}.manifest.json",
        "summary": {"asset_count": len(items), "virtual_media_count": len(items), "resolution_mode": "per_file", "representative_item_ids": representative_ids(profile)},
        "items": items,
        "excluded_profiles": {
            "faces": "Face and biometric profiles do not require metadata-resolution expectations without metadata-specific coverage."
        },
    }
    if profile == "negative":
        payload["invalid_value_expectations"] = [
            {"field": "captured_at", "value": "1970-01-01T00:00:00Z", "reason": "epoch_timestamp", "outcome": "reject"},
            {"field": "captured_at", "value": "0000-00-00", "reason": "impossible_date", "outcome": "reject"},
            {"field": "captured_at", "value": "2040-01-01T00:00:00Z", "reason": "far_future_timestamp", "outcome": "reject"},
            {"field": "gps", "value": [0, 0], "reason": "null_island", "outcome": "reject_pair"},
            {"field": "gps", "value": [91, 181], "reason": "out_of_range_gps", "outcome": "reject_pair"},
            {"field": "gps", "value": [60, None], "reason": "incomplete_gps_pair", "outcome": "reject_pair"},
            {"field": "title", "value": "N/A", "reason": "sentinel_string", "outcome": "reject"},
            {"field": "description", "value": "   ", "reason": "empty_string", "outcome": "reject"},
            {"field": "dimensions", "value": {"width": 0, "height": 500}, "reason": "impossible_dimensions", "outcome": "reject_pair"},
        ]
    if profile == "extended-formats":
        payload["conflict_expectations"] = [
            {"id": "exif_over_filename_timestamp", "field": "captured_at", "selected_rule": "rule:captured_at:exif:ExifIFD:DateTimeOriginal", "rejected_rule": "rule:captured_at:filename:*", "warning": "metadata_conflict"},
            {"id": "exif_over_xmp_timestamp", "field": "captured_at", "selected_rule": "rule:captured_at:exif:ExifIFD:DateTimeOriginal", "rejected_rule": "rule:captured_at:xmp:XMP-xmp:CreateDate", "warning": "metadata_conflict"},
            {"id": "exif_over_xmp_sidecar_gps", "field": "gps", "selected_rule": "rule:latitude:composite:Composite:GPSLatitude", "rejected_rule": "rule:latitude:xmp_sidecar:XMP-exif:GPSLatitude", "warning": "metadata_conflict"},
            {"id": "embedded_over_takeout", "field": "captured_at", "selected_rule": "rule:captured_at:exif:ExifIFD:DateTimeOriginal", "rejected_rule": "rule:captured_at:takeout:*", "warning": "metadata_conflict"},
            {"id": "invalid_high_priority_falls_through", "field": "captured_at", "selected_rule": "rule:captured_at:filename:*", "rejected_rule": "invalid:exif:ExifIFD:DateTimeOriginal", "warning": "invalid_candidate"},
            {"id": "all_candidates_invalid", "field": "captured_at", "selected_rule": "no_valid_candidates", "rejected_rule": "invalid:all", "warning": "all_candidates_invalid"},
        ]
    return payload


def representative_ids(profile: str) -> list[str]:
    return {
        "extended-formats": ["raw_pixls_dng_iphone_12_pro", "commons_animated_png_example_bouncing_beach_ball_png", "imagemagick_bitcoin_svg", "libheif_example_heic", "commons_sintel_extract_mov_transcode", "minnex_fixture_xmp_same_basename"],
        "video": ["ucf101_v_applyeyemakeup_g01_c01", "ucf101_v_archery_g01_c01", "ucf101_applyeyemakeup_truncated_avi"],
        "realworld": ["coco_2017_000000000139", "coco_2017_000000000285", "coco_2017_000000000632"],
        "negative": ["negative_zero_byte_jpg", "negative_truncated_jpeg", "negative_wrong_extension_jpg", "negative_unsupported_noise_bin", "negative_malformed_takeout_json", "negative_truncated_gif", "negative_unsupported_raw", "negative_unreadable_source"],
    }.get(profile, [])


def build_large_profile(profile: str) -> dict[str, Any]:
    manifest = read_json(MANIFEST_ROOT / f"{profile}.manifest.json")
    templates = []
    for template in manifest.get("scale_template_expectations", []):
        values = {field: None for field in CANONICAL_FIELDS}
        values["display_name"] = Path(template["relative_path"]).stem
        templates.append({
            "item_id": template["item_id"], "relative_path": template["relative_path"],
            "canonical_fields": values,
            "resolution_expectations": {
                field: decision(field, value, None, template["relative_path"])
                for field, value in values.items()
            },
        })
    return {
        "$schema": "expected-output-manifest.schema.json", "schema_version": 1,
        "corpus_id": profile, "family": "resolution", "generated_at": "2026-08-12T00:00:00Z",
        "description": "Compact canonical metadata-resolution expectations for generated corpus items.",
        "source_manifest": f"testdata/manifests/{profile}.manifest.json",
        "summary": {"asset_count": len(manifest["items"]), "virtual_media_count": len(manifest["items"]), "resolution_mode": "per_file", "template_fixture_strategy": "scale_template_expectation_ref"},
        "template_expectations": templates,
        "excluded_profiles": {"faces": "Face and biometric profiles do not require metadata-resolution expectations without metadata-specific coverage."},
    }


def build_retrieval_profile() -> dict[str, Any]:
    manifest = read_json(MANIFEST_ROOT / "retrieval.manifest.json")
    groups = read_json(MANIFEST_ROOT / "retrieval.groups.json")
    return {
        "$schema": "expected-output-manifest.schema.json", "schema_version": 1,
        "corpus_id": "retrieval", "family": "resolution", "generated_at": "2026-08-12T00:00:00Z",
        "description": "Resolution keeps every retrieval corpus file independent before duplicate reconciliation.",
        "source_manifest": "testdata/manifests/retrieval.manifest.json",
        "source_group_manifest": "testdata/manifests/retrieval.groups.json",
        "summary": {"asset_count": len(manifest["items"]), "virtual_media_count": len(manifest["items"]), "resolution_mode": "per_file", "duplicate_fusion_count": 0},
        "isolation_expectations": [
            {"group_id": group["id"], "library_items_per_source_file": True, "cross_file_value_harvesting": False}
            for group in groups.get("duplicate_groups", [])
        ],
        "excluded_profiles": {"faces": "Face and biometric profiles do not require metadata-resolution expectations without metadata-specific coverage."},
    }


def main() -> None:
    output = EXPECTED_ROOT / "resolution"
    output.mkdir(parents=True, exist_ok=True)
    for profile in PROFILES:
        path = output / f"{profile}.expected.json"
        path.write_text(json.dumps(build_profile(profile), indent=2, sort_keys=True) + "\n", encoding="utf-8")
    for profile in ("import-10k",):
        path = output / f"{profile}.expected.json"
        path.write_text(json.dumps(build_large_profile(profile), indent=2, sort_keys=True) + "\n", encoding="utf-8")
    path = output / "retrieval.expected.json"
    path.write_text(json.dumps(build_retrieval_profile(), indent=2, sort_keys=True) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
