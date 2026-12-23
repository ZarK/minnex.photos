using System.Diagnostics;
using System.Globalization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

/// <summary>
/// The face stages and people queries at library size: 1,000,000 minnex items holding 840,000 detected
/// faces of planted people, stored as detection stores them. One named person has 10,000 faces, 99
/// more named persons 300 to 4,000; 6,000 unnamed people are seen again (3 to 60 faces, any time) and
/// passers-by show once (1 to 4 faces on one day). Each face is its person's random direction plus
/// noise, as int8, so faces of one person have similarities around 0.5 to 0.8 and of different people
/// near 0. Every face of the 10,000-face person and a quarter of the other named persons' faces carry
/// the user's answer, given through <c>faces.assign</c>.
/// Measures the first open (every nearest-face list searched), a match_faces pass that stores the
/// lists, a learn_people pass, the next open from the stored lists, a match_faces pass over faces that
/// arrive, the people queries against the engine contract's times, and the queries right after an
/// answer. MINNEX_FACE_SCALE_FACES sets another face count; MINNEX_FACE_SCALE_LIBRARY names a folder
/// where the library made by the first run is kept, so later runs start from a copy of it.
/// </summary>
internal static class FaceScaleBenchmark
{
  private const int D = 512;
  private const int Samples = 30;

