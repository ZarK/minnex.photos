using Minnex.Photos.Sidecar;

internal static class FacetIndexUpdateTests
{
  public static void Run()
  {
    ChangesOneItemWithoutRebuildingTheDimension();
    ReportsWhatEachBatchChanged();
    ValuesSetAgainAsTheyWereAreNoChange();
    RemovedItemsLeaveEveryValueAndTheOrder();
    MovedAndRemovedValuesKeepSubtreeSetsCurrent();
    RandomBatchesMatchTheReferenceAfterEveryBatch();
    ConcurrentQueriesAgreeWithOneReader();
  }

  /// <summary>Queries from many threads at once, on sets nobody built yet, answer like one reader alone.</summary>
  private static void ConcurrentQueriesAgreeWithOneReader()
  {
    var library = FacetRandomLibrary.Create(new Random(2024), itemCount: 400);
    var queries = Enumerable.Range(0, 64).Select(seed => FacetRandomLibrary.RandomQuery(new Random(seed), library)).ToArray();
    var requests = library.Dimensions.Select(dimension => new FacetCountRequest(dimension.Definition.Key, Nodes: dimension.Nodes.Select(node => node.Id).ToArray())).ToArray();
    var shared = new LibraryQueryEngine(library.BuildIndex());
    var results = new LibraryQueryResult[queries.Length];
    Parallel.For(0, queries.Length, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => results[i] = shared.Query(queries[i], requests));

    var alone = new LibraryQueryEngine(library.BuildIndex());
    for (var i = 0; i < queries.Length; i++)
    {
      var expected = alone.Query(queries[i], requests);
      Require(expected.Members.SequenceEqual(results[i].Members) && expected.TileStarts.SequenceEqual(results[i].TileStarts), $"Concurrent query {i} should return the same tiles as one reader.");
      foreach (var (key, counts) in expected.Counts)
      {
        Require(counts.Total == results[i].Counts[key].Total && counts.Nodes.All(pair => results[i].Counts[key].Nodes[pair.Key] == pair.Value), $"Concurrent query {i} should count {key} like one reader.");
      }
    }

    var prepared = library.BuildIndex();
    prepared.PrepareSubtrees();
    var preparedEngine = new LibraryQueryEngine(prepared);
    for (var i = 0; i < 8; i++)
    {
      FacetQueryTests.RequireMatchesReference(library, preparedEngine, queries[i], $"prepared subtrees query {i}");
    }
  }

  private static void ChangesOneItemWithoutRebuildingTheDimension()
  {
    var library = new FacetTestLibrary();
    var tags = library.AddDimension(new FacetDimensionDefinition("tag", "AI keywords", "AI keyword", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued));
    tags.Add("tag:scenes", "Scenes");
    tags.Add("tag:beach", "Beach", "tag:scenes");
    tags.Add("tag:forest", "Forest", "tag:scenes");
    tags.Add("tag:things", "Things");
    tags.Add("tag:dog", "Dog", "tag:things");
    library.AddItem(1).With("tag", "tag:beach", "tag:dog");
    library.AddItem(2).With("tag", "tag:forest");
    var index = library.BuildIndex();
    var engine = new LibraryQueryEngine(index);
    var request = new[] { new FacetCountRequest("tag", Nodes: new[] { "tag:scenes", "tag:beach", "tag:forest", "tag:things", "tag:dog" }) };
    var before = engine.Count(LibraryQuery.Library, request)["tag"];
    Require(before.Nodes["tag:scenes"] == 2 && before.Nodes["tag:things"] == 1, "The group counts should start from both items.");

    var batch = new FacetIndexBatch();
    batch.SetLeaves(1, "tag", new[] { "tag:forest" });
    var version = index.Version;
    index.Apply(batch);
    Require(index.Version == version + 1, "A batch should raise the version by one.");
    Require(index.LeavesOf(1, "tag").SequenceEqual(new[] { "tag:forest" }), "The item should hold only its new value.");
    var after = engine.Count(LibraryQuery.Library, request)["tag"];
    Require(after.Nodes["tag:beach"] == 0 && after.Nodes["tag:dog"] == 0 && after.Nodes["tag:forest"] == 2, "Leaf counts should follow the changed item.");
    Require(after.Nodes["tag:scenes"] == 2 && after.Nodes["tag:things"] == 0, "A known subtree set should follow the changed item.");

    var cleared = new FacetIndexBatch();
    cleared.SetLeaves(2, "tag", Array.Empty<string>());
    index.Apply(cleared);
    Require(index.LeavesOf(2, "tag").Count == 0, "An empty list should leave the item without a value in the dimension.");
    Require(engine.Count(LibraryQuery.Library, request)["tag"].Nodes["tag:scenes"] == 1, "The group should lose the item that has no value any more.");

    var repeated = new FacetIndexBatch();
    repeated.SetLeaves(2, "tag", new[] { "tag:dog" });
    repeated.SetLeaves(2, "tag", new[] { "tag:beach", "tag:beach" });
    index.Apply(repeated);
    Require(index.LeavesOf(2, "tag").SequenceEqual(new[] { "tag:beach" }), "The last list of a batch should win, and a value named twice should be held once.");
  }

