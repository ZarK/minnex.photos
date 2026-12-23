#!/usr/bin/env python3
"""Shared local media tool setup and capability checks for test data commands."""

from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
from collections.abc import Sequence
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

TRUE_ENV_VALUES = {"1", "true", "yes", "on"}
EXECUTABLE_SUFFIXES = (".exe", ".cmd", ".bat", ".com")
IMAGEMAGICK_LEGACY_IDENTIFY = "identify"
IMAGEMAGICK_LEGACY_CONVERT = "convert"


class MediaToolError(RuntimeError):
    pass


HEIF_FORMATS = {"avif", "heic", "heif"}
HEIF_HEVC_BRANDS = {b"heic", b"heix", b"heim", b"heis", b"hevc", b"hevx"}
HEIF_AV1_BRANDS = {b"avif", b"avis"}


def heif_codec(path: Path) -> str | None:
    """The image codec that a HEIF-family file's brands name: "hevc", "av1" or "other".

    Returns None when the file has no file type box. A low-overhead (mif3) file names its
    codec in the minor version field; ffmpeg does not read its compact layout, so it counts as
    "other" even when that codec is HEVC. This matches the sidecar's decode routing.
    """
    try:
        with open(path, "rb") as source:
            head = source.read(4096)
    except OSError:
        return None
    if len(head) < 16 or head[4:8] != b"ftyp":
        return None
    size = min(int.from_bytes(head[0:4], "big"), len(head))
    major = head[8:12]
    brands = {major} | {head[offset : offset + 4] for offset in range(16, size - 3, 4)}
    if major == b"mif3":
        brands.add(head[12:16])
    if brands & HEIF_AV1_BRANDS:
        return "av1"
    if brands & HEIF_HEVC_BRANDS and b"mif3" not in brands:
        return "hevc"
    return "other"


def heif_decode_path(path: Path | None, item_format: str) -> str:
    """The sidecar decode path of a HEIF-family still: ffmpeg-heif, libvips-still or image-prep."""
    codec = heif_codec(path) if path is not None else None
    if codec is None:
        codec = "av1" if item_format == "avif" else "hevc"
    return {"hevc": "ffmpeg-heif", "av1": "libvips-still"}.get(codec, "image-prep")


@dataclass(frozen=True)
class ToolSpec:
    name: str
    executable: str
    version_command: tuple[str, ...]
    capability: str
    install: dict[str, str]


@dataclass(frozen=True)
class ToolStatus:
    name: str
    executable: str
    capability: str
    path: str | None
    version: str | None
    ok: bool
    detail: str
    install: dict[str, str]


TOOL_SPECS: dict[str, ToolSpec] = {
    "exiftool": ToolSpec(
        name="exiftool",
        executable="exiftool",
        version_command=("exiftool", "-ver"),
        capability="metadata probing and sidecar metadata",
        install={
            "macos": "brew install exiftool",
            "linux": "sudo apt-get install -y --no-install-recommends libimage-exiftool-perl",
            "windows": "scoop install exiftool",
        },
    ),
    "ffmpeg": ToolSpec(
        name="ffmpeg",
        executable="ffmpeg",
        version_command=("ffmpeg", "-version"),
        capability="video conversion and thumbnail keyframes",
        install={
            "macos": "brew install ffmpeg",
            "linux": "sudo apt-get install -y --no-install-recommends ffmpeg",
            "windows": "scoop install ffmpeg",
        },
    ),
    "ffprobe": ToolSpec(
        name="ffprobe",
        executable="ffprobe",
        version_command=("ffprobe", "-version"),
        capability="video probing",
        install={
            "macos": "brew install ffmpeg",
            "linux": "sudo apt-get install -y --no-install-recommends ffmpeg",
            "windows": "scoop install ffmpeg",
        },
    ),
    "magick": ToolSpec(
        name="magick",
        executable="magick",
        version_command=("magick", "-version"),
        capability="still-image probing and image preparation",
        install={
            "macos": "brew install imagemagick",
            "linux": "sudo apt-get install -y --no-install-recommends imagemagick",
            "windows": "scoop install imagemagick",
        },
    ),
    "vips": ToolSpec(
        name="vips",
        executable="vips",
        version_command=("vips", "--version"),
        capability="libvips/native image probe support",
        install={
            "macos": "brew install vips",
            "linux": "sudo apt-get install -y --no-install-recommends libvips-tools",
            "windows": "scoop install libvips",
        },
    ),
    "cwebp": ToolSpec(
        name="cwebp",
        executable="cwebp",
        version_command=("cwebp", "-version"),
        capability="deterministic WebP still encoding",
        install={
            "macos": "brew install webp",
            "linux": "sudo apt-get install -y --no-install-recommends webp",
            "windows": "scoop install libwebp",
        },
    ),
    "gif2webp": ToolSpec(
        name="gif2webp",
        executable="gif2webp",
        version_command=("gif2webp", "-version"),
        capability="deterministic animated WebP encoding",
        install={
            "macos": "brew install webp",
            "linux": "sudo apt-get install -y --no-install-recommends webp",
            "windows": "scoop install libwebp",
        },
    ),
    "avifenc": ToolSpec(
        name="avifenc",
        executable="avifenc",
        version_command=("avifenc", "--version"),
        capability="deterministic AVIF encoding",
        install={
            "macos": "brew install libavif",
            "linux": "sudo apt-get install -y --no-install-recommends libavif-bin",
            "windows": "scoop install libavif",
        },
    ),
    "python3": ToolSpec(
        name="python3",
        executable="python3",
        version_command=("python3", "--version"),
        capability="manifest-declared deterministic alias conversion",
        install={
            "macos": "brew install python",
            "linux": "sudo apt-get install -y --no-install-recommends python3",
            "windows": "scoop install python",
        },
    ),
}


