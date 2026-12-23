#!/usr/bin/env python3
"""Validate the derived-media recipe catalog."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any, TypeGuard

ROOT = Path(__file__).resolve().parents[2]
DEFAULT_CATALOG_PATH = ROOT / "testdata" / "derived-recipes.json"
DEFAULT_MANIFEST_ROOT = ROOT / "testdata" / "manifests"

REQUIRED_FORMATS = {
    "heic",
    "heif",
    "webp_still",
    "webp_animated",
    "avif",
    "apng",
    "mkv",
    "avi",
    "mpg",
    "wmv",
    "asf",
    "mp4",
    "m4v",
    "mov",
    "qt",
    "webm",
    "3gp",
    "3g2",
    "dat",
    "m2t",
    "dv",
    "qoi",
    "dpx",
    "pcd",
    "farbfeld",
    "ff",
    "j2c",
    "wtv",
    "ismv",
    "dvr-ms",
}
EXPECTED_RECIPE_KINDS = {
    "heic": ("image", "image"),
    "heif": ("image", "image"),
    "webp_still": ("image", "image"),
    "webp_animated": ("animated_image", "animated_image"),
    "avif": ("image", "image"),
    "apng": ("animated_image", "animated_image"),
    "mkv": ("video", "video"),
    "avi": ("video", "video"),
    "mpg": ("video", "video"),
    "wmv": ("video", "video"),
    "asf": ("video", "video"),
    "mp4": ("video", "video"),
    "m4v": ("video", "video"),
    "mov": ("video", "video"),
    "qt": ("video", "video"),
    "webm": ("video", "video"),
    "3gp": ("video", "video"),
    "3g2": ("video", "video"),
    "dat": ("video", "video"),
    "m2t": ("video", "video"),
    "dv": ("video", "video"),
    "qoi": ("image", "image"),
    "dpx": ("image", "image"),
    "pcd": ("image", "image"),
    "farbfeld": ("image", "image"),
    "ff": ("image", "image"),
    "j2c": ("image", "image"),
    "wtv": ("video", "video"),
    "ismv": ("video", "video"),
    "dvr-ms": ("video", "video"),
}

SHELL_INTERPRETERS = {
    "sh",
    "bash",
    "zsh",
    "cmd",
    "powershell",
    "pwsh",
    "csh",
    "tcsh",
    "fish",
    "dash",
    "ksh",
}

NETWORK_TOOLS = {
    "curl",
    "wget",
    "ftp",
    "scp",
    "rsync",
    "nc",
    "netcat",
    "telnet",
    "fetch",
}

VALID_KINDS = {"image", "animated_image", "video"}
MAGICK_VOLATILE_DATE_FIELDS = {"date:create", "date:modify"}
EXECUTABLE_SUFFIXES = (".exe", ".cmd", ".bat", ".com")
WEBP_STRUCTURAL_VERIFICATION_TOOL = "minnex-webp-riff-parser"
WEBP_ANIMATION_STRUCTURAL_VERIFICATION_TYPE = "webp_animation_structure"


class CatalogValidationError(Exception):
    pass


def is_string_list(value: Any) -> TypeGuard[list[str]]:
    return isinstance(value, list) and all(isinstance(item, str) for item in value)


def reject_json_constant(value: str) -> None:
    raise CatalogValidationError(f"Invalid JSON numeric constant: {value}")


def load_catalog(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            payload = json.load(handle, parse_constant=reject_json_constant)
    except OSError as exc:
        raise CatalogValidationError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise CatalogValidationError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise CatalogValidationError(f"{path} must contain a JSON object")
    return payload


def validate_schema_version(payload: dict[str, Any], errors: list[str]) -> None:
    schema_version = payload.get("schema_version")
    if (
        isinstance(schema_version, bool)
        or not isinstance(schema_version, int)
        or schema_version != 1
    ):
        errors.append(f"schema_version must be 1, got {schema_version!r}")


def validate_coverage(recipes: dict[str, Any], errors: list[str]) -> None:
    missing = REQUIRED_FORMATS - set(recipes.keys())
    if missing:
        errors.append(f"Missing required recipe formats: {sorted(missing)}")
    extra = set(recipes.keys()) - REQUIRED_FORMATS
    if extra:
        errors.append(f"Unexpected recipe formats: {sorted(extra)}")


def validate_recipe_format(name: str, recipe: Any, errors: list[str]) -> None:
    label = f"recipes[{name}]"
    if not isinstance(recipe, dict):
        errors.append(f"{label} must be an object")
        return

    kind = recipe.get("kind")
    if kind not in VALID_KINDS:
        errors.append(
            f"{label}.kind must be one of {sorted(VALID_KINDS)}, got {kind!r}"
        )

    source_kind = recipe.get("source_kind")
    if source_kind not in VALID_KINDS:
        errors.append(
            f"{label}.source_kind must be one of {sorted(VALID_KINDS)}, got {source_kind!r}"
        )

    expected_kinds = EXPECTED_RECIPE_KINDS.get(name)
    if expected_kinds is not None:
        expected_kind, expected_source_kind = expected_kinds
        if kind != expected_kind:
            errors.append(f"{label}.kind must be {expected_kind!r} for recipe {name!r}")
        if source_kind != expected_source_kind:
            errors.append(
                f"{label}.source_kind must be {expected_source_kind!r} for recipe {name!r}"
            )

    conversion = recipe.get("conversion")
    if not isinstance(conversion, dict):
        errors.append(f"{label}.conversion must be an object")
        return

    reason = conversion.get("reason")
    if not isinstance(reason, str) or not reason.strip():
        errors.append(f"{label}.conversion.reason must be a non-empty string")

    tool = conversion.get("tool")
    if not isinstance(tool, str) or not tool.strip():
        errors.append(f"{label}.conversion.tool must be a non-empty string")

    requires_network = conversion.get("requires_network", False)
    if requires_network is not False:
        errors.append(f"{label}.conversion.requires_network must be false or omitted")

    command = conversion.get("command")
    if not isinstance(command, list) or not command:
        errors.append(f"{label}.conversion.command must be a non-empty list")
        return

    for index, arg in enumerate(command):
        if not isinstance(arg, str):
            errors.append(f"{label}.conversion.command[{index}] must be a string")
            continue
        lowered_arg = arg.lower()
        if (
            "http://" in lowered_arg
            or "https://" in lowered_arg
            or "ftp://" in lowered_arg
        ):
            errors.append(
                f"{label}.conversion.command[{index}] must not contain a network URL"
            )

    if not is_string_list(command):
        return

    executable = normalize_executable(command[0]) if command else ""
    if executable in SHELL_INTERPRETERS:
        errors.append(
            f"{label}.conversion.command must not use a shell interpreter: {executable}"
        )

    if executable in NETWORK_TOOLS:
        errors.append(
            f"{label}.conversion.command must not use a network tool: {executable}"
        )

    normalized_tool = (
        normalize_executable(tool) if isinstance(tool, str) and tool.strip() else ""
    )
    if normalized_tool and normalized_tool != executable:
        errors.append(
            f"{label}.conversion.tool must match command executable {command[0]!r}"
        )

    has_source = any("{source}" in arg for arg in command if isinstance(arg, str))
    has_output = any("{output}" in arg for arg in command if isinstance(arg, str))
    if not has_source:
        errors.append(
            f"{label}.conversion.command must include a {{source}} placeholder"
        )
    if not has_output:
        errors.append(
            f"{label}.conversion.command must include an {{output}} placeholder"
        )

    if normalized_tool == "ffmpeg":
        validate_ffmpeg_determinism(name, command, errors)
    elif normalized_tool == "magick":
        validate_magick_determinism(name, command, errors)
    elif normalized_tool == "cwebp":
        validate_cwebp_determinism(name, command, errors)
    elif normalized_tool == "gif2webp":
        validate_gif2webp_determinism(name, command, errors)
    elif normalized_tool == "avifenc":
        validate_avifenc_determinism(name, command, errors)

    decode_verification = recipe.get("decode_verification")
    if not isinstance(decode_verification, dict):
        errors.append(f"{label}.decode_verification must be an object")
    else:
        validate_decode_verification(name, decode_verification, errors)

    structural_verification = recipe.get("structural_verification")
    if name == "webp_animated":
        if not isinstance(structural_verification, dict):
            errors.append(f"{label}.structural_verification must be an object")
        else:
            validate_structural_verification(name, structural_verification, errors)
    elif "structural_verification" in recipe:
        errors.append(
            f"{label}.structural_verification is only supported for recipe 'webp_animated'"
        )

    constraints = recipe.get("constraints")
    if not isinstance(constraints, list) or not constraints:
        errors.append(f"{label}.constraints must be a non-empty list")
    else:
        has_tool_boundary = False
        has_decoder_boundary = False
        has_structural_boundary = False
        for index, constraint in enumerate(constraints):
            if not isinstance(constraint, str) or not constraint.strip():
                errors.append(
                    f"{label}.constraints[{index}] must be a non-empty string"
                )
                continue
            lowered_constraint = constraint.lower()
            has_tool_boundary = has_tool_boundary or (
                "tool version" in lowered_constraint
                and "output hash" in lowered_constraint
            )
            has_decoder_boundary = (
                has_decoder_boundary or "decode verification" in lowered_constraint
            )
            has_structural_boundary = (
                has_structural_boundary
                or "structural verification" in lowered_constraint
            )
        if not has_tool_boundary:
            errors.append(
                f"{label}.constraints must document manifest tool-version/output-hash stamping"
            )
        if not has_decoder_boundary:
            errors.append(
                f"{label}.constraints must document the decode-verification boundary"
            )
        if name == "webp_animated" and not has_structural_boundary:
            errors.append(
                f"{label}.constraints must document the structural-verification boundary"
            )


def validate_decode_verification(
    name: str, decode_verification: dict[str, Any], errors: list[str]
) -> None:
    label = f"recipes[{name}].decode_verification"

    tool = decode_verification.get("tool")
    if not isinstance(tool, str) or not tool.strip():
        errors.append(f"{label}.tool must be a non-empty string")

    command = decode_verification.get("command")
    if not isinstance(command, list) or not command:
        errors.append(f"{label}.command must be a non-empty list")
        return

    for index, arg in enumerate(command):
        if not isinstance(arg, str):
            errors.append(f"{label}.command[{index}] must be a string")
            continue
        lowered_arg = arg.lower()
        if (
            "http://" in lowered_arg
            or "https://" in lowered_arg
            or "ftp://" in lowered_arg
        ):
            errors.append(f"{label}.command[{index}] must not contain a network URL")

    if not is_string_list(command):
        return

    executable = normalize_executable(command[0]) if command else ""
    if executable in SHELL_INTERPRETERS:
        errors.append(f"{label}.command must not use a shell interpreter: {executable}")

    if executable in NETWORK_TOOLS:
        errors.append(f"{label}.command must not use a network tool: {executable}")

    normalized_tool = (
        normalize_executable(tool) if isinstance(tool, str) and tool.strip() else ""
    )
    if normalized_tool and normalized_tool != executable:
        errors.append(f"{label}.tool must match command executable {command[0]!r}")

    has_output = any("{output}" in arg for arg in command if isinstance(arg, str))
    if not has_output:
        errors.append(f"{label}.command must include an {{output}} placeholder")

    if "{source}" in " ".join(arg.lower() for arg in command if isinstance(arg, str)):
        errors.append(f"{label}.command must not include a {{source}} placeholder")


def validate_structural_verification(
    name: str, structural_verification: dict[str, Any], errors: list[str]
) -> None:
    label = f"recipes[{name}].structural_verification"
    verification_type = structural_verification.get("type")
    if verification_type != WEBP_ANIMATION_STRUCTURAL_VERIFICATION_TYPE:
        errors.append(
            f"{label}.type must be {WEBP_ANIMATION_STRUCTURAL_VERIFICATION_TYPE!r}"
        )
    tool = structural_verification.get("tool")
    if tool != WEBP_STRUCTURAL_VERIFICATION_TOOL:
        errors.append(f"{label}.tool must be {WEBP_STRUCTURAL_VERIFICATION_TOOL!r}")
    min_anmf_frames = structural_verification.get("min_anmf_frames")
    if (
        isinstance(min_anmf_frames, bool)
        or not isinstance(min_anmf_frames, int)
        or min_anmf_frames < 2
    ):
        errors.append(f"{label}.min_anmf_frames must be an integer >= 2")
    if structural_verification.get("requires_vp8x_animation_flag") is not True:
        errors.append(f"{label}.requires_vp8x_animation_flag must be true")
    if structural_verification.get("requires_anim_chunk") is not True:
        errors.append(f"{label}.requires_anim_chunk must be true")


def validate_ffmpeg_determinism(
    name: str, command: list[str], errors: list[str]
) -> None:
    label = f"recipes[{name}].conversion.command"
    if "-nostdin" not in command:
        errors.append(
            f"{label} ffmpeg recipe must include -nostdin for deterministic non-interactive execution"
        )
    if "-y" not in command:
        errors.append(
            f"{label} ffmpeg recipe must include -y to overwrite without prompting"
        )
    if "-threads" not in command:
        errors.append(
            f"{label} ffmpeg recipe must include -threads for deterministic threading control"
        )
    else:
        threads_index = command.index("-threads")
        if threads_index + 1 >= len(command):
            errors.append(f"{label} ffmpeg recipe -threads must be followed by a value")
        else:
            threads_value = command[threads_index + 1]
            if threads_value != "1":
                errors.append(
                    f"{label} ffmpeg recipe -threads must be 1 for determinism, got {threads_value!r}"
                )

    if "-bitexact" not in command:
        errors.append(f"{label} ffmpeg recipe must include -bitexact")
    if not flag_value_present(command, "-fflags", "+bitexact"):
        errors.append(f"{label} ffmpeg recipe must include -fflags +bitexact")
    if not flag_value_present(command, "-flags", "+bitexact"):
        errors.append(f"{label} ffmpeg recipe must include -flags +bitexact")
    if not flag_value_present(command, "-map_metadata", "-1"):
        errors.append(
            f"{label} ffmpeg recipe must strip metadata with -map_metadata -1"
        )
    if not flag_value_present(command, "-map_chapters", "-1"):
        errors.append(
            f"{label} ffmpeg recipe must strip chapters with -map_chapters -1"
        )
    if name == "mkv" and not flag_value_present(command, "-write_crc32", "0"):
        errors.append(
            f"{label} mkv recipe must disable Matroska CRC elements with -write_crc32 0 before UID normalization"
        )


def validate_magick_determinism(
    name: str, command: list[str], errors: list[str]
) -> None:
    label = f"recipes[{name}].conversion.command"
    if "-strip" not in command:
        errors.append(
            f"{label} ImageMagick recipe must include -strip to remove volatile metadata"
        )
    set_fields = values_after_flag(command, "+set")
    missing_fields = sorted(MAGICK_VOLATILE_DATE_FIELDS - set(set_fields))
    if missing_fields:
        errors.append(
            f"{label} ImageMagick recipe must clear volatile fields with +set: {missing_fields}"
        )


def validate_cwebp_determinism(
    name: str, command: list[str], errors: list[str]
) -> None:
    label = f"recipes[{name}].conversion.command"
    if "-mt" in command:
        errors.append(f"{label} cwebp recipe must not enable multithreading with -mt")
    if not flag_value_present(command, "-metadata", "none"):
        errors.append(f"{label} cwebp recipe must strip metadata with -metadata none")


def validate_gif2webp_determinism(
    name: str, command: list[str], errors: list[str]
) -> None:
    label = f"recipes[{name}].conversion.command"
    if "-mt" in command:
        errors.append(
            f"{label} gif2webp recipe must not enable multithreading with -mt"
        )
    if not flag_value_present(command, "-metadata", "none"):
        errors.append(
            f"{label} gif2webp recipe must strip metadata with -metadata none"
        )


def validate_avifenc_determinism(
    name: str, command: list[str], errors: list[str]
) -> None:
    label = f"recipes[{name}].conversion.command"
    if not flag_value_present(command, "--codec", "aom"):
        errors.append(
            f"{label} avifenc recipe must include --codec aom to avoid host-default encoder drift"
        )
    if not flag_value_present(command, "--speed", "6"):
        errors.append(
            f"{label} avifenc recipe must include --speed 6 to pin encoder speed defaults"
        )
    if not flag_value_present(command, "--jobs", "1"):
        errors.append(
            f"{label} avifenc recipe must include --jobs 1 for deterministic threading control"
        )
    for flag in ("--ignore-exif", "--ignore-xmp"):
        if flag not in command:
            errors.append(
                f"{label} avifenc recipe must include {flag} to strip volatile metadata"
            )


def flag_value_present(command: list[str], flag: str, expected_value: str) -> bool:
    return any(
        index + 1 < len(command)
        and command[index] == flag
        and command[index + 1] == expected_value
        for index in range(len(command))
    )


def values_after_flag(command: list[str], flag: str) -> list[str]:
    return [
        command[index + 1]
        for index in range(len(command) - 1)
        if command[index] == flag
    ]


def normalize_executable(value: str) -> str:
    executable = value.replace("\\", "/").rsplit("/", 1)[-1].lower()
    for suffix in EXECUTABLE_SUFFIXES:
        if executable.endswith(suffix):
            return executable[: -len(suffix)]
    return executable


def recipe_key_for_manifest_item(item: dict[str, Any]) -> str:
    fmt = str(item.get("format") or "").lower()
    if fmt == "webp":
        return "webp_animated" if item.get("kind") == "animated_image" else "webp_still"
    return fmt


def validate_manifest_parity(
    payload: dict[str, Any], manifest_root: Path = DEFAULT_MANIFEST_ROOT
) -> list[str]:
    errors: list[str] = []
    recipes = payload.get("recipes")
    if not isinstance(recipes, dict):
        return ["recipes must be an object"]
    if not manifest_root.is_dir():
        return [f"Manifest directory not found: {manifest_root}"]

    manifest_paths = sorted(manifest_root.glob("*.manifest.json"))
    if not manifest_paths:
        return [f"No *.manifest.json files found in {manifest_root}"]

    for manifest_path in manifest_paths:
        try:
            with manifest_path.open("r", encoding="utf-8") as handle:
                manifest = json.load(handle, parse_constant=reject_json_constant)
        except (OSError, json.JSONDecodeError, CatalogValidationError) as exc:
            errors.append(f"{manifest_path.name}: unable to load manifest: {exc}")
            continue
        if not isinstance(manifest, dict) or not isinstance(
            manifest.get("items"), list
        ):
            errors.append(f"{manifest_path.name}: manifest must contain an items list")
            continue

        for item in manifest["items"]:
            if not isinstance(item, dict):
                continue
            conversion = item.get("conversion")
            if not isinstance(conversion, dict):
                continue
            recipe_key = recipe_key_for_manifest_item(item)
            recipe = recipes.get(recipe_key)
            if not isinstance(recipe, dict):
                continue
            recipe_conversion = recipe.get("conversion")
            if not isinstance(recipe_conversion, dict):
                continue
            item_tool = conversion.get("tool")
            recipe_tool = recipe_conversion.get("tool")
            if not (isinstance(item_tool, str) and isinstance(recipe_tool, str)):
                continue
            if normalize_executable(item_tool) != normalize_executable(recipe_tool):
                continue

            item_id = item.get("id", "<unknown>")
            item_label = f"{manifest_path.name}:{item_id} (recipe {recipe_key!r})"
            if conversion.get("command") != recipe_conversion.get("command"):
                errors.append(
                    f"{item_label}: conversion.command diverges from derived-recipes.json"
                )

            item_decode = conversion.get("decode_verification")
            recipe_decode = recipe.get("decode_verification")
            if isinstance(recipe_decode, dict):
                if not isinstance(item_decode, dict):
                    errors.append(
                        f"{item_label}: missing decode_verification required by derived-recipes.json"
                    )
                else:
                    item_decode_tool = item_decode.get("tool")
                    recipe_decode_tool = recipe_decode.get("tool")
                    if (
                        isinstance(item_decode_tool, str)
                        and isinstance(recipe_decode_tool, str)
                        and normalize_executable(item_decode_tool)
                        != normalize_executable(recipe_decode_tool)
                    ):
                        errors.append(
                            f"{item_label}: decode_verification.tool diverges from derived-recipes.json"
                        )
                    if item_decode.get("command") != recipe_decode.get("command"):
                        errors.append(
                            f"{item_label}: decode_verification.command diverges from derived-recipes.json"
                        )

    return errors


def validate_catalog(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    validate_schema_version(payload, errors)

    recipes = payload.get("recipes")
    if not isinstance(recipes, dict):
        errors.append("recipes must be an object")
        return errors

    validate_coverage(recipes, errors)

    for name, recipe in recipes.items():
        validate_recipe_format(name, recipe, errors)

    return errors


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Validate the derived-media recipe catalog."
    )
    parser.add_argument(
        "catalog_path",
        nargs="?",
        type=Path,
        default=DEFAULT_CATALOG_PATH,
    )
    parser.add_argument(
        "--manifests",
        type=Path,
        default=DEFAULT_MANIFEST_ROOT,
        help="Directory of corpus manifests to check for recipe command parity.",
    )
    args = parser.parse_args()
    catalog_path = args.catalog_path

    if not catalog_path.is_file():
        print(f"Catalog not found: {catalog_path}", file=sys.stderr)
        return 1

    try:
        payload = load_catalog(catalog_path)
    except CatalogValidationError as exc:
        print(f"Catalog load failed: {exc}", file=sys.stderr)
        return 1

    errors = validate_catalog(payload)
    if not errors:
        errors.extend(validate_manifest_parity(payload, args.manifests))
    if errors:
        print("Derived-recipe catalog validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1

    print("Derived-recipe catalog validation passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
