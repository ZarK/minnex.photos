#!/usr/bin/env python3
"""Validate and expose the pinned INRIA Holidays/Copydays source selection."""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import re
import sys
import tarfile
import urllib.error
import urllib.parse
import urllib.request
from collections import defaultdict
from pathlib import Path
from typing import Any, TypeGuard


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SELECTION = ROOT / "testdata" / "selections" / "inria_holidays_retrieval.json"
TRUE_ENV_VALUES = {"1", "true", "yes", "on"}
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
JPEG_FILENAME_RE = re.compile(r"^[0-9]{6}\.jpg$")
DOWNLOAD_CHUNK_SIZE = 1024 * 1024
EXPECTED_SOURCE_ID = "inria_holidays"
EXPECTED_CITATION_KEY = "jegou2008hamming"
EXPECTED_LICENSE = "inria-research-dataset"
EXPECTED_GENERATED_FROM = {
    "homepage": "https://lear.inrialpes.fr/~jegou/data.php.html",
    "holidays_eval_package": "https://thoth.inrialpes.fr/~jegou/code/eval_holidays.tgz",
    "holidays_image_archive_jpg1": "ftp://ftp.inrialpes.fr/pub/lear/douze/data/jpg1.tar.gz",
    "copydays_original_archive": "https://dl.fbaipublicfiles.com/vissl/datasets/copydays_original.tar.gz",
    "copydays_original_archive_sha256": "8b85b7914fd0145bc258bde3440f6a622243ca91ee085fe2025ce7bdeb0bfb8e",
    "copydays_original_archive_byte_size": 217895397,
    "copydays_strong_archive": "https://dl.fbaipublicfiles.com/vissl/datasets/copydays_strong.tar.gz",
    "copydays_strong_archive_sha256": "7852c64aa4a37e8329ce08159fc947c16f09c66737db0a2479a90fc9ae40760c",
    "copydays_strong_archive_byte_size": 62884651,
}
EXPECTED_ARCHIVES = {
    EXPECTED_GENERATED_FROM["holidays_image_archive_jpg1"],
    EXPECTED_GENERATED_FROM["copydays_original_archive"],
    EXPECTED_GENERATED_FROM["copydays_strong_archive"],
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


def archive_member_safe(value: str) -> bool:
    if value.startswith("/") or "//" in value:
        return False
    parts = value.split("/")
    return bool(parts) and all(part and part not in {".", ".."} for part in parts)


def archive_member_matches_family(family: str, member: str, file_name: str) -> bool:
    if family == "holidays":
        return member == f"jpg/{file_name}"
    if family == "copydays":
        return member == file_name
    return False


def expected_relative_path(family: str, role: str, file_name: str) -> str:
    if family == "holidays":
        return f"photos/inria_holidays/holidays/{file_name}"
    if role == "original":
        return f"photos/inria_holidays/copydays/original/{file_name}"
    return f"photos/inria_holidays/copydays/strong/{file_name}"


def expected_archive_url(family: str, role: str) -> str:
    if family == "holidays":
        return EXPECTED_GENERATED_FROM["holidays_image_archive_jpg1"]
    if role == "original":
        return EXPECTED_GENERATED_FROM["copydays_original_archive"]
    return EXPECTED_GENERATED_FROM["copydays_strong_archive"]


def validate_url(value: str, label: str, errors: list[str]) -> None:
    parsed = urllib.parse.urlparse(value)
    if parsed.scheme not in {"ftp", "http", "https"} or not parsed.netloc or parsed.params or parsed.query:
        errors.append(f"{label} must be an ftp/http(s) URL without params or query")


def computed_stats(items: list[dict[str, Any]], groups: list[dict[str, Any]]) -> dict[str, int]:
    group_types = {group["id"]: group["type"] for group in groups}
    return {
        "item_count": len(items),
        "holidays_groups": len({item["inria"]["group_id"] for item in items if item["inria"]["family"] == "holidays"}),
        "copydays_groups": len({item["inria"]["group_id"] for item in items if item["inria"]["family"] == "copydays"}),
        "same_scene_groups": sum(1 for group_type in group_types.values() if group_type == "same_scene"),
        "near_copy_groups": sum(1 for group_type in group_types.values() if group_type == "near_copy"),
        "research_dataset_licensed": sum(1 for item in items if item["source"]["license"] == EXPECTED_LICENSE),
        "total_byte_size": sum(item["download"]["byte_size"] for item in items),
    }


def validate_group(group: Any, index: int, seen_group_ids: set[str], errors: list[str]) -> dict[str, Any]:
    label = f"groups[{index}]"
    group_map = require_mapping(group, label, errors)
    group_id = require_string(group_map.get("id"), f"{label}.id", errors)
    if group_id:
        if group_id in seen_group_ids:
            errors.append(f"{label}.id duplicates {group_id}")
        else:
            seen_group_ids.add(group_id)
    dataset_part = require_string(group_map.get("dataset_part"), f"{label}.dataset_part", errors)
    if dataset_part and dataset_part not in {"holidays", "copydays"}:
        errors.append(f"{label}.dataset_part must be holidays or copydays")
    group_type = require_string(group_map.get("type"), f"{label}.type", errors)
    if group_type and group_type not in {"same_scene", "near_copy"}:
        errors.append(f"{label}.type must be same_scene or near_copy")
    if dataset_part == "holidays" and group_type != "same_scene":
        errors.append(f"{label}.type must be same_scene for Holidays groups")
    if dataset_part == "copydays" and group_type != "near_copy":
        errors.append(f"{label}.type must be near_copy for Copydays groups")
    members = group_map.get("members")
    if not isinstance(members, list) or len(members) < 2 or not all(isinstance(member, str) and member for member in members):
        errors.append(f"{label}.members must list at least two item ids")
    if dataset_part == "holidays":
        query = require_string(group_map.get("query"), f"{label}.query", errors)
        if isinstance(members, list) and query and query not in members:
            errors.append(f"{label}.query must be a member")
        if group_map.get("not_duplicates") is not True:
            errors.append(f"{label}.not_duplicates must be true for Holidays same-scene groups")
    if dataset_part == "copydays":
        canonical = require_string(group_map.get("expected_canonical"), f"{label}.expected_canonical", errors)
        if isinstance(members, list) and canonical and canonical not in members:
            errors.append(f"{label}.expected_canonical must be a member")
    require_string(group_map.get("source_ground_truth"), f"{label}.source_ground_truth", errors)
    return group_map


def validate_item(item: Any, index: int, seen_ids: set[str], seen_members: set[tuple[str, str]], errors: list[str]) -> dict[str, Any]:
    label = f"items[{index}]"
    item_map = require_mapping(item, label, errors)
    item_id = require_string(item_map.get("id"), f"{label}.id", errors)
    if item_id:
        if item_id in seen_ids:
            errors.append(f"{label}.id duplicates {item_id}")
        else:
            seen_ids.add(item_id)
    dataset_part = require_string(item_map.get("dataset_part"), f"{label}.dataset_part", errors)
    if dataset_part and dataset_part not in {"holidays", "copydays"}:
        errors.append(f"{label}.dataset_part must be holidays or copydays")
    file_name = require_string(item_map.get("file_name"), f"{label}.file_name", errors)
    if file_name and not JPEG_FILENAME_RE.fullmatch(file_name):
        errors.append(f"{label}.file_name must be a six-digit JPEG filename")

    inria = require_mapping(item_map.get("inria"), f"{label}.inria", errors)
    family = require_string(inria.get("family"), f"{label}.inria.family", errors)
    if family and family != dataset_part:
        errors.append(f"{label}.inria.family must match dataset_part")
    group_id = require_string(inria.get("group_id"), f"{label}.inria.group_id", errors)
    if family == "holidays" and file_name and group_id and file_name[:4] != group_id:
        errors.append(f"{label}.inria.group_id must match the first four filename digits")
    if family == "copydays" and file_name and group_id and file_name[:4] != group_id:
        errors.append(f"{label}.inria.group_id must match the first four filename digits")
    role = require_string(inria.get("role"), f"{label}.inria.role", errors)
    if family == "holidays" and role not in {"query", "relevant"}:
        errors.append(f"{label}.inria.role must be query or relevant for Holidays")
    if family == "copydays" and role not in {"original", "copy"}:
        errors.append(f"{label}.inria.role must be original or copy for Copydays")
    if family == "copydays":
        attack = require_string(inria.get("attack"), f"{label}.inria.attack", errors)
        if role == "original" and attack != "none":
            errors.append(f"{label}.inria.attack must be none for Copydays originals")
        if role == "copy" and attack != "strong":
            errors.append(f"{label}.inria.attack must be strong for selected Copydays copies")

    relative_path = require_string(item_map.get("relative_path"), f"{label}.relative_path", errors)
    if family and role and file_name and relative_path != expected_relative_path(family, role, file_name):
        errors.append(f"{label}.relative_path must be {expected_relative_path(family, role, file_name)}")

    download = require_mapping(item_map.get("download"), f"{label}.download", errors)
    archive_url = require_string(download.get("archive_url"), f"{label}.download.archive_url", errors)
    if archive_url:
        validate_url(archive_url, f"{label}.download.archive_url", errors)
        if archive_url not in EXPECTED_ARCHIVES:
            errors.append(f"{label}.download.archive_url must be an approved INRIA archive URL")
        elif family and role and archive_url != expected_archive_url(family, role):
            errors.append(f"{label}.download.archive_url must match selected INRIA family and role")
    archive_member = require_string(download.get("archive_member"), f"{label}.download.archive_member", errors)
    if archive_member:
        if not archive_member_safe(archive_member):
            errors.append(f"{label}.download.archive_member must be a safe relative archive path")
        elif family and file_name and not archive_member_matches_family(family, archive_member, file_name):
            errors.append(f"{label}.download.archive_member must match selected INRIA file")
    if archive_url and archive_member:
        member_key = (archive_url, archive_member)
        if member_key in seen_members:
            errors.append(f"{label}.download duplicates archive member {archive_url}#{archive_member}")
        else:
            seen_members.add(member_key)
    sha256 = require_string(download.get("sha256"), f"{label}.download.sha256", errors)
    if sha256 and not SHA256_RE.fullmatch(sha256):
        errors.append(f"{label}.download.sha256 must be lowercase SHA-256 hex")
    byte_size = download.get("byte_size")
    if not is_json_integer(byte_size) or byte_size <= 0:
        errors.append(f"{label}.download.byte_size must be a positive integer")

    source = require_mapping(item_map.get("source"), f"{label}.source", errors)
    source_url = require_string(source.get("source_url"), f"{label}.source.source_url", errors)
    if archive_url and archive_member and source_url != f"{archive_url}#{archive_member}":
        errors.append(f"{label}.source.source_url must match archive URL and member")
    if source.get("dataset") != EXPECTED_SOURCE_ID:
        errors.append(f"{label}.source.dataset must be {EXPECTED_SOURCE_ID}")
    if source.get("license") != EXPECTED_LICENSE:
        errors.append(f"{label}.source.license must be {EXPECTED_LICENSE}")
    if source.get("citation_key") != EXPECTED_CITATION_KEY:
        errors.append(f"{label}.source.citation_key must be {EXPECTED_CITATION_KEY}")
    if source.get("redistribution") != "download_by_script":
        errors.append(f"{label}.source.redistribution must be download_by_script")
    for source_field in ("landing_url", "license_name", "attribution"):
        require_string(source.get(source_field), f"{label}.source.{source_field}", errors)

    groups = require_mapping(item_map.get("groups"), f"{label}.groups", errors)
    if family == "holidays":
        if groups.get("duplicate_group") is not None:
            errors.append(f"{label}.groups.duplicate_group must be null for Holidays same-scene groups")
        if not isinstance(groups.get("similarity_group"), str) or not groups.get("similarity_group"):
            errors.append(f"{label}.groups.similarity_group must be set for Holidays items")
    if family == "copydays":
        if not isinstance(groups.get("duplicate_group"), str) or not groups.get("duplicate_group"):
            errors.append(f"{label}.groups.duplicate_group must be set for Copydays items")
        if groups.get("similarity_group") != groups.get("duplicate_group"):
            errors.append(f"{label}.groups.similarity_group must mirror duplicate_group for Copydays near-copy items")

    reasons = item_map.get("selection_reasons")
    required_reasons = {"research_dataset", "hash_pinned"}
    if family == "holidays":
        required_reasons.add("same_scene_group")
        required_reasons.add("holidays_query" if role == "query" else "holidays_relevant")
    if family == "copydays":
        required_reasons.add("near_copy_group")
        required_reasons.add("copydays_original" if role == "original" else "copydays_strong")
    reasons_valid = isinstance(reasons, list) and all(isinstance(reason, str) and reason.strip() for reason in reasons)
    reason_set = {reason for reason in reasons} if reasons_valid and isinstance(reasons, list) else set()
    if not reasons_valid or not required_reasons.issubset(reason_set):
        errors.append(f"{label}.selection_reasons must include {', '.join(sorted(required_reasons))}")
    return item_map


def validate_selection(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    schema_version = payload.get("schema_version")
    if not is_json_integer(schema_version) or schema_version != 1:
        errors.append("schema_version must be 1")
    if payload.get("source_id") != EXPECTED_SOURCE_ID:
        errors.append(f"source_id must be {EXPECTED_SOURCE_ID}")
    if payload.get("profile") != "retrieval":
        errors.append("profile must be retrieval")
    if not isinstance(payload.get("selection_id"), str) or not payload.get("selection_id"):
        errors.append("selection_id must be a non-empty string")
    generated_from_error_count = len(errors)
    generated_from = require_mapping(payload.get("generated_from"), "generated_from", errors)
    if len(errors) == generated_from_error_count and generated_from != EXPECTED_GENERATED_FROM:
        errors.append("generated_from must match pinned INRIA Holidays/Copydays metadata and archive URLs")
    require_string(payload.get("description"), "description", errors)
    requirements = require_mapping(payload.get("selection_requirements"), "selection_requirements", errors)
    if requirements.get("require_research_dataset_license") is not True:
        errors.append("selection_requirements.require_research_dataset_license must be true")
    if requirements.get("require_hash_pins") is not True:
        errors.append("selection_requirements.require_hash_pins must be true")

    selection_stats = require_mapping(payload.get("selection_stats"), "selection_stats", errors)
    for stat_name in (
        "item_count",
        "holidays_groups",
        "copydays_groups",
        "same_scene_groups",
        "near_copy_groups",
        "research_dataset_licensed",
        "total_byte_size",
    ):
        stat_value = selection_stats.get(stat_name)
        if not is_json_integer(stat_value) or stat_value < 0:
            errors.append(f"selection_stats.{stat_name} must be a non-negative integer")

    groups_value = payload.get("groups")
    if not isinstance(groups_value, list):
        errors.append("groups must be a list")
        groups_value = []
    seen_group_ids: set[str] = set()
    groups = [validate_group(group, index, seen_group_ids, errors) for index, group in enumerate(groups_value)]

    items_value = payload.get("items")
    if not isinstance(items_value, list):
        errors.append("items must be a list")
        items_value = []
    seen_ids: set[str] = set()
    seen_members: set[tuple[str, str]] = set()
    items = [validate_item(item, index, seen_ids, seen_members, errors) for index, item in enumerate(items_value)]
    if errors:
        return errors

    item_ids = {item["id"] for item in items}
    items_by_id = {item["id"]: item for item in items}
    group_ids = {group["id"] for group in groups}
    backlink_members_by_group: dict[str, set[str]] = defaultdict(set)
    for item in items:
        group_id = item["groups"]["similarity_group"] if item["inria"]["family"] == "holidays" else item["groups"]["duplicate_group"]
        backlink_members_by_group[group_id].add(item["id"])
        if group_id not in group_ids:
            errors.append(f"items[{item['id']}].groups references unknown group {group_id}")

    for group in groups:
        declared_members = set(group["members"])
        backlink_members = backlink_members_by_group.get(group["id"], set())
        for member in group["members"]:
            if member not in item_ids:
                errors.append(f"groups[{group['id']}].members references unknown item {member}")
                continue
            member_item = items_by_id[member]
            if member_item["dataset_part"] != group["dataset_part"]:
                errors.append(
                    f"groups[{group['id']}].members includes item {member} from dataset_part "
                    f"{member_item['dataset_part']} instead of {group['dataset_part']}"
                )
        for member in sorted(backlink_members - declared_members):
            errors.append(f"groups[{group['id']}].members is missing backlink member {member}")
        for member in sorted(declared_members - backlink_members):
            errors.append(f"groups[{group['id']}].members includes non-backlink member {member}")
        if group["dataset_part"] == "holidays":
            query_id = group["query"]
            if query_id not in item_ids:
                errors.append(f"groups[{group['id']}].query references unknown item {query_id}")
            else:
                query_item = items_by_id[query_id]
                if query_id not in declared_members:
                    errors.append(f"groups[{group['id']}].query must be a declared member")
                if query_item["dataset_part"] != group["dataset_part"]:
                    errors.append(
                        f"groups[{group['id']}].query references item {query_id} from dataset_part "
                        f"{query_item['dataset_part']} instead of {group['dataset_part']}"
                    )
                if query_item["inria"]["role"] != "query":
                    errors.append(f"groups[{group['id']}].query must reference an item with inria.role=query")
        if group["dataset_part"] == "copydays":
            canonical_id = group["expected_canonical"]
            if canonical_id not in item_ids:
                errors.append(f"groups[{group['id']}].expected_canonical references unknown item {canonical_id}")
            else:
                canonical_item = items_by_id[canonical_id]
                if canonical_id not in declared_members:
                    errors.append(f"groups[{group['id']}].expected_canonical must be a declared member")
                if canonical_item["dataset_part"] != group["dataset_part"]:
                    errors.append(
                        f"groups[{group['id']}].expected_canonical references item {canonical_id} from dataset_part "
                        f"{canonical_item['dataset_part']} instead of {group['dataset_part']}"
                    )
                if canonical_item["inria"]["role"] != "original":
                    errors.append(f"groups[{group['id']}].expected_canonical must reference an item with inria.role=original")
    if errors:
        return errors

    stats = computed_stats(items, groups)
    if selection_stats != stats:
        errors.append(f"selection_stats must match computed stats {stats}")
    thresholds = {
        "item_count": requirements.get("min_items"),
        "holidays_groups": requirements.get("min_holidays_groups"),
        "copydays_groups": requirements.get("min_copydays_groups"),
        "same_scene_groups": requirements.get("min_same_scene_groups"),
        "near_copy_groups": requirements.get("min_near_copy_groups"),
    }
    for stat_name, threshold in thresholds.items():
        if not is_json_integer(threshold) or threshold <= 0:
            errors.append(f"selection_requirements threshold for {stat_name} must be a positive integer")
            continue
        if stats[stat_name] < threshold:
            errors.append(f"{stat_name}={stats[stat_name]} is below required {threshold}")
    if stats["research_dataset_licensed"] != stats["item_count"]:
        errors.append("all selected INRIA items must use the research dataset license model")

    members_by_group: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for item in items:
        inria_group_id = item["inria"]["group_id"]
        members_by_group[inria_group_id].append(item)
    for group_members in members_by_group.values():
        families = {item["inria"]["family"] for item in group_members}
        if len(families) != 1:
            errors.append("INRIA filename groups must not mix Holidays and Copydays families")
        family = next(iter(families))
        roles = {item["inria"]["role"] for item in group_members}
        if family == "holidays" and "query" not in roles:
            errors.append("each selected Holidays group must include its query image")
        if family == "copydays" and not {"original", "copy"}.issubset(roles):
            errors.append("each selected Copydays group must include an original and at least one strong copy")
    return errors


def verify_archive_members(archive_url: str, targets: dict[str, dict[str, Any]]) -> list[str]:
    errors: list[str] = []
    remaining = set(targets)
    try:
        request = urllib.request.Request(archive_url, headers={"User-Agent": "minnex-photos-testdata-selector/1.0"})
        with urllib.request.urlopen(request, timeout=120) as response:
            with tarfile.open(fileobj=response, mode="r|gz") as archive:
                for member in archive:
                    if member.name not in remaining:
                        continue
                    extracted = archive.extractfile(member)
                    if extracted is None:
                        errors.append(f"{archive_url}#{member.name}: selected member is not a regular file")
                        remaining.remove(member.name)
                        continue
                    try:
                        sha256_hasher = hashlib.sha256()
                        byte_count = 0
                        oversized = False
                        expected_byte_size = targets[member.name]["byte_size"]
                        while True:
                            chunk = extracted.read(DOWNLOAD_CHUNK_SIZE)
                            if not chunk:
                                break
                            byte_count += len(chunk)
                            if byte_count > expected_byte_size:
                                errors.append(
                                    f"{archive_url}#{member.name}: byte_size mismatch: expected {expected_byte_size}, actual exceeds expected size"
                                )
                                oversized = True
                                break
                            sha256_hasher.update(chunk)
                        remaining.remove(member.name)
                        if oversized:
                            continue
                        actual_sha256 = sha256_hasher.hexdigest()
                        if actual_sha256 != targets[member.name]["sha256"]:
                            errors.append(
                                f"{archive_url}#{member.name}: SHA-256 mismatch: expected {targets[member.name]['sha256']}, actual {actual_sha256}"
                            )
                        if byte_count != expected_byte_size:
                            errors.append(f"{archive_url}#{member.name}: byte_size mismatch: expected {expected_byte_size}, actual {byte_count}")
                        if not remaining:
                            break
                    finally:
                        extracted.close()
    except (OSError, tarfile.TarError, urllib.error.URLError) as exc:
        errors.append(f"failed to verify archive {archive_url}: {exc}")
    for missing in sorted(remaining):
        errors.append(f"{archive_url}#{missing}: selected member not found in archive")
    return errors


def verify_downloads(payload: dict[str, Any]) -> list[str]:
    if env_flag_enabled("MINNEX_DISABLE_NETWORK"):
        return ["MINNEX_DISABLE_NETWORK is enabled; refusing network download verification"]
    targets_by_archive: dict[str, dict[str, dict[str, Any]]] = defaultdict(dict)
    for item in payload["items"]:
        download = item["download"]
        targets_by_archive[download["archive_url"]][download["archive_member"]] = download
    errors: list[str] = []
    for archive_url, targets in sorted(targets_by_archive.items()):
        errors.extend(verify_archive_members(archive_url, targets))
    return errors


def member_list(payload: dict[str, Any]) -> list[str]:
    return [f"{item['download']['archive_url']}#{item['download']['archive_member']}" for item in payload["items"]]


def main() -> int:
    parser = argparse.ArgumentParser(description="Validate the pinned INRIA Holidays/Copydays source selection.")
    parser.add_argument("--selection", type=Path, default=DEFAULT_SELECTION)
    parser.add_argument("--print-member-list", action="store_true", help="Print archive URL/member lines for selected INRIA files.")
    parser.add_argument("--write-member-list", type=Path, help="Write archive URL/member lines for selected INRIA files.")
    parser.add_argument("--verify-downloads", action="store_true", help="Stream selected archives and verify selected member SHA-256 and byte size.")
    args = parser.parse_args()

    try:
        payload = load_selection(args.selection)
    except SelectionValidationError as exc:
        print(f"INRIA selection validation failed: {exc}", file=sys.stderr)
        return 1
    errors = validate_selection(payload)
    if args.verify_downloads and not errors:
        errors.extend(verify_downloads(payload))
    if errors:
        print("INRIA selection validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1

    lines = member_list(payload)
    if args.print_member_list:
        print("\n".join(lines))
    if args.write_member_list:
        args.write_member_list.write_text("\n".join(lines) + "\n", encoding="utf-8")
    stats = payload["selection_stats"]
    print(
        "INRIA selection validation passed: "
        f"{stats['item_count']} items, "
        f"{stats['holidays_groups']} Holidays groups, "
        f"{stats['copydays_groups']} Copydays groups.",
        file=sys.stderr if args.print_member_list else sys.stdout,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
