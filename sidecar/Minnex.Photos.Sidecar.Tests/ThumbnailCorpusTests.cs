using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using NetVips;
using static ThumbnailTestSupport;

internal static class ThumbnailCorpusTests
{
  private static void Require(bool condition, string message) =>
          ThumbnailTestSupport.Require(condition, message);

  public static void Run(string repoRoot)
  {
    StandardManifestItemsReceiveThreeArtifactsAndAspectRatio(repoRoot);
    NegativeManifestFailuresDoNotCreatePointersOrPositiveRows(repoRoot);
    ProfileManifestsRecordSharedDecodePaths(repoRoot, "extended-formats");
    ProfileManifestsRecordSharedDecodePaths(repoRoot, "realworld");
    ProfileManifestsRecordSharedDecodePaths(repoRoot, "video");
  }

  private static void StandardManifestItemsReceiveThreeArtifactsAndAspectRatio(string repoRoot)
  {
    using var database = CreateDatabase();
    using var expected = OpenExpected(repoRoot, "standard");
    var executor = CreateExecutor(database, encoder: new ThumbnailArtifactFiles());
    var generated = 0;
    foreach (var item in expected.RootElement.GetProperty("items").EnumerateArray())
    {
      if (item.GetProperty("thumbnail_status").GetString() != "generated")
      {
        continue;
      }

      var source = item.GetProperty("source");
      var itemId = source.GetProperty("item_id").GetString()!;
      var relativePath = source.GetProperty("relative_path").GetString()!;
      var sourceDimensions = item.GetProperty("source_dimensions");
      var sourcePath = Path.Combine(database.Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
      var sourceWidth = sourceDimensions.GetProperty("width").GetInt32();
      var sourceHeight = sourceDimensions.GetProperty("height").GetInt32();
      Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
      using (var still = Image.Black(Math.Max(sourceWidth, 1), Math.Max(sourceHeight, 1)) + new[] { 48d, 80d, 112d })
      {
        still.Jpegsave(sourcePath, q: 88, keep: Enums.ForeignKeep.None);
      }

      SeedLibraryItem(
              database.Path,
              itemId,
              sourcePath,
              sourceDimensions.GetProperty("width").GetInt32(),
              sourceDimensions.GetProperty("height").GetInt32(),
              orientation: 1,
              fileSize: source.GetProperty("byte_size").GetInt64(),
              relativePath: relativePath);
      var result = RunItem(executor, database, itemId);
      Require(result?.Success == true, $"{itemId} should receive generated thumbnail artifacts.");
      var artifacts = new ThumbnailRepository(database.Path).ListByRevisionId(itemId);
      Require(artifacts.Count == 3, $"{itemId} should persist three artifact rows.");
      var expectedAspect = item.GetProperty("corrected_aspect_ratio").GetDouble();
      var storedAspect = Scalar<double>(database.Path, $"SELECT aspect_ratio FROM minnex_items WHERE id = '{itemId}';");
      Require(Math.Abs(storedAspect - expectedAspect) < 0.000001, $"{itemId} aspect ratio should match the expected-output manifest. Expected {expectedAspect}, got {storedAspect}.");
      var template = item.GetProperty("thumbnail_path_template").GetString()!;
      Require(ThumbnailPaths.Template(itemId, ThumbnailTiers.JpegFormat) == template, $"{itemId} should use the expected path template.");
      Require(artifacts.All(row => row.FilePath.Replace('\\', '/').EndsWith(template.Replace("{size}", row.SizeTier)["thumbnails".Length..], StringComparison.Ordinal)), $"{itemId} tier files should follow the expected path template.");
      Require(artifacts.All(row => row.DecodePath == item.GetProperty("decode_path").GetString()), $"{itemId} decode path should match the expected-output manifest.");
      foreach (var expectedArtifact in item.GetProperty("artifacts").EnumerateArray())
      {
        var tier = expectedArtifact.GetProperty("size_tier").GetString()!;
        var stored = artifacts.Single(row => row.SizeTier == tier);
        Require(stored.Width == expectedArtifact.GetProperty("width").GetInt32(), $"{itemId} {tier} width should match the expected-output manifest.");
        Require(stored.Height == expectedArtifact.GetProperty("height").GetInt32(), $"{itemId} {tier} height should match the expected-output manifest.");
        Require(stored.Format == expectedArtifact.GetProperty("format").GetString(), $"{itemId} {tier} format should match the expected-output manifest.");
        Require(stored.DecodePath == expectedArtifact.GetProperty("decode_path").GetString(), $"{itemId} {tier} decode path should match the expected-output manifest.");
        Require(stored.EncodePath == expectedArtifact.GetProperty("encode_path").GetString(), $"{itemId} {tier} encode path should match the expected-output manifest.");
        Require(stored.Quality == expectedArtifact.GetProperty("quality").GetInt32(), $"{itemId} {tier} quality should match the expected-output manifest.");
        Require(stored.ArtifactClass == expectedArtifact.GetProperty("artifact_class").GetString(), $"{itemId} {tier} artifact class should match the expected-output manifest.");
        Require(File.Exists(stored.FilePath), $"{itemId} {tier} must write a cache file.");
        var header = File.ReadAllBytes(stored.FilePath);
        Require(header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8, $"{itemId} {tier} must be a JPEG file, not a stub marker.");
        using var encoded = Image.NewFromFile(stored.FilePath, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error, revalidate: true);
        Require(encoded.Width == stored.Width && encoded.Height == stored.Height, $"{itemId} {tier} encoded pixels must match stored dimensions.");
      }

      generated++;
    }

    Require(generated == expected.RootElement.GetProperty("summary").GetProperty("generated_count").GetInt32(), "Every successful standard-corpus item should receive thumbnail artifacts.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts;") == expected.RootElement.GetProperty("summary").GetProperty("artifact_count").GetInt32(), "Standard corpus generation should persist the expected artifact count.");
  }