  private static void ReportsWhatEachBatchChanged()
  {
    var index = new FacetIndex();
    var setup = new FacetIndexBatch();
    setup.DefineDimension(new FacetDimensionDefinition("tag", "AI keywords", "AI keyword", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued));
    setup.DefineDimension(new FacetDimensionDefinition("person", "People", "Person", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued));
    setup.UpsertNode("tag", new FacetNodeSpec("tag:dog", "Dog"));
    setup.UpsertNode("person", new FacetNodeSpec("person:anna", "Anna"));
    setup.AddItem(1);
    var first = index.Apply(setup);
    Require(first.Version == 1 && first.Dimensions.SequenceEqual(new[] { "tag", "person" }) && first.ItemsAdded == 1 && first.OrderChanged, "Defining dimensions and adding an item should be reported.");
    Require(!index.HasValues("tag") && !index.HasValues("person") && !index.HasValues("place"), "A dimension without values held by any item should report none.");

    var tags = new FacetIndexBatch();
    tags.SetLeaves(1, "tag", new[] { "tag:dog" });
    var second = index.Apply(tags);
    Require(second.Version == 2 && second.Dimensions.SequenceEqual(new[] { "tag" }) && second.ItemsAdded == 0 && !second.OrderChanged, "New values of one dimension should report only that dimension.");
    Require(index.HasValues("tag") && !index.HasValues("person"), "A dimension should report values once an item holds one.");

    var dated = new FacetIndexBatch();
    dated.SetCaptureOrder(1, CaptureSortKey.From(new DateOnly(2020, 1, 1), null), 1);
    var third = index.Apply(dated);
    Require(third.Dimensions.Count == 0 && third.OrderChanged, "A new capture time should report a change of order and no dimension.");

    var removal = new FacetIndexBatch();
    removal.RemoveItem(1);
    var fourth = index.Apply(removal);
    Require(fourth.ItemsRemoved == 1 && fourth.Dimensions.SequenceEqual(new[] { "tag" }) && fourth.OrderChanged, "Removing an item should report the dimensions that held it.");
    Require(!index.HasValues("tag"), "The dimension should have no values once its only item left.");

    var nothing = index.Apply(new FacetIndexBatch());
    Require(nothing.Version == fourth.Version && index.Version == fourth.Version && nothing.Dimensions.Count == 0, "An empty batch should change nothing and keep the version.");
  }

