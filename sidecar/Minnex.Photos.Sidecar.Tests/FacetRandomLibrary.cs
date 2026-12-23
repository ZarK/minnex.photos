using Minnex.Photos.Sidecar;

/// <summary>Random libraries and queries that reach every selection rule: trees with inner leaves, groups, hidden people, default exclusions, stacks and searches.</summary>
internal static class FacetRandomLibrary
{
  public static FacetTestLibrary Create(Random random, int itemCount)
  {
    var library = new FacetTestLibrary();

    var date = library.AddDimension(new FacetDimensionDefinition("date", "Dates", "Date", FacetDimensionKind.Hierarchy, FacetDimensionOptions.NaturalOrder));
    for (var year = 2021; year <= 2023; year++)
    {
      date.Add($"date:{year}", $"{year}", order: -year);
      for (var month = 1; month <= 3; month++)
      {
        date.Add($"date:{year}-{month:D2}", $"Month {month}", $"date:{year}", month);
        for (var day = 1; day <= 4; day++)
        {
          date.Add($"date:{year}-{month:D2}-{day:D2}", $"Day {day}", $"date:{year}-{month:D2}", day);
        }

        date.Add($"date:{year}-{month:D2}~", "Day not known", $"date:{year}-{month:D2}", 32);
      }

      date.Add($"date:{year}~", "Month not known", $"date:{year}", 13);
    }

    date.Add("date:none", "No date", order: long.MaxValue, flags: FacetNodeFlags.Missing);

    var people = library.AddDimension(new FacetDimensionDefinition("person", "People", "Person", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued | FacetDimensionOptions.HiddenValuesVeilItems));
    for (var i = 0; i < 8; i++)
    {
      people.Add($"person:{i}", $"Person {i}", flags: i is 6 or 7 ? FacetNodeFlags.Hidden : FacetNodeFlags.None);
    }

    people.Add("person:none", "Nobody named", order: 100, flags: FacetNodeFlags.Missing);

    var places = library.AddDimension(new FacetDimensionDefinition("place", "Places", "Place", FacetDimensionKind.Hierarchy, FacetDimensionOptions.MultiValued));
    for (var country = 0; country < 3; country++)
    {
      places.Add($"place:c{country}", $"Country {country}");
      for (var region = 0; region < 2; region++)
      {
        places.Add($"place:c{country}r{region}", $"Region {country}.{region}", $"place:c{country}");
        for (var spot = 0; spot < 2; spot++)
        {
          places.Add($"place:c{country}r{region}p{spot}", $"Spot {country}.{region}.{spot}", $"place:c{country}r{region}");
        }
      }
    }

    places.Add("place:none", "No place yet", order: 100, flags: FacetNodeFlags.Missing);

    var weather = library.AddDimension(new FacetDimensionDefinition("weather", "Weather", "Weather", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued | FacetDimensionOptions.NaturalOrder));
    for (var group = 0; group < 3; group++)
    {
      weather.Add($"weather:g{group}", $"Group {group}", order: group);
      for (var value = 0; value < 3; value++)
      {
        weather.Add($"weather:g{group}v{value}", $"Band {group}.{value}", $"weather:g{group}", value);
      }
    }

    weather.Add("weather:g0v0a", "Drizzle", "weather:g0v0");
    weather.Add("weather:g0v0b", "Downpour", "weather:g0v0");

    var sensitive = library.AddDimension(new FacetDimensionDefinition("sensitive", "Sensitive", "Sensitive", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued | FacetDimensionOptions.NaturalOrder));
    sensitive.Add("sensitive:state", "State", order: 1);
    foreach (var state in new[] { "not", "blurred", "review", "hidden" })
    {
      sensitive.Add($"sensitive:{state}", state, "sensitive:state");
    }

    sensitive.Add("sensitive:category", "Category", order: 2);
    sensitive.Add("sensitive:exposure", "Exposure", "sensitive:category");
    sensitive.Add("sensitive:gore", "Gore", "sensitive:category");
    sensitive.DefaultExclusions.AddRange(new[] { "sensitive:blurred", "sensitive:review", "sensitive:hidden" });

    var tags = library.AddDimension(new FacetDimensionDefinition("tag", "AI keywords", "AI keyword", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued));
    for (var i = 0; i < 30; i++)
    {
      tags.Add($"tag:{i}", $"Tag {i}");
    }

    var details = library.AddDimension(new FacetDimensionDefinition("detail", "Details", "Detail", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued));
    foreach (var detail in new[] { "burst", "scan", "copies", "gps" })
    {
      details.Add($"detail:{detail}", detail);
    }

    for (var ordinal = 0; ordinal < itemCount; ordinal++)
    {
      // Leave gaps in the ordinals, as removed minnex items do.
      var itemOrdinal = ordinal * 3 + random.Next(0, 3);
      var roll = random.NextDouble();
      long sortKey;
      string dateLeaf;
      if (roll < 0.08)
      {
        sortKey = CaptureSortKey.Undated;
        dateLeaf = "date:none";
      }
      else
      {
        var year = random.Next(2021, 2024);
        var month = random.Next(1, 4);
        var day = random.Next(1, 5);
        var when = new DateOnly(year, month, day);
        var precision = random.NextDouble();
        if (precision < 0.08)
        {
          dateLeaf = $"date:{year}~";
          sortKey = CaptureSortKey.From(new DateOnly(year, 7, 1), new TimeOnly(12, 0));
        }
        else if (precision < 0.16)
        {
          dateLeaf = $"date:{year}-{month:D2}~";
          sortKey = CaptureSortKey.From(new DateOnly(year, month, 15), new TimeOnly(12, 0));
        }
        else
        {
          dateLeaf = $"date:{year}-{month:D2}-{day:D2}";
          sortKey = precision < 0.25 ? CaptureSortKey.From(when, null) : CaptureSortKey.From(when, new TimeOnly(random.Next(0, 3) * 8, 0));
        }
      }

      // Bursts: frames of one day share a stack; a few stacks reach across days.
      var stackRoll = random.NextDouble();
      var stack = stackRoll < 0.4 && sortKey != CaptureSortKey.Undated
          ? 1 + CaptureSortKey.DayNumberOf(sortKey) * 2 + random.Next(0, 2)
          : stackRoll < 0.45 ? 1 + random.Next(0, 4) : 0;
      var item = library.AddItem(itemOrdinal, sortKey, (ulong)random.Next(0, itemCount), stack, (float)random.Next(0, 5));
      item.With("date", dateLeaf);

      // The levels above bursts hold whole stacks of the level below; some reach across days too.
      var below = stack;
      for (var level = 0; level < StackLevelCells.Count; level++)
      {
        var levelRoll = random.NextDouble();
        var levelStack = below != 0 && levelRoll < 0.7 ? below + (level + 1) * 100_000
            : levelRoll < 0.85 && sortKey != CaptureSortKey.Undated ? (level + 1) * 1_000_000 + CaptureSortKey.DayNumberOf(sortKey) * 2 + random.Next(0, 2)
            : levelRoll < 0.9 ? (level + 1) * 1_000_000 + random.Next(0, 4) : 0;
        item.LevelStacks[level] = levelStack;
        item.LevelCovers[level] = random.Next(0, 5);
        below = levelStack;
      }

      var personCount = random.Next(0, 4);
      item.With("person", personCount == 0 ? new[] { "person:none" } : Pick(random, people.Nodes.Take(8).Select(node => node.Id), personCount));
      var placeRoll = random.NextDouble();
      if (placeRoll < 0.15)
      {
        item.With("place", "place:none");
      }
      else if (placeRoll < 0.85)
      {
        item.With("place", Pick(random, places.Nodes.Where(node => node.Id != "place:none").Select(node => node.Id), random.Next(1, 3)));
      }

      if (random.NextDouble() < 0.8)
      {
        var bands = new List<string>();
        for (var group = 0; group < 3; group++)
        {
          if (random.NextDouble() < 0.6)
          {
            var value = random.Next(0, 3);
            bands.Add(group == 0 && value == 0 && random.NextDouble() < 0.5 ? (random.Next(0, 2) == 0 ? "weather:g0v0a" : "weather:g0v0b") : $"weather:g{group}v{value}");
          }
        }

        item.With("weather", bands.ToArray());
      }

      var state = random.NextDouble() switch
      {
        < 0.8 => "sensitive:not",
        < 0.9 => "sensitive:blurred",
        < 0.95 => "sensitive:review",
        _ => "sensitive:hidden",
      };
      item.With("sensitive", state == "sensitive:not" || random.NextDouble() < 0.5 ? new[] { state } : new[] { state, random.Next(0, 2) == 0 ? "sensitive:exposure" : "sensitive:gore" });
      item.With("tag", Pick(random, tags.Nodes.Select(node => node.Id), random.Next(0, 6)));
      item.With("detail", Pick(random, details.Nodes.Select(node => node.Id), random.Next(0, 3)));
    }

    return library;
  }

