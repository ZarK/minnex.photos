using System.Text.Json;
using Minnex.Photos.Sidecar;
using static ReadingsTestSupport;

/// <summary>
/// Pick scores and representatives. The reference cases are 40 ordered lists with their items' pick
/// scores and picks, made by the reference functions over random readings, states, lightness,
/// people, videos, near-duplicate groups and veils.
/// </summary>
internal static class PickScoreTests
{
  public static void Run(string repoRoot)
  {
    ScoreRules();
    FavoriteExpressionAndSignalReadRules();
    AgreesWithTheReference(repoRoot);
    RepresentativeRules();
  }

  private static void ScoreRules()
  {
    Check(PickScores.Of(new PickScoreInputs(null, null, null, null, null, 0, false)) == 40, "Without readings the score starts at 40.");
    Check(PickScores.Of(new PickScoreInputs(80, 50, "photo", SensitiveState.NotSensitive, null, 0, false)) == 55, "0.5 × appeal + 0.3 × sharpness.");
    Check(PickScores.Of(new PickScoreInputs(80, 50, "screenshot", SensitiveState.NotSensitive, null, 0, false)) == -5, "A content type other than photo costs 60.");
    foreach (var state in new[] { SensitiveState.Blurred, SensitiveState.NeedsReview })
    {
      Check(PickScores.Of(new PickScoreInputs(80, 50, "photo", state, null, 0, false)) == -945, $"{state} costs 1000.");
    }

    Check(PickScores.Of(new PickScoreInputs(80, 50, "photo", SensitiveState.NotSensitive, null, 0, false)) == 55, "An item marked Not sensitive is an ordinary candidate.");
    Check(PickScores.Of(new PickScoreInputs(null, null, "photo", SensitiveState.NotSensitive, null, 0, false)) == 40, "Without percentiles the score starts at 40.");
    Check(PickScores.Of(new PickScoreInputs(null, null, "photo", SensitiveState.Blurred, null, 0, false)) == -960, "A Blurred item without percentiles (an override before the first snapshot) still costs 1000.");
    Check(PickScores.Of(new PickScoreInputs(null, null, "screenshot", SensitiveState.NotSensitive, null, 0, false)) == -20, "A known content type other than photo costs 60 also without percentiles.");
    Check(PickScores.Of(new PickScoreInputs(90, null, "photo", SensitiveState.NotSensitive, null, 0, false)) == 45, "A missing sharpness counts as the lowest.");
    Check(PickScores.Of(new PickScoreInputs(null, null, null, null, 25, 0, false)) == 48 && PickScores.Of(new PickScoreInputs(null, null, null, null, 72, 0, false)) == 48, "Lightness 25 to 72 inclusive adds 8.");
    Check(PickScores.Of(new PickScoreInputs(null, null, null, null, 24.9, 0, false)) == 32 && PickScores.Of(new PickScoreInputs(null, null, null, null, 72.1, 0, false)) == 32, "Other lightness costs 8.");
    Check(PickScores.Of(new PickScoreInputs(null, null, null, null, double.NaN, 0, false)) == 40, "An unknown lightness counts neither way.");
    Check(PickScores.Of(new PickScoreInputs(null, null, null, null, null, 1, false)) == 52, "One named person adds 8 + 4.");
    Check(PickScores.Of(new PickScoreInputs(null, null, null, null, null, 3, false)) == 60 && PickScores.Of(new PickScoreInputs(null, null, null, null, null, 7, false)) == 60, "At most three people count.");
    Check(PickScores.Of(new PickScoreInputs(null, null, null, null, null, 0, true)) == 36, "A video costs 4.");
  }

