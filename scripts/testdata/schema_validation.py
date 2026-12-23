#!/usr/bin/env python3
"""Small JSON Schema validator for checked-in testdata schemas.

The testdata schemas intentionally use a constrained Draft 2020-12 subset so setup
and CI can validate manifests in a clean checkout without downloading Python
packages. This module implements the keywords used by the checked-in schemas;
it is not a general-purpose JSON Schema implementation.
"""

from __future__ import annotations

import datetime as dt
import decimal
import json
import re
import urllib.parse
from typing import Any


JSON_TYPES = {
    "object",
    "array",
    "string",
    "integer",
    "number",
    "boolean",
    "null",
}

SUPPORTED_SCHEMA_KEYWORDS = {
    "$schema",
    "$id",
    "$defs",
    "$ref",
    "title",
    "description",
    "default",
    "type",
    "const",
    "enum",
    "required",
    "properties",
    "minProperties",
    "unevaluatedProperties",
    "additionalProperties",
    "minItems",
    "maxItems",
    "uniqueItems",
    "items",
    "contains",
    "minLength",
    "pattern",
    "format",
    "minimum",
    "allOf",
    "anyOf",
    "not",
    "if",
    "then",
    "else",
}

RFC3339_DATE_TIME_RE = re.compile(
    r"^\d{4}-\d{2}-\d{2}[Tt]"
    r"\d{2}:\d{2}:\d{2}"
    r"(?:\.\d+)?"
    r"(?:[Zz]|[+-]\d{2}:\d{2})$"
)


class SchemaValidationError(Exception):
    pass


def is_json_integer(value: Any) -> bool:
    return type(value) is int


def json_type_matches(value: Any, expected_type: str) -> bool:
    if expected_type == "object":
        return isinstance(value, dict)
    if expected_type == "array":
        return isinstance(value, list)
    if expected_type == "string":
        return isinstance(value, str)
    if expected_type == "integer":
        return is_json_integer(value)
    if expected_type == "number":
        return (type(value) is int or type(value) is float) and not isinstance(value, bool)
    if expected_type == "boolean":
        return type(value) is bool
    if expected_type == "null":
        return value is None
    raise SchemaValidationError(f"Unsupported JSON Schema type {expected_type!r}")


def typed_equal(left: Any, right: Any) -> bool:
    return type(left) is type(right) and left == right


def is_json_number(value: Any) -> bool:
    return (type(value) is int or type(value) is float) and not isinstance(value, bool)


def resolve_ref(root_schema: dict[str, Any], ref: str) -> dict[str, Any]:
    if not ref.startswith("#/"):
        raise SchemaValidationError(f"Unsupported schema ref {ref!r}; only local refs are supported")
    current: Any = root_schema
    for raw_part in ref[2:].split("/"):
        part = raw_part.replace("~1", "/").replace("~0", "~")
        if not isinstance(current, dict) or part not in current:
            raise SchemaValidationError(f"Unresolved schema ref {ref!r}")
        current = current[part]
    if not isinstance(current, dict):
        raise SchemaValidationError(f"Schema ref {ref!r} does not resolve to an object")
    return current


def validate_supported_schema_keywords(schema: dict[str, Any], label: str = "$") -> None:
    for key, value in schema.items():
        if key not in SUPPORTED_SCHEMA_KEYWORDS:
            raise SchemaValidationError(f"{label} schema uses unsupported keyword {key!r}")

        if key == "$ref" and not isinstance(value, str):
            raise SchemaValidationError(f"{label} schema $ref must be a string")

        if key == "unevaluatedProperties" and type(value) is not bool:
            raise SchemaValidationError(f"{label} schema unevaluatedProperties must be a boolean")

        if key in {"$defs", "properties"}:
            if value is None and key == "properties":
                continue
            if not isinstance(value, dict):
                raise SchemaValidationError(f"{label} schema {key} must be an object")
            for child_key, child_schema in value.items():
                if not isinstance(child_schema, dict):
                    raise SchemaValidationError(f"{label}.{key}.{child_key} schema must be an object")
                validate_supported_schema_keywords(child_schema, f"{label}.{key}.{child_key}")
            continue

        if key in {"items", "contains", "not", "if", "then", "else"}:
            if not isinstance(value, dict):
                raise SchemaValidationError(f"{label} schema {key} must be an object")
            validate_supported_schema_keywords(value, f"{label}.{key}")
            continue

        if key == "additionalProperties":
            if isinstance(value, dict):
                validate_supported_schema_keywords(value, f"{label}.{key}")
            elif value is not True and value is not False:
                raise SchemaValidationError(f"{label} schema additionalProperties must be a boolean or object")
            continue

        if key in {"allOf", "anyOf"}:
            if not isinstance(value, list):
                raise SchemaValidationError(f"{label} schema {key} must be a list")
            for index, child_schema in enumerate(value):
                if not isinstance(child_schema, dict):
                    raise SchemaValidationError(f"{label}.{key}[{index}] schema must be an object")
                validate_supported_schema_keywords(child_schema, f"{label}.{key}[{index}]")


