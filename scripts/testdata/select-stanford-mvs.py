#!/usr/bin/env python3
"""Validate and expose the pinned Stanford Mobile Visual Search selection."""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request
from collections import defaultdict
from pathlib import Path
from typing import Any, TypeGuard


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SELECTION = ROOT / "testdata" / "selections" / "stanford_mvs_retrieval.json"
TRUE_ENV_VALUES = {"1", "true", "yes", "on"}
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
JPEG_FILENAME_RE = re.compile(r"^[0-9]{3,4}\.jpg$")
DOWNLOAD_CHUNK_SIZE = 1024 * 1024
EXPECTED_SOURCE_ID = "stanford_mobile_visual_search"
EXPECTED_CITATION_KEY = "chandrasekhar2011stanfordmvs"
EXPECTED_LICENSE = "stanford-mvs-research-dataset"
EXPECTED_WPI_IMAGES_ROOT = "https://web.cs.wpi.edu/~claypool/mmsys-dataset/2011/stanford/mvs_images/"
EXPECTED_GENERATED_FROM = {
    "purl": "https://purl.stanford.edu/rb470rw0983",
    "purl_xml": "https://purl.stanford.edu/rb470rw0983.xml",
    "wpi_homepage": "https://web.cs.wpi.edu/~claypool/mmsys-dataset/2011/stanford/",
    "wpi_images_root": EXPECTED_WPI_IMAGES_ROOT,
    "book_covers_zip_md5": "59d752a4c96ea8536626c4e4949f45a4",
    "business_cards_zip_md5": "89ef5319fa6b892ca0b14df5a39372eb",
    "cd_covers_zip_md5": "ab5d694e1564ebab2158513e1a09d95d",
    "landmarks_zip_md5": "2997b6464a5c1ae5f3c8058dff9fe8fe",
    "print_zip_md5": "fc1aa9f0c6a5dc73ee5b1d992b1d54a5",
    "video_frames_zip_md5": "6b0697190b580d41136643968e096868",
}
EXPECTED_CATEGORIES = {
    "book_covers": {"Reference", "Canon", "Droid", "E63", "Palm"},
    "business_cards": {"Reference", "Canon", "Droid", "E63", "Palm"},
    "cd_covers": {"Reference", "Canon", "Droid", "E63", "Palm"},
    "landmarks": {"Reference", "Query"},
    "print": {"Reference", "Canon", "Droid", "E63", "Palm"},
    "video_frames": {"Reference", "5800", "N97", "N900", "iPhone"},
}
CATEGORY_REASONS = {
    "book_covers": "book_cover",
    "business_cards": "business_card",
    "cd_covers": "product_cover",
    "landmarks": "landmark",
    "print": "text_document",
    "video_frames": "video_frame",
}
ALLOWED_SELECTION_REASONS = set(CATEGORY_REASONS.values()) | {
    "reference_image",
    "phone_query",
    "query_reference_group",
    "research_dataset",
    "hash_pinned",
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


def expected_url(category: str, device: str, file_name: str) -> str:
    return f"{EXPECTED_WPI_IMAGES_ROOT}{category}/{device}/{file_name}"


def expected_relative_path(category: str, device: str, file_name: str) -> str:
    return f"photos/stanford_mvs/{category}/{device}/{file_name}"


def validate_url(value: str, label: str, errors: list[str]) -> None:
    parsed = urllib.parse.urlparse(value)
    if parsed.scheme != "https" or parsed.netloc != "web.cs.wpi.edu" or parsed.params or parsed.query or parsed.fragment:
        errors.append(f"{label} must be a Stanford MVS HTTPS URL without params, query, or fragment")


def computed_stats(items: list[dict[str, Any]], groups: list[dict[str, Any]]) -> dict[str, int]:
    return {
        "item_count": len(items),
        "group_count": len(groups),
        "category_count": len({item["category"] for item in items}),
        "query_items": sum(1 for item in items if item["stanford_mvs"]["role"] == "query"),
        "reference_items": sum(1 for item in items if item["stanford_mvs"]["role"] == "reference"),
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
    category = require_string(group_map.get("category"), f"{label}.category", errors)
    if category and category not in EXPECTED_CATEGORIES:
        errors.append(f"{label}.category must be one of {sorted(EXPECTED_CATEGORIES)}")
    if group_map.get("type") != "query_reference":
        errors.append(f"{label}.type must be query_reference")
    members = group_map.get("members")
    if not isinstance(members, list) or len(members) < 2 or not all(isinstance(member, str) and member for member in members):
        errors.append(f"{label}.members must list at least two item ids")
    elif len(members) != len(set(members)):
        errors.append(f"{label}.members must not contain duplicate item ids")
    reference = require_string(group_map.get("reference"), f"{label}.reference", errors)
    if isinstance(members, list) and reference and reference not in members:
        errors.append(f"{label}.reference must be a member")
    queries = group_map.get("queries")
    if not isinstance(queries, list) or not queries or not all(isinstance(query, str) and query for query in queries):
        errors.append(f"{label}.queries must list at least one query item id")
    elif len(queries) != len(set(queries)):
        errors.append(f"{label}.queries must not contain duplicate item ids")
    elif isinstance(members, list):
        for query in queries:
            if query not in members:
                errors.append(f"{label}.queries must reference group members")
    require_string(group_map.get("source_ground_truth"), f"{label}.source_ground_truth", errors)
    return group_map


def validate_item(item: Any, index: int, seen_ids: set[str], seen_urls: set[str], errors: list[str]) -> dict[str, Any]:
    label = f"items[{index}]"
    item_map = require_mapping(item, label, errors)
    item_id = require_string(item_map.get("id"), f"{label}.id", errors)
    if item_id:
        if item_id in seen_ids:
            errors.append(f"{label}.id duplicates {item_id}")
        else:
            seen_ids.add(item_id)
    category = require_string(item_map.get("category"), f"{label}.category", errors)
    if category and category not in EXPECTED_CATEGORIES:
        errors.append(f"{label}.category must be one of {sorted(EXPECTED_CATEGORIES)}")
    file_name = require_string(item_map.get("file_name"), f"{label}.file_name", errors)
    if file_name and not JPEG_FILENAME_RE.fullmatch(file_name):
        errors.append(f"{label}.file_name must be a zero-padded Stanford MVS JPEG filename")

    stanford_mvs = require_mapping(item_map.get("stanford_mvs"), f"{label}.stanford_mvs", errors)
    role = require_string(stanford_mvs.get("role"), f"{label}.stanford_mvs.role", errors)
    if role and role not in {"reference", "query"}:
        errors.append(f"{label}.stanford_mvs.role must be reference or query")
    group_id = require_string(stanford_mvs.get("group_id"), f"{label}.stanford_mvs.group_id", errors)
    device = require_string(stanford_mvs.get("device"), f"{label}.stanford_mvs.device", errors)
    if category and device and device not in EXPECTED_CATEGORIES.get(category, set()):
        errors.append(f"{label}.stanford_mvs.device is not valid for category {category}")
    if role == "reference" and device != "Reference":
        errors.append(f"{label}.stanford_mvs.device must be Reference for reference items")
    if role == "query" and device == "Reference":
        errors.append(f"{label}.stanford_mvs.device must not be Reference for query items")
    join_key = require_string(stanford_mvs.get("join_key"), f"{label}.stanford_mvs.join_key", errors)
    if file_name and join_key and join_key != file_name:
        errors.append(f"{label}.stanford_mvs.join_key must match file_name")

    relative_path = require_string(item_map.get("relative_path"), f"{label}.relative_path", errors)
    if category and device and file_name and relative_path != expected_relative_path(category, device, file_name):
        errors.append(f"{label}.relative_path must be {expected_relative_path(category, device, file_name)}")

    download = require_mapping(item_map.get("download"), f"{label}.download", errors)
    url = require_string(download.get("url"), f"{label}.download.url", errors)
    if url:
        validate_url(url, f"{label}.download.url", errors)
        if category and device and file_name and url != expected_url(category, device, file_name):
            errors.append(f"{label}.download.url must match Stanford MVS category/device/file")
        if url in seen_urls:
            errors.append(f"{label}.download.url duplicates {url}")
        else:
            seen_urls.add(url)
    sha256 = require_string(download.get("sha256"), f"{label}.download.sha256", errors)
    if sha256 and not SHA256_RE.fullmatch(sha256):
        errors.append(f"{label}.download.sha256 must be lowercase SHA-256 hex")
    byte_size = download.get("byte_size")
    if not is_json_integer(byte_size) or byte_size <= 0:
        errors.append(f"{label}.download.byte_size must be a positive integer")

    source = require_mapping(item_map.get("source"), f"{label}.source", errors)
    source_url = require_string(source.get("source_url"), f"{label}.source.source_url", errors)
    if url and source_url != url:
        errors.append(f"{label}.source.source_url must match download.url")
    if source.get("dataset") != EXPECTED_SOURCE_ID:
        errors.append(f"{label}.source.dataset must be {EXPECTED_SOURCE_ID}")
    if source.get("license") != EXPECTED_LICENSE:
        errors.append(f"{label}.source.license must be {EXPECTED_LICENSE}")
    if source.get("citation_key") != EXPECTED_CITATION_KEY:
        errors.append(f"{label}.source.citation_key must be {EXPECTED_CITATION_KEY}")
    if source.get("redistribution") != "download_by_script":
        errors.append(f"{label}.source.redistribution must be download_by_script")
    if source.get("landing_url") != EXPECTED_GENERATED_FROM["purl"]:
        errors.append(f"{label}.source.landing_url must be {EXPECTED_GENERATED_FROM['purl']}")
    for source_field in ("license_name", "attribution"):
        require_string(source.get(source_field), f"{label}.source.{source_field}", errors)

    groups = require_mapping(item_map.get("groups"), f"{label}.groups", errors)
    if groups.get("retrieval_group") != group_id:
        errors.append(f"{label}.groups.retrieval_group must match stanford_mvs.group_id")

    reasons = item_map.get("selection_reasons")
    required_reasons = {"query_reference_group", "research_dataset", "hash_pinned"}
    if category in CATEGORY_REASONS:
        required_reasons.add(CATEGORY_REASONS[category])
    if role == "reference":
        required_reasons.add("reference_image")
    if role == "query":
        required_reasons.add("phone_query")
    reasons_valid = isinstance(reasons, list) and all(isinstance(reason, str) and reason.strip() for reason in reasons)
    reason_set = {reason for reason in reasons} if reasons_valid and isinstance(reasons, list) else set()
    if not reasons_valid or not required_reasons.issubset(reason_set):
        errors.append(f"{label}.selection_reasons must include {', '.join(sorted(required_reasons))}")
    elif not reason_set.issubset(ALLOWED_SELECTION_REASONS):
        errors.append(f"{label}.selection_reasons contains unsupported Stanford MVS reason")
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
    if payload.get("selection_id") != "stanford_mvs_retrieval_v1":
        errors.append("selection_id must be stanford_mvs_retrieval_v1")
    generated_from_error_count = len(errors)
    generated_from = require_mapping(payload.get("generated_from"), "generated_from", errors)
    if len(errors) == generated_from_error_count and generated_from != EXPECTED_GENERATED_FROM:
        errors.append("generated_from must match pinned Stanford MVS metadata URLs and archive checksums")
    require_string(payload.get("description"), "description", errors)

    requirements = require_mapping(payload.get("selection_requirements"), "selection_requirements", errors)
    if requirements.get("require_hash_pins") is not True:
        errors.append("selection_requirements.require_hash_pins must be true")
    if requirements.get("require_research_dataset_license") is not True:
        errors.append("selection_requirements.require_research_dataset_license must be true")

    selection_stats = require_mapping(payload.get("selection_stats"), "selection_stats", errors)
    for stat_name in (
        "item_count",
        "group_count",
        "category_count",
        "query_items",
        "reference_items",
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
    seen_urls: set[str] = set()
    items = [validate_item(item, index, seen_ids, seen_urls, errors) for index, item in enumerate(items_value)]
    if errors:
        return errors

    item_ids = {item["id"] for item in items}
    items_by_id = {item["id"]: item for item in items}
    group_ids = {group["id"] for group in groups}
    backlink_members_by_group: dict[str, set[str]] = defaultdict(set)
    for item_index, item in enumerate(items):
        group_id = item["groups"]["retrieval_group"]
        backlink_members_by_group[group_id].add(item["id"])
        if group_id not in group_ids:
            errors.append(f"items[{item_index}].groups references unknown group {group_id} (item id: {item['id']})")

    for group in groups:
        declared_members = set(group["members"])
        backlink_members = backlink_members_by_group.get(group["id"], set())
        reference_id = group["reference"]
        reference_item = items_by_id.get(reference_id)
        for member in group["members"]:
            if member not in item_ids:
                errors.append(f"groups[{group['id']}].members references unknown item {member}")
                continue
            member_item = items_by_id[member]
            if member_item["category"] != group["category"]:
                errors.append(f"groups[{group['id']}].members includes item {member} from category {member_item['category']}")
            if reference_item is not None and member_item["stanford_mvs"]["join_key"] != reference_item["stanford_mvs"]["join_key"]:
                errors.append(f"groups[{group['id']}].members must share the same Stanford MVS join key")
        for member in sorted(backlink_members - declared_members):
            errors.append(f"groups[{group['id']}].members is missing backlink member {member}")
        for member in sorted(declared_members - backlink_members):
            errors.append(f"groups[{group['id']}].members includes non-backlink member {member}")
        if reference_id not in item_ids:
            errors.append(f"groups[{group['id']}].reference references unknown item {reference_id}")
        elif reference_item is not None and reference_item["stanford_mvs"]["role"] != "reference":
            errors.append(f"groups[{group['id']}].reference must reference an item with stanford_mvs.role=reference")
        member_items = [items_by_id[member] for member in declared_members if member in item_ids]
        reference_member_ids = {member["id"] for member in member_items if member["stanford_mvs"]["role"] == "reference"}
        query_member_ids = {member["id"] for member in member_items if member["stanford_mvs"]["role"] == "query"}
        if reference_member_ids != {reference_id}:
            errors.append(f"groups[{group['id']}].reference must be the only reference-role member")
        if len(group["queries"]) != len(query_member_ids) or set(group["queries"]) != query_member_ids:
            errors.append(f"groups[{group['id']}].queries must match query-role members")
        for query_id in group["queries"]:
            if query_id not in item_ids:
                errors.append(f"groups[{group['id']}].queries references unknown item {query_id}")
            elif items_by_id[query_id]["stanford_mvs"]["role"] != "query":
                errors.append(f"groups[{group['id']}].queries must reference items with stanford_mvs.role=query")
    if errors:
        return errors

    stats = computed_stats(items, groups)
    if selection_stats != stats:
        errors.append(f"selection_stats must match computed stats {stats}")
    thresholds = {
        "item_count": requirements.get("min_items"),
        "group_count": requirements.get("min_groups"),
        "category_count": requirements.get("min_categories"),
        "query_items": requirements.get("min_query_items"),
        "reference_items": requirements.get("min_reference_items"),
    }
    for stat_name, threshold in thresholds.items():
        if not is_json_integer(threshold) or threshold <= 0:
            errors.append(f"selection_requirements threshold for {stat_name} must be a positive integer")
            continue
        if stats[stat_name] < threshold:
            errors.append(f"{stat_name}={stats[stat_name]} is below required {threshold}")
    if stats["research_dataset_licensed"] != stats["item_count"]:
        errors.append("all selected Stanford MVS items must use the research dataset license model")
    return errors


def verify_url(item_id: str, url: str, expected_sha256: str, expected_byte_size: int) -> list[str]:
    errors: list[str] = []
    try:
        request = urllib.request.Request(url, headers={"User-Agent": "minnex-photos-testdata-selector/1.0"})
        with urllib.request.urlopen(request, timeout=120) as response:
            final_url = response.geturl()
            if final_url != url:
                return [f"items[{item_id}] {url}: redirected to unexpected final URL {final_url}"]
            sha256_hasher = hashlib.sha256()
            byte_count = 0
            while True:
                chunk = response.read(DOWNLOAD_CHUNK_SIZE)
                if not chunk:
                    break
                byte_count += len(chunk)
                if byte_count > expected_byte_size:
                    errors.append(f"items[{item_id}] {url}: byte_size mismatch: expected {expected_byte_size}, actual exceeds expected size")
                    return errors
                sha256_hasher.update(chunk)
    except (OSError, urllib.error.URLError) as exc:
        return [f"failed to verify items[{item_id}] {url}: {exc}"]
    actual_sha256 = sha256_hasher.hexdigest()
    if actual_sha256 != expected_sha256:
        errors.append(f"items[{item_id}] {url}: SHA-256 mismatch: expected {expected_sha256}, actual {actual_sha256}")
    if byte_count != expected_byte_size:
        errors.append(f"items[{item_id}] {url}: byte_size mismatch: expected {expected_byte_size}, actual {byte_count}")
    return errors


def verify_downloads(payload: dict[str, Any]) -> list[str]:
    if env_flag_enabled("MINNEX_DISABLE_NETWORK"):
        return ["MINNEX_DISABLE_NETWORK is enabled; refusing network download verification"]
    errors: list[str] = []
    for item in payload["items"]:
        download = item["download"]
        errors.extend(verify_url(item["id"], download["url"], download["sha256"], download["byte_size"]))
    return errors


def image_list(payload: dict[str, Any]) -> list[str]:
    return [item["download"]["url"] for item in payload["items"]]


def main() -> int:
    parser = argparse.ArgumentParser(description="Validate the pinned Stanford Mobile Visual Search source selection.")
    parser.add_argument("--selection", type=Path, default=DEFAULT_SELECTION)
    parser.add_argument("--print-image-list", action="store_true", help="Print selected Stanford MVS image URLs.")
    parser.add_argument("--write-image-list", type=Path, help="Write selected Stanford MVS image URLs to a file.")
    parser.add_argument("--verify-downloads", action="store_true", help="Download selected images and verify SHA-256 and byte size.")
    args = parser.parse_args()

    try:
        payload = load_selection(args.selection)
    except SelectionValidationError as exc:
        print(f"Stanford MVS selection validation failed: {exc}", file=sys.stderr)
        return 1
    errors = validate_selection(payload)
    if args.verify_downloads and not errors:
        errors.extend(verify_downloads(payload))
    if errors:
        print("Stanford MVS selection validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1
    lines = image_list(payload)
    if args.write_image_list:
        args.write_image_list.write_text("\n".join(lines) + "\n", encoding="utf-8")
    if args.print_image_list:
        for line in lines:
            print(line)
    summary_stream = sys.stderr if args.print_image_list else sys.stdout
    print(
        f"Stanford MVS selection validation passed: {payload['selection_stats']['item_count']} items, "
        f"{payload['selection_stats']['group_count']} query/reference groups.",
        file=summary_stream,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
