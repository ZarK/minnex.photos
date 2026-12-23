using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The Find Similar stage over real library records: the 12 nearest minnex items of each by image
/// embedding and the near-duplicate groups, checked against a brute-force search, kept up to date by
/// incremental passes, and taken back from storage after a restart without computing them again.
/// </summary>
internal static class FindSimilarStageTests
{
  private const int Dimensions = 48;

  public static void Run()
  {
    ListsAndGroupsMatchABruteForceSearch();
    LaterPassesIndexNewChangedAndRemovedEmbeddings();
    ARestartTakesTheStoredListsBack();
    WithoutAnImageModelThereAreNoLookAlikes();
    TheStoredImageEmbeddingsOfTheModelAreIndexed();
    Console.WriteLine("Find similar stage tests passed.");
  }

  private static void ListsAndGroupsMatchABruteForceSearch()
  {
    using var library = new CopyStageTestLibrary();
    var source = new TestEmbeddingSource();
    var items = Seed(library, source, count: 60, seed: 1);

    var results = library.Run(new FindSimilarStageExecutor(library.DatabasePath, source, library.Changes, library.Clock), items);

    RequireMatchesBruteForce(library, source);
    Require(results.All(result => result.Result.OutputFields![CopyStageContracts.SimilarItemsField.Value] != "none"), "Every embedded item has look-alikes.");
    using (var connection = library.Open())
    {
      // What the representatives query reads: the group of each item in the list's order, looked up or scanned.
      var ids = new[] { "minnex_item_s0001", "minnex_item_s0040", "minnex_item_missing", "minnex_item_s0002" };
      var looked = SimilarItemsStore.NearDuplicateGroups(connection, ids);
      var scanned = SimilarItemsStore.NearDuplicateGroups(connection, ids, scanAbove: 0);
      Require(looked.SequenceEqual(scanned) && looked[0] is not null && looked[0] == looked[3] && looked[1] is null && looked[2] is null, "The near-duplicate groups of a list come in its order, the same looked up or scanned.");
    }

    var grouped = results.Count(result => result.Result.OutputFields![CopyStageContracts.NearDuplicateGroupField.Value] != "none");
    Require(grouped == 30, $"The ten near-identical triples are in near-duplicate groups; got {grouped} grouped items.");
    Require(library.Changes.Changes.Single().MinnexItemIds.Count == 60, "Every new list is published.");
  }

  private static void LaterPassesIndexNewChangedAndRemovedEmbeddings()
  {
    using var library = new CopyStageTestLibrary();
    var source = new TestEmbeddingSource();
    var stage = new FindSimilarStageExecutor(library.DatabasePath, source, library.Changes, library.Clock);
    library.Run(stage, Seed(library, source, count: 60, seed: 2));
    library.Changes.Clear();

    var later = Seed(library, source, count: 9, seed: 3, first: 60);
    library.Run(stage, later);
    RequireMatchesBruteForce(library, source);
    var written = library.Changes.Changes.Single().MinnexItemIds.Count;
    Require(written < 69, $"A later pass writes only the lists that changed; it wrote {written} of 69.");

    // One item's embedding changes (another revision shows it) and another is merged away.
    var random = new Random(4);
    source.Vectors["minnex_item_s0003"] = ("revision_changed", RandomVector(random));
    library.MinnexItems.Merge("minnex_item_s0001", "minnex_item_s0002", "test");
    source.Vectors.Remove("minnex_item_s0002");
    library.Run(stage, library.ItemFor("minnex_item_s0003"));
    RequireMatchesBruteForce(library, source);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM similar_items WHERE minnex_item_id = 'minnex_item_s0002';") == 0, "The list of a minnex item merged away is deleted.");
    Require(library.Scalar<string>("SELECT revision_id FROM similar_items WHERE minnex_item_id = 'minnex_item_s0003';") == "revision_changed", "A changed embedding is indexed again.");
  }

