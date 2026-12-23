using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What undoing an import takes out and keeps.</summary>
/// <param name="Photos">The minnex items the import brought in that leave the library.</param>
/// <param name="KeptChanged">Minnex items the import brought in that the user changed (named a face, set a place, put in an album…); they stay.</param>
/// <param name="KeptShared">Minnex items the import brought in that also hold a file another import found; they stay whole.</param>
/// <param name="Workouts">The workouts the import read, when it read any (<see cref="ImportUndoTracks"/>).</param>
/// <param name="Locations">The location histories the import read, when it read any.</param>
/// <param name="UndoneAt">When the import was undone; null while it is not.</param>
/// <param name="Copies">The files the import found of photos the library had before, or another import made, which leave those photos.</param>
/// <param name="CopiesOf">The photos those files leave; they stay, with the files they had.</param>
internal sealed record ImportUndoPlan(string JobId, int Photos, int KeptChanged, int KeptShared, bool Undone, TrackUndoPlan? Workouts = null, TrackUndoPlan? Locations = null, string? UndoneAt = null, int Copies = 0, int CopiesOf = 0);

/// <summary>What an undo takes out: the photos, the workouts and the location histories the import read, each on its own.</summary>
internal sealed record ImportUndoParts(bool Photos, bool Workouts, bool Locations)
{
  public static ImportUndoParts All { get; } = new(true, true, true);
}

/// <summary>
/// Undoing an import (<c>GET</c> and <c>POST /api/app/imports/{jobId}/undo</c>): the minnex items an import brought in leave
/// the library as if it never ran, with their file copies, revisions, faces and every reading of them, and the files on
/// disk are not touched. A minnex item the user changed, or one that also holds a file another import found, stays. A
/// photo the library had before, whose copies the import found, stays and gives back exactly the import's file copies
/// with their revisions, keeping its faces, their names and what it read of a file of its bytes; it is merged again.
/// The import, when it still runs, is stopped first. In the same transaction
/// the unfinished jobs that worked on the items count only the items left, the persons made from names only its files
/// had are taken back, and the stacks, days, trips and people that held the items are asked to be worked out again; a
/// later import of the same folders finds the files as new.
/// </summary>
internal static class ImportUndo
{
  /// <summary>The tables whose rows are about a minnex item, by the column that names it.</summary>
  private static readonly (string Table, string Column)[] ByItem =
  [
      ("text_in_photos", "minnex_item_id"), ("item_food", "minnex_item_id"), ("image_embeddings", "minnex_item_id"), ("copy_descriptors", "minnex_item_id"), ("image_readings", "minnex_item_id"), ("item_species", "minnex_item_id"),
      ("sensitivity_detector_readings", "minnex_item_id"), ("item_sensitivity", "minnex_item_id"), ("pick_scores", "minnex_item_id"),
      ("color_profiles", "minnex_item_id"), ("color_swatches", "minnex_item_id"), ("minnex_item_events", "minnex_item_id"),
      ("item_capture_time_intent", "minnex_item_id"), ("item_place_intent", "minnex_item_id"), ("album_items", "minnex_item_id"), ("pet_photos", "minnex_item_id"), ("photo_derivatives", "minnex_item_id"), ("studio_jobs", "minnex_item_id"),
      ("job_arrivals", "minnex_item_id"), ("activity_links", "minnex_item_id"), ("item_route_intent", "minnex_item_id"),
      ("trip_items", "minnex_item_id"), ("item_days", "minnex_item_id"), ("item_weather", "minnex_item_id"), ("item_weather_waits", "minnex_item_id"),
      ("item_places", "minnex_item_id"), ("item_inferred_places", "minnex_item_id"), ("item_at_places", "minnex_item_id"),
      ("face_detections", "minnex_item_id"), ("face_readings", "minnex_item_id"), ("pet_detections", "minnex_item_id"), ("item_people", "minnex_item_id"),
      ("similar_items", "minnex_item_id"), ("effective_values", "minnex_item_id"), ("item_time_zones", "minnex_item_id"),
      ("left_out_photos", "minnex_item_id"), ("returned_photos", "minnex_item_id"), ("item_deferrals", "minnex_item_id"), ("item_export_intent", "minnex_item_id"), ("item_favorite_intent", "minnex_item_id"), ("item_favorite_imports", "minnex_item_id"), ("item_collage_intent", "minnex_item_id"), ("item_collage_rejections", "minnex_item_id"), ("item_scan_intent", "minnex_item_id"), ("item_scan_rejections", "minnex_item_id"), ("item_text_intent", "minnex_item_id"),
      ("item_place_rejections", "minnex_item_id"), ("item_time_rejections", "minnex_item_id"), ("media_keywords", "minnex_item_id"),
      ("minnex_item_canonical_choices", "minnex_item_id"), ("sensitive_content_overrides", "minnex_item_id"),
      ("stack_cover_choices", "minnex_item_id"), ("stack_members", "minnex_item_id"), ("stack_levels", "minnex_item_id"), ("job_subtask_items", "minnex_item_id"),
      ("job_arrival_waiting", "minnex_item_id"), ("job_photo_items", "minnex_item_id"), ("job_items_done", "minnex_item_id"),
      ("minnex_item_aliases", "minnex_item_id"), ("minnex_item_aliases", "alias_id"),
  ];

  /// <summary>The tables whose rows are about a file copy.</summary>
  private static readonly (string Table, string Column)[] ByCopy =
  [
      ("path_time_members", "file_copy_id"), ("copy_file_facts", "file_copy_id"), ("copy_pair_decisions", "file_copy_a_id"),
      ("copy_pair_decisions", "file_copy_b_id"), ("file_copy_pair_decisions", "file_copy_a_id"), ("file_copy_pair_decisions", "file_copy_b_id"),
      ("file_copy_intent", "file_copy_id"), ("file_copy_paths", "file_copy_id"), ("discovered_files", "file_copy_id"),
      ("faces", "file_copy_id"), ("effective_values", "preservation_file_copy_id"), ("minnex_item_canonical_choices", "file_copy_id"),
      ("companion_file_stamps", "file_copy_id"), ("file_copy_version_statements", "file_copy_id"),
      ("file_copy_version_statements", "original_file_copy_id"),
  ];

  /// <summary>
  /// The set of what goes that a declared foreign key to each table names: the rows of every table with a foreign key
  /// to a minnex item, a file copy or a revision go with them, whatever the lists above name.
  /// </summary>
  private static readonly Dictionary<string, string> SetOfParent = new(StringComparer.Ordinal)
  {
    ["minnex_items"] = "undo_item_ids",
    ["file_copies"] = "undo_copies",
    ["file_copy_revisions"] = "undo_revisions",
  };

  /// <summary>The tables whose rows are about a revision of a file copy.</summary>
  private static readonly (string Table, string Column)[] ByRevision =
  [
      ("file_evidence", "revision_id"), ("file_copy_resolutions", "revision_id"), ("file_copy_provenance", "revision_id"),
      ("fingerprints", "revision_id"), ("perceptual_hashes", "revision_id"), ("thumbnail_artifacts", "revision_id"),
      ("capture_profiles", "revision_id"), ("file_copy_capture_times", "revision_id"), ("file_name_times", "revision_id"),
      ("file_person_names", "revision_id"), ("file_derivation_facts", "revision_id"), ("apple_photos_records", "revision_id"),
      ("file_place_names", "revision_id"), ("apple_photos_facts", "revision_id"), ("apple_photos_labels", "revision_id"),
      // Readings of a revision may still name a minnex item merged away, so they go by the revision too.
      ("faces", "revision_id"), ("face_detections", "revision_id"), ("face_readings", "revision_id"), ("pet_detections", "revision_id"), ("similar_items", "revision_id"),
      ("text_in_photos", "source_revision_id"), ("image_embeddings", "source_revision_id"), ("copy_descriptors", "source_revision_id"), ("image_readings", "source_revision_id"),
      ("sensitivity_detector_readings", "source_revision_id"), ("color_profiles", "source_revision_id"), ("item_sensitivity", "reading_revision_id"),
      ("copy_file_facts", "revision_id"), ("copy_file_facts", "swept_revision_id"), ("file_copy_version_statements", "revision_id"),
  ];

  /// <summary>The readings of a photo's picture, by the column that names the revision they read.</summary>
  private static readonly (string Table, string Column)[] PictureReadings =
  [
      ("face_detections", "revision_id"), ("face_readings", "revision_id"), ("pet_detections", "revision_id"), ("similar_items", "revision_id"),
      ("text_in_photos", "source_revision_id"), ("image_embeddings", "source_revision_id"), ("copy_descriptors", "source_revision_id"), ("image_readings", "source_revision_id"),
      ("sensitivity_detector_readings", "source_revision_id"), ("color_profiles", "source_revision_id"), ("item_sensitivity", "reading_revision_id"),
  ];

