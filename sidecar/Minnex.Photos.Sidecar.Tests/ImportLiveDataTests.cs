using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The Incoming view's live data from the other features' tables: arrivals that follow the
/// sensitivity assessments, the digest's AI, place and face parts, and the pushed events.
/// </summary>
internal static class ImportLiveDataTests
{
  public static void Run()
  {
    ArrivalsFollowTheAssessmentsAndCarrySourceYearAndTown();
    TheDigestTakesTheFeaturesCountsOverTheJobsItems();
    RunningImportsPushArrivalsAndTheChangedDigestParts();
    PollsGetTheLastDigestWhileTheNextIsWorkedOut();
    Console.WriteLine("Import live data tests passed.");
  }

  private static void ArrivalsFollowTheAssessmentsAndCarrySourceYearAndTown()
  {
    using var library = new ImportProgressTests.IncomingLibrary();
    Seed(library);
    var service = Service(library);
    var arrivals = service.Arrivals(ImportProgressTests.JobId, 0)!["arrivals"]!.AsArray();
    Require(arrivals.Count == 1, $"Only the not-sensitive item arrives: b is out of sight and e shows a hidden person; got {arrivals.Count}.");
    var a = arrivals[0]!;
    Require(
        a["minnexItemId"]!.GetValue<string>() == "minnex_item_a" && a["source"]!.GetValue<string>() == "Canon EOS 5D" && a["town"]!.GetValue<string>() == "Oslo" && a["year"]!.GetValue<string>() == "2019",
        "An arrival names its device, its town and its year.");
    Require(a["pickScore"]!.GetValue<int>() == 55 && a["contentType"]!.GetValue<string>() == "photo", "An arrival carries the stored pick score and content type.");

    using var connection = Open(library);
    var readings = new SensitivityArrivalAssessments().Read(connection, new[] { "minnex_item_a", "minnex_item_b", "minnex_item_c", "minnex_item_d", "minnex_item_e" });
    Require(readings["minnex_item_d"].Shown, "An item whose check has not run yet arrives: the veil blurs it by the library's settings.");
    Require(!readings["minnex_item_b"].Shown && !readings["minnex_item_c"].Shown, "Items kept out of sight never arrive.");
    Require(!readings["minnex_item_e"].Shown && readings["minnex_item_e"].PickScore == 80, "A hidden person veils a not-sensitive item; the pick score stays within its range.");
    Require(readings["minnex_item_c"].ContentType == "screenshot" && readings["minnex_item_c"].PickScore == SensitivityArrivalAssessments.PickScoreWithoutReading, "Without a stored pick score the arrival counts 40.");

    library.Execute("UPDATE item_sensitivity SET out_of_sight = 0 WHERE minnex_item_id = 'minnex_item_b';");
    Require(service.Arrivals(ImportProgressTests.JobId, 0)!["arrivals"]!.AsArray().Count == 2, "A flagged item the library blurs instead of hiding arrives at the next read, for the veil to blur.");
  }