  /// <summary>
  /// A refresh sets every value of its items again, mostly as they were: only the dimensions and items whose values,
  /// nodes, order or stack differ are reported, for one item and for many at once.
  /// </summary>
  private static void ValuesSetAgainAsTheyWereAreNoChange()
  {
    var index = new FacetIndex();
    var setup = new FacetIndexBatch();
    setup.DefineDimension(new FacetDimensionDefinition("tag", "AI keywords", "AI keyword", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued));
    setup.DefineDimension(new FacetDimensionDefinition("person", "People", "Person", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued));
    setup.UpsertNode("tag", new FacetNodeSpec("tag:dog", "Dog"));
    setup.UpsertNode("tag", new FacetNodeSpec("tag:cat", "Cat"));
    setup.UpsertNode("person", new FacetNodeSpec("person:anna", "Anna"));
    for (var ordinal = 0; ordinal < 40; ordinal++)
    {
      setup.AddItem(ordinal);
      setup.SetLeaves(ordinal, "tag", ordinal % 2 == 0 ? new[] { "tag:dog" } : new[] { "tag:dog", "tag:cat" });
      setup.SetLeaves(ordinal, "person", new[] { "person:anna" });
      setup.SetCaptureOrder(ordinal, CaptureSortKey.From(new DateOnly(2020, 1, 1).AddDays(ordinal), null), (ulong)ordinal);
    }

    var first = index.Apply(setup, reportItems: true);
    Require(first.Dimensions.SequenceEqual(new[] { "tag", "person" }) && first.ChangedItems.Count == 40, "New dimensions and items are changes.");

    // One item refreshed with every value it had, and its nodes upserted as they are.
    FacetIndexBatch Again(params int[] ordinals)
    {
      var batch = new FacetIndexBatch();
      batch.DefineDimension(new FacetDimensionDefinition("tag", "AI keywords", "AI keyword", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued));
      batch.UpsertNode("tag", new FacetNodeSpec("tag:dog", "Dog"));
      batch.UpsertNode("person", new FacetNodeSpec("person:anna", "Anna"));
      foreach (var ordinal in ordinals)
      {
        batch.SetLeaves(ordinal, "tag", ordinal % 2 == 0 ? new[] { "tag:dog" } : new[] { "tag:dog", "tag:cat" });
        batch.SetLeaves(ordinal, "person", new[] { "person:anna" });
        batch.SetCaptureOrder(ordinal, CaptureSortKey.From(new DateOnly(2020, 1, 1).AddDays(ordinal), null), (ulong)ordinal);
      }

      return batch;
    }

    var same = index.Apply(Again(3), reportItems: true);
    Require(same.Dimensions.Count == 0 && same.ChangedItems.Count == 0 && !same.OrderChanged, $"Values set again as they were change nothing, got {string.Join(",", same.Dimensions)}.");
    Require(index.LeavesOf(3, "tag").SequenceEqual(new[] { "tag:dog", "tag:cat" }), "The item keeps its values.");
    var many = index.Apply(Again(Enumerable.Range(0, 40).ToArray()), reportItems: true);
    Require(many.Dimensions.Count == 0 && many.ChangedItems.Count == 0, "Many items set again as they were change nothing.");
    Require(index.Apply(Again(Enumerable.Range(0, 40).ToArray())).Dimensions.Count == 0, "Without the items asked for, the dimensions are told all the same.");

    // One item gains a value, one loses one, one is set again as it was.
    var one = Again(4, 5, 6);
    one.SetLeaves(4, "tag", new[] { "tag:dog", "tag:cat" });
    one.SetLeaves(5, "tag", new[] { "tag:cat" });
    var changed = index.Apply(one, reportItems: true);
    Require(changed.Dimensions.SequenceEqual(new[] { "tag" }) && changed.ChangedItems.Order().SequenceEqual(new[] { 4, 5 }), $"Only the dimension and the items whose values changed are reported, got {string.Join(",", changed.Dimensions)} for {string.Join(",", changed.ChangedItems)}.");
    Require(index.LeavesOf(5, "tag").SequenceEqual(new[] { "tag:cat" }), "The item that lost a value no longer holds it.");

    // Many items at once, one of which loses a value.
    var batchOfMany = Again(Enumerable.Range(0, 40).ToArray());
    batchOfMany.SetLeaves(4, "tag", new[] { "tag:dog", "tag:cat" });
    batchOfMany.SetLeaves(5, "tag", new[] { "tag:dog" });
    var fromMany = index.Apply(batchOfMany, reportItems: true);
    Require(fromMany.Dimensions.SequenceEqual(new[] { "tag" }) && fromMany.ChangedItems.Contains(5) && !fromMany.ChangedItems.Contains(4), "Among many items, the one that changed is reported and the one set as it was is not.");

    var renamed = new FacetIndexBatch();
    renamed.UpsertNode("person", new FacetNodeSpec("person:anna", "Anna Berg"));
    Require(index.Apply(renamed).Dimensions.SequenceEqual(new[] { "person" }), "A renamed node changes its dimension.");

    var moved = new FacetIndexBatch();
    moved.SetCaptureOrder(7, CaptureSortKey.From(new DateOnly(2021, 1, 1), null), 7);
    var later = index.Apply(moved, reportItems: true);
    Require(later.Dimensions.Count == 0 && later.ChangedItems.SequenceEqual(new[] { 7 }) && later.OrderChanged, "A new capture time changes the item and no dimension.");
  }

