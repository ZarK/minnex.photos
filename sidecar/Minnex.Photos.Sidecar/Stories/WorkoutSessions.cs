namespace Minnex.Photos.Sidecar.Stories;

/// <summary>The totals a source states itself, units normalised: metres and beats per minute.</summary>
public sealed record StatedNumbers(int? DistanceMetres = null, int? AscentMetres = null, int? HeartRateAverage = null, int? HeartRateMaximum = null)
{
  public static StatedNumbers None { get; } = new();
}

/// <summary>Where a source's name comes from, from the least to the most telling.</summary>
public enum NameKind
{
  /// <summary>The file's name: the source names itself nothing.</summary>
  FileName,

  /// <summary>A name the app wrote (an activity type, "Morning Run").</summary>
  Generated,

  /// <summary>A name the user wrote or changed.</summary>
  Authored,
}

/// <summary>
/// What the merge of sources into workouts knows about a source besides its numbers: the track file it came from,
/// where it comes from (<see cref="SourceOrigin"/>), the ids other exports of the same workout carry, the recording
/// device with its own id of the recording, how its offset was found, whether a structured field gave its sport,
/// where its name comes from, whether it was indoors, and the totals it states.
/// </summary>
public sealed record SourceTraits(string FileKey, SourceOrigin Origin)
{
  public IReadOnlyList<string> ExternalIds { get; init; } = [];

  public string? Device { get; init; }

  public string? Recording { get; init; }

  public OffsetSource OffsetSource { get; init; }

  public bool SportStructured { get; init; }

  public NameKind NameKind { get; init; }

  public bool? Indoor { get; init; }

  public StatedNumbers Stated { get; init; } = StatedNumbers.None;
}

/// <summary>
/// One export of a workout: a track file, or one record of a file of several (a summary row, a workout of an
/// export). <see cref="SourceKey"/> names it stably (its file's content, plus the record for a file of several),
/// so a workout keeps its id when sources come and go.
/// </summary>
public sealed record WorkoutSource(
    string SourceKey,
    TrackFormat Format,
    string Name,
    string AppLabel,
    WorkoutNumbers Numbers,
    int OffsetMinutes,
    int? EnergyKcal = null)
{
  private readonly SourceTraits? traits;

  public SourceTraits Traits
  {
    get => traits ?? new SourceTraits(SourceKey, OriginOf(Format));
    init => traits = value;
  }

  /// <summary>A summary without samples: it joins a session, but never gives its times or route.</summary>
  public bool IsSummary => Traits.Origin == SourceOrigin.Summary;

  /// <summary>Where a source of a format comes from when the file says nothing more.</summary>
  public static SourceOrigin OriginOf(TrackFormat format) => format switch
  {
    TrackFormat.SummaryCsv => SourceOrigin.Summary,
    TrackFormat.Fit or TrackFormat.SuuntoLog => SourceOrigin.Device,
    TrackFormat.Health => SourceOrigin.Record,
    _ => SourceOrigin.Converted,
  };
}

/// <summary>Which source gave a field of a workout, and by which rule.</summary>
public sealed record FieldChoice(string SourceKey, string Rule);

/// <summary>
/// One real session, whatever number of apps exported it. <see cref="Richest"/> is the source of its times and
/// route; each other field comes from the source the rules of <see cref="WorkoutMerge"/> choose, as
/// <see cref="Provenance"/> records.
/// </summary>
public sealed record Workout(string Id, WorkoutSource Richest, IReadOnlyList<WorkoutSource> Sources, int? EnergyKcal)
{
  public WorkoutNumbers Numbers { get; init; } = Richest.Numbers;

  public string Name { get; init; } = Richest.Name;

  public int OffsetMinutes { get; init; } = Richest.OffsetMinutes;

  public IReadOnlyDictionary<string, FieldChoice> Provenance { get; init; } = new Dictionary<string, FieldChoice>(StringComparer.Ordinal);

  public DateTime StartUtc => Numbers.StartUtc;

  public DateTime EndUtc => Numbers.EndUtc;

  /// <summary>The local date of the workout: its UTC start plus its offset.</summary>
  public DateOnly LocalDate => DateOnly.FromDateTime(StartUtc.AddMinutes(OffsetMinutes));
}

/// <summary>A stored workout as the merge sees it: its id and span, to give back to a session whose sources changed.</summary>
public sealed record StoredWorkoutSpan(string Id, DateTime StartUtc, DateTime EndUtc, string Sport);