  public static LibraryQuery RandomQuery(Random random, FacetTestLibrary library)
  {
    var selections = new Dictionary<string, FacetSelection>(StringComparer.Ordinal);
    foreach (var dimension in library.Dimensions)
    {
      if (random.NextDouble() >= 0.35)
      {
        continue;
      }

      var ids = dimension.Nodes.Select(node => node.Id).ToArray();
      var selected = Pick(random, ids, random.Next(0, 4)).ToList();
      var excluded = new List<string>();
      var excludedCount = random.Next(0, 3);
      for (var i = 0; i < excludedCount; i++)
      {
        // Leave values out under chosen ones as often as on their own.
        var under = selected.Count > 0 && random.Next(0, 2) == 0
            ? dimension.Nodes.Where(node => IsBelow(dimension, node.Id, selected[random.Next(0, selected.Count)])).Select(node => node.Id).ToArray()
            : ids;
        if (under.Length > 0)
        {
          excluded.Add(under[random.Next(0, under.Length)]);
        }
      }

      if (random.NextDouble() < 0.08)
      {
        selected.Add($"{dimension.Definition.Key}:gone");
      }

      if (random.NextDouble() < 0.08)
      {
        excluded.Add($"{dimension.Definition.Key}:gone-too");
      }

      if (random.NextDouble() < 0.05 && selected.Count > 0)
      {
        // A value both chosen and left out counts as left out.
        excluded.Add(selected[0]);
      }

      selections[dimension.Definition.Key] = FacetSelection.Of(selected, excluded);
    }

    var scopeNodes = new List<FacetNodeRef>();
    if (random.NextDouble() < 0.15)
    {
      var person = random.Next(0, 9);
      scopeNodes.Add(new FacetNodeRef("person", person == 8 ? "person:none" : $"person:{person}"));
    }

    var sets = new List<OrdinalBitmap>();
    if (random.NextDouble() < 0.15)
    {
      sets.Add(OrdinalBitmap.FromUnsorted(library.Items.Keys.Where(_ => random.NextDouble() < 0.5)));
    }

    LibrarySearch? search = null;
    var groupBy = LibraryGrouping.Date;
    if (random.NextDouble() < 0.2)
    {
      var found = library.Items.Keys.Where(_ => random.NextDouble() < 0.4).ToArray();
      var scores = found.Select(_ => (float)Math.Round(random.NextDouble(), 2)).ToArray();
      var rules = new[] { MatchTierRule.PictureWords, MatchTierRule.TextInPhotos, MatchTierRule.LooksLike, MatchTierRule.Uncalibrated };
      search = new LibrarySearch(found, scores, rules[random.Next(0, rules.Length)]);
      groupBy = random.Next(0, 2) == 0 ? LibraryGrouping.Match : LibraryGrouping.Date;
    }

    string? groupDimension = null;
    if (groupBy == LibraryGrouping.Date && random.NextDouble() < 0.25)
    {
      groupBy = LibraryGrouping.Dimension;
      groupDimension = new[] { "place", "person", "tag", "detail", "date", "trip" }[random.Next(0, 6)];
    }

    var sorts = new[] { LibrarySort.Newest, LibrarySort.Oldest, LibrarySort.Count, LibrarySort.Name };
    return new LibraryQuery
    {
      Selections = selections,
      Scope = new LibraryScope { Nodes = scopeNodes, Sets = sets },
      Search = search,
      GroupBy = groupBy,
      GroupDimension = groupDimension,
      Stacks = (StackLevel)random.Next(0, 5),
      Sort = sorts[random.Next(0, sorts.Length)],
      IncludeVeiled = random.NextDouble() < 0.1,
    };
  }

  private static bool IsBelow(FacetTestLibrary.TestDimension dimension, string id, string ancestor) =>
      id != ancestor && dimension.WithAncestors(id).Contains(ancestor);

  private static string[] Pick(Random random, IEnumerable<string> ids, int count)
  {
    var pool = ids.ToList();
    var picked = new List<string>();
    for (var i = 0; i < count && pool.Count > 0; i++)
    {
      var at = random.Next(0, pool.Count);
      picked.Add(pool[at]);
      pool.RemoveAt(at);
    }

    return picked.ToArray();
  }
}
