#!/usr/bin/env python3
"""Validate the source-backed large local import corpus contract."""

from __future__ import annotations

import argparse
import json
import sys
from collections import Counter
from pathlib import Path
from typing import Any


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_MANIFEST = ROOT / "testdata" / "manifests" / "import-10k.manifest.json"
DEFAULT_GROUPS = ROOT / "testdata" / "manifests" / "import-10k.groups.json"
DEFAULT_INVENTORY_ROOT = ROOT / "testdata" / "source-inventories"

SOURCE_MINIMUMS = {
    "coco_2017": 5000,
    "inria_holidays": 4703,
    "lfw": 1000,
    "ucf101": 100,
    "hmdb51": 100,
    "wikimedia_commons": 300,
    "open_images_v7": 500,
    "stanford_mobile_visual_search": 300,
    "raw_pixls_us": 75,
    "poly_haven": 20,
}

THRESHOLDS = {
    "positive_items": 10000,
    "native_real_items": 7500,
    "unique_native_templates": 2000,
    "metadata_items": 1000,
    "ai_label_items": 1000,
    "human_or_negative_items": 500,
    "geotagged_items": 200,
    "face_items": 100,
    "multi_image_face_identities": 50,
    "duplicate_groups": 100,
    "derived_variants": 1000,
    "video_items": 200,
    "video_action_classes": 30,
    "animated_items": 50,
    "realworld_relationship_groups": 100,
}


class LargeCorpusValidationError(Exception):
    pass


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Validate import-10k large corpus source and coverage thresholds."
    )
    parser.add_argument(
        "--manifest",
        type=Path,
        default=DEFAULT_MANIFEST,
        help="import-10k corpus manifest JSON.",
    )
    parser.add_argument(
        "--groups",
        type=Path,
        default=DEFAULT_GROUPS,
        help="import-10k group manifest JSON.",
    )
    parser.add_argument(
        "--inventory-root",
        type=Path,
        default=DEFAULT_INVENTORY_ROOT,
        help="Directory containing source inventory JSON artifacts.",
    )
    parser.add_argument(
        "--no-report", action="store_true", help="Suppress the count summary."
    )
    return parser.parse_args()


def reject_json_constant(value: str) -> None:
    raise LargeCorpusValidationError(f"Invalid JSON numeric constant: {value}")