  /// <summary>The tables whose rows are about a face.</summary>
  private static readonly (string Table, string Column)[] ByFace =
  [
      ("face_attributes", "face_id"), ("face_expressions", "face_id"), ("face_people", "face_id"),
      ("face_automatic_names", "face_id"), ("face_answers", "face_id"), ("face_person_rejections", "face_id"),
      ("face_pairs_apart", "face_a_id"), ("face_pairs_apart", "face_b_id"),
  ];

  /// <summary>The tables whose rows hold a person, by the column that names them.</summary>
  private static readonly (string Table, string Column)[] HoldingPerson =
  [
      ("face_people", "owner_person_id"), ("face_people", "suggestion_person_id"), ("face_people", "fit_other_person_id"),
      ("item_people", "person_id"), ("person_faces", "person_id"), ("face_automatic_names", "person_id"), ("face_answers", "person_id"),
      ("face_person_rejections", "person_id"), ("person_aliases", "person_id"), ("person_circles", "person_id"), ("person_contacts", "person_id"),
      ("person_offer_rejections", "person_id"), ("person_links", "person_low_id"), ("person_links", "person_high_id"),
      ("person_link_rejections", "person_a_id"), ("person_link_rejections", "person_b_id"), ("person_same_rejections", "person_low_id"),
      ("person_same_rejections", "person_high_id"), ("person_dates", "person_id"), ("person_dates", "with_person_id"),
      ("home_stays", "person_id"), ("person_home_rejections", "person_id"),
      ("workplace_stints", "person_id"), ("pet_photos", "pet_id"), ("item_capture_time_intent", "age_person_id"), ("persons", "merged_into_person_id"),
  ];

  /// <summary>The command of the change sets that take back the persons only an undone import's files named.</summary>
  public const string TakeBackCommand = "imports.undo";


  private const string Schema = """
      CREATE TABLE IF NOT EXISTS import_undos (
          job_id TEXT PRIMARY KEY,
          undone_at TEXT NOT NULL,
          photos INTEGER NOT NULL,
          kept_changed INTEGER NOT NULL,
          kept_shared INTEGER NOT NULL
      );
      CREATE TABLE IF NOT EXISTS import_undo_copies (
          job_id TEXT PRIMARY KEY,                      -- An undone import that gave back files of photos that stay
          copies INTEGER NOT NULL,                      -- The files it gave back
          photos INTEGER NOT NULL                       -- The photos that gave them back
      );
      """;

  /// <summary>What undoing the import would take out and keep, or what it took out when it was undone; null for no such import.</summary>
  public static ImportUndoPlan? Plan(string databasePath, string jobId)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = Schema;
    command.ExecuteNonQuery();
    ImportUndoTracks.Ensure(command);
    if (!IsImport(command, jobId))
    {
      return null;
    }

