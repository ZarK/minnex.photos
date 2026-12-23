using System.Diagnostics;
using System.Globalization;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Times the library query at library scale (1,000,000 minnex items by default, or
/// MINNEX_FACET_SCALE_ITEMS) against the response-time targets: a query without counts within
/// 150 ms, a query with counts for the ten dimensions shown within 300 ms, the counts of an
/// opened level of 12,000 tags within 300 ms and suggestions within 100 ms, all at the 95th
/// percentile; and opening the index from its snapshot, with the first grid query, within 2 s.
/// </summary>
internal static class FacetScaleTests
{
  private const int Runs = 40;

  /// <summary>
  /// The grid index of the whole library carries, per member, its ordinal, day and rough label, and per
  /// tile its run, cover, shape, flags, copies and colour: nothing more, whatever the library's size.
  /// </summary>
  private static void RequireCompactGridIndex(FacetIndex index, LibraryQueryEngine engine)
  {
    var result = engine.Query(LibraryQuery.Library);
    var view = new LibraryView(index, new LibraryListRows());
    var clock = Stopwatch.StartNew();
    var grid = LibraryGridIndex.Build(view, result, new GridIndexContext("date", new bool[1], null, new HashSet<string> { "daySections" }));
    var bytes = grid.BinaryLength;
    var tag = grid.Tag();
    clock.Stop();
    var full = LibraryGridIndex.Build(view, result, new GridIndexContext("date", new bool[1], null, new HashSet<string> { "time", "precision", "section" })).BinaryLength;
    var days = result.Sections.Count(section => section.Level == LibrarySectionLevel.Day);
    Console.WriteLine($"Grid index of the whole library: {bytes:N0} bytes for {result.TileCount:N0} tiles ({(double)bytes / Math.Max(1, result.TileCount):F1} bytes a tile; {full:N0} with every column and day sections in the header), built and tagged in {clock.ElapsedMilliseconds} ms.");
    Require(bytes <= (10L * result.Members.Length) + (18L * result.TileCount) + (16L * days) + (64 * 1024), $"The grid index stays within 10 bytes a member and 18 a tile: {bytes:N0} bytes.");
    Require(bytes < full && tag.Length == 32, "The default grid index is smaller than one with every column.");
  }

  private static readonly string[] ShownDimensions = { "date", "place", "person", "source", "event", "ai", "content", "color", "weather", "file" };

  public static void Run()
  {
    var itemCount = int.TryParse(Environment.GetEnvironmentVariable("MINNEX_FACET_SCALE_ITEMS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var configured) ? configured : 1_000_000;
    Require(itemCount >= 10_000, "The facet scale test needs at least 10,000 minnex items.");
    Console.WriteLine($"Facet scale test: {itemCount:N0} minnex items, {(Debugger.IsAttached ? "debugger attached" : "no debugger")}, optimized build: {IsOptimized()}.");

    var heapBefore = GC.GetTotalMemory(forceFullCollection: true);
    var build = Stopwatch.StartNew();
    var library = FacetScaleLibrary.Build(itemCount);
    build.Stop();
    var index = library.Index;
    var heapAfter = GC.GetTotalMemory(forceFullCollection: true);
    var memory = index.MeasureMemory();
    Console.WriteLine($"Built {index.Dimensions.Count} dimensions with {memory.Nodes:N0} values over {index.ItemCount:N0} items in {build.Elapsed.TotalSeconds:F1} s.");
    Console.WriteLine($"Index memory: value sets {Mb(memory.MemberBytes)}, columns {Mb(memory.ColumnBytes)}; managed heap grew by {Mb(heapAfter - heapBefore)} (generator data included).");

    var engine = new LibraryQueryEngine(index);
    var random = new Random(4242);
    var cold = Time(() => engine.Query(LibraryQuery.Library));
    var coldCounts = Time(() => engine.Query(LibraryQuery.Library, ShownCounts(library, LibraryQuery.Library)));
    Console.WriteLine($"First query after building (capture order sorted): {cold:F1} ms; first counts (subtree sets built): {coldCounts:F1} ms.");
    RequireConsistentCounts(library, engine);
    RequireCompactGridIndex(index, engine);

    // Whole library, and with one to four chosen or left-out values; no counts.
    var queries = Enumerable.Range(0, Runs).Select(i => i % 2 == 0 ? LibraryQuery.Library : RandomQuery(random, library)).ToArray();
    Warm(() => engine.Query(queries[1]));
    var (gen0, gen2) = (GC.CollectionCount(0), GC.CollectionCount(2));
    var withoutCounts = queries.Select(query => Time(() => engine.Query(query))).ToArray();
    Console.WriteLine($"Garbage collections during {Runs} queries without counts: {GC.CollectionCount(0) - gen0} of generation 0, {GC.CollectionCount(2) - gen2} of generation 2.");
    var wholeLibrary = withoutCounts.Where((_, i) => i % 2 == 0).ToArray();

    // The grid query with counts of the ten dimensions a panel shows.
    var countQueries = Enumerable.Range(0, Runs).Select(_ => RandomQuery(random, library)).ToArray();
    Warm(() => engine.Query(countQueries[0], ShownCounts(library, countQueries[0])));
    var withCounts = countQueries.Select(query => Time(() => engine.Query(query, ShownCounts(library, query)))).ToArray();

    // The stack slider: the whole library and filtered views folded at each step above every photo on its own.
    var levelTimes = new Dictionary<StackLevel, double[]>();
    foreach (var level in new[] { StackLevel.Bursts, StackLevel.Moments, StackLevel.LookAlikes, StackLevel.Scenes })
    {
      var levelQueries = Enumerable.Range(0, Runs).Select(i => (i % 2 == 0 ? LibraryQuery.Library : RandomQuery(random, library)) with { Stacks = level }).ToArray();
      Warm(() => engine.Query(levelQueries[0]));
      levelTimes[level] = levelQueries.Select(query => Time(() => engine.Query(query))).ToArray();
      var tiles = engine.Query(LibraryQuery.Library with { Stacks = level }).TileCount;
      Console.WriteLine($"Stack slider at {StackLevels.Name(level)}: {tiles:N0} tiles; library.query p50 {Percentile(levelTimes[level], 0.5):F1} ms, p95 {Percentile(levelTimes[level], 0.95):F1} ms.");
    }

    // Grouped by the people or the places minnex items hold, with and without selections.
    var groupQueries = Enumerable.Range(0, Runs).Select(i =>
        (i % 4 < 2 ? LibraryQuery.Library : RandomQuery(random, library)) with
        {
          GroupBy = LibraryGrouping.Dimension,
          GroupDimension = i % 2 == 0 ? "person" : "place",
          Sort = i % 3 == 0 ? LibrarySort.Count : LibrarySort.Newest,
        }).ToArray();
    Warm(() => engine.Query(groupQueries[0]));
    (gen0, gen2) = (GC.CollectionCount(0), GC.CollectionCount(2));
    var grouped = groupQueries.Select(query => Time(() => engine.Query(query))).ToArray();
    Console.WriteLine($"Garbage collections during {Runs} grouped queries: {GC.CollectionCount(0) - gen0} of generation 0, {GC.CollectionCount(2) - gen2} of generation 2.");

    // One opened level of 12,000 tags.
    var tagRequest = new[] { new FacetCountRequest("ai", new[] { FacetScaleLibrary.TagGroupId }) };
    Warm(() => engine.Count(countQueries[0], tagRequest));
    var tagCounts = countQueries.Select(query => Time(() => engine.Count(query, tagRequest))).ToArray();
    var tagLevel = engine.Count(LibraryQuery.Library, tagRequest)["ai"];
    Require(tagLevel.Nodes.Count == FacetScaleLibrary.TagCount + 1, $"The opened tag level should count all {FacetScaleLibrary.TagCount:N0} tags and the level itself, counted {tagLevel.Nodes.Count:N0}.");

    // Suggestions for two to four typed characters.
    var texts = Enumerable.Range(0, Runs).Select(i => new[] { "ta", "tag w", "person 1", "cou", "tow", "12", "place 3", "band 2" }[i % 8]).ToArray();
    Warm(() => engine.Suggest(texts[0], countQueries[0]));
    var suggestions = texts.Select((text, i) => Time(() => engine.Suggest(text, countQueries[i]))).ToArray();

    var snapshot = MeasureSnapshot(library, index);
    var warm = index.MeasureMemory();
    var updates = MeasureUpdates(random, library, engine);

    Report("library.query without counts", withoutCounts, 150);
    Report("library.query without counts, whole library", wholeLibrary, 150);
    Report("library.query with counts for 10 dimensions", withCounts, 300);
    Report("library.query grouped by person or place", grouped, 150);
    Report("counts for one opened level of 12,000 tags", tagCounts, 300);
    Report("library.suggest", suggestions, 100);
    Console.WriteLine($"Snapshot: {Mb(snapshot.Bytes)} saved in {snapshot.SaveMs:F0} ms; opened in {snapshot.LoadMs:F0} ms; first grid query on the opened index {snapshot.FirstQueryMs:F0} ms (target 2,000 ms for both).");
    Console.WriteLine($"Index memory after the queries: value sets {Mb(warm.MemberBytes)}, subtree sets of inner values {Mb(warm.SubtreeBytes)}, columns {Mb(warm.ColumnBytes)}, capture order {Mb(warm.OrderBytes)}; {Mb(warm.TotalBytes)} in all.");
    Console.WriteLine($"After opening: first counts of the ten shown dimensions {snapshot.FirstCountsMs:F0} ms; preparing every subtree set in the background instead takes {snapshot.PrepareMs:F0} ms, after which those counts take {snapshot.PreparedCountsMs:F1} ms.");

    Require(Percentile(withoutCounts, 0.95) <= 150, "library.query without counts should answer within 150 ms at the 95th percentile.");
    Require(levelTimes.Values.All(times => Percentile(times, 0.95) <= 150), "library.query folded at any step of the stack slider should answer within 150 ms at the 95th percentile.");
    Require(Percentile(withCounts, 0.95) <= 300, "library.query with counts for 10 dimensions should answer within 300 ms at the 95th percentile.");
    Require(Percentile(tagCounts, 0.95) <= 300, "Counts for an opened level of 12,000 tags should come within 300 ms at the 95th percentile.");
    Require(Percentile(suggestions, 0.95) <= 100, "library.suggest should answer within 100 ms at the 95th percentile.");
    Console.WriteLine($"One minnex item's new tags, person, place and time: applied in {updates.OneItemMs:F1} ms, next grid query {updates.QueryAfterOneMs:F1} ms (target: readable within 500 ms).");
    Console.WriteLine($"An import batch of {updates.ImportCount:N0} new minnex items with values in every dimension: applied in {updates.ImportMs:F1} ms, next query with counts {updates.QueryAfterImportMs:F1} ms.");
    Console.WriteLine($"A new sensitivity level, every item's Sensitive values replaced: applied in {updates.SensitiveMs:F0} ms, next query with counts {updates.QueryAfterSensitiveMs:F1} ms.");
    Require(snapshot.LoadMs + snapshot.FirstQueryMs <= 2000, "Opening the index from its snapshot and answering the first grid query should take at most 2 seconds.");
    Require(updates.OneItemMs + updates.QueryAfterOneMs <= 500, "A changed minnex item should be readable in a new grid query within 500 ms.");
  }

  /// <summary>Counts that can be checked by adding up: every dated item is in one year, every item in one folder.</summary>
  private static void RequireConsistentCounts(FacetScaleLibrary library, LibraryQueryEngine engine)
  {
    var counts = engine.Count(LibraryQuery.Library, new[] { new FacetCountRequest("date"), new FacetCountRequest("folder"), new FacetCountRequest("person") });
    var result = engine.Query(LibraryQuery.Library);
    var years = counts["date"].Nodes.Where(pair => pair.Key != "date").Sum(pair => pair.Value);
    Require(years == result.ItemCount && counts["date"].Total == result.ItemCount, $"The years and No date should add up to the {result.ItemCount:N0} items of the library, added up to {years:N0}.");
    var folders = counts["folder"].Nodes.Where(pair => pair.Key != "folder").Sum(pair => pair.Value);
    Require(folders == result.ItemCount, "Every item should be in exactly one source folder.");
    var hidden = library.HiddenPeople.Sum(person => counts["person"].Nodes[person]);
    Require(hidden > 0, "Hidden people should count the photos choosing them would show.");
    var veiled = engine.Query(LibraryQuery.Library with { IncludeVeiled = true }).ItemCount;
    Require(veiled > result.ItemCount && result.ItemCount > veiled * 9 / 10, "The veil should keep a small share of the library out of sight.");
    var dated = result.Sections.Where(section => section.Level == LibrarySectionLevel.Year).Sum(section => section.ItemCount);
    Require(dated == result.ItemCount && result.TileCount < result.ItemCount, "Year sections should cover every item, and bursts should fold into fewer tiles.");
  }

  private sealed record UpdateTimes(double OneItemMs, double QueryAfterOneMs, int ImportCount, double ImportMs, double QueryAfterImportMs, double SensitiveMs, double QueryAfterSensitiveMs);

  /// <summary>Times one minnex item's changes, as an intent write or a stage result makes them, and an import batch of new items.</summary>
  private static UpdateTimes MeasureUpdates(Random random, FacetScaleLibrary library, LibraryQueryEngine engine)
  {
    var index = library.Index;
    var ordinal = library.ItemCount / 2;
    var one = new FacetIndexBatch();
    one.SetLeaves(ordinal, "ai", new[] { "tag:1", "tag:2", "ai:scene:3" });
    one.SetLeaves(ordinal, "person", new[] { "person:5" });
    one.SetLeaves(ordinal, "place", new[] { Pick(random, library.Values["place"]) });
    one.SetCaptureOrder(ordinal, CaptureSortKey.From(new DateOnly(2015, 6, 1), new TimeOnly(10, 0)), 42);
    var oneMs = Time(() => index.Apply(one));
    var afterOne = Time(() => engine.Query(LibraryQuery.Library));
    Require(index.LeavesOf(ordinal, "person").SequenceEqual(new[] { "person:5" }), "The changed item should hold its new person.");

    const int importCount = 1000;
    var import = new FacetIndexBatch();
    var first = library.ItemCount;
    for (var i = 0; i < importCount; i++)
    {
      var added = first + i;
      var day = new DateOnly(2025, 12, 1).AddDays(random.Next(0, 31));
      import.AddItem(added);
      import.SetCaptureOrder(added, CaptureSortKey.From(day, new TimeOnly(random.Next(0, 24), random.Next(0, 60))), (ulong)random.NextInt64());
      import.SetStack(added, 0, 0);
      import.SetLeaves(added, DateFacet.DimensionKey, new[] { DateFacet.AddDay(import, day) });
      foreach (var (key, values) in library.Values)
      {
        if (key != DateFacet.DimensionKey)
        {
          import.SetLeaves(added, key, new[] { Pick(random, values), Pick(random, values) }.Distinct());
        }
      }
    }

    var importMs = Time(() => index.Apply(import));
    var afterImport = Time(() => engine.Query(LibraryQuery.Library, ShownCounts(library, LibraryQuery.Library)));
    Require(index.ItemCount == library.ItemCount + importCount, "The imported items should be in the index.");

    // A new sensitivity level: every minnex item's Sensitive values are read again, and flagged items stay hidden.
    var level = new FacetIndexBatch();
    for (var item = 0; item < index.ItemCount; item++)
    {
      var flagged = random.NextDouble() < 0.05;
      level.SetLeaves(item, "sensitive", flagged
          ? new[] { "sensitive:state:blurred", "sensitive:model:siglip2", "sensitive:source:classifier", "sensitive:category:context", "sensitive:confidence:low" }
          : new[] { "sensitive:state:not", "sensitive:model:siglip2", "sensitive:source:classifier" });
    }

    level.SetDefaultExclusions("sensitive", new[] { "sensitive:state:blurred", "sensitive:state:review", "sensitive:state:hidden" });
    var sensitiveMs = Time(() => index.Apply(level));
    var afterSensitive = Time(() => engine.Query(LibraryQuery.Library, ShownCounts(library, LibraryQuery.Library)));
    return new UpdateTimes(oneMs, afterOne, importCount, importMs, afterImport, sensitiveMs, afterSensitive);
  }

  private sealed record SnapshotTimes(double SaveMs, double LoadMs, double FirstQueryMs, double FirstCountsMs, double PrepareMs, double PreparedCountsMs, long Bytes);

  private static SnapshotTimes MeasureSnapshot(FacetScaleLibrary library, FacetIndex index)
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "facet-scale", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      var path = Path.Combine(root, "facets.sqlite");
      using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
      {
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
        pragma.ExecuteNonQuery();
        var save = Stopwatch.StartNew();
        FacetIndexSnapshotStore.Save(connection, index);
        save.Stop();
        connection.Close();
        var bytes = new FileInfo(path).Length + (File.Exists(path + "-wal") ? new FileInfo(path + "-wal").Length : 0);

        var (loaded, loadMs) = Open(path);
        var first = Time(() => new LibraryQueryEngine(loaded).Query(LibraryQuery.Library));
        var counts = Time(() => new LibraryQueryEngine(loaded).Count(LibraryQuery.Library, ShownCounts(library, LibraryQuery.Library)));
        Require(loaded.ItemCount == index.ItemCount, "The opened index should hold every minnex item.");

        var (prepared, _) = Open(path);
        var prepare = Time(() => prepared.PrepareSubtrees());
        var preparedCounts = Time(() => new LibraryQueryEngine(prepared).Count(LibraryQuery.Library, ShownCounts(library, LibraryQuery.Library)));
        return new SnapshotTimes(save.Elapsed.TotalMilliseconds, loadMs, first, counts, prepare, preparedCounts, bytes);
      }
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      Directory.Delete(root, recursive: true);
    }
  }

  private static (FacetIndex Index, double Milliseconds) Open(string path)
  {
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    var load = Stopwatch.StartNew();
    using var reading = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    reading.Open();
    var loaded = FacetIndexSnapshotStore.Load(reading) ?? throw new InvalidOperationException("The scale snapshot should load.");
    load.Stop();
    return (loaded, load.Elapsed.TotalMilliseconds);
  }

  /// <summary>The counts a panel asks for: the top level of each shown dimension and the paths of its chosen values.</summary>
  private static FacetCountRequest[] ShownCounts(FacetScaleLibrary library, LibraryQuery query) =>
      ShownDimensions.Select(key =>
      {
        var chosen = query.Selections.TryGetValue(key, out var selection) ? selection.Selected.Concat(selection.Excluded).ToArray() : Array.Empty<string>();
        return new FacetCountRequest(key, Nodes: chosen);
      }).ToArray();

  /// <summary>One to four selections of the kinds people make: a year or month, people, a place, tags, a left-out content type, weather bands.</summary>
  private static LibraryQuery RandomQuery(Random random, FacetScaleLibrary library)
  {
    var query = LibraryQuery.Library;
    var choices = random.Next(1, 5);
    for (var i = 0; i < choices; i++)
    {
      switch (random.Next(0, 9))
      {
        case 0:
          query = query.WithSelection("date", FacetSelection.Of(new[] { Pick(random, library.Values["date"]) }));
          break;
        case 1:
          query = random.Next(0, 3) == 0
              ? query.WithSelection("person", FacetSelection.Of(excluded: new[] { Pick(random, library.TopLevels["person"].Take(50).ToList()) }))
              : query.WithSelection("person", FacetSelection.Of(new[] { Pick(random, library.TopLevels["person"].Take(200).ToList()), Pick(random, library.TopLevels["person"]) }));
          break;
        case 2:
          query = query.WithSelection("place", FacetSelection.Of(new[] { Pick(random, library.Values["place"]) }));
          break;
        case 3:
          query = query.WithSelection("ai", FacetSelection.Of(new[] { $"tag:{random.Next(0, 300)}", $"ai:scene:{random.Next(0, 60)}" }));
          break;
        case 4:
          query = query.WithSelection("content", FacetSelection.Of(excluded: new[] { $"content:{random.Next(1, 15)}" }));
          break;
        case 5:
          query = query.WithSelection("weather", FacetSelection.Of(new[] { $"weather:g0:b{random.Next(0, 5)}", $"weather:g0:b{random.Next(0, 5)}", $"weather:g3:b{random.Next(0, 5)}" }));
          break;
        case 6:
          query = query.WithSelection("camera", FacetSelection.Of(new[] { $"camera:g1:b{random.Next(0, 6)}" }));
          break;
        case 7:
          query = query.WithSelection("file", FacetSelection.Of(new[] { $"file:format:{random.Next(0, 5)}", $"file:tier:{random.Next(0, 8)}" }));
          break;
        default:
          query = query.WithSelection("sensitive", FacetSelection.Of(new[] { "sensitive:state:not", "sensitive:state:blurred" }));
          break;
      }
    }

    return query;
  }

  private static string Pick(Random random, List<string> values) => values[random.Next(0, values.Count)];

  private static void Warm(Action action)
  {
    for (var i = 0; i < 3; i++)
    {
      action();
    }
  }

  private static double Time(Action action)
  {
    var start = Stopwatch.GetTimestamp();
    action();
    return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
  }

  private static void Report(string name, double[] milliseconds, double target)
  {
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"{name}: min {milliseconds.Min():F1} ms, p50 {Percentile(milliseconds, 0.5):F1} ms, p95 {Percentile(milliseconds, 0.95):F1} ms, max {milliseconds.Max():F1} ms over {milliseconds.Length} runs (target p95 {target} ms)."));
  }

  private static double Percentile(double[] values, double share)
  {
    var sorted = values.OrderBy(value => value).ToArray();
    var at = (int)Math.Ceiling(share * sorted.Length) - 1;
    return sorted[Math.Clamp(at, 0, sorted.Length - 1)];
  }

  private static string Mb(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1048576.0:F1} MB");

  private static bool IsOptimized()
  {
    var attribute = typeof(LibraryQueryEngine).Assembly.GetCustomAttributes(typeof(DebuggableAttribute), false).OfType<DebuggableAttribute>().FirstOrDefault();
    return attribute is null || !attribute.IsJITOptimizerDisabled;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
