#!/usr/bin/env python3
"""Validate corpus completeness against the checked-in media format contract."""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import re
import sys
from collections import Counter
from pathlib import Path
from types import ModuleType
from typing import Any


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_CONTRACT = ROOT / "testdata" / "manifests" / "format-coverage.json"
DEFAULT_SCHEMA = ROOT / "testdata" / "manifests" / "format-coverage.schema.json"
DEFAULT_CORPUS_ROOT = ROOT / "testdata" / "corpora"
HASH_CHUNK_SIZE = 1024 * 1024
MAX_REPORTED_ERRORS = 80
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")


STATE_LABELS = {
    "covered_native_real": "native-real",
    "covered_derived_real": "derived-real",
    "covered_negative_only": "negative-only",
    "blocked_external_source": "gated",
    "missing": "missing",
}
POSITIVE_STATES = {"covered_native_real", "covered_derived_real"}
SOURCE_REQUIRED_FIELDS = ("dataset", "license", "attribution", "citation_key", "redistribution")
DERIVED_FROM_REQUIRED_FIELDS = ("item_id", "relative_path", "sha256")
CONVERSION_REQUIRED_FIELDS = ("reason", "tool", "tool_version", "command", "decode_verification")


class CompletenessValidationError(Exception):
    pass


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Validate corpus completeness against checked-in manifests and materialized files.")
    parser.add_argument("--schema", type=Path, default=DEFAULT_SCHEMA, help="Format coverage schema JSON file.")
    parser.add_argument("--contract", type=Path, default=DEFAULT_CONTRACT, help="media format coverage contract JSON file.")
    parser.add_argument(
        "--corpus-root",
        type=Path,
        default=DEFAULT_CORPUS_ROOT,
        help="Directory containing materialized corpus profile directories.",
    )
    parser.add_argument(
        "--require-materialized-profile",
        action="append",
        default=[],
        metavar="PROFILE",
        help="Require a profile to have a materialized .setup-state.json before validation can pass. May be repeated.",
    )
    parser.add_argument(
        "--check-existing-materialized",
        action="store_true",
        help="Hash-check every existing profile whose .setup-state.json says it is fully materialized.",
    )
    parser.add_argument("--no-report", action="store_true", help="Suppress the human-readable completeness report.")
    return parser.parse_args()


