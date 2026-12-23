using System.Globalization;
using Minnex.Photos.Sidecar;

/// <summary>
/// A synthetic library of any size with the dimension shapes of a real one: dates over 20 years,
/// places four levels deep, a few thousand people with a few hidden, an AI keyword dimension with
/// 12,000 open-vocabulary tags and about 15 per item, grouped bands for tone, weather and sun,
/// cameras, files, folders, capture modes, sensitivity with its default exclusion, and bursts.
/// Popular values are drawn more often than rare ones, as in real libraries.
/// </summary>
internal sealed class FacetScaleLibrary
{
  public const int TagCount = 12_000;
  public const string TagGroupId = "ai:g:things";

  private readonly Random random;
  private readonly int itemCount;
  private readonly int[] dayOf;

  private FacetScaleLibrary(int itemCount, int seed)
  {
    this.itemCount = itemCount;
    random = new Random(seed);
    dayOf = new int[itemCount];
    Index = new FacetIndex();
  }

  public FacetIndex Index { get; }

  public int ItemCount => itemCount;

  /// <summary>The value ids per dimension, for picking selections.</summary>
  public Dictionary<string, List<string>> Values { get; } = new(StringComparer.Ordinal);

  /// <summary>The top-level values per dimension.</summary>
  public Dictionary<string, List<string>> TopLevels { get; } = new(StringComparer.Ordinal);

  public List<string> HiddenPeople { get; } = new();

  public static FacetScaleLibrary Build(int itemCount, int seed = 20260929)
  {
    var library = new FacetScaleLibrary(itemCount, seed);
    library.AddItemsWithDates();
    library.AddPlaces();
    library.AddPeople();
    library.AddFlatTree("source", "Sources", "Source", FacetDimensionKind.Hierarchy, FacetDimensionOptions.CollapsedByDefault, kinds: 6, perKind: 10, missingShare: 0, zipf: 1.1);
    library.AddFlatTree("event", "Events", "Event", FacetDimensionKind.Hierarchy, FacetDimensionOptions.MultiValued, kinds: 2, perKind: 150, missingShare: 0.8, zipf: 0.9, missingLabel: "Not in an event");
    library.AddFlatTree("trip", "Trips", "Trip", FacetDimensionKind.Hierarchy, FacetDimensionOptions.NaturalOrder, kinds: 20, perKind: 20, missingShare: 0.85, zipf: 0.5, missingLabel: "Not on a trip");
    library.AddFlatTree("workout", "Workouts", "Workout", FacetDimensionKind.Hierarchy, FacetDimensionOptions.None, kinds: 5, perKind: 400, missingShare: 0.98, zipf: 0.7);
    library.AddKeywordsAndTags();
    library.AddFlatTree("content", "Content type", "Content type", FacetDimensionKind.Flat, FacetDimensionOptions.None, kinds: 15, perKind: 0, missingShare: 0, zipf: 3.0);
    library.AddFlatTree("theme", "Themes", "Theme", FacetDimensionKind.Flat, FacetDimensionOptions.None, kinds: 200, perKind: 0, missingShare: 0.1, zipf: 0.8);
    library.AddFlatTree("color", "Colors", "Color", FacetDimensionKind.Hierarchy, FacetDimensionOptions.None, kinds: 12, perKind: 5, missingShare: 0.05, zipf: 1.0, missingLabel: "Not analyzed");
    library.AddFlatTree("hue", "Hue", "Hue", FacetDimensionKind.Flat, FacetDimensionOptions.Hidden, kinds: 39, perKind: 0, missingShare: 0.05, zipf: 0.6);
    library.AddBands("tone", "Tone", groups: 9, bands: 5, coverage: 0.95);
    library.AddBands("weather", "Weather", groups: 13, bands: 5, coverage: 0.7);
    library.AddBands("sun", "Sun and season", groups: 5, bands: 5, coverage: 0.8);
    library.AddFolders();
    library.AddFlatTree("import", "Imports", "Import", FacetDimensionKind.Flat, FacetDimensionOptions.CollapsedByDefault, kinds: 50, perKind: 0, missingShare: 0, zipf: 1.2);
    library.AddBands("capture", "Capture", groups: 2, bands: 9, coverage: 0.3);
    library.AddBands("camera", "Camera", groups: 3, bands: 6, coverage: 0.6);
    library.AddFlatTree("origin", "Origin", "Origin", FacetDimensionKind.Hierarchy, FacetDimensionOptions.None, kinds: 6, perKind: 30, missingShare: 0, zipf: 1.5);
    library.AddFiles();
    library.AddBands("detail", "Details", groups: 4, bands: 1, coverage: 0.3);
    library.AddBands("quality", "Quality", groups: 5, bands: 4, coverage: 0.95);
    library.AddSensitive();
    library.AddFlatTree("export", "Export", "Export", FacetDimensionKind.Hierarchy, FacetDimensionOptions.NaturalOrder, kinds: 2, perKind: 5, missingShare: 0, zipf: 4.0);
    library.AddBands("tidy", "Tidy", groups: 5, bands: 4, coverage: 0.4);
    return library;
  }

