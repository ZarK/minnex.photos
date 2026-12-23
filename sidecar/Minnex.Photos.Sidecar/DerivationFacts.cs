using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// One per-revision fact that says which file a revision was made from, or that identifies it to a file made from it:
/// an XMP <c>xmpMM</c> document/instance identifier from the file or its <c>.xmp</c> sidecar, or a Google Takeout JSON
/// file name beside it.
/// </summary>
internal sealed record DerivationFact(string Fact, string Value, string Source);

/// <summary>
/// Reads and stores the per-revision derivation facts (<c>file_derivation_facts</c>) extracted from each evidence
/// document: XMP <c>xmpMM</c> tags from the file and its <c>.xmp</c> sidecars, and the Google Takeout JSON sidecar file
/// names beside it. Copy detection reads this table to record <c>google_takeout</c> and <c>xmp</c> version statements.
/// </summary>
internal static class DerivationFacts
{
  public const string DocumentId = "document_id";
  public const string InstanceId = "instance_id";
  public const string OriginalDocumentId = "original_document_id";
  public const string DerivedFrom = "derived_from";
  public const string DerivedFromDocumentId = "derived_from_document_id";
  public const string DerivedFromInstanceId = "derived_from_instance_id";
  public const string TakeoutJson = "takeout_json";

  public const string FileSource = "file";
  public const string XmpSidecarSource = "xmp_sidecar";
  public const string TakeoutJsonSource = "takeout_json";

  private static readonly (string Key, string Fact)[] XmpKeys =
  {
    ("XMP-xmpMM:DocumentID", DocumentId),
    ("XMP-xmpMM:InstanceID", InstanceId),
    ("XMP-xmpMM:OriginalDocumentID", OriginalDocumentId),
    ("XMP-xmpMM:DerivedFrom", DerivedFrom),
    ("XMP-xmpMM:DerivedFromDocumentID", DerivedFromDocumentId),
    ("XMP-xmpMM:DerivedFromInstanceID", DerivedFromInstanceId),
  };

  public static LibrarySchemaPart SchemaPart { get; } = new("derivation_facts", new[]
  {
    """
    -- The values of one revision's file and sidecars that say which file it was made from, or that identify it to a file
    -- made from it: the XMP document ids, and the Google Takeout JSON beside it. One row per fact and value.
    CREATE TABLE IF NOT EXISTS file_derivation_facts (
        revision_id TEXT NOT NULL,
        fact TEXT NOT NULL CHECK (fact IN ('document_id', 'instance_id', 'original_document_id', 'derived_from',
            'derived_from_document_id', 'derived_from_instance_id', 'takeout_json')),
        value TEXT NOT NULL CHECK (length(value) > 0),
        source TEXT NOT NULL CHECK (source IN ('file', 'xmp_sidecar', 'takeout_json')),
        PRIMARY KEY (revision_id, fact, value, source)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_file_derivation_facts_value ON file_derivation_facts(fact, value);",
    "CREATE INDEX IF NOT EXISTS idx_file_derivation_facts_derived_from_upper ON file_derivation_facts(upper(value)) WHERE fact = 'derived_from';",
  }, RevisionTables: new[] { "file_derivation_facts" });

  /// <summary>The derivation facts of an evidence document as text; a document without <c>xmpMM</c> or a Takeout sidecar is not parsed.</summary>
  public static IReadOnlyList<DerivationFact> Of(string documentJson)
  {
    ArgumentNullException.ThrowIfNull(documentJson);
    if (!documentJson.Contains("xmpMM", StringComparison.Ordinal)
        && !documentJson.Contains(MetadataSidecarDetector.TakeoutJsonSidecarType, StringComparison.Ordinal)
        && !documentJson.Contains(MetadataSidecarDetector.TakeoutOriginalJsonSidecarType, StringComparison.Ordinal))
    {
      return Array.Empty<DerivationFact>();
    }

    using var document = JsonDocument.Parse(documentJson);
    return Of(document.RootElement);
  }

  /// <summary>The derivation facts of one parsed evidence document.</summary>
  public static IReadOnlyList<DerivationFact> Of(JsonElement evidence)
  {
    var facts = new List<DerivationFact>();
    var seen = new HashSet<DerivationFact>();
    void Add(DerivationFact fact)
    {
      if (seen.Add(fact))
      {
        facts.Add(fact);
      }
    }

    if (evidence.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Object
        && media.TryGetProperty(MetadataEvidenceBuilder.ExiftoolTool, out var exiftool)
        && EmbeddedPersonNames.FirstObject(exiftool) is { } fileOutput)
    {
      AddXmpFacts(ExiftoolKeys.Primary(fileOutput), FileSource, Add);
    }

    if (evidence.TryGetProperty("sidecars", out var sidecars) && sidecars.ValueKind == JsonValueKind.Array)
    {
      foreach (var sidecar in sidecars.EnumerateArray())
      {
        if (sidecar.ValueKind != JsonValueKind.Object
            || !sidecar.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
        {
          continue;
        }

        var type = typeElement.GetString();
        if (string.Equals(type, MetadataSidecarDetector.XmpSidecarType, StringComparison.Ordinal))
        {
          if (sidecar.TryGetProperty("output", out var sidecarOutput)
              && EmbeddedPersonNames.FirstObject(sidecarOutput) is { } xmpOutput)
          {
            AddXmpFacts(ExiftoolKeys.Primary(xmpOutput), XmpSidecarSource, Add);
          }

          continue;
        }

        var status = sidecar.TryGetProperty("status", out var statusElement) && statusElement.ValueKind == JsonValueKind.String
            ? statusElement.GetString()
            : null;
        var countsAsTakeout =
            (string.Equals(type, MetadataSidecarDetector.TakeoutJsonSidecarType, StringComparison.Ordinal) && string.Equals(status, "read", StringComparison.Ordinal))
            || (string.Equals(type, MetadataSidecarDetector.TakeoutOriginalJsonSidecarType, StringComparison.Ordinal) && string.Equals(status, "detected", StringComparison.Ordinal));
        if (countsAsTakeout && sidecar.TryGetProperty("name", out var nameElement) && Text(nameElement) is { } fileName)
        {
          Add(new DerivationFact(TakeoutJson, fileName, TakeoutJsonSource));
        }
      }
    }

    return facts;
  }

  /// <summary>Replaces the derivation facts of a revision on the caller's command and transaction.</summary>
  public static void Replace(SqliteCommand command, string revisionId, IReadOnlyList<DerivationFact> facts)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrEmpty(revisionId);
    ArgumentNullException.ThrowIfNull(facts);
    FaceRecords.Execute(command, "DELETE FROM file_derivation_facts WHERE revision_id = $revision;", ("$revision", revisionId));
    foreach (var fact in facts)
    {
      FaceRecords.Execute(
          command,
          """
          INSERT OR IGNORE INTO file_derivation_facts (revision_id, fact, value, source)
          VALUES ($revision, $fact, $value, $source);
          """,
          ("$revision", revisionId),
          ("$fact", fact.Fact),
          ("$value", fact.Value),
          ("$source", fact.Source));
    }
  }

  private static void AddXmpFacts(JsonElement output, string source, Action<DerivationFact> add)
  {
    foreach (var (key, fact) in XmpKeys)
    {
      if (output.TryGetProperty(key, out var raw) && Text(raw) is { } value)
      {
        add(new DerivationFact(fact, value, source));
      }
    }
  }

  private static string? Text(JsonElement value) =>
      value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text ? text : null;
}
