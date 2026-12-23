namespace Minnex.Photos.Sidecar.People;

public enum WorkplaceSiteKind : byte
{
  Office,
  Cabin,
  Other,
}

/// <summary>One place of a workplace, with the people who worked there and their stints ("YYYY-MM" months, either open).</summary>
public sealed record WorkplaceSite(
        int Id,
        int Workplace,
        WorkplaceSiteKind Kind,
        double Latitude,
        double Longitude,
        IReadOnlyList<(int Person, string? FromMonth, string? ToMonth)> Stints);

/// <summary>
/// One person at one place for a span of years (either end open). Place is the home record's id, or the workplace
/// place's id when <see cref="IsWorkplaceSite"/>.
/// </summary>
public sealed record PersonStay(
        int Person,
        int Place,
        bool IsWorkplaceSite,
        HomeKind Kind,
        double Latitude,
        double Longitude,
        int? FromYear,
        int? ToYear)
{
  public bool LivedThen(int year) => (FromYear is not { } from || from <= year) && (ToYear is not { } to || to >= year);
}

/// <summary>A move between one person's consecutive homes, shown from the year the later home starts.</summary>
public sealed record PersonMove(int Person, PersonStay From, PersonStay To)
{
  public int? Year => To.FromYear;
}

/// <summary>
/// The people map: where people lived and worked, year by year. Stays come from home records with a position (the
/// owner with the record's period, each member with their own period, else the record's) and from workplace places
/// (each person with their stint); one stay per person and place (the first). For the map only, a home stay without
/// an end ends in the year the same person's next home stay begins, when that begins later. Moves are between one
/// person's consecutive home stays more than 800 m apart. Each person gets a colour from a cycle of 10, in the order
/// people first appear among the stays.
/// </summary>
public static class PeopleMap
{
  public const double MoveDistanceM = 800;
  public const int PersonColours = 10;

  public static IReadOnlyList<PersonStay> Stays(
          IEnumerable<HomeRecord> homes,
          IEnumerable<WorkplaceSite> sites,
          Func<int, bool>? isLive = null,
          Func<int, int?>? diedYearOf = null)
  {
    var stays = new List<PersonStay>();
    var seen = new HashSet<(int, int, bool, int?, int?)>();
    void Add(PersonStay stay)
    {
      if (!(isLive?.Invoke(stay.Person) ?? true))
      {
        return;
      }

      if (stay.ToYear is null && diedYearOf?.Invoke(stay.Person) is { } diedYear)
      {
        stay = stay with { ToYear = diedYear };
      }

      if (seen.Add((stay.Person, stay.Place, stay.IsWorkplaceSite, stay.FromYear, stay.ToYear)))
      {
        stays.Add(stay);
      }
    }

    foreach (var home in homes)
    {
      foreach (var stay in home.Stays)
      {
        Add(new PersonStay(stay.Person, home.Id, false, home.Kind, home.Latitude, home.Longitude, YearOf(stay.FromMonth), YearOf(stay.ToMonth)));
      }
    }

    foreach (var site in sites)
    {
      var kind = site.Kind switch
      {
        WorkplaceSiteKind.Cabin => HomeKind.Cabin,
        WorkplaceSiteKind.Other => HomeKind.Other,
        _ => HomeKind.Work,
      };
      foreach (var (person, from, to) in site.Stints)
      {
        Add(new PersonStay(person, site.Id, true, kind, site.Latitude, site.Longitude, YearOf(from), YearOf(to)));
      }
    }

    for (var i = 0; i < stays.Count; i++)
    {
      var stay = stays[i];
      if (stay.Kind != HomeKind.Home || stay.ToYear is not null)
      {
        continue;
      }

      var next = HomesOf(stays, stay.Person).SkipWhile(other => !ReferenceEquals(other, stay)).Skip(1).FirstOrDefault();
      if (next?.FromYear is { } start && (stay.FromYear is not { } from || start > from))
      {
        stays[i] = stay with { ToYear = start };
      }
    }

    return stays;
  }

  public static IReadOnlyList<PersonMove> Moves(IReadOnlyList<PersonStay> stays)
  {
    var moves = new List<PersonMove>();
    foreach (var person in stays.Where(stay => stay.Kind == HomeKind.Home).Select(stay => stay.Person).Distinct())
    {
      var homes = HomesOf(stays, person).ToArray();
      for (var k = 1; k < homes.Length; k++)
      {
        if (GeoDistance.Metres(homes[k - 1].Latitude, homes[k - 1].Longitude, homes[k].Latitude, homes[k].Longitude) > MoveDistanceM)
        {
          moves.Add(new PersonMove(person, homes[k - 1], homes[k]));
        }
      }
    }

    return moves;
  }

  /// <summary>Each person's colour, as an index into a cycle of 10, in the order people first appear among the stays.</summary>
  public static IReadOnlyDictionary<int, int> Colours(IReadOnlyList<PersonStay> stays)
  {
    var colours = new Dictionary<int, int>();
    foreach (var stay in stays)
    {
      colours.TryAdd(stay.Person, colours.Count % PersonColours);
    }

    return colours;
  }

  // A person's home stays by start; a stay without a start comes first.
  private static IEnumerable<PersonStay> HomesOf(IReadOnlyList<PersonStay> stays, int person) =>
          stays.Where(stay => stay.Person == person && stay.Kind == HomeKind.Home).OrderBy(stay => stay.FromYear ?? int.MinValue);

  private static int? YearOf(string? month) =>
          !string.IsNullOrEmpty(month) && month.Length >= 4 && int.TryParse(month.AsSpan(0, 4), out var year) ? year : null;
}
