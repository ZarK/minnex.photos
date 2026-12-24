// A saved library view that may have missed changes answers while a new one is built. What it holds about
// blurring and keeping out of sight is compared with the library's records first, so no photo is drawn clearer
// than the records say for the time the build takes.

using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The minnex items a saved library view shows more clearly than the library's records allow.</summary>
internal static class SavedViewVeils
{
  private const int ReadChunk = 2_000;

  /// <summary>
  /// The ordinals of the minnex items in <paramref name="saved"/> that the library keeps out of sight
  /// (<see cref="ShownItems.KeptOut"/>) while the view's default result holds them, or that are drawn blurred
  /// (<see cref="SensitivityRowSource.VeilFlags"/>) while the view's row is not flagged blurred. The read stops when
  /// more than <paramref name="limit"/> are found, and then returns more than <paramref name="limit"/> ordinals.
  /// </summary>
  public static IReadOnlyCollection<int> ShownTooClear(SqliteConnection connection, LibraryView saved, int limit, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(saved);
    var settings = SensitivitySettingsStore.Read(connection);
    var shown = new LibraryQueryEngine(saved.Index).ResultSet(LibraryQuery.Library, cancellationToken);
    var shownIfKeptOut = new List<FacetItem>();
    var clearIfBlurred = new List<FacetItem>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = Candidates(settings);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var item = new FacetItem(reader.GetString(1), reader.GetInt32(0));
        if (reader.GetInt64(2) == 1 && shown.Contains(item.Ordinal))
        {
          shownIfKeptOut.Add(item);
        }
        else if (saved.Index.ContainsItem(item.Ordinal) && (saved.Rows.FlagsOf(item.Ordinal) & TileFlags.Blurred) == 0)
        {
          clearIfBlurred.Add(item);
        }
      }
    }

    // The rules themselves, asked of the few minnex items the view shows or draws clear.
    var found = new HashSet<int>();
    foreach (var chunk in shownIfKeptOut.Chunk(ReadChunk).TakeWhile(_ => found.Count <= limit))
    {
      cancellationToken.ThrowIfCancellationRequested();
      var ids = chunk.Select(item => item.MinnexItemId).ToArray();
      var keptOut = ShownItems.KeptOutOf(connection, ids);
      var flags = SensitivityRowSource.VeilFlags(connection, settings, ids);
      found.UnionWith(chunk.Where(item => keptOut.Contains(item.MinnexItemId) || IsBlurredNow(saved, flags, item)).Select(item => item.Ordinal));
    }

    foreach (var chunk in clearIfBlurred.Chunk(ReadChunk).TakeWhile(_ => found.Count <= limit))
    {
      cancellationToken.ThrowIfCancellationRequested();
      var flags = SensitivityRowSource.VeilFlags(connection, settings, chunk.Select(item => item.MinnexItemId).ToArray());
      found.UnionWith(chunk.Where(item => IsBlurredNow(saved, flags, item)).Select(item => item.Ordinal));
    }

    return found;
  }

  private static bool IsBlurredNow(LibraryView saved, Dictionary<string, TileFlags> flags, FacetItem item) =>
      flags[item.MinnexItemId] != TileFlags.None && (saved.Rows.FlagsOf(item.Ordinal) & TileFlags.Blurred) == 0;

  /// <summary>
  /// A read of the minnex items that may be kept out of sight or drawn blurred: the ordinal, the id and whether the
  /// item may be kept out of sight (1) or only blurred (0). It holds the items without an assessment, those the
  /// library's level does not read as not sensitive, those with a choice of the user, and those kept out of sight
  /// for another cause (<see cref="ShownItems.CheckedKeptOutSet"/>). Wider than the rules, which are asked of what it
  /// finds. It reads each table once, in the order of an index or of its rows, and looks up only the items it found:
  /// never one row for each minnex item of the library.
  /// </summary>
  private static string Candidates(SensitivitySettings settings)
  {
    if (!settings.Checking)
    {
      return $"""
          WITH kept(id) AS ({ShownItems.CheckedKeptOutSet})
          SELECT m.ordinal, k.id, 1
          FROM kept AS k
          CROSS JOIN minnex_items AS m ON m.id = k.id;
          """;
    }

    var level = SensitivityLevels.ToId(settings.Level);
    var notSensitive = SensitivityNames.State(SensitiveState.NotSensitive);
    var uncheckedKeptOut = settings.Flagged == FlaggedDisplay.Hide ? 1 : 0;
    return $"""
        WITH without_row(id) AS MATERIALIZED (
          SELECT id FROM minnex_items EXCEPT SELECT minnex_item_id FROM item_sensitivity ORDER BY 1),
        candidates(id, kept_out) AS MATERIALIZED (
          SELECT id, {uncheckedKeptOut} FROM without_row
          UNION ALL
          SELECT minnex_item_id, {uncheckedKeptOut} FROM item_sensitivity WHERE assessed = 0
          UNION ALL
          SELECT minnex_item_id, 0 FROM item_sensitivity WHERE assessed = 1 AND {level}_state IS NOT '{notSensitive}'
          UNION ALL
          SELECT minnex_item_id, 1 FROM sensitive_content_overrides
          UNION ALL
          SELECT minnex_item_id, 1 FROM ({ShownItems.CheckedKeptOutSet}))
        SELECT m.ordinal, c.id, c.kept_out
        FROM (SELECT id, MAX(kept_out) AS kept_out FROM candidates GROUP BY id) AS c
        CROSS JOIN minnex_items AS m ON m.id = c.id;
        """;
  }
}
