using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Measurements for text in photos at library scale: search and suggestion-count latency over
/// 1,000,000 generated texts, and reading throughput of the OCR lanes over public corpus images.
/// </summary>
internal static class TextInPhotoScaleTests
{
  private const int ItemCount = 1_000_000;
  private const double SearchTargetMilliseconds = 100;

  /// <summary>
  /// Results up to this size (5% of the library) are held to the search target. A larger result is
  /// dominated by turning index row ids into item ids, about 1 µs per item.
  /// </summary>
  private const int BoundedResultItems = 50_000;

  /// <summary>The share of items with text in a real library: about 21,000 of 120,000 photos.</summary>
  private const double LibraryTextShare = 0.18;

  private static readonly JsonElement NoJobParams = JsonDocument.Parse("{}").RootElement.Clone();

  public static void Run(string repoRoot)
  {
    MeasuresReadingThroughput(repoRoot);
    if (Environment.GetEnvironmentVariable("MINNEX_TEXT_READING_LANES") is { Length: > 0 })
    {
      return;
    }

    // Every item with text is the worst case; a library's share of items with text is the usual one.
    MeasuresSearchLatency(textShare: 1, requireSearchTarget: false);
    MeasuresSearchLatency(LibraryTextShare, requireSearchTarget: true);
  }

  private static void MeasuresSearchLatency(double textShare, bool requireSearchTarget)
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "text-in-photos-scale", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      var databasePath = Path.Combine(root, "texts.sqlite");
      var build = Stopwatch.StartNew();
      var (texts, characters) = BuildTexts(databasePath, textShare);
      Console.WriteLine($"text in photos scale: {ItemCount:N0} items, {texts:N0} with text of {characters / (double)texts:F0} characters on average, built in {build.Elapsed.TotalSeconds:F0} s, database {new FileInfo(databasePath).Length / 1048576.0:F0} MB");

      // A query connection maps the database into memory, so index lookups do not copy pages.
      using var connection = PipelineSqlite.OpenRead(databasePath);
      using (var pragma = connection.CreateCommand())
      {
        pragma.CommandText = "PRAGMA mmap_size = 1073741824;";
        pragma.ExecuteNonQuery();
      }

      // Typing a word, then whole words, phrases and punctuation, from rare to very common.
      var queries = new[]
      {
        "ba", "bak", "bake", "baker", "bakeri", "bakeriet",
        "hj", "hjø", "hjør", "hjørne", "hjørnet",
        "kvittering", "sum kr.", "kr. 129", "7-16", "e-post", "åpent", "fjord", "skål", "tog", "til på", "og er", "zq", "zqx",
        "og", "er", "the", "kr",
      };
      var searchTimes = new List<double>();
      var boundedSearchTimes = new List<double>();
      var countTimes = new List<double>();
      foreach (var query in queries)
      {
        long matches = 0;
        long count = 0;
        var querySearchTimes = new List<double>();
        for (var repeat = 0; repeat < 6; repeat++)
        {
          var clock = Stopwatch.StartNew();
          matches = TextInPhotoSearch.Search(connection, query).Count;
          var searchMilliseconds = clock.Elapsed.TotalMilliseconds;
          clock.Restart();
          count = TextInPhotoSearch.Count(connection, query);
          var countMilliseconds = clock.Elapsed.TotalMilliseconds;
          if (repeat == 0)
          {
            continue;
          }

          querySearchTimes.Add(searchMilliseconds);
          if (matches <= BoundedResultItems)
          {
            boundedSearchTimes.Add(searchMilliseconds);
          }

          searchTimes.Add(searchMilliseconds);
          countTimes.Add(countMilliseconds);
        }

        Require(matches == count, $"Search and count must agree for '{query}'.");
        Console.WriteLine($"  '{query}': {matches,9:N0} items, search median {Percentile(querySearchTimes, 50),7:F1} ms");
      }

