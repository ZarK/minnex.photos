#!/usr/bin/env python3
"""Verify materialized test media corpus profiles and generated scale artifacts."""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
import sqlite3
import sys
from pathlib import Path
from typing import Any


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_CORPUS_ROOT = ROOT / "testdata" / "corpora"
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
SCALE_FILESYSTEM_ROOT = Path("photos") / "scale" / "filesystem"
DB_SCALE_ALLOWED_FOR = ["search facets", "library browsing"]
HASH_CHUNK_SIZE = 1024 * 1024
MAX_REPORTED_ERRORS = 50


class VerifyTestdataError(Exception):
    pass


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Verify materialized test media corpus profiles."
    )
    parser.add_argument(
        "--profile",
        choices=SUPPORTED_PROFILES,
        required=True,
        help="Corpus profile to verify.",
    )
    parser.add_argument(
        "--corpus-root",
        type=Path,
        default=DEFAULT_CORPUS_ROOT,
        help="Directory that contains materialized corpus profiles.",
    )
    parser.add_argument(
        "--manifest-root",
        type=Path,
        default=DEFAULT_MANIFEST_ROOT,
        help="Directory containing checked-in manifest and group JSON files.",
    )
    parser.add_argument(
        "--fast",
        action="store_true",
        help="Use size/count/integrity preflight checks only. Default verifies file SHA-256 and SQLite integrity_check.",
    )
    return parser.parse_args()


