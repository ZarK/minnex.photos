// The Scans room of Tidy (11-scans-and-rough-dates): scanned photos grouped into the sittings they were
// scanned in (plus manually queued photos kept under their honest source kind), each photo with the date
// the user gave it and the people/pets named in it, and for one session the probabilistic dating clues,
// era groups, hardened look-alikes, and folder-name hints.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Minnex.Photos.Sidecar.People;

namespace Minnex.Photos.Sidecar;

internal sealed class TidyScans
{
  public const int DefaultPageSize = 20;
  public const int MaxPageSize = 100;

  /// <summary>A pause longer than this between two scans starts a new session.</summary>
  public static readonly TimeSpan SessionGap = TimeSpan.FromHours(3);

  /// <summary>Look-alikes taken from this long before the scanning are photos of the prints, not of the moment.</summary>
  public const int DigitisingDays = 30;

  private const double LookAlikeFloor = 0.9;
  private const double StrongSingleLookAlikeFloor = 0.94;
  private const int EvidenceShown = 40;

  private static readonly Regex FolderYear = new(@"(?<!\d)(18[5-9]\d|19\d\d|20[0-4]\d)(?!\d)", RegexOptions.CultureInvariant);

  private readonly string databasePath;
  private readonly ITidyEvidence? evidence;
  private readonly LibraryFeed? feed;
  private readonly TidyStampedValue<SessionLists> lists;
  private readonly object calibrationGate = new();
  private (TidyStamp Stamp, EmpiricalAgeCalibration Value)? cachedCalibration;
  private readonly StampedKnnCache knnCache = new();
  private int reads;

  /// <param name="feed">The library feed: its view's version says when the library changed.</param>
  public TidyScans(string databasePath, ITidyEvidence? evidence, LibraryFeed? feed = null)
  {
    this.databasePath = databasePath;
    this.evidence = evidence;
    this.feed = feed;
    lists = new TidyStampedValue<SessionLists>("the scanning sessions", _ => Task.FromResult(Lists()));
  }

  /// <summary>How many times every scan was read.</summary>
  internal int Reads => Volatile.Read(ref reads);

  /// <summary>The sessions as one change of the library left them: all of them, and the three lists of the room.</summary>
  private sealed record SessionLists(IReadOnlyList<Session> All, Session[] Undated, Session[] Waiting, Session[] Dated);

  /// <summary>A scanned or manually queued photo as the room reads it.</summary>
  internal sealed record Scan(
      string MinnexItemId,
      string ScannerKey,
      DateTime? ScanTime,
      string? DateKind,
      JsonObject? Date,
      string? FolderPath,
      bool IsAutoScan = true,
      bool HasManualIntent = false,
      string? DisplayName = null,
      string? FileName = null,
      double? AspectRatio = null);

  /// <summary>One sitting at a scanner (or one batch of manually queued photos): its photos in scan order.</summary>
  internal sealed record Session(string Key, string ScannerKey, DateTime? ScannedAt, IReadOnlyList<Scan> Photos, string SourceKind = "scan")
  {
    public int NotDated => Photos.Count(photo => photo.DateKind is null);

    public int RoughlyDated => Photos.Count(photo => photo.DateKind == "rough");
  }

  /// <summary>
  /// <c>tidy.scanSessions</c>: sessions that hold an undated scan the library can help date (<c>waiting</c>),
  /// every session with an undated scan (<c>undated</c>), sessions whose scans are all dated (<c>dated</c>),
  /// or every session (<c>all</c>), a page at a time, with room counts.
  /// </summary>
  public JsonObject Sessions(string show, int offset, int limit, CancellationToken cancellationToken = default) =>
      SessionsAsync(show, offset, limit, fresh: true, cancellationToken).GetAwaiter().GetResult();

  /// <summary>
  /// <c>tidy.scanSessions</c>. The lists are worked out once per change of the library, in the background;
  /// unless <paramref name="fresh"/>, while newer lists are worked out the last ones answer at once with
  /// <c>"stale": true</c>.
  /// </summary>
  public async Task<JsonObject> SessionsAsync(string show, int offset, int limit, bool fresh, CancellationToken cancellationToken)
  {
    var (sessions, stale) = await lists.GetAsync(Stamp(), fresh, cancellationToken).ConfigureAwait(false);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var answer = Page(connection, sessions, show, offset, limit);
    if (stale)
    {
      answer["stale"] = true;
    }

    return answer;
  }