  private static void RemovedItemsLeaveEveryValueAndTheOrder()
  {
    var library = new FacetTestLibrary();
    var people = library.AddDimension(new FacetDimensionDefinition("person", "People", "Person", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued));
    people.Add("person:anna", "Anna");
    var day = new DateOnly(2024, 1, 1);
    for (var ordinal = 0; ordinal < 40; ordinal++)
    {
      library.AddItem(ordinal, CaptureSortKey.From(day.AddDays(ordinal), null)).With("person", "person:anna");
    }

    var index = library.BuildIndex();
    var engine = new LibraryQueryEngine(index);
    var removal = new FacetIndexBatch();
    foreach (var ordinal in new[] { 3, 17, 39 })
    {
      removal.RemoveItem(ordinal);
    }

    index.Apply(removal);
    var result = engine.Query(LibraryQuery.Library with { Sort = LibrarySort.Oldest });
    Require(result.ItemCount == 37 && !result.Members.Contains(3) && !result.Members.Contains(17) && !result.Members.Contains(39), "Removed items should leave the result.");
    Require(engine.Count(LibraryQuery.Library, new[] { new FacetCountRequest("person") })["person"].Nodes["person:anna"] == 37, "Removed items should leave every count.");
    Require(!index.ContainsItem(17) && index.LeavesOf(17, "person").Count == 0, "A removed item should hold no values.");

    var readd = new FacetIndexBatch();
    readd.AddItem(17);
    readd.SetCaptureOrder(17, CaptureSortKey.From(day.AddDays(100), null), 17);
    index.Apply(readd);
    var again = engine.Query(LibraryQuery.Library);
    Require(again.Members[0] == 17 && index.LeavesOf(17, "person").Count == 0, "An item added again should start without values, in its new place in the order.");
  }

  private static void MovedAndRemovedValuesKeepSubtreeSetsCurrent()
  {
    var library = new FacetTestLibrary();
    var places = library.AddDimension(new FacetDimensionDefinition("place", "Places", "Place", FacetDimensionKind.Hierarchy, FacetDimensionOptions.MultiValued));
    places.Add("place:norway", "Norway");
    places.Add("place:sweden", "Sweden");
    places.Add("place:oslo", "Oslo", "place:norway");
    places.Add("place:hafjell", "Hafjell", "place:norway");
    library.AddItem(1).With("place", "place:oslo");
    library.AddItem(2).With("place", "place:hafjell");
    var index = library.BuildIndex();
    var engine = new LibraryQueryEngine(index);
    var request = new[] { new FacetCountRequest("place") };
    Require(engine.Count(LibraryQuery.Library, request)["place"].Nodes["place:norway"] == 2, "Norway should hold both places before the move.");

    var move = new FacetIndexBatch();
    move.UpsertNode("place", new FacetNodeSpec("place:hafjell", "Hafjell", "place:sweden"));
    index.Apply(move);
    var moved = engine.Count(LibraryQuery.Library, request)["place"];
    Require(moved.Nodes["place:norway"] == 1 && moved.Nodes["place:sweden"] == 1, "Moving a value should move its items between the parents' counts.");
    Require(index.PathTo("place", "place:hafjell").Select(node => node.Id).SequenceEqual(new[] { "place:sweden", "place:hafjell" }), "The moved value's path should follow its new parent.");

    var removal = new FacetIndexBatch();
    removal.RemoveNode("place", "place:oslo");
    index.Apply(removal);
    var afterRemoval = engine.Count(LibraryQuery.Library, request)["place"];
    Require(afterRemoval.Nodes["place:norway"] == 0 && index.FindNode("place", "place:oslo") is null, "Removing a value should take its items out of its parents.");
    Require(index.LeavesOf(1, "place").Count == 0, "Items of a removed value should lose it.");
    var chosen = engine.Query(LibraryQuery.Library.WithSelection("place", FacetSelection.Of(new[] { "place:oslo" })));
    Require(chosen.ItemCount == 0, "A removed value chosen in a saved query should match nothing.");

    var readded = new FacetIndexBatch();
    readded.UpsertNode("place", new FacetNodeSpec("place:oslo", "Oslo", "place:norway"));
    readded.SetLeaves(2, "place", new[] { "place:oslo", "place:hafjell" });
    index.Apply(readded);
    var final = engine.Count(LibraryQuery.Library, request)["place"];
    Require(final.Nodes["place:norway"] == 1 && final.Nodes["place:sweden"] == 1 && final.Total == 2, "A value added again should count its new items.");
  }

