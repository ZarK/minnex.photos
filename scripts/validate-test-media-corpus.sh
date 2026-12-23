#!/usr/bin/env bash
set -euo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$ROOT"

if ! command -v node >/dev/null; then
  echo "Node.js 22 or newer is required for E2E harness validation." >&2
  exit 1
fi

node_major=$(node -p 'process.versions.node.split(".")[0]')
if [ "$node_major" -lt 22 ]; then
  echo "Node.js 22 or newer is required for E2E harness validation; found $(node --version)." >&2
  exit 1
fi

if ! command -v dotnet >/dev/null; then
  echo ".NET SDK 10.0.101 or newer within the 10.0 feature band is required for desktop and sidecar validation." >&2
  exit 1
fi

if ! dotnet_version=$(dotnet --version 2>/dev/null); then
  echo ".NET SDK 10.0.101 or newer within the 10.0 feature band is required for desktop and sidecar validation." >&2
  exit 1
fi

IFS=. read -r dotnet_major dotnet_minor dotnet_patch_rest <<<"$dotnet_version"
dotnet_patch=${dotnet_patch_rest%%[-+]*}
if [ "$dotnet_major" -ne 10 ] || [ "$dotnet_minor" -ne 0 ] || [ "$dotnet_patch" -lt 101 ]; then
  echo ".NET SDK 10.0.101 or newer within the 10.0 feature band is required for desktop and sidecar validation; found $dotnet_version." >&2
  exit 1
fi

python_shim_dir=""
cleanup_python_shim() {
  if [ -n "$python_shim_dir" ]; then
    rm -rf "$python_shim_dir"
  fi
}
trap cleanup_python_shim EXIT

select_python() {
  local candidates=()
  if [ -n "${PYTHON:-}" ]; then
    candidates+=("$PYTHON")
  fi
  candidates+=("python" "python3" "py -3")

  local candidate
  for candidate in "${candidates[@]}"; do
    [ -z "$candidate" ] && continue
    read -r -a python_parts <<<"$candidate"
    if "${python_parts[@]}" - <<'PY' >/dev/null 2>&1; then
import sys
raise SystemExit(0 if sys.version_info >= (3, 11) else 1)
PY
      printf '%s\n' "$candidate"
      return 0
    fi
  done

  return 1
}

python_command=$(select_python || true)
if [ -z "$python_command" ]; then
  echo "Python 3.11 or newer is required for test media corpus validation; no suitable python, python3, or py -3 command was found." >&2
  exit 1
fi

read -r -a selected_python_parts <<<"$python_command"
python_shim_dir=$(mktemp -d -t minnex-python-shim.XXXXXX)
quoted_python_command=$(printf '%q ' "${selected_python_parts[@]}")
cat >"$python_shim_dir/python3" <<EOF
#!/usr/bin/env bash
exec $quoted_python_command "\$@"
EOF
chmod +x "$python_shim_dir/python3"
export PATH="$python_shim_dir:$PATH"
python_executable=$(
  "${selected_python_parts[@]}" - <<'PY'
import sys
print(sys.executable)
PY
)
export PYTHON="$python_executable"

python3 scripts/testdata/validate-sources.py
python3 scripts/testdata/validate-derived-recipes.py
python3 scripts/testdata/doctor-media-tools.py >/dev/null
python3 scripts/testdata/select-wikimedia.py >/dev/null
python3 scripts/testdata/select-wikimedia.py --selection testdata/selections/wikimedia_commons_extended_formats.json >/dev/null
python3 scripts/testdata/validate-corpus-manifest-schema.py
python3 scripts/testdata/validate-group-manifest-schema.py
python3 scripts/testdata/validate-expected-output-manifests.py
python3 scripts/testdata/test-resolution-expectations.py
python3 scripts/testdata/test-thumbnail-expectations.py
python3 scripts/testdata/validate-format-coverage-completeness.py
python3 scripts/testdata/validate-format-coverage-completeness.py --check-existing-materialized
python3 scripts/testdata/setup-testdata.py --profile standard --dry-run >/dev/null
# The desktop and harness tests start the engine's test host without building it.
npm run --silent sidecar:restore
npm run --silent sidecar:build
npm run --silent desktop:test
node_test_output=$(mktemp -t minnex-node-test-output.XXXXXX)
if ! (
  trap 'rm -f "$node_test_output"' EXIT
  if ! node scripts/test/run-harness-e2e.mjs >"$node_test_output" 2>&1; then
    cat "$node_test_output"
    exit 1
  fi
); then
  exit 1
fi
python3 - <<'PY'
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
from collections import Counter
from copy import deepcopy
from pathlib import Path

sys.path.insert(0, str(Path("scripts/testdata").resolve()))
import media_tools
import schema_validation


def run_standard_setup(manifest_root: Path) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [
            sys.executable,
            "scripts/testdata/setup-testdata.py",
            "--profile",
            "standard",
            "--dry-run",
            "--manifest-root",
            str(manifest_root),
        ],
        check=False,
        stderr=subprocess.PIPE,
        stdout=subprocess.PIPE,
        text=True,
    )


def run_corpus_manifest_validation(manifest_path: Path) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [
            sys.executable,
            "scripts/testdata/validate-corpus-manifest-schema.py",
            "--manifest",
            str(manifest_path),
        ],
        check=False,
        stderr=subprocess.PIPE,
        stdout=subprocess.PIPE,
        text=True,
    )


def run_format_coverage(contract_path: Path) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [
            sys.executable,
            "scripts/testdata/validate-format-coverage.py",
            "--contract",
            str(contract_path),
            "--no-report",
        ],
        check=False,
        stderr=subprocess.PIPE,
        stdout=subprocess.PIPE,
        text=True,
    )


def run_completeness_validation(contract_path: Path, corpus_root: Path, *extra_args: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [
            sys.executable,
            "scripts/testdata/validate-format-coverage-completeness.py",
            "--contract",
            str(contract_path),
            "--corpus-root",
            str(corpus_root),
            "--no-report",
            *extra_args,
        ],
        check=False,
        stderr=subprocess.PIPE,
        stdout=subprocess.PIPE,
        text=True,
    )


def run_wikimedia_selection(selection_path: Path) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [
            sys.executable,
            "scripts/testdata/select-wikimedia.py",
            "--selection",
            str(selection_path),
        ],
        check=False,
        stderr=subprocess.PIPE,
        stdout=subprocess.PIPE,
        text=True,
    )


if media_tools.parse_executable_version("ffprobe", "ffprobe version 8.1.1 Copyright") != "8.1.1":
    raise SystemExit("Expected media_tools.py to parse ffprobe version output")

if media_tools.parse_executable_version("magick", "Version: ImageMagick 7.1.2-25 Q16-HDRI") != "7.1.2-25":
    raise SystemExit("Expected media_tools.py to parse ImageMagick version output")

if media_tools.parse_executable_version("identify", "Version: ImageMagick 6.9.12-98 Q16 x86_64") != "6.9.12-98":
    raise SystemExit("Expected media_tools.py to parse legacy ImageMagick identify version output")

if media_tools.parse_executable_version("gif2webp", "WebP Encoder version: 1.6.0") != "1.6.0":
    raise SystemExit("Expected media_tools.py to parse gif2webp version output")

with tempfile.TemporaryDirectory() as tmpdir:
    tmp = Path(tmpdir)
    fake_identify = tmp / ("identify.cmd" if os.name == "nt" else "identify")
    fake_identify.write_text("@echo off\n" if os.name == "nt" else "#!/usr/bin/env sh\n", encoding="utf-8")
    fake_identify.chmod(0o755)
    old_path = os.environ.get("PATH", "")
    os.environ["PATH"] = str(tmp)
    try:
        resolved = media_tools.resolved_command(["magick", "identify", "-verbose", "source.gif"])
    finally:
        os.environ["PATH"] = old_path
    if Path(resolved[0]).name.lower() not in {"identify", "identify.cmd"} or resolved[1:] != ["-verbose", "source.gif"]:
        raise SystemExit(f"Expected media_tools.py to resolve ImageMagick 6 identify fallback, got {resolved!r}")

extended_tools = set(media_tools.required_tool_names_for_profile("extended-formats"))
for expected_tool in {"exiftool", "ffmpeg", "ffprobe", "magick", "vips", "cwebp", "gif2webp", "avifenc", "python3"}:
    if expected_tool not in extended_tools:
        raise SystemExit(f"Expected extended-formats media tool requirements to include {expected_tool}")

