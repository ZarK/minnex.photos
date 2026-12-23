#!/usr/bin/env python3
"""Initialize test media corpus directories for a selected profile."""

from __future__ import annotations

import argparse
import base64
import binascii
import contextlib
import hashlib
import ipaddress
import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path
from typing import Any

import media_tools


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SOURCES = ROOT / "testdata" / "sources" / "sources.yaml"
DEFAULT_CITATIONS = ROOT / "testdata" / "sources" / "citations.bib"
DEFAULT_CORPUS_ROOT = ROOT / "testdata" / "corpora"
DEFAULT_CACHE_ROOT = ROOT / ".cache" / "minnex-testdata"
DEFAULT_MANIFEST_ROOT = ROOT / "testdata" / "manifests"
SUPPORTED_PROFILES = (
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
    "all",
)
REQUIRED_MANIFEST_PROFILES = {
    "standard",
    "extended-formats",
    "retrieval",
    "faces",
    "video",
    "realworld",
    "import-10k",
    "negative",
}
DOWNLOAD_CHUNK_SIZE = 1024 * 1024
DOWNLOAD_RETRY_STATUS_CODES = {429, 503}
DOWNLOAD_RETRY_DELAYS = [3.0, 9.0, 18.0]
SHA256_HEX_RE = r"^[0-9a-fA-F]{64}$"
TRUE_ENV_VALUES = {"1", "true", "yes", "on"}
TEST_TOOL_MODE = "offline-validation"
LOCAL_FILE_HOSTS = {"", "localhost"}
MAX_REPORTED_MANIFEST_ERRORS = 20