PROFILE_TOOL_REQUIREMENTS: dict[str, tuple[str, ...]] = {
    "standard": ("exiftool", "ffmpeg", "ffprobe", "magick"),
    "extended-formats": (
        "exiftool",
        "ffmpeg",
        "ffprobe",
        "magick",
        "vips",
        "cwebp",
        "gif2webp",
        "avifenc",
        "python3",
    ),
    "realworld": ("exiftool", "ffmpeg", "ffprobe", "magick", "vips"),
    "retrieval": ("exiftool", "magick", "vips"),
    "faces": ("exiftool", "magick", "vips"),
    "video": ("ffmpeg", "ffprobe"),
    "all": (
        "exiftool",
        "ffmpeg",
        "ffprobe",
        "magick",
        "vips",
        "cwebp",
        "gif2webp",
        "avifenc",
        "python3",
    ),
}


def env_flag_enabled(name: str) -> bool:
    return os.environ.get(name, "").strip().lower() in TRUE_ENV_VALUES


def normalize_executable(value: str) -> str:
    executable = value.replace("\\", "/").rsplit("/", 1)[-1].lower()
    for suffix in EXECUTABLE_SUFFIXES:
        if executable.endswith(suffix):
            return executable[: -len(suffix)]
    return executable


def imagemagick_command_path(command: Sequence[str]) -> str | None:
    magick_path = shutil.which("magick")
    if magick_path is not None:
        return magick_path
    if len(command) > 1 and command[1] == "identify":
        return shutil.which(IMAGEMAGICK_LEGACY_IDENTIFY)
    identify_path = shutil.which(IMAGEMAGICK_LEGACY_IDENTIFY)
    if identify_path is not None and (len(command) == 1 or command[1] == "-version"):
        return identify_path
    return shutil.which(IMAGEMAGICK_LEGACY_CONVERT)


def command_executable_path(command: Sequence[str]) -> str | None:
    executable = command[0]
    if Path(executable).is_absolute() or "/" in executable or "\\" in executable:
        return executable if os.access(executable, os.X_OK) else None
    if normalize_executable(executable) == "magick":
        return imagemagick_command_path(command)
    return shutil.which(executable)


def command_executable_missing(command: Sequence[str]) -> str | None:
    return None if command_executable_path(command) is not None else command[0]


def resolved_command(command: Sequence[str]) -> list[str]:
    executable = command_executable_path(command)
    if executable is None:
        return list(command)
    if normalize_executable(command[0]) == "magick":
        if normalize_executable(executable) == "magick":
            return [executable, *command[1:]]
        if len(command) > 1 and command[1] == "identify":
            return [executable, *command[2:]]
        return [executable, *command[1:]]
    return [executable, *command[1:]]


def stable_tool_environment(*, magick_precision: bool = False) -> dict[str, str]:
    env = os.environ.copy()
    env["LC_ALL"] = "C"
    env["MAGICK_THREAD_LIMIT"] = "1"
    env["OMP_NUM_THREADS"] = "1"
    env["VIPS_CONCURRENCY"] = "1"
    if magick_precision:
        env["MAGICK_PRECISION"] = "16"
    return env