  private static void FavoriteExpressionAndSignalReadRules()
  {
    var plain = PickScores.Of(new PickScoreInputs(80, 50, "photo", SensitiveState.NotSensitive, 50, 1, false));
    var fav = PickScores.Of(new PickScoreInputs(80, 50, "photo", SensitiveState.NotSensitive, 50, 1, false, IsFavorite: true));
    var blinking = PickScores.Of(new PickScoreInputs(80, 50, "photo", SensitiveState.NotSensitive, 50, 1, false, IsFavorite: false, FaceExpressionAdjustment: -18));
    Check(fav > plain, "A user favorite outscores an otherwise identical non-favorite photo.");
    Check(blinking < plain, "Closed eyes / bad main-face expression penalizes pick score.");

    using var db = FingerprintRepositoryTestSupport.CreateDatabase();
    var good = LibraryTestRecords.AddFile(db.Path, "job_pick", Path.Combine(db.Root, "Pick"), "good.jpg", key: "pick_good");
    var blink = LibraryTestRecords.AddFile(db.Path, "job_pick", Path.Combine(db.Root, "Pick"), "blink.jpg", key: "pick_blink");
    ThumbnailTestSupport.Execute(db.Path, $$"""
        INSERT INTO color_profiles (
            minnex_item_id, algorithm_version, source_revision_id, source_artifact_id, dominant,
            dominant_l, dominant_a, dominant_b, family, category, shade, hue_segment, temperature,
            kelvin, saturation, brightness, contrast, dynamic_range, colorfulness, variety,
            black_and_white, tone_key, tile_color, profile, analyzed_at)
        VALUES (
            '{{good.MinnexItemId}}', 1, '{{good.RevisionId}}', 'art_1', '#6080a0',
            52.0, 0.0, -10.0, 'blue', 'cool', 'mid', 'blue', 'cool',
            6500, 40, 52, 50, 0.8, 45, 'balanced',
            0, 'mid', '#6080a0', jsonb('{}'), '2026-06-01T12:00:00.000Z');
        INSERT INTO persons (id, name, state, kind, hidden, created_by, created_at, updated_at)
        VALUES ('p_anna', 'Anna', 'active', NULL, 0, 'user', '2026-06-01T12:00:00.000Z', '2026-06-01T12:00:00.000Z'),
               ('p_hidden', 'Hidden', 'active', NULL, 1, 'user', '2026-06-01T12:00:00.000Z', '2026-06-01T12:00:00.000Z');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES
          ('{{good.MinnexItemId}}', 'p_anna', 1),
          ('{{good.MinnexItemId}}', 'p_hidden', 1);
        INSERT INTO item_favorite_intent (minnex_item_id, change_id)
        VALUES ('{{good.MinnexItemId}}', 'chg_fav_1');
        INSERT INTO faces (id, minnex_item_id, revision_id, detection_source, kind, state, box_x, box_y, box_w, box_h, picture_width, picture_height, px, pixel_scale, score, yaw, sharpness, detector_model, created_at, updated_at)
        VALUES ('f_blink', '{{blink.MinnexItemId}}', '{{blink.RevisionId}}', 'auto', 'person', 'current', 0.5, 0.5, 0.25, 0.25, 1280, 960, 220, 1.0, 0.99, 0.05, 80, 'scrfd', '2026-06-01T12:00:00.000Z', '2026-06-01T12:00:00.000Z');
        INSERT INTO face_expressions (face_id, model, state, blink_left, blink_right, smile, sideways, up, turn, tilt, read_at)
        VALUES ('f_blink', 'tddfa', 'read', 85, 90, 5, 0, 0, 0, 0, '2026-06-01T12:00:00.000Z');
        """);

    using var conn = PipelineSqlite.OpenRead(db.Path);
    var signals = new CopiesAiItemSignals().Read(conn, null, [good.MinnexItemId, blink.MinnexItemId]);
    Check(signals[good.MinnexItemId].Lightness is > 51.9 and < 52.1, "CopiesAiItemSignals.Read reads color_profiles.brightness.");
    Check(signals[good.MinnexItemId].NamedPeople == 1, "CopiesAiItemSignals.Read counts visible non-hidden named people only.");
    Check(signals[good.MinnexItemId].IsFavorite, "CopiesAiItemSignals.Read reads item_favorite_intent.");
    Check(signals[blink.MinnexItemId].FaceExpressionAdjustment < 0, "CopiesAiItemSignals.Read penalizes closed-eye main faces.");

    // Favoriting a photo queues pick_scores and cover/representative derivations so stack, pet, and map covers refresh.
    var favPlan = IntentDerivationPlan.Default.For(IntentWriteKind.Favorite);
    Check(favPlan.Contains("pick_scores", StringComparer.Ordinal) && favPlan.Contains("covers", StringComparer.Ordinal) && favPlan.Contains("representatives", StringComparer.Ordinal),
        $"Favorite intent must queue pick_scores, covers, and representatives: [{string.Join(", ", favPlan)}].");

    // PickScoreDerivation.RequestStale queues a one-time pick_scores_refresh (ScoreItems -> DetectStacks -> FindStackLevels)
    // across multiple keyset-paginated batches (reader closed before each Save) and skips once current.
    var extra = LibraryTestRecords.AddFile(db.Path, "job_pick", Path.Combine(db.Root, "Pick"), "extra.jpg", key: "pick_extra");
    ThumbnailTestSupport.Execute(db.Path, $"""
        INSERT INTO pick_scores (minnex_item_id, pick_score, sensitive_penalty, scored_at)
        VALUES
          ('{good.MinnexItemId}', 40.0, 0, '2026-06-01T12:00:00.000Z'),
          ('{blink.MinnexItemId}', 80.0, 0, '2026-06-01T12:00:00.000Z'),
          ('{extra.MinnexItemId}', 50.0, 0, '2026-06-01T12:00:00.000Z');
        """);
    (long Rows, List<string> Ids) ReadPickRequests()
    {
      using var c = PipelineSqlite.OpenRead(db.Path);
      using var cmd = c.CreateCommand();
      cmd.CommandText = "SELECT minnex_item_ids FROM engine_requests WHERE derivation = $d ORDER BY request_id;";
      cmd.Parameters.AddWithValue("$d", EngineDerivationRequests.PickScoresRefresh);
      var rows = 0L;
      var ids = new List<string>();
      using var reader = cmd.ExecuteReader();
      while (reader.Read())
      {
        rows++;
        foreach (var entry in JsonDocument.Parse(reader.GetString(0)).RootElement.EnumerateArray())
        {
          ids.Add(entry.GetString()!);
        }
      }

      return (rows, ids);
    }

    var derivations = new EngineDerivationRequests(db.Path);
    PickScoreDerivation.RequestStale(db.Path, derivations, batchSize: 2);
    var firstQueued = ReadPickRequests();
    Check(firstQueued.Rows == 2 && firstQueued.Ids.Count == 3
            && firstQueued.Ids.Contains(good.MinnexItemId)
            && firstQueued.Ids.Contains(blink.MinnexItemId)
            && firstQueued.Ids.Contains(extra.MinnexItemId),
        $"Expected 2 batched pick_scores_refresh requests covering all 3 active items, got rows={firstQueued.Rows}, ids={firstQueued.Ids.Count}.");
    PickScoreDerivation.RequestStale(db.Path, derivations, batchSize: 2);
    var secondQueued = ReadPickRequests();
    Check(secondQueued.Rows == 2, $"Expected idempotent skip once formula version is current, got {secondQueued.Rows}.");
    var refreshRoute = IntentDerivationRoutes.For(EngineDerivationRequests.PickScoresRefresh);
    Check(refreshRoute is not null && refreshRoute.StageIds.Select(s => s.Value).SequenceEqual(["score_items", "detect_stacks", "find_stack_levels"]),
        "pick_scores_refresh must run score_items followed by detect_stacks and find_stack_levels so stack covers update.");

    // PlaceChangeSink notifies MapPointIndex when AI stages update pick_scores so cluster representatives refresh live.
    ThumbnailTestSupport.Execute(db.Path, $"""
        INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, inputs, stage_version, derived_by, derived_at)
        VALUES
          ('{good.MinnexItemId}', 59.91, 10.75, 'gps', 1, 0, NULL, 'x', 1, 'name_places', '2026-06-01T12:00:00.000Z'),
          ('{blink.MinnexItemId}', 59.91, 10.75, 'gps', 1, 0, NULL, 'x', 1, 'name_places', '2026-06-01T12:00:00.000Z');
        """);
    var mapIndex = new MapPointIndex(db.Path);
    var beforeSnap = mapIndex.Current();
    var beforeScores = beforeSnap.PickScores.ToArray();
    Check(beforeScores.Contains(40.0f) && beforeScores.Contains(80.0f),
        $"Initial map snapshot reflects stored pick scores 40 and 80 (got [{string.Join(", ", beforeScores)}]).");
    ThumbnailTestSupport.Execute(db.Path, $"UPDATE pick_scores SET pick_score = 95.0 WHERE minnex_item_id = '{good.MinnexItemId}';");
    var sink = new PlaceChangeSink(mapIndex, () => null);
    sink.Publish(new LibraryChange([good.MinnexItemId], LibraryChangeCause.Import));
    var afterSnap = mapIndex.Current();
    var afterScores = afterSnap.PickScores.ToArray();
    Check(afterScores.Contains(95.0f) && !afterScores.Contains(40.0f),
        $"Publishing updated pick_scores through PlaceChangeSink patches MapPointIndex pick scores live (got [{string.Join(", ", afterScores)}]).");

    // WholeLibrary Reset during an in-flight Build must never publish the stale pre-reset snapshot.
    var resetFired = false;
    MapPointIndex? racingIndex = null;
    PlaceChangeSink? racingSink = null;
    racingIndex = new MapPointIndex(db.Path, () =>
    {
      if (resetFired)
      {
        return;
      }

      resetFired = true;
      ThumbnailTestSupport.Execute(db.Path, $"UPDATE pick_scores SET pick_score = 99.0 WHERE minnex_item_id = '{good.MinnexItemId}';");
      racingSink!.Publish(new LibraryChange([], LibraryChangeCause.Import, WholeLibrary: true));
    });
    racingSink = new PlaceChangeSink(racingIndex, () => null);
    var racingSnap = racingIndex.Current();
    var racingScores = racingSnap.PickScores.ToArray();
    Check(resetFired && racingScores.Contains(99.0f) && !racingScores.Contains(95.0f),
        $"WholeLibrary Reset during an in-flight MapPointIndex build must discard the stale snapshot and load 99.0 (got [{string.Join(", ", racingScores)}]).");

    // Warm-cache path (held != null): WholeLibrary Reset during a slow patch exceeding PatchWait must not return stale held scores.
    using var allowStalePatchToFinish = new ManualResetEventSlim(false);
    var warmPatchEntered = 0;
    MapPointIndex? warmIndex = null;
    PlaceChangeSink? warmSink = null;
    warmIndex = new MapPointIndex(db.Path, () =>
    {
      if (Interlocked.Increment(ref warmPatchEntered) != 2)
      {
        return;
      }

      ThumbnailTestSupport.Execute(db.Path, $"UPDATE pick_scores SET pick_score = 105.0 WHERE minnex_item_id = '{good.MinnexItemId}';");
      warmSink!.Publish(new LibraryChange([], LibraryChangeCause.Import, WholeLibrary: true));
      allowStalePatchToFinish.Wait(TimeSpan.FromSeconds(5));
    }, patchWait: TimeSpan.FromMilliseconds(20));
    warmSink = new PlaceChangeSink(warmIndex, () => null);
    var warmInitial = warmIndex.Current().PickScores.ToArray();
    Check(warmInitial.Contains(99.0f), $"Warm cache should start at 99.0 (got [{string.Join(", ", warmInitial)}]).");
    warmSink.Publish(new LibraryChange([good.MinnexItemId], LibraryChangeCause.Import));
    var warmAfterReset = warmIndex.Current().PickScores.ToArray();
    Check(warmAfterReset.Contains(105.0f) && !warmAfterReset.Contains(99.0f),
        $"WholeLibrary Reset while Current() waits on a slow patch must not fall back to stale held snapshot 99.0 (got [{string.Join(", ", warmAfterReset)}]).");
    allowStalePatchToFinish.Set();
    var warmFinal = warmIndex.Current().PickScores.ToArray();
    Check(warmFinal.Contains(105.0f) && !warmFinal.Contains(99.0f),
        $"Completing the superseded patch after Reset must never overwrite the fresh 105.0 snapshot (got [{string.Join(", ", warmFinal)}]).");
  }

