using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The reads that show one photo, one tile: the compare view of a minnex item's file copies with
/// their roles, their own values, the values the minnex item uses from each and the decisions about
/// each pair (<c>minnexItems.fileCopies</c>); its look-alikes with the evidence Tidy reads
/// (<c>minnexItems.similar</c>); its stack; and its values with where each came from. Everything is
/// read as it is stored now; nothing is computed that a stage keeps.
/// </summary>
internal sealed class CopiesQueries
{
  private readonly string databasePath;

  public CopiesQueries(string databasePath, IItemReadings? readings = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    Readings = readings;
  }

  /// <summary>The image readings the views read sharpness from; null while no stage reads images.</summary>
  public IItemReadings? Readings { get; }

  /// <summary>The compare view of a minnex item or an alias of it; null when it does not exist.</summary>
  public JsonObject? FileCopies(string minnexItemId) => Read(minnexItemId, (connection, id) => CompareView(connection, id, Readings));

  /// <summary>The look-alikes of a minnex item or an alias of it; null when it does not exist.</summary>
  public JsonObject? Similar(string minnexItemId) => Read(minnexItemId, (connection, id) => SimilarView(connection, id, Readings));

  /// <summary>The stack a minnex item is in at a level of the stack slider (<see cref="StackLevelQueries"/>).</summary>
  public JsonObject? StackAt(string minnexItemId, StackLevel level) => Read(minnexItemId, (connection, id) => StackLevelQueries.View(connection, id, level));

  /// <summary>The thumbnail tiers, smallest first.</summary>
  public static readonly string[] TierOrder = { ThumbnailTiers.Small, ThumbnailTiers.Medium, ThumbnailTiers.Large };

  /// <summary>The thumbnail tiers of a file copy's active revision; found is false when the file copy does not exist or its minnex item was deleted.</summary>
  public (bool Found, IReadOnlyList<LibraryThumbnailFile> Tiers) FileCopyTiers(string fileCopyId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    // A file copy without tiers of its own, one that joined its photo by its bytes or whose previews moved to the file of
    // its bytes the photo shows, shows those of a file of the same bytes in the photo: the pixels are the same.
    command.CommandText = """
        SELECT c.id, tier.size_tier, tier.file_path, tier.format, tier.content_sha256
        FROM file_copies AS c
        JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active'
        LEFT JOIN thumbnail_artifacts AS tier ON tier.size_tier IN ('small', 'medium', 'large') AND tier.revision_id = COALESCE(
            (SELECT t.revision_id FROM thumbnail_artifacts AS t WHERE t.revision_id = c.active_revision_id LIMIT 1),
            (SELECT g.revision_id
             FROM fingerprints AS f
             JOIN fingerprints AS g ON g.content_hash = f.content_hash AND g.hash_status = 'complete' AND g.revision_id <> f.revision_id
             JOIN file_copies AS other ON other.active_revision_id = g.revision_id AND other.minnex_item_id = c.minnex_item_id
             WHERE f.revision_id = c.active_revision_id AND f.hash_status = 'complete'
               AND EXISTS (SELECT 1 FROM thumbnail_artifacts AS t WHERE t.revision_id = g.revision_id)
             ORDER BY other.first_seen_at, other.id
             LIMIT 1))
        WHERE c.id = $id;
        """;
    command.Parameters.AddWithValue("$id", fileCopyId);
    var found = false;
    var tiers = new List<LibraryThumbnailFile>(TierOrder.Length);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      found = true;
      if (!reader.IsDBNull(1))
      {
        tiers.Add(new LibraryThumbnailFile(reader.GetString(1), LibraryFiles.FullPath(LibraryFiles.Folder(connection), reader.GetString(2)), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
      }
    }

    return (found, tiers);
  }

  private JsonObject? Read(string minnexItemId, Func<SqliteConnection, string, JsonObject> read)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(minnexItemId);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return MinnexItems.ResolveId(connection, minnexItemId) is { } id ? read(connection, id) : null;
  }

