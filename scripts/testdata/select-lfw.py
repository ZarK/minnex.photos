#!/usr/bin/env python3
"""Validate and expose the pinned LFW face source selection."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys
import tarfile
import tempfile
import urllib.error
import urllib.parse
import urllib.request
from collections import defaultdict
from pathlib import Path
from typing import Any, TypeGuard


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SELECTION = ROOT / "testdata" / "selections" / "lfw_faces.json"
TRUE_ENV_VALUES = {"1", "true", "yes", "on"}
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
PERSON_NAME_RE = re.compile(r"^[A-Z][A-Za-z]*(?:_[A-Z][A-Za-z]*)*$")
LFW_FILENAME_RE = re.compile(r"^(?P<person>[A-Za-z_]+)_(?P<index>[0-9]{4})\.jpg$")
DOWNLOAD_CHUNK_SIZE = 1024 * 1024
EXPECTED_SOURCE_ID = "lfw"
EXPECTED_SELECTION_ID = "lfw_faces_v1"
EXPECTED_CITATION_KEY = "huang2007lfw"
EXPECTED_LICENSE = "lfw-research-biometric-dataset"
EXPECTED_ARCHIVE_URL = "https://ndownloader.figshare.com/files/5976018"
EXPECTED_ARCHIVE_SHA256 = "055f7d9c632d7370e6fb4afc7468d40f970c34a80d4c6f50ffec63f5a8d536c0"
EXPECTED_ARCHIVE_BYTE_SIZE = 180566744
EXPECTED_ARCHIVE_REDIRECT_HOST = "s3-eu-west-1.amazonaws.com"
EXPECTED_ARCHIVE_REDIRECT_PATH = "/pfigshare-u-files/5976018/lfw.tgz"
EXPECTED_ARCHIVE_REDIRECT_QUERY_KEYS = {
    "X-Amz-Algorithm",
    "X-Amz-Credential",
    "X-Amz-Date",
    "X-Amz-Expires",
    "X-Amz-Signature",
    "X-Amz-SignedHeaders",
}
EXPECTED_GENERATED_FROM = {
    "homepage": "https://vis-www.cs.umass.edu/lfw/",
    "official_archive_url": "http://vis-www.cs.umass.edu/lfw/lfw.tgz",
    "sklearn_figshare_archive_url": EXPECTED_ARCHIVE_URL,
    "archive_filename": "lfw.tgz",
    "archive_kind": "original",
    "archive_root": "lfw/",
    "archive_sha256": EXPECTED_ARCHIVE_SHA256,
    "archive_byte_size": EXPECTED_ARCHIVE_BYTE_SIZE,
    "sklearn_reference": "https://scikit-learn.org/stable/modules/generated/sklearn.datasets.fetch_lfw_people.html",
}
ALLOWED_SELECTION_REASONS = {
    "face_present",
    "identity_label",
    "singleton_identity",
    "clustering_seed",
    "research_dataset",
    "biometric_opt_in_required",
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


def slugify_person(person_name: str) -> str:
    return person_name.lower()


def expected_item_id(person_name: str, image_index: int) -> str:
    return f"lfw_{slugify_person(person_name)}_{image_index:04d}"


def expected_group_id(person_name: str) -> str:
    return f"lfw_identity_{slugify_person(person_name)}"


def expected_file_name(person_name: str, image_index: int) -> str:
    return f"{person_name}_{image_index:04d}.jpg"


def expected_archive_member(person_name: str, file_name: str) -> str:
    return f"lfw/{person_name}/{file_name}"


def expected_relative_path(person_name: str, file_name: str) -> str:
    return f"photos/lfw/{person_name}/{file_name}"


def archive_member_safe(value: str) -> bool:
    if value.startswith("/") or "//" in value or "\\" in value:
        return False
    parts = value.split("/")
    return bool(parts) and all(part and part not in {".", ".."} for part in parts)


def validate_archive_url(value: str, label: str, errors: list[str]) -> None:
    parsed = urllib.parse.urlparse(value)
    if value != EXPECTED_ARCHIVE_URL or parsed.scheme != "https" or parsed.netloc != "ndownloader.figshare.com" or parsed.params or parsed.query or parsed.fragment:
        errors.append(f"{label} must be the pinned scikit-learn Figshare LFW archive URL")


def validate_archive_download_origin(final_url: str) -> str | None:
    final_parsed = urllib.parse.urlparse(final_url)
    expected_parsed = urllib.parse.urlparse(EXPECTED_ARCHIVE_URL)
    if final_parsed.scheme != "https":
        return f"redirected to unexpected download origin {final_url}"
    if (
        final_parsed.netloc == expected_parsed.netloc
        and final_parsed.path == expected_parsed.path
        and not final_parsed.params
        and not final_parsed.query
        and not final_parsed.fragment
    ):
        return None
    if (
        final_parsed.netloc == EXPECTED_ARCHIVE_REDIRECT_HOST
        and final_parsed.path == EXPECTED_ARCHIVE_REDIRECT_PATH
        and not final_parsed.params
        and not final_parsed.fragment
    ):
        try:
            query = urllib.parse.parse_qs(final_parsed.query, keep_blank_values=True, strict_parsing=True)
        except ValueError:
            return f"redirected to unexpected download origin {final_url}"
        if set(query) != EXPECTED_ARCHIVE_REDIRECT_QUERY_KEYS or any(len(values) != 1 or not values[0] for values in query.values()):
            return f"redirected to unexpected download origin {final_url}"
        if query["X-Amz-Algorithm"][0] != "AWS4-HMAC-SHA256" or query["X-Amz-SignedHeaders"][0] != "host":
            return f"redirected to unexpected download origin {final_url}"
        if not query["X-Amz-Expires"][0].isdigit() or int(query["X-Amz-Expires"][0]) > 3600:
            return f"redirected to unexpected download origin {final_url}"
        if not re.fullmatch(r"[0-9a-fA-F]{64}", query["X-Amz-Signature"][0]):
            return f"redirected to unexpected download origin {final_url}"
        return None
    return f"redirected to unexpected download origin {final_url}"


def computed_stats(items: list[dict[str, Any]], groups: list[dict[str, Any]]) -> dict[str, int]:
    members_by_group: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for item in items:
        members_by_group[item["groups"]["identity_group"]].append(item)
    return {
        "item_count": len(items),
        "identity_count": len(groups),
        "clustered_identity_count": sum(1 for members in members_by_group.values() if len(members) >= 2),
        "singleton_identity_count": sum(1 for members in members_by_group.values() if len(members) == 1),
        "biometric_items": sum(1 for item in items if item["lfw"]["data_sensitivity"] == "biometric"),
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
    if group_map.get("type") != "identity":
        errors.append(f"{label}.type must be identity")
    person_name = require_string(group_map.get("identity_name"), f"{label}.identity_name", errors)
    if person_name:
        if not PERSON_NAME_RE.fullmatch(person_name):
            errors.append(f"{label}.identity_name must be an LFW underscore-separated identity name")
        if group_id and group_id != expected_group_id(person_name):
            errors.append(f"{label}.id must match identity_name")
    members = group_map.get("members")
    if not isinstance(members, list) or not members or not all(isinstance(member, str) and member for member in members):
        errors.append(f"{label}.members must list at least one item id")
    elif len(members) != len(set(members)):
        errors.append(f"{label}.members must not contain duplicate item ids")
    expected_cluster = group_map.get("expected_cluster")
    if type(expected_cluster) is not bool:
        errors.append(f"{label}.expected_cluster must be a boolean")
    elif isinstance(members, list):
        if expected_cluster and len(members) < 2:
            errors.append(f"{label}.expected_cluster true requires at least two members")
        if not expected_cluster and len(members) != 1:
            errors.append(f"{label}.expected_cluster false requires exactly one member")
    require_string(group_map.get("source_ground_truth"), f"{label}.source_ground_truth", errors)
    return group_map


def validate_item(item: Any, index: int, seen_ids: set[str], seen_members: set[str], errors: list[str]) -> dict[str, Any]:
    label = f"items[{index}]"
    item_map = require_mapping(item, label, errors)
    item_id = require_string(item_map.get("id"), f"{label}.id", errors)
    if item_id:
        if item_id in seen_ids:
            errors.append(f"{label}.id duplicates {item_id}")
        else:
            seen_ids.add(item_id)
    if item_map.get("media_kind") != "image":
        errors.append(f"{label}.media_kind must be image")
    file_name = require_string(item_map.get("file_name"), f"{label}.file_name", errors)
    file_match = LFW_FILENAME_RE.fullmatch(file_name) if file_name else None
    if file_name and file_match is None:
        errors.append(f"{label}.file_name must be an LFW JPEG filename")

    lfw = require_mapping(item_map.get("lfw"), f"{label}.lfw", errors)
    person_name = require_string(lfw.get("person_name"), f"{label}.lfw.person_name", errors)
    if person_name and not PERSON_NAME_RE.fullmatch(person_name):
        errors.append(f"{label}.lfw.person_name must be an LFW underscore-separated identity name")
    image_index = lfw.get("image_index")
    if not is_json_integer(image_index) or image_index <= 0:
        errors.append(f"{label}.lfw.image_index must be a positive integer")
        image_index = 0
    if file_match and person_name and file_match.group("person") != person_name:
        errors.append(f"{label}.file_name person must match lfw.person_name")
    if file_match and image_index and int(file_match.group("index")) != image_index:
        errors.append(f"{label}.file_name index must match lfw.image_index")
    if person_name and image_index and item_id and item_id != expected_item_id(person_name, image_index):
        errors.append(f"{label}.id must match LFW person and image index")
    identity_group = require_string(lfw.get("identity_group"), f"{label}.lfw.identity_group", errors)
    if person_name and identity_group and identity_group != expected_group_id(person_name):
        errors.append(f"{label}.lfw.identity_group must match person_name")
    if lfw.get("archive_kind") != "original":
        errors.append(f"{label}.lfw.archive_kind must be original")
    if lfw.get("data_sensitivity") != "biometric":
        errors.append(f"{label}.lfw.data_sensitivity must be biometric")
    if lfw.get("usage_gate") != "accept-biometric-data":
        errors.append(f"{label}.lfw.usage_gate must be accept-biometric-data")

    relative_path = require_string(item_map.get("relative_path"), f"{label}.relative_path", errors)
    if person_name and file_name and relative_path != expected_relative_path(person_name, file_name):
        errors.append(f"{label}.relative_path must be {expected_relative_path(person_name, file_name)}")

    download = require_mapping(item_map.get("download"), f"{label}.download", errors)
    archive_url = require_string(download.get("archive_url"), f"{label}.download.archive_url", errors)
    if archive_url:
        validate_archive_url(archive_url, f"{label}.download.archive_url", errors)
    archive_member = require_string(download.get("archive_member"), f"{label}.download.archive_member", errors)
    if archive_member:
        if not archive_member_safe(archive_member):
            errors.append(f"{label}.download.archive_member must be a safe relative archive path")
        elif person_name and file_name and archive_member != expected_archive_member(person_name, file_name):
            errors.append(f"{label}.download.archive_member must match selected LFW file")
        if archive_member in seen_members:
            errors.append(f"{label}.download duplicates archive member {archive_member}")
        else:
            seen_members.add(archive_member)
    if download.get("archive_sha256") != EXPECTED_ARCHIVE_SHA256:
        errors.append(f"{label}.download.archive_sha256 must match the pinned LFW archive SHA-256")
    if download.get("archive_byte_size") != EXPECTED_ARCHIVE_BYTE_SIZE:
        errors.append(f"{label}.download.archive_byte_size must match the pinned LFW archive byte size")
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
    if source.get("landing_url") != EXPECTED_GENERATED_FROM["homepage"]:
        errors.append(f"{label}.source.landing_url must be {EXPECTED_GENERATED_FROM['homepage']}")
    for source_field in ("license_name", "attribution"):
        require_string(source.get(source_field), f"{label}.source.{source_field}", errors)
    attribution = source.get("attribution")
    if isinstance(attribution, str) and ("Labeled Faces in the Wild" not in attribution or "Huang" not in attribution):
        errors.append(f"{label}.source.attribution must include Labeled Faces in the Wild and Huang et al. citation context")

    groups = require_mapping(item_map.get("groups"), f"{label}.groups", errors)
    if identity_group and groups.get("identity_group") != identity_group:
        errors.append(f"{label}.groups.identity_group must match lfw.identity_group")

    reasons = item_map.get("selection_reasons")
    required_reasons = {"face_present", "identity_label", "research_dataset", "biometric_opt_in_required", "hash_pinned"}
    reasons_valid = isinstance(reasons, list) and all(isinstance(reason, str) and reason.strip() for reason in reasons)
    reason_set = {reason for reason in reasons} if reasons_valid and isinstance(reasons, list) else set()
    if not reasons_valid or not required_reasons.issubset(reason_set):
        errors.append(f"{label}.selection_reasons must include {', '.join(sorted(required_reasons))}")
    elif not reason_set.issubset(ALLOWED_SELECTION_REASONS):
        errors.append(f"{label}.selection_reasons contains unsupported LFW reason")
    if "singleton_identity" in reason_set and "clustering_seed" in reason_set:
        errors.append(f"{label}.selection_reasons must not mix singleton_identity and clustering_seed")
    return item_map


def validate_selection(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    schema_version = payload.get("schema_version")
    if not is_json_integer(schema_version) or schema_version != 1:
        errors.append("schema_version must be 1")
    if payload.get("source_id") != EXPECTED_SOURCE_ID:
        errors.append(f"source_id must be {EXPECTED_SOURCE_ID}")
    if payload.get("selection_id") != EXPECTED_SELECTION_ID:
        errors.append(f"selection_id must be {EXPECTED_SELECTION_ID}")
    if payload.get("profile") != "faces":
        errors.append("profile must be faces")
    require_string(payload.get("description"), "description", errors)
    generated_from_error_count = len(errors)
    generated_from = require_mapping(payload.get("generated_from"), "generated_from", errors)
    if len(errors) == generated_from_error_count and generated_from != EXPECTED_GENERATED_FROM:
        errors.append("generated_from must match pinned LFW archive metadata")

    requirements = require_mapping(payload.get("selection_requirements"), "selection_requirements", errors)
    for required_bool in (
        "require_hash_pins",
        "require_archive_member_pins",
        "require_research_dataset_license",
        "require_biometric_acceptance",
    ):
        if requirements.get(required_bool) is not True:
            errors.append(f"selection_requirements.{required_bool} must be true")
    selection_stats = require_mapping(payload.get("selection_stats"), "selection_stats", errors)
    for stat_name in (
        "item_count",
        "identity_count",
        "clustered_identity_count",
        "singleton_identity_count",
        "biometric_items",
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
    seen_members: set[str] = set()
    items = [validate_item(item, index, seen_ids, seen_members, errors) for index, item in enumerate(items_value)]
    if errors:
        return errors

    item_ids = {item["id"] for item in items}
    group_ids = {group["id"] for group in groups}
    items_by_group: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for item in items:
        group_id = item["groups"]["identity_group"]
        items_by_group[group_id].append(item)
        if group_id not in group_ids:
            errors.append(f"items[{item['id']}].groups references unknown identity group {group_id}")
    for group in groups:
        members = set(group["members"])
        backlink_members = {item["id"] for item in items_by_group.get(group["id"], [])}
        for member in group["members"]:
            if member not in item_ids:
                errors.append(f"groups[{group['id']}].members references unknown item {member}")
        for member in sorted(backlink_members - members):
            errors.append(f"groups[{group['id']}].members is missing backlink member {member}")
        for member in sorted(members - backlink_members):
            if member in item_ids:
                errors.append(f"groups[{group['id']}].members includes non-backlink member {member}")
        if group["expected_cluster"] and len(backlink_members) < 2:
            errors.append(f"groups[{group['id']}].expected_cluster requires at least two selected items")
        if not group["expected_cluster"] and len(backlink_members) != 1:
            errors.append(f"groups[{group['id']}].singleton identity groups must have exactly one selected item")
    if errors:
        return errors

    stats = computed_stats(items, groups)
    if selection_stats != stats:
        errors.append(f"selection_stats must match computed stats {stats}")
    thresholds = {
        "item_count": requirements.get("min_items"),
        "identity_count": requirements.get("min_identities"),
        "clustered_identity_count": requirements.get("min_clustered_identities"),
        "singleton_identity_count": requirements.get("min_singleton_identities"),
    }
    for stat_name, threshold in thresholds.items():
        if not is_json_integer(threshold) or threshold <= 0:
            errors.append(f"selection_requirements threshold for {stat_name} must be a positive integer")
            continue
        if stats[stat_name] < threshold:
            errors.append(f"{stat_name}={stats[stat_name]} is below required {threshold}")
    if stats["biometric_items"] != stats["item_count"]:
        errors.append("all selected LFW items must be marked biometric")
    if stats["research_dataset_licensed"] != stats["item_count"]:
        errors.append("all selected LFW items must use the research biometric dataset license model")
    for group_id, group_items in items_by_group.items():
        reason_name = "clustering_seed" if len(group_items) >= 2 else "singleton_identity"
        for item in group_items:
            if reason_name not in item["selection_reasons"]:
                errors.append(f"items[{item['id']}].selection_reasons must include {reason_name} for {group_id}")
    return errors


def download_archive(archive_url: str) -> tuple[Path, list[str]]:
    errors: list[str] = []
    temporary = tempfile.NamedTemporaryFile(prefix="minnex-lfw-", suffix=".tgz", delete=False)
    archive_path = Path(temporary.name)
    sha256_hasher = hashlib.sha256()
    byte_count = 0
    try:
        with temporary:
            request = urllib.request.Request(
                archive_url,
                headers={"User-Agent": "minnex-photos-testdata-selector/1.0 (https://github.com/ZarK/minnex.photos)"},
            )
            with urllib.request.urlopen(request, timeout=120) as response:
                final_url = response.geturl()
                origin_error = validate_archive_download_origin(final_url)
                if origin_error:
                    return archive_path, [f"{archive_url}: {origin_error}"]
                while True:
                    chunk = response.read(DOWNLOAD_CHUNK_SIZE)
                    if not chunk:
                        break
                    byte_count += len(chunk)
                    if byte_count > EXPECTED_ARCHIVE_BYTE_SIZE:
                        return archive_path, [
                            f"{archive_url}: archive byte_size mismatch: expected {EXPECTED_ARCHIVE_BYTE_SIZE}, actual exceeds expected size"
                        ]
                    sha256_hasher.update(chunk)
                    temporary.write(chunk)
    except (OSError, urllib.error.URLError) as exc:
        archive_path.unlink(missing_ok=True)
        return archive_path, [f"failed to download archive {archive_url}: {exc}"]
    actual_sha256 = sha256_hasher.hexdigest()
    if actual_sha256 != EXPECTED_ARCHIVE_SHA256:
        errors.append(f"{archive_url}: archive SHA-256 mismatch: expected {EXPECTED_ARCHIVE_SHA256}, actual {actual_sha256}")
    if byte_count != EXPECTED_ARCHIVE_BYTE_SIZE:
        errors.append(f"{archive_url}: archive byte_size mismatch: expected {EXPECTED_ARCHIVE_BYTE_SIZE}, actual {byte_count}")
    return archive_path, errors


def verify_archive_members(archive_url: str, targets: dict[str, dict[str, Any]]) -> list[str]:
    archive_path, errors = download_archive(archive_url)
    if errors:
        archive_path.unlink(missing_ok=True)
        return errors
    remaining = set(targets)
    try:
        with tarfile.open(archive_path, "r:gz") as archive:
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
                    expected_byte_size = targets[member.name]["byte_size"]
                    oversized = False
                    while True:
                        chunk = extracted.read(DOWNLOAD_CHUNK_SIZE)
                        if not chunk:
                            break
                        byte_count += len(chunk)
                        if byte_count > expected_byte_size:
                            errors.append(f"{archive_url}#{member.name}: byte_size mismatch: expected {expected_byte_size}, actual exceeds expected size")
                            oversized = True
                            break
                        sha256_hasher.update(chunk)
                    remaining.remove(member.name)
                    if oversized:
                        continue
                    actual_sha256 = sha256_hasher.hexdigest()
                    if actual_sha256 != targets[member.name]["sha256"]:
                        errors.append(f"{archive_url}#{member.name}: SHA-256 mismatch: expected {targets[member.name]['sha256']}, actual {actual_sha256}")
                    if byte_count != expected_byte_size:
                        errors.append(f"{archive_url}#{member.name}: byte_size mismatch: expected {expected_byte_size}, actual {byte_count}")
                    if not remaining:
                        break
                finally:
                    extracted.close()
    except (OSError, tarfile.TarError) as exc:
        errors.append(f"failed to verify archive {archive_url}: {exc}")
    finally:
        archive_path.unlink(missing_ok=True)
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
    parser = argparse.ArgumentParser(description="Validate the pinned LFW face source selection.")
    parser.add_argument("--selection", type=Path, default=DEFAULT_SELECTION)
    parser.add_argument("--print-member-list", action="store_true", help="Print archive URL/member lines for selected LFW files.")
    parser.add_argument("--write-member-list", type=Path, help="Write archive URL/member lines for selected LFW files.")
    parser.add_argument(
        "--accept-biometric-data",
        action="store_true",
        help="Acknowledge LFW biometric face data terms before live archive verification.",
    )
    parser.add_argument("--verify-downloads", action="store_true", help="Download the LFW archive and verify selected member SHA-256 and byte size.")
    args = parser.parse_args()

    try:
        payload = load_selection(args.selection)
    except SelectionValidationError as exc:
        print(f"LFW selection validation failed: {exc}", file=sys.stderr)
        return 1
    errors = validate_selection(payload)
    if args.verify_downloads and not args.accept_biometric_data:
        errors.append("--verify-downloads requires --accept-biometric-data for the LFW biometric archive")
    if args.verify_downloads and not errors:
        errors.extend(verify_downloads(payload))
    if errors:
        print("LFW selection validation failed:", file=sys.stderr)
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
        "LFW selection validation passed: "
        f"{stats['item_count']} items, "
        f"{stats['identity_count']} identities, "
        f"{stats['clustered_identity_count']} clustered identities.",
        file=sys.stderr if args.print_member_list else sys.stdout,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
