using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

/// <summary>
/// The reads that are made in parts so that none lasts for seconds during an import give what one statement over all
/// their ids gives: the import digest's parts and the file copies of a copies sweep.
/// </summary>
internal static class ReadsInPartsTests
{
  private const string JobId = "job_reads_in_parts";
  private const string At = "2026-09-29T12:00:00.000Z";
  private const int Photos = 25;

  private static readonly ImageReadingVocabularies Vocabularies = new(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => null);

  public static void Run()
  {
    TheDigestPartsGiveTheSameInPartsAsInOneRead();
    TheFileCopiesOfASweepAreTheSameInPartsAsInOneRead();
    TheItemsOfTheLibraryAreTheSameInRangesAsInOneRead();
    Console.WriteLine("Reads in parts tests passed.");
  }

  private static void TheDigestPartsGiveTheSameInPartsAsInOneRead()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var connection = Open(database.Path);
    var ids = Fill(connection);
    // Two ids the job knows are one minnex item now, and one photo never reaches the Incoming view.
    var items = ids.Select(id => new ImportDigestItem("discovered_" + id, "file_copy_" + id, "revision_" + id, id, "2019", true)).ToArray();
    var never = new HashSet<string>(StringComparer.Ordinal) { ids[4] };
    string Digest(int idsPerRead, IReadOnlyList<ImportDigestItem> of)
    {
      var digest = new JsonObject { ["years"] = new JsonObject { ["2019"] = new JsonObject() } };
      var context = new ImportDigestContext(connection, JobId, of, digest, never, idsPerRead);
      foreach (var part in new IImportDigestPart[] { new AiImportDigestPart(Vocabularies), new PlacesImportDigestPart(), new FacesImportDigestPart(null), new WeatherImportDigestPart() })
      {
        part.Fill(context, CancellationToken.None);
      }

      return digest.ToJsonString();
    }

    var whole = Digest(int.MaxValue, items);
    var node = JsonNode.Parse(whole)!;
    Require(node["analyzed"]!.GetValue<long>() > 0 && node["placed"]!.GetValue<long>() > 0 && node["facesRead"]!.GetValue<long>() > 0
        && node["weather"]!["done"]!.GetValue<long>() > 0 && node["faces"]!["photosLooked"]!.GetValue<long>() > 0,
        $"The made-up library gives every part something to count; got {whole}.");
    foreach (var idsPerRead in new[] { 1, 3, 7, Photos, ImportDigestItems.IdsPerRead })
    {
      var inParts = Digest(idsPerRead, items);
      Require(inParts == whole, $"With {idsPerRead} minnex items per statement the digest is the digest of one statement over all; got {inParts} and {whole}.");
    }

    // Photo 8 is deleted and photo 1 is photo 0 now: the ids that never arrive are the same in parts.
    static string Text(HashSet<string> set) => string.Join(",", set.OrderBy(id => id, StringComparer.Ordinal));
    var neverWhole = ImportDigestItems.NeverArriving(connection, ids, int.MaxValue);
    Require(neverWhole.Contains(ids[8]) && !neverWhole.Contains(ids[0]), $"The deleted photo never arrives; got {Text(neverWhole)}.");
    foreach (var idsPerRead in new[] { 1, 3, Photos })
    {
      Require(Text(ImportDigestItems.NeverArriving(connection, ids, idsPerRead)) == Text(neverWhole), $"With {idsPerRead} minnex items per statement the photos that never arrive are those of one statement.");
    }

