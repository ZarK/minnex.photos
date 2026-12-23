#!/usr/bin/env python3
"""Materialize an filesystem scale corpus from real media templates."""

from __future__ import annotations

import argparse
import contextlib
import errno
import hashlib
import importlib.util
import json
import os
import shutil
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Literal

from scale_controls import (
    duplicate_index_groups,
    template_assignments,
    validate_duplicate_density,
    validate_facet_cardinality,
)


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_CORPUS_ROOT = ROOT / "testdata" / "corpora"
DEFAULT_MANIFEST_ROOT = ROOT / "testdata" / "manifests"
DEFAULT_TEMPLATE_PROFILE = "import-10k"
SCALE_PROFILE = "scale"
SCALE_TREE_ROOT = Path("photos") / "scale" / "filesystem"
GENERATED_MANIFEST_DIR = ".generated-manifests"
GENERATED_AT = "2026-04-26T00:00:00Z"
SHARD_SIZE = 1000
SCALE_EXPECTED_REFERENCE_KEYS = {
    "scale_template_expectation_ref",
    "scale_template_item_id",
    "scale_template_relative_path",
}
LINK_FALLBACK_ERRNOS = {
    errno.EACCES,
    errno.EEXIST,
    errno.EMLINK,
    errno.EPERM,
    errno.EXDEV,
}
if hasattr(errno, "ENOTSUP"):
    LINK_FALLBACK_ERRNOS.add(errno.ENOTSUP)
if hasattr(errno, "EOPNOTSUPP"):
    LINK_FALLBACK_ERRNOS.add(errno.EOPNOTSUPP)

MaterializationMode = Literal["auto", "hardlink", "copy"]
ResolvedMaterializationMode = Literal["hardlink", "copy"]


@dataclass(frozen=True)
class TemplateItem:
    id: str
    relative_path: str
    media_class: str
    kind: str
    format: str
    source: dict[str, Any]
    sha256: str
    byte_size: int
    expected: dict[str, Any] | None


@dataclass(frozen=True)
class MaterializedScaleCorpus:
    items: int
    manifest_path: Path
    group_manifest_path: Path
    materialization_mode: ResolvedMaterializationMode
    template_profile: str
    template_items: int
    links_created: int
    copies_created: int
    files_reused: int
    bytes_represented: int
    duplicate_density: float
    duplicate_density_actual: float
    duplicate_groups: int
    duplicate_items: int
    facet_cardinality: int
    template_expectations_bytes: int
    generated_item_expectation_ref_bytes: int
    duplicated_template_expectation_bytes_avoided: int


class ScaleCorpusError(Exception):
    pass


def load_testdata_module(module_name: str, filename: str) -> Any:
    module_path = Path(__file__).with_name(filename)
    spec = importlib.util.spec_from_file_location(module_name, module_path)
    if spec is None or spec.loader is None:
        raise ScaleCorpusError(f"Unable to load {module_path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


def validate_generated_manifests(manifest_output_root: Path) -> None:
    corpus_validator = load_testdata_module(
        "validate_corpus_manifest_schema", "validate-corpus-manifest-schema.py"
    )
    group_validator = load_testdata_module(
        "validate_group_manifest_schema", "validate-group-manifest-schema.py"
    )

    corpus_schema = corpus_validator.load_json_object(corpus_validator.DEFAULT_SCHEMA)
    group_schema = group_validator.load_json_object(group_validator.DEFAULT_SCHEMA)
    errors: list[str] = []
    errors.extend(corpus_validator.validate_schema(corpus_schema))
    errors.extend(
        corpus_validator.validate_manifest_instances(
            corpus_schema,
            manifest_output_root,
            [manifest_output_root / f"{SCALE_PROFILE}.manifest.json"],
        )
    )
    errors.extend(group_validator.validate_schema(group_schema))
    errors.extend(
        group_validator.validate_manifest_instances(
            group_schema,
            manifest_output_root,
            [manifest_output_root / f"{SCALE_PROFILE}.groups.json"],
        )
    )
    if errors:
        raise ScaleCorpusError(
            "Generated scale manifest validation failed:\n- " + "\n- ".join(errors)
        )


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Build an filesystem scale corpus from real media templates."
    )
    parser.add_argument(
        "--items", type=int, required=True, help="Number of scale files to materialize."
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
        help="Directory containing manifest and group JSON files.",
    )
    parser.add_argument(
        "--template-profile",
        default=DEFAULT_TEMPLATE_PROFILE,
        help="Existing real-media profile to use as the template pool.",
    )
    parser.add_argument(
        "--materialization-mode",
        choices=("auto", "hardlink", "copy"),
        default="auto",
        help="Use hardlinks when possible, require hardlinks, or force copy fallback.",
    )
    parser.add_argument(
        "--duplicate-density",
        type=float,
        default=0.0,
        help="Fraction of generated items to place into explicit exact-duplicate pairs, from 0.0 to 1.0.",
    )
    parser.add_argument(
        "--facet-cardinality",
        type=int,
        default=0,
        help="Number of deterministic scale facet buckets to stamp into generated item expectations; 0 disables buckets.",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Validate inputs and print the plan without writing files.",
    )
    return parser.parse_args()