    var workouts = ImportUndoTracks.Plan(command, jobId, ImportUndoTracks.Workouts);
    var locations = ImportUndoTracks.Plan(command, jobId, ImportUndoTracks.Locations);
    return (Undone(command, jobId) ?? Plan(command, jobId)) with { Workouts = workouts, Locations = locations };
  }

  /// <summary>
  /// Takes out the parts of the import asked for, in one transaction; returns what it took out and kept, with the ids
  /// taken out, those that shared a stack, a day or a place with them, the photos whose workout went with a member of
  /// each trip on the days of the workouts that went, the full paths of the thumbnail files to delete, and the photos
  /// that gave back the import's files, or null for no such import. What has to be worked out again afterwards is asked
  /// for in the same transaction (<see cref="EngineDerivationRequests.Save"/>), so an engine that stops right after the
  /// undo still works it out when it starts again.
  /// </summary>
  /// <param name="utcNow">
  /// The clock. The undo reads it only once it holds its write turn and its transaction: a batch an engine writer
  /// claimed while the undo waited for its turn was claimed no later than the undo, so a sweep that read the photos
  /// before they went runs again (<see cref="GoneMinnexItemRows.TakenOutSince"/>).
  /// </param>
  /// <exception cref="ImportUndoBlockedException">A row still names a photo, file or revision the undo takes out; nothing was changed.</exception>
  public static (ImportUndoPlan Plan, IReadOnlyList<string> Removed, IReadOnlyList<string> RemainingNeighbours, IReadOnlyList<string> Relink, IReadOnlyList<string> ThumbnailFiles, IReadOnlyList<string> GaveBack, IReadOnlyList<string> UndoItemIds)? Undo(string databasePath, string jobId, Func<DateTimeOffset> utcNow, EngineDerivationRequests derivations, ImportUndoParts? parts = null, PeopleService? people = null) =>
      Undo(databasePath, jobId, utcNow, derivations, parts, rehearse: false, people);

  /// <summary>
  /// Runs the undo of the import's photos and rolls it back: what would stop it, or null when it would go through. An
  /// undo of a running import asks this before it stops the import, so a blocked undo leaves the import as it was.
  /// </summary>
  public static ImportUndoBlockedException? Rehearse(string databasePath, string jobId, Func<DateTimeOffset> utcNow, EngineDerivationRequests derivations)
  {
    try
    {
      Undo(databasePath, jobId, utcNow, derivations, new ImportUndoParts(Photos: true, Workouts: false, Locations: false), rehearse: true, people: null);
      return null;
    }
    catch (ImportUndoBlockedException blocked)
    {
      return blocked;
    }
  }

  private static (ImportUndoPlan Plan, IReadOnlyList<string> Removed, IReadOnlyList<string> RemainingNeighbours, IReadOnlyList<string> Relink, IReadOnlyList<string> ThumbnailFiles, IReadOnlyList<string> GaveBack, IReadOnlyList<string> UndoItemIds)? Undo(string databasePath, string jobId, Func<DateTimeOffset> utcNow, EngineDerivationRequests derivations, ImportUndoParts? parts, bool rehearse, PeopleService? people)
  {
    ArgumentNullException.ThrowIfNull(utcNow);
    ArgumentNullException.ThrowIfNull(derivations);
    parts ??= ImportUndoParts.All;
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    var at = utcNow();
    var now = MinnexItems.FormatTimestamp(at);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = Schema;
    command.ExecuteNonQuery();
    ImportUndoTracks.Ensure(command);
    if (!IsImport(command, jobId))
    {
      return null;
    }

    var workoutUndo = parts.Workouts ? ImportUndoTracks.Undo(command, jobId, ImportUndoTracks.Workouts, now) : null;
    var locationUndo = parts.Locations ? ImportUndoTracks.Undo(command, jobId, ImportUndoTracks.Locations, now) : null;
    var workouts = workoutUndo?.Plan ?? ImportUndoTracks.Plan(command, jobId, ImportUndoTracks.Workouts);
    var locations = locationUndo?.Plan ?? ImportUndoTracks.Plan(command, jobId, ImportUndoTracks.Locations);
    var relink = (workoutUndo?.Relink ?? Array.Empty<string>()).Where(id => IsActive(command, id)).ToList();
    var tracksUndone = parts.Workouts && workouts is { Undone: true } || parts.Locations && locations is { Undone: true };
    if (!parts.Photos || Undone(command, jobId) is not null)
    {
      var photos = (Undone(command, jobId) ?? Plan(command, jobId)) with { Workouts = workouts, Locations = locations };
      var asked = tracksUndone ? Request(command, derivations, EngineDerivationRequests.TracksUndone, relink, jobId) : null;
      if (rehearse)
      {
        return null;
      }

      transaction.Commit();
      asked?.Invoke();
      return (photos, Array.Empty<string>(), Array.Empty<string>(), relink, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
    }

    Select(command, jobId);
    var removed = Ids(command, "SELECT id FROM undo_items ORDER BY id;");
    var undoItemIds = Ids(command, "SELECT id FROM undo_item_ids ORDER BY id;");
    // The items that shared a stack, a day or a trip with them, for working those out again.
    var neighbours = Ids(command, """
        SELECT DISTINCT minnex_item_id FROM stack_members WHERE stack_id IN (SELECT stack_id FROM stack_members WHERE minnex_item_id IN (SELECT id FROM undo_items))
          AND minnex_item_id NOT IN (SELECT id FROM undo_items)
        UNION
        SELECT DISTINCT minnex_item_id FROM item_days WHERE date IN (SELECT date FROM item_days WHERE minnex_item_id IN (SELECT id FROM undo_items))
          AND minnex_item_id NOT IN (SELECT id FROM undo_items)
        UNION
        SELECT DISTINCT minnex_item_id FROM item_inferred_places WHERE from_minnex_item_id IN (SELECT id FROM undo_items)
          AND minnex_item_id NOT IN (SELECT id FROM undo_items)
        ORDER BY 1 LIMIT 50000;
        """).Where(id => IsActive(command, id)).ToList();
    var plan = new ImportUndoPlan(jobId, removed.Count, Count(command, "undo_kept_changed"), Count(command, "undo_kept_shared"), Undone: true, workouts, locations, UndoneAt: now, Copies: Count(command, "undo_detached_copies"), CopiesOf: Count(command, "undo_detached"));
    // The photos that give back the import's files, and those whose merged values came from one of them.
    var gaveBack = Ids(command, "SELECT id FROM undo_detached ORDER BY id;");
    var mergedFromGone = Ids(command, TableHas(command, "effective_values", "location_from")
        ? """
          SELECT u.id FROM undo_detached AS u
          WHERE EXISTS (SELECT 1 FROM minnex_items AS m WHERE m.id = u.id AND m.canonical_file_copy_id IN (SELECT id FROM undo_copies))
             OR EXISTS (
                 SELECT 1 FROM effective_values AS e WHERE e.minnex_item_id = u.id
                   AND (e.captured_at_from IN (SELECT id FROM undo_copies) OR e.location_from IN (SELECT id FROM undo_copies)
                     OR e.preservation_file_copy_id IN (SELECT id FROM undo_copies)))
          ORDER BY u.id;
          """
        : "SELECT u.id FROM undo_detached AS u JOIN minnex_items AS m ON m.id = u.id WHERE m.canonical_file_copy_id IN (SELECT id FROM undo_copies) ORDER BY u.id;");

    // A file copy given back leaves its photo before the rows that name it go; the transaction commits only with none left.
    Run(command, "PRAGMA defer_foreign_keys = ON;");
    var declared = DeclaredChildren(command);
    try
    {
      return TakeOut(databasePath, connection, transaction, command, jobId, at, now, derivations, declared, rehearse, plan, removed, undoItemIds, neighbours, relink, tracksUndone, gaveBack, mergedFromGone, people);
    }
    catch (SqliteException exception) when (exception.SqliteErrorCode == 19 && Blocking(command, declared) is { Count: > 0 } blocking)
    {
      // A foreign key that does not wait for the commit (ON DELETE RESTRICT), or a commit that still found a row; any
      // other constraint is not a row that blocks the undo, and its own error goes on.
      throw new ImportUndoBlockedException(blocking, exception);
    }
  }

  /// <summary>Takes out what the undo found; commits unless it only rehearses, and only when no row still names what went.</summary>
  private static (ImportUndoPlan Plan, IReadOnlyList<string> Removed, IReadOnlyList<string> RemainingNeighbours, IReadOnlyList<string> Relink, IReadOnlyList<string> ThumbnailFiles, IReadOnlyList<string> GaveBack, IReadOnlyList<string> UndoItemIds)? TakeOut(
      string databasePath, SqliteConnection connection, SqliteTransaction transaction, SqliteCommand command, string jobId, DateTimeOffset at, string now, EngineDerivationRequests derivations,
      List<(string Table, string Column, string Set, string OnDelete)> declared, bool rehearse, ImportUndoPlan plan, List<string> removed, List<string> undoItemIds, List<string> neighbours,
      List<string> relink, bool tracksUndone, List<string> gaveBack, List<string> mergedFromGone, PeopleService? people)
  {
    GiveBack(command, jobId, at);
    // The preview files of the revisions that go, once the previews a photo keeps moved to the file it keeps.
    var libraryFolder = LibraryFiles.Folder(databasePath);
    var thumbnails = Ids(command, "SELECT file_path FROM thumbnail_artifacts WHERE revision_id IN (SELECT id FROM undo_revisions) AND file_path IS NOT NULL;")
        .Select(path => LibraryFiles.FullPath(libraryFolder, path))
        .ToList();

    foreach (var (table, column) in ByFace)
    {
      Delete(command, table, column, "undo_faces");
    }

    // Another face grouped with or likened to one that goes keeps its owner; the group is worked out again.
    Run(command, """
        UPDATE face_people SET group_face_id = NULL, group_weak = NULL WHERE group_face_id IN (SELECT id FROM undo_faces);
        UPDATE face_people SET twin_face_id = NULL WHERE twin_face_id IN (SELECT id FROM undo_faces);
        """);

    // Their embeddings and nearest faces are kept by the faces' ordinals.
    Run(command, """
        DELETE FROM face_embeddings WHERE face_ordinal IN (SELECT ordinal FROM faces WHERE id IN (SELECT id FROM undo_faces));
        DELETE FROM face_neighbors WHERE face_ordinal IN (SELECT ordinal FROM faces WHERE id IN (SELECT id FROM undo_faces));
        """);
    Delete(command, "faces", "id", "undo_faces");
    // A place another photo was given from one of these photos goes, and is worked out again.
    Delete(command, "item_inferred_places", "from_minnex_item_id", "undo_item_ids");
    foreach (var (table, column) in ByRevision)
    {
      Delete(command, table, column, "undo_revisions");
    }

    // The trips are found again around the photos that go and in the trips they were in, whatever photos the next pass is given.
    if (TableHas(command, Stories.TripGoneItems.Table, "minnex_item_id"))
    {
      Stories.TripGoneItems.Note(command, "SELECT id FROM undo_item_ids");
    }

    foreach (var (table, column) in ByItem)
    {
      Delete(command, table, column, "undo_item_ids");
    }

    foreach (var (table, column) in ByCopy)
    {
      Delete(command, table, column, "undo_copies");
    }

    // Every other row whose declared foreign key names one that goes, also of a table the lists above do not know.
    foreach (var child in declared.Where(child => child.OnDelete == "NO ACTION" && child.Table is not ("file_copies" or "file_copy_revisions")))
    {
      Delete(command, child.Table, child.Column, child.Set);
    }

    // The events of the files given back, and of the merges that retired the minnex items the scan made for them, are
    // those of the photos that keep their own files; the others went with their items.
    Run(command, """
        DELETE FROM minnex_item_events
        WHERE minnex_item_id IN (SELECT id FROM undo_detached)
          AND (file_copy_id IN (SELECT id FROM undo_detached_copies)
            OR (kind = 'merged' AND json_extract(detail, '$.retiredMinnexItemId') IN (SELECT id FROM undo_item_ids)));
        """);

    Run(command, """
        DELETE FROM file_copy_revisions WHERE file_copy_id IN (SELECT id FROM undo_copies);
        DELETE FROM file_copies WHERE id IN (SELECT id FROM undo_copies);
        DELETE FROM minnex_items WHERE id IN (SELECT id FROM undo_items);
        DELETE FROM stacks WHERE id NOT IN (SELECT stack_id FROM stack_members);
        """);
    // A photo that showed a file it gave back, or shows another file now, has its pixel products made on the file it shows.
    var reshown = Ids(command, """
        SELECT id FROM undo_shown
        WHERE after_revision IS NOT NULL AND after_revision NOT IN (SELECT id FROM undo_revisions)
          AND (before_revision IS NOT after_revision OR before_revision IN (SELECT id FROM undo_revisions))
        ORDER BY id;
        """);
    command.Parameters.Clear();
    command.CommandText = """
        DELETE FROM job_arrivals WHERE job_id = $job; DELETE FROM job_arrival_waiting WHERE job_id = $job;
        DELETE FROM job_photo_items WHERE job_id = $job; DELETE FROM job_items_done WHERE job_id = $job;
        """;
    command.Parameters.AddWithValue("$job", jobId);
    command.ExecuteNonQuery();
    CountJobsAgain(command, jobId, now);
    TakeBackOrphanedPersons(connection, transaction, at);
    command.Parameters.Clear();
    command.CommandText = "INSERT INTO import_undos (job_id, undone_at, photos, kept_changed, kept_shared) VALUES ($job, $now, $photos, $changed, $shared);";
    command.Parameters.AddWithValue("$job", jobId);
    command.Parameters.AddWithValue("$now", now);
    command.Parameters.AddWithValue("$photos", plan.Photos);
    command.Parameters.AddWithValue("$changed", plan.KeptChanged);
    command.Parameters.AddWithValue("$shared", plan.KeptShared);
    command.ExecuteNonQuery();
    if (plan.Copies > 0)
    {
      command.Parameters.Clear();
      command.CommandText = "INSERT INTO import_undo_copies (job_id, copies, photos) VALUES ($job, $copies, $photos);";
      command.Parameters.AddWithValue("$job", jobId);
      command.Parameters.AddWithValue("$copies", plan.Copies);
      command.Parameters.AddWithValue("$photos", plan.CopiesOf);
      command.ExecuteNonQuery();
    }
    var removedSet = removed.ToHashSet(StringComparer.Ordinal);
    relink = relink.Where(id => !removedSet.Contains(id)).ToList();
    var requested = new List<Action>();
    if (tracksUndone)
    {
      requested.Add(Request(command, derivations, EngineDerivationRequests.TracksUndone, relink, jobId));
    }

    if (removed.Count > 0)
    {
      requested.Add(Request(command, derivations, EngineDerivationRequests.ImportUndone, neighbours, jobId));
    }

    // A photo that gave back the import's files is merged again: with what follows its time and place when they, or the
    // file it showed, came from a file that went; then its pixel products when it showed one of them or shows another file now.
    var mergedSet = mergedFromGone.ToHashSet(StringComparer.Ordinal);
    if (mergedFromGone.Count > 0)
    {
      requested.Add(Request(command, derivations, EngineDerivationRequests.CopyTimes, mergedFromGone, jobId));
    }

    if (gaveBack.Where(id => !mergedSet.Contains(id)).ToList() is { Count: > 0 } mergeOnly)
    {
      requested.Add(Request(command, derivations, EngineDerivationRequests.CopyTimeRules, mergeOnly, jobId));
    }

    if (reshown.Count > 0)
    {
      requested.Add(Request(command, derivations, EngineDerivationRequests.PixelProducts, reshown, jobId));
    }

    if (Blocking(command, declared) is { Count: > 0 } blocking)
    {
      throw new ImportUndoBlockedException(blocking);
    }

    if (rehearse)
    {
      return null;
    }

    transaction.Commit();
    foreach (var request in requested)
    {
      request();
    }

    if (people is not null)
    {
      var forgotten = removed.Concat(gaveBack).Concat(undoItemIds).Distinct(StringComparer.Ordinal).ToArray();
      if (forgotten.Length > 0)
      {
        people.ForgetRemoved(forgotten);
      }
    }

    return (plan, removed, neighbours, relink, thumbnails, gaveBack, undoItemIds);
  }

  /// <summary>
  /// The tables with a declared foreign key to a minnex item, a file copy or a revision, by the column, the undo's set of
  /// what goes that the column names, and what the key does on delete.
  /// </summary>
  private static List<(string Table, string Column, string Set, string OnDelete)> DeclaredChildren(SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT m.name, f."from", f."table", upper(f.on_delete)
        FROM sqlite_master AS m, pragma_foreign_key_list(m.name) AS f
        WHERE m.type = 'table' AND f."table" IN ('minnex_items', 'file_copies', 'file_copy_revisions')
        ORDER BY m.name, f."from";
        """;
    var children = new List<(string, string, string, string)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      children.Add((reader.GetString(0), reader.GetString(1), SetOfParent[reader.GetString(2)], reader.GetString(3)));
    }

    return children;
  }

  /// <summary>The tables of which a row still names a minnex item, file copy or revision the undo takes out.</summary>
  private static List<string> Blocking(SqliteCommand command, IEnumerable<(string Table, string Column, string Set, string OnDelete)> declared)
  {
    var tables = new List<string>();
    foreach (var child in declared.Where(child => child.OnDelete is not ("CASCADE" or "SET NULL" or "SET DEFAULT")))
    {
      command.Parameters.Clear();
      command.CommandText = $"SELECT EXISTS (SELECT 1 FROM {Quoted(child.Table)} WHERE {Quoted(child.Column)} IN (SELECT id FROM {child.Set}));";
      if ((long)command.ExecuteScalar()! != 0 && !tables.Contains(child.Table, StringComparer.Ordinal))
      {
        tables.Add(child.Table);
      }
    }

    return tables;
  }

  /// <summary>
  /// Asks, in the undo's transaction, for a derivation of the photos that remain, or of the whole library when no
  /// photo needs it: the timeline's days and the trips after workouts or location histories went (the photos their
  /// workouts were linked to, linked and placed again), or the stacks, days, trips and people of the photos that shared
  /// them with the photos that went. Returns what makes the request pending once the transaction committed.
  /// </summary>
  private static Action Request(SqliteCommand command, EngineDerivationRequests derivations, string derivation, IReadOnlyList<string> photos, string jobId)
  {
    var reason = EngineReason.ForUndo(jobId, derivation);
    return photos.Count > 0 ? derivations.Save(command, derivation, photos, reason) : derivations.SaveForLibrary(command, derivation, reason);
  }

  /// <summary>
  /// Gives back the import's file copies from the photos that stay (<c>undo_detached</c>), before anything about them
  /// goes: the work on them stops, they leave their photos, a photo whose canonical copy left takes the oldest file it
  /// keeps, and every photo chooses the file it shows from the files it keeps (<see cref="MinnexItems.Refresh"/>). What
  /// a photo read of the file it showed stays with it when it gave that file back: the previews and picture hash move
  /// to the file it shows now when that file has the same bytes, else to another of its files with those bytes; with
  /// the same bytes every reading of its picture, the detection of its faces among them, moves to the file it shows,
  /// as the pixels are the same. Its faces on the files it gives back move to the file it shows: those of the file it
  /// showed, those the user drew (each a change with actor engine, so the drawing's history holds its value) and those
  /// intent names, lost when they were found on another file; the others go with their files. With other bytes the
  /// photo's faces are found again on the file it shows and keep their ids where their boxes match.
  /// </summary>
  private static void GiveBack(SqliteCommand command, string jobId, DateTimeOffset at)
  {
    var now = MinnexItems.FormatTimestamp(at);
    command.Parameters.Clear();
    command.CommandText = """
        DELETE FROM job_subtask_items
        WHERE job_id IN (SELECT id FROM jobs WHERE id = $job OR state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled'))
          AND discovered_file_id IN (SELECT id FROM discovered_files WHERE file_copy_id IN (SELECT id FROM undo_detached_copies));
        DELETE FROM file_copies WHERE id IN (SELECT id FROM undo_detached_copies);
        UPDATE minnex_items
        SET canonical_file_copy_id = (
            SELECT id FROM file_copies WHERE minnex_item_id = minnex_items.id ORDER BY state = 'present' DESC, first_seen_at, id LIMIT 1)
        WHERE id IN (SELECT id FROM undo_detached)
          AND canonical_file_copy_id NOT IN (SELECT id FROM file_copies WHERE minnex_item_id = minnex_items.id);
        """;
    command.Parameters.AddWithValue("$job", jobId);
    command.ExecuteNonQuery();
    foreach (var photo in Ids(command, "SELECT id FROM undo_shown ORDER BY id;"))
    {
      MinnexItems.Refresh(command, photo, now);
    }

    Run(command, """
        UPDATE undo_shown SET after_revision = (SELECT shown_revision_id FROM minnex_items WHERE id = undo_shown.id);
        UPDATE undo_shown SET after_copy = (SELECT file_copy_id FROM file_copy_revisions WHERE id = undo_shown.after_revision);
        UPDATE undo_shown
        SET previews_to = COALESCE(
            (SELECT g.revision_id
             FROM fingerprints AS f JOIN fingerprints AS g ON g.revision_id = undo_shown.after_revision AND g.content_hash = f.content_hash AND g.hash_status = 'complete'
             WHERE f.revision_id = undo_shown.before_revision AND f.hash_status = 'complete'),
            (SELECT c.active_revision_id
             FROM fingerprints AS f
             JOIN file_copies AS c ON c.minnex_item_id = undo_shown.id AND c.active_revision_id IS NOT NULL
             JOIN fingerprints AS g ON g.revision_id = c.active_revision_id AND g.content_hash = f.content_hash AND g.hash_status = 'complete'
             WHERE f.revision_id = undo_shown.before_revision AND f.hash_status = 'complete'
             ORDER BY c.state = 'present' DESC, c.first_seen_at, c.id
             LIMIT 1))
        WHERE before_revision IN (SELECT id FROM undo_revisions);
        UPDATE undo_shown SET same_bytes = 1 WHERE previews_to = after_revision;
        UPDATE thumbnail_artifacts
        SET revision_id = (SELECT previews_to FROM undo_shown WHERE before_revision = thumbnail_artifacts.revision_id),
            id = (SELECT previews_to FROM undo_shown WHERE before_revision = thumbnail_artifacts.revision_id) || '_' || size_tier
        WHERE revision_id IN (SELECT before_revision FROM undo_shown WHERE previews_to IS NOT NULL)
          AND size_tier NOT IN (
              SELECT t.size_tier FROM thumbnail_artifacts AS t
              WHERE t.revision_id = (SELECT previews_to FROM undo_shown WHERE before_revision = thumbnail_artifacts.revision_id));
        INSERT INTO perceptual_hashes (revision_id, dhash, phash, hash_version, decode_path, artifact_class, source_size, source_mtime, hashed_at)
        SELECT s.previews_to, p.dhash, p.phash, p.hash_version, p.decode_path, p.artifact_class, p.source_size, p.source_mtime, p.hashed_at
        FROM undo_shown AS s JOIN perceptual_hashes AS p ON p.revision_id = s.before_revision
        WHERE s.previews_to IS NOT NULL
        ON CONFLICT (revision_id) DO NOTHING;
        """);
    foreach (var (table, column) in PictureReadings.Where(reading => TableHas(command, reading.Table, reading.Column)))
    {
      Run(command, $"""
          UPDATE "{table}" SET "{column}" = (SELECT after_revision FROM undo_shown WHERE id = "{table}".minnex_item_id)
          WHERE minnex_item_id IN (SELECT id FROM undo_shown WHERE same_bytes = 1)
            AND "{column}" = (SELECT before_revision FROM undo_shown WHERE id = "{table}".minnex_item_id);
          """);
    }

    // A detected face found on another file is kept lost, without what was derived from it; then the faces move.
    command.Parameters.Clear();
    command.CommandText = """
        DELETE FROM face_embeddings WHERE face_ordinal IN (SELECT f.ordinal FROM faces AS f JOIN undo_kept_faces AS k ON k.id = f.id WHERE k.lose = 1);
        DELETE FROM face_neighbors WHERE face_ordinal IN (SELECT f.ordinal FROM faces AS f JOIN undo_kept_faces AS k ON k.id = f.id WHERE k.lose = 1);
        DELETE FROM face_people WHERE face_id IN (SELECT id FROM undo_kept_faces WHERE lose = 1);
        DELETE FROM face_attributes WHERE face_id IN (SELECT id FROM undo_kept_faces WHERE lose = 1);
        DELETE FROM face_expressions WHERE face_id IN (SELECT id FROM undo_kept_faces WHERE lose = 1);
        DELETE FROM face_automatic_names WHERE face_id IN (SELECT id FROM undo_kept_faces WHERE lose = 1);
        UPDATE faces
        SET minnex_item_id = (SELECT minnex_item_id FROM undo_kept_faces WHERE id = faces.id),
            file_copy_id = (SELECT s.after_copy FROM undo_kept_faces AS k JOIN undo_shown AS s ON s.id = k.minnex_item_id WHERE k.id = faces.id),
            revision_id = (SELECT s.after_revision FROM undo_kept_faces AS k JOIN undo_shown AS s ON s.id = k.minnex_item_id WHERE k.id = faces.id),
            state = CASE WHEN (SELECT lose FROM undo_kept_faces WHERE id = faces.id) = 1 THEN 'lost' ELSE state END,
            updated_at = $now
        WHERE id IN (SELECT id FROM undo_kept_faces) AND detection_source = 'auto';
        """;
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    MoveDrawnFaces(command, at);
  }

  /// <summary>The faces the user drew on a file a photo gives back move to the file it shows, each a change with actor engine.</summary>
  private static void MoveDrawnFaces(SqliteCommand command, DateTimeOffset at)
  {
    command.CommandText = """
        SELECT k.id, k.minnex_item_id, s.after_revision, s.after_copy
        FROM undo_kept_faces AS k
        JOIN faces AS f ON f.id = k.id AND f.detection_source = 'manual'
        JOIN undo_shown AS s ON s.id = k.minnex_item_id
        ORDER BY k.id;
        """;
    var drawn = new List<(string FaceId, string Photo, string? Revision, string? FileCopy)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        drawn.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
      }
    }

    if (drawn.Count == 0)
    {
      return;
    }

    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var transaction = command.Transaction ?? throw new InvalidOperationException("The command has no transaction.");
    using var write = new IntentWriteContext(connection, transaction, at, IntentActor.Engine, prefix => $"{prefix}_{Guid.CreateVersion7():N}");
    write.StartChangeSet(new IntentChangeSetDraft(TakeBackCommand, "engine.carry", IntentSurface.Engine, null, null, null, null));
    foreach (var (faceId, photo, revision, fileCopy) in drawn)
    {
      var key = IntentKey.Of(IntentTargetKind.Face, faceId, "drawn");
      if (write.ReadNode(key) is not JsonObject value)
      {
        continue;
      }

      value["minnexItemId"] = photo;
      value.Remove("revisionId");
      value.Remove("fileCopyId");
      if (revision is not null)
      {
        value["revisionId"] = revision;
      }

      if (fileCopy is not null)
      {
        value["fileCopyId"] = fileCopy;
      }

      write.Set(key, value, minnexItemId: photo, actor: IntentActor.Engine);
    }

    write.FinishChangeSet("Kept on the photo's own file when an import was undone", Array.Empty<string>());
  }

  /// <summary>What undoing the photos would take out, with the caller's command.</summary>
  private static ImportUndoPlan Plan(SqliteCommand command, string jobId)
  {
    Select(command, jobId);
    return new ImportUndoPlan(jobId, Count(command, "undo_items"), Count(command, "undo_kept_changed"), Count(command, "undo_kept_shared"), Undone: false, Copies: Count(command, "undo_detached_copies"), CopiesOf: Count(command, "undo_detached"));
  }

  /// <summary>The imports that were undone, by job id.</summary>
  public static IReadOnlyDictionary<string, ImportUndoPlan> UndoneImports(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'import_undos';";
    if ((long)command.ExecuteScalar()! == 0)
    {
      return new Dictionary<string, ImportUndoPlan>(StringComparer.Ordinal);
    }

    command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'import_undo_copies';";
    command.CommandText = (long)command.ExecuteScalar()! == 0
        ? "SELECT job_id, photos, kept_changed, kept_shared, undone_at, 0, 0 FROM import_undos;"
        : """
          SELECT u.job_id, u.photos, u.kept_changed, u.kept_shared, u.undone_at, COALESCE(c.copies, 0), COALESCE(c.photos, 0)
          FROM import_undos AS u LEFT JOIN import_undo_copies AS c ON c.job_id = u.job_id;
          """;
    using var reader = command.ExecuteReader();
    var undone = new Dictionary<string, ImportUndoPlan>(StringComparer.Ordinal);
    while (reader.Read())
    {
      undone[reader.GetString(0)] = new ImportUndoPlan(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), Undone: true, UndoneAt: reader.GetString(4), Copies: reader.GetInt32(5), CopiesOf: reader.GetInt32(6));
    }

    return undone;
  }

  /// <summary>
  /// Fills the temporary tables. The minnex items holding a file the import found new: those that hold only such files
  /// leave (undo_items), unless the user changed them (undo_kept_changed); those its scan made (with one of the files it
  /// found new, at the moment it first saw it) that also hold another import's file stay whole (undo_kept_shared); and
  /// a photo the library had before, or another import made, stays and gives back the import's files (undo_detached).
  /// Then the file copies and revisions that go, the ids of the minnex items that go with the ids merged into them, among
  /// them the minnex items the scan made for the files a photo gives back, whether they joined it by their bytes, by
  /// their picture or in a merge of the copy sweep, the file each photo that
  /// stays showed (undo_shown), the faces on the files it gives back that it keeps (undo_kept_faces), and the faces
  /// that go.
  /// </summary>
  private static void Select(SqliteCommand command, string jobId)
  {
    command.Parameters.Clear();
    command.CommandText = """
        DROP TABLE IF EXISTS temp.undo_found; DROP TABLE IF EXISTS temp.undo_items; DROP TABLE IF EXISTS temp.undo_kept_changed;
        DROP TABLE IF EXISTS temp.undo_kept_shared; DROP TABLE IF EXISTS temp.undo_copies; DROP TABLE IF EXISTS temp.undo_revisions;
        DROP TABLE IF EXISTS temp.undo_faces; DROP TABLE IF EXISTS temp.undo_item_ids; DROP TABLE IF EXISTS temp.undo_detached;
        DROP TABLE IF EXISTS temp.undo_detached_copies; DROP TABLE IF EXISTS temp.undo_shown; DROP TABLE IF EXISTS temp.undo_kept_faces;
        CREATE TEMP TABLE undo_found AS
          SELECT DISTINCT c.minnex_item_id AS id FROM discovered_files AS d JOIN file_copies AS c ON c.id = d.file_copy_id
          WHERE d.job_id = $job AND d.outcome = 'new';
        CREATE TEMP TABLE undo_shared AS
          SELECT f.id FROM undo_found AS f
          WHERE EXISTS (
              SELECT 1 FROM file_copies AS c WHERE c.minnex_item_id = f.id
                AND NOT EXISTS (SELECT 1 FROM discovered_files AS d WHERE d.file_copy_id = c.id AND d.job_id = $job AND d.outcome = 'new'));
        CREATE TEMP TABLE undo_kept_shared AS
          SELECT s.id FROM undo_shared AS s JOIN minnex_items AS m ON m.id = s.id
          WHERE EXISTS (
              SELECT 1 FROM file_copies AS c JOIN discovered_files AS d ON d.file_copy_id = c.id AND d.job_id = $job AND d.outcome = 'new'
              WHERE c.minnex_item_id = s.id AND c.first_seen_at = m.created_at);
        CREATE TEMP TABLE undo_detached (id TEXT PRIMARY KEY);
        INSERT INTO undo_detached SELECT id FROM undo_shared WHERE id NOT IN (SELECT id FROM undo_kept_shared);
        DROP TABLE temp.undo_shared;
        CREATE TEMP TABLE undo_kept_changed AS
          SELECT f.id FROM undo_found AS f JOIN minnex_items AS m ON m.id = f.id
          WHERE m.has_user_intent = 1 AND f.id NOT IN (SELECT id FROM undo_kept_shared) AND f.id NOT IN (SELECT id FROM undo_detached);
        CREATE TEMP TABLE undo_items (id TEXT PRIMARY KEY);
        INSERT INTO undo_items SELECT id FROM undo_found
          WHERE id NOT IN (SELECT id FROM undo_kept_changed) AND id NOT IN (SELECT id FROM undo_kept_shared) AND id NOT IN (SELECT id FROM undo_detached);
        CREATE TEMP TABLE undo_detached_copies (id TEXT PRIMARY KEY);
        INSERT INTO undo_detached_copies
          SELECT c.id FROM discovered_files AS d JOIN file_copies AS c ON c.id = d.file_copy_id
          WHERE d.job_id = $job AND d.outcome = 'new' AND c.minnex_item_id IN (SELECT id FROM undo_detached);
        CREATE TEMP TABLE undo_copies (id TEXT PRIMARY KEY);
        INSERT INTO undo_copies SELECT id FROM file_copies WHERE minnex_item_id IN (SELECT id FROM undo_items);
        INSERT INTO undo_copies SELECT id FROM undo_detached_copies;
        CREATE TEMP TABLE undo_revisions (id TEXT PRIMARY KEY);
        INSERT INTO undo_revisions SELECT id FROM file_copy_revisions WHERE file_copy_id IN (SELECT id FROM undo_copies);
        -- The ids of the items and of the items merged into them: derived rows can still name a merged-away id. A photo
        -- that stays keeps the ids merged into it, but for those its scan made for the files it gives back.
        CREATE TEMP TABLE undo_item_ids (id TEXT PRIMARY KEY);
        INSERT INTO undo_item_ids SELECT id FROM undo_items;
        INSERT OR IGNORE INTO undo_item_ids SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id IN (SELECT id FROM undo_items);
        INSERT OR IGNORE INTO undo_item_ids
          SELECT json_extract(e.detail, '$.retiredMinnexItemId') FROM minnex_item_events AS e
          WHERE e.minnex_item_id IN (SELECT id FROM undo_detached) AND e.file_copy_id IN (SELECT id FROM undo_detached_copies)
            AND e.kind = 'merged' AND json_extract(e.detail, '$.retiredMinnexItemId') IS NOT NULL;
        -- And those the scan made for them that a merge of the copy sweep retired into the photo: the import made the
        -- minnex item (job_photo_items) for a file it found new and gives back.
        INSERT OR IGNORE INTO undo_item_ids
          SELECT a.alias_id
          FROM undo_detached AS u
          CROSS JOIN minnex_item_aliases AS a ON a.minnex_item_id = u.id
          CROSS JOIN job_photo_items AS p ON p.job_id = $job AND p.minnex_item_id = a.alias_id
          CROSS JOIN job_subtask_items AS i ON i.id = (SELECT s.id FROM job_subtasks AS s WHERE s.job_id = $job AND s.stage_id = 'discovery') || ':' || p.item_index
          CROSS JOIN discovered_files AS d ON d.id = i.discovered_file_id
          WHERE d.file_copy_id IN (SELECT id FROM undo_detached_copies);
        -- The file each photo that stays showed, and the faces of the files it gives back that it keeps: those of the
        -- file it showed, those the user drew and those intent names; a detected face found on another file is lost.
        CREATE TEMP TABLE undo_shown (
            id TEXT PRIMARY KEY, before_revision TEXT, after_revision TEXT, after_copy TEXT, previews_to TEXT, same_bytes INTEGER NOT NULL DEFAULT 0);
        INSERT INTO undo_shown (id, before_revision) SELECT id, shown_revision_id FROM minnex_items WHERE id IN (SELECT id FROM undo_detached);
        CREATE INDEX temp.undo_shown_before ON undo_shown (before_revision);
        CREATE TEMP TABLE undo_kept_faces (id TEXT PRIMARY KEY, minnex_item_id TEXT NOT NULL, lose INTEGER NOT NULL);
        INSERT OR IGNORE INTO undo_kept_faces
          SELECT f.id, s.id, f.detection_source = 'auto' AND f.state = 'current' AND f.revision_id IS NOT s.before_revision
          FROM undo_shown AS s
          JOIN (SELECT id AS photo, id AS item FROM undo_shown
                UNION ALL SELECT minnex_item_id, alias_id FROM minnex_item_aliases WHERE minnex_item_id IN (SELECT id FROM undo_shown)) AS ids ON ids.photo = s.id
          JOIN faces AS f ON f.minnex_item_id = ids.item
          WHERE (f.revision_id IN (SELECT id FROM undo_revisions) OR f.file_copy_id IN (SELECT id FROM undo_copies) OR f.minnex_item_id IN (SELECT id FROM undo_item_ids))
            AND (f.detection_source = 'manual' OR f.revision_id IS s.before_revision
              OR EXISTS (SELECT 1 FROM face_answers WHERE face_id = f.id) OR EXISTS (SELECT 1 FROM face_person_rejections WHERE face_id = f.id)
              OR EXISTS (SELECT 1 FROM face_pairs_apart WHERE face_a_id = f.id) OR EXISTS (SELECT 1 FROM face_pairs_apart WHERE face_b_id = f.id)
              OR EXISTS (SELECT 1 FROM persons WHERE portrait_face_id = f.id));
        CREATE TEMP TABLE undo_faces (id TEXT PRIMARY KEY);
        INSERT OR IGNORE INTO undo_faces SELECT id FROM faces
          WHERE (minnex_item_id IN (SELECT id FROM undo_item_ids) OR revision_id IN (SELECT id FROM undo_revisions) OR file_copy_id IN (SELECT id FROM undo_copies))
            AND id NOT IN (SELECT id FROM undo_kept_faces);
        """;
    command.Parameters.AddWithValue("$job", jobId);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// Counts again, in the undo's transaction, the unfinished jobs that worked on items it took out: the counters of
  /// every subtask count only the rows left, so no lane waits for an item that went and no turn is held for one, and
  /// each such job says what went. A job left with nothing to do ends at the engine's next pass
  /// (<see cref="PipelineItemStore.FinishDrained"/>).
  /// </summary>
  private static void CountJobsAgain(SqliteCommand command, string importJobId, string now)
  {
    var jobs = new List<string>();
    foreach (var (jobId, subtaskId, _) in PipelineItemStore.SubtasksOfUnfinishedJobs(command))
    {
      if (PipelineItemStore.Recount(command, subtaskId) && !jobs.Contains(jobId))
      {
        jobs.Add(jobId);
      }
    }

    foreach (var jobId in jobs)
    {
      command.Parameters.Clear();
      command.CommandText = "SELECT EXISTS (SELECT 1 FROM job_subtask_items WHERE job_id = $job);";
      command.Parameters.AddWithValue("$job", jobId);
      var left = (long)command.ExecuteScalar()! == 1;
      PipelineJobEventStore.InsertInfo(
          command,
          jobId,
          null,
          left ? "Some of its items were taken out when an import was undone." : "Nothing is left to do: its items were taken out when an import was undone.",
          new { importJobId },
          now);
    }
  }

  /// <summary>
  /// Takes back, at the start of the engine, the persons made from names in files the library no longer has
  /// (<see cref="TakeBackOrphanedPersons(SqliteConnection, SqliteTransaction, DateTimeOffset)"/>) that an undone import
  /// left behind. Returns how many went.
  /// </summary>
  public static int TakeBackOrphanedPersons(string databasePath)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    var count = TakeBackOrphanedPersons(connection, transaction, DateTimeOffset.UtcNow);
    transaction.Commit();
    return count;
  }

  /// <summary>
  /// Takes back, in the caller's transaction, the creation of each person the engine made from a name in files when no
  /// file has the name any more (an undone import took its files out) and nothing else holds them: no face or photo of
  /// theirs, nothing the user gave them (another name, a circle, a link, a date, a home, a workplace, an answer), no
  /// person merged into them, and no change about them but their creation. Each is an engine change set that reverts
  /// the creation, so what was done no longer tells of the name, and a later file with the name makes the person
  /// again (<see cref="EmbeddedPersonNames.PersonsByName"/>). While the names of older evidence are still being read,
  /// nothing is taken back. Returns how many persons went.
  /// </summary>
  public static int TakeBackOrphanedPersons(SqliteConnection connection, SqliteTransaction transaction, DateTimeOffset now)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT done FROM file_person_name_sweep WHERE id = 1;";
    if (command.ExecuteScalar() is not 1L)
    {
      return 0;
    }

    var named = Ids(command, "SELECT DISTINCT name FROM file_person_names WHERE name IS NOT NULL;").Select(EmbeddedPersonNames.Key).ToHashSet(StringComparer.Ordinal);
    command.CommandText = "SELECT id, name FROM persons WHERE created_by = 'embedded_name' AND state = 'active' AND merged_into_person_id IS NULL AND name IS NOT NULL;";
    var orphaned = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        if (!named.Contains(EmbeddedPersonNames.Key(reader.GetString(1))))
        {
          orphaned.Add(reader.GetString(0));
        }
      }
    }

    if (orphaned.Count == 0)
    {
      return 0;
    }

    Run(command, "DROP TABLE IF EXISTS temp.orphaned_persons; CREATE TEMP TABLE orphaned_persons (id TEXT PRIMARY KEY);");
    command.CommandText = "INSERT INTO temp.orphaned_persons (id) VALUES ($id);";
    var id = command.Parameters.Add("$id", SqliteType.Text);
    foreach (var personId in orphaned)
    {
      id.Value = personId;
      command.ExecuteNonQuery();
    }

    foreach (var (table, column) in HoldingPerson)
    {
      if (TableHas(command, table, column))
      {
        Run(command, $"DELETE FROM temp.orphaned_persons WHERE EXISTS (SELECT 1 FROM \"{table}\" WHERE \"{column}\" = orphaned_persons.id);");
      }
    }

    // A person stays with any change about them but their engine creation, and with a creation that changed more.
    Run(command, """
        DELETE FROM temp.orphaned_persons WHERE NOT EXISTS (
            SELECT 1 FROM intent_changes AS c JOIN intent_change_sets AS s ON s.id = c.change_set_id
            WHERE c.person_id = orphaned_persons.id AND s.command = 'people.create' AND s.origin = 'engine');
        DELETE FROM temp.orphaned_persons WHERE EXISTS (
            SELECT 1 FROM intent_changes AS c JOIN intent_change_sets AS s ON s.id = c.change_set_id
            WHERE c.person_id = orphaned_persons.id AND NOT (s.command = 'people.create' AND s.origin = 'engine'));
        DELETE FROM temp.orphaned_persons WHERE EXISTS (
            SELECT 1 FROM intent_changes AS c JOIN intent_change_sets AS s ON s.id = c.change_set_id
            WHERE c.target_kind = 'person' AND c.target_id = orphaned_persons.id AND NOT (s.command = 'people.create' AND s.origin = 'engine'));
        DELETE FROM temp.orphaned_persons WHERE EXISTS (
            SELECT 1 FROM intent_changes WHERE target_kind = 'person_pair' AND (target_id = orphaned_persons.id OR target_id2 = orphaned_persons.id));
        DELETE FROM temp.orphaned_persons WHERE EXISTS (
            SELECT 1 FROM intent_changes AS c JOIN intent_changes AS other ON other.change_set_id = c.change_set_id
            WHERE c.person_id = orphaned_persons.id AND other.person_id IS NOT orphaned_persons.id);
        """);
    command.Parameters.Clear();
    command.CommandText = """
        SELECT DISTINCT s.rowid, s.id, s.label FROM intent_changes AS c JOIN intent_change_sets AS s ON s.id = c.change_set_id
        WHERE c.person_id IN (SELECT id FROM temp.orphaned_persons) ORDER BY s.rowid;
        """;
    var creations = new List<(string Id, string Label)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        creations.Add((reader.GetString(1), reader.GetString(2)));
      }
    }

    using (var write = new IntentWriteContext(connection, transaction, now, IntentActor.Engine, prefix => $"{prefix}_{Guid.CreateVersion7():N}"))
    {
      foreach (var (creation, label) in creations)
      {
        write.StartChangeSet(new IntentChangeSetDraft(TakeBackCommand, "revert", IntentSurface.Engine, null, null, null, null, creation));
        foreach (var change in write.ChangesOf(creation).Reverse())
        {
          write.Revert(change);
        }

        write.FinishChangeSet($"Taken back with an undone import: {label}", Array.Empty<string>());
      }
    }

    var count = Count(command, "orphaned_persons");
    Run(command, "DROP TABLE temp.orphaned_persons;");
    return count;
  }

  /// <summary>Whether a minnex item is in the library: derived rows of items merged away can name ids that are gone.</summary>
  private static bool IsActive(SqliteCommand command, string id)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT count(*) FROM minnex_items WHERE id = $id AND state = 'active';";
    command.Parameters.AddWithValue("$id", id);
    var active = (long)command.ExecuteScalar()! > 0;
    command.Parameters.Clear();
    return active;
  }

  private static void Delete(SqliteCommand command, string table, string column, string set)
  {
    if (!TableHas(command, table, column))
    {
      return;
    }

    Run(command, $"DELETE FROM {Quoted(table)} WHERE {Quoted(column)} IN (SELECT id FROM {set});");
  }

  /// <summary>A table or column name as SQL reads it, whatever quotes the name holds.</summary>
  private static string Quoted(string name) => $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

  private static bool TableHas(SqliteCommand command, string table, string column)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT count(*) FROM pragma_table_info($table) WHERE name = $column;";
    command.Parameters.AddWithValue("$table", table);
    command.Parameters.AddWithValue("$column", column);
    var has = (long)command.ExecuteScalar()! > 0;
    command.Parameters.Clear();
    return has;
  }

  private static ImportUndoPlan? Undone(SqliteCommand command, string jobId)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT u.photos, u.kept_changed, u.kept_shared, u.undone_at, COALESCE(c.copies, 0), COALESCE(c.photos, 0)
        FROM import_undos AS u LEFT JOIN import_undo_copies AS c ON c.job_id = u.job_id
        WHERE u.job_id = $job;
        """;
    command.Parameters.AddWithValue("$job", jobId);
    using var reader = command.ExecuteReader();
    var plan = reader.Read() ? new ImportUndoPlan(jobId, reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), Undone: true, UndoneAt: reader.GetString(3), Copies: reader.GetInt32(4), CopiesOf: reader.GetInt32(5)) : null;
    command.Parameters.Clear();
    return plan;
  }

  private static bool IsImport(SqliteCommand command, string jobId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT count(*) FROM jobs WHERE id = $job AND type = 'import';";
    command.Parameters.AddWithValue("$job", jobId);
    var found = (long)command.ExecuteScalar()! > 0;
    command.Parameters.Clear();
    return found;
  }

  private static int Count(SqliteCommand command, string table)
  {
    command.Parameters.Clear();
    command.CommandText = $"SELECT count(*) FROM temp.{table};";
    return (int)(long)command.ExecuteScalar()!;
  }

  private static List<string> Ids(SqliteCommand command, string sql)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    var ids = new List<string>();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  private static void Run(SqliteCommand command, string sql)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  /// <summary>What the tallies of an undone import say of it: what the undo took out and kept, and when.</summary>
  public static JsonObject UndoneJson(ImportUndoPlan plan) => new()
  {
    ["photos"] = plan.Photos,
    ["keptChanged"] = plan.KeptChanged,
    ["keptShared"] = plan.KeptShared,
    ["copies"] = plan.Copies,
    ["copiesOf"] = plan.CopiesOf,
    ["at"] = plan.UndoneAt,
  };

  /// <summary>The JSON of a plan, for the routes.</summary>
  public static object Json(ImportUndoPlan plan) => new
  {
    plan.JobId,
    plan.Photos,
    plan.KeptChanged,
    plan.KeptShared,
    plan.Copies,
    plan.CopiesOf,
    plan.Undone,
    Workouts = ImportUndoTracks.Json(plan.Workouts),
    Locations = ImportUndoTracks.Json(plan.Locations),
  };
}

