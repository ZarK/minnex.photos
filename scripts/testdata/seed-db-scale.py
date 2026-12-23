#!/usr/bin/env python3
"""Seed an database-scale corpus from real manifest templates."""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import sqlite3
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any

from scale_controls import (
    ASSIGNMENT_STRATEGY_VERSION,
    duplicate_index_groups,
    template_assignments,
    validate_duplicate_density,
    validate_facet_cardinality,
)


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_CORPUS_ROOT = ROOT / "testdata" / "corpora"
DEFAULT_MANIFEST_ROOT = ROOT / "testdata" / "manifests"
DEFAULT_EXPECTED_ROOT = ROOT / "testdata" / "expected"
DEFAULT_TEMPLATE_PROFILE = "import-10k"
SCALE_PROFILE = "scale"
DB_SCALE_PROFILE = "scale-1m-db"
DB_SCALE_LABEL = "db_scale"
DB_SCALE_SCHEMA_VERSION = 2
GENERATED_DB_SCALE_DIR = ".generated-db-scale"
GENERATED_AT = "2026-04-26T00:00:00Z"
BATCH_SIZE = 5000


@dataclass(frozen=True)
class TemplateRow:
    id: str
    relative_path: str
    media_class: str
    kind: str
    format: str
    source: dict[str, Any]
    sha256: str
    byte_size: int
    canonical_fields: dict[str, Any]


@dataclass(frozen=True)
class DbScaleSeed:
    items: int
    database_path: Path
    summary_path: Path
    template_profile: str
    template_items: int
    rows_seeded: int
    rows_reused: int
    facets_seeded: int
    template_signature: str
    duplicate_density: float
    duplicate_density_actual: float
    duplicate_groups_seeded: int
    duplicate_items_seeded: int
    facet_cardinality: int
    profile: str = DB_SCALE_PROFILE
    label: str = DB_SCALE_LABEL


class DbScaleSeedError(Exception):
    pass


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Seed an database-scale corpus from real manifest templates."
    )
    parser.add_argument(
        "--items", type=int, required=True, help="Number of database rows to seed."
    )
    parser.add_argument(
        "--corpus-root",
        type=Path,
        default=DEFAULT_CORPUS_ROOT,
        help="Directory that contains materialized and generated corpus profiles.",
    )
    parser.add_argument(
        "--manifest-root",
        type=Path,
        default=DEFAULT_MANIFEST_ROOT,
        help="Directory containing manifest and group JSON files.",
    )
    parser.add_argument(
        "--expected-root",
        type=Path,
        default=DEFAULT_EXPECTED_ROOT,
        help="Directory containing expected output manifests.",
    )
    parser.add_argument(
        "--template-profile",
        default=DEFAULT_TEMPLATE_PROFILE,
        help="Existing real-media profile to use as the database row template pool.",
    )
    parser.add_argument(
        "--duplicate-density",
        type=float,
        default=0.0,
        help="Fraction of seeded rows to place into explicit exact-duplicate pairs, from 0.0 to 1.0.",
    )
    parser.add_argument(
        "--facet-cardinality",
        type=int,
        default=0,
        help="Number of deterministic high-cardinality facet buckets to seed; 0 disables controlled buckets.",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Validate inputs and print the plan without writing files.",
    )
    return parser.parse_args()


