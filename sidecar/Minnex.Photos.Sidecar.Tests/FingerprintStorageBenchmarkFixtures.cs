using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using static FingerprintRepositoryTestSupport;

internal static class FingerprintStorageBenchmarkFixtures
{
  private static void Require(bool condition, string message) =>
          FingerprintRepositoryTestSupport.Require(condition, message);

  public static IReadOnlyList<FingerprintPinnedFixture> LoadPinned(string repoRoot)
  {
    var fixtureRoot = Path.Combine(repoRoot, "testdata", "expected", "fingerprints");
    Require(Directory.Exists(fixtureRoot), $"Pinned fingerprint fixture directory is missing: {fixtureRoot}");

    var fixtures = new List<FingerprintPinnedFixture>();
    foreach (var path in Directory.EnumerateFiles(fixtureRoot, "*.json", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
    {
      using var document = JsonDocument.Parse(File.ReadAllText(path));
      if (!document.RootElement.TryGetProperty("tool", out var tool) || tool.GetString() != "fingerprints")
      {
        continue;
      }

      if (!document.RootElement.TryGetProperty("parsed_json", out var parsed))
      {
        throw new InvalidOperationException($"Fingerprint fixture '{Path.GetFileName(path)}' is missing parsed_json.");
      }

      fixtures.Add(ParseFixture(path, parsed, fixtures.Count));
    }

    return fixtures;
  }

  public static IReadOnlyList<FingerprintByteIdenticalGroup> LoadByteIdenticalGroups(
          string repoRoot,
          IReadOnlyList<FingerprintPinnedFixture> fixtures)
  {
    var byItemId = fixtures.ToDictionary(fixture => fixture.ItemId, StringComparer.Ordinal);
    var selectionPath = Path.Combine(repoRoot, "testdata", "expected", "fingerprints", "retrieval.selection.json");
    Require(File.Exists(selectionPath), "Retrieval fingerprint selection is required for exact-duplicate oracles.");
    using var document = JsonDocument.Parse(File.ReadAllText(selectionPath));
    var groups = new List<FingerprintByteIdenticalGroup>();
    foreach (var group in document.RootElement.GetProperty("coverage").GetProperty("byte_identical_groups").EnumerateArray())
    {
      var itemIds = group.EnumerateArray().Select(value => value.GetString() ?? string.Empty).ToArray();
      Require(itemIds.Length >= 2, "Retrieval byte-identical groups must contain at least two item ids.");
      var members = new List<FingerprintPinnedFixture>(itemIds.Length);
      foreach (var itemId in itemIds)
      {
        if (!byItemId.TryGetValue(itemId, out var fixture))
        {
          throw new InvalidOperationException($"Retrieval byte-identical item '{itemId}' is missing a pinned fingerprint fixture.");
        }

        members.Add(fixture);
      }

      var contentHashHex = members[0].Write.ContentHashHex;
      Require(
              members.All(member => string.Equals(member.Write.ContentHashHex, contentHashHex, StringComparison.Ordinal)),
              $"Retrieval group {string.Join(",", itemIds)} must share one content hash.");
      groups.Add(new FingerprintByteIdenticalGroup(
              string.Join("+", itemIds),
              contentHashHex,
              members[0].Write.ContentHash.ToArray(),
              members.Select(member => member.RevisionId).ToArray()));
    }

    return groups;
  }

  private static FingerprintPinnedFixture ParseFixture(string path, JsonElement parsed, int index)
  {
    var itemId = parsed.GetProperty("source").GetProperty("item_id").GetString()
            ?? throw new InvalidOperationException($"Fingerprint fixture '{Path.GetFileName(path)}' is missing source.item_id.");
    var relativePath = parsed.GetProperty("source").GetProperty("relative_path").GetString()
            ?? throw new InvalidOperationException($"Fingerprint fixture '{itemId}' is missing source.relative_path.");
    var contentHashHex = parsed.GetProperty("content_hash_hex").GetString()
            ?? throw new InvalidOperationException($"Fingerprint fixture '{itemId}' is missing content_hash_hex.");
    var sourceSha = parsed.GetProperty("source").GetProperty("sha256").GetString()
            ?? throw new InvalidOperationException($"Fingerprint fixture '{itemId}' is missing source.sha256.");
    Require(string.Equals(contentHashHex, sourceSha, StringComparison.Ordinal), $"Fingerprint fixture '{itemId}' content_hash_hex must match source.sha256.");

    var fastHashHex = parsed.GetProperty("fast_hash_xxh64_hex").GetString()
            ?? throw new InvalidOperationException($"Fingerprint fixture '{itemId}' is missing fast_hash_xxh64_hex.");

    // The fixtures also record the visual outcome: content_only marks a readable file that did not
    // decode, and its byte identity is complete.
    var hashStatus = parsed.GetProperty("hash_status").GetString() switch
    {
      "complete" or "content_only" => FingerprintHashStatus.Complete,
      "partial" => FingerprintHashStatus.Partial,
      var other => throw new InvalidOperationException($"Fingerprint fixture '{itemId}' uses unsupported hash_status '{other}'."),
    };
    var bytesHashed = parsed.GetProperty("bytes_hashed").GetInt64();
    var storage = parsed.TryGetProperty("content_hash_storage", out var storageNode)
            ? storageNode.GetString()
            : null;
    Require(
            storage == "blob32_with_hex_display_copy",
            $"Fingerprint fixture '{itemId}' must declare blob32_with_hex_display_copy storage, got '{storage}'.");

    var write = new FingerprintWrite(
            FingerprintHashCodec.ContentHashFromHex(contentHashHex),
            contentHashHex,
            FingerprintHashCodec.UInt64HexToSignedInteger(fastHashHex),
            hashStatus,
            bytesHashed);

    return new FingerprintPinnedFixture(
            itemId,
            $"fixture_{index.ToString("D5", CultureInfo.InvariantCulture)}",
            relativePath,
            write);
  }
}

/// <param name="Key">The key of the seeded file; its revision is <see cref="RevisionId"/>.</param>
internal sealed record FingerprintPinnedFixture(
        string ItemId,
        string Key,
        string RelativePath,
        FingerprintWrite Write)
{
  public string RevisionId => FileCopyRevisions.IdPrefix + Key;
}

internal sealed record FingerprintByteIdenticalGroup(
        string Label,
        string ContentHashHex,
        byte[] ContentHash,
        IReadOnlyList<string> RevisionIds);
