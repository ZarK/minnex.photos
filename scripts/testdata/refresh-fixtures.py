#!/usr/bin/env python3
"""Refresh raw tool fixtures and expected Minnex artifacts."""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import zipfile
from dataclasses import dataclass
from datetime import UTC, datetime
from pathlib import Path
from typing import Any, TypeGuard

import media_tools

ROOT = Path(__file__).resolve().parents[2]
DEFAULT_CORPUS_ROOT = ROOT / "testdata" / "corpora"
DEFAULT_FIXTURE_ROOT = ROOT / "testdata" / "fixtures"
DEFAULT_EXPECTED_ROOT = ROOT / "testdata" / "expected"
DEFAULT_MANIFEST_ROOT = ROOT / "testdata" / "manifests"
SUPPORTED_PROFILES = (
    "smoke",
    "standard",
    "extended-formats",
    "realworld",
    "retrieval",
    "faces",
    "video",
    "scale",
    "negative",
)
SUPPORTED_KINDS = {"image", "animated_image", "video", "sidecar"}
ITEM_ID_RE = re.compile(r"^[a-z0-9][a-z0-9_-]*$")
SHA256_CHUNK_SIZE = 1024 * 1024
TRUE_ENV_VALUES = {"1", "true", "yes", "on"}
INTERNAL_ARTIFACT_VERSIONS = {
    "fingerprints": "minnex-fingerprint-expected-v2",
    "thumbnails": "minnex-thumbnail-expected-v1",
}
INTERNAL_ARTIFACT_DEPENDENCIES = {
    "ffmpeg": ("ffmpeg", "-version"),
    "imagemagick": ("magick", "-version"),
}
FINGERPRINT_COMPLETE_DECODE_PATHS = {
    "ffmpeg-heif",
    "ffmpeg-keyframe",
    "image-prep",
    "libvips-still",
    "raw-full",
    "raw-preview",
}
FINGERPRINT_FAST_STILL_FORMATS = {
    "apng",
    "bmp",
    "gif",
    "j2k",
    "jpc",
    "jp2",
    "jpe",
    "jpeg",
    "jpg",
    "jxl",
    "ora",
    "png",
    "tif",
    "tiff",
    "webp",
}
FINGERPRINT_FFMPEG_STILL_FORMATS = {
    "exr",
    "j2c",
}
FINGERPRINT_ARTIFACT_CLASS_BY_DECODE_PATH = {
    "ffmpeg-heif": "source_decode",
    "ffmpeg-keyframe": "video_keyframe",
    "libvips-still": "source_decode",
    "image-prep": "rendered_proxy",
    "raw-preview": "embedded_preview",
    "raw-full": "rendered_proxy",
}
HEIF_FINGERPRINT_DECODE_EXPECTATIONS = {
    ("ffmpeg-heif", "source_decode"),
    ("libvips-still", "source_decode"),
    ("image-prep", "rendered_proxy"),
}
FINGERPRINT_RAW_FORMATS = {
    "3fr",
    "ari",
    "arq",
    "arw",
    "craw",
    "cr2",
    "cr3",
    "crm",
    "crw",
    "cs1",
    "dcr",
    "dng",
    "eip",
    "erf",
    "fff",
    "gpr",
    "iiq",
    "kdc",
    "mdc",
    "mef",
    "mos",
    "mrw",
    "nef",
    "nrw",
    "orf",
    "ori",
    "pef",
    "raf",
    "raw",
    "rw2",
    "rwl",
    "sr2",
    "sraw",
    "srf",
    "srw",
    "sti",
    "x3f",
}
THUMBNAIL_DECODE_PATHS = {
    "libvips-still",
    "raw-preview",
    "raw-full",
    "image-prep",
    "ffmpeg-keyframe",
    "ffmpeg-heif",
}
THUMBNAIL_TIERS = (
    ("small", 256, 82),
    ("medium", 512, 85),
    ("large", 1024, 88),
)
UINT64_MASK = (1 << 64) - 1
XXH64_PRIME_1 = 11400714785074694791
XXH64_PRIME_2 = 14029467366897019727
XXH64_PRIME_3 = 1609587929392839161
XXH64_PRIME_4 = 9650029242287828579
XXH64_PRIME_5 = 2870177450012600261
DCT_COS_X = tuple(
    tuple(math.cos(((2 * x + 1) * u * math.pi) / 64) for x in range(32))
    for u in range(8)
)
DCT_COS_Y = tuple(
    tuple(math.cos(((2 * y + 1) * v * math.pi) / 64) for y in range(32))
    for v in range(8)
)
IMAGE_IDENTIFY_VOLATILE_LINE_PATTERNS = (
    (
        re.compile(r"^(?P<indent>\s*)Permissions: .*$"),
        "{indent}Permissions: <normalized>",
    ),
    (
        re.compile(r"^(?P<indent>\s*)date:(?P<field>create|modify|timestamp): .*$"),
        "{indent}date:{field}: <normalized>",
    ),
    (
        re.compile(r"^(?P<indent>\s*)Pixels per second: .*$"),
        "{indent}Pixels per second: <normalized>",
    ),
    (re.compile(r"^(?P<indent>\s*)User time: .*$"), "{indent}User time: <normalized>"),
    (
        re.compile(r"^(?P<indent>\s*)Elapsed time: .*$"),
        "{indent}Elapsed time: <normalized>",
    ),
    (
        re.compile(r"^(?P<indent>\s*)Version: ImageMagick .*$"),
        "{indent}Version: ImageMagick <normalized>",
    ),
)
EXIFTOOL_HOST_TIME_FIELDS = {"File:FileCreateDate"}


class FixtureRefreshError(Exception):
    pass


class ManifestValidationError(Exception):
    pass


@dataclass(frozen=True)
class ToolConfig:
    name: str
    fixture_dir: str
    command: tuple[str, ...]
    version_command: tuple[str, ...]
    parsed_json: bool
    kinds: frozenset[str]
    internal_version: str | None = None
    expected_output: bool = False
    sidecar_formats: frozenset[str] = frozenset()


@dataclass(frozen=True)
class ManifestItem:
    index: int
    item_id: str
    relative_path: str
    sha256: str
    byte_size: int
    kind: str
    format: str = ""
    perceptual_hash_state: str | None = None


@dataclass(frozen=True)
class RefreshResult:
    targets: int = 0
    written: int = 0
    refreshed: int = 0
    unchanged: int = 0
    skipped: int = 0
    planned: int = 0

    def with_delta(
        self,
        *,
        targets: int = 0,
        written: int = 0,
        refreshed: int = 0,
        unchanged: int = 0,
        skipped: int = 0,
        planned: int = 0,
    ) -> RefreshResult:
        return RefreshResult(
            targets=self.targets + targets,
            written=self.written + written,
            refreshed=self.refreshed + refreshed,
            unchanged=self.unchanged + unchanged,
            skipped=self.skipped + skipped,
            planned=self.planned + planned,
        )


TOOL_CONFIGS = {
    "exiftool": ToolConfig(
        name="exiftool",
        fixture_dir="exiftool",
        command=(
            "exiftool",
            "-json",
            "-a",
            "-G1:4",
            "-n",
            "--FileModifyDate",
            "--FileAccessDate",
            "--FileInodeChangeDate",
            "--FilePermissions",
            "--FileCreateDate",
            "{source}",
        ),
        version_command=("exiftool", "-ver"),
        parsed_json=True,
        kinds=frozenset({"image", "animated_image", "video"}),
        sidecar_formats=frozenset({"xmp"}),
    ),
    "ffprobe": ToolConfig(
        name="ffprobe",
        fixture_dir="ffprobe",
        command=(
            "ffprobe",
            "-v",
            "quiet",
            "-print_format",
            "json",
            "-show_format",
            "-show_streams",
            "{source}",
        ),
        version_command=("ffprobe", "-version"),
        parsed_json=True,
        kinds=frozenset({"video"}),
    ),
    "image-identify": ToolConfig(
        name="image-identify",
        fixture_dir="image-identify",
        command=("magick", "identify", "-verbose", "{source}"),
        version_command=("magick", "-version"),
        parsed_json=False,
        kinds=frozenset({"image", "animated_image"}),
    ),
    "fingerprints": ToolConfig(
        name="fingerprints",
        fixture_dir="fingerprints",
        command=("minnex-fingerprint-artifacts", "{source}"),
        version_command=(),
        parsed_json=True,
        kinds=frozenset({"image", "animated_image", "video"}),
        internal_version=INTERNAL_ARTIFACT_VERSIONS["fingerprints"],
        expected_output=True,
    ),
    "thumbnails": ToolConfig(
        name="thumbnails",
        fixture_dir="thumbnails",
        command=("minnex-thumbnail-artifacts", "{source}"),
        version_command=(),
        parsed_json=True,
        kinds=frozenset({"image", "animated_image", "video"}),
        internal_version=INTERNAL_ARTIFACT_VERSIONS["thumbnails"],
        expected_output=True,
    ),
}


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Refresh raw tool fixtures and expected Minnex artifacts from a materialized corpus manifest."
    )
    parser.add_argument(
        "--profile",
        choices=SUPPORTED_PROFILES,
        required=True,
        help="Corpus profile to refresh artifacts for.",
    )
    parser.add_argument(
        "--manifest",
        type=Path,
        help="Corpus manifest JSON. Defaults to testdata/manifests/<profile>.manifest.json.",
    )
    parser.add_argument(
        "--corpus-root",
        type=Path,
        default=DEFAULT_CORPUS_ROOT,
        help="Directory that contains materialized corpus profiles.",
    )
    parser.add_argument(
        "--fixture-root",
        type=Path,
        default=DEFAULT_FIXTURE_ROOT,
        help="Directory that receives raw testdata/fixtures/<tool>/<item_id>.<sha256>.json outputs.",
    )
    parser.add_argument(
        "--expected-root",
        type=Path,
        default=DEFAULT_EXPECTED_ROOT,
        help="Directory that receives expected Minnex testdata/expected/<stage>/<item_id>.<sha256>.json outputs.",
    )
    parser.add_argument(
        "--tool",
        action="append",
        choices=("all", *TOOL_CONFIGS.keys()),
        default=[],
        help="Output family to refresh. May be repeated. Defaults to all supported raw fixture and expected output families for each item kind.",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Validate the manifest and print planned artifact work without writing outputs.",
    )
    parser.add_argument(
        "--force",
        action="store_true",
        help="Regenerate outputs even when the existing artifact is already current.",
    )
    parser.add_argument(
        "--timeout",
        type=int,
        default=120,
        help="Per-tool invocation timeout in seconds.",
    )
    parser.add_argument(
        "--items-file",
        type=Path,
        help=(
            "JSON selection file with an item_ids array; only listed manifest "
            "items are refreshed. Used for representative expectation subsets "
            "such as the retrieval fingerprint selection."
        ),
    )
    return parser.parse_args()


def default_manifest(profile: str) -> Path:
    return DEFAULT_MANIFEST_ROOT / f"{profile}.manifest.json"


def env_flag_enabled(name: str) -> bool:
    return os.environ.get(name, "").strip().lower() in TRUE_ENV_VALUES


