using System.Globalization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using static FingerprintRepositoryTestSupport;

internal static class PerceptualHashRepositoryTests
{
  private static readonly DateTimeOffset HashedAt = DateTimeOffset.Parse("2026-01-03T00:00:00.000Z", CultureInfo.InvariantCulture);
  private static readonly DateTimeOffset SourceModifiedAt = DateTimeOffset.Parse("2026-01-02T03:04:05.678Z", CultureInfo.InvariantCulture);

  private static void Require(bool condition, string message) =>
          FingerprintRepositoryTestSupport.Require(condition, message);

  public static void Run()
  {
    UpsertStoresHashesBitExactlyAndReplacesTheRow();
    KeepsOneRowPerRevision();
    WritesFollowTheCallerTransaction();
    RejectsRowsWithoutDecodeProvenance();
    KeepsTheHashWhenTheJobIsDeleted();
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
  }

  private static void UpsertStoresHashesBitExactlyAndReplacesTheRow()
  {
    using var database = CreateDatabase();
    var file = SeedDiscoveredFile(database.Path, "job_perceptual", "high_bit", @"C:\Photos\high-bit.jpg");
    var repository = new PerceptualHashRepository(() => HashedAt);
    var highBitDhash = FingerprintHashCodec.UInt64HexToSignedInteger("f0f1d1198ccd8e0f");
    var highBitPhash = FingerprintHashCodec.UInt64HexToSignedInteger(HighBitPhashHex);
    Require(highBitDhash < 0 && highBitPhash < 0, "The fixture hashes must have the high bit set.");

    using (var connection = OpenConnection(database.Path))
    using (var command = connection.CreateCommand())
    {
      var written = repository.Upsert(command, Write(file.RevisionId, highBitDhash, highBitPhash, 1, FingerprintDecodePath.RawPreview, PerceptualInputArtifactClass.EmbeddedPreview, 42_000));
      var read = repository.FindByRevisionId(command, file.RevisionId);
      Require(read == written, "The stored row must read back as written.");
      Require(read!.Dhash == highBitDhash && read.Phash == highBitPhash, "High-bit hashes must round-trip bit for bit.");
      Require(FingerprintHashCodec.SignedIntegerToUInt64Hex(read.Dhash!.Value) == "f0f1d1198ccd8e0f", "dHash must keep the unsigned bit pattern.");
      Require(read.DecodePath == FingerprintDecodePath.RawPreview && read.ArtifactClass == PerceptualInputArtifactClass.EmbeddedPreview, "Decode provenance must round-trip.");
      Require(read.SourceSize == 42_000 && read.SourceModifiedAt == "2026-01-02T03:04:05.678Z", "Source size and modification time must round-trip.");
      Require(read.HashedAt == "2026-01-03T00:00:00.000Z", "hashed_at must come from the repository clock.");
      Require(read.DescribesSource(42_000, SourceModifiedAt), "The row must describe the source it was hashed from.");
      Require(!read.DescribesSource(42_001, SourceModifiedAt), "A size change must not match.");
      Require(!read.DescribesSource(42_000, SourceModifiedAt.AddSeconds(1)), "A modification-time change must not match.");

      var replaced = repository.Upsert(command, Write(file.RevisionId, 7, 9, 2, FingerprintDecodePath.RawFull, PerceptualInputArtifactClass.RenderedProxy, 43_000));
      Require(repository.FindByRevisionId(command, file.RevisionId) == replaced, "A second upsert must replace the row.");
      Require(replaced.HashVersion == 2 && replaced.DecodePath == FingerprintDecodePath.RawFull, "The replacement must carry its own version and decode path.");
    }

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM perceptual_hashes;") == 1, "One revision must own one row.");
    Require(string.Equals(ScalarType(database.Path, "perceptual_hashes", "dhash"), "integer", StringComparison.OrdinalIgnoreCase), "dhash must be stored as INTEGER.");
    Require(string.Equals(ScalarType(database.Path, "perceptual_hashes", "phash"), "integer", StringComparison.OrdinalIgnoreCase), "phash must be stored as INTEGER.");
  }