    Require(Digest(3, Array.Empty<ImportDigestItem>()) == Digest(int.MaxValue, Array.Empty<ImportDigestItem>()), "An import with no items gives the same digest in parts.");
  }

  private static void TheFileCopiesOfASweepAreTheSameInPartsAsInOneRead()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var connection = Open(database.Path);
    var ids = Fill(connection).Select(id => "file_copy_" + id).Append("file_copy_unknown").ToArray();
    static string Text(Dictionary<string, SweepFile> files) =>
        string.Join("\n", files.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
    var whole = CopySweepStore.ReadFiles(connection, ids, filesPerRead: int.MaxValue);
    Require(whole.Count == Photos && whole.Values.Any(file => file.Dhash is not null) && whole.Values.Any(file => file.ContentHash is not null) && whole.Values.Any(file => file.Damaged),
        $"The made-up library gives file copies with and without hashes; got {Text(whole)}.");
    foreach (var filesPerRead in new[] { 1, 4, Photos })
    {
      Require(Text(CopySweepStore.ReadFiles(connection, ids, filesPerRead)) == Text(whole), $"With {filesPerRead} file copies per statement the files are those of one statement over all.");
    }

    Require(Text(CopySweepStore.ReadFiles(connection, ids)) == Text(whole), "The sweep's own read gives the same files.");
  }

  private static void TheItemsOfTheLibraryAreTheSameInRangesAsInOneRead()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var connection = Open(database.Path);
    Fill(connection);
    static string Text(IReadOnlyList<StoryItem> items) => string.Join("|", items.Select(item => item.ToString()));
    foreach (var (wholeOnly, timeSource) in new[] { (false, true), (true, false) })
    {
      var whole = StoryItems.LoadAll(connection, int.MaxValue, CancellationToken.None, wholeOnly, timeSource);
      Require(whole.Count > 15 && whole.Count < Photos && whole.Any(item => item.Gps is not null), $"The made-up library gives the active photos; got {whole.Count}.");
      foreach (var ordinalsPerRead in new[] { 1, 4, Photos })
      {
        Require(Text(StoryItems.LoadAll(connection, ordinalsPerRead, CancellationToken.None, wholeOnly, timeSource)) == Text(whole),
            $"With {ordinalsPerRead} ordinals per statement the items are those of one statement, in the same order.");
      }

      Require(Text(StoryItems.LoadAll(connection, CancellationToken.None, wholeOnly, timeSource)) == Text(whole), "The read of the whole library gives the same items.");
    }
  }

  /// <summary>Made-up photos with readings, faces, places, weather and file copies. Answers the ids the job knows.</summary>
  private static string[] Fill(SqliteConnection connection)
  {
    var ids = Enumerable.Range(0, Photos).Select(index => $"minnex_item_{index:D3}").ToArray();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    void Run(string sql, params (string Name, object? Value)[] values)
    {
      command.CommandText = sql;
      command.Parameters.Clear();
      foreach (var (name, value) in values)
      {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
      }

      command.ExecuteNonQuery();
    }

    Run("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('weather.enabled', 'true', 'c', $at);", ("$at", At));
    Run("INSERT INTO places (id, level, kind, label, name, town, country, updated_at) VALUES ('place_a', 'town', 'named', 'Alfa', 'Alfa', 'Alfa', 'Norway', $at), ('place_b', 'town', 'named', 'Beta', 'Beta', NULL, 'Sweden', $at);", ("$at", At));
    // The job knows photo 1 by an id that was merged into photo 0 since.
    Run("INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at) VALUES ($alias, $id, $at);", ("$alias", ids[1]), ("$id", ids[0]), ("$at", At));
    for (var index = 0; index < Photos; index++)
    {
      var id = ids[index];
      var revision = "revision_" + id;
      var copy = "file_copy_" + id;
      Run("""
          INSERT INTO minnex_items (id, state, canonical_file_copy_id, shown_revision_id, captured_at, captured_at_precision, latitude, longitude, camera_model, display_name, created_at, updated_at)
          VALUES ($id, $state, $copy, $revision, $captured, $precision, $latitude, $longitude, $camera, $id, $at, $at);
          INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
          VALUES ($copy, 'folder', $id, '', $id, 'jpeg', $id, 'present', 1, 1, $revision, $at, $at);
          INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at) VALUES ($revision, $copy, 1, $revisionState, 1, 1, $at);
          """, ("$id", id), ("$state", index % 9 == 8 ? "deleted" : "active"), ("$copy", copy), ("$revision", index % 6 == 5 ? null : revision), ("$revisionState", index % 7 == 6 ? "damaged" : "active"), ("$at", At),
          ("$captured", index % 5 == 4 ? null : $"2019-0{index % 9 + 1}-1{index % 10}T10:00:00"), ("$precision", index % 5 == 4 ? null : "datetime"),
          ("$latitude", index % 3 == 0 ? null : 59.0 + index / 100.0), ("$longitude", index % 3 == 0 ? null : 10.0 + index / 100.0), ("$camera", index % 2 == 0 ? "Camera A" : null));
      if (index % 3 != 0)
      {
        Run("INSERT INTO fingerprints (revision_id, content_hash, content_hash_hex, fast_hash, hash_status, bytes_hashed, hashed_at) VALUES ($revision, $hash, $hex, 1, $status, 1, $at);",
            ("$revision", revision), ("$hash", Enumerable.Repeat((byte)index, 32).ToArray()), ("$hex", string.Concat(Enumerable.Repeat(index.ToString("x2", System.Globalization.CultureInfo.InvariantCulture), 32))), ("$status", index % 4 == 1 ? "partial" : "complete"), ("$at", At));
        Run("INSERT INTO perceptual_hashes (revision_id, dhash, hash_version, hashed_at) VALUES ($revision, $dhash, 1, $at);", ("$revision", revision), ("$dhash", (long)index * 977), ("$at", At));
      }

      if (index == 1)
      {
        // Photo 1 is photo 0 now: it has no rows of its own.
        continue;
      }

      var keywords = new byte[12];
      BitConverter.TryWriteBytes(keywords.AsSpan(0, 2), (ushort)(index % 5));
      BitConverter.TryWriteBytes(keywords.AsSpan(6, 2), (ushort)(index % 3 + 5));
      Run("""
          INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, statistics_id, keywords, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
          VALUES ($id, 'm', 'v', 'p', 's', $keywords, $type, 1, 0, '{}', $revision, 1, $at);
          """, ("$id", id), ("$keywords", keywords), ("$type", index % 4 == 0 ? "document" : "photo"), ("$revision", revision), ("$at", At));
      var assessed = index % 10 != 9;
      Run("INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at) VALUES ($id, $assessed, $reason, 'p', 'no_faces', 'read', $state, $out, $at);",
          ("$id", id), ("$assessed", assessed ? 1 : 0), ("$reason", assessed ? null : "waiting_for_detector"),
          ("$state", !assessed ? null : (index % 5) switch { 0 => "blurred", 1 => "needs_review", 2 => "blurred", _ => "not_sensitive" }),
          ("$out", assessed && index % 5 == 2 ? 1 : 0), ("$at", At));
      Run("INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detected_at) VALUES ($id, $revision, $state, $faces, $at);",
          ("$id", id), ("$revision", revision), ("$state", index % 6 == 0 ? "failed" : index % 2 == 0 ? "detected" : "no_faces"), ("$faces", index % 2 == 0 ? index % 3 : 0), ("$at", At));
      for (var face = 0; face < index % 3; face++)
      {
        var faceId = $"face_{index:D3}_{face}";
        Run("""
            INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, kind, box_x, box_y, box_w, box_h, picture_width, picture_height, px, score, yaw, detector_model, created_at, updated_at)
            VALUES ($face, $id, $copy, $revision, 'auto', 'current', 'person', 0.1, 0.2, 0.3, 0.4, 400, 300, 90, 0.9, 0.1, 'd', $at, $at);
            INSERT INTO face_attributes (face_id, model, expression, expression_p, age, age_p, eyewear, eyewear_p, read_at) VALUES ($face, 'm', 'neutral', 1, $age, 1, 'none', 1, $at);
            """, ("$face", faceId), ("$id", id), ("$copy", copy), ("$revision", revision), ("$age", (index + face) % 2 == 0 ? "adult" : "child"), ("$at", At));
      }

      if (index % 4 != 3)
      {
        Run("""
            INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, inputs, stage_version, derived_by, derived_at)
            VALUES ($id, 60, 10, 'gps', 1, $context, $place, '{}', 1, 'name_places', $at);
            """, ("$id", id), ("$context", index % 8 == 2 ? 1 : 0), ("$place", index % 2 == 0 ? "place_a" : "place_b"), ("$at", At));
      }

      Run("INSERT INTO item_weather (minnex_item_id, state, stage_version, updated_at) VALUES ($id, $state, 1, $at);",
          ("$id", id), ("$state", (index % 4) switch { 0 => "hour", 1 => "pending", 2 => "no_date", _ => "day" }), ("$at", At));
    }

    transaction.Commit();
    return ids;
  }

  private static SqliteConnection Open(string path)
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, ForeignKeys = false }.ToString());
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
