using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The stack of a minnex item at each level above bursts (the ordinal of the stack's first member, 0 for none) with
/// the score that makes it the stack's cover there: of the members a view shows, the highest score shows the stack.
/// </summary>
internal readonly record struct StackLevelRow(long Moment, float MomentCover, long LookAlike, float LookAlikeCover, long Scene, float SceneCover)
{
  public long StackAt(StackLevel level) => level switch
  {
    StackLevel.Moments => Moment,
    StackLevel.LookAlikes => LookAlike,
    StackLevel.Scenes => Scene,
    _ => 0,
  };

  public float CoverAt(StackLevel level) => level switch
  {
    StackLevel.Moments => MomentCover,
    StackLevel.LookAlikes => LookAlikeCover,
    StackLevel.Scenes => SceneCover,
    _ => 0,
  };
}

/// <summary>
/// What one stack level sweep found: the rows of the minnex items in a stack at some level, every minnex item whose
/// row it replaces, and what it read of each, to tell at commit whether the result still holds.
/// </summary>
internal sealed record StackLevelSweepResult(IReadOnlyDictionary<string, StackLevelRow> Rows, IReadOnlySet<string> Examined, IReadOnlyDictionary<string, string> Versions);

/// <summary>
/// The stacks above bursts around changed minnex items. Photos further apart in time than the longest pause a level
/// bridges never share a stack, so a change reaches only the run of photos around it with no such pause: the sweep
/// walks out from each changed item to the pauses on either side, reads that run with its bursts and embeddings, and
/// groups it again (<see cref="StackLevels"/>). The stacks the items were in are found again too, so an item that
/// moves away leaves its old stack. Covers follow the user's choice, else the pick score and the faces.
/// </summary>
internal static class StackLevelSweep
{
  /// <summary>The most distinct times a sweep walks each way out of what it read; a longer run without a pause is cut there.</summary>
  public const int MaximumWalk = 10_000;

  /// <summary>The first and the largest page of a walk: most runs end within a few photos, a few go on for long.</summary>
  private const int FirstWalkPage = 16;
  private const int LargestWalkPage = 1024;

  /// <summary>
  /// Groups the runs around the given minnex items. An item whose version equals the one in <paramref name="known"/>
  /// was grouped from what it holds now by an earlier pass, so its run is not walked for it again.
  /// </summary>
  public static StackLevelSweepResult Run(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, IItemReadings? readings, IReadOnlyDictionary<string, string>? known, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var seeds = minnexItemIds.ToHashSet(StringComparer.Ordinal);
    seeds.UnionWith(StackLevelStore.SceneMates(connection, seeds));
    seeds.UnionWith(StackStore.MembersOf(connection, StackStore.StacksOf(connection, seeds)));
    var seedVersions = StackLevelStore.Versions(connection, seeds);
    if (known is not null)
    {
      seeds.RemoveWhere(id => known.TryGetValue(id, out var version) && version == seedVersions.GetValueOrDefault(id));
    }

    var ranges = Runs(connection, StackLevelStore.KeysOf(connection, seeds).Order().ToArray(), cancellationToken);
    var frames = new Dictionary<string, StackLevelFrame>(StringComparer.Ordinal);
    foreach (var (low, high) in ranges)
    {
      cancellationToken.ThrowIfCancellationRequested();
      foreach (var frame in StackLevelStore.FramesBetween(connection, low, high))
      {
        frames[frame.MinnexItemId] = frame;
      }
    }

    // A burst is one stack wherever its frames fall, so its frames outside the runs (or without a time) come too.
    var bursts = frames.Values.Where(frame => frame.Burst != 0).Select(frame => frame.Burst).ToHashSet();
    foreach (var frame in StackLevelStore.BurstFrames(connection, bursts))
    {
      frames.TryAdd(frame.MinnexItemId, frame);
    }

    var ordered = frames.Values.OrderBy(frame => frame.Time ?? long.MaxValue).ThenBy(frame => frame.Ordinal).ToArray();
    var groups = StackLevels.Group(ordered);
    var times = ordered.ToDictionary(frame => frame.MinnexItemId, frame => frame.Time, StringComparer.Ordinal);
    var rows = Covers(connection, null, times, groups, readings);
    var examined = seeds.ToHashSet(StringComparer.Ordinal);
    examined.UnionWith(frames.Keys);
    return new StackLevelSweepResult(rows, examined, StackLevelStore.Versions(connection, examined));
  }

  /// <summary>
  /// The runs of photos around the changed items' times, as capture key ranges in time order: a run ends at a pause
  /// longer than any level bridges. The times a day either side of the changed items are read at once (changed items
  /// within a day of each other share one read, so a whole library is one read), the pauses are found among them, and
  /// a run that reaches the edge of what was read walks on from there.
  /// </summary>
  private static List<(long Low, long High)> Runs(SqliteConnection connection, long[] changed, CancellationToken cancellationToken)
  {
    var ranges = new List<(long Low, long High)>();
    var next = 0;
    while (next < changed.Length)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var from = next;
      while (next + 1 < changed.Length && changed[next + 1] - changed[next] <= CaptureSortKey.DaySpan)
      {
        next++;
      }

      var first = changed[from];
      var last = changed[next];
      next++;
      var keys = StackLevelStore.KeysBetween(connection, first - CaptureSortKey.DaySpan, last + CaptureSortKey.DaySpan);
      var seed = from;
      var start = 0;
      for (var at = 1; at <= keys.Count; at++)
      {
        if (at < keys.Count && CaptureSortKey.Milliseconds(keys[at]) - CaptureSortKey.Milliseconds(keys[at - 1]) <= StackLevels.LongestGap)
        {
          continue;
        }

        // The run from keys[start] to keys[at - 1]: kept when a changed item's time is in it.
        var low = keys[start];
        var high = keys[at - 1];
        while (seed < next && changed[seed] < low)
        {
          seed++;
        }

        if (seed < next && changed[seed] <= high)
        {
          Add(ranges, start == 0 ? Walk(connection, low, before: true) : low, at == keys.Count ? Walk(connection, high, before: false) : high);
        }

        start = at;
      }
    }

    return ranges;
  }

  private static void Add(List<(long Low, long High)> ranges, long low, long high)
  {
    if (ranges.Count > 0 && low <= ranges[^1].High)
    {
      ranges[^1] = (ranges[^1].Low, Math.Max(high, ranges[^1].High));
    }
    else
    {
      ranges.Add((low, high));
    }
  }

  /// <summary>
  /// The first (before) or last time of the run that goes on past a time: the times step out until a pause longer than
  /// any level bridges, in pages that grow as the run goes on.
  /// </summary>
  private static long Walk(SqliteConnection connection, long key, bool before)
  {
    var edge = key;
    var walked = 0;
    var cursor = key;
    var size = FirstWalkPage;
    while (true)
    {
      var page = StackLevelStore.KeysNext(connection, cursor, before, size);
      foreach (var next in page)
      {
        var pause = Math.Abs(CaptureSortKey.Milliseconds(next) - CaptureSortKey.Milliseconds(edge));
        if (pause > StackLevels.LongestGap || ++walked > MaximumWalk)
        {
          return edge;
        }

        edge = next;
      }

      if (page.Count < size)
      {
        return edge;
      }

      cursor = page[^1];
      size = Math.Min(size * 4, LargestWalkPage);
    }
  }

  /// <summary>
  /// The row of every minnex item in a stack at some level, with its cover score at each level: the member count for
  /// the cover, down to 1, by the user's choice, then pick score plus the face score. Of several members the user chose
  /// for smaller stacks, the one with the best score shows the larger stack.
  /// </summary>
  private static Dictionary<string, StackLevelRow> Covers(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyDictionary<string, long?> times, IReadOnlyDictionary<string, StackLevelGroups> groups, IItemReadings? readings)
  {
    var rows = new Dictionary<string, StackLevelRow>(StringComparer.Ordinal);
    if (groups.Count == 0)
    {
      return rows;
    }

    var frameOf = StackSweep.Frames(connection, transaction, groups.Keys.ToArray(), id => times.GetValueOrDefault(id) is { } ms ? new DateTime(ms * TimeSpan.TicksPerMillisecond) : null, readings);
    var scores = new Dictionary<(StackLevel, string), float>();
    foreach (var level in new[] { StackLevel.Moments, StackLevel.LookAlikes, StackLevel.Scenes })
    {
      foreach (var group in groups.Where(entry => entry.Value.At(level) != 0).GroupBy(entry => entry.Value.At(level), entry => entry.Key))
      {
        var members = group.Select(id => frameOf[id]).ToArray();
        var chosen = members.Where(member => member.ChosenByUser).ToArray();
        if (chosen.Length > 1)
        {
          var keep = chosen.MaxBy(member => member.PickScore)!.MinnexItemId;
          members = members.Select(member => member.ChosenByUser && member.MinnexItemId != keep ? member with { ChosenByUser = false } : member).ToArray();
        }

        foreach (var (id, score) in StackSweep.CoverOf(members).CoverScores)
        {
          scores[(level, id)] = (float)score;
        }
      }
    }

    foreach (var (id, at) in groups)
    {
      rows[id] = new StackLevelRow(
          at.Moment,
          scores.GetValueOrDefault((StackLevel.Moments, id)),
          at.LookAlike,
          scores.GetValueOrDefault((StackLevel.LookAlikes, id)),
          at.Scene,
          scores.GetValueOrDefault((StackLevel.Scenes, id)));
    }

    return rows;
  }

  /// <summary>
  /// Chooses the covers again of the stacks above bursts that hold these minnex items, inside the caller's write: the
  /// stacks stay, and the scenes the items are in hold every smaller stack of theirs. Returns the minnex items whose
  /// cover score changed.
  /// </summary>
  public static IReadOnlyList<string> RefreshCovers(SqliteCommand command, IReadOnlyCollection<string> minnexItemIds, IItemReadings? readings)
  {
    ArgumentNullException.ThrowIfNull(command);
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var mates = StackLevelStore.SceneMates(connection, minnexItemIds, command.Transaction);
    if (mates.Count == 0)
    {
      return Array.Empty<string>();
    }

    var before = StackLevelStore.Rows(connection, mates, command.Transaction);
    var groups = before.ToDictionary(row => row.Key, row => new StackLevelGroups(row.Value!.Value.Moment, row.Value.Value.LookAlike, row.Value.Value.Scene), StringComparer.Ordinal);
    var after = Covers(connection, command.Transaction, StackLevelStore.Times(connection, mates, command.Transaction), groups, readings);
    var changed = after.Where(row => before[row.Key] != row.Value).Select(row => row.Key).Order(StringComparer.Ordinal).ToArray();
    foreach (var id in changed)
    {
      FusionStore.Execute(
          command,
          "UPDATE stack_levels SET moment_cover = $moment, look_alike_cover = $lookAlike, scene_cover = $scene WHERE minnex_item_id = $id;",
          ("$id", id),
          ("$moment", after[id].MomentCover),
          ("$lookAlike", after[id].LookAlikeCover),
          ("$scene", after[id].SceneCover));
    }

    return changed;
  }

  /// <summary>
  /// Replaces the rows of every examined minnex item with the ones the sweep found, on the caller's command. Returns
  /// the minnex items whose row changed, or null when an examined item changed since the sweep read it and nothing was
  /// written.
  /// </summary>
  public static IReadOnlyList<string>? Write(SqliteCommand command, StackLevelSweepResult sweep, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(sweep);
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var versions = StackLevelStore.Versions(connection, sweep.Examined, command.Transaction);
    if (sweep.Examined.Any(id => versions.GetValueOrDefault(id) != sweep.Versions.GetValueOrDefault(id)))
    {
      return null;
    }

    var before = StackLevelStore.Rows(connection, sweep.Examined, command.Transaction);
    FusionStore.Execute(command, "DELETE FROM stack_levels WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", ("$ids", JsonSerializer.Serialize(sweep.Examined)));
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO stack_levels (minnex_item_id, moment_stack, moment_cover, look_alike_stack, look_alike_cover, scene_stack, scene_cover, found_at)
        VALUES ($id, $moment, $momentCover, $lookAlike, $lookAlikeCover, $scene, $sceneCover, $now);
        """;
    var id = command.Parameters.Add("$id", SqliteType.Text);
    var moment = command.Parameters.Add("$moment", SqliteType.Integer);
    var momentCover = command.Parameters.Add("$momentCover", SqliteType.Real);
    var lookAlike = command.Parameters.Add("$lookAlike", SqliteType.Integer);
    var lookAlikeCover = command.Parameters.Add("$lookAlikeCover", SqliteType.Real);
    var scene = command.Parameters.Add("$scene", SqliteType.Integer);
    var sceneCover = command.Parameters.Add("$sceneCover", SqliteType.Real);
    command.Parameters.AddWithValue("$now", now);
    foreach (var (minnexItemId, row) in sweep.Rows)
    {
      id.Value = minnexItemId;
      moment.Value = row.Moment;
      momentCover.Value = row.MomentCover;
      lookAlike.Value = row.LookAlike;
      lookAlikeCover.Value = row.LookAlikeCover;
      scene.Value = row.Scene;
      sceneCover.Value = row.SceneCover;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
    return sweep.Examined
        .Where(minnexItemId => !Equals(before.GetValueOrDefault(minnexItemId), sweep.Rows.TryGetValue(minnexItemId, out var row) ? row : (StackLevelRow?)null))
        .Order(StringComparer.Ordinal)
        .ToArray();
  }
}

/// <summary>What the stack levels read and write in the library.</summary>
internal static class StackLevelStore
{
  /// <summary>Whether a minnex item takes part in the levels above bursts: it is active, has a time of day and is no scan, whose time is when it was scanned.</summary>
  private const string Takes = "e.captured_at_precision = 'datetime' AND e.captured_at_sort_key IS NOT NULL AND COALESCE(e.is_scan, 0) = 0";

  /// <summary>Finds the scenes of the given minnex items (<c>$ids</c>, a JSON array) and every member of them. Both tests against 0 keep the query on the index, which holds only stacked items.</summary>
  internal const string SceneMatesSql = """
      SELECT minnex_item_id FROM stack_levels
      WHERE scene_stack <> 0 AND scene_stack IN (SELECT scene_stack FROM stack_levels WHERE minnex_item_id IN (SELECT value FROM json_each($ids)) AND scene_stack <> 0);
      """;

  /// <summary>The members of the scenes the given minnex items are in; the scene holds every smaller stack of theirs.</summary>
  public static IReadOnlyList<string> SceneMates(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = SceneMatesSql;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>The time each of these minnex items takes part in the levels at, in milliseconds; null without one.</summary>
  public static Dictionary<string, long?> Times(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT minnex_item_id, captured_at_sort_key FROM effective_values WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var times = new Dictionary<string, long?>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      times[reader.GetString(0)] = reader.IsDBNull(1) ? null : CaptureSortKey.Milliseconds(reader.GetInt64(1));
    }

    return times;
  }

  /// <summary>The members of one stack (<c>$stack</c>) of a level, in time order. The test against 0 lets the query use the index, which holds only stacked items.</summary>
  internal static string MembersSql(StackLevel level) => $"""
      SELECT l.minnex_item_id FROM stack_levels AS l
      LEFT JOIN effective_values AS e ON e.minnex_item_id = l.minnex_item_id
      JOIN minnex_items AS m ON m.id = l.minnex_item_id AND m.state = 'active'
      WHERE l.{Column(level)} = $stack AND l.{Column(level)} <> 0
      ORDER BY e.captured_at_sort_key IS NULL, e.captured_at_sort_key, m.ordinal;
      """;

  /// <summary>The members of the stack of a level a minnex item is in, in time order, or none.</summary>
  public static IReadOnlyList<string> MembersAt(SqliteConnection connection, SqliteTransaction? transaction, StackLevel level, long stackId)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = MembersSql(level);
    command.Parameters.AddWithValue("$stack", stackId);
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>The stack of a minnex item at a level above bursts, or null.</summary>
  public static long? StackAt(SqliteConnection connection, SqliteTransaction? transaction, StackLevel level, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"SELECT {Column(level)} FROM stack_levels WHERE minnex_item_id = $id AND {Column(level)} <> 0;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() is long id ? id : null;
  }

  public static string Column(StackLevel level) => level switch
  {
    StackLevel.Moments => "moment_stack",
    StackLevel.LookAlikes => "look_alike_stack",
    StackLevel.Scenes => "scene_stack",
    _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Only the levels above bursts are stored here."),
  };

  /// <summary>The capture keys of the given minnex items that take part in the levels.</summary>
  public static IReadOnlyList<long> KeysOf(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT DISTINCT e.captured_at_sort_key FROM effective_values AS e
        JOIN minnex_items AS m ON m.id = e.minnex_item_id AND m.state = 'active'
        WHERE e.minnex_item_id IN (SELECT value FROM json_each($ids)) AND {Takes};
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var keys = new List<long>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      keys.Add(reader.GetInt64(0));
    }

    return keys;
  }

  /// <summary>The next distinct capture keys of items that take part, before or after a key, nearest first.</summary>
  public static IReadOnlyList<long> KeysNext(SqliteConnection connection, long key, bool before, int limit)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT DISTINCT e.captured_at_sort_key FROM effective_values AS e
        JOIN minnex_items AS m ON m.id = e.minnex_item_id AND m.state = 'active'
        WHERE e.captured_at_sort_key {(before ? "<" : ">")} $key AND {Takes}
        ORDER BY e.captured_at_sort_key {(before ? "DESC" : "ASC")}
        LIMIT $limit;
        """;
    command.Parameters.AddWithValue("$key", key);
    command.Parameters.AddWithValue("$limit", limit);
    var keys = new List<long>(limit);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      keys.Add(reader.GetInt64(0));
    }

    return keys;
  }

  /// <summary>The distinct capture keys of the items that take part, from <paramref name="low"/> to <paramref name="high"/>, in order.</summary>
  public static IReadOnlyList<long> KeysBetween(SqliteConnection connection, long low, long high)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT DISTINCT e.captured_at_sort_key FROM effective_values AS e
        JOIN minnex_items AS m ON m.id = e.minnex_item_id AND m.state = 'active'
        WHERE e.captured_at_sort_key BETWEEN $low AND $high AND {Takes}
        ORDER BY e.captured_at_sort_key;
        """;
    command.Parameters.AddWithValue("$low", low);
    command.Parameters.AddWithValue("$high", high);
    var keys = new List<long>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      keys.Add(reader.GetInt64(0));
    }

    return keys;
  }

  /// <summary>The items that take part with a capture key from <paramref name="low"/> to <paramref name="high"/>, with their bursts and embeddings.</summary>
  public static IReadOnlyList<StackLevelFrame> FramesBetween(SqliteConnection connection, long low, long high)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT m.id, m.ordinal, e.captured_at_sort_key, s.stack_id, i.embedding, i.model_id
        FROM effective_values AS e
        JOIN minnex_items AS m ON m.id = e.minnex_item_id AND m.state = 'active'
        LEFT JOIN stack_members AS s ON s.minnex_item_id = m.id
        LEFT JOIN image_embeddings AS i ON i.minnex_item_id = m.id AND i.state = 'read'
        WHERE e.captured_at_sort_key BETWEEN $low AND $high AND {Takes};
        """;
    command.Parameters.AddWithValue("$low", low);
    command.Parameters.AddWithValue("$high", high);
    return ReadFrames(command);
  }

  /// <summary>Every active frame of the given bursts, with its time when it takes part in the levels.</summary>
  public static IReadOnlyList<StackLevelFrame> BurstFrames(SqliteConnection connection, IEnumerable<long> bursts)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT m.id, m.ordinal, CASE WHEN {Takes} THEN e.captured_at_sort_key END, s.stack_id, i.embedding, i.model_id
        FROM stack_members AS s
        JOIN minnex_items AS m ON m.id = s.minnex_item_id AND m.state = 'active'
        LEFT JOIN effective_values AS e ON e.minnex_item_id = m.id
        LEFT JOIN image_embeddings AS i ON i.minnex_item_id = m.id AND i.state = 'read'
        WHERE s.stack_id IN (SELECT value FROM json_each($bursts));
        """;
    command.Parameters.AddWithValue("$bursts", JsonSerializer.Serialize(bursts));
    return ReadFrames(command);
  }

  private static IReadOnlyList<StackLevelFrame> ReadFrames(SqliteCommand command)
  {
    var frames = new List<StackLevelFrame>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      frames.Add(new StackLevelFrame(
          reader.GetString(0),
          reader.GetInt64(1),
          reader.IsDBNull(2) ? null : CaptureSortKey.Milliseconds(reader.GetInt64(2)),
          reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
          reader.IsDBNull(4) ? null : (sbyte[])(Array)(byte[])reader.GetValue(4),
          reader.IsDBNull(5) ? null : reader.GetString(5)));
    }

    return frames;
  }

  /// <summary>
  /// What a level sweep reads of each minnex item, as one comparable text: its state, capture key and whether it takes
  /// part, its burst, and when its embedding was read.
  /// </summary>
  public static Dictionary<string, string> Versions(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"""
        SELECT m.id, m.state, CASE WHEN {Takes} THEN e.captured_at_sort_key END, s.stack_id, i.read_at, i.model_id
        FROM minnex_items AS m
        LEFT JOIN effective_values AS e ON e.minnex_item_id = m.id
        LEFT JOIN stack_members AS s ON s.minnex_item_id = m.id
        LEFT JOIN image_embeddings AS i ON i.minnex_item_id = m.id AND i.state = 'read'
        WHERE m.id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var versions = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      versions[reader.GetString(0)] = string.Join(
          '|',
          reader.GetString(1),
          reader.IsDBNull(2) ? "-" : reader.GetInt64(2).ToString(CultureInfo.InvariantCulture),
          reader.IsDBNull(3) ? "-" : reader.GetInt64(3).ToString(CultureInfo.InvariantCulture),
          reader.IsDBNull(4) ? "-" : reader.GetString(4),
          reader.IsDBNull(5) ? "-" : reader.GetString(5));
    }

    return versions;
  }

  /// <summary>The stored rows of the given minnex items.</summary>
  public static Dictionary<string, StackLevelRow?> Rows(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT minnex_item_id, moment_stack, moment_cover, look_alike_stack, look_alike_cover, scene_stack, scene_cover
        FROM stack_levels WHERE minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var rows = new Dictionary<string, StackLevelRow?>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows[reader.GetString(0)] = new StackLevelRow(
          reader.GetInt64(1),
          (float)reader.GetDouble(2),
          reader.GetInt64(3),
          (float)reader.GetDouble(4),
          reader.GetInt64(5),
          (float)reader.GetDouble(6));
    }

    return rows;
  }
}