  /// <summary>
  /// The file copies of a minnex item as the compare view shows them: the canonical copy first, then
  /// the others by show score, then the copies that play a capture role, then (apart) the file
  /// copies the user split off; each with its own values, the values the minnex item uses from it,
  /// and the decisions copy detection and the user made about it and each other file copy. A photo with
  /// more than <paramref name="limit"/> copies lists the first ones in that order, the copies that play
  /// a capture role (a Live Photo's clip, a RAW), the ones its time, place and camera were read from and the one shown,
  /// which the photo view needs; <c>fileCount</c> is all of them.
  /// </summary>
  public static JsonObject CompareView(SqliteConnection connection, string minnexItemId, IItemReadings? readings, int limit = int.MaxValue)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var copies = FusionStore.ReadCopies(connection, new[] { minnexItemId }).GetValueOrDefault(minnexItemId) ?? new List<FusionCopy>();
    var ids = copies.Select(copy => copy.FileCopyId).ToArray();
    var splits = UserSplits(connection, ids);
    var splitOffIds = splits.Select(split => split.Other).Where(id => !ids.Contains(id, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToArray();
    var rows = CopyRows(connection, ids.Concat(splitOffIds));
    var splitOff = SplitOffCopies(connection, rows, splitOffIds);
    var facts = CopyFileFactsStore.Read(connection, ids.Concat(splitOffIds));
    var statements = VersionStatements.Read(connection, ids.Concat(splitOffIds));
    var edited = EditedVersions.Of(connection, rows.Values.Select(row => row.MinnexItemId).Distinct(StringComparer.Ordinal).ToArray())
        .Values.SelectMany(list => list).Select(version => version.FileCopyId).OfType<string>().ToHashSet(StringComparer.Ordinal);
    var roles = MinnexItemFusion.RolesOf(copies);
    var effective = ReadEffectiveRow(connection, minnexItemId);
    var sources = effective?.Provenance;
    var canonicalId = rows.Values.FirstOrDefault(row => row.MinnexItemId == minnexItemId && row.IsCanonical)?.FileCopyId;
    var sharpness = readings?.Sharpness(connection, new[] { minnexItemId }).GetValueOrDefault(minnexItemId);

    FusionCopy WithFacts(FusionCopy copy) =>
        facts.TryGetValue(copy.FileCopyId, out var fact) && fact.RevisionId == copy.RevisionId ? copy with { Facts = fact } : copy;
    var current = copies.Select(WithFacts).ToArray();
    var values = current.Select(copy => MinnexItemFusion.ValuesOf(copy, roles[copy.FileCopyId])).ToArray();
    var byId = current.ToDictionary(copy => copy.FileCopyId, StringComparer.Ordinal);

    // The file whose value the minnex item uses: the one its provenance names, or before the first fusion the visual copy when it has the value; none when no file gave the value.
    string? UsedFor(string value)
    {
      if (effective is not null)
      {
        return sources?[value]?["fileCopyId"]?.GetValue<string>() is { } from && byId.ContainsKey(from)
            ? from
            : null;
      }

      if (canonicalId is null || !byId.TryGetValue(canonicalId, out var canonical) || canonical.Values is not { } own)
      {
        return null;
      }

      var hasValue = value switch
      {
        "capturedAt" => !string.IsNullOrWhiteSpace(own.CapturedAt),
        "location" => own.Latitude is not null && own.Longitude is not null,
        "camera" => !string.IsNullOrWhiteSpace(own.CameraMake) || !string.IsNullOrWhiteSpace(own.CameraModel),
        _ => false,
      };
      return hasValue ? canonicalId : null;
    }

    var usedTime = UsedFor("capturedAt");
    var usedLocation = UsedFor("location");
    var usedCamera = UsedFor("camera");
    CopyPosition? usedPosition = usedLocation is not null && byId[usedLocation].Values is { Latitude: { } latitude, Longitude: { } longitude }
        ? new CopyPosition(latitude, longitude)
        : null;

    var storedScores = new Dictionary<string, double>(StringComparer.Ordinal);
    foreach (var value in values)
    {
      if (rows.TryGetValue(value.FileCopyId, out var scoreRow) && scoreRow.QualityScore is { } qualityScore)
      {
        storedScores[value.FileCopyId] = qualityScore;
      }
    }

    var ordered = canonicalId is null ? values : CanonicalCopies.ListOrder(values, canonicalId, storedScores);
    // Beyond the limit the list keeps the copies that play a capture role and the ones the values were read from, and the
    // one shown: the details name files by id and need them.
    var shownCopyId = rows.Values.FirstOrDefault(row => row.MinnexItemId == minnexItemId && row.IsShown)?.FileCopyId;
    var listed = ordered.Count <= limit
        ? ordered
        : ordered.Where((value, at) => at < limit || roles[value.FileCopyId] is FileCopyRole.MotionClip or FileCopyRole.RawSource
            || value.FileCopyId == usedTime || value.FileCopyId == usedLocation || value.FileCopyId == usedCamera || value.FileCopyId == shownCopyId).ToArray();
    var inList = listed.Select(value => value.FileCopyId).Concat(splitOffIds).ToHashSet(StringComparer.Ordinal);

    var decisions = PairDecisions(connection, ids, splitOffIds, splits);
    JsonArray DecisionsOf(string fileCopyId)
    {
      var list = new JsonArray();
      // A pair with a copy that is not listed is left out, unless the user split it.
      foreach (var decision in decisions.Where(decision => (decision.A == fileCopyId || decision.B == fileCopyId)
          && ((inList.Contains(decision.A) && inList.Contains(decision.B)) || decision.Node["signal"]?.GetValue<string>() == "user_split")))
      {
        var node = decision.Node.DeepClone().AsObject();
        node["otherFileCopyId"] = decision.A == fileCopyId ? decision.B : decision.A;
        list.Add(node);
      }

      return list;
    }

    // What explicit metadata states about each file, and whether it is an edited version of its photo.
    void AddVersions(JsonObject node, string fileCopyId)
    {
      var list = new JsonArray();
      foreach (var statement in statements.GetValueOrDefault(fileCopyId) ?? Array.Empty<VersionStatement>())
      {
        list.Add(new JsonObject
        {
          ["statement"] = statement.Statement,
          ["source"] = statement.Source,
          ["originalFileCopyId"] = statement.OriginalFileCopyId,
        });
      }

      node["versionStatements"] = list;
      node["isEditedVersion"] = edited.Contains(fileCopyId);
    }

    var fileCopies = new JsonArray();
    foreach (var value in listed)
    {
      var copy = byId[value.FileCopyId];
      var used = new JsonArray();
      foreach (var (name, from) in new[] { ("capturedAt", usedTime), ("location", usedLocation), ("camera", usedCamera) })
      {
        if (from == copy.FileCopyId)
        {
          used.Add(name);
        }
      }

      var row = rows[copy.FileCopyId];
      var node = CopyNode(row, copy, usedPosition, sharpness is { } reading && reading.RevisionId == copy.RevisionId ? reading.Percentile : null);
      node["showScore"] = row.QualityScore is { } score ? Math.Round(score, 2) : null;
      node["scoreBreakdown"] = row.ScoreBreakdown is { } text ? JsonNode.Parse(text) : null;
      node["canShow"] = value.CanShow;
      node["used"] = used;
      node["pairDecisions"] = DecisionsOf(copy.FileCopyId);
      AddVersions(node, copy.FileCopyId);
      fileCopies.Add(node);
    }

    var splitOffNodes = new JsonArray();
    foreach (var copy in splitOff)
    {
      var node = CopyNode(rows[copy.FileCopyId], WithFacts(copy), usedPosition, null);
      var decision = splits.First(split => split.Other == copy.FileCopyId);
      node["splitFrom"] = decision.Own;
      node["splitAt"] = decision.DecidedAt;
      node["pairDecisions"] = DecisionsOf(copy.FileCopyId);
      AddVersions(node, copy.FileCopyId);
      splitOffNodes.Add(node);
    }

    var counted = current.Where(copy => roles[copy.FileCopyId] is not (FileCopyRole.MotionClip or FileCopyRole.RawSource)).ToArray();
    var view = new JsonObject
    {
      ["minnexItemId"] = minnexItemId,
      ["canonicalFileCopyId"] = canonicalId,
      ["shownFileCopyId"] = shownCopyId,
      ["chosenBy"] = UserCanonicalChoice(connection, minnexItemId) is { } choice && choice == canonicalId ? "user" : "score",
      ["capturedAt"] = effective?.CapturedAt,
      ["fileCount"] = current.Length,
      ["shownFileCount"] = counted.Length,
      ["formatCount"] = Math.Max(1, counted.Select(copy => copy.Facts?.Format ?? copy.FileFormat).Distinct(StringComparer.Ordinal).Count()),
      ["setAsideCount"] = current.Count(copy => copy.SetAside),
      ["byteIdenticalCopies"] = current.Where(copy => copy.ContentHash is not null).GroupBy(copy => copy.ContentHash, StringComparer.Ordinal).Any(group => group.Count() > 1),
      ["used"] = new JsonObject { ["capturedAt"] = usedTime, ["location"] = usedLocation, ["camera"] = usedCamera },
      ["fusedAt"] = effective?.FusedAt,
      ["fileCopies"] = fileCopies,
      ["splitOff"] = splitOffNodes,
    };
    return view;
  }

  /// <summary>
  /// The look-alikes of a minnex item, nearest first, with its near-duplicate group, the evidence Tidy
  /// reads (the bigger item it is a smaller copy of, the sharp item of the same day it is a blurred
  /// twin of), the time a look-alike lent it, and the words a person wrote in its file name. Look-alikes
  /// the library does not show (veiled, deleted or not assessed yet) are left out of all of it.
  /// </summary>
  public static JsonObject SimilarView(SqliteConnection connection, string minnexItemId, IItemReadings? readings)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var stored = SimilarItemsStore.Read(connection, new[] { minnexItemId }).GetValueOrDefault(minnexItemId);
    var groupMembers = stored?.NearDuplicateGroup is { } group ? SimilarItemsStore.GroupMembers(connection, group) : Array.Empty<string>();
    var shown = ShownItems.Of(connection, (stored?.Neighbors ?? Array.Empty<SimilarItem>()).Select(neighbor => neighbor.MinnexItemId).Concat(groupMembers));
    var neighbors = (stored?.Neighbors ?? Array.Empty<SimilarItem>()).Where(neighbor => shown.Contains(neighbor.MinnexItemId)).ToArray();
    var itemIds = neighbors.Select(neighbor => neighbor.MinnexItemId).Append(minnexItemId).ToArray();
    var items = LookAlikeItems(connection, itemIds, readings);
    var facts = items.TryGetValue(minnexItemId, out var item)
        ? LookAlikeEvidence.For(item, neighbors.Select(neighbor => new LookAlikeNeighbor(neighbor.MinnexItemId, neighbor.Cosine)).ToArray(), items)
        : null;
    var groupSize = groupMembers.Count(member => member == minnexItemId || shown.Contains(member));
    var effective = ReadEffectiveRow(connection, minnexItemId);
    var lentBy = effective?.TimeFrom is { } lender && ShownItems.Of(connection, new[] { lender }).Contains(lender) ? lender : null;
    var ownName = FileNameWords.OwnNameOf(ItemFileName(connection, minnexItemId));
    var similar = new JsonArray();
    foreach (var neighbor in neighbors)
    {
      similar.Add(new JsonObject
      {
        ["minnexItemId"] = neighbor.MinnexItemId,
        ["ordinal"] = neighbor.Ordinal,
        ["cosine"] = Math.Round(neighbor.Cosine, 4),
        ["lookAlike"] = neighbor.Cosine >= LookAlikeEvidence.LookAlikeCosine,
        ["nearDuplicate"] = neighbor.Cosine >= NearDuplicateGroups.MinimumCosine,
      });
    }

    return new JsonObject
    {
      ["minnexItemId"] = minnexItemId,
      ["state"] = stored is null ? "waiting" : "listed",
      ["modelId"] = stored?.ModelId,
      ["revisionId"] = stored?.RevisionId,
      ["nearDuplicateGroup"] = stored?.NearDuplicateGroup is { } id ? new JsonObject { ["id"] = id, ["size"] = groupSize } : null,
      ["similar"] = similar,
      ["smallerCopyOf"] = facts?.SmallerCopyOf,
      ["blurredTwinOf"] = facts?.BlurredTwinOf,
      ["lentTime"] = effective is { TimeSource: CaptureTimeSource.Copy }
          ? new JsonObject
          {
            ["minnexItemId"] = lentBy,
            ["capturedAt"] = effective.CapturedAt?["local"]?.GetValue<string>(),
            ["cosine"] = effective.Provenance?["lentTime"]?["cosine"]?.GetValue<double>(),
          }
          : null,
      ["ownName"] = ownName,
      ["nameWords"] = FileNameWords.Words(ownName),
      ["counter"] = FileNameWords.Counter(ownName),
    };
  }