def load_testdata_module(module_name: str, filename: str) -> Any:
    module_path = Path(__file__).with_name(filename)
    spec = importlib.util.spec_from_file_location(module_name, module_path)
    if spec is None or spec.loader is None:
        raise VerifyTestdataError(f"Unable to load {module_path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


def reject_json_constant(value: str) -> None:
    raise VerifyTestdataError(f"Invalid JSON numeric constant: {value}")


def load_json_object(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload: Any = json.load(handle, parse_constant=reject_json_constant)
    except OSError as exc:
        raise VerifyTestdataError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise VerifyTestdataError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise VerifyTestdataError(f"{path} must contain a JSON object")
    return payload


def require_object(value: Any, label: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        raise VerifyTestdataError(f"{label} must be an object")
    return value


def require_list(value: Any, label: str) -> list[Any]:
    if not isinstance(value, list):
        raise VerifyTestdataError(f"{label} must be a list")
    return value


def require_string(value: Any, label: str) -> str:
    if not isinstance(value, str) or not value:
        raise VerifyTestdataError(f"{label} must be a non-empty string")
    return value


def require_int(value: Any, label: str) -> int:
    if type(value) is not int:
        raise VerifyTestdataError(f"{label} must be an integer")
    return value


def require_number(value: Any, label: str) -> int | float:
    if type(value) not in (int, float):
        raise VerifyTestdataError(f"{label} must be a number")
    return value


def safe_child_path(root: Path, relative_path: str, label: str) -> Path:
    if (
        relative_path.startswith("/")
        or "\\" in relative_path
        or "//" in relative_path
        or relative_path.endswith("/")
        or any(part in {"", ".", ".."} for part in relative_path.split("/"))
    ):
        raise VerifyTestdataError(
            f"{label} must be a safe relative path: {relative_path!r}"
        )
    resolved_root = root.resolve()
    path = (resolved_root / realized_filesystem_relative_path(relative_path)).resolve()
    try:
        path.relative_to(resolved_root)
    except ValueError as exc:
        raise VerifyTestdataError(f"{label} escapes {resolved_root}: {path}") from exc
    return path


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(HASH_CHUNK_SIZE), b""):
            digest.update(chunk)
    return digest.hexdigest()


def validate_manifest_pair(manifest_path: Path, group_path: Path | None) -> list[str]:
    errors: list[str] = []
    corpus_validator = load_testdata_module(
        "validate_corpus_manifest_schema", "validate-corpus-manifest-schema.py"
    )
    try:
        corpus_schema = corpus_validator.load_json_object(
            corpus_validator.DEFAULT_SCHEMA
        )
        errors.extend(corpus_validator.validate_schema(corpus_schema))
        errors.extend(
            corpus_validator.validate_manifest_instances(
                corpus_schema, manifest_path.parent, [manifest_path]
            )
        )
    except (
        corpus_validator.SchemaValidationError,
        corpus_validator.schema_validation.SchemaValidationError,
    ) as exc:
        errors.append(str(exc))

    if group_path is not None:
        group_validator = load_testdata_module(
            "validate_group_manifest_schema", "validate-group-manifest-schema.py"
        )
        try:
            group_schema = group_validator.load_json_object(
                group_validator.DEFAULT_SCHEMA
            )
            errors.extend(group_validator.validate_schema(group_schema))
            errors.extend(
                group_validator.validate_manifest_instances(
                    group_schema, group_path.parent, [group_path]
                )
            )
        except (
            group_validator.SchemaValidationError,
            group_validator.schema_validation.SchemaValidationError,
        ) as exc:
            errors.append(str(exc))
    return errors


def verify_state(state_path: Path, profile: str) -> dict[str, Any]:
    if not state_path.is_file():
        raise VerifyTestdataError(f"Setup state does not exist: {state_path}")
    state = load_json_object(state_path)
    if state.get("profile") != profile:
        raise VerifyTestdataError(
            f"{state_path}: profile expected {profile!r}, got {state.get('profile')!r}"
        )
    status = state.get("status")
    pending_steps = state.get("pending_steps")
    if profile == "scale" or status == "materialized":
        if status != "materialized":
            raise VerifyTestdataError(
                f"{state_path}: status expected 'materialized', got {status!r}"
            )
        if pending_steps != []:
            raise VerifyTestdataError(
                f"{state_path}: pending_steps expected [], got {pending_steps!r}"
            )
    elif status == "initialized":
        if not isinstance(pending_steps, list):
            raise VerifyTestdataError(
                f"{state_path}: pending_steps must be a list, got {pending_steps!r}"
            )
    else:
        raise VerifyTestdataError(
            f"{state_path}: status expected 'initialized' or 'materialized', got {status!r}"
        )
    return state


def require_path_within(root: Path, path: Path, label: str) -> Path:
    resolved_root = root.resolve()
    resolved_path = path.resolve()
    try:
        resolved_path.relative_to(resolved_root)
    except ValueError as exc:
        raise VerifyTestdataError(
            f"{label} must stay within {resolved_root}: {resolved_path}"
        ) from exc
    return resolved_path


def verify_manifest_files(
    corpus_dir: Path, manifest_path: Path, *, fast: bool
) -> tuple[int, list[str]]:
    payload = load_json_object(manifest_path)
    items = require_list(payload.get("items"), f"{manifest_path}: items")
    errors: list[str] = []
    for index, raw_item in enumerate(items):
        if not isinstance(raw_item, dict):
            errors.append(f"{manifest_path}: items[{index}] must be an object")
            continue
        item_id = require_string(
            raw_item.get("id"), f"{manifest_path}: items[{index}].id"
        )
        relative_path = require_string(
            raw_item.get("relative_path"),
            f"{manifest_path}: items[{index}].relative_path",
        )
        expected_size = require_int(
            raw_item.get("byte_size"), f"{manifest_path}: items[{index}].byte_size"
        )
        expected_sha256 = require_string(
            raw_item.get("sha256"), f"{manifest_path}: items[{index}].sha256"
        )
        path = safe_child_path(corpus_dir, relative_path, f"{item_id}.relative_path")
        if not path.is_file():
            if raw_item.get("required", True) is False:
                continue
            errors.append(f"{item_id}: missing {relative_path} at {path}")
            continue
        try:
            actual_size = path.stat().st_size
        except OSError as exc:
            errors.append(f"{item_id}: unable to stat {relative_path}: {exc}")
            continue
        if actual_size != expected_size:
            errors.append(
                f"{item_id}: byte-size mismatch for {relative_path}: expected {expected_size}, actual {actual_size}"
            )
            continue
        expected = raw_item.get("expected")
        if isinstance(expected, dict):
            verify_sidecars(
                corpus_dir, item_id, expected.get("sidecars"), errors, fast=fast
            )
        if fast:
            continue
        try:
            actual_sha256 = sha256_file(path)
        except OSError as exc:
            errors.append(f"{item_id}: unable to hash {relative_path}: {exc}")
            continue
        if actual_sha256 != expected_sha256:
            errors.append(
                f"{item_id}: SHA-256 mismatch for {relative_path}: expected {expected_sha256}, actual {actual_sha256}"
            )
    return len(items), errors


def verify_sidecars(
    corpus_dir: Path, item_id: str, raw_sidecars: Any, errors: list[str], *, fast: bool
) -> None:
    if raw_sidecars is None:
        return
    if not isinstance(raw_sidecars, list):
        errors.append(f"{item_id}: expected.sidecars must be a list")
        return
    for index, raw_sidecar in enumerate(raw_sidecars):
        if not isinstance(raw_sidecar, dict):
            errors.append(f"{item_id}: expected.sidecars[{index}] must be an object")
            continue
        relative_path = require_string(
            raw_sidecar.get("relative_path"),
            f"{item_id}.expected.sidecars[{index}].relative_path",
        )
        expected_size = require_int(
            raw_sidecar.get("byte_size"),
            f"{item_id}.expected.sidecars[{index}].byte_size",
        )
        expected_sha256 = require_string(
            raw_sidecar.get("sha256"), f"{item_id}.expected.sidecars[{index}].sha256"
        )
        path = safe_child_path(
            corpus_dir,
            relative_path,
            f"{item_id}.expected.sidecars[{index}].relative_path",
        )
        if not path.is_file():
            errors.append(f"{item_id}: missing sidecar {relative_path} at {path}")
            continue
        try:
            actual_size = path.stat().st_size
        except OSError as exc:
            errors.append(f"{item_id}: unable to stat sidecar {relative_path}: {exc}")
            continue
        if actual_size != expected_size:
            errors.append(
                f"{item_id}: sidecar byte-size mismatch for {relative_path}: expected {expected_size}, actual {actual_size}"
            )
            continue
        if fast:
            continue
        try:
            actual_sha256 = sha256_file(path)
        except OSError as exc:
            errors.append(f"{item_id}: unable to hash sidecar {relative_path}: {exc}")
            continue
        if actual_sha256 != expected_sha256:
            errors.append(
                f"{item_id}: sidecar SHA-256 mismatch for {relative_path}: expected {expected_sha256}, actual {actual_sha256}"
            )


def verify_no_extra_scale_files(corpus_dir: Path, manifest_path: Path) -> list[str]:
    payload = load_json_object(manifest_path)
    items = require_list(payload.get("items"), f"{manifest_path}: items")
    expected_paths = {
        require_string(
            require_object(item, f"{manifest_path}: item").get("relative_path"),
            f"{manifest_path}: item.relative_path",
        )
        for item in items
    }
    scale_tree = corpus_dir / SCALE_FILESYSTEM_ROOT
    if not scale_tree.is_dir():
        return [f"Scale filesystem tree does not exist: {scale_tree}"]
    errors: list[str] = []
    for path in sorted(scale_tree.rglob("*")):
        if path.is_dir():
            continue
        relative_path = path.relative_to(corpus_dir).as_posix()
        if relative_path not in expected_paths:
            errors.append(f"Unexpected scale filesystem file: {relative_path}")
    return errors


def verify_no_extra_import_files(corpus_dir: Path, manifest_path: Path) -> list[str]:
    payload = load_json_object(manifest_path)
    items = require_list(payload.get("items"), f"{manifest_path}: items")
    expected_paths = {
        canonical_filesystem_relative_path(
            require_string(
                require_object(item, f"{manifest_path}: item").get("relative_path"),
                f"{manifest_path}: item.relative_path",
            )
        )
        for item in items
    }
    errors: list[str] = []
    for path in sorted(corpus_dir.rglob("*")):
        if path.is_dir() or path.name == ".setup-state.json":
            continue
        relative_path = path.relative_to(corpus_dir).as_posix()
        if canonical_filesystem_relative_path(relative_path) not in expected_paths:
            errors.append(f"Unexpected import-10k filesystem file: {relative_path}")
    return errors


def canonical_filesystem_relative_path(relative_path: str) -> str:
    if os.name != "nt":
        return relative_path
    return "/".join(
        part.rstrip(" .").casefold()
        for part in relative_path.replace("\\", "/").split("/")
    )


def realized_filesystem_relative_path(relative_path: str) -> str:
    if os.name != "nt":
        return relative_path
    return "/".join(
        part.rstrip(" .") for part in relative_path.replace("\\", "/").split("/")
    )


def verify_filesystem_profile(
    profile: str,
    corpus_dir: Path,
    manifest_path: Path,
    group_path: Path | None,
    *,
    fast: bool,
) -> tuple[int, list[str]]:
    errors = validate_manifest_pair(manifest_path, group_path)
    if errors:
        return 0, errors
    item_count, file_errors = verify_manifest_files(
        corpus_dir, manifest_path, fast=fast
    )
    errors.extend(file_errors)
    if profile == "scale":
        errors.extend(verify_no_extra_scale_files(corpus_dir, manifest_path))
    if profile == "import-10k":
        errors.extend(verify_no_extra_import_files(corpus_dir, manifest_path))
    return item_count, errors


def sqlite_scalar(
    connection: sqlite3.Connection, sql: str, parameters: tuple[Any, ...] = ()
) -> Any:
    row = connection.execute(sql, parameters).fetchone()
    return row[0] if row else None


def sqlite_metadata(connection: sqlite3.Connection) -> dict[str, str]:
    return {
        str(key): str(value)
        for key, value in connection.execute(
            "SELECT key, value FROM scale_seed_metadata"
        )
    }


def compare_json_values(
    errors: list[str], label: str, expected: Any, actual: Any
) -> None:
    if actual != expected:
        errors.append(f"{label} mismatch: expected {expected!r}, actual {actual!r}")


def compare_metadata_value(
    errors: list[str], metadata: dict[str, str], key: str, expected: Any
) -> None:
    actual = metadata.get(key)
    if actual != str(expected):
        errors.append(
            f"scale_seed_metadata.{key} mismatch: expected {str(expected)!r}, actual {actual!r}"
        )


def recompute_db_scale_signature(summary: dict[str, Any], manifest_root: Path) -> str:
    seeder = load_testdata_module("seed_db_scale", "seed-db-scale.py")
    template_profile = require_string(
        summary.get("template_profile"), "summary.template_profile"
    )
    templates = seeder.load_template_rows(
        manifest_root, seeder.DEFAULT_EXPECTED_ROOT, template_profile
    )
    duplicate_density = float(
        require_number(summary.get("duplicate_density"), "summary.duplicate_density")
    )
    facet_cardinality = require_int(
        summary.get("facet_cardinality"), "summary.facet_cardinality"
    )
    return seeder.template_signature(
        template_profile, templates, duplicate_density, facet_cardinality
    )


def optional_summary_item_count(summary: dict[str, Any], errors: list[str]) -> int:
    try:
        return require_int(summary.get("items"), "summary.items")
    except VerifyTestdataError as exc:
        errors.append(str(exc))
        return 0


def verify_db_scale(
    state_path: Path,
    state: dict[str, Any],
    corpus_dir: Path,
    manifest_root: Path,
    *,
    fast: bool,
) -> tuple[int, list[str]]:
    db_state = require_object(state.get("db_scale"), f"{state_path}: db_scale")
    database_path = require_path_within(
        corpus_dir,
        Path(require_string(db_state.get("database_path"), "db_scale.database_path")),
        "db_scale.database_path",
    )
    summary_path = require_path_within(
        corpus_dir,
        Path(require_string(db_state.get("summary_path"), "db_scale.summary_path")),
        "db_scale.summary_path",
    )
    template_manifest_path = require_path_within(
        manifest_root,
        Path(
            require_string(
                db_state.get("template_manifest_path"),
                "db_scale.template_manifest_path",
            )
        ),
        "db_scale.template_manifest_path",
    )
    template_group_manifest_path = require_path_within(
        manifest_root,
        Path(
            require_string(
                db_state.get("template_group_manifest_path"),
                "db_scale.template_group_manifest_path",
            )
        ),
        "db_scale.template_group_manifest_path",
    )
    errors: list[str] = []

    if not summary_path.is_file():
        errors.append(f"db_scale summary does not exist: {summary_path}")
        return 0, errors
    if not database_path.is_file():
        errors.append(f"db_scale database does not exist: {database_path}")
        return 0, errors
    for suffix in ("-wal", "-shm"):
        journal_path = Path(f"{database_path}{suffix}")
        if journal_path.exists():
            errors.append(
                f"db_scale database has unexpected SQLite sidecar: {journal_path}"
            )

    summary = load_json_object(summary_path)
    summary_item_count = optional_summary_item_count(summary, errors)
    template_manifest_errors = validate_manifest_pair(
        template_manifest_path, template_group_manifest_path
    )
    errors.extend(template_manifest_errors)
    if template_manifest_errors:
        return summary_item_count, errors
    for key in (
        "profile",
        "label",
        "template_profile",
        "template_items",
        "template_signature",
        "duplicate_density",
        "duplicate_density_actual",
        "duplicate_groups_seeded",
        "duplicate_items_seeded",
        "facet_cardinality",
    ):
        compare_json_values(
            errors, f"db_scale.{key}", db_state.get(key), summary.get(key)
        )
    compare_json_values(
        errors,
        "db_scale.allowed_for",
        DB_SCALE_ALLOWED_FOR,
        db_state.get("allowed_for"),
    )
    compare_json_values(
        errors, "summary.allowed_for", DB_SCALE_ALLOWED_FOR, summary.get("allowed_for")
    )

    try:
        expected_signature = recompute_db_scale_signature(
            summary, template_manifest_path.parent
        )
        compare_json_values(
            errors,
            "db_scale.template_signature recomputed",
            summary.get("template_signature"),
            expected_signature,
        )
    except VerifyTestdataError as exc:
        errors.append(str(exc))

    try:
        connection = sqlite3.connect(f"file:{database_path}?mode=ro", uri=True)
    except sqlite3.Error as exc:
        errors.append(f"Unable to open db_scale database {database_path}: {exc}")
        return summary_item_count, errors

    try:
        check_name = "quick_check" if fast else "integrity_check"
        check_result = sqlite_scalar(connection, f"PRAGMA {check_name}")
        if check_result != "ok":
            errors.append(f"db_scale PRAGMA {check_name} failed: {check_result}")
        foreign_key_rows = connection.execute("PRAGMA foreign_key_check").fetchall()
        if foreign_key_rows:
            errors.append(f"db_scale foreign key violations: {foreign_key_rows[:10]!r}")

        metadata = sqlite_metadata(connection)
        for key in (
            "schema_version",
            "label",
            "items",
            "template_items",
            "template_signature",
            "assignment_strategy_version",
            "duplicate_density",
            "duplicate_density_actual",
            "duplicate_groups_seeded",
            "duplicate_items_seeded",
            "facet_cardinality",
        ):
            compare_metadata_value(errors, metadata, key, summary.get(key))

        try:
            items = require_int(summary.get("items"), "summary.items")
            duplicate_groups = require_int(
                summary.get("duplicate_groups_seeded"),
                "summary.duplicate_groups_seeded",
            )
            duplicate_items = require_int(
                summary.get("duplicate_items_seeded"), "summary.duplicate_items_seeded"
            )
            facets_seeded = require_int(
                summary.get("facets_seeded"), "summary.facets_seeded"
            )
        except VerifyTestdataError as exc:
            errors.append(str(exc))
        else:
            compare_json_values(
                errors,
                "db_scale_assets row count",
                items,
                sqlite_scalar(connection, "SELECT COUNT(*) FROM db_scale_assets"),
            )
            compare_json_values(
                errors,
                "db_scale_virtual_media row count",
                items,
                sqlite_scalar(
                    connection, "SELECT COUNT(*) FROM db_scale_virtual_media"
                ),
            )
            compare_json_values(
                errors,
                "db_scale_facets row count",
                facets_seeded,
                sqlite_scalar(connection, "SELECT COUNT(*) FROM db_scale_facets"),
            )
            compare_json_values(
                errors,
                "db_scale_duplicate_groups row count",
                duplicate_groups,
                sqlite_scalar(
                    connection, "SELECT COUNT(*) FROM db_scale_duplicate_groups"
                ),
            )
            compare_json_values(
                errors,
                "db_scale_duplicate_group_members row count",
                duplicate_items,
                sqlite_scalar(
                    connection, "SELECT COUNT(*) FROM db_scale_duplicate_group_members"
                ),
            )
            compare_json_values(
                errors,
                "db_scale_virtual_media duplicate annotations",
                duplicate_items,
                sqlite_scalar(
                    connection,
                    "SELECT COUNT(*) FROM db_scale_virtual_media WHERE duplicate_group_id IS NOT NULL",
                ),
            )
            compare_json_values(
                errors,
                "db_scale_assets duplicate annotations",
                duplicate_items,
                sqlite_scalar(
                    connection,
                    "SELECT COUNT(*) FROM db_scale_assets WHERE duplicate_group_id IS NOT NULL",
                ),
            )
        compare_json_values(
            errors,
            "db_scale duplicate role mismatches",
            0,
            sqlite_scalar(
                connection,
                """
                SELECT COUNT(*)
                FROM db_scale_virtual_media vm
                JOIN db_scale_duplicate_group_members member ON member.virtual_media_id = vm.id
                WHERE vm.duplicate_group_id != member.group_id OR vm.duplicate_role != member.member_role
                """,
            ),
        )
    except sqlite3.Error as exc:
        errors.append(f"db_scale SQLite verification failed for {database_path}: {exc}")
    finally:
        connection.close()

    return summary_item_count, errors


def profile_paths(
    args: argparse.Namespace, state: dict[str, Any], corpus_dir: Path
) -> tuple[Path, Path | None]:
    if args.profile == "scale" and isinstance(state.get("scale_corpus"), dict):
        scale_state = state["scale_corpus"]
        return (
            require_path_within(
                corpus_dir,
                Path(
                    require_string(
                        scale_state.get("manifest_path"), "scale_corpus.manifest_path"
                    )
                ),
                "scale_corpus.manifest_path",
            ),
            require_path_within(
                corpus_dir,
                Path(
                    require_string(
                        scale_state.get("group_manifest_path"),
                        "scale_corpus.group_manifest_path",
                    )
                ),
                "scale_corpus.group_manifest_path",
            ),
        )
    manifest_path = args.manifest_root.resolve() / f"{args.profile}.manifest.json"
    group_path = args.manifest_root.resolve() / f"{args.profile}.groups.json"
    return manifest_path, group_path if group_path.is_file() else None


def print_errors(errors: list[str]) -> None:
    print("Test data verification failed:", file=sys.stderr)
    for error in errors[:MAX_REPORTED_ERRORS]:
        print(f"- {error}", file=sys.stderr)
    if len(errors) > MAX_REPORTED_ERRORS:
        print(
            f"- ... and {len(errors) - MAX_REPORTED_ERRORS} more error(s)",
            file=sys.stderr,
        )


def main() -> int:
    args = parse_args()
    corpus_dir = (args.corpus_root.resolve() / args.profile).resolve()
    state_path = corpus_dir / ".setup-state.json"
    try:
        state = verify_state(state_path, args.profile)
        if args.profile == "scale" and isinstance(state.get("db_scale"), dict):
            item_count, errors = verify_db_scale(
                state_path,
                state,
                corpus_dir,
                args.manifest_root.resolve(),
                fast=args.fast,
            )
            mode = "db_scale"
        else:
            manifest_path, group_path = profile_paths(args, state, corpus_dir)
            item_count, errors = verify_filesystem_profile(
                args.profile, corpus_dir, manifest_path, group_path, fast=args.fast
            )
            mode = "filesystem"
    except VerifyTestdataError as exc:
        print(f"Test data verification failed: {exc}", file=sys.stderr)
        return 1

    if errors:
        print_errors(errors)
        return 1
    print(f"Verified {args.profile} {mode} profile: {item_count} item(s)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
