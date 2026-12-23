using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// How resolve chose the value of one field: the value, the selection (<c>rule:...</c>,
/// <c>confidence_fallback</c>, <c>derived:...</c>, <c>no_valid_candidates</c>), and for a selected
/// candidate its evidence file (null for the media file), source, position and category, the
/// number of candidates, and whether valid candidates disagreed.
/// </summary>
public sealed record ProvenanceEntry(
        string? Value,
        string By,
        string? File,
        string? Source,
        int Position,
        string? Category,
        int Candidates,
        bool Conflict)
{
  public static ProvenanceEntry From(ResolutionDecision decision)
  {
    ArgumentNullException.ThrowIfNull(decision);
    var candidate = decision.SelectedCandidate;
    return new ProvenanceEntry(
            decision.Value,
            decision.SelectedBy,
            candidate?.Address is { File.Length: > 0 } address ? address.File : null,
            candidate?.Source,
            candidate?.Address?.Position ?? 0,
            candidate?.SourceCategory,
            decision.CandidateCount,
            decision.HadConflicts);
  }
}

/// <summary>
/// The provenance of one resolved revision of a file copy: an entry per library field that has a
/// value or had a candidate. A field without an entry had no value and no candidate.
/// </summary>
public sealed record ItemProvenanceDocument(IReadOnlyDictionary<string, ProvenanceEntry> Fields)
{
  public const int SchemaVersion = 1;

  /// <summary>The document of the given decisions; decisions without a value and without candidates get no entry.</summary>
  public static ItemProvenanceDocument FromDecisions(IEnumerable<ResolutionDecision> decisions)
  {
    ArgumentNullException.ThrowIfNull(decisions);
    var fields = new SortedDictionary<string, ProvenanceEntry>(StringComparer.Ordinal);
    foreach (var decision in decisions.Where(decision => decision.Value is not null || decision.CandidateCount > 0))
    {
      fields[decision.FieldName] = ProvenanceEntry.From(decision);
    }

    return new ItemProvenanceDocument(fields);
  }
}

/// <summary>A stored provenance document with its typed columns.</summary>
public sealed record StoredProvenance(
        string RevisionId,
        int SchemaVersion,
        int EvidenceVersion,
        string ResolveJobId,
        string ResolvedAt,
        int ConflictCount,
        int NullFieldCount,
        ItemProvenanceDocument Document);

/// <summary>
/// Writes and reads the one provenance document of each resolved revision in
/// <c>file_copy_provenance</c>, stored as SQLite JSONB. Only the resolve stage writes it.
/// </summary>
public static class ItemProvenanceStore
{
  /// <summary>
  /// A job's items with a conflict or an empty field, most conflicts first; it reads
  /// <c>idx_file_copy_provenance_problems</c> in index order.
  /// </summary>
  internal const string ProblemItemsSql = """
          SELECT revision.file_copy_id, resolution.display_name, provenance.conflict_count, provenance.null_field_count
          FROM file_copy_provenance AS provenance
          INNER JOIN file_copy_resolutions AS resolution ON resolution.revision_id = provenance.revision_id
          INNER JOIN file_copy_revisions AS revision ON revision.id = provenance.revision_id
          WHERE provenance.resolve_job_id = $jobId
            AND (provenance.conflict_count > 0 OR provenance.null_field_count > 0)
          ORDER BY provenance.conflict_count DESC, provenance.null_field_count DESC, provenance.revision_id
          LIMIT $limit;
          """;

