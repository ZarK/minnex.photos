using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>
/// Local verification gate comparing production tool adapters against the
/// checked-in fixture adapters for the same corpus items. Requires real
/// exiftool/ffprobe plus materialized corpora, so it only runs when
/// MINNEX_RUN_TOOL_PARITY=1 is set explicitly.
///
/// Documented tool-version tolerances: the fixture-mapped field set must be a
/// subset of the production-mapped field set (newer tool versions may add
/// tags), shared numeric values must agree within 0.001, and shared string
/// values must match exactly.
/// </summary>
internal static class MetadataToolAdapterParityTests
{
  private static readonly string[] Profiles = { "standard", "video", "extended-formats", "realworld" };
  private const int MaxItemsPerProfile = 4;

  public static void Run(string repoRoot)
  {
    if (Environment.GetEnvironmentVariable("MINNEX_RUN_TOOL_PARITY") != "1")
    {
      TestGroups.Skip("MetadataToolAdapterParityTests", "MINNEX_RUN_TOOL_PARITY=1 with real exiftool and ffprobe and the materialized corpora");
      return;
    }

    var fixtureStore = new FixtureMetadataToolStore(Path.Combine(repoRoot, "testdata", "fixtures"));
    var slotSource = new ExternalToolSlotSource();
    var launcher = new DefaultExternalProcessLauncher();
    var locator = new MetadataToolLocator(launcher);
    var options = MetadataExtractionToolOptions.CreateDefault();
    using var exiftool = new ExiftoolStayOpenAdapter(launcher, locator, options);
    using var ffprobe = new FfprobeAdapter(launcher, locator, options, slotSource);
    Require(exiftool.ProbeAvailability().Available, "Parity gate requires a real exiftool installation.");
    Require(ffprobe.ProbeAvailability().Available, "Parity gate requires a real ffprobe installation.");

    var comparedItems = 0;
    foreach (var profile in Profiles)
    {
      comparedItems += CompareProfile(repoRoot, profile, fixtureStore, exiftool, ffprobe);
    }

    Require(comparedItems > 0, "Parity gate should compare at least one corpus item; materialize the standard corpus first.");
    Console.WriteLine($"Tool adapter parity verified for {comparedItems} corpus items.");
  }

  private static int CompareProfile(
          string repoRoot,
          string profile,
          FixtureMetadataToolStore fixtureStore,
          ExiftoolStayOpenAdapter exiftool,
          FfprobeAdapter ffprobe)
  {
    var manifestPath = Path.Combine(repoRoot, "testdata", "manifests", $"{profile}.manifest.json");
    var corpusRoot = Path.Combine(repoRoot, "testdata", "corpora", profile);
    if (!File.Exists(manifestPath) || !Directory.Exists(corpusRoot))
    {
      TestGroups.Skip($"MetadataToolAdapterParityTests: profile {profile}", $"the test media testdata/corpora/{profile}");
      return 0;
    }

    using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
    var compared = 0;
    foreach (var item in manifest.RootElement.GetProperty("items").EnumerateArray())
    {
      if (compared >= MaxItemsPerProfile)
      {
        break;
      }

      var kind = item.GetProperty("kind").GetString();
      if (kind is not ("image" or "animated_image" or "video"))
      {
        continue;
      }

      var relativePath = item.GetProperty("relative_path").GetString()!;
      var filePath = Path.GetFullPath(Path.Combine(corpusRoot, relativePath));
      if (!File.Exists(filePath) || !HashMatches(filePath, item.GetProperty("sha256").GetString()!))
      {
        continue;
      }

      var toolName = kind == "video" ? "ffprobe" : "exiftool";
      var fixtureResult = fixtureStore.Resolve(toolName, filePath);
      if (fixtureResult.Outcome != MetadataToolInvocationOutcome.Success)
      {
        continue;
      }

      var productionResult = kind == "video"
              ? ffprobe.Probe(filePath, CancellationToken.None)
              : exiftool.ExtractBatch(new[] { filePath }, CancellationToken.None).Single();
      Require(
              productionResult.Outcome == MetadataToolInvocationOutcome.Success,
              $"Production {toolName} should extract '{relativePath}' when a fixture exists: {productionResult.ErrorMessage}");

      var mapFixture = MapFields(toolName, relativePath, fixtureResult);
      var mapProduction = MapFields(toolName, relativePath, productionResult);
      CompareMappedFields(profile, relativePath, toolName, mapFixture, mapProduction);
      compared++;
    }

    return compared;
  }

  /// <summary>The candidates of one tool output: ffprobe through its mapper, exiftool through the evidence mapping.</summary>
  private static IReadOnlyList<MappedField> MapFields(string toolName, string relativePath, MetadataToolInvocationResult result) =>
          toolName == "ffprobe"
                  ? FfprobeRawMetadataMapper.Map(relativePath, result.Output!.Value).Fields
                          .Select(field => new MappedField(field.NormalizedName, field.Source, field.NormalizedValue, field.ValueType))
                          .ToArray()
                  : EvidenceTestSupport.MapExiftoolOutput(relativePath, result.Output!.Value)
                          .Select(field => new MappedField(field.NormalizedName, field.Source, field.NormalizedValue, field.ValueType))
                          .ToArray();

  private static void CompareMappedFields(string profile, string relativePath, string toolName, IReadOnlyList<MappedField> fixture, IReadOnlyList<MappedField> production)
  {
    var productionByKey = production
            .GroupBy(field => (field.NormalizedName, field.Source))
            .ToDictionary(group => group.Key, group => group.First());
    foreach (var fixtureField in fixture)
    {
      Require(
              productionByKey.TryGetValue((fixtureField.NormalizedName, fixtureField.Source), out var productionField),
              $"[{profile}] {toolName} parity: production output for '{relativePath}' is missing fixture field {fixtureField.NormalizedName} ({fixtureField.Source}).");
      Require(
              ValuesAgree(fixtureField.NormalizedValue, productionField!.NormalizedValue, fixtureField.ValueType),
              $"[{profile}] {toolName} parity: field {fixtureField.NormalizedName} ({fixtureField.Source}) for '{relativePath}' differs: fixture='{fixtureField.NormalizedValue}', production='{productionField.NormalizedValue}'.");
    }
  }

  private static bool ValuesAgree(string? fixtureValue, string? productionValue, string valueType)
  {
    if (string.Equals(fixtureValue, productionValue, StringComparison.Ordinal))
    {
      return true;
    }

    if (fixtureValue is null || productionValue is null)
    {
      return false;
    }

    if (valueType is "number" or "coordinate"
            && double.TryParse(fixtureValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var fixtureNumber)
            && double.TryParse(productionValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var productionNumber))
    {
      return Math.Abs(fixtureNumber - productionNumber) <= 0.001;
    }

    return false;
  }

  private static bool HashMatches(string filePath, string expectedSha256)
  {
    using var stream = File.OpenRead(filePath);
    return string.Equals(Convert.ToHexString(SHA256.HashData(stream)), expectedSha256, StringComparison.OrdinalIgnoreCase);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed record MappedField(string NormalizedName, string Source, string? NormalizedValue, string ValueType);
}