      var searchP95 = Percentile(searchTimes, 95);
      var countP95 = Percentile(countTimes, 95);
      var boundedP95 = Percentile(boundedSearchTimes, 95);
      Console.WriteLine($"text in photos scale: search p50 {Percentile(searchTimes, 50):F1} ms, p95 {searchP95:F1} ms, p95 for results of at most {BoundedResultItems:N0} items {boundedP95:F1} ms; count p50 {Percentile(countTimes, 50):F1} ms, p95 {countP95:F1} ms");
      Require(countP95 < SearchTargetMilliseconds, $"The suggestion count must answer within {SearchTargetMilliseconds} ms at the 95th percentile; took {countP95:F1} ms.");
      Require(!requireSearchTarget || boundedP95 < SearchTargetMilliseconds, $"Search for results of at most {BoundedResultItems:N0} items must answer within {SearchTargetMilliseconds} ms at the 95th percentile; took {boundedP95:F1} ms.");
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  /// <summary>
  /// Readings for <see cref="ItemCount"/> items, the given share of them with text. Texts have 3 to 130 words drawn from a vocabulary of 40,000 generated Norwegian-looking words with
  /// a Zipf distribution, some capitalised, some with numbers, with spaces, commas and line breaks.
  /// </summary>
  private static (long Texts, long Characters) BuildTexts(string databasePath, double textShare)
  {
    using (var create = new SqliteConnection($"Data Source={databasePath}"))
    {
      create.Open();
      using var command = create.CreateCommand();
      command.CommandText = "PRAGMA journal_mode = WAL;";
      command.ExecuteNonQuery();
      LibrarySchema.Apply(command);
    }

    var random = new Random(7);
    var syllables = new[] { "ba", "ke", "ri", "et", "hj", "ør", "ne", "st", "an", "sk", "å", "le", "vi", "dr", "ik", "ma", "go", "dt", "øl", "sa", "la", "mo", "ra", "ti", "na", "en", "er", "og", "fj", "or", "de", "to", "by", "ga", "te" };
    var vocabulary = new string[40_000];
    for (var index = 0; index < vocabulary.Length; index++)
    {
      var word = new StringBuilder();
      var length = 1 + random.Next(4);
      for (var syllable = 0; syllable < length; syllable++)
      {
        word.Append(syllables[random.Next(syllables.Length)]);
      }

      vocabulary[index] = word.ToString();
    }

    foreach (var (index, word) in new[] { (0, "og"), (1, "er"), (2, "the"), (3, "kr."), (4, "til"), (5, "på"), (40, "bakeriet"), (90, "kvittering"), (150, "sum"), (300, "e-post"), (700, "hjørnet"), (1500, "åpent"), (3000, "7-16"), (6000, "129,50") })
    {
      vocabulary[index] = word;
    }

    var cumulative = new double[vocabulary.Length];
    double total = 0;
    for (var index = 0; index < vocabulary.Length; index++)
    {
      total += 1.0 / (index + 1);
      cumulative[index] = total;
    }

    long characters = 0;
    long texts = 0;
    using var connection = PipelineSqlite.OpenWriter(databasePath);
    for (var start = 0; start < ItemCount; start += 50_000)
    {
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      using var item = connection.CreateCommand();
      item.Transaction = transaction;
      for (var index = start; index < start + 50_000; index++)
      {
        var text = new StringBuilder();
        var words = 3 + (int)(random.NextDouble() * random.NextDouble() * 130);
        for (var word = 0; word < words; word++)
        {
          if (word > 0)
          {
            text.Append(random.Next(8) == 0 ? "\n" : random.Next(15) == 0 ? ", " : " ");
          }

          var position = Array.BinarySearch(cumulative, random.NextDouble() * total);
          var chosen = vocabulary[Math.Min(position < 0 ? ~position : position, vocabulary.Length - 1)];
          text.Append(random.Next(10) == 0 ? char.ToUpperInvariant(chosen[0]) + chosen[1..] : chosen);
          if (random.Next(20) == 0)
          {
            text.Append(random.Next(100).ToString(CultureInfo.InvariantCulture));
          }
        }

        var id = $"{MinnexItems.IdPrefix}{index:D7}";
        TextInPhotoTests.InsertMinnexItem(item, id);
        var hasText = random.NextDouble() < textShare;
        characters += hasText ? text.Length : 0;
        texts += hasText ? 1 : 0;
        TextInPhotoStore.Upsert(command, new TextInPhotoReading(id, hasText ? text.ToString() : null, hasText ? 0 : null, null, PpOcrTextReader.EngineName, "test", PpOcrTextReader.Languages, ReadTextStageExecutor.StageVersion, $"{FileCopyRevisions.IdPrefix}{index:D7}", ThumbnailTiers.Large, null, "2026-09-29T12:00:00.000Z"));
      }

      transaction.Commit();
    }

    using (var optimize = connection.CreateCommand())
    {
      optimize.CommandText = """
                        INSERT INTO text_in_photos_substrings (text_in_photos_substrings) VALUES ('optimize');
                        INSERT INTO text_in_photos_words (text_in_photos_words) VALUES ('optimize');
                        INSERT INTO text_in_photos_pairs (text_in_photos_pairs) VALUES ('optimize');
                        """;
      optimize.ExecuteNonQuery();
    }

    return (texts, characters);
  }

