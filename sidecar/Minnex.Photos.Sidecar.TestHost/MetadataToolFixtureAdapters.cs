using System.Security.Cryptography;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Reads pre-recorded tool output from checked-in corpus fixtures instead of
/// spawning external tools. Fixture files are resolved by the SHA-256 of the
/// media file bytes and produce the same normalized parser input shape as the
/// production adapters. This adapter is composed only by explicit test-host or
/// harness configuration; it is never a product fallback.
/// </summary>
public sealed class FixtureMetadataToolStore
{
  private readonly string fixtureRoot;
  private readonly Dictionary<string, Dictionary<string, string>> fixturePathsByToolAndSha = new(StringComparer.Ordinal);
  private readonly object gate = new();

  public FixtureMetadataToolStore(string fixtureRoot)
  {
    if (string.IsNullOrWhiteSpace(fixtureRoot))
    {
      throw new ArgumentException("Fixture root must be non-empty.", nameof(fixtureRoot));
    }

    this.fixtureRoot = Path.GetFullPath(fixtureRoot);
  }

  public MetadataToolAvailability ProbeAvailability(string toolName)
  {
    var toolDirectory = Path.Combine(fixtureRoot, toolName);
    if (!Directory.Exists(toolDirectory))
    {
      return new MetadataToolAvailability(
              false,
              toolName,
              null,
              null,
              $"Fixture directory '{toolDirectory}' does not exist.");
    }

    return new MetadataToolAvailability(true, toolName, toolDirectory, "fixture", null);
  }

  public MetadataToolInvocationResult Resolve(string toolName, string filePath)
  {
    string sha256;
    try
    {
      sha256 = ComputeSha256(filePath);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
    {
      return MetadataToolInvocationResult.Failure(
              filePath,
              MetadataToolInvocationOutcome.ToolFailed,
              $"{toolName} fixture lookup could not read '{filePath}': {ex.Message}");
    }

    var fixturePath = FindFixturePath(toolName, sha256);
    if (fixturePath is null)
    {
      return MetadataToolInvocationResult.Failure(
              filePath,
              MetadataToolInvocationOutcome.ToolFailed,
              $"No {toolName} fixture is recorded for '{filePath}' (sha256 {sha256}).");
    }

    try
    {
      using var document = JsonDocument.Parse(File.ReadAllText(fixturePath));
      return ResolveFromWrapper(toolName, filePath, fixturePath, document.RootElement);
    }
    catch (JsonException ex)
    {
      return MetadataToolInvocationResult.Failure(
              filePath,
              MetadataToolInvocationOutcome.MalformedOutput,
              $"{toolName} fixture '{fixturePath}' is not valid JSON: {ex.Message}");
    }
    catch (IOException ex)
    {
      return MetadataToolInvocationResult.Failure(
              filePath,
              MetadataToolInvocationOutcome.ToolFailed,
              $"{toolName} fixture '{fixturePath}' could not be read: {ex.Message}");
    }
  }

  private static MetadataToolInvocationResult ResolveFromWrapper(string toolName, string filePath, string fixturePath, JsonElement wrapper)
  {
    if (wrapper.ValueKind != JsonValueKind.Object)
    {
      return MetadataToolInvocationResult.Failure(
              filePath,
              MetadataToolInvocationOutcome.MalformedOutput,
              $"{toolName} fixture '{fixturePath}' must contain a JSON object wrapper.");
    }

    var stdErr = wrapper.TryGetProperty("stderr", out var stderrElement) && stderrElement.ValueKind == JsonValueKind.String
            ? NormalizeStdErr(stderrElement.GetString())
            : null;
    if (!wrapper.TryGetProperty("exit_code", out var exitCodeElement)
            || exitCodeElement.ValueKind != JsonValueKind.Number
            || !exitCodeElement.TryGetInt32(out var exitCode))
    {
      return MetadataToolInvocationResult.Failure(
              filePath,
              MetadataToolInvocationOutcome.MalformedOutput,
              $"{toolName} fixture '{fixturePath}' has no integer exit_code.");
    }

    if (exitCode != 0)
    {
      return MetadataToolInvocationResult.Failure(
              filePath,
              MetadataToolInvocationOutcome.ToolFailed,
              stdErr is null
                      ? $"{toolName} recorded exit code {exitCode} for '{filePath}'."
                      : $"{toolName} failed for '{filePath}': {stdErr}",
              stdErr);
    }

    if (!wrapper.TryGetProperty("parsed_json", out var parsedJson))
    {
      return MetadataToolInvocationResult.Failure(
              filePath,
              MetadataToolInvocationOutcome.MalformedOutput,
              $"{toolName} fixture '{fixturePath}' has no parsed_json payload.");
    }

    if (toolName == "exiftool")
    {
      if (parsedJson.ValueKind != JsonValueKind.Array || parsedJson.GetArrayLength() == 0)
      {
        return MetadataToolInvocationResult.Failure(
                filePath,
                MetadataToolInvocationOutcome.MalformedOutput,
                $"{toolName} fixture '{fixturePath}' parsed_json must be a non-empty array.");
      }

      return MetadataToolInvocationResult.Success(filePath, parsedJson[0].Clone(), stdErr);
    }

    if (parsedJson.ValueKind != JsonValueKind.Object)
    {
      return MetadataToolInvocationResult.Failure(
              filePath,
              MetadataToolInvocationOutcome.MalformedOutput,
              $"{toolName} fixture '{fixturePath}' parsed_json must be an object.");
    }

    return MetadataToolInvocationResult.Success(filePath, parsedJson.Clone(), stdErr);
  }

  private string? FindFixturePath(string toolName, string sha256)
  {
    lock (gate)
    {
      if (!fixturePathsByToolAndSha.TryGetValue(toolName, out var pathsBySha))
      {
        pathsBySha = IndexToolFixtures(toolName);
        fixturePathsByToolAndSha[toolName] = pathsBySha;
      }

      return pathsBySha.GetValueOrDefault(sha256);
    }
  }

  private Dictionary<string, string> IndexToolFixtures(string toolName)
  {
    var pathsBySha = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var toolDirectory = Path.Combine(fixtureRoot, toolName);
    if (!Directory.Exists(toolDirectory))
    {
      return pathsBySha;
    }

    foreach (var fixturePath in Directory.EnumerateFiles(toolDirectory, "*.json"))
    {
      var nameParts = Path.GetFileNameWithoutExtension(fixturePath).Split('.');
      if (nameParts.Length < 2)
      {
        continue;
      }

      var sha256 = nameParts[^1];
      if (sha256.Length == 64)
      {
        pathsBySha[sha256] = fixturePath;
      }
    }

    return pathsBySha;
  }

  private static string ComputeSha256(string filePath)
  {
    using var stream = File.OpenRead(filePath);
    return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
  }

  private static string? NormalizeStdErr(string? stdErr)
  {
    var trimmed = stdErr?.Trim();
    return string.IsNullOrEmpty(trimmed) ? null : trimmed;
  }
}

public sealed class FixtureImageMetadataToolAdapter : IImageMetadataToolAdapter
{
  private readonly FixtureMetadataToolStore store;
  private readonly ExternalToolSlotSource slotSource;