  private static void TheDigestTakesTheFeaturesCountsOverTheJobsItems()
  {
    using var library = new ImportProgressTests.IncomingLibrary();
    Seed(library);
    var digest = Service(library).Tallies(ImportProgressTests.JobId)!;
    Require(digest["analyzed"]!.GetValue<long>() == 3, "Three read items have an AI reading.");
    Require(digest["contentTypes"]!["photo"]!.GetValue<long>() == 1 && digest["contentTypes"]!["screenshot"] is null, "Counts per content type, only of photos that arrive: flagged b and c say nothing of what they show.");
    Require(digest["flagged"]!.GetValue<long>() == 2 && digest["blurred"]!.GetValue<long>() == 1 && digest["needsReview"]!.GetValue<long>() == 1, "Flagged at the current level: one blurred, one to review.");
    var keywords = digest["keywords"]!.AsArray();
    Require(keywords.Count == 2 && keywords.All(keyword => keyword!["count"]!.GetValue<long>() == 1), "Keywords are counted per item, and not of the blurred photo b.");
    Require(digest["placed"]!.GetValue<long>() == 1 && digest["placeCount"]!.GetValue<long>() == 1, "One arriving item has its own place; the blurred one and a context-only inferred place do not count.");
    Require(digest["places"]!.AsArray().Single()!["name"]!.GetValue<string>() == "Vika, Oslo" && digest["countries"]!.AsArray().Single()!["count"]!.GetValue<long>() == 1, "Places and countries.");
    Require(digest["placeDone"] is null, "A job without place naming has no place step to finish.");
    var towns = digest["years"]!["2019"]!["towns"]!.AsArray();
    Require(towns.Single()!["name"]!.GetValue<string>() == "Oslo" && towns.Single()!["count"]!.GetValue<long>() == 1, "Each year lists its towns, of the photos that arrive.");
    Require(digest["years"]!["2020"]!["towns"]!.AsArray().Count == 0, "A year without places has no towns.");
    Require(digest["facesRead"]!.GetValue<long>() == 1 && digest["facesByAge"]!["adult"]!.GetValue<long>() == 1, "Faces per age class.");
    var faces = digest["faces"]!;
    Require(
        faces["photosLooked"]!.GetValue<long>() == 3 && faces["photosWithFaces"]!.GetValue<long>() == 1 && faces["faces"]!.GetValue<long>() == 3 && faces["setAside"]!.GetValue<long>() == 1,
        "Photos looked at count the flagged ones too; photos with faces, faces and faces set aside only of the photos that arrive.");
    var recognized = faces["recognized"]!.AsArray();
    Require(recognized.Count == 1 && recognized[0]!["name"]!.GetValue<string>() == "Anna" && recognized[0]!["face"]!["minnexItemId"]!.GetValue<string>() == "minnex_item_a", "Named people are recognised in items that arrive; a hidden person is left out.");
    var groups = faces["groups"]!.AsArray();
    Require(groups.Count == 1 && groups[0]!["faces"]!.GetValue<long>() == 1 && faces["newGroupCount"]!.GetValue<long>() == 0, "An unknown group in one photo is not yet a new person.");

    // When sensitivity detection is off, flagged/blurred/needsReview counts stay at 0.
    library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'false', 'c2', '2026-09-29T12:01:00.000Z');");
    var digestOff = Service(library).Tallies(ImportProgressTests.JobId)!;
    Require(digestOff["flagged"]!.GetValue<long>() == 0 && digestOff["blurred"]!.GetValue<long>() == 0 && digestOff["needsReview"]!.GetValue<long>() == 0,
        "When sensitivity detection is off, the import digest reports no flagged items.");
  }

  private static void RunningImportsPushArrivalsAndTheChangedDigestParts()
  {
    using var library = new ImportProgressTests.IncomingLibrary();
    Seed(library);
    var now = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    var service = Service(library, () => now);
    using var events = new LibraryEvents();
    using var progress = new ImportProgressEvents(library.Path, service, events);
    progress.Tick();
    events.FlushPending();
    var first = events.Read(0, 100).Events;
    var arrivals = first.Single(e => e.Name == LibraryEventNames.Arrivals).Payload;
    Require(arrivals["arrivals"]!.AsArray().Single()!["town"]!.GetValue<string>() == "Oslo" && arrivals["newestSeq"]!.GetValue<long>() == 3, "The first look pushes the arrivals that show, with their town.");
    var tallies = first.Single(e => e.Name == LibraryEventNames.JobTallies).Payload;
    Require(tallies["found"]!.GetValue<long>() == 6 && tallies["faces"] is not null, "The first push carries the whole digest.");

    var cursor = events.Cursor;
    progress.Tick();
    events.FlushPending();
    Require(events.Read(cursor, 100).Events.Count == 0, "Nothing changed: nothing is pushed.");

    // d's preview is stored before its check has run: it is numbered and pushed at once.
    library.Execute("""
        INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
        VALUES ('minnex_item_d', 0, 'waiting_for_detector', 'p', 'not_enabled', 'not_installed', NULL, 0, '2026-09-29T12:00:00.000Z');
        INSERT INTO job_arrivals (job_id, seq, minnex_item_id, arrived_at) VALUES ('job_incoming', 4, 'minnex_item_d', '2026-09-29T12:00:02.000Z');
        """);
    now = now.AddSeconds(1);
    progress.Tick();
    events.FlushPending();
    var later = events.Read(cursor, 100).Events;
    var pushed = later.Single(e => e.Name == LibraryEventNames.Arrivals).Payload["arrivals"]!.AsArray().Single()!;
    Require(pushed["seq"]!.GetValue<long>() == 4 && pushed["minnexItemId"]!.GetValue<string>() == "minnex_item_d", "An item whose preview is stored is pushed as the next arrival before its check has run.");
    var changed = later.Single(e => e.Name == LibraryEventNames.JobTallies).Payload;
    Require(changed["arrivalSeq"]!.GetValue<long>() == 4 && changed["found"] is null, "Tallies push only the parts that changed.");

    // Paused, then resumed: the import itself has ended, and its rerun goes on with it.
    library.Execute("UPDATE jobs SET state = 'cancelled' WHERE id = 'job_incoming';");
    now = now.AddSeconds(1);
    progress.Tick();
    events.FlushPending();
    library.Execute("""
        INSERT INTO jobs (id, type, name, state, enabled_stages, resolved_dag, parallelism_config, source_job_id, rerun_scope, created_at)
        VALUES ('job_resumed', 'rerun', 'Resume', 'running', '[]', '{}', '{}', 'job_incoming', 'pending', '2026-09-29T12:00:03.000Z');
        INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
        VALUES ('minnex_item_f', 1, NULL, 'p', 'not_enabled', 'not_installed', 'not_sensitive', 0, '2026-09-29T12:00:00.000Z');
        INSERT INTO job_arrivals (job_id, seq, minnex_item_id, arrived_at) VALUES ('job_incoming', 5, 'minnex_item_f', '2026-09-29T12:00:04.000Z');
        """);
    cursor = events.Cursor;
    now = now.AddSeconds(1);
    progress.Tick();
    events.FlushPending();
    var resumed = events.Read(cursor, 100).Events.Where(e => e.Name == LibraryEventNames.Arrivals).Select(e => e.Payload).ToArray();
    Require(
        resumed.Length == 1 && resumed[0]["jobId"]!.GetValue<string>() == "job_incoming" && resumed[0]["newestSeq"]!.GetValue<long>() == 5 && resumed[0]["arrivals"]!.AsArray().Last()!["minnexItemId"]!.GetValue<string>() == "minnex_item_f",
        "A paused import that was resumed keeps pushing its arrivals while its rerun runs.");
  }

  private static void PollsGetTheLastDigestWhileTheNextIsWorkedOut()
  {
    using var library = new ImportProgressTests.IncomingLibrary();
    var now = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    var service = new ImportDigestService(library.Path, utcNow: () => now, refreshInBackground: true);
    var first = service.Tallies(ImportProgressTests.JobId)!;
    Require(first["computing"]?.GetValue<bool>() == true, "The first uncached read returns a fast header while computing in the background.");
    var initialDeadline = DateTime.UtcNow.AddSeconds(10);
    JsonObject? initial = first;
    while ((initial?["computing"]?.GetValue<bool>() != false || initial["read"]?.GetValue<long>() != 5) && DateTime.UtcNow < initialDeadline)
    {
      Thread.Sleep(20);
      initial = service.Tallies(ImportProgressTests.JobId);
    }
    Require(initial?["read"]?.GetValue<long>() == 5 && initial["computing"]?.GetValue<bool>() == false, "The first background refresh works the digest out.");
    var stateBefore = service.Tallies(ImportProgressTests.JobId)!["jobState"]!.GetValue<string>();
    library.Execute($"UPDATE jobs SET state = 'paused' WHERE id = '{ImportProgressTests.JobId}';");
    Require(service.Tallies(ImportProgressTests.JobId)!["jobState"]!.GetValue<string>() == "paused", "A paused import says so at the next read, before its digest is worked out again.");
    library.Execute($"UPDATE jobs SET state = '{stateBefore}' WHERE id = '{ImportProgressTests.JobId}';");
    Require(service.Tallies(ImportProgressTests.JobId)!["jobState"]!.GetValue<string>() == stateBefore, "A resumed import says it runs at the next read.");
    library.Execute($"UPDATE job_subtask_items SET state = 'completed' WHERE id = 'subtask_metadata_extraction_{ImportProgressTests.JobId}:4';");
    now = now.AddSeconds(4);
    Require(service.Tallies(ImportProgressTests.JobId)!["read"]!.GetValue<long>() == 5, "A stale digest is served at once while the next one is worked out.");
    var deadline = DateTime.UtcNow.AddSeconds(10);
    long read;
    do
    {
      Thread.Sleep(20);
      read = service.Tallies(ImportProgressTests.JobId)!["read"]!.GetValue<long>();
    }
    while (read != 6 && DateTime.UtcNow < deadline);
    Require(read == 6, "A later read gets the digest that was worked out behind the stale one.");
  }

  private static readonly ImageReadingVocabularies Vocabularies = new(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => null);

  private static ImportDigestService Service(ImportProgressTests.IncomingLibrary library, Func<DateTimeOffset>? utcNow = null)
  {
    var assessments = new SensitivityArrivalAssessments();
    return new ImportDigestService(
        library.Path,
        new IImportDigestPart[] { new AiImportDigestPart(Vocabularies), new PlacesImportDigestPart(), new FacesImportDigestPart(assessments) },
        assessments,
        () => "http://127.0.0.1:1",
        utcNow);
  }

  private static SqliteConnection Open(ImportProgressTests.IncomingLibrary library)
  {
    var connection = new SqliteConnection($"Data Source={library.Path}");
    connection.Open();
    return connection;
  }

  /// <summary>
  /// a: not sensitive, a photo with two keywords, placed in Oslo, with Anna's face, an unknown face
  /// and a face set aside; b: blurred and, as flagged photos are hidden, out of sight, placed in Oslo,
  /// no faces; c: needs review and out of sight, a screenshot with
  /// a hidden person's face; d: not assessed, a context-only inferred place; e (not read in the
  /// job): not sensitive, with a hidden person in it.
  /// </summary>
  private static void Seed(ImportProgressTests.IncomingLibrary library)
  {
    string Assessed(string key, string state, int outOfSight = 0) =>
        $"('minnex_item_{key}', 1, NULL, 'p', 'faces', 'not_installed', '{state}', {outOfSight}, '2026-09-29T12:00:00.000Z')";
    library.Execute($"""
        INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES
          ('sensitive.enabled', 'true', 'c', '2026-09-29T12:00:00.000Z');
        INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at) VALUES
          {Assessed("a", "not_sensitive")}, {Assessed("b", "blurred", 1)}, {Assessed("c", "needs_review", 1)}, {Assessed("e", "not_sensitive")};
        INSERT INTO pick_scores (minnex_item_id, pick_score, sensitive_penalty, scored_at) VALUES
          ('minnex_item_a', 55.4, 0, '2026-09-29T12:00:00.000Z'), ('minnex_item_e', 92, 0, '2026-09-29T12:00:00.000Z');
        INSERT INTO places (id, level, kind, label, name, parent_id, local, town, county, country, country_code, updated_at) VALUES
          ('no:local:vika', 'local', 'named', 'Vika', 'Vika, Oslo', NULL, 'Vika', 'Oslo', 'Oslo', 'Norway', 'NO', '2026-09-29T12:00:00.000Z'),
          ('no:local:far', 'local', 'named', 'Far', 'Far', NULL, 'Far', NULL, NULL, 'Norway', 'NO', '2026-09-29T12:00:00.000Z');
        INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, inputs, stage_version, derived_by, derived_at) VALUES
          ('minnex_item_a', 59.9, 10.7, 'gps', 1, 0, 'no:local:vika', '{"{"}{"}"}', 1, 'name_places', '2026-09-29T12:00:00.000Z'),
          ('minnex_item_b', 59.9, 10.7, 'gps', 1, 0, 'no:local:vika', '{"{"}{"}"}', 1, 'name_places', '2026-09-29T12:00:00.000Z'),
          ('minnex_item_d', 60.0, 10.0, 'nearby', 0, 1, 'no:local:far', '{"{"}{"}"}', 1, 'place_in_time', '2026-09-29T12:00:00.000Z');
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES
          ('person_anna', 'Anna', 0, 'active', 'user', '2026-09-29T12:00:00.000Z', '2026-09-29T12:00:00.000Z'),
          ('person_hidden', 'Hidden', 1, 'active', 'user', '2026-09-29T12:00:00.000Z', '2026-09-29T12:00:00.000Z');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('minnex_item_a', 'person_anna', 1), ('minnex_item_e', 'person_hidden', 1);
        INSERT INTO face_detections (minnex_item_id, state, face_count, detected_at) VALUES
          ('minnex_item_a', 'detected', 3, '2026-09-29T12:00:00.000Z'), ('minnex_item_b', 'no_faces', 0, '2026-09-29T12:00:00.000Z'), ('minnex_item_c', 'detected', 1, '2026-09-29T12:00:00.000Z');
        INSERT INTO faces (id, minnex_item_id, detection_source, state, box_x, box_y, box_w, box_h, picture_width, picture_height, px, score, yaw, detector_model, created_at, updated_at) VALUES
          ('face_anna', 'minnex_item_a', 'auto', 'current', 0.3, 0.4, 0.1, 0.2, 1024, 768, 80, 0.9, 0.1, 'm', '2026-09-29T12:00:00.000Z', '2026-09-29T12:00:00.000Z'),
          ('face_unknown', 'minnex_item_a', 'auto', 'current', 0.6, 0.4, 0.1, 0.2, 1024, 768, 60, 0.9, 0.1, 'm', '2026-09-29T12:00:00.000Z', '2026-09-29T12:00:00.000Z'),
          ('face_hidden', 'minnex_item_c', 'auto', 'current', 0.5, 0.5, 0.1, 0.2, 1024, 768, 60, 0.9, 0.1, 'm', '2026-09-29T12:00:00.000Z', '2026-09-29T12:00:00.000Z'),
          ('face_stranger', 'minnex_item_a', 'auto', 'current', 0.2, 0.5, 0.1, 0.2, 1024, 768, 60, 0.9, 0.1, 'm', '2026-09-29T12:00:00.000Z', '2026-09-29T12:00:00.000Z');
        INSERT INTO face_people (face_id, owner_person_id, owner_by, suggestion_person_id, stranger_score, group_face_id, updated_at) VALUES
          ('face_anna', 'person_anna', 'user', NULL, NULL, NULL, '2026-09-29T12:00:00.000Z'),
          ('face_unknown', NULL, NULL, NULL, NULL, 'face_unknown', '2026-09-29T12:00:00.000Z'),
          ('face_hidden', 'person_hidden', 'user', NULL, NULL, NULL, '2026-09-29T12:00:00.000Z'),
          ('face_stranger', NULL, NULL, NULL, 0.8, NULL, '2026-09-29T12:00:00.000Z');
        INSERT INTO face_attributes (face_id, model, expression, expression_p, age, age_p, eyewear, eyewear_p, read_at) VALUES
          ('face_anna', 'm', 'smile', 0.9, 'adult', 0.8, 'none', 0.9, '2026-09-29T12:00:00.000Z');
        """);

    using var connection = Open(library);
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, statistics_id, keywords, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
        VALUES ($id, 'm', 'v', 'p', $statistics, $keywords, $type, 0.9, 0.5, '{}', 'r', 1, '2026-09-29T12:00:00.000Z');
        """;
    void Reading(string key, string type, params int[] concepts)
    {
      command.Parameters.Clear();
      command.Parameters.AddWithValue("$id", "minnex_item_" + key);
      command.Parameters.AddWithValue("$type", type);
      command.Parameters.AddWithValue("$statistics", concepts.Length == 0 ? DBNull.Value : "s");
      command.Parameters.AddWithValue("$keywords", concepts.Length == 0
          ? DBNull.Value
          : ImageReadingCodec.EncodeKeywords(concepts.Select(index => new KeywordReading(Vocabularies.Concept(index).Group, Vocabularies.Concept(index).Id, 0.5, 2)).ToArray(), Vocabularies));
      command.ExecuteNonQuery();
    }

    Reading("a", "photo", 0, 1);
    Reading("b", "photo", 0);
    Reading("c", "screenshot");
    Reading("e", "photo");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