  /// <summary>
  /// Dates over 20 years, more in recent years, with date-only, rough and undated items; bursts of 2 to 8 frames; and
  /// the stacks above bursts, made of the photos of one day within two minutes, half an hour and three hours, each
  /// holding the bursts in it whole.
  /// </summary>
  private void AddItemsWithDates()
  {
    var batch = new FacetIndexBatch();
    batch.DefineDimension(DateFacet.Definition);
    var first = new DateOnly(2006, 1, 1).DayNumber;
    var last = new DateOnly(2025, 12, 31).DayNumber;
    var span = last - first + 1;
    var leaves = new string[itemCount];
    var dayIds = new Dictionary<int, string>();
    var stackId = 0;
    var burstLeft = 0;
    var burstKey = 0L;
    var keys = new long[itemCount];
    var bursts = new int[itemCount];
    for (var ordinal = 0; ordinal < itemCount; ordinal++)
    {
      batch.AddItem(ordinal);
      if (burstLeft > 0)
      {
        // The next frame of a burst: the same day, a second later.
        burstLeft--;
        burstKey += 1000;
        dayOf[ordinal] = dayOf[ordinal - 1];
        leaves[ordinal] = leaves[ordinal - 1];
        batch.SetCaptureOrder(ordinal, burstKey, (ulong)random.NextInt64());
        batch.SetStack(ordinal, stackId, random.Next(0, 100));
        keys[ordinal] = burstKey;
        bursts[ordinal] = stackId;
        continue;
      }

      var roll = random.NextDouble();
      if (roll < 0.03)
      {
        dayOf[ordinal] = -1;
        leaves[ordinal] = DateFacet.AddNoDate(batch);
        batch.SetCaptureOrder(ordinal, CaptureSortKey.Undated, (ulong)random.NextInt64());
        continue;
      }

      // Recent years hold more photos.
      var day = first + (int)(span * Math.Sqrt(random.NextDouble()));
      var date = DateOnly.FromDayNumber(day);
      dayOf[ordinal] = day;
      long key;
      if (roll < 0.04)
      {
        leaves[ordinal] = DateFacet.AddMonthNotKnown(batch, date.Year);
        key = CaptureSortKey.From(new DateOnly(date.Year, 7, 1), new TimeOnly(12, 0));
      }
      else if (roll < 0.05)
      {
        leaves[ordinal] = DateFacet.AddDayNotKnown(batch, date.Year, date.Month);
        key = CaptureSortKey.From(new DateOnly(date.Year, date.Month, 15), new TimeOnly(12, 0));
      }
      else
      {
        if (!dayIds.TryGetValue(day, out var dayId))
        {
          dayId = DateFacet.AddDay(batch, date);
          dayIds[day] = dayId;
        }

        leaves[ordinal] = dayId;
        key = roll < 0.07 ? CaptureSortKey.From(date, null) : CaptureSortKey.From(date, new TimeOnly(random.NextInt64(TimeSpan.TicksPerDay)));
        if (roll > 0.93 && ordinal + 8 < itemCount)
        {
          stackId++;
          burstLeft = random.Next(1, 8);
          burstKey = key;
          batch.SetStack(ordinal, stackId, random.Next(0, 100));
          bursts[ordinal] = stackId;
        }
      }

      batch.SetCaptureOrder(ordinal, key, (ulong)random.NextInt64());
      keys[ordinal] = key;
    }

    AddStackLevels(batch, keys, bursts);

    for (var ordinal = 0; ordinal < itemCount; ordinal++)
    {
      batch.SetLeaves(ordinal, DateFacet.DimensionKey, new[] { leaves[ordinal] });
    }

    Index.Apply(batch);
    var years = Index.Children(DateFacet.DimensionKey).Select(node => node.Id).ToList();
    TopLevels[DateFacet.DimensionKey] = years;
    Values[DateFacet.DimensionKey] = years.SelectMany(year => new[] { year }.Concat(Index.Children(DateFacet.DimensionKey, year).Select(node => node.Id))).ToList();
  }

