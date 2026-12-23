#!/usr/bin/env python3
"""Validate and expose the pinned Wikimedia Commons source selection."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any, TypeGuard


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SELECTION = ROOT / "testdata" / "selections" / "wikimedia_commons_standard.json"
TRUE_ENV_VALUES = {"1", "true", "yes", "on"}
SHA1_RE = re.compile(r"^[0-9a-f]{40}$")
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
UPLOAD_PATH_RE = re.compile(r"^/wikipedia/commons/[0-9a-f]/[0-9a-f]{2}/[^/]+$")
TIMESTAMP_RE = re.compile(r"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$")
DOWNLOAD_CHUNK_SIZE = 1024 * 1024
DOWNLOAD_RETRY_STATUS_CODES = {429, 503}
DOWNLOAD_RETRY_DELAYS = [3.0, 9.0, 18.0]
EXPECTED_SOURCE_ID = "wikimedia_commons"
EXPECTED_SELECTION_ID = "wikimedia_commons_standard_v1"
EXPECTED_CITATION_KEY = "wikimedia_commons"
EXPECTED_GENERATED_FROM = {
    "api_endpoint": "https://commons.wikimedia.org/w/api.php",
    "api_action": "query",
    "api_prop": "imageinfo",
    "api_iiprop": "url|size|mime|sha1|metadata|commonmetadata|extmetadata|timestamp|user",
    "api_formatversion": "2",
    "titles": [
        "File:Loading_16px.gif",
        "File:Triple-Spiral-Labyrinth-animated.gif",
        "File:Smile_animation.gif",
        "File:Muybridge_race_horse_~_small_red.gif",
        "File:Wikipedia20_animated_cake_1MB.gif",
        "File:Moon_Close_Up_(Free_to_Use_Stock_Video_Footage).webm",
        "File:Movie_before_and_after_touchdown_on_Ryugu_taken_with_Hayabusa2's_small_monitor_camera_(CAM-H).webm",
        "File:Sintel_webm_extract.webm",
    ],
}
EXPECTED_FILE_PAGES = {
    "https://commons.wikimedia.org/wiki/File:Loading_16px.gif",
    "https://commons.wikimedia.org/wiki/File:Triple-Spiral-Labyrinth-animated.gif",
    "https://commons.wikimedia.org/wiki/File:Smile_animation.gif",
    "https://commons.wikimedia.org/wiki/File:Muybridge_race_horse_~_small_red.gif",
    "https://commons.wikimedia.org/wiki/File:Wikipedia20_animated_cake_1MB.gif",
    "https://commons.wikimedia.org/wiki/File:Moon_Close_Up_(Free_to_Use_Stock_Video_Footage).webm",
    "https://commons.wikimedia.org/wiki/File:Movie_before_and_after_touchdown_on_Ryugu_taken_with_Hayabusa2%27s_small_monitor_camera_(CAM-H).webm",
    "https://commons.wikimedia.org/wiki/File:Sintel_webm_extract.webm",
}
EXPECTED_ITEMS = {
    "commons_loading_16px_gif": {
        "media_kind": "animated_image",
        "file_name": "Loading_16px.gif",
        "relative_path": "photos/wikimedia_commons/animated/loading_16px.gif",
        "download_url": "https://upload.wikimedia.org/wikipedia/commons/6/6f/Loading_16px.gif",
        "sha1": "a3243ca6a628b77b3523a18aff6bafae85b45adc",
        "sha256": "43a526a07a078d736e5c9d67d8479dd54072b7e5c6ddd2cd466f86a086e49ef5",
        "pageid": 67429838,
        "file_page": "https://commons.wikimedia.org/wiki/File:Loading_16px.gif",
        "artist": "Kingsdoggy",
        "license_short_name": "CC BY-SA 4.0",
        "license_url": "https://creativecommons.org/licenses/by-sa/4.0",
        "attribution_required": True,
    },
    "commons_triple_spiral_labyrinth_gif": {
        "media_kind": "animated_image",
        "file_name": "Triple-Spiral-Labyrinth-animated.gif",
        "relative_path": "photos/wikimedia_commons/animated/triple_spiral_labyrinth.gif",
        "download_url": "https://upload.wikimedia.org/wikipedia/commons/5/50/Triple-Spiral-Labyrinth-animated.gif",
        "sha1": "14d34f87495edeff6bf9504c6dbef5cd2856c7da",
        "sha256": "1e8b709b586a0457a2ce4431d332e1db7b4583e542245ee8140f65e30b3a6596",
        "pageid": 3635582,
        "file_page": "https://commons.wikimedia.org/wiki/File:Triple-Spiral-Labyrinth-animated.gif",
        "artist": "AnonMoos",
        "license_short_name": "Public domain",
        "license_url": "",
        "attribution_required": False,
    },
    "commons_smile_animation_gif": {
        "media_kind": "animated_image",
        "file_name": "Smile_animation.gif",
        "relative_path": "photos/wikimedia_commons/animated/smile_animation.gif",
        "download_url": "https://upload.wikimedia.org/wikipedia/commons/7/79/Smile_animation.gif",
        "sha1": "351bf0c2255ef7ae424435a8cb65c7432c41f5ad",
        "sha256": "40614d19306d8a817dad06f0e55b71d6ff899f7b225f9074f8b5ba01027f32a1",
        "pageid": 12882275,
        "file_page": "https://commons.wikimedia.org/wiki/File:Smile_animation.gif",
        "artist": "Trần Nguyễn Minh Huy",
        "license_short_name": "CC BY-SA 3.0",
        "license_url": "https://creativecommons.org/licenses/by-sa/3.0",
        "attribution_required": True,
    },
    "commons_muybridge_race_horse_gif": {
        "media_kind": "animated_image",
        "file_name": "Muybridge_race_horse_~_small_red.gif",
        "relative_path": "photos/wikimedia_commons/animated/muybridge_race_horse_small_red.gif",
        "download_url": "https://upload.wikimedia.org/wikipedia/commons/5/58/Muybridge_race_horse_~_small_red.gif",
        "sha1": "4563fbddf1310af3fe493dc8efb6a98faf1e57ae",
        "sha256": "1589f992b14fae5289169b22fea41590fbde4a4fc9203d13f1f2dfe264b98db1",
        "pageid": 9546869,
        "file_page": "https://commons.wikimedia.org/wiki/File:Muybridge_race_horse_~_small_red.gif",
        "artist": "Beesboertjie",
        "license_short_name": "Public domain",
        "license_url": "",
        "attribution_required": False,
    },
    "commons_wikipedia20_cake_gif": {
        "media_kind": "animated_image",
        "file_name": "Wikipedia20_animated_cake_1MB.gif",
        "relative_path": "photos/wikimedia_commons/animated/wikipedia20_animated_cake_1mb.gif",
        "download_url": "https://upload.wikimedia.org/wikipedia/commons/0/07/Wikipedia20_animated_cake_1MB.gif",
        "sha1": "e24443791a2a4007639b7410d79d4a2de1e374e1",
        "sha256": "0ea896f7ddb316616cbd1109cd38060e3c1dbab517577f1f0b68e735bfa0dc37",
        "pageid": 98536481,
        "file_page": "https://commons.wikimedia.org/wiki/File:Wikipedia20_animated_cake_1MB.gif",
        "artist": "Illustrated by Jasmina El Bouamraoui and Karabo Poppy Moletsane; animators Kunal Sen and Tisha Pillai",
        "license_short_name": "CC0",
        "license_url": "https://creativecommons.org/publicdomain/zero/1.0/",
        "attribution_required": False,
    },
    "commons_moon_close_up_webm": {
        "media_kind": "video",
        "file_name": "Moon_Close_Up_(Free_to_Use_Stock_Video_Footage).webm",
        "relative_path": "photos/wikimedia_commons/video/moon_close_up.webm",
        "download_url": "https://upload.wikimedia.org/wikipedia/commons/f/fe/Moon_Close_Up_%28Free_to_Use_Stock_Video_Footage%29.webm",
        "sha1": "8f4a55dfdfbaf8c10bfaa8373efccecde38e5a64",
        "sha256": "268a68d0d4aedcd562fc1b6cc55e5f89c34955bffaf61b47932dec52da1721c9",
        "pageid": 110088586,
        "file_page": "https://commons.wikimedia.org/wiki/File:Moon_Close_Up_(Free_to_Use_Stock_Video_Footage).webm",
        "artist": "Jeffrey Beach",
        "license_short_name": "CC BY 3.0",
        "license_url": "https://creativecommons.org/licenses/by/3.0",
        "attribution_required": True,
    },
    "commons_ryugu_touchdown_webm": {
        "media_kind": "video",
        "file_name": "Movie_before_and_after_touchdown_on_Ryugu_taken_with_Hayabusa2's_small_monitor_camera_(CAM-H).webm",
        "relative_path": "photos/wikimedia_commons/video/ryugu_touchdown_cam_h.webm",
        "download_url": "https://upload.wikimedia.org/wikipedia/commons/3/3b/Movie_before_and_after_touchdown_on_Ryugu_taken_with_Hayabusa2%27s_small_monitor_camera_%28CAM-H%29.webm",
        "sha1": "b01a22144a8c5a1463e137d592a31b9d249939e8",
        "sha256": "849a7688d5bbf8038431e52ab8c3f270717a17bc2d8f4f411e4b76a65d59d146",
        "pageid": 99388322,
        "file_page": "https://commons.wikimedia.org/wiki/File:Movie_before_and_after_touchdown_on_Ryugu_taken_with_Hayabusa2%27s_small_monitor_camera_(CAM-H).webm",
        "artist": "JAXA",
        "license_short_name": "CC BY 4.0",
        "license_url": "https://creativecommons.org/licenses/by/4.0",
        "attribution_required": True,
    },
    "commons_sintel_extract_webm": {
        "media_kind": "video",
        "file_name": "Sintel_webm_extract.webm",
        "relative_path": "photos/wikimedia_commons/video/sintel_webm_extract.webm",
        "download_url": "https://upload.wikimedia.org/wikipedia/commons/2/25/Sintel_webm_extract.webm",
        "sha1": "70921af59b26df67512e82e747bb2599fbc089f3",
        "sha256": "da6d5de07cbc08c42fdbcc2b8b0c07b34c494c7d4ddcc3497d40cd1be8f4a0da",
        "pageid": 22609129,
        "file_page": "https://commons.wikimedia.org/wiki/File:Sintel_webm_extract.webm",
        "artist": "Durian Open Movie project",
        "license_short_name": "CC BY 3.0",
        "license_url": "https://creativecommons.org/licenses/by/3.0",
        "attribution_required": True,
    },
}
EXPECTED_ITEMS.update(
    {
        "commons_barrier_guard_railing_webp": {
            "media_kind": "image",
            "file_name": "Barrier_guard_railing.webp",
            "relative_path": "photos/wikimedia_commons/webp/barrier_guard_railing.webp",
            "download_url": "https://upload.wikimedia.org/wikipedia/commons/8/8c/Barrier_guard_railing.webp",
            "sha1": "8374d4ea9fda88c0ba20f2a64fb0f63205c88250",
            "sha256": "b0cc27dc443bb33cefaf60519e269eb5a0b8a073cc8352dd34c1d5c67ad80c8b",
            "byte_size": 1094430,
            "pageid": 110653820,
            "file_page": "https://commons.wikimedia.org/wiki/File:Barrier_guard_railing.webp",
            "artist": "Chroniz",
            "license_short_name": "CC BY 4.0",
            "license_url": "https://creativecommons.org/licenses/by/4.0",
            "attribution_required": True,
        },
        "commons_salemilese_webp": {
            "media_kind": "animated_image",
            "file_name": "Salemilese.webp",
            "relative_path": "photos/wikimedia_commons/webp/salemilese.webp",
            "download_url": "https://upload.wikimedia.org/wikipedia/commons/c/cb/Salemilese.webp",
            "sha1": "d962e47976c73e4705c7889360036645a20ce003",
            "sha256": "013cd4f13e4942c78c2e619a776466087a2bef7a8d890190e04a0ddc48e357f2",
            "byte_size": 126760,
            "pageid": 106963168,
            "file_page": "https://commons.wikimedia.org/wiki/File:Salemilese.webp",
            "artist": "Jairah F.",
            "license_short_name": "CC BY-SA 4.0",
            "license_url": "https://creativecommons.org/licenses/by-sa/4.0",
            "attribution_required": True,
        },
        "commons_animated_png_example_bouncing_beach_ball_png": {
            "media_kind": "animated_image",
            "file_name": "Animated_PNG_example_bouncing_beach_ball.png",
            "relative_path": "photos/wikimedia_commons/animated/animated_png_example_bouncing_beach_ball.png",
            "download_url": "https://upload.wikimedia.org/wikipedia/commons/1/14/Animated_PNG_example_bouncing_beach_ball.png",
            "sha1": "d33b70ad3274e1a4cf68cf7fd5b976e77a7d03bd",
            "sha256": "3b28e2462f1b31d0d15d795e6e58baf397899c3f864be7034bf47939b5bbbc3b",
            "byte_size": 61968,
            "pageid": 3558213,
            "file_page": "https://commons.wikimedia.org/wiki/File:Animated_PNG_example_bouncing_beach_ball.png",
            "artist": "Holger Will",
            "license_short_name": "Public domain",
            "license_url": "",
            "attribution_required": False,
        },
        "commons_xacti_ac8ex_sample_ogv": {
            "media_kind": "video",
            "file_name": "Xacti-AC8EX-Sample_video-001.ogv",
            "relative_path": "photos/wikimedia_commons/video/xacti_ac8ex_sample_video_001.ogv",
            "download_url": "https://upload.wikimedia.org/wikipedia/commons/a/a4/Xacti-AC8EX-Sample_video-001.ogv",
            "sha1": "b15e2363202f8b5da2bbf3c72b742454d143fcbc",
            "sha256": "48207c7c84724042e9b67512d1a9790e420905477847b1541c7603b1d90906c8",
            "byte_size": 4704555,
            "pageid": 5748078,
            "file_page": "https://commons.wikimedia.org/wiki/File:Xacti-AC8EX-Sample_video-001.ogv",
            "artist": "NJR ZA",
            "license_short_name": "CC BY-SA 3.0",
            "license_url": "https://creativecommons.org/licenses/by-sa/3.0",
            "attribution_required": True,
        },
    }
)
EXPECTED_SELECTIONS = {
    "wikimedia_commons_standard_v1": {
        "profile": "standard",
        "generated_from": EXPECTED_GENERATED_FROM,
        "file_pages": EXPECTED_FILE_PAGES,
        "item_ids": {
            "commons_loading_16px_gif",
            "commons_triple_spiral_labyrinth_gif",
            "commons_smile_animation_gif",
            "commons_muybridge_race_horse_gif",
            "commons_wikipedia20_cake_gif",
            "commons_moon_close_up_webm",
            "commons_ryugu_touchdown_webm",
            "commons_sintel_extract_webm",
        },
        "allowed_mime_types": ["image/gif", "video/webm", "video/ogg"],
    },
    "wikimedia_commons_extended_formats_v1": {
        "profile": "extended-formats",
        "generated_from": {
            "api_endpoint": "https://commons.wikimedia.org/w/api.php",
            "api_action": "query",
            "api_prop": "imageinfo",
            "api_iiprop": "url|size|mime|sha1|metadata|commonmetadata|extmetadata|timestamp|user",
            "api_formatversion": "2",
            "titles": [
                "File:Barrier guard railing.webp",
                "File:Salemilese.webp",
                "File:Animated PNG example bouncing beach ball.png",
                "File:Xacti-AC8EX-Sample video-001.ogv",
            ],
        },
        "file_pages": {
            "https://commons.wikimedia.org/wiki/File:Barrier_guard_railing.webp",
            "https://commons.wikimedia.org/wiki/File:Salemilese.webp",
            "https://commons.wikimedia.org/wiki/File:Animated_PNG_example_bouncing_beach_ball.png",
            "https://commons.wikimedia.org/wiki/File:Xacti-AC8EX-Sample_video-001.ogv",
        },
        "item_ids": {
            "commons_barrier_guard_railing_webp",
            "commons_salemilese_webp",
            "commons_animated_png_example_bouncing_beach_ball_png",
            "commons_xacti_ac8ex_sample_ogv",
        },
        "allowed_mime_types": ["image/webp", "image/png", "application/ogg"],
    },
}
FREE_LICENSE_RULES = {
    "CC BY-SA 4.0": {"license_url": "https://creativecommons.org/licenses/by-sa/4.0", "attribution_required": True},
    "CC BY-SA 3.0": {"license_url": "https://creativecommons.org/licenses/by-sa/3.0", "attribution_required": True},
    "CC BY 4.0": {"license_url": "https://creativecommons.org/licenses/by/4.0", "attribution_required": True},
    "CC BY 3.0": {"license_url": "https://creativecommons.org/licenses/by/3.0", "attribution_required": True},
    "CC0": {"license_url": "https://creativecommons.org/publicdomain/zero/1.0/", "attribution_required": False},
    "Public domain": {"license_url": "", "attribution_required": False},
}
ALLOWED_MIME_TYPES = ["image/gif", "image/png", "image/webp", "video/webm", "video/ogg", "application/ogg"]
ALLOWED_SELECTION_REASONS = {
    "animated_image",
    "image",
    "video_file",
    "gif_format",
    "png_format",
    "webp_format",
    "webm_format",
    "ogv_format",
    "ogg_format",
    "stable_commons_page",
    "per_file_attribution",
    "free_license",
    "public_domain",
    "hash_pinned",
}
MEDIA_KIND_MIME = {
    "animated_image": {"image/gif", "image/png", "image/webp"},
    "image": {"image/webp"},
    "video": {"video/webm", "video/ogg", "application/ogg"},
}
MIME_EXTENSIONS = {
    "image/gif": {"gif"},
    "image/png": {"png"},
    "image/webp": {"webp"},
    "video/webm": {"webm"},
    "video/ogg": {"ogv", "ogg"},
    "application/ogg": {"ogv", "ogg"},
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


def validate_upload_url(value: str, label: str, errors: list[str]) -> None:
    parsed = urllib.parse.urlparse(value)
    if (
        parsed.scheme != "https"
        or parsed.netloc != "upload.wikimedia.org"
        or not UPLOAD_PATH_RE.fullmatch(parsed.path)
        or parsed.params
        or parsed.query
        or parsed.fragment
    ):
        errors.append(f"{label} must be a direct Wikimedia upload HTTPS URL without params, query, or fragment")


def validate_file_page_url(value: str, label: str, errors: list[str]) -> None:
    parsed = urllib.parse.urlparse(value)
    if parsed.scheme != "https" or parsed.netloc != "commons.wikimedia.org" or parsed.params or parsed.query or parsed.fragment:
        errors.append(f"{label} must be a Wikimedia Commons file page HTTPS URL without params, query, or fragment")
        return
    if not urllib.parse.unquote(parsed.path).startswith("/wiki/File:"):
        errors.append(f"{label} must be a Wikimedia Commons File: page URL")


def validate_short_url(value: str, pageid: int, label: str, errors: list[str]) -> None:
    parsed = urllib.parse.urlparse(value)
    if (
        parsed.scheme != "https"
        or parsed.netloc != "commons.wikimedia.org"
        or parsed.path != "/w/index.php"
        or urllib.parse.parse_qs(parsed.query) != {"curid": [str(pageid)]}
        or parsed.params
        or parsed.fragment
    ):
        errors.append(f"{label} must be the Wikimedia Commons curid short URL for pageid {pageid}")


def upload_extension(value: str) -> str:
    path = urllib.parse.urlparse(value).path
    basename = urllib.parse.unquote(path.rsplit("/", 1)[-1])
    if "." not in basename:
        return ""
    return basename.rsplit(".", 1)[1].lower()


def is_safe_relative_path(value: str) -> bool:
    if not value.startswith("photos/wikimedia_commons/") or value.startswith("/") or "\\" in value:
        return False
    parts = value.split("/")
    return all(part and part not in {".", ".."} for part in parts)


def validate_expected_item(item_map: dict[str, Any], expected: dict[str, object], label: str, errors: list[str]) -> None:
    commons = require_mapping(item_map.get("commons"), f"{label}.commons", errors)
    download = require_mapping(item_map.get("download"), f"{label}.download", errors)
    checks = [
        ("media_kind", "media_kind", item_map.get("media_kind")),
        ("file_name", "file_name", item_map.get("file_name")),
        ("relative_path", "relative_path", item_map.get("relative_path")),
        ("download_url", "download.url", download.get("url")),
        ("sha1", "download.sha1", download.get("sha1")),
        ("sha256", "download.sha256", download.get("sha256")),
        ("byte_size", "download.byte_size", download.get("byte_size")),
        ("pageid", "commons.pageid", commons.get("pageid")),
        ("file_page", "commons.file_page", commons.get("file_page")),
        ("artist", "commons.artist", commons.get("artist")),
        ("license_short_name", "commons.license_short_name", commons.get("license_short_name")),
        ("license_url", "commons.license_url", commons.get("license_url")),
        ("attribution_required", "commons.attribution_required", commons.get("attribution_required")),
    ]
    for expected_field, field_label, actual in checks:
        if expected_field not in expected:
            continue
        if actual != expected[expected_field]:
            errors.append(f"{label}.{field_label} must match the pinned Wikimedia Commons item metadata")


def computed_stats(items: list[dict[str, Any]]) -> dict[str, int]:
    return {
        "item_count": len(items),
        "animated_image_count": sum(1 for item in items if item["media_kind"] == "animated_image"),
        "video_count": sum(1 for item in items if item["media_kind"] == "video"),
        "distinct_mime_types": len({item["commons"]["mime_type"] for item in items}),
        "distinct_license_terms": len({item["commons"]["license_short_name"] for item in items}),
        "attribution_required": sum(1 for item in items if item["commons"]["attribution_required"] is True),
        "public_domain_or_cc0": sum(
            1 for item in items if item["commons"]["license_short_name"] in {"Public domain", "CC0"}
        ),
        "total_byte_size": sum(item["download"]["byte_size"] for item in items),
    }


def validate_commons(
    commons: dict[str, Any],
    download: dict[str, Any],
    source: dict[str, Any],
    media_kind: str,
    file_name: str,
    label: str,
    errors: list[str],
) -> None:
    title = require_string(commons.get("title"), f"{label}.commons.title", errors)
    if title and not title.startswith("File:"):
        errors.append(f"{label}.commons.title must start with File:")
    pageid = commons.get("pageid")
    if not is_json_integer(pageid) or pageid <= 0:
        errors.append(f"{label}.commons.pageid must be a positive integer")
        pageid = 0
    file_page = require_string(commons.get("file_page"), f"{label}.commons.file_page", errors)
    if file_page:
        validate_file_page_url(file_page, f"{label}.commons.file_page", errors)
    short_url = require_string(commons.get("short_url"), f"{label}.commons.short_url", errors)
    if short_url and pageid:
        validate_short_url(short_url, pageid, f"{label}.commons.short_url", errors)
    original_url = require_string(commons.get("original_url"), f"{label}.commons.original_url", errors)
    if original_url and original_url != download.get("url"):
        errors.append(f"{label}.commons.original_url must match download.url")

    mime_type = require_string(commons.get("mime_type"), f"{label}.commons.mime_type", errors)
    if mime_type and mime_type not in ALLOWED_MIME_TYPES:
        errors.append(f"{label}.commons.mime_type must be one of {ALLOWED_MIME_TYPES}")
    if media_kind and mime_type and mime_type not in MEDIA_KIND_MIME.get(media_kind, set()):
        errors.append(f"{label}.commons.mime_type must match media_kind {media_kind}")
    file_extension = require_string(commons.get("file_extension"), f"{label}.commons.file_extension", errors).lower()
    if mime_type and file_extension and file_extension not in MIME_EXTENSIONS.get(mime_type, set()):
        errors.append(f"{label}.commons.file_extension must match commons.mime_type")
    if download.get("url") and file_extension and upload_extension(download["url"]) != file_extension:
        errors.append(f"{label}.commons.file_extension must match download.url extension")
    if file_name and file_extension and not file_name.lower().endswith(f".{file_extension}"):
        errors.append(f"{label}.file_name must end with commons.file_extension")

    for dimension in ("width", "height"):
        value = commons.get(dimension)
        if not is_json_integer(value) or value <= 0:
            errors.append(f"{label}.commons.{dimension} must be a positive integer")
    upload_timestamp = require_string(commons.get("upload_timestamp"), f"{label}.commons.upload_timestamp", errors)
    if upload_timestamp and not TIMESTAMP_RE.fullmatch(upload_timestamp):
        errors.append(f"{label}.commons.upload_timestamp must be an ISO-8601 UTC timestamp")
    for commons_field in ("uploader", "object_name", "artist", "usage_terms"):
        require_string(commons.get(commons_field), f"{label}.commons.{commons_field}", errors)
    license_url = commons.get("license_url")
    if not isinstance(license_url, str):
        errors.append(f"{label}.commons.license_url must be a string")
        license_url = ""
    license_short_name = require_string(commons.get("license_short_name"), f"{label}.commons.license_short_name", errors)
    license_rule = FREE_LICENSE_RULES.get(license_short_name)
    if license_rule is None:
        errors.append(f"{label}.commons.license_short_name must be an allowed free Commons license or public-domain declaration")
    elif license_url != license_rule["license_url"]:
        errors.append(f"{label}.commons.license_url must match the allowed license URL for {license_short_name}")
    if type(commons.get("attribution_required")) is not bool:
        errors.append(f"{label}.commons.attribution_required must be a boolean")
    elif license_rule is not None and commons.get("attribution_required") is not license_rule["attribution_required"]:
        errors.append(f"{label}.commons.attribution_required must match the selected Commons license")
    if file_page and source.get("landing_url") != file_page:
        errors.append(f"{label}.source.landing_url must match commons.file_page")
    expected_license = license_url if license_url else license_short_name
    if source.get("license") != expected_license:
        errors.append(f"{label}.source.license must match Commons license URL or public-domain declaration")
    if source.get("license_name") != license_short_name:
        errors.append(f"{label}.source.license_name must match commons.license_short_name")


def validate_item(item: Any, index: int, seen_ids: set[str], seen_urls: set[str], seen_pageids: set[int], errors: list[str]) -> dict[str, Any]:
    label = f"items[{index}]"
    item_map = require_mapping(item, label, errors)
    item_id = require_string(item_map.get("id"), f"{label}.id", errors)
    if item_id:
        if item_id in seen_ids:
            errors.append(f"{label}.id duplicates {item_id}")
        elif item_id not in EXPECTED_ITEMS:
            errors.append(f"{label}.id must be one of the pinned Wikimedia Commons item ids")
        else:
            seen_ids.add(item_id)
            validate_expected_item(item_map, EXPECTED_ITEMS[item_id], label, errors)
    media_kind = require_string(item_map.get("media_kind"), f"{label}.media_kind", errors)
    if media_kind and media_kind not in MEDIA_KIND_MIME:
        errors.append(f"{label}.media_kind must be animated_image, image, or video")
    file_name = require_string(item_map.get("file_name"), f"{label}.file_name", errors)
    relative_path = require_string(item_map.get("relative_path"), f"{label}.relative_path", errors)
    if relative_path and not relative_path.startswith("photos/wikimedia_commons/"):
        errors.append(f"{label}.relative_path must be under photos/wikimedia_commons/")
    elif relative_path and not is_safe_relative_path(relative_path):
        errors.append(f"{label}.relative_path must be a safe relative path under photos/wikimedia_commons/")

    download = require_mapping(item_map.get("download"), f"{label}.download", errors)
    url = require_string(download.get("url"), f"{label}.download.url", errors)
    if url:
        validate_upload_url(url, f"{label}.download.url", errors)
        if url in seen_urls:
            errors.append(f"{label}.download.url duplicates {url}")
        else:
            seen_urls.add(url)
    sha1 = require_string(download.get("sha1"), f"{label}.download.sha1", errors)
    if sha1 and not SHA1_RE.fullmatch(sha1):
        errors.append(f"{label}.download.sha1 must be lowercase SHA-1 hex from Commons imageinfo")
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
    if source.get("citation_key") != EXPECTED_CITATION_KEY:
        errors.append(f"{label}.source.citation_key must be {EXPECTED_CITATION_KEY}")
    if source.get("redistribution") != "download_by_script":
        errors.append(f"{label}.source.redistribution must be download_by_script")
    attribution = require_string(source.get("attribution"), f"{label}.source.attribution", errors)
    if attribution and "Wikimedia Commons" not in attribution:
        errors.append(f"{label}.source.attribution must include Wikimedia Commons")

    commons = require_mapping(item_map.get("commons"), f"{label}.commons", errors)
    pageid = commons.get("pageid")
    if is_json_integer(pageid):
        if pageid in seen_pageids:
            errors.append(f"{label}.commons.pageid duplicates {pageid}")
        else:
            seen_pageids.add(pageid)
    validate_commons(commons, download, source, media_kind, file_name, label, errors)
    artist = commons.get("artist")
    license_name = commons.get("license_short_name")
    if isinstance(artist, str) and attribution and artist not in attribution:
        errors.append(f"{label}.source.attribution must include commons.artist")
    if isinstance(license_name, str) and attribution and license_name not in attribution:
        errors.append(f"{label}.source.attribution must include commons.license_short_name")

    reasons = item_map.get("selection_reasons")
    required_reasons = {"stable_commons_page", "per_file_attribution", "hash_pinned"}
    if media_kind == "animated_image":
        required_reasons.add("animated_image")
    if media_kind == "video":
        required_reasons.add("video_file")
    file_extension = commons.get("file_extension")
    if file_extension:
        required_reasons.add(f"{file_extension}_format")
    if license_name in {"Public domain", "CC0"}:
        required_reasons.add("public_domain")
    elif license_name:
        required_reasons.add("free_license")
    reasons_valid = isinstance(reasons, list) and all(isinstance(reason, str) and reason.strip() for reason in reasons)
    reason_set = {reason for reason in reasons} if reasons_valid and isinstance(reasons, list) else set()
    if not reasons_valid or not required_reasons.issubset(reason_set):
        errors.append(f"{label}.selection_reasons must include {', '.join(sorted(required_reasons))}")
    elif not reason_set.issubset(ALLOWED_SELECTION_REASONS):
        errors.append(f"{label}.selection_reasons contains unsupported Wikimedia Commons reason")
    return item_map


def validate_selection(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    schema_version = payload.get("schema_version")
    if not is_json_integer(schema_version) or schema_version != 1:
        errors.append("schema_version must be 1")
    if payload.get("source_id") != EXPECTED_SOURCE_ID:
        errors.append(f"source_id must be {EXPECTED_SOURCE_ID}")
    selection_id = payload.get("selection_id")
    config = EXPECTED_SELECTIONS.get(selection_id) if isinstance(selection_id, str) else None
    if config is None:
        errors.append(f"selection_id must be one of {sorted(EXPECTED_SELECTIONS)}")
        config = EXPECTED_SELECTIONS[EXPECTED_SELECTION_ID]
    if payload.get("profile") != config["profile"]:
        errors.append(f"profile must be {config['profile']}")
    generated_from_error_count = len(errors)
    generated_from = require_mapping(payload.get("generated_from"), "generated_from", errors)
    if len(errors) == generated_from_error_count and generated_from != config["generated_from"]:
        errors.append("generated_from must match pinned Wikimedia Commons API query metadata")
    require_string(payload.get("description"), "description", errors)

    requirements = require_mapping(payload.get("selection_requirements"), "selection_requirements", errors)
    if requirements.get("allowed_mime_types") != config["allowed_mime_types"]:
        errors.append("selection_requirements.allowed_mime_types must match supported Wikimedia MIME types for this selection")
    for required_flag in (
        "require_hash_pins",
        "require_commons_pageids",
        "require_per_file_attribution",
        "require_free_license_or_public_domain",
    ):
        if requirements.get(required_flag) is not True:
            errors.append(f"selection_requirements.{required_flag} must be true")

    selection_stats = require_mapping(payload.get("selection_stats"), "selection_stats", errors)
    for stat_name in (
        "item_count",
        "animated_image_count",
        "video_count",
        "distinct_mime_types",
        "distinct_license_terms",
        "attribution_required",
        "public_domain_or_cc0",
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
    seen_urls: set[str] = set()
    seen_pageids: set[int] = set()
    items = [
        validate_item(item, index, seen_ids, seen_urls, seen_pageids, errors)
        for index, item in enumerate(items_value)
    ]
    if errors:
        return errors

    stats = computed_stats(items)
    if selection_stats != stats:
        errors.append(f"selection_stats must match computed stats {stats}")
    thresholds = {
        "item_count": requirements.get("min_items"),
        "animated_image_count": requirements.get("min_animated_images"),
        "video_count": requirements.get("min_videos"),
    }
    for stat_name, threshold in thresholds.items():
        if not is_json_integer(threshold) or threshold < 0:
            errors.append(f"selection_requirements threshold for {stat_name} must be a non-negative integer")
            continue
        if stats[stat_name] < threshold:
            errors.append(f"{stat_name}={stats[stat_name]} is below required {threshold}")
    if stats["item_count"] != len(config["generated_from"]["titles"]):
        errors.append("items must cover every generated_from Wikimedia Commons title")
    file_pages = {item["commons"]["file_page"] for item in items}
    if file_pages != config["file_pages"]:
        errors.append("items must match the pinned Wikimedia Commons file page set")
    if {item["id"] for item in items} != config["item_ids"]:
        errors.append("items must match the pinned Wikimedia Commons item id set")
    return errors


def verify_url(item_id: str, url: str, expected_sha1: str, expected_sha256: str, expected_byte_size: int) -> list[str]:
    errors: list[str] = []
    for attempt in range(len(DOWNLOAD_RETRY_DELAYS) + 1):
        try:
            request = urllib.request.Request(url, headers={"User-Agent": "minnex-photos-testdata-selector/1.0 (https://github.com/ZarK/minnex.photos)"})
            with urllib.request.urlopen(request, timeout=120) as response:
                final_url = response.geturl()
                if final_url != url:
                    return [f"items[{item_id}] {url}: redirected to unexpected final URL {final_url}"]
                sha1_hasher = hashlib.sha1()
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
                    sha1_hasher.update(chunk)
                    sha256_hasher.update(chunk)
            actual_sha1 = sha1_hasher.hexdigest()
            if actual_sha1 != expected_sha1:
                errors.append(f"items[{item_id}] {url}: SHA-1 mismatch: expected {expected_sha1}, actual {actual_sha1}")
            actual_sha256 = sha256_hasher.hexdigest()
            if actual_sha256 != expected_sha256:
                errors.append(f"items[{item_id}] {url}: SHA-256 mismatch: expected {expected_sha256}, actual {actual_sha256}")
            if byte_count != expected_byte_size:
                errors.append(f"items[{item_id}] {url}: byte_size mismatch: expected {expected_byte_size}, actual {byte_count}")
            return errors
        except urllib.error.HTTPError as exc:
            if exc.code in DOWNLOAD_RETRY_STATUS_CODES and attempt < len(DOWNLOAD_RETRY_DELAYS):
                retry_after = exc.headers.get("Retry-After")
                if retry_after and retry_after.isdecimal():
                    time.sleep(min(float(retry_after), 30.0))
                else:
                    time.sleep(DOWNLOAD_RETRY_DELAYS[attempt])
                continue
            return [f"failed to verify items[{item_id}] {url}: HTTP Error {exc.code}: {exc.reason}"]
        except (OSError, urllib.error.URLError) as exc:
            return [f"failed to verify items[{item_id}] {url}: {exc}"]
    return [f"failed to verify items[{item_id}] {url}: exhausted download retries"]


def verify_downloads(payload: dict[str, Any]) -> list[str]:
    if env_flag_enabled("MINNEX_DISABLE_NETWORK"):
        return ["MINNEX_DISABLE_NETWORK is enabled; refusing network download verification"]
    errors: list[str] = []
    for item in payload["items"]:
        download = item["download"]
        errors.extend(verify_url(item["id"], download["url"], download["sha1"], download["sha256"], download["byte_size"]))
        time.sleep(0.25)
    return errors


def file_list(payload: dict[str, Any]) -> list[str]:
    return [item["download"]["url"] for item in payload["items"]]


def main() -> int:
    parser = argparse.ArgumentParser(description="Validate the pinned Wikimedia Commons animated/video source selection.")
    parser.add_argument("--selection", type=Path, default=DEFAULT_SELECTION)
    parser.add_argument("--print-file-list", action="store_true", help="Print selected Wikimedia Commons original file URLs.")
    parser.add_argument("--write-file-list", type=Path, help="Write selected Wikimedia Commons original file URLs to a file.")
    parser.add_argument("--verify-downloads", action="store_true", help="Download selected originals and verify SHA-1, SHA-256, and byte size.")
    args = parser.parse_args()

    try:
        payload = load_selection(args.selection)
    except SelectionValidationError as exc:
        print(f"Wikimedia Commons selection validation failed: {exc}", file=sys.stderr)
        return 1
    errors = validate_selection(payload)
    if args.verify_downloads and not errors:
        errors.extend(verify_downloads(payload))
    if errors:
        print("Wikimedia Commons selection validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1
    lines = file_list(payload)
    if args.write_file_list:
        args.write_file_list.write_text("\n".join(lines) + "\n", encoding="utf-8")
    if args.print_file_list:
        for line in lines:
            print(line)
    stats = payload["selection_stats"]
    print(
        "Wikimedia Commons selection validation passed: "
        f"{stats['item_count']} items, "
        f"{stats['animated_image_count']} animated images, "
        f"{stats['video_count']} videos.",
        file=sys.stderr if args.print_file_list else sys.stdout,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
