using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// One stored evidence document: the evidence version counts the extractions of this revision, and
/// the extraction job is the job that wrote the current document.
/// </summary>
public sealed record StoredEvidence(
        string RevisionId,
        int SchemaVersion,
        int EvidenceVersion,
        string ExtractionJobId,
        string ExtractedAt,
        MetadataEvidenceDocument Document);

/// <summary>
/// Writes and reads the one evidence document of each revision in <c>file_evidence</c>. The
/// document is stored as SQLite JSONB.
/// </summary>
public static class MetadataEvidenceStore
{
  public static LibrarySchemaPart SchemaPart { get; } = new("evidence", new[]
  {
    """
    -- One evidence document per revision: every value the metadata tools returned, as SQLite JSONB.
    -- extraction_job_id records the job that wrote the document; it is not a reference.
    CREATE TABLE IF NOT EXISTS file_evidence (
        revision_id TEXT PRIMARY KEY REFERENCES file_copy_revisions(id),
        schema_version INTEGER NOT NULL CHECK (schema_version >= 1),
        evidence_version INTEGER NOT NULL CHECK (evidence_version >= 1),
        extraction_job_id TEXT NOT NULL,
        extracted_at TEXT NOT NULL,
        doc BLOB NOT NULL CHECK (json_valid(doc, 4))
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_file_evidence_catalogues ON file_evidence(revision_id) WHERE json_array_length(doc, '$.catalogues') > 0;",
  }, RevisionTables: new[] { "file_evidence" });

  /// <summary>
  /// Stores the document of a revision on the caller's command and transaction, replacing an
  /// earlier one, and returns its evidence version: 1 for the first document, one more for each
  /// replacement.
  /// </summary>
  public static int Upsert(SqliteCommand command, string revisionId, string jobId, string extractedAt, string documentJson)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
    ArgumentException.ThrowIfNullOrWhiteSpace(extractedAt);
    ArgumentException.ThrowIfNullOrWhiteSpace(documentJson);
    command.Parameters.Clear();
    command.CommandText = """
            INSERT INTO file_evidence (revision_id, schema_version, evidence_version, extraction_job_id, extracted_at, doc)
            VALUES ($revisionId, $schemaVersion, 1, $jobId, $extractedAt, jsonb($doc))
            ON CONFLICT(revision_id) DO UPDATE SET
                    schema_version = excluded.schema_version,
                    evidence_version = file_evidence.evidence_version + 1,
                    extraction_job_id = excluded.extraction_job_id,
                    extracted_at = excluded.extracted_at,
                    doc = excluded.doc
            RETURNING evidence_version;
            """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$schemaVersion", MetadataEvidenceDocument.SchemaVersion);
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$extractedAt", extractedAt);
    // Text, not a BLOB: SQLite reads a BLOB argument of jsonb() as JSONB already.
    command.Parameters.Add("$doc", SqliteType.Text).Value = documentJson;
    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  /// <summary>Reads the stored document of a revision; null when it has none.</summary>
  /// <exception cref="InvalidOperationException">The document has a schema version this build cannot read.</exception>
  public static StoredEvidence? Read(SqliteConnection connection, string revisionId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    using var command = connection.CreateCommand();
    command.CommandText = """
            SELECT schema_version, evidence_version, extraction_job_id, extracted_at, json(doc)
            FROM file_evidence
            WHERE revision_id = $revisionId;
            """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    return ReadStored(reader, revisionId, 0);
  }

  /// <summary>
  /// Reads the stored documents of many revisions with one query, keyed by revision id; a revision
  /// without a document is left out.
  /// </summary>
  /// <exception cref="InvalidOperationException">A document has a schema version this build cannot read.</exception>
  public static IReadOnlyDictionary<string, StoredEvidence> ReadMany(SqliteConnection connection, IEnumerable<string> revisionIds, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(revisionIds);
    var evidence = new Dictionary<string, StoredEvidence>(StringComparer.Ordinal);
    var ids = revisionIds.Distinct(StringComparer.Ordinal).ToArray();
    if (ids.Length == 0)
    {
      return evidence;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
            SELECT revision_id, schema_version, evidence_version, extraction_job_id, extracted_at, json(doc)
            FROM file_evidence
            WHERE revision_id IN (SELECT value FROM json_each($ids));
            """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var revisionId = reader.GetString(0);
      evidence[revisionId] = ReadStored(reader, revisionId, 1);
    }

    return evidence;
  }

  /// <summary>
  /// The evidence version of a revision's stored document on the caller's command and transaction;
  /// null when it has none.
  /// </summary>
  public static int? ReadVersion(SqliteCommand command, string revisionId)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    command.Parameters.Clear();
    command.CommandText = "SELECT evidence_version FROM file_evidence WHERE revision_id = $revisionId;";
    command.Parameters.AddWithValue("$revisionId", revisionId);
    var version = command.ExecuteScalar();
    command.Parameters.Clear();
    return version is null or DBNull ? null : Convert.ToInt32(version, CultureInfo.InvariantCulture);
  }

  /// <summary>The schema version of a revision's stored document; null when it has none.</summary>
  public static int? ReadSchemaVersion(SqliteConnection connection, string revisionId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT schema_version FROM file_evidence WHERE revision_id = $revisionId;";
    command.Parameters.AddWithValue("$revisionId", revisionId);
    var version = command.ExecuteScalar();
    return version is null or DBNull ? null : Convert.ToInt32(version, CultureInfo.InvariantCulture);
  }

  /// <summary>Reads schema version, evidence version, job, time and document text from <paramref name="first"/> on.</summary>
  private static StoredEvidence ReadStored(SqliteDataReader reader, string revisionId, int first)
  {
    var schemaVersion = reader.GetInt32(first);
    if (schemaVersion is < MetadataEvidenceDocument.OldestReadableSchemaVersion or > MetadataEvidenceDocument.SchemaVersion)
    {
      throw new InvalidOperationException(
              $"The evidence of revision '{revisionId}' has schema version {schemaVersion}; this build reads versions {MetadataEvidenceDocument.OldestReadableSchemaVersion} to {MetadataEvidenceDocument.SchemaVersion}.");
    }

    return new StoredEvidence(
            revisionId,
            schemaVersion,
            reader.GetInt32(first + 1),
            reader.GetString(first + 2),
            reader.GetString(first + 3),
            MetadataEvidenceBuilder.Parse(reader.GetString(first + 4)));
  }
}
