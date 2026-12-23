#!/usr/bin/env python3
"""Validate and expose the pinned Open Images V7 source selection."""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import re
import sys
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any, TypeGuard


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SELECTION = ROOT / "testdata" / "selections" / "open_images_v7_standard.json"
TRUE_ENV_VALUES = {"1", "true", "yes", "on"}
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
OPEN_IMAGES_ID_RE = re.compile(r"^[0-9a-f]{16}$")
DOWNLOAD_CHUNK_SIZE = 1024 * 1024
POSITIVE_LABEL_SOURCES = {"verification", "crowdsource-verification"}
NEGATIVE_LABEL_SOURCES = {"verification", "selector-inferred"}
EXPECTED_GENERATED_FROM = {
    "class_descriptions": "https://storage.googleapis.com/openimages/v7/oidv7-class-descriptions.csv",
    "image_metadata": "https://storage.googleapis.com/openimages/2018_04/validation/validation-images-with-rotation.csv",
    "human_image_labels": "https://storage.googleapis.com/openimages/v7/oidv7-val-annotations-human-imagelabels.csv",
    "bounding_boxes": "https://storage.googleapis.com/openimages/v5/validation-annotations-bbox.csv",
    "localized_narratives": "https://storage.googleapis.com/localized-narratives/annotations/open_images_validation_localized_narratives.jsonl",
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
    return type(value) in {int, float}


def load_selection(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload = json.load(handle)
    except OSError as exc:
        raise SelectionValidationError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise SelectionValidationError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise SelectionValidationError(f"{path} must contain a JSON object")
    return payload


def computed_stats(items: list[dict[str, Any]]) -> dict[str, int]:
    positive_labels = {
        label["mid"]
        for item in items
        for label in item["open_images"]["labels"]
        if label["confidence"] == 1
    }
    boxed_objects = {
        obj["mid"]
        for item in items
        for obj in item["open_images"]["objects"]
    }
    return {
        "item_count": len(items),
        "person_present": sum(1 for item in items if item["open_images"]["person"] == "present"),
        "person_absent": sum(1 for item in items if item["open_images"]["person"] == "absent"),
        "distinct_positive_labels": len(positive_labels),
        "distinct_boxed_objects": len(boxed_objects),
    }


def validate_item(item: Any, index: int, seen_ids: set[str], seen_open_images_ids: set[str], errors: list[str]) -> dict[str, Any]:
    label = f"items[{index}]"
    item_map = require_mapping(item, label, errors)
    item_id = require_string(item_map.get("id"), f"{label}.id", errors)
    if item_id:
        if item_id in seen_ids:
            errors.append(f"{label}.id duplicates {item_id}")
        else:
            seen_ids.add(item_id)
    open_images_id = require_string(item_map.get("open_images_id"), f"{label}.open_images_id", errors)
    open_images_id_valid = bool(open_images_id) and bool(OPEN_IMAGES_ID_RE.fullmatch(open_images_id))
    if open_images_id and not open_images_id_valid:
        errors.append(f"{label}.open_images_id must be a 16-character lowercase hex Open Images ID")
    if open_images_id_valid:
        if open_images_id in seen_open_images_ids:
            errors.append(f"{label}.open_images_id duplicates {open_images_id}")
        else:
            seen_open_images_ids.add(open_images_id)
    if item_map.get("split") != "validation":
        errors.append(f"{label}.split must be validation")

    relative_path = require_string(item_map.get("relative_path"), f"{label}.relative_path", errors)
    if open_images_id and relative_path != f"photos/open_images_v7/{open_images_id}.jpg":
        errors.append(f"{label}.relative_path must be photos/open_images_v7/{open_images_id}.jpg")

    download = require_mapping(item_map.get("download"), f"{label}.download", errors)
    download_url = require_string(download.get("url"), f"{label}.download.url", errors)
    if download_url and not download_url.startswith("https://"):
        errors.append(f"{label}.download.url must use https://")
    thumbnail_url = download.get("thumbnail_url")
    if not isinstance(thumbnail_url, str):
        errors.append(f"{label}.download.thumbnail_url must be a string")
    elif thumbnail_url and not thumbnail_url.startswith("https://"):
        errors.append(f"{label}.download.thumbnail_url must be empty or use https://")
    source = require_mapping(item_map.get("source"), f"{label}.source", errors)
    source_url = require_string(source.get("source_url"), f"{label}.source.source_url", errors)
    if source_url and source_url != download_url:
        errors.append(f"{label}.source.source_url must match download.url")
    if source.get("dataset") != "open_images_v7":
        errors.append(f"{label}.source.dataset must be open_images_v7")
    if source.get("citation_key") != "kuznetsova2020openimages":
        errors.append(f"{label}.source.citation_key must be kuznetsova2020openimages")
    for source_field in ("landing_url", "license", "attribution"):
        require_string(source.get(source_field), f"{label}.source.{source_field}", errors)
    attribution = source.get("attribution")
    if isinstance(attribution, str) and re.search(r"&(?:#[0-9]+|#x[0-9a-fA-F]+|[A-Za-z]+);", attribution):
        errors.append(f"{label}.source.attribution must store decoded text, not HTML entities")
    license_url = source.get("license")
    if isinstance(license_url, str) and not license_url.startswith("https://creativecommons.org/licenses/"):
        errors.append(f"{label}.source.license must be a Creative Commons license URL")

    sha256 = require_string(download.get("sha256"), f"{label}.download.sha256", errors)
    if sha256 and not SHA256_RE.fullmatch(sha256):
        errors.append(f"{label}.download.sha256 must be lowercase SHA-256 hex")
    original_md5 = require_string(download.get("original_md5_base64"), f"{label}.download.original_md5_base64", errors)
    if original_md5:
        try:
            decoded = base64.b64decode(original_md5, validate=True)
            if len(decoded) != 16:
                errors.append(f"{label}.download.original_md5_base64 must decode to 16 bytes")
        except ValueError:
            errors.append(f"{label}.download.original_md5_base64 must be valid base64")
    byte_size = download.get("byte_size")
    if not is_json_integer(byte_size) or byte_size <= 0:
        errors.append(f"{label}.download.byte_size must be a positive integer")

    open_images = require_mapping(item_map.get("open_images"), f"{label}.open_images", errors)
    rotation = open_images.get("rotation")
    if not isinstance(rotation, str) or rotation not in {"0.0", "90.0", "180.0", "270.0"}:
        errors.append(f"{label}.open_images.rotation must be normalized to 0.0, 90.0, 180.0, or 270.0")
    person = open_images.get("person")
    if not isinstance(person, str) or person not in {"present", "absent"}:
        errors.append(f"{label}.open_images.person must be present or absent")
    require_string(open_images.get("person_evidence"), f"{label}.open_images.person_evidence", errors)
    labels = open_images.get("labels")
    if not isinstance(labels, list) or not labels:
        errors.append(f"{label}.open_images.labels must be a non-empty list")
        labels = []
    positive_count = 0
    for label_index, value in enumerate(labels):
        label_map = require_mapping(value, f"{label}.open_images.labels[{label_index}]", errors)
        require_string(label_map.get("mid"), f"{label}.open_images.labels[{label_index}].mid", errors)
        require_string(label_map.get("name"), f"{label}.open_images.labels[{label_index}].name", errors)
        label_source = require_string(label_map.get("source"), f"{label}.open_images.labels[{label_index}].source", errors)
        confidence = label_map.get("confidence")
        if not is_json_integer(confidence) or confidence not in {0, 1}:
            errors.append(f"{label}.open_images.labels[{label_index}].confidence must be 0 or 1")
        elif confidence == 1 and label_source not in POSITIVE_LABEL_SOURCES:
            errors.append(f"{label}.open_images.labels[{label_index}].source must be a human verification source")
        elif confidence == 0 and label_source not in NEGATIVE_LABEL_SOURCES:
            errors.append(f"{label}.open_images.labels[{label_index}].source must be verification or selector-inferred")
        if confidence == 1:
            positive_count += 1
    if positive_count == 0:
        errors.append(f"{label}.open_images.labels must include at least one positive label")

    objects = open_images.get("objects")
    if not isinstance(objects, list) or not objects:
        errors.append(f"{label}.open_images.objects must be a non-empty list")
        objects = []
    for object_index, value in enumerate(objects):
        object_map = require_mapping(value, f"{label}.open_images.objects[{object_index}]", errors)
        require_string(object_map.get("mid"), f"{label}.open_images.objects[{object_index}].mid", errors)
        require_string(object_map.get("name"), f"{label}.open_images.objects[{object_index}].name", errors)
        xmin = object_map.get("xmin")
        xmax = object_map.get("xmax")
        ymin = object_map.get("ymin")
        ymax = object_map.get("ymax")
        for coordinate, coordinate_value in (("xmin", xmin), ("xmax", xmax), ("ymin", ymin), ("ymax", ymax)):
            if not is_json_number(coordinate_value) or not 0 <= coordinate_value <= 1:
                errors.append(f"{label}.open_images.objects[{object_index}].{coordinate} must be between 0 and 1")
        if is_json_number(xmin) and is_json_number(xmax) and xmin >= xmax:
            errors.append(f"{label}.open_images.objects[{object_index}] must have xmin < xmax")
        if is_json_number(ymin) and is_json_number(ymax) and ymin >= ymax:
            errors.append(f"{label}.open_images.objects[{object_index}] must have ymin < ymax")

    narrative = require_mapping(open_images.get("localized_narrative"), f"{label}.open_images.localized_narrative", errors)
    caption = require_string(narrative.get("caption"), f"{label}.open_images.localized_narrative.caption", errors)
    if caption and len(caption) < 40:
        errors.append(f"{label}.open_images.localized_narrative.caption must be descriptive")
    reasons = item_map.get("selection_reasons")
    required_reasons = {"localized_narrative", "object_boxes", "human_verified_labels"}
    reasons_valid = isinstance(reasons, list) and all(isinstance(reason, str) and reason.strip() for reason in reasons)
    reason_set = {reason for reason in reasons} if reasons_valid and isinstance(reasons, list) else set()
    if not reasons_valid or not required_reasons.issubset(reason_set):
        errors.append(f"{label}.selection_reasons must include localized_narrative, object_boxes, and human_verified_labels")
    return item_map


def validate_selection(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    schema_version = payload.get("schema_version")
    if not is_json_integer(schema_version) or schema_version != 1:
        errors.append("schema_version must be 1")
    if payload.get("source_id") != "open_images_v7":
        errors.append("source_id must be open_images_v7")
    if payload.get("profile") != "standard":
        errors.append("profile must be standard")
    generated_from = require_mapping(payload.get("generated_from"), "generated_from", errors)
    if generated_from and generated_from != EXPECTED_GENERATED_FROM:
        errors.append("generated_from must match official Open Images V7 validation metadata URLs")
    requirements = require_mapping(payload.get("selection_requirements"), "selection_requirements", errors)
    selection_stats = require_mapping(payload.get("selection_stats"), "selection_stats", errors)
    for stat_name in (
        "item_count",
        "person_present",
        "person_absent",
        "distinct_positive_labels",
        "distinct_boxed_objects",
    ):
        stat_value = selection_stats.get(stat_name)
        if not is_json_integer(stat_value) or stat_value < 0:
            errors.append(f"selection_stats.{stat_name} must be a non-negative integer")
    items_value = payload.get("items")
    if not isinstance(items_value, list):
        errors.append("items must be a list")
        items_value = []

    seen_ids: set[str] = set()
    seen_open_images_ids: set[str] = set()
    items = [validate_item(item, index, seen_ids, seen_open_images_ids, errors) for index, item in enumerate(items_value)]
    if errors:
        return errors

    stats = computed_stats(items)
    if selection_stats != stats:
        errors.append(f"selection_stats must match computed stats {stats}")
    thresholds = {
        "item_count": requirements.get("min_items"),
        "person_present": requirements.get("min_person_present"),
        "person_absent": requirements.get("min_person_absent"),
        "distinct_positive_labels": requirements.get("min_distinct_positive_labels"),
        "distinct_boxed_objects": requirements.get("min_distinct_boxed_objects"),
    }
    for stat_name, threshold in thresholds.items():
        if not is_json_integer(threshold) or threshold <= 0:
            errors.append(f"selection_requirements threshold for {stat_name} must be a positive integer")
            continue
        if stats[stat_name] < threshold:
            errors.append(f"{stat_name}={stats[stat_name]} is below required {threshold}")
    if requirements.get("localized_narrative_required") is not True:
        errors.append("selection_requirements.localized_narrative_required must be true")
    return errors


def verify_downloads(payload: dict[str, Any]) -> list[str]:
    if env_flag_enabled("MINNEX_DISABLE_NETWORK"):
        return ["MINNEX_DISABLE_NETWORK is enabled; refusing network download verification"]
    errors: list[str] = []
    for item in payload["items"]:
        download = item["download"]
        url = download["url"]
        expected_byte_size = download["byte_size"]
        md5_hasher = hashlib.md5(usedforsecurity=False)
        sha256_hasher = hashlib.sha256()
        byte_count = 0
        oversized = False
        try:
            request = urllib.request.Request(url, headers={"User-Agent": "minnex-photos-testdata-selector/1.0"})
            with urllib.request.urlopen(request, timeout=60) as response:
                final_url = response.geturl()
                if not final_url.startswith("https://"):
                    errors.append(f"{item['id']}: download redirected to non-HTTPS URL {final_url}")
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
                    md5_hasher.update(chunk)
                    sha256_hasher.update(chunk)
        except (OSError, urllib.error.URLError) as exc:
            errors.append(f"{item['id']}: failed to download {url}: {exc}")
            continue
        if oversized:
            continue
        md5 = base64.b64encode(md5_hasher.digest()).decode("ascii")
        sha256 = sha256_hasher.hexdigest()
        if md5 != download["original_md5_base64"]:
            errors.append(f"{item['id']}: OriginalMD5 mismatch: expected {download['original_md5_base64']}, actual {md5}")
        if sha256 != download["sha256"]:
            errors.append(f"{item['id']}: SHA-256 mismatch: expected {download['sha256']}, actual {sha256}")
        if byte_count != expected_byte_size:
            errors.append(f"{item['id']}: byte_size mismatch: expected {expected_byte_size}, actual {byte_count}")
    return errors


def image_list(payload: dict[str, Any]) -> list[str]:
    return [f"{item['split']}/{item['open_images_id']}" for item in payload["items"]]


def main() -> int:
    parser = argparse.ArgumentParser(description="Validate the pinned Open Images V7 source selection.")
    parser.add_argument("--selection", type=Path, default=DEFAULT_SELECTION)
    parser.add_argument("--print-image-list", action="store_true", help="Print validation/<OpenImagesID> lines for the official downloader.")
    parser.add_argument("--write-image-list", type=Path, help="Write validation/<OpenImagesID> lines for the official downloader.")
    parser.add_argument("--verify-downloads", action="store_true", help="Download selected originals and verify MD5, SHA-256, and byte size.")
    args = parser.parse_args()

    try:
        payload = load_selection(args.selection)
    except SelectionValidationError as exc:
        print(f"Open Images selection validation failed: {exc}", file=sys.stderr)
        return 1
    errors = validate_selection(payload)
    if args.verify_downloads and not errors:
        errors.extend(verify_downloads(payload))
    if errors:
        print("Open Images selection validation failed:", file=sys.stderr)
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
        "Open Images selection validation passed: "
        f"{stats['item_count']} items, "
        f"{stats['person_present']} person-present, "
        f"{stats['person_absent']} person-absent, "
        f"{stats['distinct_positive_labels']} labels, "
        f"{stats['distinct_boxed_objects']} boxed objects.",
        file=sys.stderr if args.print_image_list else sys.stdout,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
