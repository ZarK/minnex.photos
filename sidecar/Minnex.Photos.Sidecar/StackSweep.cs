using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>One minnex item as bursts read it: its capture time when its time is a moment, and its device label.</summary>
internal sealed record StackCandidate(string MinnexItemId, long Ordinal, DateTime? Time, string? DeviceLabel);

/// <summary>A stack found by a sweep, with its cover and each member's cover score and face tally.</summary>
internal sealed record FoundStack(
    long StackId,
    IReadOnlyList<string> Members,
    string CoverMinnexItemId,
    CoverChooser CoverBy,
    IReadOnlyDictionary<string, double> CoverScores,
    IReadOnlyDictionary<string, FrameFaceTally> Tallies,
    string DeviceLabel,
    string FirstCapturedAt,
    string LastCapturedAt);

/// <summary>
/// What one burst sweep found: its stacks, every minnex item it looked at, the stacks it replaces, and
/// what it read of each item, to tell at commit whether the result still holds.
/// </summary>
internal sealed record StackSweepResult(IReadOnlyList<FoundStack> Stacks, IReadOnlySet<string> Examined, IReadOnlySet<long> ReplacedStacks, IReadOnlyDictionary<string, string> Versions);

/// <summary>
/// Camera bursts around the changed minnex items: one level of stacks, made only of the burst ids the
/// camera or phone wrote, and of the bursts Apple Photos recorded for them (an osxphotos record names the burst of a frame):
/// neither replaces the other, an item that has both belongs to both and they are one stack. The burst ids of the items are read from their active file copies, and every
/// minnex item in the library with a file copy that carries one of them is in the burst. The stacks the
/// items were in are found again too, so an item that leaves a burst (its file no longer carries the
/// id) leaves its stack. Covers follow the user's choice, else the pick score and the faces.
/// </summary>
internal static class StackSweep
{
  public static StackSweepResult Run(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, IItemReadings? readings, CancellationToken cancellationToken)
  {
    // The stacks of the items, and of the items merged into them since, are found again.
    var seeds = minnexItemIds.ToHashSet(StringComparer.Ordinal);
    var oldStacks = StackStore.StacksOf(connection, seeds.Concat(StackStore.AliasesOf(connection, seeds)));
    seeds.UnionWith(StackStore.MembersOf(connection, oldStacks));

    // The bursts of the items, then every item that carries one of their ids. A member can carry other
    // burst ids and be in another stack: those bursts are read too, and so are the members of that stack,
    // so replacing a stack never drops a member the sweep did not look at.
    var examined = seeds.ToHashSet(StringComparer.Ordinal);
    var candidates = new Dictionary<string, StackCandidate>(StringComparer.Ordinal);
    var frames = new List<BurstFrame>();
    var readBursts = new HashSet<string>(StringComparer.Ordinal);
    var unread = examined.ToArray();
    while (unread.Length > 0)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var burstIds = StackStore.BurstIdsOf(connection, unread).Values.SelectMany(ids => ids).Where(readBursts.Add).ToArray();
      var found = StackStore.BurstFrames(connection, burstIds);
      foreach (var (burstId, candidate) in found)
      {
        frames.Add(new BurstFrame(burstId, candidate.MinnexItemId, candidate.Time));
        candidates[candidate.MinnexItemId] = candidate;
      }

      var members = found.Select(entry => entry.Item.MinnexItemId).Distinct(StringComparer.Ordinal).ToArray();
      var held = StackStore.MembersOf(connection, StackStore.StacksOf(connection, members));
      unread = members.Concat(held).Where(examined.Add).ToArray();
    }

    var bursts = BurstStacks.Find(frames);
    var memberIds = bursts.SelectMany(burst => burst.Members).ToArray();
    var frameOf = Frames(connection, null, memberIds, id => candidates[id].Time, readings, applePicks: true);
    var stacks = new List<FoundStack>(bursts.Count);
    foreach (var burst in bursts)
    {
      var (cover, coverScores) = CoverOf(burst.Members.Select(id => frameOf[id]).ToArray());
      var times = burst.Members.Select(id => candidates[id].Time).OfType<DateTime>().ToArray();
      stacks.Add(new FoundStack(
          candidates[burst.Members[0]].Ordinal,
          burst.Members,
          cover.CoverMinnexItemId,
          cover.ChosenBy,
          coverScores,
          cover.Tallies.ToDictionary(tally => tally.MinnexItemId, StringComparer.Ordinal),
          burst.Members.Select(id => candidates[id].DeviceLabel).FirstOrDefault(label => label is not null) ?? string.Empty,
          times.Length > 0 ? Format(times[0]) : string.Empty,
          times.Length > 0 ? Format(times[^1]) : string.Empty));
    }

