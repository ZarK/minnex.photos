using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What explicit metadata states about a file copy, read at the revision it names: the file copy is an original, or an
/// edited version, with the original's file copy when the library holds it.
/// </summary>
internal sealed record VersionStatement(string FileCopyId, string RevisionId, string Source, string Statement, string? OriginalFileCopyId);

/// <summary>
/// The statements of explicit metadata that a file copy is an original or an edited version
/// (<c>file_copy_version_statements</c>). They come from five stored sources, never from a software tag or record flag:
/// a Picasa <c>.picasaoriginals</c> folder (<see cref="PicasaOriginals"/>), an osxphotos export record's
/// <c>exported_variant</c> (<see cref="Osxphotos"/>), Apple's edited file name with its own <c>.AAE</c> companion
/// (<see cref="AppleEdited"/>), Google Takeout's <c>-edited</c> file beside a Takeout JSON (<see cref="GoogleTakeout"/>),
/// and a derived file whose XMP carries a plain-text <c>DerivedFrom</c> parent name or <c>OriginalDocumentID</c> with
/// structured <c>DerivedFrom</c> ids (<see cref="Xmp"/>). Both directions are read, so the order in which the two files
/// arrive does not matter.
/// </summary>
internal static partial class VersionStatements
{
  public const string PicasaOriginals = "picasa_originals";
  public const string Osxphotos = "osxphotos";
  public const string AppleEdited = "apple_edited";
  public const string GoogleTakeout = "google_takeout";
  public const string Xmp = "xmp";
  public const string Original = "original";
  public const string EditedVersion = "edited_version";

  /// <summary>The sources that <see cref="Find"/> evaluates and <see cref="Upsert"/> replaces on sweep.</summary>
  public static IReadOnlyList<string> SweptSources { get; } = new[] { PicasaOriginals, Osxphotos, AppleEdited, GoogleTakeout, Xmp };