/// <summary>
/// Keeps one workout per real session. Sources are one session when they carry the same id of another export, or
/// start within 120 s of each other, or overlap by at least 60% of the shorter one and start within 15 minutes of
/// each other; unless the sports are of different families (and the spans are not the same recording's), both have
/// routes that lie apart (a median of more than 200 m at the same moments, or more than 50 m for starts more than
/// 120 s apart), they are workouts of one file by one recorder, or the same device recorded both under different
/// ids. A source joins a workout only by matching its first
/// source (the anchor), so a chain of near matches never grows one session out of several.
/// </summary>
public static class WorkoutSessions
{
  public const double SameSessionSeconds = 120;
  public const double OverlapShare = 0.6;
  public const double OverlapStartSeconds = 15 * 60;
  public const double RoutesApartMetres = 200;
  public const double RoutesCloseMetres = 50;

  /// <summary>Route points at the same moments needed to compare two routes.</summary>
  public const int FewestComparedPoints = 5;

  public const double SameRecordingStartSeconds = 10;
  public const double SameRecordingEndSeconds = 60;

  /// <summary>
  /// Merges sources into workouts. Recordings and workout records come first, in start order; summaries after
  /// them, so a session with a route keeps its route and gains the summary as a source. A workout takes the
  /// permanent id most of its sources had in <paramref name="priorIds"/> (source key to workout id); else the id
  /// its sources' external ids name in <paramref name="externalIds"/>; else the id of a workout in
  /// <paramref name="stored"/> that no source names any more and that was the same session; else
  /// <paramref name="newId"/>.
  /// </summary>
  public static IReadOnlyList<Workout> Merge(
      IEnumerable<WorkoutSource> sources,
      IReadOnlyDictionary<string, string> priorIds,
      Func<string> newId,
      IReadOnlyDictionary<string, string>? externalIds = null,
      IReadOnlyList<StoredWorkoutSpan>? stored = null)
  {
    ArgumentNullException.ThrowIfNull(sources);
    ArgumentNullException.ThrowIfNull(priorIds);
    ArgumentNullException.ThrowIfNull(newId);
    var all = sources.ToArray();
    var ordered = all.Where(source => !source.IsSummary).OrderBy(source => source.Numbers.StartUtc).ThenBy(source => source.SourceKey, StringComparer.Ordinal)
        .Concat(all.Where(source => source.IsSummary).OrderBy(source => source.Numbers.StartUtc).ThenBy(source => source.SourceKey, StringComparer.Ordinal));

    var groups = new List<List<WorkoutSource>>();
    var byStart = new SortedSet<(long Ticks, int Index)>();
    var byExternalId = new Dictionary<string, int>(StringComparer.Ordinal);
    var window = TimeSpan.FromSeconds(OverlapStartSeconds).Ticks;
    foreach (var source in ordered)
    {
      var chosen = -1;
      var chosenRank = int.MaxValue;
      var chosenApart = double.MaxValue;
      foreach (var externalId in source.Traits.ExternalIds)
      {
        if (byExternalId.TryGetValue(externalId, out var index))
        {
          var apart = Math.Abs((groups[index][0].Numbers.StartUtc - source.Numbers.StartUtc).TotalSeconds);
          if (chosenRank > 0 || apart < chosenApart)
          {
            (chosen, chosenRank, chosenApart) = (index, 0, apart);
          }
        }
      }

      if (chosen < 0)
      {
        var ticks = source.Numbers.StartUtc.Ticks;
        foreach (var (_, index) in byStart.GetViewBetween((ticks - window, int.MinValue), (ticks + window, int.MaxValue)))
        {
          var group = groups[index];
          if (Rank(source, group[0]) is not { } rank || group.Any(member => Vetoed(source, member)))
          {
            continue;
          }

          var apart = Math.Abs((group[0].Numbers.StartUtc - source.Numbers.StartUtc).TotalSeconds);
          if (rank < chosenRank || (rank == chosenRank && apart < chosenApart))
          {
            (chosen, chosenRank, chosenApart) = (index, rank, apart);
          }
        }
      }

      if (chosen < 0)
      {
        chosen = groups.Count;
        groups.Add([source]);
        byStart.Add((source.Numbers.StartUtc.Ticks, chosen));
      }
      else
      {
        groups[chosen].Add(source);
      }

      foreach (var externalId in source.Traits.ExternalIds)
      {
        byExternalId.TryAdd(externalId, chosen);
      }
    }

    var ids = AssignIds(groups, priorIds, externalIds ?? new Dictionary<string, string>(StringComparer.Ordinal), stored ?? [], newId);
    return groups
        .Select((members, index) => WorkoutMerge.Build(ids[index], members))
        .OrderBy(workout => workout.StartUtc)
        .ThenBy(workout => workout.Id, StringComparer.Ordinal)
        .ToArray();
  }

