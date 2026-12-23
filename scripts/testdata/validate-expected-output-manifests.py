#!/usr/bin/env python3
"""Validate expected output manifest schema and checked-in golden outputs."""

from __future__ import annotations

import argparse
import json
import re
import sys
from collections import Counter
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parents[2]
EXIFTOOL_COPY_KEY = re.compile(r"^([^:]+):Copy\d+:(.+)$")
DEFAULT_SCHEMA = (
    ROOT / "testdata" / "manifests" / "expected-output-manifest.schema.json"
)
DEFAULT_EXPECTED_ROOT = ROOT / "testdata" / "expected"
DEFAULT_MANIFEST_ROOT = ROOT / "testdata" / "manifests"
DEFAULT_FIXTURE_ROOT = ROOT / "testdata" / "fixtures"
EXPECTED_DRAFT = "https://json-schema.org/draft/2020-12/schema"
EXPECTED_INSTANCE_REF = "expected-output-manifest.schema.json"
EXPECTED_SAFE_RELATIVE_PATH_PATTERN = (
    r"^(?!/)(?!.*\\)(?!.*(?:^|/)\.\.?(?:/|$))(?!.*//)(?!.*/$)[^\u0000-\u001f]+$"
)
EXPECTED_PROFILE_ENUM = {
    "smoke",
    "standard",
    "extended-formats",
    "retrieval",
    "faces",
    "video",
    "realworld",
    "import-10k",
    "scale",
    "negative",
}
EXPECTED_FAMILIES = {
    "discovery",
    "metadata",
    "resolution",
    "thumbnails",
    "duplicates",
    "fusion",
    "similarity",
    "facets",
    "browsing",
}
GROUP_FAMILIES = {"duplicates", "fusion", "similarity", "browsing"}
THUMBNAIL_SUCCESS_DECODE_PATHS = {
    "libvips-still",
    "ffmpeg-heif",
    "raw-preview",
    "raw-full",
    "image-prep",
    "ffmpeg-keyframe",
}
THUMBNAIL_TIERS = (
    ("small", 256, 82),
    ("medium", 512, 85),
    ("large", 1024, 88),
)
THUMBNAIL_REQUIRED_NEGATIVE_FAILURES = {
    "corrupt_truncated",
    "zero_byte",
    "wrong_extension",
    "unsupported_raw",
    "source_unreadable",
    "suspiciously_small",
}
SINGLE_VALUED_FACETS = {"format", "media_kind", "media_class", "source_dataset"}
METADATA_TOOL_NAMES = {"exiftool", "ffprobe", "image-identify"}
METADATA_FIXTURE_LOOKUP_ORDER = ["sha256", "relative_path"]
METADATA_REQUIRED_SCHEMA_DEFS = {
    "toolName",
    "metadataFixtureLookup",
    "rawToolFixtureRef",
}
WALLET_URI_PATTERN = re.compile(r"\bbitcoin:bc1[0-9a-z]+(?:\?[^\s\"']*)?", re.IGNORECASE)
ALLOWED_FIXTURE_WALLET_URIS = {
    (
        "testdata/fixtures/exiftool/imagemagick_bitcoin_svg.e9da87ffa0dab09a52b0a3dd5dc3ab7bac5d5d02b476129a4b1c1f12c2a2d7a0.json",
        "bitcoin:bc1qd7lckxu36ceupgt4wpnvnug3dr8jcnpqxsla2k?label=ImageMagick%20Donation",
    )
}


class ExpectedOutputValidationError(Exception):
    pass


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Validate expected output manifests.")
    parser.add_argument(
        "--schema",
        type=Path,
        default=DEFAULT_SCHEMA,
        help="Schema JSON file to validate.",
    )
    parser.add_argument(
        "--expected-root",
        type=Path,
        default=DEFAULT_EXPECTED_ROOT,
        help="Directory containing <family>/<profile>.expected.json files.",
    )
    parser.add_argument(
        "--manifest-root",
        type=Path,
        default=DEFAULT_MANIFEST_ROOT,
        help="Directory containing corpus and group manifests.",
    )
    parser.add_argument(
        "--fixture-root",
        type=Path,
        default=DEFAULT_FIXTURE_ROOT,
        help="Directory containing raw tool fixtures referenced by metadata expectations.",
    )
    return parser.parse_args()


def reject_json_constant(value: str) -> None:
    raise ExpectedOutputValidationError(f"Invalid JSON numeric constant: {value}")


def is_json_integer(value: Any) -> bool:
    return type(value) is int