def load_module(name: str, path: Path) -> ModuleType:
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise CompletenessValidationError(f"Unable to load {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


def reject_json_constant(value: str) -> None:
    raise CompletenessValidationError(f"Invalid JSON numeric constant: {value}")


def load_json_object(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload: Any = json.load(handle, parse_constant=reject_json_constant)
    except OSError as exc:
        raise CompletenessValidationError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise CompletenessValidationError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise CompletenessValidationError(f"{path} must contain a JSON object")
    return payload


def safe_child_path(root: Path, relative_path: str, label: str) -> Path:
    if (
        relative_path.startswith("/")
        or "\\" in relative_path
        or "//" in relative_path
        or relative_path.endswith("/")
        or any(part in {"", ".", ".."} for part in relative_path.split("/"))
    ):
        raise CompletenessValidationError(f"{label} must be a safe relative path: {relative_path!r}")
    resolved_root = root.resolve()
    path = (resolved_root / relative_path).resolve()
    try:
        path.relative_to(resolved_root)
    except ValueError as exc:
        raise CompletenessValidationError(f"{label} escapes {resolved_root}: {path}") from exc
    return path


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(HASH_CHUNK_SIZE), b""):
            digest.update(chunk)
    return digest.hexdigest()


def validate_contract_with_existing_validator(schema_path: Path, contract_path: Path) -> tuple[Any, dict[str, Any], list[str]]:
    validator = load_module("validate_format_coverage", ROOT / "scripts" / "testdata" / "validate-format-coverage.py")
    schema = load_json_object(schema_path)
    contract = load_json_object(contract_path)
    validator.schema_validation.validate_supported_schema_keywords(schema)
    errors = validator.validate_schema(schema)
    errors.extend(validator.validate_contract(contract_path, contract, schema, False))
    return validator, contract, errors


def materialized_profiles(corpus_root: Path) -> tuple[dict[str, dict[str, Any]], dict[str, str]]:
    materialized: dict[str, dict[str, Any]] = {}
    skipped: dict[str, str] = {}
    if not corpus_root.exists():
        return materialized, skipped
    if not corpus_root.is_dir():
        raise CompletenessValidationError(f"--corpus-root must be a directory: {corpus_root}")
    for profile_dir in sorted(path for path in corpus_root.iterdir() if path.is_dir()):
        state_path = profile_dir / ".setup-state.json"
        if not state_path.is_file():
            continue
        try:
            state = load_json_object(state_path)
        except CompletenessValidationError as exc:
            skipped[profile_dir.name] = str(exc)
            continue
        profile = state.get("profile")
        if profile != profile_dir.name:
            skipped[profile_dir.name] = f"state profile {profile!r} does not match directory name"
            continue
        status = state.get("status")
        pending_steps = state.get("pending_steps")
        if status == "materialized" and pending_steps == []:
            materialized[profile_dir.name] = state
        else:
            skipped[profile_dir.name] = f"status={status!r}, pending_steps={pending_steps!r}"
    return materialized, skipped


def evidence_manifest_path(evidence: dict[str, Any], label: str) -> Path | None:
    manifest = evidence.get("manifest")
    if not isinstance(manifest, str) or not manifest:
        return None
    return safe_child_path(ROOT, manifest, label)


def load_manifest_items(manifest_path: Path, cache: dict[Path, dict[str, dict[str, Any]]]) -> dict[str, dict[str, Any]]:
    if manifest_path in cache:
        return cache[manifest_path]
    payload = load_json_object(manifest_path)
    raw_items = payload.get("items")
    if not isinstance(raw_items, list):
        raise CompletenessValidationError(f"{manifest_path}: items must be a list")
    items = {item["id"]: item for item in raw_items if isinstance(item, dict) and isinstance(item.get("id"), str)}
    cache[manifest_path] = items
    return items


def validate_positive_evidence(contract: dict[str, Any], corpus_root: Path, materialized: dict[str, dict[str, Any]]) -> tuple[int, int, list[str]]:
    errors: list[str] = []
    manifest_cache: dict[Path, dict[str, dict[str, Any]]] = {}
    positive_rows = 0
    materialized_items_checked = 0
    coverage = contract.get("coverage")
    if not isinstance(coverage, dict):
        return positive_rows, materialized_items_checked, ["coverage must be an object"]

    for extension, entry in sorted(coverage.items()):
        if not isinstance(entry, dict) or entry.get("state") not in POSITIVE_STATES:
            continue
        positive_rows += 1
        state = entry["state"]
        evidence = entry.get("evidence")
        if not isinstance(evidence, dict):
            errors.append(f"coverage[{extension}].evidence must be an object for positive coverage")
            continue
        try:
            manifest_path = evidence_manifest_path(evidence, f"coverage[{extension}].evidence.manifest")
        except CompletenessValidationError as exc:
            errors.append(str(exc))
            manifest_path = None
        item_ids = evidence.get("item_ids")
        profile = evidence.get("profile")
        if manifest_path is None:
            errors.append(f"coverage[{extension}].evidence.manifest is required for positive coverage")
        if not isinstance(item_ids, list) or not item_ids:
            errors.append(f"coverage[{extension}].evidence.item_ids must be a non-empty list for positive coverage")
        if not isinstance(profile, str) or not profile.strip():
            errors.append(f"coverage[{extension}].evidence.profile is required for positive coverage")
        if manifest_path is None or not isinstance(item_ids, list) or not item_ids:
            continue
        try:
            items = load_manifest_items(manifest_path, manifest_cache)
        except CompletenessValidationError as exc:
            errors.append(str(exc))
            continue
        for raw_item_id in item_ids:
            if not isinstance(raw_item_id, str):
                errors.append(f"coverage[{extension}].evidence.item_ids entries must be strings")
                continue
            label = f"coverage[{extension}].evidence.item_ids {raw_item_id!r}"
            item = items.get(raw_item_id)
            if item is None:
                errors.append(f"{label} must resolve in {manifest_path.relative_to(ROOT)}")
                continue
            errors.extend(validate_positive_item_metadata(label, item, expected_media_class="native_real" if state == "covered_native_real" else "derived_real"))
            if state == "covered_derived_real":
                derived_real = entry.get("derived_real")
                if not isinstance(derived_real, dict):
                    errors.append(f"coverage[{extension}].derived_real must pin source and output metadata")
                else:
                    errors.extend(validate_derived_real_pin_consistency(label, derived_real, item))
            if isinstance(profile, str) and profile in materialized:
                materialized_items_checked += 1
                errors.extend(validate_materialized_item(corpus_root / profile, label, item))
    return positive_rows, materialized_items_checked, errors


def validate_positive_item_metadata(label: str, item: dict[str, Any], *, expected_media_class: str) -> list[str]:
    errors: list[str] = []
    if item.get("media_class") != expected_media_class:
        errors.append(f"{label} must reference {expected_media_class} media")
    sha256 = item.get("sha256")
    if not isinstance(sha256, str) or SHA256_RE.fullmatch(sha256) is None:
        errors.append(f"{label}.sha256 must be a pinned SHA-256")
    byte_size = item.get("byte_size")
    if not isinstance(byte_size, int) or byte_size <= 0:
        errors.append(f"{label}.byte_size must be a positive integer")
    source = item.get("source")
    if not isinstance(source, dict):
        errors.append(f"{label}.source must record provenance")
    else:
        for field in SOURCE_REQUIRED_FIELDS:
            value = source.get(field)
            if not isinstance(value, str) or not value.strip():
                errors.append(f"{label}.source.{field} must be present for positive coverage provenance")
        if not any(isinstance(source.get(field), str) and source[field].strip() for field in ("source_url", "landing_url")):
            errors.append(f"{label}.source must include source_url or landing_url")
    assertion_limits = item.get("expected")
    capabilities = assertion_limits.get("capabilities") if isinstance(assertion_limits, dict) else None
    if not isinstance(capabilities, dict):
        errors.append(f"{label}.expected.capabilities must declare allowed assertions")
    if expected_media_class == "derived_real":
        errors.extend(validate_derived_real_metadata(label, item))
    return errors


def validate_derived_real_metadata(label: str, item: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    derived_from = item.get("derived_from")
    if not isinstance(derived_from, dict):
        errors.append(f"{label}.derived_from must record source hash and path")
    else:
        for field in DERIVED_FROM_REQUIRED_FIELDS:
            value = derived_from.get(field)
            if not isinstance(value, str) or not value.strip():
                errors.append(f"{label}.derived_from.{field} must be present")
        source_sha = derived_from.get("sha256")
        if isinstance(source_sha, str) and SHA256_RE.fullmatch(source_sha) is None:
            errors.append(f"{label}.derived_from.sha256 must be a SHA-256")
    conversion = item.get("conversion")
    if not isinstance(conversion, dict):
        errors.append(f"{label}.conversion must record generation command, tool version, and reason")
    else:
        for field in CONVERSION_REQUIRED_FIELDS:
            value = conversion.get(field)
            if field == "command":
                if not isinstance(value, list) or not value or not all(isinstance(part, str) and part for part in value):
                    errors.append(f"{label}.conversion.command must be a non-empty string list")
            elif field == "decode_verification":
                if not isinstance(value, dict):
                    errors.append(f"{label}.conversion.decode_verification must be an object")
            elif not isinstance(value, str) or not value.strip():
                errors.append(f"{label}.conversion.{field} must be present")
    return errors


def validate_derived_real_pin_consistency(label: str, coverage_derived_real: dict[str, Any], item: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    derived_from = item.get("derived_from")
    conversion = item.get("conversion")
    if not isinstance(derived_from, dict) or not isinstance(conversion, dict):
        return errors

    field_pairs: tuple[tuple[str, Any, str, Any], ...] = (
        ("output_sha256", coverage_derived_real.get("output_sha256"), "sha256", item.get("sha256")),
        ("source_item_id", coverage_derived_real.get("source_item_id"), "derived_from.item_id", derived_from.get("item_id")),
        ("source_sha256", coverage_derived_real.get("source_sha256"), "derived_from.sha256", derived_from.get("sha256")),
        ("tool", coverage_derived_real.get("tool"), "conversion.tool", conversion.get("tool")),
        ("tool_version", coverage_derived_real.get("tool_version"), "conversion.tool_version", conversion.get("tool_version")),
        ("command", coverage_derived_real.get("command"), "conversion.command", conversion.get("command")),
    )
    for coverage_field, coverage_value, item_field, item_value in field_pairs:
        if coverage_value != item_value:
            errors.append(
                f"{label}: derived_real.{coverage_field} must match manifest {item_field}: "
                f"expected {item_value!r}, found {coverage_value!r}"
            )
    return errors


def validate_materialized_item(corpus_dir: Path, label: str, item: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    relative_path = item.get("relative_path")
    if not isinstance(relative_path, str) or not relative_path:
        return [f"{label}.relative_path must be present for materialized file validation"]
    try:
        path = safe_child_path(corpus_dir, relative_path, f"{label}.relative_path")
    except CompletenessValidationError as exc:
        return [str(exc)]
    if not path.is_file():
        return [f"{label}: missing materialized file {relative_path} at {path}"]
    expected_size = item.get("byte_size")
    expected_sha256 = item.get("sha256")
    try:
        actual_size = path.stat().st_size
    except OSError as exc:
        return [f"{label}: unable to stat materialized file {relative_path}: {exc}"]
    if actual_size != expected_size:
        errors.append(f"{label}: byte-size mismatch for {relative_path}: expected {expected_size}, actual {actual_size}")
        return errors
    if isinstance(expected_sha256, str):
        try:
            actual_sha256 = sha256_file(path)
        except OSError as exc:
            errors.append(f"{label}: unable to hash materialized file {relative_path}: {exc}")
        else:
            if actual_sha256 != expected_sha256:
                errors.append(f"{label}: SHA-256 mismatch for {relative_path}: expected {expected_sha256}, actual {actual_sha256}")
    return errors


def family_counts(contract: dict[str, Any], target_matrix: tuple[tuple[str, str, str, tuple[str, ...]], ...]) -> dict[str, Counter[str]]:
    raw_coverage = contract.get("coverage")
    coverage: dict[str, Any] = raw_coverage if isinstance(raw_coverage, dict) else {}
    counts: dict[str, Counter[str]] = {}
    for family, label, _kind, extensions in target_matrix:
        counter: Counter[str] = Counter()
        counter["total"] = len(extensions)
        for extension in extensions:
            entry = coverage.get(extension)
            state = entry.get("state") if isinstance(entry, dict) else "missing"
            counter[state if isinstance(state, str) else "missing"] += 1
        counts[label] = counter
    return counts


def coverage_profile_summary(contract: dict[str, Any]) -> Counter[str]:
    summary: Counter[str] = Counter()
    raw_coverage = contract.get("coverage")
    coverage: dict[str, Any] = raw_coverage if isinstance(raw_coverage, dict) else {}
    for entry in coverage.values():
        if not isinstance(entry, dict) or entry.get("state") not in POSITIVE_STATES:
            continue
        evidence = entry.get("evidence")
        if isinstance(evidence, dict) and isinstance(evidence.get("profile"), str):
            summary[evidence["profile"]] += 1
    return summary


def print_report(
    contract: dict[str, Any],
    validator: Any,
    materialized: dict[str, dict[str, Any]],
    skipped_profiles: dict[str, str],
    positive_rows: int,
    materialized_items_checked: int,
) -> None:
    print("test media corpus completeness validation")
    print("=============================\n")
    print("Family summary:")
    print("| Family | native-real | derived-real | gated | negative-only | missing | total |")
    print("|---|---:|---:|---:|---:|---:|---:|")
    totals: Counter[str] = Counter()
    for label, counter in family_counts(contract, validator.EXPECTED_TARGET_MATRIX).items():
        for state, count in counter.items():
            totals[state] += count
        print(
            f"| {label} | {counter['covered_native_real']} | {counter['covered_derived_real']} | "
            f"{counter['blocked_external_source']} | {counter['covered_negative_only']} | {counter['missing']} | {counter['total']} |"
        )
    print(
        f"| **Total** | {totals['covered_native_real']} | {totals['covered_derived_real']} | "
        f"{totals['blocked_external_source']} | {totals['covered_negative_only']} | {totals['missing']} | {totals['total']} |"
    )
    print("\nCoverage counts:")
    for state, label in STATE_LABELS.items():
        print(f"- {label}: {totals[state]}")
    print("\nEvidence validation:")
    print(f"- Positive coverage rows checked: {positive_rows}")
    print(f"- Materialized files hash-checked: {materialized_items_checked}")
    if materialized:
        print(f"- Materialized profiles checked: {', '.join(sorted(materialized))}")
    else:
        print("- Materialized profiles checked: none")
    if skipped_profiles:
        print("- Profiles skipped by materialized file/hash validation:")
        for profile, reason in sorted(skipped_profiles.items()):
            print(f"  - {profile}: {reason}")
    profile_summary = coverage_profile_summary(contract)
    if profile_summary:
        print("- Positive coverage rows by evidence profile:")
        for profile, count in sorted(profile_summary.items()):
            print(f"  - {profile}: {count}")
    print()


def print_errors(errors: list[str]) -> None:
    print("test media corpus completeness validation failed:", file=sys.stderr)
    for error in errors[:MAX_REPORTED_ERRORS]:
        print(f"- {error}", file=sys.stderr)
    if len(errors) > MAX_REPORTED_ERRORS:
        print(f"- ... and {len(errors) - MAX_REPORTED_ERRORS} more error(s)", file=sys.stderr)


def main() -> int:
    args = parse_args()
    try:
        validator, contract, errors = validate_contract_with_existing_validator(args.schema, args.contract)
        detected_materialized, skipped = materialized_profiles(args.corpus_root.resolve())
        required_profiles = list(dict.fromkeys(args.require_materialized_profile))
        materialized = dict(detected_materialized) if args.check_existing_materialized else {}
        for profile in required_profiles:
            if profile not in detected_materialized:
                reason = skipped.get(profile, "missing .setup-state.json")
                errors.append(f"required materialized profile {profile!r} is not ready: {reason}")
            else:
                materialized[profile] = detected_materialized[profile]
        if not args.check_existing_materialized and not required_profiles:
            skipped = dict(skipped)
            if detected_materialized:
                skipped["<existing materialized profiles>"] = "file/hash validation disabled; pass --check-existing-materialized to verify local corpora"
        positive_rows, materialized_items_checked, validation_errors = validate_positive_evidence(contract, args.corpus_root.resolve(), materialized)
        errors.extend(validation_errors)
    except CompletenessValidationError as exc:
        print(f"test media corpus completeness validation failed: {exc}", file=sys.stderr)
        return 1
    except Exception as exc:
        if exc.__class__.__name__ != "SchemaValidationError":
            raise
        print(f"test media corpus completeness validation failed: {exc}", file=sys.stderr)
        return 1

    if not args.no_report:
        print_report(contract, validator, materialized, skipped, positive_rows, materialized_items_checked)
    if errors:
        print_errors(errors)
        return 1
    print("test media corpus completeness validation passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