def version_command(executable: str) -> list[str]:
    tool_name = normalize_executable(executable)
    spec = TOOL_SPECS.get(tool_name)
    if spec is not None:
        return [executable, *spec.version_command[1:]]
    return [executable, "--version"]


def parse_executable_version(executable: str, output: str) -> str:
    first_line = next(
        (line.strip() for line in output.splitlines() if line.strip()), ""
    )
    tool_name = normalize_executable(executable)
    patterns = {
        "ffmpeg": r"^ffmpeg version\s+(?P<version>\S+)",
        "ffprobe": r"^ffprobe version\s+(?P<version>\S+)",
        "magick": r"^Version: ImageMagick\s+(?P<version>\S+)",
        "identify": r"^Version: ImageMagick\s+(?P<version>\S+)",
        "convert": r"^Version: ImageMagick\s+(?P<version>\S+)",
        "vips": r"^vips-(?P<version>\S+)",
        "cwebp": r"^(?P<version>\d+\.\d+\.\d+)\b",
        "gif2webp": r"^WebP Encoder version:\s+(?P<version>\S+)",
        "avifenc": r"^Version:\s+(?P<version>\S+)",
        "python3": r"^Python\s+(?P<version>\S+)",
        "python": r"^Python\s+(?P<version>\S+)",
    }
    pattern = patterns.get(tool_name)
    if pattern is not None:
        match = re.search(pattern, first_line)
        if match is not None:
            return match.group("version")
    return first_line


def capture_executable_version(
    executable: str, timeout: int, version_args: Sequence[str] | None = None
) -> str:
    missing_executable = command_executable_missing([executable])
    if missing_executable:
        raise MediaToolError(f"tool is unavailable: {missing_executable}")
    command = resolved_command(
        [
            executable,
            *(
                version_args
                if version_args is not None
                else version_command(executable)[1:]
            ),
        ]
    )
    result = subprocess.run(
        command,
        check=False,
        capture_output=True,
        text=True,
        timeout=timeout,
        env=stable_tool_environment(
            magick_precision=normalize_executable(command[0])
            in {"magick", "identify", "convert"}
        ),
    )
    combined_output = result.stdout if result.stdout.strip() else result.stderr
    parsed_version = parse_executable_version(executable, combined_output)
    if result.returncode != 0 or not parsed_version:
        detail = (
            result.stderr or result.stdout or f"exit code {result.returncode}"
        ).strip()
        raise MediaToolError(f"unable to capture {executable} version: {detail}")
    return parsed_version


def tool_status(tool_name: str, timeout: int = 15) -> ToolStatus:
    spec = TOOL_SPECS.get(tool_name)
    if spec is None:
        spec = ToolSpec(
            name=tool_name,
            executable=tool_name,
            version_command=(tool_name, "--version"),
            capability="manifest-declared local tool",
            install=generic_install_guidance(tool_name),
        )
    path = command_executable_path([spec.executable])
    if path is None:
        return ToolStatus(
            name=spec.name,
            executable=spec.executable,
            capability=spec.capability,
            path=None,
            version=None,
            ok=False,
            detail=f"{spec.executable} is not on PATH",
            install=spec.install,
        )
    try:
        version = capture_executable_version(
            spec.executable, timeout, spec.version_command[1:]
        )
    except (MediaToolError, subprocess.TimeoutExpired) as exc:
        return ToolStatus(
            name=spec.name,
            executable=spec.executable,
            capability=spec.capability,
            path=path,
            version=None,
            ok=False,
            detail=str(exc),
            install=spec.install,
        )
    return ToolStatus(
        name=spec.name,
        executable=spec.executable,
        capability=spec.capability,
        path=path,
        version=version,
        ok=True,
        detail="available",
        install=spec.install,
    )


def generic_install_guidance(tool_name: str) -> dict[str, str]:
    return {
        "macos": f"Install {tool_name} with Homebrew or the vendor package.",
        "linux": f"Install {tool_name} with the distro package manager.",
        "windows": f"Install {tool_name} with Scoop, winget, Chocolatey, or the vendor package.",
    }


