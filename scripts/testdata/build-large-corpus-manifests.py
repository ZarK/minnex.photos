#!/usr/bin/env python3
"""Build source-backed large corpus manifests from verified upstream media."""

from __future__ import annotations

import argparse
import csv
import hashlib
import html
import json
import re
import shutil
import subprocess
import sys
import tarfile
import time
import urllib.parse
import urllib.request
import zipfile
from collections import Counter, defaultdict
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Iterable


ROOT = Path(__file__).resolve().parents[2]
DEFAULT_CACHE_ROOT = ROOT / ".cache" / "minnex-testdata"
DEFAULT_MANIFEST_ROOT = ROOT / "testdata" / "manifests"
DEFAULT_INVENTORY_ROOT = ROOT / "testdata" / "source-inventories"
GENERATED_AT = "2026-06-21T00:00:00Z"
CHUNK_SIZE = 1024 * 1024
USER_AGENT = "MinnexPhotosTestCorpus/1.0 (https://github.com/ZarK/minnex.photos; testdata@minnex.app)"

COCO_IMAGE_ARCHIVE_URL = "http://images.cocodataset.org/zips/val2017.zip"
COCO_ANNOTATION_ARCHIVE_URL = (
    "http://images.cocodataset.org/annotations/annotations_trainval2017.zip"
)
HOLIDAYS_JPG1_URL = "ftp://ftp.inrialpes.fr/pub/lear/douze/data/jpg1.tar.gz"
HOLIDAYS_JPG2_URL = "ftp://ftp.inrialpes.fr/pub/lear/douze/data/jpg2.tar.gz"
COPYDAYS_ORIGINAL_URL = (
    "https://dl.fbaipublicfiles.com/vissl/datasets/copydays_original.tar.gz"
)
COPYDAYS_STRONG_URL = (
    "https://dl.fbaipublicfiles.com/vissl/datasets/copydays_strong.tar.gz"
)
COPYDAYS_JPEG_URL = "http://pascal.inrialpes.fr/data2/holidays/copydays_jpeg.tar.gz"
COPYDAYS_CROP_URL = "http://pascal.inrialpes.fr/data2/holidays/copydays_crop.tar.gz"
LFW_URL = "https://ndownloader.figshare.com/files/5976018"
UCF101_URL = (
    "https://huggingface.co/datasets/quchenyuan/UCF101-ZIP/resolve/main/UCF-101.zip"
)
HMDB51_URL = "https://huggingface.co/datasets/jili5044/hmdb51/resolve/main/hmdb51.zip"

OPEN_IMAGES_METADATA_URL = "https://storage.googleapis.com/openimages/2018_04/validation/validation-images-with-rotation.csv"
OPEN_IMAGES_LABELS_URL = "https://storage.googleapis.com/openimages/v7/oidv7-val-annotations-human-imagelabels.csv"
OPEN_IMAGES_CLASSES_URL = (
    "https://storage.googleapis.com/openimages/v7/oidv7-class-descriptions.csv"
)
RAW_PIXLS_REPOSITORY_URL = "https://raw.pixls.us/json/getrepository.php?set=all"
POLY_HAVEN_ASSETS_URL = "https://api.polyhaven.com/assets?t=hdris"
COMMONS_API_URL = "https://commons.wikimedia.org/w/api.php"

SOURCE_MINIMUMS = {
    "coco_2017": 5000,
    "inria_holidays": 4703,
    "lfw": 1000,
    "ucf101": 100,
    "hmdb51": 100,
    "wikimedia_commons": 300,
    "open_images_v7": 500,
    "stanford_mobile_visual_search": 300,
    "raw_pixls_us": 75,
    "poly_haven": 20,
}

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
RAW_FORMATS = {
    "3fr",
    "arw",
    "craw",
    "cr2",
    "cr3",
    "crw",
    "cs1",
    "dcr",
    "dng",
    "erf",
    "fff",
    "gpr",
    "mos",
    "mrw",
    "nef",
    "orf",
    "pef",
    "raf",
    "raw",
    "rw2",
    "rwl",
    "sraw",
    "srw",
}


class LargeCorpusBuildError(Exception):
    pass


@dataclass(frozen=True)
class DownloadedFile:
    url: str
    cache_name: str
    sha256: str
    byte_size: int


@dataclass(frozen=True)
class ArchiveInfo:
    url: str
    cache_name: str
    path: Path
    sha256: str
    byte_size: int


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Build large corpus manifests from verified upstream sources."
    )
    parser.add_argument("--cache-root", type=Path, default=DEFAULT_CACHE_ROOT)
    parser.add_argument("--manifest-root", type=Path, default=DEFAULT_MANIFEST_ROOT)
    parser.add_argument("--inventory-root", type=Path, default=DEFAULT_INVENTORY_ROOT)
    parser.add_argument(
        "--skip-network",
        action="store_true",
        help="Use only files already present in the cache.",
    )
    parser.add_argument(
        "--no-direct-sources",
        action="store_true",
        help="Skip direct-download sources while iterating on archive-backed manifests.",
    )
    return parser.parse_args()


def json_dump(path: Path, payload: dict[str, Any]) -> None:
    rendered = json.dumps(payload, indent=2, sort_keys=True, ensure_ascii=False) + "\n"
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.exists() and path.read_text(encoding="utf-8") == rendered:
        return
    path.write_text(rendered, encoding="utf-8")


def slug(value: str) -> str:
    normalized = re.sub(r"[^a-zA-Z0-9]+", "_", value.strip()).strip("_").lower()
    return normalized or hashlib.sha256(value.encode("utf-8")).hexdigest()[:12]


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(CHUNK_SIZE), b""):
            digest.update(chunk)
    return digest.hexdigest()


def hash_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def cache_download_name(url: str, explicit_name: str | None = None) -> str:
    if explicit_name:
        name = explicit_name
    else:
        parsed = urllib.parse.urlparse(url)
        name = Path(urllib.parse.unquote(parsed.path)).name
        if not name:
            name = hashlib.sha256(url.encode("utf-8")).hexdigest()
    if name in {"", ".", ".."} or "/" in name or "\\" in name:
        raise LargeCorpusBuildError(f"Invalid cache name {name!r} for {url}")
    return name


def download_to_cache(
    url: str, cache_root: Path, cache_name: str, *, skip_network: bool
) -> DownloadedFile:
    downloads = cache_root / "downloads"
    downloads.mkdir(parents=True, exist_ok=True)
    target = downloads / cache_name
    if not target.is_file():
        if skip_network:
            raise LargeCorpusBuildError(f"Missing cached download {target} for {url}")
        temporary = target.with_name(f"{target.name}.part")
        curl = shutil.which("curl.exe") or shutil.which("curl")
        if curl:
            result = subprocess.run(
                [
                    curl,
                    "-L",
                    "--fail",
                    "--connect-timeout",
                    "5",
                    "--max-time",
                    "45",
                    "--retry",
                    "1",
                    "--retry-delay",
                    "3",
                    "--retry-all-errors",
                    "--speed-limit",
                    "512",
                    "--speed-time",
                    "15",
                    "-A",
                    USER_AGENT,
                    "-o",
                    str(temporary),
                    url,
                ],
                check=False,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
            )
            if result.returncode != 0 or not temporary.is_file():
                temporary.unlink(missing_ok=True)
                raise LargeCorpusBuildError(
                    result.stderr.strip()
                    or f"curl exited {result.returncode} while downloading {url}"
                )
        else:
            request = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
            with (
                urllib.request.urlopen(request, timeout=8) as response,
                temporary.open("wb") as handle,
            ):
                shutil.copyfileobj(response, handle, length=CHUNK_SIZE)
        temporary.replace(target)
    return DownloadedFile(
        url=url,
        cache_name=cache_name,
        sha256=sha256_file(target),
        byte_size=target.stat().st_size,
    )


def archive_info(cache_root: Path, url: str, cache_name: str) -> ArchiveInfo:
    path = cache_root / "downloads" / cache_name
    if not path.is_file():
        raise LargeCorpusBuildError(
            f"Missing required archive in cache: {path} ({url})"
        )
    return ArchiveInfo(
        url=url,
        cache_name=cache_name,
        path=path,
        sha256=sha256_file(path),
        byte_size=path.stat().st_size,
    )


def hash_zip_members(
    path: Path, members: Iterable[str] | None = None
) -> dict[str, tuple[str, int]]:
    wanted = set(members) if members is not None else None
    result: dict[str, tuple[str, int]] = {}
    with zipfile.ZipFile(path) as archive:
        names = archive.namelist()
        selected = (
            names if wanted is None else [name for name in names if name in wanted]
        )
        for name in selected:
            info = archive.getinfo(name)
            if info.is_dir():
                continue
            digest = hashlib.sha256()
            byte_count = 0
            with archive.open(name) as handle:
                for chunk in iter(lambda: handle.read(CHUNK_SIZE), b""):
                    byte_count += len(chunk)
                    digest.update(chunk)
            result[name] = (digest.hexdigest(), byte_count)
    return result


