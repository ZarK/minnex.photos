using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The Tidy queries the library's data answers today (engine contract 3.3; 10-tidy-mode 3.3 to
/// 3.15): <c>tidy.needs</c> for the Where, When and Leave out? rooms, <c>tidy.timeHints</c> for a
/// day and <c>tidy.placePlan</c> for a moment. Deferrals (<c>leaveForNow</c>) move a moment or day
/// to "Left for now" when all its photos are deferred for that room. Evidence that needs data of
/// other features (look-alikes, content types, veils, inferred places) comes through
/// <see cref="ITidyEvidence"/>; without it those parts are empty, never guessed.
/// </summary>
internal sealed class TidyQueries
{
  public const int DefaultPageSize = 10;

  /// <summary>Destination colours, in rank order, repeating after ten (10-tidy-mode 3.9).</summary>
  public static readonly string[] Colours = { "#a9761b", "#3f8a86", "#b5566a", "#4a6fa5", "#5a8a4a", "#7a6a9a", "#c0703a", "#2c8a8a", "#8a6d3b", "#6b7fa8" };

  /// <summary>How long a request waits for the first list of a room before it answers that the list is being worked out.</summary>
  private static readonly TimeSpan FirstListWait = TimeSpan.FromMilliseconds(500);

  private readonly string databasePath;
  private readonly TidyLibrary library;
  private readonly LibraryFeed? feed;
  private readonly TidyStampedValue<IReadOnlyList<TidyItem>> items;
  private readonly TidyStampedValue<TidyAround.Facts> facts;
  private readonly Dictionary<(string Room, bool CameraOnly), TidyStampedValue<RoomState>> rooms = new();