  /// <summary>
  /// Reads the large tiers (1024 px on the long side) of public corpus photos through the stage's
  /// lanes, each lane on its own thread with its items in flight, the way the engine runs them, on the
  /// device of MINNEX_MODEL_DEVICE, and reports items per second. MINNEX_TEXT_READING_LANES lists the
  /// lane counts (default 1, 2, 8 and 16), MINNEX_TEXT_READING_ITEMS reads fewer tiers; MINNEX_TEXT_READING_DETECTOR and
  /// MINNEX_TEXT_READING_RECOGNIZER name other installed models (<see cref="TextReadingMeasurements"/>).
  /// </summary>
  private static void MeasuresReadingThroughput(string repoRoot)
  {
    if (TextReadingTests.LocalModels() is not { } models)
    {
      TestGroups.Skip("TextInPhotoScaleTests: reading throughput", "the text reading model packs");
      return;
    }

    using var database = ThumbnailTestSupport.CreateDatabase();
    var tiers = Path.Combine(database.Root, "tiers");
    Directory.CreateDirectory(tiers);
    var photos = Path.Combine(repoRoot, "testdata", "corpora", "import-10k", "photos");
    var sources = new[] { "open_images_v7", "inria_holidays", "wikimedia_commons", "coco_2017" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(photos, folder), "*.jpg", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal).Take(500))
            .ToList();