def load_testdata_module(module_name: str, filename: str) -> Any:
    module_path = Path(__file__).with_name(filename)
    spec = importlib.util.spec_from_file_location(module_name, module_path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Unable to load {module_path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


def load_source_validator() -> Any:
    return load_testdata_module("validate_sources", "validate-sources.py")


def load_corpus_manifest_validator() -> Any:
    return load_testdata_module(
        "validate_corpus_manifest_schema", "validate-corpus-manifest-schema.py"
    )


def load_group_manifest_validator() -> Any:
    return load_testdata_module(
        "validate_group_manifest_schema", "validate-group-manifest-schema.py"
    )


def load_scale_corpus_builder() -> Any:
    return load_testdata_module("build_scale_corpus", "build-scale-corpus.py")


def load_db_scale_seeder() -> Any:
    return load_testdata_module("seed_db_scale", "seed-db-scale.py")


def load_scale_controls() -> Any:
    return load_testdata_module("scale_controls", "scale_controls.py")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Set up test media corpus directories."
    )
    parser.add_argument(
        "--profile",
        choices=SUPPORTED_PROFILES,
        help="Corpus profile to initialize.",
    )
    parser.add_argument(
        "--list-profiles",
        action="store_true",
        help="Print supported profiles and exit.",
    )
    parser.add_argument(
        "--sources",
        type=Path,
        default=DEFAULT_SOURCES,
        help="Path to testdata/sources/sources.yaml.",
    )
    parser.add_argument(
        "--citations",
        type=Path,
        default=DEFAULT_CITATIONS,
        help="Path to testdata/sources/citations.bib.",
    )
    parser.add_argument(
        "--corpus-root",
        type=Path,
        default=DEFAULT_CORPUS_ROOT,
        help="Directory that contains materialized corpus profiles.",
    )
    parser.add_argument(
        "--manifest-root",
        type=Path,
        default=DEFAULT_MANIFEST_ROOT,
        help="Directory containing checked-in manifest and group JSON files.",
    )
    parser.add_argument(
        "--cache-root",
        type=Path,
        default=DEFAULT_CACHE_ROOT,
        help="Disposable cache root for downloads, extracted files, and locks.",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Validate inputs and print planned paths without writing files.",
    )
    parser.add_argument(
        "--items",
        type=int,
        default=None,
        help="Requested scale item count for --profile scale materialization.",
    )
    parser.add_argument(
        "--scale-materialization-mode",
        choices=("auto", "hardlink", "copy"),
        default="auto",
        help="Scale profile materialization mode: prefer hardlinks, require hardlinks, or force copy fallback.",
    )
    parser.add_argument(
        "--scale-mode",
        choices=("filesystem", "db"),
        default="filesystem",
        help="Scale profile mode: filesystem hardlink/copy corpus or db_scale database seed artifact.",
    )
    parser.add_argument(
        "--duplicate-density",
        type=float,
        default=None,
        help="Scale duplicate density control from 0.0 to 1.0 for generated filesystem manifests and db_scale rows.",
    )
    parser.add_argument(
        "--facet-cardinality",
        type=int,
        default=None,
        help="Scale facet cardinality control; 0 disables generated scale_facet_bucket values.",
    )
    parser.add_argument(
        "--accept-biometric-data",
        action="store_true",
        help="Acknowledge biometric face data terms. Enforcement is added by test media corpus.2.4.",
    )
    parser.add_argument(
        "--accept-research-video-terms",
        action="store_true",
        help="Acknowledge research video dataset terms. Enforcement is added by test media corpus.2.4.",
    )
    parser.add_argument(
        "--accept-licenses",
        action="store_true",
        help="Acknowledge all gated source terms. Enforcement is added by test media corpus.2.4.",
    )
    parser.add_argument(
        "--download-url",
        help="Download one URL into the cache. Manifest-driven downloads are added by later tasks.",
    )
    parser.add_argument(
        "--download-name",
        help="Optional cache filename for --download-url. Defaults to the URL basename or URL hash.",
    )
    parser.add_argument(
        "--download-sha256",
        help="Expected SHA-256 for --download-url. A mismatch fails setup.",
    )
    parser.add_argument(
        "--verify-file",
        type=Path,
        action="append",
        default=[],
        help="Final corpus file to verify. May be repeated with matching --expected-sha256.",
    )
    parser.add_argument(
        "--expected-sha256",
        action="append",
        default=[],
        help="Expected SHA-256 for a --verify-file entry. May be repeated.",
    )
    return parser.parse_args()


def selected_sources(registry: dict[str, Any], profile: str) -> list[str]:
    source_ids = []
    for source_id, source in registry["sources"].items():
        profiles = source.get("setup_profiles", [])
        if profile == "all" or profile in profiles:
            source_ids.append(source_id)
    return sorted(source_ids)


def source_by_id(registry: dict[str, Any], source_id: str) -> dict[str, Any]:
    return registry["sources"][source_id]


def license_acceptance(source: dict[str, Any]) -> dict[str, Any]:
    return source.get("license", {}).get("acceptance", {})


def required_acceptance_flags(
    registry: dict[str, Any], source_ids: list[str]
) -> dict[str, list[str]]:
    required: dict[str, list[str]] = {}
    for source_id in source_ids:
        acceptance = license_acceptance(source_by_id(registry, source_id))
        if acceptance.get("required"):
            flag = acceptance.get("flag")
            if flag:
                required.setdefault(flag, []).append(source_id)
    return {flag: sorted(ids) for flag, ids in sorted(required.items())}


def validate_license_gates(
    profile: str, registry: dict[str, Any], source_ids: list[str], flags: list[str]
) -> list[str]:
    accepted = set(flags)
    required = required_acceptance_flags(registry, source_ids)
    errors = []

    if profile == "all" and "accept-licenses" not in accepted:
        errors.append("--profile all requires --accept-licenses")

    if "accept-licenses" in accepted:
        return errors

    for flag, gated_source_ids in required.items():
        if flag not in accepted:
            source_names = ", ".join(
                source_by_id(registry, source_id)["name"]
                for source_id in gated_source_ids
            )
            errors.append(f"{source_names} requires --{flag}")
    return errors


def profile_manifest_paths(
    profile: str, suffix: str, manifest_root: Path
) -> list[Path]:
    if profile == "all":
        return sorted(manifest_root.glob(f"*.{suffix}.json"))
    path = manifest_root / f"{profile}.{suffix}.json"
    return [path] if path.is_file() else []


def missing_profile_manifest_errors(
    profile: str, suffix: str, manifest_root: Path, paths: list[Path]
) -> list[str]:
    manifest_label = "corpus manifest" if suffix == "manifest" else "group manifest"
    if paths:
        return []
    if profile == "all":
        return [f"No {manifest_label}s found in {manifest_root}"]
    if profile in REQUIRED_MANIFEST_PROFILES:
        expected_path = manifest_root / f"{profile}.{suffix}.json"
        return [f"Missing required {profile!r} {manifest_label}: {expected_path}"]
    return []


def schema_path_from_manifest_root(
    manifest_root: Path, schema_filename: str, fallback: Path
) -> Path:
    candidate = manifest_root / schema_filename
    return candidate if candidate.is_file() else fallback


def validate_setup_manifests(profile: str, manifest_root: Path) -> list[str]:
    errors: list[str] = []
    resolved_manifest_root = manifest_root.resolve()

    corpus_validator = load_corpus_manifest_validator()
    group_validator = load_group_manifest_validator()

    try:
        corpus_schema_path = schema_path_from_manifest_root(
            resolved_manifest_root,
            "corpus-manifest.schema.json",
            corpus_validator.DEFAULT_SCHEMA,
        )
        corpus_schema = corpus_validator.load_json_object(corpus_schema_path)
        errors.extend(corpus_validator.validate_schema(corpus_schema))
        corpus_paths = profile_manifest_paths(
            profile, "manifest", resolved_manifest_root
        )
        errors.extend(
            missing_profile_manifest_errors(
                profile, "manifest", resolved_manifest_root, corpus_paths
            )
        )
        if corpus_paths:
            errors.extend(
                corpus_validator.validate_manifest_instances(
                    corpus_schema, resolved_manifest_root, corpus_paths
                )
            )

        group_schema_path = schema_path_from_manifest_root(
            resolved_manifest_root,
            "group-manifest.schema.json",
            group_validator.DEFAULT_SCHEMA,
        )
        group_schema = group_validator.load_json_object(group_schema_path)
        errors.extend(group_validator.validate_schema(group_schema))
        group_paths = profile_manifest_paths(profile, "groups", resolved_manifest_root)
        errors.extend(
            missing_profile_manifest_errors(
                profile, "groups", resolved_manifest_root, group_paths
            )
        )
        if (
            profile != "all"
            and profile not in REQUIRED_MANIFEST_PROFILES
            and corpus_paths
            and not group_paths
        ):
            errors.append(
                f"Missing group manifest for profile {profile!r}: {resolved_manifest_root / f'{profile}.groups.json'}"
            )
        if (
            profile != "all"
            and profile not in REQUIRED_MANIFEST_PROFILES
            and group_paths
            and not corpus_paths
        ):
            errors.append(
                f"Missing corpus manifest for profile {profile!r}: {resolved_manifest_root / f'{profile}.manifest.json'}"
            )
        if group_paths:
            errors.extend(
                group_validator.validate_manifest_instances(
                    group_schema, resolved_manifest_root, group_paths
                )
            )
    except (
        OSError,
        json.JSONDecodeError,
        corpus_validator.SchemaValidationError,
        group_validator.SchemaValidationError,
        corpus_validator.schema_validation.SchemaValidationError,
        group_validator.schema_validation.SchemaValidationError,
    ) as exc:
        errors.append(str(exc))

    return errors


def scale_template_profile(manifest_root: Path) -> str:
    resolved_manifest_root = manifest_root.resolve()
    if (resolved_manifest_root / "import-10k.manifest.json").is_file() and (
        resolved_manifest_root / "import-10k.groups.json"
    ).is_file():
        return "import-10k"
    return "standard"


def license_summary(
    registry: dict[str, Any], source_ids: list[str]
) -> list[dict[str, Any]]:
    rows = []
    for source_id in source_ids:
        source = source_by_id(registry, source_id)
        license_model = source.get("license", {})
        acceptance = license_model.get("acceptance", {})
        rows.append(
            {
                "source_id": source_id,
                "name": source["name"],
                "license_id": license_model.get("id", ""),
                "summary": license_model.get("summary", ""),
                "acceptance_required": bool(acceptance.get("required")),
                "acceptance_flag": acceptance.get("flag"),
            }
        )
    return rows


def print_license_summary(rows: list[dict[str, Any]]) -> None:
    print("License summary:")
    for row in rows:
        gate = (
            f"gated by --{row['acceptance_flag']}"
            if row["acceptance_required"]
            else "no gate"
        )
        print(f"- {row['source_id']}: {row['license_id']} ({gate})")
        print(f"  {row['summary']}")


def cache_layout(cache_root: Path) -> dict[str, Path]:
    return {
        "downloads": cache_root / "downloads",
        "extracted": cache_root / "extracted",
        "locks": cache_root / "locks",
    }


def env_flag_enabled(name: str) -> bool:
    return os.environ.get(name, "").strip().lower() in TRUE_ENV_VALUES


def url_requires_network(url: str) -> bool:
    parsed = urllib.parse.urlparse(url)
    if parsed.scheme == "":
        return False
    if parsed.scheme == "file":
        host = (parsed.hostname or "").strip().lower()
        if host in LOCAL_FILE_HOSTS:
            return False
        try:
            return not ipaddress.ip_address(host).is_loopback
        except ValueError:
            return True
    return True


def offline_guard_error(url: str) -> str | None:
    if env_flag_enabled("MINNEX_DISABLE_NETWORK") and url_requires_network(url):
        return (
            "MINNEX_DISABLE_NETWORK is enabled and blocks network downloads during tests. "
            f"Refusing to fetch {url!r}; run corpus setup/update commands outside the offline test environment."
        )
    return None


def test_environment(corpus_dir: Path) -> dict[str, str]:
    return {
        "MINNEX_LIBRARY_SOURCE_ROOT": str(corpus_dir),
        "MINNEX_PROCESSING_PROFILE": TEST_TOOL_MODE,
        "MINNEX_DISABLE_NETWORK": "1",
    }


def print_test_environment(env: dict[str, str]) -> None:
    print("Offline test environment:")
    for name in (
        "MINNEX_LIBRARY_SOURCE_ROOT",
        "MINNEX_PROCESSING_PROFILE",
        "MINNEX_DISABLE_NETWORK",
    ):
        print(f"- {name}={env[name]}")


def cache_download_name(url: str, explicit_name: str | None) -> str:
    if explicit_name:
        name = explicit_name
    else:
        parsed = urllib.parse.urlparse(url)
        name = Path(urllib.parse.unquote(parsed.path)).name
        if not name:
            name = hashlib.sha256(url.encode("utf-8")).hexdigest()
    if name in {"", ".", ".."} or "/" in name or "\\" in name:
        raise ValueError(f"Invalid download cache name: {name!r}")
    return name


def normalize_sha256(value: str, label: str) -> str:
    if not re.fullmatch(SHA256_HEX_RE, value):
        raise ValueError(f"{label} must be a 64-character SHA-256 hex digest")
    return value.lower()


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(DOWNLOAD_CHUNK_SIZE), b""):
            digest.update(chunk)
    return digest.hexdigest()


