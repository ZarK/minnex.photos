#!/usr/bin/env python3
"""Validate and expose the pinned COCO 2017 source selection."""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any, TypeGuard


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SELECTION = ROOT / "testdata" / "selections" / "coco_2017_standard.json"
TRUE_ENV_VALUES = {"1", "true", "yes", "on"}
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
COCO_FILENAME_RE = re.compile(r"^[0-9]{12}\.jpg$")
FLICKR_STATIC_HOST_RE = re.compile(r"^farm[0-9]+\.staticflickr\.com$")
FLICKR_STATIC_PATH_RE = re.compile(r"^/[0-9]+/([0-9]+)_[A-Za-z0-9]+(?:_[A-Za-z0-9]+)?\.jpg$")
DOWNLOAD_CHUNK_SIZE = 1024 * 1024
# COCO's official metadata and working image endpoints use plain HTTP; Python
# certificate validation fails for https://images.cocodataset.org as of this
# selector. Downloads are still content-pinned by SHA-256 and byte size.
OFFICIAL_IMAGE_HOST = "images.cocodataset.org"
OFFICIAL_IMAGE_PATH_PREFIX = "/val2017/"
EXPECTED_LICENSE = {
    "id": 4,
    "name": "Attribution License",
    "url": "https://creativecommons.org/licenses/by/2.0/",
}
EXPECTED_GENERATED_FROM = {
    "instances": "http://images.cocodataset.org/annotations/annotations_trainval2017.zip#annotations/instances_val2017.json",
    "captions": "http://images.cocodataset.org/annotations/annotations_trainval2017.zip#annotations/captions_val2017.json",
    "image_archive": "http://images.cocodataset.org/zips/val2017.zip",
}


class SelectionValidationError(Exception):
    pass


def env_flag_enabled(name: str) -> bool:
    return os.environ.get(name, "").strip().lower() in TRUE_ENV_VALUES


def require_mapping(value: Any, label: str, errors: list[str]) -> dict[str, Any]:
    if not isinstance(value, dict):
        errors.append(f"{label} must be an object")
        return {}
    return value


def require_string(value: Any, label: str, errors: list[str]) -> str:
    if not isinstance(value, str) or not value.strip():
        errors.append(f"{label} must be a non-empty string")
        return ""
    return value


def is_json_integer(value: Any) -> TypeGuard[int]:
    return type(value) is int


def is_json_number(value: Any) -> TypeGuard[int | float]:
    return type(value) is int or (type(value) is float and math.isfinite(value))


def reject_json_constant(value: str) -> None:
    raise SelectionValidationError(f"Invalid JSON numeric constant: {value}")


def is_official_coco_val2017_file_url(value: str, file_name: str) -> bool:
    parsed = urllib.parse.urlparse(value)
    return (
        parsed.scheme == "http"
        and parsed.netloc == OFFICIAL_IMAGE_HOST
        and parsed.path == f"{OFFICIAL_IMAGE_PATH_PREFIX}{file_name}"
        and not parsed.params
        and not parsed.query
        and not parsed.fragment
    )