  private static void ARestartTakesTheStoredListsBack()
  {
    using var library = new CopyStageTestLibrary();
    var source = new TestEmbeddingSource();
    library.Run(new FindSimilarStageExecutor(library.DatabasePath, source, library.Changes, library.Clock), Seed(library, source, count: 60, seed: 5));

    using var connection = library.Open();
    var restarted = new LibrarySimilarity();
    var pass = restarted.Refresh(connection, source, CancellationToken.None);
    Require(pass.Upserts.Count == 0 && pass.Deletes.Count == 0, $"After a restart the stored lists are taken back unchanged; {pass.Upserts.Count} lists would be written again.");

    // One embedding changed while the process was down: its list and the lists it enters are found again.
    source.Vectors["minnex_item_s0010"] = ("revision_later", RandomVector(new Random(6)));
    var again = new LibrarySimilarity().Refresh(connection, source, CancellationToken.None);
    Require(again.Upserts.Any(row => row.MinnexItemId == "minnex_item_s0010"), "The changed embedding gets a new list.");
    using (var write = library.Open())
    using (var transaction = write.BeginTransaction())
    using (var command = write.CreateCommand())
    {
      command.Transaction = transaction;
      SimilarItemsStore.Write(command, again, LibraryTestRecords.SeededAt);
      transaction.Commit();
    }

    RequireMatchesBruteForce(library, source);
  }

