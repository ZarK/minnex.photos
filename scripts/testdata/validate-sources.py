#!/usr/bin/env python3
"""Validate the source registry and its attribution artifacts."""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SOURCES = ROOT / "testdata" / "sources" / "sources.yaml"
DEFAULT_CITATIONS = ROOT / "testdata" / "sources" / "citations.bib"
SUPPORTED_PROFILES = {
    "smoke",
    "standard",
    "extended-formats",
    "realworld",
    "retrieval",
    "faces",
    "video",
    "import-10k",
    "scale",
    "negative",
}
SUPPORTED_ACCEPTANCE_FLAGS = {
    "accept-biometric-data",
    "accept-research-video-terms",
}


class SourceValidationError(Exception):
    pass


def parse_scalar(value: str) -> Any:
    value = value.strip()
    if value == "true":
        return True
    if value == "false":
        return False
    if value.isdigit():
        return int(value)
    if len(value) >= 2 and value[0] == value[-1] == '"':
        return value[1:-1]
    return value


def load_registry(path: Path) -> dict[str, Any]:
    if not path.is_file():
        raise SourceValidationError(f"Missing source registry: {path}")

    raw_lines = []
    for line_number, raw in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
        if not raw.strip() or raw.lstrip().startswith("#"):
            continue
        indent = len(raw) - len(raw.lstrip(" "))
        if indent % 2 != 0:
            raise SourceValidationError(
                f"{path}:{line_number}: indentation must use two-space levels"
            )
        raw_lines.append((line_number, indent, raw.strip()))

    root: dict[str, Any] = {}
    stack: list[tuple[int, Any]] = [(-2, root)]

    for index, (line_number, indent, content) in enumerate(raw_lines):
        while stack and indent <= stack[-1][0]:
            stack.pop()
        if not stack:
            raise SourceValidationError(f"{path}:{line_number}: invalid indentation")

        parent = stack[-1][1]
        if content.startswith("- "):
            if not isinstance(parent, list):
                raise SourceValidationError(
                    f"{path}:{line_number}: list item without list parent"
                )
            value = content[2:].strip()
            if not value:
                raise SourceValidationError(f"{path}:{line_number}: empty list item")
            parent.append(parse_scalar(value))
            continue

        if ":" not in content:
            raise SourceValidationError(
                f"{path}:{line_number}: expected key/value entry"
            )
        key, value = content.split(":", 1)
        if not re.fullmatch(r"[A-Za-z0-9_-]+", key):
            raise SourceValidationError(f"{path}:{line_number}: invalid key {key!r}")
        if not isinstance(parent, dict):
            raise SourceValidationError(
                f"{path}:{line_number}: mapping entry without mapping parent"
            )

        value = value.strip()
        if value:
            parent[key] = parse_scalar(value)
            continue

        next_is_list = False
        if index + 1 < len(raw_lines):
            _, next_indent, next_content = raw_lines[index + 1]
            next_is_list = next_indent > indent and next_content.startswith("- ")
        container: dict[str, Any] | list[Any] = [] if next_is_list else {}
        parent[key] = container
        stack.append((indent, container))

    return root