  private TidyStamp Stamp()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return TidyStamp.Read(connection, feed);
  }

  private int CurrentIndex() =>
      feed?.View.Index is { } index ? RuntimeHelpers.GetHashCode(index) : 0;

  internal EmpiricalAgeCalibration Calibration(CancellationToken cancellationToken)
  {
    TidyStamp probeStamp;
    using (var stampConn = PipelineSqlite.OpenRead(databasePath))
    {
      probeStamp = TidyStamp.Read(stampConn, feed);
    }

    lock (calibrationGate)
    {
      if (cachedCalibration is { } hit && hit.Stamp.Covers(probeStamp))
      {
        return hit.Value;
      }
    }

    TidyStamp buildStamp;
    EmpiricalAgeCalibration built;
    using (var buildConn = PipelineSqlite.OpenRead(databasePath))
    {
      // Read stamp and build empirical curves from the exact same SQLite read snapshot.
      buildStamp = TidyStamp.Read(buildConn, feed);
      built = EmpiricalAgeCalibration.Build(buildConn, cancellationToken);
    }

    lock (calibrationGate)
    {
      if (cachedCalibration is null || IsAtLeastAsNewAs(buildStamp, cachedCalibration.Value.Stamp, CurrentIndex()))
      {
        cachedCalibration = (buildStamp, built);
      }
    }

    return built;
  }

  /// <summary>
  /// Whether <paramref name="candidate"/> may replace <paramref name="cached"/> under the current live
  /// library view index <paramref name="currentIndex"/>. Rejects loads from superseded view indexes as well
  /// as loads behind on any monotonic counter, while allowing <see cref="TidyStamp.People"/> updates to
  /// replace the cached entry.
  /// </summary>
  internal static bool IsAtLeastAsNewAs(TidyStamp candidate, TidyStamp cached, int currentIndex)
  {
    if (candidate.Index != currentIndex)
    {
      return false;
    }

    if (cached.Index != currentIndex)
    {
      return true;
    }

    if (candidate.Equals(cached))
    {
      return true;
    }

    if (candidate.View < cached.View || candidate.Intent < cached.Intent
        || candidate.EndedJobs < cached.EndedJobs || candidate.SweepPasses < cached.SweepPasses)
    {
      return false;
    }

    if (candidate.View > cached.View || candidate.Intent > cached.Intent
        || candidate.EndedJobs > cached.EndedJobs || candidate.SweepPasses > cached.SweepPasses)
    {
      return true;
    }

    return string.CompareOrdinal(candidate.People, cached.People) >= 0;
  }

  internal Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>> DatedReferencesFor(
      SqliteConnection connection,
      IReadOnlyCollection<string> personIds,
      CancellationToken cancellationToken)
  {
    if (personIds.Count == 0)
    {
      return new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal);
    }

    var stamp = TidyStamp.Read(connection, feed);
    return knnCache.GetOrLoad(
        stamp,
        CurrentIndex,
        personIds,
        missing => FaceChronologicalKnn.ReadDatedReferences(connection, missing, cancellationToken));
  }

  /// <summary>
  /// Stamp-keyed per-person k-NN reference cache that never allows an older-stamp or superseded-view load
  /// to overwrite entries stored under a newer <see cref="TidyStamp"/>.
  /// </summary>
  internal sealed class StampedKnnCache
  {
    private const int MaxCachedPeople = 512;
    private readonly object gate = new();
    private (TidyStamp Stamp, Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>> ByPerson)? entry;

    public Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>> GetOrLoad(
        TidyStamp stamp,
        Func<int> currentIndexOf,
        IReadOnlyCollection<string> personIds,
        Func<IReadOnlyList<string>, Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>> loader)
    {
      var result = new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal);
      if (personIds.Count == 0)
      {
        return result;
      }

      var missing = new List<string>();
      lock (gate)
      {
        if (entry is { } hit && hit.Stamp.Covers(stamp))
        {
          foreach (var pid in personIds)
          {
            if (hit.ByPerson.TryGetValue(pid, out var cached))
            {
              if (cached.Count > 0)
              {
                result[pid] = cached;
              }
            }
            else
            {
              missing.Add(pid);
            }
          }
        }
        else
        {
          missing.AddRange(personIds);
        }
      }

      if (missing.Count == 0)
      {
        return result;
      }

      var loaded = loader(missing);
      foreach (var pid in missing)
      {
        if (loaded.TryGetValue(pid, out var refs) && refs.Count > 0)
        {
          result[pid] = refs;
        }
      }

      lock (gate)
      {
        var liveIndex = currentIndexOf();
        if (stamp.Index != liveIndex)
        {
          // Superseded library view: never write into cache.
          return result;
        }

        if (entry is { } current)
        {
          if (current.Stamp.Equals(stamp))
          {
            Merge(current.ByPerson, missing, loaded);
          }
          else if (IsAtLeastAsNewAs(stamp, current.Stamp, liveIndex))
          {
            var fresh = new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal);
            Merge(fresh, missing, loaded);
            entry = (stamp, fresh);
          }

          // Otherwise current.Stamp is strictly newer than stamp: ignore late older-stamp write.
        }
        else
        {
          var fresh = new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal);
          Merge(fresh, missing, loaded);
          entry = (stamp, fresh);
        }
      }

      return result;
    }

    private static void Merge(
        Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>> target,
        IReadOnlyList<string> missing,
        Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>> loaded)
    {
      foreach (var pid in missing)
      {
        if (!target.ContainsKey(pid) && target.Count >= MaxCachedPeople)
        {
          break;
        }

        target[pid] = loaded.GetValueOrDefault(pid) ?? new List<FaceChronologicalKnn.DatedReferenceFace>();
      }
    }
  }

  /// <summary>Reads every scan once, and sorts the sessions into the room's lists.</summary>
  private SessionLists Lists()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var sessions = Read(connection, CancellationToken.None);
    HashSet<string>? scanIds = null;
    var undated = sessions.Where(session => session.NotDated > 0).ToArray();
    var fastWaiting = new HashSet<string>(StringComparer.Ordinal);
    var unresolved = new List<Session>();
    foreach (var session in undated)
    {
      if (CanHelpFast(connection, session, () => scanIds ??= ScanIds(connection)))
      {
        fastWaiting.Add(session.Key);
      }
      else
      {
        unresolved.Add(session);
      }
    }

    if (unresolved.Count > 0)
    {
      foreach (var key in SessionsWithKnnHelp(connection, unresolved))
      {
        fastWaiting.Add(key);
      }
    }

    var waiting = undated.Where(session => fastWaiting.Contains(session.Key)).ToArray();
    var dated = sessions.Where(session => session.NotDated == 0).ToArray();
    return new SessionLists(sessions, undated, waiting, dated);
  }

  private static JsonObject Page(SqliteConnection connection, SessionLists lists, string show, int offset, int limit)
  {
    var (sessions, undated, waiting, dated) = (lists.All, lists.Undated, lists.Waiting, lists.Dated);
    var list = show switch
    {
      "dated" => dated,
      "undated" => undated,
      "all" => sessions.ToArray(),
      _ => waiting,
    };
    var page = AsNow(connection, list.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, MaxPageSize)).ToArray());
    var pageItemIds = page.SelectMany(session => session.Photos).Select(photo => photo.MinnexItemId).ToArray();
    var people = People(connection, pageItemIds);
    var quarterTurns = QuarterTurns(connection, pageItemIds);
    return new JsonObject
    {
      ["room"] = "scans",
      ["show"] = show is "dated" or "undated" or "all" ? show : "waiting",
      ["counts"] = new JsonObject
      {
        ["scans"] = sessions.Sum(session => session.Photos.Count),
        ["notDated"] = sessions.Sum(session => session.NotDated),
        ["sessions"] = sessions.Count,
        ["undatedSessions"] = undated.Length,
        ["waitingSessions"] = waiting.Length,
        ["waitingScans"] = waiting.Sum(session => session.NotDated),
        ["nothingToGoBy"] = undated.Sum(session => session.NotDated) - waiting.Sum(session => session.NotDated),
        ["datedSessions"] = dated.Length,
      },
      ["cover"] = new JsonArray(waiting.SelectMany(session => session.Photos).Where(photo => photo.DateKind is null).Take(40).Select(photo => (JsonNode?)photo.MinnexItemId).ToArray()),
      ["sessions"] = new JsonArray(page.Select(session => (JsonNode?)new JsonObject
      {
        ["key"] = session.Key,
        ["scannerKey"] = session.ScannerKey,
        ["sourceKind"] = session.SourceKind,
        ["scannedAt"] = session.ScannedAt?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
        ["notDated"] = session.NotDated,
        ["roughlyDated"] = session.RoughlyDated,
        ["photos"] = new JsonArray(session.Photos.Select(photo =>
        {
          var (named, unnamed) = people.GetValueOrDefault(photo.MinnexItemId, (Array.Empty<JsonObject>(), 0));
          return (JsonNode?)new JsonObject
          {
            ["minnexItemId"] = photo.MinnexItemId,
            ["displayName"] = photo.DisplayName,
            ["fileName"] = photo.FileName,
            ["aspectRatio"] = photo.AspectRatio is { } ar && double.IsFinite(ar) && ar > 0 ? Math.Round(ar, 4) : null,
            ["quarterTurns"] = quarterTurns.GetValueOrDefault(photo.MinnexItemId),
            ["manualOnly"] = !photo.IsAutoScan && photo.HasManualIntent,
            ["date"] = photo.Date?.DeepClone(),
            ["people"] = new JsonArray(named.Select(person => (JsonNode?)person.DeepClone()).ToArray()),
            ["unnamedFaces"] = unnamed,
          };
        }).ToArray()),
      }).ToArray()),
      ["page"] = new JsonObject { ["offset"] = Math.Max(0, offset), ["limit"] = Math.Clamp(limit, 1, MaxPageSize), ["total"] = list.Length },
    };
  }

  internal const string CanHelpFaceOrLifespanSql = """
      SELECT 1
      FROM json_each($ids) AS wanted
      CROSS JOIN faces AS f INDEXED BY idx_faces_item ON f.minnex_item_id = wanted.value AND f.state = 'current' AND f.kind = 'person'
      CROSS JOIN face_people AS fp ON fp.face_id = f.id
      CROSS JOIN persons AS p ON p.id = fp.owner_person_id AND p.state = 'active'
           AND p.merged_into_person_id IS NULL AND COALESCE(p.hidden, 0) = 0
      WHERE p.born IS NOT NULL OR p.died IS NOT NULL
      LIMIT 1;
      """;

  internal static string CanHelpKnnPeopleSql(
      int personCount,
      bool hasTimeIntent,
      bool hasReadings,
      bool hasProfiles,
      bool hasScanIntent,
      bool hasScanRejections,
      bool sensitive = true)
  {
    var count = Math.Clamp(personCount, 1, 32);
    var eligibleWhere = ClearItemSql.EligibleDatedPhotoWhere(hasTimeIntent, hasReadings, hasProfiles, hasScanIntent, hasScanRejections);
    var clearJoins = ClearItemSql.ClearJoins(sensitive);
    var clearWhere = sensitive ? $"AND {ClearItemSql.ClearWhere(true)}" : string.Empty;

    var branches = Enumerable.Range(0, count).Select(i => $"""
        SELECT person_id FROM (
            SELECT rfp.owner_person_id AS person_id
            FROM face_people AS rfp INDEXED BY idx_face_people_owner
            CROSS JOIN faces AS rf ON rf.id = rfp.face_id AND rf.state = 'current' AND rf.kind = 'person'
            CROSS JOIN face_embeddings AS rfe ON rfe.face_ordinal = rf.ordinal AND length(rfe.vector) = {FaceEmbeddingMatrix.Dimensions}
            CROSS JOIN minnex_items AS m ON m.id = rf.minnex_item_id AND m.state = 'active'
            LEFT JOIN persons AS p ON p.id = rfp.owner_person_id
            {(hasTimeIntent ? "LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = m.id" : string.Empty)}
            {(hasReadings ? "LEFT JOIN image_readings AS ir ON ir.minnex_item_id = m.id" : string.Empty)}
            {(hasProfiles ? "LEFT JOIN capture_profiles AS cp ON cp.revision_id = m.shown_revision_id" : string.Empty)}
            {(hasScanIntent ? "LEFT JOIN item_scan_intent AS si ON si.minnex_item_id = m.id" : string.Empty)}
            {(hasScanRejections ? "LEFT JOIN item_scan_rejections AS sr ON sr.minnex_item_id = m.id" : string.Empty)}
            {clearJoins}
            WHERE rfp.owner_person_id = $p{i}
              AND {eligibleWhere}
              AND {ClearItemSql.LifespanBoundsWhere("p", hasTimeIntent)}
              {clearWhere}
            LIMIT 1
        )
        """);

    return $"{ClearItemSql.KeptOutWithClause(sensitive)}{string.Join("\nUNION ALL\n", branches)};";
  }

  internal static readonly string SessionsWithKnnHelpFacesSql = $"""
      SELECT DISTINCT f.minnex_item_id, p.id
      FROM json_each($ids) AS wanted
      CROSS JOIN faces AS f INDEXED BY idx_faces_item ON f.minnex_item_id = wanted.value AND f.state = 'current' AND f.kind = 'person'
      CROSS JOIN face_people AS fp ON fp.face_id = f.id
      CROSS JOIN persons AS p ON p.id = fp.owner_person_id AND p.state = 'active'
           AND p.merged_into_person_id IS NULL AND COALESCE(p.hidden, 0) = 0
      CROSS JOIN face_embeddings AS fe ON fe.face_ordinal = f.ordinal AND length(fe.vector) = {FaceEmbeddingMatrix.Dimensions};
      """;

  /// <summary>
  /// Deduplicates candidate person IDs across undated photos in unresolved sessions so each person is checked
  /// at most once and <c>kept_out</c> is materialized once per batch rather than once per session.
  /// Only inspects undated photos (<c>DateKind is null</c>) so an already-dated photo in the same session
  /// never self-references as k-NN help when the undated photos do not show that person.
  /// </summary>
  private static HashSet<string> SessionsWithKnnHelp(SqliteConnection connection, IReadOnlyList<Session> unresolved)
  {
    var helpedSessions = new HashSet<string>(StringComparer.Ordinal);
    if (unresolved.Count == 0
        || !Exists(connection, "persons")
        || !Exists(connection, "faces")
        || !Exists(connection, "face_people")
        || !Exists(connection, "face_embeddings"))
    {
      return helpedSessions;
    }

    var itemToSession = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var session in unresolved)
    {
      foreach (var photo in session.Photos)
      {
        if (photo.DateKind is null)
        {
          itemToSession[photo.MinnexItemId] = session.Key;
        }
      }
    }

    if (itemToSession.Count == 0)
    {
      return helpedSessions;
    }

    // 1. Read distinct (sessionKey, personId) pairs for embedded faces on undated photos across all unresolved sessions.
    var sessionsByPerson = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    using (var scanFacesCmd = connection.CreateCommand())
    {
      scanFacesCmd.CommandText = SessionsWithKnnHelpFacesSql;
      scanFacesCmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemToSession.Keys));
      using var reader = scanFacesCmd.ExecuteReader();
      while (reader.Read())
      {
        if (!itemToSession.TryGetValue(reader.GetString(0), out var sessionKey))
        {
          continue;
        }

        var personId = reader.GetString(1);
        if (!sessionsByPerson.TryGetValue(personId, out var set))
        {
          sessionsByPerson[personId] = set = new HashSet<string>(StringComparer.Ordinal);
        }

        set.Add(sessionKey);
      }
    }

    if (sessionsByPerson.Count == 0)
    {
      return helpedSessions;
    }

    // 2. Check each unique person at most once in batches of 32 (materializing kept_out once per batch).
    var hasTimeIntent = Exists(connection, "item_capture_time_intent");
    var hasReadings = Exists(connection, "image_readings");
    var hasProfiles = Exists(connection, "capture_profiles");
    var hasScanIntent = Exists(connection, "item_scan_intent");
    var hasScanRejections = Exists(connection, "item_scan_rejections");
    var sensitive = Exists(connection, "item_sensitivity");

    var uniquePeople = sessionsByPerson.Keys.ToArray();
    for (var offset = 0; offset < uniquePeople.Length; offset += 32)
    {
      var chunk = uniquePeople.Skip(offset).Take(32).ToArray();
      using var cmd = connection.CreateCommand();
      cmd.CommandText = CanHelpKnnPeopleSql(chunk.Length, hasTimeIntent, hasReadings, hasProfiles, hasScanIntent, hasScanRejections, sensitive);
      for (var i = 0; i < chunk.Length; i++)
      {
        cmd.Parameters.AddWithValue($"$p{i}", chunk[i]);
      }

      using var reader = cmd.ExecuteReader();
      while (reader.Read())
      {
        if (sessionsByPerson.TryGetValue(reader.GetString(0), out var matchingSessions))
        {
          helpedSessions.UnionWith(matchingSessions);
        }
      }
    }

    return helpedSessions;
  }

  /// <summary>
  /// Fast short-circuiting check for non-k-NN dating signals on an undated session (manual queue, rough
  /// answers, lifespan bounds, folder names, OCR, and look-alikes), avoiding full posterior analysis.
  /// </summary>
  private bool CanHelpFast(SqliteConnection connection, Session session, Func<HashSet<string>> scanIds)
  {
    if (session.SourceKind is "manual" or "mixed")
    {
      return true;
    }

    if (session.Photos.Any(photo => photo.DateKind == "rough"))
    {
      return true;
    }

    var itemIds = session.Photos.Select(photo => photo.MinnexItemId).ToArray();
    if (itemIds.Length == 0)
    {
      return false;
    }

    var idsJson = JsonSerializer.Serialize(itemIds);

    if (Exists(connection, "persons"))
    {
      if (Exists(connection, "faces") && Exists(connection, "face_people"))
      {
        using var faceCmd = connection.CreateCommand();
        faceCmd.CommandText = CanHelpFaceOrLifespanSql;
        faceCmd.Parameters.AddWithValue("$ids", idsJson);
        if (faceCmd.ExecuteScalar() is not null)
        {
          return true;
        }
      }

      if (Exists(connection, "item_people"))
      {
        using var ipCmd = connection.CreateCommand();
        ipCmd.CommandText = """
            SELECT 1
            FROM json_each($ids) AS wanted
            CROSS JOIN item_people AS ip ON ip.minnex_item_id = wanted.value
            CROSS JOIN persons AS p ON p.id = ip.person_id AND p.state = 'active'
                 AND p.merged_into_person_id IS NULL AND COALESCE(p.hidden, 0) = 0
            WHERE p.born IS NOT NULL OR p.died IS NOT NULL
            LIMIT 1;
            """;
        ipCmd.Parameters.AddWithValue("$ids", idsJson);
        if (ipCmd.ExecuteScalar() is not null)
        {
          return true;
        }
      }

      if (Exists(connection, "pet_photos"))
      {
        using var petCmd = connection.CreateCommand();
        petCmd.CommandText = """
            SELECT 1
            FROM json_each($ids) AS wanted
            CROSS JOIN pet_photos AS pp ON pp.minnex_item_id = wanted.value
            CROSS JOIN persons AS p ON p.id = pp.pet_id AND p.state = 'active'
                 AND p.merged_into_person_id IS NULL AND COALESCE(p.hidden, 0) = 0 AND p.kind = 'pet'
            WHERE p.born IS NOT NULL OR p.died IS NOT NULL
            LIMIT 1;
            """;
        petCmd.Parameters.AddWithValue("$ids", idsJson);
        if (petCmd.ExecuteScalar() is not null)
        {
          return true;
        }
      }
    }

    var scanYear = session.ScannedAt?.Year;
    if (BuildFolderNameHint(connection, session, scanYear) is not null)
    {
      return true;
    }

    if (Exists(connection, "text_in_photos"))
    {
      using var ocrCmd = connection.CreateCommand();
      ocrCmd.CommandText = """
          SELECT tp.ocr_text
          FROM json_each($ids) AS wanted
          CROSS JOIN text_in_photos AS tp ON tp.minnex_item_id = wanted.value
          WHERE tp.ocr_text IS NOT NULL AND length(tp.ocr_text) > 0;
          """;
      ocrCmd.Parameters.AddWithValue("$ids", idsJson);
      var cap = scanYear ?? DateTime.UtcNow.Year;
      using var reader = ocrCmd.ExecuteReader();
      while (reader.Read())
      {
        if (TidyScanDating.ExtractOcrDate(reader.GetString(0), 1850, cap) is not null)
        {
          return true;
        }
      }
    }

    if (evidence is not null)
    {
      var likes = evidence.LookAlikes(connection, itemIds);
      if (likes.Count > 0)
      {
        var excluded = scanIds();
        var matchIds = likes.Values
            .SelectMany(list => list)
            .Where(like => like.Similarity >= LookAlikeFloor && !excluded.Contains(like.MinnexItemId))
            .Select(like => like.MinnexItemId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (matchIds.Length > 0 && HasAnyDatedNonPrintMatch(connection, matchIds))
        {
          return true;
        }
      }
    }

    return false;
  }

  private static bool HasAnyDatedNonPrintMatch(SqliteConnection connection, IReadOnlyCollection<string> matchIds)
  {
    var hasReadings = Exists(connection, "image_readings");
    var sensitive = Exists(connection, "item_sensitivity");
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT 1
        FROM json_each($ids) AS wanted
        CROSS JOIN minnex_items AS m ON m.id = wanted.value AND m.state = 'active'
        {(hasReadings ? "LEFT JOIN image_readings AS ir ON ir.minnex_item_id = m.id" : string.Empty)}
        WHERE {(sensitive ? $"{ShownItems.Clear("m.id")} AND " : string.Empty)}m.captured_at IS NOT NULL AND m.captured_at_precision IN ('datetime', 'date')
          {(hasReadings ? "AND COALESCE(ir.surface_kind, '') NOT IN ('print', 'screen') AND COALESCE(ir.content_type, '') <> 'print'" : string.Empty)}
        LIMIT 1;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(matchIds));
    return command.ExecuteScalar() is not null;
  }

  /// <summary>
  /// <c>tidy.scanSuggestions</c>: probabilistic dating clues, era groups, lifespan bounds, hardened
  /// look-alikes, and folder-name hints for one session. Null when no session has that key.
  /// Uses short separate read snapshots for session lookup, stamp-cached calibration, and session analysis
  /// so WAL checkpoints are not held open across calibration plus session dating.
  /// </summary>
  public JsonObject? Hints(string sessionKey, CancellationToken cancellationToken = default)
  {
    Session? session = lists.Last?.All.FirstOrDefault(candidate => candidate.Key == sessionKey);
    if (session is null)
    {
      using var lookupConn = PipelineSqlite.OpenRead(databasePath);
      session = Read(lookupConn, cancellationToken).FirstOrDefault(candidate => candidate.Key == sessionKey);
      if (session is null)
      {
        return null;
      }
    }

    var calibration = Calibration(cancellationToken);

    using var analysisConn = PipelineSqlite.OpenRead(databasePath);
    return HintsOf(analysisConn, AsNow(analysisConn, new[] { session })[0], calibration, () => ScanIds(analysisConn), cancellationToken);
  }

  private static Session[] AsNow(SqliteConnection connection, IReadOnlyList<Session> sessions)
  {
    var ids = sessions.SelectMany(session => session.Photos).Select(photo => photo.MinnexItemId).ToArray();
    if (ids.Length == 0)
    {
      return sessions.ToArray();
    }

    var dates = new Dictionary<string, (string? Kind, JsonObject? Date)>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT t.minnex_item_id, t.kind, t.local_datetime, t.date, t.precision, t.year, t.month, t.season, t.year_from, t.year_to, t.how, t.hint, t.age_person_id, t.age_months
          FROM json_each($ids) AS i JOIN item_capture_time_intent AS t ON t.minnex_item_id = i.value;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
        int? Number(int column) => reader.IsDBNull(column) ? null : reader.GetInt32(column);
        dates[reader.GetString(0)] = DateOf(Text(1), Text(2), Text(3), Text(4), Number(5), Number(6), Text(7), Number(8), Number(9), Text(10), Text(11), Text(12), Number(13));
      }
    }

    return sessions.Select(session => session with
    {
      Photos = session.Photos.Select(photo => dates.TryGetValue(photo.MinnexItemId, out var now)
          ? photo with { DateKind = now.Kind, Date = now.Date }
          : photo with { DateKind = null, Date = null }).ToArray(),
    }).ToArray();
  }

  private JsonObject HintsOf(
      SqliteConnection connection,
      Session session,
      EmpiricalAgeCalibration calibration,
      Func<HashSet<string>> scanIdsOf,
      CancellationToken cancellationToken)
  {
    var scanYear = session.ScannedAt?.Year;
    var hints = new JsonArray();

    // 1. From the user's own answers while some scans still wait.
    var rough = session.Photos.Where(photo => photo.DateKind == "rough").ToArray();
    if (rough.Length > 0 && session.NotDated > 0)
    {
      var years = rough.Select(photo => MiddleYear(photo.Date!)).Order().ToArray();
      hints.Add(Hint("own_answers", "about", years[years.Length / 2], null, rough.Select(photo => photo.MinnexItemId), new JsonObject { ["dated"] = rough.Length }));
    }

    // 2. Probabilistic per-photo joint inference, empirical calibration, face k-NN, keywords, OCR, social priors & 1D era clustering.
    var dating = TidyScanDating.AnalyzeSession(connection, session.Photos, scanYear, calibration, cancellationToken, DatedReferencesFor);
    if (dating.OverallFaceAgeYear is { } faceYear)
    {
      hints.Add(Hint("face_ages", "about", faceYear, null, dating.FaceAgeItemIds, new JsonObject
      {
        ["readings"] = new JsonArray(dating.OverallReadings.Select(reading => (JsonNode?)new JsonObject
        {
          ["name"] = reading.Name,
          ["looks"] = reading.Looks,
          ["born"] = reading.BornYear,
        }).ToArray()),
      }));
    }

    // 3. Hardened similar_photos: exclude prints/screens, deduplicate bursts/stacks/near-duplicates, flag age conflicts, return comparison pairs.
    var conflictedScanIds = new HashSet<string>(StringComparer.Ordinal);
    if (evidence is not null)
    {
      var similarHint = BuildSimilarPhotosHint(connection, session, dating, scanIdsOf(), conflictedScanIds, cancellationToken);
      if (similarHint is not null)
      {
        hints.Add(similarHint);
      }
    }

    // 4. Hardened folder_name: inspect all file_copies, file_copy_paths, and source_folders.parent_folder_names.
    var folderHint = BuildFolderNameHint(connection, session, scanYear);
    if (folderHint is not null)
    {
      hints.Add(folderHint);
    }

    var photoClues = new JsonArray(session.Photos.Select(photo =>
    {
      var clue = dating.PhotoClues[photo.MinnexItemId];
      return (JsonNode?)TidyScanDating.ToJson(clue, conflictedScanIds.Contains(photo.MinnexItemId));
    }).ToArray());

    return new JsonObject
    {
      ["session"] = session.Key,
      ["sourceKind"] = session.SourceKind,
      ["scanYear"] = scanYear,
      ["earliestPossibleYear"] = dating.EarliestPossibleYear,
      ["latestPossibleYear"] = dating.LatestPossibleYear,
      ["multiEra"] = dating.MultiEra,
      ["eraGroups"] = new JsonArray(dating.EraGroups.Select(group => (JsonNode?)TidyScanDating.ToJson(group)).ToArray()),
      ["photoClues"] = photoClues,
      ["hints"] = hints,
    };
  }

  private sealed record SimilarPairCandidate(
      string ScanItemId,
      string MatchItemId,
      string MatchDate,
      string? MatchCamera,
      double Similarity,
      string DedupKey,
      string Month);

  private JsonObject? BuildSimilarPhotosHint(
      SqliteConnection connection,
      Session session,
      TidyScanDating.SessionDatingResult dating,
      HashSet<string> scanIds,
      HashSet<string> conflictedScanIds,
      CancellationToken cancellationToken)
  {
    var sessionIds = session.Photos.Select(photo => photo.MinnexItemId).ToArray();
    var cutOff = session.ScannedAt?.AddDays(-DigitisingDays);
    var rawByScan = evidence!.LookAlikes(connection, sessionIds);

    var candidatePairs = new List<(string ScanId, string MatchId, double Similarity)>();
    foreach (var (scanId, likes) in rawByScan)
    {
      foreach (var like in likes)
      {
        if (like.Similarity >= LookAlikeFloor && !scanIds.Contains(like.MinnexItemId))
        {
          candidatePairs.Add((scanId, like.MinnexItemId, like.Similarity));
        }
      }
    }

    if (candidatePairs.Count == 0)
    {
      return null;
    }

    var uniqueMatchIds = candidatePairs.Select(pair => pair.MatchId).Distinct(StringComparer.Ordinal).ToArray();
    var excludedSurfaces = ReadPrintOrScreenItems(connection, uniqueMatchIds);
    var validMatchIds = uniqueMatchIds.Where(id => !excludedSurfaces.Contains(id)).ToArray();
    if (validMatchIds.Length == 0)
    {
      return null;
    }

    var tidyMatches = new TidyLibrary(evidence).Of(connection, validMatchIds, cancellationToken)
        .ToDictionary(item => item.MinnexItemId, StringComparer.Ordinal);
    var dedupKeys = ReadDeduplicationKeys(connection, validMatchIds);

    var byMonth = new Dictionary<string, List<SimilarPairCandidate>>(StringComparer.Ordinal);
    foreach (var (scanId, matchId, similarity) in candidatePairs)
    {
      if (excludedSurfaces.Contains(matchId) || !tidyMatches.TryGetValue(matchId, out var other))
      {
        continue;
      }

      if (other.Veiled || other.TimeKind != TidyTimeKind.Real || other.LocalTime is not { Length: >= 19 } local
          || !DateTime.TryParseExact(local[..19], "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var taken)
          || (cutOff is { } limit && taken >= limit))
      {
        continue;
      }

      var month = local[..7];
      var dedupKey = dedupKeys.TryGetValue(matchId, out var groupKey)
          ? groupKey
          : !string.IsNullOrWhiteSpace(other.CameraModel)
              ? $"burst:{other.CameraModel}:{local[..16]}"
              : $"item:{matchId}";

      if (!byMonth.TryGetValue(month, out var list))
      {
        byMonth[month] = list = new List<SimilarPairCandidate>();
      }

      list.Add(new SimilarPairCandidate(scanId, matchId, local[..10], other.CameraModel, similarity, dedupKey, month));
    }

    if (byMonth.Count == 0)
    {
      return null;
    }

    // Deduplicate burst / stack / near-duplicate copies within each month, keeping the strongest representative per group.
    var bestMonth = (Month: string.Empty, Pairs: (List<(SimilarPairCandidate Best, int Collapsed)>?)null, DistinctScans: 0, MaxSim: 0.0);
    foreach (var (month, rawList) in byMonth)
    {
      var collapsed = new List<(SimilarPairCandidate Best, int Collapsed)>();
      foreach (var group in rawList.GroupBy(item => (item.ScanItemId, item.DedupKey)))
      {
        var ordered = group.OrderByDescending(item => item.Similarity).ThenBy(item => item.MatchItemId, StringComparer.Ordinal).ToArray();
        collapsed.Add((ordered[0], ordered.Length - 1));
      }

      // Also collapse multiple matches across scans that point to the exact same near-duplicate burst copy when counting distinct evidence.
      var distinctMatchGroups = collapsed.Select(entry => entry.Best.DedupKey).Distinct(StringComparer.Ordinal).Count();
      var distinctScans = collapsed.Select(entry => entry.Best.ScanItemId).Distinct(StringComparer.Ordinal).Count();
      var maxSim = collapsed.Max(entry => entry.Best.Similarity);
      var qualifies = distinctMatchGroups >= 2 || distinctScans >= 2 || (distinctMatchGroups == 1 && maxSim >= StrongSingleLookAlikeFloor);
      if (!qualifies)
      {
        continue;
      }

      if (bestMonth.Pairs is null || collapsed.Count > bestMonth.Pairs.Count
          || (collapsed.Count == bestMonth.Pairs.Count && maxSim > bestMonth.MaxSim))
      {
        bestMonth = (month, collapsed, distinctScans, maxSim);
      }
    }

    if (bestMonth.Pairs is null)
    {
      return null;
    }

    var matchYear = int.Parse(bestMonth.Month.AsSpan(0, 4), CultureInfo.InvariantCulture);
    var matchMonth = int.Parse(bestMonth.Month.AsSpan(5, 2), CultureInfo.InvariantCulture);

    var anyConflict = false;
    var conflictingEstimates = new List<int>();
    var pairNodes = new JsonArray();
    var matchedScanIds = new List<string>();
    var evidenceMatchIds = new List<string>();

    // One best pair per matched scan for clean side-by-side comparison.
    foreach (var scanGroup in bestMonth.Pairs.GroupBy(entry => entry.Best.ScanItemId, StringComparer.Ordinal))
    {
      var top = scanGroup.OrderByDescending(entry => entry.Best.Similarity).First();
      var totalCollapsed = scanGroup.Sum(entry => entry.Collapsed) + (scanGroup.Count() - 1);
      var pair = top.Best;

      var conflict = false;
      if (dating.PhotoClues.TryGetValue(pair.ScanItemId, out var clue))
      {
        if ((clue.NotBeforeYear is { } nb && matchYear < nb) || (clue.NotAfterYear is { } na && matchYear > na))
        {
          conflict = true;
        }
        else if (clue.SuggestedYear is { } sy && Math.Abs(matchYear - sy) >= 5
            && (clue.Posterior is null || clue.Posterior.GetValueOrDefault(matchYear) < 0.02))
        {
          conflict = true;
          conflictingEstimates.Add(sy);
        }
      }

      if (conflict)
      {
        anyConflict = true;
        conflictedScanIds.Add(pair.ScanItemId);
      }

      matchedScanIds.Add(pair.ScanItemId);
      if (!evidenceMatchIds.Contains(pair.MatchItemId))
      {
        evidenceMatchIds.Add(pair.MatchItemId);
      }

      pairNodes.Add(new JsonObject
      {
        ["scanItemId"] = pair.ScanItemId,
        ["matchItemId"] = pair.MatchItemId,
        ["matchDate"] = pair.MatchDate,
        ["matchCamera"] = pair.MatchCamera,
        ["similarity"] = Math.Round(pair.Similarity, 2),
        ["collapsedCount"] = totalCollapsed,
        ["ageConflict"] = conflict,
      });
    }

    string? conflictReason = null;
    if (anyConflict)
    {
      var estSpan = conflictingEstimates.Count > 0
          ? (conflictingEstimates.Min() == conflictingEstimates.Max()
              ? conflictingEstimates.Min().ToString(CultureInfo.InvariantCulture)
              : $"{conflictingEstimates.Min()}–{conflictingEstimates.Max()}")
          : null;
      conflictReason = estSpan is not null
          ? $"Face ages point to {estSpan}. These {matchYear} matches may be photos of physical prints."
          : $"These {matchYear} matches disagree with the lifespan of people in the scans.";
    }

    var detail = new JsonObject
    {
      ["ageConflict"] = anyConflict,
      ["conflictReason"] = conflictReason,
      ["scanItemIds"] = new JsonArray(matchedScanIds.Select(id => (JsonNode?)id).ToArray()),
      ["pairs"] = pairNodes,
    };

    return Hint("similar_photos", "month", matchYear, matchMonth, evidenceMatchIds, detail);
  }

  private static HashSet<string> ReadPrintOrScreenItems(SqliteConnection connection, IReadOnlyCollection<string> itemIds)
  {
    var excluded = new HashSet<string>(StringComparer.Ordinal);
    if (itemIds.Count == 0 || !Exists(connection, "image_readings"))
    {
      return excluded;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT ir.minnex_item_id
        FROM json_each($ids) AS wanted
        CROSS JOIN image_readings AS ir ON ir.minnex_item_id = wanted.value
        WHERE ir.surface_kind IN ('print', 'screen') OR ir.content_type = 'print';
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemIds));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      excluded.Add(reader.GetString(0));
    }

    return excluded;
  }

  private static Dictionary<string, string> ReadDeduplicationKeys(SqliteConnection connection, IReadOnlyCollection<string> itemIds)
  {
    var keys = new Dictionary<string, string>(StringComparer.Ordinal);
    if (itemIds.Count == 0)
    {
      return keys;
    }

    if (Exists(connection, "similar_items"))
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT si.minnex_item_id, si.near_duplicate_group
          FROM json_each($ids) AS wanted
          CROSS JOIN similar_items AS si ON si.minnex_item_id = wanted.value
          WHERE si.near_duplicate_group IS NOT NULL;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemIds));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        keys[reader.GetString(0)] = $"nd:{reader.GetInt64(1)}";
      }
    }

    if (Exists(connection, "stack_members"))
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT sm.minnex_item_id, sm.stack_id
          FROM json_each($ids) AS wanted
          CROSS JOIN stack_members AS sm ON sm.minnex_item_id = wanted.value;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemIds));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        keys.TryAdd(reader.GetString(0), $"st:{reader.GetInt64(1)}");
      }
    }

    return keys;
  }

  private static JsonObject? BuildFolderNameHint(SqliteConnection connection, Session session, int? scanYear)
  {
    var itemIds = session.Photos.Select(photo => photo.MinnexItemId).ToArray();
    var yearsByPhoto = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);

    void CollectFromText(string itemId, string? text)
    {
      if (string.IsNullOrEmpty(text))
      {
        return;
      }

      foreach (Match match in FolderYear.Matches(text))
      {
        var year = int.Parse(match.ValueSpan, CultureInfo.InvariantCulture);
        if (scanYear is { } scanned && year >= scanned)
        {
          continue;
        }

        if (!yearsByPhoto.TryGetValue(itemId, out var set))
        {
          yearsByPhoto[itemId] = set = new HashSet<int>();
        }

        set.Add(year);
      }
    }

    void CollectFolderParts(string itemId, string? relativePath, string? sourceName, string? rootName, string? parentNamesJson)
    {
      if (!string.IsNullOrEmpty(relativePath))
      {
        var normalized = relativePath.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        if (slash > 0)
        {
          CollectFromText(itemId, normalized[..slash]);
        }
      }

      CollectFromText(itemId, sourceName);
      CollectFromText(itemId, rootName);
      if (!string.IsNullOrEmpty(parentNamesJson) && parentNamesJson != "[]")
      {
        try
        {
          using var doc = JsonDocument.Parse(parentNamesJson);
          if (doc.RootElement.ValueKind == JsonValueKind.Array)
          {
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
              if (elem.ValueKind == JsonValueKind.String)
              {
                CollectFromText(itemId, elem.GetString());
              }
            }
          }
        }
        catch (JsonException ex)
        {
          Console.Error.WriteLine($"Parent folder names for scan {itemId} could not be read: {ex.Message}");
        }
      }
    }

    foreach (var photo in session.Photos)
    {
      CollectFromText(photo.MinnexItemId, photo.FolderPath);
    }

    if (itemIds.Length > 0 && Exists(connection, "file_copies") && Exists(connection, "source_folders"))
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT c.minnex_item_id, c.relative_path, sf.name, sf.root_name, sf.parent_folder_names
          FROM json_each($ids) AS wanted
          CROSS JOIN file_copies AS c ON c.minnex_item_id = wanted.value
          LEFT JOIN source_folders AS sf ON sf.id = c.source_folder_id;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemIds));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        CollectFolderParts(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
      }

      if (Exists(connection, "file_copy_paths"))
      {
        using var histCommand = connection.CreateCommand();
        histCommand.CommandText = """
            SELECT c.minnex_item_id, p.relative_path, sf.name, sf.root_name, sf.parent_folder_names
            FROM json_each($ids) AS wanted
            CROSS JOIN file_copies AS c ON c.minnex_item_id = wanted.value
            JOIN file_copy_paths AS p ON p.file_copy_id = c.id
            LEFT JOIN source_folders AS sf ON sf.id = p.source_folder_id;
            """;
        histCommand.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemIds));
        using var histReader = histCommand.ExecuteReader();
        while (histReader.Read())
        {
          CollectFolderParts(
              histReader.GetString(0),
              histReader.IsDBNull(1) ? null : histReader.GetString(1),
              histReader.IsDBNull(2) ? null : histReader.GetString(2),
              histReader.IsDBNull(3) ? null : histReader.GetString(3),
              histReader.IsDBNull(4) ? null : histReader.GetString(4));
        }
      }
    }

    var counts = new Dictionary<int, List<string>>();
    foreach (var (itemId, years) in yearsByPhoto)
    {
      foreach (var year in years)
      {
        if (!counts.TryGetValue(year, out var list))
        {
          counts[year] = list = new List<string>();
        }

        list.Add(itemId);
      }
    }

    if (counts.Count == 0)
    {
      return null;
    }

    var winner = counts.OrderByDescending(entry => entry.Value.Count).ThenBy(entry => entry.Key).First();
    return Hint("folder_name", "year", winner.Key, null, winner.Value, null);
  }

  private static JsonObject Hint(string kind, string precision, int year, int? month, IEnumerable<string> evidenceIds, JsonObject? detail)
  {
    var ids = evidenceIds.ToArray();
    var hint = new JsonObject
    {
      ["kind"] = kind,
      ["precision"] = precision,
      ["year"] = year,
      ["evidenceCount"] = ids.Length,
      ["minnexItemIds"] = new JsonArray(ids.Take(EvidenceShown).Select(id => (JsonNode?)id).ToArray()),
    };
    if (month is { } value)
    {
      hint["month"] = value;
    }

    if (detail is not null)
    {
      hint["detail"] = detail;
    }

    return hint;
  }

  private static int MiddleYear(JsonObject date) =>
      date["precision"]?.GetValue<string>() == "range"
          ? (int)Math.Floor(((date["fromYear"]!.GetValue<int>() + date["toYear"]!.GetValue<int>()) / 2.0) + 0.5)
          : date["year"]!.GetValue<int>();

  /// <summary>Every scanned or manually queued photo in the room's scope, as sessions in order.</summary>
  internal IReadOnlyList<Session> Read(SqliteConnection connection, CancellationToken cancellationToken)
  {
    Interlocked.Increment(ref reads);
    var hasProfiles = Exists(connection, "capture_profiles");
    var hasScanIntent = Exists(connection, "item_scan_intent");
    if (!hasProfiles && !hasScanIntent)
    {
      return Array.Empty<Session>();
    }

    var hasScanRejections = Exists(connection, "item_scan_rejections");
    var sensitive = Exists(connection, "item_sensitivity");
    var hasCaptureTimes = Exists(connection, "file_copy_capture_times");
    var scans = new List<Scan>();
    var needsFallbackScanTime = new List<int>();

    using (var command = connection.CreateCommand())
    {
      command.CommandText = ReadSql(hasProfiles, hasScanIntent, hasScanRejections, sensitive, hasCaptureTimes);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
        int? Number(int column) => reader.IsDBNull(column) ? null : reader.GetInt32(column);
        var id = reader.GetString(0);
        var (kind, date) = DateOf(Text(8), Text(9), Text(10), Text(11), Number(12), Number(13), Text(14), Number(15), Number(16), Text(17), Text(18), Text(19), Number(20));
        var path = Text(7)?.Replace('\\', '/');
        var folder = path is null ? Text(6) : string.Join('/', new[] { Text(6) }.Concat(path.Split('/').SkipLast(1)).Where(part => !string.IsNullOrEmpty(part)));

        var originKind = Text(21);
        var profileSourceKind = Text(22);
        var hasManualIntent = !reader.IsDBNull(23) && reader.GetInt64(23) != 0;
        var isAutoScan = originKind == "scan" || profileSourceKind == "scan";
        var displayName = Text(24);
        var fileName = Text(25);
        var aspectRatio = reader.IsDBNull(26) ? (double?)null : reader.GetDouble(26);

        DateTime? scanTime;
        var ctSource = hasCaptureTimes ? Text(29) : null;
        if (hasCaptureTimes && ctSource is not null)
        {
          if (ctSource is "folder" or "copy" or "none")
          {
            scanTime = null;
            needsFallbackScanTime.Add(scans.Count);
          }
          else
          {
            scanTime = ScanTime(Text(27), Text(28));
          }
        }
        else
        {
          scanTime = ScanTime(Text(1), Text(2));
        }

        var scannerKey = !isAutoScan && hasManualIntent
            ? (!string.IsNullOrWhiteSpace(Text(5)) ? Text(5)!.Trim()
                : !string.IsNullOrWhiteSpace(Text(4)) ? ScannerKey(Text(3), Text(4), null, null)
                : "Added by you")
            : ScannerKey(Text(3), Text(4), Text(5), Text(6));

        scans.Add(new Scan(id, scannerKey, scanTime, kind, date, folder, isAutoScan, hasManualIntent, displayName, fileName, aspectRatio));
      }
    }

    if (hasCaptureTimes && needsFallbackScanTime.Count > 0)
    {
      var fallbackIds = needsFallbackScanTime.Select(index => scans[index].MinnexItemId).Distinct(StringComparer.Ordinal).ToArray();
      var fallbackTimes = ReadNonFolderCopyCaptureTimes(connection, fallbackIds);
      foreach (var index in needsFallbackScanTime)
      {
        if (fallbackTimes.TryGetValue(scans[index].MinnexItemId, out var resolved))
        {
          scans[index] = scans[index] with { ScanTime = resolved };
        }
      }
    }

    var ordered = scans
        .OrderBy(scan => scan.IsAutoScan ? 0 : 1)
        .ThenBy(scan => scan.ScannerKey, StringComparer.Ordinal)
        .ThenBy(scan => scan.ScanTime ?? DateTime.MinValue)
        .ThenBy(scan => TidyLibrary.CounterOf(scan.FileName ?? scan.DisplayName ?? string.Empty))
        .ThenBy(scan => scan.MinnexItemId, StringComparer.Ordinal)
        .ToArray();

    var sessions = new List<Session>();
    var current = new List<Scan>();
    void Close()
    {
      if (current.Count > 0)
      {
        var anyAuto = current.Any(scan => scan.IsAutoScan);
        var anyManualOnly = current.Any(scan => !scan.IsAutoScan && scan.HasManualIntent);
        var sourceKind = anyAuto && anyManualOnly ? "mixed" : anyManualOnly ? "manual" : "scan";
        sessions.Add(new Session(current[0].MinnexItemId, current[0].ScannerKey, current[0].ScanTime, current.ToArray(), sourceKind));
        current = new List<Scan>();
      }
    }

    foreach (var scan in ordered)
    {
      if (current.Count > 0)
      {
        var previous = current[^1];
        var sameKind = previous.IsAutoScan == scan.IsAutoScan;
        if (!sameKind || previous.ScannerKey != scan.ScannerKey || (previous.ScanTime is null) != (scan.ScanTime is null)
            || (scan.ScanTime is { } now && previous.ScanTime is { } before && now - before > SessionGap))
        {
          Close();
        }
      }

      current.Add(scan);
    }

    Close();
    return sessions;
  }

  private static Dictionary<string, DateTime> ReadNonFolderCopyCaptureTimes(SqliteConnection connection, IReadOnlyCollection<string> itemIds)
  {
    var result = new Dictionary<string, DateTime>(StringComparer.Ordinal);
    if (itemIds.Count == 0)
    {
      return result;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.minnex_item_id, ct.local_time, ct.precision,
               CASE ct.source WHEN 'camera' THEN 1 WHEN 'sidecar' THEN 2 WHEN 'file_name' THEN 3 WHEN 'file_date' THEN 4 ELSE 5 END AS rank
        FROM json_each($ids) AS wanted
        CROSS JOIN file_copies AS c ON c.minnex_item_id = wanted.value AND c.active_revision_id IS NOT NULL
        JOIN file_copy_capture_times AS ct ON ct.revision_id = c.active_revision_id
        WHERE ct.source NOT IN ('folder', 'copy', 'none') AND ct.precision IN ('datetime', 'date')
        ORDER BY c.minnex_item_id, rank;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemIds));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var itemId = reader.GetString(0);
      if (result.ContainsKey(itemId))
      {
        continue;
      }

      if (ScanTime(reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)) is { } parsed)
      {
        result[itemId] = parsed;
      }
    }

    return result;
  }

  /// <summary>The scanner of a scan: its make and model, else the scanning program, else its source folder.</summary>
  internal static string ScannerKey(string? make, string? model, string? program, string? sourceFolder)
  {
    if (!string.IsNullOrWhiteSpace(model))
    {
      var first = make?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
      return first is null || first.Equals("Apple", StringComparison.OrdinalIgnoreCase) || model.Contains(first, StringComparison.OrdinalIgnoreCase)
          ? model.Trim()
          : $"{first} {model.Trim()}";
    }

    return !string.IsNullOrWhiteSpace(program) ? program.Trim() : string.IsNullOrWhiteSpace(sourceFolder) ? "Scans" : sourceFolder.Trim();
  }

  private static DateTime? ScanTime(string? capturedAt, string? precision)
  {
    if (capturedAt is null || precision is not ("datetime" or "date"))
    {
      return null;
    }

    return DateTime.TryParse(capturedAt.Length > 19 ? capturedAt[..19] : capturedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
        ? (precision == "date" ? time.Date : time)
        : null;
  }

  private static (string? Kind, JsonObject? Date) DateOf(
      string? kind, string? local, string? date, string? precision, int? year, int? month, string? season, int? fromYear, int? toYear, string? how, string? hint, string? agePersonId, int? ageMonths)
  {
    switch (kind)
    {
      case "rough" when precision is not null:
        var rough = new JsonObject { ["kind"] = "rough", ["precision"] = precision, ["how"] = how };
        if (year is not null)
        {
          rough["year"] = year;
        }

        if (month is not null)
        {
          rough["month"] = month;
        }

        if (season is not null)
        {
          rough["season"] = season;
        }

        if (fromYear is not null)
        {
          rough["fromYear"] = fromYear;
          rough["toYear"] = toYear;
        }

        if (hint is not null)
        {
          rough["hint"] = hint;
        }

        if (agePersonId is not null)
        {
          rough["agePersonId"] = agePersonId;
          rough["ageMonths"] = ageMonths;
        }

        return ("rough", rough);
      case "datetime" when local is not null:
        return ("exact", new JsonObject { ["kind"] = "datetime", ["at"] = local });
      case "date" when date is not null:
        return ("exact", new JsonObject { ["kind"] = "date", ["date"] = date });
      default:
        return (null, null);
    }
  }

  /// <summary>The people and named pets in each photo, largest face first, and how many faces wait for a name; hidden persons are excluded.</summary>
  private static Dictionary<string, (JsonObject[] Named, int Unnamed)> People(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var result = new Dictionary<string, (JsonObject[] Named, int Unnamed)>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0 || !Exists(connection, "persons"))
    {
      return result;
    }

    var named = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
    var unnamed = new Dictionary<string, int>(StringComparer.Ordinal);

    void AddPerson(string itemId, string personId, string? name, string? born, string? died, string kind)
    {
      if (!named.TryGetValue(itemId, out var list))
      {
        named[itemId] = list = new List<JsonObject>();
      }

      if (list.All(person => person["personId"]!.GetValue<string>() != personId))
      {
        var entry = new JsonObject
        {
          ["personId"] = personId,
          ["name"] = name,
          ["born"] = born,
          ["died"] = died,
        };
        if (kind == "pet")
        {
          entry["kind"] = "pet";
        }

        list.Add(entry);
      }
    }

    if (Exists(connection, "faces") && Exists(connection, "face_people"))
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT f.minnex_item_id, person.id, person.name, person.born, person.died,
                 EXISTS (SELECT 1 FROM face_answers AS a WHERE a.face_id = f.id AND a.answer IN ('not_a_face', 'set_aside', 'none')),
                 COALESCE(f.px, 0), COALESCE(person.hidden, 0), COALESCE(person.kind, 'person')
          FROM faces AS f
          LEFT JOIN face_people AS p ON p.face_id = f.id
          LEFT JOIN persons AS person ON person.id = p.owner_person_id AND person.state = 'active' AND person.merged_into_person_id IS NULL
          WHERE f.state = 'current' AND f.kind = 'person' AND f.minnex_item_id IN (SELECT value FROM json_each($ids))
          ORDER BY COALESCE(f.px, 0) DESC, f.id;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var item = reader.GetString(0);
        if (reader.IsDBNull(1))
        {
          if (reader.GetInt64(5) == 0 && reader.GetInt64(6) >= 32)
          {
            unnamed[item] = unnamed.GetValueOrDefault(item) + 1;
          }

          continue;
        }

        if (reader.GetInt64(7) == 1)
        {
          continue;
        }

        AddPerson(
            item,
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(8));
      }
    }

    if (Exists(connection, "item_people"))
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT ip.minnex_item_id, p.id, p.name, p.born, p.died, COALESCE(p.kind, 'person')
          FROM json_each($ids) AS wanted
          CROSS JOIN item_people AS ip ON ip.minnex_item_id = wanted.value
          JOIN persons AS p ON p.id = ip.person_id AND p.state = 'active' AND p.merged_into_person_id IS NULL AND COALESCE(p.hidden, 0) = 0;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        AddPerson(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(5));
      }
    }

    if (Exists(connection, "pet_photos"))
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT pp.minnex_item_id, p.id, p.name, p.born, p.died
          FROM json_each($ids) AS wanted
          CROSS JOIN pet_photos AS pp ON pp.minnex_item_id = wanted.value
          JOIN persons AS p ON p.id = pp.pet_id AND p.state = 'active' AND p.merged_into_person_id IS NULL AND COALESCE(p.hidden, 0) = 0 AND p.kind = 'pet';
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        AddPerson(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            "pet");
      }
    }

    foreach (var id in minnexItemIds)
    {
      if (named.ContainsKey(id) || unnamed.ContainsKey(id))
      {
        result[id] = (named.GetValueOrDefault(id)?.ToArray() ?? Array.Empty<JsonObject>(), unnamed.GetValueOrDefault(id));
      }
    }

    return result;
  }

  internal const string ReadQuarterTurnsSql = """
      SELECT m.id, COALESCE(i.quarter_turns, 0)
      FROM json_each($ids) AS wanted
      CROSS JOIN minnex_items AS m ON m.id = wanted.value
      LEFT JOIN file_copy_revisions AS r ON r.id = m.shown_revision_id
      LEFT JOIN file_copy_intent AS i ON i.file_copy_id = COALESCE(r.file_copy_id, m.canonical_file_copy_id);
      """;

  private static Dictionary<string, int> QuarterTurns(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var result = new Dictionary<string, int>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0 || !Exists(connection, "file_copy_intent"))
    {
      return result;
    }

    using var command = connection.CreateCommand();
    command.CommandText = ReadQuarterTurnsSql;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var turns = reader.GetInt32(1);
      if (turns != 0)
      {
        result[reader.GetString(0)] = ((turns % 4) + 4) % 4;
      }
    }

    return result;
  }

  /// <summary>Builds the indexed candidate union for <see cref="Read"/> and <see cref="ScanIds"/>.</summary>
  internal static string CandidateUnionSql(bool hasProfiles, bool hasScanIntent)
  {
    const string ProfileBranch = """
        SELECT m.id
        FROM capture_profiles AS cp INDEXED BY idx_capture_profiles_scan
        JOIN minnex_items AS m INDEXED BY idx_minnex_items_shown_revision
          ON m.shown_revision_id = cp.revision_id AND m.state = 'active' AND m.shown_revision_id IS NOT NULL
        WHERE cp.origin_kind = 'scan' OR cp.source_kind = 'scan'
        """;
    const string IntentBranch = "SELECT si.minnex_item_id AS id FROM item_scan_intent AS si";
    if (hasProfiles && hasScanIntent)
    {
      return $"{ProfileBranch}\nUNION\n{IntentBranch}";
    }

    return hasProfiles ? ProfileBranch : IntentBranch;
  }

  internal static string ReadSql(bool hasProfiles, bool hasScanIntent, bool hasScanRejections, bool sensitive, bool hasCaptureTimes = false) => $"""
      WITH scan_candidates(id) AS (
          {CandidateUnionSql(hasProfiles, hasScanIntent)}
      )
      SELECT m.id, m.captured_at, m.captured_at_precision, m.camera_make, m.camera_model, {(hasProfiles ? "cp.origin_app" : "NULL")}, f.name, c.relative_path,
             t.kind, t.local_datetime, t.date, t.precision, t.year, t.month, t.season, t.year_from, t.year_to, t.how, t.hint, t.age_person_id, t.age_months,
             {(hasProfiles ? "cp.origin_kind, cp.source_kind" : "NULL, NULL")},
             {(hasScanIntent ? "(si.minnex_item_id IS NOT NULL)" : "0")},
             m.display_name, m.file_name, m.aspect_ratio,
             {(hasCaptureTimes ? "ct.local_time, ct.precision, ct.source" : "NULL, NULL, NULL")}
      FROM scan_candidates AS sc
      CROSS JOIN minnex_items AS m ON m.id = sc.id
      {(hasProfiles ? "LEFT JOIN capture_profiles AS cp ON cp.revision_id = m.shown_revision_id" : string.Empty)}
      {(hasScanIntent ? "LEFT JOIN item_scan_intent AS si ON si.minnex_item_id = m.id" : string.Empty)}
      {(hasScanRejections ? "LEFT JOIN item_scan_rejections AS sr ON sr.minnex_item_id = m.id" : string.Empty)}
      LEFT JOIN file_copies AS c ON c.id = m.canonical_file_copy_id
      LEFT JOIN source_folders AS f ON f.id = c.source_folder_id
      LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = m.id
      LEFT JOIN item_export_intent AS x ON x.minnex_item_id = m.id
      {(hasCaptureTimes ? "LEFT JOIN file_copy_capture_times AS ct ON ct.revision_id = m.shown_revision_id" : string.Empty)}
      {(sensitive ? "LEFT JOIN item_sensitivity AS s ON s.minnex_item_id = m.id" : string.Empty)}
      WHERE {(hasScanRejections ? "sr.minnex_item_id IS NULL AND " : string.Empty)}{ShownItems.Where("m.id")} AND x.minnex_item_id IS NULL
        {(sensitive ? $"AND ({ShownItems.FlaggedShown} OR NOT (COALESCE(s.out_of_sight, 0) = 1 OR COALESCE(s.state, '') IN ('blurred', 'needs_review') OR {ShownItems.UncheckedKeptOut("m.id")}))" : string.Empty)};
      """;

  internal static string ScanIdsSql(bool hasProfiles, bool hasScanIntent, bool hasScanRejections) => $"""
      SELECT sc.id
      FROM (
          {CandidateUnionSql(hasProfiles, hasScanIntent)}
      ) AS sc
      {(hasScanRejections ? "LEFT JOIN item_scan_rejections AS sr ON sr.minnex_item_id = sc.id WHERE sr.minnex_item_id IS NULL" : string.Empty)};
      """;

  private static HashSet<string> ScanIds(SqliteConnection connection)
  {
    var ids = new HashSet<string>(StringComparer.Ordinal);
    var hasProfiles = Exists(connection, "capture_profiles");
    var hasScanIntent = Exists(connection, "item_scan_intent");
    if (!hasProfiles && !hasScanIntent)
    {
      return ids;
    }

    var hasScanRejections = Exists(connection, "item_scan_rejections");
    using var command = connection.CreateCommand();
    command.CommandText = ScanIdsSql(hasProfiles, hasScanIntent, hasScanRejections);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  private static bool Exists(SqliteConnection connection, string table)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
    command.Parameters.AddWithValue("$name", table);
    return command.ExecuteScalar() is long found && found == 1;
  }
}