def load_testdata_module(module_name: str, filename: str) -> Any:
    module_path = Path(__file__).with_name(filename)
    spec = importlib.util.spec_from_file_location(module_name, module_path)
    if spec is None or spec.loader is None:
        raise DbScaleSeedError(f"Unable to load {module_path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


def validate_template_manifests(manifest_root: Path, template_profile: str) -> None:
    corpus_validator = load_testdata_module(
        "validate_corpus_manifest_schema", "validate-corpus-manifest-schema.py"
    )
    group_validator = load_testdata_module(
        "validate_group_manifest_schema", "validate-group-manifest-schema.py"
    )
    corpus_schema = corpus_validator.load_json_object(corpus_validator.DEFAULT_SCHEMA)
    group_schema = group_validator.load_json_object(group_validator.DEFAULT_SCHEMA)
    corpus_path = manifest_root / f"{template_profile}.manifest.json"
    group_path = manifest_root / f"{template_profile}.groups.json"
    errors: list[str] = []
    errors.extend(corpus_validator.validate_schema(corpus_schema))
    errors.extend(
        corpus_validator.validate_manifest_instances(
            corpus_schema, manifest_root, [corpus_path]
        )
    )
    errors.extend(group_validator.validate_schema(group_schema))
    errors.extend(
        group_validator.validate_manifest_instances(
            group_schema, manifest_root, [group_path]
        )
    )
    if errors:
        raise DbScaleSeedError(
            "Template manifest validation failed:\n- " + "\n- ".join(errors)
        )


def load_json_object(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload: Any = json.load(handle)
    except OSError as exc:
        raise DbScaleSeedError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise DbScaleSeedError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise DbScaleSeedError(f"{path} must contain a JSON object")
    return payload


def require_string(value: Any, label: str) -> str:
    if not isinstance(value, str) or not value:
        raise DbScaleSeedError(f"{label} must be a non-empty string")
    return value


def require_non_negative_int(value: Any, label: str) -> int:
    if type(value) is not int or value < 0:
        raise DbScaleSeedError(f"{label} must be a non-negative integer")
    return value


def safe_relative_path(value: str, label: str) -> str:
    if (
        value.startswith("/")
        or "\\" in value
        or "//" in value
        or value.endswith("/")
        or any(part in {"", ".", ".."} for part in value.split("/"))
    ):
        raise DbScaleSeedError(f"{label} must be a safe relative path: {value!r}")
    return value


def load_resolution_fields(
    expected_root: Path, template_profile: str
) -> dict[str, dict[str, Any]]:
    expected_path = expected_root / "resolution" / f"{template_profile}.expected.json"
    if not expected_path.is_file():
        return {}
    payload = load_json_object(expected_path)
    items = payload.get("items")
    item_label = "items"
    if items is None:
        items = payload.get("template_expectations")
        item_label = "template_expectations"
    if not isinstance(items, list):
        raise DbScaleSeedError(
            f"{expected_path}: items or template_expectations must be an array"
        )
    fields_by_item: dict[str, dict[str, Any]] = {}
    for index, raw_item in enumerate(items):
        if not isinstance(raw_item, dict):
            raise DbScaleSeedError(
                f"{expected_path}: {item_label}[{index}] must be an object"
            )
        source = raw_item.get("source")
        canonical_fields = raw_item.get("canonical_fields")
        if item_label == "template_expectations":
            item_id = raw_item.get("item_id")
        elif isinstance(source, dict):
            item_id = source.get("item_id")
        else:
            item_id = None
        if isinstance(canonical_fields, dict) and item_id is not None:
            item_id = require_string(
                item_id, f"{expected_path}: {item_label}[{index}].item_id"
            )
            fields_by_item[item_id] = dict(canonical_fields)
    return fields_by_item


def fallback_canonical_fields(item: dict[str, Any]) -> dict[str, Any]:
    return {
        "captured_at": None,
        "latitude": None,
        "longitude": None,
        "altitude": None,
        "camera_make": None,
        "camera_model": None,
        "mime_type": f"image/{item.get('format', 'unknown')}",
        "width": None,
        "height": None,
        "aspect_ratio": None,
        "duration_seconds": None,
        "display_name": Path(
            require_string(item.get("relative_path"), "relative_path")
        ).stem,
    }


def load_template_rows(
    manifest_root: Path, expected_root: Path, template_profile: str
) -> list[TemplateRow]:
    if template_profile == SCALE_PROFILE:
        raise DbScaleSeedError(
            "--template-profile scale is not allowed because db_scale must derive from real source templates"
        )
    validate_template_manifests(manifest_root, template_profile)
    manifest_path = manifest_root / f"{template_profile}.manifest.json"
    payload = load_json_object(manifest_path)
    raw_items = payload.get("items")
    if not isinstance(raw_items, list) or not raw_items:
        raise DbScaleSeedError(f"{manifest_path}: items must be a non-empty array")
    resolution_by_item = load_resolution_fields(expected_root, template_profile)

    rows: list[TemplateRow] = []
    for index, raw_item in enumerate(raw_items):
        if not isinstance(raw_item, dict):
            raise DbScaleSeedError(f"{manifest_path}: items[{index}] must be an object")
        media_class = require_string(
            raw_item.get("media_class"), f"{manifest_path}: items[{index}].media_class"
        )
        if media_class != "native_real":
            continue
        item_id = require_string(
            raw_item.get("id"), f"{manifest_path}: items[{index}].id"
        )
        relative_path = safe_relative_path(
            require_string(
                raw_item.get("relative_path"),
                f"{manifest_path}: items[{index}].relative_path",
            ),
            f"{manifest_path}: items[{index}].relative_path",
        )
        source = raw_item.get("source")
        if not isinstance(source, dict):
            raise DbScaleSeedError(
                f"{manifest_path}: items[{index}].source must be an object"
            )
        rows.append(
            TemplateRow(
                id=item_id,
                relative_path=relative_path,
                media_class=media_class,
                kind=require_string(
                    raw_item.get("kind"), f"{manifest_path}: items[{index}].kind"
                ),
                format=require_string(
                    raw_item.get("format"), f"{manifest_path}: items[{index}].format"
                ),
                source=dict(source),
                sha256=require_string(
                    raw_item.get("sha256"), f"{manifest_path}: items[{index}].sha256"
                ),
                byte_size=require_non_negative_int(
                    raw_item.get("byte_size"),
                    f"{manifest_path}: items[{index}].byte_size",
                ),
                canonical_fields=resolution_by_item.get(
                    item_id, fallback_canonical_fields(raw_item)
                ),
            )
        )
    if not rows:
        raise DbScaleSeedError(
            f"{manifest_path}: no native_real media items are available for db_scale"
        )
    return rows


def generated_asset_id(index: int, template: TemplateRow) -> str:
    return f"asset_scale_{index:08d}_{template.id}"


def generated_virtual_media_id(index: int, template: TemplateRow) -> str:
    return f"vm_scale_{index:08d}_{template.id}"


def duplicate_group_id(group_index: int) -> str:
    return f"db_scale_dup_{group_index:08d}"


def duplicate_group_lookup(groups: list[list[int]]) -> dict[int, tuple[str, str]]:
    lookup: dict[int, tuple[str, str]] = {}
    for group_index, indices in enumerate(groups):
        group_id = duplicate_group_id(group_index)
        for member_position, index in enumerate(indices):
            lookup[index] = (
                group_id,
                "canonical" if member_position == 0 else "duplicate",
            )
    return lookup


def generated_relative_path(index: int, template: TemplateRow) -> str:
    return f"db-scale/shard-{index // 1000:05d}/row-{index % 1000:04d}-{Path(template.relative_path).name}"


def source_dataset(template: TemplateRow) -> str:
    dataset = (
        template.source.get("dataset")
        or template.source.get("source_id")
        or template.source.get("id")
    )
    return str(dataset) if dataset else "unknown"


def template_signature(
    template_profile: str,
    templates: list[TemplateRow],
    duplicate_density: float,
    facet_cardinality: int,
) -> str:
    payload = {
        "schema_version": DB_SCALE_SCHEMA_VERSION,
        "profile": DB_SCALE_PROFILE,
        "label": DB_SCALE_LABEL,
        "template_profile": template_profile,
        "duplicate_density": duplicate_density,
        "facet_cardinality": facet_cardinality,
        "assignment_strategy_version": ASSIGNMENT_STRATEGY_VERSION,
        "templates": [
            {
                "id": template.id,
                "relative_path": template.relative_path,
                "sha256": template.sha256,
                "byte_size": template.byte_size,
                "kind": template.kind,
                "format": template.format,
                "media_class": template.media_class,
                "canonical_fields": template.canonical_fields,
            }
            for template in templates
        ],
    }
    rendered = json.dumps(payload, sort_keys=True, separators=(",", ":"))
    return hashlib.sha256(rendered.encode("utf-8")).hexdigest()


def row_values(
    index: int,
    template: TemplateRow,
    duplicate_group_id_value: str | None,
    duplicate_role: str | None,
    facet_cardinality: int,
) -> tuple[tuple[Any, ...], tuple[Any, ...], list[tuple[Any, ...]]]:
    asset_id = generated_asset_id(index, template)
    vm_id = generated_virtual_media_id(index, template)
    canonical = template.canonical_fields
    dataset = source_dataset(template)
    relative_path = generated_relative_path(index, template)
    asset = (
        asset_id,
        DB_SCALE_LABEL,
        index,
        template.id,
        template.relative_path,
        relative_path,
        template.sha256,
        template.byte_size,
        template.kind,
        template.format,
        template.media_class,
        dataset,
        duplicate_group_id_value,
        duplicate_role,
    )
    vm = (
        vm_id,
        asset_id,
        DB_SCALE_LABEL,
        index,
        template.id,
        canonical.get("display_name") or Path(template.relative_path).stem,
        canonical.get("captured_at"),
        canonical.get("camera_make"),
        canonical.get("camera_model"),
        canonical.get("mime_type"),
        canonical.get("width"),
        canonical.get("height"),
        canonical.get("aspect_ratio"),
        canonical.get("duration_seconds"),
        template.kind,
        template.format,
        template.media_class,
        dataset,
        relative_path,
        duplicate_group_id_value,
        duplicate_role,
    )
    facets = [
        (vm_id, "format", template.format),
        (vm_id, "media_kind", template.kind),
        (vm_id, "media_class", template.media_class),
        (vm_id, "source_dataset", dataset),
    ]
    if canonical.get("camera_make"):
        facets.append((vm_id, "camera_make", str(canonical["camera_make"])))
    if canonical.get("camera_model"):
        facets.append((vm_id, "camera_model", str(canonical["camera_model"])))
    if facet_cardinality > 0:
        facets.append(
            (
                vm_id,
                "scale_facet_bucket",
                f"scale_bucket_{index % facet_cardinality:06d}",
            )
        )
    if duplicate_group_id_value is not None:
        facets.append((vm_id, "duplicate_group", duplicate_group_id_value))
    return asset, vm, facets


def create_schema(connection: sqlite3.Connection) -> None:
    connection.executescript(
        """
        PRAGMA journal_mode = OFF;
        PRAGMA synchronous = OFF;
        PRAGMA temp_store = MEMORY;
        CREATE TABLE scale_seed_metadata (
          key TEXT PRIMARY KEY,
          value TEXT NOT NULL
        );
        CREATE TABLE db_scale_duplicate_groups (
          id TEXT PRIMARY KEY,
          type TEXT NOT NULL CHECK (type = 'exact_content'),
          expected_canonical_virtual_media_id TEXT NOT NULL,
          source_sha256 TEXT NOT NULL,
          member_count INTEGER NOT NULL CHECK (member_count >= 2)
        );
        CREATE TABLE db_scale_assets (
          id TEXT PRIMARY KEY,
          scale_label TEXT NOT NULL CHECK (scale_label = 'db_scale'),
          row_index INTEGER NOT NULL UNIQUE,
          template_item_id TEXT NOT NULL,
          template_relative_path TEXT NOT NULL,
          relative_path TEXT NOT NULL UNIQUE,
          sha256 TEXT NOT NULL,
          byte_size INTEGER NOT NULL,
          kind TEXT NOT NULL,
          format TEXT NOT NULL,
          media_class TEXT NOT NULL,
          source_dataset TEXT NOT NULL,
          duplicate_group_id TEXT REFERENCES db_scale_duplicate_groups(id) ON DELETE SET NULL,
          duplicate_role TEXT CHECK (duplicate_role IS NULL OR duplicate_role IN ('canonical', 'duplicate'))
        );
        CREATE TABLE db_scale_virtual_media (
          id TEXT PRIMARY KEY,
          asset_id TEXT NOT NULL UNIQUE REFERENCES db_scale_assets(id) ON DELETE CASCADE,
          scale_label TEXT NOT NULL CHECK (scale_label = 'db_scale'),
          row_index INTEGER NOT NULL UNIQUE,
          template_item_id TEXT NOT NULL,
          display_name TEXT NOT NULL,
          captured_at TEXT,
          camera_make TEXT,
          camera_model TEXT,
          mime_type TEXT,
          width INTEGER,
          height INTEGER,
          aspect_ratio REAL,
          duration_seconds REAL,
          kind TEXT NOT NULL,
          format TEXT NOT NULL,
          media_class TEXT NOT NULL,
          source_dataset TEXT NOT NULL,
          relative_path TEXT NOT NULL,
          duplicate_group_id TEXT REFERENCES db_scale_duplicate_groups(id) ON DELETE SET NULL,
          duplicate_role TEXT CHECK (duplicate_role IS NULL OR duplicate_role IN ('canonical', 'duplicate'))
        );
        CREATE TABLE db_scale_duplicate_group_members (
          group_id TEXT NOT NULL REFERENCES db_scale_duplicate_groups(id) ON DELETE CASCADE,
          virtual_media_id TEXT NOT NULL REFERENCES db_scale_virtual_media(id) ON DELETE CASCADE,
          row_index INTEGER NOT NULL,
          member_role TEXT NOT NULL CHECK (member_role IN ('canonical', 'duplicate')),
          PRIMARY KEY (group_id, virtual_media_id),
          UNIQUE (virtual_media_id)
        );
        CREATE TABLE db_scale_facets (
          virtual_media_id TEXT NOT NULL REFERENCES db_scale_virtual_media(id) ON DELETE CASCADE,
          facet_id TEXT NOT NULL,
          facet_value TEXT NOT NULL,
          PRIMARY KEY (virtual_media_id, facet_id, facet_value)
        );
        CREATE TABLE db_scale_browsing_hierarchy (
          dimension_id TEXT NOT NULL,
          path TEXT NOT NULL,
          item_count INTEGER NOT NULL,
          PRIMARY KEY (dimension_id, path)
        );
        CREATE INDEX idx_db_scale_vm_format ON db_scale_virtual_media(format, id);
        CREATE INDEX idx_db_scale_vm_kind ON db_scale_virtual_media(kind, id);
        CREATE INDEX idx_db_scale_vm_dataset ON db_scale_virtual_media(source_dataset, id);
        CREATE INDEX idx_db_scale_vm_grid ON db_scale_virtual_media(relative_path, id);
        CREATE INDEX idx_db_scale_facets_lookup ON db_scale_facets(facet_id, facet_value, virtual_media_id);
        """
    )


def seed_database(
    database_path: Path,
    items: int,
    assignments: list[TemplateRow],
    template_items: int,
    signature: str,
    duplicate_density: float,
    duplicate_index_groups_value: list[list[int]],
    duplicate_lookup: dict[int, tuple[str, str]],
    facet_cardinality: int,
) -> tuple[int, int]:
    temporary_path = database_path.with_suffix(database_path.suffix + ".tmp")
    temporary_path.unlink(missing_ok=True)
    database_path.parent.mkdir(parents=True, exist_ok=True)
    connection = sqlite3.connect(temporary_path)
    try:
        connection.execute("PRAGMA foreign_keys = ON")
        create_schema(connection)
        connection.executemany(
            "INSERT INTO scale_seed_metadata(key, value) VALUES (?, ?)",
            [
                ("schema_version", str(DB_SCALE_SCHEMA_VERSION)),
                ("profile", DB_SCALE_PROFILE),
                ("label", DB_SCALE_LABEL),
                ("generated_at", GENERATED_AT),
                ("items", str(items)),
                ("template_items", str(template_items)),
                ("template_signature", signature),
                ("assignment_strategy_version", str(ASSIGNMENT_STRATEGY_VERSION)),
                ("duplicate_density", str(duplicate_density)),
                (
                    "duplicate_density_actual",
                    str(
                        sum(len(indices) for indices in duplicate_index_groups_value)
                        / items
                    ),
                ),
                ("duplicate_groups_seeded", str(len(duplicate_index_groups_value))),
                (
                    "duplicate_items_seeded",
                    str(sum(len(indices) for indices in duplicate_index_groups_value)),
                ),
                ("facet_cardinality", str(facet_cardinality)),
            ],
        )
        asset_batch: list[tuple[Any, ...]] = []
        vm_batch: list[tuple[Any, ...]] = []
        facet_batch: list[tuple[Any, ...]] = []
        duplicate_group_batch: list[tuple[Any, ...]] = []
        duplicate_group_member_batch: list[tuple[Any, ...]] = []
        hierarchy_counts: dict[tuple[str, str], int] = {}
        for group_index, indices in enumerate(duplicate_index_groups_value):
            canonical_index = indices[0]
            canonical_template = assignments[canonical_index]
            duplicate_group_batch.append(
                (
                    duplicate_group_id(group_index),
                    "exact_content",
                    generated_virtual_media_id(canonical_index, canonical_template),
                    canonical_template.sha256,
                    len(indices),
                )
            )
            for member_position, member_index in enumerate(indices):
                member_template = assignments[member_index]
                duplicate_group_member_batch.append(
                    (
                        duplicate_group_id(group_index),
                        generated_virtual_media_id(member_index, member_template),
                        member_index,
                        "canonical" if member_position == 0 else "duplicate",
                    )
                )
        connection.executemany(
            """
            INSERT INTO db_scale_duplicate_groups(
              id, type, expected_canonical_virtual_media_id, source_sha256, member_count
            ) VALUES (?, ?, ?, ?, ?)
            """,
            duplicate_group_batch,
        )
        for index, template in enumerate(assignments):
            duplicate_group_id_value, duplicate_role = duplicate_lookup.get(
                index, (None, None)
            )
            asset, vm, facets = row_values(
                index,
                template,
                duplicate_group_id_value,
                duplicate_role,
                facet_cardinality,
            )
            asset_batch.append(asset)
            vm_batch.append(vm)
            facet_batch.extend(facets)
            hierarchy_counts[("kind", template.kind)] = (
                hierarchy_counts.get(("kind", template.kind), 0) + 1
            )
            hierarchy_counts[("format", template.format)] = (
                hierarchy_counts.get(("format", template.format), 0) + 1
            )
            if len(asset_batch) >= BATCH_SIZE:
                flush_batches(connection, asset_batch, vm_batch, facet_batch)
        flush_batches(connection, asset_batch, vm_batch, facet_batch)
        connection.executemany(
            """
            INSERT INTO db_scale_duplicate_group_members(
              group_id, virtual_media_id, row_index, member_role
            ) VALUES (?, ?, ?, ?)
            """,
            duplicate_group_member_batch,
        )
        connection.executemany(
            "INSERT INTO db_scale_browsing_hierarchy(dimension_id, path, item_count) VALUES (?, ?, ?)",
            [
                (dimension, path, count)
                for (dimension, path), count in sorted(hierarchy_counts.items())
            ],
        )
        connection.commit()
        facet_count = connection.execute(
            "SELECT COUNT(*) FROM db_scale_facets"
        ).fetchone()[0]
    finally:
        connection.close()
    temporary_path.replace(database_path)
    return items, int(facet_count)


def flush_batches(
    connection: sqlite3.Connection,
    asset_batch: list[tuple[Any, ...]],
    vm_batch: list[tuple[Any, ...]],
    facet_batch: list[tuple[Any, ...]],
) -> None:
    if not asset_batch:
        return
    connection.executemany(
        """
        INSERT INTO db_scale_assets(
          id, scale_label, row_index, template_item_id, template_relative_path, relative_path,
          sha256, byte_size, kind, format, media_class, source_dataset, duplicate_group_id, duplicate_role
        ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
        """,
        asset_batch,
    )
    connection.executemany(
        """
        INSERT INTO db_scale_virtual_media(
          id, asset_id, scale_label, row_index, template_item_id, display_name, captured_at,
          camera_make, camera_model, mime_type, width, height, aspect_ratio, duration_seconds,
          kind, format, media_class, source_dataset, relative_path, duplicate_group_id, duplicate_role
        ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
        """,
        vm_batch,
    )
    connection.executemany(
        "INSERT INTO db_scale_facets(virtual_media_id, facet_id, facet_value) VALUES (?, ?, ?)",
        facet_batch,
    )
    asset_batch.clear()
    vm_batch.clear()
    facet_batch.clear()


def existing_database_is_valid(database_path: Path, items: int, signature: str) -> bool:
    if not database_path.is_file():
        return False
    try:
        connection = sqlite3.connect(f"file:{database_path}?mode=ro", uri=True)
        try:
            row = connection.execute(
                "SELECT value FROM scale_seed_metadata WHERE key = 'label'"
            ).fetchone()
            signature_row = connection.execute(
                "SELECT value FROM scale_seed_metadata WHERE key = 'template_signature'"
            ).fetchone()
            count = connection.execute(
                "SELECT COUNT(*) FROM db_scale_virtual_media"
            ).fetchone()[0]
            return (
                row == (DB_SCALE_LABEL,)
                and signature_row == (signature,)
                and count == items
            )
        finally:
            connection.close()
    except sqlite3.Error:
        return False


def write_summary(summary_path: Path, payload: dict[str, Any]) -> None:
    rendered = json.dumps(payload, indent=2, sort_keys=True) + "\n"
    summary_path.parent.mkdir(parents=True, exist_ok=True)
    if summary_path.exists() and summary_path.read_text(encoding="utf-8") == rendered:
        return
    summary_path.write_text(rendered, encoding="utf-8")


def seed_db_scale(
    *,
    items: int,
    corpus_root: Path,
    manifest_root: Path,
    expected_root: Path = DEFAULT_EXPECTED_ROOT,
    template_profile: str = DEFAULT_TEMPLATE_PROFILE,
    duplicate_density: float = 0.0,
    facet_cardinality: int = 0,
    dry_run: bool = False,
) -> DbScaleSeed:
    if items <= 0:
        raise DbScaleSeedError("--items must be a positive integer")
    try:
        duplicate_density = validate_duplicate_density(float(duplicate_density))
        facet_cardinality = validate_facet_cardinality(facet_cardinality)
    except ValueError as exc:
        raise DbScaleSeedError(str(exc)) from exc
    corpus_root = corpus_root.resolve()
    manifest_root = manifest_root.resolve()
    expected_root = expected_root.resolve()
    templates = load_template_rows(manifest_root, expected_root, template_profile)
    assignments = template_assignments(items, templates, duplicate_density)
    duplicate_index_groups_value = duplicate_index_groups(
        assignments, lambda template: template.sha256
    )
    duplicate_lookup = duplicate_group_lookup(duplicate_index_groups_value)
    duplicate_groups = len(duplicate_index_groups_value)
    duplicate_items = sum(len(indices) for indices in duplicate_index_groups_value)
    duplicate_density_actual = duplicate_items / items
    signature = template_signature(
        template_profile, templates, duplicate_density, facet_cardinality
    )
    output_root = corpus_root / SCALE_PROFILE / GENERATED_DB_SCALE_DIR
    database_path = output_root / f"{DB_SCALE_PROFILE}.sqlite"
    summary_path = output_root / f"{DB_SCALE_PROFILE}.summary.json"
    rows_seeded = 0
    rows_reused = 0
    facets_seeded = items * 4

    if not dry_run:
        if existing_database_is_valid(database_path, items, signature):
            rows_reused = items
            try:
                connection = sqlite3.connect(f"file:{database_path}?mode=ro", uri=True)
                try:
                    facets_seeded = int(
                        connection.execute(
                            "SELECT COUNT(*) FROM db_scale_facets"
                        ).fetchone()[0]
                    )
                finally:
                    connection.close()
            except sqlite3.Error as exc:
                raise DbScaleSeedError(
                    f"Unable to inspect existing db_scale database {database_path}: {exc}"
                ) from exc
        else:
            rows_seeded, facets_seeded = seed_database(
                database_path,
                items,
                assignments,
                len(templates),
                signature,
                duplicate_density,
                duplicate_index_groups_value,
                duplicate_lookup,
                facet_cardinality,
            )
        write_summary(
            summary_path,
            {
                "schema_version": DB_SCALE_SCHEMA_VERSION,
                "profile": DB_SCALE_PROFILE,
                "label": DB_SCALE_LABEL,
                "generated_at": GENERATED_AT,
                "items": items,
                "rows_seeded": rows_seeded,
                "rows_reused": rows_reused,
                "facets_seeded": facets_seeded,
                "template_profile": template_profile,
                "template_items": len(templates),
                "template_signature": signature,
                "assignment_strategy_version": ASSIGNMENT_STRATEGY_VERSION,
                "duplicate_density": duplicate_density,
                "duplicate_density_actual": duplicate_density_actual,
                "duplicate_groups_seeded": duplicate_groups,
                "duplicate_items_seeded": duplicate_items,
                "facet_cardinality": facet_cardinality,
                "database_path": str(database_path),
                "allowed_for": ["search facets", "library browsing"],
            },
        )

    return DbScaleSeed(
        items=items,
        database_path=database_path,
        summary_path=summary_path,
        template_profile=template_profile,
        template_items=len(templates),
        rows_seeded=rows_seeded,
        rows_reused=rows_reused,
        facets_seeded=facets_seeded,
        template_signature=signature,
        duplicate_density=duplicate_density,
        duplicate_density_actual=duplicate_density_actual,
        duplicate_groups_seeded=duplicate_groups,
        duplicate_items_seeded=duplicate_items,
        facet_cardinality=facet_cardinality,
    )


def main() -> int:
    args = parse_args()
    try:
        result = seed_db_scale(
            items=args.items,
            corpus_root=args.corpus_root,
            manifest_root=args.manifest_root,
            expected_root=args.expected_root,
            template_profile=args.template_profile,
            duplicate_density=args.duplicate_density,
            facet_cardinality=args.facet_cardinality,
            dry_run=args.dry_run,
        )
    except DbScaleSeedError as exc:
        print(f"Database scale seed failed: {exc}", file=sys.stderr)
        return 1

    prefix = (
        "Database scale dry-run complete"
        if args.dry_run
        else "Database scale seed complete"
    )
    print(f"{prefix}: {result.items} {DB_SCALE_LABEL} row(s)")
    print(
        f"Template profile: {result.template_profile} ({result.template_items} item(s))"
    )
    print(f"Database: {result.database_path}")
    print(f"Summary: {result.summary_path}")
    print(
        f"Duplicate groups: {result.duplicate_groups_seeded} ({result.duplicate_items_seeded} row(s), actual density {result.duplicate_density_actual:.6f})"
    )
    print(f"Facet cardinality: {result.facet_cardinality}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