def require_mapping(errors: list[str], value: Any, label: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        errors.append(f"{label} must be a mapping")
        return {}
    return value


def require_string(errors: list[str], value: Any, label: str) -> str:
    if not isinstance(value, str) or not value.strip():
        errors.append(f"{label} must be a non-empty string")
        return ""
    return value


def require_bool(errors: list[str], value: Any, label: str) -> bool | None:
    if not isinstance(value, bool):
        errors.append(f"{label} must be true or false")
        return None
    return value


def validate_sources(
    registry: dict[str, Any], sources_path: Path, citations_path: Path
) -> list[str]:
    errors: list[str] = []
    if registry.get("schema_version") != 1:
        errors.append("schema_version must be 1")

    sources = require_mapping(errors, registry.get("sources"), "sources")
    if not sources:
        errors.append("sources must contain at least one source")

    if not citations_path.is_file():
        errors.append(f"Missing citations file: {citations_path}")
        citation_keys: set[str] = set()
    else:
        citation_keys = set(
            re.findall(r"@\w+\{([^,]+),", citations_path.read_text(encoding="utf-8"))
        )
        if not citation_keys:
            errors.append(f"{citations_path} must contain at least one BibTeX entry")

    source_root = sources_path.parent
    seen_license_ids: set[str] = set()
    for source_id, source_value in sources.items():
        label = f"sources.{source_id}"
        if not re.fullmatch(r"[a-z0-9_]+", source_id):
            errors.append(
                f"{label}: source id must use lowercase letters, digits, and underscores"
            )
        source = require_mapping(errors, source_value, label)

        require_string(errors, source.get("name"), f"{label}.name")
        homepage = require_string(errors, source.get("homepage"), f"{label}.homepage")
        if homepage and not homepage.startswith("https://"):
            errors.append(f"{label}.homepage must use https://")
        source_type = require_string(errors, source.get("type"), f"{label}.type")
        redistribution = source.get("redistribution")
        if source_id == "owner_provider" or source_type == "owner_provider_intake":
            if redistribution != "owner_provider_approved":
                errors.append(f"{label}.redistribution must be owner_provider_approved")
        elif redistribution != "download_by_script":
            errors.append(f"{label}.redistribution must be download_by_script")

        profiles = source.get("setup_profiles")
        if not isinstance(profiles, list) or not profiles:
            errors.append(f"{label}.setup_profiles must be a non-empty list")
            profiles = []
        else:
            for profile in profiles:
                if profile not in SUPPORTED_PROFILES:
                    errors.append(
                        f"{label}.setup_profiles has unsupported profile {profile!r}"
                    )

        license_model = require_mapping(
            errors, source.get("license"), f"{label}.license"
        )
        license_id = require_string(
            errors, license_model.get("id"), f"{label}.license.id"
        )
        if license_id:
            if not re.fullmatch(r"[a-z0-9][a-z0-9-]*", license_id):
                errors.append(
                    f"{label}.license.id must use lowercase letters, digits, and hyphens"
                )
            if license_id in seen_license_ids:
                errors.append(f"{label}.license.id duplicates another source")
            seen_license_ids.add(license_id)
        require_string(errors, license_model.get("summary"), f"{label}.license.summary")
        require_bool(
            errors,
            license_model.get("attribution_required"),
            f"{label}.license.attribution_required",
        )

        license_file = require_string(
            errors, license_model.get("license_file"), f"{label}.license.license_file"
        )
        license_text: str | None = None
        if license_file:
            license_path = (source_root / license_file).resolve()
            try:
                license_path.relative_to(source_root.resolve())
            except ValueError:
                errors.append(
                    f"{label}.license.license_file must stay under {source_root}"
                )
            if not license_path.is_file():
                errors.append(
                    f"{label}.license.license_file does not exist: {license_file}"
                )
            else:
                license_text = license_path.read_text(encoding="utf-8")
                if "License model id:" not in license_text:
                    errors.append(
                        f"{license_file} must include a License model id line"
                    )
                if license_id and license_id not in license_text:
                    errors.append(
                        f"{license_file} must mention license id {license_id}"
                    )

        exceptions = license_model.get("exceptions")
        if exceptions is not None:
            if not isinstance(exceptions, dict) or not exceptions:
                errors.append(f"{label}.license.exceptions must be a non-empty mapping")
            else:
                for ext, raw_exception in exceptions.items():
                    exc_label = f"{label}.license.exceptions.{ext}"
                    if not re.fullmatch(r"[a-z0-9]+", ext):
                        errors.append(
                            f"{exc_label}: exception key must use lowercase letters and digits"
                        )
                    exc = require_mapping(errors, raw_exception, exc_label)
                    exc_item_id = require_string(
                        errors, exc.get("item_id"), f"{exc_label}.item_id"
                    )
                    exc_filelist_path = require_string(
                        errors, exc.get("filelist_path"), f"{exc_label}.filelist_path"
                    )
                    exc_license_id = require_string(
                        errors, exc.get("license_id"), f"{exc_label}.license_id"
                    )
                    exc_license_url = require_string(
                        errors, exc.get("license_url"), f"{exc_label}.license_url"
                    )
                    require_string(
                        errors, exc.get("license_name"), f"{exc_label}.license_name"
                    )
                    exc_redistribution = require_string(
                        errors, exc.get("redistribution"), f"{exc_label}.redistribution"
                    )
                    require_string(errors, exc.get("reason"), f"{exc_label}.reason")
                    if exc_license_url and not exc_license_url.startswith("https://"):
                        errors.append(f"{exc_label}.license_url must use https://")
                    if (
                        exc_redistribution
                        and exc_redistribution != "download_by_script"
                    ):
                        errors.append(
                            f"{exc_label}.redistribution must be download_by_script"
                        )
                    if license_text is not None:
                        if exc_item_id and exc_item_id not in license_text:
                            errors.append(
                                f"{license_file} must mention exception item_id {exc_item_id}"
                            )
                        if exc_filelist_path and exc_filelist_path not in license_text:
                            errors.append(
                                f"{license_file} must mention exception filelist_path {exc_filelist_path}"
                            )
                        if exc_license_id and exc_license_id not in license_text:
                            errors.append(
                                f"{license_file} must mention exception license_id {exc_license_id}"
                            )
                        if exc_license_url and exc_license_url not in license_text:
                            errors.append(
                                f"{license_file} must mention exception license_url {exc_license_url}"
                            )

        acceptance = require_mapping(
            errors, license_model.get("acceptance"), f"{label}.license.acceptance"
        )
        acceptance_required = require_bool(
            errors, acceptance.get("required"), f"{label}.license.acceptance.required"
        )
        acceptance_flag = acceptance.get("flag")
        if acceptance_required:
            if acceptance_flag not in SUPPORTED_ACCEPTANCE_FLAGS:
                errors.append(
                    f"{label}.license.acceptance.flag must be one of {sorted(SUPPORTED_ACCEPTANCE_FLAGS)}"
                )
            require_string(
                errors, acceptance.get("reason"), f"{label}.license.acceptance.reason"
            )
        elif acceptance_flag is not None:
            errors.append(
                f"{label}.license.acceptance.flag must be omitted when acceptance is not required"
            )

        data_sensitivity = license_model.get("data_sensitivity")
        if (
            data_sensitivity == "biometric"
            and acceptance_flag != "accept-biometric-data"
        ):
            errors.append(
                f"{label}.license.data_sensitivity biometric requires accept-biometric-data"
            )
        if "faces" in profiles and acceptance_flag != "accept-biometric-data":
            errors.append(
                f"{label}.setup_profiles faces requires accept-biometric-data"
            )
        if (
            source_id in {"ucf101", "hmdb51"}
            and acceptance_flag != "accept-research-video-terms"
        ):
            errors.append(f"{label} requires accept-research-video-terms")

        citation = require_mapping(errors, source.get("citation"), f"{label}.citation")
        citation_required = require_bool(
            errors, citation.get("required"), f"{label}.citation.required"
        )
        if citation_required is not True:
            errors.append(f"{label}.citation.required must be true")
        preferred = require_string(
            errors, citation.get("preferred"), f"{label}.citation.preferred"
        )
        keys = citation.get("keys")
        if not isinstance(keys, list) or not keys:
            errors.append(f"{label}.citation.keys must be a non-empty list")
            keys = []
        if preferred and preferred not in keys:
            errors.append(f"{label}.citation.preferred must be present in keys")
        for key in keys:
            if not isinstance(key, str) or not re.fullmatch(r"[A-Za-z0-9_:-]+", key):
                errors.append(f"{label}.citation.keys contains invalid key {key!r}")
            elif key not in citation_keys:
                errors.append(
                    f"{label}.citation key {key!r} is missing from {citations_path}"
                )

    return errors


def main() -> int:
    parser = argparse.ArgumentParser(description="Validate source registry metadata.")
    parser.add_argument("--sources", type=Path, default=DEFAULT_SOURCES)
    parser.add_argument("--citations", type=Path, default=DEFAULT_CITATIONS)
    args = parser.parse_args()

    try:
        registry = load_registry(args.sources)
    except SourceValidationError as exc:
        print(f"Source validation failed: {exc}", file=sys.stderr)
        return 1

    errors = validate_sources(registry, args.sources, args.citations)
    if errors:
        print("Source validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1

    source_count = len(registry["sources"])
    print(f"Source validation passed for {source_count} sources.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
