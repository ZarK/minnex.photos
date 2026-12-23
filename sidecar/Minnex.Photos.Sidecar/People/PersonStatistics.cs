namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// One year of a person's life line: their photos that year, and the minnex item that shows them with the face region
/// to crop (null when it is a photo of them without a region).
/// </summary>
public sealed record PersonYear(int Year, int Count, int Item, Portrait? Face);

/// <summary>One top place on a person page: canonical place id, display name, and non-veiled photo count.</summary>
public readonly record struct PersonPlaceCount(string Id, string Name, int Count);

/// <summary>
/// What a person page shows about someone's photos: how many minnex items they are in that are not veiled for them, the
/// first and last capture year, the people most often in the same minnex items, the places, and one entry per year.
/// </summary>
public sealed record PersonStatisticsResult(
        int Person,
        int PhotoCount,
        int? FirstYear,
        int? LastYear,
        IReadOnlyList<(int Person, int Count)> OftenWith,
        IReadOnlyList<PersonPlaceCount> Places,
        IReadOnlyList<PersonYear> Years);

public static class PersonStatistics
{
  public const int MaximumOftenWith = 8;
  public const int MaximumPlaces = 10;

  /// <summary>
  /// A person's statistics over the minnex items they are in (by face, face region or tag) that are not veiled for them:
  /// a photo out of sight counts nowhere, so the page says no more than the photos it can show. Hidden persons are never
  /// "often with". Each year's picture is their best face that year by portrait score (preferring detected faces over
  /// unmatched metadata regions), else a photo of them alone that year, else any photo of them that year.
  /// </summary>
  public static PersonStatisticsResult For(
          FaceLearningSession session,
          int person,
          Func<int, bool> isVeiled,
          IReadOnlySet<int>? hiddenPersons = null,
          Func<IReadOnlyList<int>, IReadOnlyDictionary<int, (string Id, string Name)>>? placesOf = null,
          Func<int, FaceFitBand?>? fitBandOf = null,
          Func<int, bool>? hasConflictOf = null)
  {
    var counted = placesOf is null ? null : new List<int>();
    var count = 0;
    var with = new Dictionary<int, int>();
    var places = new Dictionary<string, (string Name, int Count)>(StringComparer.Ordinal);
    var years = new SortedDictionary<int, (int Count, Portrait? Face, int Alone, int Any)>();
    for (var item = 0; item < session.Items.Count; item++)
    {
      var people = session.ItemPeople[item];
      if (!Array.Exists(people, presence => presence.Person == person) || isVeiled(item))
      {
        continue;
      }

      count++;
      counted?.Add(item);
      foreach (var presence in people)
      {
        if (presence.Person != person && !(hiddenPersons?.Contains(presence.Person) ?? false))
        {
          with[presence.Person] = with.GetValueOrDefault(presence.Person) + 1;
        }
      }

      if (session.Items[item].CaptureTime is not { } time)
      {
        continue;
      }

      var entry = years.GetValueOrDefault(time.Year, (0, null, -1, -1));
      entry.Count++;
      foreach (var region in PersonPortraits.RegionsIn(session, item, fitBandOf, hasConflictOf))
      {
        if (region.Person == person && (entry.Face is not { } held || PersonPortraits.IsBetter(region, held)))
        {
          entry.Face = region;
        }
      }

      if (entry.Alone < 0 && people.Length == 1)
      {
        entry.Alone = item;
      }

      if (entry.Any < 0)
      {
        entry.Any = item;
      }

      years[time.Year] = entry;
    }

    if (placesOf is not null && counted!.Count > 0)
    {
      foreach (var place in placesOf(counted).Values)
      {
        if (place.Id.Length > 0 && place.Name.Length > 0)
        {
          var current = places.TryGetValue(place.Id, out var existing) ? existing : (Name: place.Name, Count: 0);
          places[place.Id] = (current.Name, current.Count + 1);
        }
      }
    }

    return new PersonStatisticsResult(
            person,
            count,
            years.Count == 0 ? null : years.Keys.First(),
            years.Count == 0 ? null : years.Keys.Last(),
            [.. with.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key).Take(MaximumOftenWith).Select(entry => (entry.Key, entry.Value))],
            [.. places
                    .OrderByDescending(entry => entry.Value.Count)
                    .ThenBy(entry => entry.Value.Name, StringComparer.Ordinal)
                    .ThenBy(entry => entry.Key, StringComparer.Ordinal)
                    .Take(MaximumPlaces)
                    .Select(entry => new PersonPlaceCount(entry.Key, entry.Value.Name, entry.Value.Count))],
            [.. years.Select(entry => entry.Value.Face is { } face
                    ? new PersonYear(entry.Key, entry.Value.Count, face.Item, face)
                    : new PersonYear(entry.Key, entry.Value.Count, entry.Value.Alone >= 0 ? entry.Value.Alone : entry.Value.Any, null))]);
  }
}
