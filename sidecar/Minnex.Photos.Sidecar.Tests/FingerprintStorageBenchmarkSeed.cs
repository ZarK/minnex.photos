using System.Globalization;
using Minnex.Photos.Sidecar;
using static FingerprintRepositoryTestSupport;

internal static class FingerprintStorageBenchmarkSeed
{
  /// <summary>Seeds <paramref name="count"/> files found new by one job; their revision ids follow <see cref="FingerprintStorageBenchmark.FormatRevisionId"/>.</summary>
  public static IReadOnlyList<string> SeedRevisions(string databasePath, string jobId, int count)
  {
    InsertJobIfMissing(databasePath, jobId);
    return LibraryTestRecords.SeedFiles(
            databasePath,
            jobId,
            @"C:\Photos",
            Enumerable.Range(0, count).Select(index => (FingerprintStorageBenchmark.FormatRevisionKey(index), $"scale_{index:D8}.jpg", 42_000L)).ToArray());
  }

  /// <summary>Seeds one file per pinned fixture under one folder.</summary>
  public static void SeedFixtureRevisions(string databasePath, string jobId, IReadOnlyList<FingerprintPinnedFixture> fixtures)
  {
    InsertJobIfMissing(databasePath, jobId);
    var revisionIds = LibraryTestRecords.SeedFiles(
            databasePath,
            jobId,
            @"C:\Photos\fixtures",
            fixtures.Select(fixture => (fixture.Key, fixture.RelativePath, fixture.Write.BytesHashed)).ToArray());
    FingerprintRepositoryTestSupport.Require(revisionIds.SequenceEqual(fixtures.Select(fixture => fixture.RevisionId), StringComparer.Ordinal), "Each fixture should get the revision its key names.");
  }

  public static (string RevisionId, FingerprintWrite Write)[] BuildSyntheticBatch(
          IReadOnlyList<string> revisionIds,
          int count)
  {
    var standardWrite = CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, StandardBytesHashed);
    var duplicateWrite = CreateCompleteWrite(FingerprintStorageBenchmark.DuplicateContentHashHex, "1111111111111111", 1_024);
    var batch = new (string RevisionId, FingerprintWrite Write)[count];
    var midpoint = count / 2;
    for (var index = 0; index < count; index++)
    {
      if (index == midpoint)
      {
        batch[index] = (revisionIds[index], standardWrite);
        continue;
      }

      if (index is 0 or 1)
      {
        batch[index] = (revisionIds[index], duplicateWrite);
        continue;
      }

      var uniqueHex = index.ToString("x64", CultureInfo.InvariantCulture);
      var uniqueBlob = FingerprintHashCodec.ContentHashFromHex(uniqueHex);
      batch[index] = (
              revisionIds[index],
              new FingerprintWrite(
                      uniqueBlob,
                      FingerprintHashCodec.ContentHashToHex(uniqueBlob),
                      unchecked((long)(ulong)index),
                      FingerprintHashStatus.Complete,
                      1_000));
    }

    return batch;
  }
}
