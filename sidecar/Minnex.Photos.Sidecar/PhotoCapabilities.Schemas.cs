using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

internal sealed partial class PhotoCapabilities
{
  internal const string LibraryTag = "Library";
  internal const string AlbumsTag = "Albums";
  internal const string ItemsTag = "Items & Organization";
  internal const string PeopleTag = "People & Pets";
  internal const string PlacesAndTripsTag = "Places & Trips";
  internal const string MealsTag = "Meals";
  internal const string ImportsAndJobsTag = "Imports & Jobs";
  internal const string ExportsTag = "Exports";
  internal const string AdminTag = "Administration";

  internal static JsonObject ObjectSchema(JsonObject properties, params string[] required)
  {
    var schema = new JsonObject
    {
      ["type"] = "object",
      ["properties"] = properties,
    };
    if (required.Length > 0)
    {
      schema["required"] = new JsonArray(required.Select(name => (JsonNode)name).ToArray());
    }

    return schema;
  }

  internal static JsonObject NullableString(string? description = null)
  {
    var schema = new JsonObject { ["type"] = new JsonArray("string", "null") };
    if (!string.IsNullOrEmpty(description))
    {
      schema["description"] = description;
    }

    return schema;
  }

  internal static JsonObject NullableInteger(string? description = null)
  {
    var schema = new JsonObject { ["type"] = new JsonArray("integer", "null") };
    if (!string.IsNullOrEmpty(description))
    {
      schema["description"] = description;
    }

    return schema;
  }

  internal static JsonObject ScalarSchema(string type, string? description = null)
  {
    var schema = new JsonObject { ["type"] = type };
    if (!string.IsNullOrEmpty(description))
    {
      schema["description"] = description;
    }

    return schema;
  }

  internal static JsonObject ArrayOf(JsonObject items, string? description = null)
  {
    var schema = new JsonObject
    {
      ["type"] = "array",
      ["items"] = items,
    };
    if (!string.IsNullOrEmpty(description))
    {
      schema["description"] = description;
    }

    return schema;
  }

  internal static JsonObject PagedSchema(JsonObject itemSchema, bool withTotal = false, JsonObject? extraProperties = null)
  {
    var properties = new JsonObject();
    var required = new List<string> { "items", "next" };
    if (withTotal)
    {
      properties["total"] = ScalarSchema("integer", "Total matching items.");
      required.Insert(0, "total");
    }

    properties["items"] = ArrayOf(itemSchema);
    properties["next"] = NullableString("Opaque cursor for the next page, or null on the final page.");
    if (extraProperties is not null)
    {
      foreach (var (key, value) in extraProperties)
      {
        properties[key] = value?.DeepClone();
      }
    }

    return ObjectSchema(properties, required.ToArray());
  }

  internal static JsonObject AnyValueSchema(string description) => new()
  {
    ["description"] = description,
  };

  internal static JsonObject NullableStringSchema(string description, int maxLength = 500) => new()
  {
    ["type"] = new JsonArray("string", "null"),
    ["maxLength"] = maxLength,
    ["description"] = description,
  };

