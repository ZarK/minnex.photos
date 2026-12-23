using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

internal static partial class VersionStatements
{
  private sealed record XmpCopyKey(string Id, string SourceFolderId, string FolderKey, string NameKey, bool IgnoresCase);

  private sealed record XmpCopyTarget(string Id, string RevisionId, string NameKey, bool IgnoresCase);

  private sealed class SweptDerivation
  {
    public bool HasTakeoutJson { get; set; }
    public bool HasOriginalDocumentId { get; set; }
    public bool HasStructuredDerivedFrom { get; set; }
    public List<string> DerivedFromNames { get; } = new();
    public List<string> DerivedFromInstanceIds { get; } = new();
    public List<string> DerivedFromDocumentIds { get; } = new();
    public List<string> InstanceIds { get; } = new();
    public List<string> DocumentIds { get; } = new();

    public bool IsXmpDerivedFor(string fileNameKey, bool ignoresCase) =>
        HasExternalPlainDerivedFrom(fileNameKey, ignoresCase)
        || (HasOriginalDocumentId && HasStructuredDerivedFrom);

    public bool HasExternalPlainDerivedFrom(string fileNameKey, bool ignoresCase) =>
        DerivedFromNames.Any(name =>
            name is not "." and not ".."
            && !string.Equals(PathKeys.Key(name, ignoresCase), fileNameKey, StringComparison.Ordinal));

    public void Add(string fact, string value, string source)
    {
      if (string.Equals(fact, DerivationFacts.TakeoutJson, StringComparison.Ordinal))
      {
        HasTakeoutJson = true;
        return;
      }

      if (!IsXmpSource(source))
      {
        return;
      }

      switch (fact)
      {
        case DerivationFacts.OriginalDocumentId:
          HasOriginalDocumentId = true;
          break;
        case DerivationFacts.DerivedFrom:
          AddDistinct(DerivedFromNames, value);
          break;
        case DerivationFacts.DerivedFromInstanceId:
          HasStructuredDerivedFrom = true;
          AddDistinct(DerivedFromInstanceIds, value);
          break;
        case DerivationFacts.DerivedFromDocumentId:
          HasStructuredDerivedFrom = true;
          AddDistinct(DerivedFromDocumentIds, value);
          break;
        case DerivationFacts.InstanceId:
          AddDistinct(InstanceIds, value);
          break;
        case DerivationFacts.DocumentId:
          AddDistinct(DocumentIds, value);
          break;
      }
    }

    private static bool IsXmpSource(string source) =>
        string.Equals(source, DerivationFacts.FileSource, StringComparison.Ordinal)
        || string.Equals(source, DerivationFacts.XmpSidecarSource, StringComparison.Ordinal);

    private static void AddDistinct(List<string> list, string value)
    {
      if (!list.Contains(value, StringComparer.Ordinal))
      {
        list.Add(value);
      }
    }
  }

  private static Dictionary<string, SweptDerivation> LoadDerivationFacts(
      SqliteConnection connection,
      SqliteTransaction? transaction,
      IReadOnlyCollection<string> fileCopyIds)
  {
    var byCopy = new Dictionary<string, SweptDerivation>(StringComparer.Ordinal);
    using var read = connection.CreateCommand();
    read.Transaction = transaction;
    read.CommandText = """
        SELECT c.id, f.fact, f.value, f.source
        FROM file_copies AS c
        JOIN file_derivation_facts AS f ON f.revision_id = c.active_revision_id
        WHERE c.id IN (SELECT value FROM json_each($ids))
        ORDER BY c.id, f.fact, f.value, f.source;
        """;
    read.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(fileCopyIds));
    using var reader = read.ExecuteReader();
    while (reader.Read())
    {
      var copyId = reader.GetString(0);
      if (!byCopy.TryGetValue(copyId, out var facts))
      {
        byCopy[copyId] = facts = new SweptDerivation();
      }

      facts.Add(reader.GetString(1), reader.GetString(2), reader.GetString(3));
    }