  /// <summary>
  /// How a source matches an anchor: 1 when they start within 120 s, 2 when they overlap by at least 60% of the
  /// shorter one and start within 15 minutes; null when they do not match.
  /// </summary>
  public static int? Rank(WorkoutSource source, WorkoutSource anchor)
  {
    var apart = Math.Abs((source.Numbers.StartUtc - anchor.Numbers.StartUtc).TotalSeconds);
    if (apart <= SameSessionSeconds)
    {
      return 1;
    }

    return apart <= OverlapStartSeconds && OverlapOfShorter(source.Numbers.StartUtc, source.Numbers.EndUtc, anchor.Numbers.StartUtc, anchor.Numbers.EndUtc) >= OverlapShare ? 2 : null;
  }

  /// <summary>The share of the shorter span that the two spans have in common; 0 when either has no length.</summary>
  public static double OverlapOfShorter(DateTime startA, DateTime endA, DateTime startB, DateTime endB)
  {
    var shorter = Math.Min((endA - startA).TotalSeconds, (endB - startB).TotalSeconds);
    if (shorter <= 0)
    {
      return 0;
    }

    var common = (Min(endA, endB) - Max(startA, startB)).TotalSeconds;
    return Math.Max(0, common) / shorter;
  }

  /// <summary>
  /// Whether two sources cannot be one session: sports of different families, the same file and recorder, one
  /// device's two recordings, or routes apart.
  /// </summary>
  public static bool Vetoed(WorkoutSource a, WorkoutSource b)
  {
    // Two services may name one session's sport differently (running and elliptical): sources that start within
    // 10 s of each other and end within a minute are one recording whatever their sports say.
    if (!WorkoutSports.Compatible(a.Numbers.Sport, b.Numbers.Sport) && !SameRecordingSpan(a, b))
    {
      return true;
    }

    // Workouts of one list by one recorder (one device's workouts in a health store's export) are separate
    // sessions. Summary rows may repeat a session in one list (two apps' copies in a health store), so they may join.
    if (!a.IsSummary && !b.IsSummary
        && string.Equals(a.Traits.FileKey, b.Traits.FileKey, StringComparison.Ordinal) && string.Equals(a.AppLabel, b.AppLabel, StringComparison.Ordinal))
    {
      return true;
    }

    if (a.Traits.Device is { } device && string.Equals(device, b.Traits.Device, StringComparison.Ordinal)
        && !string.Equals(a.Traits.Recording, b.Traits.Recording, StringComparison.Ordinal))
    {
      return true;
    }

    if (MedianRouteApartMetres(a, b) is { } apart)
    {
      var startsApart = Math.Abs((a.Numbers.StartUtc - b.Numbers.StartUtc).TotalSeconds);
      return apart > RoutesApartMetres || (apart > RoutesCloseMetres && startsApart > SameSessionSeconds);
    }

    return false;
  }

  /// <summary>Whether two sources start within 10 s of each other and end within 60 s: the same recording's span.</summary>
  public static bool SameRecordingSpan(WorkoutSource a, WorkoutSource b) =>
      Math.Abs((a.Numbers.StartUtc - b.Numbers.StartUtc).TotalSeconds) <= SameRecordingStartSeconds
      && Math.Abs((a.Numbers.EndUtc - b.Numbers.EndUtc).TotalSeconds) <= SameRecordingEndSeconds;