  private static readonly JsonWriterOptions WriterOptions = new()
  {
    // Keeps non-ASCII text readable in stored documents; the output is valid JSON either way.
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  /// <summary>
  /// Writes the document as compact JSON, fields in name order. Entries without a value and
  /// without candidates are left out, and so are defaults: the file of a media-file candidate,
  /// position 0 and no conflict; a missing source leaves out the category too.
  /// </summary>
  public static string Serialize(ItemProvenanceDocument document)
  {
    ArgumentNullException.ThrowIfNull(document);
    var buffer = new ArrayBufferWriter<byte>(1024);
    using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
    {
      writer.WriteStartObject();
      writer.WriteStartObject("fields");
      foreach (var (fieldName, entry) in document.Fields
              .Where(field => field.Value.Value is not null || field.Value.Candidates > 0)
              .OrderBy(field => field.Key, StringComparer.Ordinal))
      {
        writer.WriteStartObject(fieldName);
        writer.WriteString("value", entry.Value);
        writer.WriteString("by", entry.By);
        if (entry.File is not null)
        {
          writer.WriteString("file", entry.File);
        }

        if (entry.Source is not null)
        {
          writer.WriteString("source", entry.Source);
        }

        if (entry.Position != 0)
        {
          writer.WriteNumber("position", entry.Position);
        }

        if (entry.Category is not null)
        {
          writer.WriteString("category", entry.Category);
        }

        writer.WriteNumber("candidates", entry.Candidates);
        if (entry.Conflict)
        {
          writer.WriteBoolean("conflict", true);
        }

        writer.WriteEndObject();
      }

      writer.WriteEndObject();
      writer.WriteEndObject();
    }

    return Encoding.UTF8.GetString(buffer.WrittenSpan);
  }

  public static ItemProvenanceDocument Parse(string text)
  {
    ArgumentNullException.ThrowIfNull(text);
    using var parsed = JsonDocument.Parse(text);
    var fields = new SortedDictionary<string, ProvenanceEntry>(StringComparer.Ordinal);
    foreach (var field in parsed.RootElement.GetProperty("fields").EnumerateObject())
    {
      var entry = field.Value;
      fields[field.Name] = new ProvenanceEntry(
              entry.GetProperty("value").GetString(),
              entry.GetProperty("by").GetString()!,
              OptionalString(entry, "file"),
              OptionalString(entry, "source"),
              entry.TryGetProperty("position", out var position) ? position.GetInt32() : 0,
              OptionalString(entry, "category"),
              entry.GetProperty("candidates").GetInt32(),
              entry.TryGetProperty("conflict", out var conflict) && conflict.GetBoolean());
    }

    return new ItemProvenanceDocument(fields);
  }

  /// <summary>Stores the document of a revision on the caller's command and transaction, replacing an earlier one.</summary>
  public static void Upsert(
          SqliteCommand command,
          string revisionId,
          int evidenceVersion,
          string resolveJobId,
          string resolvedAt,
          int conflictCount,
          int nullFieldCount,
          string documentJson)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    ArgumentException.ThrowIfNullOrWhiteSpace(resolveJobId);
    ArgumentException.ThrowIfNullOrWhiteSpace(resolvedAt);
    ArgumentException.ThrowIfNullOrWhiteSpace(documentJson);
    command.Parameters.Clear();
    command.CommandText = """
            INSERT INTO file_copy_provenance (revision_id, schema_version, evidence_version, resolve_job_id, resolved_at, conflict_count, null_field_count, doc)
            VALUES ($revisionId, $schemaVersion, $evidenceVersion, $resolveJobId, $resolvedAt, $conflictCount, $nullFieldCount, jsonb($doc))
            ON CONFLICT(revision_id) DO UPDATE SET
                    schema_version = excluded.schema_version,
                    evidence_version = excluded.evidence_version,
                    resolve_job_id = excluded.resolve_job_id,
                    resolved_at = excluded.resolved_at,
                    conflict_count = excluded.conflict_count,
                    null_field_count = excluded.null_field_count,
                    doc = excluded.doc;
            """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$schemaVersion", ItemProvenanceDocument.SchemaVersion);
    command.Parameters.AddWithValue("$evidenceVersion", evidenceVersion);
    command.Parameters.AddWithValue("$resolveJobId", resolveJobId);
    command.Parameters.AddWithValue("$resolvedAt", resolvedAt);
    command.Parameters.AddWithValue("$conflictCount", conflictCount);
    command.Parameters.AddWithValue("$nullFieldCount", nullFieldCount);
    // Text, not a BLOB: SQLite reads a BLOB argument of jsonb() as JSONB already.
    command.Parameters.Add("$doc", SqliteType.Text).Value = documentJson;
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>Reads the stored document of a revision; null when it has none.</summary>
  /// <exception cref="InvalidOperationException">The document has a schema version this build cannot read.</exception>
  public static StoredProvenance? Read(SqliteConnection connection, string revisionId, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
            SELECT schema_version, evidence_version, resolve_job_id, resolved_at, conflict_count, null_field_count, json(doc)
            FROM file_copy_provenance
            WHERE revision_id = $revisionId;
            """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    var schemaVersion = reader.GetInt32(0);
    if (schemaVersion != ItemProvenanceDocument.SchemaVersion)
    {
      throw new InvalidOperationException(
              $"The provenance of revision '{revisionId}' has schema version {schemaVersion}; this build reads version {ItemProvenanceDocument.SchemaVersion}.");
    }

    return new StoredProvenance(
            revisionId,
            schemaVersion,
            reader.GetInt32(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            Parse(reader.GetString(6)));
  }

  /// <summary>
  /// Up to <paramref name="limit"/> file copies whose current provenance the job wrote and that have
  /// a conflict or an empty field, most conflicts first, then most empty fields.
  /// </summary>
  public static IReadOnlyList<ResolutionProblemItem> ReadProblemItems(SqliteConnection connection, string jobId, int limit, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = ProblemItemsSql;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$limit", limit);
    using var reader = command.ExecuteReader();
    var items = new List<ResolutionProblemItem>();
    while (reader.Read())
    {
      items.Add(new ResolutionProblemItem(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3)));
    }

    return items;
  }

  private static string? OptionalString(JsonElement entry, string name) =>
          entry.TryGetProperty(name, out var value) ? value.GetString() : null;
}
