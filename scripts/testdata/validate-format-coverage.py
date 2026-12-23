#!/usr/bin/env python3
"""Validate the media format coverage contract."""

from __future__ import annotations

import argparse
import json
import re
import sys
from collections import Counter
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))
import schema_validation

ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SCHEMA = ROOT / "testdata" / "manifests" / "format-coverage.schema.json"
DEFAULT_CONTRACT = ROOT / "testdata" / "manifests" / "format-coverage.json"
EXPECTED_DRAFT = "https://json-schema.org/draft/2020-12/schema"
EXPECTED_INSTANCE_REF = "format-coverage.schema.json"
EXPECTED_COVERAGE_ID = "format-coverage"
EXTENSION_RE = re.compile(r"^\.[a-z0-9][a-z0-9-]*$")
FORMAT_RE = re.compile(r"^[a-z0-9][a-z0-9-]*$")
JSON_OBJECT_CACHE: dict[Path, dict[str, Any]] = {}

EXPECTED_TARGET_MATRIX: tuple[tuple[str, str, str, tuple[str, ...]], ...] = (
    (
        "images_raster",
        "Images, raster",
        "image",
        (
            ".avif",
            ".avs",
            ".bmp",
            ".cin",
            ".cur",
            ".dcm",
            ".dcx",
            ".dds",
            ".dib",
            ".dpx",
            ".exr",
            ".farbfeld",
            ".ff",
            ".fits",
            ".fpx",
            ".hdr",
            ".heic",
            ".heif",
            ".hif",
            ".icn",
            ".icns",
            ".ico",
            ".j2c",
            ".j2k",
            ".jbig",
            ".jfif",
            ".jng",
            ".jp2",
            ".jpc",
            ".jpe",
            ".jpeg",
            ".jpg",
            ".jps",
            ".jxl",
            ".miff",
            ".mpo",
            ".pam",
            ".pbm",
            ".pcd",
            ".pct",
            ".pcx",
            ".pfm",
            ".pgm",
            ".pict",
            ".png",
            ".pnm",
            ".ppm",
            ".qoi",
            ".rle",
            ".sgi",
            ".tga",
            ".tif",
            ".tiff",
            ".tim",
            ".viff",
            ".wbmp",
            ".webp",
            ".wpg",
            ".xbm",
            ".xpm",
            ".xwd",
        ),
    ),
    (
        "images_animated",
        "Images, animated",
        "animated_image",
        (".ani", ".apng", ".gif", ".mng"),
    ),
    (
        "images_raw",
        "Images, RAW",
        "image",
        (
            ".dng",
            ".raw",
            ".3fr",
            ".ari",
            ".arw",
            ".craw",
            ".cr2",
            ".cr3",
            ".crw",
            ".crm",
            ".cs1",
            ".dcr",
            ".eip",
            ".erf",
            ".fff",
            ".iiq",
            ".kdc",
            ".mdc",
            ".mef",
            ".arq",
            ".mos",
            ".mrw",
            ".nef",
            ".nrw",
            ".orf",
            ".ori",
            ".pef",
            ".raf",
            ".rw2",
            ".rwl",
            ".sr2",
            ".sraw",
            ".srf",
            ".srw",
            ".sti",
            ".x3f",
        ),
    ),
    (
        "images_vector_metafile",
        "Images, vector/metafile",
        "image",
        (".cgm", ".emf", ".eps", ".ps", ".svg", ".wmf"),
    ),
    (
        "images_editor_authoring",
        "Images, editor/authoring",
        "image",
        (
            ".abr",
            ".acdc",
            ".afphoto",
            ".cnv",
            ".cpt",
            ".cvx",
            ".gpr",
            ".gsd",
            ".jbr",
            ".kra",
            ".ora",
            ".pbr",
            ".psb",
            ".psd",
            ".psp",
            ".pspimage",
            ".xcf",
        ),
    ),
    (
        "videos",
        "Videos",
        "video",
        (
            ".mov",
            ".qt",
            ".mp4",
            ".mp4v",
            ".m4v",
            ".avi",
            ".mpg",
            ".mpeg",
            ".wmv",
            ".asf",
            ".dvr-ms",
            ".ismv",
            ".mkv",
            ".mts",
            ".m2ts",
            ".ts",
            ".m2t",
            ".tod",
            ".mod",
            ".dat",
            ".dv",
            ".dif",
            ".vob",
            ".webm",
            ".ogv",
            ".ogm",
            ".3gp",
            ".3g2",
            ".rm",
            ".rmvb",
            ".flv",
            ".f4v",
            ".f4p",
            ".mxf",
            ".lrv",
            ".lrf",
            ".insv",
            ".360",
            ".wtv",
        ),
    ),
    (
        "companion_sidecars",
        "Companion sidecars",
        "sidecar",
        (".json", ".xmp", ".thm", ".aae"),
    ),
)

EXPECTED_TARGETS: dict[str, tuple[str, str]] = {
    extension: (family, kind)
    for family, _label, kind, extensions in EXPECTED_TARGET_MATRIX
    for extension in extensions
}

STATE_LABELS = {
    "covered_native_real": "native real",
    "covered_derived_real": "derived real",
    "covered_negative_only": "negative only",
    "blocked_external_source": "blocked/gated",
    "missing": "missing",
}
CAPABILITY_STATES = {"required", "allowed", "not_applicable", "blocked"}
CAPABILITY_NAMES = (
    "file_discovery",
    "magic_container_detection",
    "kind_normalization",
    "metadata_exiftool",
    "metadata_ffprobe",
    "metadata_file_magic",
    "metadata_imagemagick_libvips",
    "metadata_libraw_preview",
    "metadata_codec_probe",
    "canonical_time",
    "camera_device_lens",
    "gps_location",
    "technical_dimensions",
    "technical_orientation",
    "technical_duration",
    "technical_frame_count",
    "technical_frame_rate",
    "technical_streams_tracks",
    "technical_color_profile",
    "technical_bit_depth",
    "technical_alpha_hdr_depth_gain_map",
    "thumbnail_generation",
    "ai_resize_input",
    "content_hash",
    "perceptual_hash",
    "color_analysis",
    "ai_object_scene",
    "face_detection_recognition",
    "video_keyframe_poster",
    "animated_frame_extraction",
    "sidecar_association",
    "related_asset_grouping",
    "failure_classification",
)
CAPABILITY_NAME_SET = set(CAPABILITY_NAMES)
LIBHEIF_TEST_DATA_LICENSE = "https://www.gnu.org/licenses/lgpl-3.0.html"
LIBHEIF_TEST_DATA_LICENSE_NAME = "GNU Lesser General Public License v3.0"
DEEP_CODEC_RASTER_BASELINE_CAPABILITIES = (
    "ai_resize_input",
    "file_discovery",
    "magic_container_detection",
    "metadata_codec_probe",
    "technical_dimensions",
    "thumbnail_generation",
)
DEEP_CODEC_RASTER_PROFILES: dict[str, dict[str, tuple[str, ...]]] = {
    ".avif": {
        "tags": ("avif_alpha", "avif_metadata"),
        "capabilities": (
            "metadata_codec_probe",
            "technical_alpha_hdr_depth_gain_map",
            "thumbnail_generation",
            "ai_resize_input",
        ),
    },
    ".heif": {
        "tags": ("uncompressed_heif", "tiled_heif", "heif_alpha"),
        "capabilities": (
            "metadata_codec_probe",
            "technical_alpha_hdr_depth_gain_map",
            "thumbnail_generation",
            "ai_resize_input",
        ),
    },
    ".jxl": {
        "tags": (
            "jxl_alpha",
            "jxl_animation",
            "jxl_cmyk",
            "jxl_grayscale",
            "jxl_progressive",
        ),
        "capabilities": (
            "metadata_codec_probe",
            "technical_alpha_hdr_depth_gain_map",
            "technical_color_profile",
            "animated_frame_extraction",
        ),
    },
    ".webp": {
        "tags": ("webp_alpha", "webp_animation", "webp_color_profile", "webp_lossless"),
        "capabilities": (
            "technical_alpha_hdr_depth_gain_map",
            "technical_color_profile",
            "animated_frame_extraction",
            "thumbnail_generation",
        ),
    },
    ".tiff": {
        "tags": ("tiff_alpha", "tiff_cmyk"),
        "capabilities": (
            "technical_alpha_hdr_depth_gain_map",
            "technical_color_profile",
            "thumbnail_generation",
        ),
    },
    ".tif": {
        "tags": ("geotiff", "tiff_high_bit_depth"),
        "capabilities": ("gps_location", "technical_bit_depth", "thumbnail_generation"),
    },
    ".jpg": {
        "tags": ("embedded_thumbnail", "jpeg_cmyk", "jpeg_grayscale"),
        "capabilities": (
            "technical_color_profile",
            "technical_orientation",
            "thumbnail_generation",
        ),
    },
    ".bmp": {
        "tags": ("bmp_32bit",),
        "capabilities": (
            "technical_alpha_hdr_depth_gain_map",
            "technical_bit_depth",
            "thumbnail_generation",
        ),
    },
    ".tga": {
        "tags": ("tga_alpha",),
        "capabilities": (
            "technical_alpha_hdr_depth_gain_map",
            "technical_bit_depth",
            "thumbnail_generation",
        ),
    },
    ".pcx": {
        "tags": ("pcx_photo",),
        "capabilities": ("technical_dimensions", "thumbnail_generation"),
    },
    ".pct": {
        "tags": ("pict_photo",),
        "capabilities": ("technical_dimensions", "thumbnail_generation"),
    },
    ".ico": {
        "tags": ("multi_resolution_icon",),
        "capabilities": ("technical_dimensions", "thumbnail_generation"),
    },
    ".icns": {
        "tags": ("modern_icon", "retina_icon"),
        "capabilities": ("technical_dimensions", "thumbnail_generation"),
    },
}