def load_json_object(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload = json.load(handle, parse_constant=reject_json_constant)
    except OSError as exc:
        raise ExpectedOutputValidationError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise ExpectedOutputValidationError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise ExpectedOutputValidationError(f"{path} must contain a JSON object")
    return payload


def require_mapping(value: Any, label: str, errors: list[str]) -> dict[str, Any]:
    if not isinstance(value, dict):
        errors.append(f"{label} must be an object")
        return {}
    return value


def require_list(value: Any, label: str, errors: list[str]) -> list[Any]:
    if not isinstance(value, list):
        errors.append(f"{label} must be a list")
        return []
    return value


def require_string(value: Any, label: str, errors: list[str]) -> str:
    if not isinstance(value, str) or not value.strip():
        errors.append(f"{label} must be a non-empty string")
        return ""
    return value


def collect_string_enum(value: Any, label: str, errors: list[str]) -> set[str]:
    enum_values = require_list(value, label, errors)
    enum_set: set[str] = set()
    for index, enum_value in enumerate(enum_values):
        if not isinstance(enum_value, str):
            errors.append(f"{label}[{index}] must be a string")
            continue
        enum_set.add(enum_value)
    return enum_set


def expect_enum(
    defs: dict[str, Any], name: str, expected: set[str], errors: list[str]
) -> None:
    enum_def = require_mapping(defs.get(name), f"$defs.{name}", errors)
    actual = collect_string_enum(enum_def.get("enum"), f"$defs.{name}.enum", errors)
    if actual != expected:
        errors.append(
            f"$defs.{name}.enum must be {sorted(expected)!r}, got {sorted(actual)!r}"
        )


def validate_schema(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if payload.get("$schema") != EXPECTED_DRAFT:
        errors.append(f"$schema must be {EXPECTED_DRAFT!r}")
    if not require_string(payload.get("$id"), "$id", errors).startswith(
        "https://minnex.app/"
    ):
        errors.append("$id must use the https://minnex.app/ schema namespace")
    if payload.get("type") != "object":
        errors.append("root type must be object")
    if payload.get("unevaluatedProperties") is not False:
        errors.append("root unevaluatedProperties must be false")

    required = require_list(payload.get("required"), "required", errors)
    for key in (
        "$schema",
        "schema_version",
        "corpus_id",
        "family",
        "generated_at",
        "source_manifest",
        "summary",
    ):
        if key not in required:
            errors.append(f"root required must include {key!r}")

    properties = require_mapping(payload.get("properties"), "properties", errors)
    if "template_expectations" not in properties:
        errors.append("properties must include 'template_expectations'")
    schema_property = require_mapping(
        properties.get("$schema"), "properties.$schema", errors
    )
    if schema_property.get("const") != EXPECTED_INSTANCE_REF:
        errors.append(f"properties.$schema.const must be {EXPECTED_INSTANCE_REF!r}")
    schema_version = require_mapping(
        properties.get("schema_version"), "properties.schema_version", errors
    )
    schema_version_const = schema_version.get("const")
    if not is_json_integer(schema_version_const) or schema_version_const != 1:
        errors.append("properties.schema_version.const must be 1")

    defs = require_mapping(payload.get("$defs"), "$defs", errors)
    for name in (
        "corpusProfile",
        "expectedFamily",
        "itemId",
        "sha256",
        "safeRelativePath",
        "sourceRef",
        "itemExpectedOutput",
        *sorted(METADATA_REQUIRED_SCHEMA_DEFS),
    ):
        if name not in defs:
            errors.append(f"$defs must include {name!r}")
    expect_enum(defs, "corpusProfile", EXPECTED_PROFILE_ENUM, errors)
    expect_enum(defs, "expectedFamily", EXPECTED_FAMILIES, errors)
    safe_relative_path = require_mapping(
        defs.get("safeRelativePath"), "$defs.safeRelativePath", errors
    )
    if safe_relative_path.get("pattern") != EXPECTED_SAFE_RELATIVE_PATH_PATTERN:
        errors.append(
            "$defs.safeRelativePath.pattern must reject absolute paths, dot segments, duplicate slashes, trailing slashes, backslashes, and ASCII controls"
        )

    source_ref = require_mapping(defs.get("sourceRef"), "$defs.sourceRef", errors)
    source_required = require_list(
        source_ref.get("required"), "$defs.sourceRef.required", errors
    )
    for key in ("item_id", "relative_path", "sha256", "byte_size"):
        if key not in source_required:
            errors.append(f"$defs.sourceRef.required must include {key!r}")
    if source_ref.get("unevaluatedProperties") is not False:
        errors.append("$defs.sourceRef.unevaluatedProperties must be false")
    expect_enum(defs, "toolName", METADATA_TOOL_NAMES, errors)
    fixture_lookup = require_mapping(
        defs.get("metadataFixtureLookup"), "$defs.metadataFixtureLookup", errors
    )
    lookup_required = require_list(
        fixture_lookup.get("required"), "$defs.metadataFixtureLookup.required", errors
    )
    for key in ("sha256", "relative_path"):
        if key not in lookup_required:
            errors.append(f"$defs.metadataFixtureLookup.required must include {key!r}")
    raw_tool_fixture_ref = require_mapping(
        defs.get("rawToolFixtureRef"), "$defs.rawToolFixtureRef", errors
    )
    raw_ref_required = require_list(
        raw_tool_fixture_ref.get("required"), "$defs.rawToolFixtureRef.required", errors
    )
    for key in ("path", "lookup", "lookup_order"):
        if key not in raw_ref_required:
            errors.append(f"$defs.rawToolFixtureRef.required must include {key!r}")
    return errors


def repo_relative(path: Path) -> str:
    try:
        return path.resolve().relative_to(ROOT).as_posix()
    except ValueError:
        return path.as_posix()


def is_safe_relative_ref(value: str) -> bool:
    if not value or any(ord(character) < 32 for character in value):
        return False
    path = Path(value)
    if path.is_absolute() or "\\" in value:
        return False
    parts = value.split("/")
    return all(part and part not in {".", ".."} for part in parts)


def expected_source_ref(item: dict[str, Any]) -> dict[str, Any]:
    return {
        "item_id": item["id"],
        "relative_path": item["relative_path"],
        "sha256": item["sha256"],
        "byte_size": item["byte_size"],
    }


def load_fixture_payload(
    path: Path, errors: list[str], label: str
) -> dict[str, Any] | None:
    try:
        payload = load_json_object(path)
    except ExpectedOutputValidationError as exc:
        errors.append(f"{label} cannot be read: {exc}")
        return None
    return payload


def iter_strings(value: Any, path: str = "$") -> list[tuple[str, str]]:
    if isinstance(value, str):
        return [(path, value)]
    if isinstance(value, list):
        strings: list[tuple[str, str]] = []
        for index, item in enumerate(value):
            strings.extend(iter_strings(item, f"{path}[{index}]"))
        return strings
    if isinstance(value, dict):
        strings = []
        for key, item in sorted(value.items()):
            strings.extend(iter_strings(item, f"{path}.{key}"))
        return strings
    return []


def validate_fixture_sensitive_values(
    fixture_path: Path, fixture: dict[str, Any], errors: list[str]
) -> None:
    fixture_ref = repo_relative(fixture_path)
    for field_path, value in iter_strings(fixture):
        for match in WALLET_URI_PATTERN.finditer(value):
            wallet_uri = match.group(0)
            if (fixture_ref, wallet_uri) in ALLOWED_FIXTURE_WALLET_URIS:
                continue
            errors.append(
                f"{fixture_ref}: {field_path} contains an unallowlisted wallet URI; checked raw fixtures must preserve only explicitly approved upstream fixture values"
            )


def load_corpus_manifests(manifest_root: Path) -> dict[str, dict[str, Any]]:
    manifests: dict[str, dict[str, Any]] = {}
    for path in sorted(manifest_root.glob("*.manifest.json")):
        payload = load_json_object(path)
        corpus_id = payload.get("corpus_id")
        if isinstance(corpus_id, str):
            manifests[corpus_id] = payload
    return manifests


def load_group_manifests(manifest_root: Path) -> dict[str, dict[str, Any]]:
    manifests: dict[str, dict[str, Any]] = {}
    for path in sorted(manifest_root.glob("*.groups.json")):
        payload = load_json_object(path)
        corpus_id = payload.get("corpus_id")
        if isinstance(corpus_id, str):
            manifests[corpus_id] = payload
    return manifests


def manifest_items_by_id(corpus_manifest: dict[str, Any]) -> dict[str, dict[str, Any]]:
    items: dict[str, dict[str, Any]] = {}
    for raw_item in corpus_manifest.get("items", []):
        if isinstance(raw_item, dict) and isinstance(raw_item.get("id"), str):
            items[raw_item["id"]] = raw_item
    return items


def validate_item_source(
    path: Path,
    source: Any,
    items_by_id: dict[str, dict[str, Any]],
    label: str,
    errors: list[str],
) -> str:
    source_map = require_mapping(source, f"{path}: {label}.source", errors)
    item_id = source_map.get("item_id")
    if not isinstance(item_id, str):
        errors.append(f"{path}: {label}.source.item_id must be a string")
        return ""
    manifest_item = items_by_id.get(item_id)
    if manifest_item is None:
        errors.append(
            f"{path}: {label}.source.item_id references unknown item {item_id!r}"
        )
        return item_id
    expected = expected_source_ref(manifest_item)
    if source_map != expected:
        errors.append(
            f"{path}: {label}.source must match corpus manifest item {item_id!r}"
        )
    return item_id


def item_ids_from_expected_items(
    path: Path,
    payload: dict[str, Any],
    items_by_id: dict[str, dict[str, Any]],
    errors: list[str],
) -> list[str]:
    raw_items = require_list(payload.get("items"), f"{path}: items", errors)
    item_ids: list[str] = []
    seen: set[str] = set()
    for index, raw_item in enumerate(raw_items):
        item = require_mapping(raw_item, f"{path}: items[{index}]", errors)
        item_id = validate_item_source(
            path, item.get("source"), items_by_id, f"items[{index}]", errors
        )
        if item_id in seen:
            errors.append(
                f"{path}: items[{index}].source.item_id duplicates {item_id!r}"
            )
        seen.add(item_id)
        item_ids.append(item_id)
    return item_ids


def counter_from_items(items: list[dict[str, Any]], key: str) -> dict[str, int]:
    return dict(sorted(Counter(str(item.get(key)) for item in items).items()))


def expected_discovered(manifest_item: dict[str, Any]) -> bool:
    expected = manifest_item.get("expected")
    capabilities = expected.get("capabilities") if isinstance(expected, dict) else None
    file_discovery = (
        capabilities.get("file_discovery") if isinstance(capabilities, dict) else None
    )
    if isinstance(file_discovery, dict) and isinstance(
        file_discovery.get("state"), str
    ):
        return file_discovery["state"] in {"required", "allowed"}
    return True


def validate_count_map(
    actual: Any, expected: dict[str, int], path: Path, label: str, errors: list[str]
) -> None:
    if actual != expected:
        errors.append(f"{path}: {label} must be {expected!r}, got {actual!r}")


def validate_discovery(
    path: Path,
    payload: dict[str, Any],
    manifest_items: list[dict[str, Any]],
    items_by_id: dict[str, dict[str, Any]],
    errors: list[str],
) -> None:
    item_ids = item_ids_from_expected_items(path, payload, items_by_id, errors)
    expected_ids = [item["id"] for item in manifest_items]
    expected_discovered_by_id = {
        item["id"]: expected_discovered(item) for item in manifest_items
    }
    discovered_count = sum(
        1 for discovered in expected_discovered_by_id.values() if discovered
    )
    skipped_count = len(manifest_items) - discovered_count
    if sorted(item_ids) != sorted(expected_ids):
        errors.append(
            f"{path}: discovery items must cover exactly the source manifest items"
        )
    summary = require_mapping(payload.get("summary"), f"{path}: summary", errors)
    validate_count_map(
        summary.get("by_kind"),
        counter_from_items(manifest_items, "kind"),
        path,
        "summary.by_kind",
        errors,
    )
    validate_count_map(
        summary.get("by_format"),
        counter_from_items(manifest_items, "format"),
        path,
        "summary.by_format",
        errors,
    )
    validate_count_map(
        summary.get("by_media_class"),
        counter_from_items(manifest_items, "media_class"),
        path,
        "summary.by_media_class",
        errors,
    )
    if summary.get("total_items") != len(manifest_items):
        errors.append(f"{path}: summary.total_items must be {len(manifest_items)}")
    if summary.get("discovered_count") != discovered_count:
        errors.append(f"{path}: summary.discovered_count must be {discovered_count}")
    if summary.get("skipped_count") != skipped_count:
        errors.append(f"{path}: summary.skipped_count must be {skipped_count}")
    if (
        is_json_integer(summary.get("discovered_count"))
        and is_json_integer(summary.get("skipped_count"))
        and summary["discovered_count"] + summary["skipped_count"]
        != len(manifest_items)
    ):
        errors.append(
            f"{path}: discovered_count + skipped_count must equal total_items"
        )
    for index, raw_item in enumerate(
        require_list(payload.get("items"), f"{path}: items", errors)
    ):
        item = require_mapping(raw_item, f"{path}: items[{index}]", errors)
        source = item.get("source")
        if not isinstance(source, dict):
            continue
        manifest_item = items_by_id.get(str(source.get("item_id")))
        if manifest_item is None:
            continue
        for key in ("media_class", "kind", "format"):
            if item.get(key) != manifest_item.get(key):
                errors.append(
                    f"{path}: items[{index}].{key} must match corpus manifest"
                )
        expected_flag = expected_discovered_by_id.get(manifest_item["id"], True)
        if item.get("expected_discovered") is not expected_flag:
            errors.append(
                f"{path}: items[{index}].expected_discovered must match corpus manifest file_discovery capability"
            )


def validate_metadata(
    path: Path,
    payload: dict[str, Any],
    corpus_manifest: dict[str, Any],
    items_by_id: dict[str, dict[str, Any]],
    fixture_root: Path,
    errors: list[str],
) -> None:
    fixture_root_resolved = fixture_root.resolve()
    summary = require_mapping(payload.get("summary"), f"{path}: summary", errors)
    if (
        payload.get("corpus_id") == "import-10k"
        and summary.get("template_fixture_strategy") == "scale_template_expectation_ref"
    ):
        validate_metadata_template_expectations(
            path, payload, corpus_manifest, items_by_id, summary, errors
        )
        return

    item_ids = item_ids_from_expected_items(path, payload, items_by_id, errors)
    if set(item_ids) != set(items_by_id) or len(item_ids) != len(items_by_id):
        errors.append(
            f"{path}: metadata items must cover every manifest item exactly once"
        )
    if summary.get("item_count") != len(items_by_id):
        errors.append(f"{path}: summary.item_count must be {len(items_by_id)}")
    validate_metadata_representative_coverage(path, summary, items_by_id, errors)
    for index, raw_item in enumerate(
        require_list(payload.get("items"), f"{path}: items", errors)
    ):
        item = require_mapping(raw_item, f"{path}: items[{index}]", errors)
        source = item.get("source")
        if not isinstance(source, dict) or not isinstance(source.get("item_id"), str):
            continue
        item_id = source["item_id"]
        if "fixture_refs" in item:
            errors.append(
                f"{path}: items[{index}].fixture_refs is obsolete; use raw_tool_fixture_refs"
            )
        if "raw_field_expectations" in item:
            errors.append(
                f"{path}: items[{index}].raw_field_expectations is obsolete; use normalized_field_expectations"
            )
        normalized = item.get("normalized_field_expectations")
        if normalized is not None and not isinstance(normalized, dict):
            errors.append(
                f"{path}: items[{index}].normalized_field_expectations must be an object when present"
            )
        source_categories = item.get("source_categories")
        if source_categories is not None:
            validate_string_list(
                source_categories, f"{path}: items[{index}].source_categories", errors
            )
        expected_tools = require_list(
            item.get("expected_tools"), f"{path}: items[{index}].expected_tools", errors
        )
        fixture_refs = require_mapping(
            item.get("raw_tool_fixture_refs"),
            f"{path}: items[{index}].raw_tool_fixture_refs",
            errors,
        )
        for tool in expected_tools:
            if not isinstance(tool, str):
                errors.append(
                    f"{path}: items[{index}].expected_tools entries must be strings"
                )
                continue
            if tool not in METADATA_TOOL_NAMES:
                errors.append(
                    f"{path}: items[{index}].expected_tools contains unsupported metadata tool {tool!r}"
                )
                continue
            ref = require_mapping(
                fixture_refs.get(tool),
                f"{path}: items[{index}].raw_tool_fixture_refs[{tool!r}]",
                errors,
            )
            validate_raw_tool_fixture_ref(
                path,
                f"items[{index}]",
                item_id,
                tool,
                source,
                ref,
                fixture_root_resolved,
                fixture_root,
                errors,
            )


def validate_metadata_template_expectations(
    path: Path,
    payload: dict[str, Any],
    corpus_manifest: dict[str, Any],
    items_by_id: dict[str, dict[str, Any]],
    summary: dict[str, Any],
    errors: list[str],
) -> None:
    if summary.get("item_count") != len(items_by_id):
        errors.append(f"{path}: summary.item_count must be {len(items_by_id)}")
    validate_metadata_representative_coverage(path, summary, items_by_id, errors)

    templates = require_list(
        corpus_manifest.get("scale_template_expectations"),
        f"{path}: scale_template_expectations",
        errors,
    )
    template_by_id: dict[str, dict[str, Any]] = {}
    for index, raw_template in enumerate(templates):
        template = require_mapping(
            raw_template, f"{path}: scale_template_expectations[{index}]", errors
        )
        template_id = template.get("item_id")
        if not isinstance(template_id, str):
            errors.append(
                f"{path}: scale_template_expectations[{index}].item_id must be a string"
            )
            continue
        template_by_id[template_id] = template

    expected_counts: Counter[str] = Counter()
    for item in items_by_id.values():
        expected = item.get("expected")
        expectation_ref = (
            expected.get("scale_template_expectation_ref")
            if isinstance(expected, dict)
            else None
        )
        if isinstance(expectation_ref, str):
            expected_counts[expectation_ref] += 1

    if summary.get("template_reference_count") != len(template_by_id):
        errors.append(
            f"{path}: summary.template_reference_count must be {len(template_by_id)}"
        )
    if summary.get("template_item_count") != sum(expected_counts.values()):
        errors.append(
            f"{path}: summary.template_item_count must be {sum(expected_counts.values())}"
        )
    expected_reference_counts = dict(sorted(expected_counts.items()))
    if summary.get("template_references") != expected_reference_counts:
        errors.append(
            f"{path}: summary.template_references must be {expected_reference_counts!r}"
        )

    template_expectations = require_list(
        payload.get("template_expectations"), f"{path}: template_expectations", errors
    )
    actual_template_ids: set[str] = set()
    for index, raw_expectation in enumerate(template_expectations):
        expectation = require_mapping(
            raw_expectation, f"{path}: template_expectations[{index}]", errors
        )
        template_id = expectation.get("item_id")
        if not isinstance(template_id, str):
            errors.append(
                f"{path}: template_expectations[{index}].item_id must be a string"
            )
            continue
        if template_id in actual_template_ids:
            errors.append(
                f"{path}: template_expectations[{index}].item_id duplicates {template_id!r}"
            )
        actual_template_ids.add(template_id)
        manifest_template = template_by_id.get(template_id)
        if manifest_template is None:
            errors.append(
                f"{path}: template_expectations[{index}].item_id references unknown scale template {template_id!r}"
            )
            continue
        if expectation.get("relative_path") != manifest_template.get("relative_path"):
            errors.append(
                f"{path}: template_expectations[{index}].relative_path must match scale template {template_id!r}"
            )
        metadata_sources = expectation.get("metadata_sources_required")
        if metadata_sources is not None:
            validate_string_list(
                metadata_sources,
                f"{path}: template_expectations[{index}].metadata_sources_required",
                errors,
            )
        if "raw_tool_fixture_refs" in expectation:
            errors.append(
                f"{path}: template_expectations[{index}].raw_tool_fixture_refs must not duplicate per-item raw fixtures"
            )

    if actual_template_ids != set(template_by_id):
        errors.append(
            f"{path}: template_expectations must cover scale templates {sorted(template_by_id)!r}"
        )

    if "items" in payload:
        item_ids = item_ids_from_expected_items(path, payload, items_by_id, errors)
        if len(item_ids) > len(template_by_id):
            errors.append(
                f"{path}: import-10k metadata items must stay representative; use template_expectations instead of per-clone rows"
            )


def validate_string_list(value: Any, label: str, errors: list[str]) -> list[str]:
    values = require_list(value, label, errors)
    normalized: list[str] = []
    seen: set[str] = set()
    for index, entry in enumerate(values):
        if not isinstance(entry, str) or not entry.strip():
            errors.append(f"{label}[{index}] must be a non-empty string")
            continue
        if entry in seen:
            errors.append(f"{label}[{index}] duplicates {entry!r}")
            continue
        seen.add(entry)
        normalized.append(entry)
    return normalized


def validate_metadata_representative_coverage(
    path: Path,
    summary: dict[str, Any],
    items_by_id: dict[str, dict[str, Any]],
    errors: list[str],
) -> None:
    coverage = summary.get("representative_coverage")
    if coverage is None:
        return
    coverage_map = require_mapping(
        coverage, f"{path}: summary.representative_coverage", errors
    )
    for key, value in coverage_map.items():
        if not isinstance(key, str) or not key.strip():
            errors.append(
                f"{path}: summary.representative_coverage keys must be non-empty strings"
            )
            continue
        ids = validate_string_list(
            value, f"{path}: summary.representative_coverage[{key!r}]", errors
        )
        if not ids:
            errors.append(
                f"{path}: summary.representative_coverage[{key!r}] must identify at least one representative item"
            )
        for item_id in ids:
            if item_id not in items_by_id:
                errors.append(
                    f"{path}: summary.representative_coverage[{key!r}] references unknown item {item_id!r}"
                )


def validate_raw_tool_fixture_ref(
    path: Path,
    label: str,
    item_id: str,
    tool: str,
    source: dict[str, Any],
    ref: dict[str, Any],
    fixture_root_resolved: Path,
    fixture_root: Path,
    errors: list[str],
) -> None:
    ref_path = ref.get("path")
    if not isinstance(ref_path, str):
        errors.append(
            f"{path}: {label}.raw_tool_fixture_refs[{tool!r}].path must be a string"
        )
        return
    if not is_safe_relative_ref(ref_path):
        errors.append(
            f"{path}: fixture reference for {item_id} must be a safe relative path"
        )
        return
    lookup = require_mapping(
        ref.get("lookup"),
        f"{path}: {label}.raw_tool_fixture_refs[{tool!r}].lookup",
        errors,
    )
    if lookup.get("sha256") != source.get("sha256"):
        errors.append(
            f"{path}: fixture lookup for {item_id} must use source SHA-256 first"
        )
    if lookup.get("relative_path") != source.get("relative_path"):
        errors.append(
            f"{path}: fixture lookup for {item_id} must include corpus-relative path fallback"
        )
    if ref.get("lookup_order") != METADATA_FIXTURE_LOOKUP_ORDER:
        errors.append(
            f"{path}: fixture lookup for {item_id} must use lookup_order {METADATA_FIXTURE_LOOKUP_ORDER!r}"
        )
    try:
        fixture_path = (ROOT / ref_path).resolve()
    except (OSError, RuntimeError, ValueError) as exc:
        errors.append(
            f"{path}: fixture reference for {item_id} cannot be resolved: {exc}"
        )
        return
    try:
        fixture_path.relative_to(fixture_root_resolved)
    except ValueError:
        errors.append(
            f"{path}: fixture reference for {item_id} must live under {repo_relative(fixture_root)}"
        )
        return
    if not fixture_path.is_file():
        errors.append(f"{path}: fixture reference missing for {item_id}: {ref_path}")
        return
    source_sha = source.get("sha256")
    if isinstance(source_sha, str) and f".{source_sha}.json" not in fixture_path.name:
        errors.append(
            f"{path}: fixture reference for {item_id} must include the source SHA-256 in the fixture filename"
        )
    fixture = load_fixture_payload(
        fixture_path, errors, f"{path}: fixture reference for {item_id}"
    )
    if fixture is None:
        return
    validate_fixture_sensitive_values(fixture_path, fixture, errors)
    if fixture.get("tool") != tool:
        errors.append(
            f"{path}: fixture reference for {item_id} must point to {tool!r} output"
        )
    if fixture.get("source") != source:
        errors.append(
            f"{path}: fixture source for {item_id} must match expected source lookup"
        )
    for raw_key in ("stdout", "stderr", "parsed_json"):
        if raw_key not in fixture:
            errors.append(
                f"{path}: fixture reference for {item_id} must preserve raw tool {raw_key}"
            )


def validate_resolution(
    path: Path,
    payload: dict[str, Any],
    corpus_manifest: dict[str, Any],
    items_by_id: dict[str, dict[str, Any]],
    errors: list[str],
) -> None:
    summary = require_mapping(payload.get("summary"), f"{path}: summary", errors)
    if summary.get("virtual_media_count") != len(items_by_id):
        errors.append(f"{path}: summary.virtual_media_count must be {len(items_by_id)}")
    if summary.get("asset_count") != len(items_by_id):
        errors.append(f"{path}: summary.asset_count must be {len(items_by_id)}")
    excluded = require_mapping(payload.get("excluded_profiles"), f"{path}: excluded_profiles", errors)
    if not isinstance(excluded.get("faces"), str) or not excluded["faces"].strip():
        errors.append(f"{path}: excluded_profiles.faces must state the biometric-resolution boundary")
    representatives = summary.get("representative_item_ids", [])
    if not isinstance(representatives, list) or any(not isinstance(item_id, str) or item_id not in items_by_id for item_id in representatives):
        errors.append(f"{path}: summary.representative_item_ids must reference source manifest items")
    if payload.get("corpus_id") == "retrieval":
        isolation = require_list(payload.get("isolation_expectations"), f"{path}: isolation_expectations", errors)
        if not isolation:
            errors.append(f"{path}: retrieval must state duplicate-group isolation expectations")
        for index, expectation in enumerate(isolation):
            entry = require_mapping(expectation, f"{path}: isolation_expectations[{index}]", errors)
            if entry.get("library_items_per_source_file") is not True or entry.get("cross_file_value_harvesting") is not False:
                errors.append(f"{path}: isolation expectations must keep one item per source file without cross-file harvesting")
        return
    if payload.get("corpus_id") == "import-10k":
        templates = require_list(payload.get("template_expectations"), f"{path}: template_expectations", errors)
        source_templates = require_list(corpus_manifest.get("scale_template_expectations"), f"{path}: source scale_template_expectations", errors)
        source_by_id = {
            entry.get("item_id"): entry for entry in source_templates
            if isinstance(entry, dict) and isinstance(entry.get("item_id"), str)
        }
        template_ids = set()
        for index, template in enumerate(templates):
            entry = require_mapping(template, f"{path}: template_expectations[{index}]", errors)
            item_id = entry.get("item_id")
            template_ids.add(item_id)
            source = source_by_id.get(item_id)
            if source is None:
                errors.append(f"{path}: template_expectations[{index}].item_id must reference a scale template")
            elif entry.get("relative_path") != source.get("relative_path"):
                errors.append(f"{path}: template_expectations[{index}].relative_path must match the scale template")
        if template_ids != set(source_by_id):
            errors.append(f"{path}: template_expectations must cover every scale template exactly once")
        if not templates:
            errors.append(f"{path}: import-10k must use compact template expectations")
        if "items" in payload:
            errors.append(f"{path}: import-10k must not duplicate per-item resolution expectations")
        return
    item_ids = item_ids_from_expected_items(path, payload, items_by_id, errors)
    expected_ids = sorted(items_by_id)
    if sorted(item_ids) != expected_ids:
        errors.append(
            f"{path}: resolution items must cover exactly the source manifest items"
        )
    required_fields = {
        "captured_at", "captured_at_precision", "captured_at_timezone", "latitude",
        "longitude", "camera_make", "camera_model", "lens_model", "dimensions",
        "duration_seconds", "orientation", "mime_type", "title", "description",
        "keywords", "display_name",
    }
    if payload.get("corpus_id") == "negative":
        invalid_values = require_list(payload.get("invalid_value_expectations"), f"{path}: invalid_value_expectations", errors)
        required_reasons = {"epoch_timestamp", "impossible_date", "far_future_timestamp", "null_island", "out_of_range_gps", "incomplete_gps_pair", "sentinel_string", "empty_string", "impossible_dimensions"}
        reasons = {entry.get("reason") for entry in invalid_values if isinstance(entry, dict)}
        if reasons != required_reasons:
            errors.append(f"{path}: invalid_value_expectations must cover every invalid canonical-value category")
    if payload.get("corpus_id") == "extended-formats":
        conflicts = require_list(payload.get("conflict_expectations"), f"{path}: conflict_expectations", errors)
        required_conflicts = {"exif_over_filename_timestamp", "exif_over_xmp_timestamp", "exif_over_xmp_sidecar_gps", "embedded_over_takeout", "invalid_high_priority_falls_through", "all_candidates_invalid"}
        conflict_ids = {entry.get("id") for entry in conflicts if isinstance(entry, dict)}
        if conflict_ids != required_conflicts:
            errors.append(f"{path}: conflict_expectations must cover the required resolution conflicts")
    for index, raw_item in enumerate(
        require_list(payload.get("items"), f"{path}: items", errors)
    ):
        item = require_mapping(raw_item, f"{path}: items[{index}]", errors)
        for db_key in ("asset_id", "virtual_media_id"):
            if db_key in item:
                errors.append(
                    f"{path}: items[{index}].{db_key} must not pin opaque database identifiers; use source.item_id"
                )
        fields = require_mapping(
            item.get("canonical_fields"),
            f"{path}: items[{index}].canonical_fields",
            errors,
        )
        if not required_fields.issubset(fields):
            errors.append(
                f"{path}: items[{index}].canonical_fields must include every canonical metadata field"
            )
        decisions = require_mapping(
            item.get("resolution_expectations"),
            f"{path}: items[{index}].resolution_expectations", errors,
        )
        if not required_fields.issubset(decisions):
            errors.append(
                f"{path}: items[{index}].resolution_expectations must include every canonical metadata field"
            )
        for field, value in fields.items():
            decision = decisions.get(field)
            if not isinstance(decision, dict):
                continue
            if decision.get("value") != value:
                errors.append(f"{path}: items[{index}].resolution_expectations[{field!r}].value must match canonical_fields")
            selected_by = decision.get("selected_by")
            selected_source = decision.get("selected_source")
            rejected = decision.get("rejected_candidates")
            warnings = decision.get("warning_expectations")
            if not isinstance(selected_by, str) or not selected_by:
                errors.append(f"{path}: items[{index}].resolution_expectations[{field!r}].selected_by must be a non-empty string")
            if not isinstance(rejected, list) or not isinstance(warnings, list):
                errors.append(f"{path}: items[{index}].resolution_expectations[{field!r}] must include rejected_candidates and warning_expectations arrays")
            if value is None:
                if selected_by != "no_valid_candidates" or selected_source is not None:
                    errors.append(f"{path}: items[{index}].resolution_expectations[{field!r}] must record no_valid_candidates for null values")
            elif not isinstance(selected_source, dict):
                errors.append(f"{path}: items[{index}].resolution_expectations[{field!r}] must identify the selected source")
            elif selected_source.get("source_file") != item.get("source", {}).get("relative_path"):
                errors.append(f"{path}: items[{index}].resolution_expectations[{field!r}].selected_source.source_file must match the source item")
            else:
                validate_resolution_candidate_reference(
                    path,
                    f"items[{index}].resolution_expectations[{field!r}].selected_source",
                    selected_source,
                    errors,
                )
            if isinstance(rejected, list):
                for rejected_index, candidate in enumerate(rejected):
                    candidate_map = require_mapping(
                        candidate,
                        f"{path}: items[{index}].resolution_expectations[{field!r}].rejected_candidates[{rejected_index}]",
                        errors,
                    )
                    if candidate_map.get("source_file") != item.get("source", {}).get("relative_path"):
                        errors.append(f"{path}: rejected candidate source_file must match the source item")
                    validate_resolution_candidate_reference(
                        path,
                        f"items[{index}].resolution_expectations[{field!r}].rejected_candidates[{rejected_index}]",
                        candidate_map,
                        errors,
                    )


def validate_resolution_candidate_reference(
    path: Path, label: str, candidate: dict[str, Any], errors: list[str]
) -> None:
    raw_fixture = candidate.get("raw_fixture")
    raw_field = candidate.get("raw_field")
    if raw_fixture is None and raw_field is None:
        return
    if not isinstance(raw_fixture, str) or not isinstance(raw_field, str):
        errors.append(f"{path}: {label} must provide both raw_fixture and raw_field")
        return
    fixture_path = ROOT / raw_fixture
    try:
        fixture = load_json_object(fixture_path)
    except ExpectedOutputValidationError as exc:
        errors.append(f"{path}: {label}.raw_fixture is invalid: {exc}")
        return
    parsed = fixture.get("parsed_json")
    if not fixture_contains_raw_field(parsed, raw_field):
        errors.append(f"{path}: {label}.raw_field {raw_field!r} is stale or missing from {raw_fixture}")


def fixture_contains_raw_field(value: Any, field: str) -> bool:
    if isinstance(value, dict):
        if field in value:
            return True
        # exiftool -G1:4 names a repeated tag Group:CopyN:Tag; resolve reads it as Group:Tag.
        if ":" in field and any(without_copy_number(key) == field for key in value):
            return True
        if "." in field:
            head, tail = field.split(".", 1)
            nested = value.get(head)
            if nested is not None and fixture_contains_raw_field(nested, tail):
                return True
        return any(fixture_contains_raw_field(entry, field) for entry in value.values())
    if isinstance(value, list):
        return any(fixture_contains_raw_field(entry, field) for entry in value)
    return False


def without_copy_number(key: str) -> str:
    match = EXIFTOOL_COPY_KEY.match(key)
    return f"{match.group(1)}:{match.group(2)}" if match else key


def group_ids(group_manifest: dict[str, Any], key: str) -> set[str]:
    ids: set[str] = set()
    for group in group_manifest.get(key, []):
        if isinstance(group, dict) and isinstance(group.get("id"), str):
            ids.add(group["id"])
    return ids


def group_member_ids(group_manifest: dict[str, Any], key: str) -> set[str]:
    member_ids: set[str] = set()
    for group in group_manifest.get(key, []):
        if not isinstance(group, dict):
            continue
        for member_id in group.get("members", []):
            if isinstance(member_id, str):
                member_ids.add(member_id)
    return member_ids


def group_type_count(group_manifest: dict[str, Any], key: str, group_type: str) -> int:
    return sum(
        1
        for group in group_manifest.get(key, [])
        if isinstance(group, dict) and group.get("type") == group_type
    )


def validate_group_family(
    path: Path,
    payload: dict[str, Any],
    group_manifest: dict[str, Any],
    group_key: str,
    summary_key: str,
    item_count: int,
    errors: list[str],
) -> None:
    expected_ids = group_ids(group_manifest, group_key)
    actual_groups = require_list(payload.get("groups"), f"{path}: groups", errors)
    actual_ids: set[str] = set()
    seen_ids: set[str] = set()
    for index, raw_group in enumerate(actual_groups):
        group = require_mapping(raw_group, f"{path}: groups[{index}]", errors)
        group_id = group.get("id")
        if not isinstance(group_id, str):
            errors.append(f"{path}: groups[{index}].id must be a string")
            continue
        if group_id in seen_ids:
            errors.append(f"{path}: groups[{index}].id duplicates {group_id!r}")
        seen_ids.add(group_id)
        actual_ids.add(group_id)
    if actual_ids != expected_ids:
        errors.append(
            f"{path}: groups must match {group_key} IDs {sorted(expected_ids)!r}"
        )
    summary = require_mapping(payload.get("summary"), f"{path}: summary", errors)
    if summary.get(summary_key) != len(expected_ids):
        errors.append(f"{path}: summary.{summary_key} must be {len(expected_ids)}")
    if group_key == "duplicate_groups":
        exact_count = group_type_count(group_manifest, group_key, "exact_content")
        near_count = group_type_count(group_manifest, group_key, "near_perceptual")
        duplicate_members = group_member_ids(group_manifest, group_key)
        if (
            "exact_content_group_count" in summary
            and summary.get("exact_content_group_count") != exact_count
        ):
            errors.append(
                f"{path}: summary.exact_content_group_count must be {exact_count}"
            )
        if (
            "near_perceptual_group_count" in summary
            and summary.get("near_perceptual_group_count") != near_count
        ):
            errors.append(
                f"{path}: summary.near_perceptual_group_count must be {near_count}"
            )
        if "singleton_count" in summary and summary.get(
            "singleton_count"
        ) != item_count - len(duplicate_members):
            errors.append(
                f"{path}: summary.singleton_count must be {item_count - len(duplicate_members)}"
            )
        if "singleton_passthrough_count" in summary and summary.get(
            "singleton_passthrough_count"
        ) != item_count - len(duplicate_members):
            errors.append(
                f"{path}: summary.singleton_passthrough_count must be {item_count - len(duplicate_members)}"
            )
        if "fused_record_count" in summary and summary.get("fused_record_count") != len(
            expected_ids
        ):
            errors.append(
                f"{path}: summary.fused_record_count must be {len(expected_ids)}"
            )
    if "related_asset_group_count" in summary:
        related_count = len(group_ids(group_manifest, "related_asset_groups"))
        if summary.get("related_asset_group_count") != related_count:
            errors.append(
                f"{path}: summary.related_asset_group_count must be {related_count}"
            )
    if group_key == "similarity_groups":
        stacked_item_count = len(group_member_ids(group_manifest, group_key))
        if (
            "stacked_item_count" in summary
            and summary.get("stacked_item_count") != stacked_item_count
        ):
            errors.append(
                f"{path}: summary.stacked_item_count must be {stacked_item_count}"
            )
        if (
            "representative_singleton_count" in summary
            and summary.get("representative_singleton_count")
            != item_count - stacked_item_count
        ):
            errors.append(
                f"{path}: summary.representative_singleton_count must be {item_count - stacked_item_count}"
            )


def validate_fusion_names(
    path: Path,
    payload: dict[str, Any],
    group_manifest: dict[str, Any],
    errors: list[str],
) -> None:
    members_by_group_id: dict[str, set[str]] = {}
    for group in group_manifest.get("duplicate_groups", []):
        if not isinstance(group, dict) or not isinstance(group.get("id"), str):
            continue
        members = group.get("members", [])
        if isinstance(members, list):
            members_by_group_id[group["id"]] = {
                member for member in members if isinstance(member, str)
            }

    raw_groups = payload.get("groups")
    if not isinstance(raw_groups, list):
        return
    for index, raw_group in enumerate(raw_groups):
        if not isinstance(raw_group, dict):
            continue
        label = f"{path}: groups[{index}]"
        group_id = raw_group.get("id")

        file_name = raw_group.get("file_name")
        if (
            not isinstance(file_name, str)
            or not file_name.strip()
            or "/" in file_name
            or "\\" in file_name
        ):
            errors.append(
                f"{label}.file_name must be a non-empty string without '/'"
            )

        folder = raw_group.get("folder")
        if not isinstance(folder, str):
            errors.append(
                f"{label}.folder must be a string without a leading or trailing '/'"
            )
        elif folder.startswith("/") or folder.endswith("/"):
            errors.append(
                f"{label}.folder must not have a leading or trailing '/'"
            )
        elif "\\" in folder or "//" in folder or (
            folder and any(segment in {".", ".."} for segment in folder.split("/"))
        ):
            errors.append(
                f"{label}.folder must be a clean relative folder path"
            )

        group_members = (
            members_by_group_id.get(group_id)
            if isinstance(group_id, str)
            else None
        )
        for field in ("file_name_from", "folder_from"):
            value = raw_group.get(field)
            if value is None:
                continue
            if not isinstance(value, str):
                errors.append(
                    f"{label}.{field} must be null or a member ID of group {group_id!r}"
                )
            elif group_members is not None and value not in group_members:
                errors.append(
                    f"{label}.{field} {value!r} must be a member of group {group_id!r}"
                )


def validate_facets(
    path: Path,
    payload: dict[str, Any],
    manifest_items: list[dict[str, Any]],
    errors: list[str],
) -> None:
    facets = require_list(payload.get("facets"), f"{path}: facets", errors)
    summary = require_mapping(payload.get("summary"), f"{path}: summary", errors)
    if summary.get("facet_count") != len(facets):
        errors.append(f"{path}: summary.facet_count must equal number of facets")
    expected_counts = {
        "format": counter_from_items(manifest_items, "format"),
        "media_kind": counter_from_items(manifest_items, "kind"),
        "media_class": counter_from_items(manifest_items, "media_class"),
        "source_dataset": counter_from_items(
            [item.get("source", {}) for item in manifest_items], "dataset"
        ),
    }
    for index, raw_facet in enumerate(facets):
        facet = require_mapping(raw_facet, f"{path}: facets[{index}]", errors)
        facet_id = facet.get("id")
        if facet_id in expected_counts:
            validate_count_map(
                facet.get("counts"),
                expected_counts[facet_id],
                path,
                f"facets[{index}].counts",
                errors,
            )
        counts = facet.get("counts")
        if not isinstance(counts, dict):
            errors.append(f"{path}: facets[{index}].counts must be an object")
            continue
        for value_key, value in counts.items():
            if (
                not isinstance(value_key, str)
                or not is_json_integer(value)
                or value < 0
            ):
                errors.append(
                    f"{path}: facets[{index}].counts must map strings to non-negative integers"
                )
                break
        if facet_id in SINGLE_VALUED_FACETS and sum(
            value for value in counts.values() if is_json_integer(value)
        ) != len(manifest_items):
            errors.append(
                f"{path}: facets[{index}].counts must sum to {len(manifest_items)} for single-valued facets"
            )
    expected_relative_path_order = [
        item["id"]
        for item in sorted(
            manifest_items, key=lambda item: str(item.get("relative_path"))
        )
    ]
    views = require_list(payload.get("views"), f"{path}: views", errors)
    for index, raw_view in enumerate(views):
        view = require_mapping(raw_view, f"{path}: views[{index}]", errors)
        expected_item_ids = require_list(
            view.get("expected_item_ids"),
            f"{path}: views[{index}].expected_item_ids",
            errors,
        )
        for item_index, item_id in enumerate(expected_item_ids):
            if not isinstance(item_id, str):
                errors.append(
                    f"{path}: views[{index}].expected_item_ids[{item_index}] must be a string"
                )
        query = require_mapping(
            view.get("query"), f"{path}: views[{index}].query", errors
        )
        sort = require_mapping(
            query.get("sort"), f"{path}: views[{index}].query.sort", errors
        )
        filters = query.get("filters")
        if (
            sort.get("field") == "relative_path"
            and sort.get("direction") == "asc"
            and filters == []
            and expected_item_ids != expected_relative_path_order
        ):
            errors.append(
                f"{path}: views[{index}].expected_item_ids must match relative_path ascending order"
            )


def validate_browsing(
    path: Path,
    payload: dict[str, Any],
    items_by_id: dict[str, dict[str, Any]],
    errors: list[str],
) -> None:
    summary = require_mapping(payload.get("summary"), f"{path}: summary", errors)
    if summary.get("all_library_count") != len(items_by_id):
        errors.append(f"{path}: summary.all_library_count must be {len(items_by_id)}")
    if summary.get("default_grid_count") != len(items_by_id):
        errors.append(f"{path}: summary.default_grid_count must be {len(items_by_id)}")
    default_grid = require_mapping(
        payload.get("default_grid"), f"{path}: default_grid", errors
    )
    default_ids = require_list(
        default_grid.get("item_ids"), f"{path}: default_grid.item_ids", errors
    )
    default_id_list: list[str] = []
    default_id_set: set[str] = set()
    for index, item_id in enumerate(default_ids):
        if not isinstance(item_id, str):
            errors.append(f"{path}: default_grid.item_ids[{index}] must be a string")
            continue
        if item_id in default_id_set:
            errors.append(
                f"{path}: default_grid.item_ids[{index}] duplicates {item_id!r}"
            )
        default_id_set.add(item_id)
        default_id_list.append(item_id)
    if default_id_set != set(items_by_id):
        errors.append(f"{path}: default_grid.item_ids must cover every manifest item")
    if len(default_id_list) != len(items_by_id):
        errors.append(
            f"{path}: default_grid.item_ids must contain exactly {len(items_by_id)} item IDs"
        )
    default_grid_count = summary.get("default_grid_count")
    if (
        is_json_integer(default_grid_count)
        and len(default_id_list) != default_grid_count
    ):
        errors.append(
            f"{path}: default_grid.item_ids length must match summary.default_grid_count"
        )
    sort = require_mapping(
        default_grid.get("sort"), f"{path}: default_grid.sort", errors
    )
    if sort.get("field") == "relative_path" and sort.get("direction") == "asc":
        expected_order = [
            item_id
            for item_id, item in sorted(
                items_by_id.items(),
                key=lambda entry: str(entry[1].get("relative_path")),
            )
        ]
        if default_id_list != expected_order:
            errors.append(
                f"{path}: default_grid.item_ids must match relative_path ascending order"
            )
    hierarchy_nodes = require_list(
        payload.get("hierarchy_nodes"), f"{path}: hierarchy_nodes", errors
    )
    if not hierarchy_nodes:
        errors.append(f"{path}: hierarchy_nodes must not be empty")


def thumbnail_scaled_dimensions(
    width: int, height: int, max_dimension: int
) -> tuple[int, int]:
    longest = max(width, height)
    if longest <= max_dimension:
        return width, height
    scale = max_dimension / longest
    return max(1, round(width * scale)), max(1, round(height * scale))


def thumbnail_capability_state(manifest_item: dict[str, Any]) -> str | None:
    expected = manifest_item.get("expected")
    capabilities = expected.get("capabilities") if isinstance(expected, dict) else None
    thumbnail = (
        capabilities.get("thumbnail_generation")
        if isinstance(capabilities, dict)
        else None
    )
    if isinstance(thumbnail, dict) and isinstance(thumbnail.get("state"), str):
        return thumbnail["state"]
    return None


def validate_thumbnail_artifacts(
    path: Path,
    label: str,
    item: dict[str, Any],
    item_id: str,
    decode_path: str,
    width: int,
    height: int,
    seen_artifact_ids: set[str],
    errors: list[str],
) -> None:
    artifacts = require_list(item.get("artifacts"), f"{path}: {label}.artifacts", errors)
    if len(artifacts) != len(THUMBNAIL_TIERS):
        errors.append(
            f"{path}: {label}.artifacts must contain small, medium, and large tiers"
        )
        return
    shard = item_id[:2]
    expected_template = f"thumbnails/{shard}/{item_id}_{{size}}.jpg"
    if item.get("thumbnail_path_template") != expected_template:
        errors.append(
            f"{path}: {label}.thumbnail_path_template must be {expected_template!r}"
        )
    for index, (tier_name, max_dimension, quality) in enumerate(THUMBNAIL_TIERS):
        artifact = require_mapping(
            artifacts[index], f"{path}: {label}.artifacts[{index}]", errors
        )
        artifact_id = artifact.get("id")
        if not isinstance(artifact_id, str) or not artifact_id:
            errors.append(f"{path}: {label}.artifacts[{index}].id must be a non-empty string")
            continue
        if artifact_id in seen_artifact_ids:
            errors.append(
                f"{path}: {label}.artifacts[{index}].id duplicates {artifact_id!r}"
            )
        seen_artifact_ids.add(artifact_id)
        expected_width, expected_height = thumbnail_scaled_dimensions(
            width, height, max_dimension
        )
        expected_path = f"thumbnails/{shard}/{item_id}_{tier_name}.jpg"
        if artifact.get("size_tier") != tier_name:
            errors.append(
                f"{path}: {label}.artifacts[{index}].size_tier must be {tier_name!r}"
            )
        if artifact.get("format") != "jpeg":
            errors.append(f"{path}: {label}.artifacts[{index}].format must be 'jpeg'")
        if artifact.get("quality") != quality:
            errors.append(
                f"{path}: {label}.artifacts[{index}].quality must be {quality}"
            )
        if artifact.get("max_dimension") != max_dimension:
            errors.append(
                f"{path}: {label}.artifacts[{index}].max_dimension must be {max_dimension}"
            )
        if artifact.get("width") != expected_width or artifact.get("height") != expected_height:
            errors.append(
                f"{path}: {label}.artifacts[{index}] dimensions must be {expected_width}x{expected_height}"
            )
        if artifact.get("path") != expected_path:
            errors.append(
                f"{path}: {label}.artifacts[{index}].path must be the canonical cache path {expected_path!r}"
            )
        if artifact.get("artifact_class") != "derived_thumbnail":
            errors.append(
                f"{path}: {label}.artifacts[{index}].artifact_class must be 'derived_thumbnail'"
            )
        if artifact.get("decode_path") != decode_path:
            errors.append(
                f"{path}: {label}.artifacts[{index}].decode_path must match the item decode path"
            )
        if artifact.get("encode_path") != "libvips-jpeg":
            errors.append(
                f"{path}: {label}.artifacts[{index}].encode_path must be 'libvips-jpeg'"
            )
        lineage = require_mapping(
            artifact.get("source_lineage"),
            f"{path}: {label}.artifacts[{index}].source_lineage",
            errors,
        )
        source = item.get("source")
        if isinstance(source, dict) and lineage and lineage != source:
            errors.append(
                f"{path}: {label}.artifacts[{index}].source_lineage must match the source item"
            )


def validate_thumbnails(
    path: Path,
    payload: dict[str, Any],
    corpus_manifest: dict[str, Any],
    items_by_id: dict[str, dict[str, Any]],
    errors: list[str],
) -> None:
    summary = require_mapping(payload.get("summary"), f"{path}: summary", errors)
    excluded = require_mapping(
        payload.get("excluded_profiles"), f"{path}: excluded_profiles", errors
    )
    if not isinstance(excluded.get("faces"), str) or not excluded["faces"].strip():
        errors.append(
            f"{path}: excluded_profiles.faces must state the biometric-thumbnail boundary"
        )
    if summary.get("separate_artifacts_per_source_file") is not True:
        errors.append(
            f"{path}: summary.separate_artifacts_per_source_file must be true"
        )
    if summary.get("cache_miss_uses_same_generator") is not True:
        errors.append(f"{path}: summary.cache_miss_uses_same_generator must be true")

    if payload.get("corpus_id") == "import-10k":
        templates = require_list(
            payload.get("template_expectations"),
            f"{path}: template_expectations",
            errors,
        )
        source_templates = require_list(
            corpus_manifest.get("scale_template_expectations"),
            f"{path}: source scale_template_expectations",
            errors,
        )
        source_by_id = {
            entry.get("item_id"): entry
            for entry in source_templates
            if isinstance(entry, dict) and isinstance(entry.get("item_id"), str)
        }
        template_ids = set()
        for index, template in enumerate(templates):
            entry = require_mapping(
                template, f"{path}: template_expectations[{index}]", errors
            )
            item_id = entry.get("item_id")
            template_ids.add(item_id)
            source = source_by_id.get(item_id)
            if source is None:
                errors.append(
                    f"{path}: template_expectations[{index}].item_id must reference a scale template"
                )
            elif entry.get("relative_path") != source.get("relative_path"):
                errors.append(
                    f"{path}: template_expectations[{index}].relative_path must match the scale template"
                )
        if template_ids != set(source_by_id):
            errors.append(
                f"{path}: template_expectations must cover every scale template exactly once"
            )
        if "items" in payload:
            errors.append(
                f"{path}: import-10k must not duplicate per-item thumbnail expectations"
            )
        if summary.get("item_count") != len(items_by_id):
            errors.append(f"{path}: summary.item_count must be {len(items_by_id)}")
        if not summary.get("high_count_summary_bounded"):
            errors.append(f"{path}: import-10k must keep a bounded high-count summary")
        if not is_json_integer(summary.get("shard_prefix_count")) or summary.get(
            "shard_prefix_count", 0
        ) < 2:
            errors.append(
                f"{path}: import-10k summary.shard_prefix_count must prove cache sharding"
            )
        artifact_count = summary.get("artifact_count")
        generated_count = summary.get("generated_count")
        if (
            is_json_integer(artifact_count)
            and is_json_integer(generated_count)
            and artifact_count != generated_count * 3
        ):
            errors.append(
                f"{path}: import-10k artifact_count must be three tiers per generated item"
            )
        return

    if payload.get("corpus_id") == "retrieval":
        isolation = require_list(
            payload.get("isolation_expectations"),
            f"{path}: isolation_expectations",
            errors,
        )
        if not isolation:
            errors.append(
                f"{path}: retrieval must state duplicate-group isolation expectations"
            )
        for index, expectation in enumerate(isolation):
            entry = require_mapping(
                expectation, f"{path}: isolation_expectations[{index}]", errors
            )
            if entry.get("library_items_per_source_file") is not True:
                errors.append(
                    f"{path}: isolation expectations must keep one thumbnail set per source file"
                )
            if entry.get("distinct_thumbnail_artifacts") is not True:
                errors.append(
                    f"{path}: isolation expectations must keep distinct thumbnail artifacts for related files"
                )
            prefixes = require_list(
                entry.get("artifact_id_prefixes"),
                f"{path}: isolation_expectations[{index}].artifact_id_prefixes",
                errors,
            )
            if len(prefixes) != len(set(prefixes)):
                errors.append(
                    f"{path}: isolation_expectations[{index}].artifact_id_prefixes must be unique"
                )
        if summary.get("item_count") != len(items_by_id):
            errors.append(f"{path}: summary.item_count must be {len(items_by_id)}")
        return

    item_ids = item_ids_from_expected_items(path, payload, items_by_id, errors)
    if sorted(item_ids) != sorted(items_by_id):
        errors.append(
            f"{path}: thumbnail items must cover exactly the source manifest items"
        )
    seen_artifact_ids: set[str] = set()
    generated = 0
    failed = 0
    not_applicable = 0
    decode_paths: Counter[str] = Counter()
    orientation_cases = {"landscape": [], "portrait": [], "square": [], "rotated": []}
    failure_reasons: dict[str, list[str]] = {}
    for index, raw_item in enumerate(
        require_list(payload.get("items"), f"{path}: items", errors)
    ):
        item = require_mapping(raw_item, f"{path}: items[{index}]", errors)
        source = item.get("source")
        if not isinstance(source, dict) or not isinstance(source.get("item_id"), str):
            continue
        item_id = source["item_id"]
        manifest_item = items_by_id.get(item_id)
        status = item.get("thumbnail_status")
        if status == "generated":
            generated += 1
        elif status == "failed":
            failed += 1
        elif status == "not_applicable":
            not_applicable += 1
        else:
            errors.append(
                f"{path}: items[{index}].thumbnail_status must be generated, failed, or not_applicable"
            )
            continue
        decode_path = item.get("decode_path")
        if isinstance(decode_path, str):
            decode_paths[decode_path] += 1
        if status == "generated":
            if decode_path not in THUMBNAIL_SUCCESS_DECODE_PATHS:
                errors.append(
                    f"{path}: items[{index}].decode_path must be a successful thumbnail decode path"
                )
            if item.get("encode_path") != "libvips-jpeg":
                errors.append(
                    f"{path}: items[{index}].encode_path must be 'libvips-jpeg'"
                )
            if item.get("artifact_class") != "derived_thumbnail":
                errors.append(
                    f"{path}: items[{index}].artifact_class must be 'derived_thumbnail'"
                )
            dims = require_mapping(
                item.get("corrected_dimensions"),
                f"{path}: items[{index}].corrected_dimensions",
                errors,
            )
            width = dims.get("width")
            height = dims.get("height")
            if not is_json_integer(width) or not is_json_integer(height) or width <= 0 or height <= 0:
                errors.append(
                    f"{path}: items[{index}].corrected_dimensions are missing or invalid"
                )
                continue
            aspect = item.get("corrected_aspect_ratio")
            if (
                not isinstance(aspect, (int, float))
                or isinstance(aspect, bool)
                or aspect <= 0
            ):
                errors.append(
                    f"{path}: items[{index}].corrected_aspect_ratio is missing or impossible"
                )
            elif round(width / height, 6) != aspect:
                errors.append(
                    f"{path}: items[{index}].corrected_aspect_ratio must match corrected dimensions"
                )
            case = item.get("orientation_case")
            if case in orientation_cases:
                orientation_cases[case].append(item_id)
            validate_thumbnail_artifacts(
                path,
                f"items[{index}]",
                item,
                item_id,
                decode_path if isinstance(decode_path, str) else "",
                width,
                height,
                seen_artifact_ids,
                errors,
            )
            if payload.get("corpus_id") == "standard" and manifest_item is not None:
                expected = manifest_item.get("expected")
                if not isinstance(expected, dict):
                    errors.append(
                        f"{path}: standard corpus item {item_id} must record thumbnail expectations"
                    )
                else:
                    if expected.get("corrected_aspect_ratio") != aspect:
                        errors.append(
                            f"{path}: standard corpus item {item_id} corrected_aspect_ratio must match the expected output"
                        )
                    if expected.get("thumbnail_decode_path") != decode_path:
                        errors.append(
                            f"{path}: standard corpus item {item_id} thumbnail_decode_path must match the expected output"
                        )
                    thumb_dims = expected.get("thumbnail_dimensions")
                    if not isinstance(thumb_dims, dict) or thumb_dims.get("corrected") != dims:
                        errors.append(
                            f"{path}: standard corpus item {item_id} must record corrected thumbnail dimensions"
                        )
        else:
            artifacts = item.get("artifacts")
            if artifacts not in ([], None):
                errors.append(
                    f"{path}: items[{index}] must not attach positive thumbnail artifacts to failing or non-applicable media"
                )
            if (
                item.get("corrected_aspect_ratio") not in (None, 0)
                and status == "failed"
            ):
                errors.append(
                    f"{path}: items[{index}] must not record a positive aspect ratio for failing media"
                )
            if status == "failed":
                reason = item.get("failure_reason")
                if not isinstance(reason, str) or not reason:
                    errors.append(
                        f"{path}: items[{index}].failure_reason is required for failed thumbnails"
                    )
                else:
                    failure_reasons.setdefault(reason, []).append(item_id)
                if decode_path not in {"failed", None}:
                    errors.append(
                        f"{path}: items[{index}].decode_path must be 'failed' for failed thumbnails"
                    )
            if (
                manifest_item is not None
                and thumbnail_capability_state(manifest_item) == "blocked"
                and status == "generated"
            ):
                errors.append(
                    f"{path}: items[{index}] must not generate thumbnails for render-blocked media"
                )

    if summary.get("item_count") != len(items_by_id):
        errors.append(f"{path}: summary.item_count must be {len(items_by_id)}")
    if summary.get("generated_count") != generated:
        errors.append(f"{path}: summary.generated_count must be {generated}")
    if summary.get("failed_count") != failed:
        errors.append(f"{path}: summary.failed_count must be {failed}")
    if summary.get("not_applicable_count") != not_applicable:
        errors.append(f"{path}: summary.not_applicable_count must be {not_applicable}")
    if summary.get("artifact_count") != generated * 3:
        errors.append(f"{path}: summary.artifact_count must be three tiers per generated item")
    if summary.get("decode_path_distribution") != dict(sorted(decode_paths.items())):
        errors.append(
            f"{path}: summary.decode_path_distribution must match item decode paths"
        )

    if payload.get("corpus_id") == "standard":
        for case in ("landscape", "portrait", "square"):
            if not orientation_cases[case]:
                errors.append(
                    f"{path}: standard thumbnail expectations must include a {case} orientation case"
                )
    if payload.get("corpus_id") == "extended-formats":
        required_paths = {
            "libvips-still",
            "ffmpeg-heif",
            "raw-preview",
            "image-prep",
            "ffmpeg-keyframe",
            "failed",
        }
        missing_paths = required_paths - set(decode_paths)
        if missing_paths:
            errors.append(
                f"{path}: extended-formats must cover decode paths {sorted(required_paths)!r}; missing {sorted(missing_paths)!r}"
            )
        fallbacks = summary.get("fallback_expectations")
        fallback_ids = {
            entry.get("id")
            for entry in fallbacks
            if isinstance(fallbacks, list) and isinstance(entry, dict)
        }
        if "raw_preview_missing_uses_full_decode" not in fallback_ids:
            errors.append(
                f"{path}: extended-formats must declare the RAW full-decode fallback"
            )
        if not orientation_cases["rotated"] and not summary.get("rotated_item_ids"):
            errors.append(
                f"{path}: extended-formats must include a rotated orientation case"
            )
    if payload.get("corpus_id") == "video":
        if decode_paths.get("ffmpeg-keyframe", 0) < 1:
            errors.append(f"{path}: video expectations must include ffmpeg-keyframe items")
        fallbacks = summary.get("fallback_expectations")
        fallback_ids = {
            entry.get("id")
            for entry in fallbacks
            if isinstance(fallbacks, list) and isinstance(entry, dict)
        }
        if "short_video_uses_first_frame" not in fallback_ids:
            errors.append(f"{path}: video must declare the short-video first-frame fallback")
        if "ucf101_applyeyemakeup_truncated_avi" not in {
            item_id
            for item_id, item in zip(item_ids, payload.get("items") or [])
            if isinstance(item, dict) and item.get("thumbnail_status") == "failed"
        } and "ucf101_applyeyemakeup_truncated_avi" not in (
            summary.get("failed_keyframe_item_ids") or []
        ):
            errors.append(
                f"{path}: truncated video must remain a failed thumbnail decode"
            )
    if payload.get("corpus_id") == "negative":
        coverage = require_mapping(
            summary.get("failure_coverage"), f"{path}: summary.failure_coverage", errors
        )
        for reason in THUMBNAIL_REQUIRED_NEGATIVE_FAILURES:
            ids = coverage.get(reason)
            if not isinstance(ids, list) or not ids:
                errors.append(
                    f"{path}: negative failure_coverage must include {reason!r}"
                )
            else:
                for item_id in ids:
                    if item_id not in items_by_id:
                        errors.append(
                            f"{path}: failure_coverage[{reason!r}] references unknown item {item_id!r}"
                        )
        generated_reasons = {
            item.get("failure_reason")
            for item in payload.get("items") or []
            if isinstance(item, dict) and item.get("thumbnail_status") == "generated"
        }
        if generated_reasons - {"suspiciously_small", None}:
            errors.append(
                f"{path}: negative corpus may generate thumbnails only for suspiciously-small decodes"
            )


def validate_expected_payload(
    path: Path,
    payload: dict[str, Any],
    corpus_manifests: dict[str, dict[str, Any]],
    group_manifests: dict[str, dict[str, Any]],
    fixture_root: Path,
) -> list[str]:
    errors: list[str] = []
    if payload.get("$schema") != EXPECTED_INSTANCE_REF:
        errors.append(f"{path}: $schema must be {EXPECTED_INSTANCE_REF!r}")
    if payload.get("schema_version") != 1 or not is_json_integer(
        payload.get("schema_version")
    ):
        errors.append(f"{path}: schema_version must be 1")
    corpus_id = payload.get("corpus_id")
    family = payload.get("family")
    if not isinstance(corpus_id, str):
        errors.append(f"{path}: corpus_id must be a string")
        return errors
    if corpus_id not in EXPECTED_PROFILE_ENUM:
        errors.append(
            f"{path}: corpus_id must be one of {sorted(EXPECTED_PROFILE_ENUM)!r}"
        )
        return errors
    if not isinstance(family, str):
        errors.append(f"{path}: family must be a string")
        return errors
    if family not in EXPECTED_FAMILIES:
        errors.append(f"{path}: family must be one of {sorted(EXPECTED_FAMILIES)!r}")
        return errors
    if path.parent.name != family:
        errors.append(
            f"{path}: family {family!r} must match parent directory {path.parent.name!r}"
        )
    if path.name != f"{corpus_id}.expected.json":
        errors.append(
            f"{path}: expected output filename must be {corpus_id}.expected.json"
        )
    corpus_manifest = corpus_manifests.get(corpus_id)
    if corpus_manifest is None:
        errors.append(
            f"{path}: corpus_id references unknown corpus manifest {corpus_id!r}"
        )
        return errors
    expected_manifest_ref = f"testdata/manifests/{corpus_id}.manifest.json"
    if payload.get("source_manifest") != expected_manifest_ref:
        errors.append(f"{path}: source_manifest must be {expected_manifest_ref!r}")
    group_manifest = group_manifests.get(corpus_id)
    if family in GROUP_FAMILIES:
        expected_group_ref = f"testdata/manifests/{corpus_id}.groups.json"
        if payload.get("source_group_manifest") != expected_group_ref:
            errors.append(
                f"{path}: source_group_manifest must be {expected_group_ref!r}"
            )
        if group_manifest is None:
            errors.append(f"{path}: missing group manifest for {corpus_id!r}")
            return errors
    manifest_items = [
        item for item in corpus_manifest.get("items", []) if isinstance(item, dict)
    ]
    items_by_id = manifest_items_by_id(corpus_manifest)
    if family == "discovery":
        validate_discovery(path, payload, manifest_items, items_by_id, errors)
    elif family == "metadata":
        validate_metadata(
            path, payload, corpus_manifest, items_by_id, fixture_root, errors
        )
    elif family == "resolution":
        validate_resolution(path, payload, corpus_manifest, items_by_id, errors)
    elif family == "thumbnails":
        validate_thumbnails(path, payload, corpus_manifest, items_by_id, errors)
    elif family == "duplicates" and group_manifest is not None:
        validate_group_family(
            path,
            payload,
            group_manifest,
            "duplicate_groups",
            "duplicate_group_count",
            len(items_by_id),
            errors,
        )
    elif family == "fusion" and group_manifest is not None:
        validate_group_family(
            path,
            payload,
            group_manifest,
            "duplicate_groups",
            "fusion_group_count",
            len(items_by_id),
            errors,
        )
        validate_fusion_names(path, payload, group_manifest, errors)
    elif family == "similarity" and group_manifest is not None:
        validate_group_family(
            path,
            payload,
            group_manifest,
            "similarity_groups",
            "similarity_group_count",
            len(items_by_id),
            errors,
        )
    elif family == "facets":
        validate_facets(path, payload, manifest_items, errors)
    elif family == "browsing":
        validate_browsing(path, payload, items_by_id, errors)
    return errors


def validate_expected_outputs(
    expected_root: Path, manifest_root: Path, fixture_root: Path
) -> list[str]:
    errors: list[str] = []
    corpus_manifests = load_corpus_manifests(manifest_root)
    group_manifests = load_group_manifests(manifest_root)
    expected_paths = sorted(expected_root.glob("*/*.expected.json"))
    if not expected_paths:
        errors.append(f"No expected output manifests found in {expected_root}")
        return errors
    seen_families: set[str] = set()
    for path in expected_paths:
        payload = load_json_object(path)
        family = payload.get("family")
        if isinstance(family, str):
            seen_families.add(family)
        errors.extend(
            validate_expected_payload(
                path, payload, corpus_manifests, group_manifests, fixture_root
            )
        )
    missing_families = EXPECTED_FAMILIES - seen_families
    if missing_families:
        errors.append(
            f"Expected output manifests missing families: {sorted(missing_families)!r}"
        )
    return errors


def main() -> int:
    args = parse_args()
    try:
        schema = load_json_object(args.schema)
        errors = validate_schema(schema)
        errors.extend(
            validate_expected_outputs(
                args.expected_root, args.manifest_root, args.fixture_root
            )
        )
    except ExpectedOutputValidationError as exc:
        print(f"Expected output manifest validation failed: {exc}", file=sys.stderr)
        return 1
    if errors:
        print("Expected output manifest validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1
    print("Expected output manifest validation passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