  /// <summary>
  /// The camera burst a minnex item is in: the members in capture order with their cover scores and
  /// face tallies (whether the reading stage has read their faces, and how many main faces have
  /// closed eyes, smile and look at the camera), the cover and who chose it, and the minnex item's own
  /// main faces left to right; the state <c>none</c> when it is in no stack. Frames the library does not
  /// show are left out of the members, the count and the cover; the minnex item itself always stays.
  /// </summary>
  public static JsonObject StackView(SqliteConnection connection, string minnexItemId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT s.id, s.cover_minnex_item_id, s.cover_by, s.member_count, s.device_label, s.first_captured_at, s.last_captured_at
        FROM stack_members AS own
        JOIN stacks AS s ON s.id = own.stack_id
        WHERE own.minnex_item_id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    long stackId;
    JsonObject view;
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        return new JsonObject { ["state"] = "none" };
      }

      stackId = reader.GetInt64(0);
      view = new JsonObject
      {
        ["state"] = "stacked",
        ["stackId"] = StackIds.Text(stackId),
        ["coverMinnexItemId"] = reader.GetString(1),
        ["coverBy"] = reader.GetString(2),
        ["memberCount"] = reader.GetInt64(3),
        ["deviceLabel"] = reader.GetString(4),
        ["firstCapturedAt"] = reader.GetString(5),
        ["lastCapturedAt"] = reader.GetString(6),
      };
    }

    command.Parameters.Clear();
    command.CommandText = """
        SELECT sm.minnex_item_id, m.ordinal, sm.position, sm.cover_score, e.captured_at_local,
               sm.main_faces, sm.read_faces, sm.closed_eyes, sm.smiling, sm.at_camera,
               EXISTS (SELECT 1 FROM stack_cover_choices AS c WHERE c.minnex_item_id = sm.minnex_item_id),
               EXISTS (
                   SELECT 1 FROM face_detections AS d JOIN face_readings AS r ON r.minnex_item_id = d.minnex_item_id
                   WHERE d.minnex_item_id = sm.minnex_item_id AND d.revision_id IS m.shown_revision_id
                     AND r.detected_at IS d.detected_at AND r.expression_state = $read)
        FROM stack_members AS sm
        JOIN minnex_items AS m ON m.id = sm.minnex_item_id
        LEFT JOIN effective_values AS e ON e.minnex_item_id = sm.minnex_item_id
        WHERE sm.stack_id = $stack
        ORDER BY sm.position;
        """;
    command.Parameters.AddWithValue("$stack", stackId);
    command.Parameters.AddWithValue("$read", ReadFacesStageExecutor.ExpressionRead);
    var members = new JsonArray();
    string? userChoice = null;
    var shown = ShownItems.Of(connection, StackMemberIds(connection, stackId));
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var id = reader.GetString(0);
        if (id != minnexItemId && !shown.Contains(id))
        {
          continue;
        }

        if (reader.GetInt64(10) == 1)
        {
          userChoice = id;
        }

        members.Add(new JsonObject
        {
          ["minnexItemId"] = id,
          ["ordinal"] = reader.GetInt64(1),
          ["position"] = reader.GetInt64(2),
          ["coverScore"] = reader.GetDouble(3),
          ["capturedAt"] = reader.IsDBNull(4) ? null : reader.GetString(4),
          ["tally"] = new JsonObject
          {
            ["processed"] = reader.GetInt64(11) == 1,
            ["mainFaces"] = reader.GetInt64(5),
            ["readFaces"] = reader.GetInt64(6),
            ["closedEyes"] = reader.GetInt64(7),
            ["smiling"] = reader.GetInt64(8),
            ["atCamera"] = reader.GetInt64(9),
          },
        });
        if (id == minnexItemId)
        {
          view["position"] = reader.GetInt64(2);
        }
      }
    }

    var cover = view["coverMinnexItemId"]!.GetValue<string>();
    if (cover != minnexItemId && !shown.Contains(cover))
    {
      view["coverMinnexItemId"] = null;
    }

    view["memberCount"] = members.Count;
    view["isCover"] = cover == minnexItemId;
    view["userChoice"] = userChoice;
    view["members"] = members;
    var own = StoredItemReadings.FacesOf(connection, new[] { minnexItemId });
    view["mainFaces"] = new JsonArray(own.TryGetValue(minnexItemId, out var faces)
        ? StackCovers.MainFaces(new StackFrame(minnexItemId, null, 0, false, faces)).Where(face => face.FaceId is not null).Select(face => (JsonNode)face.FaceId!).ToArray()
        : Array.Empty<JsonNode>());
    return view;
  }

  private static IReadOnlyList<string> StackMemberIds(SqliteConnection connection, long stackId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id FROM stack_members WHERE stack_id = $stack;";
    command.Parameters.AddWithValue("$stack", stackId);
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>
  /// The values of a minnex item with where each came from: the merged values under the same names
  /// as the minnex item's values, the effective capture time and location the engine reads (the
  /// user's, else a look-alike's, else the merged), the file copy, revision and rule of each merged
  /// value, and the counts of its file copies. The state is <c>not_fused</c> until its file copies
  /// were merged.
  /// </summary>
  public static JsonObject ValuesView(SqliteConnection connection, string minnexItemId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT values_from, {string.Join(", ", MergedColumns)} FROM minnex_items WHERE id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    var view = new JsonObject();
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        return new JsonObject { ["state"] = "missing" };
      }

      view["valuesFrom"] = reader.GetString(0);
      for (var index = 0; index < MergedColumns.Length; index++)
      {
        view[CamelCase(MergedColumns[index])] = MergedValue(MergedColumns[index], reader.IsDBNull(index + 1) ? null : reader.GetValue(index + 1));
      }
    }

    var effective = ReadEffectiveRow(connection, minnexItemId);
    view["state"] = effective is null ? "not_fused" : "fused";
    if (effective is null)
    {
      view["isScan"] = ReadEffectiveScan(connection, minnexItemId, null);
      return view;
    }

    view["effective"] = new JsonObject
    {
      ["capturedAt"] = effective.CapturedAt.DeepClone(),
      ["location"] = effective.Location?.DeepClone(),
    };
    view["sources"] = effective.Provenance?.DeepClone();
    view["capturedAtRule"] = CapturedAtRule(connection, effective.Provenance);
    view["counts"] = new JsonObject
    {
      ["files"] = FileCopyCount(connection, minnexItemId),
      ["shownFiles"] = effective.ShownFileCount,
      ["formats"] = effective.FormatCount,
      ["setAside"] = effective.SetAsideCount,
      ["byteIdenticalCopies"] = effective.ByteIdenticalCopies,
    };
    view["deviceLabel"] = effective.DeviceLabel;
    view["isVideo"] = effective.IsVideo;
    view["isScan"] = ReadEffectiveScan(connection, minnexItemId, effective.IsScan);
    view["hasGps"] = effective.HasGps;
    view["fusedAt"] = effective.FusedAt;
    return view;
  }

  /// <summary>The value columns of a minnex item, as the minnex item detail names them.</summary>
  private static readonly string[] MergedColumns =
  {
    "captured_at", "captured_at_precision", "captured_at_timezone", "latitude", "longitude", "altitude",
    "camera_make", "camera_model", "lens_model", "width", "height", "aspect_ratio", "duration_seconds",
    "orientation", "mime_type", "title", "description", "keywords",
    "aperture", "exposure_time", "iso", "focal_length", "flash_fired", "display_name", "file_name", "folder",
  };

  private static JsonNode? MergedValue(string column, object? value) => value switch
  {
    null => null,
    string text when column is "title" or "description" or "display_name" => SidecarApi.BoundMetadataText(text, "string").Value,
    // The column holds a JSON list (its CHECK says so): the detail gives the list, as the Keywords row reads it.
    string text when column == "keywords" => JsonNode.Parse(text),
    long flag when column == "flash_fired" => flag == 1,
    string text => text,
    long number => number,
    double number => number,
    _ => JsonValue.Create(value.ToString()),
  };

  private static string CamelCase(string column) =>
      string.Concat(column.Split('_').Select((part, index) => index == 0 || part.Length == 0 ? part : char.ToUpperInvariant(part[0]) + part[1..]));

  /// <summary>One file copy of the compare view: its listing, its own values and its name words.</summary>
  private static JsonObject CopyNode(CopyRow row, FusionCopy? copy, CopyPosition? usedPosition, double? sharpnessPercentile)
  {
    var facts = copy?.Facts;
    var (folder, name) = PathKeys.Split(row.RelativePath);
    var (width, height) = copy is null ? (0, 0) : MinnexItemFusion.PixelsOf(copy);
    var position = copy?.Values is { Latitude: { } latitude, Longitude: { } longitude } ? new CopyPosition(latitude, longitude) : (CopyPosition?)null;
    var ownName = FileNameWords.OwnName(row.RelativePath);
    var node = new JsonObject
    {
      ["fileCopyId"] = row.FileCopyId,
      ["minnexItemId"] = row.MinnexItemId,
      ["sourceFolderId"] = row.SourceFolderId,
      ["sourceFolderName"] = row.SourceFolderName,
      ["relativePath"] = row.RelativePath,
      ["state"] = row.State,
      ["availability"] = row.Availability,
      ["captureRole"] = row.CaptureRole,
      ["isCanonical"] = row.IsCanonical,
      ["isShown"] = row.IsShown,
      ["activeRevision"] = row.RevisionId is null
          ? null
          : new JsonObject
          {
            ["revisionId"] = row.RevisionId,
            ["state"] = row.RevisionState,
            ["size"] = row.Size,
            ["modifiedTime"] = row.ModifiedTime is { } ticks ? FileTimes.Format(ticks) : null,
            ["hashStatus"] = row.HashStatus,
            ["problem"] = row.Problem,
          },
      ["fileName"] = name,
      ["folder"] = folder,
      ["damaged"] = copy?.Damaged ?? false,
      ["setAside"] = copy?.SetAside ?? false,
      ["markedEdit"] = row.MarkedEdit,
      ["mediaKind"] = facts?.MediaKind,
      ["format"] = facts?.Format ?? row.FileFormat,
      ["fileSize"] = row.Size,
      ["width"] = width > 0 ? width : null,
      ["height"] = height > 0 ? height : null,
      ["megapixels"] = width > 0 && height > 0 ? Math.Round((double)width * height / 1_000_000, 1) : null,
      ["origin"] = facts?.Origin,
      ["originApp"] = facts?.OriginApp,
      ["capturedAt"] = OwnTime(copy),
      ["gps"] = position is { } own
          ? new JsonObject
          {
            ["latitude"] = own.Latitude,
            ["longitude"] = own.Longitude,
            ["standIn"] = own.IsStandIn,
            ["distanceMeters"] = usedPosition is { } used ? Math.Round(GreatCircleMeters(own, used), 1) : null,
          }
          : null,
      ["camera"] = copy?.Values is { } values && (Clean(values.CameraMake) ?? Clean(values.CameraModel) ?? Clean(values.LensModel)) is not null
          ? new JsonObject
          {
            ["make"] = Clean(values.CameraMake),
            ["model"] = Clean(values.CameraModel),
            ["lens"] = Clean(values.LensModel),
          }
          : null,
      ["sharpnessPercentile"] = sharpnessPercentile,
      ["ownName"] = ownName,
      ["nameWords"] = FileNameWords.Words(ownName),
    };
    return node;
  }

  /// <summary>A file copy's own capture time: from its capture facts, else the time resolution chose with no source known yet.</summary>
  private static JsonObject? OwnTime(FusionCopy? copy)
  {
    if (copy?.Facts?.Time is { Local: not null } time)
    {
      return new JsonObject
      {
        ["local"] = time.Local,
        ["offsetMinutes"] = time.OffsetMinutes,
        ["precision"] = time.Precision,
        ["source"] = time.Source,
        ["sourceKey"] = time.SourceKey,
        ["standIn"] = time.StandIn,
        ["subsecond"] = time.Subsecond,
      };
    }

    return copy?.Values?.CapturedAt is { } resolved
        ? new JsonObject
        {
          ["local"] = resolved,
          ["offsetMinutes"] = null,
          ["precision"] = copy.Values.CapturedAtPrecision,
          ["source"] = null,
          ["standIn"] = false,
          ["subsecond"] = null,
        }
        : null;
  }

  /// <summary>The distance between two positions on a sphere of 6,371 km radius.</summary>
  public static double GreatCircleMeters(CopyPosition a, CopyPosition b)
  {
    const double Radius = 6_371_000;
    static double Radians(double degrees) => degrees * Math.PI / 180;
    var dLat = Radians(b.Latitude - a.Latitude);
    var dLon = Radians(b.Longitude - a.Longitude);
    var h = (Math.Sin(dLat / 2) * Math.Sin(dLat / 2)) + (Math.Cos(Radians(a.Latitude)) * Math.Cos(Radians(b.Latitude)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2));
    return 2 * Radius * Math.Asin(Math.Min(1, Math.Sqrt(h)));
  }

  /// <summary>A file copy as the compare view lists it.</summary>
  private sealed record CopyRow(
      string FileCopyId,
      string MinnexItemId,
      string SourceFolderId,
      string SourceFolderName,
      string RelativePath,
      string State,
      string Availability,
      string? CaptureRole,
      bool IsCanonical,
      bool IsShown,
      string FileFormat,
      string? RevisionId,
      string? RevisionState,
      long? Size,
      long? ModifiedTime,
      string? HashStatus,
      string? Problem,
      bool MarkedEdit,
      double? QualityScore,
      string? ScoreBreakdown);

  private static Dictionary<string, CopyRow> CopyRows(SqliteConnection connection, IEnumerable<string> fileCopyIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.id, c.minnex_item_id, c.source_folder_id, s.name, c.relative_path, c.state, c.availability, c.capture_role,
               c.id = m.canonical_file_copy_id, COALESCE(r.file_copy_id = c.id, 0), c.file_format,
               active.id, active.state, active.size, active.modified_time, f.hash_status, active.problem,
               COALESCE((SELECT i.marked_edit FROM file_copy_intent AS i WHERE i.file_copy_id = c.id), 0),
               c.duplicate_quality_score, c.duplicate_score_breakdown
        FROM file_copies AS c
        JOIN minnex_items AS m ON m.id = c.minnex_item_id
        JOIN source_folders AS s ON s.id = c.source_folder_id
        LEFT JOIN file_copy_revisions AS r ON r.id = m.shown_revision_id
        LEFT JOIN file_copy_revisions AS active ON active.id = c.active_revision_id
        LEFT JOIN fingerprints AS f ON f.revision_id = active.id
        WHERE c.id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(fileCopyIds.Distinct(StringComparer.Ordinal)));
    var rows = new Dictionary<string, CopyRow>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows[reader.GetString(0)] = new CopyRow(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          reader.GetString(3),
          reader.GetString(4),
          reader.GetString(5),
          reader.GetString(6),
          Text(reader, 7),
          reader.GetInt64(8) == 1,
          reader.GetInt64(9) == 1,
          reader.GetString(10),
          Text(reader, 11),
          Text(reader, 12),
          reader.IsDBNull(13) ? null : reader.GetInt64(13),
          reader.IsDBNull(14) ? null : reader.GetInt64(14),
          Text(reader, 15),
          Text(reader, 16),
          reader.GetInt64(17) == 1,
          reader.IsDBNull(18) ? null : reader.GetDouble(18),
          Text(reader, 19));
    }

    return rows;
  }

  /// <summary>A "not the same photo" decision between a file copy of the minnex item and another file copy.</summary>
  private sealed record UserSplit(string Own, string Other, string? Reason, string DecidedAt, string? ChangeId);

  private static IReadOnlyList<UserSplit> UserSplits(SqliteConnection connection, IReadOnlyCollection<string> fileCopyIds)
  {
    if (fileCopyIds.Count == 0)
    {
      return Array.Empty<UserSplit>();
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT file_copy_a_id, file_copy_b_id, reason, decided_at, change_id
        FROM file_copy_pair_decisions
        WHERE decision = 'not_same_photo'
          AND (file_copy_a_id IN (SELECT value FROM json_each($ids)) OR file_copy_b_id IN (SELECT value FROM json_each($ids)))
        ORDER BY decided_at, file_copy_a_id, file_copy_b_id;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(fileCopyIds));
    var own = fileCopyIds.ToHashSet(StringComparer.Ordinal);
    var splits = new List<UserSplit>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var (a, b) = (reader.GetString(0), reader.GetString(1));
      var (mine, other) = own.Contains(a) ? (a, b) : (b, a);
      splits.Add(new UserSplit(mine, other, Text(reader, 2), reader.GetString(3), Text(reader, 4)));
    }

    return splits;
  }

  /// <summary>The file copies the user split off, with what fusion reads of each, in the order they were split off.</summary>
  private static IReadOnlyList<FusionCopy> SplitOffCopies(SqliteConnection connection, IReadOnlyDictionary<string, CopyRow> rows, IReadOnlyList<string> splitOffIds)
  {
    var items = splitOffIds.Where(rows.ContainsKey).Select(id => rows[id].MinnexItemId).Distinct(StringComparer.Ordinal).ToArray();
    var copies = FusionStore.ReadCopies(connection, items).Values.SelectMany(list => list).ToDictionary(copy => copy.FileCopyId, StringComparer.Ordinal);
    return splitOffIds.Where(copies.ContainsKey).Select(id => copies[id]).ToArray();
  }

  /// <summary>A decision about one pair of file copies, with the lower id first.</summary>
  private sealed record PairDecision(string A, string B, JsonObject Node);

  /// <summary>
  /// The decisions about the pairs among the minnex item's file copies and the ones split off: what
  /// copy detection decided and the signal that decided it, and the user's "not the same photo".
  /// </summary>
  private static IReadOnlyList<PairDecision> PairDecisions(SqliteConnection connection, IReadOnlyCollection<string> ids, IReadOnlyCollection<string> splitOffIds, IReadOnlyList<UserSplit> splits)
  {
    var decisions = new List<PairDecision>();
    var all = ids.Concat(splitOffIds).ToArray();
    if (all.Length >= 2)
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT file_copy_a_id, file_copy_b_id, outcome, signal, source, score, compared, decided_at
          FROM copy_pair_decisions
          WHERE file_copy_a_id IN (SELECT value FROM json_each($ids)) AND file_copy_b_id IN (SELECT value FROM json_each($ids))
          ORDER BY file_copy_a_id, file_copy_b_id;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(all));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        decisions.Add(new PairDecision(reader.GetString(0), reader.GetString(1), new JsonObject
        {
          ["by"] = "copy_detection",
          ["outcome"] = reader.GetString(2),
          ["signal"] = reader.GetString(3),
          ["source"] = Text(reader, 4),
          ["score"] = reader.IsDBNull(5) ? null : Math.Round(reader.GetDouble(5), 4),
          ["compared"] = reader.GetInt64(6) == 1,
          ["decidedAt"] = reader.GetString(7),
        }));
      }
    }

    foreach (var split in splits)
    {
      var (a, b) = string.CompareOrdinal(split.Own, split.Other) < 0 ? (split.Own, split.Other) : (split.Other, split.Own);
      decisions.Add(new PairDecision(a, b, new JsonObject
      {
        ["by"] = "user",
        ["outcome"] = "refused",
        ["signal"] = "user_split",
        ["reason"] = split.Reason,
        ["decidedAt"] = split.DecidedAt,
        ["changeId"] = split.ChangeId,
      }));
    }

    return decisions;
  }

  private static string? UserCanonicalChoice(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT file_copy_id FROM minnex_item_canonical_choices WHERE minnex_item_id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() as string;
  }

  private static string? ItemFileName(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT file_name FROM minnex_items WHERE id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() as string;
  }

  /// <summary>
  /// What look-alike evidence reads of minnex items: the day of the effective time (else of the time
  /// the minnex item holds), the minnex item's merged pixel size, and the sharpness of the shown revision.
  /// </summary>
  private static Dictionary<string, LookAlikeItem> LookAlikeItems(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, IItemReadings? readings)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT m.id, m.width, m.height,
               COALESCE(e.captured_at_local, m.captured_at), COALESCE(e.captured_at_precision, m.captured_at_precision)
        FROM minnex_items AS m
        LEFT JOIN effective_values AS e ON e.minnex_item_id = m.id
        WHERE m.id IN (SELECT value FROM json_each($ids)) AND m.state = 'active';
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var sharpness = readings?.Sharpness(connection, minnexItemIds) ?? new Dictionary<string, ItemSharpness>();
    var items = new Dictionary<string, LookAlikeItem>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      var area = reader.IsDBNull(1) || reader.IsDBNull(2) ? 0 : reader.GetInt64(1) * reader.GetInt64(2);
      var local = Text(reader, 3);
      var precision = Text(reader, 4);
      DateOnly? day = precision is CapturePrecision.Datetime or CapturePrecision.Date or null
              && local is { Length: >= 10 }
              && DateOnly.TryParseExact(local[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
          ? parsed
          : null;
      items[id] = new LookAlikeItem(id, day, area, sharpness.TryGetValue(id, out var reading) ? reading.Percentile : null);
    }

    return items;
  }

  /// <summary>The stored effective values of a minnex item as the views show them.</summary>
  private sealed record EffectiveRow(
      JsonObject CapturedAt,
      string TimeSource,
      string? TimeFrom,
      JsonObject? Location,
      JsonObject? Provenance,
      string? DeviceLabel,
      bool IsVideo,
      bool IsScan,
      bool HasGps,
      long ShownFileCount,
      long FormatCount,
      long SetAsideCount,
      bool ByteIdenticalCopies,
      string FusedAt);

  /// <summary>
  /// The rule that read the time of the file copy the merged time came from (for example a file name pattern), or null
  /// when the provenance names no revision for the time or that revision has no rule.
  /// </summary>
  private static string? CapturedAtRule(SqliteConnection connection, JsonObject? sources)
  {
    if (sources?["capturedAt"]?["revisionId"]?.GetValue<string>() is not { } revisionId)
    {
      return null;
    }

    try
    {
      return ItemProvenanceStore.Read(connection, revisionId)?.Document.Fields.GetValueOrDefault("captured_at")?.Source;
    }
    catch (InvalidOperationException)
    {
      return null;
    }
  }

  private static long FileCopyCount(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() is long count ? count : 0;
  }

  private static EffectiveRow? ReadEffectiveRow(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT captured_at_local, captured_at_offset, captured_at_precision, captured_at_source, captured_at_from, rough_date,
               folder_month_disagrees, subsecond, keep_date_only, latitude, longitude, location_source, location_from, location_stand_in,
               json(provenance), device_label, is_video, is_scan, has_gps, shown_file_count, format_count, set_aside_count,
               byte_identical_copies, fused_at, camera_moment
        FROM effective_values WHERE minnex_item_id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    var time = new JsonObject
    {
      ["local"] = Text(reader, 0),
      ["offsetMinutes"] = reader.IsDBNull(1) ? null : reader.GetInt64(1),
      ["precision"] = reader.GetString(2),
      ["source"] = reader.GetString(3),
      ["from"] = Text(reader, 4),
      ["roughDate"] = Text(reader, 5) is { } rough ? JsonNode.Parse(rough) : null,
      ["folderMonthDisagrees"] = Text(reader, 6),
      ["subsecond"] = Text(reader, 7),
      ["keepDateOnly"] = reader.GetInt64(8) == 1,
      ["cameraMoment"] = Text(reader, 24),
    };
    var location = reader.IsDBNull(9) || reader.IsDBNull(10)
        ? null
        : new JsonObject
        {
          ["latitude"] = reader.GetDouble(9),
          ["longitude"] = reader.GetDouble(10),
          ["source"] = Text(reader, 11),
          ["from"] = Text(reader, 12),
          ["standIn"] = reader.GetInt64(13) == 1,
        };
    return new EffectiveRow(
        time,
        reader.GetString(3),
        Text(reader, 4),
        location,
        Text(reader, 14) is { } provenance ? JsonNode.Parse(provenance)?.AsObject() : null,
        Text(reader, 15),
        reader.GetInt64(16) == 1,
        reader.GetInt64(17) == 1,
        reader.GetInt64(18) == 1,
        reader.GetInt64(19),
        reader.GetInt64(20),
        reader.GetInt64(21),
        reader.GetInt64(22) == 1,
        reader.GetString(23));
  }

  private static bool ReadEffectiveScan(SqliteConnection connection, string minnexItemId, bool? storedEffective)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT CASE
            WHEN EXISTS (SELECT 1 FROM item_scan_intent WHERE minnex_item_id = $id) THEN 1
            WHEN EXISTS (SELECT 1 FROM item_scan_rejections WHERE minnex_item_id = $id) THEN 0
            ELSE -1
        END;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    var decision = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    if (decision >= 0)
    {
      return decision == 1;
    }

    if (storedEffective is { } value)
    {
      return value;
    }

    command.CommandText = """
        SELECT EXISTS (
            SELECT 1
            FROM minnex_items AS m
            JOIN capture_profiles AS p ON p.revision_id = m.shown_revision_id
            WHERE m.id = $id AND (p.origin_kind = 'scan' OR p.source_kind = 'scan'));
        """;
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
  }

  private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

  private static string? Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