  public static void Run()
  {
    var faceCount = int.TryParse(Environment.GetEnvironmentVariable("MINNEX_FACE_SCALE_FACES"), out var configured) ? configured : 840_000;
    var itemCount = (int)(faceCount / 0.84);
    var total = Stopwatch.StartNew();

    // A library made once can be kept in a folder and started from again (a copy of it) by later runs.
    var keptFolder = Environment.GetEnvironmentVariable("MINNEX_FACE_SCALE_LIBRARY");
    var kept = string.IsNullOrEmpty(keptFolder) ? null : System.IO.Path.Combine(keptFolder, $"faces-{faceCount}.sqlite");
    var reuse = kept is not null && File.Exists(kept);
    using var library = new FaceTestLibrary(reuse ? kept : null);
    var watch = Stopwatch.StartNew();
    var planted = Plant(faceCount, itemCount, seed: 20260929);
    Report($"{faceCount:N0} faces of {planted.Sizes.Length:N0} planted people in {itemCount:N0} minnex items, made in {watch.Elapsed.TotalSeconds:F1} s");
    string[] personIds;
    if (reuse)
    {
      personIds = library.Rows("SELECT id FROM persons WHERE name LIKE 'Person %' ORDER BY name;").ToArray();
      Report("started from a copy of the kept library");
    }
    else
    {
      personIds = Make(library, planted, faceCount);
      if (kept is not null)
      {
        library.Execute("PRAGMA wal_checkpoint(TRUNCATE);");
        Directory.CreateDirectory(keptFolder!);
        File.Copy(library.Path, kept);
      }
    }

    planted = planted with { Embeddings = Array.Empty<sbyte>() };
    GC.Collect();
    watch.Restart();
    var people = library.Reopen();
    people.EnsureLoaded();
    var reopen = watch.Elapsed;
    Process.GetCurrentProcess().Refresh();
    Report($"next open from the stored lists: {reopen.TotalSeconds:F1} s, of which {people.LibraryLoadTime.TotalSeconds:F1} s opening the faces and their nearest faces and the rest learning (process working set {Process.GetCurrentProcess().WorkingSet64 / 1e9:F1} GB)");

    // Faces that arrive while the library holds 840,000: 64 new minnex items with 2 faces each, as a
    // match_faces pass finds them after detection.
    var arriving = new SyntheticFaces(seed: 7);
    var newItems = Enumerable.Range(0, 64).Select(index => library.AddItem($"new{index}", "2026-09-01T12:00:00")).ToArray();
    foreach (var (item, index) in newItems.Select((item, index) => (item, index)))
    {
      library.AddFace(item, arriving.Face($"visitor{index % 8}", noise: 0.04), x: 0.3, faceId: $"face_arriving_{index}_left");
      library.AddFace(item, arriving.Face($"guest{index % 5}", noise: 0.04), x: 0.7, faceId: $"face_arriving_{index}_right");
    }

    var newWork = newItems.Select((id, index) => new PipelineWorkItem($"new_{index}", index, null, null, id)).ToArray();
    var (arrivalPass, arrivalCommit) = Pass(library, new MatchFacesStageExecutor(library.Path, people), FaceStageContracts.MatchFacesStageId, newWork);
    var newLists = library.Scalar<long>("SELECT COUNT(*) FROM face_neighbors WHERE face_ordinal > $count;", ("$count", (long)faceCount));
    Report($"match_faces pass over {newItems.Length} minnex items with {newItems.Length * 2} new faces: {arrivalPass.TotalMilliseconds:F0} ms, its engine write: {arrivalCommit.TotalMilliseconds:F0} ms");
    FaceStageTests.Require(newLists == newItems.Length * 2, $"Every arriving face has its nearest faces stored ({newLists}).");

    var queries = library.Queries;
    var named = personIds[0];
    watch.Restart();
    var first = queries.List(null, false, false, 0, PeopleQueries.DefaultPageSize).ToJsonString();
    Report($"people.list first after the open (views worked out): {watch.Elapsed.TotalMilliseconds:F0} ms, {first.Length / 1024.0:F0} KB");

    var list = Time(() => queries.List(null, false, false, 0, PeopleQueries.DefaultPageSize).ToJsonString());
    var groups = Time(() => queries.UnknownGroups(UnknownGroupListing.RecurringMinimumDays, 0, PeopleQueries.DefaultPageSize, PeopleQueries.LeadFacesPerGroup).ToJsonString());
    var groupKeys = Time(() => queries.UnknownGroupKeys(UnknownGroupListing.RecurringMinimumDays, PeopleQueries.LeadFacesPerGroup, null).ToJsonString());
    var faces = Time(() => queries.Faces(named, null, 0, PeopleQueries.DefaultPageSize)!.ToJsonString());
    var get = Time(() => queries.Get(named)!.ToJsonString());
    var suggestions = Time(() => queries.Suggestions(personIds[1])!.ToJsonString());
    var ownedFaces = people.Read(generation => generation.Session.Owner.Count(owner => owner == generation.PersonOrdinal(named)));
    var itemIds = Enumerable.Range(0, Samples).Select(index => ItemId(planted.FaceItem[(index * 7919) % faceCount])).ToArray();
    var sample = 0;
    var ofItem = Time(() => queries.FacesOfItem(itemIds[sample++ % itemIds.Length])!.ToJsonString());

    // Name candidates for the first 20 faces of recurring unknown groups, as the "Who is this?" sheet asks.
    var sheets = people.Read(generation => queries.Views(generation).Listings
        .Where(listing => listing.Recurring)
        .Take(40)
        .Select(listing => listing.ReviewOrder.Take(20).Select(row => generation.FaceIds[row]).ToArray())
        .ToList());
    var sheet = 0;
    var candidates = Time(() => queries.Candidates(sheets[sheet++ % sheets.Count], null, null, photoFace: false).ToJsonString(), sheets.Count);

    Report($"people.list: {Summary(list)} (contract 150 ms)");
    Report($"people.unknownGroups: {Summary(groups)} (contract 150 ms)");
    Report($"people.unknownGroups keys of every recurring group, kept with the views: {Summary(groupKeys)}");
    Report($"people.faces of a person with {ownedFaces:N0} faces: {Summary(faces)} (contract 200 ms)");
    Report($"people.candidates for a 20-face sheet: {Summary(candidates)} (contract 50 ms)");
    Report($"people.get: {Summary(get)}; people.suggestions: {Summary(suggestions)}; faces.ofItem: {Summary(ofItem)}");

    Breakdown(people, named);

    // What the engine keeps: cards, the first screen of the Faces tab, circles asked again, and the views after
    // photos go out of sight.
    var cards = Time(() => queries.Cards(personIds.Take(50).ToArray()).ToJsonString());
    var bands = Time(() => queries.FacesByBand(named, [("look", 120), ("maybe", 120), ("auto", 60), ("sure", 60)])!.ToJsonString());
    watch.Restart();
    var circlesText = queries.Circles("circles").Json;
    var circlesFirst = watch.Elapsed;
    var circlesAgain = Time(() => queries.Circles("circles").Json);
    Report($"people.cards for 50 persons: {Summary(cards)}; the Faces tab's first screen in one read: {Summary(bands)}");
    Report($"people.circles first: {circlesFirst.TotalMilliseconds:F0} ms, {circlesText.Length / 1024.0:F0} KB; asked again: {Summary(circlesAgain)}");
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = """
          INSERT OR IGNORE INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
          VALUES ($id, 1, NULL, 'policy', 'faces', 'read', 'blurred', 1, '2026-09-29T10:00:00.000Z');
          """;
      var id = command.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
      for (var index = 0; index < 200; index++)
      {
        id.Value = ItemId(planted.FaceItem[(index * 104_729) % faceCount]);
        command.ExecuteNonQuery();
      }

      transaction.Commit();
    }