    // MINNEX_TEXT_READING_ITEMS reads an evenly spaced part of them, in the same mix.
    if (int.TryParse(Environment.GetEnvironmentVariable("MINNEX_TEXT_READING_ITEMS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit) && limit > 0 && limit < sources.Count)
    {
      sources = Enumerable.Range(0, limit).Select(index => sources[index * sources.Count / limit]).ToList();
    }

    var ids = new List<string>(sources.Count);
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    {
      for (var index = 0; index < sources.Count; index++)
      {
        var id = $"photo_{index:D4}";
        var tier = Path.Combine(tiers, id + ".jpg");
        using (var image = NetVips.Image.Thumbnail(sources[index], 1024, height: 1024, size: NetVips.Enums.Size.Down))
        {
          image.Jpegsave(tier, q: 88);
        }

        ThumbnailTestSupport.SeedLibraryItem(database.Path, id, Path.Combine(database.Root, "sources", id + ".jpg"), 1024, 768);
        using var command = connection.CreateCommand();
        command.CommandText = """
                        INSERT INTO thumbnail_artifacts (
                                id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at,
                                artifact_class, decode_path, encode_path, quality, settings, source_lineage)
                        VALUES ($id, $revisionId, 'large', $path, 1024, 768, 1, 'jpeg', '2026-09-29T11:00:00.000Z',
                                'derived_thumbnail', 'libvips-still', 'libvips-jpeg', 88, '{}', '{}');
                        """;
        command.Parameters.AddWithValue("$id", "thumb_" + id);
        command.Parameters.AddWithValue("$revisionId", id);
        command.Parameters.AddWithValue("$path", tier);
        command.ExecuteNonQuery();
        ids.Add(id);
      }
    }

    using var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment(), models);
    var readingModels = TextReadingMeasurements.LoadModels(models);
    var executor = new ReadTextStageExecutor(database.Path, runtime, null, null, priority => new TextReaderOpening(new PpOcrTextReader(runtime, readingModels, priority), null));
    var laneCounts = (Environment.GetEnvironmentVariable("MINNEX_TEXT_READING_LANES") is { Length: > 0 } configured ? configured : "1,2,8,16")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(value => int.Parse(value, CultureInfo.InvariantCulture))
        .ToList();

    // One writer commits every lane's results, as the engine writer does.
    using var writer = PipelineSqlite.OpenWriter(database.Path);
    var device = runtime.DeviceFor(readingModels.Detector.PathOf(ModelFileRole.Model)).Name;
    foreach (var lanes in laneCounts.Prepend(1).Select((count, pass) => (Count: count, Warmup: pass == 0)))
    {
      // Every pass reads every item again.
      using (var command = writer.CreateCommand())
      {
        command.CommandText = "DELETE FROM text_in_photos;";
        command.ExecuteNonQuery();
      }

      var items = lanes.Warmup ? ids.Take(64).ToList() : ids;
      var next = -1;
      var withText = 0;
      var clock = Stopwatch.StartNew();
      var threads = Enumerable.Range(0, lanes.Count).Select(laneIndex => new Thread(() =>
      {
        var context = new StageLaneContext(database.Path, "job_thumbnails", "subtask_read_text", ReadTextStageExecutor.ReadTextStageId, PipelineExecutionClass.ModelBoundBatch, NoJobParams, laneIndex, (_, _) => { });
        using var lane = executor.OpenLane(context);
        int first;
        while ((first = Interlocked.Add(ref next, ReadTextStageExecutor.ItemsPerBatch) - ReadTextStageExecutor.ItemsPerBatch + 1) < items.Count)
        {
          var batch = items.Skip(first).Take(ReadTextStageExecutor.ItemsPerBatch)
                  .Select((id, offset) => new PipelineWorkItem("item_" + id, first + offset, null, null, id))
                  .ToList();
          var commit = lane.ExecuteBatch(batch, CancellationToken.None);
          IReadOnlyList<StageItemResult> results;
          lock (writer)
          {
            using var transaction = writer.BeginTransaction();
            using var command = writer.CreateCommand();
            command.Transaction = transaction;
            results = commit(command);
            transaction.Commit();
          }

          Require(results.All(result => result.Result.Success), $"Every public corpus tier must be read: {string.Join("; ", results.Where(result => !result.Result.Success).Select(result => result.Result.ErrorMessage ?? result.Result.BlockedReason))}");
          Interlocked.Add(ref withText, results.Count(result => result.Result.OutputFields?[ReadTextStageExecutor.OcrTextField.Value] == "text"));
        }
      })).ToList();
      threads.ForEach(thread => thread.Start());
      threads.ForEach(thread => thread.Join());
      if (lanes.Warmup)
      {
        continue;
      }

      var rate = items.Count / clock.Elapsed.TotalSeconds;
      Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"text in photos throughput: {items.Count} large tiers, {lanes.Count} lanes of {ReadTextStageExecutor.ItemsInFlight} items in flight on {device}: {rate:F1} items/s ({withText} with text); 1,000,000 items in {ItemCount / rate / 3600:F2} h; {readingModels.Identity}"));
    }
  }

  private static double Percentile(List<double> values, double percentile)
  {
    var sorted = values.OrderBy(value => value).ToList();
    var rank = (int)Math.Ceiling(percentile / 100 * sorted.Count) - 1;
    return sorted[Math.Clamp(rank, 0, sorted.Count - 1)];
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