def verify_sha256(path: Path, expected: str, label: str) -> str:
    if not path.is_file():
        raise FileNotFoundError(f"{label} does not exist: {path}")
    normalized = normalize_sha256(expected, label)
    actual = sha256_file(path)
    if actual != normalized:
        raise ValueError(
            f"{label} SHA-256 mismatch for {path}: expected {normalized}, actual {actual}"
        )
    return actual


def verify_byte_size(path: Path, expected: int, label: str) -> None:
    if not path.is_file():
        raise FileNotFoundError(f"{label} does not exist: {path}")
    actual = path.stat().st_size
    if actual != expected:
        raise ValueError(
            f"{label} byte-size mismatch for {path}: expected {expected}, actual {actual}"
        )


def file_matches(path: Path, expected_sha256: str, expected_byte_size: int) -> bool:
    return (
        path.is_file()
        and path.stat().st_size == expected_byte_size
        and sha256_file(path) == expected_sha256.lower()
    )


def archive_source_url(archive_url: str, archive_member: str) -> str:
    return f"{archive_url}#{urllib.parse.quote(archive_member, safe='/')}"


@contextlib.contextmanager
def download_lock(lock_path: Path) -> Any:
    lock_path.parent.mkdir(parents=True, exist_ok=True)
    try:
        fd = os.open(lock_path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
    except FileExistsError as exc:
        raise RuntimeError(f"Download lock already exists: {lock_path}") from exc
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            handle.write(f"pid={os.getpid()}\n")
        yield
    finally:
        with contextlib.suppress(FileNotFoundError):
            lock_path.unlink()


def open_url(url: str, resume_from: int) -> Any:
    headers = {
        "User-Agent": "Minnex.Photos test media setup/1.0 (https://github.com/ZarK/minnex.photos; local corpus setup)"
    }
    if resume_from:
        headers["Range"] = f"bytes={resume_from}-"
    request = urllib.request.Request(url, headers=headers)
    return urllib.request.urlopen(request, timeout=60)


def open_url_with_retries(url: str, resume_from: int) -> Any:
    for delay in DOWNLOAD_RETRY_DELAYS:
        try:
            return open_url(url, resume_from)
        except urllib.error.HTTPError as exc:
            if exc.code not in DOWNLOAD_RETRY_STATUS_CODES:
                raise
            exc.close()
            time.sleep(delay)
    try:
        return open_url(url, resume_from)
    except urllib.error.HTTPError as exc:
        if exc.code in DOWNLOAD_RETRY_STATUS_CODES:
            raise RuntimeError(
                f"Unable to open download URL after retries: {url}"
            ) from exc
        raise


def download_to_cache(
    url: str, cache_root: Path, explicit_name: str | None = None
) -> Path:
    layout = cache_layout(cache_root)
    for path in layout.values():
        path.mkdir(parents=True, exist_ok=True)

    name = cache_download_name(url, explicit_name)
    destination = layout["downloads"] / name
    partial = destination.with_name(f"{destination.name}.part")
    lock_path = layout["locks"] / f"{name}.lock"

    if destination.exists():
        return destination

    with download_lock(lock_path):
        if destination.exists():
            return destination

        resume_from = partial.stat().st_size if partial.exists() else 0
        try:
            response = open_url_with_retries(url, resume_from)
        except urllib.error.HTTPError as exc:
            if resume_from and exc.code == 416:
                partial.replace(destination)
                return destination
            raise

        status = getattr(response, "status", None)
        if resume_from and status != 206:
            response.close()
            partial.unlink(missing_ok=True)
            resume_from = 0
            response = open_url_with_retries(url, 0)

        with response:
            mode = "ab" if resume_from else "wb"
            with partial.open(mode) as handle:
                shutil.copyfileobj(response, handle, length=DOWNLOAD_CHUNK_SIZE)

        partial.replace(destination)
        return destination


def is_safe_relative_path(value: str) -> bool:
    if value.startswith("/") or "\\" in value or "//" in value or value.endswith("/"):
        return False
    return all(part and part not in {".", ".."} for part in value.split("/"))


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


def load_json_object(path: Path) -> dict[str, Any]:
    try:
        payload: Any = json.loads(path.read_text(encoding="utf-8"))
    except OSError as exc:
        raise ValueError(f"Unable to read {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise ValueError(f"Invalid JSON in {path}: {exc}") from exc
    if not isinstance(payload, dict):
        raise ValueError(f"{path} must contain a JSON object")
    return payload


def profile_manifest_download_targets(
    profile: str, manifest_root: Path, corpus_root: Path
) -> list[tuple[str, Path, Path]]:
    paths = profile_manifest_paths(profile, "manifest", manifest_root)
    targets: list[tuple[str, Path, Path]] = []
    for path in paths:
        profile_id = path.name.removesuffix(".manifest.json")
        targets.append((profile_id, path, corpus_root / profile_id))
    return targets


def archive_cache_name(url: str, explicit_name: str | None) -> str:
    name = cache_download_name(url, explicit_name)
    parsed = urllib.parse.urlparse(url)
    archive_suffix = "".join(Path(urllib.parse.unquote(parsed.path)).suffixes)
    if archive_suffix and not name.endswith(archive_suffix):
        return f"{name}{archive_suffix}"
    return name


def manifest_download_items(
    manifest_path: Path,
) -> tuple[list[dict[str, Any]], list[str]]:
    errors: list[str] = []
    try:
        payload = load_json_object(manifest_path)
    except ValueError as exc:
        return [], [str(exc)]
    items = payload.get("items")
    if not isinstance(items, list):
        return [], [f"{manifest_path}: items must be a list"]

    downloads: list[dict[str, Any]] = []
    seen_targets: set[str] = set()
    for index, item in enumerate(items):
        if not isinstance(item, dict) or "download" not in item:
            continue
        if item.get("media_class") != "native_real":
            errors.append(
                f"{manifest_path}: items[{index}].download is only supported for native_real items"
            )
            continue
        if "fixture" in item:
            errors.append(
                f"{manifest_path}: items[{index}] must not declare both download and fixture"
            )
            continue
        item_errors: list[str] = []
        label = f"{manifest_path}: items[{index}]"
        download = item.get("download")
        source = item.get("source")
        if not isinstance(download, dict):
            item_errors.append(f"{label}.download must be an object")
            errors.extend(item_errors)
            continue
        item_id = item.get("id")
        relative_path = item.get("relative_path")
        url = download.get("url")
        archive_url = download.get("archive_url")
        archive_member = download.get("archive_member")
        archive_sha256 = download.get("archive_sha256")
        archive_byte_size = download.get("archive_byte_size")
        sha256 = download.get("sha256")
        byte_size = download.get("byte_size")
        cache_name = download.get("cache_name")
        source_url = source.get("source_url") if isinstance(source, dict) else None
        if not isinstance(item_id, str) or not item_id:
            item_errors.append(f"{label}.id must be a non-empty string")
        if not isinstance(relative_path, str) or not is_safe_relative_path(
            relative_path
        ):
            item_errors.append(f"{label}.relative_path must be a safe relative path")
        direct_download = isinstance(url, str) and bool(url)
        archive_download = (
            isinstance(archive_url, str)
            and bool(archive_url)
            and isinstance(archive_member, str)
            and bool(archive_member)
        )
        if direct_download == archive_download:
            item_errors.append(
                f"{label}.download must declare exactly one of url or archive_url/archive_member"
            )
        if direct_download and not isinstance(source_url, str):
            item_errors.append(
                f"{label}.source.source_url must be present for download-backed items"
            )
        elif direct_download and isinstance(source_url, str) and source_url != url:
            item_errors.append(f"{label}.source.source_url must match download.url")
        if archive_download:
            if not is_safe_relative_path(archive_member):
                item_errors.append(
                    f"{label}.download.archive_member must be a safe relative archive path"
                )
            if not isinstance(source_url, str) or source_url != archive_source_url(
                archive_url, archive_member
            ):
                item_errors.append(
                    f"{label}.source.source_url must match archive URL and member"
                )
            if not isinstance(archive_sha256, str):
                item_errors.append(
                    f"{label}.download.archive_sha256 must be a 64-character SHA-256 hex digest"
                )
            else:
                try:
                    archive_sha256 = normalize_sha256(
                        archive_sha256, f"{label}.download.archive_sha256"
                    )
                except ValueError as exc:
                    item_errors.append(str(exc))
            if type(archive_byte_size) is not int or archive_byte_size <= 0:
                item_errors.append(
                    f"{label}.download.archive_byte_size must be a positive integer"
                )
        if not isinstance(sha256, str):
            item_errors.append(
                f"{label}.download.sha256 must be a 64-character SHA-256 hex digest"
            )
        else:
            try:
                sha256 = normalize_sha256(sha256, f"{label}.download.sha256")
            except ValueError as exc:
                item_errors.append(str(exc))
            if sha256 != item.get("sha256"):
                item_errors.append(f"{label}.download.sha256 must match item sha256")
        if type(byte_size) is not int or byte_size <= 0:
            item_errors.append(f"{label}.download.byte_size must be a positive integer")
        elif byte_size != item.get("byte_size"):
            item_errors.append(f"{label}.download.byte_size must match item byte_size")
        cache_url = archive_url if archive_download else url
        if cache_name is not None:
            if not isinstance(cache_name, str):
                item_errors.append(
                    f"{label}.download.cache_name must be a string when present"
                )
            else:
                try:
                    cache_name = (
                        archive_cache_name(
                            cache_url if isinstance(cache_url, str) else "", cache_name
                        )
                        if archive_download
                        else cache_download_name(
                            cache_url if isinstance(cache_url, str) else "", cache_name
                        )
                    )
                except ValueError as exc:
                    item_errors.append(str(exc))
        elif isinstance(cache_url, str):
            try:
                cache_name = (
                    archive_cache_name(cache_url, None)
                    if archive_download
                    else cache_download_name(cache_url, None)
                )
            except ValueError as exc:
                item_errors.append(str(exc))
        if isinstance(relative_path, str):
            if relative_path in seen_targets:
                item_errors.append(
                    f"{label}.relative_path duplicates another manifest download target: {relative_path}"
                )
        if item_errors:
            errors.extend(item_errors)
            continue
        if isinstance(relative_path, str):
            seen_targets.add(relative_path)
        downloads.append(
            {
                "index": index,
                "item_id": item_id,
                "relative_path": relative_path,
                "url": url,
                "archive_url": archive_url,
                "archive_member": archive_member,
                "archive_sha256": archive_sha256,
                "archive_byte_size": archive_byte_size,
                "sha256": sha256,
                "byte_size": byte_size,
                "cache_name": cache_name,
            }
        )
    return downloads, errors


def copy_stream_to_temp(stream: Any, temp_path: Path) -> None:
    with temp_path.open("wb") as handle:
        shutil.copyfileobj(stream, handle, length=DOWNLOAD_CHUNK_SIZE)


def copy_archive_member_to_temp(
    archive_path: Path,
    member: str,
    temp_path: Path,
    archive_handles: dict[str, Any] | None = None,
) -> None:
    suffixes = "".join(archive_path.suffixes).lower()
    if suffixes.endswith(".zip"):
        archive_key = str(archive_path)
        archive = (
            archive_handles.get(archive_key) if archive_handles is not None else None
        )
        if archive is None:
            archive = zipfile.ZipFile(archive_path)
            if archive_handles is not None:
                archive_handles[archive_key] = archive
        try:
            with archive.open(member, "r") as stream:
                copy_stream_to_temp(stream, temp_path)
        except KeyError:
            raise FileNotFoundError(
                f"Archive member not found in {archive_path}: {member}"
            ) from None
        finally:
            if archive_handles is None:
                archive.close()
        return
    if (
        suffixes.endswith(".tar.gz")
        or suffixes.endswith(".tgz")
        or suffixes.endswith(".tar")
    ):
        archive_key = str(archive_path)
        archive = (
            archive_handles.get(archive_key) if archive_handles is not None else None
        )
        if archive is None:
            archive = tarfile.open(archive_path)
            if archive_handles is not None:
                archive_handles[archive_key] = archive
        try:
            extracted = archive.extractfile(member)
        except KeyError:
            raise FileNotFoundError(
                f"Archive member not found in {archive_path}: {member}"
            ) from None
        if extracted is None:
            raise FileNotFoundError(
                f"Archive member is not a regular file in {archive_path}: {member}"
            )
        with extracted:
            copy_stream_to_temp(extracted, temp_path)
        if archive_handles is None:
            archive.close()
        return
    if suffixes.endswith(".rar"):
        extractor = shutil.which("bsdtar") or shutil.which("tar")
        if extractor is None:
            raise RuntimeError(
                f"Archive member extraction for RAR requires bsdtar or tar on PATH: {archive_path}"
            )
        with temp_path.open("wb") as handle:
            result = subprocess.run(
                [extractor, "-xOf", str(archive_path), member],
                check=False,
                stdout=handle,
                stderr=subprocess.PIPE,
            )
        if result.returncode != 0:
            message = result.stderr.decode("utf-8", errors="replace").strip()
            raise RuntimeError(
                f"Archive member extraction failed for {archive_path}#{member}: {message or result.returncode}"
            )
        return
    raise RuntimeError(
        f"Unsupported archive format for manifest download: {archive_path}"
    )


def materialize_manifest_downloads(
    manifest_path: Path, cache_root: Path, corpus_dir: Path, *, dry_run: bool
) -> dict[str, Any]:
    downloads, errors = manifest_download_items(manifest_path)
    if errors:
        raise ValueError("; ".join(errors[:MAX_REPORTED_MANIFEST_ERRORS]))

    result: dict[str, Any] = {
        "manifest_download_items": len(downloads),
        "downloads_cached": 0,
        "archives_cached": 0,
        "verified_downloads": 0,
        "verified_archives": 0,
        "items_materialized": 0,
        "files_reused": 0,
        "files_repaired": 0,
        "verified_final_files": [],
    }
    if dry_run:
        return result

    verified_archive_cache: set[tuple[str, str, int]] = set()
    verified_download_cache: set[tuple[str, str, int]] = set()
    archive_handles: dict[str, Any] = {}
    try:
        for download in downloads:
            url = download["url"]
            archive_url = download.get("archive_url")
            archive_member = download.get("archive_member")
            output_path = resolve_under(
                corpus_dir,
                download["relative_path"],
                f"items[{download['index']}].relative_path",
            )
            if file_matches(output_path, download["sha256"], download["byte_size"]):
                result["files_reused"] += 1
                result["verified_final_files"].append(
                    {"path": str(output_path), "sha256": download["sha256"]}
                )
                continue

            source_url = archive_url if isinstance(archive_url, str) else url
            cached_name = (
                archive_cache_name(source_url, download.get("cache_name"))
                if isinstance(archive_url, str)
                else cache_download_name(source_url, download.get("cache_name"))
            )
            cached_path = cache_layout(cache_root)["downloads"] / cached_name
            if not cached_path.is_file():
                guard_error = offline_guard_error(source_url)
                if guard_error:
                    raise RuntimeError(guard_error)
                cached_path = download_to_cache(source_url, cache_root, cached_name)
                if isinstance(archive_url, str):
                    result["archives_cached"] += 1
                else:
                    result["downloads_cached"] += 1
            if isinstance(archive_url, str):
                archive_key = (
                    str(cached_path),
                    download["archive_sha256"],
                    download["archive_byte_size"],
                )
                if archive_key not in verified_archive_cache:
                    verify_sha256(
                        cached_path,
                        download["archive_sha256"],
                        f"items[{download['index']}] archive",
                    )
                    verify_byte_size(
                        cached_path,
                        download["archive_byte_size"],
                        f"items[{download['index']}] archive",
                    )
                    verified_archive_cache.add(archive_key)
                    result["verified_archives"] += 1
            else:
                download_key = (
                    str(cached_path),
                    download["sha256"],
                    download["byte_size"],
                )
                if download_key not in verified_download_cache:
                    verify_sha256(
                        cached_path,
                        download["sha256"],
                        f"items[{download['index']}] download",
                    )
                    verify_byte_size(
                        cached_path,
                        download["byte_size"],
                        f"items[{download['index']}] download",
                    )
                    verified_download_cache.add(download_key)
                    result["verified_downloads"] += 1

            if file_matches(output_path, download["sha256"], download["byte_size"]):
                result["files_reused"] += 1
            else:
                repaired = output_path.exists()
                output_path.parent.mkdir(parents=True, exist_ok=True)
                fd, temp_name = tempfile.mkstemp(
                    prefix=f".{output_path.name}.", dir=output_path.parent
                )
                os.close(fd)
                temp_path = Path(temp_name)
                try:
                    if isinstance(archive_url, str):
                        copy_archive_member_to_temp(
                            cached_path, archive_member, temp_path, archive_handles
                        )
                    else:
                        with (
                            cached_path.open("rb") as source_handle,
                            temp_path.open("wb") as target_handle,
                        ):
                            shutil.copyfileobj(
                                source_handle, target_handle, length=DOWNLOAD_CHUNK_SIZE
                            )
                    verify_sha256(
                        temp_path,
                        download["sha256"],
                        f"items[{download['index']}] materialized file",
                    )
                    verify_byte_size(
                        temp_path,
                        download["byte_size"],
                        f"items[{download['index']}] materialized file",
                    )
                    temp_path.replace(output_path)
                finally:
                    temp_path.unlink(missing_ok=True)
                result["items_materialized"] += 1
                if repaired:
                    result["files_repaired"] += 1
            result["verified_final_files"].append(
                {"path": str(output_path), "sha256": download["sha256"]}
            )
    finally:
        for archive in archive_handles.values():
            archive.close()
    return result


def manifest_fixture_items(
    manifest_path: Path,
) -> tuple[list[dict[str, Any]], list[str]]:
    errors: list[str] = []
    try:
        payload = load_json_object(manifest_path)
    except ValueError as exc:
        return [], [str(exc)]
    items = payload.get("items")
    if not isinstance(items, list):
        return [], [f"{manifest_path}: items must be a list"]

    fixtures: list[dict[str, Any]] = []
    for index, item in enumerate(items):
        if not isinstance(item, dict) or "fixture" not in item:
            continue
        if item.get("media_class") not in {"native_real", "negative"}:
            errors.append(
                f"{manifest_path}: items[{index}].fixture is only supported for native_real or negative items"
            )
            continue
        if "download" in item:
            errors.append(
                f"{manifest_path}: items[{index}] must not declare both download and fixture"
            )
            continue
        item_errors: list[str] = []
        label = f"{manifest_path}: items[{index}]"
        fixture = item.get("fixture")
        if not isinstance(fixture, dict):
            item_errors.append(f"{label}.fixture must be an object")
            errors.extend(item_errors)
            continue
        item_id = item.get("id")
        relative_path = item.get("relative_path")
        encoding = fixture.get("encoding")
        content = fixture.get("content")
        sha256 = fixture.get("sha256")
        byte_size = fixture.get("byte_size")
        if not isinstance(item_id, str) or not item_id:
            item_errors.append(f"{label}.id must be a non-empty string")
        if not isinstance(relative_path, str) or not is_safe_relative_path(
            relative_path
        ):
            item_errors.append(f"{label}.relative_path must be a safe relative path")
        if encoding not in ("utf-8", "base64"):
            item_errors.append(f"{label}.fixture.encoding must be 'utf-8' or 'base64'")
        if not isinstance(content, str):
            item_errors.append(f"{label}.fixture.content must be a string")
        if not isinstance(sha256, str):
            item_errors.append(
                f"{label}.fixture.sha256 must be a 64-character SHA-256 hex digest"
            )
        else:
            try:
                sha256 = normalize_sha256(sha256, f"{label}.fixture.sha256")
            except ValueError as exc:
                item_errors.append(str(exc))
            if sha256 != item.get("sha256"):
                item_errors.append(f"{label}.fixture.sha256 must match item sha256")
        if type(byte_size) is not int or byte_size < 0:
            item_errors.append(
                f"{label}.fixture.byte_size must be a non-negative integer"
            )
        elif byte_size != item.get("byte_size"):
            item_errors.append(f"{label}.fixture.byte_size must match item byte_size")
        if item_errors:
            errors.extend(item_errors)
            continue
        fixtures.append(
            {
                "index": index,
                "item_id": item_id,
                "relative_path": relative_path,
                "encoding": encoding,
                "content": content,
                "sha256": sha256,
                "byte_size": byte_size,
            }
        )
    return fixtures, errors


def materialize_manifest_fixtures(
    manifest_path: Path, corpus_dir: Path, *, dry_run: bool
) -> dict[str, Any]:
    fixtures, errors = manifest_fixture_items(manifest_path)
    if errors:
        raise ValueError("; ".join(errors[:MAX_REPORTED_MANIFEST_ERRORS]))

    result: dict[str, Any] = {
        "manifest_fixture_items": len(fixtures),
        "fixtures_materialized": 0,
        "files_reused": 0,
        "files_repaired": 0,
        "verified_final_files": [],
    }
    for fixture in fixtures:
        label = f"{manifest_path}: items[{fixture['index']}]"
        if fixture["encoding"] == "utf-8":
            raw = fixture["content"].encode("utf-8")
        elif fixture["encoding"] == "base64":
            try:
                raw = base64.b64decode(fixture["content"], validate=True)
            except binascii.Error as exc:
                raise ValueError(
                    f"{label}.fixture.content base64 is invalid: {exc}"
                ) from exc
        else:
            raise RuntimeError(
                f"{label}.fixture.encoding is unsupported: {fixture['encoding']}"
            )

        actual_sha256 = hashlib.sha256(raw).hexdigest()
        actual_byte_size = len(raw)
        if actual_sha256 != fixture["sha256"]:
            raise ValueError(
                f"{label}.fixture.content SHA-256 mismatch: expected {fixture['sha256']}, actual {actual_sha256}"
            )
        if actual_byte_size != fixture["byte_size"]:
            raise ValueError(
                f"{label}.fixture.content byte-size mismatch: expected {fixture['byte_size']}, actual {actual_byte_size}"
            )
        if dry_run:
            continue

        output_path = resolve_under(
            corpus_dir, fixture["relative_path"], f"{label}.relative_path"
        )
        if file_matches(output_path, fixture["sha256"], fixture["byte_size"]):
            result["files_reused"] += 1
        else:
            repaired = output_path.exists()
            output_path.parent.mkdir(parents=True, exist_ok=True)
            with tempfile.NamedTemporaryFile(
                prefix=f".{output_path.name}.", dir=output_path.parent, delete=False
            ) as handle:
                temp_path = Path(handle.name)
                handle.write(raw)
            try:
                verify_sha256(
                    temp_path, fixture["sha256"], f"{label} materialized file"
                )
                verify_byte_size(
                    temp_path, fixture["byte_size"], f"{label} materialized file"
                )
                temp_path.replace(output_path)
            finally:
                temp_path.unlink(missing_ok=True)
            result["fixtures_materialized"] += 1
            if repaired:
                result["files_repaired"] += 1
        result["verified_final_files"].append(
            {"path": str(output_path), "sha256": fixture["sha256"]}
        )
    return result


def accepted_flags(args: argparse.Namespace) -> list[str]:
    flags = []
    if args.accept_biometric_data:
        flags.append("accept-biometric-data")
    if args.accept_research_video_terms:
        flags.append("accept-research-video-terms")
    if args.accept_licenses:
        flags.append("accept-licenses")
    return flags


def setup_state(
    profile: str,
    source_ids: list[str],
    cache_root: Path,
    corpus_dir: Path,
    items: int | None,
    flags: list[str],
    licenses: list[dict[str, Any]],
) -> dict[str, Any]:
    state: dict[str, Any] = {
        "schema_version": 1,
        "profile": profile,
        "source_ids": source_ids,
        "cache_root": str(cache_root),
        "corpus_dir": str(corpus_dir),
        "items_materialized": 0,
        "accepted_flags": flags,
        "license_summary": licenses,
        "cache_layout": {
            "downloads": str(cache_root / "downloads"),
            "extracted": str(cache_root / "extracted"),
            "locks": str(cache_root / "locks"),
        },
        "test_environment": test_environment(corpus_dir),
        "downloads_cached": 0,
        "verified_downloads": 0,
        "verified_final_files": [],
        "status": "initialized",
        "pending_steps": [
            "manifest_item_materialization",
        ],
    }
    if items is not None:
        state["requested_items"] = items
    return state


def write_json_if_changed(path: Path, payload: dict[str, Any]) -> bool:
    rendered = json.dumps(payload, indent=2, sort_keys=True) + "\n"
    if path.exists() and path.read_text(encoding="utf-8") == rendered:
        return False
    path.write_text(rendered, encoding="utf-8")
    return True


def preserve_unchanged_media_tool_timestamp(
    state_path: Path, state: dict[str, Any]
) -> None:
    current = state.get("media_tools")
    if not isinstance(current, dict) or not state_path.is_file():
        return
    try:
        previous = load_json_object(state_path).get("media_tools")
    except ValueError:
        return
    if not isinstance(previous, dict):
        return
    if previous.get("tools") == current.get("tools") and isinstance(
        previous.get("checked_at"), str
    ):
        current["checked_at"] = previous["checked_at"]


def main() -> int:
    args = parse_args()

    if args.list_profiles:
        for profile in SUPPORTED_PROFILES:
            print(profile)
        return 0

    if not args.profile:
        print(
            "setup-testdata.py requires --profile or --list-profiles", file=sys.stderr
        )
        return 2
    if args.items is not None and args.items <= 0:
        print("--items must be a positive integer when provided", file=sys.stderr)
        return 2
    if args.profile == "scale" and args.items is None:
        print(
            "--profile scale requires --items to avoid accidental large corpus materialization",
            file=sys.stderr,
        )
        return 2
    if args.items is not None and args.profile != "scale":
        print("--items is only valid with --profile scale", file=sys.stderr)
        return 2
    if args.scale_materialization_mode != "auto" and args.profile != "scale":
        print(
            "--scale-materialization-mode is only valid with --profile scale",
            file=sys.stderr,
        )
        return 2
    if args.scale_mode != "filesystem" and args.profile != "scale":
        print("--scale-mode is only valid with --profile scale", file=sys.stderr)
        return 2
    if (
        args.profile == "scale"
        and args.scale_mode == "db"
        and args.scale_materialization_mode != "auto"
    ):
        print(
            "--scale-materialization-mode is only valid with --scale-mode filesystem",
            file=sys.stderr,
        )
        return 2
    duplicate_density_explicit = args.duplicate_density is not None
    facet_cardinality_explicit = args.facet_cardinality is not None
    duplicate_density = (
        0.0 if args.duplicate_density is None else args.duplicate_density
    )
    facet_cardinality = 0 if args.facet_cardinality is None else args.facet_cardinality
    if (
        duplicate_density_explicit or facet_cardinality_explicit
    ) and args.profile != "scale":
        print(
            "--duplicate-density and --facet-cardinality are only valid with --profile scale",
            file=sys.stderr,
        )
        return 2
    scale_controls = load_scale_controls()
    try:
        duplicate_density = scale_controls.validate_duplicate_density(duplicate_density)
        facet_cardinality = scale_controls.validate_facet_cardinality(facet_cardinality)
    except ValueError as exc:
        print(str(exc), file=sys.stderr)
        return 2
    if args.download_name and not args.download_url:
        print("--download-name requires --download-url", file=sys.stderr)
        return 2
    if args.download_sha256 and not args.download_url:
        print("--download-sha256 requires --download-url", file=sys.stderr)
        return 2
    if len(args.verify_file) != len(args.expected_sha256):
        print(
            "--verify-file and --expected-sha256 must be provided in matching pairs",
            file=sys.stderr,
        )
        return 2
    if args.download_sha256:
        try:
            normalize_sha256(args.download_sha256, "--download-sha256")
        except ValueError as exc:
            print(exc, file=sys.stderr)
            return 2
    if args.download_url:
        guard_error = offline_guard_error(args.download_url)
        if guard_error:
            print(guard_error, file=sys.stderr)
            return 1
    for expected in args.expected_sha256:
        try:
            normalize_sha256(expected, "--expected-sha256")
        except ValueError as exc:
            print(exc, file=sys.stderr)
            return 2

    validator = load_source_validator()
    try:
        registry = validator.load_registry(args.sources)
    except validator.SourceValidationError as exc:
        print(f"Source validation failed: {exc}", file=sys.stderr)
        return 1

    errors = validator.validate_sources(registry, args.sources, args.citations)
    if errors:
        print("Source validation failed:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1

    manifest_errors = validate_setup_manifests(args.profile, args.manifest_root)
    if manifest_errors:
        print("Manifest schema validation failed:", file=sys.stderr)
        for error in manifest_errors:
            print(f"- {error}", file=sys.stderr)
        return 1

    source_ids = selected_sources(registry, args.profile)
    if not source_ids and args.profile != "scale":
        print(
            f"No sources are registered for profile {args.profile!r}", file=sys.stderr
        )
        return 1
    flags = accepted_flags(args)
    gate_errors = validate_license_gates(args.profile, registry, source_ids, flags)
    if gate_errors:
        print("License acceptance required:", file=sys.stderr)
        for error in gate_errors:
            print(f"- {error}", file=sys.stderr)
        return 1
    licenses = license_summary(registry, source_ids)

    cache_root = args.cache_root.resolve()
    corpus_root = args.corpus_root.resolve()
    corpus_dir = corpus_root / args.profile
    manifest_targets = profile_manifest_download_targets(
        args.profile, args.manifest_root.resolve(), corpus_root
    )
    layout = cache_layout(cache_root)
    cache_dirs = list(layout.values())
    state = setup_state(
        args.profile, source_ids, cache_root, corpus_dir, args.items, flags, licenses
    )
    state_path = corpus_dir / ".setup-state.json"

    manifest_download_plans: list[dict[str, Any]] = []
    manifest_fixture_plans: list[dict[str, Any]] = []
    for target_profile, manifest_path, target_corpus_dir in manifest_targets:
        try:
            plan = materialize_manifest_downloads(
                manifest_path, cache_root, target_corpus_dir, dry_run=True
            )
        except (OSError, RuntimeError, ValueError, urllib.error.URLError) as exc:
            print(f"Manifest download validation failed: {exc}", file=sys.stderr)
            return 1
        manifest_download_plans.append(
            {
                "profile": target_profile,
                "manifest": manifest_path,
                "corpus_dir": target_corpus_dir,
                "plan": plan,
            }
        )
        try:
            fixture_plan = materialize_manifest_fixtures(
                manifest_path, target_corpus_dir, dry_run=True
            )
        except (OSError, RuntimeError, ValueError) as exc:
            print(f"Manifest fixture validation failed: {exc}", file=sys.stderr)
            return 1
        manifest_fixture_plans.append(
            {
                "profile": target_profile,
                "manifest": manifest_path,
                "corpus_dir": target_corpus_dir,
                "plan": fixture_plan,
            }
        )

    required_tools = media_tools.required_tool_names_for_profile(args.profile)
    if required_tools:
        try:
            tool_statuses = media_tools.require_media_tools(
                required_tools,
                context=f"{args.profile} corpus setup",
            )
        except media_tools.MediaToolError as exc:
            print(str(exc), file=sys.stderr)
            return 1
        state["media_tools"] = media_tools.setup_state_tool_report(tool_statuses)

    if args.dry_run:
        print(f"Profile: {args.profile}")
        print(f"Sources: {', '.join(source_ids) if source_ids else '(none)'}")
        print_license_summary(licenses)
        print(f"Corpus directory: {corpus_dir}")
        print(f"Cache directories: {', '.join(str(path) for path in cache_dirs)}")
        for manifest_download_plan in manifest_download_plans:
            print(f"Manifest: {manifest_download_plan['manifest']}")
            print(f"Manifest corpus directory: {manifest_download_plan['corpus_dir']}")
            print(
                f"Manifest download items: {manifest_download_plan['plan']['manifest_download_items']}"
            )
        for manifest_fixture_plan in manifest_fixture_plans:
            print(f"Manifest: {manifest_fixture_plan['manifest']}")
            print(f"Manifest corpus directory: {manifest_fixture_plan['corpus_dir']}")
            print(
                f"Manifest fixture items: {manifest_fixture_plan['plan']['manifest_fixture_items']}"
            )
        if required_tools:
            print("Media tools:")
            media_tools.print_status_report(tool_statuses)
        print_test_environment(state["test_environment"])
        if args.download_url:
            try:
                download_name = cache_download_name(
                    args.download_url, args.download_name
                )
            except ValueError as exc:
                print(exc, file=sys.stderr)
                return 2
            print(f"Download URL: {args.download_url}")
            print(f"Download cache name: {download_name}")
            if args.download_sha256:
                print(f"Download SHA-256: {args.download_sha256.lower()}")
        if args.verify_file:
            for path, expected in zip(
                args.verify_file, args.expected_sha256, strict=True
            ):
                print(f"Verify file: {path.resolve()} {expected.lower()}")
        if args.profile == "scale":
            print(f"Scale mode: {args.scale_mode}")
            print(f"Scale materialization mode: {args.scale_materialization_mode}")
            print(f"Scale items: {args.items}")
            print(f"Scale duplicate density: {duplicate_density}")
            print(f"Scale facet cardinality: {facet_cardinality}")
        print(f"State file: {state_path}")
        return 0

    for path in [corpus_dir, *cache_dirs]:
        path.mkdir(parents=True, exist_ok=True)
    print_license_summary(licenses)
    aggregate_manifest_result: dict[str, Any] = {
        "manifest_download_items": 0,
        "downloads_cached": 0,
        "archives_cached": 0,
        "verified_downloads": 0,
        "verified_archives": 0,
        "items_materialized": 0,
        "manifest_fixture_items": 0,
        "fixtures_materialized": 0,
        "files_reused": 0,
        "files_repaired": 0,
        "verified_final_files": [],
        "manifest_download_profiles": [],
    }
    for manifest_download_plan in manifest_download_plans:
        try:
            manifest_download_result = materialize_manifest_downloads(
                manifest_download_plan["manifest"],
                cache_root,
                manifest_download_plan["corpus_dir"],
                dry_run=False,
            )
        except (OSError, RuntimeError, ValueError, urllib.error.URLError) as exc:
            print(f"Manifest item materialization failed: {exc}", file=sys.stderr)
            return 1
        aggregate_manifest_result["manifest_download_profiles"].append(
            {
                "profile": manifest_download_plan["profile"],
                "manifest": str(manifest_download_plan["manifest"]),
                "corpus_dir": str(manifest_download_plan["corpus_dir"]),
                "manifest_download_items": manifest_download_result[
                    "manifest_download_items"
                ],
            }
        )
        for key in (
            "manifest_download_items",
            "downloads_cached",
            "archives_cached",
            "verified_downloads",
            "verified_archives",
            "items_materialized",
            "files_reused",
            "files_repaired",
        ):
            aggregate_manifest_result[key] += manifest_download_result[key]
        aggregate_manifest_result["verified_final_files"].extend(
            manifest_download_result["verified_final_files"]
        )
    for manifest_fixture_plan in manifest_fixture_plans:
        try:
            manifest_fixture_result = materialize_manifest_fixtures(
                manifest_fixture_plan["manifest"],
                manifest_fixture_plan["corpus_dir"],
                dry_run=False,
            )
        except (OSError, RuntimeError, ValueError) as exc:
            print(f"Manifest fixture materialization failed: {exc}", file=sys.stderr)
            return 1
        for key in (
            "manifest_fixture_items",
            "fixtures_materialized",
            "files_reused",
            "files_repaired",
        ):
            aggregate_manifest_result[key] += manifest_fixture_result[key]
        aggregate_manifest_result["verified_final_files"].extend(
            manifest_fixture_result["verified_final_files"]
        )
    if manifest_download_plans or manifest_fixture_plans:
        state.update(aggregate_manifest_result)
        if (
            aggregate_manifest_result["manifest_download_items"]
            or aggregate_manifest_result["manifest_fixture_items"]
        ):
            state["status"] = "materialized"
            state["pending_steps"] = []
    if args.download_url:
        try:
            cached_path = download_to_cache(
                args.download_url, cache_root, args.download_name
            )
            if args.download_sha256:
                verify_sha256(
                    cached_path, args.download_sha256, f"download {args.download_url}"
                )
        except (OSError, RuntimeError, ValueError, urllib.error.URLError) as exc:
            print(f"Download failed for {args.download_url}: {exc}", file=sys.stderr)
            return 1
        state["downloads_cached"] += 1
        state["last_download"] = str(cached_path)
        state["verified_downloads"] += 1 if args.download_sha256 else 0

    verified_files = []
    for path, expected in zip(args.verify_file, args.expected_sha256, strict=True):
        resolved = path.resolve()
        try:
            actual = verify_sha256(resolved, expected, f"final file {resolved}")
        except (OSError, ValueError) as exc:
            print(f"Final file verification failed: {exc}", file=sys.stderr)
            return 1
        verified_files.append({"path": str(resolved), "sha256": actual})
    state["verified_final_files"] = [
        *state.get("verified_final_files", []),
        *verified_files,
    ]

    if args.profile == "scale":
        template_profile = scale_template_profile(args.manifest_root)
        template_manifest_errors = validate_setup_manifests(
            template_profile, args.manifest_root
        )
        if template_manifest_errors:
            print("Template manifest schema validation failed:", file=sys.stderr)
            for error in template_manifest_errors:
                print(f"- {error}", file=sys.stderr)
            return 1

        if args.scale_mode == "db":
            db_seeder = load_db_scale_seeder()
            try:
                result = db_seeder.seed_db_scale(
                    items=args.items,
                    corpus_root=corpus_root,
                    manifest_root=args.manifest_root,
                    template_profile=template_profile,
                    duplicate_density=duplicate_density,
                    facet_cardinality=facet_cardinality,
                )
            except db_seeder.DbScaleSeedError as exc:
                print(f"Database scale seed failed: {exc}", file=sys.stderr)
                return 1

            state.update(
                {
                    "items_materialized": result.items,
                    "status": "materialized",
                    "pending_steps": [],
                    "db_scale": {
                        "profile": result.profile,
                        "label": result.label,
                        "template_profile": result.template_profile,
                        "template_items": result.template_items,
                        "template_signature": result.template_signature,
                        "duplicate_density": result.duplicate_density,
                        "duplicate_density_actual": result.duplicate_density_actual,
                        "duplicate_groups_seeded": result.duplicate_groups_seeded,
                        "duplicate_items_seeded": result.duplicate_items_seeded,
                        "facet_cardinality": result.facet_cardinality,
                        "rows_seeded": result.rows_seeded,
                        "rows_reused": result.rows_reused,
                        "facets_seeded": result.facets_seeded,
                        "database_path": str(result.database_path),
                        "summary_path": str(result.summary_path),
                        "template_manifest_path": str(
                            args.manifest_root.resolve()
                            / f"{result.template_profile}.manifest.json"
                        ),
                        "template_group_manifest_path": str(
                            args.manifest_root.resolve()
                            / f"{result.template_profile}.groups.json"
                        ),
                        "allowed_for": ["search facets", "library browsing"],
                    },
                }
            )
        else:
            scale_builder = load_scale_corpus_builder()
            try:
                result = scale_builder.build_scale_corpus(
                    items=args.items,
                    corpus_root=corpus_root,
                    manifest_root=args.manifest_root,
                    template_profile=template_profile,
                    materialization_mode=args.scale_materialization_mode,
                    duplicate_density=duplicate_density,
                    facet_cardinality=facet_cardinality,
                )
            except scale_builder.ScaleCorpusError as exc:
                print(f"Scale corpus materialization failed: {exc}", file=sys.stderr)
                return 1

            state.update(
                {
                    "items_materialized": result.items,
                    "status": "materialized",
                    "pending_steps": [],
                    "scale_corpus": {
                        "profile": "scale",
                        "template_profile": result.template_profile,
                        "template_items": result.template_items,
                        "materialization_mode": result.materialization_mode,
                        "links_created": result.links_created,
                        "copies_created": result.copies_created,
                        "files_reused": result.files_reused,
                        "bytes_represented": result.bytes_represented,
                        "duplicate_density": result.duplicate_density,
                        "duplicate_density_actual": result.duplicate_density_actual,
                        "duplicate_groups": result.duplicate_groups,
                        "duplicate_items": result.duplicate_items,
                        "facet_cardinality": result.facet_cardinality,
                        "template_expectations_bytes": result.template_expectations_bytes,
                        "generated_item_expectation_ref_bytes": result.generated_item_expectation_ref_bytes,
                        "duplicated_template_expectation_bytes_avoided": result.duplicated_template_expectation_bytes_avoided,
                        "manifest_path": str(result.manifest_path),
                        "group_manifest_path": str(result.group_manifest_path),
                    },
                }
            )
    preserve_unchanged_media_tool_timestamp(state_path, state)
    changed = write_json_if_changed(state_path, state)
    action = "Wrote" if changed else "Unchanged"
    print(f"{action} {state_path}")
    print(f"Initialized {args.profile} profile with {len(source_ids)} source(s).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