def is_json_integer(value: Any) -> TypeGuard[int]:
    return type(value) is int


def reject_json_constant(value: str) -> None:
    raise ManifestValidationError(f"Invalid JSON numeric constant: {value}")


def load_manifest(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload = json.load(handle, parse_constant=reject_json_constant)
    except OSError as exc:
        raise ManifestValidationError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise ManifestValidationError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise ManifestValidationError(f"{path} must contain a JSON object")
    return payload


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


def require_string(value: Any, label: str, errors: list[str]) -> str:
    if not isinstance(value, str) or not value.strip():
        errors.append(f"{label} must be a non-empty string")
        return ""
    return value


def require_positive_integer(value: Any, label: str, errors: list[str]) -> int:
    if not is_json_integer(value) or value <= 0:
        errors.append(f"{label} must be a positive integer")
        return 0
    return value


def require_non_negative_integer(value: Any, label: str, errors: list[str]) -> int:
    if not is_json_integer(value) or value < 0:
        errors.append(f"{label} must be a non-negative integer")
        return 0
    return value


def normalize_sha256(value: str, label: str, errors: list[str]) -> str:
    lowered = value.lower()
    if len(value) != 64 or any(char not in "0123456789abcdef" for char in lowered):
        errors.append(f"{label} must be lowercase SHA-256 hex")
        return ""
    if value != lowered:
        errors.append(f"{label} must be lowercase SHA-256 hex")
        return ""
    return lowered


def is_safe_relative_path(value: str) -> bool:
    if value.startswith("/") or "\\" in value:
        return False
    parts = value.split("/")
    return bool(parts) and all(part and part not in {".", ".."} for part in parts)


def resolve_under(root: Path, relative_path: str, label: str) -> Path:
    if not is_safe_relative_path(relative_path):
        raise ValueError(f"{label} must be a safe relative path")
    resolved_root = root.resolve()
    resolved_path = (resolved_root / relative_path).resolve()
    try:
        resolved_path.relative_to(resolved_root)
    except ValueError as exc:
        raise ValueError(f"{label} must stay under {resolved_root}") from exc
    return resolved_path


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(SHA256_CHUNK_SIZE), b""):
            digest.update(chunk)
    return digest.hexdigest()


def rotl64(value: int, bits: int) -> int:
    value &= UINT64_MASK
    return ((value << bits) | (value >> (64 - bits))) & UINT64_MASK


def xxh64_round(accumulator: int, lane: int) -> int:
    accumulator = (accumulator + lane * XXH64_PRIME_2) & UINT64_MASK
    accumulator = rotl64(accumulator, 31)
    return (accumulator * XXH64_PRIME_1) & UINT64_MASK


def xxh64_merge_round(accumulator: int, lane: int) -> int:
    accumulator ^= xxh64_round(0, lane)
    return (accumulator * XXH64_PRIME_1 + XXH64_PRIME_4) & UINT64_MASK


def xxh64_avalanche(value: int) -> int:
    value ^= value >> 33
    value = (value * XXH64_PRIME_2) & UINT64_MASK
    value ^= value >> 29
    value = (value * XXH64_PRIME_3) & UINT64_MASK
    value ^= value >> 32
    return value & UINT64_MASK


def xxh64_bytes(data: bytes, seed: int = 0) -> int:
    index = 0
    length = len(data)
    if length >= 32:
        v1 = (seed + XXH64_PRIME_1 + XXH64_PRIME_2) & UINT64_MASK
        v2 = (seed + XXH64_PRIME_2) & UINT64_MASK
        v3 = seed & UINT64_MASK
        v4 = (seed - XXH64_PRIME_1) & UINT64_MASK
        limit = length - 32
        while index <= limit:
            v1 = xxh64_round(v1, int.from_bytes(data[index : index + 8], "little"))
            index += 8
            v2 = xxh64_round(v2, int.from_bytes(data[index : index + 8], "little"))
            index += 8
            v3 = xxh64_round(v3, int.from_bytes(data[index : index + 8], "little"))
            index += 8
            v4 = xxh64_round(v4, int.from_bytes(data[index : index + 8], "little"))
            index += 8
        value = (
            rotl64(v1, 1) + rotl64(v2, 7) + rotl64(v3, 12) + rotl64(v4, 18)
        ) & UINT64_MASK
        value = xxh64_merge_round(value, v1)
        value = xxh64_merge_round(value, v2)
        value = xxh64_merge_round(value, v3)
        value = xxh64_merge_round(value, v4)
    else:
        value = (seed + XXH64_PRIME_5) & UINT64_MASK
    value = (value + length) & UINT64_MASK
    while index + 8 <= length:
        lane = xxh64_round(0, int.from_bytes(data[index : index + 8], "little"))
        value ^= lane
        value = (rotl64(value, 27) * XXH64_PRIME_1 + XXH64_PRIME_4) & UINT64_MASK
        index += 8
    if index + 4 <= length:
        value ^= int.from_bytes(data[index : index + 4], "little") * XXH64_PRIME_1
        value = (rotl64(value, 23) * XXH64_PRIME_2 + XXH64_PRIME_3) & UINT64_MASK
        index += 4
    while index < length:
        value ^= data[index] * XXH64_PRIME_5
        value = (rotl64(value, 11) * XXH64_PRIME_1) & UINT64_MASK
        index += 1
    return xxh64_avalanche(value)


@dataclass
class Xxh64State:
    seed: int = 0
    total_length: int = 0
    buffer: bytes = b""

    def __post_init__(self) -> None:
        self.v1 = (self.seed + XXH64_PRIME_1 + XXH64_PRIME_2) & UINT64_MASK
        self.v2 = (self.seed + XXH64_PRIME_2) & UINT64_MASK
        self.v3 = self.seed & UINT64_MASK
        self.v4 = (self.seed - XXH64_PRIME_1) & UINT64_MASK

    def update(self, chunk: bytes) -> None:
        if not chunk:
            return
        self.total_length += len(chunk)
        data = self.buffer + chunk
        index = 0
        if len(data) >= 32:
            limit = len(data) - 32
            while index <= limit:
                self.v1 = xxh64_round(
                    self.v1, int.from_bytes(data[index : index + 8], "little")
                )
                index += 8
                self.v2 = xxh64_round(
                    self.v2, int.from_bytes(data[index : index + 8], "little")
                )
                index += 8
                self.v3 = xxh64_round(
                    self.v3, int.from_bytes(data[index : index + 8], "little")
                )
                index += 8
                self.v4 = xxh64_round(
                    self.v4, int.from_bytes(data[index : index + 8], "little")
                )
                index += 8
        self.buffer = data[index:]

    def intdigest(self) -> int:
        if self.total_length >= 32:
            value = (
                rotl64(self.v1, 1)
                + rotl64(self.v2, 7)
                + rotl64(self.v3, 12)
                + rotl64(self.v4, 18)
            ) & UINT64_MASK
            value = xxh64_merge_round(value, self.v1)
            value = xxh64_merge_round(value, self.v2)
            value = xxh64_merge_round(value, self.v3)
            value = xxh64_merge_round(value, self.v4)
        else:
            value = (self.seed + XXH64_PRIME_5) & UINT64_MASK
        value = (value + self.total_length) & UINT64_MASK
        index = 0
        while index + 8 <= len(self.buffer):
            lane = xxh64_round(
                0, int.from_bytes(self.buffer[index : index + 8], "little")
            )
            value ^= lane
            value = (rotl64(value, 27) * XXH64_PRIME_1 + XXH64_PRIME_4) & UINT64_MASK
            index += 8
        if index + 4 <= len(self.buffer):
            value ^= (
                int.from_bytes(self.buffer[index : index + 4], "little") * XXH64_PRIME_1
            )
            value = (rotl64(value, 23) * XXH64_PRIME_2 + XXH64_PRIME_3) & UINT64_MASK
            index += 4
        while index < len(self.buffer):
            value ^= self.buffer[index] * XXH64_PRIME_5
            value = (rotl64(value, 11) * XXH64_PRIME_1) & UINT64_MASK
            index += 1
        return xxh64_avalanche(value)


def file_content_hashes(path: Path) -> tuple[str, int, int]:
    sha256_digest = hashlib.sha256()
    xxh64_state = Xxh64State()
    byte_count = 0
    with path.open("rb") as handle:
        while chunk := handle.read(SHA256_CHUNK_SIZE):
            sha256_digest.update(chunk)
            xxh64_state.update(chunk)
            byte_count += len(chunk)
    return sha256_digest.hexdigest(), byte_count, xxh64_state.intdigest()


def signed_uint64(value: int) -> int:
    return value - (1 << 64) if value >= (1 << 63) else value


def verify_source_file(path: Path, item: ManifestItem) -> None:
    if not path.is_file():
        raise FileNotFoundError(
            f"items[{item.index}] source file does not exist: {path}"
        )
    actual_byte_size = path.stat().st_size
    if actual_byte_size != item.byte_size:
        raise ValueError(
            f"items[{item.index}] source byte-size mismatch for {path}: "
            f"expected {item.byte_size}, actual {actual_byte_size}"
        )
    actual_sha256 = sha256_file(path)
    if actual_sha256 != item.sha256:
        raise ValueError(
            f"items[{item.index}] source SHA-256 mismatch for {path}: expected {item.sha256}, actual {actual_sha256}"
        )


def run_bytes_command(
    command: list[str], *, cwd: Path, timeout: int, input_bytes: bytes | None = None
) -> bytes:
    missing_executable = command_executable_missing(command)
    if missing_executable:
        raise FixtureRefreshError(
            f"artifact helper is unavailable: {missing_executable}"
        )
    result = subprocess.run(
        resolved_command(command),
        check=False,
        input=input_bytes,
        capture_output=True,
        timeout=timeout,
        env=stable_tool_environment(),
        cwd=str(cwd),
    )
    if result.returncode != 0:
        detail = (
            result.stderr.decode("utf-8", errors="replace").strip()
            or f"exit code {result.returncode}"
        )
        raise FixtureRefreshError(
            f"artifact helper failed ({' '.join(command)}): {detail}"
        )
    return result.stdout


def heif_source(item: ManifestItem, corpus_dir: Path | None) -> Path | None:
    return corpus_dir / item.relative_path if corpus_dir is not None else None


def thumbnail_decode_expectation(
    item: ManifestItem, corpus_dir: Path | None = None
) -> tuple[str, dict[str, Any]]:
    if item.kind == "video":
        return "ffmpeg-keyframe", {"fixture_backend": "ffmpeg", "seek_seconds": 1}
    item_format = item.format.lower()
    if item_format in media_tools.HEIF_FORMATS:
        decode_path = media_tools.heif_decode_path(
            heif_source(item, corpus_dir), item_format
        )
        if decode_path == "ffmpeg-heif":
            return decode_path, {"fixture_backend": "ffmpeg", "frame": "primary"}
        return decode_path, {"fixture_backend": "imagemagick", "frame": "first"}
    if item_format in FINGERPRINT_RAW_FORMATS:
        return "raw-preview", {"fixture_backend": "imagemagick", "frame": "first"}
    if item_format in FINGERPRINT_FAST_STILL_FORMATS:
        return "libvips-still", {"fixture_backend": "imagemagick", "frame": "first"}
    return "image-prep", {"fixture_backend": "imagemagick", "frame": "first"}


