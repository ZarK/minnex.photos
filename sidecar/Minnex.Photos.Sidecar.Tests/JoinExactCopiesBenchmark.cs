using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// What copies first costs the engine writer: Join Exact Copies decides every new file of an import in the writer,
/// against a library of 72,000 and of 1,000,000 photos. An import of 20,000 files is decided in claims of 256: its own
/// photos (a lookup that finds nothing), copies of library photos and copies of the import's own photos (a lookup and
/// the join). The join is set against what joining the same copy by a merge costs the writer. Then 10,000 files of one
/// picture, such as a blank frame or a sticker kept many times: the last of them must cost the writer what the first do.
/// Last, undoing the import, which holds the write turn: its photos go and the library's photos give back its files.
/// </summary>
internal static class JoinExactCopiesBenchmark
{
  private const int Claim = 256;
  private const string LibraryAt = "2020-01-01T00:00:00.000Z";
  private const string ImportAt = "2026-01-01T00:00:00.000Z";

  private const int Identical = 10_000;

  public static void Run()
  {
    Measure(72_000, 20_000, merges: 2_000);
    Measure(1_000_000, 20_000, merges: 2_000);
  }

  private static void Measure(int libraryPhotos, int importFiles, int merges)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "photos");
    // One file of each scan makes the source folders and the jobs the bulk rows name.
    LibraryTestRecords.SeedFiles(database.Path, "job_library", Path.Combine(root, "library"), new[] { ("seed_library", "seed.jpg", 1L) });
    LibraryTestRecords.SeedFiles(database.Path, "job_import", Path.Combine(root, "import"), new[] { ("seed_import", "seed.jpg", 1L) });
    LibraryTestRecords.EnsureJob(database.Path, "job_import", CopyStageContracts.JoinExactCopiesStageId.Value);
    var clock = Stopwatch.StartNew();
    var kinds = Seed(database.Path, libraryPhotos, importFiles, merges);
    Console.WriteLine(Invariant($"Join Exact Copies at {libraryPhotos:N0} photos: seeded the library and an import of {kinds.Count:N0} files in {clock.Elapsed.TotalSeconds:F0} s."));

    var executor = new JoinExactCopiesStageExecutor(database.Path);
    var photos = Decide(database.Path, executor, kinds.Where(entry => entry.Index < importFiles && entry.Kind == Kind.Photo).Select(entry => entry.Index).ToArray(), CopyDecisions.Photo);
    // The copies of the import's photos are read after them.
    var fingerprints = Fingerprint(database.Path, kinds.Where(entry => entry.Kind == Kind.CopyOfImport).Select(entry => entry.Index).ToArray());
    var libraryCopies = Decide(database.Path, executor, kinds.Where(entry => entry.Index < importFiles && entry.Kind == Kind.CopyOfLibrary).Select(entry => entry.Index).ToArray(), CopyDecisions.Copy);
    var importCopies = Decide(database.Path, executor, kinds.Where(entry => entry.Index < importFiles && entry.Kind == Kind.CopyOfImport).Select(entry => entry.Index).ToArray(), CopyDecisions.Copy);
    var merged = Merge(database.Path, kinds.Where(entry => entry.Index >= importFiles && entry.Index < importFiles + merges).ToArray(), libraryPhotos);
    Console.WriteLine(Invariant(
        $"  writer per file: a photo of its own {photos:F1} µs, a copy of a library photo {libraryCopies:F1} µs, a copy of a photo of the import {importCopies:F1} µs; for scale, its fingerprint {fingerprints:F1} µs and joining a copy by a merge {merged:F1} µs."));

    // Each run of the step finds the photo of the picture once; its other files are decided in the same lane.
    var identical = kinds.Where(entry => entry.Index >= importFiles + merges).Select(entry => entry.Index).ToArray();
    var first = Decide(database.Path, executor, identical.Take(1_000).ToArray(), CopyDecisions.Copy);
    Decide(database.Path, executor, identical.Skip(1_000).Take(Identical - 2_000).ToArray(), CopyDecisions.Copy);
    var last = Decide(database.Path, executor, identical.Skip(Identical - 1_000).ToArray(), CopyDecisions.Copy);
    Console.WriteLine(Invariant($"  {Identical:N0} files of one picture: the first thousand {first:F1} µs per file, the last thousand {last:F1} µs per file."));

    // Undoing the import, in one write turn: its own photos go, and the library's photos give back its files.
    clock.Restart();
    var undone = ImportUndo.Undo(database.Path, "job_import", () => DateTimeOffset.Parse(ImportAt, System.Globalization.CultureInfo.InvariantCulture), new EngineDerivationRequests(database.Path))!.Value;
    var undoTime = clock.Elapsed;
    var left = ThumbnailTestSupport.Scalar<long>(database.Path, "SELECT COUNT(*) FROM file_copies;");
    var counted = ThumbnailTestSupport.Scalar<long>(database.Path, "SELECT SUM(file_copy_count) FROM minnex_items;");
    if (left != libraryPhotos + 1 || counted != left)
    {
      throw new InvalidOperationException($"Undoing the import should leave the library's {libraryPhotos + 1:N0} files, each counted by its photo; {left:N0} are left and {counted:N0} counted.");
    }

    Console.WriteLine(Invariant($"  undoing the import: {undoTime.TotalSeconds:F1} s to take out {undone.Removed.Count:N0} photos and give back its files from {undone.GaveBack.Count:N0} library photos."));
  }

  private enum Kind
  {
    Photo,
    CopyOfLibrary,
    CopyOfImport,
  }

  /// <summary>
  /// The library's photos, each one file with a fingerprint of its own, and the import's new files: one in four a copy
  /// of a library photo, one in four a copy of the import's photo before it, the rest photos of their own; the files
  /// after them are copies of library photos for the merges, and then the files of one library picture.
  /// </summary>
  private static IReadOnlyList<(int Index, Kind Kind)> Seed(string databasePath, int libraryPhotos, int importFiles, int merges)
  {
    using var connection = ThumbnailTestSupport.OpenConnection(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT source_folder_id FROM file_copies WHERE id = 'file_copy_seed_library';";
    var libraryFolder = (string)command.ExecuteScalar()!;
    command.CommandText = "SELECT source_folder_id FROM file_copies WHERE id = 'file_copy_seed_import';";
    var importFolder = (string)command.ExecuteScalar()!;
    command.CommandText = "SELECT job_source_folder_id FROM discovered_files WHERE id = 'discovered_file_seed_import';";
    var jobFolder = (string)command.ExecuteScalar()!;
    using var insert = new FileInserts(connection, transaction);
    for (var index = 0; index < libraryPhotos; index++)
    {
      insert.File($"l{index}", libraryFolder, $"{index / 1000}/IMG_{index}.jpg", Hash($"l{index}"), LibraryAt, null);
    }

    var kinds = new List<(int, Kind)>(importFiles + merges + Identical);
    for (var index = 0; index < importFiles + merges + Identical; index++)
    {
      var kind = index >= importFiles ? Kind.CopyOfLibrary : (index % 4) switch { 0 => Kind.CopyOfLibrary, 3 => Kind.CopyOfImport, _ => Kind.Photo };
      var hash = kind switch
      {
        Kind.CopyOfLibrary when index >= importFiles + merges => Hash("l1"),
        Kind.CopyOfLibrary => Hash($"l{(int)((index * 7919L) % libraryPhotos)}"),
        Kind.CopyOfImport => null,
        _ => Hash($"i{index}"),
      };
      insert.File($"i{index}", importFolder, $"{index / 1000}/DSC_{index}.jpg", hash, ImportAt, jobFolder);
      kinds.Add((index, kind));
    }

    transaction.Commit();
    return kinds;
  }

  /// <summary>Decides the import's files at these indexes in claims, as the engine writer does; returns the writer's µs per file.</summary>
  private static double Decide(string databasePath, JoinExactCopiesStageExecutor executor, IReadOnlyList<int> indexes, string expected)
  {
    using var jobParams = JsonDocument.Parse("{}");
    var context = new StageLaneContext(databasePath, "job_import", LibraryTestRecords.SubtaskId("job_import", CopyStageContracts.JoinExactCopiesStageId.Value), CopyStageContracts.JoinExactCopiesStageId, PipelineExecutionClass.StreamingItemWorker, jobParams.RootElement.Clone(), 0, (_, _) => { });
    using var lane = executor.OpenLane(context);
    using var connection = PipelineSqlite.OpenWriter(databasePath);
    var writer = TimeSpan.Zero;
    for (var start = 0; start < indexes.Count; start += Claim)
    {
      var items = indexes.Skip(start).Take(Claim).Select(index => new PipelineWorkItem($"item_i{index}", index, null, $"discovered_file_i{index}", $"minnex_item_i{index}")).ToArray();
      var commit = lane.ExecuteBatch(items, CancellationToken.None);
      var clock = Stopwatch.StartNew();
      using var transaction = connection.BeginTransaction(deferred: false);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      var results = commit(command);
      transaction.Commit();
      writer += clock.Elapsed;
      if (results.FirstOrDefault(result => !result.Result.Success || result.Result.OutputFields![CopyStageContracts.CopyDecisionField.Value] != expected) is { } wrong)
      {
        throw new InvalidOperationException($"Item {wrong.ItemId} should be decided {expected}; got {(wrong.Result.Success ? wrong.Result.OutputFields![CopyStageContracts.CopyDecisionField.Value] : wrong.Result.ErrorMessage)}.");
      }
    }

    return writer.TotalMicroseconds / indexes.Count;
  }

  /// <summary>Joins copies of library photos by merging their minnex items into the photos, in claims; returns the writer's µs per copy.</summary>
  private static double Merge(string databasePath, IReadOnlyList<(int Index, Kind Kind)> copies, int libraryPhotos)
  {
    var service = new MinnexItemService(databasePath);
    using var connection = PipelineSqlite.OpenWriter(databasePath);
    var writer = TimeSpan.Zero;
    for (var start = 0; start < copies.Count; start += Claim)
    {
      var clock = Stopwatch.StartNew();
      using var transaction = connection.BeginTransaction(deferred: false);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      foreach (var (index, _) in copies.Skip(start).Take(Claim))
      {
        var photo = $"minnex_item_l{(int)((index * 7919L) % libraryPhotos)}";
        if (service.Merge(command, photo, $"minnex_item_i{index}", "copy_detection", ImportAt) != photo)
        {
          throw new InvalidOperationException($"The copy i{index} should merge into {photo}.");
        }
      }

      transaction.Commit();
      writer += clock.Elapsed;
    }

    return writer.TotalMicroseconds / copies.Count;
  }

  /// <summary>
  /// Writes the fingerprints of the copies of the import's photos, each the bytes of the file before it, as the
  /// fingerprint step writes them, in claims; returns the writer's µs per file.
  /// </summary>
  private static double Fingerprint(string databasePath, IReadOnlyList<int> copies)
  {
    var repository = new FingerprintRepository(databasePath);
    using var connection = PipelineSqlite.OpenWriter(databasePath);
    var writer = TimeSpan.Zero;
    for (var start = 0; start < copies.Count; start += Claim)
    {
      var writes = copies.Skip(start).Take(Claim).Select(index =>
      {
        var hash = Hash($"i{index - 1}");
        return ($"file_copy_revision_i{index}", new FingerprintWrite(hash, Convert.ToHexStringLower(hash), 0, FingerprintHashStatus.Complete, 2_000_000));
      }).ToArray();
      var clock = Stopwatch.StartNew();
      using var transaction = connection.BeginTransaction(deferred: false);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      repository.ReplaceFingerprints(command, writes);
      transaction.Commit();
      writer += clock.Elapsed;
    }

    return writer.TotalMicroseconds / copies.Count;
  }

  private static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

  private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

  /// <summary>The rows of one file as a scan writes them, with its fingerprint, through prepared statements.</summary>
  private sealed class FileInserts : IDisposable
  {
    private readonly SqliteCommand item;
    private readonly SqliteCommand copy;
    private readonly SqliteCommand revision;
    private readonly SqliteCommand fingerprint;
    private readonly SqliteCommand discovered;

    public FileInserts(SqliteConnection connection, SqliteTransaction transaction)
    {
      item = Prepare(connection, transaction, "INSERT INTO minnex_items (id, canonical_file_copy_id, shown_revision_id, display_name, created_at, updated_at) VALUES ($item, $copy, $revision, $name, $at, $at);");
      copy = Prepare(connection, transaction, """
          INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
          VALUES ($copy, $folder, $path, $folderKey, $nameKey, 'jpg', $item, 'present', 2000000, 0, $revision, $at, $at);
          """);
      revision = Prepare(connection, transaction, "INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at) VALUES ($revision, $copy, 1, 'active', 2000000, 0, $at);");
      fingerprint = Prepare(connection, transaction, "INSERT INTO fingerprints (revision_id, content_hash, content_hash_hex, fast_hash, hash_status, bytes_hashed, hashed_at) VALUES ($revision, $hash, $hex, 0, 'complete', 2000000, $at);");
      discovered = Prepare(connection, transaction, """
          INSERT INTO discovered_files (id, job_id, job_source_folder_id, file_copy_id, revision_id, outcome, relative_path, file_size, file_modified_date, file_format, discovered_at)
          VALUES ($discovered, 'job_import', $jobFolder, $copy, $revision, 'new', $path, 2000000, $at, 'jpg', $at);
          """);
    }

    /// <summary>One file; without <paramref name="hash"/> it is not read yet.</summary>
    public void File(string key, string folder, string path, byte[]? hash, string at, string? jobFolder)
    {
      var slash = path.LastIndexOf('/');
      Run(item, ("$item", $"minnex_item_{key}"), ("$copy", $"file_copy_{key}"), ("$revision", $"file_copy_revision_{key}"), ("$name", path[(slash + 1)..]), ("$at", at));
      Run(copy, ("$copy", $"file_copy_{key}"), ("$folder", folder), ("$path", path), ("$folderKey", path[..slash]), ("$nameKey", path[(slash + 1)..].ToLowerInvariant()), ("$item", $"minnex_item_{key}"), ("$revision", $"file_copy_revision_{key}"), ("$at", at));
      Run(revision, ("$revision", $"file_copy_revision_{key}"), ("$copy", $"file_copy_{key}"), ("$at", at));
      if (hash is not null)
      {
        Fingerprint(key, hash, at);
      }
      if (jobFolder is not null)
      {
        Run(discovered, ("$discovered", $"discovered_file_{key}"), ("$jobFolder", jobFolder), ("$copy", $"file_copy_{key}"), ("$revision", $"file_copy_revision_{key}"), ("$path", path), ("$at", at));
      }
    }

    private void Fingerprint(string key, byte[] hash, string at) =>
        Run(fingerprint, ("$revision", $"file_copy_revision_{key}"), ("$hash", hash), ("$hex", Convert.ToHexStringLower(hash)), ("$at", at));

    public void Dispose()
    {
      item.Dispose();
      copy.Dispose();
      revision.Dispose();
      fingerprint.Dispose();
      discovered.Dispose();
    }

    private static SqliteCommand Prepare(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
      var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = sql;
      return command;
    }

    private static void Run(SqliteCommand command, params (string Name, object Value)[] parameters)
    {
      command.Parameters.Clear();
      foreach (var (name, value) in parameters)
      {
        command.Parameters.AddWithValue(name, value);
      }

      command.ExecuteNonQuery();
    }
  }
}
