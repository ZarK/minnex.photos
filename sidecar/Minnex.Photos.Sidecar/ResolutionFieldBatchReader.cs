using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The candidates of one revision, mapped from the evidence document and version they came from.
/// <paramref name="PathTime"/> is what the file's path said about its capture time, read with the
/// checks of its groups (<see cref="PathTimes"/>); <paramref name="NameTimeTrusted"/> is true when the
/// leading number of the file name was given as the time of day; <paramref name="CameraKey"/> is the
/// camera of the revision's own evidence that the checks used (<see cref="CameraQuirks.CameraKey(IEnumerable{RawMetadataFieldRow})"/>).
/// </summary>
internal sealed record ResolutionInput(int EvidenceVersion, IReadOnlyList<RawMetadataFieldRow> Candidates, MetadataEvidenceDocument Document, bool NameTimeTrusted = false, string? CameraKey = null, PathTimeReading? PathTime = null);

/// <summary>
/// Reads the stored evidence of many revisions with one query and maps each document with the
/// current mapping into the candidates that metadata resolution needs. The path of each file is read
/// with the checks of its groups: the verdicts of its folder and name groups, the series of its
/// folder and the proof of its camera, each read once per batch. The candidates of the file copy's
/// other kept revisions and of its earlier paths count only for a source that the resolved revision
/// and the current path do not give.
/// </summary>
internal static class ResolutionFieldBatchReader
{
  /// <summary>
  /// Returns the evidence version and candidates of each given file that has evidence, keyed by
  /// revision id. A file without evidence is left out.
  /// </summary>
  public static IReadOnlyDictionary<string, ResolutionInput> Read(SqliteConnection connection, IEnumerable<DiscoveredFileRow> files)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(files);
    var filesByRevision = new Dictionary<string, DiscoveredFileRow>(StringComparer.Ordinal);
    foreach (var file in files)
    {
      filesByRevision.TryAdd(file.RevisionId, file);
    }

    var inputs = new Dictionary<string, ResolutionInput>(StringComparer.Ordinal);
    var sourceFolders = new Dictionary<string, SourceFolderRow?>(StringComparer.Ordinal);
    var lookup = new PathTimeLookup(connection);
    var folders = FoldersOf(connection, filesByRevision.Values.Select(file => file.FileCopyId));
    foreach (var (revisionId, evidence) in MetadataEvidenceStore.ReadMany(connection, filesByRevision.Keys))
    {
      var file = filesByRevision[revisionId];
      var mapped = Map(file, evidence, lookup, folders.GetValueOrDefault(file.FileCopyId));
      var candidates = mapped.Candidates.ToList();
      var given = candidates.Select(Key).ToHashSet();
      AddEarlierRevisions(connection, file, mapped.PathTime, candidates, given);
      AddEarlierPaths(connection, file, candidates, given, sourceFolders, lookup);
      inputs[revisionId] = new ResolutionInput(evidence.EvidenceVersion, candidates, evidence.Document, mapped.PathTime?.Time is not null, CameraKeyOf(mapped), mapped.PathTime);
    }