def load_selection(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload = json.load(handle, parse_constant=reject_json_constant)
    except OSError as exc:
        raise SelectionValidationError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise SelectionValidationError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise SelectionValidationError(f"{path} must contain a JSON object")
    return payload


def computed_stats(items: list[dict[str, Any]]) -> dict[str, int]:
    category_ids = {
        annotation["category_id"]
        for item in items
        for annotation in item["coco"]["annotations"]
    }
    return {
        "item_count": len(items),
        "distinct_categories": len(category_ids),
        "total_object_annotations": sum(len(item["coco"]["annotations"]) for item in items),
        "total_captions": sum(len(item["coco"]["captions"]) for item in items),
        "cc_by_licensed": sum(1 for item in items if item["source"]["license_id"] == EXPECTED_LICENSE["id"]),
    }


def flickr_photo_landing_url(flickr_url: str) -> str:
    parsed = urllib.parse.urlparse(flickr_url)
    if (
        parsed.scheme != "http"
        or not FLICKR_STATIC_HOST_RE.fullmatch(parsed.netloc)
        or parsed.params
        or parsed.query
        or parsed.fragment
    ):
        return ""
    match = FLICKR_STATIC_PATH_RE.fullmatch(parsed.path)
    if not match:
        return ""
    return f"https://www.flickr.com/photo.gne?id={match.group(1)}"


def validate_bbox(value: Any, label: str, width: int, height: int, errors: list[str]) -> None:
    if not isinstance(value, list) or len(value) != 4:
        errors.append(f"{label} must be a four-number COCO bbox")
        return
    for index, coordinate in enumerate(value):
        if not is_json_number(coordinate) or coordinate < 0:
            errors.append(f"{label}[{index}] must be a non-negative number")
            return
    x, y, box_width, box_height = value
    if box_width <= 0 or box_height <= 0:
        errors.append(f"{label} must have positive width and height")
    if width > 0 and x + box_width > width + 0.001:
        errors.append(f"{label} extends beyond image width")
    if height > 0 and y + box_height > height + 0.001:
        errors.append(f"{label} extends beyond image height")


def validate_item(item: Any, index: int, seen_ids: set[str], seen_image_ids: set[int], errors: list[str]) -> dict[str, Any]:
    label = f"items[{index}]"
    item_map = require_mapping(item, label, errors)
    item_id = require_string(item_map.get("id"), f"{label}.id", errors)
    if item_id:
        if item_id in seen_ids:
            errors.append(f"{label}.id duplicates {item_id}")
        else:
            seen_ids.add(item_id)
    image_id = item_map.get("coco_image_id")
    if not is_json_integer(image_id) or image_id <= 0:
        errors.append(f"{label}.coco_image_id must be a positive integer")
    elif image_id in seen_image_ids:
        errors.append(f"{label}.coco_image_id duplicates {image_id}")
    else:
        seen_image_ids.add(image_id)
    if item_map.get("split") != "val2017":
        errors.append(f"{label}.split must be val2017")
    file_name = require_string(item_map.get("file_name"), f"{label}.file_name", errors)
    if file_name and not COCO_FILENAME_RE.fullmatch(file_name):
        errors.append(f"{label}.file_name must be a 12-digit COCO JPEG filename")
    relative_path = require_string(item_map.get("relative_path"), f"{label}.relative_path", errors)
    if file_name and relative_path != f"photos/coco_2017/val2017/{file_name}":
        errors.append(f"{label}.relative_path must be photos/coco_2017/val2017/{file_name}")

    download = require_mapping(item_map.get("download"), f"{label}.download", errors)
    download_url = require_string(download.get("url"), f"{label}.download.url", errors)
    if file_name and not is_official_coco_val2017_file_url(download_url, file_name):
        errors.append(f"{label}.download.url must use the official COCO val2017 URL")
    sha256 = require_string(download.get("sha256"), f"{label}.download.sha256", errors)
    if sha256 and not SHA256_RE.fullmatch(sha256):
        errors.append(f"{label}.download.sha256 must be lowercase SHA-256 hex")
    byte_size = download.get("byte_size")
    if not is_json_integer(byte_size) or byte_size <= 0:
        errors.append(f"{label}.download.byte_size must be a positive integer")

    source = require_mapping(item_map.get("source"), f"{label}.source", errors)
    source_url = require_string(source.get("source_url"), f"{label}.source.source_url", errors)
    if source_url and source_url != download_url:
        errors.append(f"{label}.source.source_url must match download.url")
    if source.get("dataset") != "coco_2017":
        errors.append(f"{label}.source.dataset must be coco_2017")
    if source.get("citation_key") != "lin2014microsoftcoco":
        errors.append(f"{label}.source.citation_key must be lin2014microsoftcoco")
    if source.get("license_id") != EXPECTED_LICENSE["id"]:
        errors.append(f"{label}.source.license_id must be {EXPECTED_LICENSE['id']}")
    if source.get("license_name") != EXPECTED_LICENSE["name"]:
        errors.append(f"{label}.source.license_name must be {EXPECTED_LICENSE['name']}")
    if source.get("license") != EXPECTED_LICENSE["url"]:
        errors.append(f"{label}.source.license must be {EXPECTED_LICENSE['url']}")
    attribution = require_string(source.get("attribution"), f"{label}.source.attribution", errors)
    if attribution and "COCO Consortium" not in attribution:
        errors.append(f"{label}.source.attribution must include COCO Consortium")
    flickr_url = require_string(source.get("flickr_url"), f"{label}.source.flickr_url", errors)
    landing_url = require_string(source.get("landing_url"), f"{label}.source.landing_url", errors)
    expected_landing_url = flickr_photo_landing_url(flickr_url) if flickr_url else ""
    if flickr_url and not expected_landing_url:
        errors.append(f"{label}.source.flickr_url must be a COCO Flickr static URL with a parseable photo ID")
    if expected_landing_url and landing_url != expected_landing_url:
        errors.append(f"{label}.source.landing_url must be {expected_landing_url}")
    coco_url = require_string(source.get("coco_url"), f"{label}.source.coco_url", errors)
    if file_name and not is_official_coco_val2017_file_url(coco_url, file_name):
        errors.append(f"{label}.source.coco_url must match the official COCO val2017 URL")

    coco = require_mapping(item_map.get("coco"), f"{label}.coco", errors)
    width = coco.get("width")
    height = coco.get("height")
    if not is_json_integer(width) or width <= 0:
        errors.append(f"{label}.coco.width must be a positive integer")
        width = 0
    if not is_json_integer(height) or height <= 0:
        errors.append(f"{label}.coco.height must be a positive integer")
        height = 0
    require_string(coco.get("date_captured"), f"{label}.coco.date_captured", errors)

    captions = coco.get("captions")
    if not isinstance(captions, list):
        errors.append(f"{label}.coco.captions must be a list")
        captions = []
    seen_caption_ids: set[int] = set()
    for caption_index, value in enumerate(captions):
        caption = require_mapping(value, f"{label}.coco.captions[{caption_index}]", errors)
        caption_id = caption.get("id")
        if not is_json_integer(caption_id) or caption_id <= 0:
            errors.append(f"{label}.coco.captions[{caption_index}].id must be a positive integer")
        elif caption_id in seen_caption_ids:
            errors.append(f"{label}.coco.captions[{caption_index}].id duplicates {caption_id}")
        else:
            seen_caption_ids.add(caption_id)
        text = require_string(caption.get("text"), f"{label}.coco.captions[{caption_index}].text", errors)
        if text and len(text) < 12:
            errors.append(f"{label}.coco.captions[{caption_index}].text must be descriptive")

    annotations = coco.get("annotations")
    if not isinstance(annotations, list) or not annotations:
        errors.append(f"{label}.coco.annotations must be a non-empty list")
        annotations = []
    seen_annotation_ids: set[int] = set()
    for annotation_index, value in enumerate(annotations):
        annotation = require_mapping(value, f"{label}.coco.annotations[{annotation_index}]", errors)
        annotation_id = annotation.get("id")
        if not is_json_integer(annotation_id) or annotation_id <= 0:
            errors.append(f"{label}.coco.annotations[{annotation_index}].id must be a positive integer")
        elif annotation_id in seen_annotation_ids:
            errors.append(f"{label}.coco.annotations[{annotation_index}].id duplicates {annotation_id}")
        else:
            seen_annotation_ids.add(annotation_id)
        category_id = annotation.get("category_id")
        if not is_json_integer(category_id) or category_id <= 0:
            errors.append(f"{label}.coco.annotations[{annotation_index}].category_id must be a positive integer")
        require_string(annotation.get("category"), f"{label}.coco.annotations[{annotation_index}].category", errors)
        require_string(annotation.get("supercategory"), f"{label}.coco.annotations[{annotation_index}].supercategory", errors)
        area = annotation.get("area")
        if not is_json_number(area) or area <= 0:
            errors.append(f"{label}.coco.annotations[{annotation_index}].area must be a positive number")
        if annotation.get("iscrowd") != 0:
            errors.append(f"{label}.coco.annotations[{annotation_index}].iscrowd must be 0")
        validate_bbox(annotation.get("bbox"), f"{label}.coco.annotations[{annotation_index}].bbox", width, height, errors)

    reasons = item_map.get("selection_reasons")
    required_reasons = {"val2017_split", "object_categories", "captions", "cc_by_license"}
    reasons_valid = isinstance(reasons, list) and all(isinstance(reason, str) and reason.strip() for reason in reasons)
    reason_set = {reason for reason in reasons} if reasons_valid and isinstance(reasons, list) else set()
    if not reasons_valid or not required_reasons.issubset(reason_set):
        errors.append(f"{label}.selection_reasons must include val2017_split, object_categories, captions, and cc_by_license")
    return item_map


def validate_selection(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    schema_version = payload.get("schema_version")
    if not is_json_integer(schema_version) or schema_version != 1:
        errors.append("schema_version must be 1")
    if payload.get("source_id") != "coco_2017":
        errors.append("source_id must be coco_2017")
    if payload.get("profile") != "standard":
        errors.append("profile must be standard")
    generated_from_error_count = len(errors)
    generated_from = require_mapping(payload.get("generated_from"), "generated_from", errors)
    if len(errors) == generated_from_error_count and generated_from != EXPECTED_GENERATED_FROM:
        errors.append("generated_from must match official COCO 2017 val2017 metadata URLs")
    requirements = require_mapping(payload.get("selection_requirements"), "selection_requirements", errors)
    selection_stats = require_mapping(payload.get("selection_stats"), "selection_stats", errors)
    for stat_name in (
        "item_count",
        "distinct_categories",
        "total_object_annotations",
        "total_captions",
        "cc_by_licensed",
    ):
        stat_value = selection_stats.get(stat_name)
        if not is_json_integer(stat_value) or stat_value < 0:
            errors.append(f"selection_stats.{stat_name} must be a non-negative integer")
    items_value = payload.get("items")
    if not isinstance(items_value, list):
        errors.append("items must be a list")
        items_value = []

    seen_ids: set[str] = set()
    seen_image_ids: set[int] = set()
    items = [validate_item(item, index, seen_ids, seen_image_ids, errors) for index, item in enumerate(items_value)]
    if errors:
        return errors

    stats = computed_stats(items)
    if selection_stats != stats:
        errors.append(f"selection_stats must match computed stats {stats}")
    thresholds = {
        "item_count": requirements.get("min_items"),
        "distinct_categories": requirements.get("min_distinct_categories"),
        "total_captions": requirements.get("min_total_captions"),
    }
    for stat_name, threshold in thresholds.items():
        if not is_json_integer(threshold) or threshold <= 0:
            errors.append(f"selection_requirements threshold for {stat_name} must be a positive integer")
            continue
        if stats[stat_name] < threshold:
            errors.append(f"{stat_name}={stats[stat_name]} is below required {threshold}")
    min_captions_per_image = requirements.get("min_captions_per_image")
    if not is_json_integer(min_captions_per_image) or min_captions_per_image <= 0:
        errors.append("selection_requirements.min_captions_per_image must be a positive integer")
    elif any(len(item["coco"]["captions"]) < min_captions_per_image for item in items):
        errors.append(f"every selected image must have at least {min_captions_per_image} captions")
    if requirements.get("require_cc_by_license") is not True:
        errors.append("selection_requirements.require_cc_by_license must be true")
    if stats["cc_by_licensed"] != stats["item_count"]:
        errors.append("all selected items must use the COCO Attribution License mapping")
    return errors


def verify_downloads(payload: dict[str, Any]) -> list[str]:
    if env_flag_enabled("MINNEX_DISABLE_NETWORK"):
        return ["MINNEX_DISABLE_NETWORK is enabled; refusing network download verification"]
    errors: list[str] = []
    for item in payload["items"]:
        download = item["download"]
        url = download["url"]
        expected_byte_size = download["byte_size"]
        sha256_hasher = hashlib.sha256()
        byte_count = 0
        oversized = False
        try:
            request = urllib.request.Request(url, headers={"User-Agent": "minnex-photos-testdata-selector/1.0"})
            with urllib.request.urlopen(request, timeout=60) as response:
                final_url = response.geturl()
                if not is_official_coco_val2017_file_url(final_url, item["file_name"]):
                    errors.append(f"{item['id']}: download redirected outside official COCO val2017 URLs: {final_url}")
                    continue
                while True:
                    chunk = response.read(DOWNLOAD_CHUNK_SIZE)
                    if not chunk:
                        break
                    byte_count += len(chunk)
                    if byte_count > expected_byte_size:
                        errors.append(
                            f"{item['id']}: byte_size mismatch: expected {expected_byte_size}, actual exceeds expected size"
                        )
                        oversized = True
                        break
                    sha256_hasher.update(chunk)
        except (OSError, urllib.error.URLError) as exc:
            errors.append(f"{item['id']}: failed to download {url}: {exc}")
            continue
        if oversized:
            continue
        sha256 = sha256_hasher.hexdigest()
        if sha256 != download["sha256"]:
            errors.append(f"{item['id']}: SHA-256 mismatch: expected {download['sha256']}, actual {sha256}")
        if byte_count != expected_byte_size:
            errors.append(f"{item['id']}: byte_size mismatch: expected {expected_byte_size}, actual {byte_count}")
    return errors


def image_list(payload: dict[str, Any]) -> list[str]:
    return [f"{item['split']}/{item['file_name']}" for item in payload["items"]]


def main() -> int:
    parser = argparse.ArgumentParser(description="Validate the pinned COCO 2017 val2017 source selection.")
    parser.add_argument("--selection", type=Path, default=DEFAULT_SELECTION)
    parser.add_argument("--print-image-list", action="store_true", help="Print val2017/<file_name> lines for the selected images.")
    parser.add_argument("--write-image-list", type=Path, help="Write val2017/<file_name> lines for the selected images.")
    parser.add_argument("--verify-downloads", action="store_true", help="Download selected originals and verify SHA-256 and byte size.")
    args = parser.parse_args()

    try:
        payload = load_selection(args.selection)
    except SelectionValidationError as exc:
        print(f"COCO selection validation failed: {exc}", file=sys.stderr)
        return 1
    errors = validate_selection(payload)
    if args.verify_downloads and not errors:
        errors.extend(verify_downloads(payload))
    if errors:
        print("COCO selection validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1

    lines = image_list(payload)
    if args.print_image_list:
        print("\n".join(lines))
    if args.write_image_list:
        args.write_image_list.write_text("\n".join(lines) + "\n", encoding="utf-8")
    stats = payload["selection_stats"]
    print(
        "COCO selection validation passed: "
        f"{stats['item_count']} items, "
        f"{stats['distinct_categories']} categories, "
        f"{stats['total_object_annotations']} object annotations, "
        f"{stats['total_captions']} captions.",
        file=sys.stderr if args.print_image_list else sys.stdout,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
