#!/usr/bin/env python3
"""Validate and expose pinned research video source selections."""

from __future__ import annotations

import argparse
import json
import os
import re
import ssl
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request
from collections import defaultdict
from pathlib import Path
from typing import Any, TypeGuard


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SELECTIONS = (
    ROOT / "testdata" / "selections" / "ucf101_video.json",
    ROOT / "testdata" / "selections" / "hmdb51_video.json",
)
TRUE_ENV_VALUES = {"1", "true", "yes", "on"}
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
UCF101_FILENAME_RE = re.compile(r"^v_(?P<class>[A-Za-z0-9]+)_g(?P<group>[0-9]{2})_c(?P<clip>[0-9]{2})\.avi$")
ALLOWED_SELECTION_REASONS = {
    "video_file",
    "avi_format",
    "action_class_label",
    "action_group_seed",
    "research_video_terms_required",
    "hash_pinned",
}

SOURCE_CONFIGS: dict[str, dict[str, Any]] = {
    "ucf101": {
        "selection_id": "ucf101_video_v1",
        "citation_key": "soomro2012ucf101",
        "license": "ucf101-research-video-dataset",
        "metadata_key": "ucf101",
        "archive_url": "https://www.crcv.ucf.edu/data/UCF101/UCF101.rar",
        "archive_sha256": "0134017684128f64525fca6071477174e3001f3586b6271c6628b056f7093259",
        "archive_byte_size": 6932971618,
        "generated_from": {
            "homepage": "https://www.crcv.ucf.edu/research/data-sets/ucf101/",
            "official_dataset_page": "https://www.crcv.ucf.edu/data/UCF101.php",
            "official_archive_url": "https://www.crcv.ucf.edu/data/UCF101/UCF101.rar",
            "archive_filename": "UCF101.rar",
            "archive_kind": "original-rar",
            "archive_root": "UCF-101/",
            "archive_sha256": "0134017684128f64525fca6071477174e3001f3586b6271c6628b056f7093259",
            "archive_byte_size": 6932971618,
            "official_splits_url": "https://www.crcv.ucf.edu/data/UCF101/UCF101TrainTestSplits-RecognitionTask.zip",
            "official_splits_byte_size": 113943,
            "structure_reference": "https://github.com/pytorch/vision/blob/main/torchvision/datasets/ucf101.py",
        },
    },
    "hmdb51": {
        "selection_id": "hmdb51_video_v1",
        "citation_key": "kuehne2011hmdb",
        "license": "hmdb51-research-video-dataset",
        "metadata_key": "hmdb51",
        "archive_url": "https://huggingface.co/datasets/jili5044/hmdb51/resolve/main/hmdb51.zip",
        "archive_sha256": "fd9a7ee3d1486ebe522bcbb15af645973d61f2620f6cfaf0ed6a9102ab3ac606",
        "archive_byte_size": 2117581749,
        "generated_from": {
            "homepage": "https://serre-lab.clps.brown.edu/resource/hmdb-a-large-human-motion-database/",
            "official_archive_url": "https://drive.google.com/uc?export=download&id=17anw5Oxp7lmp9cMwXPOyOpL5olDLmPpj",
            "mirror_archive_url": "https://huggingface.co/datasets/jili5044/hmdb51/resolve/main/hmdb51.zip",
            "archive_filename": "hmdb51.zip",
            "archive_kind": "zip-mirror-of-official-unstabilized-release",
            "archive_root": "hmdb51/",
            "archive_sha256": "fd9a7ee3d1486ebe522bcbb15af645973d61f2620f6cfaf0ed6a9102ab3ac606",
            "archive_byte_size": 2117581749,
            "official_splits_url": "https://drive.google.com/uc?export=download&id=1NQxJWJSYWefyNS-LFYCenFih4gRDUPCX",
            "license_url": "https://creativecommons.org/licenses/by/4.0/",
            "structure_reference": "https://github.com/pytorch/vision/blob/main/torchvision/datasets/hmdb51.py",
        },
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
    if value.startswith("/") or "//" in value or "\\" in value:
        return False
    parts = value.split("/")
    return bool(parts) and all(part and part not in {".", ".."} for part in parts)


def relative_path_safe(value: str, source_id: str) -> bool:
    if not value.startswith(f"videos/{source_id}/") or value.startswith("/") or "\\" in value:
        return False
    parts = value.split("/")
    return all(part and part not in {".", ".."} for part in parts)


def expected_archive_member(archive_root: str, action_class: str, file_name: str) -> str:
    return f"{archive_root}{action_class}/{file_name}"


def curl_archive_head(archive_url: str) -> tuple[str, str | None, int] | str:
    try:
        result = subprocess.run(
            [
                "curl",
                "--head",
                "--location",
                "--fail",
                "--silent",
                "--show-error",
                "--max-time",
                "120",
                "--write-out",
                "\nMINNEX_FINAL_URL:%{url_effective}\n",
                archive_url,
            ],
            check=False,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
        )
    except OSError as exc:
        return f"unable to run curl for verified TLS fallback: {exc}"
    if result.returncode != 0:
        return result.stderr.strip() or f"curl exited with {result.returncode}"
    if "\nMINNEX_FINAL_URL:" not in result.stdout:
        return "curl HEAD output did not include final URL marker"
    headers_text, final_url_text = result.stdout.rsplit("\nMINNEX_FINAL_URL:", 1)
    final_url = final_url_text.strip().splitlines()[0]
    header_blocks = [block for block in headers_text.replace("\r\n", "\n").split("\n\n") if block.strip()]
    if not header_blocks:
        return "curl HEAD output did not include response headers"
    header_lines = header_blocks[-1].splitlines()
    status_parts = header_lines[0].split()
    if len(status_parts) < 2 or not status_parts[1].isdigit():
        return f"curl HEAD output had unexpected status line: {header_lines[0]}"
    status = int(status_parts[1])
    content_length = None
    for line in header_lines[1:]:
        key, separator, value = line.partition(":")
        if separator and key.strip().lower() == "content-length":
            content_length = value.strip()
    return final_url, content_length, status


def urllib_archive_head(archive_url: str) -> tuple[str, str | None, int] | str:
    request = urllib.request.Request(
        archive_url,
        method="HEAD",
        headers={"User-Agent": "minnex-photos-testdata-selector/1.0 (https://github.com/ZarK/minnex.photos)"},
    )
    try:
        with urllib.request.urlopen(request, timeout=120) as response:
            return response.geturl(), response.headers.get("Content-Length"), response.status
    except urllib.error.URLError as exc:
        if isinstance(exc.reason, ssl.SSLError):
            return curl_archive_head(archive_url)
        return str(exc)
    except (OSError, ValueError) as exc:
        return str(exc)


def validate_archive_final_url(source_id: str, archive_url: str, final_url: str) -> str | None:
    expected = urllib.parse.urlparse(archive_url)
    final = urllib.parse.urlparse(final_url)
    if final.scheme != "https":
        return f"redirected to unexpected archive origin {final_url}"
    if final.netloc == expected.netloc and final.path == expected.path and not final.params and not final.query and not final.fragment:
        return None
    if source_id == "hmdb51" and final.netloc == "cas-bridge.xethub.hf.co" and final.path.startswith("/xet-bridge-") and final.query:
        return None
    return f"redirected to unexpected archive origin {final_url}"


def computed_stats(items: list[dict[str, Any]]) -> dict[str, int]:
    return {
        "item_count": len(items),
        "video_count": sum(1 for item in items if item["media_kind"] == "video"),
        "action_class_count": len({item[item["source"]["dataset"]]["action_class"] for item in items}),
        "action_group_count": len({item["groups"]["action_group"] for item in items}),
        "research_video_items": sum(1 for item in items if item[item["source"]["dataset"]]["usage_gate"] == "accept-research-video-terms"),
        "total_byte_size": sum(item["download"]["byte_size"] for item in items),
    }


def validate_group(group: Any, index: int, source_id: str, seen_group_ids: set[str], errors: list[str]) -> dict[str, Any]:
    label = f"groups[{index}]"
    group_map = require_mapping(group, label, errors)
    group_id = require_string(group_map.get("id"), f"{label}.id", errors)
    if group_id:
        if group_id in seen_group_ids:
            errors.append(f"{label}.id duplicates {group_id}")
        else:
            seen_group_ids.add(group_id)
        if not group_id.startswith(f"{source_id}_"):
            errors.append(f"{label}.id must start with {source_id}_")
    expected_type = "ucf101_action_group" if source_id == "ucf101" else "hmdb51_action_class"
    if group_map.get("type") != expected_type:
        errors.append(f"{label}.type must be {expected_type}")
    require_string(group_map.get("action_class"), f"{label}.action_class", errors)
    members = group_map.get("members")
    if not isinstance(members, list) or not members or not all(isinstance(member, str) and member for member in members):
        errors.append(f"{label}.members must list at least one item id")
    elif len(members) != len(set(members)):
        errors.append(f"{label}.members must not contain duplicate item ids")
    group_index = group_map.get("group_index")
    if source_id == "ucf101" and (not is_json_integer(group_index) or group_index <= 0):
        errors.append(f"{label}.group_index must be a positive integer")
    require_string(group_map.get("source_ground_truth"), f"{label}.source_ground_truth", errors)
    return group_map


def validate_item(item: Any, index: int, config: dict[str, Any], seen_ids: set[str], seen_members: set[tuple[str, str]], errors: list[str]) -> dict[str, Any]:
    source_id = config["source_id"]
    label = f"items[{index}]"
    item_map = require_mapping(item, label, errors)
    item_id = require_string(item_map.get("id"), f"{label}.id", errors)
    if item_id:
        if item_id in seen_ids:
            errors.append(f"{label}.id duplicates {item_id}")
        else:
            seen_ids.add(item_id)
    if item_map.get("media_kind") != "video":
        errors.append(f"{label}.media_kind must be video")
    file_name = require_string(item_map.get("file_name"), f"{label}.file_name", errors)
    if file_name and not file_name.endswith(".avi"):
        errors.append(f"{label}.file_name must be an AVI file")
    relative_path = require_string(item_map.get("relative_path"), f"{label}.relative_path", errors)

    download = require_mapping(item_map.get("download"), f"{label}.download", errors)
    archive_url = require_string(download.get("archive_url"), f"{label}.download.archive_url", errors)
    archive_member = require_string(download.get("archive_member"), f"{label}.download.archive_member", errors)
    if archive_url and archive_url != config["archive_url"]:
        errors.append(f"{label}.download.archive_url must match the pinned {config['selection_id']} archive URL")
    if archive_member:
        if not archive_member_safe(archive_member):
            errors.append(f"{label}.download.archive_member must be a safe relative archive path")
        elif file_name and not archive_member.endswith(f"/{file_name}"):
            errors.append(f"{label}.download.archive_member must end with file_name")
        member_key = (archive_url, archive_member)
        if member_key in seen_members:
            errors.append(f"{label}.download duplicates archive member {archive_url}#{archive_member}")
        else:
            seen_members.add(member_key)
    if download.get("archive_sha256") != config["archive_sha256"]:
        errors.append(f"{label}.download.archive_sha256 must match the pinned archive SHA-256")
    if download.get("archive_byte_size") != config["archive_byte_size"]:
        errors.append(f"{label}.download.archive_byte_size must match the pinned archive byte size")
    sha256 = require_string(download.get("sha256"), f"{label}.download.sha256", errors)
    if sha256 and not SHA256_RE.fullmatch(sha256):
        errors.append(f"{label}.download.sha256 must be lowercase SHA-256 hex")
    byte_size = download.get("byte_size")
    if not is_json_integer(byte_size) or byte_size <= 0:
        errors.append(f"{label}.download.byte_size must be a positive integer")

    source = require_mapping(item_map.get("source"), f"{label}.source", errors)
    if source.get("dataset") != source_id:
        errors.append(f"{label}.source.dataset must be {source_id}")
    if archive_url and archive_member and source.get("source_url") != f"{archive_url}#{archive_member}":
        errors.append(f"{label}.source.source_url must match archive URL and member")
    if source.get("license") != config["license"]:
        errors.append(f"{label}.source.license must be {config['license']}")
    if source.get("citation_key") != config["citation_key"]:
        errors.append(f"{label}.source.citation_key must be {config['citation_key']}")
    if source.get("redistribution") != "download_by_script":
        errors.append(f"{label}.source.redistribution must be download_by_script")
    for source_field in ("landing_url", "license_name", "attribution"):
        require_string(source.get(source_field), f"{label}.source.{source_field}", errors)

    metadata_key = config["metadata_key"]
    metadata = require_mapping(item_map.get(metadata_key), f"{label}.{metadata_key}", errors)
    action_class = require_string(metadata.get("action_class"), f"{label}.{metadata_key}.action_class", errors)
    action_group = require_string(metadata.get("action_group"), f"{label}.{metadata_key}.action_group", errors)
    if file_name and action_class and archive_member and archive_member_safe(archive_member) and archive_member != expected_archive_member(config["generated_from"]["archive_root"], action_class, file_name):
        errors.append(f"{label}.download.archive_member must match selected action class and file_name")
    if metadata.get("usage_gate") != "accept-research-video-terms":
        errors.append(f"{label}.{metadata_key}.usage_gate must be accept-research-video-terms")
    archive_kind = require_string(metadata.get("archive_kind"), f"{label}.{metadata_key}.archive_kind", errors)
    if archive_kind and archive_kind != config["generated_from"]["archive_kind"]:
        errors.append(f"{label}.{metadata_key}.archive_kind must match pinned archive kind {config['generated_from']['archive_kind']}")
    groups = require_mapping(item_map.get("groups"), f"{label}.groups", errors)
    if action_group and groups.get("action_group") != action_group:
        errors.append(f"{label}.groups.action_group must match {metadata_key}.action_group")
    if relative_path and source_id and not relative_path_safe(relative_path, source_id):
        errors.append(f"{label}.relative_path must be a safe videos/{source_id}/ path")
    elif relative_path and action_class and file_name and relative_path != f"videos/{source_id}/{action_class}/{file_name}":
        errors.append(f"{label}.relative_path must match selected action class and file_name")

    if source_id == "ucf101" and file_name:
        match = UCF101_FILENAME_RE.fullmatch(file_name)
        if match is None:
            errors.append(f"{label}.file_name must follow UCF101 v_Class_gXX_cYY.avi naming")
        else:
            if action_class and match.group("class") != action_class:
                errors.append(f"{label}.file_name class must match ucf101.action_class")
            group_index = metadata.get("group_index")
            clip_index = metadata.get("clip_index")
            if not is_json_integer(group_index) or group_index <= 0:
                errors.append(f"{label}.ucf101.group_index must be a positive integer")
            elif group_index != int(match.group("group")):
                errors.append(f"{label}.ucf101.group_index must match file_name")
            if not is_json_integer(clip_index) or clip_index <= 0:
                errors.append(f"{label}.ucf101.clip_index must be a positive integer")
            elif clip_index != int(match.group("clip")):
                errors.append(f"{label}.ucf101.clip_index must match file_name")

    reasons = item_map.get("selection_reasons")
    required_reasons = {"video_file", "avi_format", "action_class_label", "research_video_terms_required", "hash_pinned"}
    reasons_valid = isinstance(reasons, list) and all(isinstance(reason, str) and reason.strip() for reason in reasons)
    reason_set = {reason for reason in reasons} if reasons_valid and isinstance(reasons, list) else set()
    if not reasons_valid or not required_reasons.issubset(reason_set):
        errors.append(f"{label}.selection_reasons must include {', '.join(sorted(required_reasons))}")
    elif not reason_set.issubset(ALLOWED_SELECTION_REASONS):
        errors.append(f"{label}.selection_reasons contains unsupported research video reason")
    return item_map


def validate_selection(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    source_id = payload.get("source_id")
    if source_id not in SOURCE_CONFIGS:
        errors.append("source_id must be one of ucf101, hmdb51")
        return errors
    config = {**SOURCE_CONFIGS[source_id], "source_id": source_id}
    if not is_json_integer(payload.get("schema_version")) or payload.get("schema_version") != 1:
        errors.append("schema_version must be 1")
    if payload.get("selection_id") != config["selection_id"]:
        errors.append(f"selection_id must be {config['selection_id']}")
    if payload.get("profile") != "video":
        errors.append("profile must be video")
    require_string(payload.get("description"), "description", errors)
    generated_from_error_count = len(errors)
    generated_from = require_mapping(payload.get("generated_from"), "generated_from", errors)
    if len(errors) == generated_from_error_count and generated_from != config["generated_from"]:
        errors.append(f"generated_from must match pinned {source_id} video archive metadata")

    requirements = require_mapping(payload.get("selection_requirements"), "selection_requirements", errors)
    for required_flag in ("require_hash_pins", "require_archive_member_pins", "require_research_video_terms"):
        if requirements.get(required_flag) is not True:
            errors.append(f"selection_requirements.{required_flag} must be true")
    allowed_extensions = requirements.get("allowed_extensions")
    if allowed_extensions != ["avi"]:
        errors.append("selection_requirements.allowed_extensions must be ['avi']")
    selection_stats = require_mapping(payload.get("selection_stats"), "selection_stats", errors)
    for stat_name in ("item_count", "video_count", "action_class_count", "action_group_count", "research_video_items", "total_byte_size"):
        stat_value = selection_stats.get(stat_name)
        if not is_json_integer(stat_value) or stat_value < 0:
            errors.append(f"selection_stats.{stat_name} must be a non-negative integer")

    groups_value = payload.get("groups")
    if not isinstance(groups_value, list):
        errors.append("groups must be a list")
        groups_value = []
    seen_group_ids: set[str] = set()
    groups = [validate_group(group, index, source_id, seen_group_ids, errors) for index, group in enumerate(groups_value)]

    items_value = payload.get("items")
    if not isinstance(items_value, list):
        errors.append("items must be a list")
        items_value = []
    seen_ids: set[str] = set()
    seen_members: set[tuple[str, str]] = set()
    items = [validate_item(item, index, config, seen_ids, seen_members, errors) for index, item in enumerate(items_value)]
    if errors:
        return errors

    item_ids = {item["id"] for item in items}
    group_ids = {group["id"] for group in groups}
    items_by_group: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for item_index, item in enumerate(items):
        group_id = item["groups"]["action_group"]
        items_by_group[group_id].append(item)
        if group_id not in group_ids:
            errors.append(f"items[{item_index}] (id {item['id']}).groups references unknown action group {group_id}")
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
        for item in items_by_group.get(group["id"], []):
            item_metadata = item[source_id]
            if group["action_class"] != item_metadata["action_class"]:
                errors.append(f"groups[{group['id']}].action_class must match member {item['id']}")
            if source_id == "ucf101" and group["group_index"] != item_metadata["group_index"]:
                errors.append(f"groups[{group['id']}].group_index must match member {item['id']}")
    if errors:
        return errors

    stats = computed_stats(items)
    if selection_stats != stats:
        errors.append(f"selection_stats must match computed stats {stats}")
    thresholds = {
        "item_count": requirements.get("min_items"),
        "action_class_count": requirements.get("min_action_classes"),
    }
    if source_id == "ucf101":
        thresholds["action_group_count"] = requirements.get("min_action_groups")
    for stat_name, threshold in thresholds.items():
        if not is_json_integer(threshold) or threshold <= 0:
            errors.append(f"selection_requirements threshold for {stat_name} must be a positive integer")
            continue
        if stats[stat_name] < threshold:
            errors.append(f"{stat_name}={stats[stat_name]} is below required {threshold}")
    if stats["research_video_items"] != stats["item_count"]:
        errors.append("all selected research video items must require accept-research-video-terms")
    return errors


def verify_archive_head(source_id: str, config: dict[str, Any]) -> list[str]:
    archive_url = config["archive_url"]
    head_result = urllib_archive_head(archive_url)
    if isinstance(head_result, str):
        return [f"failed to verify {source_id} archive HEAD {archive_url}: {head_result}"]
    final_url, byte_size, status = head_result
    origin_error = validate_archive_final_url(source_id, archive_url, final_url)
    if origin_error:
        return [f"{source_id} archive {archive_url}: {origin_error}"]
    if status >= 400:
        return [f"{source_id} archive HEAD returned HTTP {status}"]
    if byte_size is None:
        return [f"{source_id} archive {archive_url}: missing Content-Length header"]
    try:
        actual_byte_size = int(byte_size)
    except ValueError:
        return [f"{source_id} archive {archive_url}: invalid Content-Length header {byte_size!r}"]
    if actual_byte_size != config["archive_byte_size"]:
        return [f"{source_id} archive byte_size mismatch: expected {config['archive_byte_size']}, actual {byte_size}"]
    return []


def verify_downloads(payloads: list[dict[str, Any]], accept_terms: bool) -> list[str]:
    if not accept_terms:
        return ["--verify-downloads requires --accept-research-video-terms"]
    if env_flag_enabled("MINNEX_DISABLE_NETWORK"):
        return ["MINNEX_DISABLE_NETWORK is enabled; refusing network download verification"]
    errors: list[str] = []
    seen_sources: set[str] = set()
    for payload in payloads:
        source_id = payload["source_id"]
        if source_id in seen_sources:
            continue
        seen_sources.add(source_id)
        errors.extend(verify_archive_head(source_id, SOURCE_CONFIGS[source_id]))
    return errors


def file_list(payloads: list[dict[str, Any]]) -> list[str]:
    lines: list[str] = []
    for payload in payloads:
        lines.extend(f"{item['download']['archive_url']}#{item['download']['archive_member']}" for item in payload["items"])
    return lines


def main() -> int:
    parser = argparse.ArgumentParser(description="Validate pinned UCF101/HMDB51 research video source selections.")
    parser.add_argument("--selection", type=Path, action="append", help="Selection JSON to validate. Defaults to both UCF101 and HMDB51 selections.")
    parser.add_argument("--print-file-list", action="store_true", help="Print selected archive member URLs.")
    parser.add_argument("--write-file-list", type=Path, help="Write selected archive member URLs to a file.")
    parser.add_argument("--verify-downloads", action="store_true", help="Verify gated upstream archive URLs and byte sizes.")
    parser.add_argument("--accept-research-video-terms", action="store_true", help="Acknowledge research video dataset terms before live verification.")
    args = parser.parse_args()

    selection_paths = tuple(args.selection) if args.selection else DEFAULT_SELECTIONS
    payloads: list[dict[str, Any]] = []
    errors: list[str] = []
    for path in selection_paths:
        try:
            payload = load_selection(path)
        except SelectionValidationError as exc:
            errors.append(str(exc))
            continue
        errors.extend(validate_selection(payload))
        payloads.append(payload)
    if args.verify_downloads and not errors:
        errors.extend(verify_downloads(payloads, args.accept_research_video_terms))
    if errors:
        print("Research video selection validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1
    lines = file_list(payloads)
    if args.write_file_list:
        args.write_file_list.write_text("\n".join(lines) + "\n", encoding="utf-8")
    if args.print_file_list:
        for line in lines:
            print(line)
    total_items = sum(payload["selection_stats"]["item_count"] for payload in payloads)
    source_ids = ", ".join(payload["source_id"] for payload in payloads)
    print(
        f"Research video selection validation passed: {total_items} items across {source_ids}.",
        file=sys.stderr if args.print_file_list else sys.stdout,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