  private static void AgreesWithTheReference(string repoRoot)
  {
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "expected", "image-readings", "pick-reference.json")));
    var lists = 0;
    var scored = 0;
    foreach (var list in document.RootElement.EnumerateArray())
    {
      var candidates = new List<PickCandidate>();
      foreach (var item in list.GetProperty("items").EnumerateArray())
      {
        var inputs = new PickScoreInputs(
                (int?)NullableLong(item, "appeal"),
                (int?)NullableLong(item, "sharp"),
                item.GetProperty("type").ValueKind == JsonValueKind.Null ? null : item.GetProperty("type").GetString(),
                item.GetProperty("state").ValueKind == JsonValueKind.Null ? null : StateOf(item.GetProperty("state").GetString()!),
                item.GetProperty("lum").ValueKind == JsonValueKind.Null ? null : item.GetProperty("lum").GetDouble(),
                item.GetProperty("people").GetInt32(),
                item.GetProperty("video").GetBoolean());
        var score = PickScores.Of(inputs);
        CheckClose(score, item.GetProperty("score").GetDouble(), 1e-9, $"Pick score of {item.GetProperty("id").GetString()} must agree.");
        scored++;
        candidates.Add(new PickCandidate(item.GetProperty("id").GetString()!, score, NullableLong(item, "dup"), item.GetProperty("veiled").GetBoolean(), Assessed: true));
      }

      var picks = Representatives.Of(candidates, list.GetProperty("n").GetInt32()).Select(pick => pick.MinnexItemId).ToArray();
      var expected = list.GetProperty("picks").EnumerateArray().Select(pick => pick.GetString()).ToArray();
      Check(picks.SequenceEqual(expected), $"List {lists}: representatives must be [{string.Join(", ", expected)}]; got [{string.Join(", ", picks)}].");
      lists++;
    }

    Check(lists == 40 && scored > 500, $"Every reference list must be checked; got {lists} lists and {scored} items.");
  }

  private static void RepresentativeRules()
  {
    static PickCandidate Item(string id, double score, long? group = null, bool veiled = false, bool assessed = true) => new(id, score, group, veiled, assessed);

    Check(Representatives.Of([Item("a", 1), Item("b", 2)], 0).Count == 0, "No picks for n = 0.");
    var few = Representatives.Of([Item("a", 1), Item("b", 90, veiled: true), Item("c", 2), Item("d", 99, assessed: false)], 3);
    Check(few.Select(pick => pick.MinnexItemId).SequenceEqual(["a", "c"]), "Veiled and unassessed items are left out; a short list is returned whole, in order.");

    // Stretches of 10 items in 3 picks: [0,3), [3,6), [6,10).
    var list = Enumerable.Range(0, 10).Select(index => Item($"i{index}", index % 3 == 1 ? 50 : 10)).ToList();
    Check(Representatives.Of(list, 3).Select(pick => pick.MinnexItemId).SequenceEqual(["i1", "i4", "i7"]), "The best of each equal stretch.");
    var ties = Enumerable.Range(0, 6).Select(index => Item($"t{index}", 5)).ToList();
    Check(Representatives.Of(ties, 2).Select(pick => pick.MinnexItemId).SequenceEqual(["t0", "t3"]), "On a tie the earlier item wins.");

    var groups = new List<PickCandidate> { Item("a", 80, group: 7), Item("b", 10), Item("c", 60, group: 7), Item("d", 31) };
    Check(Representatives.Of(groups, 2).Select(pick => pick.MinnexItemId).SequenceEqual(["a", "d"]), "A second member of a picked near-duplicate group loses 30 (60 − 30 < 31).");
    groups[3] = Item("d", 29);
    Check(Representatives.Of(groups, 2).Select(pick => pick.MinnexItemId).SequenceEqual(["a", "c"]), "It is picked when it still outscores the rest of its stretch (60 − 30 > 29).");

    var sensitive = new List<PickCandidate> { Item("s", -945), Item("o", 12), Item("x", -960), Item("y", -950) };
    Check(Representatives.Of(sensitive, 2).Select(pick => pick.MinnexItemId).SequenceEqual(["o", "y"]), "A blurred item is picked only when its whole stretch is penalised.");
  }

  private static long? NullableLong(JsonElement item, string name) => item.GetProperty(name).ValueKind == JsonValueKind.Null ? null : item.GetProperty(name).GetInt64();

  private static SensitiveState StateOf(string id) => id switch
  {
    "not" or "revealed" => SensitiveState.NotSensitive,
    "blurred" or "hidden" => SensitiveState.Blurred,
    "review" => SensitiveState.NeedsReview,
    _ => throw new ArgumentException(id),
  };
}