  /// <summary>
  /// The stacks above bursts: the dated photos with a time of day fall into windows of two minutes, half an hour and
  /// three hours of their day, and a burst goes where its first frame falls. A stack is named by its first member.
  /// </summary>
  private void AddStackLevels(FacetIndexBatch batch, long[] keys, int[] bursts)
  {
    var windows = new[] { 120_000L, 1_800_000L, 10_800_000L };
    var named = windows.Select(_ => new Dictionary<long, int>()).ToArray();
    var burstWindow = windows.Select(_ => new Dictionary<int, long>()).ToArray();
    for (var ordinal = 0; ordinal < itemCount; ordinal++)
    {
      var key = keys[ordinal];
      if (key == CaptureSortKey.Undated || CaptureSortKey.IsDateOnly(key))
      {
        continue;
      }

      var stacks = new int[windows.Length];
      for (var level = 0; level < windows.Length; level++)
      {
        var window = CaptureSortKey.Milliseconds(key) / windows[level];
        if (bursts[ordinal] != 0 && !burstWindow[level].TryAdd(bursts[ordinal], window))
        {
          window = burstWindow[level][bursts[ordinal]];
        }

        if (!named[level].TryGetValue(window, out var stack))
        {
          stack = ordinal + 1;
          named[level][window] = stack;
        }

        stacks[level] = stack;
      }

      batch.SetStackLevels(ordinal, new StackLevelCells(stacks[0], random.Next(0, 100), stacks[1], random.Next(0, 100), stacks[2], random.Next(0, 100)));
    }
  }

  /// <summary>Countries, regions, towns and places; a few items in two places and a quarter with no place yet.</summary>
  private void AddPlaces()
  {
    var nodes = new List<FacetNodeSpec>();
    var places = new List<string>();
    var countries = new List<string>();
    for (var country = 0; country < 40; country++)
    {
      var countryId = $"place:country:{country}";
      countries.Add(countryId);
      nodes.Add(new FacetNodeSpec(countryId, $"Country {country}"));
      var regions = country < 3 ? 20 : 4;
      for (var region = 0; region < regions; region++)
      {
        var regionId = $"place:region:{country}-{region}";
        nodes.Add(new FacetNodeSpec(regionId, $"Region {country}-{region}", countryId));
        var towns = country < 3 ? 25 : 4;
        for (var town = 0; town < towns; town++)
        {
          var townId = $"place:town:{country}-{region}-{town}";
          nodes.Add(new FacetNodeSpec(townId, $"Town {country}-{region}-{town}", regionId));
          for (var spot = 0; spot < 4; spot++)
          {
            var placeId = $"place:{country}-{region}-{town}-{spot}";
            nodes.Add(new FacetNodeSpec(placeId, $"Place {country}-{region}-{town}-{spot}", townId));
            places.Add(placeId);
          }
        }
      }
    }

    nodes.Add(new FacetNodeSpec("place:none", "No place yet", Order: long.MaxValue, Flags: FacetNodeFlags.Missing));
    var sampler = new ZipfSampler(places.Count, 1.05, random);
    Define(new FacetDimensionDefinition("place", "Places", "Place", FacetDimensionKind.Hierarchy, FacetDimensionOptions.MultiValued), nodes, ordinal =>
    {
      var roll = random.NextDouble();
      return roll < 0.25 ? new[] { "place:none" } : roll < 0.3 ? new[] { places[sampler.Next()], places[sampler.Next()] } : new[] { places[sampler.Next()] };
    });
    TopLevels["place"] = countries.Append("place:none").ToList();
  }

