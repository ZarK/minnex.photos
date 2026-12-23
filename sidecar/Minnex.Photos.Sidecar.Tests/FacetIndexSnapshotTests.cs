using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

internal static class FacetIndexSnapshotTests
{
  public static void Run()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "facet-snapshot-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      LoadsAnIndexThatAnswersLikeTheSavedOne(Path.Combine(root, "round-trip.sqlite"));
      SavesOnlyWhatChangedSinceTheLastSave(Path.Combine(root, "incremental.sqlite"));
      ReplacesTheSnapshotOfAnotherIndex(Path.Combine(root, "replace.sqlite"));
      ReadsNoSnapshotFromAnEmptyOrOtherFormatDatabase(Path.Combine(root, "empty.sqlite"));
      SortsAgainWhenTheSavedOrderDoesNotHold(Path.Combine(root, "order.sqlite"));
      KeepsTheOrderOfEqualSiblingsAcrossSavesOfALoadedIndex(Path.Combine(root, "siblings.sqlite"));
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      Directory.Delete(root, recursive: true);
    }
  }

  private static void LoadsAnIndexThatAnswersLikeTheSavedOne(string databasePath)
  {
    var random = new Random(71);
    var library = FacetRandomLibrary.Create(random, itemCount: 300);
    var index = library.BuildIndex();
    index.SourceMark = "change-log:42";
    using var connection = Open(databasePath);
    var save = FacetIndexSnapshotStore.Save(connection, index);
    var nodeCount = library.Dimensions.Sum(dimension => dimension.Nodes.Count);
    Require(save.Full && save.Nodes == nodeCount && save.Dimensions == library.Dimensions.Count && save.ItemChunks == 1, "The first save should write every dimension, node and item chunk.");
    Require(index.SavedVersion == index.Version, "A save should record the version it saved.");

    var loaded = FacetIndexSnapshotStore.Load(connection) ?? throw new InvalidOperationException("The saved snapshot should load.");
    Require(loaded.CaptureOrderIsCurrent, "A loaded index should take the saved capture order instead of sorting again.");
    Require(loaded.Lineage == index.Lineage && loaded.Version == index.Version && loaded.SavedVersion == index.Version, "A loaded index should keep the lineage and version it was saved with.");
    Require(loaded.SourceMark == "change-log:42", "A loaded index should keep the host's source mark.");
    Require(loaded.ItemCount == index.ItemCount, "A loaded index should hold the same minnex items.");
    RequireSameTrees(library, index, loaded);

    var engine = new LibraryQueryEngine(index);
    var loadedEngine = new LibraryQueryEngine(loaded);
    for (var round = 0; round < 25; round++)
    {
      var query = FacetRandomLibrary.RandomQuery(random, library);
      RequireSameAnswers(library, engine, loadedEngine, query, $"round {round}");
      FacetQueryTests.RequireMatchesReference(library, loadedEngine, query, $"loaded round {round}");
    }
  }

  private static void SavesOnlyWhatChangedSinceTheLastSave(string databasePath)
  {
    var random = new Random(72);
    var library = FacetRandomLibrary.Create(random, itemCount: 200);
    var index = library.BuildIndex();
    using var connection = Open(databasePath);
    FacetIndexSnapshotStore.Save(connection, index);

    // One item gets other tags, and a new tag appears.
    var ordinal = library.Items.Keys.First();
    var previous = library.Items[ordinal].Leaves.TryGetValue("tag", out var held) ? held.ToArray() : Array.Empty<string>();
    var tags = library.Dimension("tag");
    tags.Add("tag:new", "New tag");
    var batch = new FacetIndexBatch();
    batch.UpsertNode("tag", tags.Node("tag:new"));
    batch.SetLeaves(ordinal, "tag", new[] { "tag:new", "tag:3" });
    library.Items[ordinal].Leaves["tag"] = new List<string> { "tag:new", "tag:3" };
    index.Apply(batch);
    var changedNodes = previous.Union(new[] { "tag:new", "tag:3" }).Distinct().Count();
    var save = FacetIndexSnapshotStore.Save(connection, index);
    Require(!save.Full && save.Nodes == changedNodes && save.Dimensions == 0 && save.ItemChunks == 0, $"A save after one item's change should write only the {changedNodes} nodes it touched, wrote {save.Nodes} nodes, {save.Dimensions} dimensions and {save.ItemChunks} chunks.");

    // A removed value is deleted from the snapshot; a new capture order rewrites its chunk.
    var removal = new FacetIndexBatch();
    var removedTag = tags.Nodes.First(node => node.Id != "tag:new").Id;
    removal.RemoveNode("tag", removedTag);
    removal.SetCaptureOrder(ordinal, CaptureSortKey.From(new DateOnly(2020, 1, 1), null), 7);
    tags.Remove(removedTag);
    foreach (var item in library.Items.Values)
    {
      if (item.Leaves.TryGetValue("tag", out var leaves))
      {
        leaves.Remove(removedTag);
      }
    }

    library.Items[ordinal].SortKey = CaptureSortKey.From(new DateOnly(2020, 1, 1), null);
    library.Items[ordinal].IdOrder = 7;
    index.Apply(removal);
    var second = FacetIndexSnapshotStore.Save(connection, index);
    Require(!second.Full && second.RemovedNodes == 1 && second.ItemChunks == 1, "A save should delete the removed value and rewrite the changed item chunk.");

    var loaded = FacetIndexSnapshotStore.Load(connection)!;
    Require(loaded.FindNode("tag", removedTag) is null, "The removed value should not come back from the snapshot.");
    RequireSameTrees(library, index, loaded);
    var engine = new LibraryQueryEngine(index);
    var loadedEngine = new LibraryQueryEngine(loaded);
    for (var round = 0; round < 15; round++)
    {
      RequireSameAnswers(library, engine, loadedEngine, FacetRandomLibrary.RandomQuery(random, library), $"incremental round {round}");
    }

    // A loaded index goes on saving incrementally from the snapshot it came from.
    var more = new FacetIndexBatch();
    more.SetLeaves(ordinal, "tag", new[] { "tag:new" });
    loaded.Apply(more);
    var third = FacetIndexSnapshotStore.Save(connection, loaded);
    Require(!third.Full && third.Nodes == 2, $"A loaded index should save only what changed after loading, wrote {third.Nodes} nodes.");
    Require(FacetIndexSnapshotStore.Load(connection)!.LeavesOf(ordinal, "tag").SequenceEqual(new[] { "tag:new" }), "The change saved by the loaded index should load again.");
  }

  private static void ReplacesTheSnapshotOfAnotherIndex(string databasePath)
  {
    using var connection = Open(databasePath);
    var first = FacetRandomLibrary.Create(new Random(73), itemCount: 150);
    FacetIndexSnapshotStore.Save(connection, first.BuildIndex());
    var second = FacetRandomLibrary.Create(new Random(74), itemCount: 90);
    second.Dimension("tag").Add("tag:only-here", "Only here");
    var index = second.BuildIndex();
    var save = FacetIndexSnapshotStore.Save(connection, index);
    Require(save.Full, "Saving another index into a database should replace the snapshot.");
    var loaded = FacetIndexSnapshotStore.Load(connection)!;
    Require(loaded.Lineage == index.Lineage && loaded.ItemCount == 90 && loaded.FindNode("tag", "tag:only-here") is not null, "The replaced snapshot should load as the second index.");
    RequireSameTrees(second, index, loaded);
  }

  private static void ReadsNoSnapshotFromAnEmptyOrOtherFormatDatabase(string databasePath)
  {
    // Create an empty database file, then read it through a read-only connection: loading creates no tables.
    Open(databasePath).Dispose();
    using (var readOnly = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
    {
      readOnly.Open();
      Require(FacetIndexSnapshotStore.Load(readOnly) is null, "A database without a snapshot should load nothing, also read-only.");
    }

    using var connection = Open(databasePath);
    Require(FacetIndexSnapshotStore.Load(connection) is null, "A database without a snapshot should load nothing.");
    FacetIndexSnapshotStore.Save(connection, FacetRandomLibrary.Create(new Random(75), itemCount: 20).BuildIndex());
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "UPDATE facet_index_state SET format = format + 1;";
      command.ExecuteNonQuery();
    }

    Require(FacetIndexSnapshotStore.Load(connection) is null, "A snapshot of another format should not be read.");
    var empty = new FacetIndex();
    FacetIndexSnapshotStore.Save(connection, empty);
    var loaded = FacetIndexSnapshotStore.Load(connection)!;
    Require(loaded.ItemCount == 0 && loaded.Dimensions.Count == 0 && new LibraryQueryEngine(loaded).Query(LibraryQuery.Library).ItemCount == 0, "An empty index should save and load.");
  }

  private static void SortsAgainWhenTheSavedOrderDoesNotHold(string databasePath)
  {
    var random = new Random(76);
    var library = FacetRandomLibrary.Create(random, itemCount: 120);
    var index = library.BuildIndex();
    using var connection = Open(databasePath);
    FacetIndexSnapshotStore.Save(connection, index);

    // Swap two places of the saved capture order, so it no longer follows the sort keys.
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT capture_order FROM facet_index_state WHERE id = 1;";
      var bytes = (byte[])command.ExecuteScalar()!;
      Require(bytes.Length == library.Items.Count * sizeof(int), "The snapshot should keep one capture-order place per minnex item.");
      var order = new int[bytes.Length / sizeof(int)];
      Buffer.BlockCopy(bytes, 0, order, 0, bytes.Length);
      (order[3], order[90]) = (order[90], order[3]);
      Buffer.BlockCopy(order, 0, bytes, 0, bytes.Length);
      command.CommandText = "UPDATE facet_index_state SET capture_order = $order WHERE id = 1;";
      command.Parameters.AddWithValue("$order", bytes);
      command.ExecuteNonQuery();
    }

    var loaded = FacetIndexSnapshotStore.Load(connection)!;
    Require(!loaded.CaptureOrderIsCurrent, "A saved capture order that does not follow the sort keys should not be taken.");
    var engine = new LibraryQueryEngine(index);
    var loadedEngine = new LibraryQueryEngine(loaded);
    foreach (var sort in new[] { LibrarySort.Newest, LibrarySort.Oldest })
    {
      var query = LibraryQuery.Library with { Sort = sort, IncludeVeiled = true };
      Require(engine.Query(query).Members.SequenceEqual(loadedEngine.Query(query).Members), "An index whose saved order does not hold should sort its items again.");
    }

    for (var round = 0; round < 10; round++)
    {
      FacetQueryTests.RequireMatchesReference(library, loadedEngine, FacetRandomLibrary.RandomQuery(random, library), $"re-sorted round {round}");
    }
  }

  private static void KeepsTheOrderOfEqualSiblingsAcrossSavesOfALoadedIndex(string databasePath)
  {
    // Siblings with the same order value keep the order they were added in. Values added after a
    // load must still sort after the values that were there before, also once saved and loaded again.
    var definition = new FacetDimensionDefinition("tag", "Tags", "Tag", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued);
    var index = new FacetIndex();
    var batch = new FacetIndexBatch();
    batch.DefineDimension(definition);
    foreach (var id in new[] { "tag:a", "tag:b", "tag:c" })
    {
      batch.UpsertNode("tag", new FacetNodeSpec(id, id));
    }

    index.Apply(batch);
    using var connection = Open(databasePath);
    FacetIndexSnapshotStore.Save(connection, index);
    var removal = new FacetIndexBatch();
    removal.RemoveNode("tag", "tag:a");
    removal.RemoveNode("tag", "tag:b");
    index.Apply(removal);
    Require(!FacetIndexSnapshotStore.Save(connection, index).Full, "Removing values should save incrementally.");

    var loaded = FacetIndexSnapshotStore.Load(connection)!;
    var addition = new FacetIndexBatch();
    addition.UpsertNode("tag", new FacetNodeSpec("tag:d", "tag:d"));
    loaded.Apply(addition);
    Require(loaded.Children("tag").Select(node => node.Id).SequenceEqual(new[] { "tag:c", "tag:d" }), "A value added after loading should follow the loaded values of the same order.");
    Require(!FacetIndexSnapshotStore.Save(connection, loaded).Full, "The loaded index should save incrementally.");

    var reloaded = FacetIndexSnapshotStore.Load(connection)!;
    var order = reloaded.Children("tag").Select(node => node.Id).ToArray();
    Require(order.SequenceEqual(new[] { "tag:c", "tag:d" }), $"Equal siblings should keep their order across saves of a loaded index, got {string.Join(", ", order)}.");
  }

  private static void RequireSameTrees(FacetTestLibrary library, FacetIndex expected, FacetIndex actual)
  {
    Require(expected.Dimensions.SequenceEqual(actual.Dimensions), "A loaded index should hold the same dimension definitions in the same order.");
    foreach (var dimension in library.Dimensions)
    {
      var key = dimension.Definition.Key;
      Require(expected.FindDimension(key) == actual.FindDimension(key) && actual.FindDimension(key) is not null, $"Dimension {key} should keep its definition.");
      Require(expected.DefaultExclusions(key).SequenceEqual(actual.DefaultExclusions(key)), $"Dimension {key} should keep its default exclusions.");
      var pending = new Queue<string?>();
      pending.Enqueue(null);
      while (pending.Count > 0)
      {
        var parent = pending.Dequeue();
        var a = expected.Children(key, parent);
        var b = actual.Children(key, parent);
        Require(a.SequenceEqual(b), $"The children of {parent ?? key} should load in the same order with the same labels, notes and flags.");
        foreach (var child in a.Where(child => child.HasChildren))
        {
          pending.Enqueue(child.Id);
        }
      }
    }
  }

  private static void RequireSameAnswers(FacetTestLibrary library, LibraryQueryEngine expected, LibraryQueryEngine actual, LibraryQuery query, string label)
  {
    var requests = library.Dimensions.Select(dimension => new FacetCountRequest(dimension.Definition.Key, Nodes: dimension.Nodes.Select(node => node.Id).ToArray())).ToArray();
    var a = expected.Query(query, requests);
    var b = actual.Query(query, requests);
    Require(a.Members.SequenceEqual(b.Members) && a.TileStarts.SequenceEqual(b.TileStarts) && a.TileCovers.SequenceEqual(b.TileCovers), $"The loaded index should give the same result for {label}.");
    Require(a.Sections.SequenceEqual(b.Sections), $"The loaded index should give the same sections for {label}.");
    foreach (var (key, counts) in a.Counts)
    {
      Require(counts.Total == b.Counts[key].Total && counts.Nodes.All(pair => b.Counts[key].Nodes[pair.Key] == pair.Value), $"The loaded index should give the same {key} counts for {label}.");
    }
  }

  private static SqliteConnection Open(string databasePath)
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
    connection.Open();
    return connection;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
