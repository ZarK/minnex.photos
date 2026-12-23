#!/usr/bin/env python3
"""Report local media tool setup for Minnex.Photos test data work."""

from __future__ import annotations

import argparse
import sys

import media_tools


SUPPORTED_PROFILES = (
    "standard",
    "extended-formats",
    "realworld",
    "retrieval",
    "faces",
    "video",
    "all",
)


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Check local media tools required by test media corpus setup.")
    parser.add_argument(
        "--profile",
        choices=SUPPORTED_PROFILES,
        default="all",
        help="Corpus profile capability set to check. Defaults to all media setup tools.",
    )
    parser.add_argument("--json", action="store_true", help="Print machine-readable status JSON.")
    parser.add_argument("--timeout", type=int, default=15, help="Per-tool version command timeout in seconds.")
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    if args.timeout <= 0:
        print("--timeout must be a positive integer", file=sys.stderr)
        return 2
    tool_names = media_tools.required_tool_names_for_profile(args.profile)
    statuses = media_tools.statuses_for_tools(tool_names, timeout=args.timeout)
    if args.json:
        print(media_tools.statuses_json(statuses), end="")
    else:
        print(f"Media tool status for profile {args.profile}:")
        media_tools.print_status_report(statuses)
    return 0 if all(status.ok for status in statuses) else 1


if __name__ == "__main__":
    raise SystemExit(main())
