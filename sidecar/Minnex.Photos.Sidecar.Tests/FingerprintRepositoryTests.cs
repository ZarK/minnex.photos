using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using static FingerprintRepositoryTestSupport;

internal static class FingerprintRepositoryTests
{
  private static void Require(bool condition, string message) =>
          FingerprintRepositoryTestSupport.Require(condition, message);

  public static void Run()
  {
    RoundTripsHighBitSignednessAndEndianness();
    PersistsStandardFixtureBinaryAndIntegerTypes();
    CreatesContentLookupIndexesOnly();
    PersistsPartialStatusAndRejectsRetiredStatuses();
    ReplacesCurrentFingerprintInPlace();
    RejectsDuplicateRevisionIdsInBatchBeforeAnyWrite();
    RollsBackRepositoryWriteWhenTheUpdateFails();
    KeepsFingerprintsWhenTheJobIsDeleted();
    RejectsFailedOpenErrorAsStoredSuccess();
    KeepsByteIdenticalFilesAsDistinctRevisions();
    SeparatesFullAndBoundaryMatchedPartialContentHashes();
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
  }

  private static void RoundTripsHighBitSignednessAndEndianness()
  {
    Require(FingerprintHashCodec.UInt64HexToSignedInteger(HighBitFastHashHex) == HighBitFastHashSigned, "High-bit xxHash64 hex should map to the fixture signed INTEGER.");
    Require(FingerprintHashCodec.SignedIntegerToUInt64Hex(HighBitFastHashSigned) == HighBitFastHashHex, "Signed INTEGER should round-trip to lowercase uint64 hex.");
    Require(FingerprintHashCodec.UInt64HexToSignedInteger(StandardFastHashHex) == StandardFastHashSigned, "Non-high-bit xxHash64 should match fixture signed value.");

    var contentHash = FingerprintHashCodec.ContentHashFromHex(StandardContentHashHex);
    Require(contentHash.Length == 32, "SHA-256 content hash BLOB must be 32 bytes.");
    Require(FingerprintHashCodec.ContentHashToHex(contentHash) == StandardContentHashHex, "Content hash BLOB must round-trip to lowercase hex.");

    Require(FingerprintHashCodec.SignedIntegerToUInt64Hex(FingerprintHashCodec.UInt64HexToSignedInteger(HighBitDhashHex)) == HighBitDhashHex, "A 64-bit hash must round-trip through its signed INTEGER form.");
  }

  private static void PersistsStandardFixtureBinaryAndIntegerTypes()
  {
    using var database = CreateDatabase();
    var file = SeedDiscoveredFile(database.Path, "job_standard", "standard", @"C:\Photos\000000540502.jpg");
    var repository = CreateRepository(database.Path);
    var write = CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, StandardBytesHashed);

    var row = repository.ReplaceFingerprint(file.RevisionId, write);

    var where = $"WHERE revision_id = '{file.RevisionId}'";
    Require(row.RevisionId == file.RevisionId, "The repository should return the fingerprint of the revision.");
    Require(string.Equals(ScalarType(database.Path, "fingerprints", "content_hash"), "blob", StringComparison.OrdinalIgnoreCase), "content_hash must be stored as BLOB.");
    Require(string.Equals(ScalarType(database.Path, "fingerprints", "fast_hash"), "integer", StringComparison.OrdinalIgnoreCase), "fast_hash must be stored as INTEGER.");
    Require(Scalar<long>(database.Path, $"SELECT length(content_hash) FROM fingerprints {where};") == 32, "content_hash BLOB must be exactly 32 bytes.");
    Require(Scalar<string>(database.Path, $"SELECT content_hash_hex FROM fingerprints {where};") == StandardContentHashHex, "content_hash_hex must store the display hex without replacing the BLOB.");
    Require(Scalar<long>(database.Path, $"SELECT fast_hash FROM fingerprints {where};") == StandardFastHashSigned, "fast_hash must store the signed INTEGER form.");
    Require(Scalar<string>(database.Path, $"SELECT hash_status FROM fingerprints {where};") == "complete", "hash_status must persist truthfully.");
    Require(Scalar<long>(database.Path, $"SELECT bytes_hashed FROM fingerprints {where};") == StandardBytesHashed, "bytes_hashed must persist.");
    Require(Scalar<long>(database.Path, $"SELECT trailing_zero_bytes FROM fingerprints {where};") == 0, "trailing_zero_bytes should default to zero.");