def unique_tool_names(tool_names: Sequence[str]) -> list[str]:
    seen: set[str] = set()
    unique: list[str] = []
    for tool_name in tool_names:
        normalized = normalize_executable(tool_name)
        if normalized == "python":
            normalized = "python3"
        if normalized not in seen:
            seen.add(normalized)
            unique.append(normalized)
    return unique


def required_tool_names_for_profile(profile: str) -> list[str]:
    return unique_tool_names(PROFILE_TOOL_REQUIREMENTS.get(profile, ()))


def tool_names_from_manifest(payload: dict[str, Any]) -> list[str]:
    names: list[str] = []
    raw_items = payload.get("items")
    if not isinstance(raw_items, list):
        return []
    for item in raw_items:
        if not isinstance(item, dict) or item.get("media_class") != "derived_real":
            continue
        conversion = item.get("conversion")
        if not isinstance(conversion, dict) or conversion.get("available") is False:
            continue
        command = conversion.get("command")
        if isinstance(command, list) and command and isinstance(command[0], str):
            names.append(command[0])
        tool = conversion.get("tool")
        if isinstance(tool, str) and tool:
            names.append(tool)
        decode = conversion.get("decode_verification")
        if isinstance(decode, dict):
            decode_command = decode.get("command")
            if (
                isinstance(decode_command, list)
                and decode_command
                and isinstance(decode_command[0], str)
            ):
                names.append(decode_command[0])
            decode_tool = decode.get("tool")
            if isinstance(decode_tool, str) and decode_tool:
                names.append(decode_tool)
    return unique_tool_names(names)


def statuses_for_tools(
    tool_names: Sequence[str], timeout: int = 15
) -> list[ToolStatus]:
    return [
        tool_status(tool_name, timeout=timeout)
        for tool_name in unique_tool_names(tool_names)
    ]


def setup_state_tool_report(statuses: Sequence[ToolStatus]) -> dict[str, Any]:
    return {
        "schema_version": 1,
        "checked_at": datetime.now(timezone.utc)
        .replace(microsecond=0)
        .isoformat()
        .replace("+00:00", "Z"),
        "tools": [
            {
                "name": status.name,
                "capability": status.capability,
                "path": status.path,
                "version": status.version,
            }
            for status in statuses
            if status.ok
        ],
    }


def format_status_lines(statuses: Sequence[ToolStatus]) -> list[str]:
    lines: list[str] = []
    for status in statuses:
        if status.ok:
            lines.append(f"[ok] {status.name}: {status.version} ({status.capability})")
        else:
            lines.append(
                f"[missing] {status.name}: {status.detail} ({status.capability})"
            )
    return lines


def install_guidance_lines(statuses: Sequence[ToolStatus]) -> list[str]:
    missing = [status for status in statuses if not status.ok]
    if not missing:
        return []
    platform_key = platform_install_key()
    lines = [f"Install guidance for {platform_key}:"]
    seen: set[str] = set()
    for status in missing:
        command = (
            status.install.get(platform_key)
            or status.install.get("linux")
            or f"Install {status.name}."
        )
        if command not in seen:
            seen.add(command)
            lines.append(f"- {command}")
    return lines


def platform_install_key() -> str:
    if sys.platform == "darwin":
        return "macos"
    if sys.platform == "win32":
        return "windows"
    return "linux"


def require_media_tools(
    tool_names: Sequence[str], *, context: str, timeout: int = 15
) -> list[ToolStatus]:
    statuses = statuses_for_tools(tool_names, timeout=timeout)
    missing = [status for status in statuses if not status.ok]
    if missing:
        lines = [
            f"Media tool setup is incomplete for {context}.",
            *format_status_lines(statuses),
            *install_guidance_lines(statuses),
        ]
        raise MediaToolError("\n".join(lines))
    return statuses


def print_status_report(statuses: Sequence[ToolStatus]) -> None:
    for line in format_status_lines(statuses):
        print(line)
    guidance = install_guidance_lines(statuses)
    if guidance:
        print()
        for line in guidance:
            print(line)


def statuses_json(statuses: Sequence[ToolStatus]) -> str:
    payload = {
        "schema_version": 1,
        "ok": all(status.ok for status in statuses),
        "tools": [
            {
                "name": status.name,
                "executable": status.executable,
                "capability": status.capability,
                "path": status.path,
                "version": status.version,
                "ok": status.ok,
                "detail": status.detail,
                "install": status.install,
            }
            for status in statuses
        ],
    }
    return json.dumps(payload, indent=2, sort_keys=True) + "\n"