    watch.Restart();
    queries.List(null, false, false, 0, PeopleQueries.DefaultPageSize).ToJsonString();
    Report($"people.list right after 200 photos went out of sight (views moved by them): {watch.Elapsed.TotalMilliseconds:F0} ms");
    FaceStageTests.Require(Percentile(circlesAgain, 0.95) <= 5, "Circles asked again while nothing changed answer within 5 ms.");

    // Right after an answer: 20 faces of a recurring unknown group named as a new person, then the next query.
    var learned = new List<double>();
    var afterList = new List<double>();
    var afterGroups = new List<double>();
    var afterKeys = new List<double>();
    var fullCollections = GC.CollectionCount(2);
    var carried = new List<int>();
    for (var answer = 0; answer < 20; answer++)
    {
      var personId = library.Person($"Named later {answer + 1}");
      library.Run("faces.assign", new { personId, twins = false }, sheets[answer % sheets.Count]);
      watch.Restart();
      people.CatchUp();
      learned.Add(watch.Elapsed.TotalMilliseconds);
      watch.Restart();
      queries.List(null, false, false, 0, PeopleQueries.DefaultPageSize).ToJsonString();
      afterList.Add(watch.Elapsed.TotalMilliseconds + learned[^1]);
      carried.Add(people.Read(generation => queries.Views(generation).CarriedOver));
      library.Run("faces.markStranger", new { twins = false }, sheets[(answer + 20) % sheets.Count].Skip(1).Take(1).ToArray());
      watch.Restart();
      queries.UnknownGroups(UnknownGroupListing.RecurringMinimumDays, 0, PeopleQueries.DefaultPageSize, PeopleQueries.LeadFacesPerGroup).ToJsonString();
      afterGroups.Add(watch.Elapsed.TotalMilliseconds);
      watch.Restart();
      queries.UnknownGroupKeys(UnknownGroupListing.RecurringMinimumDays, PeopleQueries.LeadFacesPerGroup, null).ToJsonString();
      afterKeys.Add(watch.Elapsed.TotalMilliseconds);
    }

    Report($"an answer of 20 faces learned at once: {Summary(learned)}");
    Report($"people.list right after an answer (the answer learned, views worked out again): {Summary(afterList)}");
    Report($"people.unknownGroups right after an answer: {Summary(afterGroups)}");
    Report($"people.unknownGroups keys of every recurring group right after an answer, after its first page: {Summary(afterKeys)}");
    Report($"listings carried over per answer: {string.Join(", ", carried)}; full garbage collections meanwhile: {GC.CollectionCount(2) - fullCollections}");

    Thread.Sleep(PeopleService.RegroupPause);
    watch.Restart();
    people.RunPending();
    Report($"groups formed again and automatic names after the answers paused, with the writes of what changed: {watch.Elapsed.TotalSeconds:F1} s");