    var replaced = StackStore.StacksOf(connection, examined);
    replaced.UnionWith(oldStacks);
    return new StackSweepResult(stacks, examined, replaced, StackStore.Versions(connection, examined));
  }

  private static string Format(DateTime time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss.FFF", CultureInfo.InvariantCulture);

  /// <summary>
  /// The members of stacks as their cover choice reads them: pick score, the user's choice and faces. A member whose
  /// faces are not known yet (no face detection of the revision it shows) keeps the stack from a face score.
  /// </summary>
  internal static Dictionary<string, StackFrame> Frames(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyCollection<string> memberIds, Func<string, DateTime?> timeOf, IItemReadings? readings, bool applePicks = false)
  {
    var picked = applePicks ? StackStore.ApplePicks(connection, memberIds, transaction) : new Dictionary<string, int>();
    var pickScores = readings?.PickScores(connection, memberIds, transaction) ?? new Dictionary<string, double>();
    var faces = readings?.Faces(connection, memberIds, transaction) ?? new Dictionary<string, IReadOnlyList<StackFace>>();
    var chosen = StackStore.CoverChoices(connection, memberIds, transaction);
    return memberIds.Distinct(StringComparer.Ordinal).ToDictionary(
        id => id,
        id => new StackFrame(
            id,
            timeOf(id),
            pickScores.TryGetValue(id, out var score) ? score : PickScores.WithoutReadings,
            chosen.Contains(id),
            faces.TryGetValue(id, out var found) ? found : Array.Empty<StackFace>(),
            FacesKnown: readings is null || faces.ContainsKey(id),
            ApplePick: picked.GetValueOrDefault(id)),
        StringComparer.Ordinal);
  }

  /// <summary>
  /// The cover of one stack and each member's cover score: the member count for the cover, down to 1, in the order
  /// of the user's choice, then pick score plus the face score, then capture time (a frame without one last) and id.
  /// </summary>
  internal static (StackCover Cover, Dictionary<string, double> CoverScores) CoverOf(StackFrame[] frames)
  {
    var cover = StackCovers.Choose(frames);
    var faceScores = StackCovers.FaceScores(frames);
    var order = frames
        .Select((frame, index) => (frame, value: frame.PickScore + (faceScores is null ? 0 : StackCovers.FaceWeight * faceScores[index])))
        .OrderByDescending(entry => entry.frame.ChosenByUser)
        .ThenByDescending(entry => entry.frame.ApplePick)
        .ThenByDescending(entry => entry.value)
        .ThenBy(entry => entry.frame.CapturedAt is null)
        .ThenBy(entry => entry.frame.CapturedAt)
        .ThenBy(entry => entry.frame.MinnexItemId, StringComparer.Ordinal)
        .Select(entry => entry.frame.MinnexItemId)
        .ToArray();
    return (cover, order.Select((id, rank) => (id, score: (double)(order.Length - rank))).ToDictionary(entry => entry.id, entry => entry.score, StringComparer.Ordinal));
  }

  /// <summary>
  /// Chooses the covers of stored stacks again from what their members read now, inside the caller's write: the
  /// face readings that arrived, pick scores and the user's choice. The members stay. Returns the minnex items whose
  /// cover, cover score or face tally changed.
  /// </summary>
  public static IReadOnlyList<string> RefreshCovers(SqliteCommand command, IReadOnlyCollection<long> stackIds, IItemReadings? readings)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(stackIds);
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var members = StackStore.MemberTimes(connection, command.Transaction, stackIds);
    if (members.Count == 0)
    {
      return Array.Empty<string>();
    }

    var ids = members.Select(member => member.MinnexItemId).ToArray();
    var times = members.ToDictionary(member => member.MinnexItemId, member => member.Time, StringComparer.Ordinal);
    var frameOf = Frames(connection, command.Transaction, ids, id => times[id], readings, applePicks: true);
    var before = StackStore.Memberships(connection, ids, command.Transaction);
    foreach (var stack in members.GroupBy(member => member.StackId))
    {
      var frames = stack.OrderBy(member => member.Position).Select(member => frameOf[member.MinnexItemId]).ToArray();
      var (cover, coverScores) = CoverOf(frames);
      FusionStore.Execute(
          command,
          "UPDATE stacks SET cover_minnex_item_id = $cover, cover_by = $coverBy WHERE id = $id;",
          ("$id", stack.Key),
          ("$cover", cover.CoverMinnexItemId),
          ("$coverBy", CoverByName(cover.ChosenBy)));
      foreach (var tally in cover.Tallies)
      {
        FusionStore.Execute(
            command,
            """
            UPDATE stack_members SET cover_score = $score, main_faces = $main, read_faces = $read, closed_eyes = $closed,
                smiling = $smiling, at_camera = $atCamera
            WHERE minnex_item_id = $id;
            """,
            ("$id", tally.MinnexItemId),
            ("$score", coverScores[tally.MinnexItemId]),
            ("$main", tally.MainFaces),
            ("$read", tally.Read),
            ("$closed", tally.Closed),
            ("$smiling", tally.Smiling),
            ("$atCamera", tally.AtCamera));
      }
    }

    var after = StackStore.Memberships(connection, ids, command.Transaction);
    return ids.Where(id => !Equals(before.GetValueOrDefault(id), after.GetValueOrDefault(id))).Order(StringComparer.Ordinal).ToArray();
  }

  /// <summary>
  /// Chooses the covers again, at every level, of the stacks that hold these minnex items, inside the caller's write: their
  /// pick scores moved. Returns the minnex items whose cover, cover score or face tally changed.
  /// </summary>
  public static IReadOnlyList<string> RefreshCoversOf(SqliteCommand command, IReadOnlyCollection<string> minnexItemIds, IItemReadings? readings)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    if (minnexItemIds.Count == 0)
    {
      return Array.Empty<string>();
    }

    var stacks = StackStore.StacksOf(command.Connection!, minnexItemIds, command.Transaction);
    return RefreshCovers(command, stacks, readings).Concat(StackLevelSweep.RefreshCovers(command, minnexItemIds, readings)).Distinct(StringComparer.Ordinal).ToArray();
  }

  internal static string CoverByName(CoverChooser chooser) => chooser switch
  {
    CoverChooser.User => "user",
    CoverChooser.Apple => "apple",
    CoverChooser.Faces => "faces",
    _ => "look",
  };

  /// <summary>
  /// Replaces the stacks a sweep found again on the caller's command: the stacks of every examined
  /// item go, the found ones come, with their covers chosen again from what the members read at the
  /// write, so a face reading written since the sweep read counts. Returns the minnex items whose
  /// stack, cover or face tally changed, or null when an examined item changed since the sweep read
  /// it and nothing was written.
  /// </summary>
  public static IReadOnlyList<string>? Write(SqliteCommand command, StackSweepResult sweep, string now, IItemReadings? readings = null)
  {
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var versions = StackStore.Versions(connection, sweep.Examined, command.Transaction);
    if (sweep.Examined.Any(id => versions.GetValueOrDefault(id) != sweep.Versions.GetValueOrDefault(id)))
    {
      // A time, a burst id or a cover choice changed since the sweep read it: nothing is written.
      return null;
    }

    var before = StackStore.Memberships(connection, sweep.Examined, command.Transaction);
    FusionStore.Execute(
        command,
        """
        DELETE FROM stack_members WHERE stack_id IN (SELECT value FROM json_each($stacks));
        DELETE FROM stacks WHERE id IN (SELECT value FROM json_each($stacks));
        """,
        ("$stacks", JsonSerializer.Serialize(sweep.ReplacedStacks)));
    foreach (var stack in sweep.Stacks)
    {
      FusionStore.Execute(
          command,
          """
          INSERT INTO stacks (id, cover_minnex_item_id, cover_by, member_count, device_label, first_captured_at, last_captured_at, found_at)
          VALUES ($id, $cover, $coverBy, $count, $device, $first, $last, $now)
          ON CONFLICT (id) DO UPDATE SET
              cover_minnex_item_id = excluded.cover_minnex_item_id, cover_by = excluded.cover_by, member_count = excluded.member_count,
              device_label = excluded.device_label, first_captured_at = excluded.first_captured_at,
              last_captured_at = excluded.last_captured_at, found_at = excluded.found_at;
          DELETE FROM stack_members WHERE stack_id = $id;
          """,
          ("$id", stack.StackId),
          ("$cover", stack.CoverMinnexItemId),
          ("$coverBy", CoverByName(stack.CoverBy)),
          ("$count", stack.Members.Count),
          ("$device", stack.DeviceLabel),
          ("$first", stack.FirstCapturedAt),
          ("$last", stack.LastCapturedAt),
          ("$now", now));
      for (var position = 0; position < stack.Members.Count; position++)
      {
        var id = stack.Members[position];
        var tally = stack.Tallies[id];
        FusionStore.Execute(
            command,
            """
            INSERT INTO stack_members (minnex_item_id, stack_id, position, cover_score, main_faces, read_faces, closed_eyes, smiling, at_camera)
            VALUES ($id, $stack, $position, $score, $main, $read, $closed, $smiling, $atCamera)
            ON CONFLICT (minnex_item_id) DO UPDATE SET
                stack_id = excluded.stack_id, position = excluded.position, cover_score = excluded.cover_score,
                main_faces = excluded.main_faces, read_faces = excluded.read_faces, closed_eyes = excluded.closed_eyes,
                smiling = excluded.smiling, at_camera = excluded.at_camera;
            """,
            ("$id", id),
            ("$stack", stack.StackId),
            ("$position", position),
            ("$score", stack.CoverScores[id]),
            ("$main", tally.MainFaces),
            ("$read", tally.Read),
            ("$closed", tally.Closed),
            ("$smiling", tally.Smiling),
            ("$atCamera", tally.AtCamera));
      }
    }

    RefreshCovers(command, sweep.Stacks.Select(stack => stack.StackId).ToArray(), readings);
    var after = StackStore.Memberships(connection, sweep.Examined, command.Transaction);
    return sweep.Examined
        .Where(id => !Equals(before.GetValueOrDefault(id), after.GetValueOrDefault(id)))
        .Order(StringComparer.Ordinal)
        .ToArray();
  }
}

