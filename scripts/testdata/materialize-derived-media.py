#!/usr/bin/env python3
"""Materialize declared derived-real media from checked-in corpus manifests."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import subprocess
import sys
import tempfile
from dataclasses import dataclass, replace
from pathlib import Path
from typing import Any, TypeGuard

import media_tools


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_CORPUS_ROOT = ROOT / "testdata" / "corpora"
DEFAULT_CACHE_ROOT = ROOT / ".cache" / "minnex-testdata"
DEFAULT_MANIFEST_ROOT = ROOT / "testdata" / "manifests"
SUPPORTED_PROFILES = (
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
)
TRUE_ENV_VALUES = {"1", "true", "yes", "on"}
SHA256_CHUNK_SIZE = 1024 * 1024
EXECUTABLE_SUFFIXES = (".exe", ".cmd", ".bat", ".com")
SHELL_INTERPRETERS = {
    "bash",
    "cmd",
    "csh",
    "dash",
    "fish",
    "ksh",
    "powershell",
    "pwsh",
    "sh",
    "tcsh",
    "zsh",
}
NETWORK_TOOLS = {
    "curl",
    "fetch",
    "ftp",
    "nc",
    "netcat",
    "rsync",
    "scp",
    "telnet",
    "wget",
}
MATROSKA_NORMALIZATION_READ_LIMIT = 64 * 1024 * 1024
MATROSKA_CLUSTER_ID = bytes.fromhex("1f43b675")
MATROSKA_CRC32_ID = bytes.fromhex("bf")
MATROSKA_CONTAINER_IDS = {
    bytes.fromhex("1a45dfa3"),  # EBML
    bytes.fromhex("18538067"),  # Segment
    bytes.fromhex("1549a966"),  # Info
    bytes.fromhex("1654ae6b"),  # Tracks
    bytes.fromhex("ae"),  # TrackEntry
    bytes.fromhex("1254c367"),  # Tags
    bytes.fromhex("7373"),  # Tag
    bytes.fromhex("63c0"),  # Targets
}
MATROSKA_UID_ELEMENTS = {
    bytes.fromhex("73a4"): ("SegmentUID", 16, 16),
    bytes.fromhex("73c5"): ("TrackUID", 1, 8),
    bytes.fromhex("63c5"): ("TagTrackUID", 1, 8),
}
WEBP_RIFF_HEADER = b"RIFF"
WEBP_FORM_TYPE = b"WEBP"
WEBP_VP8X_CHUNK = b"VP8X"
WEBP_ANIM_CHUNK = b"ANIM"
WEBP_ANMF_CHUNK = b"ANMF"
WEBP_VP8X_ANIMATION_FLAG = 0x02
WEBP_STRUCTURAL_VERIFICATION_TOOL = "minnex-webp-riff-parser"
WEBP_ANIMATION_STRUCTURAL_VERIFICATION_TYPE = "webp_animation_structure"


class ManifestValidationError(Exception):
    pass


@dataclass(frozen=True)
class ManifestItem:
    index: int
    item_id: str
    relative_path: str
    sha256: str
    byte_size: int


@dataclass(frozen=True)
class DerivedItem:
    index: int
    item_id: str
    relative_path: str
    output_sha256: str
    output_byte_size: int
    source_item_id: str
    source_relative_path: str
    source_sha256: str
    source_byte_size: int
    required: bool
    available: bool
    unavailable_reason: str
    reason: str
    tool: str
    tool_version: str
    command: tuple[str, ...]
    requires_network: bool
    decode_verification: tuple[str, ...] = ()
    structural_verification: StructuralVerification | None = None


@dataclass(frozen=True)
class StructuralVerification:
    verification_type: str
    tool: str
    min_anmf_frames: int
    requires_vp8x_animation_flag: bool
    requires_anim_chunk: bool


@dataclass(frozen=True)
class MaterializationResult:
    materialized: int = 0
    repaired: int = 0
    skipped: int = 0
    planned: int = 0
    needs_repair: int = 0
    unavailable: int = 0
    manifest_updates: int = 0
    decoder_verified: int = 0
    structural_verified: int = 0

    def with_delta(
        self,
        *,
        materialized: int = 0,
        repaired: int = 0,
        skipped: int = 0,
        planned: int = 0,
        needs_repair: int = 0,
        unavailable: int = 0,
        manifest_updates: int = 0,
        decoder_verified: int = 0,
        structural_verified: int = 0,
    ) -> "MaterializationResult":
        return MaterializationResult(
            materialized=self.materialized + materialized,
            repaired=self.repaired + repaired,
            skipped=self.skipped + skipped,
            planned=self.planned + planned,
            needs_repair=self.needs_repair + needs_repair,
            unavailable=self.unavailable + unavailable,
            manifest_updates=self.manifest_updates + manifest_updates,
            decoder_verified=self.decoder_verified + decoder_verified,
            structural_verified=self.structural_verified + structural_verified,
        )


@dataclass(frozen=True)
class ItemAction:
    action: str
    repaired: bool = False
    output_sha256: str = ""
    output_byte_size: int = 0
    tool_version: str = ""
    decoder_verified: bool = False
    structural_verified: bool = False


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Materialize derived-real media declared in a corpus manifest."
    )
    parser.add_argument(
        "--profile",
        choices=SUPPORTED_PROFILES,
        required=True,
        help="Corpus profile to materialize.",
    )
    parser.add_argument(
        "--manifest",
        type=Path,
        help="Corpus manifest JSON. Defaults to testdata/manifests/<profile>.manifest.json.",
    )
    parser.add_argument(
        "--corpus-root",
        type=Path,
        default=DEFAULT_CORPUS_ROOT,
        help="Directory that contains materialized corpus profiles.",
    )
    parser.add_argument(
        "--cache-root",
        type=Path,
        default=DEFAULT_CACHE_ROOT,
        help="Disposable cache root accepted for parity with setup-testdata.py; currently unused by derived materialization.",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Validate and print planned derived-media work without writing files.",
    )
    parser.add_argument(
        "--timeout",
        type=int,
        default=300,
        help="Per-item conversion timeout in seconds.",
    )
    parser.add_argument(
        "--update-manifest",
        action="store_true",
        help="Run conversions and stamp output SHA-256, byte size, and tool version back into the manifest.",
    )
    return parser.parse_args()


def default_manifest(profile: str) -> Path:
    return DEFAULT_MANIFEST_ROOT / f"{profile}.manifest.json"


def env_flag_enabled(name: str) -> bool:
    return os.environ.get(name, "").strip().lower() in TRUE_ENV_VALUES


def is_json_integer(value: Any) -> TypeGuard[int]:
    return type(value) is int


def reject_json_constant(value: str) -> None:
    raise ManifestValidationError(f"Invalid JSON numeric constant: {value}")


def load_manifest(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload = json.load(handle, parse_constant=reject_json_constant)
    except OSError as exc:
        raise ManifestValidationError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise ManifestValidationError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise ManifestValidationError(f"{path} must contain a JSON object")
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


def require_bool(value: Any, label: str, errors: list[str]) -> bool | None:
    if not isinstance(value, bool):
        errors.append(f"{label} must be true or false")
        return None
    return value


def require_positive_integer(value: Any, label: str, errors: list[str]) -> int:
    if not is_json_integer(value) or value <= 0:
        errors.append(f"{label} must be a positive integer")
        return 0
    return value


def require_non_negative_integer(value: Any, label: str, errors: list[str]) -> int:
    if not is_json_integer(value) or value < 0:
        errors.append(f"{label} must be a non-negative integer")
        return 0
    return value


def normalize_sha256(value: str, label: str, errors: list[str]) -> str:
    lowered = value.lower()
    if len(value) != 64 or any(char not in "0123456789abcdef" for char in lowered):
        errors.append(f"{label} must be lowercase SHA-256 hex")
        return ""
    if value != lowered:
        errors.append(f"{label} must be lowercase SHA-256 hex")
        return ""
    return lowered


def normalize_executable(value: str) -> str:
    executable = value.replace("\\", "/").rsplit("/", 1)[-1].lower()
    for suffix in EXECUTABLE_SUFFIXES:
        if executable.endswith(suffix):
            return executable[: -len(suffix)]
    return executable


def is_safe_relative_path(value: str) -> bool:
    if value.startswith("/") or "\\" in value:
        return False
    parts = value.split("/")
    return bool(parts) and all(part and part not in {".", ".."} for part in parts)


def resolve_under(root: Path, relative_path: str, label: str) -> Path:
    if not is_safe_relative_path(relative_path):
        raise ValueError(f"{label} must be a safe relative path")
    resolved_root = root.resolve()
    resolved_path = (resolved_root / relative_path).resolve()
    try:
        resolved_path.relative_to(resolved_root)
    except ValueError as exc:
        raise ValueError(f"{label} must stay under {resolved_root}") from exc
    return resolved_path


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(SHA256_CHUNK_SIZE), b""):
            digest.update(chunk)
    return digest.hexdigest()


def file_matches(path: Path, expected_sha256: str, expected_byte_size: int) -> bool:
    return (
        path.is_file()
        and path.stat().st_size == expected_byte_size
        and sha256_file(path) == expected_sha256
    )


def verify_file(
    path: Path, expected_sha256: str, expected_byte_size: int, label: str
) -> None:
    if not path.is_file():
        raise FileNotFoundError(f"{label} does not exist: {path}")
    actual_byte_size = path.stat().st_size
    if actual_byte_size != expected_byte_size:
        raise ValueError(
            f"{label} byte-size mismatch for {path}: expected {expected_byte_size}, actual {actual_byte_size}"
        )
    actual_sha256 = sha256_file(path)
    if actual_sha256 != expected_sha256:
        raise ValueError(
            f"{label} SHA-256 mismatch for {path}: expected {expected_sha256}, actual {actual_sha256}"
        )


def verify_replaced_file(path: Path, expected_byte_size: int, label: str) -> None:
    if not path.is_file():
        raise FileNotFoundError(f"{label} does not exist after replace: {path}")
    actual_byte_size = path.stat().st_size
    if actual_byte_size != expected_byte_size:
        raise ValueError(
            f"{label} byte-size mismatch after replace for {path}: expected {expected_byte_size}, actual {actual_byte_size}"
        )


def validate_command(command: Any, label: str, errors: list[str]) -> tuple[str, ...]:
    command_list = require_list(command, label, errors)
    if not command_list:
        errors.append(f"{label} must contain at least one argument")
        return ()
    normalized: list[str] = []
    for index, value in enumerate(command_list):
        arg = require_string(value, f"{label}[{index}]", errors)
        if arg:
            lowered_arg = arg.lower()
            if (
                "http://" in lowered_arg
                or "https://" in lowered_arg
                or "ftp://" in lowered_arg
            ):
                errors.append(f"{label}[{index}] must not contain a network URL")
            normalized.append(arg)
    if normalized:
        executable = normalize_executable(normalized[0])
        if executable in SHELL_INTERPRETERS:
            errors.append(f"{label} must not use a shell interpreter: {executable}")
        if executable in NETWORK_TOOLS:
            errors.append(f"{label} must not use a network tool: {executable}")
    if normalized and not any("{source}" in arg for arg in normalized):
        errors.append(f"{label} must include a {{source}} placeholder")
    if normalized and not any("{output}" in arg for arg in normalized):
        errors.append(f"{label} must include an {{output}} placeholder")
    return tuple(normalized)


def validate_decode_verification(
    decode_verification: Any, label: str, errors: list[str]
) -> tuple[str, ...]:
    if not isinstance(decode_verification, dict):
        require_mapping(decode_verification, label, errors)
        return ()
    if not decode_verification:
        errors.append(f"{label} must define tool and command")
        return ()
    command_list = require_list(
        decode_verification.get("command"), f"{label}.command", errors
    )
    if not command_list:
        errors.append(f"{label}.command must contain at least one argument")
        return ()
    normalized: list[str] = []
    for index, value in enumerate(command_list):
        arg = require_string(value, f"{label}.command[{index}]", errors)
        if arg:
            lowered_arg = arg.lower()
            if (
                "http://" in lowered_arg
                or "https://" in lowered_arg
                or "ftp://" in lowered_arg
            ):
                errors.append(
                    f"{label}.command[{index}] must not contain a network URL"
                )
            normalized.append(arg)
    if normalized:
        executable = normalize_executable(normalized[0])
        if executable in SHELL_INTERPRETERS:
            errors.append(
                f"{label}.command must not use a shell interpreter: {executable}"
            )
        if executable in NETWORK_TOOLS:
            errors.append(f"{label}.command must not use a network tool: {executable}")
    if normalized and not any("{output}" in arg for arg in normalized):
        errors.append(f"{label}.command must include an {{output}} placeholder")
    if normalized and any("{source}" in arg.lower() for arg in normalized):
        errors.append(f"{label}.command must not include a {{source}} placeholder")
    command = tuple(normalized)
    tool = require_string(decode_verification.get("tool"), f"{label}.tool", errors)
    if tool and command:
        normalized_tool = normalize_executable(tool)
        normalized_executable = normalize_executable(command[0])
        if normalized_tool != normalized_executable:
            errors.append(f"{label}.tool must match command executable {command[0]!r}")
    return command


def validate_structural_verification(
    structural_verification: Any, label: str, errors: list[str]
) -> StructuralVerification | None:
    if structural_verification is None:
        return None
    verification = require_mapping(structural_verification, label, errors)
    if not verification:
        errors.append(f"{label} must define type and tool")
        return None

    verification_type = require_string(
        verification.get("type"), f"{label}.type", errors
    )
    if (
        verification_type
        and verification_type != WEBP_ANIMATION_STRUCTURAL_VERIFICATION_TYPE
    ):
        errors.append(
            f"{label}.type must be {WEBP_ANIMATION_STRUCTURAL_VERIFICATION_TYPE!r}, got {verification_type!r}"
        )
    tool = require_string(verification.get("tool"), f"{label}.tool", errors)
    if tool and tool != WEBP_STRUCTURAL_VERIFICATION_TOOL:
        errors.append(
            f"{label}.tool must be {WEBP_STRUCTURAL_VERIFICATION_TOOL!r}, got {tool!r}"
        )
    min_anmf_frames = require_positive_integer(
        verification.get("min_anmf_frames"), f"{label}.min_anmf_frames", errors
    )
    if min_anmf_frames and min_anmf_frames < 2:
        errors.append(f"{label}.min_anmf_frames must be >= 2")
    requires_vp8x_animation_flag = require_bool(
        verification.get("requires_vp8x_animation_flag"),
        f"{label}.requires_vp8x_animation_flag",
        errors,
    )
    requires_anim_chunk = require_bool(
        verification.get("requires_anim_chunk"),
        f"{label}.requires_anim_chunk",
        errors,
    )
    if requires_vp8x_animation_flag is not True:
        errors.append(f"{label}.requires_vp8x_animation_flag must be true")
    if requires_anim_chunk is not True:
        errors.append(f"{label}.requires_anim_chunk must be true")
    return StructuralVerification(
        verification_type=verification_type,
        tool=tool,
        min_anmf_frames=min_anmf_frames,
        requires_vp8x_animation_flag=requires_vp8x_animation_flag is True,
        requires_anim_chunk=requires_anim_chunk is True,
    )


def validate_manifest_item(
    item: Any,
    index: int,
    errors: list[str],
    *,
    allow_pending_derived_output: bool,
) -> tuple[dict[str, Any], ManifestItem] | None:
    label = f"items[{index}]"
    item_map = require_mapping(item, label, errors)
    if not item_map:
        return None

    item_id = require_string(item_map.get("id"), f"{label}.id", errors)
    relative_path = require_string(
        item_map.get("relative_path"), f"{label}.relative_path", errors
    )
    if relative_path and not is_safe_relative_path(relative_path):
        errors.append(f"{label}.relative_path must be a safe relative path")
    pending_derived_output = (
        allow_pending_derived_output and item_map.get("media_class") == "derived_real"
    )
    if pending_derived_output and item_map.get("sha256") in (None, ""):
        sha256 = ""
    else:
        sha256 = normalize_sha256(
            require_string(item_map.get("sha256"), f"{label}.sha256", errors),
            f"{label}.sha256",
            errors,
        )
    if pending_derived_output and item_map.get("byte_size") in (None, 0):
        byte_size = 0
    elif item_map.get("media_class") == "negative":
        byte_size = require_non_negative_integer(
            item_map.get("byte_size"), f"{label}.byte_size", errors
        )
    else:
        byte_size = require_positive_integer(
            item_map.get("byte_size"), f"{label}.byte_size", errors
        )
    return item_map, ManifestItem(
        index=index,
        item_id=item_id,
        relative_path=relative_path,
        sha256=sha256,
        byte_size=byte_size,
    )


def validate_derived_item(
    item_map: dict[str, Any],
    manifest_item: ManifestItem,
    errors: list[str],
    *,
    allow_pending_derived_output: bool,
) -> DerivedItem | None:
    index = manifest_item.index
    label = f"items[{index}]"
    if item_map.get("media_class") != "derived_real":
        return None

    required_value = item_map.get("required", True)
    required = require_bool(required_value, f"{label}.required", errors)
    required = True if required is None else required

    derived_from = require_mapping(
        item_map.get("derived_from"), f"{label}.derived_from", errors
    )
    source_item_id = require_string(
        derived_from.get("item_id"), f"{label}.derived_from.item_id", errors
    )
    source_relative_path = require_string(
        derived_from.get("relative_path"), f"{label}.derived_from.relative_path", errors
    )
    if source_relative_path and not is_safe_relative_path(source_relative_path):
        errors.append(
            f"{label}.derived_from.relative_path must be a safe relative path"
        )
    source_sha256 = normalize_sha256(
        require_string(
            derived_from.get("sha256"), f"{label}.derived_from.sha256", errors
        ),
        f"{label}.derived_from.sha256",
        errors,
    )

    conversion = require_mapping(
        item_map.get("conversion"), f"{label}.conversion", errors
    )
    available_value = conversion.get("available", True)
    available = require_bool(available_value, f"{label}.conversion.available", errors)
    available = True if available is None else available
    decode_verification: tuple[str, ...] = ()
    if available or "decode_verification" in conversion:
        decode_verification = validate_decode_verification(
            conversion.get("decode_verification"),
            f"{label}.conversion.decode_verification",
            errors,
        )
    structural_verification = validate_structural_verification(
        conversion.get("structural_verification"),
        f"{label}.conversion.structural_verification",
        errors,
    )
    if (
        item_map.get("kind") == "animated_image"
        and item_map.get("format") == "webp"
        and structural_verification is None
    ):
        errors.append(
            f"{label}.conversion.structural_verification is required for derived animated WebP output"
        )
    unavailable_reason = ""
    if not available:
        unavailable_reason = require_string(
            conversion.get("unavailable_reason"),
            f"{label}.conversion.unavailable_reason",
            errors,
        )
        return DerivedItem(
            index=manifest_item.index,
            item_id=manifest_item.item_id,
            relative_path=manifest_item.relative_path,
            output_sha256=manifest_item.sha256,
            output_byte_size=manifest_item.byte_size,
            source_item_id=source_item_id,
            source_relative_path=source_relative_path,
            source_sha256=source_sha256,
            source_byte_size=0,
            required=required,
            available=False,
            unavailable_reason=unavailable_reason,
            reason="",
            tool="",
            tool_version="",
            command=(),
            requires_network=False,
            decode_verification=decode_verification,
            structural_verification=structural_verification,
        )

    reason = require_string(
        conversion.get("reason"), f"{label}.conversion.reason", errors
    )
    tool = require_string(conversion.get("tool"), f"{label}.conversion.tool", errors)
    if conversion.get("tool_version") in (None, ""):
        if allow_pending_derived_output:
            tool_version = ""
        else:
            tool_version = require_string(
                conversion.get("tool_version"),
                f"{label}.conversion.tool_version",
                errors,
            )
    else:
        tool_version = require_string(
            conversion.get("tool_version"), f"{label}.conversion.tool_version", errors
        )
    requires_network_value = conversion.get("requires_network", False)
    requires_network = require_bool(
        requires_network_value, f"{label}.conversion.requires_network", errors
    )
    requires_network = False if requires_network is None else requires_network
    command = validate_command(
        conversion.get("command"), f"{label}.conversion.command", errors
    )
    if tool and command:
        normalized_tool = normalize_executable(tool)
        normalized_executable = normalize_executable(command[0])
        if normalized_tool != normalized_executable:
            errors.append(
                f"{label}.conversion.tool must match command executable {command[0]!r}"
            )

    return DerivedItem(
        index=manifest_item.index,
        item_id=manifest_item.item_id,
        relative_path=manifest_item.relative_path,
        output_sha256=manifest_item.sha256,
        output_byte_size=manifest_item.byte_size,
        source_item_id=source_item_id,
        source_relative_path=source_relative_path,
        source_sha256=source_sha256,
        source_byte_size=0,
        required=required,
        available=True,
        unavailable_reason="",
        reason=reason,
        tool=tool,
        tool_version=tool_version,
        command=command,
        requires_network=requires_network,
        decode_verification=decode_verification,
        structural_verification=structural_verification,
    )


def validate_manifest(
    payload: dict[str, Any],
    profile: str,
    *,
    allow_pending_derived_output: bool = False,
) -> tuple[list[DerivedItem], list[str]]:
    errors: list[str] = []
    schema_version = payload.get("schema_version")
    if isinstance(schema_version, bool) or schema_version != 1:
        errors.append("schema_version must be 1")
    corpus_id = payload.get("corpus_id")
    if corpus_id is not None and corpus_id != profile:
        errors.append(f"corpus_id must match --profile {profile}")

    raw_items = require_list(payload.get("items"), "items", errors)
    derived_items: list[DerivedItem] = []
    manifest_items: list[tuple[dict[str, Any], ManifestItem]] = []
    items_by_id: dict[str, ManifestItem] = {}
    paths_by_exact: dict[str, ManifestItem] = {}
    paths_by_casefold: dict[str, ManifestItem] = {}
    for index, raw_item in enumerate(raw_items):
        parsed_item = validate_manifest_item(
            raw_item,
            index,
            errors,
            allow_pending_derived_output=allow_pending_derived_output,
        )
        if parsed_item is None:
            continue
        item_map, manifest_item = parsed_item
        manifest_items.append(parsed_item)
        if manifest_item.item_id:
            existing = items_by_id.get(manifest_item.item_id)
            if existing is not None:
                errors.append(
                    f"items[{index}].id duplicates items[{existing.index}].id {manifest_item.item_id}"
                )
            else:
                items_by_id[manifest_item.item_id] = manifest_item
        if manifest_item.relative_path:
            existing_path = paths_by_exact.get(manifest_item.relative_path)
            if existing_path is not None:
                errors.append(
                    f"items[{index}].relative_path duplicates items[{existing_path.index}].relative_path {manifest_item.relative_path}"
                )
            else:
                paths_by_exact[manifest_item.relative_path] = manifest_item
            casefolded_path = manifest_item.relative_path.casefold()
            existing_casefold = paths_by_casefold.get(casefolded_path)
            if (
                existing_casefold is not None
                and existing_casefold.relative_path != manifest_item.relative_path
            ):
                errors.append(
                    f"items[{index}].relative_path case-insensitive collision with "
                    f"items[{existing_casefold.index}].relative_path {existing_casefold.relative_path}"
                )
            elif existing_casefold is None:
                paths_by_casefold[casefolded_path] = manifest_item

    for item_map, manifest_item in manifest_items:
        item = validate_derived_item(
            item_map,
            manifest_item,
            errors,
            allow_pending_derived_output=allow_pending_derived_output,
        )
        if item is None:
            continue
        source_item = items_by_id.get(item.source_item_id)
        if item.source_item_id and item.item_id and item.source_item_id == item.item_id:
            errors.append(
                f"items[{manifest_item.index}].derived_from.item_id must reference a different manifest item"
            )
        elif item.source_item_id and source_item is None:
            errors.append(
                f"items[{manifest_item.index}].derived_from.item_id does not reference a manifest item: {item.source_item_id}"
            )
        elif source_item is not None:
            if (
                item.source_relative_path
                and item.source_relative_path != source_item.relative_path
            ):
                errors.append(
                    f"items[{manifest_item.index}].derived_from.relative_path must match "
                    f"items[{source_item.index}].relative_path {source_item.relative_path}"
                )
            if item.source_sha256 and item.source_sha256 != source_item.sha256:
                errors.append(
                    f"items[{manifest_item.index}].derived_from.sha256 must match "
                    f"items[{source_item.index}].sha256 {source_item.sha256}"
                )
            item = replace(item, source_byte_size=source_item.byte_size)
        if (
            item.relative_path
            and item.source_relative_path
            and item.relative_path == item.source_relative_path
        ):
            errors.append(
                f"items[{manifest_item.index}].relative_path must differ from derived_from.relative_path"
            )
        derived_items.append(item)
    return derived_items, errors


def expanded_command(
    command: tuple[str, ...], source_path: Path, output_path: Path
) -> list[str]:
    source = str(source_path)
    output = str(output_path)
    return [
        arg.replace("{source}", source).replace("{output}", output) for arg in command
    ]


def command_executable_missing(command: list[str]) -> str | None:
    return media_tools.command_executable_missing(command)


def stable_tool_environment() -> dict[str, str]:
    return media_tools.stable_tool_environment()


def version_command(executable: str) -> list[str]:
    return media_tools.version_command(executable)


def parse_tool_version(executable: str, output: str) -> str:
    return media_tools.parse_executable_version(executable, output)


def capture_tool_version(command: tuple[str, ...], timeout: int) -> str:
    if not command:
        raise RuntimeError("conversion command is empty")
    return media_tools.capture_executable_version(command[0], timeout)


def run_materialization_command(
    item: DerivedItem,
    source_path: Path,
    output_path: Path,
    timeout: int,
    *,
    update_manifest: bool,
) -> ItemAction:
    output_path.parent.mkdir(parents=True, exist_ok=True)
    existed_before = output_path.exists()
    tool_version = (
        capture_tool_version(item.command, timeout)
        if update_manifest
        else item.tool_version
    )
    with tempfile.TemporaryDirectory(
        prefix=f".{output_path.name}.", dir=str(output_path.parent)
    ) as temp_dir:
        temp_path = Path(temp_dir) / output_path.name
        command = expanded_command(item.command, source_path, temp_path)
        missing_executable = command_executable_missing(command)
        if missing_executable:
            raise RuntimeError(
                f"items[{item.index}] conversion tool is unavailable for item_id={item.item_id}: {missing_executable}"
            )
        result = subprocess.run(
            command,
            check=False,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            timeout=timeout,
            env=stable_tool_environment(),
        )
        if result.returncode != 0:
            stderr = result.stderr.strip()
            stdout = result.stdout.strip()
            detail = stderr or stdout or f"exit code {result.returncode}"
            raise RuntimeError(
                f"items[{item.index}] conversion failed for item_id={item.item_id}: {detail}"
            )
        if temp_path.suffix.casefold() == ".mkv":
            normalize_matroska_determinism(temp_path, item.index)
        actual_sha256 = sha256_file(temp_path)
        actual_byte_size = temp_path.stat().st_size
        if not update_manifest:
            verify_file(
                temp_path,
                item.output_sha256,
                item.output_byte_size,
                f"items[{item.index}] derived output",
            )
        if item.decode_verification:
            run_decode_verification(item, temp_path, timeout)
        if item.structural_verification is not None:
            run_structural_verification(item, temp_path)
        repaired = existed_before and not file_matches(
            output_path, actual_sha256, actual_byte_size
        )
        temp_path.replace(output_path)
        verify_replaced_file(
            output_path, actual_byte_size, f"items[{item.index}] derived output"
        )
        return ItemAction(
            action="materialized",
            repaired=repaired,
            output_sha256=actual_sha256,
            output_byte_size=actual_byte_size,
            tool_version=tool_version,
            decoder_verified=bool(item.decode_verification),
            structural_verified=item.structural_verification is not None,
        )


def normalize_matroska_determinism(path: Path, item_index: int) -> None:
    with path.open("rb") as handle:
        data = handle.read(MATROSKA_NORMALIZATION_READ_LIMIT)
    cluster_offset = find_matroska_element_offset(
        data, 0, len(data), MATROSKA_CLUSTER_ID, item_index
    )
    if cluster_offset is None:
        if len(data) >= MATROSKA_NORMALIZATION_READ_LIMIT:
            raise RuntimeError(
                f"items[{item_index}] Matroska normalization could not locate the first Cluster element "
                f"within {MATROSKA_NORMALIZATION_READ_LIMIT} bytes"
            )
        raise RuntimeError(
            f"items[{item_index}] Matroska normalization could not locate the first Cluster element"
        )
    header_limit = cluster_offset
    normalized = bytearray(data[:header_limit])
    normalized_counts: dict[str, int] = {
        name: 0 for name, _, _ in MATROSKA_UID_ELEMENTS.values()
    }
    normalize_matroska_elements(
        data, normalized, 0, header_limit, normalized_counts, item_index
    )

    missing = [
        name
        for name in ("SegmentUID", "TrackUID")
        if normalized_counts.get(name, 0) == 0
    ]
    if missing:
        raise RuntimeError(
            f"items[{item_index}] Matroska normalization could not locate required UID elements: {missing}"
        )
    with path.open("r+b") as handle:
        handle.write(normalized)


def find_matroska_element_offset(
    data: bytes, start: int, limit: int, target_id: bytes, item_index: int
) -> int | None:
    offset = start
    while offset < limit:
        element_id, id_length = parse_ebml_element_id(data, offset, limit, item_index)
        size_offset = offset + id_length
        size_length, payload_size = parse_ebml_size(
            data, size_offset, limit, item_index
        )
        payload_offset = size_offset + size_length
        if element_id == target_id:
            return offset
        if payload_size is None:
            payload_end = limit
        else:
            payload_end = payload_offset + payload_size
            if payload_end > limit:
                if element_id not in MATROSKA_CONTAINER_IDS:
                    raise RuntimeError(
                        f"items[{item_index}] Matroska element {element_id.hex()} extends beyond normalization boundary "
                        f"at byte limit {limit}"
                    )
                payload_end = limit
        if element_id in MATROSKA_CONTAINER_IDS:
            nested_offset = find_matroska_element_offset(
                data, payload_offset, payload_end, target_id, item_index
            )
            if nested_offset is not None:
                return nested_offset
        if payload_end <= offset:
            raise RuntimeError(
                f"items[{item_index}] Matroska parser did not advance at offset {offset}"
            )
        offset = payload_end
    return None


def normalize_matroska_elements(
    data: bytes,
    normalized: bytearray,
    start: int,
    limit: int,
    normalized_counts: dict[str, int],
    item_index: int,
) -> None:
    offset = start
    while offset < limit:
        element_id, id_length = parse_ebml_element_id(data, offset, limit, item_index)
        size_offset = offset + id_length
        size_length, payload_size = parse_ebml_size(
            data, size_offset, limit, item_index
        )
        payload_offset = size_offset + size_length
        if payload_size is None:
            payload_end = limit
        else:
            payload_end = payload_offset + payload_size
            if payload_end > limit:
                if element_id not in MATROSKA_CONTAINER_IDS:
                    raise RuntimeError(
                        f"items[{item_index}] Matroska element {element_id.hex()} extends beyond normalization boundary"
                    )
                payload_end = limit

        if element_id == MATROSKA_CRC32_ID:
            raise RuntimeError(
                f"items[{item_index}] Matroska normalization requires CRC-free output; "
                "add -write_crc32 0 to the mkv conversion command"
            )

        uid_metadata = MATROSKA_UID_ELEMENTS.get(element_id)
        if uid_metadata is not None:
            element_name, min_size, max_size = uid_metadata
            payload_length = payload_end - payload_offset
            if payload_length < min_size or payload_length > max_size:
                raise RuntimeError(
                    f"items[{item_index}] Matroska {element_name} payload has unsupported size {payload_length}"
                )
            normalized[payload_offset:payload_end] = b"\x00" * payload_length
            normalized_counts[element_name] += 1
        elif element_id in MATROSKA_CONTAINER_IDS:
            normalize_matroska_elements(
                data,
                normalized,
                payload_offset,
                payload_end,
                normalized_counts,
                item_index,
            )

        if payload_end <= offset:
            raise RuntimeError(
                f"items[{item_index}] Matroska parser did not advance at offset {offset}"
            )
        offset = payload_end


def parse_ebml_element_id(
    data: bytes, offset: int, limit: int, item_index: int
) -> tuple[bytes, int]:
    if offset >= limit:
        raise RuntimeError(
            f"items[{item_index}] Matroska element id is missing at offset {offset}"
        )
    first_byte = data[offset]
    for marker in (0x80, 0x40, 0x20, 0x10):
        if first_byte & marker:
            id_length = {0x80: 1, 0x40: 2, 0x20: 3, 0x10: 4}[marker]
            end = offset + id_length
            if end > limit:
                raise RuntimeError(
                    f"items[{item_index}] Matroska element id extends beyond normalization boundary"
                )
            return data[offset:end], id_length
    raise RuntimeError(
        f"items[{item_index}] Matroska element id has invalid leading byte at offset {offset}"
    )


def parse_ebml_size(
    data: bytes, offset: int, limit: int, item_index: int
) -> tuple[int, int | None]:
    if offset >= limit:
        raise RuntimeError(
            f"items[{item_index}] Matroska element size is missing at offset {offset}"
        )
    first_byte = data[offset]
    for size_length in range(1, 9):
        marker = 1 << (8 - size_length)
        if first_byte & marker:
            end = offset + size_length
            if end > limit:
                raise RuntimeError(
                    f"items[{item_index}] Matroska element size extends beyond normalization boundary"
                )
            value = first_byte & (marker - 1)
            for byte in data[offset + 1 : end]:
                value = (value << 8) | byte
            if value == (1 << (7 * size_length)) - 1:
                return size_length, None
            return size_length, value
    raise RuntimeError(
        f"items[{item_index}] Matroska element size has invalid leading byte at offset {offset}"
    )


def run_decode_verification(item: DerivedItem, output_path: Path, timeout: int) -> None:
    if not item.decode_verification:
        return
    command = [
        arg.replace("{output}", str(output_path)) for arg in item.decode_verification
    ]
    missing_executable = command_executable_missing(command)
    if missing_executable:
        raise RuntimeError(
            f"items[{item.index}] decoder verification tool is unavailable for item_id={item.item_id}: {missing_executable}"
        )
    result = subprocess.run(
        command,
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        timeout=timeout,
        env=stable_tool_environment(),
    )
    if result.returncode != 0:
        stderr = result.stderr.strip()
        stdout = result.stdout.strip()
        detail = stderr or stdout or f"exit code {result.returncode}"
        raise RuntimeError(
            f"items[{item.index}] decoder verification failed for item_id={item.item_id}: {detail}"
        )


def run_structural_verification(item: DerivedItem, output_path: Path) -> None:
    verification = item.structural_verification
    if verification is None:
        return
    try:
        if (
            verification.verification_type
            == WEBP_ANIMATION_STRUCTURAL_VERIFICATION_TYPE
        ):
            verify_webp_animation_structure(output_path, verification)
        else:
            raise ValueError(
                f"unsupported structural verification type {verification.verification_type!r}"
            )
    except (OSError, ValueError) as exc:
        raise RuntimeError(
            f"items[{item.index}] structural verification failed for item_id={item.item_id}: {exc}"
        ) from exc


def verify_webp_animation_structure(
    path: Path, verification: StructuralVerification
) -> None:
    file_size = path.stat().st_size
    with path.open("rb") as handle:
        header = handle.read(12)
        if (
            len(header) < 12
            or header[:4] != WEBP_RIFF_HEADER
            or header[8:12] != WEBP_FORM_TYPE
        ):
            raise ValueError("WebP RIFF header is missing")
        riff_size = int.from_bytes(header[4:8], byteorder="little")
        riff_end = riff_size + 8
        if riff_end != file_size:
            raise ValueError(
                f"RIFF size {riff_size} does not match file size {file_size}"
            )

        chunk_counts: dict[bytes, int] = {}
        vp8x_flags: int | None = None
        offset = 12
        while offset < riff_end:
            if offset + 8 > riff_end:
                raise ValueError(f"truncated WebP chunk header at byte offset {offset}")
            handle.seek(offset)
            chunk_header = handle.read(8)
            if len(chunk_header) != 8:
                raise ValueError(f"truncated WebP chunk header at byte offset {offset}")
            chunk_id = chunk_header[:4]
            chunk_size = int.from_bytes(chunk_header[4:8], byteorder="little")
            payload_offset = offset + 8
            payload_end = payload_offset + chunk_size
            if payload_end > riff_end:
                raise ValueError(
                    f"WebP chunk {chunk_id!r} extends beyond RIFF boundary"
                )
            chunk_counts[chunk_id] = chunk_counts.get(chunk_id, 0) + 1
            if chunk_id == WEBP_VP8X_CHUNK:
                if chunk_size != 10:
                    raise ValueError(
                        f"VP8X chunk payload must be exactly 10 bytes, got {chunk_size}"
                    )
                flag_byte = handle.read(1)
                if len(flag_byte) != 1:
                    raise ValueError("VP8X chunk payload is truncated")
                vp8x_flags = flag_byte[0]
            if chunk_size % 2:
                if payload_end >= riff_end:
                    raise ValueError(
                        f"WebP chunk {chunk_id!r} is missing required padding byte"
                    )
                handle.seek(payload_end)
                padding = handle.read(1)
                if len(padding) != 1:
                    raise ValueError(
                        f"WebP chunk {chunk_id!r} is missing required padding byte"
                    )
                if padding != b"\x00":
                    raise ValueError(
                        f"WebP chunk {chunk_id!r} has non-zero padding byte"
                    )
                offset = payload_end + 1
            else:
                offset = payload_end

    if vp8x_flags is None:
        raise ValueError("VP8X chunk is required for animated WebP output")
    if verification.requires_vp8x_animation_flag and not (
        vp8x_flags & WEBP_VP8X_ANIMATION_FLAG
    ):
        raise ValueError("VP8X animation flag is not set")
    if verification.requires_anim_chunk and chunk_counts.get(WEBP_ANIM_CHUNK, 0) < 1:
        raise ValueError("ANIM chunk is required for animated WebP output")
    anmf_frames = chunk_counts.get(WEBP_ANMF_CHUNK, 0)
    if anmf_frames < verification.min_anmf_frames:
        raise ValueError(
            f"expected at least {verification.min_anmf_frames} ANMF frames, found {anmf_frames}"
        )


def process_item(
    item: DerivedItem,
    corpus_dir: Path,
    dry_run: bool,
    timeout: int,
    *,
    update_manifest: bool,
) -> ItemAction:
    if not item.available:
        if item.required:
            raise RuntimeError(
                f"items[{item.index}] required derived media is unavailable for item_id={item.item_id}: {item.unavailable_reason}"
            )
        return ItemAction(action="unavailable")
    if item.requires_network and env_flag_enabled("MINNEX_DISABLE_NETWORK"):
        raise RuntimeError(
            f"MINNEX_DISABLE_NETWORK is enabled; refusing network conversion for items[{item.index}] item_id={item.item_id}"
        )

    source_path = resolve_under(
        corpus_dir,
        item.source_relative_path,
        f"items[{item.index}].derived_from.relative_path",
    )
    output_path = resolve_under(
        corpus_dir, item.relative_path, f"items[{item.index}].relative_path"
    )
    if not source_path.is_file() and not item.required:
        return ItemAction(action="unavailable")
    if dry_run:
        if not source_path.exists():
            return ItemAction(action="unavailable")
        verify_file(
            source_path,
            item.source_sha256,
            item.source_byte_size,
            f"items[{item.index}] source",
        )
        if file_matches(output_path, item.output_sha256, item.output_byte_size):
            return ItemAction(action="skipped")
        return ItemAction(action="planned", repaired=output_path.exists())

    verify_file(
        source_path,
        item.source_sha256,
        item.source_byte_size,
        f"items[{item.index}] source",
    )

    if not update_manifest and file_matches(
        output_path, item.output_sha256, item.output_byte_size
    ):
        if item.decode_verification:
            run_decode_verification(item, output_path, timeout)
        if item.structural_verification is not None:
            run_structural_verification(item, output_path)
        return ItemAction(
            action="skipped",
            decoder_verified=bool(item.decode_verification),
            structural_verified=item.structural_verification is not None,
        )
    return run_materialization_command(
        item, source_path, output_path, timeout, update_manifest=update_manifest
    )


def stamp_manifest_item(
    payload: dict[str, Any], item: DerivedItem, action: ItemAction
) -> bool:
    raw_items = payload.get("items")
    if not isinstance(raw_items, list) or item.index >= len(raw_items):
        raise ManifestValidationError(
            f"items[{item.index}] is unavailable for manifest stamping"
        )
    raw_item = raw_items[item.index]
    if not isinstance(raw_item, dict):
        raise ManifestValidationError(
            f"items[{item.index}] must be an object for manifest stamping"
        )
    conversion = raw_item.get("conversion")
    if not isinstance(conversion, dict):
        raise ManifestValidationError(
            f"items[{item.index}].conversion must be an object for manifest stamping"
        )
    changed = (
        raw_item.get("sha256") != action.output_sha256
        or raw_item.get("byte_size") != action.output_byte_size
        or conversion.get("tool_version") != action.tool_version
    )
    raw_item["sha256"] = action.output_sha256
    raw_item["byte_size"] = action.output_byte_size
    conversion["tool_version"] = action.tool_version
    return changed


def write_json_if_changed(path: Path, payload: dict[str, Any]) -> bool:
    rendered = json.dumps(payload, indent=2, sort_keys=True) + "\n"
    if path.exists() and path.read_text(encoding="utf-8") == rendered:
        return False
    path.write_text(rendered, encoding="utf-8")
    return True


def update_setup_state(
    corpus_dir: Path, result: MaterializationResult, total: int
) -> None:
    state_path = corpus_dir / ".setup-state.json"
    if not state_path.is_file():
        return
    try:
        state = load_manifest(state_path)
    except ManifestValidationError as exc:
        print(f"Warning: unable to update {state_path}: {exc}", file=sys.stderr)
        return
    state["derived_media"] = {
        "declared": total,
        "materialized": result.materialized,
        "manifest_updates": result.manifest_updates,
        "repaired": result.repaired,
        "skipped": result.skipped,
        "unavailable": result.unavailable,
        "decoder_verified": result.decoder_verified,
        "structural_verified": result.structural_verified,
    }
    pending_steps = state.get("pending_steps")
    if isinstance(pending_steps, list):
        state["pending_steps"] = [
            step for step in pending_steps if step != "derived_media_materialization"
        ]
    try:
        write_json_if_changed(state_path, state)
    except OSError as exc:
        print(f"Warning: unable to update {state_path}: {exc}", file=sys.stderr)


def summarize_result(result: MaterializationResult, total: int, dry_run: bool) -> None:
    prefix = (
        "Derived media dry-run complete"
        if dry_run
        else "Derived media materialization complete"
    )
    if dry_run:
        print(
            f"{prefix}: {total} declared, "
            f"{result.skipped} already valid, "
            f"{result.planned} planned, "
            f"{result.needs_repair} would repair, "
            f"{result.unavailable} unavailable."
        )
        return
    print(
        f"{prefix}: {total} declared, "
        f"{result.materialized} materialized, "
        f"{result.repaired} repaired, "
        f"{result.skipped} already valid, "
        f"{result.manifest_updates} manifest updates, "
        f"{result.unavailable} unavailable, "
        f"{result.decoder_verified} decoder verified, "
        f"{result.structural_verified} structural verified."
    )


def main() -> int:
    args = parse_args()
    if args.timeout <= 0:
        print("--timeout must be a positive integer", file=sys.stderr)
        return 2
    if args.update_manifest and args.dry_run:
        print("--update-manifest cannot be combined with --dry-run", file=sys.stderr)
        return 2

    manifest_path = args.manifest if args.manifest else default_manifest(args.profile)
    explicit_manifest = args.manifest is not None
    if not manifest_path.is_file():
        if explicit_manifest:
            print(f"Derived media manifest not found: {manifest_path}", file=sys.stderr)
            return 1
        print(
            f"No derived media manifest found for profile {args.profile}: {manifest_path}"
        )
        print("No derived_real items declared; nothing to materialize.")
        return 0

    try:
        payload = load_manifest(manifest_path)
    except ManifestValidationError as exc:
        print(f"Derived media manifest validation failed: {exc}", file=sys.stderr)
        return 1
    derived_items, errors = validate_manifest(
        payload, args.profile, allow_pending_derived_output=args.update_manifest
    )
    if errors:
        print("Derived media manifest validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1

    try:
        media_tools.require_media_tools(
            media_tools.tool_names_from_manifest(payload),
            context=f"{args.profile} derived media materialization",
            timeout=args.timeout,
        )
    except media_tools.MediaToolError as exc:
        print(str(exc), file=sys.stderr)
        return 1

    corpus_dir = args.corpus_root.resolve() / args.profile
    if not derived_items:
        print(
            f"No derived_real items declared in {manifest_path}; nothing to materialize."
        )
        return 0

    result = MaterializationResult()
    try:
        for item in derived_items:
            action = process_item(
                item,
                corpus_dir,
                args.dry_run,
                args.timeout,
                update_manifest=args.update_manifest,
            )
            if action.action == "skipped":
                result = result.with_delta(
                    skipped=1,
                    decoder_verified=1 if action.decoder_verified else 0,
                    structural_verified=1 if action.structural_verified else 0,
                )
            elif action.action == "planned":
                result = result.with_delta(
                    planned=1, needs_repair=1 if action.repaired else 0
                )
            elif action.action == "unavailable":
                result = result.with_delta(unavailable=1)
            else:
                if args.update_manifest:
                    if stamp_manifest_item(payload, item, action):
                        result = result.with_delta(manifest_updates=1)
                if action.repaired:
                    result = result.with_delta(
                        repaired=1,
                        decoder_verified=1 if action.decoder_verified else 0,
                        structural_verified=1 if action.structural_verified else 0,
                    )
                else:
                    result = result.with_delta(
                        materialized=1,
                        decoder_verified=1 if action.decoder_verified else 0,
                        structural_verified=1 if action.structural_verified else 0,
                    )
    except (
        OSError,
        ManifestValidationError,
        RuntimeError,
        ValueError,
        subprocess.TimeoutExpired,
    ) as exc:
        print(f"Derived media materialization failed: {exc}", file=sys.stderr)
        return 1

    if not args.dry_run:
        if args.update_manifest:
            _, stamped_errors = validate_manifest(payload, args.profile)
            if stamped_errors:
                print(
                    "Derived media manifest stamping produced an invalid manifest:",
                    file=sys.stderr,
                )
                for error in stamped_errors:
                    print(f"- {error}", file=sys.stderr)
                return 1
            try:
                write_json_if_changed(manifest_path, payload)
            except OSError as exc:
                print(
                    f"Derived media materialization failed: unable to write {manifest_path}: {exc}",
                    file=sys.stderr,
                )
                return 1
        update_setup_state(corpus_dir, result, len(derived_items))
    summarize_result(result, len(derived_items), args.dry_run)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