LONG_TAIL_FORMAT_LONG_TAIL_CANDIDATES = (
    ".avs",
    ".cgm",
    ".cmyk",
    ".dds",
    ".dib",
    ".eps",
    ".fits",
    ".fpx",
    ".gray",
    ".iff",
    ".j2k",
    ".jbig",
    ".jng",
    ".miff",
    ".mng",
    ".pam",
    ".pbm",
    ".pfm",
    ".pgm",
    ".pict",
    ".pnm",
    ".ppm",
    ".ps",
    ".psb",
    ".rgb",
    ".rgba",
    ".rle",
    ".sgi",
    ".tim",
    ".viff",
    ".wpg",
    ".xbm",
    ".xpm",
    ".xwd",
)
LONG_TAIL_FORMAT_DECISIONS = {
    "supported_positive",
    "recognized_negative_or_probe_only",
    "out_of_scope",
}
LONG_TAIL_FORMAT_EXPECTED_DECISIONS: dict[str, str] = {
    extension: "supported_positive"
    for extension in LONG_TAIL_FORMAT_LONG_TAIL_CANDIDATES
    if extension not in {".cmyk", ".gray", ".iff", ".rgb", ".rgba"}
}
LONG_TAIL_FORMAT_EXPECTED_DECISIONS.update(
    {
        ".cmyk": "recognized_negative_or_probe_only",
        ".gray": "recognized_negative_or_probe_only",
        ".iff": "out_of_scope",
        ".rgb": "recognized_negative_or_probe_only",
        ".rgba": "recognized_negative_or_probe_only",
    }
)

EDITOR_VECTOR_FORMAT_TARGETS: dict[str, dict[str, Any]] = {
    ".abr": {"minimum_items": 1, "tags": ("editor_authoring", "abr")},
    ".emf": {"minimum_items": 4, "tags": ("vector_metafile", "emf")},
    ".kra": {"minimum_items": 3, "tags": ("editor_authoring", "kra")},
    ".pct": {"minimum_items": 2, "tags": ("pct", "pict")},
    ".pict": {"minimum_items": 4, "tags": ("pict",)},
    ".psb": {"minimum_items": 1, "tags": ("editor_authoring", "psb")},
    ".psd": {"minimum_items": 6, "tags": ("editor_authoring", "psd")},
    ".svg": {"minimum_items": 3, "tags": ("vector_metafile", "svg")},
    ".wmf": {"minimum_items": 3, "tags": ("vector_metafile", "wmf")},
    ".xcf": {"minimum_items": 3, "tags": ("editor_authoring", "xcf")},
}
EDITOR_VECTOR_FORMAT_RENDER_GATED_EXTENSIONS = {
    ".abr",
    ".emf",
    ".kra",
    ".psb",
    ".psd",
    ".svg",
    ".wmf",
    ".xcf",
}
EDITOR_VECTOR_FORMAT_PIXEL_DERIVED_CAPABILITIES = {
    "thumbnail_generation",
    "ai_resize_input",
    "perceptual_hash",
    "color_analysis",
    "ai_object_scene",
    "face_detection_recognition",
}
EDITOR_VECTOR_FORMAT_RENDER_SUPPORT_STRATEGIES = {
    "decoded-image",
    "embedded-preview",
    "full-render",
    "image-decode",
    "thumbnail-derived",
}

VIDEO_FORMAT_VIDEO_EXTENSIONS = {
    ".360",
    ".3g2",
    ".3gp",
    ".asf",
    ".avi",
    ".dat",
    ".dif",
    ".dv",
    ".dvr-ms",
    ".f4p",
    ".f4v",
    ".flv",
    ".insv",
    ".ismv",
    ".lrf",
    ".lrv",
    ".m2t",
    ".m2ts",
    ".m4v",
    ".mkv",
    ".mod",
    ".mov",
    ".mp4",
    ".mp4v",
    ".mpeg",
    ".mpg",
    ".mts",
    ".mxf",
    ".ogm",
    ".ogv",
    ".qt",
    ".rm",
    ".rmvb",
    ".tod",
    ".ts",
    ".vob",
    ".webm",
    ".wmv",
    ".wtv",
}
VIDEO_FORMAT_REQUIRED_VIDEO_CAPABILITIES = {
    "content_hash": "manifest.sha256",
    "failure_classification": "positive-corpus-manifest",
    "file_discovery": "manifest.relative_path",
    "kind_normalization": "manifest.kind",
    "magic_container_detection": "file/magic",
    "metadata_ffprobe": "ffprobe",
    "metadata_file_magic": "file/magic",
    "technical_dimensions": "ffprobe",
    "technical_duration": "ffprobe",
    "technical_frame_count": "ffprobe",
    "technical_frame_rate": "ffprobe",
    "technical_streams_tracks": "ffprobe",
}
VIDEO_FORMAT_KEYFRAME_DERIVED_CAPABILITIES = {
    "ai_resize_input",
    "perceptual_hash",
    "thumbnail_generation",
    "video_keyframe_poster",
}
VIDEO_FORMAT_KEYFRAME_STRATEGIES = {
    "ffmpeg-keyframe",
    "representative-frame",
    "thumbnail-derived",
}

SIDECAR_FORMAT_SIDECAR_EXTENSIONS = {".aae", ".json", ".thm", ".xmp"}
SIDECAR_FORMAT_NON_MEDIA_CAPABILITIES = {
    "ai_object_scene",
    "ai_resize_input",
    "animated_frame_extraction",
    "color_analysis",
    "face_detection_recognition",
    "perceptual_hash",
    "thumbnail_generation",
    "video_keyframe_poster",
}

APPLE_CAPTURE_APPLE_CAPTURE_MODE_IDS = (
    "apple_still_jpeg_heic_heif_max",
    "apple_proraw_dng",
    "apple_live_photo_pairs_exports",
    "apple_burst_mode",
    "apple_portrait_depth",
    "apple_hdr_stills",
    "apple_panorama",
    "apple_macro_night",
    "apple_photographic_styles_edits",
    "apple_screenshots_screen_recordings",
    "apple_standard_video_modes",
    "apple_temporal_video_modes",
    "apple_cinematic_mode",
    "apple_prores_log_video",
    "apple_spatial_media",
    "apple_sidecars_export_companions",
)
APPLE_CAPTURE_CAPTURE_STATUSES = {
    "accepted_real_sample",
    "partial_public_sample",
    "fixture_only",
    "provider_needed",
}
APPLE_CAPTURE_FORBIDDEN_GENERIC_EVIDENCE_ITEM_IDS = {
    "libheif_example_heic",
    "libheif_lightning_mini_heif",
    "commons_sintel_extract_mov_transcode",
    "burkardt_underwater_bmx_jpg",
    "burkardt_underwater_bmx_jpeg_alias",
}
APPLE_CAPTURE_REQUIRED_SOURCE_HINTS = (
    "owner/provider intake",
    "raw.pixls.us",
    "XtoF",
    "SVD Spatial Video Dataset",
    "LimitPoint LivePhoto",
    "Tumblr laphs",
    "Apple support documentation",
)
APPLE_CAPTURE_REQUIRED_MODE_PHRASES = {
    "apple_still_jpeg_heic_heif_max": (
        "JPEG still original/export",
        "HEIC/HEIF still original",
        "HEIF Max",
        "12 MP and 48 MP",
    ),
    "apple_proraw_dng": (
        "Apple ProRAW DNG",
        "12 MP",
        "48 MP",
        "RAW original plus processed pair",
    ),
    "apple_live_photo_pairs_exports": (
        "HEIC+MOV pair",
        "JPG+MOV pair",
        "changed key photo",
        "Loop/Bounce/Long Exposure",
    ),
    "apple_burst_mode": ("full burst sequence", "selected favorites"),
    "apple_portrait_depth": (
        "rear Portrait",
        "front TrueDepth",
        "depth/disparity",
        "portrait lighting",
    ),
    "apple_hdr_stills": ("Display P3", "gain maps", "SDR fallback", "HEIC and JPEG"),
    "apple_panorama": ("horizontal panorama", "vertical panorama"),
    "apple_macro_night": ("Macro still capture", "Night mode still capture"),
    "apple_photographic_styles_edits": (
        "Photographic Styles",
        "filters",
        "square crop",
        "manual crop",
        "aspect-ratio edits",
    ),
    "apple_screenshots_screen_recordings": (
        "current iOS screenshot",
        "current iOS screen recording",
    ),
    "apple_standard_video_modes": (
        "normal H.264 MOV",
        "normal HEVC MOV",
        "HDR/Dolby Vision HEVC",
        "Action mode",
        "QuickTake",
        "stills captured during video",
    ),
    "apple_temporal_video_modes": (
        "slo-mo",
        "high-frame-rate",
        "time-lapse",
        "edited speed segments",
    ),
    "apple_cinematic_mode": ("cinematic/depth/focus", "focus-edited export"),
    "apple_prores_log_video": ("ProRes SDR", "ProRes HDR", "Log MOV", "ProRes RAW"),
    "apple_spatial_media": ("spatial photo", "MV-HEVC spatial video"),
    "apple_sidecars_export_companions": (
        "AAE",
        "XMP",
        "JSON",
        "THM",
        "Photos unmodified originals",
        "edited exports",
    ),
}


