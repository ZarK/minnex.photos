namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The fields of one workout from its sources, each from the source a rule chooses, not all from one "richest"
/// source:
/// <list type="bullet">
/// <item>route: the source with the most positioned points; on a tie a device's own file first, then FIT, TCX,
/// GPX;</item>
/// <item>times: from the route's source; a summary never moves them;</item>
/// <item>distance: a total the recorder states, else the route's, else any stated total;</item>
/// <item>heart rate: a source whose readings cover at least 80% of the workout gives its stated average and maximum
/// (else its readings'); else any stated values; else the best readings'. The route's points take their heart rate
/// from that source's readings when the route has none;</item>
/// <item>ascent: a total the recorder states (barometric), else the route's, else any stated;</item>
/// <item>energy: the recorder's, else any;</item>
/// <item>sport: the most specific a structured field names, else the most specific from free text;</item>
/// <item>name: one the user wrote, else one the app wrote, else the file's;</item>
/// <item>offset: the most certain (recorded local time, a named zone, else the zone the import works out).</item>
/// </list>
/// </summary>
public static class WorkoutMerge
{
  /// <summary>Route heart rate from another source's reading within this many seconds of a route point.</summary>
  public const int HeartRateNearSeconds = 5;

  public static Workout Build(string id, IReadOnlyList<WorkoutSource> members)
  {
    ArgumentNullException.ThrowIfNull(id);
    ArgumentNullException.ThrowIfNull(members);
    if (members.Count == 0)
    {
      throw new ArgumentException("A workout has at least one source.", nameof(members));
    }

    var provenance = new Dictionary<string, FieldChoice>(StringComparer.Ordinal);
    var route = members
        .Where(source => source.Numbers.HasRoute)
        .OrderByDescending(source => source.Numbers.FullRoute.Count)
        .ThenByDescending(RouteRank)
        .ThenBy(source => source.SourceKey, StringComparer.Ordinal)
        .FirstOrDefault();
    var primary = route
        ?? members.Where(source => !source.IsSummary)
            .OrderByDescending(source => source.Numbers.PointCount)
            .ThenByDescending(RouteRank)
            .ThenBy(source => source.SourceKey, StringComparer.Ordinal)
            .FirstOrDefault()
        ?? members[0];
    if (route is not null)
    {
      provenance["route"] = new FieldChoice(route.SourceKey, "most_points");
    }

    provenance["times"] = new FieldChoice(primary.SourceKey, route is not null ? "route" : primary.IsSummary ? "summary" : "recording");
    var duration = primary.Numbers.DurationSeconds;

    // Preference among sources that give the same kind of value: the recorder's own files and records, then the
    // primary source, then the rest; the source key keeps the choice stable.
    IOrderedEnumerable<WorkoutSource> Preferred(IEnumerable<WorkoutSource> sources) => sources
        .OrderBy(source => StatesRecorderTotals(source) ? 0 : 1)
        .ThenBy(source => ReferenceEquals(source, primary) ? 0 : 1)
        .ThenBy(source => source.SourceKey, StringComparer.Ordinal);

    var distance = primary.Numbers.DistanceMetres;
    if (Preferred(members.Where(source => StatesRecorderTotals(source) && source.Traits.Stated.DistanceMetres > 0)).FirstOrDefault() is { } recorderDistance)
    {
      distance = recorderDistance.Traits.Stated.DistanceMetres!.Value;
      provenance["distance"] = new FieldChoice(recorderDistance.SourceKey, "stated");
    }
    else if (route?.Numbers.RouteDistanceMetres is > 0 and { } routeDistance)
    {
      distance = routeDistance;
      provenance["distance"] = new FieldChoice(route.SourceKey, "route");
    }
    else if (Preferred(members.Where(source => source.Traits.Stated.DistanceMetres > 0)).FirstOrDefault() is { } statedDistance)
    {
      distance = statedDistance.Traits.Stated.DistanceMetres!.Value;
      provenance["distance"] = new FieldChoice(statedDistance.SourceKey, "summary");
    }

    int? ascent = null;
    if (Preferred(members.Where(source => StatesRecorderTotals(source) && source.Traits.Stated.AscentMetres > 0)).FirstOrDefault() is { } recorderAscent)
    {
      ascent = recorderAscent.Traits.Stated.AscentMetres;
      provenance["ascent"] = new FieldChoice(recorderAscent.SourceKey, "stated");
    }
    else if (route?.Numbers.RouteAscentMetres is { } routeAscent)
    {
      ascent = routeAscent;
      provenance["ascent"] = new FieldChoice(route.SourceKey, "route");
    }
    else if (Preferred(members.Where(source => source.Traits.Stated.AscentMetres > 0)).FirstOrDefault() is { } statedAscent)
    {
      ascent = statedAscent.Traits.Stated.AscentMetres;
      provenance["ascent"] = new FieldChoice(statedAscent.SourceKey, "summary");
    }

    int? heartRateAverage = null;
    int? heartRateMaximum = null;
    WorkoutSource? heartRateSource = null;
    var covering = members
        .Where(source => WorkoutSummarizer.CoversSpan(source.Numbers.HeartRateSamples, duration))
        .OrderByDescending(source => Math.Min(source.Numbers.HeartRateSamples!.CoveredSeconds, duration))
        .ThenBy(source => ReferenceEquals(source, route) ? 0 : 1)
        .ThenBy(source => StatesRecorderTotals(source) ? 0 : 1)
        .ThenBy(source => source.SourceKey, StringComparer.Ordinal)
        .FirstOrDefault();
    if (covering is not null)
    {
      // Its own values: the ones it states, else its readings'.
      heartRateSource = covering;
      heartRateAverage = covering.Numbers.HeartRateAverage;
      heartRateMaximum = covering.Numbers.HeartRateMaximum;
      provenance["heartRate"] = new FieldChoice(covering.SourceKey, covering.Traits.Stated.HeartRateAverage is > 0 ? "stated_with_readings" : "readings");
    }
    else if (members
        .Where(source => source.Numbers.HeartRateAverage is > 0)
        .OrderBy(source => source.Traits.Stated.HeartRateAverage is > 0 ? 0 : 1)
        .ThenBy(source => StatesRecorderTotals(source) ? 0 : 1)
        .ThenBy(source => ReferenceEquals(source, primary) ? 0 : 1)
        .ThenByDescending(source => source.Numbers.HeartRateSamples?.CoveredSeconds ?? 0)
        .ThenBy(source => source.SourceKey, StringComparer.Ordinal)
        .FirstOrDefault() is { } stated)
    {
      // Any stated values, else the best of the readings that cover less.
      heartRateSource = stated.Numbers.HeartRateSamples is not null ? stated : null;
      heartRateAverage = stated.Numbers.HeartRateAverage;
      heartRateMaximum = stated.Numbers.HeartRateMaximum;
      provenance["heartRate"] = new FieldChoice(stated.SourceKey, stated.Traits.Stated.HeartRateAverage is > 0 || stated.Numbers.HeartRateSamples is null ? "stated" : "readings");
    }

    int? energy = null;
    if (Preferred(members.Where(source => source.EnergyKcal is > 0)).FirstOrDefault() is { } energySource)
    {
      energy = energySource.EnergyKcal;
      provenance["energy"] = new FieldChoice(energySource.SourceKey, StatesRecorderTotals(energySource) ? "stated" : "summary");
    }

    var sportSource = members
        .OrderBy(source => source.Traits.SportStructured ? 0 : 1)
        .ThenByDescending(source => WorkoutSports.SpecificityOf(source.Numbers.Sport))
        .ThenBy(source => ReferenceEquals(source, primary) ? 0 : 1)
        .ThenBy(source => source.SourceKey, StringComparer.Ordinal)
        .First();
    var sport = sportSource.Numbers.Sport;
    if (!sportSource.Traits.SportStructured || sport == WorkoutSports.Other)
    {
      // A text-derived sport never overrides a structured one; among text-derived sports the most specific wins.
      sportSource = members
          .OrderByDescending(source => WorkoutSports.SpecificityOf(source.Numbers.Sport))
          .ThenBy(source => source.Traits.SportStructured ? 0 : 1)
          .ThenBy(source => ReferenceEquals(source, primary) ? 0 : 1)
          .ThenBy(source => source.SourceKey, StringComparer.Ordinal)
          .First();
      sport = sportSource.Numbers.Sport;
    }

    provenance["sport"] = new FieldChoice(sportSource.SourceKey, sportSource.Traits.SportStructured ? "structured" : "text");

    var nameSource = members
        .OrderByDescending(source => source.Traits.NameKind)
        .ThenBy(source => ReferenceEquals(source, primary) ? 0 : 1)
        .ThenBy(source => source.SourceKey, StringComparer.Ordinal)
        .First();
    provenance["name"] = new FieldChoice(nameSource.SourceKey, nameSource.Traits.NameKind switch
    {
      NameKind.Authored => "user",
      NameKind.Generated => "app",
      _ => "file",
    });

    var offsetSource = members
        .OrderByDescending(source => source.Traits.OffsetSource)
        .ThenBy(source => ReferenceEquals(source, primary) ? 0 : 1)
        .ThenBy(source => source.SourceKey, StringComparer.Ordinal)
        .First();
    provenance["offset"] = new FieldChoice(offsetSource.SourceKey, offsetSource.Traits.OffsetSource switch
    {
      OffsetSource.Recorded => "recorded",
      OffsetSource.Named => "zone",
      _ => "estimated",
    });

    var numbers = primary.Numbers with
    {
      Sport = sport,
      DistanceMetres = distance,
      AscentMetres = ascent,
      HeartRateAverage = heartRateAverage,
      HeartRateMaximum = heartRateMaximum,
    };
    if (route is not null && heartRateSource is not null && !ReferenceEquals(heartRateSource, route)
        && route.Numbers.FullRoute.All(point => point.HeartRate is null) && heartRateSource.Numbers.FullRoute.Any(point => point.HeartRate is not null))
    {
      var full = WithHeartRateOf(route, heartRateSource);
      numbers = numbers with { FullRoute = full, SimplifiedRoute = WorkoutSummarizer.WithHeartRate(route.Numbers.SimplifiedRoute, full) };
      provenance["routeHeartRate"] = new FieldChoice(heartRateSource.SourceKey, "readings_by_time");
    }

    return new Workout(id, primary, members, energy)
    {
      Numbers = numbers,
      Name = nameSource.Name,
      OffsetMinutes = offsetSource.OffsetMinutes,
      Provenance = provenance,
    };
  }

