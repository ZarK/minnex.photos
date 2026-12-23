using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// Imports every duplicate set declared in the Standard corpus fusion manifest as its own source folder and verifies
/// that each photo keeps the resolved file name, folder, and source file copy specified by the manifest.
/// </summary>
internal static class FusionCorpusTests
{
  private const string FusionSetsPrefix = "photos/fusion_sets/";
  private static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);

  private static readonly string[] RequiredGroupPrefixes =
  [
    "names_numbered_suffix",
    "names_copy_prefix",
    "names_sync_service",
    "folders_own_or_date",
    "folders_own_or_nested_date",
    "folders_own_or_tool",
    "folders_sync_root_",
    "folders_source_root",
  ];

  private static readonly string[] RequiredSyncRootGroups =
  [
    "folders_sync_root_takeout",
    "folders_sync_root_dropbox",
    "folders_sync_root_jottacloud",
    "folders_sync_root_synology",
  ];

  private sealed record FusionMember(string ItemId, string ManifestRelativePath, string RelativePathInSet);

  private sealed record FusionSet(
      string Id,
      IReadOnlyList<FusionMember> Members,
      string FileName,
      string? FileNameFrom,
      string Folder,
      string? FolderFrom);

  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    var sets = LoadFusionSets(repoRoot);
    EveryNameAndFolderCaseHasASet(sets);
    await GoalFolder.UseAsync("fusion-corpus", root => EachSetGetsItsFileNameAndFolderAsync(repoRoot, root, sets));
    Console.WriteLine("Fusion corpus tests passed.");
  }

  /// <summary>
  /// The Standard fusion manifest covers every file-name and folder preference case, including all four sync-service
  /// roots, each matching a distinct entry of <see cref="SyncServiceRoots.Roots"/>.
  /// </summary>
  private static void EveryNameAndFolderCaseHasASet(IReadOnlyList<FusionSet> sets)
  {
    Require(sets.Count > 0, "The Standard fusion manifest declares at least one duplicate set.");

    foreach (var prefix in RequiredGroupPrefixes)
    {
      Require(
          sets.Any(set => set.Id.StartsWith(prefix, StringComparison.Ordinal)),
          $"The Standard fusion manifest includes at least one group starting with '{prefix}'.");
    }

    var setsById = sets.ToDictionary(set => set.Id, StringComparer.Ordinal);
    foreach (var groupId in RequiredSyncRootGroups)
    {
      Require(
          setsById.ContainsKey(groupId),
          $"The Standard fusion manifest includes sync-service root group '{groupId}'.");
    }

    var orderedRoots = SyncServiceRoots.Roots
        .OrderByDescending(entry => entry.Length)
        .ToArray();
    var matchedRootsByGroup = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var groupId in RequiredSyncRootGroups)
    {
      var set = setsById[groupId];
      Require(set.Members.Count >= 2, $"Sync-service root group '{groupId}' has at least two members.");
      string? groupRootKey = null;
      foreach (var member in set.Members)
      {
        var folder = MinnexItemFolder.FolderOf(member.RelativePathInSet);
        var levels = folder.Length == 0 ? Array.Empty<string>() : folder.Split('/');
        var matched = FindLeadingSyncRoot(levels, orderedRoots);
        Require(
            matched is not null,
            $"Member '{member.ItemId}' ('{member.RelativePathInSet}') in '{groupId}' starts with an entry of SyncServiceRoots.Roots.");
        var key = string.Join('/', matched!);
        if (groupRootKey is null)
        {
          groupRootKey = key;
        }
        else
        {
          Require(
              string.Equals(groupRootKey, key, StringComparison.OrdinalIgnoreCase),
              $"Every member of '{groupId}' starts with the same SyncServiceRoots.Roots entry: expected '{groupRootKey}', got '{key}'.");
        }
      }

      matchedRootsByGroup[groupId] = groupRootKey!;
    }

    var distinctRoots = matchedRootsByGroup.Values
        .Select(root => PathKeys.Key(root, ignoresCase: true))
        .Distinct(StringComparer.Ordinal)
        .Count();
    Require(
        distinctRoots == RequiredSyncRootGroups.Length,
        $"The four folders_sync_root_* groups use four distinct SyncServiceRoots.Roots entries: {string.Join(", ", matchedRootsByGroup.Select(kv => $"{kv.Key}={kv.Value}"))}.");
  }

  /// <summary>
  /// Imports each fusion set as its own source folder in one engine and asserts that the resulting active photo has
  /// the resolved file name, folder, source copy ids, and file copy relative paths declared in the fusion manifest.
  /// </summary>
  private static async Task<bool> EachSetGetsItsFileNameAndFolderAsync(
      string repoRoot,
      string root,
      IReadOnlyList<FusionSet> sets)
  {
    await using var engine = await StartAsync(root);
    var seenMinnexItems = new HashSet<string>(StringComparer.Ordinal);
    var totalExpectedFiles = 0;

    foreach (var set in sets)
    {
      var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), set.Id), repoRoot);
      var plantedByMemberId = new Dictionary<string, (PlantedFile File, FusionMember Member)>(StringComparer.Ordinal);
      foreach (var member in set.Members)
      {
        var planted = folder.Photo(member.ItemId, "standard/" + member.ManifestRelativePath, member.RelativePathInSet);
        plantedByMemberId[member.ItemId] = (planted, member);
      }

      var jobId = await engine.ImportAsync(folder.Path);
      await engine.WatchAsync(jobId, Limit, TimeSpan.FromSeconds(1));
      await ExactCopySplitTests.AwaitDerivedAsync(engine, Array.Empty<string>(), Limit);

      var snapshot = engine.Snapshot(jobId);
      var fileCopyIdByMemberId = new Dictionary<string, string>(StringComparer.Ordinal);
      var minnexItemIds = new HashSet<string>(StringComparer.Ordinal);

      foreach (var member in set.Members)
      {
        var planted = plantedByMemberId[member.ItemId].File;
        var pathKey = EngineImportLibrary.PathKey(planted.Path);
        Require(
            snapshot.FileOfPath.TryGetValue(pathKey, out var fileCopyId),
            $"Set '{set.Id}': member '{member.ItemId}' was imported at '{planted.Path}'.");
        fileCopyIdByMemberId[member.ItemId] = fileCopyId!;

        Require(
            snapshot.PhotoOfFile.TryGetValue(fileCopyId!, out var minnexItemId),
            $"Set '{set.Id}': file copy '{fileCopyId}' belongs to a minnex item.");
        minnexItemIds.Add(minnexItemId!);

        var storedRelativePath = engine.Text(
            "SELECT relative_path FROM file_copies WHERE id = $id;",
            ("$id", fileCopyId!));
        Require(
            string.Equals(storedRelativePath, member.RelativePathInSet, StringComparison.Ordinal),
            $"Set '{set.Id}': member '{member.ItemId}' relative_path is '{member.RelativePathInSet}', got '{storedRelativePath}'.");
      }

      Require(
          minnexItemIds.Count == 1,
          $"Set '{set.Id}': all {set.Members.Count} members share one active minnex item, got {minnexItemIds.Count}.");
      var itemId = minnexItemIds.Single();
      Require(
          seenMinnexItems.Add(itemId),
          $"Set '{set.Id}': minnex item '{itemId}' is distinct from earlier sets.");
      Require(
          engine.Text("SELECT state FROM minnex_items WHERE id = $id;", ("$id", itemId)) == "active",
          $"Set '{set.Id}': minnex item '{itemId}' is active.");
      Require(
          engine.Scalar("SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id;", ("$id", itemId)) == set.Members.Count,
          $"Set '{set.Id}': minnex item '{itemId}' holds exactly {set.Members.Count} file copies.");

      var detail = await DetailAsync(engine, itemId);
      var values = detail["values"]!;
      var actualFileName = values["fileName"]?.GetValue<string>();
      var actualFolder = values["folder"]?.GetValue<string>();
      Require(
          string.Equals(actualFileName, set.FileName, StringComparison.Ordinal),
          $"Set '{set.Id}': expected fileName '{set.FileName}', got '{actualFileName}' ({values.ToJsonString()}).");
      Require(
          string.Equals(actualFolder, set.Folder, StringComparison.Ordinal),
          $"Set '{set.Id}': expected folder '{set.Folder}', got '{actualFolder}' ({values.ToJsonString()}).");

      var sources = values["sources"]!;
      var setCopyIds = fileCopyIdByMemberId.Values.ToHashSet(StringComparer.Ordinal);
      var actualFileNameCopyId = sources["fileName"]?["fileCopyId"]?.GetValue<string>();
      if (set.FileNameFrom is not null)
      {
        var expectedCopyId = fileCopyIdByMemberId[set.FileNameFrom];
        Require(
            string.Equals(actualFileNameCopyId, expectedCopyId, StringComparison.Ordinal),
            $"Set '{set.Id}': expected sources.fileName.fileCopyId '{expectedCopyId}' ({set.FileNameFrom}), got '{actualFileNameCopyId}' ({sources.ToJsonString()}).");
      }
      else
      {
        Require(
            actualFileNameCopyId is not null && setCopyIds.Contains(actualFileNameCopyId),
            $"Set '{set.Id}': expected sources.fileName.fileCopyId to belong to this set's file copies, got '{actualFileNameCopyId}' ({sources.ToJsonString()}).");
      }

      var actualFolderCopyId = sources["folder"]?["fileCopyId"]?.GetValue<string>();
      if (set.FolderFrom is not null)
      {
        var expectedCopyId = fileCopyIdByMemberId[set.FolderFrom];
        Require(
            string.Equals(actualFolderCopyId, expectedCopyId, StringComparison.Ordinal),
            $"Set '{set.Id}': expected sources.folder.fileCopyId '{expectedCopyId}' ({set.FolderFrom}), got '{actualFolderCopyId}' ({sources.ToJsonString()}).");
      }
      else
      {
        Require(
            actualFolderCopyId is not null && setCopyIds.Contains(actualFolderCopyId),
            $"Set '{set.Id}': expected sources.folder.fileCopyId to belong to this set's file copies, got '{actualFolderCopyId}' ({sources.ToJsonString()}).");
      }

      totalExpectedFiles += set.Members.Count;
    }

    Require(
        engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == sets.Count,
        $"Library holds {sets.Count} active minnex items after importing all fusion sets.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copies;") == totalExpectedFiles,
        $"Library holds {totalExpectedFiles} file copies after importing all fusion sets.");
    return true;
  }

  private static IReadOnlyList<FusionSet> LoadFusionSets(string repoRoot)
  {
    var manifestPath = Path.Combine(repoRoot, "testdata", "manifests", "standard.manifest.json");
    var groupsPath = Path.Combine(repoRoot, "testdata", "manifests", "standard.groups.json");
    var fusionPath = Path.Combine(repoRoot, "testdata", "expected", "fusion", "standard.expected.json");

    using var manifestDoc = JsonDocument.Parse(File.ReadAllText(manifestPath));
    using var groupsDoc = JsonDocument.Parse(File.ReadAllText(groupsPath));
    using var fusionDoc = JsonDocument.Parse(File.ReadAllText(fusionPath));

    var relativePathByItemId = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var item in manifestDoc.RootElement.GetProperty("items").EnumerateArray())
    {
      var id = item.GetProperty("id").GetString()!;
      var relativePath = item.GetProperty("relative_path").GetString()!;
      relativePathByItemId[id] = relativePath;
    }

    var memberIdsByGroupId = new Dictionary<string, string[]>(StringComparer.Ordinal);
    foreach (var group in groupsDoc.RootElement.GetProperty("duplicate_groups").EnumerateArray())
    {
      var id = group.GetProperty("id").GetString()!;
      var members = group.GetProperty("members").EnumerateArray().Select(entry => entry.GetString()!).ToArray();
      memberIdsByGroupId[id] = members;
    }

    var sets = new List<FusionSet>();
    foreach (var group in fusionDoc.RootElement.GetProperty("groups").EnumerateArray())
    {
      var id = group.GetProperty("id").GetString()!;
      Require(
          memberIdsByGroupId.TryGetValue(id, out var memberIds),
          $"Fusion group '{id}' exists in standard.groups.json duplicate_groups.");

      var expectedPrefix = $"{FusionSetsPrefix}{id}/";
      var members = new List<FusionMember>(memberIds!.Length);
      foreach (var memberId in memberIds)
      {
        Require(
            relativePathByItemId.TryGetValue(memberId, out var manifestRelativePath),
            $"Member '{memberId}' of group '{id}' exists in standard.manifest.json.");
        Require(
            manifestRelativePath!.StartsWith(expectedPrefix, StringComparison.Ordinal),
            $"Member '{memberId}' path '{manifestRelativePath}' lives under '{expectedPrefix}'.");
        var inSetPath = manifestRelativePath[expectedPrefix.Length..];
        Require(
            !string.IsNullOrEmpty(inSetPath)
            && !inSetPath.StartsWith('/')
            && !inSetPath.Contains('\\')
            && !inSetPath.Split('/').Any(segment => segment is "." or ".."),
            $"Member '{memberId}' path inside set '{id}' is a safe relative path: '{inSetPath}'.");
        members.Add(new FusionMember(memberId, manifestRelativePath, inSetPath));
      }

      var fileName = group.GetProperty("file_name").GetString()!;
      var fileNameFrom = group.TryGetProperty("file_name_from", out var fnFrom) && fnFrom.ValueKind != JsonValueKind.Null
          ? fnFrom.GetString()
          : null;
      var folder = group.GetProperty("folder").GetString()!;
      var folderFrom = group.TryGetProperty("folder_from", out var flFrom) && flFrom.ValueKind != JsonValueKind.Null
          ? flFrom.GetString()
          : null;
      sets.Add(new FusionSet(id, members, fileName, fileNameFrom, folder, folderFrom));
    }

    return sets;
  }

  private static string[]? FindLeadingSyncRoot(string[] levels, string[][] orderedRoots)
  {
    foreach (var root in orderedRoots)
    {
      if (levels.Length < root.Length)
      {
        continue;
      }

      var matches = true;
      for (var i = 0; i < root.Length; i++)
      {
        if (!string.Equals(
                PathKeys.Key(levels[i], ignoresCase: true),
                PathKeys.Key(root[i], ignoresCase: true),
                StringComparison.Ordinal))
        {
          matches = false;
          break;
        }
      }

      if (matches)
      {
        return root;
      }
    }

    return null;
  }

  private static Task<EngineImportLibrary> StartAsync(string root)
  {
    var models = Path.Combine(root, GoalFolder.Models);
    Directory.CreateDirectory(models);
    return EngineImportLibrary.StartAsync(root, new Dictionary<string, string> { [PackStoreRoot.EnvironmentName] = models });
  }

  private static async Task<JsonNode> DetailAsync(EngineImportLibrary engine, string minnexItemId)
  {
    using var response = await engine.Http.GetAsync($"/api/app/minnex-items/{Uri.EscapeDataString(minnexItemId)}?include=values");
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"GET /api/app/minnex-items/{minnexItemId}?include=values succeeded: {(int)response.StatusCode} {body}");
    return JsonNode.Parse(body)!["minnexItem"]!;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