class FormatCoverageValidationError(Exception):
    pass


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Validate the media format coverage contract."
    )
    parser.add_argument(
        "--schema",
        type=Path,
        default=DEFAULT_SCHEMA,
        help="Format coverage schema JSON file.",
    )
    parser.add_argument(
        "--contract",
        type=Path,
        default=DEFAULT_CONTRACT,
        help="Format coverage contract JSON file.",
    )
    parser.add_argument(
        "--allow-missing",
        action="store_true",
        help="Allow entries in the missing state. The required corpus gate must not use this option.",
    )
    parser.add_argument(
        "--no-report",
        action="store_true",
        help="Suppress the human-readable coverage report.",
    )
    return parser.parse_args()


def reject_json_constant(value: str) -> None:
    raise FormatCoverageValidationError(f"Invalid JSON numeric constant: {value}")


def load_json_object(path: Path) -> dict[str, Any]:
    cache_key = path.resolve()
    cached = JSON_OBJECT_CACHE.get(cache_key)
    if cached is not None:
        return cached
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload = json.load(handle, parse_constant=reject_json_constant)
    except OSError as exc:
        raise FormatCoverageValidationError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise FormatCoverageValidationError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise FormatCoverageValidationError(f"{path} must contain a JSON object")
    JSON_OBJECT_CACHE[cache_key] = payload
    return payload


def is_json_integer(value: Any) -> bool:
    return type(value) is int


def require_mapping(value: Any, label: str, errors: list[str]) -> dict[str, Any]:
    if not isinstance(value, dict):
        errors.append(f"{label} must be an object")
        return {}
    return value


def require_list(value: Any, label: str, errors: list[str]) -> list[Any]:
    if not isinstance(value, list):
        errors.append(f"{label} must be a list")
        return []
    return value