def find_dcraw_emu() -> str | None:
    bundled = ROOT / "build" / "local-sidecar" / "tools" / (
        "dcraw_emu.exe" if os.name == "nt" else "dcraw_emu"
    )
    if bundled.is_file():
        return str(bundled)
    return shutil.which("dcraw_emu")


def parse_ari_header(source_path: Path) -> dict[str, Any]:
    raw = source_path.read_bytes()[:4096]
    if len(raw) < 256 or raw[:4] != b"ARRI":
        raise FixtureRefreshError(f"{source_path} is not a valid ARRIRAW v3 file")
    if raw[4:8] == b"\x12\x34\x56\x78":
        endian = "<"
        little_endian = True
    elif raw[4:8] == b"\x78\x56\x34\x12":
        endian = ">"
        little_endian = False
    else:
        raise FixtureRefreshError(f"{source_path} has an unrecognized ARRIRAW byte-order marker")
    header_size, version = struct.unpack(f"{endian}II", raw[0x08:0x10])
    if version != 3 or header_size < 256:
        raise FixtureRefreshError(f"{source_path} has unsupported ARRIRAW header version {version}")
    width, height = struct.unpack(f"{endian}II", raw[0x14:0x1C])
    raw_offset, raw_size = struct.unpack(f"{endian}II", raw[0x44:0x4C])
    image_offset = header_size if raw_offset == 0 else raw_offset
    expected_packed = (width * height * 3) // 2
    image_size = expected_packed if raw_size == 0 else raw_size
    r_gain, g_gain, b_gain = struct.unpack(f"{endian}fff", raw[0x64:0x70])
    r_gain = r_gain if (math.isfinite(r_gain) and 0.25 <= r_gain <= 4.0) else 1.0
    g_gain = g_gain if (math.isfinite(g_gain) and 0.25 <= g_gain <= 4.0) else 1.0
    b_gain = b_gain if (math.isfinite(b_gain) and 0.25 <= b_gain <= 4.0) else 1.0
    raw_black = struct.unpack(f"{endian}I", raw[0x78:0x7C])[0]
    black_level = raw_black if raw_black <= 1024 else 256
    fourcc = raw[0x13C:0x140]
    pattern = (
        bytes(reversed(fourcc)).decode("ascii", errors="replace")
        if little_endian
        else fourcc.decode("ascii", errors="replace")
    )
    if pattern not in {"RGGB", "GRBG", "GBRG", "BGGR"}:
        pattern = "BGGR"
    model = (
        raw[0x2F8:0x338].split(b"\x00", 1)[0].decode("ascii", errors="ignore").strip()
        if len(raw) > 0x2F8
        else ""
    )
    firmware = (
        raw[0x2E0:0x2F8].split(b"\x00", 1)[0].decode("ascii", errors="ignore").strip()
        if len(raw) > 0x2E0
        else ""
    )
    raw_iso = struct.unpack(f"{endian}I", raw[0x7F8:0x7FC])[0] if len(raw) >= 0x7FC else 0
    iso = raw_iso if 50 <= raw_iso <= 204800 else None
    return {
        "little_endian": little_endian,
        "header_size": header_size,
        "width": width,
        "height": height,
        "image_offset": image_offset,
        "image_size": image_size,
        "black_level": black_level,
        "gains": (r_gain, g_gain, b_gain),
        "bayer": pattern,
        "make": "ARRI",
        "model": model or None,
        "firmware": firmware or None,
        "iso": iso,
    }


def unpack_ari_row(row_bytes: bytes, width: int, little_endian: bool) -> list[int]:
    pixels = [0] * width
    src = 0
    if little_endian:
        for x in range(0, width - 1, 2):
            b0 = row_bytes[src]
            b1 = row_bytes[src + 1]
            b2 = row_bytes[src + 2]
            src += 3
            pixels[x] = b0 | ((b1 & 0x0F) << 8)
            pixels[x + 1] = (b1 >> 4) | (b2 << 4)
    else:
        for x in range(0, width - 1, 2):
            b0 = row_bytes[src]
            b1 = row_bytes[src + 1]
            b2 = row_bytes[src + 2]
            src += 3
            pixels[x] = (b0 << 4) | (b1 >> 4)
            pixels[x + 1] = ((b1 & 0x0F) << 8) | b2
    return pixels


def _linear_to_srgb_byte(val: float) -> int:
    c = 0.0 if val <= 0.0 else (1.0 if val >= 1.0 else val)
    s = 12.92 * c if c <= 0.0031308 else (1.055 * (c ** (1.0 / 2.4)) - 0.055)
    return max(0, min(255, int(s * 255.0 + 0.5)))


