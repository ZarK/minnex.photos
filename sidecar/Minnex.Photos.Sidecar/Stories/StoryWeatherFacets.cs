using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The weather of one minnex item as the Weather and Sun and season dimensions read it: the stored
/// state, where the weather was read, and the values of the hourly or whole-day reading.
/// </summary>
internal sealed record WeatherFacts(
    string State,
    string? Source,
    string? InferredKind,
    double? Latitude,
    int? Code,
    string? Condition,
    string? Detail,
    double? Temperature,
    double? FeelsLike,
    double? Precipitation,
    double? CloudCover,
    double? Humidity,
    double? Snowfall,
    double? SnowDepth,
    bool? IsDay,
    int? SunshineMinutes,
    double? Pressure,
    double? Visibility,
    double? UvIndex,
    double? Wind,
    double? SunElevation,
    int? DaylightMinutes,
    int? SunriseMinute,
    int? SunsetMinute)
{
  public bool IsHour => State == "hour";

  public static WeatherFacts From(string state, string? source, string? inferredKind, double? latitude, string? reading)
  {
    if (reading is null)
    {
      return new WeatherFacts(state, source, inferredKind, latitude, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null);
    }

    using var document = JsonDocument.Parse(reading);
    var root = document.RootElement;
    var day = root.TryGetProperty("day", out var dayElement) && dayElement.ValueKind == JsonValueKind.Object ? dayElement : default;
    if (state != "hour")
    {
      return new WeatherFacts(
          state, source, inferredKind, latitude,
          Int(day, "code"), Text(day, "condition"), Text(day, "detail"),
          null, null, null, null, null, null, null, null, null, null, null, null, null, null,
          Int(day, "daylightMinutes"), Clock(day, "sunrise"), Clock(day, "sunset"));
    }

    return new WeatherFacts(
        state, source, inferredKind, latitude,
        Int(root, "code"), Text(root, "condition"), Text(root, "detail"),
        Number(root, "temperature"), Number(root, "feelsLike"), Number(root, "precipitation"), Number(root, "cloudCover"), Number(root, "humidity"),
        Number(root, "snowfall"), Number(root, "snowDepth"),
        root.TryGetProperty("isDay", out var isDay) && isDay.ValueKind is JsonValueKind.True or JsonValueKind.False ? isDay.GetBoolean() : null,
        Int(root, "sunshineMinutes"), Number(root, "pressureSeaLevel"), Number(root, "visibility"), Number(root, "uvIndex"), Number(root, "wind"),
        Number(root, "sunElevation"), Int(day, "daylightMinutes"), Clock(day, "sunrise"), Clock(day, "sunset"));
  }

  private static double? Number(JsonElement element, string name) =>
      element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

  private static int? Int(JsonElement element, string name) => Number(element, name) is { } value ? (int)value : null;

  private static string? Text(JsonElement element, string name) =>
      element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

  private static int? Clock(JsonElement element, string name) =>
      Text(element, name) is { Length: 5 } text
      && int.TryParse(text.AsSpan(0, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
      && int.TryParse(text.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
          ? (hours * 60) + minutes
          : null;

  /// <summary>Reads the stored weather of the fill's items.</summary>
  public static Dictionary<string, WeatherFacts> Load(SqliteConnection connection, IReadOnlyList<FacetItem> items)
  {
    var facts = new Dictionary<string, WeatherFacts>(StringComparer.Ordinal);
    StoryFacets.ReadRows(
        connection,
        "SELECT minnex_item_id, state, location_source, inferred_kind, latitude, reading FROM item_weather",
        "minnex_item_id",
        items,
        reader => facts[reader.GetString(0)] = From(
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetDouble(4),
            reader.IsDBNull(5) ? null : reader.GetString(5)));
    return facts;
  }
}

/// <summary>A value of a banded group: its node id suffix and its label, in the listed order.</summary>
internal sealed record Band(string Id, string Label);

/// <summary>
/// Weather, grouped and ordered: conditions and their details; temperature, feels like,
/// precipitation, cloud cover, humidity, snow, sunshine, air pressure, visibility and UV index bands
/// from the hourly reading; wind strength and Beaufort name; and where the weather was read, with
/// "No weather" and its reasons. A whole-day reading gives only its condition, detail and source.
/// </summary>
internal sealed class WeatherFacetSource : IFacetSource
{
  private static readonly (string Id, string Label)[] Groups =
  {
    ("conditions", "Conditions"), ("temperature", "Temperature"), ("feels", "Feels like"), ("precipitation", "Precipitation"),
    ("clouds", "Cloud cover"), ("humidity", "Humidity"), ("snow", "Snow"), ("sunshine", "Sunshine"), ("pressure", "Air pressure"),
    ("visibility", "Visibility"), ("uv", "UV index"), ("wind", "Wind"), ("data", "Weather data"),
  };

  private static readonly string[] ConditionOrder = { "clear", "cloudy", "fog", "rain", "snow", "thunder", "unknown" };

  private static readonly Band[] Temperature =
  {
    new("hot", "Hot, 30 °C and up"), new("warm", "Warm, 20–29 °C"), new("comfortable", "Comfortable, 10–19 °C"),
    new("cool", "Cool, 0–9 °C"), new("cold", "Cold, −10 to −1 °C"), new("freezing", "Freezing, below −10 °C"),
  };

  private static readonly Band[] FeelsLike =
  {
    new("hot", "Hot"), new("warm", "Warm"), new("comfortable", "Comfortable"), new("cool", "Cool"), new("cold", "Cold"), new("freezing", "Freezing"),
  };

  private static readonly Band[] Precipitation =
  {
    new("dry", "Dry"), new("light", "Light, under 2.5 mm"), new("moderate", "Moderate, 2.5–7.5 mm"), new("heavy", "Heavy, over 7.5 mm"),
  };

  private static readonly Band[] Clouds =
  {
    new("clear", "Clear, under 10%"), new("few", "Few clouds"), new("scattered", "Scattered"), new("broken", "Broken"), new("overcast", "Overcast, 90% and up"),
  };

  private static readonly Band[] Humidity =
  {
    new("dry", "Dry, under 30%"), new("comfortable", "Comfortable, 30–60%"), new("humid", "Humid, 60–80%"), new("very-humid", "Very humid, 80% and up"),
  };

  private static readonly Band[] Snow = { new("falling", "Snowing"), new("ground", "Snow on the ground") };

  private static readonly Band[] Sunshine = { new("full", "Full sun"), new("some", "Some sun"), new("none", "No sun") };

  private static readonly Band[] Pressure = { new("low", "Low, under 1,000 hPa"), new("normal", "Normal"), new("high", "High, 1,025 hPa and up") };

  private static readonly Band[] Visibility =
  {
    new("poor", "Poor, under 1 km"), new("moderate", "Moderate, 1–10 km"), new("good", "Good, 10–30 km"), new("excellent", "Excellent, 30 km and up"),
  };

  private static readonly Band[] Uv =
  {
    new("low", "Low, 0–2"), new("moderate", "Moderate, 3–5"), new("high", "High, 6–7"), new("very-high", "Very high, 8–10"), new("extreme", "Extreme, 11 and up"),
  };

  private static readonly Band[] WindGroups =
  {
    new("calm", "Calm"), new("light", "Light"), new("moderate", "Moderate"), new("strong", "Strong"), new("gale", "Gale and storm"),
  };

  /// <summary>Beaufort names by wind speed in km/h: each upper bound is exclusive.</summary>
  private static readonly (double Below, string Name)[] Beaufort =
  {
    (1, "Calm"), (6, "Light air"), (12, "Light breeze"), (20, "Gentle breeze"), (29, "Moderate breeze"), (39, "Fresh breeze"), (50, "Strong breeze"),
    (62, "Near gale"), (75, "Gale"), (89, "Strong gale"), (103, "Storm"), (118, "Violent storm"), (double.PositiveInfinity, "Hurricane force"),
  };

  private static readonly Band[] Sources =
  {
    new("user", "At the place you gave it"), new("gps", "At the photo’s own location"), new("route", "From the workout route at its time"),
    new("copy", "From a copy of this photo with GPS"), new("timeline", "From your location history at its time"),
    new("visit", "From where you were then (visit timeline)"), new("minutes", "From a photo with GPS taken minutes apart"),
    new("coarse-timeline", "Roughly from your location history"), new("place", "At its place"), new("nearby", "From a photo taken nearby"),
  };

  private static readonly Band[] Missing =
  {
    new("no-date", "No date"), new("rough-date", "Only a rough date"), new("no-location", "No location"), new("off", "Weather lookups off"),
    new("pending", "Not looked up yet"), new("unreachable", "Service not reached"), new("no-data", "No data"),
  };

  public static FacetDimensionDefinition Definition { get; } = new(
      StoryFacets.WeatherDimension,
      "Weather",
      "Weather",
      FacetDimensionKind.Grouped,
      FacetDimensionOptions.NaturalOrder | FacetDimensionOptions.MultiValued | FacetDimensionOptions.CollapsedByDefault);

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[] { Definition };

  public static string GroupId(string group) => $"weather:{group}";

  public static string Id(string group, string band) => $"weather:{group}:{band}";

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    AddNodes(batch);
    var weather = WeatherFacts.Load(connection, items);
    var added = new HashSet<string>(StringComparer.Ordinal);
    foreach (var item in items)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var leaves = weather.TryGetValue(item.MinnexItemId, out var facts) ? Leaves(facts) : new List<string> { Id("data", "none:pending") };
      foreach (var leaf in leaves.Where(leaf => leaf.StartsWith("weather:conditions:", StringComparison.Ordinal) && leaf.Count(character => character == ':') == 3))
      {
        if (added.Add(leaf) && weather.TryGetValue(item.MinnexItemId, out var detailFacts) && detailFacts.Detail is { } detail)
        {
          batch.UpsertNode(StoryFacets.WeatherDimension, new FacetNodeSpec(leaf, detail, ConditionId(detailFacts.Condition), detailFacts.Code ?? 999));
        }
      }

      batch.SetLeaves(item.Ordinal, StoryFacets.WeatherDimension, leaves);
    }
  }

  private static string ConditionId(string? condition) => Id("conditions", condition ?? "unknown");

  /// <summary>The weather leaves of one minnex item.</summary>
  public static List<string> Leaves(WeatherFacts weather)
  {
    var leaves = new List<string>();
    if (weather.State is not ("hour" or "day"))
    {
      leaves.Add(Id("data", "none:" + weather.State switch
      {
        "no_date" => "no-date",
        "rough_date" => "rough-date",
        "no_location" => "no-location",
        "off" => "off",
        "pending" => "pending",
        "unreachable" => "unreachable",
        _ => "no-data",
      }));
      return leaves;
    }

    var condition = weather.Condition ?? "unknown";
    leaves.Add(weather.Detail is null ? ConditionId(condition) : $"{ConditionId(condition)}:{StoryFacets.Slug(weather.Detail)}");
    if (SourceBand(weather) is { } source)
    {
      leaves.Add(Id("data", source));
    }

    if (!weather.IsHour)
    {
      return leaves;
    }

    void Add(string group, string? band)
    {
      if (band is not null)
      {
        leaves.Add(Id(group, band));
      }
    }

    Add("temperature", weather.Temperature switch
    {
      null => null,
      >= 30 => "hot",
      >= 20 => "warm",
      >= 10 => "comfortable",
      >= 0 => "cool",
      >= -10 => "cold",
      _ => "freezing",
    });
    Add("feels", weather.FeelsLike switch
    {
      null => null,
      >= 35 => "hot",
      >= 25 => "warm",
      >= 15 => "comfortable",
      >= 5 => "cool",
      >= -5 => "cold",
      _ => "freezing",
    });
    Add("precipitation", weather.Precipitation switch
    {
      null => null,
      <= 0 => "dry",
      < 2.5 => "light",
      <= 7.5 => "moderate",
      _ => "heavy",
    });
    Add("clouds", weather.CloudCover switch
    {
      null => null,
      < 10 => "clear",
      < 25 => "few",
      < 50 => "scattered",
      < 90 => "broken",
      _ => "overcast",
    });
    Add("humidity", weather.Humidity switch
    {
      null => null,
      < 30 => "dry",
      < 60 => "comfortable",
      < 80 => "humid",
      _ => "very-humid",
    });
    if (weather.Snowfall is > 0)
    {
      Add("snow", "falling");
    }

    if (weather.SnowDepth is >= 0.01)
    {
      Add("snow", "ground");
    }

    if (weather.IsDay == true)
    {
      Add("sunshine", weather.SunshineMinutes switch
      {
        null => null,
        >= 45 => "full",
        >= 15 => "some",
        _ => "none",
      });
      Add("uv", weather.UvIndex switch
      {
        null => null,
        < 3 => "low",
        < 6 => "moderate",
        < 8 => "high",
        < 11 => "very-high",
        _ => "extreme",
      });
    }

    Add("pressure", weather.Pressure switch
    {
      null => null,
      < 1000 => "low",
      < 1025 => "normal",
      _ => "high",
    });
    Add("visibility", weather.Visibility switch
    {
      null => null,
      < 1_000 => "poor",
      < 10_000 => "moderate",
      < 30_000 => "good",
      _ => "excellent",
    });
    if (weather.Wind is { } wind)
    {
      var number = Array.FindIndex(Beaufort, entry => wind < entry.Below);
      var group = number switch
      {
        0 => "calm",
        <= 3 => "light",
        <= 5 => "moderate",
        <= 7 => "strong",
        _ => "gale",
      };
      leaves.Add($"{Id("wind", group)}:{StoryFacets.Slug(Beaufort[number].Name)}");
    }

    return leaves;
  }

  private static string? SourceBand(WeatherFacts weather) => weather.Source switch
  {
    "user" => "user",
    "gps" => "gps",
    "route" => "route",
    "place" => "place",
    "nearby" => "nearby",
    "inferred" => weather.InferredKind switch
    {
      "route" => "route",
      "copy" => "copy",
      "timeline" => "timeline",
      "visit" => "visit",
      "nearby" => "minutes",
      "coarse_timeline" => "coarse-timeline",
      _ => null,
    },
    _ => null,
  };

  private static void AddNodes(FacetIndexBatch batch)
  {
    var dimension = StoryFacets.WeatherDimension;
    for (var index = 0; index < Groups.Length; index++)
    {
      batch.UpsertNode(dimension, new FacetNodeSpec(GroupId(Groups[index].Id), Groups[index].Label, null, index));
    }

    for (var index = 0; index < ConditionOrder.Length; index++)
    {
      var label = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(ConditionOrder[index]);
      batch.UpsertNode(dimension, new FacetNodeSpec(ConditionId(ConditionOrder[index]), label, GroupId("conditions"), index));
    }

    AddBands(batch, "temperature", Temperature);
    AddBands(batch, "feels", FeelsLike);
    AddBands(batch, "precipitation", Precipitation);
    AddBands(batch, "clouds", Clouds);
    AddBands(batch, "humidity", Humidity);
    AddBands(batch, "snow", Snow);
    AddBands(batch, "sunshine", Sunshine);
    AddBands(batch, "pressure", Pressure);
    AddBands(batch, "visibility", Visibility);
    AddBands(batch, "uv", Uv);
    AddBands(batch, "wind", WindGroups);
    for (var index = 0; index < Beaufort.Length; index++)
    {
      var group = index switch
      {
        0 => "calm",
        <= 3 => "light",
        <= 5 => "moderate",
        <= 7 => "strong",
        _ => "gale",
      };
      batch.UpsertNode(dimension, new FacetNodeSpec($"{Id("wind", group)}:{StoryFacets.Slug(Beaufort[index].Name)}", Beaufort[index].Name, Id("wind", group), index));
    }

    AddBands(batch, "data", Sources);
    batch.UpsertNode(dimension, new FacetNodeSpec(Id("data", "none"), "No weather", GroupId("data"), long.MaxValue, Flags: FacetNodeFlags.Missing));
    for (var index = 0; index < Missing.Length; index++)
    {
      batch.UpsertNode(dimension, new FacetNodeSpec(Id("data", "none:" + Missing[index].Id), Missing[index].Label, Id("data", "none"), index));
    }
  }

  private static void AddBands(FacetIndexBatch batch, string group, IReadOnlyList<Band> bands)
  {
    for (var index = 0; index < bands.Count; index++)
    {
      batch.UpsertNode(StoryFacets.WeatherDimension, new FacetNodeSpec(Id(group, bands[index].Id), bands[index].Label, GroupId(group), index));
    }
  }
}

/// <summary>
/// Sun and season, grouped and ordered: part of day and light and sun height from an hourly
/// reading, day length from any reading, and the season of every dated minnex item (turned south of
/// the equator; a rough date has one only when it is a month or a season).
/// </summary>
internal sealed class SunFacetSource : IFacetSource
{
  private static readonly (string Id, string Label, Band[] Bands)[] Groups =
  {
    ("part", "Part of day", new Band[] { new("dawn", "Dawn"), new("morning", "Morning"), new("afternoon", "Afternoon"), new("evening", "Evening"), new("dusk", "Dusk"), new("night", "Night") }),
    ("light", "Light", new Band[] { new("daylight", "Daylight"), new("golden-hour", "Golden hour"), new("blue-hour", "Blue hour"), new("twilight", "Twilight"), new("dark", "Dark") }),
    ("height", "Sun height", new Band[] { new("high", "High, 45° and up"), new("middle", "Middle, 20–45°"), new("low", "Low, 6–20°") }),
    ("daylength", "Day length", new Band[]
    {
      new("polar-night", "Polar night"), new("short", "Short, under 8 hours"), new("8-12", "8–12 hours"), new("12-16", "12–16 hours"),
      new("16-20", "16–20 hours"), new("midnight-sun", "Midnight sun"),
    }),
    ("season", "Season", new Band[] { new("spring", "Spring"), new("summer", "Summer"), new("autumn", "Autumn"), new("winter", "Winter") }),
  };

  public static FacetDimensionDefinition Definition { get; } = new(
      StoryFacets.SunDimension,
      "Sun and season",
      "Sun",
      FacetDimensionKind.Grouped,
      FacetDimensionOptions.NaturalOrder | FacetDimensionOptions.MultiValued | FacetDimensionOptions.CollapsedByDefault);

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[] { Definition };

  public static string Id(string group, string band) => $"sun:{group}:{band}";

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    for (var group = 0; group < Groups.Length; group++)
    {
      batch.UpsertNode(StoryFacets.SunDimension, new FacetNodeSpec($"sun:{Groups[group].Id}", Groups[group].Label, null, group));
      for (var index = 0; index < Groups[group].Bands.Length; index++)
      {
        var band = Groups[group].Bands[index];
        batch.UpsertNode(StoryFacets.SunDimension, new FacetNodeSpec(Id(Groups[group].Id, band.Id), band.Label, $"sun:{Groups[group].Id}", index));
      }
    }

    var weather = WeatherFacts.Load(connection, items);
    var stories = StoryFacets.StoryItemsOf(connection, items, cancellationToken);
    foreach (var item in items)
    {
      cancellationToken.ThrowIfCancellationRequested();
      batch.SetLeaves(item.Ordinal, StoryFacets.SunDimension, Leaves(stories.GetValueOrDefault(item.MinnexItemId), weather.GetValueOrDefault(item.MinnexItemId)));
    }
  }

  /// <summary>The sun and season leaves of one minnex item.</summary>
  public static List<string> Leaves(StoryItem? item, WeatherFacts? weather)
  {
    var leaves = new List<string>();
    if (weather is { IsHour: true, SunElevation: { } elevation } && item?.Time.Local is { } local)
    {
      var minute = (local.Hour * 60) + local.Minute;
      leaves.Add(Id("part", StoryFacets.Slug(WeatherReadings.PartOfDay(minute, weather.SunriseMinute, weather.SunsetMinute, elevation))));
      leaves.Add(Id("light", StoryFacets.Slug(WeatherReadings.Light(elevation))));
      var height = elevation switch
      {
        >= 45 => "high",
        >= 20 => "middle",
        >= 6 => "low",
        _ => null,
      };
      if (height is not null)
      {
        leaves.Add(Id("height", height));
      }
    }

    if (weather is { State: "hour" or "day", DaylightMinutes: { } daylight })
    {
      leaves.Add(Id("daylength", daylight switch
      {
        < 30 => "polar-night",
        < 480 => "short",
        < 720 => "8-12",
        < 960 => "12-16",
        < 1_200 => "16-20",
        _ => "midnight-sun",
      }));
    }

    if (item is not null && Season(item, weather?.Latitude ?? item.OwnPosition?.Latitude) is { } season)
    {
      leaves.Add(Id("season", season));
    }

    return leaves;
  }

  /// <summary>
  /// The season of a minnex item: by month, turned south of the equator; a rough month has its
  /// month's season; a rough season is the season the user chose; years, ranges and "around" a year have none.
  /// </summary>
  public static string? Season(StoryItem item, double? latitude)
  {
    var time = item.Time;
    if (time.Local is not { } local)
    {
      return null;
    }

    if (time.Precision == CapturePrecision.Season)
    {
      // The season's middle month; the user's own season needs no turning.
      return MonthSeason(local.Month);
    }

    if (time.Precision is not (CapturePrecision.Datetime or CapturePrecision.Date or CapturePrecision.Month))
    {
      return null;
    }

    var season = MonthSeason(local.Month);
    return latitude is < 0 ? season switch
    {
      "winter" => "summer",
      "summer" => "winter",
      "spring" => "autumn",
      _ => "spring",
    } : season;
  }

  private static string MonthSeason(int month) => month switch
  {
    12 or 1 or 2 => "winter",
    3 or 4 or 5 => "spring",
    6 or 7 or 8 => "summer",
    _ => "autumn",
  };
}