def load_json_object(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload: Any = json.load(handle, parse_constant=reject_json_constant)
    except OSError as exc:
        raise LargeCorpusValidationError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise LargeCorpusValidationError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise LargeCorpusValidationError(f"{path} must contain a JSON object")
    return payload


def item_tags(item: dict[str, Any]) -> set[str]:
    expected = item.get("expected")
    tags = expected.get("coverage_tags") if isinstance(expected, dict) else None
    return (
        {tag for tag in tags if isinstance(tag, str)}
        if isinstance(tags, list)
        else set()
    )


def capability_state(item: dict[str, Any], capability_name: str) -> str | None:
    expected = item.get("expected")
    capabilities = expected.get("capabilities") if isinstance(expected, dict) else None
    capability = (
        capabilities.get(capability_name) if isinstance(capabilities, dict) else None
    )
    state = capability.get("state") if isinstance(capability, dict) else None
    return state if isinstance(state, str) else None


def item_source_dataset(item: dict[str, Any]) -> str:
    source = item.get("source")
    dataset = source.get("dataset") if isinstance(source, dict) else None
    return dataset if isinstance(dataset, str) else ""


def has_analysis_metadata(item: dict[str, Any]) -> bool:
    expected = item.get("expected")
    if not isinstance(expected, dict):
        return False
    if item_tags(item) & {"ai_label", "object_label", "scene_label"}:
        return True
    source_labels = expected.get("source_labels")
    negative_labels = expected.get("negative_labels")
    caption_count = expected.get("caption_count")
    return (
        (isinstance(source_labels, list) and len(source_labels) > 0)
        or (isinstance(negative_labels, list) and len(negative_labels) > 0)
        or (type(caption_count) is int and caption_count > 0)
    )


def item_action_class(item: dict[str, Any]) -> str:
    expected = item.get("expected")
    action_class = expected.get("action_class") if isinstance(expected, dict) else None
    return action_class if isinstance(action_class, str) and action_class else ""


def count_multi_image_face_identities(items: list[dict[str, Any]]) -> int:
    identities: Counter[str] = Counter()
    for item in items:
        groups = item.get("groups")
        identity = None
        if isinstance(groups, dict):
            identity = groups.get("identity_group") or groups.get("similarity_group")
        if isinstance(identity, str):
            identities[identity] += 1
    return sum(1 for count in identities.values() if count >= 2)


def validate_inventory_artifacts(
    inventory_root: Path,
) -> tuple[dict[str, Any], list[str]]:
    errors: list[str] = []
    summary_path = inventory_root / "import-10k.source-inventory.json"
    if not summary_path.is_file():
        return {}, [f"Missing source inventory summary: {summary_path}"]
    summary = load_json_object(summary_path)
    if summary.get("schema_version") != 1:
        errors.append(f"{summary_path}: schema_version must be 1")
    if summary.get("corpus_profile") != "import-10k":
        errors.append(f"{summary_path}: corpus_profile must be import-10k")
    source_rows = summary.get("sources")
    if not isinstance(source_rows, list) or not source_rows:
        errors.append(f"{summary_path}: sources must be a non-empty array")
    else:
        for index, row in enumerate(source_rows):
            if not isinstance(row, dict):
                errors.append(f"{summary_path}: sources[{index}] must be an object")
                continue
            source_id = row.get("source_id")
            if not isinstance(source_id, str) or not source_id:
                errors.append(
                    f"{summary_path}: sources[{index}].source_id must be present"
                )
            for key in ("selected_items", "skipped_items", "verified_items"):
                value = row.get(key)
                if type(value) is not int or value < 0:
                    errors.append(
                        f"{summary_path}: sources[{index}].{key} must be a non-negative integer"
                    )
            archives = row.get("archives")
            if archives is not None and not isinstance(archives, list):
                errors.append(
                    f"{summary_path}: sources[{index}].archives must be an array when present"
                )
            per_file_urls = row.get("per_file_urls")
            if per_file_urls is not None and not isinstance(per_file_urls, list):
                errors.append(
                    f"{summary_path}: sources[{index}].per_file_urls must be an array when present"
                )
    return summary, errors


def validate_large_corpus(
    manifest: dict[str, Any], groups: dict[str, Any], inventory_root: Path
) -> tuple[dict[str, int], list[str]]:
    errors: list[str] = []
    if manifest.get("corpus_id") != "import-10k":
        errors.append("manifest corpus_id must be import-10k")
    if groups.get("corpus_id") != "import-10k":
        errors.append("group manifest corpus_id must be import-10k")

    raw_items = manifest.get("items")
    items = (
        [item for item in raw_items if isinstance(item, dict)]
        if isinstance(raw_items, list)
        else []
    )
    if not isinstance(raw_items, list):
        errors.append("manifest items must be an array")

    source_counts = Counter(item_source_dataset(item) for item in items)
    positive_items = [
        item
        for item in items
        if item.get("media_class") in {"native_real", "derived_real"}
        and item.get("kind") != "sidecar"
    ]
    native_items = [
        item
        for item in items
        if item.get("media_class") == "native_real" and item.get("kind") != "sidecar"
    ]
    unique_native_hashes = {
        item.get("sha256")
        for item in native_items
        if isinstance(item.get("sha256"), str)
    }

    duplicate_groups = (
        groups.get("duplicate_groups")
        if isinstance(groups.get("duplicate_groups"), list)
        else []
    )
    related_groups = (
        groups.get("related_asset_groups")
        if isinstance(groups.get("related_asset_groups"), list)
        else []
    )

    counts = {
        "positive_items": len(positive_items),
        "native_real_items": len(native_items),
        "unique_native_templates": len(unique_native_hashes),
        "metadata_items": sum(1 for item in items if has_analysis_metadata(item)),
        "ai_label_items": sum(
            1
            for item in items
            if item_tags(item) & {"ai_label", "object_label", "scene_label"}
        ),
        "human_or_negative_items": sum(
            1
            for item in items
            if item_tags(item) & {"human", "person", "negative_evidence"}
            or item_source_dataset(item) == "lfw"
        ),
        "geotagged_items": sum(
            1
            for item in items
            if "geotagged" in item_tags(item)
            or capability_state(item, "gps_location") == "required"
        ),
        "face_items": sum(
            1
            for item in items
            if item_source_dataset(item) == "lfw"
            or capability_state(item, "face_detection_recognition") == "required"
        ),
        "multi_image_face_identities": count_multi_image_face_identities(items),
        "duplicate_groups": len(duplicate_groups),
        "derived_variants": sum(
            1
            for item in items
            if item.get("media_class") == "derived_real" or "variant" in item_tags(item)
        ),
        "video_items": sum(1 for item in items if item.get("kind") == "video"),
        "video_action_classes": len(
            {
                item_action_class(item)
                for item in items
                if item.get("kind") == "video" and item_action_class(item)
            }
        ),
        "animated_items": sum(
            1
            for item in items
            if item.get("kind") == "animated_image" or "animated" in item_tags(item)
        ),
        "realworld_relationship_groups": len(related_groups),
    }

    for name, minimum in THRESHOLDS.items():
        if counts[name] < minimum:
            errors.append(f"{name} must be at least {minimum}, got {counts[name]}")
    for source_id, minimum in SOURCE_MINIMUMS.items():
        actual = source_counts[source_id]
        counts[f"source_{source_id}"] = actual
        if actual < minimum:
            errors.append(
                f"source {source_id} must contribute at least {minimum} item(s), got {actual}"
            )

    inventory, inventory_errors = validate_inventory_artifacts(inventory_root)
    errors.extend(inventory_errors)
    source_rows = inventory.get("sources") if isinstance(inventory, dict) else None
    if isinstance(source_rows, list):
        inventory_counts = {
            row.get("source_id"): row.get("selected_items")
            for row in source_rows
            if isinstance(row, dict)
        }
        for source_id, minimum in SOURCE_MINIMUMS.items():
            selected = inventory_counts.get(source_id)
            if selected is None:
                errors.append(f"source inventory must include {source_id}")
            elif type(selected) is int and selected < minimum:
                errors.append(
                    f"source inventory {source_id}.selected_items must be at least {minimum}, got {selected}"
                )

    return counts, errors


def main() -> int:
    args = parse_args()
    try:
        manifest = load_json_object(args.manifest)
        groups = load_json_object(args.groups)
        counts, errors = validate_large_corpus(manifest, groups, args.inventory_root)
    except LargeCorpusValidationError as exc:
        print(f"Large corpus validation failed: {exc}", file=sys.stderr)
        return 1
    if not args.no_report:
        print("Large corpus summary:")
        for key in sorted(counts):
            print(f"- {key}: {counts[key]}")
    if errors:
        print("Large corpus validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1
    print("Large corpus validation passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