with tempfile.TemporaryDirectory() as tmpdir:
    tmp = Path(tmpdir)
    env = dict(os.environ)
    env["PATH"] = ""
    result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/setup-testdata.py",
            "--profile",
            "standard",
            "--corpus-root",
            str(tmp / "corpora"),
            "--cache-root",
            str(tmp / "cache"),
        ],
        check=False,
        stderr=subprocess.PIPE,
        stdout=subprocess.PIPE,
        text=True,
        env=env,
    )
    state_path = tmp / "corpora" / "standard" / ".setup-state.json"
    if result.returncode == 0 or "Media tool setup is incomplete for standard corpus setup" not in result.stderr:
        raise SystemExit(
            "Expected setup-testdata.py to fail early when required media tools are missing from PATH; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )
    if state_path.exists():
        raise SystemExit(f"Expected missing-tool setup failure to avoid writing setup state, but found {state_path}")

failing_tool_name = "failing-version-probe"
media_tools.TOOL_SPECS[failing_tool_name] = media_tools.ToolSpec(
    name=failing_tool_name,
    executable=sys.executable,
    version_command=(sys.executable, "-c", "import sys; sys.stderr.write('fake version probe failed\\n'); sys.exit(7)"),
    capability="negative media tool validation",
    install={"linux": "install fake", "macos": "install fake", "windows": "install fake"},
)
try:
    status = media_tools.tool_status(failing_tool_name)
finally:
    media_tools.TOOL_SPECS.pop(failing_tool_name, None)
if status.ok or "fake version probe failed" not in status.detail:
    raise SystemExit(f"Expected nonzero media tool version command to be reported as unavailable, got {status!r}")

try:
    schema_validation.validate_instance({"type": "object", "futureKeyword": True}, {})
except schema_validation.SchemaValidationError as exc:
    if "unsupported keyword 'futureKeyword'" not in str(exc):
        raise
else:
    raise SystemExit("Expected schema_validation.py to reject unsupported schema keywords")

try:
    schema_validation.validate_instance({"$ref": 1}, {})
except schema_validation.SchemaValidationError as exc:
    if "schema $ref must be a string" not in str(exc):
        raise
else:
    raise SystemExit("Expected schema_validation.py to reject non-string $ref values")

try:
    schema_validation.validate_instance({"type": "number", "minimum": True}, 1)
except schema_validation.SchemaValidationError as exc:
    if "schema minimum must be numeric" not in str(exc):
        raise
else:
    raise SystemExit("Expected schema_validation.py to reject boolean minimum values")

if not schema_validation.validate_instance({"type": "string", "format": "date-time"}, "2024-01-01T00:00:00"):
    raise SystemExit("Expected schema_validation.py to reject date-time values without timezone offsets")

if schema_validation.validate_instance({"type": "string", "format": "date-time"}, "2024-01-01T00:00:00Z"):
    raise SystemExit("Expected schema_validation.py to accept RFC 3339 UTC date-time values")

if schema_validation.validate_instance({"type": "string", "format": "date-time"}, "2024-01-01t00:00:00z"):
    raise SystemExit("Expected schema_validation.py to accept lowercase RFC 3339 date-time separators")

with tempfile.TemporaryDirectory() as tmpdir:
    selection_path = Path(tmpdir) / "wikimedia_commons_extended_formats_bad.json"
    selection = json.loads(Path("testdata/selections/wikimedia_commons_extended_formats.json").read_text(encoding="utf-8"))
    selection["selection_id"] = "wikimedia_commons_standard_v1"
    selection_path.write_text(json.dumps(selection, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_wikimedia_selection(selection_path)
    if result.returncode == 0 or "profile must be standard" not in result.stderr:
        raise SystemExit(
            "Expected select-wikimedia.py to reject extended-format selections with standard selection config; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    selection_path = Path(tmpdir) / "wikimedia_commons_extended_formats_bad_size.json"
    selection = json.loads(Path("testdata/selections/wikimedia_commons_extended_formats.json").read_text(encoding="utf-8"))
    selection["items"][0]["download"]["byte_size"] += 1
    selection["selection_stats"]["total_byte_size"] += 1
    selection_path.write_text(json.dumps(selection, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_wikimedia_selection(selection_path)
    if result.returncode == 0 or "download.byte_size must match" not in result.stderr:
        raise SystemExit(
            "Expected select-wikimedia.py to reject drifted extended-format byte-size pins; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

min_property_errors = schema_validation.validate_instance({"type": "object", "minProperties": 1}, {})
if not min_property_errors or "must contain at least 1 property/properties" not in min_property_errors[0]:
    raise SystemExit("Expected schema_validation.py to enforce minProperties")

unique_errors = schema_validation.validate_instance({"type": "array", "uniqueItems": True}, [1, 1.0])
if not unique_errors or "[1] must be unique" not in unique_errors[0]:
    raise SystemExit("Expected schema_validation.py to treat 1 and 1.0 as duplicate uniqueItems values")

coverage_contract_path = Path("testdata/manifests/format-coverage.json")
coverage_contract = json.loads(coverage_contract_path.read_text(encoding="utf-8"))

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".jpg"]["state"] = "missing"
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "coverage[.jpg].state is missing" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject missing required format coverage; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    del bad_contract["coverage"][".jpg"]
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "coverage omits required target extensions" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject omitted target extensions; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    tmp_contract_path.write_text(json.dumps(coverage_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    corpus_root = Path(tmpdir) / "corpora"
    state_dir = corpus_root / "extended-formats"
    state_dir.mkdir(parents=True)
    (state_dir / ".setup-state.json").write_text(
        json.dumps(
            {
                "schema_version": 1,
                "profile": "extended-formats",
                "status": "materialized",
                "pending_steps": [],
            },
            indent=2,
            sort_keys=True,
        )
        + "\n",
        encoding="utf-8",
    )

    result = run_completeness_validation(tmp_contract_path, corpus_root, "--require-materialized-profile", "extended-formats")
    if result.returncode == 0 or "missing materialized file" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage-completeness.py to reject missing files for required materialized profiles; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    del bad_contract["coverage"][".jpg"]["capabilities"]
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "coverage[.jpg].capabilities must be an object" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject coverage entries without capability summaries; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".jpg"]["capabilities"]["file_discovery"] = {
        "state": "allowed",
        "reason": "negative test: contradicts manifest item required capability",
    }
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "must summarize manifest item capabilities" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject stale format-level capability summaries; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp = Path(tmpdir)
    tmp_contract_path = tmp / "format-coverage.json"
    tmp_manifest_path = tmp / "extended-formats.manifest.json"
    bad_contract = deepcopy(coverage_contract)
    extended_manifest_path = Path(bad_contract["coverage"][".jxl"]["evidence"]["manifest"])
    bad_manifest = json.loads(extended_manifest_path.read_text(encoding="utf-8"))
    for item in bad_manifest["items"]:
        if item.get("id") == "jpegxl_alpha_nonpremultiplied_jxl":
            item["expected"]["coverage_tags"] = [tag for tag in item["expected"].get("coverage_tags", []) if tag != "jxl_alpha"]
            break
    else:
        raise SystemExit("Expected #138 JPEG XL alpha fixture in extended-formats manifest")
    bad_contract["coverage"][".jxl"]["evidence"]["manifest"] = str(tmp_manifest_path)
    tmp_manifest_path.write_text(json.dumps(bad_manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "deep codec/raster profile must include coverage tag 'jxl_alpha'" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject missing deep codec/raster profile tags; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp = Path(tmpdir)
    tmp_contract_path = tmp / "format-coverage.json"
    tmp_manifest_path = tmp / "extended-formats.manifest.json"
    bad_contract = deepcopy(coverage_contract)
    extended_manifest_path = Path(bad_contract["coverage"][".avif"]["evidence"]["manifest"])
    bad_manifest = json.loads(extended_manifest_path.read_text(encoding="utf-8"))
    for item in bad_manifest["items"]:
        if item.get("id") == "libheif_simple_osm_tile_alpha_avif":
            item["source"]["license"] = "https://opensource.org/license/mit"
            item["source"]["license_name"] = "MIT License"
            break
    else:
        raise SystemExit("Expected #138 libheif AVIF alpha fixture in extended-formats manifest")
    bad_contract["coverage"][".avif"]["evidence"]["manifest"] = str(tmp_manifest_path)
    tmp_manifest_path.write_text(json.dumps(bad_manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "libheif tests/data fixtures must use LGPL-3.0 license metadata" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject libheif tests/data MIT license drift; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp = Path(tmpdir)
    tmp_contract_path = tmp / "format-coverage.json"
    tmp_manifest_path = tmp / "extended-formats.manifest.json"
    bad_contract = deepcopy(coverage_contract)
    extended_manifest_path = Path(bad_contract["coverage"][".avif"]["evidence"]["manifest"])
    bad_manifest = json.loads(extended_manifest_path.read_text(encoding="utf-8"))
    for item in bad_manifest["items"]:
        if item.get("id") == "libheif_simple_osm_tile_alpha_avif":
            item["source"]["dataset"] = "twelvemonkeys"
            break
    else:
        raise SystemExit("Expected #138 libheif AVIF alpha fixture in extended-formats manifest")
    bad_contract["coverage"][".avif"]["evidence"]["manifest"] = str(tmp_manifest_path)
    tmp_manifest_path.write_text(json.dumps(bad_manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "libheif tests/data fixtures must declare dataset 'libheif'" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject libheif tests/data dataset drift; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".jpg"]["capabilities"]["file_discovery"]["strategy"] = " "
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "strategy must be a non-empty string when present" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject blank capability strategies; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp = Path(tmpdir)
    tmp_contract_path = tmp / "format-coverage.json"
    tmp_manifest_path = tmp / "standard.manifest.json"
    bad_contract = deepcopy(coverage_contract)
    standard_manifest_path = Path(bad_contract["coverage"][".jpg"]["evidence"]["manifest"])
    bad_manifest = json.loads(standard_manifest_path.read_text(encoding="utf-8"))
    jpg_ids = set(bad_contract["coverage"][".jpg"]["evidence"]["item_ids"])
    representative_item = None
    for item in bad_manifest["items"]:
        if item.get("id") not in jpg_ids or item.get("format") != "jpg":
            continue
        representative_item = deepcopy(item)
        capability = item["expected"]["capabilities"]["face_detection_recognition"]
        capability.clear()
        capability.update({"state": "allowed", "reason": "negative test: optional representative JPEG face scan"})
        break
    if representative_item is None:
        raise SystemExit("Expected .jpg coverage to reference a manifest item")
    representative_item["id"] = "negative_jpg_blocked_face_detection_recognition"
    representative_item["expected"]["capabilities"]["face_detection_recognition"] = {
        "state": "blocked",
        "reason": "negative test: biometric corpus consent unavailable",
    }
    bad_manifest["items"].append(representative_item)
    bad_contract["coverage"][".jpg"]["evidence"]["item_ids"].append(representative_item["id"])
    bad_contract["coverage"][".jpg"]["evidence"]["manifest"] = str(tmp_manifest_path)
    bad_contract["coverage"][".jpg"]["capabilities"]["face_detection_recognition"] = {
        "state": "allowed",
        "reason": "negative test: should not hide a blocked manifest item",
    }
    tmp_manifest_path.write_text(json.dumps(bad_manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "must summarize manifest item capabilities" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject capability summaries that hide blocked manifest items; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".craw"]["evidence"] = {
        "item_ids": ["raw_pixls_cr3_eos_r6_craw"],
        "profile": "extended-formats",
        "source_selection": "testdata/selections/raw_pixls_us_extended_formats.json",
    }
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "must include manifest evidence for positive native-real capability summaries" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject source-selection-only positive capability summaries; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".jpg"]["state"] = "blocked_external_source"
    bad_contract["coverage"][".jpg"]["evidence"] = {
        "status_note": "No checked-in positive corpus manifest item or pinned source-selection entry is available yet.",
    }
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "must identify the blocked/gated source" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject weak blocked-source evidence; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".jpg"]["state"] = "blocked_external_source"
    bad_contract["coverage"][".jpg"]["evidence"] = {
        "status_note": "Coverage is gated on a future source-selection artifact.",
        "gated_source": "Negative test source",
        "manifest": "testdata/manifests/standard.manifest.json",
        "item_ids": ["commons_loading_16px_gif"],
    }
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "must not include positive coverage keys" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject positive evidence on blocked coverage entries; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

verify_spec = importlib.util.spec_from_file_location(
    "verify_testdata_optional_media",
    Path("scripts/testdata/verify-testdata.py"),
)
if verify_spec is None or verify_spec.loader is None:
    raise SystemExit("Unable to load test-data verifier for optional-media test")
verify_module = importlib.util.module_from_spec(verify_spec)
verify_spec.loader.exec_module(verify_module)
with tempfile.TemporaryDirectory() as tmpdir:
    tmp = Path(tmpdir)
    optional_manifest = tmp / "realworld.manifest.json"
    optional_manifest.write_text(
        json.dumps(
            {
                "items": [
                    {
                        "id": "optional_media",
                        "relative_path": "photos/optional/optional.heic",
                        "byte_size": 1,
                        "sha256": "1" * 64,
                        "required": False,
                    }
                ]
            }
        ),
        encoding="utf-8",
    )
    item_count, optional_errors = verify_module.verify_manifest_files(
        tmp / "corpus", optional_manifest, fast=False
    )
    if item_count != 1 or optional_errors:
        raise SystemExit(
            f"Optional absent media should verify cleanly, got {optional_errors!r}"
        )

materializer_spec = importlib.util.spec_from_file_location(
    "materialize_optional_source",
    Path("scripts/testdata/materialize-derived-media.py"),
)
if materializer_spec is None or materializer_spec.loader is None:
    raise SystemExit("Unable to load derived-media materializer for optional source test")
materializer = importlib.util.module_from_spec(materializer_spec)
sys.modules[materializer_spec.name] = materializer
materializer_spec.loader.exec_module(materializer)
with tempfile.TemporaryDirectory() as tmpdir:
    optional_derived = materializer.DerivedItem(
        index=0,
        item_id="optional_derived_jpeg",
        relative_path="photos/optional/optional.jpg",
        output_sha256="2" * 64,
        output_byte_size=1,
        source_item_id="optional_source_dng",
        source_relative_path="photos/optional/optional.dng",
        source_sha256="1" * 64,
        source_byte_size=1,
        required=False,
        available=True,
        unavailable_reason="",
        reason="optional source regression",
        tool="magick",
        tool_version="test",
        command=("magick", "{source}[0]", "{output}"),
        requires_network=False,
    )
    optional_action = materializer.process_item(
        optional_derived,
        Path(tmpdir),
        False,
        1,
        update_manifest=False,
    )
    if optional_action.action != "unavailable":
        raise SystemExit(
            f"Missing optional derived source should be unavailable, got {optional_action!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    tmp_manifest_path = Path(tmpdir) / "empty-standard.manifest.json"
    tmp_manifest_path.write_text(
        json.dumps(
            {
                "$schema": "corpus-manifest.schema.json",
                "schema_version": 1,
                "corpus_id": "standard",
                "description": "Temporary manifest used to prove format coverage evidence is manifest-bound.",
                "items": [],
            },
            indent=2,
            sort_keys=True,
        )
        + "\n",
        encoding="utf-8",
    )
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".gif"]["evidence"]["manifest"] = str(tmp_manifest_path)
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "which is not in manifest" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject item_ids absent from the declared manifest; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".jpg"] = {
        "family": "images_raster",
        "kind": "image",
        "state": "covered_derived_real",
        "evidence": {"status_note": "deliberately invalid derived-real entry"},
        "assertion_limits": ["negative test fixture"],
    }
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "derived_real is required" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to require derived-real provenance; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".webp"]["evidence"]["source_selection"] = "testdata/selections/does-not-exist.json"
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "evidence.source_selection" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject missing native-real source-selection evidence; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".apng"]["evidence"]["source_selection_item_ids"] = ["missing-selection-item"]
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "source_selection_item_ids includes" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject dangling derived-real source-selection item references; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".apng"]["evidence"]["item_ids"] = ["missing-derived-item"]
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "evidence.item_ids includes" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject derived-real item IDs absent from the declared manifest; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".apng"]["derived_real"]["source_sha256"] = "0" * 64
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "sha256 must match derived_real.source_sha256" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject source-selection SHA drift for derived-real coverage; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract["coverage"][".jpg"] = {
        "family": "images_raster",
        "kind": "image",
        "state": "covered_derived_real",
        "evidence": {"status_note": "deliberately invalid derived-real command"},
        "derived_real": {
            "source_item_id": "negative-test-source",
            "source_sha256": "0" * 64,
            "output_sha256": "1" * 64,
            "tool": "negative-test-tool",
            "tool_version": "0.0.0",
            "command": 42,
        },
        "assertion_limits": ["negative test fixture"],
    }
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "derived_real.command" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject non-list derived-real commands without crashing; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_root = Path(tmpdir) / "manifests"
    shutil.copytree(Path("testdata/manifests"), tmp_root)
    manifest_path = tmp_root / "standard.manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    items = manifest.get("items")
    if not isinstance(items, list) or not items:
        raise SystemExit("Expected standard.manifest.json to contain at least one item for negative schema test")
    target_index = next((index for index, item in enumerate(items) if isinstance(item, dict) and "id" in item), None)
    if target_index is None:
        raise SystemExit("Expected standard.manifest.json to contain an item with an id for negative schema test")
    del items[target_index]["id"]
    manifest_path.write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_standard_setup(tmp_root)
    expected_error = f"items[{target_index}].id is required"
    if result.returncode == 0 or expected_error not in result.stderr:
        raise SystemExit(
            "Expected setup-testdata.py to reject an invalid profile manifest; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_root = Path(tmpdir) / "manifests"
    shutil.copytree(Path("testdata/manifests"), tmp_root)
    manifest_path = tmp_root / "standard.manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    expected = manifest["items"][0]["expected"]
    del expected["capabilities"]
    expected["scale_template_item_id"] = "negative_test_template"
    manifest_path.write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_corpus_manifest_validation(manifest_path)
    if result.returncode == 0 or "expected must match at least one allowed schema" not in result.stderr:
        raise SystemExit(
            "Expected validate-corpus-manifest-schema.py to reject scale-template traceability without capabilities; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_schema_path = Path(tmpdir) / "corpus-manifest.schema.json"
    schema = json.loads(Path("testdata/manifests/corpus-manifest.schema.json").read_text(encoding="utf-8"))
    schema["$defs"]["expected"]["anyOf"][0]["required"] = ["capabilities", 42]
    tmp_schema_path.write_text(json.dumps(schema, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/validate-corpus-manifest-schema.py",
            "--schema",
            str(tmp_schema_path),
            "--manifest",
            "testdata/manifests/standard.manifest.json",
        ],
        check=False,
        stderr=subprocess.PIPE,
        stdout=subprocess.PIPE,
        text=True,
    )
    if result.returncode == 0 or "$defs.expected.anyOf[0].required[1] must be a string" not in result.stderr:
        raise SystemExit(
            "Expected validate-corpus-manifest-schema.py to reject malformed schema required entries without crashing; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_root = Path(tmpdir) / "manifests"
    shutil.copytree(Path("testdata/manifests"), tmp_root)
    manifest_path = tmp_root / "standard.manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    del manifest["items"][0]["expected"]["capabilities"]
    manifest_path.write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_corpus_manifest_validation(manifest_path)
    if result.returncode == 0 or "expected must match at least one allowed schema" not in result.stderr:
        raise SystemExit(
            "Expected validate-corpus-manifest-schema.py to reject positive items without capabilities; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_root = Path(tmpdir) / "manifests"
    shutil.copytree(Path("testdata/manifests"), tmp_root)
    manifest_path = tmp_root / "standard.manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["items"][0]["expected"]["assertion_scopes"] = ["extension_discovery"]
    manifest_path.write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_corpus_manifest_validation(manifest_path)
    if result.returncode == 0 or "must not match forbidden schema" not in result.stderr:
        raise SystemExit(
            "Expected validate-corpus-manifest-schema.py to reject legacy assertion scopes; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_root = Path(tmpdir) / "manifests"
    shutil.copytree(Path("testdata/manifests"), tmp_root)
    manifest_path = tmp_root / "standard.manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["items"][0]["expected"]["capabilities"]["file_discovery"] = {"state": "required"}
    manifest_path.write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_corpus_manifest_validation(manifest_path)
    if result.returncode == 0 or "file_discovery.source is required" not in result.stderr:
        raise SystemExit(
            "Expected validate-corpus-manifest-schema.py to reject required capabilities without concrete assertion source; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_root = Path(tmpdir) / "manifests"
    shutil.copytree(Path("testdata/manifests"), tmp_root)
    manifest_path = tmp_root / "standard.manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["corpus_id"] = "smoke"
    manifest_path.write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_standard_setup(tmp_root)
    if result.returncode == 0 or "corpus_id 'smoke' must match manifest filename profile 'standard'" not in result.stderr:
        raise SystemExit(
            "Expected setup-testdata.py to reject mismatched corpus manifest identity; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_root = Path(tmpdir) / "manifests"
    shutil.copytree(Path("testdata/manifests"), tmp_root)
    group_path = tmp_root / "standard.groups.json"
    group_manifest = json.loads(group_path.read_text(encoding="utf-8"))
    group_manifest["corpus_id"] = "smoke"
    group_path.write_text(json.dumps(group_manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_standard_setup(tmp_root)
    if result.returncode == 0 or "corpus_id 'smoke' must match group filename profile 'standard'" not in result.stderr:
        raise SystemExit(
            "Expected setup-testdata.py to reject mismatched group manifest identity; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_root = Path(tmpdir) / "manifests"
    shutil.copytree(Path("testdata/manifests"), tmp_root)
    (tmp_root / "standard.groups.json").unlink()

    result = run_standard_setup(tmp_root)
    if result.returncode == 0 or "Missing required 'standard' group manifest" not in result.stderr:
        raise SystemExit(
            "Expected setup-testdata.py to reject a missing required group manifest; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract.setdefault("difficult_formats", {})[".gif"] = {
        "reason": "negative test: covered formats must not be difficult-format gaps",
        "sources_checked": ["negative test"],
        "research_trail": ["negative test"],
        "expected_intake_path": "negative test",
    }
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "must only describe blocked_external_source" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to reject difficult_formats entries for positive coverage; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )

with tempfile.TemporaryDirectory() as tmpdir:
    tmp_contract_path = Path(tmpdir) / "format-coverage.json"
    bad_contract = deepcopy(coverage_contract)
    bad_contract.setdefault("difficult_formats", {})[".f4p"] = {
        "reason": "negative test: research trail is required",
        "sources_checked": ["negative test"],
        "research_trail": [],
        "expected_intake_path": "negative test",
    }
    tmp_contract_path.write_text(json.dumps(bad_contract, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    result = run_format_coverage(tmp_contract_path)
    if result.returncode == 0 or "research_trail" not in result.stderr:
        raise SystemExit(
            "Expected validate-format-coverage.py to require difficult-format research trails; "
            f"returncode={result.returncode}, stderr={result.stderr!r}"
        )
PY
python3 - <<'PY'
import importlib.util
import json
import tempfile
from copy import deepcopy
from pathlib import Path

validator_path = Path("scripts/testdata/validate-expected-output-manifests.py")
spec = importlib.util.spec_from_file_location("validate_expected_output_manifests", validator_path)
if spec is None or spec.loader is None:
    raise SystemExit(f"Unable to import {validator_path}")
validator = importlib.util.module_from_spec(spec)
spec.loader.exec_module(validator)

schema = validator.load_json_object(Path("testdata/manifests/expected-output-manifest.schema.json"))

bool_schema_version = deepcopy(schema)
bool_schema_version["properties"]["schema_version"]["const"] = True
errors = validator.validate_schema(bool_schema_version)
if not any("schema_version" in error for error in errors):
    raise SystemExit(f"Expected boolean schema_version rejection, got {errors!r}")

missing_family = deepcopy(schema)
missing_family["$defs"]["expectedFamily"]["enum"].remove("browsing")
errors = validator.validate_schema(missing_family)
if not any("expectedFamily.enum" in error for error in errors):
    raise SystemExit(f"Expected expectedFamily enum validation, got {errors!r}")

loose_source_ref = deepcopy(schema)
loose_source_ref["$defs"]["sourceRef"]["unevaluatedProperties"] = True
errors = validator.validate_schema(loose_source_ref)
if not any("sourceRef.unevaluatedProperties" in error for error in errors):
    raise SystemExit(f"Expected sourceRef unevaluatedProperties validation, got {errors!r}")

loose_safe_path = deepcopy(schema)
loose_safe_path["$defs"]["safeRelativePath"]["pattern"] = "^(?!/)[^\\u0000]+$"
errors = validator.validate_schema(loose_safe_path)
if not any("safeRelativePath.pattern" in error for error in errors):
    raise SystemExit(f"Expected safe relative path pattern validation, got {errors!r}")

corpus = validator.load_corpus_manifests(Path("testdata/manifests"))
groups = validator.load_group_manifests(Path("testdata/manifests"))
valid_discovery = validator.load_json_object(Path("testdata/expected/discovery/standard.expected.json"))
bad_discovery = deepcopy(valid_discovery)
bad_discovery["summary"]["discovered_count"] = 999
errors = validator.validate_expected_payload(Path("testdata/expected/discovery/standard.expected.json"), bad_discovery, corpus, groups, Path("testdata/fixtures"))
if not any("discovered_count" in error for error in errors):
    raise SystemExit(f"Expected discovered_count validation, got {errors!r}")

bad_source = deepcopy(valid_discovery)
bad_source["items"][0]["source"]["sha256"] = "0" * 64
errors = validator.validate_expected_payload(Path("testdata/expected/discovery/standard.expected.json"), bad_source, corpus, groups, Path("testdata/fixtures"))
if not any("source must match corpus manifest" in error for error in errors):
    raise SystemExit(f"Expected source cross-reference validation, got {errors!r}")

bad_corpus_id = deepcopy(valid_discovery)
bad_corpus_id["corpus_id"] = "custom"
errors = validator.validate_expected_payload(Path("testdata/expected/discovery/custom.expected.json"), bad_corpus_id, {"custom": deepcopy(corpus["standard"])}, groups, Path("testdata/fixtures"))
if not any("corpus_id must be one of" in error for error in errors):
    raise SystemExit(f"Expected corpus profile enum validation, got {errors!r}")

skipped_corpus = deepcopy(corpus["standard"])
skipped_corpus["items"][0]["expected"]["capabilities"]["file_discovery"] = {
    "state": "blocked",
    "reason": "negative test: discovery intentionally skipped",
}
skipped_discovery = deepcopy(valid_discovery)
skipped_discovery["items"][0]["expected_discovered"] = False
skipped_discovery["summary"]["discovered_count"] = (
    valid_discovery["summary"]["discovered_count"] - 1
)
skipped_discovery["summary"]["skipped_count"] = (
    valid_discovery["summary"]["skipped_count"] + 1
)
errors = validator.validate_expected_payload(
    Path("testdata/expected/discovery/standard.expected.json"),
    skipped_discovery,
    {"standard": skipped_corpus},
    groups,
    Path("testdata/fixtures"),
)
if errors:
    raise SystemExit(f"Expected skipped discovery item support, got {errors!r}")

valid_metadata = validator.load_json_object(Path("testdata/expected/metadata/standard.expected.json"))
missing_metadata_item = deepcopy(valid_metadata)
missing_metadata_item["items"].pop()
errors = validator.validate_expected_payload(Path("testdata/expected/metadata/standard.expected.json"), missing_metadata_item, corpus, groups, Path("testdata/fixtures"))
if not any("metadata items must cover every manifest item exactly once" in error for error in errors):
    raise SystemExit(f"Expected metadata item coverage validation, got {errors!r}")

escaped_fixture = deepcopy(valid_metadata)
first_tool = escaped_fixture["items"][0]["expected_tools"][0]
escaped_fixture["items"][0]["raw_tool_fixture_refs"][first_tool]["path"] = "testdata/fixtures/../manifests/standard.manifest.json"
errors = validator.validate_expected_payload(Path("testdata/expected/metadata/standard.expected.json"), escaped_fixture, corpus, groups, Path("testdata/fixtures"))
if not any("safe relative path" in error for error in errors):
    raise SystemExit(f"Expected escaped fixture path rejection, got {errors!r}")

absolute_fixture = deepcopy(valid_metadata)
absolute_fixture["items"][0]["raw_tool_fixture_refs"][first_tool]["path"] = "/tmp/absolute-fixture.json"
errors = validator.validate_expected_payload(Path("testdata/expected/metadata/standard.expected.json"), absolute_fixture, corpus, groups, Path("testdata/fixtures"))
if not any("safe relative path" in error for error in errors):
    raise SystemExit(f"Expected absolute fixture path rejection, got {errors!r}")

double_slash_fixture = deepcopy(valid_metadata)
double_slash_fixture["items"][0]["raw_tool_fixture_refs"][first_tool]["path"] = "testdata/fixtures//bad.json"
errors = validator.validate_expected_payload(Path("testdata/expected/metadata/standard.expected.json"), double_slash_fixture, corpus, groups, Path("testdata/fixtures"))
if not any("safe relative path" in error for error in errors):
    raise SystemExit(f"Expected double-slash fixture path rejection, got {errors!r}")

control_char_fixture = deepcopy(valid_metadata)
control_char_fixture["items"][0]["raw_tool_fixture_refs"][first_tool]["path"] = "testdata/fixtures/bad\u0000path.json"
errors = validator.validate_expected_payload(Path("testdata/expected/metadata/standard.expected.json"), control_char_fixture, corpus, groups, Path("testdata/fixtures"))
if not any("safe relative path" in error for error in errors):
    raise SystemExit(f"Expected control-character fixture path rejection, got {errors!r}")

obsolete_fixture_refs = deepcopy(valid_metadata)
obsolete_fixture_refs["items"][0]["fixture_refs"] = {first_tool: "testdata/fixtures/exiftool/obsolete.json"}
errors = validator.validate_expected_payload(Path("testdata/expected/metadata/standard.expected.json"), obsolete_fixture_refs, corpus, groups, Path("testdata/fixtures"))
if not any("fixture_refs is obsolete" in error for error in errors):
    raise SystemExit(f"Expected obsolete fixture_refs rejection, got {errors!r}")

obsolete_raw_fields = deepcopy(valid_metadata)
obsolete_raw_fields["items"][0]["raw_field_expectations"] = {"mime_type": "image/gif"}
errors = validator.validate_expected_payload(Path("testdata/expected/metadata/standard.expected.json"), obsolete_raw_fields, corpus, groups, Path("testdata/fixtures"))
if not any("raw_field_expectations is obsolete" in error for error in errors):
    raise SystemExit(f"Expected obsolete raw_field_expectations rejection, got {errors!r}")

bad_lookup_order = deepcopy(valid_metadata)
bad_lookup_order["items"][0]["raw_tool_fixture_refs"][first_tool]["lookup_order"] = ["relative_path", "sha256"]
errors = validator.validate_expected_payload(Path("testdata/expected/metadata/standard.expected.json"), bad_lookup_order, corpus, groups, Path("testdata/fixtures"))
if not any("lookup_order" in error for error in errors):
    raise SystemExit(f"Expected lookup_order validation, got {errors!r}")

bad_lookup_sha = deepcopy(valid_metadata)
bad_lookup_sha["items"][0]["raw_tool_fixture_refs"][first_tool]["lookup"]["sha256"] = "0" * 64
errors = validator.validate_expected_payload(Path("testdata/expected/metadata/standard.expected.json"), bad_lookup_sha, corpus, groups, Path("testdata/fixtures"))
if not any("source SHA-256 first" in error for error in errors):
    raise SystemExit(f"Expected SHA-first fixture lookup validation, got {errors!r}")

wrong_source_fixture = deepcopy(valid_metadata)
wrong_source_fixture["items"][0]["raw_tool_fixture_refs"][first_tool]["path"] = valid_metadata["items"][1]["raw_tool_fixture_refs"][first_tool]["path"]
errors = validator.validate_expected_payload(Path("testdata/expected/metadata/standard.expected.json"), wrong_source_fixture, corpus, groups, Path("testdata/fixtures"))
if not any("fixture source" in error for error in errors):
    raise SystemExit(f"Expected fixture source mismatch validation, got {errors!r}")

bitcoin_fixture_path = Path("testdata/fixtures/exiftool/imagemagick_bitcoin_svg.e9da87ffa0dab09a52b0a3dd5dc3ab7bac5d5d02b476129a4b1c1f12c2a2d7a0.json")
bitcoin_fixture = validator.load_json_object(bitcoin_fixture_path)
wallet_errors = []
validator.validate_fixture_sensitive_values(bitcoin_fixture_path, bitcoin_fixture, wallet_errors)
if wallet_errors:
    raise SystemExit(f"Expected explicit ImageMagick donation URI fixture allowlist, got {wallet_errors!r}")

unapproved_wallet_fixture = deepcopy(bitcoin_fixture)
unapproved_wallet_fixture["parsed_json"][0]["SVG:Desc"] = "bitcoin:bc1qnotapprovedfixturevalue"
wallet_errors = []
validator.validate_fixture_sensitive_values(bitcoin_fixture_path, unapproved_wallet_fixture, wallet_errors)
if not any("unallowlisted wallet URI" in error for error in wallet_errors):
    raise SystemExit(f"Expected unallowlisted fixture wallet URI rejection, got {wallet_errors!r}")

valid_import_metadata = validator.load_json_object(Path("testdata/expected/metadata/import-10k.expected.json"))
missing_template = deepcopy(valid_import_metadata)
missing_template["template_expectations"].pop()
errors = validator.validate_expected_payload(Path("testdata/expected/metadata/import-10k.expected.json"), missing_template, corpus, groups, Path("testdata/fixtures"))
if not any("template_expectations must cover scale templates" in error for error in errors):
    raise SystemExit(f"Expected import-10k template coverage validation, got {errors!r}")

per_clone_import = deepcopy(valid_import_metadata)
per_clone_import["items"] = []
for manifest_item in corpus["import-10k"]["items"][:20]:
    per_clone_import["items"].append(
        {
            "source": validator.expected_source_ref(manifest_item),
            "expected_tools": [],
            "raw_tool_fixture_refs": {},
        }
    )
errors = validator.validate_expected_payload(Path("testdata/expected/metadata/import-10k.expected.json"), per_clone_import, corpus, groups, Path("testdata/fixtures"))
if not any("template_expectations instead of per-clone rows" in error for error in errors):
    raise SystemExit(f"Expected import-10k per-clone row rejection, got {errors!r}")

valid_resolution = validator.load_json_object(Path("testdata/expected/resolution/standard.expected.json"))
bad_resolution_id = deepcopy(valid_resolution)
bad_resolution_id["items"][0]["virtual_media_id"] = "vm_commons_loading_16px_gif"
errors = validator.validate_expected_payload(Path("testdata/expected/resolution/standard.expected.json"), bad_resolution_id, corpus, groups, Path("testdata/fixtures"))
if not any("opaque database identifiers" in error for error in errors):
    raise SystemExit(f"Expected opaque database identifier rejection, got {errors!r}")

missing_resolution_item = deepcopy(valid_resolution)
missing_resolution_item["items"].pop()
errors = validator.validate_expected_payload(Path("testdata/expected/resolution/standard.expected.json"), missing_resolution_item, corpus, groups, Path("testdata/fixtures"))
if not any("resolution items must cover exactly" in error for error in errors):
    raise SystemExit(f"Expected resolution item coverage validation, got {errors!r}")

valid_duplicates = validator.load_json_object(Path("testdata/expected/duplicates/standard.expected.json"))
bad_duplicate_summary = deepcopy(valid_duplicates)
bad_duplicate_summary["summary"]["exact_content_group_count"] = 99
errors = validator.validate_expected_payload(Path("testdata/expected/duplicates/standard.expected.json"), bad_duplicate_summary, corpus, groups, Path("testdata/fixtures"))
if not any("exact_content_group_count" in error for error in errors):
    raise SystemExit(f"Expected duplicate group-type summary validation, got {errors!r}")

bad_group_id = deepcopy(valid_duplicates)
bad_group_id["groups"] = [{"id": {"not": "hashable"}}]
errors = validator.validate_expected_payload(Path("testdata/expected/duplicates/standard.expected.json"), bad_group_id, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].id must be a string" in error for error in errors):
    raise SystemExit(f"Expected malformed group id validation, got {errors!r}")

duplicate_group_id = deepcopy(valid_duplicates)
duplicate_group_id["groups"] = [{"id": "dup_a"}, {"id": "dup_a"}]
errors = validator.validate_expected_payload(Path("testdata/expected/duplicates/standard.expected.json"), duplicate_group_id, corpus, groups, Path("testdata/fixtures"))
if not any("groups[1].id duplicates" in error for error in errors):
    raise SystemExit(f"Expected duplicate group id validation, got {errors!r}")

valid_fusion = validator.load_json_object(Path("testdata/expected/fusion/standard.expected.json"))
fusion_path = Path("testdata/expected/fusion/standard.expected.json")

missing_fusion_file_name = deepcopy(valid_fusion)
del missing_fusion_file_name["groups"][0]["file_name"]
errors = validator.validate_expected_payload(fusion_path, missing_fusion_file_name, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].file_name" in error for error in errors):
    raise SystemExit(f"Expected missing fusion file_name rejection, got {errors!r}")

slash_fusion_file_name = deepcopy(valid_fusion)
slash_fusion_file_name["groups"][0]["file_name"] = "Trip/IMG_1234"
errors = validator.validate_expected_payload(fusion_path, slash_fusion_file_name, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].file_name" in error for error in errors):
    raise SystemExit(f"Expected slash fusion file_name rejection, got {errors!r}")

backslash_fusion_file_name = deepcopy(valid_fusion)
backslash_fusion_file_name["groups"][0]["file_name"] = "Trip\\IMG_1234"
errors = validator.validate_expected_payload(fusion_path, backslash_fusion_file_name, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].file_name" in error for error in errors):
    raise SystemExit(f"Expected backslash fusion file_name rejection, got {errors!r}")

blank_fusion_file_name = deepcopy(valid_fusion)
blank_fusion_file_name["groups"][0]["file_name"] = "   "
errors = validator.validate_expected_payload(fusion_path, blank_fusion_file_name, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].file_name" in error for error in errors):
    raise SystemExit(f"Expected blank fusion file_name rejection, got {errors!r}")

missing_fusion_folder = deepcopy(valid_fusion)
del missing_fusion_folder["groups"][0]["folder"]
errors = validator.validate_expected_payload(fusion_path, missing_fusion_folder, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].folder" in error for error in errors):
    raise SystemExit(f"Expected missing fusion folder rejection, got {errors!r}")

leading_slash_fusion_folder = deepcopy(valid_fusion)
leading_slash_fusion_folder["groups"][0]["folder"] = "/Trip"
errors = validator.validate_expected_payload(fusion_path, leading_slash_fusion_folder, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].folder" in error for error in errors):
    raise SystemExit(f"Expected leading-slash fusion folder rejection, got {errors!r}")

trailing_slash_fusion_folder = deepcopy(valid_fusion)
trailing_slash_fusion_folder["groups"][0]["folder"] = "Trip/"
errors = validator.validate_expected_payload(fusion_path, trailing_slash_fusion_folder, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].folder" in error for error in errors):
    raise SystemExit(f"Expected trailing-slash fusion folder rejection, got {errors!r}")

double_slash_fusion_folder = deepcopy(valid_fusion)
double_slash_fusion_folder["groups"][0]["folder"] = "Trip//Rome"
errors = validator.validate_expected_payload(fusion_path, double_slash_fusion_folder, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].folder" in error for error in errors):
    raise SystemExit(f"Expected double-slash fusion folder rejection, got {errors!r}")

backslash_fusion_folder = deepcopy(valid_fusion)
backslash_fusion_folder["groups"][0]["folder"] = "Trip\\Rome"
errors = validator.validate_expected_payload(fusion_path, backslash_fusion_folder, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].folder" in error for error in errors):
    raise SystemExit(f"Expected backslash fusion folder rejection, got {errors!r}")

dot_fusion_folder = deepcopy(valid_fusion)
dot_fusion_folder["groups"][0]["folder"] = "Trip/./Rome"
errors = validator.validate_expected_payload(fusion_path, dot_fusion_folder, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].folder" in error for error in errors):
    raise SystemExit(f"Expected dot-segment fusion folder rejection, got {errors!r}")

traversal_fusion_folder = deepcopy(valid_fusion)
traversal_fusion_folder["groups"][0]["folder"] = "../Trip"
errors = validator.validate_expected_payload(fusion_path, traversal_fusion_folder, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].folder" in error for error in errors):
    raise SystemExit(f"Expected traversal fusion folder rejection, got {errors!r}")

non_member_file_name_from = deepcopy(valid_fusion)
non_member_file_name_from["groups"][0]["file_name_from"] = "fusion_names_copy_prefix_1"
errors = validator.validate_expected_payload(fusion_path, non_member_file_name_from, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].file_name_from" in error for error in errors):
    raise SystemExit(f"Expected non-member file_name_from rejection, got {errors!r}")

non_string_file_name_from = deepcopy(valid_fusion)
non_string_file_name_from["groups"][0]["file_name_from"] = 123
errors = validator.validate_expected_payload(fusion_path, non_string_file_name_from, corpus, groups, Path("testdata/fixtures"))
if not any("groups[0].file_name_from" in error for error in errors):
    raise SystemExit(f"Expected non-string file_name_from rejection, got {errors!r}")

non_member_folder_from = deepcopy(valid_fusion)
non_member_folder_from["groups"][3]["folder_from"] = "fusion_names_copy_prefix_1"
errors = validator.validate_expected_payload(fusion_path, non_member_folder_from, corpus, groups, Path("testdata/fixtures"))
if not any("groups[3].folder_from" in error for error in errors):
    raise SystemExit(f"Expected non-member folder_from rejection, got {errors!r}")

non_string_folder_from = deepcopy(valid_fusion)
non_string_folder_from["groups"][3]["folder_from"] = 123
errors = validator.validate_expected_payload(fusion_path, non_string_folder_from, corpus, groups, Path("testdata/fixtures"))
if not any("groups[3].folder_from" in error for error in errors):
    raise SystemExit(f"Expected non-string folder_from rejection, got {errors!r}")

valid_similarity = validator.load_json_object(Path("testdata/expected/similarity/standard.expected.json"))
bad_similarity_summary = deepcopy(valid_similarity)
bad_similarity_summary["summary"]["stacked_item_count"] = 99
errors = validator.validate_expected_payload(Path("testdata/expected/similarity/standard.expected.json"), bad_similarity_summary, corpus, groups, Path("testdata/fixtures"))
if not any("stacked_item_count" in error for error in errors):
    raise SystemExit(f"Expected similarity stacked item summary validation, got {errors!r}")

valid_facets = validator.load_json_object(Path("testdata/expected/facets/standard.expected.json"))
multi_value_facets = deepcopy(valid_facets)
multi_value_facets["summary"]["facet_count"] += 1
multi_value_facets["facets"].append(
    {
        "id": "keywords",
        "field": "keywords",
        "type": "keyword",
        "counts": {"animation": 5, "video": 3, "space": 4},
    }
)
errors = validator.validate_expected_payload(Path("testdata/expected/facets/standard.expected.json"), multi_value_facets, corpus, groups, Path("testdata/fixtures"))
if errors:
    raise SystemExit(f"Expected multi-valued facet support, got {errors!r}")

bad_facet_order = deepcopy(valid_facets)
bad_facet_order["views"][0]["expected_item_ids"].reverse()
errors = validator.validate_expected_payload(Path("testdata/expected/facets/standard.expected.json"), bad_facet_order, corpus, groups, Path("testdata/fixtures"))
if not any("relative_path ascending order" in error for error in errors):
    raise SystemExit(f"Expected facet view ordering validation, got {errors!r}")

valid_browsing = validator.load_json_object(Path("testdata/expected/browsing/standard.expected.json"))
bad_browsing_id = deepcopy(valid_browsing)
bad_browsing_id["default_grid"]["item_ids"][0] = {"not": "string"}
errors = validator.validate_expected_payload(Path("testdata/expected/browsing/standard.expected.json"), bad_browsing_id, corpus, groups, Path("testdata/fixtures"))
if not any("default_grid.item_ids[0] must be a string" in error for error in errors):
    raise SystemExit(f"Expected browsing item id type validation, got {errors!r}")

duplicate_browsing_id = deepcopy(valid_browsing)
duplicate_browsing_id["default_grid"]["item_ids"][1] = duplicate_browsing_id["default_grid"]["item_ids"][0]
errors = validator.validate_expected_payload(Path("testdata/expected/browsing/standard.expected.json"), duplicate_browsing_id, corpus, groups, Path("testdata/fixtures"))
if not any("default_grid.item_ids[1] duplicates" in error for error in errors):
    raise SystemExit(f"Expected duplicate browsing id validation, got {errors!r}")

bad_browsing_order = deepcopy(valid_browsing)
bad_browsing_order["default_grid"]["item_ids"].reverse()
errors = validator.validate_expected_payload(Path("testdata/expected/browsing/standard.expected.json"), bad_browsing_order, corpus, groups, Path("testdata/fixtures"))
if not any("relative_path ascending order" in error for error in errors):
    raise SystemExit(f"Expected browsing order validation, got {errors!r}")

with tempfile.TemporaryDirectory() as temp_dir:
    expected_root = Path(temp_dir) / "expected"
    (expected_root / "discovery").mkdir(parents=True)
    (expected_root / "discovery" / "standard.expected.json").write_text(json.dumps(valid_discovery), encoding="utf-8")
    errors = validator.validate_expected_outputs(expected_root, Path("testdata/manifests"), Path("testdata/fixtures"))
    if not any("missing families" in error for error in errors):
        raise SystemExit(f"Expected missing family validation, got {errors!r}")
PY
python3 - <<'PY'
import importlib.util
import json
import tempfile
from copy import deepcopy
from pathlib import Path

validator_path = Path("scripts/testdata/validate-group-manifest-schema.py")
spec = importlib.util.spec_from_file_location("validate_group_manifest_schema", validator_path)
if spec is None or spec.loader is None:
    raise SystemExit(f"Unable to import {validator_path}")
validator = importlib.util.module_from_spec(spec)
spec.loader.exec_module(validator)

schema = validator.load_json_object(Path("testdata/manifests/group-manifest.schema.json"))

bool_schema_version = deepcopy(schema)
bool_schema_version["properties"]["schema_version"]["const"] = True
errors = validator.validate_schema(bool_schema_version)
if not any("schema_version" in error for error in errors):
    raise SystemExit(f"Expected boolean schema_version rejection, got {errors!r}")

bad_duplicate_enum = deepcopy(schema)
bad_duplicate_enum["$defs"]["duplicateType"]["enum"].append({"bad": "enum"})
errors = validator.validate_schema(bad_duplicate_enum)
if not any("$defs.duplicateType.enum" in error for error in errors):
    raise SystemExit(f"Expected malformed duplicate type enum rejection, got {errors!r}")

non_unique_members = deepcopy(schema)
non_unique_members["$defs"]["memberIds"]["uniqueItems"] = False
errors = validator.validate_schema(non_unique_members)
if not any("uniqueItems" in error for error in errors):
    raise SystemExit(f"Expected member uniqueItems validation, got {errors!r}")

missing_not_duplicates_const = deepcopy(schema)
del missing_not_duplicates_const["$defs"]["similarityGroup"]["properties"]["not_duplicates"]["const"]
errors = validator.validate_schema(missing_not_duplicates_const)
if not any("not_duplicates.const" in error for error in errors):
    raise SystemExit(f"Expected not_duplicates const validation, got {errors!r}")

missing_related_constraints = deepcopy(schema)
missing_related_constraints["$defs"]["relatedAssetGroup"]["allOf"] = []
errors = validator.validate_schema(missing_related_constraints)
if not any("relatedAssetGroup.allOf" in error for error in errors):
    raise SystemExit(f"Expected related asset group member-count validation, got {errors!r}")

missing_raw_pair_constraint = deepcopy(schema)
filtered_related_constraints = []
for constraint in missing_raw_pair_constraint["$defs"]["relatedAssetGroup"]["allOf"]:
    constraint_type = constraint.get("if", {}).get("properties", {}).get("type", {}).get("const")
    if constraint_type is None:
        raise SystemExit("Expected relatedAssetGroup allOf constraint with if.properties.type.const")
    if constraint_type != "raw_jpeg_pair":
        filtered_related_constraints.append(constraint)
missing_raw_pair_constraint["$defs"]["relatedAssetGroup"]["allOf"] = filtered_related_constraints
errors = validator.validate_schema(missing_raw_pair_constraint)
if not any("raw_jpeg_pair" in error for error in errors):
    raise SystemExit(f"Expected raw_jpeg_pair member-count validation, got {errors!r}")

with tempfile.TemporaryDirectory() as temp_dir:
    manifest_root = Path(temp_dir)
    manifest_path = manifest_root / "bad.groups.json"
    manifest_path.write_text(
        json.dumps(
            {
                "$schema": "group-manifest.schema.json",
                "schema_version": True,
                "corpus_id": "standard",
                "duplicate_groups": [],
                "similarity_groups": [],
                "related_asset_groups": [],
            }
        ),
        encoding="utf-8",
    )
    errors = validator.validate_manifest_references(manifest_root)
    if not any("schema_version" in error for error in errors):
        raise SystemExit(f"Expected group manifest schema_version reference validation, got {errors!r}")
PY
python3 - <<'PY'
import importlib.util
from copy import deepcopy
from pathlib import Path

validator_path = Path("scripts/testdata/validate-derived-recipes.py")
spec = importlib.util.spec_from_file_location("validate_derived_recipes", validator_path)
if spec is None or spec.loader is None:
    raise SystemExit(f"Unable to import {validator_path}")
validator = importlib.util.module_from_spec(spec)
spec.loader.exec_module(validator)

catalog = validator.load_catalog(Path("testdata/derived-recipes.json"))

bool_schema = deepcopy(catalog)
bool_schema["schema_version"] = True
errors = validator.validate_catalog(bool_schema)
if not any("schema_version" in error for error in errors):
    raise SystemExit(f"Expected boolean schema_version validation, got {errors!r}")

missing_placeholder = deepcopy(catalog)
missing_placeholder["recipes"]["heic"]["conversion"]["command"] = ["magick", "{source}", "-strip"]
errors = validator.validate_catalog(missing_placeholder)
if not any("{output}" in error for error in errors):
    raise SystemExit(f"Expected missing output placeholder validation, got {errors!r}")

network_recipe = deepcopy(catalog)
network_recipe["recipes"]["webp_still"]["conversion"]["command"][0] = "curl"
errors = validator.validate_catalog(network_recipe)
if not any("network tool" in error for error in errors):
    raise SystemExit(f"Expected network tool validation, got {errors!r}")

network_flag_recipe = deepcopy(catalog)
network_flag_recipe["recipes"]["webp_still"]["conversion"]["requires_network"] = True
errors = validator.validate_catalog(network_flag_recipe)
if not any("requires_network" in error for error in errors):
    raise SystemExit(f"Expected requires_network validation, got {errors!r}")

shell_recipe = deepcopy(catalog)
shell_recipe["recipes"]["webp_still"]["conversion"]["tool"] = "sh"
shell_recipe["recipes"]["webp_still"]["conversion"]["command"] = ["sh", "-c", "cwebp {source} -o {output}"]
errors = validator.validate_catalog(shell_recipe)
if not any("shell interpreter" in error for error in errors):
    raise SystemExit(f"Expected shell interpreter validation, got {errors!r}")

shell_suffix_recipe = deepcopy(catalog)
shell_suffix_recipe["recipes"]["webp_still"]["conversion"]["tool"] = "sh.exe"
shell_suffix_recipe["recipes"]["webp_still"]["conversion"]["command"] = ["sh.exe", "-c", "cwebp {source} -o {output}"]
errors = validator.validate_catalog(shell_suffix_recipe)
if not any("shell interpreter" in error for error in errors):
    raise SystemExit(f"Expected shell suffix validation, got {errors!r}")

network_suffix_recipe = deepcopy(catalog)
network_suffix_recipe["recipes"]["webp_still"]["conversion"]["tool"] = "curl.exe"
network_suffix_recipe["recipes"]["webp_still"]["conversion"]["command"][0] = "curl.exe"
errors = validator.validate_catalog(network_suffix_recipe)
if not any("network tool" in error for error in errors):
    raise SystemExit(f"Expected network suffix validation, got {errors!r}")

windows_shell_recipe = deepcopy(catalog)
windows_shell_recipe["recipes"]["webp_still"]["conversion"]["tool"] = r"C:\Windows\System32\cmd.exe"
windows_shell_recipe["recipes"]["webp_still"]["conversion"]["command"] = [r"C:\Windows\System32\cmd.exe", "-c", "cwebp {source} -o {output}"]
errors = validator.validate_catalog(windows_shell_recipe)
if not any("shell interpreter" in error for error in errors):
    raise SystemExit(f"Expected Windows shell path validation, got {errors!r}")

windows_network_recipe = deepcopy(catalog)
windows_network_recipe["recipes"]["webp_still"]["conversion"]["tool"] = r"C:\Tools\curl.exe"
windows_network_recipe["recipes"]["webp_still"]["conversion"]["command"][0] = r"C:\Tools\curl.exe"
errors = validator.validate_catalog(windows_network_recipe)
if not any("network tool" in error for error in errors):
    raise SystemExit(f"Expected Windows network path validation, got {errors!r}")

tool_mismatch_recipe = deepcopy(catalog)
tool_mismatch_recipe["recipes"]["webp_still"]["conversion"]["tool"] = "magick"
errors = validator.validate_catalog(tool_mismatch_recipe)
if not any("tool must match command executable" in error for error in errors):
    raise SystemExit(f"Expected tool mismatch validation, got {errors!r}")

non_deterministic_ffmpeg = deepcopy(catalog)
non_deterministic_ffmpeg["recipes"]["webm"]["conversion"]["command"].remove("-bitexact")
errors = validator.validate_catalog(non_deterministic_ffmpeg)
if not any("-bitexact" in error for error in errors):
    raise SystemExit(f"Expected ffmpeg bitexact validation, got {errors!r}")

normalized_tool_ffmpeg = deepcopy(catalog)
normalized_tool_ffmpeg["recipes"]["webm"]["conversion"]["tool"] = "/usr/bin/ffmpeg"
normalized_tool_ffmpeg["recipes"]["webm"]["conversion"]["command"].remove("-bitexact")
errors = validator.validate_catalog(normalized_tool_ffmpeg)
if not any("-bitexact" in error for error in errors):
    raise SystemExit(f"Expected normalized ffmpeg dispatch validation, got {errors!r}")

missing_ffmpeg_flags = deepcopy(catalog)
missing_ffmpeg_flags_command = missing_ffmpeg_flags["recipes"]["webm"]["conversion"]["command"]
flags_index = missing_ffmpeg_flags_command.index("-flags")
del missing_ffmpeg_flags_command[flags_index:flags_index + 2]
errors = validator.validate_catalog(missing_ffmpeg_flags)
if not any("-flags +bitexact" in error for error in errors):
    raise SystemExit(f"Expected ffmpeg -flags +bitexact validation, got {errors!r}")

implicit_avif_codec = deepcopy(catalog)
implicit_avif_codec["recipes"]["avif"]["conversion"]["command"].remove("--codec")
implicit_avif_codec["recipes"]["avif"]["conversion"]["command"].remove("aom")
errors = validator.validate_catalog(implicit_avif_codec)
if not any("--codec aom" in error for error in errors):
    raise SystemExit(f"Expected avif codec validation, got {errors!r}")

wrong_kind = deepcopy(catalog)
wrong_kind["recipes"]["apng"]["kind"] = "image"
errors = validator.validate_catalog(wrong_kind)
if not any("kind must be 'animated_image'" in error for error in errors):
    raise SystemExit(f"Expected APNG kind validation, got {errors!r}")

missing_decode_verification = deepcopy(catalog)
del missing_decode_verification["recipes"]["heic"]["decode_verification"]
errors = validator.validate_catalog(missing_decode_verification)
if not any("decode_verification must be an object" in error for error in errors):
    raise SystemExit(f"Expected missing decode_verification validation, got {errors!r}")

missing_webp_structure = deepcopy(catalog)
del missing_webp_structure["recipes"]["webp_animated"]["structural_verification"]
errors = validator.validate_catalog(missing_webp_structure)
if not any("webp_animated" in error and "structural_verification must be an object" in error for error in errors):
    raise SystemExit(f"Expected webp_animated structural_verification validation, got {errors!r}")

weak_webp_structure = deepcopy(catalog)
weak_webp_structure["recipes"]["webp_animated"]["structural_verification"]["min_anmf_frames"] = 1
errors = validator.validate_catalog(weak_webp_structure)
if not any("min_anmf_frames" in error and ">= 2" in error for error in errors):
    raise SystemExit(f"Expected webp_animated multi-frame structural validation, got {errors!r}")

wrong_webp_structure_type = deepcopy(catalog)
wrong_webp_structure_type["recipes"]["webp_animated"]["structural_verification"]["type"] = "decode_only"
errors = validator.validate_catalog(wrong_webp_structure_type)
if not any("structural_verification.type" in error and "webp_animation_structure" in error for error in errors):
    raise SystemExit(f"Expected webp_animated structural_verification.type validation, got {errors!r}")

wrong_webp_structure_tool = deepcopy(catalog)
wrong_webp_structure_tool["recipes"]["webp_animated"]["structural_verification"]["tool"] = "webpmux"
errors = validator.validate_catalog(wrong_webp_structure_tool)
if not any("structural_verification.tool" in error and "minnex-webp-riff-parser" in error for error in errors):
    raise SystemExit(f"Expected webp_animated structural_verification.tool validation, got {errors!r}")

unsupported_recipe_webp_structure = deepcopy(catalog)
unsupported_recipe_webp_structure["recipes"]["heic"]["structural_verification"] = deepcopy(catalog["recipes"]["webp_animated"]["structural_verification"])
errors = validator.validate_catalog(unsupported_recipe_webp_structure)
if not any("recipes[heic].structural_verification is only supported for recipe 'webp_animated'" in error for error in errors):
    raise SystemExit(f"Expected non-webp_animated structural_verification rejection, got {errors!r}")

undocumented_webp_structure = deepcopy(catalog)
undocumented_webp_structure["recipes"]["webp_animated"]["constraints"] = [
    constraint for constraint in undocumented_webp_structure["recipes"]["webp_animated"]["constraints"]
    if "Structural verification" not in constraint
]
errors = validator.validate_catalog(undocumented_webp_structure)
if not any("structural-verification boundary" in error for error in errors):
    raise SystemExit(f"Expected webp_animated structural-verification constraint validation, got {errors!r}")

decode_shell = deepcopy(catalog)
decode_shell["recipes"]["heic"]["decode_verification"]["tool"] = "sh"
decode_shell["recipes"]["heic"]["decode_verification"]["command"] = ["sh", "-c", "magick identify {output}"]
errors = validator.validate_catalog(decode_shell)
if not any("shell interpreter" in error for error in errors):
    raise SystemExit(f"Expected decode verification shell interpreter validation, got {errors!r}")

decode_network = deepcopy(catalog)
decode_network["recipes"]["heic"]["decode_verification"]["command"][0] = "curl"
errors = validator.validate_catalog(decode_network)
if not any("network tool" in error for error in errors):
    raise SystemExit(f"Expected decode verification network tool validation, got {errors!r}")

decode_windows_shell = deepcopy(catalog)
decode_windows_shell["recipes"]["heic"]["decode_verification"]["tool"] = r"C:\Windows\System32\cmd.exe"
decode_windows_shell["recipes"]["heic"]["decode_verification"]["command"] = [r"C:\Windows\System32\cmd.exe", "-c", "magick identify {output}"]
errors = validator.validate_catalog(decode_windows_shell)
if not any("shell interpreter" in error for error in errors):
    raise SystemExit(f"Expected decode verification Windows shell path validation, got {errors!r}")

decode_windows_network = deepcopy(catalog)
decode_windows_network["recipes"]["heic"]["decode_verification"]["tool"] = r"C:\Tools\curl.exe"
decode_windows_network["recipes"]["heic"]["decode_verification"]["command"][0] = r"C:\Tools\curl.exe"
errors = validator.validate_catalog(decode_windows_network)
if not any("network tool" in error for error in errors):
    raise SystemExit(f"Expected decode verification Windows network path validation, got {errors!r}")

decode_missing_output = deepcopy(catalog)
decode_missing_output["recipes"]["heic"]["decode_verification"]["command"] = ["magick", "identify", "-verbose"]
errors = validator.validate_catalog(decode_missing_output)
if not any("decode_verification.command must include an {output} placeholder" in error for error in errors):
    raise SystemExit(f"Expected decode verification missing output placeholder validation, got {errors!r}")

decode_with_source = deepcopy(catalog)
decode_with_source["recipes"]["heic"]["decode_verification"]["command"] = ["magick", "identify", "{source}", "{output}"]
errors = validator.validate_catalog(decode_with_source)
if not any("decode_verification.command must not include a {source} placeholder" in error for error in errors):
    raise SystemExit(f"Expected decode verification source placeholder rejection, got {errors!r}")

decode_tool_mismatch = deepcopy(catalog)
decode_tool_mismatch["recipes"]["heic"]["decode_verification"]["tool"] = "ffmpeg"
errors = validator.validate_catalog(decode_tool_mismatch)
if not any("decode_verification.tool must match command executable" in error for error in errors):
    raise SystemExit(f"Expected decode verification tool mismatch validation, got {errors!r}")

mkv_crc_recipe = deepcopy(catalog)
mkv_command = mkv_crc_recipe["recipes"]["mkv"]["conversion"]["command"]
if "-write_crc32" not in mkv_command:
    raise SystemExit("Expected checked-in mkv recipe to include -write_crc32 before negative validation")
crc_flag_index = mkv_command.index("-write_crc32")
del mkv_command[crc_flag_index : crc_flag_index + 2]
errors = validator.validate_catalog(mkv_crc_recipe)
if not any("mkv recipe must disable Matroska CRC elements" in error for error in errors):
    raise SystemExit(f"Expected mkv CRC-disable validation, got {errors!r}")

parity_errors = validator.validate_manifest_parity(catalog, Path("testdata/manifests"))
if parity_errors:
    raise SystemExit(f"Expected checked-in derived recipes to match manifests, got {parity_errors!r}")

drifted_dat = deepcopy(catalog)
dat_cmd = drifted_dat["recipes"]["dat"]["conversion"]["command"]
ss_index = dat_cmd.index("-ss")
del dat_cmd[ss_index : ss_index + 2]
errors = validator.validate_manifest_parity(drifted_dat, Path("testdata/manifests"))
if not any("commons_sintel_extract_dat_transcode" in error and "conversion.command diverges" in error for error in errors):
    raise SystemExit(f"Expected dat manifest parity rejection, got {errors!r}")

drifted_m2t = deepcopy(catalog)
m2t_cmd = drifted_m2t["recipes"]["m2t"]["conversion"]["command"]
mux_index = m2t_cmd.index("-muxrate")
del m2t_cmd[mux_index : mux_index + 2]
errors = validator.validate_manifest_parity(drifted_m2t, Path("testdata/manifests"))
if not any("commons_sintel_extract_m2t_transcode" in error and "conversion.command diverges" in error for error in errors):
    raise SystemExit(f"Expected m2t manifest parity rejection, got {errors!r}")

drifted_dv_decode = deepcopy(catalog)
drifted_dv_decode["recipes"]["dv"]["decode_verification"]["command"].append("-xerror")
errors = validator.validate_manifest_parity(drifted_dv_decode, Path("testdata/manifests"))
if not any("commons_sintel_extract_dv_transcode" in error and "decode_verification.command diverges" in error for error in errors):
    raise SystemExit(f"Expected dv decode_verification parity rejection, got {errors!r}")
PY
python3 scripts/testdata/select-openimages.py >/dev/null
python3 scripts/testdata/select-coco.py >/dev/null
python3 scripts/testdata/select-raw-pixls.py >/dev/null
python3 scripts/testdata/select-inria.py >/dev/null
python3 scripts/testdata/select-stanford-mvs.py >/dev/null
python3 scripts/testdata/select-wikimedia.py >/dev/null
python3 scripts/testdata/select-lfw.py >/dev/null
python3 scripts/testdata/select-research-videos.py >/dev/null
python3 scripts/testdata/setup-testdata.py --profile standard --dry-run >/dev/null
python3 scripts/testdata/setup-testdata.py --profile extended-formats --dry-run >/dev/null
python3 scripts/testdata/setup-testdata.py --profile video --accept-research-video-terms --dry-run >/dev/null
python3 scripts/testdata/materialize-derived-media.py --profile extended-formats --dry-run >/dev/null
python3 scripts/testdata/verify-testdata.py --help >/dev/null
python3 scripts/testdata/setup-testdata.py --profile scale --items 10 --scale-mode db --duplicate-density 0.4 --facet-cardinality 3 --dry-run >/dev/null
python3 scripts/testdata/seed-db-scale.py --items 10 --duplicate-density 0.4 --facet-cardinality 3 --dry-run >/dev/null

tmp_testdata=$(mktemp -d)
trap 'rm -rf "$tmp_testdata"' EXIT

TMP_TESTDATA="$tmp_testdata" python3 - <<'PY'
import hashlib
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

root = Path(os.environ["TMP_TESTDATA"])
manifest_root = root / "manifests"
corpus_root = root / "corpora"
cache_root = root / "cache"
sources_root = root / "sources"
licenses_root = sources_root / "licenses"
sources_path = sources_root / "sources.yaml"
citations_path = sources_root / "citations.bib"
source = root / "source.raw"
source_bytes = b"native manifest download bytes\n"
source.write_bytes(source_bytes)
source_sha256 = hashlib.sha256(source_bytes).hexdigest()
capability_names = json.loads(Path("testdata/manifests/corpus-manifest.schema.json").read_text(encoding="utf-8"))["$defs"]["capabilities"]["required"]


def native_download_capabilities():
    capabilities = {
        name: {"state": "not_applicable", "reason": "synthetic native download fixture does not assert this capability"}
        for name in capability_names
    }
    for name, assertion in {
        "file_discovery": "downloaded fixture exists at the manifest relative path",
        "magic_container_detection": "downloaded fixture remains classified by its manifest format",
        "kind_normalization": "downloaded fixture remains classified by its manifest kind",
        "content_hash": "downloaded fixture bytes match the declared SHA-256",
        "failure_classification": "downloaded fixture setup failures are reported by setup-testdata",
    }.items():
        capabilities[name] = {"state": "required", "source": "validate-test-media-corpus synthetic manifest", "assertion": assertion}
    return capabilities

manifest_root.mkdir()
licenses_root.mkdir(parents=True)
shutil.copy2("testdata/manifests/corpus-manifest.schema.json", manifest_root / "corpus-manifest.schema.json")
shutil.copy2("testdata/manifests/group-manifest.schema.json", manifest_root / "group-manifest.schema.json")
sources_path.write_text(
    """schema_version: 1

sources:
  raw_pixls_us:
    name: "raw.pixls.us setup validation fixture"
    homepage: "https://raw.pixls.us/"
    type: "raw_camera_samples"
    redistribution: "download_by_script"
    license:
      id: "raw-pixls-us-cc0"
      summary: "CC0/public-domain declaration per uploaded file where available"
      attribution_required: true
      license_file: "licenses/raw_pixls_us.txt"
      acceptance:
        required: false
    citation:
      required: true
      preferred: "raw_pixls_us"
      keys:
        - "raw_pixls_us"
    setup_profiles:
      - "extended-formats"
""",
    encoding="utf-8",
)
citations_path.write_text("@misc{raw_pixls_us, title={raw.pixls.us setup validation fixture}}\n", encoding="utf-8")
(licenses_root / "raw_pixls_us.txt").write_text(
    "License model id: raw-pixls-us-cc0\nCC0/public-domain declaration per uploaded file where available\n",
    encoding="utf-8",
)
manifest = {
    "$schema": "corpus-manifest.schema.json",
    "schema_version": 1,
    "corpus_id": "extended-formats",
    "generated_at": "2026-05-03T00:00:00Z",
    "description": "Temporary manifest proving setup-testdata native download materialization.",
    "items": [
        {
            "id": "setup_native_download_raw",
            "relative_path": "photos/setup/native.raw",
            "media_class": "native_real",
            "kind": "image",
            "format": "raw",
            "source": {
                "dataset": "raw_pixls_us",
                "source_url": source.resolve().as_uri(),
                "landing_url": "https://raw.pixls.us/",
                "license": "https://creativecommons.org/publicdomain/zero/1.0/",
                "license_name": "Creative Commons Zero - Public Domain Dedication",
                "attribution": "raw.pixls.us contributors; setup-testdata validation fixture",
                "citation_key": "raw_pixls_us",
                "redistribution": "download_by_script",
            },
            "sha256": source_sha256,
            "byte_size": len(source_bytes),
            "download": {
                "url": source.resolve().as_uri(),
                "sha256": source_sha256,
                "byte_size": len(source_bytes),
                "cache_name": "setup-native-download.raw",
            },
            "expected": {"capabilities": native_download_capabilities()},
        }
    ],
}
(manifest_root / "extended-formats.manifest.json").write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")
(manifest_root / "extended-formats.groups.json").write_text(
    json.dumps(
        {
            "$schema": "group-manifest.schema.json",
            "schema_version": 1,
            "corpus_id": "extended-formats",
            "generated_at": "2026-05-03T00:00:00Z",
            "description": "Temporary empty group manifest for native download setup validation.",
            "duplicate_groups": [],
            "similarity_groups": [],
            "related_asset_groups": [],
        },
        indent=2,
        sort_keys=True,
    )
    + "\n",
    encoding="utf-8",
)

setup_cmd = [
    sys.executable,
    "scripts/testdata/setup-testdata.py",
    "--profile",
    "extended-formats",
    "--manifest-root",
    str(manifest_root),
    "--corpus-root",
    str(corpus_root),
    "--cache-root",
    str(cache_root),
    "--sources",
    str(sources_path),
    "--citations",
    str(citations_path),
]
result = subprocess.run(setup_cmd, check=False, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
if result.returncode != 0:
    raise SystemExit(f"setup-testdata native download materialization failed:\nSTDOUT:\n{result.stdout}\nSTDERR:\n{result.stderr}")
final_path = corpus_root / "extended-formats" / "photos/setup/native.raw"
if final_path.read_bytes() != source_bytes:
    raise SystemExit("setup-testdata did not materialize expected native download bytes")
state = json.loads((corpus_root / "extended-formats" / ".setup-state.json").read_text(encoding="utf-8"))
if state.get("status") != "materialized" or state.get("pending_steps") != []:
    raise SystemExit(f"setup-testdata did not clear native materialization pending state: {state!r}")
if state.get("downloads_cached") != 1 or state.get("verified_downloads") != 1 or state.get("items_materialized") != 1:
    raise SystemExit(f"setup-testdata native materialization counters were unexpected: {state!r}")

verify_result = subprocess.run(
    [
        sys.executable,
        "scripts/testdata/verify-testdata.py",
        "--profile",
        "extended-formats",
        "--manifest-root",
        str(manifest_root),
        "--corpus-root",
        str(corpus_root),
    ],
    check=False,
    stdout=subprocess.PIPE,
    stderr=subprocess.PIPE,
    text=True,
)
if verify_result.returncode != 0:
    raise SystemExit(f"verify-testdata rejected native materialization:\nSTDOUT:\n{verify_result.stdout}\nSTDERR:\n{verify_result.stderr}")

bad_manifest = json.loads((manifest_root / "extended-formats.manifest.json").read_text(encoding="utf-8"))
bad_manifest["items"][0]["download"]["byte_size"] += 1
(manifest_root / "extended-formats.manifest.json").write_text(json.dumps(bad_manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")
bad_result = subprocess.run(setup_cmd, check=False, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
if bad_result.returncode == 0 or "download.byte_size must match item byte_size" not in bad_result.stderr:
    raise SystemExit(f"Expected setup-testdata to reject mismatched download pins, got rc={bad_result.returncode}\nSTDERR:\n{bad_result.stderr}")
PY

if python3 scripts/testdata/build-scale-corpus.py --items 1 --template-profile scale --dry-run >"$tmp_testdata/scale-self-template.out" 2>"$tmp_testdata/scale-self-template.err"; then
  echo "Expected build-scale-corpus.py to reject scale as its own template." >&2
  exit 1
fi
if ! grep -q -- '--template-profile scale is not allowed' "$tmp_testdata/scale-self-template.err"; then
  echo "Scale self-template rejection did not mention --template-profile scale." >&2
  cat "$tmp_testdata/scale-self-template.err" >&2
  exit 1
fi

printf '{"schema_version":1,"corpus_id":"standard","items":[]}' >"$tmp_testdata/empty-refresh.manifest.json"
python3 scripts/testdata/refresh-fixtures.py \
  --profile standard \
  --manifest "$tmp_testdata/empty-refresh.manifest.json" \
  --dry-run >/dev/null

python3 - <<'PY'
import hashlib
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
from copy import deepcopy
from pathlib import Path

sys.path.insert(0, str(Path("scripts/testdata").resolve()))
materializer_path = Path("scripts/testdata/materialize-derived-media.py")
spec = importlib.util.spec_from_file_location("materialize_derived_media", materializer_path)
if spec is None or spec.loader is None:
    raise SystemExit(f"Unable to import {materializer_path}")
materializer = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = materializer
spec.loader.exec_module(materializer)

recipe_validator_path = Path("scripts/testdata/validate-derived-recipes.py")
recipe_spec = importlib.util.spec_from_file_location("validate_derived_recipes", recipe_validator_path)
if recipe_spec is None or recipe_spec.loader is None:
    raise SystemExit(f"Unable to import {recipe_validator_path}")
recipe_validator = importlib.util.module_from_spec(recipe_spec)
sys.modules[recipe_spec.name] = recipe_validator
recipe_spec.loader.exec_module(recipe_validator)

with tempfile.TemporaryDirectory() as temp_dir:
    root = Path(temp_dir)
    corpus_root = root / "corpora"
    corpus_dir = corpus_root / "extended-formats"
    source_path = corpus_dir / "sources" / "source.bin"
    source_path.parent.mkdir(parents=True)
    source_bytes = b"real source bytes\n"
    source_path.write_bytes(source_bytes)
    source_sha256 = hashlib.sha256(source_bytes).hexdigest()

    fake_tool = root / "fake-converter"
    fake_tool.write_text(
        "#!/usr/bin/env python3\n"
        "from pathlib import Path\n"
        "import sys\n"
        "if len(sys.argv) > 1 and sys.argv[1] == '--version':\n"
        "    print('fake-converter 1.2.3')\n"
        "    raise SystemExit(0)\n"
        "source = Path(sys.argv[1])\n"
        "output = Path(sys.argv[2])\n"
        "output.write_bytes(b'derived:' + source.read_bytes())\n",
        encoding="utf-8",
    )
    fake_tool.chmod(0o755)

    fake_decoder = root / "fake-decoder"
    fake_decoder.write_text(
        "#!/usr/bin/env python3\n"
        "from pathlib import Path\n"
        "import sys\n"
        "output = Path(sys.argv[1])\n"
        "if not output.exists():\n"
        "    print('Output not found', file=sys.stderr)\n"
        "    raise SystemExit(1)\n",
        encoding="utf-8",
    )
    fake_decoder.chmod(0o755)

    manifest_path = root / "extended-formats.manifest.json"
    manifest = {
        "schema_version": 1,
        "corpus_id": "extended-formats",
        "items": [
            {
                "id": "src_img_0001",
                "relative_path": "sources/source.bin",
                "media_class": "native_real",
                "kind": "image",
                "format": "bin",
                "sha256": source_sha256,
                "byte_size": len(source_bytes),
            },
            {
                "id": "derived_img_0001",
                "relative_path": "derived/output.bin",
                "media_class": "derived_real",
                "kind": "image",
                "format": "fake",
                "required": True,
                "derived_from": {
                    "item_id": "src_img_0001",
                    "relative_path": "sources/source.bin",
                    "sha256": source_sha256,
                },
                "conversion": {
                    "reason": "validation fixture",
                    "tool": sys.executable,
                    "command": [sys.executable, str(fake_tool), "{source}", "{output}"],
                    "requires_network": False,
                    "decode_verification": {
                        "tool": sys.executable,
                        "command": [sys.executable, str(fake_decoder), "{output}"],
                    },
                },
            },
        ],
    }
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    bool_schema_manifest = deepcopy(manifest)
    bool_schema_manifest["schema_version"] = True
    _, bool_schema_errors = materializer.validate_manifest(bool_schema_manifest, "extended-formats", allow_pending_derived_output=True)
    if not any("schema_version" in error for error in bool_schema_errors):
        raise SystemExit(f"Expected boolean schema_version rejection, got {bool_schema_errors!r}")

    _, strict_errors = materializer.validate_manifest(manifest, "extended-formats")
    if not any("sha256" in error for error in strict_errors):
        raise SystemExit(f"Expected pending derived output SHA-256 to fail strict validation, got {strict_errors!r}")
    if not any("byte_size" in error for error in strict_errors):
        raise SystemExit(f"Expected pending derived output byte size to fail strict validation, got {strict_errors!r}")
    if not any("tool_version" in error for error in strict_errors):
        raise SystemExit(f"Expected missing tool_version to fail strict validation, got {strict_errors!r}")

    shell_manifest = deepcopy(manifest)
    shell_manifest["items"][1]["conversion"]["tool"] = r"C:\Windows\System32\cmd.exe"
    shell_manifest["items"][1]["conversion"]["command"] = [r"C:\Windows\System32\cmd.exe", "-c", "fake {source} {output}"]
    _, shell_errors = materializer.validate_manifest(shell_manifest, "extended-formats", allow_pending_derived_output=True)
    if not any("shell interpreter" in error for error in shell_errors):
        raise SystemExit(f"Expected manifest shell-command validation, got {shell_errors!r}")

    network_manifest = deepcopy(manifest)
    network_manifest["items"][1]["conversion"]["tool"] = r"C:\Tools\curl.exe"
    network_manifest["items"][1]["conversion"]["command"] = [r"C:\Tools\curl.exe", "HTTPS://example.invalid/{source}", "{output}"]
    _, network_errors = materializer.validate_manifest(network_manifest, "extended-formats", allow_pending_derived_output=True)
    if not any("network tool" in error for error in network_errors):
        raise SystemExit(f"Expected manifest network-tool validation, got {network_errors!r}")
    if not any("network URL" in error for error in network_errors):
        raise SystemExit(f"Expected manifest network-URL validation, got {network_errors!r}")

    recipe_network_errors: list[str] = []
    recipe_validator.validate_recipe_format(
        "heic",
        {
            "kind": "image",
            "source_kind": "image",
            "conversion": {
                "reason": "validation fixture",
                "tool": "magick",
                "command": ["magick", "{source}", "FTP://example.invalid/{output}", "{output}"],
                "requires_network": False,
            },
            "constraints": ["tool version and output hash pins are manifest-stamped", "decoder boundary tracked separately"],
        },
        recipe_network_errors,
    )
    if not any("network URL" in error for error in recipe_network_errors):
        raise SystemExit(f"Expected recipe uppercase network-URL validation, got {recipe_network_errors!r}")

    mismatch_manifest = deepcopy(manifest)
    mismatch_manifest["items"][1]["conversion"]["tool"] = "ffmpeg"
    _, mismatch_errors = materializer.validate_manifest(mismatch_manifest, "extended-formats", allow_pending_derived_output=True)
    if not any("tool must match command executable" in error for error in mismatch_errors):
        raise SystemExit(f"Expected manifest tool mismatch validation, got {mismatch_errors!r}")

    missing_decode_manifest = deepcopy(manifest)
    missing_decode_manifest["items"][1]["conversion"].pop("decode_verification", None)
    _, missing_decode_errors = materializer.validate_manifest(missing_decode_manifest, "extended-formats", allow_pending_derived_output=True)
    if not any("conversion.decode_verification must be an object" in error for error in missing_decode_errors):
        raise SystemExit(f"Expected missing manifest decode_verification validation, got {missing_decode_errors!r}")

    empty_decode_manifest = deepcopy(manifest)
    empty_decode_manifest["items"][1]["conversion"]["decode_verification"] = {}
    _, empty_decode_errors = materializer.validate_manifest(empty_decode_manifest, "extended-formats", allow_pending_derived_output=True)
    if not any("conversion.decode_verification must define tool and command" in error for error in empty_decode_errors):
        raise SystemExit(f"Expected empty manifest decode_verification validation, got {empty_decode_errors!r}")

    source_placeholder_decode_manifest = deepcopy(manifest)
    source_placeholder_decode_manifest["items"][1]["conversion"]["decode_verification"]["command"] = [str(fake_decoder), "{SOURCE}", "{output}"]
    _, source_placeholder_decode_errors = materializer.validate_manifest(source_placeholder_decode_manifest, "extended-formats", allow_pending_derived_output=True)
    if not any("conversion.decode_verification.command must not include a {source} placeholder" in error for error in source_placeholder_decode_errors):
        raise SystemExit(f"Expected manifest decode_verification source placeholder rejection, got {source_placeholder_decode_errors!r}")

    result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--update-manifest",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if result.returncode != 0:
        raise SystemExit(f"Manifest stamping failed:\nSTDOUT:\n{result.stdout}\nSTDERR:\n{result.stderr}")

    stamped = json.loads(manifest_path.read_text(encoding="utf-8"))
    derived = stamped["items"][1]
    expected_output = b"derived:" + source_bytes
    expected_sha256 = hashlib.sha256(expected_output).hexdigest()
    if derived.get("sha256") != expected_sha256:
        raise SystemExit(f"Expected stamped output sha256 {expected_sha256}, got {derived.get('sha256')!r}")
    if derived.get("byte_size") != len(expected_output):
        raise SystemExit(f"Expected stamped byte_size {len(expected_output)}, got {derived.get('byte_size')!r}")
    conversion = derived.get("conversion", {})
    if not str(conversion.get("tool_version", "")).startswith("3."):
        raise SystemExit(f"Expected stamped tool version, got {conversion.get('tool_version')!r}")
    if conversion.get("command") != [sys.executable, str(fake_tool), "{source}", "{output}"]:
        raise SystemExit(f"Expected command placeholders to remain stable, got {conversion.get('command')!r}")

    tool_version_refresh_manifest = deepcopy(stamped)
    tool_version_refresh_manifest["items"][1]["conversion"].pop("tool_version", None)
    tool_version_refresh_path = root / "extended-formats-refresh.manifest.json"
    tool_version_refresh_path.write_text(json.dumps(tool_version_refresh_manifest, indent=2) + "\n", encoding="utf-8")
    _, refresh_update_errors = materializer.validate_manifest(
        tool_version_refresh_manifest,
        "extended-formats",
        allow_pending_derived_output=True,
    )
    if refresh_update_errors:
        raise SystemExit(f"Expected update-manifest mode to allow missing tool_version with pinned output, got {refresh_update_errors!r}")

    refresh_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(tool_version_refresh_path),
            "--corpus-root",
            str(corpus_root),
            "--update-manifest",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if refresh_result.returncode != 0:
        raise SystemExit(f"Tool-version refresh stamping failed:\nSTDOUT:\n{refresh_result.stdout}\nSTDERR:\n{refresh_result.stderr}")
    if "0 repaired" not in refresh_result.stdout:
        raise SystemExit(f"Expected refresh of identical output to avoid repaired count, got {refresh_result.stdout!r}")
    refreshed = json.loads(tool_version_refresh_path.read_text(encoding="utf-8"))
    refreshed_conversion = refreshed["items"][1].get("conversion", {})
    if not str(refreshed_conversion.get("tool_version", "")).startswith("3."):
        raise SystemExit(f"Expected refreshed tool version, got {refreshed_conversion.get('tool_version')!r}")

    _, stamped_errors = materializer.validate_manifest(stamped, "extended-formats")
    if stamped_errors:
        raise SystemExit(f"Expected stamped manifest to pass strict validation, got {stamped_errors!r}")

    noop_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--update-manifest",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if noop_result.returncode != 0:
        raise SystemExit(f"No-op manifest refresh failed:\nSTDOUT:\n{noop_result.stdout}\nSTDERR:\n{noop_result.stderr}")
    if "0 repaired" not in noop_result.stdout or "0 manifest updates" not in noop_result.stdout:
        raise SystemExit(f"Expected no-op refresh to avoid repaired/update counts, got {noop_result.stdout!r}")

    dry_run_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--update-manifest",
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if dry_run_result.returncode == 0 or "--update-manifest cannot be combined with --dry-run" not in dry_run_result.stderr:
        raise SystemExit(f"Expected --update-manifest/--dry-run rejection, got {dry_run_result.returncode}: {dry_run_result.stderr!r}")

    decode_manifest = deepcopy(manifest)
    decode_manifest_path = root / "extended-formats-decode.manifest.json"
    decode_manifest_path.write_text(json.dumps(decode_manifest, indent=2) + "\n", encoding="utf-8")
    decode_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(decode_manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--update-manifest",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if decode_result.returncode != 0:
        raise SystemExit(f"Decode verification materialization failed:\nSTDOUT:\n{decode_result.stdout}\nSTDERR:\n{decode_result.stderr}")
    if "1 decoder verified" not in decode_result.stdout:
        raise SystemExit(f"Expected decode verification count in output, got {decode_result.stdout!r}")

    decode_stamped = json.loads(decode_manifest_path.read_text(encoding="utf-8"))
    decode_conversion = decode_stamped["items"][1].get("conversion", {})
    if decode_conversion.get("decode_verification") != {
        "tool": sys.executable,
        "command": [sys.executable, str(fake_decoder), "{output}"],
    }:
        raise SystemExit(f"Expected decode_verification to remain stable in manifest, got {decode_conversion.get('decode_verification')!r}")

    decode_skip_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(decode_manifest_path),
            "--corpus-root",
            str(corpus_root),
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if decode_skip_result.returncode != 0 or "1 already valid" not in decode_skip_result.stdout:
        raise SystemExit(f"Expected decode verification on skip, got rc={decode_skip_result.returncode}\nSTDOUT:\n{decode_skip_result.stdout}\nSTDERR:\n{decode_skip_result.stderr}")
    if "1 decoder verified" not in decode_skip_result.stdout:
        raise SystemExit(f"Expected decode verification count on skip, got {decode_skip_result.stdout!r}")

    failing_decoder = root / "failing-decoder"
    failing_decoder.write_text(
        "#!/usr/bin/env python3\n"
        "import sys\n"
        "print('decoder rejected fixture', file=sys.stderr)\n"
        "raise SystemExit(7)\n",
        encoding="utf-8",
    )
    failing_decoder.chmod(0o755)
    failing_decode_manifest = deepcopy(decode_stamped)
    failing_decode_manifest["items"][1]["conversion"]["decode_verification"] = {
        "tool": sys.executable,
        "command": [sys.executable, str(failing_decoder), "{output}"],
    }
    failing_decode_path = root / "extended-formats-failing-decode.manifest.json"
    failing_decode_path.write_text(json.dumps(failing_decode_manifest, indent=2) + "\n", encoding="utf-8")
    failing_output_path = corpus_dir / "derived" / "output.bin"
    failing_output_path.unlink(missing_ok=True)
    failing_decode_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(failing_decode_path),
            "--corpus-root",
            str(corpus_root),
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if failing_decode_result.returncode == 0 or "decoder verification failed" not in failing_decode_result.stderr:
        raise SystemExit(f"Expected failing decode verification to fail materialization, got rc={failing_decode_result.returncode}\nSTDERR:\n{failing_decode_result.stderr}")
    if failing_output_path.exists():
        raise SystemExit("Failing decode verification unexpectedly replaced final output")

    bad_decode_manifest = deepcopy(decode_manifest)
    bad_decode_manifest["items"][1]["conversion"]["decode_verification"]["command"] = ["sh", "-c", "cat {output}"]
    bad_decode_manifest["items"][1]["conversion"]["decode_verification"]["tool"] = "sh"
    bad_decode_manifest_path = root / "extended-formats-bad-decode.manifest.json"
    bad_decode_manifest_path.write_text(json.dumps(bad_decode_manifest, indent=2) + "\n", encoding="utf-8")
    bad_decode_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(bad_decode_manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if bad_decode_result.returncode == 0 or "shell interpreter" not in bad_decode_result.stderr:
        raise SystemExit(f"Expected decode verification shell interpreter rejection, got rc={bad_decode_result.returncode}\nSTDERR:\n{bad_decode_result.stderr}")

    missing_output_decode = deepcopy(decode_manifest)
    missing_output_decode["items"][1]["conversion"]["decode_verification"]["command"] = [str(fake_tool)]
    missing_output_decode_path = root / "extended-formats-missing-output-decode.manifest.json"
    missing_output_decode_path.write_text(json.dumps(missing_output_decode, indent=2) + "\n", encoding="utf-8")
    missing_output_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(missing_output_decode_path),
            "--corpus-root",
            str(corpus_root),
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if missing_output_result.returncode == 0 or "decode_verification.command must include an {output} placeholder" not in missing_output_result.stderr:
        raise SystemExit(f"Expected decode verification missing output placeholder rejection, got rc={missing_output_result.returncode}\nSTDERR:\n{missing_output_result.stderr}")

    def webp_chunk(chunk_id, payload):
        return chunk_id + len(payload).to_bytes(4, "little") + payload + (b"\x00" if len(payload) % 2 else b"")

    def webp_chunk_with_padding(chunk_id, payload, padding):
        return chunk_id + len(payload).to_bytes(4, "little") + payload + padding

    def webp_riff(*chunks):
        payload = b"WEBP" + b"".join(chunks)
        return b"RIFF" + len(payload).to_bytes(4, "little") + payload

    def vp8x_payload(flags):
        return bytes([flags, 0, 0, 0, 1, 0, 0, 1, 0, 0])

    structurally_still_webp = webp_riff(
        webp_chunk(b"VP8X", vp8x_payload(0x00)),
        webp_chunk(b"VP8 ", b"still-frame"),
    )
    structurally_animated_webp = webp_riff(
        webp_chunk(b"VP8X", vp8x_payload(0x02)),
        webp_chunk(b"ANIM", b"\x00\x00\x00\x00\x00\x00"),
        webp_chunk(b"ANMF", b"\x00" * 16 + b"frame-one"),
        webp_chunk(b"ANMF", b"\x00" * 16 + b"frame-two"),
    )
    missing_vp8x_animation_flag_webp = webp_riff(
        webp_chunk(b"VP8X", vp8x_payload(0x00)),
        webp_chunk(b"ANIM", b"\x00\x00\x00\x00\x00\x00"),
        webp_chunk(b"ANMF", b"\x00" * 16 + b"frame-one"),
        webp_chunk(b"ANMF", b"\x00" * 16 + b"frame-two"),
    )
    missing_final_padding_webp = webp_riff(
        webp_chunk(b"VP8X", vp8x_payload(0x02)),
        webp_chunk(b"ANIM", b"\x00\x00\x00\x00\x00\x00"),
        webp_chunk(b"ANMF", b"\x00" * 16 + b"frame-one"),
        b"ANMF" + (25).to_bytes(4, "little") + (b"\x00" * 16 + b"odd-frame"),
    )
    nonzero_padding_webp = webp_riff(
        webp_chunk(b"VP8X", vp8x_payload(0x02)),
        webp_chunk(b"ANIM", b"\x00\x00\x00\x00\x00\x00"),
        webp_chunk(b"ANMF", b"\x00" * 16 + b"frame-one"),
        webp_chunk_with_padding(b"ANMF", b"\x00" * 16 + b"odd-frame", b"\x01"),
    )
    oversized_vp8x_webp = webp_riff(
        webp_chunk(b"VP8X", vp8x_payload(0x02) + b"\x00\x00"),
        webp_chunk(b"ANIM", b"\x00\x00\x00\x00\x00\x00"),
        webp_chunk(b"ANMF", b"\x00" * 16 + b"frame-one"),
        webp_chunk(b"ANMF", b"\x00" * 16 + b"frame-two"),
    )
    underreported_riff_size_webp = structurally_animated_webp + b"extra"
    missing_anim_chunk_webp = webp_riff(
        webp_chunk(b"VP8X", vp8x_payload(0x02)),
        webp_chunk(b"ANMF", b"\x00" * 16 + b"frame-one"),
        webp_chunk(b"ANMF", b"\x00" * 16 + b"frame-two"),
    )
    single_frame_animated_webp = webp_riff(
        webp_chunk(b"VP8X", vp8x_payload(0x02)),
        webp_chunk(b"ANIM", b"\x00\x00\x00\x00\x00\x00"),
        webp_chunk(b"ANMF", b"\x00" * 16 + b"frame-one"),
    )

    structural_verification = {
        "type": "webp_animation_structure",
        "tool": "minnex-webp-riff-parser",
        "min_anmf_frames": 2,
        "requires_vp8x_animation_flag": True,
        "requires_anim_chunk": True,
    }
    structural_verification_object = materializer.StructuralVerification(
        verification_type="webp_animation_structure",
        tool="minnex-webp-riff-parser",
        min_anmf_frames=2,
        requires_vp8x_animation_flag=True,
        requires_anim_chunk=True,
    )

    def assert_webp_structure_rejected(name, payload, expected_error):
        path = root / f"{name}.webp"
        path.write_bytes(payload)
        try:
            materializer.verify_webp_animation_structure(path, structural_verification_object)
        except ValueError as exc:
            if expected_error not in str(exc):
                raise SystemExit(f"Expected {name} WebP rejection to mention {expected_error!r}, got {exc}") from exc
        else:
            raise SystemExit(f"WebP structural verifier accepted invalid {name} fixture")

    assert_webp_structure_rejected("missing-anim-chunk", missing_anim_chunk_webp, "ANIM chunk")
    assert_webp_structure_rejected("missing-vp8x-animation-flag", missing_vp8x_animation_flag_webp, "VP8X animation flag")
    assert_webp_structure_rejected("single-anmf-frame", single_frame_animated_webp, "at least 2 ANMF frames")
    assert_webp_structure_rejected("missing-final-padding", missing_final_padding_webp, "missing required padding byte")
    assert_webp_structure_rejected("nonzero-padding", nonzero_padding_webp, "non-zero padding byte")
    assert_webp_structure_rejected("oversized-vp8x", oversized_vp8x_webp, "exactly 10 bytes")
    assert_webp_structure_rejected("underreported-riff-size", underreported_riff_size_webp, "does not match file size")

    still_webp_converter = root / "still-webp-converter"
    still_webp_converter.write_text(
        "#!/usr/bin/env python3\n"
        "from pathlib import Path\n"
        "import sys\n"
        "if len(sys.argv) > 1 and sys.argv[1] == '--version':\n"
        "    print('still-webp-converter 1.0.0')\n"
        "    raise SystemExit(0)\n"
        f"Path(sys.argv[2]).write_bytes(bytes.fromhex({structurally_still_webp.hex()!r}))\n",
        encoding="utf-8",
    )
    still_webp_converter.chmod(0o755)

    animated_webp_converter = root / "animated-webp-converter"
    animated_webp_converter.write_text(
        "#!/usr/bin/env python3\n"
        "from pathlib import Path\n"
        "import sys\n"
        "if len(sys.argv) > 1 and sys.argv[1] == '--version':\n"
        "    print('animated-webp-converter 1.0.0')\n"
        "    raise SystemExit(0)\n"
        f"Path(sys.argv[2]).write_bytes(bytes.fromhex({structurally_animated_webp.hex()!r}))\n",
        encoding="utf-8",
    )
    animated_webp_converter.chmod(0o755)

    webp_manifest = deepcopy(manifest)
    webp_manifest["items"][1]["id"] = "derived_webp_animated_validation"
    webp_manifest["items"][1]["relative_path"] = "derived/animated-output.webp"
    webp_manifest["items"][1]["kind"] = "animated_image"
    webp_manifest["items"][1]["format"] = "webp"
    webp_manifest["items"][1].pop("sha256", None)
    webp_manifest["items"][1].pop("byte_size", None)
    webp_manifest["items"][1]["conversion"] = {
        "reason": "validate WebP animation structural verification",
        "tool": sys.executable,
        "command": [sys.executable, str(still_webp_converter), "{source}", "{output}"],
        "requires_network": False,
        "decode_verification": {
            "tool": sys.executable,
            "command": [sys.executable, str(fake_decoder), "{output}"],
        },
        "structural_verification": structural_verification,
    }
    webp_manifest_path = root / "extended-formats-webp-animation.manifest.json"
    webp_manifest_path.write_text(json.dumps(webp_manifest, indent=2) + "\n", encoding="utf-8")
    missing_structural_manifest = deepcopy(webp_manifest)
    missing_structural_manifest["items"][1]["conversion"].pop("structural_verification", None)
    webp_manifest_path.write_text(json.dumps(missing_structural_manifest, indent=2) + "\n", encoding="utf-8")
    missing_structural_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(webp_manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if missing_structural_result.returncode == 0 or "structural_verification is required for derived animated WebP output" not in missing_structural_result.stderr:
        raise SystemExit(f"Expected derived animated WebP manifest to require structural_verification, got rc={missing_structural_result.returncode}\nSTDERR:\n{missing_structural_result.stderr}")

    unavailable_missing_structural_manifest = deepcopy(missing_structural_manifest)
    unavailable_missing_structural_manifest["items"][1]["conversion"] = {
        "available": False,
        "unavailable_reason": "synthetic animated WebP converter unavailable",
    }
    webp_manifest_path.write_text(json.dumps(unavailable_missing_structural_manifest, indent=2) + "\n", encoding="utf-8")
    unavailable_missing_structural_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(webp_manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if unavailable_missing_structural_result.returncode == 0 or "structural_verification is required for derived animated WebP output" not in unavailable_missing_structural_result.stderr:
        raise SystemExit(f"Expected unavailable derived animated WebP manifest to require structural_verification, got rc={unavailable_missing_structural_result.returncode}\nSTDERR:\n{unavailable_missing_structural_result.stderr}")

    invalid_structural_type_manifest = deepcopy(webp_manifest)
    invalid_structural_type_manifest["items"][1]["conversion"]["structural_verification"]["type"] = "decode_only"
    webp_manifest_path.write_text(json.dumps(invalid_structural_type_manifest, indent=2) + "\n", encoding="utf-8")
    invalid_structural_type_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(webp_manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if invalid_structural_type_result.returncode == 0 or "structural_verification.type" not in invalid_structural_type_result.stderr:
        raise SystemExit(f"Expected derived animated WebP manifest to enforce structural_verification.type, got rc={invalid_structural_type_result.returncode}\nSTDERR:\n{invalid_structural_type_result.stderr}")

    invalid_structural_tool_manifest = deepcopy(webp_manifest)
    invalid_structural_tool_manifest["items"][1]["conversion"]["structural_verification"]["tool"] = "webpmux"
    webp_manifest_path.write_text(json.dumps(invalid_structural_tool_manifest, indent=2) + "\n", encoding="utf-8")
    invalid_structural_tool_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(webp_manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if invalid_structural_tool_result.returncode == 0 or "structural_verification.tool" not in invalid_structural_tool_result.stderr:
        raise SystemExit(f"Expected derived animated WebP manifest to enforce structural_verification.tool, got rc={invalid_structural_tool_result.returncode}\nSTDERR:\n{invalid_structural_tool_result.stderr}")

    webp_manifest_path.write_text(json.dumps(webp_manifest, indent=2) + "\n", encoding="utf-8")
    still_webp_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(webp_manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--update-manifest",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if still_webp_result.returncode == 0 or "structural verification failed" not in still_webp_result.stderr:
        raise SystemExit(f"Expected still WebP conversion to fail structural verification, got rc={still_webp_result.returncode}\nSTDERR:\n{still_webp_result.stderr}")
    animated_output_path = corpus_dir / "derived" / "animated-output.webp"
    if animated_output_path.exists():
        raise SystemExit("Failing WebP structural verification unexpectedly replaced final output")

    webp_manifest["items"][1]["conversion"]["tool"] = sys.executable
    webp_manifest["items"][1]["conversion"]["command"] = [sys.executable, str(animated_webp_converter), "{source}", "{output}"]
    webp_manifest_path.write_text(json.dumps(webp_manifest, indent=2) + "\n", encoding="utf-8")
    animated_webp_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(webp_manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--update-manifest",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if animated_webp_result.returncode != 0 or "1 structural verified" not in animated_webp_result.stdout:
        raise SystemExit(f"Expected animated WebP structural verification to pass, got rc={animated_webp_result.returncode}\nSTDOUT:\n{animated_webp_result.stdout}\nSTDERR:\n{animated_webp_result.stderr}")

    animated_webp_skip_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(webp_manifest_path),
            "--corpus-root",
            str(corpus_root),
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if (
        animated_webp_skip_result.returncode != 0
        or "1 already valid" not in animated_webp_skip_result.stdout
        or "1 structural verified" not in animated_webp_skip_result.stdout
    ):
        raise SystemExit(f"Expected animated WebP skip-path structural verification summary, got rc={animated_webp_skip_result.returncode}\nSTDOUT:\n{animated_webp_skip_result.stdout}\nSTDERR:\n{animated_webp_skip_result.stderr}")

    pinned_still_manifest = deepcopy(webp_manifest)
    pinned_still_manifest["items"][1]["sha256"] = hashlib.sha256(structurally_still_webp).hexdigest()
    pinned_still_manifest["items"][1]["byte_size"] = len(structurally_still_webp)
    pinned_still_manifest["items"][1]["conversion"]["tool_version"] = "still-webp-converter 1.0.0"
    pinned_still_manifest["items"][1]["conversion"]["tool"] = sys.executable
    pinned_still_manifest["items"][1]["conversion"]["command"] = [sys.executable, str(still_webp_converter), "{source}", "{output}"]
    webp_manifest_path.write_text(json.dumps(pinned_still_manifest, indent=2) + "\n", encoding="utf-8")
    animated_output_path.write_bytes(structurally_still_webp)
    pinned_still_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(webp_manifest_path),
            "--corpus-root",
            str(corpus_root),
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if pinned_still_result.returncode == 0 or "structural verification failed" not in pinned_still_result.stderr:
        raise SystemExit(f"Expected pinned still WebP skip to fail structural verification, got rc={pinned_still_result.returncode}\nSTDERR:\n{pinned_still_result.stderr}")

with tempfile.TemporaryDirectory() as temp_dir:
    root = Path(temp_dir)
    corpus_root = root / "corpora"
    corpus_dir = corpus_root / "extended-formats"
    source_path = corpus_dir / "sources" / "quicktime-validation-source.mp4"
    source_path.parent.mkdir(parents=True)

    if shutil.which("ffmpeg") is None or shutil.which("ffprobe") is None:
        raise SystemExit("ffmpeg and ffprobe are required for QuickTime/MP4 recipe materialization validation")

    stable_env = os.environ.copy()
    stable_env.update({"LC_ALL": "C", "TZ": "UTC"})
    source_result = subprocess.run(
        [
            "ffmpeg",
            "-nostdin",
            "-y",
            "-f",
            "lavfi",
            "-i",
            "testsrc2=size=160x90:rate=5",
            "-f",
            "lavfi",
            "-i",
            "anullsrc=channel_layout=stereo:sample_rate=44100",
            "-frames:v",
            "5",
            "-shortest",
            "-c:v",
            "libx264",
            "-preset",
            "ultrafast",
            "-pix_fmt",
            "yuv420p",
            "-c:a",
            "aac",
            "-f",
            "mp4",
            str(source_path),
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=stable_env,
    )
    if source_result.returncode != 0:
        raise SystemExit(f"Unable to generate QuickTime/MP4 validation source:\nSTDOUT:\n{source_result.stdout}\nSTDERR:\n{source_result.stderr}")

    source_probe_result = subprocess.run(
        [
            "ffprobe",
            "-v",
            "error",
            "-print_format",
            "json",
            "-show_streams",
            str(source_path),
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=stable_env,
    )
    if source_probe_result.returncode != 0:
        raise SystemExit(f"ffprobe failed for QuickTime/MP4 validation source:\nSTDOUT:\n{source_probe_result.stdout}\nSTDERR:\n{source_probe_result.stderr}")
    source_probe = json.loads(source_probe_result.stdout)
    source_video_streams = [stream for stream in source_probe.get("streams", []) if stream.get("codec_type") == "video"]
    source_audio_streams = [stream for stream in source_probe.get("streams", []) if stream.get("codec_type") == "audio"]
    if len(source_video_streams) != 1:
        raise SystemExit(f"Expected validation source to contain one video stream, got {source_video_streams!r}")
    if len(source_audio_streams) != 1:
        raise SystemExit(f"Expected validation source to contain one audio stream before recipe audio stripping, got {source_audio_streams!r}")

    source_sha256 = materializer.sha256_file(source_path)
    source_byte_size = source_path.stat().st_size
    recipe_catalog = json.loads(Path("testdata/derived-recipes.json").read_text(encoding="utf-8"))
    recipes = recipe_catalog.get("recipes", {})
    expected_brands = {
        "mp4": {b"isom", b"mp42"},
        "m4v": {b"M4V "},
        "mov": {b"qt  "},
        "qt": {b"qt  "},
    }
    quicktime_items = [
        {
            "id": "validation_quicktime_source",
            "relative_path": "sources/quicktime-validation-source.mp4",
            "media_class": "native_real",
            "kind": "video",
            "format": "mp4",
            "sha256": source_sha256,
            "byte_size": source_byte_size,
        }
    ]
    for format_name in expected_brands:
        recipe = recipes.get(format_name)
        if not isinstance(recipe, dict):
            raise SystemExit(f"Missing QuickTime/MP4 recipe for {format_name!r}")
        conversion = deepcopy(recipe.get("conversion", {}))
        conversion["decode_verification"] = deepcopy(recipe.get("decode_verification"))
        quicktime_items.append(
            {
                "id": f"validation_{format_name}_transcode",
                "relative_path": f"derived/quicktime-validation.{format_name}",
                "media_class": "derived_real",
                "kind": "video",
                "format": format_name,
                "required": True,
                "derived_from": {
                    "item_id": "validation_quicktime_source",
                    "relative_path": "sources/quicktime-validation-source.mp4",
                    "sha256": source_sha256,
                },
                "conversion": conversion,
            }
        )

    quicktime_manifest_path = root / "extended-formats-quicktime.manifest.json"
    quicktime_manifest = {
        "schema_version": 1,
        "corpus_id": "extended-formats",
        "items": quicktime_items,
    }
    quicktime_manifest_path.write_text(json.dumps(quicktime_manifest, indent=2) + "\n", encoding="utf-8")

    quicktime_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(quicktime_manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--update-manifest",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if quicktime_result.returncode != 0:
        raise SystemExit(f"QuickTime/MP4 recipe materialization failed:\nSTDOUT:\n{quicktime_result.stdout}\nSTDERR:\n{quicktime_result.stderr}")
    if "4 materialized" not in quicktime_result.stdout or "4 decoder verified" not in quicktime_result.stdout:
        raise SystemExit(f"Expected four QuickTime/MP4 outputs and decoder probes, got {quicktime_result.stdout!r}")

    quicktime_stamped = json.loads(quicktime_manifest_path.read_text(encoding="utf-8"))
    _, quicktime_errors = materializer.validate_manifest(quicktime_stamped, "extended-formats")
    if quicktime_errors:
        raise SystemExit(f"Expected stamped QuickTime/MP4 manifest to pass strict validation, got {quicktime_errors!r}")
    stamped_by_format = {item["format"]: item for item in quicktime_stamped["items"] if item.get("media_class") == "derived_real"}
    for format_name, allowed_brands in expected_brands.items():
        item = stamped_by_format.get(format_name)
        if item is None:
            raise SystemExit(f"Stamped manifest missing {format_name!r} derived output")
        output_path = corpus_dir / item["relative_path"]
        if materializer.sha256_file(output_path) != item.get("sha256"):
            raise SystemExit(f"Stamped SHA-256 does not match materialized {format_name} output")
        if output_path.stat().st_size != item.get("byte_size") or output_path.stat().st_size <= 0:
            raise SystemExit(f"Stamped byte size does not match materialized {format_name} output")
        signature = output_path.read_bytes()[:12]
        if signature[4:8] != b"ftyp" or signature[8:12] not in allowed_brands:
            raise SystemExit(f"Expected {format_name} ftyp brand {sorted(allowed_brands)!r}, got {signature[4:12]!r}")

        probe_result = subprocess.run(
            [
                "ffprobe",
                "-v",
                "error",
                "-print_format",
                "json",
                "-show_format",
                "-show_streams",
                str(output_path),
            ],
            check=False,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            env=stable_env,
        )
        if probe_result.returncode != 0:
            raise SystemExit(f"ffprobe failed for {format_name} output:\nSTDOUT:\n{probe_result.stdout}\nSTDERR:\n{probe_result.stderr}")
        probe = json.loads(probe_result.stdout)
        format_info = probe.get("format", {})
        format_name_field = format_info.get("format_name", "")
        if "mov" not in format_name_field or "mp4" not in format_name_field:
            raise SystemExit(f"Expected ffprobe QuickTime/MP4 demuxer for {format_name}, got {format_name_field!r}")
        major_brand = format_info.get("tags", {}).get("major_brand", "").encode("ascii")
        if major_brand not in allowed_brands:
            raise SystemExit(f"Expected ffprobe major_brand {sorted(allowed_brands)!r} for {format_name}, got {major_brand!r}")
        video_streams = [stream for stream in probe.get("streams", []) if stream.get("codec_type") == "video"]
        if len(video_streams) != 1 or video_streams[0].get("codec_name") != "h264":
            raise SystemExit(f"Expected one H.264 video stream for {format_name}, got {video_streams!r}")
        audio_streams = [stream for stream in probe.get("streams", []) if stream.get("codec_type") == "audio"]
        if audio_streams:
            raise SystemExit(f"Expected {format_name} recipe to strip source audio, got {audio_streams!r}")

    quicktime_skip_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(quicktime_manifest_path),
            "--corpus-root",
            str(corpus_root),
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if quicktime_skip_result.returncode != 0:
        raise SystemExit(f"QuickTime/MP4 strict materialization recheck failed:\nSTDOUT:\n{quicktime_skip_result.stdout}\nSTDERR:\n{quicktime_skip_result.stderr}")
    if "4 already valid" not in quicktime_skip_result.stdout or "4 decoder verified" not in quicktime_skip_result.stdout:
        raise SystemExit(f"Expected strict recheck to verify four skipped QuickTime/MP4 outputs, got {quicktime_skip_result.stdout!r}")

    legacy_specs = {
        "avi": {
            "format_name": "avi",
            "codec_name": "mpeg4",
            "codec_tag_string": "FMP4",
            "magic": lambda data: data[:4] == b"RIFF" and data[8:12] == b"AVI ",
            "magic_label": "RIFF/AVI header",
        },
        "mpg": {
            "format_name": "mpeg",
            "codec_name": "mpeg2video",
            "codec_tag_string": None,
            "magic": lambda data: data[:4] == b"\x00\x00\x01\xba",
            "magic_label": "MPEG Program Stream pack header",
        },
        "wmv": {
            "format_name": "asf",
            "codec_name": "msmpeg4v3",
            "codec_tag_string": "MP43",
            "magic": lambda data: data[:16] == bytes.fromhex("3026b2758e66cf11a6d900aa0062ce6c"),
            "magic_label": "ASF header GUID",
        },
        "asf": {
            "format_name": "asf",
            "codec_name": "msmpeg4v3",
            "codec_tag_string": "MP43",
            "magic": lambda data: data[:16] == bytes.fromhex("3026b2758e66cf11a6d900aa0062ce6c"),
            "magic_label": "ASF header GUID",
        },
    }
    legacy_items = [
        {
            "id": "validation_legacy_source",
            "relative_path": "sources/quicktime-validation-source.mp4",
            "media_class": "native_real",
            "kind": "video",
            "format": "mp4",
            "sha256": source_sha256,
            "byte_size": source_byte_size,
        }
    ]
    for format_name in legacy_specs:
        recipe = recipes.get(format_name)
        if not isinstance(recipe, dict):
            raise SystemExit(f"Missing legacy video recipe for {format_name!r}")
        conversion = deepcopy(recipe.get("conversion", {}))
        conversion["decode_verification"] = deepcopy(recipe.get("decode_verification"))
        legacy_items.append(
            {
                "id": f"validation_{format_name}_transcode",
                "relative_path": f"derived/legacy-validation.{format_name}",
                "media_class": "derived_real",
                "kind": "video",
                "format": format_name,
                "required": True,
                "derived_from": {
                    "item_id": "validation_legacy_source",
                    "relative_path": "sources/quicktime-validation-source.mp4",
                    "sha256": source_sha256,
                },
                "conversion": conversion,
            }
        )

    legacy_manifest_path = root / "extended-formats-legacy-video.manifest.json"
    legacy_manifest = {
        "schema_version": 1,
        "corpus_id": "extended-formats",
        "items": legacy_items,
    }
    legacy_manifest_path.write_text(json.dumps(legacy_manifest, indent=2) + "\n", encoding="utf-8")

    legacy_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(legacy_manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--update-manifest",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if legacy_result.returncode != 0:
        raise SystemExit(f"Legacy video recipe materialization failed:\nSTDOUT:\n{legacy_result.stdout}\nSTDERR:\n{legacy_result.stderr}")
    if "4 materialized" not in legacy_result.stdout or "4 decoder verified" not in legacy_result.stdout:
        raise SystemExit(f"Expected four legacy video outputs and decoder probes, got {legacy_result.stdout!r}")

    legacy_stamped = json.loads(legacy_manifest_path.read_text(encoding="utf-8"))
    _, legacy_errors = materializer.validate_manifest(legacy_stamped, "extended-formats")
    if legacy_errors:
        raise SystemExit(f"Expected stamped legacy-video manifest to pass strict validation, got {legacy_errors!r}")
    stamped_legacy_by_format = {item["format"]: item for item in legacy_stamped["items"] if item.get("media_class") == "derived_real"}
    for format_name, spec in legacy_specs.items():
        item = stamped_legacy_by_format.get(format_name)
        if item is None:
            raise SystemExit(f"Stamped manifest missing {format_name!r} derived output")
        output_path = corpus_dir / item["relative_path"]
        output_bytes = output_path.read_bytes()
        if materializer.sha256_file(output_path) != item.get("sha256"):
            raise SystemExit(f"Stamped SHA-256 does not match materialized {format_name} output")
        if output_path.stat().st_size != item.get("byte_size") or output_path.stat().st_size <= 0:
            raise SystemExit(f"Stamped byte size does not match materialized {format_name} output")
        if not spec["magic"](output_bytes):
            raise SystemExit(f"Expected {format_name} {spec['magic_label']}, got {output_bytes[:16].hex()}")

        probe_result = subprocess.run(
            [
                "ffprobe",
                "-v",
                "error",
                "-print_format",
                "json",
                "-show_format",
                "-show_streams",
                str(output_path),
            ],
            check=False,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            env=stable_env,
        )
        if probe_result.returncode != 0:
            raise SystemExit(f"ffprobe failed for {format_name} output:\nSTDOUT:\n{probe_result.stdout}\nSTDERR:\n{probe_result.stderr}")
        probe = json.loads(probe_result.stdout)
        format_info = probe.get("format", {})
        format_name_field = format_info.get("format_name", "")
        if format_name_field != spec["format_name"]:
            raise SystemExit(f"Expected ffprobe format {spec['format_name']!r} for {format_name}, got {format_name_field!r}")
        video_streams = [stream for stream in probe.get("streams", []) if stream.get("codec_type") == "video"]
        if len(video_streams) != 1 or video_streams[0].get("codec_name") != spec["codec_name"]:
            raise SystemExit(f"Expected one {spec['codec_name']} video stream for {format_name}, got {video_streams!r}")
        if spec["codec_tag_string"] is not None and video_streams[0].get("codec_tag_string") != spec["codec_tag_string"]:
            raise SystemExit(f"Expected codec tag {spec['codec_tag_string']} for {format_name}, got {video_streams[0].get('codec_tag_string')!r}")
        audio_streams = [stream for stream in probe.get("streams", []) if stream.get("codec_type") == "audio"]
        if audio_streams:
            raise SystemExit(f"Expected {format_name} recipe to strip source audio, got {audio_streams!r}")

    legacy_skip_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "extended-formats",
            "--manifest",
            str(legacy_manifest_path),
            "--corpus-root",
            str(corpus_root),
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    if legacy_skip_result.returncode != 0:
        raise SystemExit(f"Legacy video strict materialization recheck failed:\nSTDOUT:\n{legacy_skip_result.stdout}\nSTDERR:\n{legacy_skip_result.stderr}")
    if "4 already valid" not in legacy_skip_result.stdout or "4 decoder verified" not in legacy_skip_result.stdout:
        raise SystemExit(f"Expected strict recheck to verify four skipped legacy video outputs, got {legacy_skip_result.stdout!r}")
PY

python3 - <<'PY'
import hashlib
import importlib.util
import json
import os
import subprocess
import sys
import tempfile
from copy import deepcopy
from pathlib import Path

sys.path.insert(0, str(Path("scripts/testdata").resolve()))
refresh_path = Path("scripts/testdata/refresh-fixtures.py")
spec = importlib.util.spec_from_file_location("refresh_fixtures", refresh_path)
if spec is None or spec.loader is None:
    raise SystemExit(f"Unable to import {refresh_path}")
refresh = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = refresh
spec.loader.exec_module(refresh)

if f"{refresh.xxh64_bytes(b''):016x}" != "ef46db3751d8e999":
    raise SystemExit("xxHash64 empty-string test vector mismatch")
if f"{refresh.xxh64_bytes(b'hello'):016x}" != "26c7827d889f6da3":
    raise SystemExit("xxHash64 hello test vector mismatch")
chunked_xxh64 = refresh.Xxh64State()
for chunk in (b"he", b"ll", b"o"):
    chunked_xxh64.update(chunk)
if f"{chunked_xxh64.intdigest():016x}" != "26c7827d889f6da3":
    raise SystemExit("xxHash64 chunked hello test vector mismatch")

decode_expectations = {
    ("image", "jpg"): ("libvips-still", "source_decode"),
    ("image", "heic"): ("ffmpeg-heif", "source_decode"),
    ("image", "dng"): ("raw-preview", "embedded_preview"),
    ("image", "psd"): ("image-prep", "rendered_proxy"),
    ("video", "mov"): ("ffmpeg-keyframe", "video_keyframe"),
}
for (item_kind, item_format), expected_decode in decode_expectations.items():
    item = refresh.ManifestItem(
        index=0,
        item_id=f"fixture_{item_kind}_{item_format}",
        relative_path=f"fixture.{item_format}",
        sha256="0" * 64,
        byte_size=1,
        kind=item_kind,
        format=item_format,
    )
    if refresh.fingerprint_decode_expectation(item) != expected_decode:
        raise SystemExit(
            f"Unexpected fingerprint decode expectation for {item_kind}/{item_format}: "
            f"{refresh.fingerprint_decode_expectation(item)!r}"
        )

with tempfile.TemporaryDirectory() as temp_dir:
    root = Path(temp_dir)
    hash_vector_path = root / "xxh64-vector.bin"
    hash_vector_path.write_bytes(b"hello")
    vector_sha256, vector_size, vector_xxh64 = refresh.file_content_hashes(hash_vector_path)
    if vector_sha256 != hashlib.sha256(b"hello").hexdigest() or vector_size != 5 or f"{vector_xxh64:016x}" != "26c7827d889f6da3":
        raise SystemExit("file_content_hashes hello test vector mismatch")
    corpus_root = root / "corpora"
    corpus_dir = corpus_root / "standard"
    fixture_root = root / "fixtures"
    expected_root = root / "expected"
    bin_dir = root / "bin"
    empty_path = root / "empty-path"
    bin_dir.mkdir()
    empty_path.mkdir()
    image_path = corpus_dir / "photos" / "image.jpg"
    video_path = corpus_dir / "videos" / "clip.webm"
    image_path.parent.mkdir(parents=True)
    video_path.parent.mkdir(parents=True)
    image_bytes = b"real image bytes\n"
    video_bytes = b"real video bytes\n"
    image_path.write_bytes(image_bytes)
    video_path.write_bytes(video_bytes)
    image_sha256 = hashlib.sha256(image_bytes).hexdigest()
    video_sha256 = hashlib.sha256(video_bytes).hexdigest()

    def write_fake_tool(name: str, source: str) -> Path:
        path = bin_dir / name
        path.write_text(source, encoding="utf-8")
        path.chmod(0o755)
        if sys.platform == "win32":
            wrapper_path = bin_dir / f"{name}.cmd"
            wrapper_path.write_text(f'@echo off\r\n"{sys.executable}" "%~dp0{name}" %*\r\n', encoding="utf-8")
        return path

    fake_exiftool = bin_dir / "exiftool"
    fake_exiftool = write_fake_tool(
        "exiftool",
        "#!/usr/bin/env python3\n"
        "import json\n"
        "import os\n"
        "import sys\n"
        "if sys.argv[1:] == ['-ver']:\n"
        "    print(os.environ.get('FAKE_EXIFTOOL_VERSION', '12.34'))\n"
        "    raise SystemExit(0)\n"
        "print(json.dumps([{'SourceFile': sys.argv[-1], 'File:FileCreateDate': '2026:01:02 03:04:05+00:00', 'EXIF:Make': 'FakeCam'}]))\n",
    )

    fake_ffprobe = bin_dir / "ffprobe"
    fake_ffprobe = write_fake_tool(
        "ffprobe",
        "#!/usr/bin/env python3\n"
        "import json\n"
        "import sys\n"
        "if sys.argv[1:] == ['-version']:\n"
        "    print('ffprobe version 6.0.1 Copyright fake')\n"
        "    raise SystemExit(0)\n"
        "print(json.dumps({'format': {'filename': sys.argv[-1]}, 'streams': [{'codec_type': 'video'}]}))\n",
    )

    fake_ffmpeg = bin_dir / "ffmpeg"
    fake_ffmpeg = write_fake_tool(
        "ffmpeg",
        "#!/usr/bin/env python3\n"
        "import sys\n"
        "if sys.argv[1:] == ['-version']:\n"
        "    print('ffmpeg version 8.0.0 Copyright fake')\n"
        "    raise SystemExit(0)\n"
        "sys.stdout.buffer.write(b'fake-png-frame')\n",
    )

    fake_magick = bin_dir / "magick"
    fake_magick = write_fake_tool(
        "magick",
        "#!/usr/bin/env python3\n"
        "import re\n"
        "import sys\n"
        "if sys.argv[1:] == ['-version']:\n"
        "    print('Version: ImageMagick 7.1.1-0 Q16-HDRI fake')\n"
        "    raise SystemExit(0)\n"
        "if '-format' in sys.argv and '%w %h' in sys.argv:\n"
        "    print('8 8')\n"
        "    raise SystemExit(0)\n"
        "if sys.argv[-1] == 'gray:-':\n"
        "    resize = next(arg for arg in sys.argv if re.fullmatch(r'\\d+x\\d+!', arg))\n"
        "    width, height = [int(part) for part in resize[:-1].split('x')]\n"
        "    sys.stdout.buffer.write(bytes((index % 251 for index in range(width * height))))\n"
        "    raise SystemExit(0)\n"
        "print('Image:')\n"
        "print('  Filename: ' + sys.argv[-1])\n",
    )

    manifest = {
        "schema_version": 1,
        "corpus_id": "standard",
        "items": [
            {
                "id": "std_img_0001",
                "relative_path": "photos/image.jpg",
                "media_class": "native_real",
                "kind": "image",
                "format": "jpg",
                "sha256": image_sha256,
                "byte_size": len(image_bytes),
            },
            {
                "id": "std_vid_0001",
                "relative_path": "videos/clip.webm",
                "media_class": "native_real",
                "kind": "video",
                "format": "webm",
                "sha256": video_sha256,
                "byte_size": len(video_bytes),
            },
        ],
    }
    manifest_path = root / "standard.manifest.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    selection_path = root / "fingerprint.selection.json"
    selection_path.write_text(
        json.dumps(
            {
                "schema_version": 1,
                "corpus_id": "standard",
                "family": "fingerprints",
                "item_ids": ["std_img_0001"],
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )

    bool_schema = deepcopy(manifest)
    bool_schema["schema_version"] = True
    _, bool_errors = refresh.validate_manifest(bool_schema, "standard")
    if not any("schema_version" in error for error in bool_errors):
        raise SystemExit(f"Expected boolean schema_version rejection, got {bool_errors!r}")

    float_schema = deepcopy(manifest)
    float_schema["schema_version"] = 1.0
    _, float_errors = refresh.validate_manifest(float_schema, "standard")
    if not any("schema_version" in error for error in float_errors):
        raise SystemExit(f"Expected float schema_version rejection, got {float_errors!r}")

    path_escape = deepcopy(manifest)
    path_escape["items"][0]["relative_path"] = "../escape.jpg"
    _, path_errors = refresh.validate_manifest(path_escape, "standard")
    if not any("safe relative path" in error for error in path_errors):
        raise SystemExit(f"Expected path traversal rejection, got {path_errors!r}")

    bad_item_id = deepcopy(manifest)
    bad_item_id["items"][0]["id"] = "Std Img 0001"
    _, id_errors = refresh.validate_manifest(bad_item_id, "standard")
    if not any("lowercase letters" in error for error in id_errors):
        raise SystemExit(f"Expected item id validation, got {id_errors!r}")

    env = os.environ.copy()
    env["PATH"] = str(bin_dir) + os.pathsep + env.get("PATH", "")
    selection_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--expected-root",
            str(expected_root),
            "--tool",
            "fingerprints",
            "--items-file",
            str(selection_path),
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if selection_result.returncode != 0 or "1 targets" not in selection_result.stdout:
        raise SystemExit(
            f"Expected valid fingerprint selection to pass, got rc={selection_result.returncode}\n"
            f"STDOUT:\n{selection_result.stdout}\nSTDERR:\n{selection_result.stderr}"
        )

    duplicate_selection = json.loads(selection_path.read_text(encoding="utf-8"))
    duplicate_selection["item_ids"].append("std_img_0001")
    selection_path.write_text(
        json.dumps(duplicate_selection, indent=2) + "\n", encoding="utf-8"
    )
    duplicate_selection_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--expected-root",
            str(expected_root),
            "--tool",
            "fingerprints",
            "--items-file",
            str(selection_path),
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if (
        duplicate_selection_result.returncode == 0
        or "item_ids must be unique" not in duplicate_selection_result.stderr
    ):
        raise SystemExit(
            "Expected duplicate fingerprint selection IDs to fail, "
            f"got rc={duplicate_selection_result.returncode}\n"
            f"STDERR:\n{duplicate_selection_result.stderr}"
        )
    result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "exiftool",
            "--tool",
            "ffprobe",
            "--tool",
            "image-identify",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if result.returncode != 0:
        raise SystemExit(f"Fixture refresh failed:\nSTDOUT:\n{result.stdout}\nSTDERR:\n{result.stderr}")
    if "4 targets" not in result.stdout or "4 written" not in result.stdout:
        raise SystemExit(f"Expected four fixture writes, got {result.stdout!r}")

    exif_fixture_path = fixture_root / "exiftool" / f"std_img_0001.{image_sha256}.json"
    identify_fixture_path = fixture_root / "image-identify" / f"std_img_0001.{image_sha256}.json"
    ffprobe_fixture_path = fixture_root / "ffprobe" / f"std_vid_0001.{video_sha256}.json"
    for fixture_path in (exif_fixture_path, identify_fixture_path, ffprobe_fixture_path):
        if not fixture_path.is_file():
            raise SystemExit(f"Expected fixture file to exist: {fixture_path}")

    same_root_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--expected-root",
            str(fixture_root),
            "--tool",
            "fingerprints",
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if same_root_result.returncode == 0 or "must be separate directories" not in same_root_result.stderr:
        raise SystemExit(
            f"Expected fixture/expected root equality to fail, got rc={same_root_result.returncode}\n"
            f"STDOUT:\n{same_root_result.stdout}\nSTDERR:\n{same_root_result.stderr}"
        )

    nested_root_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--expected-root",
            str(fixture_root / "expected"),
            "--tool",
            "fingerprints",
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if nested_root_result.returncode == 0 or "must not be nested" not in nested_root_result.stderr:
        raise SystemExit(
            f"Expected nested fixture/expected roots to fail, got rc={nested_root_result.returncode}\n"
            f"STDOUT:\n{nested_root_result.stdout}\nSTDERR:\n{nested_root_result.stderr}"
        )

    internal_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--expected-root",
            str(expected_root),
            "--tool",
            "fingerprints",
            "--tool",
            "thumbnails",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if internal_result.returncode != 0:
        raise SystemExit(f"Expected Minnex artifact refresh failed:\nSTDOUT:\n{internal_result.stdout}\nSTDERR:\n{internal_result.stderr}")
    if "4 targets" not in internal_result.stdout or "4 written" not in internal_result.stdout:
        raise SystemExit(f"Expected four Minnex expected artifact writes, got {internal_result.stdout!r}")

    if (fixture_root / "fingerprints").exists() or (fixture_root / "thumbnails").exists():
        raise SystemExit("Expected Minnex outputs must not be written under raw fixtures root")
    if (expected_root / "exiftool").exists() or (expected_root / "ffprobe").exists() or (expected_root / "image-identify").exists():
        raise SystemExit("Raw tool fixtures must not be written under expected output root")

    fingerprint_fixture_path = expected_root / "fingerprints" / f"std_img_0001.{image_sha256}.json"
    thumbnail_fixture_path = expected_root / "thumbnails" / f"std_img_0001.{image_sha256}.json"
    video_fingerprint_fixture_path = expected_root / "fingerprints" / f"std_vid_0001.{video_sha256}.json"
    video_thumbnail_fixture_path = expected_root / "thumbnails" / f"std_vid_0001.{video_sha256}.json"
    fingerprint_fixture = json.loads(fingerprint_fixture_path.read_text(encoding="utf-8"))
    thumbnail_fixture = json.loads(thumbnail_fixture_path.read_text(encoding="utf-8"))
    video_fingerprint_fixture = json.loads(video_fingerprint_fixture_path.read_text(encoding="utf-8"))
    video_thumbnail_fixture = json.loads(video_thumbnail_fixture_path.read_text(encoding="utf-8"))
    if fingerprint_fixture["tool_version"] != "minnex-fingerprint-expected-v2; ffmpeg=8.0.0; imagemagick=7.1.1-0":
        raise SystemExit(f"Unexpected fingerprint fixture version: {fingerprint_fixture['tool_version']!r}")
    if fingerprint_fixture["parsed_json"]["perceptual_input_artifact_class"] != "source_decode":
        raise SystemExit(f"Unexpected fingerprint artifact class: {fingerprint_fixture['parsed_json']!r}")
    if fingerprint_fixture["parsed_json"]["expected_warnings"] != []:
        raise SystemExit(f"Unexpected fingerprint warnings: {fingerprint_fixture['parsed_json']!r}")
    if fingerprint_fixture["parsed_json"]["read_evidence"]["matches_source_size"] is not True:
        raise SystemExit(f"Unexpected fingerprint read evidence: {fingerprint_fixture['parsed_json']!r}")
    if fingerprint_fixture["parsed_json"]["read_evidence"]["read_status"] != "complete":
        raise SystemExit(f"Unexpected fingerprint read status: {fingerprint_fixture['parsed_json']!r}")
    if fingerprint_fixture["parsed_json"]["decode_path"] != "libvips-still":
        raise SystemExit(f"Unexpected fingerprint decode path: {fingerprint_fixture['parsed_json']!r}")
    if len(fingerprint_fixture["parsed_json"]["hash_segments"]) != 4:
        raise SystemExit(f"Expected fingerprint hash segments, got {fingerprint_fixture['parsed_json']!r}")
    if thumbnail_fixture["tool_version"] != "minnex-thumbnail-expected-v1; ffmpeg=8.0.0; imagemagick=7.1.1-0":
        raise SystemExit(f"Unexpected thumbnail fixture version: {thumbnail_fixture['tool_version']!r}")
    thumbnail_artifact = thumbnail_fixture["parsed_json"]
    if thumbnail_artifact["thumbnail_path_template"] != "thumbnails/st/std_img_0001_{size}.jpg":
        raise SystemExit(f"Unexpected thumbnail path template: {thumbnail_artifact!r}")
    if [tier["size"] for tier in thumbnail_artifact["tiers"]] != ["small", "medium", "large"]:
        raise SystemExit(f"Unexpected thumbnail tiers: {thumbnail_artifact!r}")
    if video_fingerprint_fixture["parsed_json"]["decode_path"] != "ffmpeg-keyframe":
        raise SystemExit(f"Unexpected video fingerprint decode path: {video_fingerprint_fixture['parsed_json']!r}")
    if video_fingerprint_fixture["parsed_json"]["decode_source"] != {"fixture_backend": "ffmpeg", "seek_seconds": 1}:
        raise SystemExit(f"Unexpected video fingerprint decode source: {video_fingerprint_fixture['parsed_json']!r}")
    if video_thumbnail_fixture["parsed_json"]["decode_path"] != "ffmpeg-keyframe":
        raise SystemExit(f"Unexpected video thumbnail decode path: {video_thumbnail_fixture['parsed_json']!r}")
    if video_thumbnail_fixture["parsed_json"]["decode_source"] != {"fixture_backend": "ffmpeg", "seek_seconds": 1}:
        raise SystemExit(f"Unexpected video thumbnail decode source: {video_thumbnail_fixture['parsed_json']!r}")

    exif_fixture = json.loads(exif_fixture_path.read_text(encoding="utf-8"))
    if exif_fixture["tool"] != "exiftool" or exif_fixture["tool_version"] != "12.34":
        raise SystemExit(f"Unexpected exiftool metadata: {exif_fixture!r}")
    expected_exif_command = [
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
        "photos/image.jpg",
    ]
    if exif_fixture["command"] != expected_exif_command:
        raise SystemExit(f"Expected relative exiftool command, got {exif_fixture['command']!r}")
    if exif_fixture["source"]["sha256"] != image_sha256 or exif_fixture["source"]["item_id"] != "std_img_0001":
        raise SystemExit(f"Unexpected source metadata in exif fixture: {exif_fixture['source']!r}")
    if exif_fixture["parsed_json"] != [{"SourceFile": "photos/image.jpg", "EXIF:Make": "FakeCam"}]:
        raise SystemExit(f"Expected parsed exiftool JSON, got {exif_fixture['parsed_json']!r}")
    if "captured_at" in exif_fixture:
        raise SystemExit(f"Raw exiftool fixture must not include captured_at: {exif_fixture!r}")
    if "FileCreateDate" in exif_fixture["stdout"]:
        raise SystemExit(f"Raw exiftool stdout must strip host timestamps: {exif_fixture['stdout']!r}")

    float_fixture_schema = dict(exif_fixture)
    float_fixture_schema["schema_version"] = 1.0
    exif_fixture_path.write_text(json.dumps(float_fixture_schema, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    fixture_schema_refresh_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "exiftool",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if fixture_schema_refresh_result.returncode != 0 or "1 refreshed" not in fixture_schema_refresh_result.stdout:
        raise SystemExit(
            f"Expected float fixture schema_version to refresh, got rc={fixture_schema_refresh_result.returncode}\n"
            f"STDOUT:\n{fixture_schema_refresh_result.stdout}\nSTDERR:\n{fixture_schema_refresh_result.stderr}"
        )

    refreshed_exif_fixture = json.loads(exif_fixture_path.read_text(encoding="utf-8"))
    bool_source_byte_size = deepcopy(refreshed_exif_fixture)
    bool_source_byte_size["source"]["byte_size"] = True
    exif_fixture_path.write_text(json.dumps(bool_source_byte_size, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    fixture_byte_size_refresh_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "exiftool",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if fixture_byte_size_refresh_result.returncode != 0 or "1 refreshed" not in fixture_byte_size_refresh_result.stdout:
        raise SystemExit(
            f"Expected boolean fixture source byte_size to refresh, got rc={fixture_byte_size_refresh_result.returncode}\n"
            f"STDOUT:\n{fixture_byte_size_refresh_result.stdout}\nSTDERR:\n{fixture_byte_size_refresh_result.stderr}"
        )

    exif_fixture = json.loads(exif_fixture_path.read_text(encoding="utf-8"))

    parse_error_fixture = dict(exif_fixture)
    parse_error_fixture["parsed_json"] = None
    parse_error_fixture["parse_error"] = "invalid JSON fixture for idempotency coverage"
    exif_fixture_path.write_text(json.dumps(parse_error_fixture, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    parse_error_skip_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "exiftool",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if parse_error_skip_result.returncode != 0 or "2 skipped" not in parse_error_skip_result.stdout:
        raise SystemExit(
            f"Expected JSON parse-error fixture to remain current, got rc={parse_error_skip_result.returncode}\n"
            f"STDOUT:\n{parse_error_skip_result.stdout}\nSTDERR:\n{parse_error_skip_result.stderr}"
        )

    ffprobe_fixture = json.loads(ffprobe_fixture_path.read_text(encoding="utf-8"))
    if ffprobe_fixture["tool_version"] != "6.0.1" or ffprobe_fixture["parsed_json"]["format"]["filename"] != "videos/clip.webm":
        raise SystemExit(f"Unexpected ffprobe fixture: {ffprobe_fixture!r}")
    expected_ffprobe_command = [
        "ffprobe",
        "-v",
        "quiet",
        "-print_format",
        "json",
        "-show_format",
        "-show_streams",
        "videos/clip.webm",
    ]
    if ffprobe_fixture["command"] != expected_ffprobe_command:
        raise SystemExit(f"Expected relative ffprobe command, got {ffprobe_fixture['command']!r}")
    if ffprobe_fixture["source"]["sha256"] != video_sha256 or ffprobe_fixture["source"]["item_id"] != "std_vid_0001":
        raise SystemExit(f"Unexpected source metadata in ffprobe fixture: {ffprobe_fixture['source']!r}")

    identify_fixture = json.loads(identify_fixture_path.read_text(encoding="utf-8"))
    if identify_fixture["tool_version"] != "7.1.1-0" or identify_fixture["parsed_json"] is not None:
        raise SystemExit(f"Unexpected image-identify fixture: {identify_fixture!r}")

    skip_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "exiftool",
            "--tool",
            "ffprobe",
            "--tool",
            "image-identify",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if skip_result.returncode != 0 or "4 skipped" not in skip_result.stdout:
        raise SystemExit(f"Expected idempotent refresh skip, got rc={skip_result.returncode}\nSTDOUT:\n{skip_result.stdout}\nSTDERR:\n{skip_result.stderr}")

    malformed_identify_fixture = json.loads(identify_fixture_path.read_text(encoding="utf-8"))
    malformed_identify_fixture["parsed_json"] = []
    identify_fixture_path.write_text(json.dumps(malformed_identify_fixture, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    identify_refresh_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "image-identify",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if identify_refresh_result.returncode != 0 or "1 refreshed" not in identify_refresh_result.stdout:
        raise SystemExit(
            f"Expected malformed image-identify parsed_json to refresh, got rc={identify_refresh_result.returncode}\n"
            f"STDOUT:\n{identify_refresh_result.stdout}\nSTDERR:\n{identify_refresh_result.stderr}"
        )
    refreshed_identify_fixture = json.loads(identify_fixture_path.read_text(encoding="utf-8"))
    if refreshed_identify_fixture["parsed_json"] is not None:
        raise SystemExit(f"Expected refreshed image-identify parsed_json to be null, got {refreshed_identify_fixture['parsed_json']!r}")

    current_tool_missing_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "exiftool",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env={**env, "PATH": str(empty_path)},
    )
    if (
        current_tool_missing_result.returncode == 0
        or "Media tool setup is incomplete for standard fixture refresh" not in current_tool_missing_result.stderr
        or "exiftool is not on PATH" not in current_tool_missing_result.stderr
    ):
        raise SystemExit(
            "Expected existing fixture refresh to preflight the current tool, "
            f"got rc={current_tool_missing_result.returncode}\nSTDERR:\n{current_tool_missing_result.stderr}"
        )

    incomplete_fixture = json.loads(exif_fixture_path.read_text(encoding="utf-8"))
    incomplete_fixture.pop("stdout", None)
    exif_fixture_path.write_text(json.dumps(incomplete_fixture, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    incomplete_refresh_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "exiftool",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if incomplete_refresh_result.returncode != 0 or "1 refreshed" not in incomplete_refresh_result.stdout:
        raise SystemExit(
            f"Expected incomplete fixture to be refreshed, got rc={incomplete_refresh_result.returncode}\n"
            f"STDOUT:\n{incomplete_refresh_result.stdout}\nSTDERR:\n{incomplete_refresh_result.stderr}"
        )

    version_change_env = {**env, "FAKE_EXIFTOOL_VERSION": "12.35"}
    version_change_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "exiftool",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=version_change_env,
    )
    if version_change_result.returncode != 0 or "2 refreshed" not in version_change_result.stdout:
        raise SystemExit(
            f"Expected tool version change to refresh fixture, got rc={version_change_result.returncode}\n"
            f"STDOUT:\n{version_change_result.stdout}\nSTDERR:\n{version_change_result.stderr}"
        )
    version_changed_fixture = json.loads(exif_fixture_path.read_text(encoding="utf-8"))
    if version_changed_fixture["tool_version"] != "12.35":
        raise SystemExit(f"Expected updated tool version, got {version_changed_fixture['tool_version']!r}")

    if "captured_at" in version_changed_fixture:
        raise SystemExit(f"Raw exiftool fixture must not include captured_at after refresh: {version_changed_fixture!r}")
    force_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "exiftool",
            "--force",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=version_change_env,
    )
    if force_result.returncode != 0 or "2 unchanged" not in force_result.stdout:
        raise SystemExit(f"Expected forced refresh to succeed, got rc={force_result.returncode}\nSTDOUT:\n{force_result.stdout}\nSTDERR:\n{force_result.stderr}")
    force_fixture = json.loads(exif_fixture_path.read_text(encoding="utf-8"))
    if "captured_at" in force_fixture:
        raise SystemExit(f"Raw exiftool fixture must not include captured_at after forced refresh: {force_fixture!r}")

    current_version_dry_run = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "exiftool",
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=version_change_env,
    )
    if current_version_dry_run.returncode != 0 or "would skip" not in current_version_dry_run.stdout:
        raise SystemExit(
            f"Expected dry-run to report current fixtures as skippable, got rc={current_version_dry_run.returncode}\n"
            f"STDOUT:\n{current_version_dry_run.stdout}\nSTDERR:\n{current_version_dry_run.stderr}"
        )

    stale_version_dry_run = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "exiftool",
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env={**env, "FAKE_EXIFTOOL_VERSION": "12.36"},
    )
    if stale_version_dry_run.returncode != 0 or "would refresh" not in stale_version_dry_run.stdout:
        raise SystemExit(
            f"Expected dry-run to detect stale tool-version fixtures, got rc={stale_version_dry_run.returncode}\n"
            f"STDOUT:\n{stale_version_dry_run.stdout}\nSTDERR:\n{stale_version_dry_run.stderr}"
        )
    if "would skip" in stale_version_dry_run.stdout:
        raise SystemExit(f"Dry-run should not skip stale tool-version fixtures: {stale_version_dry_run.stdout!r}")

    dry_run_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(fixture_root),
            "--tool",
            "ffprobe",
            "--dry-run",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    if dry_run_result.returncode != 0 or "1 targets" not in dry_run_result.stdout:
        raise SystemExit(f"Expected ffprobe-only dry run, got rc={dry_run_result.returncode}\nSTDOUT:\n{dry_run_result.stdout}\nSTDERR:\n{dry_run_result.stderr}")

    missing_tool_result = subprocess.run(
        [
            sys.executable,
            "scripts/testdata/refresh-fixtures.py",
            "--profile",
            "standard",
            "--manifest",
            str(manifest_path),
            "--corpus-root",
            str(corpus_root),
            "--fixture-root",
            str(root / "missing-fixtures"),
            "--tool",
            "exiftool",
        ],
        check=False,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env={**env, "PATH": str(empty_path)},
    )
    if (
        missing_tool_result.returncode == 0
        or "Media tool setup is incomplete for standard fixture refresh" not in missing_tool_result.stderr
        or "exiftool is not on PATH" not in missing_tool_result.stderr
    ):
        raise SystemExit(f"Expected missing tool failure, got rc={missing_tool_result.returncode}\nSTDERR:\n{missing_tool_result.stderr}")
PY

python3 - <<'PY'
import importlib.util
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path("scripts/testdata").resolve()))
refresh_path = Path("scripts/testdata/refresh-fixtures.py")
spec = importlib.util.spec_from_file_location("refresh_fixtures", refresh_path)
if spec is None or spec.loader is None:
    raise SystemExit(f"Unable to import {refresh_path}")
refresh = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = refresh
spec.loader.exec_module(refresh)

manifest_path = Path("testdata/manifests/standard.manifest.json")
if not manifest_path.is_file():
    raise SystemExit(f"Expected checked-in standard manifest for exiftool fixtures: {manifest_path}")

payload = json.loads(manifest_path.read_text(encoding="utf-8"))
items, errors = refresh.validate_manifest(payload, "standard")
if errors:
    raise SystemExit(f"Checked-in standard manifest is invalid for fixture refresh: {errors!r}")

exif_tool = refresh.TOOL_CONFIGS["exiftool"]
ffprobe_tool = refresh.TOOL_CONFIGS["ffprobe"]
identify_tool = refresh.TOOL_CONFIGS["image-identify"]
fingerprint_tool = refresh.TOOL_CONFIGS["fingerprints"]
thumbnail_tool = refresh.TOOL_CONFIGS["thumbnails"]
fixture_root = Path("testdata/fixtures")
expected_root = Path("testdata/expected")
if (fixture_root / "fingerprints").exists() or (fixture_root / "thumbnails").exists():
    raise SystemExit("Expected Minnex fingerprint/thumbnail outputs must not be checked in under testdata/fixtures")
if (expected_root / "exiftool").exists() or (expected_root / "ffprobe").exists() or (expected_root / "image-identify").exists():
    raise SystemExit("Raw tool fixtures must not be checked in under testdata/expected")
if not (expected_root / "fingerprints").is_dir() or not (expected_root / "thumbnails").is_dir():
    raise SystemExit("Expected checked-in Minnex outputs under testdata/expected/fingerprints and testdata/expected/thumbnails")
exif_items = [item for item in items if item.kind in exif_tool.kinds]
if not exif_items:
    raise SystemExit("Expected at least one image or animated_image item for checked-in exiftool fixtures")
ffprobe_items = [item for item in items if item.kind in ffprobe_tool.kinds]
if not ffprobe_items:
    raise SystemExit("Expected at least one video item for checked-in ffprobe fixtures")
identify_items = [item for item in items if item.kind in identify_tool.kinds]
if not identify_items:
    raise SystemExit("Expected at least one image or animated_image item for checked-in image-identify fixtures")
fingerprint_items = [item for item in items if item.kind in fingerprint_tool.kinds]
if not fingerprint_items:
    raise SystemExit("Expected at least one item for checked-in fingerprint fixtures")
thumbnail_items = [item for item in items if item.kind in thumbnail_tool.kinds]
if not thumbnail_items:
    raise SystemExit("Expected at least one item for checked-in thumbnail fixtures")

for raw_item in payload["items"]:
    expected = raw_item.get("expected")
    if not isinstance(expected, dict):
        raise SystemExit(f"Expected manifest item {raw_item.get('id')!r} to declare expected outcomes, got {expected!r}")
    capabilities = expected.get("capabilities")
    if not isinstance(capabilities, dict):
        raise SystemExit(f"Expected manifest item {raw_item.get('id')!r} to declare expected capabilities, got {expected!r}")
    for expectation in ("file_discovery", "thumbnail_generation", "perceptual_hash"):
        capability = capabilities.get(expectation)
        if not isinstance(capability, dict) or capability.get("state") != "required":
            raise SystemExit(
                f"Expected manifest item {raw_item.get('id')!r} to require capability {expectation}, got {expected!r}"
            )

manifest_item_cache = {"standard": {item.item_id: item for item in items}}


def manifest_items_for_profile(profile):
    cached = manifest_item_cache.get(profile)
    if cached is not None:
        return cached
    manifest_path = Path("testdata/manifests") / f"{profile}.manifest.json"
    manifest_payload = json.loads(manifest_path.read_text(encoding="utf-8"))
    profile_items, profile_errors = refresh.validate_manifest(manifest_payload, profile)
    if profile_errors:
        raise SystemExit(f"Checked-in {profile} manifest is invalid for fixture refresh: {profile_errors!r}")
    cached = {item.item_id: item for item in profile_items}
    manifest_item_cache[profile] = cached
    return cached


def metadata_fixture_entries(tool_name, tool_config):
    entries = []
    for expected_path in sorted((expected_root / "metadata").glob("*.expected.json")):
        expected_payload = json.loads(expected_path.read_text(encoding="utf-8"))
        profile = expected_payload.get("corpus_id")
        if not isinstance(profile, str):
            raise SystemExit(f"Expected metadata manifest {expected_path} to declare corpus_id")
        profile_items = manifest_items_for_profile(profile) if expected_payload.get("items") else {}
        for index, expected_item in enumerate(expected_payload.get("items", [])):
            source = expected_item.get("source")
            if not isinstance(source, dict) or not isinstance(source.get("item_id"), str):
                raise SystemExit(f"Expected metadata item source in {expected_path}: items[{index}]")
            item = profile_items.get(source["item_id"])
            if item is None:
                raise SystemExit(f"Expected metadata item {source['item_id']!r} to exist in {profile} manifest")
            raw_refs = expected_item.get("raw_tool_fixture_refs")
            if not isinstance(raw_refs, dict):
                raise SystemExit(f"Expected raw_tool_fixture_refs in {expected_path}: items[{index}]")
            ref = raw_refs.get(tool_name)
            if ref is None:
                continue
            fixture_path = Path(ref["path"])
            expected_fixture_path = refresh.fixture_path(fixture_root, tool_config, item)
            if fixture_path != expected_fixture_path:
                raise SystemExit(
                    f"Expected {tool_name} fixture path for {source['item_id']!r} to be {expected_fixture_path}, got {fixture_path}"
                )
            categories = expected_item.get("source_categories", [])
            field_expectations = expected_item.get("normalized_field_expectations") or {}
            if not isinstance(field_expectations, dict):
                raise SystemExit(
                    f"Expected normalized_field_expectations object in {expected_path}: items[{index}]"
                )
            entries.append((fixture_path, item, profile, categories, field_expectations))
    return entries


def validate_checked_in_ffprobe_fixture(fixture, item, field_expectations, fixture_path):
    expected_exit = field_expectations.get("tool_exit_code", 0)
    if type(expected_exit) is not int:
        raise SystemExit(
            f"Expected integer tool_exit_code in ffprobe metadata expectations, got {expected_exit!r}"
        )
    if fixture.get("exit_code") != expected_exit:
        if expected_exit == 0:
            raise SystemExit(
                f"Expected successful checked-in ffprobe fixture, got exit_code={fixture.get('exit_code')!r}: {fixture_path}"
            )
        raise SystemExit(
            f"Expected declared ffprobe exit_code={expected_exit!r}, got {fixture.get('exit_code')!r}: {fixture_path}"
        )
    if fixture.get("stderr") != "":
        raise SystemExit(
            f"Expected empty stderr for checked-in ffprobe fixture, got {fixture.get('stderr')!r}: {fixture_path}"
        )

    parseable = expected_exit == 0 or field_expectations.get("parseable_json") is True
    if not parseable:
        parse_error = fixture.get("parse_error")
        if parse_error is not None and (not isinstance(parse_error, str) or not parse_error):
            raise SystemExit(
                f"Checked-in ffprobe fixture recorded invalid parse_error={parse_error!r}: {fixture_path}"
            )
        return

    if fixture.get("parse_error"):
        raise SystemExit(
            f"Checked-in ffprobe fixture recorded parse_error={fixture['parse_error']!r}: {fixture_path}"
        )
    parsed_json = fixture.get("parsed_json")
    if not isinstance(parsed_json, dict):
        raise SystemExit(f"Expected ffprobe parsed_json object in {fixture_path}")
    try:
        parsed_stdout = json.loads(fixture["stdout"])
    except json.JSONDecodeError as exc:
        raise SystemExit(f"Checked-in ffprobe fixture has invalid JSON stdout: {fixture_path}: {exc}") from exc
    if parsed_stdout != parsed_json:
        raise SystemExit(f"Parsed JSON does not match raw stdout in {fixture_path}")

    streams = parsed_json.get("streams")
    stream_count = len(streams) if isinstance(streams, list) else 0
    if "stream_count" in field_expectations:
        expected_stream_count = field_expectations["stream_count"]
        if type(expected_stream_count) is not int:
            raise SystemExit(
                f"Expected integer stream_count in ffprobe metadata expectations, got {expected_stream_count!r}"
            )
        if stream_count != expected_stream_count:
            raise SystemExit(
                f"Expected declared ffprobe stream_count={expected_stream_count!r}, got {stream_count!r}: {fixture_path}"
            )
    if expected_exit == 0:
        if stream_count < 1:
            raise SystemExit(f"Expected at least one ffprobe stream in {fixture_path}")
        if not any(isinstance(stream, dict) and stream.get("codec_type") == "video" for stream in streams):
            raise SystemExit(f"Expected a video stream in {fixture_path}")

    media_format = parsed_json.get("format")
    if expected_exit == 0:
        if not isinstance(media_format, dict):
            raise SystemExit(f"Expected ffprobe format object in {fixture_path}")
        if media_format.get("filename") != item.relative_path:
            raise SystemExit(
                f"Expected relative ffprobe filename for {fixture_path}, got {media_format.get('filename')!r}"
            )
        if not isinstance(media_format.get("format_name"), str) or not media_format["format_name"]:
            raise SystemExit(f"Expected ffprobe format_name in {fixture_path}")
    elif isinstance(media_format, dict) and "filename" in media_format:
        if media_format.get("filename") != item.relative_path:
            raise SystemExit(
                f"Expected relative ffprobe filename for {fixture_path}, got {media_format.get('filename')!r}"
            )


# Videos have exiftool fixtures too; their metadata expectations name only the ffprobe fixture.
exif_fixture_entries = metadata_fixture_entries("exiftool", exif_tool) + [
    (refresh.fixture_path(fixture_root, exif_tool, item), item, profile, categories, field_expectations)
    for _, item, profile, categories, field_expectations in metadata_fixture_entries("ffprobe", ffprobe_tool)
]
expected_fixture_paths = {fixture_path for fixture_path, _, _, _, _ in exif_fixture_entries}
actual_fixture_paths = set((fixture_root / exif_tool.fixture_dir).glob("*.json"))
if actual_fixture_paths != expected_fixture_paths:
    missing = sorted(expected_fixture_paths - actual_fixture_paths)
    unexpected = sorted(actual_fixture_paths - expected_fixture_paths)
    raise SystemExit(f"Checked-in exiftool fixture set mismatch; missing={missing!r}, unexpected={unexpected!r}")

volatile_exiftool_fields = {
    "System:FileModifyDate",
    "System:FileAccessDate",
    "System:FileInodeChangeDate",
    "System:FilePermissions",
    "System:FileCreateDate",
}
for fixture_path, item, _, _, _ in exif_fixture_entries:
    if not fixture_path.is_file():
        raise SystemExit(f"Missing checked-in exiftool fixture: {fixture_path}")
    if not refresh.fixture_matches(fixture_path, exif_tool, item):
        raise SystemExit(f"Checked-in exiftool fixture is stale or malformed: {fixture_path}")
    fixture = json.loads(fixture_path.read_text(encoding="utf-8"))
    if fixture["stderr"] != "":
        raise SystemExit(f"Expected empty stderr for checked-in exiftool fixture, got {fixture['stderr']!r}: {fixture_path}")
    parsed_stdout = json.loads(fixture["stdout"])
    if parsed_stdout != fixture["parsed_json"]:
        raise SystemExit(f"Parsed JSON does not match raw stdout in {fixture_path}")
    parsed_json = fixture["parsed_json"]
    if not isinstance(parsed_json, list) or not parsed_json or not isinstance(parsed_json[0], dict):
        raise SystemExit(f"Expected exiftool parsed_json array with one object in {fixture_path}")
    metadata = parsed_json[0]
    if metadata.get("SourceFile") != item.relative_path:
        raise SystemExit(f"Expected relative SourceFile for {fixture_path}, got {metadata.get('SourceFile')!r}")
    if fixture["exit_code"] != 0 and not isinstance(metadata.get("ExifTool:Error"), str):
        raise SystemExit(f"Expected nonzero exiftool fixture to preserve ExifTool:Error metadata: {fixture_path}")
    volatile_present = sorted(volatile_exiftool_fields.intersection(metadata))
    if volatile_present:
        raise SystemExit(f"Checked-in exiftool fixture contains volatile filesystem fields {volatile_present}: {fixture_path}")

ffprobe_fixture_entries = metadata_fixture_entries("ffprobe", ffprobe_tool)
expected_ffprobe_fixture_paths = {fixture_path for fixture_path, _, _, _, _ in ffprobe_fixture_entries}
actual_ffprobe_fixture_paths = set((fixture_root / ffprobe_tool.fixture_dir).glob("*.json"))
if actual_ffprobe_fixture_paths != expected_ffprobe_fixture_paths:
    missing = sorted(expected_ffprobe_fixture_paths - actual_ffprobe_fixture_paths)
    unexpected = sorted(actual_ffprobe_fixture_paths - expected_ffprobe_fixture_paths)
    raise SystemExit(f"Checked-in ffprobe fixture set mismatch; missing={missing!r}, unexpected={unexpected!r}")

declared_ffprobe_failures = 0
for fixture_path, item, _, _, field_expectations in ffprobe_fixture_entries:
    if not fixture_path.is_file():
        raise SystemExit(f"Missing checked-in ffprobe fixture: {fixture_path}")
    if not refresh.fixture_matches(fixture_path, ffprobe_tool, item):
        raise SystemExit(f"Checked-in ffprobe fixture is stale or malformed: {fixture_path}")
    fixture = json.loads(fixture_path.read_text(encoding="utf-8"))
    validate_checked_in_ffprobe_fixture(fixture, item, field_expectations, fixture_path)
    if field_expectations.get("tool_exit_code", 0) != 0:
        declared_ffprobe_failures += 1

# Real checked truncated-AVI fixture is the regression evidence for declared failure handling.
if declared_ffprobe_failures < 1:
    raise SystemExit(
        "Expected at least one explicitly declared nonzero ffprobe failure fixture in metadata expectations"
    )

expected_identify_fixture_paths = {refresh.fixture_path(fixture_root, identify_tool, item) for item in identify_items}
actual_identify_fixture_paths = set((fixture_root / identify_tool.fixture_dir).glob("*.json"))
if actual_identify_fixture_paths != expected_identify_fixture_paths:
    missing = sorted(expected_identify_fixture_paths - actual_identify_fixture_paths)
    unexpected = sorted(actual_identify_fixture_paths - expected_identify_fixture_paths)
    raise SystemExit(f"Checked-in image-identify fixture set mismatch; missing={missing!r}, unexpected={unexpected!r}")

for item in identify_items:
    fixture_path = refresh.fixture_path(fixture_root, identify_tool, item)
    if not fixture_path.is_file():
        raise SystemExit(f"Missing checked-in image-identify fixture: {fixture_path}")
    if not refresh.fixture_matches(fixture_path, identify_tool, item):
        raise SystemExit(f"Checked-in image-identify fixture is stale or malformed: {fixture_path}")
    fixture = json.loads(fixture_path.read_text(encoding="utf-8"))
    if fixture["exit_code"] != 0:
        raise SystemExit(f"Expected successful checked-in image-identify fixture, got exit_code={fixture['exit_code']!r}: {fixture_path}")
    if fixture["stderr"] != "":
        raise SystemExit(f"Expected empty stderr for checked-in image-identify fixture, got {fixture['stderr']!r}: {fixture_path}")
    if fixture.get("parse_error"):
        raise SystemExit(f"Checked-in image-identify fixture recorded parse_error={fixture['parse_error']!r}: {fixture_path}")
    if fixture["parsed_json"] is not None:
        raise SystemExit(f"Expected image-identify parsed_json to be null in {fixture_path}")
    stdout = fixture["stdout"]
    if not stdout.startswith("Image:\n"):
        raise SystemExit(f"Expected image-identify stdout to start with Image: in {fixture_path}")
    if f"  Filename: {item.relative_path}\n" not in stdout:
        raise SystemExit(f"Expected relative image-identify Filename line for {fixture_path}")
    if "  Format: " not in stdout or "  Geometry: " not in stdout:
        raise SystemExit(f"Expected image-identify format and geometry lines in {fixture_path}")
    if "    signature: " not in stdout:
        raise SystemExit(f"Expected image-identify pixel signature in {fixture_path}")
    if "  Version: ImageMagick <normalized>\n" not in stdout:
        raise SystemExit(f"Expected normalized image-identify Version line in {fixture_path}")

# Fingerprint expectations are checked in per profile: every fingerprint-kind
# item for standard, extended-formats, video, realworld, and negative, plus the
# representative retrieval selection. Generated import-10k/scale clones reuse
# these artifacts through content-hash lookup and must not add fixture files.
FINGERPRINT_EXPECTATION_PROFILES = ("standard", "extended-formats", "video", "realworld", "negative")
retrieval_selection_path = expected_root / "fingerprints" / "retrieval.selection.json"
if not retrieval_selection_path.is_file():
    raise SystemExit(f"Missing retrieval fingerprint selection file: {retrieval_selection_path}")
retrieval_selection = json.loads(retrieval_selection_path.read_text(encoding="utf-8"))
retrieval_selected_ids = retrieval_selection.get("item_ids")
if (
    retrieval_selection.get("schema_version") != 1
    or retrieval_selection.get("corpus_id") != "retrieval"
    or retrieval_selection.get("family") != "fingerprints"
    or not isinstance(retrieval_selected_ids, list)
    or not retrieval_selected_ids
    or not all(isinstance(item_id, str) for item_id in retrieval_selected_ids)
    or len(retrieval_selected_ids) != len(set(retrieval_selected_ids))
):
    raise SystemExit(f"Retrieval fingerprint selection file is malformed: {retrieval_selection_path}")

fingerprint_expectation_entries = []
for fingerprint_profile in FINGERPRINT_EXPECTATION_PROFILES:
    for profile_item in manifest_items_for_profile(fingerprint_profile).values():
        if profile_item.kind in fingerprint_tool.kinds:
            fingerprint_expectation_entries.append((fingerprint_profile, profile_item))
retrieval_items_by_id = manifest_items_for_profile("retrieval")
missing_selection_ids = sorted(set(retrieval_selected_ids) - set(retrieval_items_by_id))
if missing_selection_ids:
    raise SystemExit(f"Retrieval fingerprint selection references unknown items: {missing_selection_ids!r}")
for selected_id in retrieval_selected_ids:
    fingerprint_expectation_entries.append(("retrieval", retrieval_items_by_id[selected_id]))

expected_fingerprint_fixture_paths = {
    refresh.fixture_path(expected_root, fingerprint_tool, entry_item)
    for _, entry_item in fingerprint_expectation_entries
}
actual_fingerprint_fixture_paths = set((expected_root / fingerprint_tool.fixture_dir).glob("*.json"))
actual_fingerprint_fixture_paths.discard(retrieval_selection_path)
if actual_fingerprint_fixture_paths != expected_fingerprint_fixture_paths:
    missing = sorted(expected_fingerprint_fixture_paths - actual_fingerprint_fixture_paths)
    unexpected = sorted(actual_fingerprint_fixture_paths - expected_fingerprint_fixture_paths)
    raise SystemExit(f"Checked-in fingerprint fixture set mismatch; missing={missing!r}, unexpected={unexpected!r}")

for fingerprint_profile, item in fingerprint_expectation_entries:
    fixture_path = refresh.fixture_path(expected_root, fingerprint_tool, item)
    if not fixture_path.is_file():
        raise SystemExit(f"Missing checked-in fingerprint fixture: {fixture_path}")
    if not refresh.fixture_matches(fixture_path, fingerprint_tool, item):
        raise SystemExit(f"Checked-in fingerprint fixture is stale or malformed: {fixture_path}")
    fixture = json.loads(fixture_path.read_text(encoding="utf-8"))
    artifact = fixture["parsed_json"]
    if fixture["exit_code"] != 0 or fixture["stderr"] != "":
        raise SystemExit(f"Expected successful checked-in fingerprint fixture with empty stderr: {fixture_path}")
    if json.loads(fixture["stdout"]) != artifact:
        raise SystemExit(f"Parsed JSON does not match raw stdout in {fixture_path}")
    if artifact["content_hash_hex"] != item.sha256 or artifact["bytes_hashed"] != item.byte_size:
        raise SystemExit(f"Fingerprint fixture source/content hash mismatch in {fixture_path}")
    if set(artifact.get("generator_dependencies", {})) != {"ffmpeg", "imagemagick"}:
        raise SystemExit(f"Expected fingerprint generator dependency versions in {fixture_path}")
    required_complete = item.perceptual_hash_state == "required" or fingerprint_profile in {"standard", "retrieval"}
    if required_complete and artifact["hash_status"] != "complete":
        raise SystemExit(
            f"Expected complete perceptual fingerprint for {fingerprint_profile} item {item.item_id}, got {artifact['hash_status']!r}"
        )
    if item.perceptual_hash_state in {"blocked", "not_applicable"} and artifact["hash_status"] == "complete":
        raise SystemExit(
            f"Perceptual fingerprint overclaims blocked decode support for {fingerprint_profile} item {item.item_id}"
        )
    if artifact["hash_status"] == "complete":
        if artifact["decode_path"] not in {
            "ffmpeg-heif",
            "ffmpeg-keyframe",
            "image-prep",
            "libvips-still",
            "raw-full",
            "raw-preview",
        }:
            raise SystemExit(f"Unexpected fingerprinting decode_path in {fixture_path}: {artifact['decode_path']!r}")
        if len(artifact["hash_segments"]) != 4:
            raise SystemExit(f"Expected four dHash segments in {fixture_path}")
        if not set(artifact.get("expected_warnings", [])) <= {"decode_fallback"}:
            raise SystemExit(f"Complete fingerprints have unexpected warnings: {fixture_path}")
    else:
        if artifact.get("perceptual_input_artifact_class") != "none" or not artifact.get("expected_warnings"):
            raise SystemExit(f"Content-only fingerprints must record a none artifact class and expected warnings: {fixture_path}")

expected_thumbnail_fixture_paths = {refresh.fixture_path(expected_root, thumbnail_tool, item) for item in thumbnail_items}
actual_thumbnail_fixture_paths = {
    path
    for path in (expected_root / thumbnail_tool.fixture_dir).glob("*.json")
    if not path.name.endswith(".expected.json")
}
if actual_thumbnail_fixture_paths != expected_thumbnail_fixture_paths:
    missing = sorted(expected_thumbnail_fixture_paths - actual_thumbnail_fixture_paths)
    unexpected = sorted(actual_thumbnail_fixture_paths - expected_thumbnail_fixture_paths)
    raise SystemExit(f"Checked-in thumbnail fixture set mismatch; missing={missing!r}, unexpected={unexpected!r}")

for item in thumbnail_items:
    fixture_path = refresh.fixture_path(expected_root, thumbnail_tool, item)
    if not fixture_path.is_file():
        raise SystemExit(f"Missing checked-in thumbnail fixture: {fixture_path}")
    if not refresh.fixture_matches(fixture_path, thumbnail_tool, item):
        raise SystemExit(f"Checked-in thumbnail fixture is stale or malformed: {fixture_path}")
    fixture = json.loads(fixture_path.read_text(encoding="utf-8"))
    artifact = fixture["parsed_json"]
    if fixture["exit_code"] != 0 or fixture["stderr"] != "":
        raise SystemExit(f"Expected successful checked-in thumbnail fixture with empty stderr: {fixture_path}")
    if json.loads(fixture["stdout"]) != artifact:
        raise SystemExit(f"Parsed JSON does not match raw stdout in {fixture_path}")
    if [tier["name"] for tier in artifact["tiers"]] != ["small", "medium", "large"]:
        raise SystemExit(f"Expected small/medium/large thumbnail tiers in {fixture_path}")
    if "{size}" not in artifact["thumbnail_path_template"]:
        raise SystemExit(f"Expected thumbnail generation {{size}} thumbnail path template in {fixture_path}")
    if artifact["decode_path"] not in {"libvips-still", "ffmpeg-keyframe"}:
        raise SystemExit(f"Unexpected thumbnail generation thumbnail decode_path in {fixture_path}: {artifact['decode_path']!r}")
    if set(artifact.get("generator_dependencies", {})) != {"ffmpeg", "imagemagick"}:
        raise SystemExit(f"Expected thumbnail generator dependency versions in {fixture_path}")
    for tier in artifact["tiers"]:
        if max(tier["width"], tier["height"]) > tier["max_dimension"]:
            raise SystemExit(f"Thumbnail tier exceeds max dimension in {fixture_path}: {tier!r}")
        if tier.get("size") != tier["name"]:
            raise SystemExit(f"Thumbnail tier size/name mismatch in {fixture_path}: {tier!r}")
        if tier["format"] != "jpeg" or not tier["path"].endswith(f"_{tier['name']}.jpg"):
            raise SystemExit(f"Unexpected thumbnail tier format/path in {fixture_path}: {tier!r}")
PY

if MINNEX_DISABLE_NETWORK=1 python3 scripts/testdata/select-openimages.py --verify-downloads >"$tmp_testdata/openimages-offline.out" 2>"$tmp_testdata/openimages-offline.err"; then
  echo "Expected Open Images download verification to refuse MINNEX_DISABLE_NETWORK=1." >&2
  exit 1
fi

if ! grep -q 'MINNEX_DISABLE_NETWORK is enabled; refusing network download verification' "$tmp_testdata/openimages-offline.err"; then
  echo "Open Images offline guard did not mention MINNEX_DISABLE_NETWORK." >&2
  cat "$tmp_testdata/openimages-offline.err" >&2
  exit 1
fi

if MINNEX_DISABLE_NETWORK=1 python3 scripts/testdata/select-coco.py --verify-downloads >"$tmp_testdata/coco-offline.out" 2>"$tmp_testdata/coco-offline.err"; then
  echo "Expected COCO download verification to refuse MINNEX_DISABLE_NETWORK=1." >&2
  exit 1
fi

if ! grep -q 'MINNEX_DISABLE_NETWORK is enabled; refusing network download verification' "$tmp_testdata/coco-offline.err"; then
  echo "COCO offline guard did not mention MINNEX_DISABLE_NETWORK." >&2
  cat "$tmp_testdata/coco-offline.err" >&2
  exit 1
fi

if MINNEX_DISABLE_NETWORK=1 python3 scripts/testdata/select-raw-pixls.py --verify-downloads >"$tmp_testdata/raw-pixls-offline.out" 2>"$tmp_testdata/raw-pixls-offline.err"; then
  echo "Expected raw.pixls.us download verification to refuse MINNEX_DISABLE_NETWORK=1." >&2
  exit 1
fi

if ! grep -q 'MINNEX_DISABLE_NETWORK is enabled; refusing network download verification' "$tmp_testdata/raw-pixls-offline.err"; then
  echo "raw.pixls.us offline guard did not mention MINNEX_DISABLE_NETWORK." >&2
  cat "$tmp_testdata/raw-pixls-offline.err" >&2
  exit 1
fi

if MINNEX_DISABLE_NETWORK=1 python3 scripts/testdata/select-inria.py --verify-downloads >"$tmp_testdata/inria-offline.out" 2>"$tmp_testdata/inria-offline.err"; then
  echo "Expected INRIA download verification to refuse MINNEX_DISABLE_NETWORK=1." >&2
  exit 1
fi

if ! grep -q 'MINNEX_DISABLE_NETWORK is enabled; refusing network download verification' "$tmp_testdata/inria-offline.err"; then
  echo "INRIA offline guard did not mention MINNEX_DISABLE_NETWORK." >&2
  cat "$tmp_testdata/inria-offline.err" >&2
  exit 1
fi

if MINNEX_DISABLE_NETWORK=1 python3 scripts/testdata/select-stanford-mvs.py --verify-downloads >"$tmp_testdata/stanford-mvs-offline.out" 2>"$tmp_testdata/stanford-mvs-offline.err"; then
  echo "Expected Stanford MVS download verification to refuse MINNEX_DISABLE_NETWORK=1." >&2
  exit 1
fi

if ! grep -q 'MINNEX_DISABLE_NETWORK is enabled; refusing network download verification' "$tmp_testdata/stanford-mvs-offline.err"; then
  echo "Stanford MVS offline guard did not mention MINNEX_DISABLE_NETWORK." >&2
  cat "$tmp_testdata/stanford-mvs-offline.err" >&2
  exit 1
fi

if MINNEX_DISABLE_NETWORK=1 python3 scripts/testdata/select-wikimedia.py --verify-downloads >"$tmp_testdata/wikimedia-offline.out" 2>"$tmp_testdata/wikimedia-offline.err"; then
  echo "Expected Wikimedia Commons download verification to refuse MINNEX_DISABLE_NETWORK=1." >&2
  exit 1
fi

if ! grep -q 'MINNEX_DISABLE_NETWORK is enabled; refusing network download verification' "$tmp_testdata/wikimedia-offline.err"; then
  echo "Wikimedia Commons offline guard did not mention MINNEX_DISABLE_NETWORK." >&2
  cat "$tmp_testdata/wikimedia-offline.err" >&2
  exit 1
fi

if python3 scripts/testdata/select-lfw.py --verify-downloads >"$tmp_testdata/lfw-no-accept.out" 2>"$tmp_testdata/lfw-no-accept.err"; then
  echo "Expected LFW download verification to require --accept-biometric-data." >&2
  exit 1
fi

if ! grep -q -- '--verify-downloads requires --accept-biometric-data' "$tmp_testdata/lfw-no-accept.err"; then
  echo "LFW biometric acceptance failure did not mention --accept-biometric-data." >&2
  cat "$tmp_testdata/lfw-no-accept.err" >&2
  exit 1
fi

if MINNEX_DISABLE_NETWORK=1 python3 scripts/testdata/select-lfw.py --accept-biometric-data --verify-downloads >"$tmp_testdata/lfw-offline.out" 2>"$tmp_testdata/lfw-offline.err"; then
  echo "Expected LFW download verification to refuse MINNEX_DISABLE_NETWORK=1." >&2
  exit 1
fi

if ! grep -q 'MINNEX_DISABLE_NETWORK is enabled; refusing network download verification' "$tmp_testdata/lfw-offline.err"; then
  echo "LFW offline guard did not mention MINNEX_DISABLE_NETWORK." >&2
  cat "$tmp_testdata/lfw-offline.err" >&2
  exit 1
fi

if python3 scripts/testdata/select-research-videos.py --verify-downloads >"$tmp_testdata/research-video-no-accept.out" 2>"$tmp_testdata/research-video-no-accept.err"; then
  echo "Expected research video download verification to require --accept-research-video-terms." >&2
  exit 1
fi

if ! grep -q -- '--verify-downloads requires --accept-research-video-terms' "$tmp_testdata/research-video-no-accept.err"; then
  echo "Research video terms failure did not mention --accept-research-video-terms." >&2
  cat "$tmp_testdata/research-video-no-accept.err" >&2
  exit 1
fi

if MINNEX_DISABLE_NETWORK=1 python3 scripts/testdata/select-research-videos.py --accept-research-video-terms --verify-downloads >"$tmp_testdata/research-video-offline.out" 2>"$tmp_testdata/research-video-offline.err"; then
  echo "Expected research video download verification to refuse MINNEX_DISABLE_NETWORK=1." >&2
  exit 1
fi

if ! grep -q 'MINNEX_DISABLE_NETWORK is enabled; refusing network download verification' "$tmp_testdata/research-video-offline.err"; then
  echo "Research video offline guard did not mention MINNEX_DISABLE_NETWORK." >&2
  cat "$tmp_testdata/research-video-offline.err" >&2
  exit 1
fi

python3 - <<'PY'
import importlib.util
from pathlib import Path

selector_path = Path("scripts/testdata/select-lfw.py")
spec = importlib.util.spec_from_file_location("select_lfw", selector_path)
if spec is None or spec.loader is None:
    raise SystemExit(f"Unable to import {selector_path}")
select_lfw = importlib.util.module_from_spec(spec)
spec.loader.exec_module(select_lfw)

error = select_lfw.validate_archive_download_origin(
    "https://s3-eu-west-1.amazonaws.com/pfigshare-u-files/5976018/lfw.tgz?malformed-query"
)
if error is None or "redirected to unexpected download origin" not in error:
    raise SystemExit(f"Expected malformed LFW redirect query to fail closed, got {error!r}")
PY

TMP_TESTDATA="$tmp_testdata" python3 - <<'PY'
import importlib.util
import subprocess
from pathlib import Path

selector_path = Path("scripts/testdata/select-research-videos.py")
spec = importlib.util.spec_from_file_location("select_research_videos", selector_path)
if spec is None or spec.loader is None:
    raise SystemExit(f"Unable to import {selector_path}")
select_research_videos = importlib.util.module_from_spec(spec)
spec.loader.exec_module(select_research_videos)

original_head = select_research_videos.urllib_archive_head
try:
    select_research_videos.urllib_archive_head = lambda archive_url: (archive_url, "not-a-number", 200)
    errors = select_research_videos.verify_archive_head("ucf101", select_research_videos.SOURCE_CONFIGS["ucf101"])
    if not errors or "invalid Content-Length header" not in errors[0]:
        raise SystemExit(f"Expected malformed Content-Length to fail closed, got {errors!r}")
finally:
    select_research_videos.urllib_archive_head = original_head

original_run = subprocess.run
try:
    def missing_curl(*args, **kwargs):
        raise FileNotFoundError("curl")

    subprocess.run = missing_curl
    result = select_research_videos.curl_archive_head("https://example.invalid/archive.zip")
    if not isinstance(result, str) or "unable to run curl" not in result:
        raise SystemExit(f"Expected missing curl to fail closed, got {result!r}")
finally:
    subprocess.run = original_run
PY

TMP_TESTDATA="$tmp_testdata" python3 - <<'PY'
import json
import os
import subprocess
import sys
from copy import deepcopy
from pathlib import Path

base = json.loads(Path("testdata/selections/ucf101_video.json").read_text(encoding="utf-8"))
cases = []


def add_case(name, payload, expected):
    cases.append((name, payload, expected))


bad_generated_from = deepcopy(base)
bad_generated_from["generated_from"]["archive_byte_size"] = 1
add_case("video-bad-generated-from", bad_generated_from, "generated_from must match pinned ucf101 video archive metadata")

bool_schema_version = deepcopy(base)
bool_schema_version["schema_version"] = True
add_case("video-bool-schema-version", bool_schema_version, "schema_version must be 1")

unsafe_member = deepcopy(base)
unsafe_member["items"][0]["download"]["archive_member"] = "../v_ApplyEyeMakeup_g01_c01.avi"
add_case("video-unsafe-archive-member", unsafe_member, "download.archive_member must be a safe relative archive path")

duplicate_member = deepcopy(base)
duplicate_member["items"][1]["download"]["archive_member"] = duplicate_member["items"][0]["download"]["archive_member"]
duplicate_member["items"][1]["source"]["source_url"] = duplicate_member["items"][0]["source"]["source_url"]
add_case("video-duplicate-member", duplicate_member, "download duplicates archive member")

wrong_member_class = deepcopy(base)
wrong_member_class["items"][0]["download"]["archive_member"] = "UCF-101/Archery/v_ApplyEyeMakeup_g01_c01.avi"
wrong_member_class["items"][0]["source"]["source_url"] = f'{wrong_member_class["items"][0]["download"]["archive_url"]}#{wrong_member_class["items"][0]["download"]["archive_member"]}'
add_case("video-wrong-member-class", wrong_member_class, "download.archive_member must match selected action class and file_name")

bad_license = deepcopy(base)
bad_license["items"][0]["source"]["license"] = "wrong-license"
add_case("video-bad-license", bad_license, "source.license must be ucf101-research-video-dataset")

bad_source_shape = deepcopy(base)
bad_source_shape["items"][0]["source"] = ["not", "an", "object"]
add_case("video-bad-source-shape", bad_source_shape, "items[0].source must be an object")

bad_archive_kind = deepcopy(base)
bad_archive_kind["items"][0]["ucf101"]["archive_kind"] = "rewrapped"
add_case("video-bad-archive-kind", bad_archive_kind, "archive_kind must match pinned archive kind original-rar")

bool_ucf_index = deepcopy(base)
bool_ucf_index["items"][0]["ucf101"]["group_index"] = True
add_case("video-bool-ucf-index", bool_ucf_index, "ucf101.group_index must be a positive integer")

bad_group_class = deepcopy(base)
bad_group_class["groups"][0]["action_class"] = "Archery"
add_case("video-bad-group-class", bad_group_class, "groups[ucf101_apply_eye_makeup_g01].action_class must match member")

bad_extension_policy = deepcopy(base)
bad_extension_policy["selection_requirements"]["allowed_extensions"] = ["mp4"]
add_case("video-bad-extension-policy", bad_extension_policy, "selection_requirements.allowed_extensions must be ['avi']")

missing_backlink = deepcopy(base)
missing_backlink["groups"][0]["members"] = missing_backlink["groups"][0]["members"][:1]
add_case("video-missing-backlink", missing_backlink, "members is missing backlink member")

bad_stats = deepcopy(base)
bad_stats["selection_stats"]["total_byte_size"] = 1
add_case("video-bad-stats", bad_stats, "selection_stats must match computed stats")

unsupported_reason = deepcopy(base)
unsupported_reason["items"][0]["selection_reasons"].append("surprise_video_reason")
add_case("video-unsupported-reason", unsupported_reason, "selection_reasons contains unsupported research video reason")

for name, payload, expected in cases:
    path = Path(os.environ["TMP_TESTDATA"]) / f"{name}.json"
    path.write_text(json.dumps(payload), encoding="utf-8")
    result = subprocess.run(
        [sys.executable, "scripts/testdata/select-research-videos.py", "--selection", str(path)],
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        check=False,
    )
    if result.returncode == 0:
        raise SystemExit(f"{name}: expected research video selection validation to fail")
    if expected not in result.stderr:
        raise SystemExit(f"{name}: expected {expected!r} in stderr, got:\n{result.stderr}")
PY

TMP_TESTDATA="$tmp_testdata" python3 - <<'PY'
import json
import os
import subprocess
import sys
from copy import deepcopy
from pathlib import Path

base = json.loads(Path("testdata/selections/coco_2017_standard.json").read_text(encoding="utf-8"))
cases = []


def add_case(name, payload, expected):
    cases.append((name, payload, expected))


missing_generated_from = deepcopy(base)
missing_generated_from["generated_from"] = {}
add_case("coco-missing-generated-from", missing_generated_from, "generated_from must match official COCO 2017 val2017 metadata URLs")

non_finite_area = deepcopy(base)
non_finite_area["items"][0]["coco"]["annotations"][0]["area"] = "__NAN__"
non_finite_area_text = json.dumps(non_finite_area).replace('"__NAN__"', "NaN")
add_case("coco-non-finite-area", non_finite_area_text, "Invalid JSON numeric constant: NaN")

bad_flickr_url = deepcopy(base)
bad_flickr_url["items"][0]["source"]["flickr_url"] = "http://farm9.staticflickr.com/8319/not-a-photo-id_z.jpg"
add_case("coco-bad-flickr-url", bad_flickr_url, "source.flickr_url must be a COCO Flickr static URL with a parseable photo ID")

bad_flickr_host = deepcopy(base)
bad_flickr_host["items"][0]["source"]["flickr_url"] = "http://farm9.evil.example/8319/7947351576_5f05ff91f1_z.jpg"
add_case("coco-bad-flickr-host", bad_flickr_host, "source.flickr_url must be a COCO Flickr static URL with a parseable photo ID")

bad_coco_query = deepcopy(base)
bad_coco_query["items"][0]["download"]["url"] = f'{bad_coco_query["items"][0]["download"]["url"]}?cache_bust=1'
bad_coco_query["items"][0]["source"]["source_url"] = bad_coco_query["items"][0]["download"]["url"]
bad_coco_query["items"][0]["source"]["coco_url"] = bad_coco_query["items"][0]["download"]["url"]
add_case("coco-bad-url-query", bad_coco_query, "download.url must use the official COCO val2017 URL")

too_few_captions = deepcopy(base)
too_few_captions["items"][0]["coco"]["captions"] = too_few_captions["items"][0]["coco"]["captions"][:4]
add_case("coco-too-few-captions", too_few_captions, "every selected image must have at least 5 captions")

for name, payload, expected in cases:
    path = Path(os.environ["TMP_TESTDATA"]) / f"{name}.json"
    if isinstance(payload, str):
        path.write_text(payload, encoding="utf-8")
    else:
        path.write_text(json.dumps(payload), encoding="utf-8")
    result = subprocess.run(
        [sys.executable, "scripts/testdata/select-coco.py", "--selection", str(path)],
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        check=False,
    )
    if result.returncode == 0:
        raise SystemExit(f"{name}: expected COCO selection validation to fail")
    if expected not in result.stderr:
        raise SystemExit(f"{name}: expected {expected!r} in stderr, got:\n{result.stderr}")
PY

TMP_TESTDATA="$tmp_testdata" python3 - <<'PY'
import json
import os
import subprocess
import sys
from copy import deepcopy
from pathlib import Path

base = json.loads(Path("testdata/selections/raw_pixls_us_extended_formats.json").read_text(encoding="utf-8"))
cases = []


def add_case(name, payload, expected):
    cases.append((name, payload, expected))


missing_generated_from = deepcopy(base)
missing_generated_from["generated_from"] = {}
add_case("raw-pixls-missing-generated-from", missing_generated_from, "generated_from must match pinned raw.pixls.us repository metadata URLs")

bad_redirect = deepcopy(base)
bad_redirect["items"][0]["download"]["redirect_url"] = bad_redirect["items"][0]["download"]["redirect_url"].replace("/download/data/", "/data/")
add_case("raw-pixls-bad-redirect", bad_redirect, "download.redirect_url must use the canonical raw.pixls.us download URL")

missing_alias = deepcopy(base)
missing_alias["items"][5]["selection_reasons"] = [
    reason for reason in missing_alias["items"][5]["selection_reasons"] if reason != "craw_mode_alias"
]
missing_alias["represented_required_extensions"] = [
    extension for extension in missing_alias["represented_required_extensions"] if extension != "craw"
]
missing_alias["selection_stats"]["represented_required_extensions"] -= 1
add_case("raw-pixls-missing-craw-alias", missing_alias, "represented_required_extensions is missing required RAW coverage: craw")

filename_only_alias = deepcopy(base)
filename_only_alias["items"][5]["raw_pixls"]["remark"] = ""
filename_only_alias["represented_required_extensions"] = [
    extension for extension in filename_only_alias["represented_required_extensions"] if extension != "craw"
]
filename_only_alias["selection_stats"]["represented_required_extensions"] -= 1
add_case("raw-pixls-filename-only-craw-alias", filename_only_alias, "represented_required_extensions is missing required RAW coverage: craw")

wrong_license = deepcopy(base)
wrong_license["items"][0]["source"]["license"] = "https://creativecommons.org/licenses/by-nc-sa/4.0/"
add_case("raw-pixls-wrong-license", wrong_license, "source.license must be https://creativecommons.org/publicdomain/zero/1.0/")

bad_path = deepcopy(base)
bad_path["items"][0]["raw_pixls"]["filelist_path"] = "../IMG_1361.DNG"
add_case("raw-pixls-bad-path", bad_path, "raw_pixls.filelist_path must be a relative raw.pixls.us data path")

bad_repository_getfile_kind = deepcopy(base)
bad_repository_getfile_kind["items"][0]["raw_pixls"]["repository_download_url"] = bad_repository_getfile_kind["items"][0]["raw_pixls"]["repository_download_url"].replace("/nice/", "/exif/")
add_case("raw-pixls-bad-repository-getfile-kind", bad_repository_getfile_kind, "raw_pixls.repository_download_url must be a raw.pixls.us getfile nice URL")

bad_exif_getfile_kind = deepcopy(base)
bad_exif_getfile_kind["items"][0]["raw_pixls"]["exif_url"] = bad_exif_getfile_kind["items"][0]["raw_pixls"]["exif_url"].replace("/exif/", "/nice/")
add_case("raw-pixls-bad-exif-getfile-kind", bad_exif_getfile_kind, "raw_pixls.exif_url must be empty or a raw.pixls.us getfile exif URL")

for name, payload, expected in cases:
    path = Path(os.environ["TMP_TESTDATA"]) / f"{name}.json"
    path.write_text(json.dumps(payload), encoding="utf-8")
    result = subprocess.run(
        [sys.executable, "scripts/testdata/select-raw-pixls.py", "--selection", str(path)],
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        check=False,
    )
    if result.returncode == 0:
        raise SystemExit(f"{name}: expected raw.pixls.us selection validation to fail")
    if expected not in result.stderr:
        raise SystemExit(f"{name}: expected {expected!r} in stderr, got:\n{result.stderr}")

# Verify sources.yaml license exception validation and select-raw-pixls cross-check reject drift.
import importlib.util
import shutil

sources_validator_path = Path("scripts/testdata/validate-sources.py")
sources_spec = importlib.util.spec_from_file_location("validate_sources_neg", sources_validator_path)
if sources_spec is None or sources_spec.loader is None:
    raise SystemExit(f"Unable to import {sources_validator_path}")
sources_validator = importlib.util.module_from_spec(sources_spec)
sources_spec.loader.exec_module(sources_validator)

sources_text = Path("testdata/sources/sources.yaml").read_text(encoding="utf-8")
sources_tmp = Path(os.environ["TMP_TESTDATA"]) / "sources-exception-neg"
sources_tmp.mkdir(parents=True, exist_ok=True)
shutil.copytree("testdata/sources/licenses", sources_tmp / "licenses", dirs_exist_ok=True)
citations_copy = sources_tmp / "citations.bib"
shutil.copy2("testdata/sources/citations.bib", citations_copy)

bad_redist_sources = sources_tmp / "bad-redist.yaml"
bad_redist_sources.write_text(
    sources_text.replace(
        '          redistribution: "download_by_script"',
        '          redistribution: "redistribute_in_git"',
        1,
    ),
    encoding="utf-8",
)
errors = sources_validator.validate_sources(
    sources_validator.load_registry(bad_redist_sources), bad_redist_sources, citations_copy
)
if not any("exceptions.mef.redistribution must be download_by_script" in error for error in errors):
    raise SystemExit(f"Expected exception redistribution validation, got {errors!r}")

bad_url_sources = sources_tmp / "bad-url.yaml"
bad_url_sources.write_text(
    sources_text.replace(
        '          license_url: "https://creativecommons.org/licenses/by-nc-sa/4.0/"',
        '          license_url: "http://creativecommons.org/licenses/by-nc-sa/4.0/"',
        1,
    ),
    encoding="utf-8",
)
errors = sources_validator.validate_sources(
    sources_validator.load_registry(bad_url_sources), bad_url_sources, citations_copy
)
if not any("exceptions.mef.license_url must use https://" in error for error in errors):
    raise SystemExit(f"Expected exception https license_url validation, got {errors!r}")

missing_notice_dir = sources_tmp / "missing-notice"
missing_notice_dir.mkdir(parents=True, exist_ok=True)
shutil.copytree("testdata/sources/licenses", missing_notice_dir / "licenses", dirs_exist_ok=True)
(missing_notice_dir / "licenses" / "raw_pixls_us.txt").write_text(
    "License model id: raw-pixls-us-cc0\nCC0 only.\n", encoding="utf-8"
)
missing_notice_sources = missing_notice_dir / "sources.yaml"
missing_notice_sources.write_text(sources_text, encoding="utf-8")
errors = sources_validator.validate_sources(
    sources_validator.load_registry(missing_notice_sources), missing_notice_sources, citations_copy
)
if not any("must mention exception license_url" in error for error in errors):
    raise SystemExit(f"Expected license text exception reference validation, got {errors!r}")

omitted_exc_sources = sources_tmp / "omitted-exc.yaml"
omitted_exc_lines = []
skip_exc = False
for line in sources_text.splitlines():
    if line == "      exceptions:":
        skip_exc = True
        continue
    if skip_exc:
        if line.startswith("        "):
            continue
        skip_exc = False
    omitted_exc_lines.append(line)
omitted_exc_sources.write_text("\n".join(omitted_exc_lines) + "\n", encoding="utf-8")
drift_result = subprocess.run(
    [sys.executable, "scripts/testdata/select-raw-pixls.py", "--sources", str(omitted_exc_sources)],
    text=True,
    stdout=subprocess.PIPE,
    stderr=subprocess.PIPE,
    check=False,
)
if drift_result.returncode == 0 or "must match EXPECTED_NON_CC0_LICENSES" not in drift_result.stderr:
    raise SystemExit(f"Expected select-raw-pixls.py to reject missing sources.yaml exception, got rc={drift_result.returncode} stderr={drift_result.stderr!r}")

wrong_license_sources = sources_tmp / "wrong-license.yaml"
wrong_license_sources.write_text(
    sources_text.replace(
        '          license_url: "https://creativecommons.org/licenses/by-nc-sa/4.0/"',
        '          license_url: "https://creativecommons.org/licenses/by/4.0/"',
        1,
    ),
    encoding="utf-8",
)
drift_result = subprocess.run(
    [sys.executable, "scripts/testdata/select-raw-pixls.py", "--sources", str(wrong_license_sources)],
    text=True,
    stdout=subprocess.PIPE,
    stderr=subprocess.PIPE,
    check=False,
)
if drift_result.returncode == 0 or "exceptions.mef.license_url must match" not in drift_result.stderr:
    raise SystemExit(f"Expected select-raw-pixls.py to reject drifted license_url, got rc={drift_result.returncode} stderr={drift_result.stderr!r}")
PY

TMP_TESTDATA="$tmp_testdata" python3 - <<'PY'
import json
import os
import subprocess
import sys
from copy import deepcopy
from pathlib import Path

base = json.loads(Path("testdata/selections/inria_holidays_retrieval.json").read_text(encoding="utf-8"))
cases = []


def add_case(name, payload, expected):
    cases.append((name, payload, expected))


missing_generated_from = deepcopy(base)
missing_generated_from["generated_from"] = {}
add_case("inria-missing-generated-from", missing_generated_from, "generated_from must match pinned INRIA Holidays/Copydays metadata and archive URLs")

bad_archive = deepcopy(base)
bad_archive["items"][0]["download"]["archive_url"] = "https://example.invalid/jpg1.tar.gz"
add_case("inria-bad-archive", bad_archive, "download.archive_url must be an approved INRIA archive URL")

wrong_role_archive = deepcopy(base)
wrong_role_archive["items"][12]["download"]["archive_url"] = wrong_role_archive["generated_from"]["copydays_original_archive"]
wrong_role_archive["items"][12]["source"]["source_url"] = (
    f"{wrong_role_archive['items'][12]['download']['archive_url']}#{wrong_role_archive['items'][12]['download']['archive_member']}"
)
add_case("inria-wrong-role-archive", wrong_role_archive, "download.archive_url must match selected INRIA family and role")

bad_member_path = deepcopy(base)
bad_member_path["items"][0]["download"]["archive_member"] = "../100000.jpg"
add_case("inria-bad-member-path", bad_member_path, "download.archive_member must be a safe relative archive path")

missing_backlink_member = deepcopy(base)
missing_backlink_member["groups"][0]["members"].remove("inria_holidays_100002")
add_case("inria-missing-backlink-member", missing_backlink_member, "groups[sim_holidays_1000].members is missing backlink member inria_holidays_100002")

missing_query = deepcopy(base)
missing_query["items"][0]["inria"]["role"] = "relevant"
missing_query["items"][0]["selection_reasons"] = ["holidays_relevant", "same_scene_group", "research_dataset", "hash_pinned"]
add_case("inria-holidays-missing-query", missing_query, "groups[sim_holidays_1000].query must reference an item with inria.role=query")

copydays_without_original = deepcopy(base)
copydays_without_original["items"][11]["inria"]["role"] = "copy"
copydays_without_original["items"][11]["inria"]["attack"] = "strong"
copydays_without_original["items"][11]["relative_path"] = "photos/inria_holidays/copydays/strong/200000.jpg"
copydays_without_original["items"][11]["download"]["archive_url"] = copydays_without_original["generated_from"]["copydays_strong_archive"]
copydays_without_original["items"][11]["source"]["source_url"] = (
    f"{copydays_without_original['items'][11]['download']['archive_url']}#{copydays_without_original['items'][11]['download']['archive_member']}"
)
copydays_without_original["items"][11]["selection_reasons"] = ["copydays_strong", "near_copy_group", "research_dataset", "hash_pinned"]
add_case(
    "inria-copydays-missing-original",
    copydays_without_original,
    "groups[dup_copydays_2000].expected_canonical must reference an item with inria.role=original",
)

bad_stats = deepcopy(base)
bad_stats["selection_stats"]["item_count"] -= 1
add_case("inria-bad-stats", bad_stats, "selection_stats must match computed stats")

for name, payload, expected in cases:
    path = Path(os.environ["TMP_TESTDATA"]) / f"{name}.json"
    path.write_text(json.dumps(payload), encoding="utf-8")
    result = subprocess.run(
        [sys.executable, "scripts/testdata/select-inria.py", "--selection", str(path)],
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        check=False,
    )
    if result.returncode == 0:
        raise SystemExit(f"{name}: expected INRIA selection validation to fail")
    if expected not in result.stderr:
        raise SystemExit(f"{name}: expected {expected!r} in stderr, got:\n{result.stderr}")
PY

TMP_TESTDATA="$tmp_testdata" python3 - <<'PY'
import json
import os
import subprocess
import sys
from copy import deepcopy
from pathlib import Path

base = json.loads(Path("testdata/selections/stanford_mvs_retrieval.json").read_text(encoding="utf-8"))
cases = []


def add_case(name, payload, expected):
    cases.append((name, payload, expected))


missing_generated_from = deepcopy(base)
missing_generated_from["generated_from"] = {}
add_case("stanford-mvs-missing-generated-from", missing_generated_from, "generated_from must match pinned Stanford MVS metadata URLs and archive checksums")

bool_schema_version = deepcopy(base)
bool_schema_version["schema_version"] = True
add_case("stanford-mvs-bool-schema-version", bool_schema_version, "schema_version must be 1")

bad_download_url = deepcopy(base)
bad_download_url["items"][0]["download"]["url"] = "https://example.invalid/001.jpg"
bad_download_url["items"][0]["source"]["source_url"] = bad_download_url["items"][0]["download"]["url"]
add_case("stanford-mvs-bad-download-url", bad_download_url, "download.url must be a Stanford MVS HTTPS URL without params, query, or fragment")

bad_download_fragment = deepcopy(base)
bad_download_fragment["items"][0]["download"]["url"] = f'{bad_download_fragment["items"][0]["download"]["url"]}#fragment'
bad_download_fragment["items"][0]["source"]["source_url"] = bad_download_fragment["items"][0]["download"]["url"]
add_case("stanford-mvs-bad-download-fragment", bad_download_fragment, "download.url must be a Stanford MVS HTTPS URL without params, query, or fragment")

wrong_device_url = deepcopy(base)
wrong_device_url["items"][1]["download"]["url"] = wrong_device_url["items"][1]["download"]["url"].replace("/Droid/", "/Palm/")
wrong_device_url["items"][1]["source"]["source_url"] = wrong_device_url["items"][1]["download"]["url"]
add_case("stanford-mvs-wrong-device-url", wrong_device_url, "download.url must match Stanford MVS category/device/file")

missing_backlink_member = deepcopy(base)
missing_backlink_member["groups"][0]["members"].remove("stanford_mvs_book_covers_001_droid")
missing_backlink_member["groups"][0]["members"].append("stanford_mvs_cd_covers_001_palm")
missing_backlink_member["groups"][0]["queries"] = ["stanford_mvs_book_covers_001_reference"]
add_case("stanford-mvs-missing-backlink-member", missing_backlink_member, "groups[mvs_book_covers_001].members is missing backlink member stanford_mvs_book_covers_001_droid")

missing_reference_role = deepcopy(base)
missing_reference_role["groups"][0]["reference"] = "stanford_mvs_book_covers_001_droid"
add_case("stanford-mvs-missing-reference-role", missing_reference_role, "groups[mvs_book_covers_001].reference must reference an item with stanford_mvs.role=reference")

missing_query_listing = deepcopy(base)
missing_query_listing["groups"][0]["members"].append("stanford_mvs_cd_covers_001_palm")
missing_query_listing["groups"][0]["queries"] = ["stanford_mvs_cd_covers_001_palm"]
add_case("stanford-mvs-missing-query-listing", missing_query_listing, "groups[mvs_book_covers_001].queries must match query-role members")

duplicate_group_member = deepcopy(base)
duplicate_group_member["groups"][0]["members"].append(duplicate_group_member["groups"][0]["members"][0])
add_case("stanford-mvs-duplicate-group-member", duplicate_group_member, "groups[0].members must not contain duplicate item ids")

duplicate_group_query = deepcopy(base)
duplicate_group_query["groups"][0]["queries"].append(duplicate_group_query["groups"][0]["queries"][0])
add_case("stanford-mvs-duplicate-group-query", duplicate_group_query, "groups[0].queries must not contain duplicate item ids")

bad_stats = deepcopy(base)
bad_stats["selection_stats"]["item_count"] -= 1
add_case("stanford-mvs-bad-stats", bad_stats, "selection_stats must match computed stats")

bad_total_byte_size = deepcopy(base)
bad_total_byte_size["selection_stats"]["total_byte_size"] -= 1
add_case("stanford-mvs-bad-total-byte-size", bad_total_byte_size, "selection_stats must match computed stats")

unsupported_reason = deepcopy(base)
unsupported_reason["items"][0]["selection_reasons"].append("unexpected_reason")
add_case("stanford-mvs-unsupported-reason", unsupported_reason, "selection_reasons contains unsupported Stanford MVS reason")

for name, payload, expected in cases:
    path = Path(os.environ["TMP_TESTDATA"]) / f"{name}.json"
    path.write_text(json.dumps(payload), encoding="utf-8")
    result = subprocess.run(
        [sys.executable, "scripts/testdata/select-stanford-mvs.py", "--selection", str(path)],
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        check=False,
    )
    if result.returncode == 0:
        raise SystemExit(f"{name}: expected Stanford MVS selection validation to fail")
    if expected not in result.stderr:
        raise SystemExit(f"{name}: expected {expected!r} in stderr, got:\n{result.stderr}")
PY

TMP_TESTDATA="$tmp_testdata" python3 - <<'PY'
import json
import os
import subprocess
import sys
from copy import deepcopy
from pathlib import Path

base = json.loads(Path("testdata/selections/wikimedia_commons_standard.json").read_text(encoding="utf-8"))
cases = []


def add_case(name, payload, expected):
    cases.append((name, payload, expected))


missing_generated_from = deepcopy(base)
missing_generated_from["generated_from"] = {}
add_case("wikimedia-missing-generated-from", missing_generated_from, "generated_from must match pinned Wikimedia Commons API query metadata")

bool_schema_version = deepcopy(base)
bool_schema_version["schema_version"] = True
add_case("wikimedia-bool-schema-version", bool_schema_version, "schema_version must be 1")

bad_download_host = deepcopy(base)
bad_download_host["items"][0]["download"]["url"] = "https://example.invalid/Loading_16px.gif"
bad_download_host["items"][0]["source"]["source_url"] = bad_download_host["items"][0]["download"]["url"]
bad_download_host["items"][0]["commons"]["original_url"] = bad_download_host["items"][0]["download"]["url"]
add_case("wikimedia-bad-download-host", bad_download_host, "download.url must be a direct Wikimedia upload HTTPS URL")

bad_download_query = deepcopy(base)
bad_download_query["items"][0]["download"]["url"] = f'{bad_download_query["items"][0]["download"]["url"]}?download=1'
bad_download_query["items"][0]["source"]["source_url"] = bad_download_query["items"][0]["download"]["url"]
bad_download_query["items"][0]["commons"]["original_url"] = bad_download_query["items"][0]["download"]["url"]
add_case("wikimedia-bad-download-query", bad_download_query, "download.url must be a direct Wikimedia upload HTTPS URL")

bad_file_page = deepcopy(base)
bad_file_page["items"][0]["commons"]["file_page"] = "https://commons.wikimedia.org/wiki/Category:Animated_GIF_files"
bad_file_page["items"][0]["source"]["landing_url"] = bad_file_page["items"][0]["commons"]["file_page"]
add_case("wikimedia-bad-file-page", bad_file_page, "commons.file_page must be a Wikimedia Commons File: page URL")

unpinned_file_page = deepcopy(base)
unpinned_file_page["items"][0]["commons"]["file_page"] = "https://commons.wikimedia.org/wiki/File:Example.jpg"
unpinned_file_page["items"][0]["source"]["landing_url"] = unpinned_file_page["items"][0]["commons"]["file_page"]
add_case("wikimedia-unpinned-file-page", unpinned_file_page, "commons.file_page must match the pinned Wikimedia Commons item metadata")

swapped_file_page = deepcopy(base)
swapped_file_page["items"][0]["commons"]["file_page"] = base["items"][1]["commons"]["file_page"]
swapped_file_page["items"][0]["source"]["landing_url"] = swapped_file_page["items"][0]["commons"]["file_page"]
swapped_file_page["items"][1]["commons"]["file_page"] = base["items"][0]["commons"]["file_page"]
swapped_file_page["items"][1]["source"]["landing_url"] = swapped_file_page["items"][1]["commons"]["file_page"]
add_case("wikimedia-swapped-file-page", swapped_file_page, "commons.file_page must match the pinned Wikimedia Commons item metadata")

swapped_download_url = deepcopy(base)
swapped_download_url["items"][0]["download"]["url"] = base["items"][1]["download"]["url"]
swapped_download_url["items"][0]["source"]["source_url"] = swapped_download_url["items"][0]["download"]["url"]
swapped_download_url["items"][0]["commons"]["original_url"] = swapped_download_url["items"][0]["download"]["url"]
add_case("wikimedia-swapped-download-url", swapped_download_url, "download.url must match the pinned Wikimedia Commons item metadata")

duplicate_pageid = deepcopy(base)
duplicate_pageid["items"][1]["commons"]["pageid"] = duplicate_pageid["items"][0]["commons"]["pageid"]
duplicate_pageid["items"][1]["commons"]["short_url"] = duplicate_pageid["items"][0]["commons"]["short_url"]
add_case("wikimedia-duplicate-pageid", duplicate_pageid, "commons.pageid duplicates")

wrong_license = deepcopy(base)
wrong_license["items"][0]["source"]["license"] = "https://creativecommons.org/licenses/by-nc/4.0"
add_case("wikimedia-wrong-license", wrong_license, "source.license must match Commons license URL or public-domain declaration")

internally_consistent_non_free_license = deepcopy(base)
internally_consistent_non_free_license["items"][0]["source"]["license"] = "https://creativecommons.org/licenses/by-nc/4.0"
internally_consistent_non_free_license["items"][0]["source"]["license_name"] = "CC BY-NC 4.0"
internally_consistent_non_free_license["items"][0]["source"]["attribution"] = "Kingsdoggy; Loading 16px; Wikimedia Commons; CC BY-NC 4.0"
internally_consistent_non_free_license["items"][0]["commons"]["license_short_name"] = "CC BY-NC 4.0"
internally_consistent_non_free_license["items"][0]["commons"]["license_url"] = "https://creativecommons.org/licenses/by-nc/4.0"
internally_consistent_non_free_license["items"][0]["commons"]["usage_terms"] = "Creative Commons Attribution-NonCommercial 4.0"
add_case(
    "wikimedia-internally-consistent-non-free-license",
    internally_consistent_non_free_license,
    "commons.license_short_name must be an allowed free Commons license or public-domain declaration",
)

wrong_attribution_required = deepcopy(base)
wrong_attribution_required["items"][0]["commons"]["attribution_required"] = False
add_case("wikimedia-wrong-attribution-required", wrong_attribution_required, "commons.attribution_required must match the pinned Wikimedia Commons item metadata")

path_traversal = deepcopy(base)
path_traversal["items"][0]["relative_path"] = "photos/wikimedia_commons/../Loading_16px.gif"
add_case("wikimedia-path-traversal", path_traversal, "relative_path must be a safe relative path under photos/wikimedia_commons/")

missing_attribution_artist = deepcopy(base)
missing_attribution_artist["items"][0]["source"]["attribution"] = "Wikimedia Commons; CC BY-SA 4.0"
add_case("wikimedia-missing-attribution-artist", missing_attribution_artist, "source.attribution must include commons.artist")

altered_artist = deepcopy(base)
altered_artist["items"][0]["commons"]["artist"] = "Different Artist"
altered_artist["items"][0]["source"]["attribution"] = "Different Artist; Loading 16px; Wikimedia Commons; CC BY-SA 4.0"
add_case("wikimedia-altered-artist", altered_artist, "commons.artist must match the pinned Wikimedia Commons item metadata")

bad_mime_kind = deepcopy(base)
bad_mime_kind["items"][0]["commons"]["mime_type"] = "video/webm"
add_case("wikimedia-bad-mime-kind", bad_mime_kind, "commons.mime_type must match media_kind animated_image")

bad_stats = deepcopy(base)
bad_stats["selection_stats"]["total_byte_size"] -= 1
add_case("wikimedia-bad-stats", bad_stats, "selection_stats must match computed stats")

unsupported_reason = deepcopy(base)
unsupported_reason["items"][0]["selection_reasons"].append("unexpected_reason")
add_case("wikimedia-unsupported-reason", unsupported_reason, "selection_reasons contains unsupported Wikimedia Commons reason")

for name, payload, expected in cases:
    path = Path(os.environ["TMP_TESTDATA"]) / f"{name}.json"
    path.write_text(json.dumps(payload), encoding="utf-8")
    result = subprocess.run(
        [sys.executable, "scripts/testdata/select-wikimedia.py", "--selection", str(path)],
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        check=False,
    )
    if result.returncode == 0:
        raise SystemExit(f"{name}: expected Wikimedia Commons selection validation to fail")
    if expected not in result.stderr:
        raise SystemExit(f"{name}: expected {expected!r} in stderr, got:\n{result.stderr}")
PY

TMP_TESTDATA="$tmp_testdata" python3 - <<'PY'
import json
import os
import subprocess
import sys
from copy import deepcopy
from pathlib import Path

base = json.loads(Path("testdata/selections/lfw_faces.json").read_text(encoding="utf-8"))
cases = []


def add_case(name, payload, expected):
    cases.append((name, payload, expected))


missing_generated_from = deepcopy(base)
missing_generated_from["generated_from"] = {}
add_case("lfw-missing-generated-from", missing_generated_from, "generated_from must match pinned LFW archive metadata")

bool_schema_version = deepcopy(base)
bool_schema_version["schema_version"] = True
add_case("lfw-bool-schema-version", bool_schema_version, "schema_version must be 1")

bad_archive_url = deepcopy(base)
bad_archive_url["items"][0]["download"]["archive_url"] = "https://example.invalid/lfw.tgz"
bad_archive_url["items"][0]["source"]["source_url"] = f'{bad_archive_url["items"][0]["download"]["archive_url"]}#{bad_archive_url["items"][0]["download"]["archive_member"]}'
add_case("lfw-bad-archive-url", bad_archive_url, "download.archive_url must be the pinned scikit-learn Figshare LFW archive URL")

bad_member_path = deepcopy(base)
bad_member_path["items"][0]["download"]["archive_member"] = "../Aaron_Eckhart_0001.jpg"
bad_member_path["items"][0]["source"]["source_url"] = f'{bad_member_path["items"][0]["download"]["archive_url"]}#{bad_member_path["items"][0]["download"]["archive_member"]}'
add_case("lfw-bad-member-path", bad_member_path, "download.archive_member must be a safe relative archive path")

wrong_member_person = deepcopy(base)
wrong_member_person["items"][0]["download"]["archive_member"] = "lfw/Aaron_Guiel/Aaron_Guiel_0001.jpg"
wrong_member_person["items"][0]["source"]["source_url"] = f'{wrong_member_person["items"][0]["download"]["archive_url"]}#{wrong_member_person["items"][0]["download"]["archive_member"]}'
add_case("lfw-wrong-member-person", wrong_member_person, "download.archive_member must match selected LFW file")

duplicate_member = deepcopy(base)
duplicate_member["items"][1]["download"]["archive_member"] = duplicate_member["items"][0]["download"]["archive_member"]
duplicate_member["items"][1]["source"]["source_url"] = f'{duplicate_member["items"][1]["download"]["archive_url"]}#{duplicate_member["items"][1]["download"]["archive_member"]}'
add_case("lfw-duplicate-member", duplicate_member, "download duplicates archive member")

wrong_license = deepcopy(base)
wrong_license["items"][0]["source"]["license"] = "cc-by-4.0"
add_case("lfw-wrong-license", wrong_license, "source.license must be lfw-research-biometric-dataset")

wrong_sensitivity = deepcopy(base)
wrong_sensitivity["items"][0]["lfw"]["data_sensitivity"] = "public"
add_case("lfw-wrong-sensitivity", wrong_sensitivity, "lfw.data_sensitivity must be biometric")

missing_biometric_reason = deepcopy(base)
missing_biometric_reason["items"][0]["selection_reasons"] = [
    reason for reason in missing_biometric_reason["items"][0]["selection_reasons"] if reason != "biometric_opt_in_required"
]
add_case("lfw-missing-biometric-reason", missing_biometric_reason, "selection_reasons must include")

missing_backlink_member = deepcopy(base)
missing_backlink_member["groups"][2]["members"][1] = "lfw_aaron_eckhart_0001"
add_case("lfw-missing-backlink-member", missing_backlink_member, "groups[lfw_identity_abdullah_gul].members is missing backlink member lfw_abdullah_gul_0002")

bad_cluster_group = deepcopy(base)
bad_cluster_group["groups"][0]["expected_cluster"] = True
add_case("lfw-bad-cluster-group", bad_cluster_group, "expected_cluster true requires at least two members")

bad_stats = deepcopy(base)
bad_stats["selection_stats"]["total_byte_size"] -= 1
add_case("lfw-bad-stats", bad_stats, "selection_stats must match computed stats")

unsupported_reason = deepcopy(base)
unsupported_reason["items"][0]["selection_reasons"].append("unexpected_reason")
add_case("lfw-unsupported-reason", unsupported_reason, "selection_reasons contains unsupported LFW reason")

for name, payload, expected in cases:
    path = Path(os.environ["TMP_TESTDATA"]) / f"{name}.json"
    path.write_text(json.dumps(payload), encoding="utf-8")
    result = subprocess.run(
        [sys.executable, "scripts/testdata/select-lfw.py", "--selection", str(path)],
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        check=False,
    )
    if result.returncode == 0:
        raise SystemExit(f"{name}: expected LFW selection validation to fail")
    if expected not in result.stderr:
        raise SystemExit(f"{name}: expected {expected!r} in stderr, got:\n{result.stderr}")
PY

if python3 scripts/testdata/setup-testdata.py --profile faces --dry-run >"$tmp_testdata/faces.out" 2>"$tmp_testdata/faces.err"; then
  echo "Expected faces profile to require --accept-biometric-data." >&2
  exit 1
fi

if ! grep -q -- '--accept-biometric-data' "$tmp_testdata/faces.err"; then
  echo "Faces profile gate did not mention --accept-biometric-data." >&2
  cat "$tmp_testdata/faces.err" >&2
  exit 1
fi

python3 scripts/testdata/setup-testdata.py --profile faces --accept-biometric-data --dry-run >/dev/null

if python3 scripts/testdata/setup-testdata.py --profile video --dry-run >"$tmp_testdata/video.out" 2>"$tmp_testdata/video.err"; then
  echo "Expected video profile to require --accept-research-video-terms." >&2
  exit 1
fi

if ! grep -q -- '--accept-research-video-terms' "$tmp_testdata/video.err"; then
  echo "Video profile gate did not mention --accept-research-video-terms." >&2
  cat "$tmp_testdata/video.err" >&2
  exit 1
fi

python3 scripts/testdata/setup-testdata.py --profile video --accept-research-video-terms --dry-run >/dev/null

if python3 scripts/testdata/setup-testdata.py --profile all --dry-run >"$tmp_testdata/all.out" 2>"$tmp_testdata/all.err"; then
  echo "Expected all profile to require --accept-licenses." >&2
  exit 1
fi

if ! grep -q -- '--accept-licenses' "$tmp_testdata/all.err"; then
  echo "All profile gate did not mention --accept-licenses." >&2
  cat "$tmp_testdata/all.err" >&2
  exit 1
fi

python3 scripts/testdata/setup-testdata.py --profile all --accept-licenses --dry-run >/dev/null

printf 'minnex-testdata-sha256\n' >"$tmp_testdata/source.bin"
source_sha=$(
  python3 - "$tmp_testdata/source.bin" <<'PY'
import hashlib
import sys
from pathlib import Path

print(hashlib.sha256(Path(sys.argv[1]).read_bytes()).hexdigest())
PY
)
source_uri=$(
  python3 - "$tmp_testdata/source.bin" <<'PY'
import sys
from pathlib import Path

print(Path(sys.argv[1]).resolve().as_uri())
PY
)
source_loopback_uri=$(
  python3 - "$source_uri" <<'PY'
import sys
from urllib.parse import urlsplit, urlunsplit

uri = urlsplit(sys.argv[1])
print(urlunsplit((uri.scheme, "127.0.0.1", uri.path, uri.query, uri.fragment)))
PY
)
download_manifest_root="$tmp_testdata/download-manifests"
python3 - "$download_manifest_root" <<'PY'
import json
import shutil
import sys
from pathlib import Path

manifest_root = Path(sys.argv[1])
manifest_root.mkdir(parents=True, exist_ok=True)
shutil.copyfile("testdata/manifests/corpus-manifest.schema.json", manifest_root / "corpus-manifest.schema.json")
shutil.copyfile("testdata/manifests/group-manifest.schema.json", manifest_root / "group-manifest.schema.json")
source_manifest = json.loads(Path("testdata/manifests/standard.manifest.json").read_text(encoding="utf-8"))
item = dict(source_manifest["items"][0])
item.pop("download", None)
source_manifest["items"] = [item]
(manifest_root / "standard.manifest.json").write_text(json.dumps(source_manifest, indent=2) + "\n", encoding="utf-8")
source_groups = json.loads(Path("testdata/manifests/standard.groups.json").read_text(encoding="utf-8"))
source_groups["duplicate_groups"] = []
source_groups["similarity_groups"] = []
source_groups["related_asset_groups"] = []
(manifest_root / "standard.groups.json").write_text(json.dumps(source_groups, indent=2) + "\n", encoding="utf-8")
PY
python3 scripts/testdata/setup-testdata.py \
  --profile standard \
  --corpus-root "$tmp_testdata/corpora" \
  --cache-root "$tmp_testdata/cache" \
  --manifest-root "$download_manifest_root" \
  --download-url "$source_uri" \
  --download-name source.bin \
  --download-sha256 "$source_sha" \
  --verify-file "$tmp_testdata/source.bin" \
  --expected-sha256 "$source_sha" >/dev/null

state_file="$tmp_testdata/corpora/standard/.setup-state.json"
STATE_FILE="$state_file" TESTDATA_ROOT="$tmp_testdata/corpora/standard" python3 - <<'PY'
import json
import os
from pathlib import Path

state = json.loads(Path(os.environ["STATE_FILE"]).read_text(encoding="utf-8"))
expected = {
    "MINNEX_LIBRARY_SOURCE_ROOT": str(Path(os.environ["TESTDATA_ROOT"]).resolve()),
    "MINNEX_PROCESSING_PROFILE": "offline-validation",
    "MINNEX_DISABLE_NETWORK": "1",
}
if state.get("test_environment") != expected:
    raise SystemExit(f"Unexpected offline test environment: {state.get('test_environment')!r}")
PY

dry_run_env="$tmp_testdata/dry-run-env.out"
python3 scripts/testdata/setup-testdata.py \
  --profile standard \
  --corpus-root "$tmp_testdata/corpora" \
  --cache-root "$tmp_testdata/cache" \
  --dry-run >"$dry_run_env"

for required in \
  'MINNEX_LIBRARY_SOURCE_ROOT=' \
  'MINNEX_PROCESSING_PROFILE=offline-validation' \
  'MINNEX_DISABLE_NETWORK=1'; do
  if ! grep -q "$required" "$dry_run_env"; then
    echo "Dry-run output missing offline test environment entry: $required" >&2
    cat "$dry_run_env" >&2
    exit 1
  fi
done

if MINNEX_DISABLE_NETWORK=1 python3 scripts/testdata/setup-testdata.py \
  --profile standard \
  --corpus-root "$tmp_testdata/offline-corpora" \
  --cache-root "$tmp_testdata/offline-cache" \
  --manifest-root "$download_manifest_root" \
  --download-url "https://example.invalid/source.bin" \
  --download-name source.bin \
  >"$tmp_testdata/offline.out" 2>"$tmp_testdata/offline.err"; then
  echo "Expected MINNEX_DISABLE_NETWORK=1 to block network downloads." >&2
  exit 1
fi

if ! grep -q 'MINNEX_DISABLE_NETWORK is enabled and blocks network downloads' "$tmp_testdata/offline.err"; then
  echo "Offline guard failure did not mention MINNEX_DISABLE_NETWORK." >&2
  cat "$tmp_testdata/offline.err" >&2
  exit 1
fi

if MINNEX_DISABLE_NETWORK=1 python3 scripts/testdata/setup-testdata.py \
  --profile standard \
  --corpus-root "$tmp_testdata/offline-remote-file-corpora" \
  --cache-root "$tmp_testdata/offline-remote-file-cache" \
  --manifest-root "$download_manifest_root" \
  --download-url "file://remote-host/source.bin" \
  --download-name source.bin \
  >"$tmp_testdata/offline-remote-file.out" 2>"$tmp_testdata/offline-remote-file.err"; then
  echo "Expected MINNEX_DISABLE_NETWORK=1 to block remote file:// downloads." >&2
  exit 1
fi

if ! grep -q 'MINNEX_DISABLE_NETWORK is enabled and blocks network downloads' "$tmp_testdata/offline-remote-file.err"; then
  echo "Remote file offline guard failure did not mention MINNEX_DISABLE_NETWORK." >&2
  cat "$tmp_testdata/offline-remote-file.err" >&2
  exit 1
fi

MINNEX_DISABLE_NETWORK=1 python3 scripts/testdata/setup-testdata.py \
  --profile standard \
  --corpus-root "$tmp_testdata/offline-file-corpora" \
  --cache-root "$tmp_testdata/offline-file-cache" \
  --manifest-root "$download_manifest_root" \
  --download-url "$source_uri" \
  --download-name source.bin \
  --download-sha256 "$source_sha" >/dev/null

MINNEX_DISABLE_NETWORK=1 python3 scripts/testdata/setup-testdata.py \
  --profile standard \
  --corpus-root "$tmp_testdata/offline-loopback-file-corpora" \
  --cache-root "$tmp_testdata/offline-loopback-file-cache" \
  --manifest-root "$download_manifest_root" \
  --download-url "$source_loopback_uri" \
  --download-name source.bin \
  --dry-run >/dev/null

bad_sha=0000000000000000000000000000000000000000000000000000000000000000
if python3 scripts/testdata/setup-testdata.py \
  --profile standard \
  --corpus-root "$tmp_testdata/bad-corpora" \
  --cache-root "$tmp_testdata/bad-cache" \
  --manifest-root "$download_manifest_root" \
  --download-url "$source_uri" \
  --download-name source.bin \
  --download-sha256 "$bad_sha" \
  >"$tmp_testdata/bad.out" 2>"$tmp_testdata/bad.err"; then
  echo "Expected SHA-256 mismatch validation to fail." >&2
  exit 1
fi

if ! grep -q "expected $bad_sha, actual $source_sha" "$tmp_testdata/bad.err"; then
  echo "SHA-256 mismatch did not include expected and actual digests." >&2
  cat "$tmp_testdata/bad.err" >&2
  exit 1
fi

TMP_TESTDATA="$tmp_testdata" python3 - <<'PY'
import hashlib
import importlib.util
import json
import os
import subprocess
import sys
from copy import deepcopy
from pathlib import Path

tmp = Path(os.environ["TMP_TESTDATA"])
corpus_root = tmp / "derived-corpora"
corpus_dir = corpus_root / "standard"
source_path = corpus_dir / "photos" / "derived" / "source.bin"
output_path = corpus_dir / "photos" / "derived" / "output.bin"
state_path = corpus_dir / ".setup-state.json"
manifest_path = tmp / "derived.manifest.json"
source_bytes = b"minnex-derived-source\n"
output_bytes = source_bytes + b"derived\n"
source_path.parent.mkdir(parents=True, exist_ok=True)
source_path.write_bytes(source_bytes)

corpus_schema = json.loads(Path("testdata/manifests/corpus-manifest.schema.json").read_text(encoding="utf-8"))
capability_names = corpus_schema["$defs"]["capabilities"]["required"]


def synthetic_capabilities():
    capabilities = {
        name: {"state": "not_applicable", "reason": "synthetic materializer fixture does not assert this capability"}
        for name in capability_names
    }
    capabilities["file_discovery"] = {
        "state": "required",
        "source": "manifest relative_path",
        "assertion": "materializer fixture exists at the declared relative path",
    }
    capabilities["content_hash"] = {
        "state": "required",
        "source": "manifest sha256",
        "assertion": "materializer fixture bytes match the declared SHA-256",
    }
    capabilities["failure_classification"] = {
        "state": "allowed",
        "reason": "synthetic materializer fixture is used only for setup failure-path tests",
    }
    return capabilities

sys.path.insert(0, str(Path("scripts/testdata").resolve()))
materializer_path = Path("scripts/testdata/materialize-derived-media.py")
materializer_spec = importlib.util.spec_from_file_location("materialize_derived_media", materializer_path)
if materializer_spec is None or materializer_spec.loader is None:
    raise SystemExit(f"Unable to import {materializer_path}")
materializer = importlib.util.module_from_spec(materializer_spec)
sys.modules[materializer_spec.name] = materializer
materializer_spec.loader.exec_module(materializer)

def ebml_size(payload):
    if len(payload) >= 127:
        raise SystemExit(f"Synthetic EBML payload is too large for one-byte size: {len(payload)}")
    return bytes([0x80 | len(payload)])


volatile_mkv_path = tmp / "volatile.mkv"
doctype = bytes.fromhex("4282") + ebml_size(bytes.fromhex("bf84")) + bytes.fromhex("bf84")
segment_uid = bytes.fromhex("73a490") + (b"\x11" * 16)
track_uid = bytes.fromhex("73c588") + (b"\x22" * 8)
track_entry = bytes.fromhex("ae") + ebml_size(track_uid) + track_uid
tracks = bytes.fromhex("1654ae6b") + ebml_size(track_entry) + track_entry
tag_track_uid = bytes.fromhex("63c581") + b"\x33"
targets = bytes.fromhex("63c0") + ebml_size(tag_track_uid) + tag_track_uid
tag = bytes.fromhex("7373") + ebml_size(targets) + targets
tags = bytes.fromhex("1254c367") + ebml_size(tag) + tag
cluster = bytes.fromhex("1f43b67580")
segment_payload = doctype + segment_uid + tracks + tags + cluster
volatile_mkv_bytes = bytes.fromhex("18538067") + ebml_size(segment_payload) + segment_payload
volatile_mkv_path.write_bytes(volatile_mkv_bytes)
materializer.normalize_matroska_determinism(volatile_mkv_path, 0)
normalized_mkv_bytes = volatile_mkv_path.read_bytes()
expected_segment_uid = bytes.fromhex("73a490") + (b"\x00" * 16)
expected_track_uid = bytes.fromhex("73c588") + (b"\x00" * 8)
expected_track_entry = bytes.fromhex("ae") + ebml_size(expected_track_uid) + expected_track_uid
expected_tracks = bytes.fromhex("1654ae6b") + ebml_size(expected_track_entry) + expected_track_entry
expected_tag_track_uid = bytes.fromhex("63c581") + b"\x00"
expected_targets = bytes.fromhex("63c0") + ebml_size(expected_tag_track_uid) + expected_tag_track_uid
expected_tag = bytes.fromhex("7373") + ebml_size(expected_targets) + expected_targets
expected_tags = bytes.fromhex("1254c367") + ebml_size(expected_tag) + expected_tag
expected_segment_payload = doctype + expected_segment_uid + expected_tracks + expected_tags + cluster
expected_mkv_bytes = bytes.fromhex("18538067") + ebml_size(expected_segment_payload) + expected_segment_payload
if normalized_mkv_bytes != expected_mkv_bytes:
    raise SystemExit(f"Matroska UID normalization produced unexpected bytes: {normalized_mkv_bytes.hex()}")
materializer.normalize_matroska_determinism(volatile_mkv_path, 0)
if volatile_mkv_path.read_bytes() != expected_mkv_bytes:
    raise SystemExit("Matroska UID normalization was not idempotent")

crc_mkv_path = tmp / "crc.mkv"
crc_mkv_path.write_bytes(bytes.fromhex("bf8400000000") + volatile_mkv_bytes)
try:
    materializer.normalize_matroska_determinism(crc_mkv_path, 0)
except RuntimeError as exc:
    if "CRC-free output" not in str(exc):
        raise SystemExit(f"Matroska CRC rejection returned the wrong error: {exc}") from exc
else:
    raise SystemExit("Matroska UID normalization accepted CRC-protected bytes")

clusterless_mkv_path = tmp / "clusterless.mkv"
clusterless_mkv_path.write_bytes(volatile_mkv_bytes.replace(cluster, b""))
try:
    materializer.normalize_matroska_determinism(clusterless_mkv_path, 0)
except RuntimeError as exc:
    if "could not locate the first Cluster element" not in str(exc):
        raise SystemExit(f"Matroska missing-Cluster rejection returned the wrong error: {exc}") from exc
else:
    raise SystemExit("Matroska UID normalization accepted clusterless bytes")

fake_decoder = tmp / "fake-decoder"
fake_decoder.write_text(
    "#!/usr/bin/env python3\n"
    "from pathlib import Path\n"
    "import sys\n"
    "output = Path(sys.argv[1])\n"
    "if not output.exists():\n"
    "    print('Output not found', file=sys.stderr)\n"
    "    raise SystemExit(1)\n",
    encoding="utf-8",
)
fake_decoder.chmod(0o755)

base_manifest = {
    "schema_version": 1,
    "corpus_id": "standard",
    "items": [
        {
            "id": "std_source_bin",
            "relative_path": "photos/derived/source.bin",
            "media_class": "native_real",
            "kind": "test_fixture",
            "format": "bin",
            "sha256": hashlib.sha256(source_bytes).hexdigest(),
            "byte_size": len(source_bytes),
            "source": {
                "dataset": "validate-test-media-corpus synthetic",
                "source_url": "file://validate-test-media-corpus/source.bin",
                "license": "synthetic-test-only",
                "attribution": "validate-test-media-corpus",
                "redistribution": "not_applicable",
            },
            "expected": {"capabilities": synthetic_capabilities()},
        },
        {
            "id": "std_derived_bin",
            "relative_path": "photos/derived/output.bin",
            "media_class": "derived_real",
            "kind": "test_fixture",
            "format": "bin",
            "sha256": hashlib.sha256(output_bytes).hexdigest(),
            "byte_size": len(output_bytes),
            "derived_from": {
                "item_id": "std_source_bin",
                "relative_path": "photos/derived/source.bin",
                "sha256": hashlib.sha256(source_bytes).hexdigest(),
            },
            "conversion": {
                "reason": "validate materialize-derived-media.py engine without format recipes",
                "tool": sys.executable,
                "tool_version": "validate-test-media-corpus synthetic command",
                "command": [
                    sys.executable,
                    "-c",
                    "from pathlib import Path; import sys; Path(sys.argv[2]).write_bytes(Path(sys.argv[1]).read_bytes() + b'derived\\n')",
                    "{source}",
                    "{output}",
                ],
                "decode_verification": {
                    "tool": sys.executable,
                    "command": [sys.executable, str(fake_decoder), "{output}"],
                },
            },
            "expected": {"capabilities": synthetic_capabilities()},
        }
    ],
}

DERIVED_INDEX = 1


def write_manifest(payload):
    manifest_path.write_text(json.dumps(payload), encoding="utf-8")


def run_materializer(*extra_args, env=None):
    return subprocess.run(
        [
            sys.executable,
            "scripts/testdata/materialize-derived-media.py",
            "--profile",
            "standard",
            "--corpus-root",
            str(corpus_root),
            "--manifest",
            str(manifest_path),
            *extra_args,
        ],
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        check=False,
        env=env,
    )


write_manifest(base_manifest)
result = run_materializer("--dry-run")
if result.returncode != 0 or "1 planned" not in result.stdout:
    raise SystemExit(f"Expected derived-media dry-run to plan one item, got rc={result.returncode}\nSTDOUT:\n{result.stdout}\nSTDERR:\n{result.stderr}")
if output_path.exists():
    raise SystemExit("Derived-media dry-run unexpectedly wrote output")

state_path.write_text(json.dumps({"pending_steps": ["derived_media_materialization", "other_step"]}), encoding="utf-8")
result = run_materializer()
if result.returncode != 0 or "1 materialized" not in result.stdout:
    raise SystemExit(f"Expected derived-media materialization, got rc={result.returncode}\nSTDOUT:\n{result.stdout}\nSTDERR:\n{result.stderr}")
if hashlib.sha256(output_path.read_bytes()).hexdigest() != base_manifest["items"][DERIVED_INDEX]["sha256"]:
    raise SystemExit("Derived-media output SHA-256 mismatch after materialization")
state = json.loads(state_path.read_text(encoding="utf-8"))
if state.get("derived_media", {}).get("declared") != 1 or state.get("derived_media", {}).get("materialized") != 1:
    raise SystemExit(f"Derived-media setup state was not updated after materialization: {state}")
if "derived_media_materialization" in state.get("pending_steps", []):
    raise SystemExit(f"Derived-media setup state did not clear pending step: {state}")

result = run_materializer()
if result.returncode != 0 or "1 already valid" not in result.stdout:
    raise SystemExit(f"Expected derived-media idempotent skip, got rc={result.returncode}\nSTDOUT:\n{result.stdout}\nSTDERR:\n{result.stderr}")

output_path.write_bytes(b"tampered\n")
result = run_materializer("--dry-run")
if result.returncode != 0 or "1 planned" not in result.stdout or "1 would repair" not in result.stdout:
    raise SystemExit(f"Expected derived-media dry-run to report planned repair, got rc={result.returncode}\nSTDOUT:\n{result.stdout}\nSTDERR:\n{result.stderr}")
if output_path.read_bytes() != b"tampered\n":
    raise SystemExit("Derived-media dry-run unexpectedly repaired tampered output")

result = run_materializer()
if result.returncode != 0 or "1 repaired" not in result.stdout:
    raise SystemExit(f"Expected derived-media tamper repair, got rc={result.returncode}\nSTDOUT:\n{result.stdout}\nSTDERR:\n{result.stderr}")
if hashlib.sha256(output_path.read_bytes()).hexdigest() != base_manifest["items"][DERIVED_INDEX]["sha256"]:
    raise SystemExit("Derived-media output SHA-256 mismatch after repair")

bad_path = deepcopy(base_manifest)
bad_path["items"][DERIVED_INDEX]["relative_path"] = "photos/derived/../output.bin"
write_manifest(bad_path)
result = run_materializer("--dry-run")
if result.returncode == 0 or "relative_path must be a safe relative path" not in result.stderr:
    raise SystemExit(f"Expected unsafe derived-media output path to fail, got rc={result.returncode}\nSTDERR:\n{result.stderr}")

duplicate_native_path = deepcopy(base_manifest)
duplicate_native_path["items"][DERIVED_INDEX]["relative_path"] = "photos/derived/source.bin"
write_manifest(duplicate_native_path)
result = run_materializer("--dry-run")
if result.returncode == 0 or "relative_path duplicates" not in result.stderr:
    raise SystemExit(f"Expected derived-media output path collision to fail, got rc={result.returncode}\nSTDERR:\n{result.stderr}")

casefold_collision = deepcopy(base_manifest)
casefold_collision["items"].append(
    {
        "id": "std_casefold_bin",
        "relative_path": "photos/derived/OUTPUT.bin",
        "media_class": "native_real",
        "kind": "test_fixture",
        "format": "bin",
        "sha256": hashlib.sha256(source_bytes).hexdigest(),
        "byte_size": len(source_bytes),
    }
)
write_manifest(casefold_collision)
result = run_materializer("--dry-run")
if result.returncode == 0 or "case-insensitive collision" not in result.stderr:
    raise SystemExit(f"Expected case-insensitive derived-media collision to fail, got rc={result.returncode}\nSTDERR:\n{result.stderr}")

dangling_source = deepcopy(base_manifest)
dangling_source["items"][DERIVED_INDEX]["derived_from"]["item_id"] = "missing_source_bin"
write_manifest(dangling_source)
result = run_materializer("--dry-run")
if result.returncode == 0 or "derived_from.item_id does not reference a manifest item" not in result.stderr:
    raise SystemExit(f"Expected dangling derived-media source to fail, got rc={result.returncode}\nSTDERR:\n{result.stderr}")

missing_source_id = deepcopy(base_manifest)
missing_source_id["items"][DERIVED_INDEX]["derived_from"]["item_id"] = ""
write_manifest(missing_source_id)
result = run_materializer("--dry-run")
if (
    result.returncode == 0
    or "derived_from.item_id must be a non-empty string" not in result.stderr
    or "derived_from.item_id must reference a different manifest item" in result.stderr
):
    raise SystemExit(f"Expected missing derived-media source id to report only the required-field error, got rc={result.returncode}\nSTDERR:\n{result.stderr}")

mismatched_source_sha = deepcopy(base_manifest)
mismatched_source_sha["items"][DERIVED_INDEX]["derived_from"]["sha256"] = "0" * 64
write_manifest(mismatched_source_sha)
result = run_materializer("--dry-run")
if result.returncode == 0 or "derived_from.sha256 must match" not in result.stderr:
    raise SystemExit(f"Expected mismatched derived-media source SHA to fail, got rc={result.returncode}\nSTDERR:\n{result.stderr}")

network_conversion = deepcopy(base_manifest)
network_conversion["items"][DERIVED_INDEX]["conversion"]["requires_network"] = True
write_manifest(network_conversion)
network_env = dict(os.environ)
network_env["MINNEX_DISABLE_NETWORK"] = "1"
result = run_materializer("--dry-run", env=network_env)
if result.returncode == 0 or "MINNEX_DISABLE_NETWORK is enabled; refusing network conversion" not in result.stderr:
    raise SystemExit(f"Expected disabled-network derived-media conversion to fail, got rc={result.returncode}\nSTDERR:\n{result.stderr}")

bad_command = deepcopy(base_manifest)
bad_command["items"][DERIVED_INDEX]["conversion"]["command"] = [sys.executable, "-c", "pass", "{source}"]
write_manifest(bad_command)
result = run_materializer("--dry-run")
if result.returncode == 0 or "conversion.command must include an {output} placeholder" not in result.stderr:
    raise SystemExit(f"Expected missing output placeholder to fail, got rc={result.returncode}\nSTDERR:\n{result.stderr}")

unavailable_required = deepcopy(base_manifest)
unavailable_required["items"][DERIVED_INDEX]["conversion"] = {"available": False, "unavailable_reason": "synthetic converter disabled"}
write_manifest(unavailable_required)
result = run_materializer("--dry-run")
if result.returncode == 0 or "required derived media is unavailable" not in result.stderr:
    raise SystemExit(f"Expected required unavailable derived media to fail, got rc={result.returncode}\nSTDERR:\n{result.stderr}")

unavailable_optional = deepcopy(unavailable_required)
unavailable_optional["items"][DERIVED_INDEX]["required"] = False
write_manifest(unavailable_optional)
result = run_materializer("--dry-run")
if result.returncode != 0 or "1 unavailable" not in result.stdout:
    raise SystemExit(f"Expected optional unavailable derived media to pass, got rc={result.returncode}\nSTDOUT:\n{result.stdout}\nSTDERR:\n{result.stderr}")

unavailable_bad_decode = deepcopy(unavailable_optional)
unavailable_bad_decode["items"][DERIVED_INDEX]["conversion"]["decode_verification"] = {}
write_manifest(unavailable_bad_decode)
result = run_materializer("--dry-run")
if result.returncode == 0 or "conversion.decode_verification must define tool and command" not in result.stderr:
    raise SystemExit(f"Expected unavailable derived-media decode metadata to be validated, got rc={result.returncode}\nSTDERR:\n{result.stderr}")

decode_base_manifest = deepcopy(base_manifest)
fake_decoder.write_text(
    "#!/usr/bin/env python3\n"
    "from pathlib import Path\n"
    "import sys\n"
    "if len(sys.argv) > 1 and sys.argv[1] == '--version':\n"
    "    print('fake-decoder 1.0.0')\n"
    "    raise SystemExit(0)\n"
    "output = Path(sys.argv[1])\n"
    "if not output.exists():\n"
    "    print('Output not found', file=sys.stderr)\n"
    "    raise SystemExit(1)\n"
    "if output.read_bytes() == b'tampered\\n':\n"
    "    print('Tampered output detected', file=sys.stderr)\n"
    "    raise SystemExit(1)\n",
    encoding="utf-8",
)
fake_decoder.chmod(0o755)
write_manifest(decode_base_manifest)
result = run_materializer()
if result.returncode != 0 or "1 already valid" not in result.stdout or "1 decoder verified" not in result.stdout:
    raise SystemExit(f"Expected derived-media skip with decode verification, got rc={result.returncode}\nSTDOUT:\n{result.stdout}\nSTDERR:\n{result.stderr}")
state = json.loads(state_path.read_text(encoding="utf-8"))
if state.get("derived_media", {}).get("decoder_verified") != 1:
    raise SystemExit(f"Expected decoder_verified=1 in setup state, got {state!r}")

output_path.write_bytes(b"tampered\n")
result = run_materializer()
if result.returncode != 0 or "1 repaired" not in result.stdout or "1 decoder verified" not in result.stdout:
    raise SystemExit(f"Expected derived-media tamper repair with decode verification, got rc={result.returncode}\nSTDOUT:\n{result.stdout}\nSTDERR:\n{result.stderr}")

failing_decoder = tmp / "failing-decoder"
failing_decoder.write_text(
    "#!/usr/bin/env python3\n"
    "import sys\n"
    "print('decoder rejected fixture', file=sys.stderr)\n"
    "raise SystemExit(7)\n",
    encoding="utf-8",
)
failing_decoder.chmod(0o755)
failing_decode_manifest = deepcopy(decode_base_manifest)
failing_decode_manifest["items"][DERIVED_INDEX]["conversion"]["decode_verification"] = {
    "tool": sys.executable,
    "command": [sys.executable, str(failing_decoder), "{output}"],
}
write_manifest(failing_decode_manifest)
output_path.write_bytes(b"tampered\n")
result = run_materializer()
if result.returncode == 0 or "decoder verification failed" not in result.stderr:
    raise SystemExit(f"Expected failing decode verification to fail materialization, got rc={result.returncode}\nSTDERR:\n{result.stderr}")
if output_path.read_bytes() != b"tampered\n":
    raise SystemExit("Failing decode verification unexpectedly replaced the final output")

bad_decode_manifest = deepcopy(decode_base_manifest)
bad_decode_manifest["items"][DERIVED_INDEX]["conversion"]["decode_verification"]["command"] = ["sh", "-c", "cat {output}"]
bad_decode_manifest["items"][DERIVED_INDEX]["conversion"]["decode_verification"]["tool"] = "sh"
write_manifest(bad_decode_manifest)
result = run_materializer("--dry-run")
if result.returncode == 0 or "shell interpreter" not in result.stderr:
    raise SystemExit(f"Expected decode verification shell interpreter rejection, got rc={result.returncode}\nSTDERR:\n{result.stderr}")

missing_output_decode = deepcopy(decode_base_manifest)
missing_output_decode["items"][DERIVED_INDEX]["conversion"]["decode_verification"]["command"] = [str(fake_decoder)]
write_manifest(missing_output_decode)
result = run_materializer("--dry-run")
if result.returncode == 0 or "decode_verification.command must include an {output} placeholder" not in result.stderr:
    raise SystemExit(f"Expected decode verification missing output placeholder rejection, got rc={result.returncode}\nSTDERR:\n{result.stderr}")

write_manifest(base_manifest)
state_path.write_text("{invalid-json", encoding="utf-8")
result = run_materializer()
if result.returncode != 0 or "Warning: unable to update" not in result.stderr:
    raise SystemExit(f"Expected invalid setup-state warning without materialization failure, got rc={result.returncode}\nSTDOUT:\n{result.stdout}\nSTDERR:\n{result.stderr}")
PY

echo "test media corpus validation passed."