  /// <summary>2,000 named people, most photographed first, five of them hidden; 40% of items name nobody.</summary>
  private void AddPeople()
  {
    var nodes = new List<FacetNodeSpec>();
    var people = new List<string>();
    for (var person = 0; person < 2000; person++)
    {
      var hidden = person % 400 == 17;
      var id = $"person:{person}";
      people.Add(id);
      if (hidden)
      {
        HiddenPeople.Add(id);
      }

      nodes.Add(new FacetNodeSpec(id, $"Person {person}", Flags: hidden ? FacetNodeFlags.Hidden : FacetNodeFlags.None));
    }

    nodes.Add(new FacetNodeSpec("person:none", "Nobody named", Order: long.MaxValue, Flags: FacetNodeFlags.Missing));
    var sampler = new ZipfSampler(people.Count, 1.0, random);
    Define(
        new FacetDimensionDefinition("person", "People", "Person", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued | FacetDimensionOptions.HiddenValuesVeilItems, FacetPresentation.Faces),
        nodes,
        ordinal =>
        {
          var count = random.NextDouble() < 0.4 ? 0 : 1 + (int)(random.NextDouble() * random.NextDouble() * 4);
          return count == 0 ? new[] { "person:none" } : Enumerable.Range(0, count).Select(_ => people[sampler.Next()]).Distinct().ToArray();
        });
    TopLevels["person"] = people.Append("person:none").ToList();
  }

  /// <summary>AI keywords: three curated groups and 12,000 open-vocabulary tags in a fourth group, about 15 tags per item.</summary>
  private void AddKeywordsAndTags()
  {
    var nodes = new List<FacetNodeSpec>();
    var curated = new List<string>();
    foreach (var (group, label, size) in new[] { ("scene", "Scenes", 60), ("subject", "Things and people", 120), ("activity", "Activities and occasions", 60) })
    {
      nodes.Add(new FacetNodeSpec($"ai:g:{group}", label, Order: curated.Count));
      for (var i = 0; i < size; i++)
      {
        var id = $"ai:{group}:{i}";
        curated.Add(id);
        nodes.Add(new FacetNodeSpec(id, $"{label} keyword {i}", $"ai:g:{group}"));
      }
    }

    nodes.Add(new FacetNodeSpec(TagGroupId, "Things, scenes and more", Order: 1000));
    var tags = new List<string>();
    for (var i = 0; i < TagCount; i++)
    {
      var id = $"tag:{i}";
      tags.Add(id);
      nodes.Add(new FacetNodeSpec(id, $"tag word {i.ToString(CultureInfo.InvariantCulture)}", TagGroupId));
    }

    var tagSampler = new ZipfSampler(tags.Count, 0.9, random);
    var keywordSampler = new ZipfSampler(curated.Count, 1.0, random);
    var chosen = new HashSet<int>();
    Define(
        new FacetDimensionDefinition("ai", "AI keywords", "AI keyword", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued),
        nodes,
        ordinal =>
        {
          chosen.Clear();
          var wanted = 10 + random.Next(0, 11);
          for (var attempt = 0; attempt < wanted * 2 && chosen.Count < wanted; attempt++)
          {
            chosen.Add(tagSampler.Next());
          }

          var leaves = new string[chosen.Count + 2];
          var n = 0;
          foreach (var tag in chosen)
          {
            leaves[n++] = tags[tag];
          }

          leaves[n++] = curated[keywordSampler.Next()];
          leaves[n] = curated[keywordSampler.Next()];
          return leaves.Distinct().ToArray();
        });
    TopLevels["ai"] = new List<string> { "ai:g:scene", "ai:g:subject", "ai:g:activity", TagGroupId };
  }

