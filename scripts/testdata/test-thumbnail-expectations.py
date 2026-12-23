#!/usr/bin/env python3
"""Exercise thumbnail expectation validation without media tools or network access."""

from __future__ import annotations

import copy
import importlib.util
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
MODULE_PATH = ROOT / "scripts" / "testdata" / "validate-expected-output-manifests.py"

spec = importlib.util.spec_from_file_location("expected_output_validator", MODULE_PATH)
if spec is None or spec.loader is None:
    raise SystemExit("Unable to load expected-output validator")
validator = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = validator
spec.loader.exec_module(validator)

corpus_manifests = validator.load_corpus_manifests(ROOT / "testdata" / "manifests")
group_manifests = validator.load_group_manifests(ROOT / "testdata" / "manifests")
path = ROOT / "testdata" / "expected" / "thumbnails" / "standard.expected.json"
payload = validator.load_json_object(path)
fixture_root = ROOT / "testdata" / "fixtures"


def expect_rejection(mutated: dict, needle: str, label: str) -> None:
    errors = validator.validate_expected_payload(
        path, mutated, corpus_manifests, group_manifests, fixture_root
    )
    if not any(needle in error for error in errors):
        raise SystemExit(f"{label}: expected {needle!r}, got {errors}")


missing_dimensions = copy.deepcopy(payload)
missing_dimensions["items"][0]["corrected_dimensions"] = {}
expect_rejection(
    missing_dimensions,
    "corrected_dimensions are missing or invalid",
    "missing dimensions",
)

impossible_aspect = copy.deepcopy(payload)
impossible_aspect["items"][0]["corrected_aspect_ratio"] = 99.0
expect_rejection(
    impossible_aspect,
    "corrected_aspect_ratio must match corrected dimensions",
    "impossible aspect ratio",
)

duplicate_artifact = copy.deepcopy(payload)
duplicate_artifact["items"][0]["artifacts"][1]["id"] = duplicate_artifact["items"][0][
    "artifacts"
][0]["id"]
expect_rejection(duplicate_artifact, "duplicates", "duplicate artifact id")

noncanonical_path = copy.deepcopy(payload)
noncanonical_path["items"][0]["artifacts"][0]["path"] = "C:/thumbnails/bad.jpg"
expect_rejection(
    noncanonical_path,
    "canonical cache path",
    "non-canonical path",
)

parent_escape = copy.deepcopy(payload)
parent_escape["items"][0]["artifacts"][0]["path"] = "../thumbnails/escaped.jpg"
expect_rejection(
    parent_escape,
    "canonical cache path",
    "parent-directory escape",
)

missing_lineage = copy.deepcopy(payload)
missing_lineage["items"][0]["artifacts"][0]["source_lineage"] = {"item_id": "other"}
expect_rejection(
    missing_lineage,
    "source_lineage must match the source item",
    "stale source lineage",
)

positive_on_failure = validator.load_json_object(
    ROOT / "testdata" / "expected" / "thumbnails" / "negative.expected.json"
)
negative_path = ROOT / "testdata" / "expected" / "thumbnails" / "negative.expected.json"
failed_item = next(
    item
    for item in positive_on_failure["items"]
    if item["thumbnail_status"] == "failed"
)
failed_item["artifacts"] = copy.deepcopy(payload["items"][0]["artifacts"])
errors = validator.validate_expected_payload(
    negative_path,
    positive_on_failure,
    corpus_manifests,
    group_manifests,
    fixture_root,
)
if not any("must not attach positive thumbnail artifacts" in error for error in errors):
    raise SystemExit(f"Expected positive-on-failure rejection, got: {errors}")

schema_errors = validator.validate_schema(
    validator.load_json_object(
        ROOT / "testdata" / "manifests" / "expected-output-manifest.schema.json"
    )
)
if schema_errors:
    raise SystemExit(f"Schema validation failed: {schema_errors}")

checked = validator.validate_expected_outputs(
    ROOT / "testdata" / "expected",
    ROOT / "testdata" / "manifests",
    fixture_root,
)
if checked:
    raise SystemExit(f"Checked-in thumbnail expectations failed: {checked}")

sys.path.insert(0, str(ROOT / "scripts" / "testdata"))
builder_spec = importlib.util.spec_from_file_location(
    "build_thumbnail_expectations",
    ROOT / "scripts" / "testdata" / "build-thumbnail-expectations.py",
)
if builder_spec is None or builder_spec.loader is None:
    raise SystemExit("Unable to load thumbnail expectations builder")
builder = importlib.util.module_from_spec(builder_spec)
sys.modules[builder_spec.name] = builder
builder_spec.loader.exec_module(builder)

extended_expected = validator.load_json_object(
    ROOT / "testdata" / "expected" / "thumbnails" / "extended-formats.expected.json"
)
extended_by_id = {
    item["source"]["item_id"]: item for item in extended_expected["items"]
}
for item_id, expected_dims, expected_path in (
    ("imagemagick_fpx_input_truecolor", (70, 46), "image-prep"),
    ("raw_pixls_raw_dmc_fz8", (3072, 2304), "raw-preview"),
    ("raw_pixls_crw_powershot_g1", (2048, 1536), "raw-preview"),
):
    entry = extended_by_id[item_id]
    if entry["thumbnail_status"] != "generated":
        raise SystemExit(
            f"{item_id}: expected thumbnail_status='generated', got {entry['thumbnail_status']!r}"
        )
    if entry["decode_path"] != expected_path:
        raise SystemExit(
            f"{item_id}: expected decode_path={expected_path!r}, got {entry['decode_path']!r}"
        )
    actual_dims = (
        entry["source_dimensions"]["width"],
        entry["source_dimensions"]["height"],
    )
    if actual_dims != expected_dims:
        raise SystemExit(
            f"{item_id}: expected dimensions {expected_dims}, got {actual_dims}"
        )
    fixture_dims = builder.load_exiftool_fixture_dimensions(
        {"id": item_id, "sha256": entry["source"]["sha256"]}
    )
    if fixture_dims != expected_dims:
        raise SystemExit(
            f"{item_id}: expected exiftool fixture dimensions {expected_dims}, got {fixture_dims}"
        )

print("Thumbnail expectation validation tests passed.")