    var loaded = repository.FindByRevisionId(file.RevisionId);
    Require(loaded == row with { ContentHash = loaded!.ContentHash } && loaded.ContentHash.SequenceEqual(row.ContentHash), "The stored fingerprint must read back as written.");
  }

  private static void CreatesContentLookupIndexesOnly()
  {
    using var database = CreateDatabase();
    var contentHashIndexSql = Scalar<string>(database.Path, "SELECT sql FROM sqlite_schema WHERE type = 'index' AND name = 'idx_fingerprints_content_hash';");
    Require(contentHashIndexSql.Contains("content_hash", StringComparison.OrdinalIgnoreCase), "Content-hash lookup index must cover content_hash.");
    Require(contentHashIndexSql.Contains("revision_id", StringComparison.OrdinalIgnoreCase), "Content-hash lookup index must cover revision_id so ORDER BY revision_id avoids a temp B-tree.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = 'idx_fingerprints_fast_hash';") == 1, "Schema should create the fast-hash lookup index.");
    Require(
            Scalar<int>(database.Path, "SELECT COUNT(*) FROM sqlite_schema WHERE name IN ('fingerprint_hash_segments', 'idx_hash_segments_value', 'idx_fingerprints_phash', 'idx_fingerprints_phash_dhash');") == 0,
            "Fingerprint storage must not keep perceptual indexes or a segment table.");
    Require(
            Scalar<string>(database.Path, "SELECT group_concat(name, ',') FROM (SELECT name FROM pragma_table_info('fingerprints') ORDER BY cid);") == "revision_id,content_hash,content_hash_hex,fast_hash,hash_status,bytes_hashed,trailing_zero_bytes,hashed_at",
            "Fingerprints must hold the exact byte identity of a revision only.");
    var plan = QueryPlanDetails(database.Path, "EXPLAIN QUERY PLAN SELECT revision_id FROM fingerprints WHERE content_hash = zeroblob(32) AND hash_status = 'complete' ORDER BY revision_id;");
    Require(plan.Contains("idx_fingerprints_content_hash", StringComparison.Ordinal) && !plan.Contains("TEMP B-TREE", StringComparison.Ordinal), $"The content-hash lookup should read the covering index in revision order. Plan: {plan}");
  }

  private static void PersistsPartialStatusAndRejectsRetiredStatuses()
  {
    using var database = CreateDatabase();
    var file = SeedDiscoveredFile(database.Path, "job_status_invariants", "status_invariants", @"C:\Photos\status.jpg");
    var repository = CreateRepository(database.Path);

    var partial = repository.ReplaceFingerprint(file.RevisionId, CreatePartialWrite(StandardContentHashHex, StandardFastHashHex, bytesHashed: 4_096));
    Require(partial.HashStatus == FingerprintHashStatus.Partial && partial.BytesHashed == 4_096, "partial status and its byte boundary must persist.");
    Require(Scalar<string>(database.Path, $"SELECT hash_status FROM fingerprints WHERE revision_id = '{file.RevisionId}';") == "partial", "partial status must be stored as partial.");

    // content_only described a file that did not decode; fingerprints no longer decode, so the schema rejects it.
    var schemaRejected = false;
    try
    {
      Execute(database.Path, $"UPDATE fingerprints SET hash_status = 'content_only' WHERE revision_id = '{file.RevisionId}';");
    }
    catch (SqliteException)
    {
      schemaRejected = true;
    }

    Require(schemaRejected, "The schema must reject the retired content_only status.");
    RequireThrows<PipelineSchedulerException>(() => FingerprintStorageValues.ParseHashStatus("content_only"), "Reading the retired content_only status must fail.");
  }

  private static void ReplacesCurrentFingerprintInPlace()
  {
    using var database = CreateDatabase();
    var file = SeedDiscoveredFile(database.Path, "job_replace", "replace", @"C:\Photos\IMG_0001.JPG");
    var hashedAt = DateTimeOffset.Parse("2026-01-03T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture);
    var repository = new FingerprintRepository(database.Path, () => hashedAt);

    var first = repository.ReplaceFingerprint(file.RevisionId, CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, StandardBytesHashed));
    Require(first.HashedAt == "2026-01-03T00:00:00.000Z", "Initial write must stamp hashed_at from the clock.");
    Require(first.ContentHashHex == StandardContentHashHex, "Initial write must persist the first content hash.");

    hashedAt = DateTimeOffset.Parse("2026-01-04T12:34:56.000Z", System.Globalization.CultureInfo.InvariantCulture);
    var second = repository.ReplaceFingerprint(file.RevisionId, CreateCompleteWrite(HighBitContentHashHex, HighBitFastHashHex, 335_861));

    Require(second.RevisionId == first.RevisionId, "A rerun must replace the fingerprint of the same revision.");
    Require(second.HashedAt == "2026-01-04T12:34:56.000Z", "A rerun must update hashed_at.");
    Require(second.ContentHashHex == HighBitContentHashHex, "A rerun must install the new content hash values.");
    Require(second.FastHash == FingerprintHashCodec.UInt64HexToSignedInteger(HighBitFastHashHex), "A rerun must install the new fast hash value.");

    var where = $"WHERE revision_id = '{file.RevisionId}'";
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM fingerprints {where};") == 1, "A rerun must leave exactly one fingerprint row per revision.");
    Require(Scalar<string>(database.Path, $"SELECT content_hash_hex FROM fingerprints {where};") == HighBitContentHashHex, "A rerun must install the new content hash.");
    Require(Scalar<string>(database.Path, $"SELECT hashed_at FROM fingerprints {where};") == "2026-01-04T12:34:56.000Z", "A rerun must update hashed_at in storage.");
    RequireThrows<PipelineSchedulerException>(
            () => repository.ReplaceFingerprint("file_copy_revision_unknown", CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, StandardBytesHashed)),
            "A fingerprint must belong to a revision that exists.");
  }

  private static void RejectsDuplicateRevisionIdsInBatchBeforeAnyWrite()
  {
    using var database = CreateDatabase();
    var first = SeedDiscoveredFile(database.Path, "job_duplicate_batch", "duplicate_a", @"C:\Photos\dup_a.jpg");
    var second = SeedDiscoveredFile(database.Path, "job_duplicate_batch", "duplicate_b", @"C:\Photos\dup_b.jpg");
    var repository = CreateRepository(database.Path);

    var firstWrite = CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, StandardBytesHashed);
    var secondWrite = CreateCompleteWrite(HighBitContentHashHex, HighBitFastHashHex, 335_861);
    var exception = RequireThrows<PipelineSchedulerException>(
            () => repository.ReplaceFingerprints(new[]
            {
                    (first.RevisionId, firstWrite),
                    (second.RevisionId, secondWrite),
                    (first.RevisionId, firstWrite),
            }),
            "Duplicate revision ids in one batch must be rejected.");
    Require(exception.Rule == "duplicate_revision_id", "Duplicate batch rejection should use a deterministic rule.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == 0, "Duplicate batch rejection must not persist any fingerprint rows.");

    // Existing rows must also remain untouched when a later batch is rejected for duplicates.
    repository.ReplaceFingerprint(first.RevisionId, firstWrite);
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == 1, "Valid single write after rejection should persist one row.");
    var afterExisting = RequireThrows<PipelineSchedulerException>(
            () => repository.ReplaceFingerprints(new[]
            {
                    (second.RevisionId, secondWrite),
                    (second.RevisionId, secondWrite),
            }),
            "Duplicate ids in a later batch must still be rejected.");
    Require(afterExisting.Rule == "duplicate_revision_id", "Later duplicate batch rejection should use the same rule.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == 1, "Rejected duplicate batch must leave the prior fingerprint row intact.");
    Require(Scalar<string>(database.Path, "SELECT revision_id FROM fingerprints;") == first.RevisionId, "Rejected duplicate batch must not insert a partial second row.");
  }

  private static void RollsBackRepositoryWriteWhenTheUpdateFails()
  {
    using var database = CreateDatabase();
    var file = SeedDiscoveredFile(database.Path, "job_rollback", "rollback", @"C:\Photos\IMG_0002.JPG");
    var repository = CreateRepository(database.Path);
    repository.ReplaceFingerprint(file.RevisionId, CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, StandardBytesHashed));
    Execute(database.Path, $"""
                        CREATE TRIGGER fingerprint_update_abort
                        BEFORE UPDATE ON fingerprints
                        WHEN NEW.content_hash_hex = '{HighBitContentHashHex}'
                        BEGIN
                                SELECT RAISE(ABORT, 'forced fingerprint update failure for rollback evidence');
                        END;
                        """);

    var exception = RequireThrows<SqliteException>(
            () => repository.ReplaceFingerprint(file.RevisionId, CreateCompleteWrite(HighBitContentHashHex, HighBitFastHashHex, 335_861)),
            "Repository replace must fail when the update aborts.");

    Require(exception.Message.Contains("forced fingerprint update failure", StringComparison.Ordinal), $"Repository write should surface the forced failure. Message: {exception.Message}");
    Require(Scalar<string>(database.Path, $"SELECT content_hash_hex FROM fingerprints WHERE revision_id = '{file.RevisionId}';") == StandardContentHashHex, "Transaction rollback must keep the prior fingerprint.");
  }

  /// <summary>A fingerprint belongs to a revision, so deleting the job that found the file keeps it.</summary>
  private static void KeepsFingerprintsWhenTheJobIsDeleted()
  {
    using var database = CreateDatabase();
    var file = SeedDiscoveredFile(database.Path, "job_delete_fingerprint", "delete", @"C:\Photos\IMG_0003.JPG");
    var repository = CreateRepository(database.Path);
    repository.ReplaceFingerprint(file.RevisionId, CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, StandardBytesHashed));

    Execute(database.Path, "DELETE FROM jobs WHERE id = 'job_delete_fingerprint';");

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM discovered_files;") == 0, "Deleting a job should delete its discovered files.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == 1 && repository.FindByRevisionId(file.RevisionId) is not null, "Deleting a job must keep the fingerprints of the revisions it found.");
  }

  private static void RejectsFailedOpenErrorAsStoredSuccess()
  {
    using var database = CreateDatabase();
    var file = SeedDiscoveredFile(database.Path, "job_open_error", "open_error", @"C:\Photos\missing.jpg");
    var repository = CreateRepository(database.Path);

    var exception = RequireThrows<PipelineSchedulerException>(
            () => repository.ReplaceFingerprint(file.RevisionId, new FingerprintWrite(
                    FingerprintHashCodec.ContentHashFromHex(StandardContentHashHex),
                    StandardContentHashHex,
                    StandardFastHashSigned,
                    FingerprintHashStatus.Failed,
                    0)),
            "Open-error fingerprints must not be stored as success-shaped records.");
    Require(exception.Rule == "fingerprint_open_error_not_stored", "Open-error storage rejection should use a deterministic rule.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM fingerprints WHERE revision_id = '{file.RevisionId}';") == 0, "Open-error path must create no fingerprint row.");
  }

  /// <summary>Same bytes are not the same photo: byte-identical files are two revisions of two file copies that share a content hash.</summary>
  private static void KeepsByteIdenticalFilesAsDistinctRevisions()
  {
    using var database = CreateDatabase();
    var left = SeedDiscoveredFile(database.Path, "job_identical", "identical_a", @"C:\Photos\alias\000000540502.jpg");
    var right = SeedDiscoveredFile(database.Path, "job_identical", "identical_b", @"C:\Photos\alias\000000540502.jpe");
    var distinct = SeedDiscoveredFile(database.Path, "job_identical", "distinct", @"C:\Photos\000000540502.png");
    var repository = CreateRepository(database.Path);

    var identicalWrite = CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, StandardBytesHashed);
    repository.ReplaceFingerprint(left.RevisionId, identicalWrite);
    repository.ReplaceFingerprint(right.RevisionId, identicalWrite);
    repository.ReplaceFingerprint(distinct.RevisionId, CreateCompleteWrite(DistinctContentHashHex, HighBitFastHashHex, 200_000));

    var matches = repository.FindRevisionIdsByContentHash(FingerprintHashCodec.ContentHashFromHex(StandardContentHashHex));
    Require(matches.SequenceEqual(new[] { left.RevisionId, right.RevisionId }, StringComparer.Ordinal), "Shared content hash lookup should return both revisions.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == 3, "Storage must keep one fingerprint row per revision.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copies;") == 3 && Scalar<int>(database.Path, "SELECT COUNT(*) FROM minnex_items;") == 3, "Identical content must remain separate file copies and minnex items.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints WHERE content_hash_hex = '" + DistinctContentHashHex + "';") == 1, "Non-identical counterexample must store a different content hash.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(DISTINCT content_hash_hex) FROM fingerprints;") == 2, "Non-identical pair must not share a content hash.");
  }

  private static void SeparatesFullAndBoundaryMatchedPartialContentHashes()
  {
    using var database = CreateDatabase();
    var complete = SeedDiscoveredFile(database.Path, "job_hash_boundaries", "complete", @"C:\Photos\complete.bin");
    var partialMatch = SeedDiscoveredFile(database.Path, "job_hash_boundaries", "partial_match", @"C:\Photos\partial-match.bin");
    var partialDifferentBoundary = SeedDiscoveredFile(database.Path, "job_hash_boundaries", "partial_other", @"C:\Photos\partial-other.bin");
    var failed = SeedDiscoveredFile(database.Path, "job_hash_boundaries", "failed", @"C:\Photos\failed.bin");
    var repository = CreateRepository(database.Path);
    repository.ReplaceFingerprint(complete.RevisionId, CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, 4_096));
    repository.ReplaceFingerprint(partialMatch.RevisionId, CreatePartialWrite(StandardContentHashHex, StandardFastHashHex, 4_096));
    repository.ReplaceFingerprint(partialDifferentBoundary.RevisionId, CreatePartialWrite(StandardContentHashHex, StandardFastHashHex, 8_192));
    repository.ReplaceFingerprint(failed.RevisionId, CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, 4_096));
    Execute(database.Path, $"UPDATE fingerprints SET hash_status = 'failed' WHERE revision_id = '{failed.RevisionId}';");
    var hash = FingerprintHashCodec.ContentHashFromHex(StandardContentHashHex);

    var completeMatches = repository.FindRevisionIdsByContentHash(hash);
    var partialMatches = repository.FindPartialRevisionIdsByContentHash(hash, 4_096);

    Require(completeMatches.SequenceEqual(new[] { complete.RevisionId }, StringComparer.Ordinal), "Complete content-hash lookup must exclude partial prefix hashes and failed rows.");
    Require(partialMatches.SequenceEqual(new[] { partialMatch.RevisionId }, StringComparer.Ordinal), "Partial content-hash lookup must require an equal byte boundary.");
    RequireThrows<PipelineSchedulerException>(
            () => repository.FindPartialRevisionIdsByContentHash(hash, 0),
            "Partial content-hash lookup must reject a zero byte boundary.");
  }
}
