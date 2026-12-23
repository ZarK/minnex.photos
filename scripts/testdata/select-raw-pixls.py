#!/usr/bin/env python3
"""Validate and expose the pinned raw.pixls.us RAW source selection."""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import math
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any, TypeGuard

ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SELECTION = (
    ROOT / "testdata" / "selections" / "raw_pixls_us_extended_formats.json"
)
DEFAULT_SOURCES = ROOT / "testdata" / "sources" / "sources.yaml"
VALIDATE_SOURCES_PATH = ROOT / "scripts" / "testdata" / "validate-sources.py"
TRUE_ENV_VALUES = {"1", "true", "yes", "on"}
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
DATE_RE = re.compile(r"^[0-9]{4}-[0-9]{2}-[0-9]{2}$")
GETFILE_RE = re.compile(r"^/getfile\.php/[0-9]+/(?P<kind>nice|exif)/.+$")
DOWNLOAD_CHUNK_SIZE = 1024 * 1024
RAW_PIXLS_HOST = "raw.pixls.us"
CC0_LICENSE_URL = "https://creativecommons.org/publicdomain/zero/1.0/"
EXPECTED_GENERATED_FROM = {
    "repository_json": "https://raw.pixls.us/json/getrepository.php?set=all",
    "filelist_sha256": "https://raw.pixls.us/data/filelist.sha256",
    "timestamp": "https://raw.pixls.us/data/timestamp.txt",
    "timestamp_value": "1777075501",
}
REQUIRED_RAW_EXTENSIONS = [
    "dng",
    "raw",
    "3fr",
    "ari",
    "arw",
    "craw",
    "cr2",
    "cr3",
    "crw",
    "cs1",
    "dcr",
    "erf",
    "fff",
    "iiq",
    "kdc",
    "mdc",
    "mef",
    "arq",
    "mos",
    "mrw",
    "nef",
    "nrw",
    "orf",
    "ori",
    "pef",
    "raf",
    "rw2",
    "rwl",
    "sr2",
    "sraw",
    "srf",
    "srw",
    "sti",
    "x3f",
]
EXPECTED_MISSING_EXTENSIONS = ["cs1"]
EXPECTED_MODE_ALIASES = {
    "craw": {"extension": "cr3", "required_mode_substring": "CRAW"},
    "sraw": {"extension": "cr2", "required_mode_substring": "sRAW"},
}
EXPECTED_NON_CC0_LICENSES = {
    "mef": {
        "license": "https://creativecommons.org/licenses/by-nc-sa/4.0/",
        "license_name": "Creative Commons - Attribution, Non-Commercial, ShareAlike 4.0",
        "selection_reason": "raw_pixls_sole_non_cc0_sample",
    },
}


class SelectionValidationError(Exception):
    pass


def env_flag_enabled(name: str) -> bool:
    return os.environ.get(name, "").strip().lower() in TRUE_ENV_VALUES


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


def is_json_integer(value: Any) -> TypeGuard[int]:
    return type(value) is int


def is_json_number(value: Any) -> TypeGuard[int | float]:
    return type(value) is int or (type(value) is float and math.isfinite(value))


def reject_json_constant(value: str) -> None:
    raise SelectionValidationError(f"Invalid JSON numeric constant: {value}")