  private static readonly IReadOnlyDictionary<string, string> OsxphotosEditedVariants = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["original"] = "edited",
    ["live"] = "edited_live",
  };

  private static readonly IReadOnlyDictionary<string, string> OsxphotosOriginalVariants = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["edited"] = "original",
    ["edited_live"] = "live",
  };

  private sealed record SweptFile(
      string Id,
      string SourceFolderId,
      string RelativePath,
      string FolderKey,
      string NameKey,
      string RevisionId,
      bool IgnoresCase,
      string? CompanionStamp);

  /// <summary>The statements about the given file copies and the file copies they name, each file copy and source once, by file copy id.</summary>
  public static IReadOnlyList<VersionStatement> Find(SqliteConnection connection, IReadOnlyCollection<string> fileCopyIds, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(fileCopyIds);
    if (fileCopyIds.Count == 0)
    {
      return Array.Empty<VersionStatement>();
    }

    var evaluationIds = LoadEvaluationIds(connection, fileCopyIds, transaction);
    var files = LoadFiles(connection, evaluationIds, transaction);
    if (files.Count == 0)
    {
      return Array.Empty<VersionStatement>();
    }

    var found = new Dictionary<(string FileCopyId, string Source), VersionStatement>();
    void Add(VersionStatement statement) => found.TryAdd((statement.FileCopyId, statement.Source), statement);

    FindPicasa(connection, transaction, files, Add);
    FindOsxphotos(connection, transaction, evaluationIds, files, Add);
    FindAppleEdited(connection, transaction, files, Add);
    var derivationFacts = LoadDerivationFacts(connection, transaction, evaluationIds);
    FindGoogleTakeout(connection, transaction, files, derivationFacts, Add);
    FindXmp(connection, transaction, files, derivationFacts, Add);

    return found.Values
        .OrderBy(statement => statement.FileCopyId, StringComparer.Ordinal)
        .ThenBy(statement => statement.Source, StringComparer.Ordinal)
        .ToArray();
  }

  /// <summary>The original stem named by an Apple edited stem (<c>IMG_E1234</c> or <c>&lt;stem&gt;_edited</c>), or null.</summary>
  internal static string? AppleOriginalStem(string stem) => MetadataSidecarDetector.AppleOriginalStem(stem);

  /// <summary>The Apple edited stems that could name <paramref name="stem"/> as their original.</summary>
  internal static IReadOnlyList<string> AppleEditedStems(string stem) => MetadataSidecarDetector.AppleEditedStems(stem);

  private static IReadOnlyCollection<string> LoadEvaluationIds(
      SqliteConnection connection,
      IReadOnlyCollection<string> fileCopyIds,
      SqliteTransaction? transaction)
  {
    var ids = new HashSet<string>(fileCopyIds, StringComparer.Ordinal);
    using var read = connection.CreateCommand();
    read.Transaction = transaction;
    read.CommandText = """
        SELECT DISTINCT file_copy_id
        FROM file_copy_version_statements
        WHERE source IN (SELECT value FROM json_each($sources))
          AND original_file_copy_id IN (SELECT value FROM json_each($ids));
        """;
    read.Parameters.AddWithValue("$sources", JsonSerializer.Serialize(SweptSources));
    read.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(fileCopyIds));
    using var reader = read.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids.Count == fileCopyIds.Count ? fileCopyIds : ids;
  }

  private static List<SweptFile> LoadFiles(SqliteConnection connection, IReadOnlyCollection<string> fileCopyIds, SqliteTransaction? transaction)
  {
    var files = new List<SweptFile>();
    using var read = connection.CreateCommand();
    read.Transaction = transaction;
    read.CommandText = """
        SELECT c.id, c.source_folder_id, c.relative_path, c.folder_key, c.name_key, c.active_revision_id, s.ignores_case, st.stamp
        FROM file_copies AS c
        JOIN source_folders AS s ON s.id = c.source_folder_id
        LEFT JOIN companion_file_stamps AS st ON st.file_copy_id = c.id
        WHERE c.id IN (SELECT value FROM json_each($ids)) AND c.active_revision_id IS NOT NULL
        ORDER BY c.id;
        """;
    read.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(fileCopyIds));
    using var reader = read.ExecuteReader();
    while (reader.Read())
    {
      files.Add(new SweptFile(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          reader.GetString(3),
          reader.GetString(4),
          reader.GetString(5),
          reader.GetInt64(6) != 0,
          reader.IsDBNull(7) ? null : reader.GetString(7)));
    }

    return files;
  }

  private static void FindPicasa(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyList<SweptFile> files, Action<VersionStatement> add)
  {
    using var lookup = connection.CreateCommand();
    lookup.Transaction = transaction;
    lookup.CommandText = """
        SELECT id, active_revision_id FROM file_copies
        WHERE source_folder_id = $source AND folder_key = $folder AND name_key = $name AND state = 'present' AND active_revision_id IS NOT NULL;
        """;
    var sourceParameter = lookup.Parameters.Add("$source", SqliteType.Text);
    var folderParameter = lookup.Parameters.Add("$folder", SqliteType.Text);
    var nameParameter = lookup.Parameters.Add("$name", SqliteType.Text);
    lookup.Prepare();
    (string Id, string RevisionId)? Present(string sourceFolderId, string folderKey, string nameKey)
    {
      sourceParameter.Value = sourceFolderId;
      folderParameter.Value = folderKey;
      nameParameter.Value = nameKey;
      using var reader = lookup.ExecuteReader();
      return reader.Read() ? (reader.GetString(0), reader.GetString(1)) : null;
    }

    // The folders just inside a folder whose names start with a dot sort from "<folder>/." up to "<folder>//", so the
    // originals folder is found in any letter case also where path keys keep the case of the folder on disk.
    using var originals = connection.CreateCommand();
    originals.Transaction = transaction;
    originals.CommandText = """
        SELECT id, active_revision_id, folder_key FROM file_copies
        WHERE source_folder_id = $source AND folder_key >= $from AND folder_key < $to AND name_key = $name
          AND state = 'present' AND active_revision_id IS NOT NULL
        ORDER BY folder_key;
        """;
    var originalsSource = originals.Parameters.Add("$source", SqliteType.Text);
    var originalsFrom = originals.Parameters.Add("$from", SqliteType.Text);
    var originalsTo = originals.Parameters.Add("$to", SqliteType.Text);
    var originalsName = originals.Parameters.Add("$name", SqliteType.Text);
    originals.Prepare();
    (string Id, string RevisionId)? OriginalIn(string sourceFolderId, string folderKey, string nameKey)
    {
      var prefix = folderKey.Length == 0 ? string.Empty : folderKey + "/";
      originalsSource.Value = sourceFolderId;
      originalsFrom.Value = prefix + ".";
      originalsTo.Value = prefix + "/";
      originalsName.Value = nameKey;
      using var reader = originals.ExecuteReader();
      while (reader.Read())
      {
        if (DiscoveryFolderRules.ReadAlthoughHidden(reader.GetString(2)[prefix.Length..]))
        {
          return (reader.GetString(0), reader.GetString(1));
        }
      }

      return null;
    }

    foreach (var file in files)
    {
      var folder = PathKeys.Split(file.RelativePath).Folder;
      var folderName = folder[(folder.LastIndexOf('/') + 1)..];
      if (DiscoveryFolderRules.ReadAlthoughHidden(folderName))
      {
        // A file in Picasa's originals is an original; the file with its name in the folder above is its edited version.
        add(new VersionStatement(file.Id, file.RevisionId, PicasaOriginals, Original, null));
        var slash = file.FolderKey.LastIndexOf('/');
        var parentKey = slash < 0 ? string.Empty : file.FolderKey[..slash];
        if (Present(file.SourceFolderId, parentKey, file.NameKey) is { } edited)
        {
          add(new VersionStatement(edited.Id, edited.RevisionId, PicasaOriginals, EditedVersion, file.Id));
        }

        continue;
      }

      // A file whose name Picasa's originals folder beside it holds is the edited version of that file.
      if (OriginalIn(file.SourceFolderId, file.FolderKey, file.NameKey) is { } original)
      {
        add(new VersionStatement(original.Id, original.RevisionId, PicasaOriginals, Original, null));
        add(new VersionStatement(file.Id, file.RevisionId, PicasaOriginals, EditedVersion, original.Id));
      }
    }
  }

  private static void FindOsxphotos(
      SqliteConnection connection,
      SqliteTransaction? transaction,
      IReadOnlyCollection<string> fileCopyIds,
      IReadOnlyList<SweptFile> files,
      Action<VersionStatement> add)
  {
    var records = new Dictionary<string, (string AppleUuid, string Variant)>(StringComparer.Ordinal);
    using (var read = connection.CreateCommand())
    {
      read.Transaction = transaction;
      read.CommandText = """
          SELECT c.id, a.apple_uuid, json_extract(a.record, '$.exported_variant')
          FROM file_copies AS c
          JOIN apple_photos_records AS a ON a.revision_id = c.active_revision_id
          WHERE c.id IN (SELECT value FROM json_each($ids));
          """;
      read.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(fileCopyIds));
      using var reader = read.ExecuteReader();
      while (reader.Read())
      {
        if (!reader.IsDBNull(2))
        {
          var variant = reader.GetString(2);
          if (OsxphotosOriginalVariants.ContainsKey(variant) || OsxphotosEditedVariants.ContainsKey(variant))
          {
            records[reader.GetString(0)] = (reader.GetString(1), variant);
          }
        }
      }
    }

    if (records.Count == 0)
    {
      return;
    }

    using var lookup = connection.CreateCommand();
    lookup.Transaction = transaction;
    lookup.CommandText = """
        SELECT c.id, c.active_revision_id
        FROM apple_photos_records AS a INDEXED BY idx_apple_photos_records_uuid
        CROSS JOIN file_copies AS c INDEXED BY idx_file_copies_active_revision
            ON c.active_revision_id = a.revision_id AND c.active_revision_id IS NOT NULL
        WHERE a.apple_uuid = $uuid
          AND json_extract(a.record, '$.exported_variant') = $variant
          AND c.source_folder_id = $source
          AND c.folder_key = $folder
          AND c.state = 'present'
          AND c.id <> $self;
        """;
    var uuidParameter = lookup.Parameters.Add("$uuid", SqliteType.Text);
    var variantParameter = lookup.Parameters.Add("$variant", SqliteType.Text);
    var sourceParameter = lookup.Parameters.Add("$source", SqliteType.Text);
    var folderParameter = lookup.Parameters.Add("$folder", SqliteType.Text);
    var selfParameter = lookup.Parameters.Add("$self", SqliteType.Text);
    lookup.Prepare();
    (string Id, string RevisionId)? Partner(string appleUuid, string variant, SweptFile self)
    {
      uuidParameter.Value = appleUuid;
      variantParameter.Value = variant;
      sourceParameter.Value = self.SourceFolderId;
      folderParameter.Value = self.FolderKey;
      selfParameter.Value = self.Id;
      (string Id, string RevisionId)? best = null;
      using var reader = lookup.ExecuteReader();
      while (reader.Read())
      {
        var id = reader.GetString(0);
        if (best is null || string.CompareOrdinal(id, best.Value.Id) < 0)
        {
          best = (id, reader.GetString(1));
        }
      }

      return best;
    }

    foreach (var file in files)
    {
      if (!records.TryGetValue(file.Id, out var record))
      {
        continue;
      }

      if (OsxphotosOriginalVariants.TryGetValue(record.Variant, out var originalVariant))
      {
        var original = Partner(record.AppleUuid, originalVariant, file);
        add(new VersionStatement(file.Id, file.RevisionId, Osxphotos, EditedVersion, original?.Id));
        if (original is { } foundOriginal)
        {
          add(new VersionStatement(foundOriginal.Id, foundOriginal.RevisionId, Osxphotos, Original, null));
        }

        continue;
      }

      if (OsxphotosEditedVariants.TryGetValue(record.Variant, out var editedVariant)
          && Partner(record.AppleUuid, editedVariant, file) is { } edited)
      {
        add(new VersionStatement(file.Id, file.RevisionId, Osxphotos, Original, null));
        add(new VersionStatement(edited.Id, edited.RevisionId, Osxphotos, EditedVersion, file.Id));
      }
    }
  }

  private static void FindAppleEdited(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyList<SweptFile> files, Action<VersionStatement> add)
  {
    using var byStem = connection.CreateCommand();
    byStem.Transaction = transaction;
    byStem.CommandText = """
        SELECT c.id, c.active_revision_id, c.relative_path
        FROM file_copies AS c
        WHERE c.source_folder_id = $source
          AND c.folder_key = $folder
          AND c.name_key >= $from
          AND c.name_key < $to
          AND c.state = 'present'
          AND c.active_revision_id IS NOT NULL
          AND c.id <> $self
        ORDER BY c.id;
        """;
    var stemSource = byStem.Parameters.Add("$source", SqliteType.Text);
    var stemFolder = byStem.Parameters.Add("$folder", SqliteType.Text);
    var stemFrom = byStem.Parameters.Add("$from", SqliteType.Text);
    var stemTo = byStem.Parameters.Add("$to", SqliteType.Text);
    var stemSelf = byStem.Parameters.Add("$self", SqliteType.Text);
    byStem.Prepare();
    (string Id, string RevisionId)? OriginalByStem(SweptFile self, string wantedStem)
    {
      var key = PathKeys.Key(wantedStem, self.IgnoresCase);
      stemSource.Value = self.SourceFolderId;
      stemFolder.Value = self.FolderKey;
      stemFrom.Value = key + ".";
      stemTo.Value = key + "/";
      stemSelf.Value = self.Id;
      using var reader = byStem.ExecuteReader();
      while (reader.Read())
      {
        if (string.Equals(StemOf(reader.GetString(2)), wantedStem, StringComparison.Ordinal))
        {
          return (reader.GetString(0), reader.GetString(1));
        }
      }

      return null;
    }

    using var editedByStem = connection.CreateCommand();
    editedByStem.Transaction = transaction;
    editedByStem.CommandText = """
        SELECT c.id, c.active_revision_id, c.relative_path, st.stamp
        FROM file_copies AS c
        JOIN companion_file_stamps AS st ON st.file_copy_id = c.id
        WHERE c.source_folder_id = $source
          AND c.folder_key = $folder
          AND c.name_key >= $from
          AND c.name_key < $to
          AND c.state = 'present'
          AND c.active_revision_id IS NOT NULL
          AND c.id <> $self
        ORDER BY c.id;
        """;
    var editedSource = editedByStem.Parameters.Add("$source", SqliteType.Text);
    var editedFolder = editedByStem.Parameters.Add("$folder", SqliteType.Text);
    var editedFrom = editedByStem.Parameters.Add("$from", SqliteType.Text);
    var editedTo = editedByStem.Parameters.Add("$to", SqliteType.Text);
    var editedSelf = editedByStem.Parameters.Add("$self", SqliteType.Text);
    editedByStem.Prepare();
    (string Id, string RevisionId)? EditedByStem(SweptFile self, string wantedStem)
    {
      var key = PathKeys.Key(wantedStem, self.IgnoresCase);
      editedSource.Value = self.SourceFolderId;
      editedFolder.Value = self.FolderKey;
      editedFrom.Value = key + ".";
      editedTo.Value = key + "/";
      editedSelf.Value = self.Id;
      using var reader = editedByStem.ExecuteReader();
      while (reader.Read())
      {
        if (string.Equals(StemOf(reader.GetString(2)), wantedStem, StringComparison.Ordinal) && HasAae(reader.GetString(3)))
        {
          return (reader.GetString(0), reader.GetString(1));
        }
      }

      return null;
    }

    foreach (var file in files)
    {
      var stem = StemOf(file.RelativePath);
      if (AppleOriginalStem(stem) is { } originalStem && HasAae(file.CompanionStamp))
      {
        var original = OriginalByStem(file, originalStem);
        add(new VersionStatement(file.Id, file.RevisionId, AppleEdited, EditedVersion, original?.Id));
        if (original is { } foundOriginal)
        {
          add(new VersionStatement(foundOriginal.Id, foundOriginal.RevisionId, AppleEdited, Original, null));
        }
      }

      foreach (var editedStem in AppleEditedStems(stem))
      {
        if (EditedByStem(file, editedStem) is { } edited)
        {
          add(new VersionStatement(file.Id, file.RevisionId, AppleEdited, Original, null));
          add(new VersionStatement(edited.Id, edited.RevisionId, AppleEdited, EditedVersion, file.Id));
        }
      }
    }
  }

  private static string StemOf(string relativePath)
  {
    var name = PathKeys.Split(relativePath).Name;
    var dot = name.LastIndexOf('.');
    return dot < 0 ? name : name[..dot];
  }

  private static bool HasAae(string? stamp) =>
      stamp is not null
      && (HasStampTag(stamp, "aae")
          || HasStampTag(stamp, "edited_aae")
          || HasStampTag(stamp, "edited_aae_o"));

  private static bool HasStampTag(string stamp, string tag)
  {
    var prefix = tag + "=";
    return stamp.StartsWith(prefix, StringComparison.Ordinal)
        || stamp.Contains(";" + prefix, StringComparison.Ordinal);
  }

  /// <summary>
  /// Replaces the statements of <see cref="SweptSources"/> for the swept file copies and the statements that name a
  /// swept file copy as their original, and upserts the given statements.
  /// </summary>
  public static void Upsert(SqliteCommand command, IReadOnlyCollection<string> sweptFileCopyIds, IReadOnlyCollection<VersionStatement> statements, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(sweptFileCopyIds);
    ArgumentNullException.ThrowIfNull(statements);
    if (sweptFileCopyIds.Count == 0 && statements.Count == 0)
    {
      return;
    }

    var sourcesJson = JsonSerializer.Serialize(SweptSources);
    var sweptJson = JsonSerializer.Serialize(sweptFileCopyIds);
    var priorOriginals = new List<(string OriginalFileCopyId, string Source)>();
    if (sweptFileCopyIds.Count > 0)
    {
      command.Parameters.Clear();
      command.CommandText = """
          SELECT DISTINCT original_file_copy_id, source
          FROM file_copy_version_statements
          WHERE source IN (SELECT value FROM json_each($sources))
            AND source <> $picasa
            AND file_copy_id IN (SELECT value FROM json_each($swept))
            AND original_file_copy_id IS NOT NULL;
          """;
      command.Parameters.AddWithValue("$sources", sourcesJson);
      command.Parameters.AddWithValue("$picasa", PicasaOriginals);
      command.Parameters.AddWithValue("$swept", sweptJson);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        priorOriginals.Add((reader.GetString(0), reader.GetString(1)));
      }
    }

    command.Parameters.Clear();
    command.CommandText = """
        DELETE FROM file_copy_version_statements
        WHERE source IN (SELECT value FROM json_each($sources))
          AND (file_copy_id IN (SELECT value FROM json_each($swept))
               OR original_file_copy_id IN (SELECT value FROM json_each($swept)));
        """;
    command.Parameters.AddWithValue("$sources", sourcesJson);
    command.Parameters.AddWithValue("$swept", sweptJson);
    command.ExecuteNonQuery();

    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO file_copy_version_statements (file_copy_id, source, revision_id, statement, original_file_copy_id, recorded_at)
        VALUES ($fileCopyId, $source, $revisionId, $statement, $original, $now)
        ON CONFLICT (file_copy_id, source) DO UPDATE SET
            revision_id = excluded.revision_id, statement = excluded.statement,
            original_file_copy_id = excluded.original_file_copy_id, recorded_at = excluded.recorded_at;
        """;
    var fileCopyId = command.Parameters.Add("$fileCopyId", SqliteType.Text);
    var source = command.Parameters.Add("$source", SqliteType.Text);
    var revisionId = command.Parameters.Add("$revisionId", SqliteType.Text);
    var statementParameter = command.Parameters.Add("$statement", SqliteType.Text);
    var original = command.Parameters.Add("$original", SqliteType.Text);
    command.Parameters.AddWithValue("$now", now);
    foreach (var statement in statements)
    {
      fileCopyId.Value = statement.FileCopyId;
      source.Value = statement.Source;
      revisionId.Value = statement.RevisionId;
      statementParameter.Value = statement.Statement;
      original.Value = (object?)statement.OriginalFileCopyId ?? DBNull.Value;
      command.ExecuteNonQuery();
    }

    if (priorOriginals.Count > 0)
    {
      command.Parameters.Clear();
      command.CommandText = """
          DELETE FROM file_copy_version_statements
          WHERE file_copy_id = $original
            AND source = $source
            AND statement = $originalStatement
            AND NOT EXISTS (
                SELECT 1
                FROM file_copy_version_statements AS other
                WHERE other.source = $source
                  AND other.original_file_copy_id = $original);
          """;
      var cleanupOriginal = command.Parameters.Add("$original", SqliteType.Text);
      var cleanupSource = command.Parameters.Add("$source", SqliteType.Text);
      command.Parameters.AddWithValue("$originalStatement", Original);
      foreach (var (priorOriginalId, priorSource) in priorOriginals)
      {
        cleanupOriginal.Value = priorOriginalId;
        cleanupSource.Value = priorSource;
        command.ExecuteNonQuery();
      }
    }

    command.Parameters.Clear();
  }

  /// <summary>The stored statements of the given file copies, per file copy, by source.</summary>
  public static IReadOnlyDictionary<string, IReadOnlyList<VersionStatement>> Read(SqliteConnection connection, IEnumerable<string> fileCopyIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(fileCopyIds);
    var ids = fileCopyIds.Distinct(StringComparer.Ordinal).ToArray();
    var result = new Dictionary<string, IReadOnlyList<VersionStatement>>(StringComparer.Ordinal);
    if (ids.Length == 0)
    {
      return result;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT file_copy_id, revision_id, source, statement, original_file_copy_id
        FROM file_copy_version_statements
        WHERE file_copy_id IN (SELECT value FROM json_each($ids))
        ORDER BY file_copy_id, source;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    var lists = new Dictionary<string, List<VersionStatement>>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var statement = new VersionStatement(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4));
        if (!lists.TryGetValue(statement.FileCopyId, out var list))
        {
          lists[statement.FileCopyId] = list = new List<VersionStatement>();
        }

        list.Add(statement);
      }
    }

    foreach (var (id, list) in lists)
    {
      result[id] = list;
    }

    return result;
  }
}