  private static void RandomBatchesMatchTheReferenceAfterEveryBatch()
  {
    for (var seed = 1; seed <= 6; seed++)
    {
      var random = new Random(1000 + seed);
      var library = FacetRandomLibrary.Create(random, itemCount: 150);
      var index = library.BuildIndex();
      var engine = new LibraryQueryEngine(index);
      WarmSubtreeSets(library, engine);
      var nextOrdinal = library.Items.Keys.Max() + 1;
      var nextTag = 1000;
      for (var step = 0; step < 15; step++)
      {
        var batch = new FacetIndexBatch();
        MutateRandomly(random, library, batch, ref nextOrdinal, ref nextTag);
        index.Apply(batch);
        for (var round = 0; round < 4; round++)
        {
          FacetQueryTests.RequireMatchesReference(library, engine, FacetRandomLibrary.RandomQuery(random, library), $"seed {seed} after batch {step} query {round}");
        }

        FacetQueryTests.RequireMatchesReference(library, engine, LibraryQuery.Library, $"seed {seed} after batch {step} unfiltered");
      }

      // A fresh build of the final state answers exactly like the index that was changed batch by batch.
      var fresh = new LibraryQueryEngine(library.BuildIndex());
      for (var round = 0; round < 10; round++)
      {
        var query = FacetRandomLibrary.RandomQuery(random, library);
        var a = engine.Query(query);
        var b = fresh.Query(query);
        Require(a.Members.SequenceEqual(b.Members) && a.TileStarts.SequenceEqual(b.TileStarts) && a.TileCovers.SequenceEqual(b.TileCovers), $"Seed {seed}: the changed index and a fresh build should agree.");
      }
    }
  }

  /// <summary>Counts every node, so internal nodes know their subtree sets before the batches change them.</summary>
  private static void WarmSubtreeSets(FacetTestLibrary library, LibraryQueryEngine engine)
  {
    var requests = library.Dimensions.Select(dimension => new FacetCountRequest(dimension.Definition.Key, Nodes: dimension.Nodes.Select(node => node.Id).ToArray())).ToArray();
    engine.Count(LibraryQuery.Library with { IncludeVeiled = true }, requests);
  }