def load_selection(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload = json.load(handle, parse_constant=reject_json_constant)
    except OSError as exc:
        raise SelectionValidationError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise SelectionValidationError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise SelectionValidationError(f"{path} must contain a JSON object")
    return payload


def parsed_raw_pixls_url(
    value: str, prefix: str, filelist_path: str
) -> urllib.parse.ParseResult | None:
    parsed = urllib.parse.urlparse(value)
    expected_path = f"/{prefix}/{filelist_path}"
    if (
        parsed.scheme != "https"
        or parsed.netloc != RAW_PIXLS_HOST
        or urllib.parse.unquote(parsed.path) != expected_path
        or parsed.params
        or parsed.query
        or parsed.fragment
    ):
        return None
    return parsed


def is_safe_filelist_path(value: str) -> bool:
    if value.startswith("/") or "//" in value:
        return False
    parts = value.split("/")
    return bool(parts) and all(part and part not in {".", ".."} for part in parts)


def path_extension(value: str) -> str:
    name = value.rsplit("/", 1)[-1]
    if "." not in name:
        return ""
    return name.rsplit(".", 1)[1].lower()


def getfile_url_valid(value: str, expected_kind: str) -> bool:
    parsed = urllib.parse.urlparse(value)
    path = urllib.parse.unquote(parsed.path)
    match = GETFILE_RE.fullmatch(path)
    if not match or match.group("kind") != expected_kind:
        return False
    if expected_kind == "exif" and not path.endswith(".exif.txt"):
        return False
    return (
        parsed.scheme == "https"
        and parsed.netloc == RAW_PIXLS_HOST
        and not parsed.params
        and not parsed.query
        and not parsed.fragment
    )


def item_aliases(item: dict[str, Any]) -> set[str]:
    extension = item["extension"]
    reasons = set(item["selection_reasons"])
    raw_pixls = item["raw_pixls"]
    searchable = " ".join([raw_pixls["mode"], raw_pixls["remark"]]).lower()
    aliases: set[str] = set()
    for alias, rule in EXPECTED_MODE_ALIASES.items():
        if extension == rule["extension"] and f"{alias}_mode_alias" in reasons:
            required = rule["required_mode_substring"].lower()
            if required in searchable:
                aliases.add(alias)
    return aliases


def computed_stats(items: list[dict[str, Any]]) -> dict[str, int]:
    represented = {item["extension"] for item in items}
    for item in items:
        represented.update(item_aliases(item))
    represented_required = [
        extension for extension in REQUIRED_RAW_EXTENSIONS if extension in represented
    ]
    return {
        "item_count": len(items),
        "distinct_extensions": len({item["extension"] for item in items}),
        "represented_required_extensions": len(represented_required),
        "cc0_licensed": sum(
            1 for item in items if item["source"]["license"] == CC0_LICENSE_URL
        ),
        "total_byte_size": sum(item["download"]["byte_size"] for item in items),
    }


def represented_required_extensions(items: list[dict[str, Any]]) -> list[str]:
    represented = {item["extension"] for item in items}
    for item in items:
        represented.update(item_aliases(item))
    return [
        extension for extension in REQUIRED_RAW_EXTENSIONS if extension in represented
    ]


def validate_item(
    item: Any, index: int, seen_ids: set[str], seen_paths: set[str], errors: list[str]
) -> dict[str, Any]:
    label = f"items[{index}]"
    item_map = require_mapping(item, label, errors)
    item_id = require_string(item_map.get("id"), f"{label}.id", errors)
    if item_id:
        if item_id in seen_ids:
            errors.append(f"{label}.id duplicates {item_id}")
        else:
            seen_ids.add(item_id)
    extension = require_string(
        item_map.get("extension"), f"{label}.extension", errors
    ).lower()
    if extension and extension not in REQUIRED_RAW_EXTENSIONS:
        errors.append(f"{label}.extension must be one of the RAW extensions")

    raw_pixls = require_mapping(item_map.get("raw_pixls"), f"{label}.raw_pixls", errors)
    filelist_path = require_string(
        raw_pixls.get("filelist_path"), f"{label}.raw_pixls.filelist_path", errors
    )
    if filelist_path:
        if not is_safe_filelist_path(filelist_path):
            errors.append(
                f"{label}.raw_pixls.filelist_path must be a relative raw.pixls.us data path"
            )
        elif filelist_path in seen_paths:
            errors.append(f"{label}.raw_pixls.filelist_path duplicates {filelist_path}")
        else:
            seen_paths.add(filelist_path)
        if extension and path_extension(filelist_path) != extension:
            errors.append(
                f"{label}.extension must match raw_pixls.filelist_path extension"
            )

    relative_path = require_string(
        item_map.get("relative_path"), f"{label}.relative_path", errors
    )
    if filelist_path and relative_path != f"photos/raw_pixls_us/{filelist_path}":
        errors.append(
            f"{label}.relative_path must be photos/raw_pixls_us/{filelist_path}"
        )

    download = require_mapping(item_map.get("download"), f"{label}.download", errors)
    download_url = require_string(download.get("url"), f"{label}.download.url", errors)
    if filelist_path and not parsed_raw_pixls_url(download_url, "data", filelist_path):
        errors.append(
            f"{label}.download.url must use the canonical raw.pixls.us data URL"
        )
    redirect_url = require_string(
        download.get("redirect_url"), f"{label}.download.redirect_url", errors
    )
    if filelist_path and not parsed_raw_pixls_url(
        redirect_url, "download/data", filelist_path
    ):
        errors.append(
            f"{label}.download.redirect_url must use the canonical raw.pixls.us download URL"
        )
    sha256 = require_string(download.get("sha256"), f"{label}.download.sha256", errors)
    if sha256 and not SHA256_RE.fullmatch(sha256):
        errors.append(f"{label}.download.sha256 must be lowercase SHA-256 hex")
    byte_size = download.get("byte_size")
    if not is_json_integer(byte_size) or byte_size <= 0:
        errors.append(f"{label}.download.byte_size must be a positive integer")

    source = require_mapping(item_map.get("source"), f"{label}.source", errors)
    source_url = require_string(
        source.get("source_url"), f"{label}.source.source_url", errors
    )
    if source_url and source_url != download_url:
        errors.append(f"{label}.source.source_url must match download.url")
    if source.get("dataset") != "raw_pixls_us":
        errors.append(f"{label}.source.dataset must be raw_pixls_us")
    if source.get("landing_url") != "https://raw.pixls.us/":
        errors.append(f"{label}.source.landing_url must be https://raw.pixls.us/")
    non_cc0 = EXPECTED_NON_CC0_LICENSES.get(extension)
    expected_license = non_cc0["license"] if non_cc0 else CC0_LICENSE_URL
    expected_license_name = (
        non_cc0["license_name"]
        if non_cc0
        else "Creative Commons Zero - Public Domain Dedication"
    )
    if source.get("license") != expected_license:
        errors.append(f"{label}.source.license must be {expected_license}")
    if source.get("license_name") != expected_license_name:
        errors.append(f"{label}.source.license_name must be {expected_license_name}")
    attribution = require_string(
        source.get("attribution"), f"{label}.source.attribution", errors
    )
    if attribution and "raw.pixls.us contributors" not in attribution:
        errors.append(
            f"{label}.source.attribution must include raw.pixls.us contributors"
        )
    if source.get("citation_key") != "raw_pixls_us":
        errors.append(f"{label}.source.citation_key must be raw_pixls_us")
    if source.get("redistribution") != "download_by_script":
        errors.append(f"{label}.source.redistribution must be download_by_script")

    for raw_field in ("make", "model", "date", "repository_download_url"):
        require_string(
            raw_pixls.get(raw_field), f"{label}.raw_pixls.{raw_field}", errors
        )
    mode = raw_pixls.get("mode")
    if not isinstance(mode, str) or (
        extension not in {"mef", "ari", "mdc"} and not mode.strip()
    ):
        errors.append(f"{label}.raw_pixls.mode must be a non-empty string")
    date = raw_pixls.get("date")
    if isinstance(date, str) and not DATE_RE.fullmatch(date):
        errors.append(f"{label}.raw_pixls.date must be YYYY-MM-DD")
    megapixels = raw_pixls.get("megapixels")
    if not is_json_number(megapixels) or megapixels <= 0:
        errors.append(f"{label}.raw_pixls.megapixels must be a positive number")
    remark = raw_pixls.get("remark")
    if not isinstance(remark, str):
        errors.append(f"{label}.raw_pixls.remark must be a string")
    repository_download_url = raw_pixls.get("repository_download_url")
    if isinstance(repository_download_url, str) and not getfile_url_valid(
        repository_download_url, "nice"
    ):
        errors.append(
            f"{label}.raw_pixls.repository_download_url must be a raw.pixls.us getfile nice URL"
        )
    exif_url = raw_pixls.get("exif_url")
    if not isinstance(exif_url, str):
        errors.append(f"{label}.raw_pixls.exif_url must be a string")
    elif exif_url and not getfile_url_valid(exif_url, "exif"):
        errors.append(
            f"{label}.raw_pixls.exif_url must be empty or a raw.pixls.us getfile exif URL"
        )

    reasons = item_map.get("selection_reasons")
    license_reason = non_cc0["selection_reason"] if non_cc0 else "cc0_license"
    required_reasons = {"required_raw_extension", license_reason, "hash_pinned"}
    reasons_valid = isinstance(reasons, list) and all(
        isinstance(reason, str) and reason.strip() for reason in reasons
    )
    reason_set = (
        {reason for reason in reasons}
        if reasons_valid and isinstance(reasons, list)
        else set()
    )
    if not reasons_valid or not required_reasons.issubset(reason_set):
        errors.append(
            f"{label}.selection_reasons must include required_raw_extension, {license_reason}, and hash_pinned"
        )
    if non_cc0 and "cc0_license" in reason_set:
        errors.append(
            f"{label}.selection_reasons must not claim cc0_license for non-CC0 extension {extension}"
        )
    return item_map


def load_source_registry_exceptions(sources_path: Path) -> dict[str, Any]:
    spec = importlib.util.spec_from_file_location(
        "validate_sources_for_raw_pixls", VALIDATE_SOURCES_PATH
    )
    if spec is None or spec.loader is None:
        raise SelectionValidationError(
            f"Unable to load source validator from {VALIDATE_SOURCES_PATH}"
        )
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    try:
        registry = module.load_registry(sources_path)
    except Exception as exc:
        raise SelectionValidationError(
            f"Unable to read source registry {sources_path}: {exc}"
        ) from exc
    sources = registry.get("sources")
    if not isinstance(sources, dict):
        raise SelectionValidationError(f"{sources_path}: missing sources mapping")
    raw_pixls = sources.get("raw_pixls_us")
    if not isinstance(raw_pixls, dict):
        raise SelectionValidationError(
            f"{sources_path}: missing sources.raw_pixls_us entry"
        )
    license_model = raw_pixls.get("license")
    if not isinstance(license_model, dict):
        raise SelectionValidationError(
            f"{sources_path}: missing sources.raw_pixls_us.license mapping"
        )
    exceptions = license_model.get("exceptions")
    if not isinstance(exceptions, dict):
        return {}
    return exceptions


def validate_source_registry_exceptions(
    items: list[dict[str, Any]], sources_path: Path
) -> list[str]:
    errors: list[str] = []
    try:
        recorded = load_source_registry_exceptions(sources_path)
    except SelectionValidationError as exc:
        return [str(exc)]

    expected_keys = sorted(EXPECTED_NON_CC0_LICENSES.keys())
    recorded_keys = sorted(recorded.keys())
    if recorded_keys != expected_keys:
        errors.append(
            f"{sources_path}: sources.raw_pixls_us.license.exceptions keys {recorded_keys} "
            f"must match EXPECTED_NON_CC0_LICENSES {expected_keys}"
        )
        return errors

    items_by_ext: dict[str, list[dict[str, Any]]] = {}
    for item in items:
        items_by_ext.setdefault(item["extension"], []).append(item)

    for ext, expected in EXPECTED_NON_CC0_LICENSES.items():
        entry = recorded.get(ext)
        if not isinstance(entry, dict):
            errors.append(
                f"{sources_path}: sources.raw_pixls_us.license.exceptions.{ext} must be a mapping"
            )
            continue
        if entry.get("license_url") != expected["license"]:
            errors.append(
                f"{sources_path}: sources.raw_pixls_us.license.exceptions.{ext}.license_url "
                f"must match {expected['license']}"
            )
        if entry.get("license_name") != expected["license_name"]:
            errors.append(
                f"{sources_path}: sources.raw_pixls_us.license.exceptions.{ext}.license_name "
                f"must match {expected['license_name']}"
            )
        if entry.get("redistribution") != "download_by_script":
            errors.append(
                f"{sources_path}: sources.raw_pixls_us.license.exceptions.{ext}.redistribution "
                "must be download_by_script"
            )
        matching_items = items_by_ext.get(ext, [])
        if len(matching_items) != 1:
            errors.append(
                f"Expected exactly one selected {ext} item for license exception, found {len(matching_items)}"
            )
            continue
        selected = matching_items[0]
        if entry.get("item_id") != selected["id"]:
            errors.append(
                f"{sources_path}: sources.raw_pixls_us.license.exceptions.{ext}.item_id "
                f"must match selected item {selected['id']}"
            )
        if entry.get("filelist_path") != selected["raw_pixls"]["filelist_path"]:
            errors.append(
                f"{sources_path}: sources.raw_pixls_us.license.exceptions.{ext}.filelist_path "
                f"must match selected filelist_path {selected['raw_pixls']['filelist_path']}"
            )
    return errors


def validate_selection(
    payload: dict[str, Any], sources_path: Path | None = DEFAULT_SOURCES
) -> list[str]:
    errors: list[str] = []
    schema_version = payload.get("schema_version")
    if not is_json_integer(schema_version) or schema_version != 1:
        errors.append("schema_version must be 1")
    if payload.get("source_id") != "raw_pixls_us":
        errors.append("source_id must be raw_pixls_us")
    if payload.get("profile") != "extended-formats":
        errors.append("profile must be extended-formats")
    generated_from_error_count = len(errors)
    generated_from = require_mapping(
        payload.get("generated_from"), "generated_from", errors
    )
    if (
        len(errors) == generated_from_error_count
        and generated_from != EXPECTED_GENERATED_FROM
    ):
        errors.append(
            "generated_from must match pinned raw.pixls.us repository metadata URLs"
        )
    requirements = require_mapping(
        payload.get("selection_requirements"), "selection_requirements", errors
    )
    if requirements.get("required_raw_extensions") != REQUIRED_RAW_EXTENSIONS:
        errors.append(
            "selection_requirements.required_raw_extensions must match the RAW extension list"
        )
    if requirements.get("raw_pixls_missing_extensions") != EXPECTED_MISSING_EXTENSIONS:
        errors.append(
            "selection_requirements.raw_pixls_missing_extensions must document cs1 as unavailable in raw.pixls.us"
        )
    if requirements.get("mode_aliases") != EXPECTED_MODE_ALIASES:
        errors.append(
            "selection_requirements.mode_aliases must document craw and sraw coverage aliases"
        )
    if requirements.get("require_cc0_license") is not True:
        errors.append("selection_requirements.require_cc0_license must be true")

    selection_stats = require_mapping(
        payload.get("selection_stats"), "selection_stats", errors
    )
    for stat_name in (
        "item_count",
        "distinct_extensions",
        "represented_required_extensions",
        "cc0_licensed",
        "total_byte_size",
    ):
        stat_value = selection_stats.get(stat_name)
        if not is_json_integer(stat_value) or stat_value < 0:
            errors.append(f"selection_stats.{stat_name} must be a non-negative integer")
    items_value = payload.get("items")
    if not isinstance(items_value, list):
        errors.append("items must be a list")
        items_value = []

    seen_ids: set[str] = set()
    seen_paths: set[str] = set()
    items = [
        validate_item(item, index, seen_ids, seen_paths, errors)
        for index, item in enumerate(items_value)
    ]
    if errors:
        return errors

    stats = computed_stats(items)
    if selection_stats != stats:
        errors.append(f"selection_stats must match computed stats {stats}")
    represented = represented_required_extensions(items)
    if payload.get("represented_required_extensions") != represented:
        errors.append(
            f"represented_required_extensions must match computed coverage {represented}"
        )
    min_items = requirements.get("min_items")
    if not is_json_integer(min_items) or min_items <= 0:
        errors.append("selection_requirements.min_items must be a positive integer")
    elif stats["item_count"] < min_items:
        errors.append(f"item_count={stats['item_count']} is below required {min_items}")
    min_distinct_extensions = requirements.get("min_distinct_extensions")
    if not is_json_integer(min_distinct_extensions) or min_distinct_extensions <= 0:
        errors.append(
            "selection_requirements.min_distinct_extensions must be a positive integer"
        )
    elif stats["distinct_extensions"] < min_distinct_extensions:
        errors.append(
            f"distinct_extensions={stats['distinct_extensions']} is below required {min_distinct_extensions}"
        )
    missing = set(EXPECTED_MISSING_EXTENSIONS)
    required_without_missing = [
        extension for extension in REQUIRED_RAW_EXTENSIONS if extension not in missing
    ]
    coverage_missing = [
        extension
        for extension in required_without_missing
        if extension not in represented
    ]
    if coverage_missing:
        errors.append(
            f"represented_required_extensions is missing required RAW coverage: {', '.join(coverage_missing)}"
        )
    non_cc0_items = sum(
        1 for item in items if item["extension"] in EXPECTED_NON_CC0_LICENSES
    )
    if stats["cc0_licensed"] != stats["item_count"] - non_cc0_items:
        errors.append(
            "all selected raw.pixls.us items with CC0 availability must be CC0 licensed"
        )
    if sources_path is not None:
        errors.extend(validate_source_registry_exceptions(items, sources_path))
    return errors


def verify_downloads(payload: dict[str, Any]) -> list[str]:
    if env_flag_enabled("MINNEX_DISABLE_NETWORK"):
        return [
            "MINNEX_DISABLE_NETWORK is enabled; refusing network download verification"
        ]
    errors: list[str] = []
    for item in payload["items"]:
        download = item["download"]
        url = download["url"]
        expected_byte_size = download["byte_size"]
        sha256_hasher = hashlib.sha256()
        byte_count = 0
        oversized = False
        try:
            request = urllib.request.Request(
                url, headers={"User-Agent": "minnex-photos-testdata-selector/1.0"}
            )
            with urllib.request.urlopen(request, timeout=60) as response:
                final_url = response.geturl()
                if not parsed_raw_pixls_url(
                    final_url, "download/data", item["raw_pixls"]["filelist_path"]
                ):
                    errors.append(
                        f"{item['id']}: download redirected to unexpected URL {final_url}"
                    )
                    continue
                while True:
                    chunk = response.read(DOWNLOAD_CHUNK_SIZE)
                    if not chunk:
                        break
                    byte_count += len(chunk)
                    if byte_count > expected_byte_size:
                        errors.append(
                            f"{item['id']}: byte_size mismatch: expected {expected_byte_size}, actual exceeds expected size"
                        )
                        oversized = True
                        break
                    sha256_hasher.update(chunk)
        except (OSError, urllib.error.URLError) as exc:
            errors.append(f"{item['id']}: failed to download {url}: {exc}")
            continue
        if oversized:
            continue
        sha256 = sha256_hasher.hexdigest()
        if sha256 != download["sha256"]:
            errors.append(
                f"{item['id']}: SHA-256 mismatch: expected {download['sha256']}, actual {sha256}"
            )
        if byte_count != expected_byte_size:
            errors.append(
                f"{item['id']}: byte_size mismatch: expected {expected_byte_size}, actual {byte_count}"
            )
    return errors


def file_list(payload: dict[str, Any]) -> list[str]:
    return [item["raw_pixls"]["filelist_path"] for item in payload["items"]]


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Validate the pinned raw.pixls.us RAW source selection."
    )
    parser.add_argument("--selection", type=Path, default=DEFAULT_SELECTION)
    parser.add_argument("--sources", type=Path, default=DEFAULT_SOURCES)
    parser.add_argument(
        "--print-file-list",
        action="store_true",
        help="Print raw.pixls.us data paths for selected RAW files.",
    )
    parser.add_argument(
        "--write-file-list",
        type=Path,
        help="Write raw.pixls.us data paths for selected RAW files.",
    )
    parser.add_argument(
        "--verify-downloads",
        action="store_true",
        help="Download selected originals and verify SHA-256 and byte size.",
    )
    args = parser.parse_args()

    try:
        payload = load_selection(args.selection)
    except SelectionValidationError as exc:
        print(f"raw.pixls.us selection validation failed: {exc}", file=sys.stderr)
        return 1
    errors = validate_selection(payload, sources_path=args.sources)
    if args.verify_downloads and not errors:
        errors.extend(verify_downloads(payload))
    if errors:
        print("raw.pixls.us selection validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1

    lines = file_list(payload)
    if args.print_file_list:
        print("\n".join(lines))
    if args.write_file_list:
        args.write_file_list.write_text("\n".join(lines) + "\n", encoding="utf-8")
    stats = payload["selection_stats"]
    print(
        "raw.pixls.us selection validation passed: "
        f"{stats['item_count']} items, "
        f"{stats['distinct_extensions']} file extensions, "
        f"{stats['represented_required_extensions']} represented RAW extensions.",
        file=sys.stderr if args.print_file_list else sys.stdout,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