  internal static JsonObject EnumSchema(string description, params string[] values) => new()
  {
    ["type"] = "string",
    ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()),
    ["description"] = description,
  };

  internal static JsonObject NumberSchema(string description, double? min = null, double? max = null)
  {
    var schema = new JsonObject { ["type"] = "number", ["description"] = description };
    if (min is { } lo)
    {
      schema["minimum"] = lo;
    }

    if (max is { } hi)
    {
      schema["maximum"] = hi;
    }

    return schema;
  }

  internal static JsonObject StringArraySchema(string itemDescription, string description, int minItems = 0, int maxItems = 10_000)
  {
    var schema = new JsonObject
    {
      ["type"] = "array",
      ["items"] = String(itemDescription),
      ["maxItems"] = maxItems,
      ["description"] = description,
    };
    if (minItems > 0)
    {
      schema["minItems"] = minItems;
    }

    return schema;
  }

  internal static JsonObject LocationSchema(string description) => new()
  {
    ["type"] = "object",
    ["description"] = description,
    ["properties"] = new JsonObject
    {
      ["lat"] = NumberSchema("Latitude in degrees, -90 to 90.", -90, 90),
      ["lon"] = NumberSchema("Longitude in degrees, -180 to 180.", -180, 180),
    },
    ["required"] = new JsonArray("lat", "lon"),
    ["additionalProperties"] = false,
  };

  internal static JsonObject WithPagingFields(JsonObject properties, int maxLimit = MaxLimit, int defaultLimit = DefaultLimit)
  {
    properties["limit"] ??= Integer($"Items on each page, 1 to {maxLimit}. Default {defaultLimit}.", 1, maxLimit);
    properties["cursor"] ??= ScalarSchema("string", "Opaque cursor for the next page, from next of the previous page.");
    return properties;
  }

  internal static JsonObject WithWriteFields(JsonObject properties)
  {
    properties["dryRun"] ??= ScalarSchema("boolean", "Validate inputs and report what would change without mutating library or host state.");
    properties["idempotencyKey"] ??= String("Optional client key so repeated calls with identical inputs replay without re-running while this engine process is running.");
    return properties;
  }

  internal static JsonObject GenericRecordSchema() => new() { ["type"] = "object" };

  internal static JsonObject IntentWriteOutputSchema(JsonObject? extraProperties = null)
  {
    var extra = new JsonObject
    {
      ["dryRun"] = ScalarSchema("boolean", "True when dryRun validated without mutating state."),
      ["affectedItems"] = ArrayOf(ScalarSchema("string")),
      ["affectedPersons"] = ArrayOf(ScalarSchema("string")),
      ["derivations"] = ArrayOf(ScalarSchema("string")),
      ["created"] = new JsonObject { ["type"] = "object" },
    };
    if (extraProperties is not null)
    {
      foreach (var (key, value) in extraProperties)
      {
        extra[key] = value?.DeepClone();
      }
    }

    return WriteResultSchema(extra);
  }

  internal static JsonObject WriteResultSchema(JsonObject? extraProperties = null)
  {
    var properties = new JsonObject
    {
      ["changeId"] = NullableString("Identifier of the resulting change set or job, or null during dryRun."),
      ["summary"] = ScalarSchema("string", "Human-readable description of the change."),
    };
    if (extraProperties is not null)
    {
      foreach (var (key, value) in extraProperties)
      {
        properties[key] = value?.DeepClone();
      }
    }

    return ObjectSchema(properties, "changeId", "summary");
  }

  private static JsonObject PhotoTileItemSchema() => ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["name"] = ScalarSchema("string"),
    ["takenAt"] = ScalarSchema("string"),
    ["timePrecision"] = ScalarSchema("string"),
    ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("photo", "video") },
    ["place"] = ScalarSchema("string"),
    ["placeIsGuessed"] = ScalarSchema("boolean"),
    ["people"] = ArrayOf(ScalarSchema("string")),
    ["sensitive"] = ScalarSchema("boolean"),
  }, "id", "kind");

  private static JsonObject SummaryOutputSchema() => ObjectSchema(new JsonObject
  {
    ["photosAndVideos"] = ScalarSchema("integer"),
    ["photos"] = ScalarSchema("integer"),
    ["videos"] = ScalarSchema("integer"),
    ["firstDay"] = ScalarSchema("string"),
    ["lastDay"] = ScalarSchema("string"),
    ["trips"] = ScalarSchema("integer"),
    ["workouts"] = ScalarSchema("integer"),
    ["events"] = ScalarSchema("integer"),
  });

  private static JsonObject PeopleListOutputSchema() => PagedSchema(ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["name"] = ScalarSchema("string"),
    ["alsoCalled"] = ArrayOf(ScalarSchema("string")),
    ["photos"] = ScalarSchema("integer"),
    ["firstYear"] = ScalarSchema("integer"),
    ["lastYear"] = ScalarSchema("integer"),
    ["born"] = ScalarSchema("string"),
    ["died"] = ScalarSchema("string"),
    ["relationToMe"] = new JsonObject { ["type"] = "object" },
  }, "id"));

  private static JsonObject PlacesListOutputSchema() => PagedSchema(ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["name"] = ScalarSchema("string"),
    ["photos"] = ScalarSchema("integer"),
  }, "id"));

  private static JsonObject TripCardItemSchema() => ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["title"] = ScalarSchema("string"),
    ["from"] = ScalarSchema("string"),
    ["to"] = ScalarSchema("string"),
    ["days"] = ScalarSchema("integer"),
    ["countries"] = ArrayOf(ScalarSchema("string")),
    ["photoCount"] = ScalarSchema("integer"),
  }, "id");

  private static JsonObject TripDetailOutputSchema() => ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["title"] = ScalarSchema("string"),
    ["from"] = ScalarSchema("string"),
    ["to"] = ScalarSchema("string"),
    ["days"] = ScalarSchema("integer"),
    ["countries"] = ArrayOf(ScalarSchema("string")),
    ["photoCount"] = ScalarSchema("integer"),
    ["travelledKm"] = ScalarSchema("number"),
    ["farthestKm"] = ScalarSchema("number"),
    ["temperature"] = ObjectSchema(new JsonObject { ["min"] = ScalarSchema("number"), ["max"] = ScalarSchema("number") }),
    ["people"] = ArrayOf(ScalarSchema("string")),
    ["photos"] = PagedSchema(PhotoTileItemSchema(), withTotal: true),
  }, "id", "photos");

  private static JsonObject DayOutputSchema() => ObjectSchema(new JsonObject
  {
    ["date"] = ScalarSchema("string"),
    ["label"] = ScalarSchema("string"),
    ["about"] = ArrayOf(ScalarSchema("string")),
    ["chapter"] = ObjectSchema(new JsonObject
    {
      ["kind"] = ScalarSchema("string"),
      ["title"] = ScalarSchema("string"),
      ["firstDay"] = ScalarSchema("string"),
      ["lastDay"] = ScalarSchema("string"),
    }),
    ["photos"] = PagedSchema(PhotoTileItemSchema(), withTotal: true),
  }, "date", "photos");

  private static JsonObject TripRouteOutputSchema() => ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["title"] = ScalarSchema("string"),
    ["from"] = ScalarSchema("string"),
    ["to"] = ScalarSchema("string"),
    ["home"] = ObjectSchema(new JsonObject { ["lat"] = ScalarSchema("number"), ["lon"] = ScalarSchema("number"), ["name"] = ScalarSchema("string") }),
    ["days"] = ArrayOf(new JsonObject { ["type"] = "object" }),
    ["hops"] = ArrayOf(new JsonObject { ["type"] = "object" }),
    ["wayHome"] = new JsonObject { ["type"] = "object" },
    ["places"] = ArrayOf(new JsonObject { ["type"] = "object" }),
    ["meals"] = ArrayOf(new JsonObject { ["type"] = "object" }),
    ["path"] = ArrayOf(new JsonObject { ["type"] = "array" }),
  }, "id", "days", "hops", "places");

  private static JsonObject PhotoDetailOutputSchema() => ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["name"] = ScalarSchema("string"),
    ["description"] = ScalarSchema("string"),
    ["takenAt"] = ScalarSchema("string"),
    ["timePrecision"] = ScalarSchema("string"),
    ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("photo", "video") },
    ["camera"] = ScalarSchema("string"),
    ["size"] = ScalarSchema("string"),
    ["place"] = ObjectSchema(new JsonObject
    {
      ["id"] = ScalarSchema("string"),
      ["name"] = ScalarSchema("string"),
      ["country"] = ScalarSchema("string"),
      ["address"] = ScalarSchema("string"),
      ["from"] = ScalarSchema("string"),
    }),
    ["position"] = new JsonObject { ["type"] = "object" },
    ["trip"] = ObjectSchema(new JsonObject { ["id"] = ScalarSchema("string"), ["title"] = ScalarSchema("string"), ["day"] = ScalarSchema("integer") }),
    ["weather"] = ObjectSchema(new JsonObject { ["condition"] = ScalarSchema("string"), ["temperature"] = ScalarSchema("number") }),
    ["people"] = ArrayOf(ScalarSchema("string")),
    ["shows"] = ArrayOf(ScalarSchema("string")),
    ["files"] = ArrayOf(ObjectSchema(new JsonObject { ["folder"] = ScalarSchema("string"), ["path"] = ScalarSchema("string"), ["state"] = ScalarSchema("string") })),
    ["sensitive"] = ScalarSchema("boolean"),
    ["images"] = ArrayOf(new JsonObject { ["type"] = "object" }),
  }, "id", "kind");

  private static JsonObject PreviewsOutputSchema() => PagedSchema(
      ObjectSchema(new JsonObject
      {
        ["id"] = ScalarSchema("string"),
        ["problem"] = ScalarSchema("string"),
        ["takenAt"] = ScalarSchema("string"),
        ["kind"] = ScalarSchema("string"),
        ["place"] = ScalarSchema("string"),
        ["position"] = new JsonObject { ["type"] = "object" },
        ["people"] = ArrayOf(ScalarSchema("string")),
        ["shows"] = ArrayOf(ScalarSchema("string")),
        ["weather"] = new JsonObject { ["type"] = "object" },
        ["preview"] = ScalarSchema("string"),
      }, "id"),
      extraProperties: new JsonObject
      {
        ["images"] = ArrayOf(new JsonObject { ["type"] = "object" }),
      });

  private static JsonObject PersonYearsOutputSchema() => ObjectSchema(new JsonObject
  {
    ["person"] = ScalarSchema("string"),
    ["years"] = ArrayOf(ObjectSchema(new JsonObject
    {
      ["year"] = ScalarSchema("integer"),
      ["count"] = ScalarSchema("integer"),
    })),
  }, "years");

  private static JsonObject MealItemSchema() => ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["state"] = ScalarSchema("string"),
    ["updatedAt"] = ScalarSchema("string"),
    ["startedAt"] = ScalarSchema("string"),
    ["endedAt"] = ScalarSchema("string"),
    ["offsetMinutes"] = NullableInteger(),
    ["place"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
    ["dish"] = NullableString(),
    ["confidence"] = new JsonObject { ["type"] = new JsonArray("number", "null") },
    ["reading"] = ScalarSchema("string"),
    ["items"] = ArrayOf(new JsonObject { ["type"] = "object" }),
    ["nutrients"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
    ["photos"] = ArrayOf(ObjectSchema(new JsonObject
    {
      ["sha256"] = ScalarSchema("string"),
      ["takenAt"] = ScalarSchema("string"),
      ["thumbnailUrl"] = ScalarSchema("string"),
    })),
  }, "id", "state", "updatedAt");

  private static JsonObject JobsListOutputSchema() => PagedSchema(ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["name"] = ScalarSchema("string"),
    ["type"] = ScalarSchema("string"),
    ["state"] = ScalarSchema("string"),
    ["createdAt"] = ScalarSchema("string"),
    ["folder"] = ScalarSchema("string"),
  }, "id"));

  private static JsonObject ExportPreviewOutputSchema() => PagedSchema(
      ObjectSchema(new JsonObject
      {
        ["id"] = NullableString(),
        ["role"] = ScalarSchema("string"),
        ["folder"] = ScalarSchema("string"),
        ["name"] = ScalarSchema("string"),
        ["bytes"] = NullableInteger(),
        ["suffixed"] = ScalarSchema("boolean"),
      }),
      extraProperties: new JsonObject
      {
        ["photos"] = ScalarSchema("integer"),
        ["files"] = ScalarSchema("integer"),
        ["bytes"] = ScalarSchema("integer"),
        ["albumList"] = new JsonObject { ["type"] = "object" },
        ["settings"] = new JsonObject { ["type"] = "object" },
      });

  private static JsonObject ExportStatusOutputSchema() => ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["state"] = ScalarSchema("string"),
    ["folder"] = ScalarSchema("string"),
    ["target"] = NullableString(),
    ["photos"] = ScalarSchema("integer"),
    ["files"] = ScalarSchema("integer"),
    ["written"] = ScalarSchema("integer"),
    ["notWritten"] = ScalarSchema("integer"),
    ["failures"] = ArrayOf(new JsonObject { ["type"] = "object" }),
    ["notExported"] = ArrayOf(new JsonObject { ["type"] = "object" }),
  }, "id", "state", "failures", "notExported");

  private static JsonObject ExportStartOutputSchema() => WriteResultSchema(new JsonObject
  {
    ["photos"] = ScalarSchema("integer"),
    ["files"] = ScalarSchema("integer"),
    ["bytes"] = ScalarSchema("integer"),
    ["settings"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
  });
}
