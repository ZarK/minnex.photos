using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What the copy, merge, burst and similarity sweeps share: the minnex items of work items and the cause of their changes.</summary>
internal static class CopyStageSupport
{
  public const string NoMinnexItemMessage = "The work item names no minnex item or file copy that exists.";

  /// <summary>
  /// A library-wide sweep starts when this many items are ready or its upstream stages finished, so
  /// its fixed cost per pass is shared by many items while results still arrive during an import.
  /// </summary>
  public const int SweepThreshold = 100;

  /// <summary>
  /// A sweep over the whole library (trips, people) or over every day (day summaries) starts when this many items
  /// are ready or its upstream stages finished: during an import it runs a few times, never once per photo, and a
  /// change the user made runs it at once, since nothing upstream is left.
  /// </summary>
  public const int LibrarySweepThreshold = 2_000;

  /// <summary>The convergence trigger thresholds of the copy, fusion, story and people sweeps for the scheduler.</summary>
  public static IReadOnlyDictionary<StageId, int> ConvergenceThresholds { get; } = new Dictionary<StageId, int>
  {
    [CopyStageContracts.DetectDuplicatesStageId] = SweepThreshold,
    [CopyStageContracts.FindSimilarStageId] = SweepThreshold,
    [CopyStageContracts.FuseMetadataStageId] = SweepThreshold,
    [StoryStageContracts.SummarizeDaysStageId] = SweepThreshold * 10,
    [StoryStageContracts.FindTripsStageId] = LibrarySweepThreshold,
    [FaceStageContracts.LearnPeopleStageId] = LibrarySweepThreshold,
  };

  /// <summary>
  /// The minnex item of each work item now, keyed by item id: the minnex item that holds its file
  /// copy (which a merge may have changed since the item was queued), or the minnex item it was
  /// seeded with, through its aliases. Items that name neither are left out.
  /// </summary>
  public static IReadOnlyDictionary<string, string> MinnexItemsOf(SqliteConnection connection, ImportDiscoveryRepository discovery, string jobId, IReadOnlyList<PipelineWorkItem> items)
  {
    var files = discovery.LoadDiscoveredFiles(connection, jobId, items);
    var minnexItems = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var item in items)
    {
      if (files.TryGetValue(item.ItemId, out var file))
      {
        minnexItems[item.ItemId] = file.MinnexItemId;
      }
      else if (item.MinnexItemId is not null && MinnexItems.ResolveId(connection, item.MinnexItemId) is { } resolved)
      {
        minnexItems[item.ItemId] = resolved;
      }
    }

    return minnexItems;
  }

  /// <summary>The file copy of each work item that names one, keyed by item id.</summary>
  public static IReadOnlyDictionary<string, DiscoveredFileRow> FilesOf(SqliteConnection connection, ImportDiscoveryRepository discovery, string jobId, IReadOnlyList<PipelineWorkItem> items) =>
      discovery.LoadDiscoveredFiles(connection, jobId, items.Where(item => item.DiscoveredFileId is not null || item.FilePath is not null).ToArray());

  /// <summary>The given minnex items that exist and are not deleted, each once.</summary>
  public static IReadOnlyList<string> ActiveItems(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id FROM minnex_items WHERE id IN (SELECT value FROM json_each($ids)) AND state = 'active' ORDER BY id;";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>
  /// Why the values of a job's items change: an import brings new items, an enrichment job runs
  /// the derivations of a user's write, and a rerun sweeps again.
  /// </summary>
  public static LibraryChangeCause ChangeCauseOf(string databasePath, string jobId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT type FROM jobs WHERE id = $id;";
    command.Parameters.AddWithValue("$id", jobId);
    return (command.ExecuteScalar() as string) switch
    {
      "import" => LibraryChangeCause.Import,
      "enrichment" => LibraryChangeCause.Write,
      _ => LibraryChangeCause.Sweep,
    };
  }

  /// <summary>The revision each of the minnex items shows, read inside the caller's write transaction.</summary>
  public static Dictionary<string, string?> ShownRevisions(SqliteCommand command, IEnumerable<string> minnexItemIds)
  {
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    using var read = connection.CreateCommand();
    read.Transaction = command.Transaction;
    read.CommandText = "SELECT id, shown_revision_id FROM minnex_items WHERE id IN (SELECT value FROM json_each($ids));";
    read.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal).ToArray()));
    var shown = new Dictionary<string, string?>(StringComparer.Ordinal);
    using var reader = read.ExecuteReader();
    while (reader.Read())
    {
      shown[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
    }

    return shown;
  }

  /// <summary>
  /// Asks, with the sweep's commit, for the pixel products of the minnex items that show another
  /// revision than they did before it: a merge or a new canonical copy changed what they show.
  /// </summary>
  public static void RequestPixelProducts(SqliteCommand command, string jobId, List<StageItemResult> results, EngineDerivationRequests? derivations, IReadOnlyDictionary<string, string?> before, IReadOnlyDictionary<string, string?> after)
  {
    if (derivations is null || results.Count == 0)
    {
      return;
    }

    var reshown = after
        .Where(pair => pair.Value is not null && before.TryGetValue(pair.Key, out var previous) && previous is not null && previous != pair.Value)
        .Select(pair => pair.Key)
        .ToArray();
    if (reshown.Length > 0)
    {
      var requested = derivations.Save(command, EngineDerivationRequests.PixelProducts, reshown, EngineReason.OfJob(command, jobId, EngineDerivationRequests.PixelProducts));
      results[0] = results[0] with { AfterCommit = Then(results[0].AfterCommit, requested) };
    }
  }

  /// <summary>The minnex items among these that have detected faces, of their own or of an id merged into them.</summary>
  public static IReadOnlyList<string> WithFaces(SqliteCommand command, IEnumerable<string> minnexItemIds)
  {
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    using var read = connection.CreateCommand();
    read.Transaction = command.Transaction;
    read.CommandText = """
        SELECT value FROM json_each($ids) AS item
        WHERE EXISTS (SELECT 1 FROM faces WHERE minnex_item_id = item.value AND detection_source = 'auto')
        ORDER BY value;
        """;
    read.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal).ToArray()));
    var faced = new List<string>();
    using var reader = read.ExecuteReader();
    while (reader.Read())
    {
      faced.Add(reader.GetString(0));
    }

    return faced;
  }

  /// <summary>An after-commit action that runs <paramref name="first"/> and then <paramref name="then"/>.</summary>
  public static Action Then(Action? first, Action then) => first is null ? then : () =>
  {
    first();
    then();
  };
}
