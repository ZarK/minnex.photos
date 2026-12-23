#!/usr/bin/env python3
"""Validate the test media corpus manifest JSON Schema artifact."""

from __future__ import annotations

import argparse
import json
import re
import sys
import urllib.parse
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))
import schema_validation

ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SCHEMA = ROOT / "testdata" / "manifests" / "corpus-manifest.schema.json"
DEFAULT_MANIFEST_ROOT = ROOT / "testdata" / "manifests"
EXPECTED_DRAFT = "https://json-schema.org/draft/2020-12/schema"
EXPECTED_INSTANCE_REF = "corpus-manifest.schema.json"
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
OWNER_PROVIDER_SOURCE_CATEGORIES = {"difficult_formats", "provider_owner"}
OWNER_PROVIDER_INTAKE_CATEGORIES = {"difficult-formats", "provider-owner"}
OWNER_PROVIDER_SOURCE_TO_INTAKE_CATEGORY = {
    "difficult_formats": "difficult-formats",
    "provider_owner": "provider-owner",
}
CAPABILITY_STATES = {"required", "allowed", "not_applicable", "blocked"}
CAPABILITY_NAMES = (
    "file_discovery",
    "magic_container_detection",
    "kind_normalization",
    "metadata_exiftool",
    "metadata_ffprobe",
    "metadata_file_magic",
    "metadata_imagemagick_libvips",
    "metadata_libraw_preview",
    "metadata_codec_probe",
    "canonical_time",
    "camera_device_lens",
    "gps_location",
    "technical_dimensions",
    "technical_orientation",
    "technical_duration",
    "technical_frame_count",
    "technical_frame_rate",
    "technical_streams_tracks",
    "technical_color_profile",
    "technical_bit_depth",
    "technical_alpha_hdr_depth_gain_map",
    "thumbnail_generation",
    "ai_resize_input",
    "content_hash",
    "perceptual_hash",
    "color_analysis",
    "ai_object_scene",
    "face_detection_recognition",
    "video_keyframe_poster",
    "animated_frame_extraction",
    "sidecar_association",
    "related_asset_grouping",
    "failure_classification",
)
CAPABILITY_NAME_SET = set(CAPABILITY_NAMES)
LEGACY_EXPECTED_KEYS = {"discovered", "thumbnail", "fingerprint", "assertion_scopes"}
NON_SIDECAR_CAPABILITIES = {
    "thumbnail_generation",
    "ai_resize_input",
    "perceptual_hash",
    "color_analysis",
    "ai_object_scene",
    "face_detection_recognition",
    "video_keyframe_poster",
    "animated_frame_extraction",
}
STRATEGY_GATED_CAPABILITIES = {
    "thumbnail_generation",
    "ai_resize_input",
    "perceptual_hash",
    "color_analysis",
    "ai_object_scene",
    "face_detection_recognition",
    "video_keyframe_poster",
    "animated_frame_extraction",
}
PIXEL_DERIVED_CAPABILITIES = {
    "thumbnail_generation",
    "ai_resize_input",
    "perceptual_hash",
    "color_analysis",
    "ai_object_scene",
    "face_detection_recognition",
}
RENDER_SUPPORT_STRATEGIES = {
    "decoded-image",
    "embedded-preview",
    "full-render",
    "image-decode",
    "thumbnail-derived",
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
RENDER_REQUIRED_FORMATS = {
    "abr",
    "acdc",
    "afphoto",
    "cnv",
    "cpt",
    "cvx",
    "emf",
    "gsd",
    "jbr",
    "kra",
    "ora",
    "pbr",
    "psb",
    "psd",
    "psp",
    "pspimage",
    "svg",
    "wmf",
    "xcf",
}


class SchemaValidationError(Exception):
    pass


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Validate the test media corpus manifest JSON Schema artifact."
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
        help="Directory containing *.manifest.json files that should reference the schema.",
    )
    parser.add_argument(
        "--manifest",
        type=Path,
        action="append",
        default=[],
        help="Specific corpus manifest JSON file to validate. May be repeated. Defaults to all manifests in --manifest-root.",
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
    for key in ("$schema", "schema_version", "corpus_id", "generated_at", "items"):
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
        "sha256",
        "safeRelativePath",
        "source",
        "expected",
        "capabilityName",
        "capabilityState",
        "capabilityExpectation",
        "capabilities",
        "groups",
        "derivedFrom",
        "download",
        "conversion",
        "item",
    ):
        if name not in defs:
            errors.append(f"$defs must include {name!r}")

    corpus_profile = require_mapping(
        defs.get("corpusProfile"), "$defs.corpusProfile", errors
    )
    profile_enum_values = require_list(
        corpus_profile.get("enum"), "$defs.corpusProfile.enum", errors
    )
    profile_enum: set[str] = set()
    for index, value in enumerate(profile_enum_values):
        if not isinstance(value, str):
            errors.append(f"$defs.corpusProfile.enum[{index}] must be a string")
            continue
        profile_enum.add(value)
    if profile_enum != EXPECTED_PROFILE_ENUM:
        expected_profiles = sorted(EXPECTED_PROFILE_ENUM)
        actual_profiles = sorted(profile_enum)
        errors.append(
            f"$defs.corpusProfile.enum must be {expected_profiles!r}, got {actual_profiles!r}"
        )

    item = require_mapping(defs.get("item"), "$defs.item", errors)
    item_required = require_list(item.get("required"), "$defs.item.required", errors)
    for key in (
        "id",
        "relative_path",
        "media_class",
        "kind",
        "format",
        "source",
        "sha256",
        "byte_size",
    ):
        if key not in item_required:
            errors.append(f"$defs.item.required must include {key!r}")
    item_properties = require_mapping(
        item.get("properties"), "$defs.item.properties", errors
    )
    byte_size = require_mapping(
        item_properties.get("byte_size"), "$defs.item.properties.byte_size", errors
    )
    byte_size_minimum = byte_size.get("minimum")
    if not is_json_integer(byte_size_minimum) or byte_size_minimum != 0:
        errors.append(
            "$defs.item.properties.byte_size.minimum must be 0 so negative corpus items can be zero-byte"
        )
    if item.get("unevaluatedProperties") is not False:
        errors.append("$defs.item.unevaluatedProperties must be false")

    capability_name = require_mapping(
        defs.get("capabilityName"), "$defs.capabilityName", errors
    )
    capability_enum = require_list(
        capability_name.get("enum"), "$defs.capabilityName.enum", errors
    )
    actual_capability_names = tuple(
        value for value in capability_enum if isinstance(value, str)
    )
    if actual_capability_names != CAPABILITY_NAMES:
        errors.append(
            f"$defs.capabilityName.enum must be {list(CAPABILITY_NAMES)!r}, got {list(actual_capability_names)!r}"
        )
    capability_state = require_mapping(
        defs.get("capabilityState"), "$defs.capabilityState", errors
    )
    capability_state_enum = {
        value
        for value in require_list(
            capability_state.get("enum"), "$defs.capabilityState.enum", errors
        )
        if isinstance(value, str)
    }
    if capability_state_enum != CAPABILITY_STATES:
        errors.append(
            f"$defs.capabilityState.enum must be {sorted(CAPABILITY_STATES)!r}, got {sorted(capability_state_enum)!r}"
        )

    expected = require_mapping(defs.get("expected"), "$defs.expected", errors)
    expected_any_of = require_list(
        expected.get("anyOf"), "$defs.expected.anyOf", errors
    )
    expected_required_options: list[set[str]] = []
    for option_index, option in enumerate(expected_any_of):
        if not isinstance(option, dict):
            errors.append(f"$defs.expected.anyOf[{option_index}] must be an object")
            continue
        required_values = option.get("required", [])
        if not isinstance(required_values, list):
            errors.append(
                f"$defs.expected.anyOf[{option_index}].required must be an array"
            )
            continue
        option_required: set[str] = set()
        for required_index, required_value in enumerate(required_values):
            if not isinstance(required_value, str):
                errors.append(
                    f"$defs.expected.anyOf[{option_index}].required[{required_index}] must be a string"
                )
                continue
            option_required.add(required_value)
        expected_required_options.append(option_required)
    if {"capabilities"} not in expected_required_options:
        errors.append("$defs.expected.anyOf must include a capabilities requirement")
    return errors