  public FixtureImageMetadataToolAdapter(FixtureMetadataToolStore store, ExternalToolSlotSource slotSource)
  {
    this.store = store ?? throw new ArgumentNullException(nameof(store));
    this.slotSource = slotSource ?? throw new ArgumentNullException(nameof(slotSource));
  }

  public string AdapterName => "exiftool";

  public MetadataToolAvailability ProbeAvailability() => store.ProbeAvailability("exiftool");

  public IReadOnlyList<MetadataToolInvocationResult> ExtractBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(filePaths);
    if (filePaths.Count == 0)
    {
      return Array.Empty<MetadataToolInvocationResult>();
    }

    using var slot = slotSource.Acquire(cancellationToken);
    var results = new List<MetadataToolInvocationResult>(filePaths.Count);
    foreach (var filePath in filePaths)
    {
      cancellationToken.ThrowIfCancellationRequested();
      results.Add(store.Resolve("exiftool", filePath));
    }

    return results;
  }

  public void Dispose()
  {
  }
}

public sealed class FixtureVideoMetadataToolAdapter : IVideoMetadataToolAdapter
{
  private readonly FixtureMetadataToolStore store;
  private readonly ExternalToolSlotSource slotSource;

  public FixtureVideoMetadataToolAdapter(FixtureMetadataToolStore store, ExternalToolSlotSource slotSource)
  {
    this.store = store ?? throw new ArgumentNullException(nameof(store));
    this.slotSource = slotSource ?? throw new ArgumentNullException(nameof(slotSource));
  }

  public string AdapterName => "ffprobe";

  public MetadataToolAvailability ProbeAvailability() => store.ProbeAvailability("ffprobe");

  public MetadataToolInvocationResult Probe(string filePath, CancellationToken cancellationToken)
  {
    using var slot = slotSource.Acquire(cancellationToken);
    cancellationToken.ThrowIfCancellationRequested();
    return store.Resolve("ffprobe", filePath);
  }

  public void Dispose()
  {
  }
}