/// <summary>The routes of undoing an import.</summary>
internal static class ImportUndoEndpoints
{
  /// <summary>How long undoing waits for a running import to stop.</summary>
  private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(60);

  /// <summary>The imports whose undo runs now, by library and import, with how many undos of each run.</summary>
  private static readonly Dictionary<(string DatabasePath, string JobId), int> Running = new();

  public static IEndpointRouteBuilder MapImportUndo(this IEndpointRouteBuilder app, string databasePath, EngineDerivationRequests derivations)
  {
    var cacheRoot = ThumbnailCacheRoot.Resolve(databasePath);
    app.MapMethods("/api/app/imports/{jobId}/undo", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context, string jobId) =>
        ImportUndo.Plan(databasePath, jobId) is { } plan
            ? Results.Json(ImportUndo.Json(plan))
            : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", $"Import '{jobId}' was not found."));

    app.MapPost("/api/app/imports/{jobId}/undo", async (HttpContext context, string jobId, PipelineSchedulerService scheduler, ILoggerFactory loggers, IHostApplicationLifetime lifetime) =>
    {
      var parts = await PartsOf(context);
      var events = context.RequestServices.GetService<LibraryEvents>();
      // While its photos are taken out, the import says it is being undone, also to a page opened meanwhile.
      using var undoing = parts.Photos && JobState(databasePath, jobId) is not null ? Undoing(databasePath, jobId, events) : null;
      // An undo once asked for runs to its end when the page that asked for it closes; only the engine stopping ends it.
      var stopping = lifetime.ApplicationStopping;
      // A running or paused job is stopped first, so nothing it does afterwards brings back what goes; an undo that a row
      // would stop is found before, and leaves the import as it was.
      if (parts.Photos)
      {
        if (!HasEnded(databasePath, jobId) && ImportUndo.Rehearse(databasePath, jobId, () => DateTimeOffset.UtcNow, derivations) is { } blocked)
        {
          return Blocked(context, loggers, jobId, blocked);
        }

        await Stop(databasePath, scheduler, jobId, stopping);
      }

      if (parts.Workouts && OwnJob(databasePath, jobId, ImportUndoTracks.Workouts) is { } workoutJob)
      {
        await Stop(databasePath, scheduler, workoutJob, stopping);
      }

      if (parts.Locations && OwnJob(databasePath, jobId, ImportUndoTracks.Locations) is { } locationJob)
      {
        await Stop(databasePath, scheduler, locationJob, stopping);
      }

      (ImportUndoPlan Plan, IReadOnlyList<string> Removed, IReadOnlyList<string> RemainingNeighbours, IReadOnlyList<string> Relink, IReadOnlyList<string> ThumbnailFiles, IReadOnlyList<string> GaveBack, IReadOnlyList<string> UndoItemIds)? undone;
      try
      {
        undone = ImportUndo.Undo(databasePath, jobId, () => DateTimeOffset.UtcNow, derivations, parts, context.RequestServices.GetService<PeopleService>());
      }
      catch (ImportUndoBlockedException blocked)
      {
        return Blocked(context, loggers, jobId, blocked);
      }

      if (undone is not { } result)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", $"Import '{jobId}' was not found.");
      }

      context.RequestServices.GetService<ThumbnailServingCache>()?.Clear();

      foreach (var file in result.ThumbnailFiles)
      {
        try
        {
          if (ThumbnailCacheRoot.Contains(cacheRoot, file) && File.Exists(file))
          {
            File.Delete(file);
          }
        }
        catch (IOException)
        {
          // A preview file that cannot be deleted now is left; nothing points at it any more.
        }
        catch (UnauthorizedAccessException)
        {
        }
      }

      loggers.CreateLogger("Minnex.Photos.Sidecar.ImportUndo").LogInformation(
          "Undid import {JobId}: {Removed} photos taken out, {Kept} kept; {Neighbours} photos that shared a day or a stack are worked out again.",
          jobId, result.Removed.Count, result.Plan.KeptChanged + result.Plan.KeptShared, result.RemainingNeighbours.Count);
      if (result.Removed.Count + result.GaveBack.Count > 0)
      {
        context.RequestServices.GetService<ILibraryChangeSink>()?.Publish(new LibraryChange(result.Removed.Concat(result.GaveBack).ToArray(), LibraryChangeCause.Write));
      }

      Written(events, jobId, parts, result.Plan);
      return Results.Json(ImportUndo.Json(result.Plan));
    });
    return app;
  }

  /// <summary>
  /// Tells the pages that follow the import's tallies what a written undo took out: its photos (<c>undone</c>), and its
  /// workouts or location histories (<c>tracksUndone</c>), which a page draws from its own read of them.
  /// </summary>
  internal static void Written(LibraryEvents? events, string jobId, ImportUndoParts parts, ImportUndoPlan plan)
  {
    if (parts.Photos && plan.Undone)
    {
      Tell(events, jobId, "undone", ImportUndo.UndoneJson(plan));
    }

    if ((parts.Workouts && plan.Workouts is { Undone: true }) || (parts.Locations && plan.Locations is { Undone: true }))
    {
      Tell(events, jobId, "tracksUndone", true);
    }
  }

  /// <summary>Whether an undo of the import runs now and has not taken its photos out yet.</summary>
  public static bool IsUndoing(string databasePath, string jobId)
  {
    lock (Running)
    {
      return Running.ContainsKey((databasePath, jobId));
    }
  }

  /// <summary>
  /// Says the import is being undone until the mark returned is disposed, and tells the pages that follow its tallies
  /// (<c>jobs.tallies</c>) when the undo starts and when it ends.
  /// </summary>
  internal static IDisposable Undoing(string databasePath, string jobId, LibraryEvents? events = null)
  {
    var key = (databasePath, jobId);
    lock (Running)
    {
      Running[key] = Running.GetValueOrDefault(key) + 1;
    }

    Tell(events, jobId, "undoing", true);
    return new UndoMark(() =>
    {
      lock (Running)
      {
        if (--Running[key] == 0)
        {
          Running.Remove(key);
        }
      }

      Tell(events, jobId, "undoing", false);
    });
  }

  private static void Tell(LibraryEvents? events, string jobId, string key, JsonNode value) =>
      events?.Emit(LibraryEventNames.JobTallies, new JsonObject { ["jobId"] = jobId, [key] = value });

  private sealed class UndoMark(Action end) : IDisposable
  {
    private int ended;

    public void Dispose()
    {
      if (Interlocked.Exchange(ref ended, 1) == 0)
      {
        end();
      }
    }
  }

  /// <summary>The parts the request asks to undo; every part it does not turn off.</summary>
  private static async Task<ImportUndoParts> PartsOf(HttpContext context)
  {
    try
    {
      using var document = await System.Text.Json.JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
      var root = document.RootElement;
      bool Part(string name) => root.ValueKind != System.Text.Json.JsonValueKind.Object || !root.TryGetProperty(name, out var value) || value.ValueKind != System.Text.Json.JsonValueKind.False;
      return new ImportUndoParts(Part("photos"), Part("workouts"), Part("locations"));
    }
    catch (System.Text.Json.JsonException)
    {
      return ImportUndoParts.All;
    }
  }

  private static IResult Blocked(HttpContext context, ILoggerFactory loggers, string jobId, ImportUndoBlockedException blocked)
  {
    loggers.CreateLogger("Minnex.Photos.Sidecar.ImportUndo").LogWarning("Undo of import {JobId} stopped by rows in {Tables}; nothing was changed.", jobId, string.Join(", ", blocked.Tables));
    return SidecarApi.ErrorResult(context, StatusCodes.Status409Conflict, "UNDO_BLOCKED", blocked.Message, new { tables = blocked.Tables });
  }

  private static bool HasEnded(string databasePath, string jobId) =>
      JobState(databasePath, jobId) is null or "completed" or "completed_with_errors" or "failed" or "cancelled";

  private static async Task Stop(string databasePath, PipelineSchedulerService scheduler, string jobId, CancellationToken cancellationToken)
  {
    if (HasEnded(databasePath, jobId))
    {
      return;
    }

    scheduler.CancelJob(jobId);
    var until = DateTime.UtcNow + StopWait;
    while (DateTime.UtcNow < until && JobState(databasePath, jobId) is not ("completed" or "completed_with_errors" or "failed" or "cancelled"))
    {
      await Task.Delay(250, cancellationToken);
    }
  }

  private static string? OwnJob(string databasePath, string importJobId, string part)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    return ImportUndoTracks.OwnJob(command, importJobId, part);
  }

  private static string? JobState(string databasePath, string jobId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT state FROM jobs WHERE id = $id;";
    command.Parameters.AddWithValue("$id", jobId);
    return command.ExecuteScalar() as string;
  }
}

/// <summary>An undo that a row in the library stops: the row still names a photo, file or revision it takes out. Nothing was changed.</summary>
internal sealed class ImportUndoBlockedException : Exception
{
  public ImportUndoBlockedException(IReadOnlyList<string> tables, Exception? inner = null)
      : base($"Undo stopped: {string.Join(", ", tables)} still {(tables.Count == 1 ? "refers" : "refer")} to photos or files it takes out. Nothing was changed.", inner)
  {
    Tables = tables;
  }

  /// <summary>The tables whose rows stop the undo.</summary>
  public IReadOnlyList<string> Tables { get; }
}
