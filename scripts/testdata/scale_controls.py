"""Shared deterministic controls for generated scale corpora."""

from __future__ import annotations

import math
from collections.abc import Callable, Sequence
from typing import TypeVar

T = TypeVar("T")

ASSIGNMENT_STRATEGY_VERSION = 1
DUPLICATE_DENSITY_ERROR = "--duplicate-density must be between 0.0 and 1.0"
FACET_CARDINALITY_ERROR = "--facet-cardinality must be a non-negative integer"


def validate_duplicate_density(value: float) -> float:
    if not isinstance(value, float) or not math.isfinite(value) or value < 0.0 or value > 1.0:
        raise ValueError(DUPLICATE_DENSITY_ERROR)
    return value


def validate_facet_cardinality(value: int) -> int:
    if type(value) is not int or value < 0:
        raise ValueError(FACET_CARDINALITY_ERROR)
    return value


def duplicate_item_count(items: int, duplicate_density: float) -> int:
    """Return the requested duplicate-member count representable by groups of at least two."""
    count = int(math.floor(items * duplicate_density + 1e-9))
    if count == 1:
        return 0
    return count


def duplicate_group_sizes(items: int, duplicate_density: float) -> list[int]:
    """Split duplicate members into deterministic exact-content groups.

    Groups are usually pairs, but a trailing requested count of three remains one
    3-member group so odd full-density requests such as 3/3 stay representable.
    """
    remaining = duplicate_item_count(items, duplicate_density)
    sizes: list[int] = []
    while remaining >= 2:
        if remaining == 3:
            sizes.append(3)
            remaining = 0
        else:
            sizes.append(2)
            remaining -= 2
    return sizes


def template_assignments(items: int, templates: Sequence[T], duplicate_density: float) -> list[T]:
    """Assign templates while avoiding extra duplicates when enough templates exist."""
    if not templates:
        raise ValueError("templates must not be empty")

    assignments: list[T] = []
    next_template_index = 0
    for group_size in duplicate_group_sizes(items, duplicate_density):
        template = templates[next_template_index % len(templates)]
        assignments.extend([template] * group_size)
        next_template_index += 1

    while len(assignments) < items:
        assignments.append(templates[next_template_index % len(templates)])
        next_template_index += 1
    return assignments


def duplicate_index_groups(assignments: Sequence[T], key: Callable[[T], str]) -> list[list[int]]:
    """Group assignment indices by duplicate key while preserving first-seen order."""
    indices_by_key: dict[str, list[int]] = {}
    for index, assignment in enumerate(assignments):
        indices_by_key.setdefault(key(assignment), []).append(index)
    return [indices for indices in indices_by_key.values() if len(indices) >= 2]