  /// <summary>Source folders with three levels of subfolders; one folder per item.</summary>
  private void AddFolders()
  {
    var nodes = new List<FacetNodeSpec>();
    var leaves = new List<string>();
    for (var source = 0; source < 3; source++)
    {
      var sourceId = $"folder:{source}";
      nodes.Add(new FacetNodeSpec(sourceId, $"Source folder {source}"));
      for (var year = 0; year < 20; year++)
      {
        var yearId = $"{sourceId}/{2006 + year}";
        nodes.Add(new FacetNodeSpec(yearId, $"{2006 + year}", sourceId));
        for (var sub = 0; sub < 30; sub++)
        {
          var subId = $"{yearId}/{sub}";
          nodes.Add(new FacetNodeSpec(subId, $"Folder {sub}", yearId));
          leaves.Add(subId);
        }
      }
    }

    var sampler = new ZipfSampler(leaves.Count, 0.7, random);
    Define(new FacetDimensionDefinition("folder", "Folders", "Folder", FacetDimensionKind.Hierarchy), nodes, ordinal => new[] { leaves[sampler.Next()] });
    TopLevels["folder"] = nodes.Where(node => node.ParentId is null).Select(node => node.Id).ToList();
  }

  /// <summary>File: format, resolution tiers with exact pixel sizes, shape, file size and video length, one value per group.</summary>
  private void AddFiles()
  {
    var nodes = new List<FacetNodeSpec>();
    var groups = new List<List<string>>();
    void Group(string id, string label, IEnumerable<(string Id, string Label, string? Parent)> values)
    {
      nodes.Add(new FacetNodeSpec(id, label, Order: groups.Count));
      var leaves = new List<string>();
      foreach (var (valueId, valueLabel, parent) in values)
      {
        nodes.Add(new FacetNodeSpec(valueId, valueLabel, parent ?? id));
        leaves.Add(valueId);
      }

      groups.Add(leaves);
    }

    Group("file:g:format", "Format", Enumerable.Range(0, 20).Select(i => ($"file:format:{i}", $"Format {i}", (string?)null)));
    var tiers = Enumerable.Range(0, 8).Select(i => ($"file:tier:{i}", $"Tier {i}", (string?)"file:g:resolution")).ToList();
    var sizes = Enumerable.Range(0, 480).Select(i => ($"file:size:{i}", $"{4000 - i * 7} × {3000 - i * 5}", (string?)$"file:tier:{i % 8}")).ToList();
    nodes.Add(new FacetNodeSpec("file:g:resolution", "Resolution", Order: 1));
    foreach (var (id, label, parent) in tiers)
    {
      nodes.Add(new FacetNodeSpec(id, label, parent));
    }

    groups.Add(new List<string>());
    Group("file:g:shape", "Shape", Enumerable.Range(0, 15).Select(i => ($"file:shape:{i}", $"Shape {i}", (string?)null)));
    Group("file:g:bytes", "File size", Enumerable.Range(0, 5).Select(i => ($"file:bytes:{i}", $"Size band {i}", (string?)null)));
    Group("file:g:length", "Video length", Enumerable.Range(0, 4).Select(i => ($"file:length:{i}", $"Length band {i}", (string?)null)));
    foreach (var (id, label, parent) in sizes)
    {
      nodes.Add(new FacetNodeSpec(id, label, parent));
    }

    var sizeSampler = new ZipfSampler(sizes.Count, 1.2, random);
    var formatSampler = new ZipfSampler(20, 1.5, random);
    var shapeSampler = new ZipfSampler(15, 1.3, random);
    Define(new FacetDimensionDefinition("file", "File", "File", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued | FacetDimensionOptions.CollapsedByDefault), nodes, ordinal =>
    {
      var leaves = new List<string>(5)
      {
        groups[0][formatSampler.Next()],
        sizes[sizeSampler.Next()].Item1,
        groups[2][shapeSampler.Next()],
        groups[3][random.Next(0, 5)],
      };
      if (random.NextDouble() < 0.08)
      {
        leaves.Add(groups[4][random.Next(0, 4)]);
      }

      return leaves.ToArray();
    });
    TopLevels["file"] = new List<string> { "file:g:format", "file:g:resolution", "file:g:shape", "file:g:bytes", "file:g:length" };
  }