  private static void WithoutAnImageModelThereAreNoLookAlikes()
  {
    using var library = new CopyStageTestLibrary();
    var source = new TestEmbeddingSource { Model = null };
    var item = library.AddFile("a", "a.jpg");
    var results = library.Run(new FindSimilarStageExecutor(library.DatabasePath, source, library.Changes, library.Clock), item);
    Require(results.Single().Result is { Success: true } result && result.OutputFields![CopyStageContracts.SimilarItemsField.Value] == "none", "Without an image model the item completes with no look-alikes.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM similar_items;") == 0, "Nothing is stored.");
  }

  private static void TheStoredImageEmbeddingsOfTheModelAreIndexed()
  {
    using var library = new CopyStageTestLibrary();
    var memory = new TestEmbeddingSource();
    var items = Seed(library, memory, count: 12, seed: 7);

    // The image model stage's table: an embedding per minnex item, a failed read, and another model's row.
    library.Execute("""
        CREATE TABLE IF NOT EXISTS image_embeddings (
                id INTEGER PRIMARY KEY,
                minnex_item_id TEXT NOT NULL UNIQUE REFERENCES minnex_items(id) ON DELETE CASCADE,
                state TEXT NOT NULL CHECK (state IN ('read', 'failed')),
                model_id TEXT NOT NULL,
                dimension INTEGER NOT NULL CHECK (dimension > 0),
                embedding BLOB CHECK (embedding IS NULL OR length(embedding) = dimension),
                sharpness_raw REAL,
                problem TEXT,
                source_revision_id TEXT NOT NULL,
                source_tier TEXT NOT NULL,
                source_tier_sha256 TEXT,
                stage_version INTEGER NOT NULL CHECK (stage_version >= 1),
                read_at TEXT NOT NULL,
                CHECK ((state = 'read') = (embedding IS NOT NULL))
        );
        """);
    foreach (var (id, (revision, vector)) in memory.Vectors)
    {
      var (state, model, bytes) = id switch
      {
        "minnex_item_s0003" => ("failed", TestEmbeddingSource.ModelId, (byte[]?)null),
        "minnex_item_s0004" => ("read", "another-model", (byte[]?)System.Runtime.InteropServices.MemoryMarshal.AsBytes(vector.AsSpan()).ToArray()),
        _ => ("read", TestEmbeddingSource.ModelId, (byte[]?)System.Runtime.InteropServices.MemoryMarshal.AsBytes(vector.AsSpan()).ToArray()),
      };
      library.Execute(
          """
          INSERT INTO image_embeddings (minnex_item_id, state, model_id, dimension, embedding, source_revision_id, source_tier, stage_version, read_at)
          VALUES ($id, $state, $model, $dimension, $embedding, $revision, 'medium', 1, $now);
          """,
          ("$id", id),
          ("$state", state),
          ("$model", model),
          ("$dimension", Dimensions),
          ("$embedding", bytes),
          ("$revision", revision),
          ("$now", LibraryTestRecords.SeededAt));
    }

    var table = new ImageEmbeddingsTable(TestEmbeddingSource.ModelId);
    using (var connection = library.Open())
    {
      Require(table.CurrentModel(connection) == TestEmbeddingSource.ModelId, "The configured model is the library's while its embeddings are stored.");
      var revisions = table.Revisions(connection, TestEmbeddingSource.ModelId);
      Require(revisions.Count == 10 && !revisions.ContainsKey("minnex_item_s0003") && !revisions.ContainsKey("minnex_item_s0004"), "Only the embeddings the model read are listed.");
      var read = table.Read(connection, TestEmbeddingSource.ModelId, new[] { "minnex_item_s0005", "minnex_item_s0004" });
      Require(read.Count == 1 && read[0].Vector.SequenceEqual(memory.Vectors["minnex_item_s0005"].Vector) && read[0].RevisionId == memory.Vectors["minnex_item_s0005"].Revision, "An embedding reads back as the stage stored it.");

      // The picture search reads the same rows by minnex item ordinal.
      var stored = new StoredImageEmbeddings();
      var ordinalOf = new Dictionary<string, int>(StringComparer.Ordinal);
      using (var command = connection.CreateCommand())
      {
        command.CommandText = "SELECT id, ordinal FROM minnex_items;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          ordinalOf[reader.GetString(0)] = reader.GetInt32(1);
        }
      }

      var all = new Dictionary<int, sbyte[]>();
      stored.Read(connection, TestEmbeddingSource.ModelId, null, (ordinal, vector) => all[ordinal] = vector.ToArray(), CancellationToken.None);
      Require(
          all.Count == 10 && revisions.Keys.All(id => all[ordinalOf[id]].SequenceEqual(memory.Vectors[id].Vector)),
          "The picture search reads every embedding the model read, under its minnex item's ordinal.");
      var some = new List<int>();
      var asked = new[] { "minnex_item_s0005", "minnex_item_s0004", "minnex_item_s0003" }.Select(id => new FacetItem(id, ordinalOf[id])).ToArray();
      stored.Read(connection, TestEmbeddingSource.ModelId, asked, (ordinal, _) => some.Add(ordinal), CancellationToken.None);
      Require(some.SequenceEqual(new[] { ordinalOf["minnex_item_s0005"] }), "Asked for some minnex items, it reads only theirs.");
    }

    library.Run(new FindSimilarStageExecutor(library.DatabasePath, table, library.Changes, library.Clock), items);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM similar_items;") == 10, "Every minnex item with an embedding of the model gets its look-alikes.");
  }

  /// <summary>
  /// Minnex items with random embeddings: every third of the first 30 is a near-identical copy of the
  /// one before (three per scene), the rest are scenes of their own.
  /// </summary>
  private static PipelineWorkItem[] Seed(CopyStageTestLibrary library, TestEmbeddingSource source, int count, int seed, int first = 0)
  {
    var random = new Random(seed);
    var items = new List<PipelineWorkItem>();
    sbyte[]? scene = null;
    for (var index = first; index < first + count; index++)
    {
      var key = $"s{index:D4}";
      items.Add(library.AddFile(key, $"{key}.jpg"));
      var local = index - first;
      var vector = local < 30 && local % 3 != 0 ? Near(scene!, random) : RandomVector(random);
      scene = local % 3 == 0 ? vector : scene;
      source.Vectors[$"minnex_item_{key}"] = ($"revision_{key}", vector);
    }

    return items.ToArray();
  }

  private static sbyte[] RandomVector(Random random)
  {
    var values = Enumerable.Range(0, Dimensions).Select(_ => (float)((random.NextDouble() * 2) - 1)).ToArray();
    return Quantize(values);
  }

  private static sbyte[] Near(sbyte[] scene, Random random) =>
      Quantize(scene.Select(value => (float)((value / 127.0) + ((random.NextDouble() - 0.5) * 0.12))).ToArray());

  private static sbyte[] Quantize(float[] values)
  {
    var norm = Math.Sqrt(values.Sum(value => value * (double)value));
    var result = new sbyte[values.Length];
    Int8EmbeddingSet.Quantize(values.Select(value => (float)(value / norm)).ToArray(), result);
    return result;
  }

  /// <summary>The stored lists and groups are those of an exact search over every embedded minnex item.</summary>
  private static void RequireMatchesBruteForce(CopyStageTestLibrary library, TestEmbeddingSource source)
  {
    using var connection = library.Open();
    var ordinals = source.Vectors.Keys.ToDictionary(id => id, id => OrdinalOf(connection, id), StringComparer.Ordinal);
    var ids = source.Vectors.Keys.Where(id => ordinals[id] is not null).OrderBy(id => ordinals[id]).ToArray();
    var set = new Int8EmbeddingSet(Dimensions);
    foreach (var id in ids)
    {
      set.Add(source.Vectors[id].Vector);
    }

    var expected = new Dictionary<string, (long Ordinal, float Cosine)[]>(StringComparer.Ordinal);
    for (var row = 0; row < ids.Length; row++)
    {
      expected[ids[row]] = Enumerable.Range(0, ids.Length)
          .Where(other => other != row)
          .Select(other => (Row: other, Cosine: set.Cosine(row, other)))
          .OrderByDescending(entry => entry.Cosine)
          .ThenBy(entry => entry.Row)
          .Take(EmbeddingNeighborIndex.ImageNeighbors)
          .Select(entry => (ordinals[ids[entry.Row]]!.Value, entry.Cosine))
          .ToArray();
    }

    var parent = ids.ToDictionary(id => id, id => id, StringComparer.Ordinal);
    string Find(string id) => parent[id] == id ? id : parent[id] = Find(parent[id]);
    var idOfOrdinal = ids.ToDictionary(id => ordinals[id]!.Value, id => id);
    foreach (var id in ids)
    {
      foreach (var (ordinal, cosine) in expected[id].Where(neighbor => neighbor.Cosine >= NearDuplicateGroups.MinimumCosine))
      {
        var (a, b) = (Find(id), Find(idOfOrdinal[ordinal]));
        if (a != b)
        {
          parent[ordinals[a] > ordinals[b] ? a : b] = ordinals[a] > ordinals[b] ? b : a;
        }
      }
    }

    var sizes = ids.GroupBy(Find).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
    var stored = SimilarItemsStore.ReadAll(connection, TestEmbeddingSource.ModelId);
    Require(stored.Count == ids.Length, $"Every embedded minnex item has a stored list; {stored.Count} of {ids.Length}.");
    foreach (var id in ids)
    {
      var (_, neighbors, group) = stored[id];
      Require(neighbors.SequenceEqual(expected[id]), $"The stored look-alikes of {id} are the 12 nearest by cosine.");
      long? expectedGroup = sizes[Find(id)] > 1 ? ordinals[Find(id)] : null;
      Require(group == expectedGroup, $"The near-duplicate group of {id} is {expectedGroup?.ToString() ?? "none"}; got {group?.ToString() ?? "none"}.");
    }
  }

  private static long? OrdinalOf(SqliteConnection connection, string id)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT ordinal FROM minnex_items WHERE id = $id AND state = 'active';";
    command.Parameters.AddWithValue("$id", id);
    return command.ExecuteScalar() is long ordinal ? ordinal : null;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}

/// <summary>Image embeddings held in memory by minnex item id, as the image model stage would store them.</summary>
internal sealed class TestEmbeddingSource : ISimilarityEmbeddings
{
  public const string ModelId = "test-image-model";

  public string? Model { get; set; } = ModelId;

  public Dictionary<string, (string Revision, sbyte[] Vector)> Vectors { get; } = new(StringComparer.Ordinal);

  public string? CurrentModel(SqliteConnection connection) => Model;

  public IReadOnlyDictionary<string, string> Revisions(SqliteConnection connection, string modelId) =>
      modelId == Model ? Vectors.ToDictionary(pair => pair.Key, pair => pair.Value.Revision, StringComparer.Ordinal) : new Dictionary<string, string>();

  public IReadOnlyList<SimilarityEmbedding> Read(SqliteConnection connection, string modelId, IReadOnlyCollection<string> minnexItemIds) =>
      minnexItemIds.Where(Vectors.ContainsKey).Select(id => new SimilarityEmbedding(id, Vectors[id].Revision, Vectors[id].Vector)).ToArray();
}