def validate_format(value: Any, format_name: str, label: str) -> list[str]:
    if not isinstance(value, str):
        return []
    if format_name == "date-time":
        if RFC3339_DATE_TIME_RE.fullmatch(value) is None:
            return [f"{label} must be a valid RFC 3339 date-time string"]
        normalized = value[:10] + "T" + value[11:] if value[10:11] == "t" else value
        normalized = normalized[:-1] + "+00:00" if normalized.endswith(("Z", "z")) else normalized
        try:
            parsed = dt.datetime.fromisoformat(normalized)
        except ValueError:
            return [f"{label} must be a valid RFC 3339 date-time string"]
        if parsed.tzinfo is None or parsed.utcoffset() is None:
            return [f"{label} must include a timezone offset"]
        return []
    if format_name == "uri":
        parsed = urllib.parse.urlparse(value)
        if not parsed.scheme:
            return [f"{label} must be an absolute URI"]
        return []
    return [f"{label} uses unsupported format {format_name!r}"]


def unique_array_errors(value: list[Any], label: str) -> list[str]:
    seen: set[str] = set()
    errors: list[str] = []
    for index, item in enumerate(value):
        marker = json.dumps(json_schema_equality_marker(item), sort_keys=True, separators=(",", ":"))
        if marker in seen:
            errors.append(f"{label}[{index}] must be unique")
        seen.add(marker)
    return errors


def json_schema_equality_marker(value: Any) -> Any:
    if is_json_number(value):
        number = decimal.Decimal(str(value))
        if number == 0:
            number = decimal.Decimal(0)
        return ["number", str(number.normalize())]
    if isinstance(value, list):
        return [json_schema_equality_marker(item) for item in value]
    if isinstance(value, dict):
        return {key: json_schema_equality_marker(item) for key, item in value.items()}
    return [type(value).__name__, value]


def validate_instance(
    schema: dict[str, Any],
    value: Any,
    *,
    label: str = "$",
    root_schema: dict[str, Any] | None = None,
    schema_keywords_validated: bool = False,
) -> list[str]:
    root = root_schema or schema
    if not schema_keywords_validated:
        validate_supported_schema_keywords(root)
    errors: list[str] = []

    if "$ref" in schema:
        resolved = resolve_ref(root, schema["$ref"])
        errors.extend(validate_instance(resolved, value, label=label, root_schema=root, schema_keywords_validated=True))

    if "const" in schema and not typed_equal(value, schema["const"]):
        errors.append(f"{label} must be {schema['const']!r}")

    if "enum" in schema:
        enum_values = schema["enum"]
        if not isinstance(enum_values, list):
            raise SchemaValidationError(f"{label} schema enum must be a list")
        if not any(typed_equal(value, enum_value) for enum_value in enum_values):
            errors.append(f"{label} must be one of {enum_values!r}")

    expected_types = schema.get("type")
    if isinstance(expected_types, str):
        expected_types = [expected_types]
    if expected_types is not None:
        if not isinstance(expected_types, list) or not all(isinstance(item, str) and item in JSON_TYPES for item in expected_types):
            raise SchemaValidationError(f"{label} schema type must be a JSON type or type list")
        if not any(json_type_matches(value, expected_type) for expected_type in expected_types):
            expected = expected_types[0] if len(expected_types) == 1 else expected_types
            errors.append(f"{label} must be {expected}")
            return errors

    if isinstance(value, dict):
        errors.extend(validate_object(schema, value, label, root))
    elif isinstance(value, list):
        errors.extend(validate_array(schema, value, label, root))
    elif isinstance(value, str):
        errors.extend(validate_string(schema, value, label))
    elif is_json_number(value):
        errors.extend(validate_number(schema, value, label))

    errors.extend(validate_combinators(schema, value, label, root))
    return errors