def validate_schema(schema: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if schema.get("$schema") != EXPECTED_DRAFT:
        errors.append(f"$schema must be {EXPECTED_DRAFT!r}")
    schema_id = schema.get("$id")
    if not isinstance(schema_id, str) or not schema_id.startswith(
        "https://minnex.app/"
    ):
        errors.append("$id must use the https://minnex.app/ schema namespace")
    if schema.get("type") != "object":
        errors.append("root type must be object")

    required = require_list(schema.get("required"), "required", errors)
    for key in (
        "$schema",
        "schema_version",
        "coverage_id",
        "description",
        "apple_capture_modes",
        "target_matrix",
        "coverage",
        "long_tail_research",
    ):
        if key not in required:
            errors.append(f"root required must include {key!r}")

    properties = require_mapping(schema.get("properties"), "properties", errors)
    schema_property = require_mapping(
        properties.get("$schema"), "properties.$schema", errors
    )
    if schema_property.get("const") != EXPECTED_INSTANCE_REF:
        errors.append(f"properties.$schema.const must be {EXPECTED_INSTANCE_REF!r}")
    coverage_id = require_mapping(
        properties.get("coverage_id"), "properties.coverage_id", errors
    )
    if coverage_id.get("const") != EXPECTED_COVERAGE_ID:
        errors.append(f"properties.coverage_id.const must be {EXPECTED_COVERAGE_ID!r}")
    schema_version = require_mapping(
        properties.get("schema_version"), "properties.schema_version", errors
    )
    if (
        not is_json_integer(schema_version.get("const"))
        or schema_version.get("const") != 1
    ):
        errors.append("properties.schema_version.const must be 1")

    defs = require_mapping(schema.get("$defs"), "$defs", errors)
    for name in (
        "extension",
        "familyId",
        "kind",
        "coverageState",
        "capabilityName",
        "capabilityState",
        "capabilityExpectation",
        "capabilities",
        "appleCaptureStatus",
        "appleCaptureMode",
        "appleCaptureModes",
        "targetFamily",
        "coverageEntry",
        "derivedReal",
        "difficultFormat",
        "longTailDecision",
        "longTailResearchEntry",
    ):
        if name not in defs:
            errors.append(f"$defs must include {name!r}")

    coverage_state = require_mapping(
        defs.get("coverageState"), "$defs.coverageState", errors
    )
    state_enum = require_list(
        coverage_state.get("enum"), "$defs.coverageState.enum", errors
    )
    expected_states = sorted(STATE_LABELS)
    actual_states = sorted(value for value in state_enum if isinstance(value, str))
    if actual_states != expected_states:
        errors.append(
            f"$defs.coverageState.enum must be {expected_states!r}, got {actual_states!r}"
        )

    capability_name = require_mapping(
        defs.get("capabilityName"), "$defs.capabilityName", errors
    )
    capability_enum = tuple(
        value
        for value in require_list(
            capability_name.get("enum"), "$defs.capabilityName.enum", errors
        )
        if isinstance(value, str)
    )
    if capability_enum != CAPABILITY_NAMES:
        errors.append(
            f"$defs.capabilityName.enum must be {list(CAPABILITY_NAMES)!r}, got {list(capability_enum)!r}"
        )
    capability_state = require_mapping(
        defs.get("capabilityState"), "$defs.capabilityState", errors
    )
    capability_state_enum = {
        value
        for value in require_list(
            capability_state.get("enum"), "$defs.capabilityState.enum", errors
        )
        if isinstance(value, str)
    }
    if capability_state_enum != CAPABILITY_STATES:
        errors.append(
            f"$defs.capabilityState.enum must be {sorted(CAPABILITY_STATES)!r}, got {sorted(capability_state_enum)!r}"
        )

    coverage_entry = require_mapping(
        defs.get("coverageEntry"), "$defs.coverageEntry", errors
    )
    entry_required = require_list(
        coverage_entry.get("required"), "$defs.coverageEntry.required", errors
    )
    for key in (
        "family",
        "kind",
        "state",
        "evidence",
        "capabilities",
        "assertion_limits",
    ):
        if key not in entry_required:
            errors.append(f"$defs.coverageEntry.required must include {key!r}")
    if coverage_entry.get("unevaluatedProperties") is not False:
        errors.append("$defs.coverageEntry.unevaluatedProperties must be false")
    return errors


def expected_target_matrix_payload() -> list[dict[str, Any]]:
    return [
        {"family": family, "label": label, "kind": kind, "extensions": list(extensions)}
        for family, label, kind, extensions in EXPECTED_TARGET_MATRIX
    ]


def validate_target_matrix(contract: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    actual_matrix = contract.get("target_matrix")
    expected_matrix = expected_target_matrix_payload()
    if actual_matrix != expected_matrix:
        errors.append("target_matrix must exactly match the target extension matrix")

    seen_extensions: set[str] = set()
    for family_index, family in enumerate(
        actual_matrix if isinstance(actual_matrix, list) else []
    ):
        if not isinstance(family, dict):
            continue
        extensions = family.get("extensions")
        if not isinstance(extensions, list):
            continue
        for extension in extensions:
            if not isinstance(extension, str):
                continue
            if extension in seen_extensions:
                errors.append(
                    f"target_matrix[{family_index}].extensions duplicates {extension!r}"
                )
            seen_extensions.add(extension)
    return errors


def manifest_expected_format(extension: str, evidence: dict[str, Any]) -> str:
    alias = evidence.get("mode_alias_of")
    if isinstance(alias, str) and FORMAT_RE.fullmatch(alias):
        return alias
    return extension[1:]


def validate_mode_alias_evidence(extension: str, evidence: dict[str, Any]) -> list[str]:
    alias = evidence.get("mode_alias_of")
    if alias is None:
        return []

    errors: list[str] = []
    if not isinstance(alias, str) or FORMAT_RE.fullmatch(alias) is None:
        errors.append(
            f"coverage[{extension}].evidence.mode_alias_of must be a lowercase format id without a leading dot"
        )
        return errors
    if alias == extension[1:]:
        errors.append(
            f"coverage[{extension}].evidence.mode_alias_of must differ from the target extension"
        )
    if "manifest" not in evidence:
        errors.append(
            f"coverage[{extension}].evidence.mode_alias_of requires manifest-backed evidence"
        )
    if "source_selection" not in evidence:
        errors.append(
            f"coverage[{extension}].evidence.mode_alias_of requires source_selection evidence"
        )
    return errors


def validate_manifest_evidence(
    extension: str,
    evidence: dict[str, Any],
    *,
    expected_media_class: str = "native_real",
) -> list[str]:
    errors: list[str] = []
    profile = evidence.get("profile")
    manifest = evidence.get("manifest")
    item_ids = evidence.get("item_ids")
    manifest_path: Path | None = None
    if not isinstance(profile, str) or not profile:
        errors.append(
            f"coverage[{extension}].evidence.profile must be present for manifest-backed native coverage"
        )
    if not isinstance(manifest, str) or not manifest:
        errors.append(
            f"coverage[{extension}].evidence.manifest must be present for manifest-backed native coverage"
        )
    else:
        manifest_path = ROOT / manifest
    if manifest_path is not None and not manifest_path.is_file():
        errors.append(
            f"coverage[{extension}].evidence.manifest {manifest!r} must exist"
        )
    if (
        not isinstance(item_ids, list)
        or not item_ids
        or not all(isinstance(item_id, str) and item_id for item_id in item_ids)
    ):
        errors.append(
            f"coverage[{extension}].evidence.item_ids must be a non-empty string list"
        )
        return errors

    if errors or manifest_path is None:
        return errors

    payload = load_json_object(manifest_path)
    if payload.get("corpus_id") != profile:
        errors.append(
            f"coverage[{extension}].evidence.manifest {manifest!r} must declare corpus_id {profile!r}"
        )
    manifest_items = payload.get("items")
    if not isinstance(manifest_items, list):
        errors.append(
            f"coverage[{extension}].evidence.manifest {manifest!r} must contain items"
        )
        return errors
    items_by_id = {
        item.get("id"): item
        for item in manifest_items
        if isinstance(item, dict) and isinstance(item.get("id"), str)
    }

    expected_format = manifest_expected_format(extension, evidence)
    for item_id in item_ids:
        item = items_by_id.get(item_id)
        if item is None:
            errors.append(
                f"coverage[{extension}].evidence.item_ids includes {item_id!r}, which is not in manifest {manifest!r}"
            )
            continue
        if item.get("media_class") != expected_media_class:
            errors.append(
                f"coverage[{extension}].evidence.item_ids {item_id!r} must reference {expected_media_class} media"
            )
        if item.get("format") != expected_format:
            errors.append(
                f"coverage[{extension}].evidence.item_ids {item_id!r} format must be {expected_format!r}"
            )
        errors.extend(validate_manifest_source_license(extension, item_id, item))
    return errors


def validate_manifest_source_license(
    extension: str, item_id: str, item: dict[str, Any]
) -> list[str]:
    source = item.get("source")
    if not isinstance(source, dict):
        return []
    relative_path = item.get("relative_path")
    if not isinstance(relative_path, str):
        return []
    if not relative_path.startswith("photos/libheif/tests/data/"):
        return []
    errors: list[str] = []
    if source.get("dataset") != "libheif":
        errors.append(
            f"coverage[{extension}].evidence.item_ids {item_id!r} libheif tests/data fixtures must declare dataset 'libheif'"
        )
    if (
        source.get("license") == LIBHEIF_TEST_DATA_LICENSE
        and source.get("license_name") == LIBHEIF_TEST_DATA_LICENSE_NAME
    ):
        return errors
    errors.append(
        f"coverage[{extension}].evidence.item_ids {item_id!r} libheif tests/data fixtures must use LGPL-3.0 license metadata"
    )
    return errors


def manifest_evidence_items(
    extension: str, evidence: dict[str, Any], *, expected_media_class: str
) -> tuple[list[dict[str, Any]], list[str]]:
    errors: list[str] = []
    manifest = evidence.get("manifest")
    item_ids = evidence.get("item_ids")
    if not isinstance(manifest, str) or not manifest or not isinstance(item_ids, list):
        return [], errors
    manifest_path = ROOT / manifest
    if not manifest_path.is_file():
        return [], errors
    payload = load_json_object(manifest_path)
    raw_items = payload.get("items")
    if not isinstance(raw_items, list):
        return [], errors
    items_by_id = {
        item.get("id"): item
        for item in raw_items
        if isinstance(item, dict) and isinstance(item.get("id"), str)
    }
    expected_format = manifest_expected_format(extension, evidence)
    items: list[dict[str, Any]] = []
    for item_id in item_ids:
        if not isinstance(item_id, str):
            continue
        item = items_by_id.get(item_id)
        if not isinstance(item, dict):
            continue
        if (
            item.get("media_class") != expected_media_class
            or item.get("format") != expected_format
        ):
            continue
        items.append(item)
    return items, errors


def validate_capability_entry(label: str, entry: Any) -> list[str]:
    errors: list[str] = []
    if not isinstance(entry, dict):
        return [f"{label} must be an object"]
    state = entry.get("state")
    if state not in CAPABILITY_STATES:
        errors.append(f"{label}.state must be one of {sorted(CAPABILITY_STATES)!r}")
        return errors
    if state == "required":
        if not isinstance(entry.get("source"), str) or not entry["source"].strip():
            errors.append(f"{label}.source is required when state is required")
        if (
            not isinstance(entry.get("assertion"), str)
            or not entry["assertion"].strip()
        ):
            errors.append(f"{label}.assertion is required when state is required")
        if "reason" in entry:
            errors.append(f"{label}.reason must not be set when state is required")
    else:
        if not isinstance(entry.get("reason"), str) or not entry["reason"].strip():
            errors.append(f"{label}.reason is required when state is {state}")
        for optional_name in ("source", "assertion"):
            optional_value = entry.get(optional_name)
            if optional_value is not None and (
                not isinstance(optional_value, str) or not optional_value.strip()
            ):
                errors.append(
                    f"{label}.{optional_name} must be a non-empty string when present"
                )
    strategy = entry.get("strategy")
    if strategy is not None and (not isinstance(strategy, str) or not strategy.strip()):
        errors.append(f"{label}.strategy must be a non-empty string when present")
    return errors


def validate_capability_map(label: str, capabilities: Any) -> list[str]:
    errors: list[str] = []
    if not isinstance(capabilities, dict):
        return [f"{label}.capabilities must be an object"]
    actual_names = set(capabilities)
    missing = sorted(CAPABILITY_NAME_SET - actual_names)
    extra = sorted(actual_names - CAPABILITY_NAME_SET)
    if missing:
        errors.append(f"{label}.capabilities omits required capabilities: {missing}")
    if extra:
        errors.append(
            f"{label}.capabilities includes unsupported capabilities: {extra}"
        )
    for name in CAPABILITY_NAMES:
        errors.extend(
            validate_capability_entry(
                f"{label}.capabilities.{name}", capabilities.get(name)
            )
        )
    return errors


def aggregate_item_capability_states(items: list[dict[str, Any]]) -> dict[str, str]:
    states: dict[str, str] = {}
    for capability_name in CAPABILITY_NAMES:
        item_states: list[str] = []
        for item in items:
            expected = item.get("expected")
            capabilities = (
                expected.get("capabilities") if isinstance(expected, dict) else None
            )
            entry = (
                capabilities.get(capability_name)
                if isinstance(capabilities, dict)
                else None
            )
            state = entry.get("state") if isinstance(entry, dict) else None
            if isinstance(state, str):
                item_states.append(state)
        if "required" in item_states:
            states[capability_name] = "required"
        elif "blocked" in item_states:
            states[capability_name] = "blocked"
        elif "allowed" in item_states:
            states[capability_name] = "allowed"
        else:
            states[capability_name] = "not_applicable"
    return states


def validate_manifest_capability_summary(
    extension: str,
    entry: dict[str, Any],
    evidence: dict[str, Any],
    *,
    expected_media_class: str,
) -> list[str]:
    errors: list[str] = []
    items, item_errors = manifest_evidence_items(
        extension, evidence, expected_media_class=expected_media_class
    )
    errors.extend(item_errors)
    if errors or not items:
        return errors
    capabilities = entry.get("capabilities")
    if not isinstance(capabilities, dict):
        return errors
    errors.extend(validate_deep_codec_raster_profile(extension, items))
    errors.extend(validate_editor_vector_profile(extension, items))
    errors.extend(validate_video_item_profile(extension, items))
    errors.extend(validate_sidecar_item_profile(extension, items))
    expected_states = aggregate_item_capability_states(items)
    for capability_name, expected_state in expected_states.items():
        capability = capabilities.get(capability_name)
        actual_state = capability.get("state") if isinstance(capability, dict) else None
        if actual_state != expected_state:
            errors.append(
                f"coverage[{extension}].capabilities.{capability_name}.state must summarize manifest item capabilities "
                f"as {expected_state!r}, got {actual_state!r}"
            )
    return errors


def validate_video_item_profile(
    extension: str, items: list[dict[str, Any]]
) -> list[str]:
    if extension not in VIDEO_FORMAT_VIDEO_EXTENSIONS:
        return []
    errors: list[str] = []
    for item in items:
        item_id = item.get("id") if isinstance(item.get("id"), str) else "<unknown>"
        if item.get("kind") != "video":
            errors.append(
                f"coverage[{extension}] video format item {item_id!r} must be kind 'video'"
            )
        if item.get("media_class") not in {"native_real", "derived_real"}:
            errors.append(
                f"coverage[{extension}] video format item {item_id!r} must be native_real or derived_real"
            )

        expected = item.get("expected")
        if not isinstance(expected, dict):
            errors.append(
                f"coverage[{extension}] video format item {item_id!r} must declare expected capabilities"
            )
            continue
        if expected.get("metadata_profile") != "video_probe":
            errors.append(
                f"coverage[{extension}] video format item {item_id!r} must use metadata_profile 'video_probe'"
            )
        tags = item_coverage_tags(item)
        required_tags = {"video", extension.removeprefix(".")}
        media_class = item.get("media_class")
        if isinstance(media_class, str):
            required_tags.add(media_class)
        missing_tags = sorted(required_tags - tags)
        if missing_tags:
            errors.append(
                f"coverage[{extension}] video format item {item_id!r} missing coverage tags {missing_tags}"
            )

        for (
            capability_name,
            required_source,
        ) in VIDEO_FORMAT_REQUIRED_VIDEO_CAPABILITIES.items():
            capability = item_capability(item, capability_name)
            if capability is None:
                errors.append(
                    f"coverage[{extension}] video format item {item_id!r} missing capability {capability_name!r}"
                )
                continue
            if capability.get("state") != "required":
                errors.append(
                    f"coverage[{extension}] video format item {item_id!r} capability {capability_name!r} must be required"
                )
            source = capability.get("source")
            if source != required_source:
                errors.append(
                    f"coverage[{extension}] video format item {item_id!r} capability {capability_name!r} "
                    f"must use source {required_source!r}, got {source!r}"
                )

        for capability_name in VIDEO_FORMAT_KEYFRAME_DERIVED_CAPABILITIES:
            capability = item_capability(item, capability_name)
            if capability is None:
                continue
            if (
                capability.get("state") in {"required", "allowed"}
                and capability.get("strategy") not in VIDEO_FORMAT_KEYFRAME_STRATEGIES
            ):
                errors.append(
                    f"coverage[{extension}] video format item {item_id!r} capability {capability_name!r} must declare "
                    "a representative-frame/ffmpeg-keyframe strategy when applicable"
                )
    return errors


def validate_sidecar_item_profile(
    extension: str, items: list[dict[str, Any]]
) -> list[str]:
    if extension not in SIDECAR_FORMAT_SIDECAR_EXTENSIONS:
        return []
    errors: list[str] = []
    expected_format = extension.removeprefix(".")
    for item in items:
        item_id = item.get("id") if isinstance(item.get("id"), str) else "<unknown>"
        if item.get("kind") != "sidecar":
            errors.append(
                f"coverage[{extension}] sidecar format item {item_id!r} must be kind 'sidecar'"
            )
        if item.get("format") != expected_format:
            errors.append(
                f"coverage[{extension}] sidecar format item {item_id!r} must use format {expected_format!r}"
            )
        if item.get("media_class") != "native_real":
            errors.append(
                f"coverage[{extension}] sidecar format item {item_id!r} must be native_real sidecar coverage"
            )
        tags = item_coverage_tags(item)
        for required_tag in {"sidecar", expected_format}:
            if required_tag not in tags:
                errors.append(
                    f"coverage[{extension}] sidecar format item {item_id!r} missing coverage tag {required_tag!r}"
                )
        source = item.get("source")
        dataset = source.get("dataset") if isinstance(source, dict) else None
        if dataset == "minnex_test_fixture" and not isinstance(
            item.get("fixture"), dict
        ):
            errors.append(
                f"coverage[{extension}] sidecar format minnex_test_fixture item {item_id!r} must declare deterministic fixture materialization"
            )
        for capability_name in SIDECAR_FORMAT_NON_MEDIA_CAPABILITIES:
            capability = item_capability(item, capability_name)
            if capability is not None and capability.get("state") == "required":
                errors.append(
                    f"coverage[{extension}] sidecar format item {item_id!r} must not require visual/media capability {capability_name!r}"
                )
    return errors


def item_coverage_tags(item: dict[str, Any]) -> set[str]:
    expected = item.get("expected")
    if not isinstance(expected, dict):
        return set()
    tags = expected.get("coverage_tags")
    if not isinstance(tags, list):
        return set()
    return {tag for tag in tags if isinstance(tag, str)}


def item_requires_capability(item: dict[str, Any], capability_name: str) -> bool:
    expected = item.get("expected")
    capabilities = expected.get("capabilities") if isinstance(expected, dict) else None
    capability = (
        capabilities.get(capability_name) if isinstance(capabilities, dict) else None
    )
    return isinstance(capability, dict) and capability.get("state") == "required"


def validate_deep_codec_raster_profile(
    extension: str, items: list[dict[str, Any]]
) -> list[str]:
    profile = DEEP_CODEC_RASTER_PROFILES.get(extension)
    if profile is None:
        return []
    errors: list[str] = []
    tags_by_item = {
        item.get("id"): item_coverage_tags(item)
        for item in items
        if isinstance(item.get("id"), str)
    }
    all_tags = set().union(*tags_by_item.values()) if tags_by_item else set()
    for required_tag in profile["tags"]:
        if required_tag not in all_tags:
            errors.append(
                f"coverage[{extension}] deep codec/raster profile must include coverage tag {required_tag!r}"
            )
    required_capabilities = tuple(
        dict.fromkeys(
            (*DEEP_CODEC_RASTER_BASELINE_CAPABILITIES, *profile["capabilities"])
        )
    )
    for capability_name in required_capabilities:
        if not any(item_requires_capability(item, capability_name) for item in items):
            errors.append(
                f"coverage[{extension}] deep codec/raster profile must require capability {capability_name!r} on at least one evidence item"
            )
    return errors


def item_capability(
    item: dict[str, Any], capability_name: str
) -> dict[str, Any] | None:
    expected = item.get("expected")
    capabilities = expected.get("capabilities") if isinstance(expected, dict) else None
    capability = (
        capabilities.get(capability_name) if isinstance(capabilities, dict) else None
    )
    return capability if isinstance(capability, dict) else None


def validate_editor_vector_profile(
    extension: str, items: list[dict[str, Any]]
) -> list[str]:
    profile = EDITOR_VECTOR_FORMAT_TARGETS.get(extension)
    if profile is None:
        return []
    errors: list[str] = []
    item_ids = [item_id for item in items if isinstance(item_id := item.get("id"), str)]
    distinct_item_ids = sorted(set(item_ids))
    if len(distinct_item_ids) != len(item_ids):
        errors.append(
            f"coverage[{extension}] editor/vector format profile evidence item_ids must be unique"
        )
    minimum_items = profile["minimum_items"]
    if len(distinct_item_ids) < minimum_items:
        errors.append(
            f"coverage[{extension}] editor/vector format profile must include at least {minimum_items} distinct manifest item(s), got {len(distinct_item_ids)}"
        )

    tags_by_item = {
        item.get("id"): item_coverage_tags(item)
        for item in items
        if isinstance(item.get("id"), str)
    }
    all_tags = set().union(*tags_by_item.values()) if tags_by_item else set()
    for required_tag in profile["tags"]:
        if required_tag not in all_tags:
            errors.append(
                f"coverage[{extension}] editor/vector format profile must include coverage tag {required_tag!r}"
            )

    if extension in EDITOR_VECTOR_FORMAT_RENDER_GATED_EXTENSIONS:
        for item in items:
            item_id = item.get("id") if isinstance(item.get("id"), str) else "<unknown>"
            for capability_name in EDITOR_VECTOR_FORMAT_PIXEL_DERIVED_CAPABILITIES:
                capability = item_capability(item, capability_name)
                if capability is None:
                    continue
                state = capability.get("state")
                strategy = capability.get("strategy")
                if (
                    state in {"required", "allowed"}
                    and strategy not in EDITOR_VECTOR_FORMAT_RENDER_SUPPORT_STRATEGIES
                ):
                    errors.append(
                        f"coverage[{extension}] item {item_id!r} capability {capability_name!r} must be blocked/not_applicable "
                        "or declare a supported preview/full-render strategy"
                    )
    return errors


def is_source_selection_artifact(value: Any) -> bool:
    return (
        isinstance(value, str)
        and value.startswith("testdata/selections/")
        and value.endswith(".json")
    )


def selection_item_extension(item: dict[str, Any]) -> str:
    extension = item.get("extension")
    if isinstance(extension, str) and extension:
        return extension.lower()
    commons = item.get("commons")
    if isinstance(commons, dict):
        commons_extension = commons.get("file_extension")
        if isinstance(commons_extension, str) and commons_extension:
            return commons_extension.lower()
    file_name = item.get("file_name")
    if isinstance(file_name, str) and "." in file_name:
        return file_name.rsplit(".", 1)[1].lower()
    return ""


def validate_selection_evidence(
    extension: str,
    evidence: dict[str, Any],
    *,
    item_key: str = "item_ids",
    require_matching_extension: bool = True,
    expected_item_id: str | None = None,
    expected_sha256: str | None = None,
) -> list[str]:
    errors: list[str] = []
    selection = evidence.get("source_selection")
    item_ids = evidence.get(item_key)
    if not isinstance(selection, str) or not selection:
        errors.append(
            f"coverage[{extension}].evidence.source_selection must be present for source-selection coverage"
        )
        return errors
    selection_path = ROOT / selection
    if not selection_path.is_file():
        errors.append(
            f"coverage[{extension}].evidence.source_selection {selection!r} must exist"
        )
        return errors
    if (
        not isinstance(item_ids, list)
        or not item_ids
        or not all(isinstance(item_id, str) and item_id for item_id in item_ids)
    ):
        errors.append(
            f"coverage[{extension}].evidence.{item_key} must be a non-empty string list"
        )
        return errors

    payload = load_json_object(selection_path)
    selection_items = payload.get("items")
    if not isinstance(selection_items, list):
        errors.append(
            f"coverage[{extension}].evidence.source_selection {selection!r} must contain items"
        )
        return errors
    items_by_id = {
        item.get("id"): item
        for item in selection_items
        if isinstance(item, dict) and isinstance(item.get("id"), str)
    }
    expected_format = extension[1:]
    for item_id in item_ids:
        item = items_by_id.get(item_id)
        if item is None:
            errors.append(
                f"coverage[{extension}].evidence.{item_key} includes {item_id!r}, which is not in {selection!r}"
            )
            continue
        if expected_item_id is not None and item_id != expected_item_id:
            errors.append(
                f"coverage[{extension}].evidence.{item_key} {item_id!r} must match derived_real.source_item_id {expected_item_id!r}"
            )
        item_extension = selection_item_extension(item)
        reasons = item.get("selection_reasons")
        if (
            require_matching_extension
            and item_extension != expected_format
            and not (
                isinstance(reasons, list) and f"{expected_format}_mode_alias" in reasons
            )
        ):
            errors.append(
                f"coverage[{extension}].evidence.{item_key} {item_id!r} must match extension or mode alias {expected_format!r}"
            )
        download = item.get("download")
        if not isinstance(download, dict):
            errors.append(
                f"coverage[{extension}].evidence.{item_key} {item_id!r} must have download metadata"
            )
            continue
        if not isinstance(download.get("sha256"), str):
            errors.append(
                f"coverage[{extension}].evidence.{item_key} {item_id!r} must have a pinned source sha256"
            )
        elif expected_sha256 is not None and download.get("sha256") != expected_sha256:
            errors.append(
                f"coverage[{extension}].evidence.{item_key} {item_id!r} sha256 must match derived_real.source_sha256"
            )
        byte_size = download.get("byte_size")
        if not isinstance(byte_size, int) or byte_size <= 0:
            errors.append(
                f"coverage[{extension}].evidence.{item_key} {item_id!r} must have a pinned positive byte_size"
            )
    return errors


def validate_state_details(
    extension: str, entry: dict[str, Any], allow_missing: bool
) -> list[str]:
    errors: list[str] = []
    state = entry.get("state")
    raw_evidence = entry.get("evidence")
    evidence: dict[str, Any] = raw_evidence if isinstance(raw_evidence, dict) else {}
    assertion_limits = entry.get("assertion_limits")
    errors.extend(
        validate_capability_map(f"coverage[{extension}]", entry.get("capabilities"))
    )
    errors.extend(validate_mode_alias_evidence(extension, evidence))
    if not isinstance(assertion_limits, list) or not assertion_limits:
        errors.append(
            f"coverage[{extension}].assertion_limits must document assertion boundaries"
        )

    if state == "missing" and not allow_missing:
        errors.append(
            f"coverage[{extension}].state is missing; missing coverage states are not allowed in required corpus validation"
        )
    elif state == "covered_native_real":
        if "manifest" in evidence:
            errors.extend(validate_manifest_evidence(extension, evidence))
            errors.extend(
                validate_manifest_capability_summary(
                    extension, entry, evidence, expected_media_class="native_real"
                )
            )
            if is_source_selection_artifact(evidence.get("source_selection")):
                errors.extend(validate_selection_evidence(extension, evidence))
        elif "source_selection" in evidence:
            errors.append(
                f"coverage[{extension}].evidence must include manifest evidence for positive native-real capability summaries"
            )
            errors.extend(validate_selection_evidence(extension, evidence))
        else:
            errors.append(
                f"coverage[{extension}].evidence must reference manifest or source_selection for native-real coverage"
            )
    elif state == "covered_derived_real":
        derived_real = entry.get("derived_real")
        if not isinstance(derived_real, dict):
            errors.append(
                f"coverage[{extension}].derived_real is required for derived-real coverage"
            )
        else:
            if "manifest" in evidence:
                errors.extend(
                    validate_manifest_evidence(
                        extension, evidence, expected_media_class="derived_real"
                    )
                )
                errors.extend(
                    validate_manifest_capability_summary(
                        extension, entry, evidence, expected_media_class="derived_real"
                    )
                )
            command = derived_real.get("command")
            if not isinstance(command, list) or not command:
                errors.append(
                    f"coverage[{extension}].derived_real.command must record the generation command"
                )
            elif not any(isinstance(arg, str) and "{source}" in arg for arg in command):
                errors.append(
                    f"coverage[{extension}].derived_real.command must include a {{source}} placeholder"
                )
            elif not any(isinstance(arg, str) and "{output}" in arg for arg in command):
                errors.append(
                    f"coverage[{extension}].derived_real.command must include an {{output}} placeholder"
                )
        if is_source_selection_artifact(evidence.get("source_selection")):
            errors.extend(
                validate_selection_evidence(
                    extension,
                    evidence,
                    item_key="source_selection_item_ids",
                    require_matching_extension=False,
                    expected_item_id=derived_real.get("source_item_id")
                    if isinstance(derived_real, dict)
                    and isinstance(derived_real.get("source_item_id"), str)
                    else None,
                    expected_sha256=derived_real.get("source_sha256")
                    if isinstance(derived_real, dict)
                    and isinstance(derived_real.get("source_sha256"), str)
                    else None,
                )
            )
    elif state == "covered_negative_only":
        if not any(key in evidence for key in ("negative_fixture", "status_note")):
            errors.append(
                f"coverage[{extension}].evidence must describe the negative fixture or unsupported-path reason"
            )
    elif state == "blocked_external_source":
        status_note = evidence.get("status_note")
        gated_source = evidence.get("gated_source")
        positive_evidence_keys = sorted(
            {"manifest", "source_selection", "item_ids", "profile"} & set(evidence)
        )
        if positive_evidence_keys:
            errors.append(
                f"coverage[{extension}].evidence must not include positive coverage keys for blocked/gated states: {positive_evidence_keys}"
            )
        if not isinstance(status_note, str) or not status_note.strip():
            errors.append(
                f"coverage[{extension}].evidence.status_note must explain the blocked/gated source"
            )
        elif "No checked-in positive corpus manifest item" in status_note:
            errors.append(
                f"coverage[{extension}].evidence.status_note must identify the blocked/gated source, not just absence from the current corpus"
            )
        if not isinstance(gated_source, str) or not gated_source.strip():
            errors.append(
                f"coverage[{extension}].evidence.gated_source must identify the candidate upstream source or intake path"
            )
    return errors


def manifest_and_group_ids() -> tuple[set[str], set[str]]:
    item_ids: set[str] = set()
    group_ids: set[str] = set()
    manifest_root = ROOT / "testdata" / "manifests"
    for manifest_path in sorted(manifest_root.glob("*.manifest.json")):
        payload = load_json_object(manifest_path)
        raw_items = payload.get("items")
        if isinstance(raw_items, list):
            for item in raw_items:
                item_id = item.get("id") if isinstance(item, dict) else None
                if isinstance(item_id, str):
                    item_ids.add(item_id)
    for group_path in sorted(manifest_root.glob("*.groups.json")):
        payload = load_json_object(group_path)
        for group_family in (
            "duplicate_groups",
            "similarity_groups",
            "related_asset_groups",
        ):
            raw_groups = payload.get(group_family)
            if isinstance(raw_groups, list):
                for group in raw_groups:
                    group_id = group.get("id") if isinstance(group, dict) else None
                    if isinstance(group_id, str):
                        group_ids.add(group_id)
    return item_ids, group_ids


def validate_apple_capture_modes(contract: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    raw_matrix = contract.get("apple_capture_modes")
    if not isinstance(raw_matrix, dict):
        return [
            "apple_capture_modes must record Apple capture-mode coverage and blockers"
        ]
    if raw_matrix.get("schema_version") != 1:
        errors.append("apple_capture_modes.schema_version must be 1")
    raw_modes = raw_matrix.get("modes")
    if not isinstance(raw_modes, list):
        return errors + ["apple_capture_modes.modes must be a list"]
    modes = [mode for mode in raw_modes if isinstance(mode, dict)]
    ids = [mode.get("id") for mode in modes if isinstance(mode.get("id"), str)]
    if tuple(ids) != APPLE_CAPTURE_APPLE_CAPTURE_MODE_IDS:
        errors.append(
            f"apple_capture_modes.modes must exactly match Apple capture-mode mode order {list(APPLE_CAPTURE_APPLE_CAPTURE_MODE_IDS)!r}"
        )

    known_item_ids, known_group_ids = manifest_and_group_ids()
    saw_sample_evidence = False
    saw_provider_needed = False
    saw_fixture_only = False
    combined_sources: list[str] = []

    for mode in modes:
        raw_mode_id = mode.get("id")
        mode_id = raw_mode_id if isinstance(raw_mode_id, str) else "<unknown>"
        status = mode.get("status")
        if status not in APPLE_CAPTURE_CAPTURE_STATUSES:
            errors.append(
                f"apple_capture_modes[{mode_id}].status must be one of {sorted(APPLE_CAPTURE_CAPTURE_STATUSES)!r}"
            )

        sample_item_ids = mode.get("sample_item_ids")
        samples = sample_item_ids if isinstance(sample_item_ids, list) else []
        group_ids = mode.get("group_ids")
        groups = group_ids if isinstance(group_ids, list) else []
        non_qualifying_item_ids = mode.get("non_qualifying_item_ids")
        non_qualifying = (
            non_qualifying_item_ids if isinstance(non_qualifying_item_ids, list) else []
        )
        sources_checked = mode.get("sources_checked")
        sources = sources_checked if isinstance(sources_checked, list) else []
        combined_sources.extend(source for source in sources if isinstance(source, str))

        if not isinstance(mode.get("expected_intake_path"), str) or not str(
            mode.get("expected_intake_path")
        ).startswith("testdata/incoming/provider-owner/"):
            errors.append(
                f"apple_capture_modes[{mode_id}].expected_intake_path must route through provider-owner intake"
            )
        blocker = mode.get("blocker")
        if not isinstance(blocker, str) or not blocker.strip():
            errors.append(
                f"apple_capture_modes[{mode_id}].blocker must document exact remaining provider/source need"
            )
        capabilities = mode.get("capability_expectations")
        if not isinstance(capabilities, list) or not capabilities:
            errors.append(
                f"apple_capture_modes[{mode_id}].capability_expectations must list downstream capabilities unlocked by this mode"
            )
        required_modes = mode.get("required_modes")
        required_mode_text = (
            "\n".join(value for value in required_modes if isinstance(value, str))
            if isinstance(required_modes, list)
            else ""
        )
        for required_phrase in APPLE_CAPTURE_REQUIRED_MODE_PHRASES.get(
            mode_id, ()
        ):  # exact submode coverage guard
            if required_phrase.lower() not in required_mode_text.lower():
                errors.append(
                    f"apple_capture_modes[{mode_id}].required_modes must include {required_phrase!r}"
                )

        for sample_id in samples:
            if not isinstance(sample_id, str):
                continue
            if sample_id not in known_item_ids:
                errors.append(
                    f"apple_capture_modes[{mode_id}].sample_item_ids references unknown manifest item {sample_id!r}"
                )
            if sample_id in APPLE_CAPTURE_FORBIDDEN_GENERIC_EVIDENCE_ITEM_IDS:
                errors.append(
                    f"apple_capture_modes[{mode_id}] must not count generic item {sample_id!r} as Apple capture-mode evidence"
                )
        for group_id in groups:
            if isinstance(group_id, str) and group_id not in known_group_ids:
                errors.append(
                    f"apple_capture_modes[{mode_id}].group_ids references unknown group {group_id!r}"
                )
        for generic_id in APPLE_CAPTURE_FORBIDDEN_GENERIC_EVIDENCE_ITEM_IDS & {
            value for value in non_qualifying if isinstance(value, str)
        }:
            if generic_id in samples:
                errors.append(
                    f"apple_capture_modes[{mode_id}] lists {generic_id!r} as both sample and non-qualifying evidence"
                )

        if status == "accepted_real_sample" and not samples:
            errors.append(
                f"apple_capture_modes[{mode_id}] accepted_real_sample must list manifest-backed sample_item_ids"
            )
        if status == "partial_public_sample":
            saw_sample_evidence = True
            if not samples:
                errors.append(
                    f"apple_capture_modes[{mode_id}] partial_public_sample must list the public sample item IDs"
                )
            if not isinstance(blocker, str) or "provider" not in blocker.lower():
                errors.append(
                    f"apple_capture_modes[{mode_id}] partial_public_sample must still document provider-needed Apple Photos semantics"
                )
        if status == "fixture_only":
            saw_fixture_only = True
            if not samples and not groups:
                errors.append(
                    f"apple_capture_modes[{mode_id}] fixture_only must cite fixture item or group evidence"
                )
            if not isinstance(blocker, str) or "real" not in blocker.lower():
                errors.append(
                    f"apple_capture_modes[{mode_id}] fixture_only must state that real owner/provider exports remain needed"
                )
        if status == "provider_needed":
            saw_provider_needed = True
            if samples:
                errors.append(
                    f"apple_capture_modes[{mode_id}] provider_needed must not list positive sample_item_ids"
                )

    for required_hint in APPLE_CAPTURE_REQUIRED_SOURCE_HINTS:
        if not any(
            required_hint.lower() in source.lower() for source in combined_sources
        ):
            errors.append(
                f"apple_capture_modes must record source research for {required_hint!r}"
            )
    if not saw_sample_evidence:
        errors.append(
            "apple_capture_modes must include at least one partial public Apple/device sample where available"
        )
    if not saw_fixture_only:
        errors.append(
            "apple_capture_modes must distinguish deterministic fixture relationships from real Apple capture semantics"
        )
    if not saw_provider_needed:
        errors.append(
            "apple_capture_modes must record provider-needed blockers for unavailable Apple modes"
        )
    return errors


def validate_contract(
    contract_path: Path,
    contract: dict[str, Any],
    schema: dict[str, Any],
    allow_missing: bool,
) -> list[str]:
    errors = schema_validation.validate_instance(
        schema,
        contract,
        label=str(contract_path),
        root_schema=schema,
        schema_keywords_validated=True,
    )
    errors.extend(validate_target_matrix(contract))
    coverage = contract.get("coverage")
    if not isinstance(coverage, dict):
        return errors

    actual_extensions = set(coverage)
    expected_extensions = set(EXPECTED_TARGETS)
    missing_extensions = sorted(expected_extensions - actual_extensions)
    extra_extensions = sorted(actual_extensions - expected_extensions)
    if missing_extensions:
        errors.append(
            f"coverage omits required target extensions: {missing_extensions}"
        )
    if extra_extensions:
        errors.append(
            f"coverage includes unsupported target extensions: {extra_extensions}"
        )

    for extension, entry in sorted(coverage.items()):
        if not isinstance(extension, str) or EXTENSION_RE.fullmatch(extension) is None:
            errors.append(
                f"coverage key {extension!r} must be a lowercase extension with leading dot"
            )
            continue
        if not isinstance(entry, dict):
            continue
        expected = EXPECTED_TARGETS.get(extension)
        if expected is None:
            continue
        expected_family, expected_kind = expected
        if entry.get("family") != expected_family:
            errors.append(f"coverage[{extension}].family must be {expected_family!r}")
        if entry.get("kind") != expected_kind:
            errors.append(f"coverage[{extension}].kind must be {expected_kind!r}")
        errors.extend(validate_state_details(extension, entry, allow_missing))
    errors.extend(validate_difficult_formats(contract))
    errors.extend(validate_video_coverage_research(contract))
    errors.extend(validate_sidecar_coverage(contract))
    errors.extend(validate_apple_capture_modes(contract))
    errors.extend(validate_long_tail_research(contract))
    return errors


def validate_video_coverage_research(contract: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    coverage = contract.get("coverage")
    coverage_map: dict[str, Any] = coverage if isinstance(coverage, dict) else {}
    difficult_formats = contract.get("difficult_formats")
    difficult_map: dict[str, Any] = (
        difficult_formats if isinstance(difficult_formats, dict) else {}
    )
    for extension in sorted(VIDEO_FORMAT_VIDEO_EXTENSIONS):
        entry = coverage_map.get(extension)
        if not isinstance(entry, dict):
            errors.append(
                f"coverage[{extension}] video format video matrix entry is required"
            )
            continue
        state = entry.get("state")
        evidence = (
            entry.get("evidence") if isinstance(entry.get("evidence"), dict) else {}
        )
        assertion_limits = entry.get("assertion_limits")
        assertion_text = (
            " ".join(assertion_limits)
            if isinstance(assertion_limits, list)
            and all(isinstance(value, str) for value in assertion_limits)
            else ""
        )

        if state == "covered_derived_real":
            status_note = (
                evidence.get("status_note") if isinstance(evidence, dict) else None
            )
            if not isinstance(status_note, str) or "Derived-real" not in status_note:
                errors.append(
                    f"coverage[{extension}].evidence.status_note must identify video format derived-real video provenance"
                )
            if (
                "not be used for native" not in assertion_text
                and "must not be used for native" not in assertion_text
            ):
                errors.append(
                    f"coverage[{extension}].assertion_limits must forbid treating derived-real video as native camera/provider evidence"
                )
        elif state == "covered_native_real":
            if not isinstance(evidence, dict) or not isinstance(
                evidence.get("manifest"), str
            ):
                errors.append(
                    f"coverage[{extension}].evidence must include manifest evidence for video format native-real video coverage"
                )
        elif state == "blocked_external_source":
            difficult_entry = difficult_map.get(extension)
            if not isinstance(difficult_entry, dict):
                errors.append(
                    f"difficult_formats[{extension}] must record video format video source research for blocked video coverage"
                )
            else:
                research_trail = difficult_entry.get("research_trail")
                if not isinstance(research_trail, list) or not any(
                    isinstance(step, str) and step.strip() for step in research_trail
                ):
                    errors.append(
                        f"difficult_formats[{extension}].research_trail must cite video source research"
                    )
            status_note = (
                evidence.get("status_note") if isinstance(evidence, dict) else ""
            )
            if not isinstance(status_note, str) or not status_note.strip():
                errors.append(
                    f"coverage[{extension}].evidence.status_note must summarize the video source blocker"
                )
            if extension == ".f4p":
                combined = f"{status_note} {evidence.get('gated_source', '') if isinstance(evidence, dict) else ''} {difficult_entry.get('reason', '') if isinstance(difficult_entry, dict) else ''}"
                if "DRM" not in combined and "protected" not in combined:
                    errors.append(
                        "coverage[.f4p] must classify Flash protected media as DRM/protected-adjacent"
                    )
            if extension == ".lrv":
                combined = f"{status_note} {evidence.get('gated_source', '') if isinstance(evidence, dict) else ''} {difficult_entry.get('reason', '') if isinstance(difficult_entry, dict) else ''}"
                if "GoPro" not in combined:
                    errors.append(
                        "coverage[.lrv] must route GoPro proxy coverage through owner/provider intake"
                    )
        else:
            errors.append(
                f"coverage[{extension}].state must be positive or blocked for video format video coverage, got {state!r}"
            )
    return errors


def validate_sidecar_coverage(contract: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    coverage = contract.get("coverage")
    coverage_map: dict[str, Any] = coverage if isinstance(coverage, dict) else {}
    for extension in sorted(SIDECAR_FORMAT_SIDECAR_EXTENSIONS):
        entry = coverage_map.get(extension)
        if not isinstance(entry, dict):
            errors.append(f"coverage[{extension}] sidecar matrix entry is required")
            continue
        state = entry.get("state")
        evidence = (
            entry.get("evidence") if isinstance(entry.get("evidence"), dict) else {}
        )
        assertion_limits = entry.get("assertion_limits")
        assertion_text = (
            " ".join(assertion_limits)
            if isinstance(assertion_limits, list)
            and all(isinstance(value, str) for value in assertion_limits)
            else ""
        )

        if state == "covered_native_real":
            if not isinstance(evidence, dict):
                evidence = {}
            if not isinstance(evidence.get("manifest"), str):
                errors.append(
                    f"coverage[{extension}].evidence must include manifest evidence for sidecar format native-real sidecar coverage"
                )
            item_ids = evidence.get("item_ids")
            if not isinstance(item_ids, list) or not item_ids:
                errors.append(
                    f"coverage[{extension}].evidence.item_ids must list manifest-backed sidecar items for sidecar format"
                )
            if "not applicable" not in assertion_text.lower():
                errors.append(
                    f"coverage[{extension}].assertion_limits must note that visual/pixel capabilities are not applicable to sidecar payloads"
                )
            if "sidecar coverage" not in assertion_text.lower():
                errors.append(
                    f"coverage[{extension}].assertion_limits must cite sidecar coverage"
                )
        elif state == "blocked_external_source":
            errors.append(
                f"coverage[{extension}] sidecar coverage must be promoted from blocked to covered_native_real"
            )
        else:
            errors.append(
                f"coverage[{extension}].state must be covered_native_real for sidecar coverage, got {state!r}"
            )
        raw_capabilities = entry.get("capabilities")
        capabilities: dict[str, Any] = (
            raw_capabilities if isinstance(raw_capabilities, dict) else {}
        )
        for capability_name in SIDECAR_FORMAT_NON_MEDIA_CAPABILITIES:
            capability = capabilities.get(capability_name)
            if isinstance(capability, dict) and capability.get("state") == "required":
                errors.append(
                    f"coverage[{extension}].capabilities.{capability_name} must not be required for sidecar-only coverage"
                )
    return errors


def validate_difficult_formats(contract: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    difficult_formats = contract.get("difficult_formats")
    if difficult_formats is None:
        return errors
    if not isinstance(difficult_formats, dict):
        return ["difficult_formats must be an object when present"]
    coverage = contract.get("coverage")
    coverage_map: dict[str, Any] = coverage if isinstance(coverage, dict) else {}
    for extension, entry in sorted(difficult_formats.items()):
        if not isinstance(extension, str) or EXTENSION_RE.fullmatch(extension) is None:
            errors.append(
                f"difficult_formats key {extension!r} must be a lowercase extension with leading dot"
            )
            continue
        coverage_entry = coverage_map.get(extension)
        if not isinstance(coverage_entry, dict):
            errors.append(
                f"difficult_formats[{extension}] must correspond to a coverage entry"
            )
            continue
        if coverage_entry.get("state") != "blocked_external_source":
            errors.append(
                f"difficult_formats[{extension}] must only describe blocked_external_source coverage entries"
            )
        if not isinstance(entry, dict):
            continue
        sources_checked = entry.get("sources_checked")
        if not isinstance(sources_checked, list) or not sources_checked:
            errors.append(
                f"difficult_formats[{extension}].sources_checked must be a non-empty list"
            )
        elif not all(
            isinstance(source, str) and source.strip() for source in sources_checked
        ):
            errors.append(
                f"difficult_formats[{extension}].sources_checked must contain non-empty strings"
            )
        research_trail = entry.get("research_trail")
        if not isinstance(research_trail, list) or not research_trail:
            errors.append(
                f"difficult_formats[{extension}].research_trail must be a non-empty list"
            )
        elif not all(isinstance(step, str) and step.strip() for step in research_trail):
            errors.append(
                f"difficult_formats[{extension}].research_trail must contain non-empty strings"
            )
    return errors


def validate_long_tail_research(contract: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    raw_research = contract.get("long_tail_research")
    if not isinstance(raw_research, dict):
        return ["long_tail_research must record long-tail format candidate decisions"]
    missing = sorted(set(LONG_TAIL_FORMAT_LONG_TAIL_CANDIDATES) - set(raw_research))
    extra = sorted(set(raw_research) - set(LONG_TAIL_FORMAT_LONG_TAIL_CANDIDATES))
    if missing:
        errors.append(
            f"long_tail_research omits long-tail format candidates: {missing}"
        )
    if extra:
        errors.append(
            f"long_tail_research includes unsupported long-tail format keys: {extra}"
        )

    coverage = contract.get("coverage")
    coverage_map: dict[str, Any] = coverage if isinstance(coverage, dict) else {}
    for extension, entry in sorted(raw_research.items()):
        if not isinstance(extension, str) or EXTENSION_RE.fullmatch(extension) is None:
            errors.append(
                f"long_tail_research key {extension!r} must be a lowercase extension with leading dot"
            )
            continue
        if not isinstance(entry, dict):
            continue
        decision = entry.get("decision")
        if decision not in LONG_TAIL_FORMAT_DECISIONS:
            errors.append(
                f"long_tail_research[{extension}].decision must be one of {sorted(LONG_TAIL_FORMAT_DECISIONS)!r}"
            )
            continue
        expected_decision = LONG_TAIL_FORMAT_EXPECTED_DECISIONS.get(extension)
        if expected_decision is not None and decision != expected_decision:
            errors.append(
                f"long_tail_research[{extension}].decision must be {expected_decision!r}, got {decision!r}"
            )
        for field in ("candidate_formats", "sources_checked"):
            values = entry.get(field)
            if (
                not isinstance(values, list)
                or not values
                or not all(isinstance(value, str) and value.strip() for value in values)
            ):
                errors.append(
                    f"long_tail_research[{extension}].{field} must be a non-empty string list"
                )
        for field in ("decoder_probe_strategy", "product_reason", "reason"):
            value = entry.get(field)
            if not isinstance(value, str) or not value.strip():
                errors.append(
                    f"long_tail_research[{extension}].{field} must be a non-empty string"
                )
        coverage_extensions = entry.get("coverage_extensions")
        if decision == "supported_positive":
            if coverage_extensions != [extension]:
                errors.append(
                    f"long_tail_research[{extension}].coverage_extensions must exactly match [{extension!r}] for supported positives"
                )
                continue
            coverage_entry = coverage_map.get(extension)
            if not isinstance(coverage_entry, dict):
                errors.append(
                    f"long_tail_research[{extension}] supported_positive must have a matching coverage entry"
                )
                continue
            if coverage_entry.get("state") not in {
                "covered_native_real",
                "covered_derived_real",
            }:
                errors.append(
                    f"long_tail_research[{extension}] supported_positive coverage must be positive, got {coverage_entry.get('state')!r}"
                )
            evidence = coverage_entry.get("evidence")
            if (
                not isinstance(evidence, dict)
                or not isinstance(evidence.get("format_signature"), str)
                or not evidence["format_signature"].strip()
            ):
                errors.append(
                    f"coverage[{extension}].evidence.format_signature must document non-extension signature validation for long-tail format positives"
                )
            capabilities = coverage_entry.get("capabilities")
            magic_capability = (
                capabilities.get("magic_container_detection")
                if isinstance(capabilities, dict)
                else None
            )
            if (
                not isinstance(magic_capability, dict)
                or magic_capability.get("state") != "required"
            ):
                errors.append(
                    f"coverage[{extension}].capabilities.magic_container_detection must be required for long-tail format positives"
                )
        else:
            coverage_entry = coverage_map.get(extension)
            coverage_state = (
                coverage_entry.get("state")
                if isinstance(coverage_entry, dict)
                else None
            )
            if coverage_state in {"covered_native_real", "covered_derived_real"}:
                errors.append(
                    f"long_tail_research[{extension}] {decision} must not have a positive coverage row"
                )
        if (
            decision != "supported_positive"
            and isinstance(coverage_extensions, list)
            and coverage_extensions
        ):
            errors.append(
                f"long_tail_research[{extension}].coverage_extensions must be omitted unless decision is supported_positive"
            )
    return errors


def evidence_summary(entry: dict[str, Any]) -> str:
    evidence = entry.get("evidence")
    if not isinstance(evidence, dict):
        return "-"
    if isinstance(evidence.get("manifest"), str):
        item_ids = evidence.get("item_ids")
        count = len(item_ids) if isinstance(item_ids, list) else 0
        return f"{evidence['manifest']} ({count} item(s))"
    if isinstance(evidence.get("source_selection"), str):
        item_ids = evidence.get("item_ids")
        count = len(item_ids) if isinstance(item_ids, list) else 0
        return f"{evidence['source_selection']} ({count} item(s))"
    note = evidence.get("status_note")
    return note if isinstance(note, str) else "-"


def print_report(contract: dict[str, Any]) -> None:
    raw_coverage = contract.get("coverage")
    coverage: dict[str, Any] = raw_coverage if isinstance(raw_coverage, dict) else {}
    print("format coverage report")
    print("==========================")
    print()
    print("| Family | Extension | State | Evidence |")
    print("|---|---:|---|---|")
    state_counts: Counter[str] = Counter()
    for family, label, _kind, extensions in EXPECTED_TARGET_MATRIX:
        for extension in extensions:
            entry = coverage.get(extension)
            if not isinstance(entry, dict):
                state = "missing"
                summary = "omitted from coverage contract"
            else:
                state = str(entry.get("state"))
                summary = evidence_summary(entry)
            state_counts[state] += 1
            print(
                f"| {label} | `{extension}` | {STATE_LABELS.get(state, state)} | {summary} |"
            )
    print()
    total = sum(state_counts.values())
    print("Summary:")
    print(f"- Total tracked: {total}")
    for state, label in STATE_LABELS.items():
        print(f"- {label}: {state_counts[state]}")
    for state in sorted(key for key in state_counts if key not in STATE_LABELS):
        print(f"- unknown ({state}): {state_counts[state]}")
    gated = state_counts["blocked_external_source"]
    missing = state_counts["missing"]
    print(f"- Gated formats: {gated}")
    print(f"- Missing formats: {missing}")
    difficult_formats = contract.get("difficult_formats")
    if isinstance(difficult_formats, dict) and difficult_formats:
        print(f"- Difficult formats: {len(difficult_formats)}")
        print()
        print("Difficult formats:")
        for extension, entry in sorted(difficult_formats.items()):
            reason = entry.get("reason") if isinstance(entry, dict) else None
            print(f"- `{extension}`: {reason if isinstance(reason, str) else '-'}")
    long_tail_research = contract.get("long_tail_research")
    if isinstance(long_tail_research, dict) and long_tail_research:
        decisions: list[str] = []
        for entry in long_tail_research.values():
            if isinstance(entry, dict) and isinstance(entry.get("decision"), str):
                decisions.append(entry["decision"])
        decision_counts: Counter[str] = Counter(decisions)
        print(f"- Long-tail format candidates evaluated: {len(long_tail_research)}")
        for decision in sorted(decision_counts):
            print(f"  - {decision}: {decision_counts[decision]}")
    print()


def main() -> int:
    args = parse_args()
    try:
        schema = load_json_object(args.schema)
        schema_validation.validate_supported_schema_keywords(schema)
        contract = load_json_object(args.contract)
        errors = validate_schema(schema)
        errors.extend(
            validate_contract(args.contract, contract, schema, args.allow_missing)
        )
    except (
        FormatCoverageValidationError,
        schema_validation.SchemaValidationError,
    ) as exc:
        print(f"format coverage validation failed: {exc}", file=sys.stderr)
        return 1

    if not args.no_report:
        print_report(contract)

    if errors:
        print("format coverage validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1
    print("format coverage validation passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