  private static void MutateRandomly(Random random, FacetTestLibrary library, FacetIndexBatch batch, ref int nextOrdinal, ref int nextTag)
  {
    var ordinals = library.Items.Keys.ToList();

    // New values and moved values.
    var tags = library.Dimension("tag");
    if (random.NextDouble() < 0.5)
    {
      var id = $"tag:{nextTag++}";
      tags.Add(id, $"Tag {id}");
      batch.UpsertNode("tag", tags.Node(id));
    }

    var places = library.Dimension("place");
    if (random.NextDouble() < 0.3)
    {
      var regions = places.Nodes.Where(node => node.ParentId is not null && node.ParentId.Length == "place:c0".Length).ToList();
      var region = regions[random.Next(0, regions.Count)];
      var country = $"place:c{random.Next(0, 3)}";
      var moved = region with { ParentId = country };
      places.Replace(moved);
      batch.UpsertNode("place", moved);
    }

    if (random.NextDouble() < 0.25)
    {
      var leaves = tags.Nodes.Where(node => !tags.Nodes.Any(child => child.ParentId == node.Id)).ToList();
      var removed = leaves[random.Next(0, leaves.Count)].Id;
      tags.Remove(removed);
      batch.RemoveNode("tag", removed);
      foreach (var item in library.Items.Values)
      {
        if (item.Leaves.TryGetValue("tag", out var held))
        {
          held.Remove(removed);
        }
      }
    }

    // Hide or show a person.
    if (random.NextDouble() < 0.3)
    {
      var people = library.Dimension("person");
      var person = people.Node($"person:{random.Next(0, 8)}");
      var changed = person with { Flags = person.Flags ^ FacetNodeFlags.Hidden };
      people.Replace(changed);
      batch.UpsertNode("person", changed);
    }

    // Flagged items hidden or shown.
    if (random.NextDouble() < 0.2)
    {
      var sensitive = library.Dimension("sensitive");
      sensitive.DefaultExclusions.Clear();
      sensitive.DefaultExclusions.AddRange(random.Next(0, 2) == 0 ? new[] { "sensitive:hidden" } : new[] { "sensitive:blurred", "sensitive:review", "sensitive:hidden" });
      batch.SetDefaultExclusions("sensitive", sensitive.DefaultExclusions);
    }

    // New values for some items.
    foreach (var ordinal in ordinals.Where(_ => random.NextDouble() < 0.1))
    {
      var item = library.Items[ordinal];
      var dimension = library.Dimensions[random.Next(0, library.Dimensions.Count)];
      var key = dimension.Definition.Key;
      var leaves = PickLeaves(random, dimension);
      item.Leaves[key] = leaves.ToList();
      batch.SetLeaves(ordinal, key, leaves);
    }

    // New order, stacks and covers.
    foreach (var ordinal in ordinals.Where(_ => random.NextDouble() < 0.05))
    {
      var item = library.Items[ordinal];
      item.SortKey = random.Next(0, 5) == 0 ? CaptureSortKey.Undated : CaptureSortKey.From(new DateOnly(2022, 2, random.Next(1, 5)), random.Next(0, 3) == 0 ? null : new TimeOnly(random.Next(0, 24), 0));
      item.IdOrder = (ulong)random.Next(0, 300);
      item.Stack = random.Next(0, 3) == 0 ? 0 : 1 + random.Next(0, 5);
      item.Cover = random.Next(0, 5);
      batch.SetCaptureOrder(ordinal, item.SortKey, item.IdOrder);
      batch.SetStack(ordinal, item.Stack, item.Cover);
    }

    // Removed and new items.
    foreach (var ordinal in ordinals.Where(_ => random.NextDouble() < 0.03))
    {
      library.Items.Remove(ordinal);
      batch.RemoveItem(ordinal);
    }

    var added = random.Next(0, 6);
    for (var i = 0; i < added; i++)
    {
      var ordinal = nextOrdinal++;
      var item = library.AddItem(ordinal, CaptureSortKey.From(new DateOnly(2023, 3, random.Next(1, 5)), new TimeOnly(random.Next(0, 24), 0)), (ulong)random.Next(0, 300), 1 + random.Next(0, 5), random.Next(0, 5));
      batch.AddItem(ordinal);
      batch.SetCaptureOrder(ordinal, item.SortKey, item.IdOrder);
      batch.SetStack(ordinal, item.Stack, item.Cover);
      foreach (var dimension in library.Dimensions)
      {
        var leaves = PickLeaves(random, dimension);
        item.Leaves[dimension.Definition.Key] = leaves.ToList();
        batch.SetLeaves(ordinal, dimension.Definition.Key, leaves);
      }
    }
  }

  private static string[] PickLeaves(Random random, FacetTestLibrary.TestDimension dimension)
  {
    var count = random.Next(0, 3);
    return Enumerable.Range(0, count).Select(_ => dimension.Nodes[random.Next(0, dimension.Nodes.Count)].Id).Distinct().ToArray();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