  private static void NegativeManifestFailuresDoNotCreatePointersOrPositiveRows(string repoRoot)
  {
    using var database = CreateDatabase();
    using var expected = OpenExpected(repoRoot, "negative");
    var executor = CreateExecutor(database);
    var failedCount = 0;
    var generatedCount = 0;
    foreach (var item in expected.RootElement.GetProperty("items").EnumerateArray())
    {
      var status = item.GetProperty("thumbnail_status").GetString();
      var source = item.GetProperty("source");
      var itemId = source.GetProperty("item_id").GetString()!;
      var relativePath = source.GetProperty("relative_path").GetString()!;
      var sourcePath = Path.Combine(database.Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
      if (status == "not_applicable")
      {
        continue;
      }

      if (status == "failed")
      {
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        if (item.GetProperty("failure_reason").GetString() == "zero_byte")
        {
          File.WriteAllBytes(sourcePath, Array.Empty<byte>());
        }
        else if (item.GetProperty("failure_reason").GetString() == "source_unreadable")
        {
          // Seed a library item whose source path does not exist.
        }
        else
        {
          File.WriteAllText(sourcePath, "not-a-decodable-image");
        }

        var width = 0;
        var height = 0;
        if (item.TryGetProperty("source_dimensions", out var dimensions) && dimensions.ValueKind == JsonValueKind.Object)
        {
          width = dimensions.GetProperty("width").GetInt32();
          height = dimensions.GetProperty("height").GetInt32();
        }

        SeedLibraryItem(
                database.Path,
                itemId,
                sourcePath,
                Math.Max(width, 0),
                Math.Max(height, 0),
                fileSize: source.GetProperty("byte_size").GetInt64(),
                relativePath: relativePath);
        if (width <= 0 || height <= 0)
        {
          Execute(database.Path, $"UPDATE file_copy_resolutions SET width = NULL, height = NULL WHERE revision_id = '{itemId}';");
        }

        if (item.GetProperty("failure_reason").GetString() == "source_unreadable" && File.Exists(sourcePath))
        {
          File.Delete(sourcePath);
        }

        var result = RunItem(executor, database, itemId);
        Require(result is { Success: false }, $"{itemId} should remain blocked or failed.");
        Require(ScalarOrNull(database.Path, $"SELECT aspect_ratio FROM minnex_items WHERE id = '{itemId}';") is null, $"{itemId} must not change its minnex item.");
        Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = '{itemId}';") == 0, $"{itemId} must not receive positive artifact rows.");
        failedCount++;
        continue;
      }

      var generatedDimensions = item.GetProperty("source_dimensions");
      SeedLibraryItem(
              database.Path,
              itemId,
              sourcePath,
              generatedDimensions.GetProperty("width").GetInt32(),
              generatedDimensions.GetProperty("height").GetInt32(),
              fileSize: source.GetProperty("byte_size").GetInt64(),
              relativePath: relativePath);
      Require(RunItem(executor, database, itemId)?.Success == true, $"{itemId} is a generated negative-corpus edge and should still persist artifacts.");
      generatedCount++;
    }

    Require(failedCount == expected.RootElement.GetProperty("summary").GetProperty("failed_count").GetInt32(), "Negative corpus failures should match the expected-output manifest.");
    Require(generatedCount == expected.RootElement.GetProperty("summary").GetProperty("generated_count").GetInt32(), "Negative corpus generated edges should match the expected-output manifest.");
  }

  private static void ProfileManifestsRecordSharedDecodePaths(string repoRoot, string corpusId)
  {
    using var expected = OpenExpected(repoRoot, corpusId);
    var generated = 0;
    var failed = 0;
    foreach (var item in expected.RootElement.GetProperty("items").EnumerateArray())
    {
      var status = item.GetProperty("thumbnail_status").GetString();
      var decodePath = item.TryGetProperty("decode_path", out var path) && path.ValueKind == JsonValueKind.String
              ? path.GetString()
              : null;
      if (status == "generated")
      {
        Require(
                decodePath is ThumbnailDecodePaths.LibvipsStill
                        or ThumbnailDecodePaths.FfmpegHeif
                        or ThumbnailDecodePaths.RawPreview
                        or ThumbnailDecodePaths.RawFull
                        or ThumbnailDecodePaths.ImagePrep
                        or ThumbnailDecodePaths.FfmpegKeyframe,
                $"{corpusId} generated item must use a shared decode path.");
        generated++;
      }
      else if (status == "failed")
      {
        Require(decodePath == "failed", $"{corpusId} failed item must record decode_path failed.");
        failed++;
      }
    }

    Require(generated == expected.RootElement.GetProperty("summary").GetProperty("generated_count").GetInt32(), $"{corpusId} generated count must match the expected-output manifest.");
    Require(failed == expected.RootElement.GetProperty("summary").GetProperty("failed_count").GetInt32(), $"{corpusId} failed count must match the expected-output manifest.");
  }

  private static JsonDocument OpenExpected(string repoRoot, string corpusId)
  {
    var path = Path.Combine(repoRoot, "testdata", "expected", "thumbnails", $"{corpusId}.expected.json");
    Require(File.Exists(path), $"Expected thumbnail manifest is missing: {path}");
    return JsonDocument.Parse(File.ReadAllText(path));
  }
}