/// <summary>What bursts read and write in the stack tables and the effective values.</summary>
internal static class StackStore
{
  /// <summary>The stacks the given minnex items are in.</summary>
  public static HashSet<long> StacksOf(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT DISTINCT stack_id FROM stack_members WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var stacks = new HashSet<long>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      stacks.Add(reader.GetInt64(0));
    }

    return stacks;
  }

  /// <summary>The retired minnex items that now resolve to the given ones.</summary>
  public static IReadOnlyList<string> AliasesOf(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>The members of the given stacks.</summary>
  public static IReadOnlyList<string> MembersOf(SqliteConnection connection, IEnumerable<long> stackIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id FROM stack_members WHERE stack_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(stackIds.Distinct()));
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>The prefix of a burst id Apple Photos recorded, so it is never taken for an id a file carries.</summary>
  public const string ApplePrefix = "apple:";

  /// <summary>
  /// The burst ids the active file copies of the given minnex items carry, by minnex item, and the ones Apple Photos recorded for
  /// them (<see cref="ApplePrefix"/>); an item whose copies carry none is left out. A file copy is active when its facts were read
  /// at its active revision and it was not replaced.
  /// </summary>
  public static Dictionary<string, string[]> BurstIdsOf(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT DISTINCT c.minnex_item_id, f.burst_id
        FROM file_copies AS c
        JOIN copy_file_facts AS f ON f.file_copy_id = c.id AND f.revision_id = c.active_revision_id
        JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active'
        WHERE c.minnex_item_id IN (SELECT value FROM json_each($ids)) AND c.state <> 'replaced' AND f.burst_id <> ''
        UNION
        SELECT a.minnex_item_id, $apple || a.burst_id
        FROM item_apple_records AS a
        JOIN file_copies AS c ON c.id = a.file_copy_id AND c.state <> 'replaced'
        JOIN minnex_items AS m ON m.id = a.minnex_item_id AND m.state = 'active'
        WHERE a.minnex_item_id IN (SELECT value FROM json_each($ids)) AND a.burst_id IS NOT NULL AND a.burst_id <> ''
        ORDER BY 1, 2;
        """;
    command.Parameters.AddWithValue("$apple", ApplePrefix);
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var burstIds = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      if (!burstIds.TryGetValue(id, out var list))
      {
        list = new List<string>();
        burstIds[id] = list;
      }

      list.Add(reader.GetString(1));
    }

    return burstIds.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
  }

  /// <summary>
  /// The active minnex items with an active file copy that carries one of the given burst ids, library-wide, with what
  /// bursts read of each: one entry for each item and burst id.
  /// </summary>
  public static IReadOnlyList<(string BurstId, StackCandidate Item)> BurstFrames(SqliteConnection connection, IEnumerable<string> burstIds)
  {
    var ids = burstIds.Distinct(StringComparer.Ordinal).ToArray();
    var frames = new List<(string, StackCandidate)>();
    ReadBurstFrames(connection, frames, """
        SELECT DISTINCT f.burst_id, m.id, m.ordinal, e.captured_at_local, e.captured_at_source, e.camera_moment, e.captured_at_precision, e.device_label
        FROM copy_file_facts AS f
        JOIN file_copies AS c ON c.id = f.file_copy_id AND c.active_revision_id = f.revision_id AND c.state <> 'replaced'
        JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active'
        LEFT JOIN effective_values AS e ON e.minnex_item_id = m.id
        WHERE f.burst_id IN (SELECT value FROM json_each($ids));
        """, ids.Where(id => !id.StartsWith(ApplePrefix, StringComparison.Ordinal)));
    ReadBurstFrames(connection, frames, """
        SELECT DISTINCT $apple || a.burst_id, m.id, m.ordinal, e.captured_at_local, e.captured_at_source, e.camera_moment, e.captured_at_precision, e.device_label
        FROM apple_photos_records AS a
        JOIN file_copy_revisions AS r ON r.id = a.revision_id
        JOIN file_copies AS c ON c.id = r.file_copy_id AND c.active_revision_id = a.revision_id AND c.state <> 'replaced'
        JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active'
        LEFT JOIN effective_values AS e ON e.minnex_item_id = m.id
        WHERE a.burst_id IN (SELECT value FROM json_each($ids));
        """, ids.Where(id => id.StartsWith(ApplePrefix, StringComparison.Ordinal)).Select(id => id[ApplePrefix.Length..]));
    return frames;
  }

  private static void ReadBurstFrames(SqliteConnection connection, List<(string, StackCandidate)> frames, string sql, IEnumerable<string> ids)
  {
    var wanted = ids.ToArray();
    if (wanted.Length == 0)
    {
      return;
    }

    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(wanted));
    command.Parameters.AddWithValue("$apple", ApplePrefix);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      frames.Add((
          reader.GetString(0),
          new StackCandidate(reader.GetString(1), reader.GetInt64(2), MomentOf(reader, 3), reader.IsDBNull(7) ? null : reader.GetString(7))));
    }
  }

  /// <summary>
  /// How Apple Photos picked the frame of a burst, by minnex item: 2 when the person picked it, 1 when Apple Photos did (the
  /// best of the records of its copies). A frame neither picked is left out.
  /// </summary>
  public static Dictionary<string, int> ApplePicks(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT minnex_item_id, MAX(CASE WHEN burst_picked = 1 THEN 2 WHEN burst_default_pick = 1 THEN 1 ELSE 0 END)
        FROM item_apple_records
        WHERE minnex_item_id IN (SELECT value FROM json_each($ids)) AND burst_id IS NOT NULL
        GROUP BY minnex_item_id;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var picks = new Dictionary<string, int>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (reader.GetInt32(1) > 0)
      {
        picks[reader.GetString(0)] = reader.GetInt32(1);
      }
    }

    return picks;
  }

  /// <summary>
  /// The effective time of a row that selects the local time, source, camera moment and precision of effective values
  /// from the given column on, as a moment: the camera's own moment for a camera time. Null when the row has no time or
  /// its time is only a day or less.
  /// </summary>
  private static DateTime? MomentOf(SqliteDataReader reader, int localColumn)
  {
    var local = reader.IsDBNull(localColumn) ? null : reader.GetString(localColumn);
    var cameraTime = !reader.IsDBNull(localColumn + 1) && reader.GetString(localColumn + 1) == CaptureTimeSource.Camera && !reader.IsDBNull(localColumn + 2);
    var text = cameraTime ? reader.GetString(localColumn + 2) : local;
    var isMoment = !reader.IsDBNull(localColumn + 3) && reader.GetString(localColumn + 3) == CapturePrecision.Datetime;
    return isMoment && text is not null && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
  }

  /// <summary>The minnex items that carry the user's cover choice.</summary>
  public static HashSet<string> CoverChoices(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT minnex_item_id FROM stack_cover_choices WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var chosen = new HashSet<string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      chosen.Add(reader.GetString(0));
    }

    return chosen;
  }

  /// <summary>
  /// What a burst sweep read of each minnex item, as one comparable text: its effective time and the inputs of bursts,
  /// the burst ids of its file copies and whether the user chose it to show its stack.
  /// </summary>
  public static Dictionary<string, string> Versions(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    var ids = minnexItemIds.Distinct(StringComparer.Ordinal).ToArray();
    var burstIds = BurstIdsOf(connection, ids, transaction);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT m.id, e.signature, c.change_id, m.state
        FROM minnex_items AS m
        LEFT JOIN effective_values AS e ON e.minnex_item_id = m.id
        LEFT JOIN stack_cover_choices AS c ON c.minnex_item_id = m.id
        WHERE m.id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    var versions = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      versions[id] = string.Join('|', reader.IsDBNull(1) ? "-" : reader.GetString(1), reader.IsDBNull(2) ? "-" : reader.GetString(2), reader.GetString(3), string.Join(',', burstIds.GetValueOrDefault(id) ?? Array.Empty<string>()));
    }

    return versions;
  }

  /// <summary>The stack, position, cover score and face tally of the given minnex items, as one comparable text each.</summary>
  public static Dictionary<string, string> Memberships(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT m.minnex_item_id, m.stack_id, m.position, m.cover_score, s.cover_minnex_item_id, s.member_count, s.cover_by,
               m.main_faces, m.read_faces, m.closed_eyes, m.smiling, m.at_camera
        FROM stack_members AS m JOIN stacks AS s ON s.id = m.stack_id
        WHERE m.minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var memberships = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      memberships[reader.GetString(0)] = string.Create(
          CultureInfo.InvariantCulture,
          $"{reader.GetInt64(1)}|{reader.GetInt64(2)}|{reader.GetDouble(3)}|{reader.GetString(4)}|{reader.GetInt64(5)}|{reader.GetString(6)}|{reader.GetInt64(7)}|{reader.GetInt64(8)}|{reader.GetInt64(9)}|{reader.GetInt64(10)}|{reader.GetInt64(11)}");
    }

    return memberships;
  }

  /// <summary>
  /// The members of the given stacks with their position and effective time as a moment (the camera's own moment for a
  /// camera time; null when the time is only a day or less), read inside the caller's transaction.
  /// </summary>
  public static IReadOnlyList<(long StackId, string MinnexItemId, long Position, DateTime? Time)> MemberTimes(SqliteConnection connection, SqliteTransaction? transaction, IEnumerable<long> stackIds)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT m.stack_id, m.minnex_item_id, m.position, e.captured_at_local, e.captured_at_source, e.camera_moment, e.captured_at_precision
        FROM stack_members AS m
        LEFT JOIN effective_values AS e ON e.minnex_item_id = m.minnex_item_id
        WHERE m.stack_id IN (SELECT value FROM json_each($stacks));
        """;
    command.Parameters.AddWithValue("$stacks", JsonSerializer.Serialize(stackIds.Distinct()));
    var members = new List<(long, string, long, DateTime?)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      members.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), MomentOf(reader, 3)));
    }

    return members;
  }
}