    Report($"total {total.Elapsed.TotalSeconds:F0} s");
    FaceStageTests.Require(Percentile(list, 0.95) <= 150, "people.list answers within 150 ms at the 95th percentile.");
    FaceStageTests.Require(Percentile(groups, 0.95) <= 150, "people.unknownGroups answers within 150 ms at the 95th percentile.");
    FaceStageTests.Require(Percentile(faces, 0.95) <= 200, "people.faces answers within 200 ms at the 95th percentile.");
    FaceStageTests.Require(Percentile(candidates, 0.95) <= 50, "people.candidates answers within 50 ms at the 95th percentile.");
  }

  private static void Report(string line) => Console.WriteLine($"faces-scale: {line}");

  /// <summary>
  /// Writes the library, gives the answers, opens it the first time (every nearest-face list searched)
  /// and runs one match_faces and one learn_people pass, as the engine runs them. Returns the named persons' ids.
  /// </summary>
  private static string[] Make(FaceTestLibrary library, Planted planted, int faceCount)
  {
    var watch = Stopwatch.StartNew();
    var personIds = new string[planted.PersonCount];
    for (var person = 0; person < personIds.Length; person++)
    {
      personIds[person] = library.Person($"Person {person + 1:D3}");
    }

    Seed(library, planted);
    Report($"library written in {watch.Elapsed.TotalSeconds:F1} s ({new FileInfo(library.Path).Length / 1e6:F0} MB)");

    watch.Restart();
    var answered = 0;
    for (var person = 0; person < planted.PersonCount; person++)
    {
      var targets = planted.Members[person].Where((_, index) => person == 0 || index % 4 == 0).Select(FaceId).ToArray();
      library.Run("faces.assign", new { personId = personIds[person], twins = false }, targets);
      answered += targets.Length;
    }

    Report($"{answered:N0} answers through faces.assign in {watch.Elapsed.TotalSeconds:F1} s");

    watch.Restart();
    var people = library.People;
    people.EnsureLoaded();
    Report($"first open, every nearest-face list searched, then learning: {watch.Elapsed.TotalSeconds:F1} s");

    var anyItem = new[] { new PipelineWorkItem("item_0", 0, null, null, ItemId(planted.FaceItem[0])) };
    var (matchPass, matchCommit) = Pass(library, new MatchFacesStageExecutor(library.Path, people), FaceStageContracts.MatchFacesStageId, anyItem);
    var stored = library.Scalar<long>("SELECT COUNT(*) FROM face_neighbors;");
    Report($"match_faces pass: {matchPass.TotalSeconds:F1} s, storing {stored:N0} nearest-face lists in the engine write: {matchCommit.TotalSeconds:F1} s");
    FaceStageTests.Require(stored == faceCount, "Every face's nearest faces are stored.");

    var (learnPass, learnCommit) = Pass(library, new LearnPeopleStageExecutor(people), FaceStageContracts.LearnPeopleStageId, anyItem);
    watch.Restart();
    people.RunPending();
    var rest = watch.Elapsed;
    var faceRows = library.Scalar<long>("SELECT COUNT(*) FROM face_people;");
    var itemRows = library.Scalar<long>("SELECT COUNT(*) FROM item_people;");
    Report($"learn_people pass (learning from the whole library): {learnPass.TotalSeconds:F1} s; its engine write of up to {LearnPeopleStageExecutor.WritesPerPass:N0} rows: {learnCommit.TotalSeconds:F1} s; the rest in short transactions: {rest.TotalSeconds:F1} s ({faceRows:N0} face rows and {itemRows:N0} minnex item rows in all)");
    return personIds;
  }

  /// <summary>What working out the views of a learning state costs, part by part.</summary>
  private static void Breakdown(PeopleService people, string personId)
  {
    var parts = people.Read(generation =>
    {
      var session = generation.Session;
      var result = new List<string>();
      var watch = Stopwatch.StartNew();
      var listed = UnknownGroupListing.List(session);
      result.Add($"unknown group listings one by one {watch.Elapsed.TotalMilliseconds:F0} ms ({listed.Count:N0} groups)");
      watch.Restart();
      _ = NamingSummary.Count(session);
      result.Add($"naming counts {watch.Elapsed.TotalMilliseconds:F0} ms");
      watch.Restart();
      _ = PersonPortraits.Build(session, _ => false, _ => true);
      result.Add($"portraits {watch.Elapsed.TotalMilliseconds:F0} ms");
      watch.Restart();
      var timeIndex = new PeopleTimeIndex(session.Items);
      result.Add($"time index {watch.Elapsed.TotalMilliseconds:F0} ms");
      watch.Restart();
      var views = new PeopleViews(generation, timeIndex);
      result.Add($"all views {watch.Elapsed.TotalMilliseconds:F0} ms");
      watch.Restart();
      var owned = views.OwnedBy(generation.PersonOrdinal(personId));
      result.Add($"groups clearly one person {watch.Elapsed.TotalMilliseconds:F0} ms ({owned.Count:N0})");
      watch.Restart();
      _ = PersonFaceReview.GroupOwners(session, views.Listings.Select(listing => listing.Group));
      result.Add($"owners of every group one by one {watch.Elapsed.TotalMilliseconds:F0} ms");
      return result;
    });
    Report($"views of one learning state: {string.Join(", ", parts)}");
  }

  private static string FaceId(int face) => $"face_{face:x32}";

  private static string ItemId(int item) => $"{MinnexItems.IdPrefix}{item:x32}";

  private static List<double> Time(Func<string> query, int samples = Samples)
  {
    var times = new List<double>(samples);
    for (var sample = 0; sample < samples; sample++)
    {
      var watch = Stopwatch.StartNew();
      query();
      times.Add(watch.Elapsed.TotalMilliseconds);
    }

    return times;
  }

  private static string Summary(List<double> times) =>
      string.Create(CultureInfo.InvariantCulture, $"median {Percentile(times, 0.5):F1} ms, 95th percentile {Percentile(times, 0.95):F1} ms over {times.Count}")
      + (times.Count <= 20 ? $" [{string.Join(", ", times.Select(time => time.ToString("F0", CultureInfo.InvariantCulture)))}]" : string.Empty);

  private static double Percentile(List<double> values, double share)
  {
    var sorted = values.Order().ToArray();
    return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(share * sorted.Length) - 1)];
  }

  /// <summary>Runs one sweep pass as the engine does: the pass, then its writes in one write transaction.</summary>
  private static (TimeSpan Pass, TimeSpan Commit) Pass(FaceTestLibrary library, IBatchStageExecutor executor, StageId stageId, IReadOnlyList<PipelineWorkItem> items)
  {
    var context = new StageLaneContext(library.Path, "job_faces", "subtask_" + stageId.Value, stageId, PipelineExecutionClass.ConvergenceSweep, default, LaneIndex: 0, ReportIoSample: (_, _) => { });
    var watch = Stopwatch.StartNew();
    using var lane = executor.OpenLane(context);
    var commit = lane.ExecuteBatch(items, CancellationToken.None);
    var pass = watch.Elapsed;
    watch.Restart();
    using var connection = PipelineSqlite.OpenReadWrite(library.Path);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var results = commit(command);
    transaction.Commit();
    foreach (var result in results)
    {
      result.AfterCommit?.Invoke();
    }

    FaceStageTests.Require(results.All(result => result.Result.Success), $"The {stageId.Value} pass completes.");
    return (pass, watch.Elapsed);
  }

  private sealed record Planted(
      int ItemCount,
      int PersonCount,
      int[] Sizes,
      int[][] Members,
      int[] FaceItem,
      sbyte[] Embeddings,
      int[] Px,
      float[] Score,
      int[] Sharpness,
      float[] Yaw,
      float[] Boxes,
      DateTime[] ItemTime);

  private static Planted Plant(int faceCount, int itemCount, int seed)
  {
    var random = new Random(seed);
    var scale = faceCount / 840_000.0;
    var sizes = new List<int>();
    var remaining = faceCount;
    void Add(int size)
    {
      size = Math.Min(remaining, size);
      sizes.Add(size);
      remaining -= size;
    }

    Add(Math.Max(50, (int)(10_000 * scale)));
    for (var person = 1; person < 100 && remaining > 0; person++)
    {
      Add(Math.Max(20, (int)((300 + random.Next(3700)) * scale)));
    }

    var personCount = sizes.Count;
    for (var unknown = 0; unknown < (int)(6_000 * scale) && remaining > 0; unknown++)
    {
      Add(3 + random.Next(58));
    }

    var recurring = sizes.Count;
    while (remaining > 0)
    {
      Add(1 + random.Next(4));
    }

    // Minnex items in capture order over 20 years, about 137 a day at 1,000,000 minnex items.
    var start = new DateTime(2006, 1, 1);
    var span = 20 * 365.25 * 86_400.0;
    var itemTime = new DateTime[itemCount];
    for (var item = 0; item < itemCount; item++)
    {
      itemTime[item] = start.AddSeconds(Math.Floor((item + random.NextDouble()) * span / itemCount));
    }

    var members = new int[sizes.Count][];
    var faceItem = new int[faceCount];
    var face = 0;
    for (var identity = 0; identity < sizes.Count; identity++)
    {
      members[identity] = new int[sizes[identity]];
      var passerBy = identity >= recurring;
      var day = random.Next(Math.Max(1, itemCount - 60));
      for (var index = 0; index < sizes[identity]; index++)
      {
        members[identity][index] = face;
        faceItem[face++] = passerBy ? day + random.Next(Math.Min(60, itemCount)) : random.Next(itemCount);
      }
    }

    var embeddings = new sbyte[faceCount * D];
    var px = new int[faceCount];
    var score = new float[faceCount];
    var sharpness = new int[faceCount];
    var yaw = new float[faceCount];
    var boxes = new float[faceCount * 4];
    var centres = new float[sizes.Count * D];
    Parallel.For(0, sizes.Count, identity =>
    {
      var r = new Random(seed ^ (identity * 7919));
      var centre = centres.AsSpan(identity * D, D);
      for (var d = 0; d < D; d++)
      {
        centre[d] = Gaussian(r);
      }

      FaceEmbeddingMatrix.Normalize(centre);
    });
    var identityOf = new int[faceCount];
    for (var identity = 0; identity < members.Length; identity++)
    {
      foreach (var member in members[identity])
      {
        identityOf[member] = identity;
      }
    }

    Parallel.For(0, faceCount, () => new float[D], (f, _, vector) =>
    {
      var r = new Random(seed + (f * 31));
      // Noise of 0.5 to 1.0 times the unit centre's length: faces of one person about 0.5 to 0.8 alike.
      var centre = centres.AsSpan(identityOf[f] * D, D);
      var sigma = (0.5 + (r.NextDouble() * 0.5)) / Math.Sqrt(D);
      for (var d = 0; d < D; d++)
      {
        vector[d] = centre[d] + (float)(Gaussian(r) * sigma);
      }

      Int8EmbeddingSet.Quantize(vector, embeddings.AsSpan(f * D, D));
      px[f] = 24 + (int)(-Math.Log(1 - r.NextDouble()) * 60);
      score[f] = 0.75f + (float)(r.NextDouble() * 0.25);
      sharpness[f] = (int)Math.Exp(4 + (r.NextDouble() * 3));
      yaw[f] = (float)(r.NextDouble() * 0.6);
      var width = 0.03f + (float)(r.NextDouble() * 0.5);
      boxes[f * 4] = 0.2f + (float)(r.NextDouble() * 0.6);
      boxes[(f * 4) + 1] = 0.2f + (float)(r.NextDouble() * 0.6);
      boxes[(f * 4) + 2] = width;
      boxes[(f * 4) + 3] = Math.Min(0.95f, width * 1.2f);
      return vector;
    }, _ => { });

    return new Planted(itemCount, personCount, sizes.ToArray(), members, faceItem, embeddings, px, score, sharpness, yaw, boxes, itemTime);
  }

  /// <summary>Writes the minnex items, faces, embeddings and detections as the scan and detect_faces write them, in transactions of 100,000 rows.</summary>
  private static void Seed(FaceTestLibrary library, Planted planted)
  {
    const string Now = "2026-09-29T10:00:00.000Z";
    const double PixelScale = 0.8;
    using var connection = library.Open();
    var faceCounts = new int[planted.ItemCount];
    foreach (var item in planted.FaceItem)
    {
      faceCounts[item]++;
    }

    SqliteTransaction? transaction = null;
    var pending = 0;
    SqliteCommand Prepare(string sql, params string[] names)
    {
      var command = connection.CreateCommand();
      command.CommandText = sql;
      foreach (var name in names)
      {
        command.Parameters.Add(new SqliteParameter(name, null));
      }

      return command;
    }

    void Step(params SqliteCommand[] commands)
    {
      if (transaction is null || ++pending >= 100_000)
      {
        transaction?.Commit();
        transaction?.Dispose();
        transaction = connection.BeginTransaction();
        pending = 0;
        foreach (var command in commands)
        {
          command.Transaction = transaction;
        }
      }
    }

    using var insertItem = Prepare(
        "INSERT INTO minnex_items (id, canonical_file_copy_id, captured_at, captured_at_precision, aspect_ratio, width, height, display_name, created_at, updated_at) VALUES ($id, $copy, $at, 'datetime', $ratio, $width, $height, $name, $now, $now);",
        "$id", "$copy", "$at", "$ratio", "$width", "$height", "$name", "$now");
    using var insertDetection = Prepare(
        "INSERT INTO face_detections (minnex_item_id, state, face_count, detector_model, embedding_model, picture_width, picture_height, pixel_scale, detected_at) VALUES ($item, 'detected', $count, $detector, $embedding, $width, $height, $scale, $now);",
        "$item", "$count", "$detector", "$embedding", "$width", "$height", "$scale", "$now");
    for (var item = 0; item < planted.ItemCount; item++)
    {
      Step(insertItem, insertDetection);
      var portrait = item % 5 == 0;
      insertItem.Parameters["$id"].Value = ItemId(item);
      insertItem.Parameters["$copy"].Value = $"file_copy_{item:x32}";
      insertItem.Parameters["$at"].Value = planted.ItemTime[item].ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
      insertItem.Parameters["$ratio"].Value = portrait ? 0.75 : 1.5;
      insertItem.Parameters["$width"].Value = portrait ? 3024 : 4032;
      insertItem.Parameters["$height"].Value = portrait ? 4032 : 3024;
      insertItem.Parameters["$name"].Value = $"IMG_{item:D7}.jpg";
      insertItem.Parameters["$now"].Value = Now;
      insertItem.ExecuteNonQuery();
      if (faceCounts[item] > 0)
      {
        insertDetection.Parameters["$item"].Value = ItemId(item);
        insertDetection.Parameters["$count"].Value = faceCounts[item];
        insertDetection.Parameters["$detector"].Value = DetectFacesStageExecutor.DetectorModelId;
        insertDetection.Parameters["$embedding"].Value = DetectFacesStageExecutor.EmbeddingModelId;
        insertDetection.Parameters["$width"].Value = portrait ? 768 : 1024;
        insertDetection.Parameters["$height"].Value = portrait ? 1024 : 768;
        insertDetection.Parameters["$scale"].Value = PixelScale;
        insertDetection.Parameters["$now"].Value = Now;
        insertDetection.ExecuteNonQuery();
      }
    }

    transaction?.Commit();
    transaction?.Dispose();
    transaction = null;
    using var insertFace = Prepare(
        """
        INSERT INTO faces (ordinal, id, minnex_item_id, detection_source, state, box_x, box_y, box_w, box_h, picture_width, picture_height, pixel_scale, px, score, sharpness, yaw, detector_model, created_at, updated_at)
        VALUES ($ordinal, $id, $item, 'auto', 'current', $x, $y, $w, $h, 1024, 768, $scale, $px, $score, $sharpness, $yaw, $detector, $now, $now);
        """,
        "$ordinal", "$id", "$item", "$x", "$y", "$w", "$h", "$scale", "$px", "$score", "$sharpness", "$yaw", "$detector", "$now");
    using var insertEmbedding = Prepare(
        "INSERT INTO face_embeddings (face_ordinal, model, vector) VALUES ($ordinal, $model, $vector);",
        "$ordinal", "$model", "$vector");
    var vector = new byte[D];
    for (var face = 0; face < planted.FaceItem.Length; face++)
    {
      Step(insertFace, insertEmbedding);
      insertFace.Parameters["$ordinal"].Value = face + 1L;
      insertFace.Parameters["$id"].Value = FaceId(face);
      insertFace.Parameters["$item"].Value = ItemId(planted.FaceItem[face]);
      insertFace.Parameters["$x"].Value = (double)planted.Boxes[face * 4];
      insertFace.Parameters["$y"].Value = (double)planted.Boxes[(face * 4) + 1];
      insertFace.Parameters["$w"].Value = (double)planted.Boxes[(face * 4) + 2];
      insertFace.Parameters["$h"].Value = (double)planted.Boxes[(face * 4) + 3];
      insertFace.Parameters["$scale"].Value = PixelScale;
      insertFace.Parameters["$px"].Value = Math.Max(1, (int)Math.Round(planted.Px[face] * PixelScale));
      insertFace.Parameters["$score"].Value = (double)planted.Score[face];
      insertFace.Parameters["$sharpness"].Value = planted.Sharpness[face];
      insertFace.Parameters["$yaw"].Value = (double)planted.Yaw[face];
      insertFace.Parameters["$detector"].Value = DetectFacesStageExecutor.DetectorModelId;
      insertFace.Parameters["$now"].Value = Now;
      insertFace.ExecuteNonQuery();
      Buffer.BlockCopy(planted.Embeddings, face * D, vector, 0, D);
      insertEmbedding.Parameters["$ordinal"].Value = face + 1L;
      insertEmbedding.Parameters["$model"].Value = DetectFacesStageExecutor.EmbeddingModelId;
      insertEmbedding.Parameters["$vector"].Value = vector;
      insertEmbedding.ExecuteNonQuery();
    }

    transaction?.Commit();
    transaction?.Dispose();
  }

  private static float Gaussian(Random random)
  {
    var u1 = 1.0 - random.NextDouble();
    var u2 = random.NextDouble();
    return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
  }
}