def validate_object(schema: dict[str, Any], value: dict[str, Any], label: str, root: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    required = schema.get("required", [])
    if not isinstance(required, list) or not all(isinstance(item, str) for item in required):
        raise SchemaValidationError(f"{label} schema required must be a string list")
    for key in required:
        if key not in value:
            errors.append(f"{label}.{key} is required")

    properties = schema.get("properties", {})
    if properties is None:
        properties = {}
    if not isinstance(properties, dict):
        raise SchemaValidationError(f"{label} schema properties must be an object")

    for key, property_schema in properties.items():
        if key not in value:
            continue
        if not isinstance(property_schema, dict):
            raise SchemaValidationError(f"{label}.{key} schema must be an object")
        errors.extend(validate_instance(property_schema, value[key], label=f"{label}.{key}", root_schema=root, schema_keywords_validated=True))

    min_properties = schema.get("minProperties")
    if min_properties is not None and (not is_json_integer(min_properties) or min_properties < 0):
        raise SchemaValidationError(f"{label} schema minProperties must be a non-negative integer")
    if min_properties is not None and len(value) < min_properties:
        errors.append(f"{label} must contain at least {min_properties} property/properties")

    unknown_keys = sorted(set(value) - set(properties))
    extra_schema = schema.get("additionalProperties")
    if schema.get("unevaluatedProperties") is False or extra_schema is False:
        for key in unknown_keys:
            errors.append(f"{label}.{key} is not allowed")
    elif isinstance(extra_schema, dict):
        for key in unknown_keys:
            errors.extend(validate_instance(extra_schema, value[key], label=f"{label}.{key}", root_schema=root, schema_keywords_validated=True))

    return errors


def validate_array(schema: dict[str, Any], value: list[Any], label: str, root: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    min_items = schema.get("minItems")
    if min_items is not None and (not is_json_integer(min_items) or min_items < 0):
        raise SchemaValidationError(f"{label} schema minItems must be a non-negative integer")
    if min_items is not None and len(value) < min_items:
        errors.append(f"{label} must contain at least {min_items} item(s)")

    max_items = schema.get("maxItems")
    if max_items is not None and (not is_json_integer(max_items) or max_items < 0):
        raise SchemaValidationError(f"{label} schema maxItems must be a non-negative integer")
    if max_items is not None and len(value) > max_items:
        errors.append(f"{label} must contain at most {max_items} item(s)")

    if schema.get("uniqueItems") is True:
        errors.extend(unique_array_errors(value, label))

    item_schema = schema.get("items")
    if item_schema is not None:
        if not isinstance(item_schema, dict):
            raise SchemaValidationError(f"{label} schema items must be an object")
        for index, item in enumerate(value):
            errors.extend(validate_instance(item_schema, item, label=f"{label}[{index}]", root_schema=root, schema_keywords_validated=True))

    contains_schema = schema.get("contains")
    if contains_schema is not None:
        if not isinstance(contains_schema, dict):
            raise SchemaValidationError(f"{label} schema contains must be an object")
        if not any(not validate_instance(contains_schema, item, label=f"{label}[]", root_schema=root, schema_keywords_validated=True) for item in value):
            errors.append(f"{label} must contain an item matching the required schema")
    return errors


def validate_string(schema: dict[str, Any], value: str, label: str) -> list[str]:
    errors: list[str] = []
    min_length = schema.get("minLength")
    if min_length is not None and (not is_json_integer(min_length) or min_length < 0):
        raise SchemaValidationError(f"{label} schema minLength must be a non-negative integer")
    if min_length is not None and len(value) < min_length:
        errors.append(f"{label} must be at least {min_length} character(s)")

    pattern = schema.get("pattern")
    if pattern is not None:
        if not isinstance(pattern, str):
            raise SchemaValidationError(f"{label} schema pattern must be a string")
        if re.search(pattern, value) is None:
            errors.append(f"{label} must match pattern {pattern!r}")

    format_name = schema.get("format")
    if format_name is not None:
        if not isinstance(format_name, str):
            raise SchemaValidationError(f"{label} schema format must be a string")
        errors.extend(validate_format(value, format_name, label))
    return errors


def validate_number(schema: dict[str, Any], value: int | float, label: str) -> list[str]:
    minimum = schema.get("minimum")
    if minimum is not None and not is_json_number(minimum):
        raise SchemaValidationError(f"{label} schema minimum must be numeric")
    if minimum is not None and value < minimum:
        return [f"{label} must be at least {minimum}"]
    return []


def validate_combinators(schema: dict[str, Any], value: Any, label: str, root: dict[str, Any]) -> list[str]:
    errors: list[str] = []

    for index, subschema in enumerate(schema.get("allOf", [])):
        if not isinstance(subschema, dict):
            raise SchemaValidationError(f"{label} allOf[{index}] schema must be an object")
        errors.extend(validate_instance(subschema, value, label=label, root_schema=root, schema_keywords_validated=True))

    any_of = schema.get("anyOf")
    if any_of is not None:
        if not isinstance(any_of, list):
            raise SchemaValidationError(f"{label} schema anyOf must be a list")
        if not any(
            isinstance(subschema, dict)
            and not validate_instance(subschema, value, label=label, root_schema=root, schema_keywords_validated=True)
            for subschema in any_of
        ):
            errors.append(f"{label} must match at least one allowed schema")

    not_schema = schema.get("not")
    if not_schema is not None:
        if not isinstance(not_schema, dict):
            raise SchemaValidationError(f"{label} schema not must be an object")
        if not validate_instance(not_schema, value, label=label, root_schema=root, schema_keywords_validated=True):
            errors.append(f"{label} must not match forbidden schema")

    if_schema = schema.get("if")
    if if_schema is not None:
        if not isinstance(if_schema, dict):
            raise SchemaValidationError(f"{label} schema if must be an object")
        condition_matches = not validate_instance(if_schema, value, label=label, root_schema=root, schema_keywords_validated=True)
        branch_key = "then" if condition_matches else "else"
        branch_schema = schema.get(branch_key)
        if branch_schema is not None:
            if not isinstance(branch_schema, dict):
                raise SchemaValidationError(f"{label} schema {branch_key} must be an object")
            errors.extend(validate_instance(branch_schema, value, label=label, root_schema=root, schema_keywords_validated=True))

    return errors