def validate_manifest_references(manifest_root: Path) -> list[str]:
    errors: list[str] = []
    manifest_paths = sorted(manifest_root.glob("*.manifest.json"))
    if not manifest_paths:
        errors.append(f"No corpus manifests found in {manifest_root}")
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
    return sorted(manifest_root.glob("*.manifest.json"))


def corpus_profile_from_path(path: Path) -> str | None:
    suffix = ".manifest.json"
    if not path.name.endswith(suffix):
        return None
    return path.name[: -len(suffix)]


def validate_manifest_identity(path: Path, payload: dict[str, Any]) -> list[str]:
    profile = corpus_profile_from_path(path)
    corpus_id = payload.get("corpus_id")
    if profile is not None and isinstance(corpus_id, str) and corpus_id != profile:
        return [
            f"{path}: corpus_id {corpus_id!r} must match manifest filename profile {profile!r}"
        ]
    return []


def validate_item_uniqueness(path: Path, payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    items = payload.get("items")
    if not isinstance(items, list):
        return errors

    seen_ids: dict[str, int] = {}
    seen_paths: dict[str, tuple[int, str]] = {}
    items_by_id: dict[str, dict[str, Any]] = {}
    for index, item in enumerate(items):
        if not isinstance(item, dict):
            continue
        item_id = item.get("id")
        if isinstance(item_id, str):
            if item_id in seen_ids:
                errors.append(
                    f"{path}: items[{index}].id duplicates items[{seen_ids[item_id]}].id {item_id!r}"
                )
            else:
                seen_ids[item_id] = index
                items_by_id[item_id] = item
        relative_path = item.get("relative_path")
        if isinstance(relative_path, str):
            normalized_path = relative_path.casefold()
            if normalized_path in seen_paths:
                seen_index, seen_path = seen_paths[normalized_path]
                errors.append(
                    f"{path}: items[{index}].relative_path case-insensitively duplicates "
                    f"items[{seen_index}].relative_path {seen_path!r} with {relative_path!r}"
                )
            else:
                seen_paths[normalized_path] = (index, relative_path)

    for index, item in enumerate(items):
        if not isinstance(item, dict) or item.get("media_class") != "derived_real":
            continue
        derived_from = item.get("derived_from")
        if not isinstance(derived_from, dict):
            continue
        source_id = derived_from.get("item_id")
        if not isinstance(source_id, str):
            continue
        source_item = items_by_id.get(source_id)
        if source_item is None:
            errors.append(
                f"{path}: items[{index}].derived_from.item_id {source_id!r} must resolve in the same manifest"
            )
            continue
        if derived_from.get("relative_path") != source_item.get("relative_path"):
            errors.append(
                f"{path}: items[{index}].derived_from.relative_path must match source item {source_id!r}"
            )
        if derived_from.get("sha256") != source_item.get("sha256"):
            errors.append(
                f"{path}: items[{index}].derived_from.sha256 must match source item {source_id!r}"
            )

    return errors


def validate_item_downloads(path: Path, payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    items = payload.get("items")
    if not isinstance(items, list):
        return errors

    for index, item in enumerate(items):
        if not isinstance(item, dict) or "download" not in item:
            continue
        label = f"{path}: items[{index}]"
        if item.get("media_class") != "native_real":
            errors.append(
                f"{label}.download is only allowed for native_real manifest items"
            )
        download = item.get("download")
        if not isinstance(download, dict):
            continue
        source = item.get("source")
        source_url = source.get("source_url") if isinstance(source, dict) else None
        download_url = download.get("url")
        archive_url = download.get("archive_url")
        archive_member = download.get("archive_member")
        direct_download = isinstance(download_url, str) and bool(download_url)
        archive_download = (
            isinstance(archive_url, str)
            and bool(archive_url)
            and isinstance(archive_member, str)
            and bool(archive_member)
        )
        if not isinstance(source_url, str) or not source_url:
            errors.append(
                f"{label}.source.source_url must be present for download-backed items"
            )
        elif direct_download and source_url != download_url:
            errors.append(f"{label}.source.source_url must match download.url")
        elif archive_download and source_url != archive_source_url(
            archive_url, archive_member
        ):
            errors.append(
                f"{label}.source.source_url must match archive URL and member"
            )
        if download.get("sha256") != item.get("sha256"):
            errors.append(f"{label}.download.sha256 must match item sha256")
        if download.get("byte_size") != item.get("byte_size"):
            errors.append(f"{label}.download.byte_size must match item byte_size")
    return errors


def archive_source_url(archive_url: str, archive_member: str) -> str:
    return f"{archive_url}#{urllib.parse.quote(archive_member, safe='/')}"


def validate_owner_provider_sources(path: Path, payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    items = payload.get("items")
    if not isinstance(items, list):
        return errors

    private_path_patterns = (
        re.compile(r"/(?:Users|home)/", re.IGNORECASE),
        re.compile(r"[A-Za-z]:\\"),
        re.compile(r"\\Users\\", re.IGNORECASE),
    )
    for index, item in enumerate(items):
        if not isinstance(item, dict):
            continue
        source = item.get("source")
        if not isinstance(source, dict) or source.get("dataset") != "owner_provider":
            continue
        label = f"{path}: items[{index}]"
        if source.get("redistribution") != "owner_provider_approved":
            errors.append(
                f"{label}.source.redistribution must be owner_provider_approved for owner_provider items"
            )
        if source.get("review_status") != "approved":
            errors.append(
                f"{label}.source.review_status must be approved for owner_provider items"
            )
        source_category = source.get("source_category")
        intake_category = source.get("intake_category")
        if source_category not in OWNER_PROVIDER_SOURCE_CATEGORIES:
            errors.append(
                f"{label}.source.source_category must be difficult_formats or provider_owner for owner_provider items"
            )
        if intake_category not in OWNER_PROVIDER_INTAKE_CATEGORIES:
            errors.append(
                f"{label}.source.intake_category must be difficult-formats or provider-owner for owner_provider items"
            )
        relative_path = item.get("relative_path")
        item_id = item.get("id")
        if isinstance(relative_path, str) and not relative_path.startswith(
            "photos/owner_provider/"
        ):
            errors.append(
                f"{label}.relative_path must use photos/owner_provider/ for owner_provider items"
            )
        if isinstance(item_id, str) and not item_id.startswith("owner_provider_"):
            errors.append(
                f"{label}.id must use owner_provider_ prefix for owner_provider items"
            )
        sha256 = item.get("sha256")
        if (
            isinstance(source_category, str)
            and isinstance(intake_category, str)
            and source_category in OWNER_PROVIDER_SOURCE_TO_INTAKE_CATEGORY
        ):
            expected_intake_category = OWNER_PROVIDER_SOURCE_TO_INTAKE_CATEGORY[
                source_category
            ]
            if intake_category != expected_intake_category:
                errors.append(
                    f"{label}.source.intake_category must be {expected_intake_category!r} for source_category {source_category!r}"
                )
        if (
            isinstance(relative_path, str)
            and isinstance(item_id, str)
            and isinstance(sha256, str)
            and isinstance(source_category, str)
        ):
            extension = (
                Path(relative_path).suffix.casefold().lstrip(".").replace("-", "_")
                or "file"
            )
            expected_item_id = (
                f"owner_provider_{source_category}_{extension}_{sha256[:12]}"
            )
            if (
                source_category in OWNER_PROVIDER_SOURCE_CATEGORIES
                and item_id != expected_item_id
            ):
                errors.append(
                    f"{label}.id must be the stable owner/provider id {expected_item_id!r}"
                )
            if (
                isinstance(intake_category, str)
                and intake_category in OWNER_PROVIDER_INTAKE_CATEGORIES
            ):
                expected_relative_path = f"photos/owner_provider/{intake_category}/{expected_item_id}.{extension}"
                if relative_path != expected_relative_path:
                    errors.append(
                        f"{label}.relative_path must be the stable owner/provider path {expected_relative_path!r}"
                    )
        rendered_item = json.dumps(item, sort_keys=True)
        for pattern in private_path_patterns:
            if pattern.search(rendered_item):
                errors.append(
                    f"{label} must not contain private source paths or original local path markers"
                )
                break
    return errors


def validate_capability_entry(label: str, entry: Any) -> list[str]:
    errors: list[str] = []
    if not isinstance(entry, dict):
        return [f"{label} must be an object"]
    state = entry.get("state")
    if state not in CAPABILITY_STATES:
        errors.append(f"{label}.state must be one of {sorted(CAPABILITY_STATES)!r}")
        return errors
    if state == "required":
        if not isinstance(entry.get("source"), str) or not entry["source"].strip():
            errors.append(f"{label}.source is required when state is required")
        if (
            not isinstance(entry.get("assertion"), str)
            or not entry["assertion"].strip()
        ):
            errors.append(f"{label}.assertion is required when state is required")
        if "reason" in entry:
            errors.append(f"{label}.reason must not be present when state is required")
    else:
        if not isinstance(entry.get("reason"), str) or not entry["reason"].strip():
            errors.append(f"{label}.reason is required when state is {state}")
        for optional_name in ("source", "assertion"):
            optional_value = entry.get(optional_name)
            if optional_value is not None and (
                not isinstance(optional_value, str) or not optional_value.strip()
            ):
                errors.append(
                    f"{label}.{optional_name} must be a non-empty string when present"
                )
    strategy = entry.get("strategy")
    if strategy is not None and (not isinstance(strategy, str) or not strategy.strip()):
        errors.append(f"{label}.strategy must be a non-empty string when present")
    return errors


def validate_capabilities_map(
    label: str, capabilities: Any, kind: Any, item_format: Any
) -> list[str]:
    errors: list[str] = []
    if not isinstance(capabilities, dict):
        errors.append(
            f"{label}.expected.capabilities is required for positive corpus items"
        )
        return errors
    actual_names = set(capabilities)
    missing = sorted(CAPABILITY_NAME_SET - actual_names)
    extra = sorted(actual_names - CAPABILITY_NAME_SET)
    if missing:
        errors.append(
            f"{label}.expected.capabilities omits required capabilities: {missing}"
        )
    if extra:
        errors.append(
            f"{label}.expected.capabilities includes unsupported capabilities: {extra}"
        )
    for capability_name in CAPABILITY_NAMES:
        entry = capabilities.get(capability_name)
        entry_label = f"{label}.expected.capabilities.{capability_name}"
        errors.extend(validate_capability_entry(entry_label, entry))
        if not isinstance(entry, dict):
            continue
        state = entry.get("state")
        strategy = entry.get("strategy")
        if (
            item_format in RENDER_REQUIRED_FORMATS
            and capability_name in PIXEL_DERIVED_CAPABILITIES
            and state in {"required", "allowed"}
        ):
            if not isinstance(strategy, str) or not strategy.strip():
                errors.append(
                    f"{entry_label}.strategy must document the render/decode policy for authoring or vector formats"
                )
            elif strategy not in RENDER_SUPPORT_STRATEGIES:
                errors.append(
                    f"{entry_label}.strategy must be one of {sorted(RENDER_SUPPORT_STRATEGIES)!r} "
                    "when authoring or vector formats claim pixel-derived capabilities"
                )
        if state != "required":
            continue
        if kind == "sidecar" and capability_name in NON_SIDECAR_CAPABILITIES:
            errors.append(f"{entry_label} must not be required for sidecar-only items")
        if (
            kind == "video"
            and capability_name in STRATEGY_GATED_CAPABILITIES
            and (not isinstance(strategy, str) or not strategy.strip())
        ):
            errors.append(
                f"{entry_label}.strategy must document the representative-frame policy for video capabilities"
            )
        if (
            item_format in RAW_FORMATS
            and capability_name
            in {
                "thumbnail_generation",
                "ai_resize_input",
                "perceptual_hash",
                "color_analysis",
            }
            and (not isinstance(strategy, str) or not strategy.strip())
        ):
            errors.append(
                f"{entry_label}.strategy must document the RAW preview/full-decode policy"
            )
    return errors


def scale_template_expectations_by_id(
    path: Path, payload: dict[str, Any]
) -> tuple[dict[str, dict[str, Any]], list[str]]:
    errors: list[str] = []
    templates = payload.get("scale_template_expectations")
    if templates is None:
        return {}, errors
    if payload.get("corpus_id") not in {"scale", "import-10k"}:
        errors.append(
            f"{path}: scale_template_expectations is only valid for the scale and import-10k corpora"
        )
    if not isinstance(templates, list):
        return {}, errors
    by_id: dict[str, dict[str, Any]] = {}
    for index, template in enumerate(templates):
        label = f"{path}: scale_template_expectations[{index}]"
        if not isinstance(template, dict):
            continue
        item_id = template.get("item_id")
        if not isinstance(item_id, str) or not item_id:
            continue
        if item_id in by_id:
            errors.append(
                f"{label}.item_id duplicates scale template expectation {item_id!r}"
            )
            continue
        by_id[item_id] = template
        expected = template.get("expected")
        if not isinstance(expected, dict) or not isinstance(
            expected.get("capabilities"), dict
        ):
            errors.append(
                f"{label}.expected.capabilities is required for scale template expectations"
            )
    return by_id, errors


def validate_scale_manifest_bounds(
    path: Path, payload: dict[str, Any], template_count: int
) -> list[str]:
    errors: list[str] = []
    bounds = payload.get("scale_manifest_bounds")
    if bounds is None:
        return errors
    if payload.get("corpus_id") != "scale":
        errors.append(
            f"{path}: scale_manifest_bounds is only valid for the scale corpus"
        )
        return errors
    if not isinstance(bounds, dict):
        return errors
    items = payload.get("items")
    if isinstance(items, list) and bounds.get("items") != len(items):
        errors.append(
            f"{path}: scale_manifest_bounds.items must match manifest item count"
        )
    if bounds.get("template_items") != template_count:
        errors.append(
            f"{path}: scale_manifest_bounds.template_items must match scale_template_expectations count"
        )
    return errors


def validate_item_capabilities(path: Path, payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    items = payload.get("items")
    if not isinstance(items, list):
        return errors
    template_expectations, template_errors = scale_template_expectations_by_id(
        path, payload
    )
    errors.extend(template_errors)
    errors.extend(
        validate_scale_manifest_bounds(path, payload, len(template_expectations))
    )
    validated_capability_refs: set[tuple[str, Any, Any]] = set()

    for index, item in enumerate(items):
        if not isinstance(item, dict):
            continue
        label = f"{path}: items[{index}]"
        expected = item.get("expected")
        if not isinstance(expected, dict):
            if item.get("media_class") in {"native_real", "derived_real"}:
                errors.append(
                    f"{label}.expected.capabilities is required for positive corpus items"
                )
            continue
        legacy_keys = sorted(LEGACY_EXPECTED_KEYS & set(expected))
        if legacy_keys:
            errors.append(
                f"{label}.expected must use capabilities, not legacy expectation keys: {legacy_keys}"
            )
        capabilities = expected.get("capabilities")
        capability_ref = expected.get("scale_template_expectation_ref")
        resolved_capability_ref: str | None = None
        if (
            isinstance(capabilities, dict)
            and isinstance(capability_ref, str)
            and capability_ref
        ):
            errors.append(
                f"{label}.expected must not declare both capabilities and scale_template_expectation_ref"
            )
        if not isinstance(capabilities, dict):
            if item.get("media_class") in {"native_real", "derived_real"}:
                if isinstance(capability_ref, str) and capability_ref:
                    template = template_expectations.get(capability_ref)
                    if template is None:
                        errors.append(
                            f"{label}.expected.scale_template_expectation_ref does not resolve: {capability_ref!r}"
                        )
                    else:
                        expected_template_id = expected.get("scale_template_item_id")
                        expected_template_path = expected.get(
                            "scale_template_relative_path"
                        )
                        if expected_template_id != capability_ref:
                            errors.append(
                                f"{label}.expected.scale_template_item_id must match scale_template_expectation_ref"
                            )
                        if expected_template_path != template.get("relative_path"):
                            errors.append(
                                f"{label}.expected.scale_template_relative_path must match referenced scale template"
                            )
                        template_expected = template.get("expected")
                        if isinstance(template_expected, dict):
                            capabilities = template_expected.get("capabilities")
                            resolved_capability_ref = capability_ref
                else:
                    errors.append(
                        f"{label}.expected.capabilities is required for positive corpus items"
                    )
            else:
                continue
        if not isinstance(capabilities, dict):
            continue
        kind = item.get("kind")
        item_format = item.get("format")
        if resolved_capability_ref is not None:
            capability_ref_key = (resolved_capability_ref, kind, item_format)
            if capability_ref_key in validated_capability_refs:
                continue
            validated_capability_refs.add(capability_ref_key)
        errors.extend(validate_capabilities_map(label, capabilities, kind, item_format))
    return errors


def validate_manifest_payload(path: Path, schema: dict[str, Any]) -> list[str]:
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
        errors.extend(validate_manifest_identity(path, payload))
        errors.extend(validate_item_uniqueness(path, payload))
        errors.extend(validate_item_downloads(path, payload))
        errors.extend(validate_owner_provider_sources(path, payload))
        errors.extend(validate_item_capabilities(path, payload))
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
        errors.append(f"No corpus manifests found in {manifest_root}")
        return errors
    for path in manifest_paths:
        errors.extend(validate_manifest_payload(path, schema))
    return errors


def main() -> int:
    args = parse_args()
    try:
        schema = load_json_object(args.schema)
        errors = validate_schema(schema)
        if errors:
            pass
        elif args.manifest:
            errors.extend(
                validate_manifest_instances(schema, args.manifest_root, args.manifest)
            )
        else:
            errors.extend(validate_manifest_references(args.manifest_root))
            errors.extend(validate_manifest_instances(schema, args.manifest_root))
    except (SchemaValidationError, schema_validation.SchemaValidationError) as exc:
        print(f"Corpus manifest schema validation failed: {exc}", file=sys.stderr)
        return 1
    if errors:
        print("Corpus manifest schema validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1
    print("Corpus manifest schema validation passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