  /// <summary>Sensitive: state, category, confidence, decided by and model, keeping blurred, review and hidden items out by default.</summary>
  private void AddSensitive()
  {
    var nodes = new List<FacetNodeSpec>();
    void Group(string id, string label, int order, params string[] values)
    {
      nodes.Add(new FacetNodeSpec(id, label, Order: order));
      for (var i = 0; i < values.Length; i++)
      {
        nodes.Add(new FacetNodeSpec($"{id}:{values[i]}", values[i], id, i));
      }
    }

    Group("sensitive:state", "State", 0, "not", "blurred", "review", "revealed", "hidden");
    Group("sensitive:category", "Category", 1, "partial", "explicit", "context", "gore", "violence", "documents", "medical", "detector", "unknown");
    Group("sensitive:confidence", "Confidence", 2, "high", "medium", "low");
    Group("sensitive:source", "Decided by", 3, "classifier", "override");
    Group("sensitive:model", "Model", 4, "siglip2");
    Define(
        new FacetDimensionDefinition("sensitive", "Sensitive", "Sensitive", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued | FacetDimensionOptions.NaturalOrder),
        nodes,
        ordinal =>
        {
          var roll = random.NextDouble();
          var state = roll < 0.97 ? "not" : roll < 0.985 ? "blurred" : roll < 0.995 ? "review" : roll < 0.998 ? "revealed" : "hidden";
          var leaves = new List<string> { $"sensitive:state:{state}", "sensitive:model:siglip2", random.NextDouble() < 0.99 ? "sensitive:source:classifier" : "sensitive:source:override" };
          if (state != "not")
          {
            leaves.Add($"sensitive:category:{new[] { "partial", "explicit", "context", "gore", "violence", "documents", "medical", "detector", "unknown" }[random.Next(0, 9)]}");
            leaves.Add($"sensitive:confidence:{new[] { "high", "medium", "low" }[random.Next(0, 3)]}");
          }

          return leaves.ToArray();
        },
        defaultExclusions: new[] { "sensitive:state:blurred", "sensitive:state:review", "sensitive:state:hidden" });
    TopLevels["sensitive"] = new List<string> { "sensitive:state", "sensitive:category", "sensitive:confidence", "sensitive:source", "sensitive:model" };
  }

  /// <summary>A grouped dimension of bands: every item holds one band in each group it has a value for.</summary>
  private void AddBands(string key, string label, int groups, int bands, double coverage)
  {
    var nodes = new List<FacetNodeSpec>();
    for (var group = 0; group < groups; group++)
    {
      nodes.Add(new FacetNodeSpec($"{key}:g{group}", $"{label} group {group}", Order: group));
      for (var band = 0; band < bands; band++)
      {
        nodes.Add(new FacetNodeSpec($"{key}:g{group}:b{band}", $"{label} band {group}.{band}", $"{key}:g{group}", band));
      }
    }

    Define(new FacetDimensionDefinition(key, label, label, FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued | FacetDimensionOptions.NaturalOrder), nodes, ordinal =>
    {
      if (random.NextDouble() >= coverage)
      {
        return Array.Empty<string>();
      }

      var leaves = new List<string>(groups);
      for (var group = 0; group < groups; group++)
      {
        if (groups <= 4 && random.NextDouble() < 0.5)
        {
          continue;
        }

        // Bands in the middle of a scale are the common ones.
        var band = Math.Min(bands - 1, (int)(bands * (random.NextDouble() + random.NextDouble()) / 2));
        leaves.Add($"{key}:g{group}:b{band}");
      }

      return leaves.ToArray();
    });
    TopLevels[key] = Enumerable.Range(0, groups).Select(group => $"{key}:g{group}").ToList();
  }