def load_json_object(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload: Any = json.load(handle)
    except OSError as exc:
        raise ScaleCorpusError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise ScaleCorpusError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise ScaleCorpusError(f"{path} must contain a JSON object")
    return payload


def write_json_if_changed(path: Path, payload: dict[str, Any]) -> bool:
    rendered = json.dumps(payload, indent=2, sort_keys=True) + "\n"
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.exists() and path.read_text(encoding="utf-8") == rendered:
        return False
    path.write_text(rendered, encoding="utf-8")
    return True


def compact_json_byte_size(payload: Any) -> int:
    return len(
        json.dumps(payload, sort_keys=True, separators=(",", ":")).encode("utf-8")
    )


def compact_json_string_byte_size(value: str) -> int:
    return len(json.dumps(value, separators=(",", ":")).encode("utf-8"))


SCALE_FACET_BUCKET_KEY_JSON_BYTES = compact_json_string_byte_size("scale_facet_bucket")


def require_string(value: Any, label: str) -> str:
    if not isinstance(value, str) or not value:
        raise ScaleCorpusError(f"{label} must be a non-empty string")
    return value


def require_non_negative_int(value: Any, label: str) -> int:
    if type(value) is not int or value < 0:
        raise ScaleCorpusError(f"{label} must be a non-negative integer")
    return value


def require_object(value: Any, label: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        raise ScaleCorpusError(f"{label} must be an object")
    return value


def load_template_items(
    manifest_root: Path, template_profile: str
) -> list[TemplateItem]:
    manifest_path = manifest_root / f"{template_profile}.manifest.json"
    payload = load_json_object(manifest_path)
    raw_items = payload.get("items")
    if not isinstance(raw_items, list) or not raw_items:
        raise ScaleCorpusError(f"{manifest_path}: items must be a non-empty array")
    shared_expectations: dict[str, dict[str, Any]] = {}
    for raw_expectation in payload.get("scale_template_expectations", []):
        if not isinstance(raw_expectation, dict):
            continue
        item_id = raw_expectation.get("item_id")
        expected = raw_expectation.get("expected")
        if isinstance(item_id, str) and isinstance(expected, dict):
            shared_expectations[item_id] = dict(expected)

    items: list[TemplateItem] = []
    for index, raw_item in enumerate(raw_items):
        item = require_object(raw_item, f"{manifest_path}: items[{index}]")
        media_class = require_string(
            item.get("media_class"), f"{manifest_path}: items[{index}].media_class"
        )
        if media_class != "native_real":
            continue
        source = require_object(
            item.get("source"), f"{manifest_path}: items[{index}].source"
        )
        expected = item.get("expected")
        if isinstance(expected, dict) and not isinstance(
            expected.get("capabilities"), dict
        ):
            ref = expected.get("scale_template_expectation_ref")
            if isinstance(ref, str) and ref in shared_expectations:
                expected = {**shared_expectations[ref], **expected}
        if isinstance(expected, dict):
            expected = {
                key: value
                for key, value in expected.items()
                if key not in SCALE_EXPECTED_REFERENCE_KEYS
            }
        items.append(
            TemplateItem(
                id=require_string(
                    item.get("id"), f"{manifest_path}: items[{index}].id"
                ),
                relative_path=require_string(
                    item.get("relative_path"),
                    f"{manifest_path}: items[{index}].relative_path",
                ),
                media_class=media_class,
                kind=require_string(
                    item.get("kind"), f"{manifest_path}: items[{index}].kind"
                ),
                format=require_string(
                    item.get("format"), f"{manifest_path}: items[{index}].format"
                ),
                source=dict(source),
                sha256=require_string(
                    item.get("sha256"), f"{manifest_path}: items[{index}].sha256"
                ),
                byte_size=require_non_negative_int(
                    item.get("byte_size"), f"{manifest_path}: items[{index}].byte_size"
                ),
                expected=dict(expected) if isinstance(expected, dict) else None,
            )
        )
    if not items:
        raise ScaleCorpusError(
            f"{manifest_path}: no native_real media items are available for filesystem scale"
        )
    return items


def ensure_template_files(
    corpus_root: Path, template_profile: str, template_items: list[TemplateItem]
) -> None:
    template_dir = corpus_root / template_profile
    missing: list[str] = []
    for item in template_items:
        source_path = template_source_path(template_dir, item)
        if not source_path.is_file():
            missing.append(f"{item.id}: {source_path}")
            continue
        size = source_path.stat().st_size
        if size != item.byte_size:
            missing.append(
                f"{item.id}: {source_path} byte-size expected {item.byte_size}, actual {size}"
            )
            continue
        actual_sha256 = sha256_file(source_path)
        if actual_sha256 != item.sha256:
            missing.append(
                f"{item.id}: {source_path} SHA-256 expected {item.sha256}, actual {actual_sha256}"
            )
    if missing:
        raise ScaleCorpusError(
            "Scale corpus requires materialized real template media. Run "
            f"setup-testdata.py --profile {template_profile} first or provide --corpus-root with template files.\n- "
            + "\n- ".join(missing[:10])
        )


def template_source_path(template_dir: Path, item: TemplateItem) -> Path:
    relative_path = item.relative_path
    if (
        relative_path.startswith("/")
        or "\\" in relative_path
        or "//" in relative_path
        or relative_path.endswith("/")
        or any(part in {"", ".", ".."} for part in relative_path.split("/"))
    ):
        raise ScaleCorpusError(
            f"{item.id}: template relative_path is not safe: {relative_path!r}"
        )
    template_root = template_dir.resolve()
    source_path = (template_root / relative_path).resolve()
    try:
        source_path.relative_to(template_root)
    except ValueError as exc:
        raise ScaleCorpusError(
            f"{item.id}: template source path escapes {template_root}: {source_path}"
        ) from exc
    return source_path


def scale_relative_path(index: int, template: TemplateItem) -> str:
    shard = index // SHARD_SIZE
    leaf = index % SHARD_SIZE
    source_name = Path(template.relative_path).name
    return (
        SCALE_TREE_ROOT / f"shard-{shard:05d}" / f"item-{leaf:04d}-{source_name}"
    ).as_posix()


def scale_item_id(index: int, template: TemplateItem) -> str:
    return f"scale_{index:08d}_{template.id}"


def duplicate_group_id(group_index: int) -> str:
    return f"scale_dup_{group_index:08d}"


def duplicate_group_id_by_index(groups: list[list[int]]) -> dict[int, str]:
    group_ids: dict[int, str] = {}
    for group_index, indices in enumerate(groups):
        group_id = duplicate_group_id(group_index)
        for index in indices:
            group_ids[index] = group_id
    return group_ids


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def prune_unexpected_scale_files(
    corpus_dir: Path, expected_relative_paths: set[str]
) -> None:
    scale_tree = corpus_dir / SCALE_TREE_ROOT
    if not scale_tree.exists():
        return

    for path in sorted(scale_tree.rglob("*"), reverse=True):
        if path.is_dir():
            with contextlib.suppress(OSError):
                path.rmdir()
            continue
        relative_path = path.relative_to(corpus_dir).as_posix()
        if relative_path not in expected_relative_paths:
            path.unlink()


def probe_hardlink_mode(
    template_path: Path, corpus_dir: Path, requested_mode: MaterializationMode
) -> ResolvedMaterializationMode:
    if requested_mode == "copy":
        return "copy"
    probe_path = corpus_dir / ".hardlink-probe"
    probe_path.parent.mkdir(parents=True, exist_ok=True)
    probe_path.unlink(missing_ok=True)
    try:
        os.link(template_path, probe_path)
    except OSError as exc:
        if requested_mode == "hardlink" or exc.errno not in LINK_FALLBACK_ERRNOS:
            raise ScaleCorpusError(
                f"Hardlink probe failed for {template_path} -> {probe_path}: {exc}"
            ) from exc
        return "copy"
    finally:
        probe_path.unlink(missing_ok=True)
    return "hardlink"


def materialize_file(
    source: Path, destination: Path, mode: ResolvedMaterializationMode
) -> None:
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.unlink(missing_ok=True)
    if mode == "hardlink":
        os.link(source, destination)
    else:
        shutil.copy2(source, destination)


def existing_file_is_valid(
    source: Path,
    destination: Path,
    template: TemplateItem,
    mode: ResolvedMaterializationMode,
) -> bool:
    if not destination.is_file():
        return False
    try:
        source_stat = source.stat()
        destination_stat = destination.stat()
    except OSError:
        return False
    if destination_stat.st_size != template.byte_size:
        return False
    if mode == "hardlink":
        return (
            destination_stat.st_dev == source_stat.st_dev
            and destination_stat.st_ino == source_stat.st_ino
        )
    if (
        destination_stat.st_dev == source_stat.st_dev
        and destination_stat.st_ino == source_stat.st_ino
    ):
        return False
    if abs(destination_stat.st_mtime - source_stat.st_mtime) >= 1.0:
        return False
    try:
        return sha256_file(destination) == template.sha256
    except OSError:
        return False


def scale_manifest_item(
    index: int,
    relative_path: str,
    template: TemplateItem,
    duplicate_group: str | None,
    facet_cardinality: int,
) -> dict[str, Any]:
    if not isinstance(template.expected, dict) or not isinstance(
        template.expected.get("capabilities"), dict
    ):
        raise ScaleCorpusError(
            f"Scale template item {template.id!r} must declare expected.capabilities"
        )
    expected = scale_item_expected_ref(index, template, facet_cardinality)
    item: dict[str, Any] = {
        "id": scale_item_id(index, template),
        "relative_path": relative_path,
        "media_class": template.media_class,
        "kind": template.kind,
        "format": template.format,
        "source": template.source,
        "sha256": template.sha256,
        "byte_size": template.byte_size,
        "expected": expected,
    }
    if duplicate_group is not None:
        item["groups"] = {"duplicate_group": duplicate_group}
    return item


def scale_item_expected_ref(
    index: int, template: TemplateItem, facet_cardinality: int
) -> dict[str, Any]:
    expected: dict[str, Any] = {
        "scale_template_expectation_ref": template.id,
        "scale_template_item_id": template.id,
        "scale_template_relative_path": template.relative_path,
    }
    if facet_cardinality > 0:
        expected["scale_facet_bucket"] = f"scale_bucket_{index % facet_cardinality:06d}"
    return expected


def scale_item_expected_ref_base_byte_size(template: TemplateItem) -> int:
    entries = [
        ("scale_template_expectation_ref", template.id),
        ("scale_template_item_id", template.id),
        ("scale_template_relative_path", template.relative_path),
    ]
    return (
        2
        + sum(
            compact_json_string_byte_size(key)
            + 1
            + compact_json_string_byte_size(value)
            for key, value in entries
        )
        + len(entries)
        - 1
    )


def scale_item_expected_ref_byte_size(
    index: int, template_base_byte_size: int, facet_cardinality: int
) -> int:
    if facet_cardinality <= 0:
        return template_base_byte_size
    facet_bucket = f"scale_bucket_{index % facet_cardinality:06d}"
    facet_entry_size = SCALE_FACET_BUCKET_KEY_JSON_BYTES + 1 + len(facet_bucket) + 2
    return template_base_byte_size + 1 + facet_entry_size


def scale_template_expectations(
    template_items: list[TemplateItem],
) -> list[dict[str, Any]]:
    expectations: list[dict[str, Any]] = []
    for template in template_items:
        if not isinstance(template.expected, dict) or not isinstance(
            template.expected.get("capabilities"), dict
        ):
            raise ScaleCorpusError(
                f"Scale template item {template.id!r} must declare expected.capabilities"
            )
        expectations.append(
            {
                "item_id": template.id,
                "relative_path": template.relative_path,
                "expected": template.expected,
            }
        )
    return expectations


def scale_manifest_bounds(
    *,
    items: int,
    assignments: list[TemplateItem],
    template_expectations: list[dict[str, Any]],
    facet_cardinality: int,
) -> dict[str, Any]:
    expected_bytes_by_template_id: dict[str, int] = {}
    generated_expected_ref_base_bytes_by_template_id: dict[str, int] = {}
    duplicated_expectation_bytes = 0
    generated_item_expectation_ref_bytes = 0
    for index, template in enumerate(assignments):
        if template.id not in expected_bytes_by_template_id:
            expected_bytes_by_template_id[template.id] = compact_json_byte_size(
                template.expected
            )
            generated_expected_ref_base_bytes_by_template_id[template.id] = (
                scale_item_expected_ref_base_byte_size(template)
            )
        duplicated_expectation_bytes += expected_bytes_by_template_id[template.id]
        generated_item_expectation_ref_bytes += scale_item_expected_ref_byte_size(
            index,
            generated_expected_ref_base_bytes_by_template_id[template.id],
            facet_cardinality,
        )
    template_expectations_bytes = compact_json_byte_size(template_expectations)
    return {
        "expected_representation": "scale_template_expectation_ref",
        "items": items,
        "template_items": len(template_expectations),
        "template_expectations_bytes": template_expectations_bytes,
        "generated_item_expectation_ref_bytes": generated_item_expectation_ref_bytes,
        "duplicated_template_expectation_bytes_avoided": max(
            0, duplicated_expectation_bytes - template_expectations_bytes
        ),
    }


def generated_duplicate_groups(
    groups: list[list[int]], assignments: list[TemplateItem]
) -> list[dict[str, Any]]:
    payload: list[dict[str, Any]] = []
    for group_index, indices in enumerate(groups):
        canonical_index = indices[0]
        canonical_template = assignments[canonical_index]
        payload.append(
            {
                "id": duplicate_group_id(group_index),
                "type": "exact_content",
                "members": [
                    scale_item_id(index, assignments[index]) for index in indices
                ],
                "expected_canonical": scale_item_id(
                    canonical_index, canonical_template
                ),
                "reason": "Generated filesystem scale exact-content group covering every item with this real source template hash.",
            }
        )
    return payload


def write_group_manifest(
    manifest_root: Path,
    generated_at: str,
    duplicate_groups_payload: list[dict[str, Any]],
) -> Path:
    group_manifest_path = manifest_root / f"{SCALE_PROFILE}.groups.json"
    write_json_if_changed(
        group_manifest_path,
        {
            "$schema": "group-manifest.schema.json",
            "schema_version": 1,
            "corpus_id": SCALE_PROFILE,
            "generated_at": generated_at,
            "description": "Generated filesystem scale corpus groups with deterministic duplicate-density controls.",
            "duplicate_groups": duplicate_groups_payload,
            "similarity_groups": [],
            "related_asset_groups": [],
        },
    )
    return group_manifest_path


def build_scale_corpus(
    *,
    items: int,
    corpus_root: Path,
    manifest_root: Path,
    template_profile: str = DEFAULT_TEMPLATE_PROFILE,
    materialization_mode: MaterializationMode = "auto",
    duplicate_density: float = 0.0,
    facet_cardinality: int = 0,
    dry_run: bool = False,
) -> MaterializedScaleCorpus:
    if items <= 0:
        raise ScaleCorpusError("--items must be a positive integer")
    if template_profile == SCALE_PROFILE:
        raise ScaleCorpusError(
            "--template-profile scale is not allowed because source and destination trees would overlap"
        )
    try:
        duplicate_density = validate_duplicate_density(float(duplicate_density))
        facet_cardinality = validate_facet_cardinality(facet_cardinality)
    except ValueError as exc:
        raise ScaleCorpusError(str(exc)) from exc

    corpus_root = corpus_root.resolve()
    manifest_root = manifest_root.resolve()
    corpus_dir = corpus_root / SCALE_PROFILE
    template_dir = corpus_root / template_profile
    template_items = load_template_items(manifest_root, template_profile)
    assignments = template_assignments(items, template_items, duplicate_density)
    generated_duplicate_index_groups = duplicate_index_groups(
        assignments, lambda template: template.sha256
    )
    generated_duplicate_group_ids = duplicate_group_id_by_index(
        generated_duplicate_index_groups
    )
    generated_duplicate_group_count = len(generated_duplicate_index_groups)
    generated_duplicate_item_count = sum(
        len(indices) for indices in generated_duplicate_index_groups
    )
    duplicate_density_actual = generated_duplicate_item_count / items
    ensure_template_files(corpus_root, template_profile, template_items)
    first_template_path = template_source_path(template_dir, template_items[0])
    resolved_mode = "copy" if materialization_mode == "copy" else "hardlink"
    if not dry_run:
        corpus_dir.mkdir(parents=True, exist_ok=True)
        resolved_mode = probe_hardlink_mode(
            first_template_path, corpus_dir, materialization_mode
        )

    generated_items: list[dict[str, Any]] = []
    links_created = 0
    copies_created = 0
    files_reused = 0
    bytes_represented = 0
    expected_relative_paths: set[str] = set()
    for index, template in enumerate(assignments):
        relative_path = scale_relative_path(index, template)
        expected_relative_paths.add(relative_path)
        generated_items.append(
            scale_manifest_item(
                index,
                relative_path,
                template,
                generated_duplicate_group_ids.get(index),
                facet_cardinality,
            )
        )
        bytes_represented += template.byte_size
    referenced_template_ids = {template.id for template in assignments}
    generated_template_expectations = scale_template_expectations(
        [
            template
            for template in template_items
            if template.id in referenced_template_ids
        ]
    )
    generated_manifest_bounds = scale_manifest_bounds(
        items=items,
        assignments=assignments,
        template_expectations=generated_template_expectations,
        facet_cardinality=facet_cardinality,
    )

    if not dry_run:
        for index, template in enumerate(assignments):
            relative_path = scale_relative_path(index, template)
            source_path = template_source_path(template_dir, template)
            destination_path = corpus_dir / relative_path
            if existing_file_is_valid(
                source_path, destination_path, template, resolved_mode
            ):
                files_reused += 1
                continue
            try:
                materialize_file(source_path, destination_path, resolved_mode)
            except OSError as exc:
                if (
                    materialization_mode == "auto"
                    and resolved_mode == "hardlink"
                    and exc.errno in LINK_FALLBACK_ERRNOS
                ):
                    resolved_mode = "copy"
                    links_created = 0
                    copies_created = 0
                    files_reused = 0
                    for retry_index, retry_template in enumerate(assignments):
                        retry_relative_path = scale_relative_path(
                            retry_index, retry_template
                        )
                        retry_source_path = template_source_path(
                            template_dir, retry_template
                        )
                        retry_destination_path = corpus_dir / retry_relative_path
                        try:
                            materialize_file(
                                retry_source_path, retry_destination_path, resolved_mode
                            )
                        except OSError as retry_exc:
                            raise ScaleCorpusError(
                                f"Unable to materialize {retry_relative_path} from {retry_template.relative_path}: {retry_exc}"
                            ) from retry_exc
                        copies_created += 1
                    break
                raise ScaleCorpusError(
                    f"Unable to materialize {relative_path} from {template.relative_path}: {exc}"
                ) from exc
            if resolved_mode == "hardlink":
                links_created += 1
            else:
                copies_created += 1

    manifest_output_root = corpus_dir / GENERATED_MANIFEST_DIR
    manifest_path = manifest_output_root / f"{SCALE_PROFILE}.manifest.json"
    group_manifest_path = manifest_output_root / f"{SCALE_PROFILE}.groups.json"
    if not dry_run:
        prune_unexpected_scale_files(corpus_dir, expected_relative_paths)
        write_json_if_changed(
            manifest_path,
            {
                "$schema": "corpus-manifest.schema.json",
                "schema_version": 1,
                "corpus_id": SCALE_PROFILE,
                "generated_at": GENERATED_AT,
                "description": (
                    f"Generated filesystem scale corpus with {items} real-media entries materialized by "
                    f"{resolved_mode} from the {template_profile} template corpus. Generated items reference "
                    "scale_template_expectations instead of duplicating template capabilities."
                ),
                "scale_manifest_bounds": generated_manifest_bounds,
                "scale_template_expectations": generated_template_expectations,
                "items": generated_items,
            },
        )
        group_manifest_path = write_group_manifest(
            manifest_output_root,
            GENERATED_AT,
            generated_duplicate_groups(generated_duplicate_index_groups, assignments),
        )
        validate_generated_manifests(manifest_output_root)

    return MaterializedScaleCorpus(
        items=items,
        manifest_path=manifest_path,
        group_manifest_path=group_manifest_path,
        materialization_mode=resolved_mode,
        template_profile=template_profile,
        template_items=len(template_items),
        links_created=links_created,
        copies_created=copies_created,
        files_reused=files_reused,
        bytes_represented=bytes_represented,
        duplicate_density=duplicate_density,
        duplicate_density_actual=duplicate_density_actual,
        duplicate_groups=generated_duplicate_group_count,
        duplicate_items=generated_duplicate_item_count,
        facet_cardinality=facet_cardinality,
        template_expectations_bytes=generated_manifest_bounds[
            "template_expectations_bytes"
        ],
        generated_item_expectation_ref_bytes=generated_manifest_bounds[
            "generated_item_expectation_ref_bytes"
        ],
        duplicated_template_expectation_bytes_avoided=generated_manifest_bounds[
            "duplicated_template_expectation_bytes_avoided"
        ],
    )


def main() -> int:
    args = parse_args()
    try:
        result = build_scale_corpus(
            items=args.items,
            corpus_root=args.corpus_root,
            manifest_root=args.manifest_root,
            template_profile=args.template_profile,
            materialization_mode=args.materialization_mode,
            duplicate_density=args.duplicate_density,
            facet_cardinality=args.facet_cardinality,
            dry_run=args.dry_run,
        )
    except ScaleCorpusError as exc:
        print(f"Scale corpus materialization failed: {exc}", file=sys.stderr)
        return 1

    prefix = (
        "Scale corpus dry-run complete"
        if args.dry_run
        else "Scale corpus materialization complete"
    )
    print(f"{prefix}: {result.items} item(s) via {result.materialization_mode}")
    print(
        f"Template profile: {result.template_profile} ({result.template_items} item(s))"
    )
    print(f"Manifest: {result.manifest_path}")
    print(f"Group manifest: {result.group_manifest_path}")
    print(f"Bytes represented: {result.bytes_represented}")
    print(
        f"Duplicate groups: {result.duplicate_groups} ({result.duplicate_items} item(s), actual density {result.duplicate_density_actual:.6f})"
    )
    print(f"Facet cardinality: {result.facet_cardinality}")
    print(f"Template expectations bytes: {result.template_expectations_bytes}")
    print(
        f"Generated item expectation ref bytes: {result.generated_item_expectation_ref_bytes}"
    )
    print(
        f"Duplicated template expectation bytes avoided: {result.duplicated_template_expectation_bytes_avoided}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