    return byCopy;
  }

  private static void FindGoogleTakeout(
      SqliteConnection connection,
      SqliteTransaction? transaction,
      IReadOnlyList<SweptFile> files,
      IReadOnlyDictionary<string, SweptDerivation> derivationFacts,
      Action<VersionStatement> add)
  {
    using var originalLookup = connection.CreateCommand();
    originalLookup.Transaction = transaction;
    originalLookup.CommandText = """
        SELECT id, active_revision_id
        FROM file_copies
        WHERE source_folder_id = $source
          AND folder_key = $folder
          AND name_key = $name
          AND state = 'present'
          AND active_revision_id IS NOT NULL
          AND id <> $self
        ORDER BY id
        LIMIT 1;
        """;
    var origSource = originalLookup.Parameters.Add("$source", SqliteType.Text);
    var origFolder = originalLookup.Parameters.Add("$folder", SqliteType.Text);
    var origName = originalLookup.Parameters.Add("$name", SqliteType.Text);
    var origSelf = originalLookup.Parameters.Add("$self", SqliteType.Text);
    originalLookup.Prepare();
    (string Id, string RevisionId)? OriginalOf(SweptFile edited, string originalName)
    {
      origSource.Value = edited.SourceFolderId;
      origFolder.Value = edited.FolderKey;
      origName.Value = PathKeys.Key(originalName, edited.IgnoresCase);
      origSelf.Value = edited.Id;
      using var reader = originalLookup.ExecuteReader();
      return reader.Read() ? (reader.GetString(0), reader.GetString(1)) : null;
    }

    using var editedExactLookup = connection.CreateCommand();
    editedExactLookup.Transaction = transaction;
    editedExactLookup.CommandText = """
        SELECT c.id, c.active_revision_id
        FROM file_copies AS c
        WHERE c.source_folder_id = $source
          AND c.folder_key = $folder
          AND c.name_key = $name
          AND c.state = 'present'
          AND c.active_revision_id IS NOT NULL
          AND c.id <> $self
          AND EXISTS (
              SELECT 1 FROM file_derivation_facts AS f
              WHERE f.revision_id = c.active_revision_id AND f.fact = 'takeout_json')
        ORDER BY c.id;
        """;
    var exactSource = editedExactLookup.Parameters.Add("$source", SqliteType.Text);
    var exactFolder = editedExactLookup.Parameters.Add("$folder", SqliteType.Text);
    var exactName = editedExactLookup.Parameters.Add("$name", SqliteType.Text);
    var exactSelf = editedExactLookup.Parameters.Add("$self", SqliteType.Text);
    editedExactLookup.Prepare();

    using var editedRangeLookup = connection.CreateCommand();
    editedRangeLookup.Transaction = transaction;
    editedRangeLookup.CommandText = """
        SELECT c.id, c.active_revision_id, c.relative_path
        FROM file_copies AS c
        WHERE c.source_folder_id = $source
          AND c.folder_key = $folder
          AND c.name_key >= $from
          AND c.name_key < $to
          AND c.state = 'present'
          AND c.active_revision_id IS NOT NULL
          AND c.id <> $self
          AND EXISTS (
              SELECT 1 FROM file_derivation_facts AS f
              WHERE f.revision_id = c.active_revision_id AND f.fact = 'takeout_json')
        ORDER BY c.id;
        """;
    var rangeSource = editedRangeLookup.Parameters.Add("$source", SqliteType.Text);
    var rangeFolder = editedRangeLookup.Parameters.Add("$folder", SqliteType.Text);
    var rangeFrom = editedRangeLookup.Parameters.Add("$from", SqliteType.Text);
    var rangeTo = editedRangeLookup.Parameters.Add("$to", SqliteType.Text);
    var rangeSelf = editedRangeLookup.Parameters.Add("$self", SqliteType.Text);
    editedRangeLookup.Prepare();

    List<(string Id, string RevisionId)> EditedOf(SweptFile original)
    {
      var matches = new List<(string Id, string RevisionId)>();
      var fileName = PathKeys.Split(original.RelativePath).Name;
      var dot = fileName.LastIndexOf('.');
      if (dot <= 0)
      {
        return matches;
      }

      var stem = fileName[..dot];
      var extension = fileName[dot..];
      if (original.IgnoresCase)
      {
        exactSource.Value = original.SourceFolderId;
        exactFolder.Value = original.FolderKey;
        exactName.Value = PathKeys.Key(stem + "-edited" + extension, true);
        exactSelf.Value = original.Id;
        using var reader = editedExactLookup.ExecuteReader();
        while (reader.Read())
        {
          matches.Add((reader.GetString(0), reader.GetString(1)));
        }

        return matches;
      }

      // On case-sensitive folders, -edited may appear in any letter case while stem and extension match the original.
      var stemKey = PathKeys.Key(stem, false);
      var normalizedFileName = PathKeys.Key(fileName, false);
      rangeSource.Value = original.SourceFolderId;
      rangeFolder.Value = original.FolderKey;
      rangeFrom.Value = stemKey + "-";
      rangeTo.Value = stemKey + ".";
      rangeSelf.Value = original.Id;
      using var rangeReader = editedRangeLookup.ExecuteReader();
      while (rangeReader.Read())
      {
        if (TakeoutOriginalFileName(rangeReader.GetString(2)) is { } candidateOriginal
            && string.Equals(PathKeys.Key(candidateOriginal, false), normalizedFileName, StringComparison.Ordinal))
        {
          matches.Add((rangeReader.GetString(0), rangeReader.GetString(1)));
        }
      }

      return matches;
    }

    // Forward pass first so any -edited file receives its edited_version statement.
    foreach (var file in files)
    {
      if (derivationFacts.TryGetValue(file.Id, out var facts)
          && facts.HasTakeoutJson
          && TakeoutOriginalFileName(file.RelativePath) is { } originalName)
      {
        var original = OriginalOf(file, originalName);
        add(new VersionStatement(file.Id, file.RevisionId, GoogleTakeout, EditedVersion, original?.Id));
        if (original is { } foundOriginal)
        {
          add(new VersionStatement(foundOriginal.Id, foundOriginal.RevisionId, GoogleTakeout, Original, null));
        }
      }
    }

    // Reverse pass: an original swept after its -edited file states both.
    foreach (var file in files)
    {
      foreach (var edited in EditedOf(file))
      {
        add(new VersionStatement(file.Id, file.RevisionId, GoogleTakeout, Original, null));
        add(new VersionStatement(edited.Id, edited.RevisionId, GoogleTakeout, EditedVersion, file.Id));
      }
    }
  }

  private static void FindXmp(
      SqliteConnection connection,
      SqliteTransaction? transaction,
      IReadOnlyList<SweptFile> files,
      IReadOnlyDictionary<string, SweptDerivation> derivationFacts,
      Action<VersionStatement> add)
  {
    using var originalByFact = connection.CreateCommand();
    originalByFact.Transaction = transaction;
    originalByFact.CommandText = """
        SELECT c.id, c.active_revision_id, c.name_key, s.ignores_case
        FROM file_derivation_facts AS f INDEXED BY idx_file_derivation_facts_value
        CROSS JOIN file_copies AS c INDEXED BY idx_file_copies_active_revision
            ON c.active_revision_id = f.revision_id AND c.active_revision_id IS NOT NULL
        JOIN source_folders AS s ON s.id = c.source_folder_id
        WHERE f.fact = $fact
          AND f.value = $value
          AND f.source IN ('file', 'xmp_sidecar')
          AND c.state = 'present'
          AND c.id <> $self;
        """;
    var origFactParam = originalByFact.Parameters.Add("$fact", SqliteType.Text);
    var origValueParam = originalByFact.Parameters.Add("$value", SqliteType.Text);
    var origSelfParam = originalByFact.Parameters.Add("$self", SqliteType.Text);
    originalByFact.Prepare();

    XmpCopyTarget? BestMatch(string factName, IReadOnlyList<string> values, string selfId)
    {
      XmpCopyTarget? best = null;
      foreach (var value in values)
      {
        origFactParam.Value = factName;
        origValueParam.Value = value;
        origSelfParam.Value = selfId;
        using var reader = originalByFact.ExecuteReader();
        while (reader.Read())
        {
          var candidate = new XmpCopyTarget(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3) != 0);
          if (best is null || string.CompareOrdinal(candidate.Id, best.Id) < 0)
          {
            best = candidate;
          }
        }
      }

      return best;
    }

    using var originalBySameFolderName = connection.CreateCommand();
    originalBySameFolderName.Transaction = transaction;
    originalBySameFolderName.CommandText = """
        SELECT id, active_revision_id, name_key
        FROM file_copies
        WHERE source_folder_id = $source
          AND folder_key = $folder
          AND name_key = $name
          AND state = 'present'
          AND active_revision_id IS NOT NULL
          AND id <> $self
        ORDER BY id
        LIMIT 1;
        """;
    var sameFolderSourceParam = originalBySameFolderName.Parameters.Add("$source", SqliteType.Text);
    var sameFolderKeyParam = originalBySameFolderName.Parameters.Add("$folder", SqliteType.Text);
    var sameFolderNameParam = originalBySameFolderName.Parameters.Add("$name", SqliteType.Text);
    var sameFolderSelfParam = originalBySameFolderName.Parameters.Add("$self", SqliteType.Text);
    originalBySameFolderName.Prepare();

    XmpCopyTarget? BestSameFolderMatch(XmpCopyKey derived, IReadOnlyList<string> names)
    {
      XmpCopyTarget? best = null;
      foreach (var name in names)
      {
        if (!IsPlainFileName(name))
        {
          continue;
        }

        var nameKey = PathKeys.Key(name, derived.IgnoresCase);
        if (string.Equals(nameKey, derived.NameKey, StringComparison.Ordinal))
        {
          continue;
        }

        sameFolderSourceParam.Value = derived.SourceFolderId;
        sameFolderKeyParam.Value = derived.FolderKey;
        sameFolderNameParam.Value = nameKey;
        sameFolderSelfParam.Value = derived.Id;
        using var reader = originalBySameFolderName.ExecuteReader();
        if (reader.Read())
        {
          var candidate = new XmpCopyTarget(reader.GetString(0), reader.GetString(1), reader.GetString(2), derived.IgnoresCase);
          if (best is null || string.CompareOrdinal(candidate.Id, best.Id) < 0)
          {
            best = candidate;
          }
        }
      }

      return best;
    }

    XmpCopyTarget? XmpOriginalOf(XmpCopyKey derived, SweptDerivation facts) =>
        BestMatch(DerivationFacts.InstanceId, facts.DerivedFromInstanceIds, derived.Id)
        ?? BestMatch(DerivationFacts.DocumentId, facts.DerivedFromDocumentIds, derived.Id)
        ?? BestSameFolderMatch(derived, facts.DerivedFromNames);

    using var derivedByFact = connection.CreateCommand();
    derivedByFact.Transaction = transaction;
    derivedByFact.CommandText = """
        SELECT c.id, c.active_revision_id, c.source_folder_id, c.folder_key, c.name_key, s.ignores_case
        FROM file_derivation_facts AS f INDEXED BY idx_file_derivation_facts_value
        CROSS JOIN file_copies AS c INDEXED BY idx_file_copies_active_revision
            ON c.active_revision_id = f.revision_id AND c.active_revision_id IS NOT NULL
        JOIN source_folders AS s ON s.id = c.source_folder_id
        WHERE f.fact = $fact
          AND f.value = $value
          AND f.source IN ('file', 'xmp_sidecar')
          AND c.state = 'present'
          AND c.id <> $self;
        """;
    var derivedFactParam = derivedByFact.Parameters.Add("$fact", SqliteType.Text);
    var derivedValueParam = derivedByFact.Parameters.Add("$value", SqliteType.Text);
    var derivedSelfParam = derivedByFact.Parameters.Add("$self", SqliteType.Text);
    derivedByFact.Prepare();

    bool hasAnyDerivedFrom;
    using (var anyDerivedFrom = connection.CreateCommand())
    {
      anyDerivedFrom.Transaction = transaction;
      anyDerivedFrom.CommandText = "SELECT EXISTS (SELECT 1 FROM file_derivation_facts INDEXED BY idx_file_derivation_facts_derived_from_upper WHERE fact = 'derived_from');";
      hasAnyDerivedFrom = Convert.ToInt64(anyDerivedFrom.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    using var derivedInSameFolderUpper = connection.CreateCommand();
    derivedInSameFolderUpper.Transaction = transaction;
    derivedInSameFolderUpper.CommandText = """
        SELECT c.id, c.active_revision_id, c.name_key, f.value
        FROM file_derivation_facts AS f INDEXED BY idx_file_derivation_facts_derived_from_upper
        CROSS JOIN file_copies AS c INDEXED BY idx_file_copies_active_revision
            ON c.active_revision_id = f.revision_id AND c.active_revision_id IS NOT NULL
        WHERE f.fact = 'derived_from'
          AND upper(f.value) = $name
          AND f.source IN ('file', 'xmp_sidecar')
          AND c.source_folder_id = $source
          AND c.folder_key = $folder
          AND c.state = 'present'
          AND c.id <> $self;
        """;
    var upperNameParam = derivedInSameFolderUpper.Parameters.Add("$name", SqliteType.Text);
    var upperSourceParam = derivedInSameFolderUpper.Parameters.Add("$source", SqliteType.Text);
    var upperFolderParam = derivedInSameFolderUpper.Parameters.Add("$folder", SqliteType.Text);
    var upperSelfParam = derivedInSameFolderUpper.Parameters.Add("$self", SqliteType.Text);
    derivedInSameFolderUpper.Prepare();

    using var derivedInSameFolderExact = connection.CreateCommand();
    derivedInSameFolderExact.Transaction = transaction;
    derivedInSameFolderExact.CommandText = """
        SELECT c.id, c.active_revision_id, c.name_key, f.value
        FROM file_derivation_facts AS f INDEXED BY idx_file_derivation_facts_value
        CROSS JOIN file_copies AS c INDEXED BY idx_file_copies_active_revision
            ON c.active_revision_id = f.revision_id AND c.active_revision_id IS NOT NULL
        WHERE f.fact = 'derived_from'
          AND f.value = $name
          AND f.source IN ('file', 'xmp_sidecar')
          AND c.source_folder_id = $source
          AND c.folder_key = $folder
          AND c.state = 'present'
          AND c.id <> $self;
        """;
    var exactDerivedNameParam = derivedInSameFolderExact.Parameters.Add("$name", SqliteType.Text);
    var exactDerivedSourceParam = derivedInSameFolderExact.Parameters.Add("$source", SqliteType.Text);
    var exactDerivedFolderParam = derivedInSameFolderExact.Parameters.Add("$folder", SqliteType.Text);
    var exactDerivedSelfParam = derivedInSameFolderExact.Parameters.Add("$self", SqliteType.Text);
    derivedInSameFolderExact.Prepare();

    using var derivedInSameFolderUnicode = connection.CreateCommand();
    derivedInSameFolderUnicode.Transaction = transaction;
    derivedInSameFolderUnicode.CommandText = """
        SELECT c.id, c.active_revision_id, c.name_key, f.value
        FROM file_derivation_facts AS f INDEXED BY idx_file_derivation_facts_derived_from_upper
        CROSS JOIN file_copies AS c INDEXED BY idx_file_copies_active_revision
            ON c.active_revision_id = f.revision_id AND c.active_revision_id IS NOT NULL
        WHERE f.fact = 'derived_from'
          AND f.source IN ('file', 'xmp_sidecar')
          AND c.source_folder_id = $source
          AND c.folder_key = $folder
          AND c.state = 'present'
          AND c.id <> $self;
        """;
    var unicodeSourceParam = derivedInSameFolderUnicode.Parameters.Add("$source", SqliteType.Text);
    var unicodeFolderParam = derivedInSameFolderUnicode.Parameters.Add("$folder", SqliteType.Text);
    var unicodeSelfParam = derivedInSameFolderUnicode.Parameters.Add("$self", SqliteType.Text);
    derivedInSameFolderUnicode.Prepare();

    using var readRevisionFacts = connection.CreateCommand();
    readRevisionFacts.Transaction = transaction;
    readRevisionFacts.CommandText = """
        SELECT fact, value, source
        FROM file_derivation_facts
        WHERE revision_id = $revision
        ORDER BY fact, value, source;
        """;
    var revisionParam = readRevisionFacts.Parameters.Add("$revision", SqliteType.Text);
    readRevisionFacts.Prepare();

    SweptDerivation ReadRevisionDerivation(string revisionId)
    {
      var result = new SweptDerivation();
      revisionParam.Value = revisionId;
      using var reader = readRevisionFacts.ExecuteReader();
      while (reader.Read())
      {
        result.Add(reader.GetString(0), reader.GetString(1), reader.GetString(2));
      }

      return result;
    }

    void CollectCandidates(string factName, IReadOnlyList<string> values, string selfId, Dictionary<string, (XmpCopyKey Key, string RevisionId)> candidates)
    {
      foreach (var value in values)
      {
        derivedFactParam.Value = factName;
        derivedValueParam.Value = value;
        derivedSelfParam.Value = selfId;
        using var reader = derivedByFact.ExecuteReader();
        while (reader.Read())
        {
          var id = reader.GetString(0);
          candidates.TryAdd(
              id,
              (new XmpCopyKey(id, reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt64(5) != 0),
                  reader.GetString(1)));
        }
      }
    }

    void CollectSameFolderCandidates(SweptFile original, Dictionary<string, (XmpCopyKey Key, string RevisionId)> candidates)
    {
      if (!hasAnyDerivedFrom)
      {
        return;
      }

      SqliteCommand query;
      if (Ascii.IsValid(original.NameKey))
      {
        if (original.IgnoresCase)
        {
          upperNameParam.Value = original.NameKey;
          upperSourceParam.Value = original.SourceFolderId;
          upperFolderParam.Value = original.FolderKey;
          upperSelfParam.Value = original.Id;
          query = derivedInSameFolderUpper;
        }
        else
        {
          exactDerivedNameParam.Value = original.NameKey;
          exactDerivedSourceParam.Value = original.SourceFolderId;
          exactDerivedFolderParam.Value = original.FolderKey;
          exactDerivedSelfParam.Value = original.Id;
          query = derivedInSameFolderExact;
        }
      }
      else
      {
        unicodeSourceParam.Value = original.SourceFolderId;
        unicodeFolderParam.Value = original.FolderKey;
        unicodeSelfParam.Value = original.Id;
        query = derivedInSameFolderUnicode;
      }

      using var reader = query.ExecuteReader();
      while (reader.Read())
      {
        var derivedFrom = reader.GetString(3);
        if (!IsPlainFileName(derivedFrom)
            || !string.Equals(PathKeys.Key(derivedFrom, original.IgnoresCase), original.NameKey, StringComparison.Ordinal))
        {
          continue;
        }

        var id = reader.GetString(0);
        candidates.TryAdd(
            id,
            (new XmpCopyKey(id, original.SourceFolderId, original.FolderKey, reader.GetString(2), original.IgnoresCase),
                reader.GetString(1)));
      }
    }

    // Forward pass first: a derived file is always stated as edited_version, never original.
    foreach (var file in files)
    {
      if (!derivationFacts.TryGetValue(file.Id, out var facts) || !facts.IsXmpDerivedFor(file.NameKey, file.IgnoresCase))
      {
        continue;
      }

      var fileKey = new XmpCopyKey(file.Id, file.SourceFolderId, file.FolderKey, file.NameKey, file.IgnoresCase);
      var original = XmpOriginalOf(fileKey, facts);
      add(new VersionStatement(file.Id, file.RevisionId, Xmp, EditedVersion, original?.Id));
      if (original is { } foundOriginal)
      {
        var originalFacts = derivationFacts.TryGetValue(foundOriginal.Id, out var cachedOriginal)
            ? cachedOriginal
            : ReadRevisionDerivation(foundOriginal.RevisionId);
        if (!originalFacts.IsXmpDerivedFor(foundOriginal.NameKey, foundOriginal.IgnoresCase))
        {
          add(new VersionStatement(foundOriginal.Id, foundOriginal.RevisionId, Xmp, Original, null));
        }
      }
    }

    // Reverse pass: an original swept after its derived file states both whenever this file is that derived file's chosen original.
    foreach (var file in files)
    {
      var candidates = new Dictionary<string, (XmpCopyKey Key, string RevisionId)>(StringComparer.Ordinal);
      var hasFacts = derivationFacts.TryGetValue(file.Id, out var facts);
      if (hasFacts && (facts!.InstanceIds.Count > 0 || facts.DocumentIds.Count > 0))
      {
        CollectCandidates(DerivationFacts.DerivedFromInstanceId, facts.InstanceIds, file.Id, candidates);
        CollectCandidates(DerivationFacts.DerivedFromDocumentId, facts.DocumentIds, file.Id, candidates);
      }

      CollectSameFolderCandidates(file, candidates);
      if (candidates.Count == 0)
      {
        continue;
      }

      var fileIsDerived = hasFacts && facts!.IsXmpDerivedFor(file.NameKey, file.IgnoresCase);
      foreach (var (candidateId, candidate) in candidates.OrderBy(entry => entry.Key, StringComparer.Ordinal))
      {
        var candidateFacts = derivationFacts.TryGetValue(candidateId, out var cached)
            ? cached
            : ReadRevisionDerivation(candidate.RevisionId);
        if (!candidateFacts.IsXmpDerivedFor(candidate.Key.NameKey, candidate.Key.IgnoresCase))
        {
          continue;
        }

        if (XmpOriginalOf(candidate.Key, candidateFacts) is { } chosen && string.Equals(chosen.Id, file.Id, StringComparison.Ordinal))
        {
          if (!fileIsDerived)
          {
            add(new VersionStatement(file.Id, file.RevisionId, Xmp, Original, null));
          }

          add(new VersionStatement(candidateId, candidate.RevisionId, Xmp, EditedVersion, file.Id));
        }
      }
    }
  }

  private static bool IsPlainFileName(string value) =>
      value.Length > 0
      && value is not "." and not ".."
      && !value.Contains('/', StringComparison.Ordinal)
      && !value.Contains('\\', StringComparison.Ordinal);

  private static string? TakeoutOriginalFileName(string relativePath)
  {
    var fileName = PathKeys.Split(relativePath).Name;
    var stem = Path.GetFileNameWithoutExtension(fileName);
    return MetadataSidecarDetector.TakeoutOriginalParts(stem, fileName)?.OriginalName;
  }
}