  /// <summary>A one- or two-level tree with popular values drawn more often and an optional missing-data value.</summary>
  private void AddFlatTree(string key, string label, string chipTag, FacetDimensionKind kind, FacetDimensionOptions options, int kinds, int perKind, double missingShare, double zipf, string? missingLabel = null)
  {
    var nodes = new List<FacetNodeSpec>();
    var leaves = new List<string>();
    for (var top = 0; top < kinds; top++)
    {
      var topId = $"{key}:{top}";
      nodes.Add(new FacetNodeSpec(topId, $"{label} {top}", Order: top));
      if (perKind == 0)
      {
        leaves.Add(topId);
        continue;
      }

      for (var child = 0; child < perKind; child++)
      {
        var id = $"{key}:{top}:{child}";
        nodes.Add(new FacetNodeSpec(id, $"{label} {top}.{child}", topId, child));
        leaves.Add(id);
      }
    }

    var missing = missingLabel is null ? null : $"{key}:none";
    if (missing is not null)
    {
      nodes.Add(new FacetNodeSpec(missing, missingLabel!, Order: long.MaxValue, Flags: FacetNodeFlags.Missing));
    }

    var sampler = new ZipfSampler(leaves.Count, zipf, random);
    Define(new FacetDimensionDefinition(key, label, chipTag, kind, options), nodes, ordinal =>
    {
      if (random.NextDouble() < missingShare)
      {
        return missing is null ? Array.Empty<string>() : new[] { missing };
      }

      return new[] { leaves[sampler.Next()] };
    });
    TopLevels[key] = nodes.Where(node => node.ParentId is null).Select(node => node.Id).ToList();
  }

  private void Define(FacetDimensionDefinition definition, List<FacetNodeSpec> nodes, Func<int, string[]> leavesOf, string[]? defaultExclusions = null)
  {
    var batch = new FacetIndexBatch();
    batch.DefineDimension(definition);
    foreach (var node in nodes)
    {
      batch.UpsertNode(definition.Key, node);
    }

    if (defaultExclusions is not null)
    {
      batch.SetDefaultExclusions(definition.Key, defaultExclusions);
    }

    for (var ordinal = 0; ordinal < itemCount; ordinal++)
    {
      batch.SetLeaves(ordinal, definition.Key, leavesOf(ordinal));
    }

    Index.Apply(batch);
    Values[definition.Key] = nodes.Select(node => node.Id).ToList();
  }

  /// <summary>Draws indexes 0..n-1 with weight 1 / (i + 1)^s.</summary>
  private sealed class ZipfSampler
  {
    private readonly double[] cumulative;
    private readonly Random random;

    public ZipfSampler(int count, double exponent, Random random)
    {
      this.random = random;
      cumulative = new double[count];
      var total = 0.0;
      for (var i = 0; i < count; i++)
      {
        total += 1.0 / Math.Pow(i + 1, exponent);
        cumulative[i] = total;
      }

      for (var i = 0; i < count; i++)
      {
        cumulative[i] /= total;
      }
    }

    public int Next()
    {
      var at = Array.BinarySearch(cumulative, random.NextDouble());
      return Math.Min(cumulative.Length - 1, at >= 0 ? at : ~at);
    }
  }
}
