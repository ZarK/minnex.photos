using System.Text.Json;
using Minnex.Photos.Sidecar;

internal static class MetadataResolutionCorpusTests
{
  private static readonly string[] ItemProfiles = ["standard", "extended-formats", "video", "realworld", "negative"];

  public static void Run(string repoRoot)
  {
    ExpectedManifestsStayPerFileAndRejectFusion(repoRoot);
    NegativeExpectationsCoverInvalidValueFamilies(repoRoot);
    RetrievalExpectationsKeepDuplicateLookingFilesIndependent(repoRoot);
    FixtureBackedSelectionsMatchItemLevelExpectations(repoRoot);
    FixtureBackedImageSizesMatchItemLevelExpectations(repoRoot);
  }

  private static void ExpectedManifestsStayPerFileAndRejectFusion(string repoRoot)
  {
    foreach (var profile in ItemProfiles.Concat(["retrieval", "import-10k"]))
    {
      using var document = OpenExpected(repoRoot, profile);
      var summary = document.RootElement.GetProperty("summary");
      Require(summary.GetProperty("resolution_mode").GetString() == "per_file", $"{profile} resolution expectations must stay per-file.");
      Require(summary.GetProperty("asset_count").GetInt32() == summary.GetProperty("virtual_media_count").GetInt32(), $"{profile} should keep one virtual media record per asset.");
      if (summary.TryGetProperty("duplicate_fusion_count", out var fusion))
      {
        Require(fusion.GetInt32() == 0, $"{profile} resolution expectations must not require duplicate fusion.");
      }
    }
  }

  private static void NegativeExpectationsCoverInvalidValueFamilies(string repoRoot)
  {
    using var document = OpenExpected(repoRoot, "negative");
    var reasons = document.RootElement.GetProperty("invalid_value_expectations")
            .EnumerateArray()
            .Select(entry => entry.GetProperty("reason").GetString())
            .ToHashSet(StringComparer.Ordinal);
    foreach (var reason in new[] { "epoch_timestamp", "null_island", "sentinel_string", "impossible_dimensions", "far_future_timestamp" })
    {
      Require(reasons.Contains(reason), $"negative resolution expectations should reject {reason}.");
    }
  }

  private static void RetrievalExpectationsKeepDuplicateLookingFilesIndependent(string repoRoot)
  {
    using var document = OpenExpected(repoRoot, "retrieval");
    var isolations = document.RootElement.GetProperty("isolation_expectations").EnumerateArray().ToArray();
    Require(isolations.Length > 0, "retrieval expectations should enumerate duplicate-looking groups.");
    Require(isolations.All(entry => entry.GetProperty("library_items_per_source_file").GetBoolean()), "retrieval groups must keep one library item per source file.");
    Require(isolations.All(entry => !entry.GetProperty("cross_file_value_harvesting").GetBoolean()), "retrieval resolution must not harvest values across files.");
    Require(document.RootElement.GetProperty("summary").GetProperty("duplicate_fusion_count").GetInt32() == 0, "retrieval resolution must not create fused groups.");
  }

  private static void FixtureBackedSelectionsMatchItemLevelExpectations(string repoRoot)
  {
    foreach (var profile in ItemProfiles)
    {
      using var document = OpenExpected(repoRoot, profile);
      var compared = 0;
      foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
      {
        if (!item.TryGetProperty("resolution_expectations", out var decisions))
        {
          continue;
        }
        if (!decisions.TryGetProperty("mime_type", out var mime)
                || !mime.TryGetProperty("selected_source", out var selectedSource)
                || selectedSource.ValueKind != JsonValueKind.Object)
        {
          continue;
        }
        var source = selectedSource;
        if (!source.TryGetProperty("raw_fixture", out var fixtureElement) || fixtureElement.ValueKind != JsonValueKind.String)
        {
          continue;
        }
        var fixturePath = Path.Combine(repoRoot, fixtureElement.GetString()!);
        using var fixture = JsonDocument.Parse(File.ReadAllText(fixturePath));
        var parsed = fixture.RootElement.GetProperty("parsed_json");
        var toolRow = parsed.ValueKind == JsonValueKind.Array ? parsed[0] : parsed;
        var fields = EvidenceTestSupport.MapExiftoolOutput(item.GetProperty("source").GetProperty("relative_path").GetString()!, toolRow);
        var selectedBy = mime.GetProperty("selected_by").GetString()!;
        if (!selectedBy.StartsWith("rule:", StringComparison.Ordinal))
        {
          continue;
        }
        var result = new MetadataResolutionEngine(() => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
                .Resolve(fields, DefaultResolutionRules.All);
        var actual = result.Decisions["mime_type"];
        Require(actual.Value == mime.GetProperty("value").GetString() && actual.SelectedBy == selectedBy, $"{profile} fixture MIME selection should match {item.GetProperty("source").GetProperty("item_id").GetString()}.");
        compared++;
        if (compared >= 8)
        {
          break;
        }
      }
      Require(compared > 0 || document.RootElement.GetProperty("items").GetArrayLength() > 0, $"{profile} should provide resolution items.");
    }
  }

  /// <summary>
  /// Every image size that the expectations take from an exiftool fixture resolves the same from the
  /// evidence mapping: the value and the rule, for TIFF-based RAW files too, whose IFD0 is a preview.
  /// </summary>
  private static void FixtureBackedImageSizesMatchItemLevelExpectations(string repoRoot)
  {
    var engine = new MetadataResolutionEngine(() => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    var compared = 0;
    var fromSubIfd = 0;
    foreach (var profile in ItemProfiles)
    {
      using var document = OpenExpected(repoRoot, profile);
      foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
      {
        if (!item.TryGetProperty("resolution_expectations", out var decisions)
                || !decisions.TryGetProperty("width", out var width)
                || !width.TryGetProperty("selected_source", out var source)
                || source.ValueKind != JsonValueKind.Object
                || source.GetProperty("source_category").GetString() == "container"
                || !source.TryGetProperty("raw_fixture", out var fixtureElement)
                || fixtureElement.ValueKind != JsonValueKind.String)
        {
          continue;
        }

        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, fixtureElement.GetString()!)));
        var parsed = fixture.RootElement.GetProperty("parsed_json");
        var relativePath = item.GetProperty("source").GetProperty("relative_path").GetString()!;
        var result = engine.Resolve(EvidenceTestSupport.MapExiftoolOutput(relativePath, parsed.ValueKind == JsonValueKind.Array ? parsed[0] : parsed), DefaultResolutionRules.All);
        foreach (var field in new[] { "width", "height" })
        {
          var expected = decisions.GetProperty(field);
          var actual = result.Decisions[field];
          Require(
                  actual.Value == expected.GetProperty("value").GetRawText() && actual.SelectedBy == expected.GetProperty("selected_by").GetString(),
                  $"{profile} {relativePath}: {field} should be {expected.GetProperty("value").GetRawText()} by {expected.GetProperty("selected_by").GetString()}; got {actual.Value} by {actual.SelectedBy}.");
        }

        compared++;
        fromSubIfd += source.GetProperty("source").GetString() == "SubIFD:ImageWidth" ? 1 : 0;
      }
    }

    Require(compared >= 100 && fromSubIfd >= 5, $"The fixture-backed sizes should cover the image profiles and the RAW files whose full image is in a SubIFD; compared {compared}, {fromSubIfd} from a SubIFD.");
  }

  private static JsonDocument OpenExpected(string repoRoot, string profile) =>
          JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "expected", "resolution", $"{profile}.expected.json")));

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