  /// <summary>A changed version of a file copy is a revision of its own, with a hash row of its own.</summary>
  private static void KeepsOneRowPerRevision()
  {
    using var database = CreateDatabase();
    var active = SeedDiscoveredFile(database.Path, "job_perceptual", "kept", @"C:\Photos\kept.jpg");
    var pending = LibraryTestRecords.AddPendingRevision(database.Path, "job_perceptual_rescan", active.FileCopyId, "kept_v2", 43_000, SourceModifiedAt.AddHours(1));
    var repository = new PerceptualHashRepository(() => HashedAt);
    using var connection = OpenConnection(database.Path);
    using var command = connection.CreateCommand();
    repository.Upsert(command, Write(active.RevisionId, 1, 2));
    repository.Upsert(command, Write(pending.RevisionId, 3, 4));

    Require(repository.FindByRevisionId(command, active.RevisionId)!.Phash == 2 && repository.FindByRevisionId(command, pending.RevisionId)!.Phash == 4, "Each revision must keep its own hashes.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM perceptual_hashes;") == 2, "Two revisions must own two rows.");
  }

  private static void WritesFollowTheCallerTransaction()
  {
    using var database = CreateDatabase();
    var file = SeedDiscoveredFile(database.Path, "job_perceptual", "rollback", @"C:\Photos\rollback.jpg");
    var repository = new PerceptualHashRepository(() => HashedAt);
    using (var connection = OpenConnection(database.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      repository.Upsert(command, Write(file.RevisionId, 1, 2));
      transaction.Rollback();
    }

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM perceptual_hashes;") == 0, "A rolled-back item write must not leave a hash row.");
  }

  private static void RejectsRowsWithoutDecodeProvenance()
  {
    using var database = CreateDatabase();
    var file = SeedDiscoveredFile(database.Path, "job_perceptual", "invalid", @"C:\Photos\invalid.jpg");
    var repository = new PerceptualHashRepository(() => HashedAt);
    using var connection = OpenConnection(database.Path);
    using var command = connection.CreateCommand();
    RequireThrows<PipelineSchedulerException>(() => repository.Upsert(command, Write(file.RevisionId, 1, 2, decodePath: FingerprintDecodePath.None)), "A row without a decode path must be rejected.");
    RequireThrows<PipelineSchedulerException>(() => repository.Upsert(command, Write(file.RevisionId, 1, 2, artifactClass: PerceptualInputArtifactClass.None)), "A row without an input artifact must be rejected.");
    RequireThrows<PipelineSchedulerException>(() => repository.Upsert(command, Write(file.RevisionId, 1, 2, hashVersion: 0)), "Hash version 0 must be rejected.");
    RequireThrows<SqliteException>(() => repository.Upsert(command, Write("file_copy_revision_missing", 1, 2)), "A row for an unknown revision must violate the foreign key.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM perceptual_hashes;") == 0, "Rejected writes must not store rows.");
  }

  /// <summary>A hash belongs to a revision, so deleting the job that found the file keeps it.</summary>
  private static void KeepsTheHashWhenTheJobIsDeleted()
  {
    using var database = CreateDatabase();
    var file = SeedDiscoveredFile(database.Path, "job_perceptual", "cascade", @"C:\Photos\cascade.jpg");
    using (var connection = OpenConnection(database.Path))
    using (var command = connection.CreateCommand())
    {
      new PerceptualHashRepository(() => HashedAt).Upsert(command, Write(file.RevisionId, 1, 2));
    }

    Execute(database.Path, "DELETE FROM jobs WHERE id = 'job_perceptual';");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM discovered_files;") == 0, "Deleting the job must delete its discovered files.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM perceptual_hashes;") == 1, "Deleting the job must keep the revision's hash row.");
  }

  private static PerceptualHashWrite Write(
          string revisionId,
          long dhash,
          long phash,
          int hashVersion = 1,
          FingerprintDecodePath decodePath = FingerprintDecodePath.LibvipsStill,
          PerceptualInputArtifactClass artifactClass = PerceptualInputArtifactClass.SourceDecode,
          long sourceSize = 42_000) =>
          new(revisionId, dhash, phash, hashVersion, decodePath, artifactClass, sourceSize, SourceModifiedAt);
}