  /// <param name="feed">The library feed: its view's version says when the library changed, and its Tidy rows hold the piles of Leave out?.</param>
  public TidyQueries(string databasePath, ITidyEvidence? evidence = null, LibraryFeed? feed = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.feed = feed;
    library = new TidyLibrary(evidence);
    items = new TidyStampedValue<IReadOnlyList<TidyItem>>("the library's items", _ =>
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      return Task.FromResult(library.All(connection, CancellationToken.None));
    }, paced: false);
    facts = new TidyStampedValue<TidyAround.Facts>("what the library holds as a whole", _ =>
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      return Task.FromResult(TidyAround.Facts.Read(connection));
    }, paced: false);
  }

  public TidyLibrary Library => library;

  /// <summary>How many times the library's items were read for the rooms.</summary>
  internal int ItemReads => items.Computations;

  /// <summary>How many times what the library holds as a whole (people, homes, named places) was read.</summary>
  internal int FactReads => facts.Computations;

  /// <summary>How many times a place key was looked for at a position, over the facts read last.</summary>
  internal int PlaceKeyReads => facts.Last?.PlaceKeyReads ?? 0;

  /// <summary><c>tidy.needs</c> {room: place, time or out, show: open or later, order, offset, limit}, as the library is now.</summary>
  /// <param name="cameraOnly">
  /// Leaves out what did not come straight from a camera (screenshots, saved and scanned pictures, pictures
  /// without camera data): they often have no place or time of their own to find.
  /// </param>
  public JsonObject Needs(string room, string show = "open", string order = "newest", int offset = 0, int limit = DefaultPageSize, CancellationToken cancellationToken = default, bool cameraOnly = false) =>
      NeedsAsync(room, show, order, offset, limit, cameraOnly, fresh: true, cancellationToken).GetAwaiter().GetResult();

  /// <summary>
  /// <c>tidy.needs</c>. The Where and When rooms are worked out once per change of the library, in the
  /// background; unless <paramref name="fresh"/>, while a newer list is worked out the last one answers at
  /// once with <c>"stale": true</c>, and before a room's first list is worked out the answer says so
  /// (<c>"working": true</c>, no counts, nothing listed) after a moment at most. A page is read off the list
  /// worked out. Leave out? counts the library view's Tidy rows.
  /// </summary>
  public async Task<JsonObject> NeedsAsync(string room, string show, string order, int offset, int limit, bool cameraOnly, bool fresh, CancellationToken cancellationToken)
  {
    if (room == "out")
    {
      return OutRoom(cancellationToken);
    }

    if (room is not ("place" or "time"))
    {
      throw new ArgumentException("room must be place, time or out.", nameof(room));
    }

    TidyStamp stamp;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      stamp = TidyStamp.Read(connection, feed);
    }

    var value = RoomOf(room, cameraOnly);
    var (state, stale) = fresh ? await value.GetAsync(stamp, fresh: true, cancellationToken).ConfigureAwait(false) : value.Now(stamp);
    if (state is null)
    {
      try
      {
        (state, stale) = await value.GetAsync(stamp, fresh: false, cancellationToken).WaitAsync(FirstListWait, cancellationToken).ConfigureAwait(false);
      }
      catch (TimeoutException)
      {
        return new JsonObject { ["room"] = room, ["counts"] = null, [room == "place" ? "moments" : "days"] = new JsonArray(), ["stale"] = true, ["working"] = true };
      }
    }

    var list = state.Lists.GetValueOrDefault(ListKey(room, show, order), Array.Empty<Func<JsonNode>>());
    var answer = new JsonObject
    {
      ["room"] = room,
      ["counts"] = state.Counts.DeepClone(),
      [room == "place" ? "moments" : "days"] = new JsonArray(list.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 100)).Select(row => (JsonNode?)row()).ToArray()),
    };
    if (stale)
    {
      answer["stale"] = true;
    }

    return answer;
  }

  /// <summary>
  /// A room's list as it was worked out for one change of the library: its counts, its rows for each choice of
  /// show and order, each drawn when a page holds it, and what each card of the list shows (the plan of a moment,
  /// the time hints of a day), as JSON.
  /// </summary>
  private sealed record RoomState(JsonObject Counts, IReadOnlyDictionary<string, Func<JsonNode>[]> Lists, IReadOnlyDictionary<string, byte[]> Cards);

  private static string ListKey(string room, string show, string order) =>
      $"{show}:{(room == "time" && order != "oldest" ? "newest" : order)}";

  private TidyStampedValue<RoomState> RoomOf(string room, bool cameraOnly)
  {
    lock (rooms)
    {
      if (!rooms.TryGetValue((room, cameraOnly), out var value))
      {
        value = new TidyStampedValue<RoomState>($"the {room} room", async stamp =>
        {
          var (all, _) = await items.GetAsync(stamp, fresh: true, CancellationToken.None).ConfigureAwait(false);
          // Only the plans of the Where room read what the library holds as a whole.
          var known = room == "place" ? (await facts.GetAsync(stamp, fresh: true, CancellationToken.None).ConfigureAwait(false)).Value : null;
          using var connection = PipelineSqlite.OpenRead(databasePath);
          return known is not null ? PlaceRoom(connection, all, known, cameraOnly) : TimeRoom(connection, all, cameraOnly);
        });
        rooms[(room, cameraOnly)] = value;
      }

      return value;
    }
  }

  /// <summary>
  /// What a room's list shows on the card of a moment or a day, as the room worked it out, when that list is as new
  /// as the library is at <paramref name="stamp"/>; null otherwise, and for a card the list does not hold.
  /// </summary>
  private JsonObject? Card(TidyStamp stamp, string room, bool cameraOnly, string key)
  {
    TidyStampedValue<RoomState>? value;
    lock (rooms)
    {
      rooms.TryGetValue((room, cameraOnly), out value);
    }

    return value?.Covering(stamp) is { } state && state.Cards.TryGetValue(key, out var json) ? JsonNode.Parse(json)!.AsObject() : null;
  }

  /// <summary>
  /// What the library holds as a whole at <paramref name="stamp"/>, read once for every request of that stamp. After a
  /// read that failed, until the next try is due, a request reads it itself rather than wait for that try.
  /// </summary>
  private TidyAround.Facts FactsOf(SqliteConnection connection, TidyStamp stamp, CancellationToken cancellationToken) =>
      facts.Covering(stamp) ?? (facts.BackingOff ? TidyAround.Facts.Read(connection) : facts.GetAsync(stamp, fresh: true, cancellationToken).GetAwaiter().GetResult().Value);

  /// <summary>Straight from a camera, as far as is known: the capture origin is a camera's, or not read yet.</summary>
  private static bool FromCamera(TidyItem item) => item.OriginKind is null or "camera";

  /// <summary>
  /// Camera or unclassified photos for Tidy → When: includes <c>origin_kind = 'none'</c> alongside <c>'camera'</c>
  /// (and unread items) while keeping screenshots, social downloads, documents, scans, and maps excluded.
  /// </summary>
  private static bool FromCameraOrPlainPhoto(TidyItem item) => item.OriginKind is null or "camera" or "none";

  /// <summary>
  /// The days the library can help with, each with its time hints as JSON: a waiting photo has a suggested
  /// time, or looks like it belongs to another day. A day it has nothing to say about is not a Tidy question.
  /// The hints are read from the items in memory and one read of the look-alikes, and are the hints
  /// <see cref="TimeHints"/> reads of the library for the day: a day holds the items whose effective day it is,
  /// as in <see cref="TidyLibrary.OnDays"/>.
  /// </summary>
  private Dictionary<string, byte[]> HelpfulDays(SqliteConnection connection, IReadOnlyList<TidyItem> items, IReadOnlyCollection<string> days, bool cameraOnly)
  {
    var helpful = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    if (days.Count == 0)
    {
      return helpful;
    }

    var byDay = items.Where(item => item.Day is not null).GroupBy(item => item.Day!, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
    var byId = items.ToDictionary(item => item.MinnexItemId, StringComparer.Ordinal);
    var waiting = days.SelectMany(day => byDay.GetValueOrDefault(day, Array.Empty<TidyItem>())).Where(item => item.WaitingForTime).Select(item => item.MinnexItemId).ToArray();
    var alike = waiting.Length == 0 ? null : library.Evidence?.LookAlikes(connection, waiting);
    // The camera's numbered photos with a time, by the letters before their number.
    var numbered = items.Where(item => item.TimeKind == TidyTimeKind.Real && item.Minutes is not null && item.Day is not null && !item.Veiled)
        .Select(item => (Item: item, Number: TidyTimeEvidence.Numbered(item.FileName)))
        .Where(entry => entry.Number is not null)
        .GroupBy(entry => entry.Number!.Value.Stem, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.Select(entry => entry.Item).ToArray(), StringComparer.Ordinal);
    // Items come in the order the library holds them, as its reads give them.
    var source = new TimeSource(
        wanted => wanted.SelectMany(day => byDay.GetValueOrDefault(day, Array.Empty<TidyItem>())).OrderBy(item => item.Ordinal).ToArray(),
        ids => alike is null
            ? new Dictionary<string, IReadOnlyList<TidyLookAlike>>(StringComparer.Ordinal)
            : ids.Where(alike.ContainsKey).Distinct(StringComparer.Ordinal).ToDictionary(id => id, id => alike[id], StringComparer.Ordinal),
        ids => ids.Distinct(StringComparer.Ordinal).Where(byId.ContainsKey).Select(id => byId[id]).OrderBy(item => item.Ordinal).ToArray(),
        ids => TidyTimeEvidence.Who(connection, ids),
        (item, day) =>
        {
          if (TidyTimeEvidence.Numbered(item.FileName) is not { } own || !numbered.TryGetValue(own.Stem, out var candidates))
          {
            return Array.Empty<TidyItem>();
          }

          var (from, to) = TidyTimeEvidence.NumberWindow(day);
          return TidyTimeEvidence.NumberedNear(item, candidates.Where(other => string.CompareOrdinal(other.Day, from) >= 0 && string.CompareOrdinal(other.Day, to) < 0));
        });
    foreach (var day in days)
    {
      var hints = TimeHintsOf(day, source, cameraOnly, CancellationToken.None);
      if (hints["suggestions"]!.AsArray().Count > 0 || hints["otherDays"]!.AsArray().Count > 0)
      {
        helpful[day] = JsonSerializer.SerializeToUtf8Bytes(hints);
      }
    }

    return helpful;
  }

  private RoomState TimeRoom(SqliteConnection connection, IReadOnlyList<TidyItem> items, bool cameraOnly)
  {
    var everyWaiting = items.Where(item => item.WaitingForTime && item.Day is not null).ToArray();
    var waitingItems = everyWaiting.Where(item => !cameraOnly || FromCameraOrPlainPhoto(item)).ToArray();
    var helpful = HelpfulDays(connection, items, waitingItems.Select(item => item.Day!).Distinct(StringComparer.Ordinal).ToArray(), cameraOnly);
    var days = waitingItems.Where(item => helpful.ContainsKey(item.Day!))
        .GroupBy(item => item.Day!, StringComparer.Ordinal)
        .Select(group =>
        {
          var waiting = group.OrderBy(item => TidyLibrary.CounterOf(item.FileName)).ThenBy(item => item.MinnexItemId, StringComparer.Ordinal).ToArray();
          return (Day: group.Key, Waiting: waiting, Later: waiting.All(item => item.DeferredTime));
        })
        .ToArray();
    // The timed photos of the room's days only: the neighbours a day is drawn with.
    var timedByDay = items.Where(item => item.TimeKind == TidyTimeKind.Real && item.Day is not null && !item.Veiled && helpful.ContainsKey(item.Day))
        .GroupBy(item => item.Day!, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.OrderBy(item => item.Minutes).ThenBy(item => item.MinnexItemId, StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
    var counts = new JsonObject
    {
      ["days"] = days.Count(day => !day.Later),
      ["waiting"] = days.Where(day => !day.Later).Sum(day => day.Waiting.Length),
      ["onlyTheDate"] = days.Where(day => !day.Later).Sum(day => day.Waiting.Count(item => item.TimeKind == TidyTimeKind.DateOnly)),
      ["dateFromTheFile"] = days.Where(day => !day.Later).Sum(day => day.Waiting.Count(item => item.TimeKind == TidyTimeKind.FileDate)),
      ["leftForNowDays"] = days.Count(day => day.Later),
      ["leftForNow"] = days.Where(day => day.Later).Sum(day => day.Waiting.Length),
      // Photos that wait for a time with nothing in the library to say when: not a question Tidy asks.
      ["nothingToGoBy"] = waitingItems.Count(item => !helpful.ContainsKey(item.Day!)),
      ["notFromACamera"] = everyWaiting.Count(item => !FromCameraOrPlainPhoto(item)),
    };
    var lists = new Dictionary<string, Func<JsonNode>[]>(StringComparer.Ordinal);
    foreach (var show in new[] { "open", "later" })
    {
      var chosen = days.Where(day => day.Later == (show == "later")).ToArray();
      foreach (var order in new[] { "newest", "oldest" })
      {
        var ordered = order == "oldest" ? chosen.OrderBy(day => day.Day, StringComparer.Ordinal) : chosen.OrderByDescending(day => day.Day, StringComparer.Ordinal);
        lists[$"{show}:{order}"] = ordered.Select(day => (Func<JsonNode>)(() =>
        {
          var timed = timedByDay.GetValueOrDefault(day.Day, Array.Empty<TidyItem>());
          return new JsonObject
          {
            ["day"] = day.Day,
            ["onlyTheDate"] = Ids(day.Waiting.Where(item => item.TimeKind == TidyTimeKind.DateOnly)),
            ["dateFromTheFile"] = Ids(day.Waiting.Where(item => item.TimeKind == TidyTimeKind.FileDate)),
            ["timed"] = Ids(timed),
            ["setHere"] = Ids(timed.Where(item => item.UserExactTime)),
            ["deferred"] = Ids(day.Waiting.Where(item => item.DeferredTime)),
          };
        })).ToArray();
      }
    }

    return new RoomState(counts, lists, helpful);
  }

  /// <summary>
  /// The moments the library can help place, with how much of each it can place and the plan as JSON: a moment
  /// is a Tidy question only when its plan puts at least one photo somewhere. Computed from the items in memory
  /// and one read of the look-alikes; each plan is the plan <see cref="PlacePlan"/> reads of the library.
  /// </summary>
  private static Dictionary<string, (double Share, byte[] Plan)> HelpfulMoments(SqliteConnection connection, TidyLibrary library, TidyAround.Facts facts, IReadOnlyList<TidyItem> items, IReadOnlyList<Moment> moments, bool cameraOnly)
  {
    var byDay = items.Where(item => item.Day is not null).GroupBy(item => item.Day!, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
    var byId = items.ToDictionary(item => item.MinnexItemId, StringComparer.Ordinal);
    var unplaced = moments.SelectMany(moment => moment.Items).Select(item => item.MinnexItemId).ToArray();
    var alike = unplaced.Length == 0 ? null : library.Evidence?.LookAlikes(connection, unplaced);
    // Items come in the order the library holds them, as its reads give them: a plan reads its evidence in that order.
    var source = new PlanSource(
        days => days.SelectMany(day => byDay.GetValueOrDefault(day, Array.Empty<TidyItem>())).OrderBy(item => item.Ordinal).ToArray(),
        ids => alike is null
            ? new Dictionary<string, IReadOnlyList<TidyLookAlike>>(StringComparer.Ordinal)
            : ids.Where(alike.ContainsKey).ToDictionary(id => id, id => alike[id], StringComparer.Ordinal),
        ids => ids.Distinct(StringComparer.Ordinal).Where(byId.ContainsKey).Select(id => byId[id]).OrderBy(item => item.Ordinal).ToArray());
    source = source with { Around = new TidyAround(connection, facts, source.OnDays, source.Of) };
    var helpful = new Dictionary<string, (double, byte[])>(StringComparer.Ordinal);
    foreach (var moment in moments)
    {
      if (Plan(moment.Key, source, cameraOnly) is not { } plan)
      {
        continue;
      }

      var placed = plan["photos"]!.AsArray().Count(photo => photo!["destination"] is not null);
      if (placed > 0)
      {
        helpful[moment.Key] = ((double)placed / moment.Items.Count, JsonSerializer.SerializeToUtf8Bytes(plan));
      }
    }

    return helpful;
  }

  private RoomState PlaceRoom(SqliteConnection connection, IReadOnlyList<TidyItem> items, TidyAround.Facts facts, bool cameraOnly)
  {
    var everyUnplaced = items.Where(item => item.Unplaced).ToArray();
    var moments = Moments(everyUnplaced.Where(item => !cameraOnly || FromCamera(item))).ToArray();
    var helpful = HelpfulMoments(connection, library, facts, items, moments, cameraOnly);
    var rows = moments.Where(moment => helpful.ContainsKey(moment.Key))
        .Select(moment => (Moment: moment, Hint: helpful[moment.Key].Share, Later: moment.Items.All(item => item.DeferredPlace)))
        .ToArray();
    var open = rows.Where(row => !row.Later).ToArray();
    var counts = new JsonObject
    {
      ["moments"] = open.Length,
      ["photos"] = open.Sum(row => row.Moment.Items.Count),
      ["leftForNowMoments"] = rows.Length - open.Length,
      ["leftForNow"] = rows.Where(row => row.Later).Sum(row => row.Moment.Items.Count),
      // Photos without a place that nothing in the library speaks for: not a question Tidy asks.
      ["nothingToGoBy"] = moments.Where(moment => !helpful.ContainsKey(moment.Key)).Sum(moment => moment.Items.Count),
      ["notFromACamera"] = everyUnplaced.Count(item => !FromCamera(item)),
    };
    var lists = new Dictionary<string, Func<JsonNode>[]>(StringComparer.Ordinal);
    foreach (var show in new[] { "open", "later" })
    {
      var chosen = rows.Where(row => row.Later == (show == "later")).ToArray();
      foreach (var order in new[] { "newest", "oldest", "easiest" })
      {
        var ordered = order switch
        {
          "oldest" => chosen.OrderBy(row => row.Moment.Day, StringComparer.Ordinal).ThenBy(row => row.Moment.From ?? double.MaxValue),
          "easiest" => chosen.OrderByDescending(row => row.Hint).ThenByDescending(row => row.Moment.Items.Count).ThenByDescending(row => row.Moment.Day, StringComparer.Ordinal),
          _ => chosen.OrderByDescending(row => row.Moment.Day, StringComparer.Ordinal).ThenBy(row => row.Moment.From ?? double.MaxValue),
        };
        lists[$"{show}:{order}"] = ordered.Select(row => (Func<JsonNode>)(() => new JsonObject
        {
          ["momentKey"] = row.Moment.Key,
          ["day"] = row.Moment.Day,
          ["hours"] = row.Moment.From is null ? null : new JsonObject { ["from"] = Clock(row.Moment.From.Value), ["to"] = Clock(row.Moment.To!.Value) },
          ["minnexItemIds"] = Ids(row.Moment.Items),
          ["hint"] = Math.Round(row.Hint, 3),
          ["deferred"] = Ids(row.Moment.Items.Where(item => item.DeferredPlace)),
        })).ToArray();
      }
    }

    return new RoomState(counts, lists, helpful.ToDictionary(pair => pair.Key, pair => pair.Value.Plan, StringComparer.Ordinal));
  }

  /// <summary>Minimum active items required for a social app to get its own row in Clutter.</summary>
  public const int SocialAppBreakoutThreshold = 10;

  /// <summary>The fixed piles of Clutter: the response key, and the Tidy facet leaf that holds them.</summary>
  private static readonly (string Key, string Leaf)[] OutPiles =
  {
    ("screenshots", "screenshots"), ("documents", "documents"), ("smallerCopies", "smaller"), ("stayThroughACopy", "mixed"), ("cameBack", "returned"), ("blurred", "blurred"),
  };

  /// <summary>
  /// Clutter: non-camera images, per-app social media saves, and redundant shots counted from the
  /// library view's Tidy rows (neither veiled nor left out), each with its first ten photos, how many
  /// photos are in any clutter pile, and how many are hidden from the default library view. Without a
  /// library view the piles are empty; while the view is still being built they are empty and marked stale.
  /// </summary>
  private JsonObject OutRoom(CancellationToken cancellationToken)
  {
    var piles = new JsonObject();
    if (feed is null || !feed.Ready.IsCompletedSuccessfully)
    {
      foreach (var (key, _) in OutPiles)
      {
        piles[key] = new JsonObject { ["count"] = 0, ["minnexItemIds"] = new JsonArray() };
      }

      var empty = new JsonObject
      {
        ["room"] = "out",
        ["piles"] = piles,
        ["socialApps"] = new JsonArray(),
        ["otherSocial"] = new JsonObject
        {
          ["count"] = 0,
          ["nodes"] = new JsonArray(),
          ["apps"] = new JsonArray(),
          ["minnexItemIds"] = new JsonArray(),
        },
        ["total"] = 0,
        ["leftOut"] = 0,
      };
      if (feed is not null)
      {
        empty["stale"] = true;
      }

      return empty;
    }

    var index = feed.View.Index;
    var engine = new LibraryQueryEngine(index);
    var outGroup = $"{TidyFacetSource.Key}:out";
    var counts = engine.Count(
        LibraryQuery.Library,
        new[]
        {
          new FacetCountRequest(TidyFacetSource.Key, new[] { outGroup, TidyFacetSource.SocialGroupId }),
          new FacetCountRequest(ExportFacetSource.DimensionKey, Nodes: new[] { ExportFacetSource.LeftOutId }),
        },
        cancellationToken);
    var tidyNodes = counts.GetValueOrDefault(TidyFacetSource.Key)?.Nodes ?? new Dictionary<string, int>();
    var firsts = new Dictionary<string, int[]>(StringComparer.Ordinal);
    foreach (var (key, leaf) in OutPiles)
    {
      var node = TidyFacetSource.NodeId("out", leaf);
      firsts[key] = tidyNodes.GetValueOrDefault(node) == 0
          ? Array.Empty<int>()
          : engine.ResultSet(LibraryQuery.Library.WithSelection(TidyFacetSource.Key, FacetSelection.Of(new[] { node })), cancellationToken).ToArray().Take(10).ToArray();
    }

    var promotedApps = new List<(string Slug, string App, string Node, int Count)>();
    var otherSocialApps = new List<(string Slug, string App, int Count)>();
    var otherSocialNodes = new List<string>();
    var tidyDimension = index.DimensionOf(TidyFacetSource.Key);
    if (tidyDimension is not null && tidyDimension.TryGetHandle(TidyFacetSource.SocialGroupId, out var socialHandle))
    {
      var prefix = $"{TidyFacetSource.SocialGroupId}:";
      foreach (var childHandle in tidyDimension.Nodes[socialHandle].Children)
      {
        var child = tidyDimension.Nodes[childHandle];
        var count = tidyNodes.GetValueOrDefault(child.Id);
        if (count <= 0)
        {
          continue;
        }

        if (child.Id == TidyFacetSource.SocialOtherId)
        {
          otherSocialNodes.Add(child.Id);
          continue;
        }

        var slug = child.Id.StartsWith(prefix, StringComparison.Ordinal) ? child.Id[prefix.Length..] : TidyFacetSource.SocialAppSlug(child.Label);
        if (count >= SocialAppBreakoutThreshold)
        {
          promotedApps.Add((slug, child.Label, child.Id, count));
        }
        else
        {
          otherSocialNodes.Add(child.Id);
          otherSocialApps.Add((slug, child.Label, count));
        }
      }
    }

    promotedApps.Sort((a, b) =>
    {
      var byCount = b.Count.CompareTo(a.Count);
      return byCount != 0 ? byCount : StringComparer.OrdinalIgnoreCase.Compare(a.App, b.App);
    });
    otherSocialApps.Sort((a, b) =>
    {
      var byCount = b.Count.CompareTo(a.Count);
      return byCount != 0 ? byCount : StringComparer.OrdinalIgnoreCase.Compare(a.App, b.App);
    });

    var socialFirsts = new Dictionary<string, int[]>(StringComparer.Ordinal);
    foreach (var app in promotedApps)
    {
      socialFirsts[app.Node] = engine.ResultSet(
          LibraryQuery.Library.WithSelection(TidyFacetSource.Key, FacetSelection.Of(new[] { app.Node })),
          cancellationToken).ToArray().Take(10).ToArray();
    }

    int[] otherSocialOrdinals;
    int otherSocialCount;
    if (otherSocialNodes.Count > 0)
    {
      var otherSet = engine.ResultSet(
          LibraryQuery.Library.WithSelection(TidyFacetSource.Key, FacetSelection.Of(otherSocialNodes)),
          cancellationToken).ToArray();
      otherSocialCount = otherSet.Length;
      otherSocialOrdinals = otherSet.Take(10).ToArray();
    }
    else
    {
      otherSocialCount = 0;
      otherSocialOrdinals = Array.Empty<int>();
    }

    Dictionary<long, string> ids;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      var neededOrdinals = firsts.Values
          .Concat(socialFirsts.Values)
          .Append(otherSocialOrdinals)
          .SelectMany(ordinals => ordinals)
          .Select(ordinal => (long)ordinal)
          .Distinct();
      ids = SimilarItemsStore.IdsOfOrdinals(connection, neededOrdinals);
    }

    foreach (var (key, leaf) in OutPiles)
    {
      piles[key] = new JsonObject
      {
        ["count"] = tidyNodes.GetValueOrDefault(TidyFacetSource.NodeId("out", leaf)),
        ["minnexItemIds"] = new JsonArray(firsts[key].Where(ordinal => ids.ContainsKey(ordinal)).Select(ordinal => (JsonNode?)ids[ordinal]).ToArray()),
      };
    }

    var socialAppsJson = new JsonArray();
    foreach (var app in promotedApps)
    {
      socialAppsJson.Add(new JsonObject
      {
        ["slug"] = app.Slug,
        ["app"] = app.App,
        ["node"] = app.Node,
        ["count"] = app.Count,
        ["minnexItemIds"] = new JsonArray(socialFirsts[app.Node].Where(ordinal => ids.ContainsKey(ordinal)).Select(ordinal => (JsonNode?)ids[ordinal]).ToArray()),
      });
    }

    var otherAppsJson = new JsonArray();
    foreach (var app in otherSocialApps)
    {
      otherAppsJson.Add(new JsonObject
      {
        ["slug"] = app.Slug,
        ["app"] = app.App,
        ["count"] = app.Count,
      });
    }

    return new JsonObject
    {
      ["room"] = "out",
      ["piles"] = piles,
      ["socialApps"] = socialAppsJson,
      ["otherSocial"] = new JsonObject
      {
        ["count"] = otherSocialCount,
        ["nodes"] = new JsonArray(otherSocialNodes.Select(node => (JsonNode?)node).ToArray()),
        ["apps"] = otherAppsJson,
        ["minnexItemIds"] = new JsonArray(otherSocialOrdinals.Where(ordinal => ids.ContainsKey(ordinal)).Select(ordinal => (JsonNode?)ids[ordinal]).ToArray()),
      },
      ["total"] = tidyNodes.GetValueOrDefault(outGroup),
      ["leftOut"] = counts.GetValueOrDefault(ExportFacetSource.DimensionKey)?.Nodes.GetValueOrDefault(ExportFacetSource.LeftOutId) ?? 0,
    };
  }

  /// <summary>
  /// Smaller copies (a look-alike of 0.97 or more with at least twice the pixels) and blurred ones
  /// (sharpness percentile 8 or less, with a same-day look-alike of 0.9 or more at 50 or more), each
  /// with the look-alike that makes it one. Veiled look-alikes are never evidence (10-tidy-mode 3.15).
  /// </summary>
  public static (Dictionary<TidyItem, string> Smaller, Dictionary<TidyItem, string> Blurred) CopyPiles(
      IReadOnlyList<TidyItem> candidates,
      IReadOnlyDictionary<string, IReadOnlyList<TidyLookAlike>> lookAlikes,
      IReadOnlyDictionary<string, TidyItem> byId)
  {
    var smaller = new Dictionary<TidyItem, string>();
    var blurred = new Dictionary<TidyItem, string>();
    foreach (var item in candidates)
    {
      foreach (var like in lookAlikes.GetValueOrDefault(item.MinnexItemId, Array.Empty<TidyLookAlike>()))
      {
        if (!byId.TryGetValue(like.MinnexItemId, out var other) || other.Veiled)
        {
          continue;
        }

        if (!smaller.ContainsKey(item) && like.Similarity >= 0.97 && item.Pixels is > 0 && other.Pixels >= 2 * item.Pixels)
        {
          smaller[item] = other.MinnexItemId;
        }

        if (!blurred.ContainsKey(item)
            && item.Day is not null && item.SharpnessPercentile <= 8
            && like.Similarity >= 0.9 && other.Day == item.Day && other.SharpnessPercentile >= 50)
        {
          blurred[item] = other.MinnexItemId;
        }
      }
    }

    return (smaller, blurred);
  }

  /// <summary>How fast the weight of a photo taken before or after falls with the minutes between: 30 minutes apart keeps a third.</summary>
  public const double TimeNeighbourMinutes = 30;

  /// <summary>The most minutes apart a photo taken before or after is still said to be "minutes before or after".</summary>
  public const double TimeNeighbourReach = 45;

  /// <summary>
  /// What the time hints of a day read of the library: the items of days, the look-alikes of items, items by
  /// id, who is in photos, and the camera's numbered photos around a photo on a day.
  /// </summary>
  private sealed record TimeSource(
      Func<IReadOnlyCollection<string>, IReadOnlyList<TidyItem>> OnDays,
      Func<IReadOnlyCollection<string>, IReadOnlyDictionary<string, IReadOnlyList<TidyLookAlike>>> LookAlikes,
      Func<IReadOnlyCollection<string>, IReadOnlyList<TidyItem>> Of,
      Func<IReadOnlyCollection<string>, IReadOnlyDictionary<string, HashSet<string>>> Who,
      Func<TidyItem, string, IReadOnlyList<TidyItem>> NumberedAround);

  /// <summary>
  /// <c>tidy.timeHints</c> {day}: for each photo of the day that waits for a time, the time the
  /// evidence agrees on and why (10-tidy-mode 3.12.2, 3.12.5). The evidence: the photos it looks like
  /// (votes weighted by similarity, joined within 3 minutes), a date and time in the name it had,
  /// its number among the camera's files that day, the photos taken at the same place and the photos
  /// with the same people. Suggestions 20 minutes or less apart are one group. A photo whose evidence
  /// points at another day (its name, its look-alikes when it is dated by the file, the same place
  /// within two weeks) is offered that day instead. Every photo is read once, and the camera's numbered
  /// photos once for all the photos whose names have the same letters before their number. While the When
  /// room's list is as new as the library, a day it lists is answered from what the list worked out.
  /// </summary>
  public JsonObject TimeHints(string day, CancellationToken cancellationToken = default, bool cameraOnly = false)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (Card(TidyStamp.Read(connection, feed), "time", cameraOnly, day) is { } listed)
    {
      return listed;
    }

    var read = new Dictionary<string, TidyItem>(StringComparer.Ordinal);
    var absent = new HashSet<string>(StringComparer.Ordinal);
    IReadOnlyList<TidyItem> Of(IReadOnlyCollection<string> ids)
    {
      var missing = ids.Where(id => !read.ContainsKey(id) && !absent.Contains(id)).Distinct(StringComparer.Ordinal).ToArray();
      foreach (var item in library.Of(connection, missing, cancellationToken))
      {
        read[item.MinnexItemId] = item;
      }

      absent.UnionWith(missing.Where(id => !read.ContainsKey(id)));
      return ids.Distinct(StringComparer.Ordinal).Where(read.ContainsKey).Select(id => read[id]).OrderBy(item => item.Ordinal).ToArray();
    }

    var numbered = new Dictionary<string, IReadOnlyList<(string MinnexItemId, long Number)>>(StringComparer.Ordinal);
    var source = new TimeSource(
        days =>
        {
          var found = library.OnDays(connection, days, cancellationToken);
          foreach (var item in found)
          {
            read[item.MinnexItemId] = item;
          }

          return found;
        },
        ids => library.Evidence?.LookAlikes(connection, ids) ?? new Dictionary<string, IReadOnlyList<TidyLookAlike>>(StringComparer.Ordinal),
        Of,
        ids => TidyTimeEvidence.Who(connection, ids),
        (item, onDay) =>
        {
          if (TidyTimeEvidence.Numbered(item.FileName) is not { } own)
          {
            return Array.Empty<TidyItem>();
          }

          var (from, to) = TidyTimeEvidence.NumberWindow(onDay);
          if (!numbered.TryGetValue(own.Stem, out var candidates))
          {
            candidates = TidyTimeEvidence.NumberedIds(connection, own.Stem, onDay, library.Evidence?.CopyTimedOn(connection, TidyTimeEvidence.DaysOf(from, to)) ?? []);
            numbered[own.Stem] = candidates;
          }

          var near = candidates.Where(candidate => Math.Abs(candidate.Number - own.Number) <= TidyTimeEvidence.NumberReach).Select(candidate => candidate.MinnexItemId).ToArray();
          return TidyTimeEvidence.NumberedNear(item, Of(near).Where(other => string.CompareOrdinal(other.Day, from) >= 0 && string.CompareOrdinal(other.Day, to) < 0));
        });
    return TimeHintsOf(day, source, cameraOnly, cancellationToken);
  }

  private static JsonObject TimeHintsOf(string day, TimeSource source, bool cameraOnly, CancellationToken cancellationToken)
  {
    var dayItems = source.OnDays(new[] { day });
    var waiting = dayItems.Where(item => item.WaitingForTime && (!cameraOnly || FromCameraOrPlainPhoto(item))).ToArray();
    var timed = dayItems.Where(item => item.TimeKind == TidyTimeKind.Real && item.Minutes is not null && !item.Veiled).ToArray();
    var suggestions = new List<(TidyItem Item, double Minute, double Weight, IReadOnlyList<TidyTimeVote> Votes)>();
    var elsewhere = new List<(TidyItem Item, string Day, double? Minute, IReadOnlyList<TidyTimeVote> Votes)>();
    if (waiting.Length > 0)
    {
      var lookAlikes = source.LookAlikes(waiting.Select(item => item.MinnexItemId).ToArray());
      var others = source.Of(lookAlikes.Values.SelectMany(list => list).Select(like => like.MinnexItemId).Distinct(StringComparer.Ordinal).ToArray())
          .ToDictionary(item => item.MinnexItemId, StringComparer.Ordinal);
      var who = source.Who(dayItems.Select(item => item.MinnexItemId).ToArray());
      IReadOnlyList<TidyItem> around = Array.Empty<TidyItem>();
      if (waiting.Any(item => item.HasSpot))
      {
        var date = DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var days = Enumerable.Range(-TidyTimeEvidence.PlaceDaysAround, (2 * TidyTimeEvidence.PlaceDaysAround) + 1).Where(offset => offset != 0)
            .Select(offset => date.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
        around = source.OnDays(days)
            .Where(item => item.TimeKind == TidyTimeKind.Real && item.Minutes is not null && !item.Veiled && item.HasSpot).ToArray();
      }

      foreach (var item in waiting)
      {
        cancellationToken.ThrowIfCancellationRequested();
        var votes = new List<TidyTimeVote>();

        // The photos it looks like: on the day itself, and for a photo dated by the file, on other days.
        var alike = new List<(double First, string Source, double Weight)>();
        foreach (var like in lookAlikes.GetValueOrDefault(item.MinnexItemId, Array.Empty<TidyLookAlike>()))
        {
          if (like.Similarity < 0.85 || !others.TryGetValue(like.MinnexItemId, out var other) || other.Veiled || other.TimeKind != TidyTimeKind.Real)
          {
            continue;
          }

          if (other.Day == day)
          {
            var index = alike.FindIndex(group => Math.Abs(group.First - other.Minutes!.Value) <= 3);
            if (index < 0)
            {
              alike.Add((other.Minutes!.Value, other.MinnexItemId, like.Similarity));
            }
            else
            {
              alike[index] = alike[index] with { Weight = alike[index].Weight + like.Similarity };
            }
          }
          else if (item.TimeKind == TidyTimeKind.FileDate && like.Similarity >= 0.9 && other.TimeFrom != "file_date" && other.Day is { } otherDay)
          {
            votes.Add(new TidyTimeVote(otherDay, other.Minutes, "like", like.Similarity, new[] { other.MinnexItemId }));
          }
        }

        votes.AddRange(alike.Select(group => new TidyTimeVote(day, group.First, "like", group.Weight, new[] { group.Source })));

        // A date and time in the name it had.
        if (TidyTimeEvidence.InName(item.FileName) is { } name && (name.Day != day || name.Minute is not null))
        {
          votes.Add(new TidyTimeVote(name.Day, name.Minute, "name", 1.0, Array.Empty<string>(), name.Text));
        }

        // Its number among the camera's files, the photos taken at the same place, the photos with the same people.
        if (TidyTimeEvidence.ByNumber(item, source.NumberedAround(item, day)) is { } byNumber)
        {
          votes.Add(byNumber);
        }

        if (TidyTimeEvidence.FromShared("place", day, TidyTimeEvidence.AtSamePlace(item, timed), 0.5) is { } byPlace)
        {
          votes.Add(byPlace);
        }

        if (who.TryGetValue(item.MinnexItemId, out var people)
            && TidyTimeEvidence.FromShared("people", day, timed.Where(other => who.TryGetValue(other.MinnexItemId, out var theirs) && theirs.Overlaps(people)), 0.35) is { } byPeople)
        {
          votes.Add(byPeople);
        }

        if (TidyTimeEvidence.Agreed(votes.Where(vote => vote.Day == day).ToArray()) is { } agreed)
        {
          suggestions.Add((item, agreed.Minute, agreed.Weight, agreed.Votes));
          continue;
        }

        // Nothing on the day itself says when: the same place on the days around may.
        var samePlace = TidyTimeEvidence.AtSamePlace(item, around).GroupBy(other => other.Day!, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal).FirstOrDefault();
        if (samePlace is not null && TidyTimeEvidence.FromShared("place", samePlace.Key, samePlace, 0.5) is { } nearby)
        {
          votes.Add(nearby);
        }

        var best = votes.Where(vote => vote.Day != day).GroupBy(vote => vote.Day, StringComparer.Ordinal)
            .OrderByDescending(group => group.Sum(vote => vote.Weight)).ThenBy(group => group.Key, StringComparer.Ordinal).FirstOrDefault();
        // A date-only file name alone says too little to move a photo; another day it names is offered when the file
        // name carries an actual non-stand-in HH:MM:SS timestamp or when other evidence agrees on that day.
        if (best is not null && best.Any(vote => vote.Kind != "name" || vote.Minute is not null))
        {
          var there = best.ToArray();
          elsewhere.Add((item, best.Key, TidyTimeEvidence.Agreed(there)?.Minute, there));
        }
      }
    }

    static JsonArray Reasons(IEnumerable<TidyTimeVote> votes) => new(votes
        .GroupBy(vote => vote.Kind, StringComparer.Ordinal)
        .OrderByDescending(group => group.Sum(vote => vote.Weight))
        .Select(group => (JsonNode?)new JsonObject
        {
          ["kind"] = group.Key,
          ["minnexItemIds"] = new JsonArray(group.SelectMany(vote => vote.Evidence).Distinct(StringComparer.Ordinal).Select(id => (JsonNode?)id).ToArray()),
          ["text"] = group.Select(vote => vote.Text).FirstOrDefault(text => text is not null),
        }).ToArray());

    var ordered = suggestions.OrderBy(entry => entry.Minute).ThenBy(entry => entry.Item.MinnexItemId, StringComparer.Ordinal).ToArray();
    var bands = new List<List<(TidyItem Item, double Minute, double Weight, IReadOnlyList<TidyTimeVote> Votes)>>();
    foreach (var entry in ordered)
    {
      if (bands.Count > 0 && entry.Minute - bands[^1][^1].Minute <= 20)
      {
        bands[^1].Add(entry);
      }
      else
      {
        bands.Add(new List<(TidyItem, double, double, IReadOnlyList<TidyTimeVote>)> { entry });
      }
    }

    return new JsonObject
    {
      ["day"] = day,
      ["waiting"] = Ids(waiting),
      ["suggestions"] = new JsonArray(ordered.Select(entry => (JsonNode?)new JsonObject
      {
        ["minnexItemId"] = entry.Item.MinnexItemId,
        ["at"] = $"{day}T{Clock(entry.Minute, seconds: true)}",
        ["sourceMinnexItemId"] = entry.Votes.Where(vote => vote.Kind == "like").OrderByDescending(vote => vote.Weight).Select(vote => vote.Evidence[0]).FirstOrDefault(),
        ["weight"] = Math.Round(entry.Weight, 3),
        ["reasons"] = Reasons(entry.Votes),
      }).ToArray()),
      ["groups"] = new JsonArray(bands.Select((band, index) =>
      {
        var minutes = band.Select(entry => entry.Minute).OrderBy(minute => minute).ToArray();
        return (JsonNode?)new JsonObject
        {
          ["at"] = Clock(minutes[minutes.Length / 2]),
          ["colour"] = Colours[index % Colours.Length],
          ["minnexItemIds"] = Ids(band.Select(entry => entry.Item)),
          ["reasons"] = Reasons(band.SelectMany(entry => entry.Votes)),
        };
      }).ToArray()),
      ["otherDays"] = new JsonArray(elsewhere
          .GroupBy(entry => entry.Day, StringComparer.Ordinal)
          .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
          .Take(3)
          .Select(group => (JsonNode?)new JsonObject
          {
            ["day"] = group.Key,
            ["minnexItemIds"] = new JsonArray(group.Select(entry => entry.Item.MinnexItemId).Order(StringComparer.Ordinal).Select(id => (JsonNode?)id).ToArray()),
            ["evidence"] = new JsonArray(group.SelectMany(entry => entry.Votes).SelectMany(vote => vote.Evidence).Distinct(StringComparer.Ordinal).Select(id => (JsonNode?)id).ToArray()),
            ["reasons"] = Reasons(group.SelectMany(entry => entry.Votes)),
            ["at"] = new JsonObject(group.Where(entry => entry.Minute is not null)
                .Select(entry => KeyValuePair.Create(entry.Item.MinnexItemId, (JsonNode?)$"{group.Key}T{Clock(entry.Minute!.Value, seconds: true)}"))),
          }).ToArray()),
    };
  }

  /// <summary>
  /// <c>tidy.placePlan</c> {momentKey}: where each photo of a moment goes and why (10-tidy-mode
  /// 3.6 to 3.9), from the places of the photos close in time and of their look-alikes, with the
  /// moment's candidates from the same day, the days around and the look-alikes as the fallback.
  /// Returns null when the moment no longer exists (its photos were placed). While the Where room's list is
  /// as new as the library, a moment it lists is answered from what the list worked out.
  /// </summary>
  public JsonObject? PlacePlan(string momentKey, CancellationToken cancellationToken = default, bool cameraOnly = false)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var stamp = TidyStamp.Read(connection, feed);
    if (Card(stamp, "place", cameraOnly, momentKey) is { } listed)
    {
      return listed;
    }

    var source = new PlanSource(
        days => library.OnDays(connection, days, cancellationToken),
        ids => library.Evidence?.LookAlikes(connection, ids) ?? new Dictionary<string, IReadOnlyList<TidyLookAlike>>(StringComparer.Ordinal),
        ids => library.Of(connection, ids, cancellationToken));
    source = source with { Around = new TidyAround(connection, FactsOf(connection, stamp, cancellationToken), source.OnDays, source.Of) };
    return Plan(momentKey, source, cameraOnly);
  }

  /// <summary>What a plan reads of the library: the items of days, the look-alikes of items, and items by id.</summary>
  private sealed record PlanSource(
      Func<IReadOnlyCollection<string>, IReadOnlyList<TidyItem>> OnDays,
      Func<IReadOnlyCollection<string>, IReadOnlyDictionary<string, IReadOnlyList<TidyLookAlike>>> LookAlikes,
      Func<IReadOnlyCollection<string>, IReadOnlyList<TidyItem>> Of,
      TidyAround? Around = null);

  /// <summary>A candidate answers for the photos with no answer of their own when it scores at least this and leads the next by <see cref="ClearLead"/>.</summary>
  private const double ClearScore = 0.6;

  private const double ClearLead = 2;

  /// <summary>In how many dimensions (time, look, people, location history, file name) photos must be near a place before Tidy suggests it.</summary>
  public const int NearDimensions = 2;

  private static JsonObject? Plan(string momentKey, PlanSource source, bool cameraOnly)
  {
    var hash = momentKey.IndexOf('#');
    if (hash != 10 || !DateOnly.TryParseExact(momentKey[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
    {
      throw new ArgumentException("A moment key is <day>#<first minnex item id> or <day>#u.", nameof(momentKey));
    }

    var day = momentKey[..10];
    var around = source.OnDays(DaysAroundOf(date));
    var moment = Moments(around.Where(item => item.Unplaced && item.Day == day && (!cameraOnly || FromCamera(item)))).FirstOrDefault(candidate => candidate.Key == momentKey);
    return moment is null ? null : PlanOf(moment, around, source, picked: false);
  }

  private static string[] DaysAroundOf(DateOnly date) =>
      Enumerable.Range(-DaysAround, 2 * DaysAround + 1).Select(offset => date.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();

  /// <summary>
  /// <c>tidy.placePlan</c> {minnexItemIds}: the plan for photos the user chose anywhere (the photo view,
  /// photos chosen in the Library), around the day most of them were taken. A chosen photo that has a
  /// place stays where it is unless the user moves it. Null when none of them exists.
  /// </summary>
  public JsonObject? PlacePlanFor(IReadOnlyCollection<string> minnexItemIds, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var source = new PlanSource(
        days => library.OnDays(connection, days, cancellationToken),
        ids => library.Evidence?.LookAlikes(connection, ids) ?? new Dictionary<string, IReadOnlyList<TidyLookAlike>>(StringComparer.Ordinal),
        ids => library.Of(connection, ids, cancellationToken));
    source = source with { Around = new TidyAround(connection, FactsOf(connection, TidyStamp.Read(connection, feed), cancellationToken), source.OnDays, source.Of) };
    var items = source.Of(minnexItemIds.Distinct(StringComparer.Ordinal).ToArray())
        .OrderBy(item => item.LocalTime ?? item.Day ?? "9", StringComparer.Ordinal).ThenBy(item => item.MinnexItemId, StringComparer.Ordinal)
        .ToArray();
    if (items.Length == 0)
    {
      return null;
    }

    var day = items.Where(item => item.Day is not null).GroupBy(item => item.Day!, StringComparer.Ordinal)
        .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
        .Select(group => group.Key).FirstOrDefault();
    if (day is null)
    {
      // No day at all: nothing around them can speak; they are sorted by hand.
      return PlanOf(new Moment("picked", NoDay, null, null, items), [], source, picked: true);
    }

    var timed = items.Where(item => item.Day == day && item.Minutes is not null).Select(item => item.Minutes!.Value).ToArray();
    var moment = new Moment("picked", day, timed.Length > 0 ? timed.Min() : null, timed.Length > 0 ? timed.Max() : null, items);
    var chosen = items.Select(item => item.MinnexItemId).ToHashSet(StringComparer.Ordinal);
    var around = source.OnDays(DaysAroundOf(DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture)))
        .Where(item => !chosen.Contains(item.MinnexItemId)).ToArray();
    return PlanOf(moment, around, source, picked: true);
  }

  /// <summary>
  /// <c>tidy.captureTimes</c> {minnexItemIds}: the capture time each photo shows now, as its listing shows it
  /// (the effective time, else the merged one), with its precision, in one read. A photo that does not
  /// exist is left out.
  /// </summary>
  public JsonObject CaptureTimes(IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT m.id,
               CASE WHEN ev.minnex_item_id IS NULL THEN m.captured_at ELSE ev.captured_at_local END,
               CASE WHEN ev.minnex_item_id IS NULL THEN m.captured_at_precision ELSE ev.captured_at_precision END
        FROM json_each($ids) AS wanted
        JOIN minnex_items AS m ON m.id = wanted.value
        LEFT JOIN effective_values AS ev ON ev.minnex_item_id = m.id
        ORDER BY wanted.key;
        """;
    command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var times = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      times.Add(new JsonObject
      {
        ["minnexItemId"] = reader.GetString(0),
        ["local"] = reader.IsDBNull(1) ? null : reader.GetString(1),
        ["precision"] = reader.IsDBNull(2) ? "unknown" : reader.GetString(2),
      });
    }

    return new JsonObject { ["times"] = times };
  }

  /// <summary>The day of a plan for photos that have no day at all.</summary>
  private const string NoDay = "0001-01-01";

  private static JsonObject PlanOf(Moment moment, IReadOnlyList<TidyItem> around, PlanSource source, bool picked)
  {
    var momentKey = moment.Key;
    var day = moment.Day;
    var date = DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    var placed = around.Where(item => item.HasSpot && !item.Veiled).ToArray();
    var placedToday = placed.Where(item => item.Day == day).ToArray();
    var lookAlikes = source.LookAlikes(moment.Items.Select(item => item.MinnexItemId).ToArray());
    var others = source.Of(lookAlikes.Values.SelectMany(list => list).Select(like => like.MinnexItemId).Distinct(StringComparer.Ordinal).ToArray())
        .ToDictionary(item => item.MinnexItemId, StringComparer.Ordinal);
    var likeItems = others.Values.Where(item => item.HasSpot && !item.Veiled).ToDictionary(item => item.MinnexItemId, StringComparer.Ordinal);
    var clock = ClockTrust(moment, lookAlikes, others);
    var sample = placed.OrderBy(item => item.Ordinal).Take(60).ToArray();
    bool Plausible(TidyItem spot) => sample.Length == 0 || sample.Any(point => TidyGeo.Kilometres(point.SpotLatitude!.Value, point.SpotLongitude!.Value, spot.SpotLatitude!.Value, spot.SpotLongitude!.Value) <= 100);

    // Steps 1, 2 and 4: each photo's own evidence per place key, each kind at its highest, capped at 1.6. Photos
    // without any day have no days around to read.
    var dated = day != NoDay;
    var candidates = dated ? Candidates(moment, placed, day, lookAlikes, likeItems, Plausible, source.Around?.For(moment) ?? []) : [];
    if (dated && candidates.Count == 0)
    {
      // Nothing in the week around and no look-alike: where most photos of the weeks around were taken.
      var weeks = Enumerable.Range(-WeeksAround, 2 * WeeksAround + 1).Where(offset => Math.Abs(offset) > DaysAround)
          .Select(offset => date.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
      var wide = source.OnDays(weeks).Where(item => item.HasSpot && !item.Veiled).ToArray();
      if (Usual(wide, date) is { } usual)
      {
        candidates = new[] { usual };
        placed = placed.Concat(wide).ToArray();
      }
    }
    var own = new Dictionary<string, (string Key, string Reason)>(StringComparer.Ordinal);
    var evidenceIds = new Dictionary<(string Key, string Kind), List<string>>();
    var timedToday = placedToday.Where(item => item.TimeKind == TidyTimeKind.Real).OrderBy(item => item.Minutes).ToArray();
    foreach (var item in moment.Items)
    {
      var weights = new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal);
      void Add(string key, string kind, double weight, string evidenceId)
      {
        if (!weights.TryGetValue(key, out var kinds))
        {
          kinds = new Dictionary<string, double>(StringComparer.Ordinal);
          weights[key] = kinds;
        }

        kinds[kind] = Math.Max(kinds.GetValueOrDefault(kind), weight);
        if (!evidenceIds.TryGetValue((key, kind), out var list))
        {
          list = new List<string>();
          evidenceIds[(key, kind)] = list;
        }

        if (list.Count < 40 && !list.Contains(evidenceId, StringComparer.Ordinal))
        {
          list.Add(evidenceId);
        }
      }

      if (picked && item.PlaceKey is { } now)
      {
        Add(now, "now", 2, item.MinnexItemId);
      }

      if (item.Minutes is { } minute && clock.Reliable && !clock.Untrusted.Contains(item.MinnexItemId))
      {
        var before = timedToday.LastOrDefault(other => other.Minutes <= minute && minute - other.Minutes <= 360);
        var after = timedToday.FirstOrDefault(other => other.Minutes >= minute && other.Minutes - minute <= 360 && other != before);
        var shared = before?.PlaceKey is { } beforeKey && beforeKey == after?.PlaceKey ? 0.2 : 0;
        foreach (var neighbour in new[] { before, after })
        {
          // "Minutes before or after" is meant: a photo further apart is not evidence of this kind at all.
          if (neighbour?.PlaceKey is { } key && Math.Abs(minute - neighbour.Minutes!.Value) <= TimeNeighbourReach)
          {
            Add(key, "time", 0.9 * Math.Exp(-Math.Abs(minute - neighbour.Minutes!.Value) / TimeNeighbourMinutes) + shared, neighbour.MinnexItemId);
          }
        }
      }

      foreach (var like in lookAlikes.GetValueOrDefault(item.MinnexItemId, Array.Empty<TidyLookAlike>()))
      {
        var weight = like.Similarity >= 0.92 ? 0.8 : like.Similarity >= 0.88 ? 0.55 : like.Similarity >= 0.85 ? 0.35 : 0;
        if (weight > 0 && likeItems.TryGetValue(like.MinnexItemId, out var other) && other.PlaceKey is { } key && Plausible(other))
        {
          Add(key, "like", weight, other.MinnexItemId);
        }
      }

      var best = weights
          .Select(pair => (Key: pair.Key, Total: Math.Min(1.6, pair.Value.Values.Sum()), Reason: pair.Value.MaxBy(kind => kind.Value).Key))
          .OrderByDescending(entry => entry.Total).ThenBy(entry => entry.Key, StringComparer.Ordinal)
          .FirstOrDefault();
      if (best.Key is not null && best.Total >= 0.4)
      {
        own[item.MinnexItemId] = (best.Key, best.Reason);
      }
    }

    // Step 5: the moment's best candidate answers for the photos with no answer of their own when the
    // photos' times cannot, or when it is clear: strong, and well ahead of every other place.
    var leading = candidates.FirstOrDefault();
    var runnerUp = candidates.Skip(1).FirstOrDefault();
    var clear = leading is { Score: >= ClearScore } && (runnerUp is null || leading.Score >= ClearLead * runnerUp.Score);
    var fallback = leading is not null && (clear || ((moment.From is null || !clock.Reliable) && leading.Score >= 0.9)) ? leading : null;

    // Step 6: walk the photos in order.
    var photos = moment.Items;
    var plan = new (string? Key, string? Reason)[photos.Count];
    for (var index = 0; index < photos.Count; index++)
    {
      if (own.TryGetValue(photos[index].MinnexItemId, out var answer))
      {
        plan[index] = (answer.Key, answer.Reason);
        continue;
      }

      var previous = Enumerable.Range(1, Math.Min(12, index)).Select(step => index - step).FirstOrDefault(position => own.ContainsKey(photos[position].MinnexItemId), -1);
      var next = Enumerable.Range(1, Math.Min(12, photos.Count - 1 - index)).Select(step => index + step).FirstOrDefault(position => own.ContainsKey(photos[position].MinnexItemId), -1);
      if (previous >= 0 && next >= 0 && own[photos[previous].MinnexItemId].Key == own[photos[next].MinnexItemId].Key)
      {
        plan[index] = (own[photos[previous].MinnexItemId].Key, "seq");
        continue;
      }

      var close = new[] { previous, next }
          .Where(position => position >= 0 && Math.Abs(position - index) <= 4)
          .OrderBy(position => Math.Abs(position - index)).ThenBy(position => position)
          .Select(position => (int?)position)
          .FirstOrDefault();
      if (close is { } nearest)
      {
        plan[index] = (own[photos[nearest].MinnexItemId].Key, "seq");
      }
      else if (fallback is not null)
      {
        plan[index] = (fallback.Key, fallback.Reasons.MaxBy(reason => reason.Value).Key);
      }
    }

    var byKey = candidates.ToDictionary(candidate => candidate.Key, StringComparer.Ordinal);
    var spotsOf = placed.Concat(likeItems.Values).GroupBy(item => item.PlaceKey!, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
    var destinations = plan.Where(entry => entry.Key is not null)
        .GroupBy(entry => entry.Key!, StringComparer.Ordinal)
        .Select(group =>
        {
          var points = spotsOf.GetValueOrDefault(group.Key, Array.Empty<TidyItem>()).Take(60)
              .Select(item => (item.SpotLatitude!.Value, item.SpotLongitude!.Value)).ToArray();
          var position = points.Length > 0 ? Middle(points) : byKey.TryGetValue(group.Key, out var candidate) ? candidate.Position : ((double, double)?)null;
          return (Key: group.Key, Count: group.Count(), Position: position, Reasons: group.GroupBy(entry => entry.Reason ?? "day").ToDictionary(reason => reason.Key, reason => reason.Count()));
        })
        .OrderByDescending(destination => destination.Count).ThenBy(destination => destination.Key, StringComparer.Ordinal)
        .ToArray();
    // A place is suggested only when the photos are near it in more than one way (more than one dimension of the
    // library): taken around then, and also looking like them, or with the same people, or in the location history,
    // or named in the file. Nearness in time alone, however close (the same day, minutes apart, the days around),
    // is one dimension and too little; the photos stay for the user to sort. Only evidence with photos behind it
    // counts, and where one lived or usually was is a prior, not nearness to these photos.
    int DimensionsOf(string key) => evidenceIds.Where(pair => pair.Key.Key == key && pair.Value.Count > 0).Select(pair => pair.Key.Kind)
        .Concat(byKey.TryGetValue(key, out var candidate) ? candidate.Evidence.Where(pair => pair.Value.Count > 0).Select(pair => pair.Key) : [])
        .Where(kind => kind is not ("seq" or "now" or "home" or "usual"))
        .Select(kind => kind is "time" or "day" or "near" or "sday" ? "time" : kind)
        .Distinct(StringComparer.Ordinal).Count();
    var shown = destinations.Where(destination => destination.Position is not null && (picked || DimensionsOf(destination.Key) >= NearDimensions))
        .Select(destination => destination.Key).ToHashSet(StringComparer.Ordinal);
    destinations = destinations.Where(destination => shown.Contains(destination.Key)).ToArray();
    return new JsonObject
    {
      ["momentKey"] = momentKey,
      ["day"] = day,
      ["hours"] = moment.From is null ? null : new JsonObject { ["from"] = Clock(moment.From.Value), ["to"] = Clock(moment.To!.Value) },
      ["clockReliable"] = clock.Reliable,
      ["photos"] = new JsonArray(photos.Select((item, index) => (JsonNode?)new JsonObject
      {
        ["minnexItemId"] = item.MinnexItemId,
        ["destination"] = plan[index].Key is { } key && shown.Contains(key) ? key : null,
        ["reason"] = plan[index].Key is { } shownKey && shown.Contains(shownKey) ? plan[index].Reason : null,
        ["fileName"] = item.FileName,
      }).ToArray()),
      ["destinations"] = new JsonArray(destinations.Where(destination => destination.Position is not null).Select((destination, rank) => (JsonNode?)new JsonObject
      {
        ["key"] = destination.Key,
        ["placeId"] = destination.Key.StartsWith("cell:", StringComparison.Ordinal) ? null : spotsOf.GetValueOrDefault(destination.Key)?.FirstOrDefault()?.PlaceId,
        ["position"] = Position(destination.Position!.Value),
        ["photos"] = destination.Count,
        ["colour"] = Colours[rank % Colours.Length],
        // What a place is called when it is a home or a visit, and the words of each reason that has them.
        ["label"] = byKey.GetValueOrDefault(destination.Key)?.Label,
        ["texts"] = new JsonObject((byKey.GetValueOrDefault(destination.Key)?.Texts ?? []).Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value))),
        ["reasons"] = new JsonObject(destination.Reasons.OrderByDescending(pair => pair.Value).Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value))),
        // The photos behind each reason: those of the photos' own evidence, and those of what is around the moment.
        ["evidence"] = new JsonObject(evidenceIds.Where(pair => pair.Key.Key == destination.Key)
            .Select(pair => KeyValuePair.Create(pair.Key.Kind, pair.Value))
            .Concat(byKey.TryGetValue(destination.Key, out var around)
                ? around.Evidence.Where(pair => !evidenceIds.ContainsKey((destination.Key, pair.Key))).Select(pair => KeyValuePair.Create(pair.Key, pair.Value))
                : [])
            .Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)new JsonArray(pair.Value.Select(id => (JsonNode?)id).ToArray())))),
      }).ToArray()),
      ["alsoAround"] = new JsonArray(candidates
          .Where(candidate => !shown.Contains(candidate.Key)
              && (shown.Count == 0 || destinations.Any(destination => destination.Position is { } point
                  && TidyGeo.Kilometres(point.Item1, point.Item2, candidate.Position.Latitude, candidate.Position.Longitude) <= 100)))
          .Select(candidate => (JsonNode?)new JsonObject
          {
            ["key"] = candidate.Key,
            ["position"] = Position(candidate.Position),
            ["score"] = Math.Round(candidate.Score, 3),
            ["reason"] = candidate.Reasons.MaxBy(reason => reason.Value).Key,
            ["text"] = candidate.Texts[candidate.Reasons.MaxBy(reason => reason.Value).Key],
            ["label"] = candidate.Label,
            ["placeId"] = candidate.Key.StartsWith("cell:", StringComparison.Ordinal) ? null : spotsOf.GetValueOrDefault(candidate.Key)?.FirstOrDefault()?.PlaceId,
            ["reasons"] = new JsonObject(candidate.Reasons.OrderByDescending(pair => pair.Value).Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)Math.Round(pair.Value, 3)))),
            ["texts"] = new JsonObject(candidate.Texts.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value))),
            ["evidence"] = new JsonObject(candidate.Evidence
                .Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)new JsonArray(pair.Value.Select(id => (JsonNode?)id).ToArray())))),
          }).ToArray()),
    };
  }

  /// <summary>A moment: the unplaced items of one day, split where more than 60 minutes pass between real capture times; those without one form a moment without hours.</summary>
  public sealed record Moment(string Key, string Day, double? From, double? To, IReadOnlyList<TidyItem> Items);

  public static IEnumerable<Moment> Moments(IEnumerable<TidyItem> unplaced)
  {
    foreach (var day in unplaced.GroupBy(item => item.Day!, StringComparer.Ordinal))
    {
      var timed = day.Where(item => item.Minutes is not null).OrderBy(item => item.Minutes).ThenBy(item => item.MinnexItemId, StringComparer.Ordinal).ToArray();
      var run = new List<TidyItem>();
      foreach (var item in timed)
      {
        if (run.Count > 0 && item.Minutes!.Value - run[^1].Minutes!.Value > 60)
        {
          yield return new Moment($"{day.Key}#{run[0].MinnexItemId}", day.Key, run[0].Minutes, run[^1].Minutes, run.ToArray());
          run.Clear();
        }

        run.Add(item);
      }

      if (run.Count > 0)
      {
        yield return new Moment($"{day.Key}#{run[0].MinnexItemId}", day.Key, run[0].Minutes, run[^1].Minutes, run.ToArray());
      }

      var untimed = day.Where(item => item.Minutes is null)
          .OrderBy(item => TidyLibrary.CounterOf(item.FileName)).ThenBy(item => item.MinnexItemId, StringComparer.Ordinal)
          .ToArray();
      if (untimed.Length > 0)
      {
        yield return new Moment($"{day.Key}#u", day.Key, null, null, untimed);
      }
    }
  }

  /// <summary>
  /// The day pool's share at its largest place key, as the hint score of 3.5 counts it. The part
  /// from look-alikes needs look-alike lists and is added by <see cref="PlacePlan"/>'s candidates.
  /// </summary>
  private static double HintScore(Moment moment, IReadOnlyDictionary<string, TidyItem[]> placedByDay)
  {
    var (pool, close) = DayPool(moment, placedByDay.GetValueOrDefault(moment.Day, Array.Empty<TidyItem>()));
    var score = 0.0;
    if (pool.Count > 0)
    {
      var largest = pool.GroupBy(item => item.PlaceKey!, StringComparer.Ordinal).Max(group => group.Count());
      score = 0.9 * largest / pool.Count * TidyGeo.Confidence(pool.Count) * (close ? 1 : 0.8);
    }

    var date = DateOnly.ParseExact(moment.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    foreach (var offset in Enumerable.Range(-DaysAround, 2 * DaysAround + 1).Where(offset => offset != 0))
    {
      var items = placedByDay.GetValueOrDefault(date.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Array.Empty<TidyItem>());
      if (items.Length > 0)
      {
        var largest = items.GroupBy(item => item.PlaceKey!, StringComparer.Ordinal).Max(group => group.Count());
        score = Math.Max(score, 0.4 / Math.Abs(offset) * largest / items.Length * TidyGeo.Confidence(items.Length));
      }
    }

    if (score == 0)
    {
      var wide = Enumerable.Range(-WeeksAround, 2 * WeeksAround + 1).Where(offset => Math.Abs(offset) > DaysAround)
          .SelectMany(offset => placedByDay.GetValueOrDefault(date.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Array.Empty<TidyItem>()))
          .ToArray();
      if (Usual(wide, date) is { } usual)
      {
        score = usual.Score * 0.25;
      }
    }

    return score;
  }

  /// <summary>The day pool of 3.4: placed items with a real time within 180 minutes of a moment with hours ("close"), else the whole day.</summary>
  private static (IReadOnlyList<TidyItem> Pool, bool Close) DayPool(Moment moment, IReadOnlyList<TidyItem> placedToday)
  {
    if (moment.From is { } from && moment.To is { } to)
    {
      var close = placedToday.Where(item => item.TimeKind == TidyTimeKind.Real && item.Minutes >= from - 180 && item.Minutes <= to + 180).ToArray();
      if (close.Length > 0)
      {
        return (close, true);
      }
    }

    return (placedToday, false);
  }

  /// <summary>How many days before and after a moment's day its photos' places are looked for; a day further off counts for less.</summary>
  private const int DaysAround = 7;

  /// <summary>How many days before and after the usual place of the time is looked for, when the week around says nothing.</summary>
  private const int WeeksAround = 45;

  /// <summary>The least share of the placed photos of the weeks around that makes a place the usual one.</summary>
  private const double UsualShare = 0.4;

  /// <summary>
  /// The usual place of the weeks around a day: the place most of their placed photos were taken at,
  /// when that is a clear share of them. Its evidence is the photos nearest the day.
  /// </summary>
  private static Candidate? Usual(IReadOnlyList<TidyItem> wide, DateOnly date)
  {
    if (wide.Count < 3)
    {
      return null;
    }

    var group = wide.GroupBy(item => item.PlaceKey!, StringComparer.Ordinal).OrderByDescending(entry => entry.Count()).ThenBy(entry => entry.Key, StringComparer.Ordinal).First();
    var share = (double)group.Count() / wide.Count;
    if (share < UsualShare)
    {
      return null;
    }

    var nearest = group
        .OrderBy(item => Math.Abs(DateOnly.ParseExact(item.Day!, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber - date.DayNumber))
        .ThenBy(item => item.MinnexItemId, StringComparer.Ordinal)
        .Take(40).ToArray();
    return new Candidate(
        group.Key,
        Middle(group.Take(60).Select(item => (item.SpotLatitude!.Value, item.SpotLongitude!.Value)).ToArray()),
        UsualWeight * share,
        new Dictionary<string, double>(StringComparer.Ordinal) { ["usual"] = UsualWeight * share },
        new Dictionary<string, string>(StringComparer.Ordinal) { ["usual"] = $"{group.Count()} of the {wide.Count} photos with a place in the weeks around" },
        new Dictionary<string, List<string>>(StringComparer.Ordinal) { ["usual"] = nearest.Select(item => item.MinnexItemId).ToList() });
  }

  private const double UsualWeight = 0.2;

  private sealed record Candidate(
      string Key,
      (double Latitude, double Longitude) Position,
      double Score,
      Dictionary<string, double> Reasons,
      Dictionary<string, string> Texts,
      Dictionary<string, List<string>> Evidence,
      string? Label = null);

  /// <summary>
  /// The moment's candidate places of 3.6 from the data the library holds today: the same day,
  /// the days around it (the nearer the day, the more it counts) and the look-alikes, each with
  /// the photos it comes from. Each reason kind counts once per candidate at
  /// its highest weight; candidates below 0.1 are dropped and the best 4 kept.
  /// </summary>
  private static IReadOnlyList<Candidate> Candidates(
      Moment moment,
      IReadOnlyList<TidyItem> placed,
      string day,
      IReadOnlyDictionary<string, IReadOnlyList<TidyLookAlike>> lookAlikes,
      IReadOnlyDictionary<string, TidyItem> likeItems,
      Func<TidyItem, bool> plausible,
      IReadOnlyList<TidyHint> hints)
  {
    var labels = new Dictionary<string, string>(StringComparer.Ordinal);
    var reasons = new Dictionary<string, (Dictionary<string, double> Weights, Dictionary<string, string> Texts, List<(double, double)> Points, Dictionary<string, List<string>> Evidence)>(StringComparer.Ordinal);
    void Add(string key, string kind, double weight, string text, IEnumerable<TidyItem> evidence)
    {
      if (!reasons.TryGetValue(key, out var entry))
      {
        entry = (new Dictionary<string, double>(StringComparer.Ordinal), new Dictionary<string, string>(StringComparer.Ordinal), new List<(double, double)>(), new Dictionary<string, List<string>>(StringComparer.Ordinal));
        reasons[key] = entry;
      }

      var items = evidence.ToArray();
      if (weight > entry.Weights.GetValueOrDefault(kind))
      {
        entry.Weights[kind] = weight;
        entry.Texts[kind] = text;
        // The photos behind a kind are those of its strongest reading.
        entry.Evidence[kind] = items.Take(40).Select(item => item.MinnexItemId).ToList();
      }

      foreach (var item in items.Take(60 - Math.Min(60, entry.Points.Count)))
      {
        entry.Points.Add((item.SpotLatitude!.Value, item.SpotLongitude!.Value));
      }
    }

    var (pool, close) = DayPool(moment, placed.Where(item => item.Day == day).ToArray());
    foreach (var group in pool.GroupBy(item => item.PlaceKey!, StringComparer.Ordinal))
    {
      var share = (double)group.Count() / pool.Count;
      var nearest = moment.From is null ? (double?)null : group.Where(item => item.Minutes is not null)
          .Select(item => item.Minutes < moment.From ? moment.From.Value - item.Minutes!.Value : item.Minutes > moment.To ? item.Minutes!.Value - moment.To!.Value : 0)
          .DefaultIfEmpty(double.MaxValue).Min();
      var weight = 0.9 * share * TidyGeo.Confidence(pool.Count) * (close || moment.From is null ? 1 : 0.8) + (nearest <= 45 ? 0.2 : 0);
      Add(group.Key, "day", weight, $"Same day · {group.Count()} photos here", group);
    }

    var date = DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    foreach (var offset in Enumerable.Range(1, DaysAround).SelectMany(distance => new[] { -distance, distance }))
    {
      var distance = Math.Abs(offset);
      var label = distance == 1 ? (offset < 0 ? "Day before" : "Day after") : $"{distance} days {(offset < 0 ? "before" : "after")}";
      var otherDay = date.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
      var items = placed.Where(item => item.Day == otherDay).ToArray();
      foreach (var group in items.GroupBy(item => item.PlaceKey!, StringComparer.Ordinal))
      {
        Add(group.Key, "near", 0.5 / distance * group.Count() / items.Length * TidyGeo.Confidence(items.Length), $"{label} · {group.Count()} photos here", group);
      }
    }

    var likeKeys = new Dictionary<string, (HashSet<string> Photos, HashSet<string> LookAlikes)>(StringComparer.Ordinal);
    foreach (var item in moment.Items)
    {
      foreach (var like in lookAlikes.GetValueOrDefault(item.MinnexItemId, Array.Empty<TidyLookAlike>()))
      {
        if (like.Similarity >= 0.85 && likeItems.TryGetValue(like.MinnexItemId, out var other) && other.PlaceKey is { } key && plausible(other))
        {
          if (!likeKeys.TryGetValue(key, out var entry))
          {
            entry = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
            likeKeys[key] = entry;
          }

          entry.Photos.Add(item.MinnexItemId);
          entry.LookAlikes.Add(other.MinnexItemId);
        }
      }
    }

    foreach (var (key, entry) in likeKeys)
    {
      var weight = 0.8 * entry.Photos.Count / moment.Items.Count + 0.1 * Math.Min(1, entry.LookAlikes.Count / 5.0);
      Add(key, "like", weight, $"Looks like {entry.LookAlikes.Count} photos here", entry.LookAlikes.Select(id => likeItems[id]));
    }

    // What else the library knows: homes, the people in the photos, special days, the location history, file names.
    foreach (var hint in hints)
    {
      Add(hint.Key, hint.Kind, hint.Weight, hint.Text, hint.Evidence);
      if (hint.Position is { } spot && reasons[hint.Key].Points.Count == 0)
      {
        reasons[hint.Key].Points.Add(spot);
      }

      if (hint.Label is not null)
      {
        labels.TryAdd(hint.Key, hint.Label);
      }
    }

    return reasons
        .Where(pair => pair.Value.Points.Count > 0)
        .Select(pair => new Candidate(pair.Key, Middle(pair.Value.Points), pair.Value.Weights.Values.Sum(), pair.Value.Weights, pair.Value.Texts, pair.Value.Evidence, labels.GetValueOrDefault(pair.Key)))
        .Where(candidate => candidate.Score >= 0.05)
        .OrderByDescending(candidate => candidate.Score).ThenBy(candidate => candidate.Key, StringComparer.Ordinal)
        .Take(4)
        .ToArray();
  }

  /// <summary>
  /// Clock trust of 3.7: photos with a real time and no camera model are judged by the median gap
  /// to their near-identical camera look-alikes within 2 days; the moment's clock is not reliable
  /// when more judged photos are untrusted than trusted.
  /// </summary>
  private static (bool Reliable, HashSet<string> Untrusted) ClockTrust(Moment moment, IReadOnlyDictionary<string, IReadOnlyList<TidyLookAlike>> lookAlikes, IReadOnlyDictionary<string, TidyItem> others)
  {
    var untrusted = new HashSet<string>(StringComparer.Ordinal);
    if (moment.From is null)
    {
      return (true, untrusted);
    }

    var trusted = 0;
    foreach (var item in moment.Items.Where(item => item.Minutes is not null && string.IsNullOrEmpty(item.CameraModel)))
    {
      var gaps = lookAlikes.GetValueOrDefault(item.MinnexItemId, Array.Empty<TidyLookAlike>())
          .Where(like => like.Similarity >= 0.95)
          .Select(like => others.GetValueOrDefault(like.MinnexItemId))
          .Where(other => other is { TimeKind: TidyTimeKind.Real, TimeFrom: "recorded", UserExactTime: false } && !string.IsNullOrEmpty(other.CameraModel) && other.OriginKind is null or "camera")
          .Select(other => Math.Abs((DateTime.ParseExact(other!.LocalTime!, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) - DateTime.ParseExact(item.LocalTime!, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)).TotalMinutes))
          .Where(gap => gap <= 2_880)
          .Order()
          .ToArray();
      if (gaps.Length < 2)
      {
        continue;
      }

      var median = gaps.Length % 2 == 1 ? gaps[gaps.Length / 2] : (gaps[gaps.Length / 2 - 1] + gaps[gaps.Length / 2]) / 2;
      if (median <= 180)
      {
        trusted++;
      }
      else
      {
        untrusted.Add(item.MinnexItemId);
      }
    }

    return (untrusted.Count <= trusted, untrusted);
  }

  /// <summary>The point nearest the median of the points.</summary>
  private static (double Latitude, double Longitude) Middle(IReadOnlyList<(double Latitude, double Longitude)> points)
  {
    if (points.Count == 0)
    {
      return (0, 0);
    }

    var latitudes = points.Select(point => point.Latitude).Order().ToArray();
    var longitudes = points.Select(point => point.Longitude).Order().ToArray();
    var median = (latitudes[latitudes.Length / 2], longitudes[longitudes.Length / 2]);
    return points.MinBy(point => TidyGeo.Kilometres(point.Latitude, point.Longitude, median.Item1, median.Item2));
  }

  private static JsonObject Position((double Latitude, double Longitude) point) => new() { ["lat"] = point.Latitude, ["lon"] = point.Longitude };

  private static JsonArray Ids(IEnumerable<TidyItem> items) => new(items.Select(item => (JsonNode?)item.MinnexItemId).ToArray());

  private static string Clock(double minutes, bool seconds = false)
  {
    var totalSeconds = (int)Math.Round(minutes * 60);
    totalSeconds = Math.Clamp(totalSeconds, 0, 86_399);
    var time = TimeOnly.FromTimeSpan(TimeSpan.FromSeconds(totalSeconds));
    return time.ToString(seconds ? "HH:mm:ss" : "HH:mm", CultureInfo.InvariantCulture);
  }
}