  /// <summary>
  /// How far apart two routes lie: the median distance from each simplified point of the first to where the second
  /// was at the same moment (its full route, between its own first and last point). Null when either has no route
  /// or they share fewer than five moments.
  /// </summary>
  public static double? MedianRouteApartMetres(WorkoutSource a, WorkoutSource b)
  {
    if (!a.Numbers.HasRoute || !b.Numbers.HasRoute)
    {
      return null;
    }

    var other = new WorkoutRoute(b.Numbers.FullRoute);
    var first = other.Points[0].Seconds;
    var last = other.Points[^1].Seconds;
    var shift = (a.Numbers.StartUtc - b.Numbers.StartUtc).TotalSeconds;
    var points = a.Numbers.SimplifiedRoute.Count >= FewestComparedPoints ? a.Numbers.SimplifiedRoute : a.Numbers.FullRoute;
    var distances = new List<double>(points.Count);
    foreach (var point in points)
    {
      var at = point.Seconds + shift;
      if (at < first || at > last)
      {
        continue;
      }

      distances.Add(GeoMath.Metres(new GeoPoint(point.Latitude, point.Longitude), other.At(at).Position));
    }

    if (distances.Count < FewestComparedPoints)
    {
      return null;
    }

    distances.Sort();
    return distances.Count % 2 == 1 ? distances[distances.Count / 2] : (distances[(distances.Count / 2) - 1] + distances[distances.Count / 2]) / 2;
  }

  private static string[] AssignIds(
      List<List<WorkoutSource>> groups,
      IReadOnlyDictionary<string, string> priorIds,
      IReadOnlyDictionary<string, string> externalIds,
      IReadOnlyList<StoredWorkoutSpan> stored,
      Func<string> newId)
  {
    var ids = new string?[groups.Count];
    var taken = new HashSet<string>(StringComparer.Ordinal);

    // Claims on ids: the prior ids of a group's sources come before the ids their external ids name; a claim held by
    // more of a group's sources comes first; then the earlier group.
    var claims = new List<(int Kind, int Count, int Group, string Id)>();
    for (var index = 0; index < groups.Count; index++)
    {
      foreach (var claim in groups[index].Select(source => priorIds.GetValueOrDefault(source.SourceKey)).OfType<string>().GroupBy(id => id, StringComparer.Ordinal))
      {
        claims.Add((0, claim.Count(), index, claim.Key));
      }

      foreach (var claim in groups[index].SelectMany(source => source.Traits.ExternalIds).Distinct(StringComparer.Ordinal)
          .Select(externalId => externalIds.GetValueOrDefault(externalId)).OfType<string>().GroupBy(id => id, StringComparer.Ordinal))
      {
        claims.Add((1, claim.Count(), index, claim.Key));
      }
    }

    foreach (var (_, _, group, id) in claims
        .OrderBy(claim => claim.Kind)
        .ThenByDescending(claim => claim.Count)
        .ThenBy(claim => groups[claim.Group][0].Numbers.StartUtc)
        .ThenBy(claim => claim.Id, StringComparer.Ordinal))
    {
      if (ids[group] is null && taken.Add(id))
      {
        ids[group] = id;
      }
    }

    // A stored workout no source names any more gives its id back to the same session read from new files.
    var free = stored.Where(workout => !taken.Contains(workout.Id)).ToList();
    for (var index = 0; index < groups.Count && free.Count > 0; index++)
    {
      if (ids[index] is not null)
      {
        continue;
      }

      var anchor = groups[index][0];
      var match = free
          .Where(workout => WorkoutSports.Compatible(workout.Sport, anchor.Numbers.Sport)
              && (Math.Abs((workout.StartUtc - anchor.Numbers.StartUtc).TotalSeconds) <= SameSessionSeconds
                  || (Math.Abs((workout.StartUtc - anchor.Numbers.StartUtc).TotalSeconds) <= OverlapStartSeconds
                      && OverlapOfShorter(workout.StartUtc, workout.EndUtc, anchor.Numbers.StartUtc, anchor.Numbers.EndUtc) >= OverlapShare)))
          .OrderBy(workout => Math.Abs((workout.StartUtc - anchor.Numbers.StartUtc).TotalSeconds))
          .ThenBy(workout => workout.Id, StringComparer.Ordinal)
          .FirstOrDefault();
      if (match is not null)
      {
        ids[index] = match.Id;
        taken.Add(match.Id);
        free.Remove(match);
      }
    }

    // New sessions take new ids in time order.
    foreach (var index in Enumerable.Range(0, groups.Count).OrderBy(index => groups[index][0].Numbers.StartUtc).ThenBy(index => groups[index][0].SourceKey, StringComparer.Ordinal))
    {
      ids[index] ??= newId();
    }

    return ids!;
  }

  private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

  private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
