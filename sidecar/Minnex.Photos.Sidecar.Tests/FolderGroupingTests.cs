using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// Grouping the Library by Folder: one group per item from its resolved folder and the source folder of the file copy
/// that gave it, path-key letter-case matching per source folder, root groups named after their source folder,
/// unresolved items in the trailing None group, and the per-file Folders filter and search suggestions untouched.
/// </summary>
internal static class FolderGroupingTests
{
  public static async Task RunAsync()
  {
    await APhotoIsInTheGroupOfItsOwnFolderAsync();
    await OneFolderNameInTwoSourceFoldersIsTwoGroupsAsync();
    await LetterCaseFollowsTheSourceFolderAsync();
    await TheRootIsNamedAfterItsSourceFolderAsync();
    await AFolderNotWrittenYetIsInTheGroupNoneAsync();
    await TheFoldersFilterStaysPerFileAsync();
    Console.WriteLine("Folder grouping tests passed.");
  }

  private static async Task APhotoIsInTheGroupOfItsOwnFolderAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var camera = AddSourceFolder(library, "src_camera", "Camera", ignoresCase: true);
    var p = AddPhoto(library, "p", camera, "Trips/2019 Rome/a.jpg", "2024-06-01T10:00:00", resolvedFolder: "Trips/2019 Rome");
    AddCopy(library, "p_backup", p.Id, camera, "Backup/b.jpg");
    var q = AddPhoto(library, "q", camera, "Backup/c.jpg", "2024-06-02T10:00:00", resolvedFolder: "Backup");

    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);
    var index = await queries.QueryAsync(Parse("""{"groupBy":"folder"}"""), CancellationToken.None);
    var groups = GroupsOf(index);

    Require(index.Header["grouping"]!.GetValue<string>() == "folder", "Response grouping stays 'folder'.");
    Require(groups.Count == 2, $"Expected 2 folder groups, got {groups.Count}: {string.Join(", ", groups.Select(g => g.Label))}.");
    var rome = groups.Single(g => g.Label == "Camera · Trips/2019 Rome");
    var backup = groups.Single(g => g.Label == "Camera · Backup");
    Require(rome.Members.SequenceEqual(new[] { p.Ordinal }), $"Expected only p in Camera · Trips/2019 Rome; got [{string.Join(",", rome.Members)}].");
    Require(backup.Members.SequenceEqual(new[] { q.Ordinal }), $"Expected only q in Camera · Backup; got [{string.Join(",", backup.Members)}].");

    var segments = await queries.SegmentsAsync(Parse("""{"groupBy":"folder"}"""), "folder", CancellationToken.None);
    var segmentLabels = segments["segments"]!.AsArray().Select(node => node!["label"]!.GetValue<string>()).ToArray();
    Require(
        segmentLabels.OrderBy(label => label, StringComparer.Ordinal).SequenceEqual(new[] { "Camera · Backup", "Camera · Trips/2019 Rome" }),
        $"Scrubber segments name the resolved folder groups; got [{string.Join(", ", segmentLabels)}].");
  }

  private static async Task OneFolderNameInTwoSourceFoldersIsTwoGroupsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var camera = AddSourceFolder(library, "src_camera", "Camera", ignoresCase: true);
    var phone = AddSourceFolder(library, "src_phone", "Phone", ignoresCase: true);
    var p = AddPhoto(library, "p", camera, "Trips/a.jpg", "2024-06-01T10:00:00", resolvedFolder: "Trips");
    var q = AddPhoto(library, "q", phone, "Trips/b.jpg", "2024-06-02T10:00:00", resolvedFolder: "Trips");

    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);
    var groups = GroupsOf(await queries.QueryAsync(Parse("""{"groupBy":"folder"}"""), CancellationToken.None));

    Require(groups.Count == 2, $"Expected 2 groups for Trips across two source folders; got {groups.Count}.");
    Require(groups.Single(g => g.Label == "Camera · Trips").Members.SequenceEqual(new[] { p.Ordinal }), "Camera · Trips holds p.");
    Require(groups.Single(g => g.Label == "Phone · Trips").Members.SequenceEqual(new[] { q.Ordinal }), "Phone · Trips holds q.");
  }

  private static async Task LetterCaseFollowsTheSourceFolderAsync()
  {
    await using var foldedLibrary = new LibraryViewTestLibrary();
    var folded = AddSourceFolder(foldedLibrary, "src_folded", "Camera", ignoresCase: true);
    var a = AddPhoto(foldedLibrary, "a", folded, "Trips/a.jpg", "2024-06-01T10:00:00", resolvedFolder: "Trips");
    var b = AddPhoto(foldedLibrary, "b", folded, "trips/b.jpg", "2024-06-02T10:00:00", resolvedFolder: "trips");
    var foldedFeed = await foldedLibrary.StartFeedAsync();
    var foldedGroups = GroupsOf(await Queries(foldedLibrary, foldedFeed).QueryAsync(Parse("""{"groupBy":"folder"}"""), CancellationToken.None));
    Require(
        foldedGroups.Count == 1 && foldedGroups[0].Members.OrderBy(o => o).SequenceEqual(new[] { a.Ordinal, b.Ordinal }.OrderBy(o => o)),
        $"Case-insensitive source folder merges Trips and trips into one group; got {foldedGroups.Count} groups ({string.Join(", ", foldedGroups.Select(g => g.Label))}).");

    await using var exactLibrary = new LibraryViewTestLibrary();
    var exact = AddSourceFolder(exactLibrary, "src_exact", "Linux", ignoresCase: false);
    var c = AddPhoto(exactLibrary, "c", exact, "Trips/c.jpg", "2024-06-01T10:00:00", resolvedFolder: "Trips");
    var d = AddPhoto(exactLibrary, "d", exact, "trips/d.jpg", "2024-06-02T10:00:00", resolvedFolder: "trips");
    var exactFeed = await exactLibrary.StartFeedAsync();
    var exactGroups = GroupsOf(await Queries(exactLibrary, exactFeed).QueryAsync(Parse("""{"groupBy":"folder"}"""), CancellationToken.None));
    Require(exactGroups.Count == 2, $"Case-sensitive source folder keeps Trips and trips in two groups; got {exactGroups.Count}.");
    Require(exactGroups.Single(g => g.Label == "Linux · Trips").Members.SequenceEqual(new[] { c.Ordinal }), "Linux · Trips holds c.");
    Require(exactGroups.Single(g => g.Label == "Linux · trips").Members.SequenceEqual(new[] { d.Ordinal }), "Linux · trips holds d.");
  }

  private static async Task TheRootIsNamedAfterItsSourceFolderAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var camera = AddSourceFolder(library, "src_camera", "Camera", ignoresCase: true);
    var phone = AddSourceFolder(library, "src_phone", "Phone", ignoresCase: true);
    var p = AddPhoto(library, "p", camera, "a.jpg", "2024-06-01T10:00:00", resolvedFolder: string.Empty);
    var q = AddPhoto(library, "q", phone, "b.jpg", "2024-06-02T10:00:00", resolvedFolder: string.Empty);

    var feed = await library.StartFeedAsync();
    var groups = GroupsOf(await Queries(library, feed).QueryAsync(Parse("""{"groupBy":"folder"}"""), CancellationToken.None));

    Require(groups.Count == 2, $"Expected 2 root groups, got {groups.Count}.");
    Require(groups.Single(g => g.Label == "Camera").Members.SequenceEqual(new[] { p.Ordinal }), "Root of Camera is named 'Camera'.");
    Require(groups.Single(g => g.Label == "Phone").Members.SequenceEqual(new[] { q.Ordinal }), "Root of Phone is named 'Phone'.");
  }

  private static async Task AFolderNotWrittenYetIsInTheGroupNoneAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var camera = AddSourceFolder(library, "src_camera", "Camera", ignoresCase: true);
    var resolved = AddPhoto(library, "resolved", camera, "Trips/a.jpg", "2024-06-01T10:00:00", resolvedFolder: "Trips");
    var pending = AddPhoto(library, "pending", camera, "Trips/b.jpg", "2024-06-02T10:00:00", resolvedFolder: null);
    var noProvenance = AddPhoto(library, "no_prov", camera, "Trips/c.jpg", "2024-06-03T10:00:00", resolvedFolder: "Trips", writeProvenance: false);

    var feed = await library.StartFeedAsync();
    var groups = GroupsOf(await Queries(library, feed).QueryAsync(Parse("""{"groupBy":"folder"}"""), CancellationToken.None));

    Require(groups.Count == 2, $"Expected 1 folder group plus trailing None group; got {groups.Count} ({string.Join(", ", groups.Select(g => g.Label))}).");
    Require(groups[0].Label == "Camera · Trips" && groups[0].Members.SequenceEqual(new[] { resolved.Ordinal }), "Resolved item is in Camera · Trips only.");
    Require(
        groups[^1].Key == "none" && groups[^1].Label == "None"
            && groups[^1].Members.OrderBy(o => o).SequenceEqual(new[] { pending.Ordinal, noProvenance.Ordinal }.OrderBy(o => o)),
        $"Items with NULL folder or missing folder provenance land in the trailing None group; got {groups[^1].Label} [{string.Join(",", groups[^1].Members)}].");
  }

  private static async Task TheFoldersFilterStaysPerFileAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var camera = AddSourceFolder(library, "src_camera", "Camera", ignoresCase: true);
    var p = AddPhoto(library, "p", camera, "Trips/2019 Rome/a.jpg", "2024-06-01T10:00:00", resolvedFolder: "Trips/2019 Rome");
    AddCopy(library, "p_backup", p.Id, camera, "Backup/b.jpg");

    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);

    var romeNode = FolderFacetSource.FolderNodeId(camera, PathKeys.Key("Trips/2019 Rome", ignoresCase: true));
    var backupNode = FolderFacetSource.FolderNodeId(camera, PathKeys.Key("Backup", ignoresCase: true));
    var counts = (await queries.CountsAsync(Parse($$$"""{"counts":[{"dimension":"folder","nodes":["{{{romeNode}}}","{{{backupNode}}}"]}]}"""), CancellationToken.None))["counts"]!["folder"]!["nodes"]!.AsObject();
    Require(counts[romeNode]?.GetValue<int>() == 1 && counts[backupNode]?.GetValue<int>() == 1, $"Folders filter still counts p in both Trips/2019 Rome and Backup: {counts.ToJsonString()}.");

    var dimensions = JsonNode.Parse(queries.Dimensions(null, withEmpty: true).Json)!["dimensions"]!.AsArray()
        .ToDictionary(node => node!["key"]!.GetValue<string>(), node => node!["hidden"]!.GetValue<bool>(), StringComparer.Ordinal);
    Require(
        dimensions.TryGetValue(FolderFacetSource.DimensionKey, out var folderHidden) && !folderHidden
            && dimensions.TryGetValue(ItemFolderFacetSource.DimensionKey, out var itemFolderHidden) && itemFolderHidden,
        $"Filter dimensions keep 'folder' visible and mark '{ItemFolderFacetSource.DimensionKey}' hidden: {string.Join(", ", dimensions.Select(p => $"{p.Key}={p.Value}"))}.");

    var suggestions = (await queries.SuggestAsync("Trips", Parse("{}"), CancellationToken.None))["rows"]!.AsArray()
        .Where(row => row!["kind"]?.GetValue<string>() == "value")
        .ToArray();
    Require(suggestions.Length > 0, "Suggestions for 'Trips' return the Folders dimension entry.");
    Require(
        suggestions.All(row => row!["dimension"]!.GetValue<string>() == FolderFacetSource.DimensionKey),
        $"Suggestions for 'Trips' name only the Folders dimension, never item_folder: {string.Join(", ", suggestions.Select(r => r!.ToJsonString()))}.");
  }

  private static string AddSourceFolder(LibraryViewTestLibrary library, string id, string name, bool ignoresCase)
  {
    library.Execute(
        """
        INSERT INTO source_folders (id, name, root_name, ignores_case, parent_folder_names, created_at)
        VALUES ($id, $name, $name, $ignoresCase, '[]', '2026-01-01T00:00:00.000Z');
        """,
        ("$id", id),
        ("$name", name),
        ("$ignoresCase", ignoresCase ? 1 : 0));
    return id;
  }

  private static (string Id, int Ordinal) AddPhoto(
      LibraryViewTestLibrary library,
      string key,
      string sourceFolderId,
      string relativePath,
      string capturedAt,
      string? resolvedFolder,
      bool writeProvenance = true)
  {
    var minnexItemId = $"minnex_item_{key}";
    var fileCopyId = $"file_copy_{key}";
    var revisionId = $"file_copy_revision_{key}";
    var ignoresCase = Convert.ToInt64(library.Scalar("SELECT ignores_case FROM source_folders WHERE id = $id;", ("$id", sourceFolderId))) != 0;
    var (folderKey, nameKey) = PathKeys.Keys(relativePath, ignoresCase);
    var fileName = Path.GetFileNameWithoutExtension(relativePath.Split('/')[^1]);

    library.Execute(
        """
        INSERT INTO minnex_items (id, canonical_file_copy_id, shown_revision_id, display_name, file_name, folder, captured_at, captured_at_precision, aspect_ratio, mime_type, created_at, updated_at)
        VALUES ($itemId, $copyId, $revId, $fileName, $fileName, $folder, $capturedAt, 'datetime', 1.5, 'image/jpeg', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
        VALUES ($copyId, $sourceFolderId, $relativePath, $folderKey, $nameKey, 'jpg', $itemId, 'present', 42000, 17356896000000000, $revId, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
        VALUES ($revId, $copyId, 1, 'active', 42000, 17356896000000000, '2026-01-01T00:00:00.000Z');
        """,
        ("$itemId", minnexItemId),
        ("$copyId", fileCopyId),
        ("$revId", revisionId),
        ("$fileName", fileName),
        ("$folder", resolvedFolder),
        ("$capturedAt", capturedAt),
        ("$sourceFolderId", sourceFolderId),
        ("$relativePath", relativePath),
        ("$folderKey", folderKey),
        ("$nameKey", nameKey));

    if (writeProvenance && resolvedFolder is not null)
    {
      var provenance = new JsonObject
      {
        ["folder"] = new JsonObject { ["fileCopyId"] = fileCopyId, ["revisionId"] = revisionId, ["rule"] = resolvedFolder.Length == 0 ? "root" : "own_name" },
      };
      library.Execute(
          """
          INSERT INTO effective_values (
              minnex_item_id, captured_at_precision, captured_at_source, canonical_chosen_by, shown_file_count,
              provenance, signature, fused_at)
          VALUES ($itemId, 'datetime', 'camera', 'score', 1, jsonb($provenance), 'sig', '2026-01-01T00:00:00.000Z');
          """,
          ("$itemId", minnexItemId),
          ("$provenance", provenance.ToJsonString()));
    }

    return (minnexItemId, library.OrdinalOf(minnexItemId));
  }

  private static void AddCopy(LibraryViewTestLibrary library, string key, string minnexItemId, string sourceFolderId, string relativePath)
  {
    var fileCopyId = $"file_copy_{key}";
    var revisionId = $"file_copy_revision_{key}";
    var ignoresCase = Convert.ToInt64(library.Scalar("SELECT ignores_case FROM source_folders WHERE id = $id;", ("$id", sourceFolderId))) != 0;
    var (folderKey, nameKey) = PathKeys.Keys(relativePath, ignoresCase);
    library.Execute(
        """
        INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
        VALUES ($copyId, $sourceFolderId, $relativePath, $folderKey, $nameKey, 'jpg', $itemId, 'present', 42000, 17356896000000000, $revId, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
        VALUES ($revId, $copyId, 1, 'active', 42000, 17356896000000000, '2026-01-01T00:00:00.000Z');
        """,
        ("$copyId", fileCopyId),
        ("$sourceFolderId", sourceFolderId),
        ("$relativePath", relativePath),
        ("$folderKey", folderKey),
        ("$nameKey", nameKey),
        ("$itemId", minnexItemId),
        ("$revId", revisionId));
  }

  private static List<(string Key, string Label, int[] Members)> GroupsOf(LibraryGridIndex index)
  {
    var members = LibraryGridIndex.Values(index.Columns.First(column => column.Name == "members")).Select(value => (int)value).ToArray();
    var groups = index.Header["sections"]!["groups"]!.AsArray();
    var result = new List<(string, string, int[])>(groups.Count);
    foreach (var group in groups)
    {
      var start = group!["firstTile"]!.GetValue<int>();
      var count = group["tileCount"]!.GetValue<int>();
      result.Add((group["key"]!.GetValue<string>(), group["label"]!.GetValue<string>(), members.Skip(start).Take(count).ToArray()));
    }

    return result;
  }

  private static LibraryQueries Queries(LibraryViewTestLibrary library, LibraryFeed feed) =>
      new(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null));

  private static LibraryQueryRequest Parse(string json)
  {
    using var document = JsonDocument.Parse(json);
    return LibraryQueryRequest.Parse(document.RootElement);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
