namespace Minnex.Photos.Sidecar.Stories;

/// <summary>One stop of a trip day: where a run of its photos was taken, the mean of their positions, and those photos.</summary>
public sealed record TripStop(GeoPoint Position, IReadOnlyList<string> Photos)
{
  public int Count => Photos.Count;
}

/// <summary>One day of a trip: its stops in the order they were reached, and the metres between its photos.</summary>
public sealed record TripLegDay(DateOnly Date, IReadOnlyList<TripStop> Stops, double Metres);

/// <summary>
/// The way a trip went, day by day, for the legs drawn between its days: the photos of each day with a position, in
/// capture order, fold into stops; a photo farther than <see cref="StopMetres"/> from the stop it would join starts
/// the next one. A day's metres add up the steps between its photos longer than <see cref="StepMetres"/>, so the
/// wobble of GPS in one spot adds nothing.
/// </summary>
public static class TripLegs
{
  /// <summary>A photo farther than this from its stop starts the next: a boat out to an island 14 km off is a stop of its own.</summary>
  public const double StopMetres = 5_000;
  public const double StepMetres = 1_000;

  /// <param name="photos">The trip's photos with a day and a position; any order.</param>
  public static IReadOnlyList<TripLegDay> Days(IEnumerable<(string Id, DateOnly Date, DateTime? Time, GeoPoint Position)> photos)
  {
    var days = new List<TripLegDay>();
    foreach (var day in photos.GroupBy(photo => photo.Date).OrderBy(group => group.Key))
    {
      var stops = new List<(GeoPoint Anchor, double Latitude, double Longitude, List<string> Photos)>();
      var metres = 0.0;
      GeoPoint? last = null;
      foreach (var photo in day.OrderBy(photo => photo.Time ?? DateTime.MaxValue))
      {
        if (last is { } previous && GeoMath.Metres(previous, photo.Position) is var step and > StepMetres)
        {
          metres += step;
        }

        last = photo.Position;
        if (stops.Count > 0 && GeoMath.Metres(stops[^1].Anchor, photo.Position) <= StopMetres)
        {
          var stop = stops[^1];
          stop.Photos.Add(photo.Id);
          stops[^1] = (stop.Anchor, stop.Latitude + photo.Position.Latitude, stop.Longitude + photo.Position.Longitude, stop.Photos);
        }
        else
        {
          stops.Add((photo.Position, photo.Position.Latitude, photo.Position.Longitude, [photo.Id]));
        }
      }

      days.Add(new TripLegDay(day.Key, stops.Select(stop => new TripStop(new GeoPoint(stop.Latitude / stop.Photos.Count, stop.Longitude / stop.Photos.Count), stop.Photos)).ToArray(), metres));
    }

    return days;
  }
}