    return inputs;
  }

  /// <summary>The evidence of one file mapped as resolution maps it, with the checks of its groups.</summary>
  public static MappedEvidence Map(SqliteConnection connection, DiscoveredFileRow file, StoredEvidence evidence)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(file);
    ArgumentNullException.ThrowIfNull(evidence);
    var folders = FoldersOf(connection, new[] { file.FileCopyId });
    return Map(file, evidence, new PathTimeLookup(connection), folders.GetValueOrDefault(file.FileCopyId));
  }

  private static MappedEvidence Map(DiscoveredFileRow file, StoredEvidence evidence, IPathTimeLookup lookup, (string SourceFolderId, string FolderKey) folder) =>
      MetadataEvidenceMapper.Map(
          evidence.Document,
          evidence.EvidenceVersion,
          file,
          facts => PathTimes.Read(file.EvidencePath, facts with { SourceFolderId = folder.SourceFolderId ?? string.Empty, FolderKey = folder.FolderKey ?? string.Empty }, lookup));

  /// <summary>The camera the path checks read the proof of: the camera of the file's own evidence.</summary>
  private static string? CameraKeyOf(MappedEvidence mapped) =>
      CameraQuirks.CameraKey(mapped.Candidates.Where(candidate => candidate.SourceCategory is not ("filename" or "folder" or "filesystem")));

  /// <summary>The source folder and folder key of each given file copy, read with one query.</summary>
  private static Dictionary<string, (string SourceFolderId, string FolderKey)> FoldersOf(SqliteConnection connection, IEnumerable<string> fileCopyIds)
  {
    var folders = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, source_folder_id, folder_key FROM file_copies WHERE id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(fileCopyIds.Distinct(StringComparer.Ordinal)));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      folders[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2));
    }

    return folders;
  }

  private static (string Field, string Source) Key(RawMetadataFieldRow candidate) => (candidate.NormalizedName, candidate.Source);

  /// <summary>The candidates of the file copy's active and superseded revisions, newest first, for sources not given yet.</summary>
  private static void AddEarlierRevisions(SqliteConnection connection, DiscoveredFileRow file, PathTimeReading? pathTime, List<RawMetadataFieldRow> candidates, HashSet<(string, string)> given)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT r.id, r.modified_time
        FROM file_copy_revisions AS r
        WHERE r.file_copy_id = $fileCopyId AND r.id <> $revisionId AND r.state IN ('active', 'superseded')
        ORDER BY r.seq DESC;
        """;
    command.Parameters.AddWithValue("$fileCopyId", file.FileCopyId);
    command.Parameters.AddWithValue("$revisionId", file.RevisionId);
    var earlier = new List<(string RevisionId, long ModifiedTicks)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        earlier.Add((reader.GetString(0), reader.GetInt64(1)));
      }
    }

    if (earlier.Count == 0)
    {
      return;
    }

    var evidence = MetadataEvidenceStore.ReadMany(connection, earlier.Select(entry => entry.RevisionId));
    foreach (var (revisionId, modifiedTicks) in earlier)
    {
      if (!evidence.TryGetValue(revisionId, out var stored))
      {
        continue;
      }

      // The same path: its dates are read as the resolved revision read them.
      var asOfRevision = file with { RevisionId = revisionId, FileModifiedDate = FileTimes.Format(modifiedTicks) };
      AddMissing(MetadataEvidenceMapper.Map(stored.Document, stored.EvidenceVersion, asOfRevision, pathTime is null ? null : _ => pathTime).Candidates, candidates, given);
    }
  }

  /// <summary>The file name and folder candidates of the file copy's earlier paths, newest first, for sources not given yet.</summary>
  private static void AddEarlierPaths(
      SqliteConnection connection,
      DiscoveredFileRow file,
      List<RawMetadataFieldRow> candidates,
      HashSet<(string, string)> given,
      Dictionary<string, SourceFolderRow?> sourceFolders,
      IPathTimeLookup lookup)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT seq, source_folder_id, relative_path
        FROM file_copy_paths
        WHERE file_copy_id = $fileCopyId AND left_at IS NOT NULL
        ORDER BY seq DESC;
        """;
    command.Parameters.AddWithValue("$fileCopyId", file.FileCopyId);
    var paths = new List<(int Seq, string SourceFolderId, string RelativePath)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        paths.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
      }
    }

    foreach (var (seq, sourceFolderId, relativePath) in paths)
    {
      if (!sourceFolders.TryGetValue(sourceFolderId, out var folder))
      {
        folder = SourceFolders.Find(connection, sourceFolderId);
        sourceFolders[sourceFolderId] = folder;
      }

      if (folder is null || string.Equals(relativePath, file.RelativePath, StringComparison.Ordinal))
      {
        continue;
      }

      var evidencePath = PathKeys.EvidencePath(folder.ParentFolderNames, folder.RootName, relativePath);
      var name = Path.GetFileName(relativePath);
      var reading = PathTimes.Read(evidencePath, new PathTimeFacts(sourceFolderId, PathKeys.Keys(relativePath, folder.IgnoresCase).FolderKey, null, null, Array.Empty<string>()), lookup);
      var rows = reading.Candidates(evidencePath).Select((field, index) => new RawMetadataFieldRow(
          string.Create(CultureInfo.InvariantCulture, $"path:{seq}/{field.Source}#{index}"),
          field.NormalizedName,
          field.NormalizedValue,
          field.ValueType,
          field.RawValue,
          field.Source,
          field.SourceCategory,
          field.ExtractedByAdapter,
          name,
          field.ConfidenceHint,
          field.RecordRelationship,
          candidates.Count + index)).ToArray();
      AddMissing(rows, candidates, given);
    }
  }

  private static void AddMissing(IEnumerable<RawMetadataFieldRow> earlier, List<RawMetadataFieldRow> candidates, HashSet<(string, string)> given)
  {
    var added = new List<RawMetadataFieldRow>();
    foreach (var candidate in earlier)
    {
      if (!given.Contains(Key(candidate)))
      {
        added.Add(candidate with { FieldIndex = candidates.Count + added.Count });
      }
    }

    foreach (var candidate in added)
    {
      given.Add(Key(candidate));
    }

    candidates.AddRange(added);
  }
}
