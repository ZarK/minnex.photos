#!/usr/bin/env python3
"""Exercise resolution expectation validation without media tools or network access."""

from __future__ import annotations

import copy
import importlib.util
import sys
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
MODULE_PATH = ROOT / "scripts" / "testdata" / "validate-expected-output-manifests.py"

spec = importlib.util.spec_from_file_location("expected_output_validator", MODULE_PATH)
if spec is None or spec.loader is None:
    raise SystemExit("Unable to load expected-output validator")
validator = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = validator
spec.loader.exec_module(validator)

corpus_manifests = validator.load_corpus_manifests(ROOT / "testdata" / "manifests")
group_manifests = validator.load_group_manifests(ROOT / "testdata" / "manifests")
path = ROOT / "testdata" / "expected" / "resolution" / "standard.expected.json"
payload = validator.load_json_object(path)

stale_field = copy.deepcopy(payload)
stale_field["items"][0]["resolution_expectations"]["mime_type"]["selected_source"]["raw_field"] = "File:MissingCanonicalMetadata"
errors = validator.validate_expected_payload(path, stale_field, corpus_manifests, group_manifests, ROOT / "testdata" / "fixtures")
if not any("stale or missing" in error for error in errors):
    raise SystemExit(f"Expected stale raw-field reference rejection, got: {errors}")

wrong_source = copy.deepcopy(payload)
wrong_source["items"][0]["resolution_expectations"]["mime_type"]["selected_source"]["source_file"] = "photos/other-file.jpg"
errors = validator.validate_expected_payload(path, wrong_source, corpus_manifests, group_manifests, ROOT / "testdata" / "fixtures")
if not any("source_file must match" in error for error in errors):
    raise SystemExit(f"Expected cross-file source rejection, got: {errors}")

print("Resolution expectation validation tests passed.")