def raw_ari_full_png(
    source_path: Path, corpus_dir: Path, timeout: int
) -> tuple[bytes, dict[str, Any]]:
    hdr = parse_ari_header(source_path)
    width = hdr["width"]
    height = hdr["height"]
    row_bytes = (width * 3) // 2
    half_w = width // 2
    half_h = height // 2
    quad_step = max(1, (max(half_w, half_h) + 511) // 512)
    out_w = max(1, (half_w + quad_step - 1) // quad_step)
    out_h = max(1, (half_h + quad_step - 1) // quad_step)
    little_endian = hdr["little_endian"]
    black = hdr["black_level"]
    r_gain, g_gain, b_gain = hdr["gains"]
    bayer = hdr["bayer"]

    with source_path.open("rb") as fh:
        samples: list[int] = []
        row_step = max(2, (height // 32) & ~1)
        col_step = max(2, (width // 64) & ~1)
        for y in range(0, height, row_step):
            fh.seek(hdr["image_offset"] + y * row_bytes)
            p = unpack_ari_row(fh.read(row_bytes), width, little_endian)
            for x in range(0, width, col_step):
                samples.append(p[x])
        samples.sort()
        p99 = samples[min(len(samples) - 1, int(len(samples) * 0.99))] if samples else 1024
        exposure = 1.0 / max(p99 - black, 64)

        rgb = bytearray(out_w * out_h * 3)
        pos = 0
        for oy in range(out_h):
            sy = min(height - 2, oy * quad_step * 2)
            fh.seek(hdr["image_offset"] + sy * row_bytes)
            p0 = unpack_ari_row(fh.read(row_bytes), width, little_endian)
            p1 = unpack_ari_row(fh.read(row_bytes), width, little_endian)
            for ox in range(out_w):
                sx = min(width - 2, ox * quad_step * 2)
                a, b, c, d = p0[sx], p0[sx + 1], p1[sx], p1[sx + 1]
                if bayer == "RGGB":
                    rr, rg, rb = a, (b + c) * 0.5, d
                elif bayer == "GRBG":
                    rr, rg, rb = b, (a + d) * 0.5, c
                elif bayer == "GBRG":
                    rr, rg, rb = c, (a + d) * 0.5, b
                else:
                    rr, rg, rb = d, (b + c) * 0.5, a
                r = max(0.0, rr - black) * r_gain * exposure
                g = max(0.0, rg - black) * g_gain * exposure
                bl = max(0.0, rb - black) * b_gain * exposure
                sr = 1.617523 * r - 0.537287 * g - 0.080237 * bl
                sg = -0.070573 * r + 1.334613 * g - 0.264040 * bl
                sb = -0.021102 * r - 0.226954 * g + 1.248056 * bl
                rgb[pos] = _linear_to_srgb_byte(sr)
                rgb[pos + 1] = _linear_to_srgb_byte(sg)
                rgb[pos + 2] = _linear_to_srgb_byte(sb)
                pos += 3

    ppm = f"P6\n{out_w} {out_h}\n255\n".encode("ascii") + bytes(rgb)
    png_bytes = run_bytes_command(
        ["magick", "ppm:-", "png:-"],
        cwd=corpus_dir,
        timeout=timeout,
        input_bytes=ppm,
    )
    return png_bytes, {"fixture_backend": "ari-native", "frame": "primary"}


def raw_libraw_full_png(
    source_path: Path, corpus_dir: Path, timeout: int
) -> tuple[bytes, dict[str, Any]]:
    dcraw_emu = find_dcraw_emu()
    if dcraw_emu is None:
        raise FixtureRefreshError("dcraw_emu is unavailable for full RAW fingerprint capture")
    with tempfile.TemporaryDirectory(prefix="minnex-fp-libraw-") as tmp_dir:
        out_ppm = Path(tmp_dir) / "decoded.ppm"
        for flags in (["-h", "-w", "-Z", str(out_ppm)], ["-w", "-Z", str(out_ppm)], ["-Z", str(out_ppm)]):
            out_ppm.unlink(missing_ok=True)
            result = subprocess.run(
                [dcraw_emu, *flags, str(source_path)],
                check=False,
                capture_output=True,
                timeout=timeout,
                env=stable_tool_environment(),
            )
            if result.returncode == 0 and out_ppm.is_file() and out_ppm.stat().st_size > 0:
                png_bytes = run_bytes_command(
                    ["magick", str(out_ppm), "png:-"],
                    cwd=corpus_dir,
                    timeout=timeout,
                )
                return png_bytes, {"fixture_backend": "libraw-dcraw-emu", "frame": "full"}
        raise FixtureRefreshError(f"dcraw_emu could not decode RAW {source_path.name}")


def raw_eip_frame_png(
    source_path: Path, corpus_dir: Path, timeout: int
) -> tuple[bytes, str, dict[str, Any]]:
    with zipfile.ZipFile(source_path, "r") as archive:
        inner_member = None
        for member in archive.namelist():
            if member.endswith("/") or ".." in Path(member).parts:
                continue
            ext = Path(member).suffix.lstrip(".").lower()
            if ext in FINGERPRINT_RAW_FORMATS and ext != "eip":
                inner_member = (member, ext)
                break
        if inner_member is None:
            raise FixtureRefreshError(f"EIP archive {source_path.name} contains no supported RAW entry")
        member_name, inner_ext = inner_member
        with tempfile.TemporaryDirectory(prefix="minnex-fp-eip-") as tmp_dir:
            extracted = Path(tmp_dir) / f"inner.{inner_ext}"
            extracted.write_bytes(archive.read(member_name))
            if inner_ext == "ari":
                png_bytes, source_info = raw_ari_full_png(extracted, corpus_dir, timeout)
                return png_bytes, "raw-full", source_info
            try:
                jpeg_bytes = run_bytes_command(
                    ["exiftool", "-b", "-PreviewImage", str(extracted)],
                    cwd=corpus_dir,
                    timeout=timeout,
                )
                if jpeg_bytes:
                    png_bytes = run_bytes_command(
                        ["magick", "jpg:-", "png:-"],
                        cwd=corpus_dir,
                        timeout=timeout,
                        input_bytes=jpeg_bytes,
                    )
                    return png_bytes, "raw-preview", {"fixture_backend": "exiftool-preview", "frame": "PreviewImage"}
            except FixtureRefreshError:
                pass
            png_bytes, source_info = raw_libraw_full_png(extracted, corpus_dir, timeout)
            return png_bytes, "raw-full", source_info


def raw_embedded_preview_png(
    item: ManifestItem, corpus_dir: Path, timeout: int
) -> tuple[bytes, dict[str, Any]]:
    jpeg_bytes = run_bytes_command(
        ["exiftool", "-b", "-PreviewImage", item.relative_path],
        cwd=corpus_dir,
        timeout=timeout,
    )
    if not jpeg_bytes:
        raise FixtureRefreshError(
            f"exiftool returned no embedded PreviewImage for {item.item_id}"
        )
    png_bytes = run_bytes_command(
        ["magick", "jpg:-", "png:-"],
        cwd=corpus_dir,
        timeout=timeout,
        input_bytes=jpeg_bytes,
    )
    return png_bytes, {"fixture_backend": "exiftool-preview", "frame": "PreviewImage"}


def decoded_frame_png(
    item: ManifestItem, corpus_dir: Path, timeout: int
) -> tuple[bytes | None, str, dict[str, Any]]:
    if item.kind != "video":
        decode_path, decode_source = thumbnail_decode_expectation(item, corpus_dir)
        item_format = item.format.lower()
        if item_format == "ari":
            ari_path = resolve_under(
                corpus_dir, item.relative_path, f"items[{item.index}].relative_path"
            )
            png_bytes, source_info = raw_ari_full_png(ari_path, corpus_dir, timeout)
            return png_bytes, "raw-full", source_info
        if item_format == "eip":
            eip_path = resolve_under(
                corpus_dir, item.relative_path, f"items[{item.index}].relative_path"
            )
            return raw_eip_frame_png(eip_path, corpus_dir, timeout)
        if item_format == "ora":
            ora_path = resolve_under(
                corpus_dir, item.relative_path, f"items[{item.index}].relative_path"
            )
            with zipfile.ZipFile(ora_path, "r") as archive:
                for member in ("mergedimage.png", "Thumbnails/thumbnail.png"):
                    if member in archive.namelist():
                        return (
                            archive.read(member),
                            decode_path,
                            {"fixture_backend": "openraster-merged-png", "frame": member},
                        )
            raise FixtureRefreshError(
                f"OpenRaster archive {item.item_id} does not contain mergedimage.png"
            )
        if item_format in FINGERPRINT_FFMPEG_STILL_FORMATS:
            command = [
                "ffmpeg",
                "-v",
                "error",
                "-threads",
                "1",
                "-i",
                item.relative_path,
                "-frames:v",
                "1",
            ]
            if item_format == "exr":
                command.extend(
                    [
                        "-vf",
                        "format=gbrpf32le,colorspace=iall=bt709:itrc=linear:all=bt709:trc=srgb,format=rgb24",
                    ]
                )
            command.extend(
                [
                    "-f",
                    "image2pipe",
                    "-vcodec",
                    "png",
                    "-",
                ]
            )
            return (
                run_bytes_command(command, cwd=corpus_dir, timeout=timeout),
                decode_path,
                {"fixture_backend": "ffmpeg", "frame": "primary"},
            )
        if decode_path != "ffmpeg-heif":
            return None, decode_path, decode_source
        # ffmpeg assembles a HEIC tile grid and turns it upright; ImageMagick reads the PNG.
        command = [
            "ffmpeg",
            "-v",
            "error",
            "-threads",
            "1",
            "-i",
            item.relative_path,
            "-frames:v",
            "1",
            "-f",
            "image2pipe",
            "-vcodec",
            "png",
            "-",
        ]
        return (
            run_bytes_command(command, cwd=corpus_dir, timeout=timeout),
            decode_path,
            decode_source,
        )
    command = [
        "ffmpeg",
        "-v",
        "error",
        "-threads",
        "1",
        "-ss",
        "1",
        "-i",
        item.relative_path,
        "-frames:v",
        "1",
        "-f",
        "image2pipe",
        "-vcodec",
        "png",
        "-",
    ]
    try:
        frame = run_bytes_command(command, cwd=corpus_dir, timeout=timeout)
    except FixtureRefreshError:
        fallback_command = [
            "ffmpeg",
            "-v",
            "error",
            "-threads",
            "1",
            "-ss",
            "0",
            "-i",
            item.relative_path,
            "-frames:v",
            "1",
            "-f",
            "image2pipe",
            "-vcodec",
            "png",
            "-",
        ]
        frame = run_bytes_command(fallback_command, cwd=corpus_dir, timeout=timeout)
        return (
            frame,
            "ffmpeg-keyframe",
            {
                "fixture_backend": "ffmpeg",
                "seek_seconds": 0,
                "fallback_from_seconds": 1,
            },
        )
    return frame, "ffmpeg-keyframe", {"fixture_backend": "ffmpeg", "seek_seconds": 1}


def magick_input(
    item: ManifestItem, frame_png: bytes | None
) -> tuple[list[str], bytes | None]:
    if frame_png is not None:
        return ["png:-"], frame_png
    if item.format.lower() == "dcm":
        return [f"dcm:{item.relative_path}[0]"], None
    return [f"{item.relative_path}[0]"], None


def decoded_dimensions(
    item: ManifestItem, corpus_dir: Path, timeout: int, frame_png: bytes | None
) -> tuple[int, int]:
    source_args, input_bytes = magick_input(item, frame_png)
    output = run_bytes_command(
        ["magick", *source_args, "-auto-orient", "-format", "%w %h", "info:"],
        cwd=corpus_dir,
        timeout=timeout,
        input_bytes=input_bytes,
    )
    parts = output.decode("utf-8", errors="strict").strip().split()
    if len(parts) != 2:
        raise FixtureRefreshError(
            f"unable to parse decoded dimensions for {item.item_id}: {output!r}"
        )
    return int(parts[0]), int(parts[1])


def grayscale_pixels(
    item: ManifestItem,
    corpus_dir: Path,
    timeout: int,
    frame_png: bytes | None,
    width: int,
    height: int,
) -> list[int]:
    source_args, input_bytes = magick_input(item, frame_png)
    raw = run_bytes_command(
        [
            "magick",
            *source_args,
            "-auto-orient",
            "-colorspace",
            "sRGB",
            "-colorspace",
            "Gray",
            "-filter",
            "Triangle",
            "-resize",
            f"{width}x{height}!",
            "-depth",
            "8",
            "gray:-",
        ],
        cwd=corpus_dir,
        timeout=timeout,
        input_bytes=input_bytes,
    )
    expected_length = width * height
    if len(raw) != expected_length:
        raise FixtureRefreshError(
            f"expected {expected_length} grayscale bytes for {item.item_id}, got {len(raw)}"
        )
    return list(raw)


def dhash_hex(pixels: list[int]) -> str:
    if len(pixels) != 9 * 8:
        raise ValueError("dHash requires 9x8 grayscale pixels")
    value = 0
    for row in range(8):
        for col in range(8):
            if pixels[row * 9 + col] > pixels[row * 9 + col + 1]:
                value |= 1 << (63 - (row * 8 + col))
    return f"{value:016x}"


def dct_coefficient(pixels: list[int], u: int, v: int) -> float:
    total = 0.0
    for y in range(32):
        for x in range(32):
            total += pixels[y * 32 + x] * DCT_COS_X[u][x] * DCT_COS_Y[v][y]
    cu = 1 / math.sqrt(2) if u == 0 else 1.0
    cv = 1 / math.sqrt(2) if v == 0 else 1.0
    return 0.25 * cu * cv * total


def median(values: list[float]) -> float:
    sorted_values = sorted(values)
    middle = len(sorted_values) // 2
    if len(sorted_values) % 2:
        return sorted_values[middle]
    return (sorted_values[middle - 1] + sorted_values[middle]) / 2


def phash_hex(pixels: list[int]) -> str:
    if len(pixels) != 32 * 32:
        raise ValueError("pHash requires 32x32 grayscale pixels")
    coefficients = [dct_coefficient(pixels, u, v) for v in range(8) for u in range(8)]
    threshold = median(coefficients[1:])
    value = 0
    for index, coefficient in enumerate(coefficients):
        if coefficient > threshold:
            value |= 1 << (63 - index)
    return f"{value:016x}"


def hash_segments(dhash: str) -> list[dict[str, int | str]]:
    value = int(dhash, 16)
    return [
        {
            "index": index,
            "hex": f"{(value >> shift) & 0xFFFF:04x}",
            "value": (value >> shift) & 0xFFFF,
        }
        for index, shift in enumerate((48, 32, 16, 0))
    ]


def scaled_dimensions(width: int, height: int, max_dimension: int) -> tuple[int, int]:
    longest = max(width, height)
    if longest <= max_dimension:
        return width, height
    scale = max_dimension / longest
    return max(1, round(width * scale)), max(1, round(height * scale))


def command_executable_missing(command: list[str] | tuple[str, ...]) -> str | None:
    return media_tools.command_executable_missing(command)


def command_executable_path(command: list[str] | tuple[str, ...]) -> str | None:
    return media_tools.command_executable_path(command)


def resolved_command(command: list[str] | tuple[str, ...]) -> list[str]:
    return media_tools.resolved_command(command)


def stable_tool_environment(tool: ToolConfig | None = None) -> dict[str, str]:
    return media_tools.stable_tool_environment(
        magick_precision=tool is not None and tool.name == "image-identify"
    )


def tool_install_hint(tool: ToolConfig) -> str:
    tool_name = "magick" if tool.name == "image-identify" else tool.name
    status = media_tools.tool_status(tool_name)
    command = status.install.get(media_tools.platform_install_key())
    return command if command is not None else f"Install {tool.name}."


def captured_at_timestamp() -> str:
    return datetime.now(UTC).replace(microsecond=0).isoformat().replace("+00:00", "Z")


def validate_manifest_item(
    item: Any, index: int, errors: list[str]
) -> ManifestItem | None:
    label = f"items[{index}]"
    item_map = require_mapping(item, label, errors)
    if not item_map:
        return None

    if item_map.get("media_class") == "derived_real":
        conversion = item_map.get("conversion")
        if isinstance(conversion, dict) and conversion.get("available") is False:
            return None

    item_id = require_string(item_map.get("id"), f"{label}.id", errors)
    if item_id and not ITEM_ID_RE.fullmatch(item_id):
        errors.append(
            f"{label}.id must contain only lowercase letters, digits, hyphen, and underscore"
        )

    relative_path = require_string(
        item_map.get("relative_path"), f"{label}.relative_path", errors
    )
    if relative_path and not is_safe_relative_path(relative_path):
        errors.append(f"{label}.relative_path must be a safe relative path")

    kind = require_string(item_map.get("kind"), f"{label}.kind", errors)
    if kind and kind not in SUPPORTED_KINDS:
        errors.append(f"{label}.kind must be one of {sorted(SUPPORTED_KINDS)}")

    sha256 = normalize_sha256(
        require_string(item_map.get("sha256"), f"{label}.sha256", errors),
        f"{label}.sha256",
        errors,
    )
    if item_map.get("media_class") == "negative":
        byte_size = require_non_negative_integer(
            item_map.get("byte_size"), f"{label}.byte_size", errors
        )
    else:
        byte_size = require_positive_integer(
            item_map.get("byte_size"), f"{label}.byte_size", errors
        )
    item_format = item_map.get("format")
    perceptual_hash_state = None
    expected = item_map.get("expected")
    if isinstance(expected, dict):
        capabilities = expected.get("capabilities")
        if isinstance(capabilities, dict):
            perceptual_capability = capabilities.get("perceptual_hash")
            if isinstance(perceptual_capability, dict) and isinstance(
                perceptual_capability.get("state"), str
            ):
                perceptual_hash_state = perceptual_capability["state"]
    return ManifestItem(
        index=index,
        item_id=item_id,
        relative_path=relative_path,
        sha256=sha256,
        byte_size=byte_size,
        kind=kind,
        format=item_format if isinstance(item_format, str) else "",
        perceptual_hash_state=perceptual_hash_state,
    )


def validate_manifest(
    payload: dict[str, Any], profile: str
) -> tuple[list[ManifestItem], list[str]]:
    errors: list[str] = []
    schema_version = payload.get("schema_version")
    if not is_json_integer(schema_version) or schema_version != 1:
        errors.append("schema_version must be 1")

    corpus_id = payload.get("corpus_id")
    if corpus_id is not None and corpus_id != profile:
        errors.append(f"corpus_id must match --profile {profile}")

    raw_items = require_list(payload.get("items"), "items", errors)
    items: list[ManifestItem] = []
    ids_seen: dict[str, int] = {}
    paths_seen: dict[str, int] = {}
    paths_seen_casefold: dict[str, tuple[int, str]] = {}
    for index, raw_item in enumerate(raw_items):
        item = validate_manifest_item(raw_item, index, errors)
        if item is None:
            continue
        if item.item_id:
            previous = ids_seen.get(item.item_id)
            if previous is not None:
                errors.append(
                    f"items[{index}].id duplicates items[{previous}].id {item.item_id}"
                )
            else:
                ids_seen[item.item_id] = index
        if item.relative_path:
            previous_path = paths_seen.get(item.relative_path)
            if previous_path is not None:
                errors.append(
                    f"items[{index}].relative_path duplicates items[{previous_path}].relative_path {item.relative_path}"
                )
            else:
                paths_seen[item.relative_path] = index
            casefolded = item.relative_path.casefold()
            previous_casefold = paths_seen_casefold.get(casefolded)
            if (
                previous_casefold is not None
                and previous_casefold[1] != item.relative_path
            ):
                errors.append(
                    f"items[{index}].relative_path case-insensitive collision with "
                    f"items[{previous_casefold[0]}].relative_path {previous_casefold[1]}"
                )
            elif previous_casefold is None:
                paths_seen_casefold[casefolded] = (index, item.relative_path)
        items.append(item)
    return items, errors


def selected_tools(tool_args: list[str]) -> list[ToolConfig]:
    if not tool_args or "all" in tool_args:
        return [TOOL_CONFIGS[name] for name in TOOL_CONFIGS]
    unique: list[ToolConfig] = []
    seen: set[str] = set()
    for name in tool_args:
        if name not in seen:
            seen.add(name)
            unique.append(TOOL_CONFIGS[name])
    return unique


def tools_for_item(item: ManifestItem, tools: list[ToolConfig]) -> list[ToolConfig]:
    return [
        tool
        for tool in tools
        if item.kind in tool.kinds
        or (item.kind == "sidecar" and item.format in tool.sidecar_formats)
    ]


def required_media_tools_for_refresh(tools: list[ToolConfig]) -> list[str]:
    names: list[str] = []
    for tool in tools:
        if tool.name == "exiftool":
            names.append("exiftool")
        elif tool.name == "ffprobe":
            names.append("ffprobe")
        elif tool.name == "image-identify":
            names.append("magick")
        elif tool.name in {"fingerprints", "thumbnails"}:
            names.extend(("ffmpeg", "magick"))
    return media_tools.unique_tool_names(names)


def fixture_path(fixture_root: Path, tool: ToolConfig, item: ManifestItem) -> Path:
    return fixture_root / tool.fixture_dir / f"{item.item_id}.{item.sha256}.json"


def artifact_path(
    fixture_root: Path, expected_root: Path, tool: ToolConfig, item: ManifestItem
) -> Path:
    root = expected_root if tool.expected_output else fixture_root
    return fixture_path(root, tool, item)


def path_contains(parent: Path, child: Path) -> bool:
    try:
        child.relative_to(parent)
    except ValueError:
        return False
    return True


def validate_output_roots(fixture_root: Path, expected_root: Path) -> None:
    if fixture_root == expected_root:
        raise ValueError(
            "--fixture-root and --expected-root must be separate directories"
        )
    if path_contains(fixture_root, expected_root) or path_contains(
        expected_root, fixture_root
    ):
        raise ValueError(
            "--fixture-root and --expected-root must not be nested inside each other"
        )


def expanded_command(tool: ToolConfig, item: ManifestItem) -> list[str]:
    return [arg.replace("{source}", item.relative_path) for arg in tool.command]


def fixture_payload(path: Path) -> dict[str, Any] | None:
    if not path.is_file():
        return None
    try:
        payload = load_manifest(path)
    except ManifestValidationError:
        return None
    return payload


def internal_artifact_valid(
    tool: ToolConfig, payload: dict[str, Any], item: ManifestItem
) -> bool:
    artifact = payload.get("parsed_json")
    if not isinstance(artifact, dict):
        return False
    if not internal_artifact_stdout_matches_artifact(payload, artifact):
        return False
    tool_version = payload.get("tool_version")
    if not isinstance(tool_version, str):
        return False
    try:
        tool_version_dependencies = internal_dependency_versions_from_tool_version(
            tool, tool_version
        )
    except FixtureRefreshError:
        return False
    if artifact.get("artifact_version") != tool.internal_version:
        return False
    if artifact.get("generator_dependencies") != tool_version_dependencies:
        return False
    artifact_source = artifact.get("source")
    if not isinstance(artifact_source, dict):
        return False
    if (
        artifact_source.get("item_id") != item.item_id
        or artifact_source.get("sha256") != item.sha256
    ):
        return False
    if tool.name == "fingerprints":
        return fingerprint_artifact_valid(artifact, item)
    if tool.name == "thumbnails":
        return thumbnail_artifact_valid(artifact, item)
    return True


def internal_artifact_stdout_matches_artifact(
    payload: dict[str, Any], artifact: dict[str, Any]
) -> bool:
    stdout = payload.get("stdout")
    if not isinstance(stdout, str):
        return False
    try:
        stdout_json = json.loads(stdout, parse_constant=reject_json_constant)
    except (json.JSONDecodeError, ManifestValidationError):
        return False
    return stdout_json == artifact


def internal_dependency_versions_valid(value: Any) -> TypeGuard[dict[str, str]]:
    return (
        isinstance(value, dict)
        and set(value) == set(INTERNAL_ARTIFACT_DEPENDENCIES)
        and all(
            isinstance(dependency_version, str) and bool(dependency_version)
            for dependency_version in value.values()
        )
    )


FINGERPRINT_ARTIFACT_CLASSES = {
    "embedded_preview",
    "none",
    "rendered_proxy",
    "source_decode",
    "video_keyframe",
}
FINGERPRINT_EXPECTED_WARNINGS = {
    "zero_byte_file",
    "undecodable_media",
    "keyframe_unavailable",
    "decode_fallback",
    "decode_assertion_blocked",
}


def fingerprint_artifact_valid(artifact: dict[str, Any], item: ManifestItem) -> bool:
    if artifact.get("content_hash_hex") != item.sha256:
        return False
    if artifact.get("bytes_hashed") != item.byte_size:
        return False
    if artifact.get("hash_status") not in {"complete", "content_only"}:
        return False
    if not isinstance(artifact.get("fast_hash_xxh64_hex"), str) or not re.fullmatch(
        r"[0-9a-f]{16}", artifact["fast_hash_xxh64_hex"]
    ):
        return False
    if not is_json_integer(artifact.get("fast_hash_xxh64_signed")):
        return False
    read_evidence = artifact.get("read_evidence")
    if (
        not isinstance(read_evidence, dict)
        or read_evidence.get("bytes_hashed") != item.byte_size
        or read_evidence.get("source_size") != item.byte_size
        or read_evidence.get("matches_source_size") is not True
        or read_evidence.get("read_status") != "complete"
    ):
        return False
    expected_warnings = artifact.get("expected_warnings")
    if (
        not isinstance(expected_warnings, list)
        or len(expected_warnings) != len(set(expected_warnings))
        or not set(expected_warnings) <= FINGERPRINT_EXPECTED_WARNINGS
    ):
        return False
    artifact_class = artifact.get("perceptual_input_artifact_class")
    if artifact_class not in FINGERPRINT_ARTIFACT_CLASSES:
        return False
    if item.perceptual_hash_state in {"blocked", "not_applicable"} and (
        artifact.get("hash_status") != "content_only"
        or expected_warnings != ["decode_assertion_blocked"]
    ):
        return False
    if (
        item.perceptual_hash_state == "required"
        and artifact.get("hash_status") != "complete"
    ):
        return False
    if artifact.get("hash_status") == "content_only":
        return (
            artifact.get("decode_path") == "none"
            and artifact_class == "none"
            and len(expected_warnings) > 0
            and artifact.get("perceptual_hash_dhash") is None
            and artifact.get("perceptual_hash_phash") is None
            and artifact.get("hash_segments") is None
            and internal_dependency_versions_valid(
                artifact.get("generator_dependencies")
            )
        )
    if (
        artifact.get("decode_path"),
        artifact_class,
    ) not in fingerprint_decode_expectations(item) or not set(expected_warnings) <= {
        "decode_fallback"
    }:
        return False
    if artifact.get("decode_path") not in FINGERPRINT_COMPLETE_DECODE_PATHS:
        return False
    if not isinstance(artifact.get("perceptual_hash_dhash"), str) or not re.fullmatch(
        r"[0-9a-f]{16}", artifact["perceptual_hash_dhash"]
    ):
        return False
    if not isinstance(artifact.get("perceptual_hash_phash"), str) or not re.fullmatch(
        r"[0-9a-f]{16}", artifact["perceptual_hash_phash"]
    ):
        return False
    segments = artifact.get("hash_segments")
    if not internal_dependency_versions_valid(artifact.get("generator_dependencies")):
        return False
    if not isinstance(segments, list) or len(segments) != 4:
        return False
    dhash_value = int(artifact["perceptual_hash_dhash"], 16)
    for index, segment in enumerate(segments):
        if not isinstance(segment, dict):
            return False
        expected_value = (dhash_value >> (48 - index * 16)) & 0xFFFF
        if (
            segment.get("index") != index
            or segment.get("value") != expected_value
            or segment.get("hex") != f"{expected_value:04x}"
        ):
            return False
    return True


def thumbnail_tier_valid(
    tier: Any,
    *,
    item: ManifestItem,
    source_width: int,
    source_height: int,
    expected_name: str,
    expected_max_dimension: int,
    expected_quality: int,
) -> bool:
    if not isinstance(tier, dict):
        return False
    required_keys = {
        "format",
        "height",
        "max_dimension",
        "name",
        "path",
        "quality",
        "size",
        "width",
    }
    if set(tier) != required_keys:
        return False
    if not is_json_integer(tier.get("width")) or not is_json_integer(
        tier.get("height")
    ):
        return False
    width = tier["width"]
    height = tier["height"]
    if width <= 0 or height <= 0:
        return False
    expected_width, expected_height = scaled_dimensions(
        source_width, source_height, expected_max_dimension
    )
    shard = item.item_id[:2]
    expected_path = f"thumbnails/{shard}/{item.item_id}_{expected_name}.jpg"
    return (
        tier.get("name") == expected_name
        and tier.get("size") == expected_name
        and tier.get("max_dimension") == expected_max_dimension
        and tier.get("quality") == expected_quality
        and tier.get("format") == "jpeg"
        and tier.get("path") == expected_path
        and width == expected_width
        and height == expected_height
    )


def thumbnail_artifact_valid(artifact: dict[str, Any], item: ManifestItem) -> bool:
    source_dimensions = artifact.get("source_dimensions")
    if not isinstance(source_dimensions, dict):
        return False
    if not is_json_integer(source_dimensions.get("width")) or not is_json_integer(
        source_dimensions.get("height")
    ):
        return False
    source_width = source_dimensions["width"]
    source_height = source_dimensions["height"]
    if source_width <= 0 or source_height <= 0:
        return False
    aspect_ratio = artifact.get("aspect_ratio")
    if (
        not isinstance(aspect_ratio, (int, float))
        or isinstance(aspect_ratio, bool)
        or aspect_ratio <= 0
    ):
        return False
    if round(source_width / source_height, 6) != aspect_ratio:
        return False
    if artifact.get("decode_path") not in THUMBNAIL_DECODE_PATHS:
        return False
    shard = item.item_id[:2]
    if (
        artifact.get("thumbnail_path_template")
        != f"thumbnails/{shard}/{item.item_id}_{{size}}.jpg"
    ):
        return False
    if not internal_dependency_versions_valid(artifact.get("generator_dependencies")):
        return False
    tiers = artifact.get("tiers")
    if not isinstance(tiers, list) or len(tiers) != len(THUMBNAIL_TIERS):
        return False
    if artifact.get("orientation_applied") != "auto-orient-first-frame-or-keyframe":
        return False
    for tier, (expected_name, expected_max_dimension, expected_quality) in zip(
        tiers, THUMBNAIL_TIERS, strict=True
    ):
        if not thumbnail_tier_valid(
            tier,
            item=item,
            source_width=source_width,
            source_height=source_height,
            expected_name=expected_name,
            expected_max_dimension=expected_max_dimension,
            expected_quality=expected_quality,
        ):
            return False
    return artifact.get("source", {}).get("byte_size") == item.byte_size


def fixture_matches(
    path: Path, tool: ToolConfig, item: ManifestItem, *, tool_version: str | None = None
) -> bool:
    payload = fixture_payload(path)
    if payload is None:
        return False
    source = payload.get("source")
    source_byte_size = source.get("byte_size") if isinstance(source, dict) else None
    parsed_json_present = "parsed_json" in payload
    exit_code = payload.get("exit_code")
    parse_error = payload.get("parse_error")
    stdout = payload.get("stdout")
    stdout_valid = isinstance(stdout, str) and (
        tool.name != "image-identify" or sanitize_stdout(tool, stdout) == stdout
    )
    if tool.internal_version is not None:
        parsed_json_valid = internal_artifact_valid(tool, payload, item)
        captured_at_valid = isinstance(payload.get("captured_at"), str) and bool(
            payload.get("captured_at")
        )
    elif tool.parsed_json:
        parsed_json_valid = (
            payload.get("parsed_json") is not None
            or (isinstance(parse_error, str) and bool(parse_error))
            or (is_json_integer(exit_code) and exit_code != 0)
        )
        captured_at_valid = "captured_at" not in payload
    else:
        parsed_json_valid = payload.get("parsed_json") is None
        captured_at_valid = "captured_at" not in payload
    if tool_version is not None and payload.get("tool_version") != tool_version:
        return False
    return (
        is_json_integer(payload.get("schema_version"))
        and payload.get("schema_version") == 1
        and payload.get("tool") == tool.name
        and isinstance(payload.get("tool_version"), str)
        and bool(payload.get("tool_version"))
        and payload.get("command") == expanded_command(tool, item)
        and is_json_integer(exit_code)
        and stdout_valid
        and isinstance(payload.get("stderr"), str)
        and parsed_json_present
        and parsed_json_valid
        and captured_at_valid
        and isinstance(source, dict)
        and source.get("item_id") == item.item_id
        and source.get("sha256") == item.sha256
        and source.get("relative_path") == item.relative_path
        and is_json_integer(source_byte_size)
        and source_byte_size == item.byte_size
    )


def parse_tool_version(tool: ToolConfig, output: str) -> str:
    executable = "magick" if tool.name == "image-identify" else tool.version_command[0]
    return media_tools.parse_executable_version(executable, output)


def parse_internal_dependency_version(name: str, output: str) -> str:
    executable = "magick" if name == "imagemagick" else name
    return media_tools.parse_executable_version(executable, output)


def capture_internal_dependency_versions(timeout: int) -> dict[str, str]:
    versions: dict[str, str] = {}
    for name, command in INTERNAL_ARTIFACT_DEPENDENCIES.items():
        missing_executable = command_executable_missing(command)
        if missing_executable:
            raise FixtureRefreshError(
                f"fixture tool is unavailable for internal artifacts: {missing_executable}"
            )
        result = subprocess.run(
            resolved_command(command),
            check=False,
            capture_output=True,
            text=True,
            timeout=timeout,
            env=stable_tool_environment(),
        )
        combined_output = result.stdout if result.stdout.strip() else result.stderr
        version = parse_internal_dependency_version(name, combined_output)
        if result.returncode != 0 or not version:
            detail = (
                result.stderr or result.stdout or f"exit code {result.returncode}"
            ).strip()
            raise FixtureRefreshError(
                f"unable to capture internal artifact dependency version for {name}: {detail}"
            )
        versions[name] = version
    return versions


def internal_tool_version(tool: ToolConfig, dependency_versions: dict[str, str]) -> str:
    if tool.internal_version is None:
        raise FixtureRefreshError(f"tool is not an internal artifact tool: {tool.name}")
    dependency_suffix = "; ".join(
        f"{name}={dependency_versions[name]}" for name in sorted(dependency_versions)
    )
    return f"{tool.internal_version}; {dependency_suffix}"


def internal_dependency_versions_from_tool_version(
    tool: ToolConfig, tool_version: str
) -> dict[str, str]:
    if tool.internal_version is None or not tool_version.startswith(
        tool.internal_version
    ):
        raise FixtureRefreshError(
            f"unexpected internal artifact tool version for {tool.name}: {tool_version!r}"
        )
    versions: dict[str, str] = {}
    for part in tool_version.split(";")[1:]:
        name, separator, version = part.strip().partition("=")
        if separator:
            versions[name] = version
    if not internal_dependency_versions_valid(versions):
        raise FixtureRefreshError(
            f"internal artifact tool version is missing dependency versions for {tool.name}: {tool_version!r}"
        )
    return versions


def capture_tool_version(tool: ToolConfig, timeout: int) -> str:
    if tool.internal_version is not None:
        return internal_tool_version(
            tool, capture_internal_dependency_versions(timeout)
        )
    missing_executable = command_executable_missing(tool.version_command)
    if missing_executable:
        raise FixtureRefreshError(
            f"fixture tool is unavailable for {tool.name}: {missing_executable}. {tool_install_hint(tool)}"
        )
    result = subprocess.run(
        resolved_command(tool.version_command),
        check=False,
        capture_output=True,
        text=True,
        timeout=timeout,
        env=stable_tool_environment(tool),
    )
    combined_output = result.stdout if result.stdout.strip() else result.stderr
    version = parse_tool_version(tool, combined_output)
    if result.returncode != 0 or not version:
        detail = (
            result.stderr or result.stdout or f"exit code {result.returncode}"
        ).strip()
        raise FixtureRefreshError(f"unable to capture {tool.name} version: {detail}")
    return version


def parse_stdout_json(tool: ToolConfig, stdout: str) -> tuple[Any | None, str]:
    if not tool.parsed_json or not stdout.strip():
        return None, ""
    try:
        return json.loads(stdout, parse_constant=reject_json_constant), ""
    except (json.JSONDecodeError, ManifestValidationError) as exc:
        return None, str(exc)


def strip_exiftool_host_time_fields(value: Any) -> Any:
    if isinstance(value, dict):
        return {
            key: strip_exiftool_host_time_fields(child)
            for key, child in value.items()
            if key not in EXIFTOOL_HOST_TIME_FIELDS
        }
    if isinstance(value, list):
        return [strip_exiftool_host_time_fields(child) for child in value]
    return value


def normalize_tool_payload(tool: ToolConfig, payload: Any) -> Any:
    if tool.name == "exiftool":
        return strip_exiftool_host_time_fields(payload)
    return payload


def render_tool_stdout(tool: ToolConfig, parsed_json: Any) -> str:
    if tool.name == "exiftool":
        return json.dumps(parsed_json, indent=2) + "\n"
    return json.dumps(parsed_json, indent=2, sort_keys=True) + "\n"


def sanitize_image_identify_line(line: str) -> str:
    for pattern, replacement in IMAGE_IDENTIFY_VOLATILE_LINE_PATTERNS:
        match = pattern.match(line)
        if match is not None:
            return replacement.format(**match.groupdict())
    return line


def sanitize_stdout(tool: ToolConfig, stdout: str) -> str:
    if tool.name != "image-identify":
        return stdout
    normalized_stdout = stdout.replace("\r\n", "\n").replace("\r", "\n")
    sanitized_lines = [
        sanitize_image_identify_line(line) for line in normalized_stdout.splitlines()
    ]
    trailing_newline = "\n" if normalized_stdout.endswith("\n") else ""
    return "\n".join(sanitized_lines) + trailing_newline


def source_metadata(item: ManifestItem) -> dict[str, Any]:
    return {
        "item_id": item.item_id,
        "relative_path": item.relative_path,
        "sha256": item.sha256,
        "byte_size": item.byte_size,
    }


def fingerprint_decode_expectation(
    item: ManifestItem, corpus_dir: Path | None = None
) -> tuple[str, str]:
    if item.kind == "video":
        return "ffmpeg-keyframe", "video_keyframe"
    item_format = item.format.lower()
    if item_format in media_tools.HEIF_FORMATS:
        decode_path = media_tools.heif_decode_path(
            heif_source(item, corpus_dir), item_format
        )
        return decode_path, FINGERPRINT_ARTIFACT_CLASS_BY_DECODE_PATH[decode_path]
    if item_format == "ari":
        return "raw-full", "rendered_proxy"
    if item_format in FINGERPRINT_RAW_FORMATS:
        return "raw-preview", "embedded_preview"
    if item_format in FINGERPRINT_FAST_STILL_FORMATS:
        return "libvips-still", "source_decode"
    return "image-prep", "rendered_proxy"


def fingerprint_decode_expectations(item: ManifestItem) -> set[tuple[str, str]]:
    """The decode paths an artifact may record. The brands of a HEIF-family file choose its path,
    RAW files without embedded previews decode via raw-full, and a recorded artifact is checked
    without reading the corpus."""
    item_format = item.format.lower()
    if item.kind != "video" and item_format in media_tools.HEIF_FORMATS:
        return set(HEIF_FINGERPRINT_DECODE_EXPECTATIONS)
    if item.kind != "video" and item_format == "ari":
        return {("raw-full", "rendered_proxy")}
    if item.kind != "video" and item_format in FINGERPRINT_RAW_FORMATS:
        return {("raw-preview", "embedded_preview"), ("raw-full", "rendered_proxy")}
    return {fingerprint_decode_expectation(item)}


def capture_fingerprint_artifact(
    item: ManifestItem,
    corpus_dir: Path,
    timeout: int,
    generator_dependencies: dict[str, str],
) -> dict[str, Any]:
    source_path = resolve_under(
        corpus_dir, item.relative_path, f"items[{item.index}].relative_path"
    )
    content_hash, bytes_hashed, fast_hash = file_content_hashes(source_path)
    if content_hash != item.sha256 or bytes_hashed != item.byte_size:
        raise FixtureRefreshError(
            f"source changed while capturing fingerprint artifact for {item.item_id}"
        )
    artifact: dict[str, Any] = {
        "artifact_version": INTERNAL_ARTIFACT_VERSIONS["fingerprints"],
        "source": source_metadata(item),
        "content_hash_hex": item.sha256,
        "content_hash_storage": "blob32_with_hex_display_copy",
        "fast_hash_algorithm": "xxh64-seed0",
        "fast_hash_xxh64_hex": f"{fast_hash:016x}",
        "fast_hash_xxh64_signed": signed_uint64(fast_hash),
        "bytes_hashed": bytes_hashed,
        "read_evidence": {
            "bytes_hashed": bytes_hashed,
            "source_size": item.byte_size,
            "matches_source_size": bytes_hashed == item.byte_size,
            "read_status": "complete",
        },
        "perceptual_hash_algorithm": {
            "dhash": "horizontal-9x8-grayscale-triangle-msb-v1",
            "phash": "dct-32x32-grayscale-triangle-8x8-median-msb-v1",
            "segment_source": "dhash-four-uint16-big-endian",
        },
        "generator_dependencies": generator_dependencies,
    }
    if item.perceptual_hash_state in {"blocked", "not_applicable"}:
        # The corpus capability contract makes no stable decode assertion for
        # this format, so the expectation must not claim a perceptual hash
        # even when a local decoder happens to produce pixels.
        artifact.update(
            {
                "hash_status": "content_only",
                "decode_path": "none",
                "decode_error": f"perceptual_hash capability is {item.perceptual_hash_state} for this format",
                "perceptual_input_artifact_class": "none",
                "expected_warnings": ["decode_assertion_blocked"],
                "perceptual_hash_dhash": None,
                "perceptual_hash_phash": None,
                "hash_segments": None,
            }
        )
        return artifact
    try:
        frame_png, capture_decode_path, decode_source = decoded_frame_png(
            item, corpus_dir, timeout
        )
        used_raw_full_fallback = False
        try:
            dhash = dhash_hex(
                grayscale_pixels(item, corpus_dir, timeout, frame_png, 9, 8)
            )
            phash = phash_hex(
                grayscale_pixels(item, corpus_dir, timeout, frame_png, 32, 32)
            )
        except FixtureRefreshError:
            if frame_png is not None or capture_decode_path != "raw-preview":
                raise
            try:
                frame_png, decode_source = raw_embedded_preview_png(
                    item, corpus_dir, timeout
                )
            except FixtureRefreshError:
                frame_png, decode_source = raw_libraw_full_png(
                    source_path, corpus_dir, timeout
                )
                capture_decode_path = "raw-full"
                used_raw_full_fallback = True
            dhash = dhash_hex(
                grayscale_pixels(item, corpus_dir, timeout, frame_png, 9, 8)
            )
            phash = phash_hex(
                grayscale_pixels(item, corpus_dir, timeout, frame_png, 32, 32)
            )
    except (FixtureRefreshError, ValueError) as exc:
        if item.perceptual_hash_state == "required":
            raise FixtureRefreshError(
                f"perceptual_hash is required for {item.item_id} but decoding failed: {exc}"
            ) from exc
        if item.byte_size == 0:
            expected_warnings = ["zero_byte_file"]
        elif item.kind == "video":
            expected_warnings = ["keyframe_unavailable"]
        else:
            expected_warnings = ["undecodable_media"]
        artifact.update(
            {
                "hash_status": "content_only",
                "decode_path": "none",
                "decode_error": str(exc),
                "perceptual_input_artifact_class": "none",
                "expected_warnings": expected_warnings,
                "perceptual_hash_dhash": None,
                "perceptual_hash_phash": None,
                "hash_segments": None,
            }
        )
        return artifact
    effective_decode_path = capture_decode_path
    effective_artifact_class = FINGERPRINT_ARTIFACT_CLASS_BY_DECODE_PATH[
        effective_decode_path
    ]
    artifact.update(
        {
            "hash_status": "complete",
            "decode_path": effective_decode_path,
            "decode_source": decode_source,
            "perceptual_input_artifact_class": effective_artifact_class,
            "expected_warnings": ["decode_fallback"]
            if ("fallback_from_seconds" in decode_source or used_raw_full_fallback)
            else [],
            "perceptual_hash_dhash": dhash,
            "perceptual_hash_phash": phash,
            "hash_segments": hash_segments(dhash),
        }
    )
    return artifact


def capture_thumbnail_artifact(
    item: ManifestItem,
    corpus_dir: Path,
    timeout: int,
    generator_dependencies: dict[str, str],
) -> dict[str, Any]:
    frame_png, decode_path, decode_source = decoded_frame_png(item, corpus_dir, timeout)
    width, height = decoded_dimensions(item, corpus_dir, timeout, frame_png)
    if width <= 0 or height <= 0:
        raise FixtureRefreshError(
            f"decoded dimensions must be positive for {item.item_id}: {width}x{height}"
        )
    aspect_ratio = round(width / height, 6)
    shard = item.item_id[:2]
    tiers = []
    for name, max_dimension, quality in THUMBNAIL_TIERS:
        tier_width, tier_height = scaled_dimensions(width, height, max_dimension)
        tiers.append(
            {
                "name": name,
                "max_dimension": max_dimension,
                "quality": quality,
                "format": "jpeg",
                "width": tier_width,
                "height": tier_height,
                "path": f"thumbnails/{shard}/{item.item_id}_{name}.jpg",
                "size": name,
            }
        )
    return {
        "artifact_version": INTERNAL_ARTIFACT_VERSIONS["thumbnails"],
        "source": source_metadata(item),
        "decode_path": decode_path,
        "decode_source": decode_source,
        "source_dimensions": {"width": width, "height": height},
        "aspect_ratio": aspect_ratio,
        "thumbnail_path_template": f"thumbnails/{shard}/{item.item_id}_{{size}}.jpg",
        "orientation_applied": "auto-orient-first-frame-or-keyframe",
        "generator_dependencies": generator_dependencies,
        "tiers": tiers,
    }


def capture_internal_fixture(
    tool: ToolConfig,
    item: ManifestItem,
    corpus_dir: Path,
    timeout: int,
    tool_version: str,
) -> dict[str, Any]:
    generator_dependencies = internal_dependency_versions_from_tool_version(
        tool, tool_version
    )
    if tool.name == "fingerprints":
        artifact = capture_fingerprint_artifact(
            item, corpus_dir, timeout, generator_dependencies
        )
    elif tool.name == "thumbnails":
        artifact = capture_thumbnail_artifact(
            item, corpus_dir, timeout, generator_dependencies
        )
    else:
        raise FixtureRefreshError(f"unsupported internal artifact tool: {tool.name}")
    stdout = json.dumps(artifact, indent=2, sort_keys=True) + "\n"
    return {
        "schema_version": 1,
        "tool": tool.name,
        "tool_version": tool_version,
        "command": expanded_command(tool, item),
        "exit_code": 0,
        "stdout": stdout,
        "stderr": "",
        "parsed_json": artifact,
        "source": source_metadata(item),
        "captured_at": captured_at_timestamp(),
    }


def capture_fixture(
    tool: ToolConfig,
    item: ManifestItem,
    corpus_dir: Path,
    timeout: int,
    tool_version: str,
) -> dict[str, Any]:
    if tool.internal_version is not None:
        return capture_internal_fixture(tool, item, corpus_dir, timeout, tool_version)
    command = expanded_command(tool, item)
    if tool.name == "exiftool" and item.format.lower() == "ari":
        source_path = resolve_under(
            corpus_dir, item.relative_path, f"items[{item.index}].relative_path"
        )
        hdr = parse_ari_header(source_path)
        record: dict[str, Any] = {
            "SourceFile": item.relative_path,
            "File:FileType": "ARI",
            "File:FileTypeExtension": "ari",
            "File:MIMEType": "image/x-arri-raw",
            "File:ImageWidth": hdr["width"],
            "File:ImageHeight": hdr["height"],
            "File:BitsPerSample": 12,
            "Composite:ImageSize": f"{hdr['width']} {hdr['height']}",
            "IFD0:Make": hdr["make"],
        }
        if hdr.get("model"):
            record["IFD0:Model"] = hdr["model"]
        if hdr.get("firmware"):
            record["IFD0:Software"] = hdr["firmware"]
        if hdr.get("iso") is not None:
            record["ExifIFD:ISO"] = hdr["iso"]
        parsed_json = [record]
        return {
            "schema_version": 1,
            "tool": tool.name,
            "tool_version": tool_version,
            "command": command,
            "exit_code": 0,
            "stdout": render_tool_stdout(tool, parsed_json),
            "stderr": "",
            "parsed_json": parsed_json,
            "source": source_metadata(item),
        }
    if tool.name == "exiftool" and item.format.lower() in {"eip", "ora"}:
        source_path = resolve_under(
            corpus_dir, item.relative_path, f"items[{item.index}].relative_path"
        )
        missing_executable = command_executable_missing(command)
        if missing_executable:
            raise FixtureRefreshError(
                f"fixture tool is unavailable for {tool.name}: {missing_executable}. {tool_install_hint(tool)}"
            )
        with tempfile.TemporaryDirectory(prefix="minnex-meta-archive-") as tmp_dir:
            extracted: Path | None = None
            with zipfile.ZipFile(source_path, "r") as archive:
                if item.format.lower() == "ora":
                    for member in ("mergedimage.png", "Thumbnails/thumbnail.png"):
                        if member in archive.namelist():
                            extracted = Path(tmp_dir) / "mergedimage.png"
                            extracted.write_bytes(archive.read(member))
                            break
                else:
                    for member in archive.namelist():
                        if member.endswith("/") or ".." in Path(member).parts:
                            continue
                        ext = Path(member).suffix.lstrip(".").lower()
                        if ext in FINGERPRINT_RAW_FORMATS and ext != "eip":
                            extracted = Path(tmp_dir) / f"inner.{ext}"
                            extracted.write_bytes(archive.read(member))
                            break
            if extracted is not None:
                inner_cmd = [*command[:-1], str(extracted)]
                result = subprocess.run(
                    resolved_command(inner_cmd),
                    check=False,
                    capture_output=True,
                    text=True,
                    encoding="utf-8",
                    errors="replace",
                    timeout=timeout,
                    env=stable_tool_environment(tool),
                    cwd=str(corpus_dir),
                )
                stdout = sanitize_stdout(tool, result.stdout)
                parsed_json, parse_error = parse_stdout_json(tool, stdout)
                if parse_error == "" and isinstance(parsed_json, list):
                    for rec in parsed_json:
                        if isinstance(rec, dict) and "SourceFile" in rec:
                            rec["SourceFile"] = item.relative_path
                    parsed_json = normalize_tool_payload(tool, parsed_json)
                    stdout = render_tool_stdout(tool, parsed_json)
                fixture_inner: dict[str, Any] = {
                    "schema_version": 1,
                    "tool": tool.name,
                    "tool_version": tool_version,
                    "command": command,
                    "exit_code": result.returncode,
                    "stdout": stdout,
                    "stderr": result.stderr,
                    "parsed_json": parsed_json,
                    "source": source_metadata(item),
                }
                if parse_error:
                    fixture_inner["parse_error"] = parse_error
                return fixture_inner
    missing_executable = command_executable_missing(command)
    if missing_executable:
        raise FixtureRefreshError(
            f"fixture tool is unavailable for {tool.name}: {missing_executable}. {tool_install_hint(tool)}"
        )
    result = subprocess.run(
        resolved_command(command),
        check=False,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=timeout,
        env=stable_tool_environment(tool),
        cwd=str(corpus_dir),
    )
    stdout = sanitize_stdout(tool, result.stdout)
    parsed_json, parse_error = parse_stdout_json(tool, stdout)
    if parse_error == "" and parsed_json is not None:
        parsed_json = normalize_tool_payload(tool, parsed_json)
        stdout = render_tool_stdout(tool, parsed_json)
    fixture: dict[str, Any] = {
        "schema_version": 1,
        "tool": tool.name,
        "tool_version": tool_version,
        "command": command,
        "exit_code": result.returncode,
        "stdout": stdout,
        "stderr": result.stderr,
        "parsed_json": parsed_json,
        "source": source_metadata(item),
    }
    if parse_error:
        fixture["parse_error"] = parse_error
    return fixture


def write_json_if_changed(path: Path, payload: dict[str, Any]) -> bool:
    rendered = json.dumps(payload, indent=2, sort_keys=True) + "\n"
    if path.exists() and path.read_text(encoding="utf-8") == rendered:
        return False
    path.parent.mkdir(parents=True, exist_ok=True)
    temp_path = path.with_name(f".{path.name}.{os.getpid()}.tmp")
    try:
        temp_path.write_text(rendered, encoding="utf-8")
        temp_path.replace(path)
    finally:
        temp_path.unlink(missing_ok=True)
    return True


def without_captured_at(payload: dict[str, Any]) -> dict[str, Any]:
    comparable = dict(payload)
    comparable.pop("captured_at", None)
    return comparable


def preserve_stable_capture_timestamp(
    path: Path, payload: dict[str, Any]
) -> dict[str, Any]:
    existing = fixture_payload(path)
    if existing is None:
        return payload
    existing_timestamp = existing.get("captured_at")
    if (
        isinstance(existing_timestamp, str)
        and existing_timestamp
        and without_captured_at(existing) == without_captured_at(payload)
    ):
        stable_payload = dict(payload)
        stable_payload["captured_at"] = existing_timestamp
        return stable_payload
    return payload


def refresh_fixtures(
    items: list[ManifestItem],
    tools: list[ToolConfig],
    corpus_dir: Path,
    fixture_root: Path,
    expected_root: Path,
    *,
    dry_run: bool,
    force: bool,
    timeout: int,
) -> RefreshResult:
    result = RefreshResult()
    tool_versions: dict[str, str] = {}
    internal_dependency_versions: dict[str, str] | None = None
    verified_sources: set[int] = set()
    for item in items:
        for tool in tools_for_item(item, tools):
            path = artifact_path(fixture_root, expected_root, tool, item)
            current = fixture_matches(path, tool, item)
            result = result.with_delta(targets=1)
            if dry_run:
                tool_version = tool_versions.get(tool.name)
                if tool_version is None:
                    if tool.internal_version is not None:
                        if internal_dependency_versions is None:
                            internal_dependency_versions = (
                                capture_internal_dependency_versions(timeout)
                            )
                        tool_version = internal_tool_version(
                            tool, internal_dependency_versions
                        )
                    else:
                        tool_version = capture_tool_version(tool, timeout)
                    tool_versions[tool.name] = tool_version
                current = fixture_matches(path, tool, item, tool_version=tool_version)
                state = "would refresh" if path.exists() else "would write"
                if current:
                    state = "would skip"
                print(f"{state}: {tool.name} {item.item_id} -> {path}")
                result = result.with_delta(
                    skipped=1 if current else 0, planned=0 if current else 1
                )
                continue
            if item.index not in verified_sources:
                source_path = resolve_under(
                    corpus_dir, item.relative_path, f"items[{item.index}].relative_path"
                )
                verify_source_file(source_path, item)
                verified_sources.add(item.index)
            tool_version = tool_versions.get(tool.name)
            if tool_version is None:
                if tool.internal_version is not None:
                    if internal_dependency_versions is None:
                        internal_dependency_versions = (
                            capture_internal_dependency_versions(timeout)
                        )
                    tool_version = internal_tool_version(
                        tool, internal_dependency_versions
                    )
                else:
                    tool_version = capture_tool_version(tool, timeout)
                tool_versions[tool.name] = tool_version
            current = fixture_matches(path, tool, item, tool_version=tool_version)
            if current and not force:
                result = result.with_delta(skipped=1)
                continue
            existed = path.exists()
            fixture = capture_fixture(tool, item, corpus_dir, timeout, tool_version)
            if tool.internal_version is not None:
                fixture = preserve_stable_capture_timestamp(path, fixture)
            changed = write_json_if_changed(path, fixture)
            if changed:
                result = result.with_delta(
                    refreshed=1 if existed else 0, written=0 if existed else 1
                )
            else:
                result = result.with_delta(unchanged=1)
    return result


def summarize_result(result: RefreshResult, dry_run: bool) -> None:
    if dry_run:
        print(
            f"Artifact refresh dry-run complete: {result.targets} targets, {result.planned} planned, {result.skipped} already current."
        )
        return
    print(
        f"Artifact refresh complete: {result.targets} targets, "
        f"{result.written} written, {result.refreshed} refreshed, "
        f"{result.unchanged} unchanged, {result.skipped} skipped."
    )


def main() -> int:
    args = parse_args()
    if args.timeout <= 0:
        print("--timeout must be a positive integer", file=sys.stderr)
        return 2

    manifest_path = args.manifest if args.manifest else default_manifest(args.profile)
    explicit_manifest = args.manifest is not None
    if not manifest_path.is_file():
        if explicit_manifest:
            print(f"Fixture manifest not found: {manifest_path}", file=sys.stderr)
            return 1
        print(f"No corpus manifest found for profile {args.profile}: {manifest_path}")
        print("No artifact targets declared; nothing to refresh.")
        return 0

    if env_flag_enabled("MINNEX_DISABLE_NETWORK"):
        print(
            "MINNEX_DISABLE_NETWORK is enabled; artifact refresh will only run local tools against materialized corpus files."
        )

    try:
        payload = load_manifest(manifest_path)
    except ManifestValidationError as exc:
        print(f"Fixture manifest validation failed: {exc}", file=sys.stderr)
        return 1
    items, errors = validate_manifest(payload, args.profile)
    if errors:
        print("Fixture manifest validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1

    tools = selected_tools(args.tool)
    if args.items_file is not None:
        try:
            selection_payload = json.loads(args.items_file.read_text(encoding="utf-8"))
            selected_ids = selection_payload["item_ids"]
        except (OSError, json.JSONDecodeError, KeyError, TypeError) as exc:
            print(
                f"Selection file is invalid: {args.items_file}: {exc}", file=sys.stderr
            )
            return 1
        if (
            not isinstance(selected_ids, list)
            or not selected_ids
            or not all(
                isinstance(item_id, str) and ITEM_ID_RE.fullmatch(item_id)
                for item_id in selected_ids
            )
        ):
            print(
                f"Selection file item_ids must be a non-empty array of valid item IDs: {args.items_file}",
                file=sys.stderr,
            )
            return 1
        if len(selected_ids) != len(set(selected_ids)):
            print(
                f"Selection file item_ids must be unique: {args.items_file}",
                file=sys.stderr,
            )
            return 1
        if selection_payload.get("corpus_id") != args.profile:
            print(
                f"Selection file corpus_id must match --profile {args.profile}: {args.items_file}",
                file=sys.stderr,
            )
            return 1
        if selection_payload.get("schema_version") != 1:
            print(
                f"Selection file schema_version must be 1: {args.items_file}",
                file=sys.stderr,
            )
            return 1
        selected_family = selection_payload.get("family")
        if not isinstance(selected_family, str) or {tool.name for tool in tools} != {
            selected_family
        }:
            print(
                "Selection file family must match the single selected --tool "
                f"family: {args.items_file}",
                file=sys.stderr,
            )
            return 1
        known_ids = {item.item_id for item in items}
        missing_ids = sorted(set(selected_ids) - known_ids)
        if missing_ids:
            print(
                f"Selection file references unknown manifest items: {missing_ids!r}",
                file=sys.stderr,
            )
            return 1
        selected_set = set(selected_ids)
        items = [item for item in items if item.item_id in selected_set]

    fixture_root = args.fixture_root.resolve()
    expected_root = args.expected_root.resolve()
    try:
        validate_output_roots(fixture_root, expected_root)
    except ValueError as exc:
        print(f"Artifact refresh failed: {exc}", file=sys.stderr)
        return 1

    corpus_dir = args.corpus_root.resolve() / args.profile
    if not any(tools_for_item(item, tools) for item in items):
        print(f"No artifact targets selected in {manifest_path}; nothing to refresh.")
        return 0
    try:
        media_tools.require_media_tools(
            required_media_tools_for_refresh(tools),
            context=f"{args.profile} fixture refresh",
            timeout=args.timeout,
        )
    except media_tools.MediaToolError as exc:
        print(str(exc), file=sys.stderr)
        return 1

    try:
        result = refresh_fixtures(
            items,
            tools,
            corpus_dir,
            fixture_root,
            expected_root,
            dry_run=args.dry_run,
            force=args.force,
            timeout=args.timeout,
        )
    except (
        OSError,
        RuntimeError,
        ValueError,
        FixtureRefreshError,
        ManifestValidationError,
        subprocess.TimeoutExpired,
    ) as exc:
        print(f"Artifact refresh failed: {exc}", file=sys.stderr)
        return 1
    summarize_result(result, args.dry_run)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