  /// <summary>
  /// Whether a source's own totals are the recorder's: a FIT session (a watch's, or a converter's copy of a health
  /// store's), a device's own log or session, a health store's workout record.
  /// </summary>
  public static bool StatesRecorderTotals(WorkoutSource source) =>
      source.Traits.Origin is SourceOrigin.Device or SourceOrigin.Record || TrackFiles.StatesRecorderTotals(source.Format);

  /// <summary>How much a source's route is worth on a tie of points: a device's own file, then FIT, TCX, GPX.</summary>
  private static int RouteRank(WorkoutSource source) =>
      (source.Traits.Origin == SourceOrigin.Device ? 10 : 0) + source.Format switch
      {
        TrackFormat.Fit or TrackFormat.SuuntoLog => 4,
        TrackFormat.Health => 3,
        TrackFormat.Tcx => 2,
        TrackFormat.Gpx => 1,
        _ => 0,
      };

  /// <summary>The route's points, each with the heart rate another source read nearest to it in time (within 5 s).</summary>
  private static RoutePoint[] WithHeartRateOf(WorkoutSource route, WorkoutSource readings)
  {
    var shift = (int)Math.Round((route.Numbers.StartUtc - readings.Numbers.StartUtc).TotalSeconds);
    var beats = readings.Numbers.FullRoute.Where(point => point.HeartRate is not null).Select(point => (Seconds: point.Seconds - shift, Beats: point.HeartRate!.Value)).OrderBy(reading => reading.Seconds).ToArray();
    var times = beats.Select(reading => reading.Seconds).ToArray();
    var points = new RoutePoint[route.Numbers.FullRoute.Count];
    for (var index = 0; index < points.Length; index++)
    {
      var point = route.Numbers.FullRoute[index];
      var at = Array.BinarySearch(times, point.Seconds);
      var nearest = at >= 0 ? at : ~at;
      int? heartRate = null;
      var best = int.MaxValue;
      for (var candidate = Math.Max(0, nearest - 1); candidate <= Math.Min(beats.Length - 1, nearest); candidate++)
      {
        var apart = Math.Abs(beats[candidate].Seconds - point.Seconds);
        if (apart <= HeartRateNearSeconds && apart < best)
        {
          best = apart;
          heartRate = beats[candidate].Beats;
        }
      }

      points[index] = point with { HeartRate = heartRate };
    }

    return points;
  }
}