def hash_tar_members(
    path: Path, members: Iterable[str] | None = None
) -> dict[str, tuple[str, int]]:
    wanted = set(members) if members is not None else None
    result: dict[str, tuple[str, int]] = {}
    with tarfile.open(path) as archive:
        for member in archive:
            if not member.isfile() or (
                wanted is not None and member.name not in wanted
            ):
                continue
            extracted = archive.extractfile(member)
            if extracted is None:
                continue
            digest = hashlib.sha256()
            byte_count = 0
            with extracted:
                for chunk in iter(lambda: extracted.read(CHUNK_SIZE), b""):
                    byte_count += len(chunk)
                    digest.update(chunk)
            result[member.name] = (digest.hexdigest(), byte_count)
    return result


def list_rar_members(path: Path) -> list[str]:
    extractor = shutil.which("bsdtar") or shutil.which("tar")
    if extractor is None:
        raise LargeCorpusBuildError("RAR listing requires bsdtar or tar on PATH")
    result = subprocess.run(
        [extractor, "-tf", str(path)],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if result.returncode != 0:
        raise LargeCorpusBuildError(
            result.stderr.strip()
            or f"{extractor} exited {result.returncode} while listing {path}"
        )
    return [
        line.strip().replace("\\", "/")
        for line in result.stdout.splitlines()
        if line.strip()
    ]


def hash_rar_member(path: Path, member: str) -> tuple[str, int]:
    extractor = shutil.which("bsdtar") or shutil.which("tar")
    if extractor is None:
        raise LargeCorpusBuildError("RAR extraction requires bsdtar or tar on PATH")
    process = subprocess.Popen(
        [extractor, "-xOf", str(path), member],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    if process.stdout is None:
        process.kill()
        raise LargeCorpusBuildError(f"Unable to read {path}#{member}")
    digest = hashlib.sha256()
    byte_count = 0
    try:
        for chunk in iter(lambda: process.stdout.read(CHUNK_SIZE), b""):
            byte_count += len(chunk)
            digest.update(chunk)
        _, stderr = process.communicate()
    finally:
        process.stdout.close()
    if process.returncode != 0:
        raise LargeCorpusBuildError(
            stderr.decode("utf-8", errors="replace").strip()
            or f"{extractor} exited {process.returncode}"
        )
    return digest.hexdigest(), byte_count


def base_capabilities(
    kind: str, item_format: str, tags: set[str]
) -> dict[str, dict[str, str]]:
    capabilities = {
        name: {"state": "not_applicable", "reason": "not asserted for this corpus item"}
        for name in CAPABILITY_NAMES
    }

    def required(
        name: str, source: str, assertion: str, strategy: str | None = None
    ) -> None:
        entry = {"state": "required", "source": source, "assertion": assertion}
        if strategy:
            entry["strategy"] = strategy
        capabilities[name] = entry

    def allowed(name: str, reason: str, strategy: str | None = None) -> None:
        entry = {"state": "allowed", "reason": reason}
        if strategy:
            entry["strategy"] = strategy
        capabilities[name] = entry

    required(
        "file_discovery",
        "manifest.relative_path",
        "File path and extension are discoverable from the corpus manifest.",
    )
    required(
        "magic_container_detection",
        "file signature",
        "The media file has real bytes suitable for signature probing.",
    )
    required("kind_normalization", "manifest.kind", f"Media kind normalizes to {kind}.")
    required(
        "metadata_file_magic",
        "file/magic",
        "File or magic probing can classify the source bytes.",
    )
    required(
        "content_hash",
        "manifest.sha256",
        "SHA-256 content hash is pinned for this corpus item.",
    )
    required(
        "failure_classification",
        "positive-corpus-manifest",
        "Positive corpus item must not satisfy corrupt/negative failure coverage.",
    )

    if kind == "sidecar":
        required(
            "metadata_exiftool",
            "sidecar parser",
            "Sidecar metadata can be parsed or associated.",
        )
        required(
            "sidecar_association",
            "manifest group",
            "Sidecar is part of an explicit related asset group.",
        )
        allowed(
            "related_asset_grouping",
            "Sidecar grouping is asserted by profile group manifests.",
        )
        return capabilities

    required(
        "metadata_exiftool", "exiftool", "Metadata extraction can inspect this source."
    )
    required(
        "metadata_imagemagick_libvips",
        "image metadata probe",
        "Dimensions or decode-probe metadata are available.",
    )
    required(
        "technical_dimensions",
        "image/video probe",
        "Technical dimensions are available or discoverable.",
    )
    required(
        "thumbnail_generation",
        "decode path",
        "Thumbnail input can be generated from the item.",
        "decoded-image",
    )
    required(
        "ai_resize_input",
        "thumbnail fixture",
        "Decoded visual content is eligible as an AI resize input.",
        "decoded-image",
    )
    required(
        "perceptual_hash",
        "decoded pixels",
        "Perceptual hash input is available for visual comparison.",
        "decoded-image",
    )
    required(
        "color_analysis",
        "thumbnail-derived",
        "Color analysis can consume decoded thumbnail input.",
        "thumbnail-derived",
    )
    allowed(
        "camera_device_lens",
        "Camera/device/lens fields may be absent unless source metadata provides them.",
    )
    allowed(
        "canonical_time",
        "Captured/created time may be absent in public source datasets.",
    )
    allowed(
        "metadata_codec_probe", "Codec-specific probing is optional for this format."
    )
    allowed(
        "related_asset_grouping",
        "Related-asset grouping roles are allowed when group metadata references this item.",
    )
    allowed(
        "face_detection_recognition",
        "Biometric face assertions are required only for dedicated face samples.",
        "biometric-gated",
    )

    if "geotagged" in tags:
        required(
            "gps_location",
            "source coordinate metadata",
            "GPS or coordinate metadata is present for this item.",
        )
    else:
        allowed(
            "gps_location",
            "GPS/location fields may be absent unless source metadata provides them.",
        )

    if item_format in RAW_FORMATS:
        required(
            "metadata_libraw_preview",
            "LibRaw",
            "RAW preview or metadata probe is meaningful for this source.",
            "raw-preview",
        )
        for name in (
            "thumbnail_generation",
            "ai_resize_input",
            "perceptual_hash",
            "color_analysis",
        ):
            capabilities[name]["strategy"] = "raw-preview"
    else:
        allowed(
            "metadata_libraw_preview",
            "LibRaw preview extraction is only meaningful for RAW-like formats.",
        )

    if kind == "video":
        required(
            "metadata_ffprobe", "ffprobe", "Video container metadata can be probed."
        )
        required("technical_duration", "ffprobe", "Video duration is available.")
        required(
            "technical_frame_count",
            "ffprobe",
            "Video frame count is available or derivable.",
        )
        required("technical_frame_rate", "ffprobe", "Video frame rate is available.")
        required(
            "technical_streams_tracks",
            "ffprobe",
            "Video stream/track metadata is available.",
        )
        required(
            "video_keyframe_poster",
            "ffprobe keyframe",
            "Representative keyframe/poster extraction is eligible.",
            "representative-frame",
        )
        for name in (
            "thumbnail_generation",
            "ai_resize_input",
            "perceptual_hash",
            "color_analysis",
            "ai_object_scene",
        ):
            required(
                name,
                "representative video frame",
                "Visual analysis can consume a representative video frame.",
                "representative-frame",
            )
    else:
        allowed("metadata_ffprobe", "ffprobe is only required for video containers.")

    if kind == "animated_image" or "animated" in tags:
        required(
            "animated_frame_extraction",
            "animated decoder",
            "Animated frame extraction is eligible for this item.",
            "animated-frame-policy",
        )
    else:
        allowed(
            "animated_frame_extraction",
            "Animated frame extraction is only required for animated media.",
        )

    if "ai_label" in tags or "object_label" in tags or "scene_label" in tags:
        required(
            "ai_object_scene",
            "source labels",
            "Source labels make this item eligible for AI object/scene assertions.",
            "decoded-image",
        )
    else:
        allowed(
            "ai_object_scene",
            "AI object/scene analysis may run on decoded visual content.",
            "decoded-image",
        )

    if "face" in tags:
        required(
            "face_detection_recognition",
            "LFW identity label",
            "Face detection/recognition eligibility is asserted for this gated face sample.",
            "biometric-gated",
        )

    return capabilities


def template_expectation(
    template_id: str, kind: str, item_format: str, tags: set[str]
) -> dict[str, Any]:
    return {
        "item_id": template_id,
        "relative_path": f"photos/templates/{template_id}.{item_format if item_format != 'jpg' else 'jpg'}",
        "expected": {"capabilities": base_capabilities(kind, item_format, tags)},
    }


def expected_ref(template_id: str, tags: Iterable[str], **extra: Any) -> dict[str, Any]:
    payload: dict[str, Any] = {
        "scale_template_expectation_ref": template_id,
        "scale_template_item_id": template_id,
        "scale_template_relative_path": f"photos/templates/{template_id}.{template_id.rsplit('_', 1)[-1]}",
        "coverage_tags": sorted(set(tags)),
    }
    payload.update(extra)
    return payload


def expected_full(
    kind: str, item_format: str, tags: Iterable[str], **extra: Any
) -> dict[str, Any]:
    tag_set = set(tags)
    payload: dict[str, Any] = {
        "capabilities": base_capabilities(kind, item_format, tag_set),
        "coverage_tags": sorted(tag_set),
    }
    payload.update(extra)
    return payload


def template_id_for(kind: str, item_format: str, tags: Iterable[str]) -> str:
    tag_set = set(tags)
    if kind == "video":
        return f"template_video_{item_format}"
    if kind == "sidecar":
        return f"template_sidecar_{item_format}"
    if item_format in {
        "3fr",
        "arw",
        "cr2",
        "cr3",
        "crw",
        "dng",
        "erf",
        "fff",
        "mos",
        "mrw",
        "nef",
        "orf",
        "pef",
        "raf",
        "raw",
        "rw2",
        "rwl",
        "srw",
    }:
        return f"template_raw_{item_format}"
    if "face" in tag_set:
        return f"template_face_{item_format}"
    if "geotagged" in tag_set:
        return f"template_geotagged_{item_format}"
    if kind == "animated_image":
        return f"template_animated_{item_format}"
    return f"template_image_{item_format}"


def source(
    dataset: str,
    source_url: str,
    landing_url: str,
    license_value: str,
    license_name: str,
    attribution: str,
    citation_key: str,
) -> dict[str, Any]:
    return {
        "dataset": dataset,
        "source_url": source_url,
        "landing_url": landing_url,
        "license": license_value,
        "license_name": license_name,
        "attribution": attribution,
        "citation_key": citation_key,
        "redistribution": "download_by_script",
    }


def archive_download(
    archive: ArchiveInfo, member: str, member_hash: tuple[str, int]
) -> dict[str, Any]:
    sha256, byte_size = member_hash
    return {
        "archive_url": archive.url,
        "archive_member": member,
        "archive_sha256": archive.sha256,
        "archive_byte_size": archive.byte_size,
        "cache_name": archive.cache_name,
        "sha256": sha256,
        "byte_size": byte_size,
    }


def direct_download(downloaded: DownloadedFile) -> dict[str, Any]:
    return {
        "url": downloaded.url,
        "cache_name": downloaded.cache_name,
        "sha256": downloaded.sha256,
        "byte_size": downloaded.byte_size,
    }


def manifest_item(
    *,
    item_id: str,
    relative_path: str,
    media_class: str,
    kind: str,
    item_format: str,
    item_source: dict[str, Any],
    sha256: str,
    byte_size: int,
    tags: Iterable[str],
    download: dict[str, Any] | None = None,
    fixture: dict[str, Any] | None = None,
    groups: dict[str, Any] | None = None,
    full_expected: bool = False,
    expected_extra: dict[str, Any] | None = None,
) -> dict[str, Any]:
    tag_list = sorted(set(tags))
    template_id = template_id_for(kind, item_format, tag_list)
    expected = (
        expected_full(kind, item_format, tag_list, **(expected_extra or {}))
        if full_expected
        else expected_ref(template_id, tag_list, **(expected_extra or {}))
    )
    item: dict[str, Any] = {
        "id": item_id,
        "relative_path": relative_path,
        "media_class": media_class,
        "kind": kind,
        "format": item_format,
        "source": item_source,
        "sha256": sha256,
        "byte_size": byte_size,
        "expected": expected,
    }
    if download:
        item["download"] = download
    if fixture:
        item["fixture"] = fixture
    if groups:
        item["groups"] = groups
    return item


def add_template(
    templates: dict[str, dict[str, Any]],
    kind: str,
    item_format: str,
    tags: Iterable[str],
) -> None:
    template_id = template_id_for(kind, item_format, tags)
    if template_id not in templates:
        templates[template_id] = template_expectation(
            template_id, kind, item_format, set(tags)
        )


def archive_source_url(archive: ArchiveInfo, member: str) -> str:
    return f"{archive.url}#{urllib.parse.quote(member, safe='/')}"


def build_coco(
    cache_root: Path, full_expected: bool
) -> tuple[list[dict[str, Any]], dict[str, Any], list[dict[str, Any]]]:
    image_archive = archive_info(cache_root, COCO_IMAGE_ARCHIVE_URL, "coco_val2017.zip")
    annotation_archive = archive_info(
        cache_root, COCO_ANNOTATION_ARCHIVE_URL, "coco_annotations_trainval2017.zip"
    )
    with zipfile.ZipFile(annotation_archive.path) as archive:
        instances = json.loads(
            archive.read("annotations/instances_val2017.json").decode("utf-8")
        )
        captions = json.loads(
            archive.read("annotations/captions_val2017.json").decode("utf-8")
        )
    categories = {category["id"]: category for category in instances["categories"]}
    annotations_by_image: dict[int, list[dict[str, Any]]] = defaultdict(list)
    for annotation in instances["annotations"]:
        annotations_by_image[annotation["image_id"]].append(annotation)
    captions_by_image: dict[int, list[dict[str, Any]]] = defaultdict(list)
    for caption in captions["annotations"]:
        captions_by_image[caption["image_id"]].append(caption)
    image_rows = sorted(instances["images"], key=lambda row: row["file_name"])
    members = [f"val2017/{row['file_name']}" for row in image_rows]
    hashes = hash_zip_members(image_archive.path, members)
    items = []
    related_groups = []
    for index, row in enumerate(image_rows):
        member = f"val2017/{row['file_name']}"
        member_hash = hashes[member]
        annotations = annotations_by_image[row["id"]]
        label_names = [
            categories[annotation["category_id"]]["name"] for annotation in annotations
        ]
        tags = {"ai_label", "object_label", "native_real", "coco"}
        if "person" in label_names:
            tags.add("human")
            tags.add("person")
        relative_path = f"photos/coco_2017/val2017/{row['file_name']}"
        item_id = f"coco_2017_{Path(row['file_name']).stem}"
        groups = None
        if index < 100:
            groups = {"related_asset_group": f"realworld_sidecar_{index:03d}"}
        items.append(
            manifest_item(
                item_id=item_id,
                relative_path=relative_path,
                media_class="native_real",
                kind="image",
                item_format="jpg",
                item_source=source(
                    "coco_2017",
                    archive_source_url(image_archive, member),
                    row.get("coco_url")
                    or f"http://images.cocodataset.org/val2017/{row['file_name']}",
                    "https://creativecommons.org/licenses/by/2.0/",
                    "Attribution License",
                    "COCO Consortium",
                    "lin2014microsoftcoco",
                ),
                sha256=member_hash[0],
                byte_size=member_hash[1],
                tags=tags,
                download=archive_download(image_archive, member, member_hash),
                groups=groups,
                full_expected=full_expected,
                expected_extra={
                    "source_labels": sorted(set(label_names))[:20],
                    "caption_count": len(captions_by_image[row["id"]]),
                    "width": row.get("width"),
                    "height": row.get("height"),
                },
            )
        )
    inventory = {
        "source_id": "coco_2017",
        "selected_items": len(items),
        "skipped_items": 0,
        "verified_items": len(items),
        "archives": [
            archive_row(image_archive, len(items), 0),
            archive_row(annotation_archive, 2, 0),
        ],
        "notes": "Full COCO 2017 validation split selected from val2017.zip.",
    }
    for index in range(100):
        primary = items[index]["id"]
        sidecar_id = f"realworld_coco_sidecar_{index:03d}"
        related_groups.append(
            {
                "id": f"realworld_sidecar_{index:03d}",
                "type": "sidecar_pair",
                "members": [primary, sidecar_id],
                "representative": primary,
                "reason": "Deterministic public-source sidecar paired with a real COCO media item.",
            }
        )
    return items, inventory, related_groups


def archive_row(
    archive: ArchiveInfo, selected_members: int, skipped_members: int
) -> dict[str, Any]:
    return {
        "url": archive.url,
        "cache_name": archive.cache_name,
        "sha256": archive.sha256,
        "byte_size": archive.byte_size,
        "selected_members": selected_members,
        "skipped_members": skipped_members,
    }


def build_inria(
    cache_root: Path, full_expected: bool
) -> tuple[
    list[dict[str, Any]], dict[str, Any], list[dict[str, Any]], list[dict[str, Any]]
]:
    archives = {
        "holidays_jpg1": archive_info(
            cache_root, HOLIDAYS_JPG1_URL, "inria_holidays_jpg1.tar.gz"
        ),
        "holidays_jpg2": archive_info(
            cache_root, HOLIDAYS_JPG2_URL, "inria_holidays_jpg2.tar.gz"
        ),
        "copydays_original": archive_info(
            cache_root, COPYDAYS_ORIGINAL_URL, "copydays_original.tar.gz"
        ),
        "copydays_strong": archive_info(
            cache_root, COPYDAYS_STRONG_URL, "copydays_strong.tar.gz"
        ),
        "copydays_jpeg": archive_info(
            cache_root, COPYDAYS_JPEG_URL, "copydays_jpeg.tar.gz"
        ),
        "copydays_crop": archive_info(
            cache_root, COPYDAYS_CROP_URL, "copydays_crop.tar.gz"
        ),
    }
    items: list[dict[str, Any]] = []
    duplicate_members: dict[str, list[str]] = defaultdict(list)
    similarity_members: dict[str, list[str]] = defaultdict(list)
    archive_counts: Counter[str] = Counter()

    for archive_key in ("holidays_jpg1", "holidays_jpg2"):
        archive = archives[archive_key]
        hashes = hash_tar_members(archive.path)
        for member, member_hash in sorted(hashes.items()):
            if not member.startswith("jpg/") or not member.lower().endswith(".jpg"):
                continue
            stem = Path(member).stem
            group_id = f"holidays_scene_{stem[:4]}"
            item_id = f"inria_holidays_{stem}"
            similarity_members[group_id].append(item_id)
            items.append(
                manifest_item(
                    item_id=item_id,
                    relative_path=f"photos/inria_holidays/holidays/{Path(member).name}",
                    media_class="native_real",
                    kind="image",
                    item_format="jpg",
                    item_source=source(
                        "inria_holidays",
                        archive_source_url(archive, member),
                        "https://lear.inrialpes.fr/~jegou/data.php.html",
                        "inria-research-dataset",
                        "INRIA Holidays research dataset terms",
                        "INRIA Holidays and Copydays dataset; Jegou, Douze, and Schmid",
                        "jegou2008hamming",
                    ),
                    sha256=member_hash[0],
                    byte_size=member_hash[1],
                    tags={"native_real", "same_scene", "retrieval", "holidays"},
                    download=archive_download(archive, member, member_hash),
                    groups={"similarity_group": group_id},
                    full_expected=full_expected,
                )
            )
            archive_counts[archive_key] += 1

    copyday_specs = [
        ("copydays_original", "original", "none"),
        ("copydays_strong", "strong", "strong"),
        ("copydays_jpeg", "jpeg", "jpeg_quality"),
        ("copydays_crop", "crop", "crop"),
    ]
    for archive_key, role, attack in copyday_specs:
        archive = archives[archive_key]
        hashes = hash_tar_members(archive.path)
        for member, member_hash in sorted(hashes.items()):
            if not member.lower().endswith(".jpg"):
                continue
            file_name = Path(member).name
            base = Path(file_name).stem[:4]
            group_id = f"copydays_near_{base}"
            item_id = f"copydays_{role}_{slug(member)}"
            duplicate_members[group_id].append(item_id)
            tags = {"native_real", "retrieval", "copydays"}
            if role != "original":
                tags.add("variant")
            items.append(
                manifest_item(
                    item_id=item_id,
                    relative_path=f"photos/inria_holidays/copydays/{role}/{member}",
                    media_class="native_real",
                    kind="image",
                    item_format="jpg",
                    item_source=source(
                        "inria_holidays",
                        archive_source_url(archive, member),
                        "https://lear.inrialpes.fr/~jegou/data.php.html",
                        "inria-research-dataset",
                        "INRIA Copydays research dataset terms",
                        "INRIA Holidays and Copydays dataset; Jegou, Douze, and Schmid",
                        "jegou2008hamming",
                    ),
                    sha256=member_hash[0],
                    byte_size=member_hash[1],
                    tags=tags,
                    download=archive_download(archive, member, member_hash),
                    groups={"duplicate_group": group_id},
                    full_expected=full_expected,
                    expected_extra={"copydays_attack": attack},
                )
            )
            archive_counts[archive_key] += 1

    duplicate_groups = [
        {
            "id": group_id,
            "type": "near_perceptual",
            "members": members,
            "expected_canonical": members[0],
            "reason": "INRIA Copydays original and attack variants belong to the same near-duplicate group.",
        }
        for group_id, members in sorted(duplicate_members.items())
        if len(members) >= 2
    ]
    similarity_groups = [
        {
            "id": group_id,
            "type": "same_scene",
            "members": members,
            "not_duplicates": True,
            "expected_representative": members[0],
            "source_ground_truth": "INRIA Holidays filename group.",
        }
        for group_id, members in sorted(similarity_members.items())
        if len(members) >= 2
    ]
    inventory = {
        "source_id": "inria_holidays",
        "selected_items": len(items),
        "skipped_items": 0,
        "verified_items": len(items),
        "archives": [
            archive_row(archives[key], archive_counts[key], 0)
            for key in sorted(archives)
        ],
        "subsets": {
            "holidays": sum(
                1
                for item in items
                if "holidays" in item["expected"].get("coverage_tags", [])
            ),
            "copydays": sum(
                1
                for item in items
                if "copydays" in item["expected"].get("coverage_tags", [])
            ),
        },
    }
    return items, inventory, duplicate_groups, similarity_groups


def build_lfw(
    cache_root: Path, full_expected: bool
) -> tuple[list[dict[str, Any]], dict[str, Any], list[dict[str, Any]]]:
    archive = archive_info(cache_root, LFW_URL, "lfw.tgz")
    all_members = sorted(hash_tar_members(archive.path))
    person_members: dict[str, list[str]] = defaultdict(list)
    for member in all_members:
        parts = member.split("/")
        if len(parts) == 3 and parts[0] == "lfw" and member.lower().endswith(".jpg"):
            person_members[parts[1]].append(member)
    selected: list[str] = []
    for person in sorted(
        person for person, members in person_members.items() if len(members) >= 2
    )[:50]:
        selected.extend(sorted(person_members[person])[:2])
    for person in sorted(person_members):
        for member in sorted(person_members[person]):
            if member not in selected:
                selected.append(member)
            if len(selected) >= 1000:
                break
        if len(selected) >= 1000:
            break
    selected = selected[:1000]
    hashes = hash_tar_members(archive.path, selected)
    members_by_identity: dict[str, list[str]] = defaultdict(list)
    items = []
    for member in selected:
        person = member.split("/")[1]
        file_name = Path(member).name
        stem = Path(file_name).stem
        group_id = f"lfw_identity_{slug(person)}"
        item_id = f"lfw_{slug(stem)}"
        members_by_identity[group_id].append(item_id)
        member_hash = hashes[member]
        items.append(
            manifest_item(
                item_id=item_id,
                relative_path=f"photos/lfw/{person}/{file_name}",
                media_class="native_real",
                kind="image",
                item_format="jpg",
                item_source=source(
                    "lfw",
                    archive_source_url(archive, member),
                    "https://vis-www.cs.umass.edu/lfw/",
                    "lfw-research-biometric-dataset",
                    "LFW research biometric dataset terms",
                    "Labeled Faces in the Wild; Huang et al.",
                    "huang2007lfw",
                ),
                sha256=member_hash[0],
                byte_size=member_hash[1],
                tags={"native_real", "face", "human", "person", "biometric"},
                download=archive_download(archive, member, member_hash),
                groups={"similarity_group": group_id},
                full_expected=full_expected,
                expected_extra={"identity_label": person},
            )
        )
    groups = [
        {
            "id": group_id,
            "type": "same_subject",
            "members": members,
            "not_duplicates": True,
            "expected_representative": members[0],
            "source_ground_truth": "LFW identity directory label.",
        }
        for group_id, members in sorted(members_by_identity.items())
        if len(members) >= 2
    ]
    inventory = {
        "source_id": "lfw",
        "selected_items": len(items),
        "skipped_items": max(0, len(all_members) - len(items)),
        "verified_items": len(items),
        "archives": [
            archive_row(archive, len(items), max(0, len(all_members) - len(items)))
        ],
    }
    return items, inventory, groups


def build_sidecars(
    primary_items: list[dict[str, Any]],
    related_groups: list[dict[str, Any]],
    full_expected: bool,
) -> tuple[list[dict[str, Any]], dict[str, Any]]:
    items = []
    for index, group in enumerate(related_groups):
        sidecar_id = group["members"][1]
        content = json.dumps(
            {
                "schema": "minnex-test-sidecar",
                "primary_item_id": group["members"][0],
                "sequence": index,
                "caption": f"Deterministic public-source sidecar {index:03d}",
            },
            sort_keys=True,
        ).encode("utf-8")
        sha256 = hash_bytes(content)
        fixture = {
            "encoding": "utf-8",
            "content": content.decode("utf-8"),
            "sha256": sha256,
            "byte_size": len(content),
        }
        items.append(
            manifest_item(
                item_id=sidecar_id,
                relative_path=f"sidecars/realworld/{sidecar_id}.json",
                media_class="native_real",
                kind="sidecar",
                item_format="json",
                item_source=source(
                    "minnex_test_fixture",
                    f"file://minnex-test-fixture/{sidecar_id}.json",
                    "https://github.com/ZarK/minnex.photos",
                    "synthetic-test-fixture",
                    "Minnex.Photos deterministic test fixture",
                    "Minnex.Photos test fixture",
                    "minnex_test_fixture",
                ),
                sha256=sha256,
                byte_size=len(content),
                tags={"sidecar", "realworld", "relationship"},
                fixture=fixture,
                groups={"related_asset_group": group["id"]},
                full_expected=full_expected,
            )
        )
    inventory = {
        "source_id": "minnex_test_fixture",
        "selected_items": len(items),
        "skipped_items": 0,
        "verified_items": len(items),
        "per_file_urls": [item["source"]["source_url"] for item in items],
    }
    return items, inventory


def read_csv_url(
    cache_root: Path, url: str, cache_name: str, *, skip_network: bool
) -> list[dict[str, str]]:
    downloaded = download_to_cache(
        url, cache_root, cache_name, skip_network=skip_network
    )
    path = cache_root / "downloads" / downloaded.cache_name
    with path.open("r", encoding="utf-8", newline="") as handle:
        return list(csv.DictReader(handle))


def build_open_images(
    cache_root: Path, full_expected: bool, *, skip_network: bool
) -> tuple[list[dict[str, Any]], dict[str, Any]]:
    metadata = read_csv_url(
        cache_root,
        OPEN_IMAGES_METADATA_URL,
        "open_images_validation_metadata.csv",
        skip_network=skip_network,
    )
    labels = read_csv_url(
        cache_root,
        OPEN_IMAGES_LABELS_URL,
        "open_images_val_human_labels.csv",
        skip_network=skip_network,
    )
    classes = read_csv_url(
        cache_root,
        OPEN_IMAGES_CLASSES_URL,
        "open_images_class_descriptions.csv",
        skip_network=skip_network,
    )
    class_names = {
        row.get("LabelName", ""): row.get("DisplayName", "") for row in classes
    }
    positive_labels: dict[str, list[str]] = defaultdict(list)
    negative_labels: dict[str, list[str]] = defaultdict(list)
    for row in labels:
        image_id = row.get("ImageID", "")
        label = class_names.get(row.get("LabelName", ""), row.get("LabelName", ""))
        if row.get("Confidence") == "1":
            positive_labels[image_id].append(label)
        else:
            negative_labels[image_id].append(label)
    items = []
    skipped = 0
    for row in metadata:
        if len(items) >= 500:
            break
        image_id = row.get("ImageID", "").lower()
        if not re.fullmatch(r"[0-9a-f]{16}", image_id):
            skipped += 1
            continue
        labels_for_item = positive_labels.get(image_id, [])
        if not labels_for_item:
            skipped += 1
            continue
        url = f"https://open-images-dataset.s3.amazonaws.com/validation/{image_id}.jpg"
        try:
            downloaded = download_to_cache(
                url,
                cache_root,
                f"open_images_v7_{image_id}.jpg",
                skip_network=skip_network,
            )
        except Exception:
            skipped += 1
            continue
        tags = {"native_real", "ai_label", "object_label", "open_images"}
        lowered_labels = {label.lower() for label in labels_for_item}
        if "person" in lowered_labels or "human" in lowered_labels:
            tags.add("human")
            tags.add("person")
        else:
            tags.add("negative_evidence")
        license_value = row.get("License", "") or "open-images-license-reviewed"
        license_name = (
            license_value.rsplit("/", 2)[-2].upper()
            if license_value.startswith("https://creativecommons.org/")
            else "Open Images source license"
        )
        items.append(
            manifest_item(
                item_id=f"open_images_v7_{image_id}",
                relative_path=f"photos/open_images_v7/{image_id}.jpg",
                media_class="native_real",
                kind="image",
                item_format="jpg",
                item_source=source(
                    "open_images_v7",
                    url,
                    row.get("OriginalLandingURL")
                    or "https://storage.googleapis.com/openimages/web/index.html",
                    license_value,
                    license_name,
                    html.unescape(row.get("Author", "") or "Open Images contributor"),
                    "kuznetsova2020openimages",
                ),
                sha256=downloaded.sha256,
                byte_size=downloaded.byte_size,
                tags=tags,
                download=direct_download(downloaded),
                full_expected=full_expected,
                expected_extra={
                    "source_labels": sorted(set(labels_for_item))[:20],
                    "negative_labels": sorted(set(negative_labels.get(image_id, [])))[
                        :20
                    ],
                },
            )
        )
    inventory = {
        "source_id": "open_images_v7",
        "selected_items": len(items),
        "skipped_items": skipped,
        "verified_items": len(items),
        "per_file_urls": [item["download"]["url"] for item in items],
        "metadata_urls": [
            OPEN_IMAGES_METADATA_URL,
            OPEN_IMAGES_LABELS_URL,
            OPEN_IMAGES_CLASSES_URL,
        ],
    }
    return items, inventory


def build_stanford(
    cache_root: Path, full_expected: bool, *, skip_network: bool
) -> tuple[list[dict[str, Any]], dict[str, Any], list[dict[str, Any]]]:
    categories = {
        "book_covers": ["Droid", "E63", "Palm", "Canon"],
        "business_cards": ["Droid", "E63", "Palm", "Canon"],
        "cd_covers": ["Palm", "Droid", "E63", "Canon"],
        "landmarks": ["Query"],
        "print": ["E63", "Droid", "Palm", "Canon"],
        "video_frames": ["iPhone", "N900", "N97", "5800"],
    }
    items = []
    groups = []
    skipped = 0
    root = "https://web.cs.wpi.edu/~claypool/mmsys-dataset/2011/stanford/mvs_images"
    for category, devices in categories.items():
        for number in range(1, 61):
            if len(items) >= 300:
                break
            file_name = f"{number:03d}.jpg"
            group_id = f"mvs_{slug(category)}_{number:03d}"
            group_members = []
            for device in ["Reference", devices[(number - 1) % len(devices)]]:
                url = f"{root}/{category}/{device}/{file_name}"
                try:
                    downloaded = download_to_cache(
                        url,
                        cache_root,
                        f"stanford_mvs_{category}_{device}_{file_name}",
                        skip_network=skip_network,
                    )
                except Exception:
                    skipped += 1
                    continue
                role = "reference" if device == "Reference" else "query"
                item_id = f"stanford_mvs_{slug(category)}_{number:03d}_{slug(device)}"
                group_members.append(item_id)
                items.append(
                    manifest_item(
                        item_id=item_id,
                        relative_path=f"photos/stanford_mvs/{category}/{device}/{file_name}",
                        media_class="native_real",
                        kind="image",
                        item_format="jpg",
                        item_source=source(
                            "stanford_mobile_visual_search",
                            url,
                            "https://purl.stanford.edu/rb470rw0983",
                            "stanford-mvs-research-dataset",
                            "Stanford Mobile Visual Search research dataset terms",
                            "Stanford Mobile Visual Search Dataset; Chandrasekhar et al.",
                            "chandrasekhar2011stanfordmvs",
                        ),
                        sha256=downloaded.sha256,
                        byte_size=downloaded.byte_size,
                        tags={"native_real", "retrieval", "query_reference", category},
                        download=direct_download(downloaded),
                        groups={"similarity_group": group_id},
                        full_expected=full_expected,
                        expected_extra={
                            "retrieval_role": role,
                            "retrieval_category": category,
                        },
                    )
                )
            if len(group_members) >= 2:
                groups.append(
                    {
                        "id": group_id,
                        "type": "same_subject",
                        "members": group_members,
                        "not_duplicates": True,
                        "expected_representative": group_members[0],
                        "source_ground_truth": "Stanford MVS query/reference filename pairing.",
                    }
                )
    selected_items = items[:300]
    selected_ids = {item["id"] for item in selected_items}
    selected_groups = [
        {
            **group,
            "members": [
                member for member in group["members"] if member in selected_ids
            ],
        }
        for group in groups
    ]
    selected_groups = [group for group in selected_groups if len(group["members"]) >= 2]
    inventory = {
        "source_id": "stanford_mobile_visual_search",
        "selected_items": len(selected_items),
        "skipped_items": skipped,
        "verified_items": len(selected_items),
        "per_file_urls": [item["download"]["url"] for item in selected_items],
    }
    return selected_items, inventory, selected_groups


RAW_ROW_RE = re.compile(
    r"href='(?P<url>https://raw\.pixls\.us/getfile\.php/(?P<id>[0-9]+)/nice/(?P<name>[^']+))'.*?"
    r"sha256 Checksum'>(?P<sha>[0-9a-f]{64})</span>.*?\((?P<size>[0-9.]+)(?P<unit>[KMGT]B)\)",
    re.IGNORECASE,
)


def raw_size_bytes(value: str, unit: str) -> int:
    multiplier = {"KB": 1024, "MB": 1024**2, "GB": 1024**3, "TB": 1024**4}[unit.upper()]
    return int(float(value) * multiplier)


def build_raw_pixls(
    cache_root: Path, full_expected: bool, *, skip_network: bool
) -> tuple[list[dict[str, Any]], dict[str, Any]]:
    downloaded = download_to_cache(
        RAW_PIXLS_REPOSITORY_URL,
        cache_root,
        "raw_pixls_repository.json",
        skip_network=skip_network,
    )
    repository = json.loads(
        (cache_root / "downloads" / downloaded.cache_name).read_text(encoding="utf-8")
    )
    candidates = []
    for row in repository.get("data", []):
        if not isinstance(row, list) or len(row) < 8:
            continue
        match = RAW_ROW_RE.search(str(row[7]))
        if not match:
            continue
        file_name = urllib.parse.unquote(match.group("name").replace("\\/", "/"))
        extension = Path(file_name).suffix.lower().lstrip(".")
        if not extension or extension not in RAW_FORMATS:
            continue
        candidates.append(
            (
                raw_size_bytes(match.group("size"), match.group("unit")),
                extension,
                row,
                match,
            )
        )
    candidates.sort(key=lambda entry: (entry[0], entry[1], entry[3].group("id")))
    items = []
    skipped = 0
    seen_extensions: Counter[str] = Counter()
    selected_ids: set[str] = set()
    for _, extension, row, match in candidates:
        if len(items) >= 75:
            break
        raw_id = match.group("id")
        if raw_id in selected_ids:
            continue
        raw_url = html.unescape(match.group("url").replace("\\/", "/"))
        parsed_url = urllib.parse.urlsplit(raw_url)
        url = urllib.parse.urlunsplit(
            (
                parsed_url.scheme,
                parsed_url.netloc,
                urllib.parse.quote(parsed_url.path),
                parsed_url.query,
                parsed_url.fragment,
            )
        )
        file_name = urllib.parse.unquote(match.group("name").replace("\\/", "/"))
        cache_name = f"raw_pixls_us_{raw_id}_{slug(file_name)}"
        try:
            file_download = download_to_cache(
                url, cache_root, cache_name, skip_network=skip_network
            )
        except Exception:
            skipped += 1
            continue
        if file_download.sha256 != match.group("sha"):
            skipped += 1
            continue
        selected_ids.add(raw_id)
        seen_extensions[extension] += 1
        item_id = f"raw_pixls_us_{extension}_{raw_id}"
        items.append(
            manifest_item(
                item_id=item_id,
                relative_path=f"photos/raw_pixls_us/{extension}/{item_id}.{extension}",
                media_class="native_real",
                kind="image",
                item_format=extension.replace("cr3", "cr3"),
                item_source=source(
                    "raw_pixls_us",
                    url,
                    "https://raw.pixls.us/",
                    "https://creativecommons.org/publicdomain/zero/1.0/",
                    "Creative Commons Zero - Public Domain Dedication",
                    "raw.pixls.us contributors",
                    "raw_pixls_us",
                ),
                sha256=file_download.sha256,
                byte_size=file_download.byte_size,
                tags={"native_real", "raw", "camera_metadata"},
                download=direct_download(file_download),
                full_expected=full_expected,
                expected_extra={
                    "camera_make": str(row[0]),
                    "camera_model": str(row[1]),
                    "raw_mode": str(row[2]),
                },
            )
        )
    inventory = {
        "source_id": "raw_pixls_us",
        "selected_items": len(items),
        "skipped_items": skipped,
        "verified_items": len(items),
        "per_file_urls": [item["download"]["url"] for item in items],
        "extension_counts": dict(seen_extensions),
    }
    return items, inventory


def build_poly_haven(
    cache_root: Path, full_expected: bool, *, skip_network: bool
) -> tuple[list[dict[str, Any]], dict[str, Any]]:
    downloaded = download_to_cache(
        POLY_HAVEN_ASSETS_URL,
        cache_root,
        "poly_haven_hdris.json",
        skip_network=skip_network,
    )
    assets = json.loads(
        (cache_root / "downloads" / downloaded.cache_name).read_text(encoding="utf-8")
    )
    items = []
    skipped = 0
    for slug_name in sorted(assets):
        if len(items) >= 20:
            break
        url = f"https://dl.polyhaven.org/file/ph-assets/HDRIs/hdr/1k/{slug_name}_1k.hdr"
        try:
            file_download = download_to_cache(
                url,
                cache_root,
                f"poly_haven_{slug_name}_1k.hdr",
                skip_network=skip_network,
            )
        except Exception:
            skipped += 1
            continue
        items.append(
            manifest_item(
                item_id=f"poly_haven_{slug(slug_name)}_hdr",
                relative_path=f"photos/poly_haven/hdr/{slug_name}_1k.hdr",
                media_class="native_real",
                kind="image",
                item_format="hdr",
                item_source=source(
                    "poly_haven",
                    url,
                    f"https://polyhaven.com/a/{slug_name}",
                    "https://creativecommons.org/publicdomain/zero/1.0/",
                    "CC0",
                    "Poly Haven",
                    "poly_haven",
                ),
                sha256=file_download.sha256,
                byte_size=file_download.byte_size,
                tags={"native_real", "hdr", "color_depth"},
                download=direct_download(file_download),
                full_expected=full_expected,
            )
        )
    inventory = {
        "source_id": "poly_haven",
        "selected_items": len(items),
        "skipped_items": skipped,
        "verified_items": len(items),
        "per_file_urls": [item["download"]["url"] for item in items],
    }
    return items, inventory


def commons_query(params: dict[str, str]) -> dict[str, Any]:
    encoded = urllib.parse.urlencode(params)
    request = urllib.request.Request(
        f"{COMMONS_API_URL}?{encoded}", headers={"User-Agent": USER_AGENT}
    )
    with urllib.request.urlopen(request, timeout=20) as response:
        return json.loads(response.read().decode("utf-8"))


def extmetadata_value(extmetadata: dict[str, Any], key: str) -> str:
    value = extmetadata.get(key, {})
    if isinstance(value, dict):
        raw = value.get("value")
        if isinstance(raw, str):
            return re.sub(r"<[^>]+>", "", html.unescape(raw)).strip()
    return ""


def build_wikimedia(
    cache_root: Path, full_expected: bool, *, skip_network: bool
) -> tuple[list[dict[str, Any]], dict[str, Any]]:
    if skip_network:
        raise LargeCorpusBuildError(
            "Wikimedia geodata selection requires network access"
        )
    coordinates = [
        (48.858, 2.294),
        (48.861, 2.336),
        (40.758, -73.985),
        (51.500, -0.126),
        (35.658, 139.745),
        (41.890, 12.492),
        (-33.858, 151.214),
        (52.516, 13.377),
        (37.819, -122.478),
        (59.329, 18.068),
        (55.676, 12.568),
    ]
    seen_titles: set[str] = set()
    candidates: list[dict[str, Any]] = []
    items = []
    skipped = 0
    target_candidates = 450
    for lat, lon in coordinates:
        continuation: dict[str, str] = {}
        pages_read = 0
        while len(candidates) < target_candidates and pages_read < 10:
            params = {
                "action": "query",
                "format": "json",
                "formatversion": "2",
                "generator": "geosearch",
                "ggscoord": f"{lat}|{lon}",
                "ggsprimary": "all",
                "ggsradius": "10000",
                "ggslimit": "50",
                "ggsnamespace": "6",
                "prop": "imageinfo|coordinates",
                "iiprop": "url|size|mime|sha1|extmetadata|timestamp|user",
                "iiurlwidth": "640",
                **continuation,
            }
            try:
                data = commons_query(params)
            except Exception:
                skipped += 1
                break
            pages_read += 1
            for page in data.get("query", {}).get("pages", []):
                title = page.get("title", "")
                if not isinstance(title, str) or title in seen_titles:
                    continue
                seen_titles.add(title)
                info_rows = page.get("imageinfo") or []
                if not info_rows:
                    skipped += 1
                    continue
                info = info_rows[0]
                mime = info.get("mime", "")
                original_url = info.get("url", "")
                thumb_url = info.get("thumburl")
                if not isinstance(thumb_url, str) or not thumb_url:
                    skipped += 1
                    continue
                url = thumb_url
                size = info.get("size")
                if (
                    mime not in {"image/jpeg", "image/png", "image/gif", "image/webp"}
                    or not isinstance(size, int)
                    or size <= 0
                ):
                    skipped += 1
                    continue
                extmetadata = (
                    info.get("extmetadata")
                    if isinstance(info.get("extmetadata"), dict)
                    else {}
                )
                license_short = (
                    extmetadata_value(extmetadata, "LicenseShortName")
                    or "Wikimedia Commons free license"
                )
                license_url = (
                    extmetadata_value(extmetadata, "LicenseUrl") or license_short
                )
                artist = (
                    extmetadata_value(extmetadata, "Artist")
                    or info.get("user")
                    or "Wikimedia Commons contributor"
                )
                if not artist or not license_short:
                    skipped += 1
                    continue
                extension = (
                    Path(urllib.parse.urlparse(url).path).suffix.lower().lstrip(".")
                )
                if not extension:
                    skipped += 1
                    continue
                candidates.append(
                    {
                        "artist": artist,
                        "coordinates": page.get("coordinates", []),
                        "extension": extension,
                        "license_short": license_short,
                        "license_url": license_url,
                        "original_url": original_url,
                        "size": size,
                        "title": title,
                        "url": url,
                    }
                )
            next_continue = data.get("continue")
            if not isinstance(next_continue, dict):
                break
            continuation = {key: str(value) for key, value in next_continue.items()}
            time.sleep(0.2)
        if len(candidates) >= target_candidates:
            break

    candidates.sort(key=lambda row: (row["size"], row["title"]))
    for candidate in candidates:
        if len(items) >= 300:
            break
        title = candidate["title"]
        url = candidate["url"]
        extension = candidate["extension"]
        cache_name = f"wikimedia_geodata_{len(items):03d}_{hashlib.sha256(url.encode('utf-8')).hexdigest()[:16]}.{extension or 'jpg'}"
        cached_before = (cache_root / "downloads" / cache_name).is_file()
        try:
            file_download = download_to_cache(
                url, cache_root, cache_name, skip_network=False
            )
        except Exception:
            time.sleep(15.0)
            try:
                file_download = download_to_cache(
                    url, cache_root, cache_name, skip_network=False
                )
            except Exception:
                skipped += 1
                time.sleep(2.0)
                continue
        kind = (
            "animated_image"
            if extension in {"gif", "webp", "png"} and len(items) < 50
            else "image"
        )
        tags = {"native_real", "wikimedia", "geotagged", "realworld"}
        if kind == "animated_image":
            tags.add("animated")
        item_id = f"wikimedia_geodata_{len(items):03d}_{slug(title)}"
        file_name = f"{item_id}.{extension or 'jpg'}"
        items.append(
            manifest_item(
                item_id=item_id,
                relative_path=f"photos/wikimedia_commons/geodata/{file_name}",
                media_class="native_real",
                kind=kind,
                item_format=extension or "jpg",
                item_source=source(
                    "wikimedia_commons",
                    url,
                    f"https://commons.wikimedia.org/wiki/{urllib.parse.quote(title.replace(' ', '_'), safe=':/_')}",
                    candidate["license_url"],
                    candidate["license_short"],
                    f"{candidate['artist']}; Wikimedia Commons; {candidate['license_short']}",
                    "wikimedia_commons",
                ),
                sha256=file_download.sha256,
                byte_size=file_download.byte_size,
                tags=tags,
                download=direct_download(file_download),
                full_expected=full_expected,
                expected_extra={
                    "commons_title": title,
                    "coordinates": candidate["coordinates"],
                    "original_url": candidate["original_url"],
                },
            )
        )
        if not cached_before:
            time.sleep(15.0 if len(items) % 40 == 0 else 0.2)
    inventory = {
        "source_id": "wikimedia_commons",
        "selected_items": len(items),
        "skipped_items": skipped,
        "verified_items": len(items),
        "per_file_urls": [item["download"]["url"] for item in items],
        "geosearch_coordinates": [list(pair) for pair in coordinates],
    }
    return items, inventory


def ucf_action_class(member: str) -> str | None:
    parts = [part for part in member.replace("\\", "/").split("/") if part]
    if len(parts) >= 3 and parts[-2] not in {"UCF101", "UCF-101"}:
        return parts[-2]
    match = re.match(
        r"v_(?P<action>[A-Za-z0-9]+)_g[0-9]{2}_c[0-9]{2}\.avi$", Path(member).name
    )
    return match.group("action") if match else None


def build_videos(
    cache_root: Path, full_expected: bool
) -> tuple[list[dict[str, Any]], list[dict[str, Any]], dict[str, Any], dict[str, Any]]:
    ucf_archive = archive_info(cache_root, UCF101_URL, "ucf101_hf_ucf-101.zip")
    hmdb_archive = archive_info(cache_root, HMDB51_URL, "hmdb51.zip")
    items = []
    groups = []

    with zipfile.ZipFile(ucf_archive.path) as archive:
        ucf_members = [
            info.filename
            for info in archive.infolist()
            if not info.is_dir() and info.filename.lower().endswith(".avi")
        ]
    ucf_by_class: dict[str, list[str]] = defaultdict(list)
    for member in ucf_members:
        action_class = ucf_action_class(member)
        if action_class:
            ucf_by_class[action_class].append(member)
    selected_ucf = []
    for action_class in sorted(ucf_by_class)[:25]:
        selected_ucf.extend(sorted(ucf_by_class[action_class])[:4])
    selected_ucf = selected_ucf[:100]
    ucf_hashes = hash_zip_members(ucf_archive.path, selected_ucf)
    for member in selected_ucf:
        member_hash = ucf_hashes[member]
        action_class = ucf_action_class(member)
        if not action_class:
            continue
        file_name = Path(member).name
        match = re.match(r"v_[A-Za-z0-9]+_g([0-9]{2})_c([0-9]{2})\.avi", file_name)
        group_index = match.group(1) if match else "00"
        group_id = f"ucf101_{slug(action_class)}_g{group_index}"
        item_id = f"ucf101_{slug(Path(file_name).stem)}"
        groups.append(
            {
                "id": group_id,
                "type": "same_subject",
                "members": [item_id],
                "not_duplicates": True,
                "expected_representative": item_id,
                "source_ground_truth": "UCF101 action class and source group.",
            }
        )
        items.append(
            manifest_item(
                item_id=item_id,
                relative_path=f"videos/ucf101/{action_class}/{file_name}",
                media_class="native_real",
                kind="video",
                item_format="avi",
                item_source=source(
                    "ucf101",
                    archive_source_url(ucf_archive, member),
                    "https://www.crcv.ucf.edu/research/data-sets/ucf101/",
                    "ucf101-research-video-dataset",
                    "UCF101 research video dataset terms",
                    "UCF101; Soomro, Zamir, and Shah",
                    "soomro2012ucf101",
                ),
                sha256=member_hash[0],
                byte_size=member_hash[1],
                tags={"native_real", "video", "animated", "action_class"},
                download=archive_download(ucf_archive, member, member_hash),
                full_expected=full_expected,
                expected_extra={"action_class": action_class},
            )
        )

    hmdb_members = [
        member
        for member in hash_zip_members(hmdb_archive.path)
        if member.lower().endswith(".avi")
    ]
    hmdb_by_class: dict[str, list[str]] = defaultdict(list)
    for member in hmdb_members:
        parts = member.split("/")
        if len(parts) >= 2:
            hmdb_by_class[parts[-2]].append(member)
    selected_hmdb = []
    for action_class in sorted(hmdb_by_class)[:25]:
        selected_hmdb.extend(sorted(hmdb_by_class[action_class])[:4])
    selected_hmdb = selected_hmdb[:100]
    hmdb_hashes = hash_zip_members(hmdb_archive.path, selected_hmdb)
    for member in selected_hmdb:
        member_hash = hmdb_hashes[member]
        action_class = member.split("/")[-2]
        file_name = Path(member).name
        item_id = f"hmdb51_{slug(Path(file_name).stem)}"
        items.append(
            manifest_item(
                item_id=item_id,
                relative_path=f"videos/hmdb51/{action_class}/{file_name}",
                media_class="native_real",
                kind="video",
                item_format="avi",
                item_source=source(
                    "hmdb51",
                    archive_source_url(hmdb_archive, member),
                    "https://serre-lab.clps.brown.edu/resource/hmdb-a-large-human-motion-database/",
                    "hmdb51-research-video-dataset",
                    "HMDB51 research video dataset terms",
                    "HMDB51; Kuehne et al.",
                    "kuehne2011hmdb",
                ),
                sha256=member_hash[0],
                byte_size=member_hash[1],
                tags={"native_real", "video", "animated", "action_class"},
                download=archive_download(hmdb_archive, member, member_hash),
                full_expected=full_expected,
                expected_extra={"action_class": action_class},
            )
        )
    ucf_inventory = {
        "source_id": "ucf101",
        "selected_items": len(selected_ucf),
        "skipped_items": max(0, len(ucf_members) - len(selected_ucf)),
        "verified_items": len(selected_ucf),
        "archives": [
            archive_row(
                ucf_archive,
                len(selected_ucf),
                max(0, len(ucf_members) - len(selected_ucf)),
            )
        ],
    }
    hmdb_inventory = {
        "source_id": "hmdb51",
        "selected_items": len(selected_hmdb),
        "skipped_items": max(0, len(hmdb_members) - len(selected_hmdb)),
        "verified_items": len(selected_hmdb),
        "archives": [
            archive_row(
                hmdb_archive,
                len(selected_hmdb),
                max(0, len(hmdb_members) - len(selected_hmdb)),
            )
        ],
    }
    return items, groups, ucf_inventory, hmdb_inventory


def group_manifest(
    corpus_id: str,
    duplicate_groups: list[dict[str, Any]],
    similarity_groups: list[dict[str, Any]],
    related_groups: list[dict[str, Any]],
) -> dict[str, Any]:
    return {
        "$schema": "group-manifest.schema.json",
        "schema_version": 1,
        "corpus_id": corpus_id,
        "generated_at": GENERATED_AT,
        "description": f"Generated {corpus_id} source-backed corpus groups.",
        "duplicate_groups": duplicate_groups,
        "similarity_groups": [
            group for group in similarity_groups if len(group.get("members", [])) >= 2
        ],
        "related_asset_groups": related_groups,
    }


def manifest(
    corpus_id: str,
    items: list[dict[str, Any]],
    templates: dict[str, dict[str, Any]] | None = None,
) -> dict[str, Any]:
    payload: dict[str, Any] = {
        "$schema": "corpus-manifest.schema.json",
        "schema_version": 1,
        "corpus_id": corpus_id,
        "generated_at": GENERATED_AT,
        "description": f"Generated {corpus_id} source-backed corpus manifest.",
        "items": items,
    }
    if templates:
        payload["scale_template_expectations"] = sorted(
            templates.values(), key=lambda row: row["item_id"]
        )
    return payload


def populate_templates(items: list[dict[str, Any]]) -> dict[str, dict[str, Any]]:
    templates: dict[str, dict[str, Any]] = {}
    for item in items:
        expected = item.get("expected", {})
        tags = expected.get("coverage_tags", []) if isinstance(expected, dict) else []
        add_template(templates, item["kind"], item["format"], tags)
    return templates


def positive_count(items: list[dict[str, Any]]) -> int:
    return sum(
        1
        for item in items
        if item.get("media_class") in {"native_real", "derived_real"}
        and item.get("kind") != "sidecar"
    )


def build() -> None:
    args = parse_args()
    cache_root = args.cache_root.resolve()
    manifest_root = args.manifest_root.resolve()
    inventory_root = args.inventory_root.resolve()

    coco_items, coco_inventory, realworld_groups = build_coco(
        cache_root, full_expected=False
    )
    inria_items, inria_inventory, inria_duplicate_groups, inria_similarity_groups = (
        build_inria(cache_root, full_expected=False)
    )
    lfw_items, lfw_inventory, lfw_groups = build_lfw(cache_root, full_expected=False)
    sidecar_items, sidecar_inventory = build_sidecars(
        coco_items, realworld_groups, full_expected=False
    )

    direct_items: list[dict[str, Any]] = []
    direct_inventories: list[dict[str, Any]] = []
    stanford_groups: list[dict[str, Any]] = []
    video_items: list[dict[str, Any]] = []
    video_groups: list[dict[str, Any]] = []
    video_inventories: list[dict[str, Any]] = []
    if not args.no_direct_sources:
        for builder in (
            build_open_images,
            build_raw_pixls,
            build_poly_haven,
            build_wikimedia,
        ):
            items, inventory = builder(
                cache_root, False, skip_network=args.skip_network
            )
            direct_items.extend(items)
            direct_inventories.append(inventory)
        stanford_items, stanford_inventory, stanford_groups = build_stanford(
            cache_root, False, skip_network=args.skip_network
        )
        direct_items.extend(stanford_items)
        direct_inventories.append(stanford_inventory)
        video_items, video_groups, ucf_inventory, hmdb_inventory = build_videos(
            cache_root, False
        )
        video_inventories.extend([ucf_inventory, hmdb_inventory])

    import_items = (
        coco_items
        + inria_items
        + lfw_items
        + direct_items
        + video_items
        + sidecar_items
    )

    extended_path = manifest_root / "extended-formats.manifest.json"
    if extended_path.is_file():
        extended = json.loads(extended_path.read_text(encoding="utf-8"))
        existing_ids = {item["id"] for item in import_items}
        existing_paths = {item["relative_path"].casefold() for item in import_items}
        for item in extended.get("items", []):
            if not isinstance(item, dict):
                continue
            if (
                item.get("id") in existing_ids
                or str(item.get("relative_path", "")).casefold() in existing_paths
            ):
                continue
            import_items.append(item)

    if positive_count(import_items) < 10000 and not args.no_direct_sources:
        raise LargeCorpusBuildError(
            f"import-10k has only {positive_count(import_items)} positive media items"
        )

    templates = populate_templates(
        [
            item
            for item in import_items
            if isinstance(item.get("expected"), dict)
            and "scale_template_expectation_ref" in item["expected"]
        ]
    )
    json_dump(
        manifest_root / "import-10k.manifest.json",
        manifest("import-10k", import_items, templates),
    )
    json_dump(
        manifest_root / "import-10k.groups.json",
        group_manifest(
            "import-10k",
            inria_duplicate_groups,
            inria_similarity_groups + lfw_groups + stanford_groups + video_groups,
            realworld_groups,
        ),
    )

    retrieval_items = []
    for item in inria_items:
        copied = json.loads(json.dumps(item))
        tags = copied["expected"].get("coverage_tags", [])
        copied["expected"] = expected_full(copied["kind"], copied["format"], tags)
        retrieval_items.append(copied)
    json_dump(
        manifest_root / "retrieval.manifest.json",
        manifest("retrieval", retrieval_items),
    )
    json_dump(
        manifest_root / "retrieval.groups.json",
        group_manifest(
            "retrieval", inria_duplicate_groups, inria_similarity_groups, []
        ),
    )

    face_items = []
    for item in lfw_items:
        copied = json.loads(json.dumps(item))
        tags = copied["expected"].get("coverage_tags", [])
        copied["expected"] = expected_full(
            copied["kind"],
            copied["format"],
            tags,
            identity_label=copied["expected"].get("identity_label"),
        )
        face_items.append(copied)
    json_dump(manifest_root / "faces.manifest.json", manifest("faces", face_items))
    json_dump(
        manifest_root / "faces.groups.json", group_manifest("faces", [], lfw_groups, [])
    )

    if video_items:
        full_video_items = []
        for item in video_items:
            copied = json.loads(json.dumps(item))
            tags = copied["expected"].get("coverage_tags", [])
            copied["expected"] = expected_full(
                copied["kind"],
                copied["format"],
                tags,
                action_class=copied["expected"].get("action_class"),
            )
            full_video_items.append(copied)
        json_dump(
            manifest_root / "video.manifest.json", manifest("video", full_video_items)
        )
        json_dump(
            manifest_root / "video.groups.json",
            group_manifest("video", [], video_groups, []),
        )

    realworld_items = []
    for item in coco_items[:100] + sidecar_items:
        copied = json.loads(json.dumps(item))
        tags = copied["expected"].get("coverage_tags", [])
        copied["expected"] = expected_full(copied["kind"], copied["format"], tags)
        realworld_items.append(copied)
    json_dump(
        manifest_root / "realworld.manifest.json",
        manifest("realworld", realworld_items),
    )
    json_dump(
        manifest_root / "realworld.groups.json",
        group_manifest("realworld", [], [], realworld_groups),
    )

    inventories = [
        coco_inventory,
        inria_inventory,
        lfw_inventory,
        sidecar_inventory,
        *direct_inventories,
        *video_inventories,
    ]
    source_counts = Counter(item["source"]["dataset"] for item in import_items)
    inventory_payload = {
        "schema_version": 1,
        "corpus_profile": "import-10k",
        "generated_at": GENERATED_AT,
        "summary": {
            "positive_media_items": positive_count(import_items),
            "total_manifest_items": len(import_items),
            "sidecar_items": sum(
                1 for item in import_items if item.get("kind") == "sidecar"
            ),
            "source_counts": dict(sorted(source_counts.items())),
        },
        "sources": sorted(inventories, key=lambda row: row["source_id"]),
    }
    json_dump(inventory_root / "import-10k.source-inventory.json", inventory_payload)

    print(
        f"Wrote import-10k with {positive_count(import_items)} positive media items and {len(import_items)} total manifest rows."
    )
    for source_id, minimum in SOURCE_MINIMUMS.items():
        print(f"- {source_id}: {source_counts[source_id]} / {minimum}")


if __name__ == "__main__":
    try:
        build()
    except LargeCorpusBuildError as exc:
        print(f"Large corpus manifest build failed: {exc}", file=sys.stderr)
        raise SystemExit(1)
