#!/usr/bin/env python3
"""Validate the group manifest JSON Schema artifact."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))
import schema_validation

ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SCHEMA = ROOT / "testdata" / "manifests" / "group-manifest.schema.json"
DEFAULT_MANIFEST_ROOT = ROOT / "testdata" / "manifests"
EXPECTED_DRAFT = "https://json-schema.org/draft/2020-12/schema"
EXPECTED_INSTANCE_REF = "group-manifest.schema.json"
EXPECTED_PROFILE_ENUM = {
    "smoke",
    "standard",
    "extended-formats",
    "realworld",
    "retrieval",
    "faces",
    "video",
    "import-10k",
    "scale",
    "negative",
}
EXPECTED_DUPLICATE_TYPES = {"exact_content", "near_perceptual"}
EXPECTED_SIMILARITY_TYPES = {"same_scene", "same_subject", "burst_like"}
EXPECTED_RELATED_TYPES = {
    "apple_adjustment",
    "burst",
    "edited_original",
    "live_photo",
    "raw_jpeg_pair",
    "sidecar_conflict",
    "sidecar_pair",
    "spatial_pair",
    "video_proxy_thumbnail",
}


class SchemaValidationError(Exception):
    pass


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Validate the group manifest JSON Schema artifact."
    )
    parser.add_argument(
        "--schema",
        type=Path,
        default=DEFAULT_SCHEMA,
        help="Schema JSON file to validate.",
    )
    parser.add_argument(
        "--manifest-root",
        type=Path,
        default=DEFAULT_MANIFEST_ROOT,
        help="Directory containing *.groups.json files that should reference the schema.",
    )
    parser.add_argument(
        "--manifest",
        type=Path,
        action="append",
        default=[],
        help="Specific group manifest JSON file to validate. May be repeated. Defaults to all group manifests in --manifest-root.",
    )
    return parser.parse_args()


def reject_json_constant(value: str) -> None:
    raise SchemaValidationError(f"Invalid JSON numeric constant: {value}")


def is_json_integer(value: Any) -> bool:
    return type(value) is int


def load_json_object(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload = json.load(handle, parse_constant=reject_json_constant)
    except OSError as exc:
        raise SchemaValidationError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise SchemaValidationError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise SchemaValidationError(f"{path} must contain a JSON object")
    return payload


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


def require_list(value: Any, label: str, errors: list[str]) -> list[Any]:
    if not isinstance(value, list):
        errors.append(f"{label} must be a list")
        return []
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


def validate_group_def(
    group_def: dict[str, Any],
    label: str,
    required_fields: tuple[str, ...],
    errors: list[str],
) -> dict[str, Any]:
    required = require_list(group_def.get("required"), f"{label}.required", errors)
    for field in required_fields:
        if field not in required:
            errors.append(f"{label}.required must include {field!r}")
    if group_def.get("unevaluatedProperties") is not False:
        errors.append(f"{label}.unevaluatedProperties must be false")
    return require_mapping(group_def.get("properties"), f"{label}.properties", errors)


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

    required = require_list(payload.get("required"), "required", errors)
    for key in (
        "$schema",
        "schema_version",
        "corpus_id",
        "duplicate_groups",
        "similarity_groups",
        "related_asset_groups",
    ):
        if key not in required:
            errors.append(f"root required must include {key!r}")

    properties = require_mapping(payload.get("properties"), "properties", errors)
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
        "itemId",
        "groupId",
        "memberIds",
        "duplicateType",
        "similarityType",
        "relatedAssetType",
        "safeRelativePath",
        "duplicateGroup",
        "similarityGroup",
        "relatedAssetGroup",
    ):
        if name not in defs:
            errors.append(f"$defs must include {name!r}")

    expect_enum(defs, "corpusProfile", EXPECTED_PROFILE_ENUM, errors)
    expect_enum(defs, "duplicateType", EXPECTED_DUPLICATE_TYPES, errors)
    expect_enum(defs, "similarityType", EXPECTED_SIMILARITY_TYPES, errors)
    expect_enum(defs, "relatedAssetType", EXPECTED_RELATED_TYPES, errors)

    member_ids = require_mapping(defs.get("memberIds"), "$defs.memberIds", errors)
    min_items = member_ids.get("minItems")
    if not is_json_integer(min_items) or min_items != 2:
        errors.append("$defs.memberIds.minItems must be 2")
    if member_ids.get("uniqueItems") is not True:
        errors.append("$defs.memberIds.uniqueItems must be true")

    duplicate_group = require_mapping(
        defs.get("duplicateGroup"), "$defs.duplicateGroup", errors
    )
    validate_group_def(
        duplicate_group,
        "$defs.duplicateGroup",
        ("id", "type", "members", "expected_canonical", "reason"),
        errors,
    )

    similarity_group = require_mapping(
        defs.get("similarityGroup"), "$defs.similarityGroup", errors
    )
    similarity_properties = validate_group_def(
        similarity_group,
        "$defs.similarityGroup",
        ("id", "type", "members", "not_duplicates"),
        errors,
    )
    not_duplicates = require_mapping(
        similarity_properties.get("not_duplicates"),
        "$defs.similarityGroup.properties.not_duplicates",
        errors,
    )
    if not_duplicates.get("const") is not True:
        errors.append(
            "$defs.similarityGroup.properties.not_duplicates.const must be true"
        )

    related_group = require_mapping(
        defs.get("relatedAssetGroup"), "$defs.relatedAssetGroup", errors
    )
    validate_group_def(
        related_group,
        "$defs.relatedAssetGroup",
        ("id", "type", "members", "representative"),
        errors,
    )
    related_constraints = require_list(
        related_group.get("allOf"), "$defs.relatedAssetGroup.allOf", errors
    )
    constrained_types: set[str] = set()
    for index, constraint in enumerate(related_constraints):
        constraint_mapping = require_mapping(
            constraint, f"$defs.relatedAssetGroup.allOf[{index}]", errors
        )
        if_mapping = require_mapping(
            constraint_mapping.get("if"),
            f"$defs.relatedAssetGroup.allOf[{index}].if",
            errors,
        )
        if_properties = require_mapping(
            if_mapping.get("properties"),
            f"$defs.relatedAssetGroup.allOf[{index}].if.properties",
            errors,
        )
        type_mapping = require_mapping(
            if_properties.get("type"),
            f"$defs.relatedAssetGroup.allOf[{index}].if.properties.type",
            errors,
        )
        type_const = type_mapping.get("const")
        if isinstance(type_const, str):
            constrained_types.add(type_const)
    expected_related_constraints = EXPECTED_RELATED_TYPES
    if constrained_types != expected_related_constraints:
        errors.append(
            "$defs.relatedAssetGroup.allOf must constrain "
            f"{sorted(expected_related_constraints)!r}, got {sorted(constrained_types)!r}"
        )

    return errors


def validate_manifest_references(manifest_root: Path) -> list[str]:
    errors: list[str] = []
    manifest_paths = sorted(manifest_root.glob("*.groups.json"))
    if not manifest_paths:
        errors.append(f"No group manifests found in {manifest_root}")
        return errors
    for path in manifest_paths:
        payload = load_json_object(path)
        if payload.get("$schema") != EXPECTED_INSTANCE_REF:
            errors.append(f"{path}: $schema must be {EXPECTED_INSTANCE_REF!r}")
        schema_version = payload.get("schema_version")
        if not is_json_integer(schema_version) or schema_version != 1:
            errors.append(f"{path}: schema_version must be 1")
    return errors


def collect_manifest_paths(
    manifest_root: Path, explicit_manifests: list[Path] | None = None
) -> list[Path]:
    if explicit_manifests:
        return sorted(path.resolve() for path in explicit_manifests)
    return sorted(manifest_root.glob("*.groups.json"))


def group_profile_from_path(path: Path) -> str | None:
    suffix = ".groups.json"
    if not path.name.endswith(suffix):
        return None
    return path.name[: -len(suffix)]


def load_corpus_items(manifest_root: Path, corpus_id: str) -> dict[str, dict[str, Any]]:
    corpus_path = manifest_root / f"{corpus_id}.manifest.json"
    if not corpus_path.is_file():
        return {}
    corpus = load_json_object(corpus_path)
    items = corpus.get("items", [])
    if not isinstance(items, list):
        return {}
    by_id: dict[str, dict[str, Any]] = {}
    for item in items:
        if isinstance(item, dict) and isinstance(item.get("id"), str):
            by_id[item["id"]] = item
    return by_id


def expected_backlink_field(group_type: str) -> str | None:
    if group_type in EXPECTED_DUPLICATE_TYPES:
        return "duplicate_group"
    if group_type in EXPECTED_SIMILARITY_TYPES:
        return "similarity_group"
    if group_type == "burst":
        return "burst_group"
    if group_type == "raw_jpeg_pair":
        return "raw_jpeg_group"
    if group_type == "live_photo":
        return "live_photo_group"
    if group_type in {
        "apple_adjustment",
        "edited_original",
        "sidecar_conflict",
        "sidecar_pair",
        "spatial_pair",
        "video_proxy_thumbnail",
    }:
        return "related_asset_group"
    return None


def item_kind(item: dict[str, Any] | None) -> str | None:
    value = item.get("kind") if isinstance(item, dict) else None
    return value if isinstance(value, str) else None


def item_format(item: dict[str, Any] | None) -> str | None:
    value = item.get("format") if isinstance(item, dict) else None
    return value if isinstance(value, str) else None


def validate_related_group_semantics(
    label: str,
    group: dict[str, Any],
    member_ids: list[str],
    corpus_items: dict[str, dict[str, Any]],
    errors: list[str],
) -> None:
    group_type = group.get("type")
    if group_type not in EXPECTED_RELATED_TYPES:
        return
    members = [corpus_items.get(member_id) for member_id in member_ids]
    if any(member is None for member in members):
        return
    sidecar_members = [member for member in members if item_kind(member) == "sidecar"]
    primary_members = [
        member
        for member in members
        if item_kind(member) in {"image", "animated_image", "video"}
    ]
    representative_id = group.get("representative")
    representative = (
        corpus_items.get(representative_id)
        if isinstance(representative_id, str)
        else None
    )

    if group_type == "sidecar_pair":
        if len(sidecar_members) != 1 or len(primary_members) != 1:
            errors.append(
                f"{label} sidecar_pair must contain exactly one primary media item and one sidecar item"
            )
        if item_kind(representative) == "sidecar":
            errors.append(
                f"{label}.representative for sidecar_pair must be the primary media item, not the sidecar"
            )
    elif group_type == "sidecar_conflict":
        if len(sidecar_members) != 2 or len(primary_members) != 1:
            errors.append(
                f"{label} sidecar_conflict must contain exactly one primary media item and two sidecar items"
            )
        if item_kind(representative) == "sidecar":
            errors.append(
                f"{label}.representative for sidecar_conflict must be the primary media item, not a sidecar"
            )
    elif group_type == "apple_adjustment":
        aae_sidecars = [
            member for member in sidecar_members if item_format(member) == "aae"
        ]
        if len(aae_sidecars) != 1 or len(primary_members) != 1:
            errors.append(
                f"{label} apple_adjustment must contain exactly one primary media item and one .aae sidecar"
            )
        if item_kind(representative) == "sidecar":
            errors.append(
                f"{label}.representative for apple_adjustment must be the primary media item, not the .aae sidecar"
            )
    elif group_type == "video_proxy_thumbnail":
        thm_sidecars = [
            member for member in sidecar_members if item_format(member) == "thm"
        ]
        video_members = [member for member in members if item_kind(member) == "video"]
        if len(thm_sidecars) != 1 or len(video_members) != 1:
            errors.append(
                f"{label} video_proxy_thumbnail must contain exactly one video item and one .thm sidecar"
            )
        if item_kind(representative) != "video":
            errors.append(
                f"{label}.representative for video_proxy_thumbnail must be the video item"
            )
    elif group_type == "live_photo":
        image_members = [
            member
            for member in members
            if item_kind(member) in {"image", "animated_image"}
        ]
        video_members = [member for member in members if item_kind(member) == "video"]
        if sidecar_members or len(image_members) != 1 or len(video_members) != 1:
            errors.append(
                f"{label} live_photo must contain exactly one still image item and one video item, with no sidecars"
            )
    elif group_type == "raw_jpeg_pair":
        raw_formats = {
            "3fr",
            "ari",
            "arq",
            "arw",
            "cr2",
            "cr3",
            "crm",
            "crw",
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
            "srf",
            "srw",
            "sti",
            "x3f",
        }
        processed_formats = {"heic", "hif", "jfif", "jpeg", "jpg", "png", "tif", "tiff"}
        raw_members = [
            member for member in primary_members if item_format(member) in raw_formats
        ]
        processed_members = [
            member
            for member in primary_members
            if item_format(member) in processed_formats
        ]
        if sidecar_members or len(raw_members) != 1 or len(processed_members) != 1:
            errors.append(
                f"{label} raw_jpeg_pair must contain one RAW-like primary and one processed image primary, with no sidecars"
            )
    elif group_type in {"burst", "edited_original", "spatial_pair"}:
        if sidecar_members:
            errors.append(
                f"{label} {group_type} must contain primary media items only, not sidecars"
            )


def iter_groups(payload: dict[str, Any]) -> list[tuple[str, int, dict[str, Any]]]:
    groups: list[tuple[str, int, dict[str, Any]]] = []
    for family in ("duplicate_groups", "similarity_groups", "related_asset_groups"):
        raw_groups = payload.get(family, [])
        if not isinstance(raw_groups, list):
            continue
        for index, group in enumerate(raw_groups):
            if isinstance(group, dict):
                groups.append((family, index, group))
    return groups


def validate_group_cross_references(
    path: Path, payload: dict[str, Any], manifest_root: Path
) -> list[str]:
    errors: list[str] = []
    corpus_id = payload.get("corpus_id")
    profile = group_profile_from_path(path)
    corpus_items: dict[str, dict[str, Any]] = {}
    corpus_manifest_found = False
    if isinstance(corpus_id, str):
        if profile is not None and corpus_id != profile:
            errors.append(
                f"{path}: corpus_id {corpus_id!r} must match group filename profile {profile!r}"
            )
        corpus_path = manifest_root / f"{corpus_id}.manifest.json"
        if corpus_path.is_file():
            corpus_manifest_found = True
            corpus_items = load_corpus_items(manifest_root, corpus_id)
        else:
            errors.append(
                f"{path}: corpus_id {corpus_id!r} must have a matching corpus manifest: {corpus_path}"
            )
    seen_group_ids: dict[str, str] = {}

    for family, index, group in iter_groups(payload):
        label = f"{path}: {family}[{index}]"
        group_id = group.get("id")
        if isinstance(group_id, str):
            if group_id in seen_group_ids:
                errors.append(
                    f"{label}.id duplicates {seen_group_ids[group_id]} id {group_id!r}"
                )
            else:
                seen_group_ids[group_id] = f"{family}[{index}]"

        members = group.get("members")
        member_ids = (
            members
            if isinstance(members, list)
            and all(isinstance(member_id, str) for member_id in members)
            else []
        )
        if corpus_manifest_found:
            for member_id in member_ids:
                if member_id not in corpus_items:
                    errors.append(
                        f"{label}.members includes unknown corpus item {member_id!r}"
                    )

        for field in (
            "expected_canonical",
            "expected_representative",
            "representative",
        ):
            value = group.get(field)
            if value is None:
                continue
            if isinstance(value, str) and value not in member_ids:
                errors.append(f"{label}.{field} must be one of the group members")
            if (
                corpus_manifest_found
                and isinstance(value, str)
                and value not in corpus_items
            ):
                errors.append(
                    f"{label}.{field} references unknown corpus item {value!r}"
                )

        group_type = group.get("type")
        backlink_field = (
            expected_backlink_field(group_type) if isinstance(group_type, str) else None
        )
        if backlink_field and isinstance(group_id, str) and corpus_manifest_found:
            for member_id in member_ids:
                item = corpus_items.get(member_id)
                if item is None:
                    continue
                item_groups = item.get("groups", {})
                actual_group_id = (
                    item_groups.get(backlink_field)
                    if isinstance(item_groups, dict)
                    else None
                )
                if actual_group_id != group_id:
                    errors.append(
                        f"{label}.members item {member_id!r} must backlink via groups.{backlink_field}={group_id!r}"
                    )

        if family == "related_asset_groups" and corpus_manifest_found:
            validate_related_group_semantics(
                label, group, member_ids, corpus_items, errors
            )

    return errors


def validate_manifest_payload(
    path: Path, schema: dict[str, Any], manifest_root: Path
) -> list[str]:
    errors: list[str] = []
    payload = load_json_object(path)
    schema_errors = schema_validation.validate_instance(
        schema,
        payload,
        label=str(path),
        root_schema=schema,
        schema_keywords_validated=True,
    )
    errors.extend(schema_errors)
    if not schema_errors:
        errors.extend(validate_group_cross_references(path, payload, manifest_root))
    return errors


def validate_manifest_instances(
    schema: dict[str, Any],
    manifest_root: Path,
    explicit_manifests: list[Path] | None = None,
) -> list[str]:
    errors: list[str] = []
    schema_validation.validate_supported_schema_keywords(schema)
    manifest_paths = collect_manifest_paths(manifest_root, explicit_manifests)
    if not manifest_paths:
        errors.append(f"No group manifests found in {manifest_root}")
        return errors
    for path in manifest_paths:
        cross_reference_root = path.parent if explicit_manifests else manifest_root
        errors.extend(validate_manifest_payload(path, schema, cross_reference_root))
    return errors


def main() -> int:
    args = parse_args()
    try:
        schema = load_json_object(args.schema)
        errors = validate_schema(schema)
        if args.manifest:
            errors.extend(
                validate_manifest_instances(schema, args.manifest_root, args.manifest)
            )
        else:
            errors.extend(validate_manifest_references(args.manifest_root))
            errors.extend(validate_manifest_instances(schema, args.manifest_root))
    except (SchemaValidationError, schema_validation.SchemaValidationError) as exc:
        print(f"Group manifest schema validation failed: {exc}", file=sys.stderr)
        return 1
    if errors:
        print("Group manifest schema validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1
    print("Group manifest schema validation passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
