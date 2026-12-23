namespace Minnex.Photos.Sidecar.People;

public enum HomeKind : byte
{
  Home,
  Cabin,
  Work,
  School,
  Other,
}

/// <summary>One person's stay at a home record, with optional start and end months ("YYYY-MM").</summary>
public readonly record struct HomeStay(int Person, string? FromMonth = null, string? ToMonth = null);

/// <summary>
/// A home, cabin, school, workplace or other physical place, with a position, a radius in metres, and per-person stays.
/// </summary>
public sealed record HomeRecord(
        int Id,
        HomeKind Kind,
        double Latitude,
        double Longitude,
        double RadiusM,
        IReadOnlyList<HomeStay> Stays)
{
  /// <summary>Default radius by kind: home 80 m, cabin 150 m, work 150 m, school 200 m, other 120 m.</summary>
  public static double DefaultRadius(HomeKind kind) => kind switch
  {
    HomeKind.Home => 80,
    HomeKind.Cabin => 150,
    HomeKind.Work => 150,
    HomeKind.School => 200,
    _ => 120,
  };
}

/// <summary>A period in months; either end may be open (null).</summary>
public readonly record struct MonthSpan(string? From, string? To);

/// <summary>A person who probably lived at a home: its owner's partner, or a child of anyone who lived there.</summary>
public sealed record HomeSuggestion(int HomeId, int Person, bool IsChild, MonthSpan Span, int ViaPerson, RelationshipKind ViaKind)
{
  /// <summary>The suggestion key "homeId|personId", as a dismissal stores it.</summary>
  public string Key => $"{HomeId}|{Person}";
}

/// <summary>A person who may have lived at a person's home, and whether the form ticks them by default.</summary>
public readonly record struct HouseholdCandidate(int Person, RelationshipKind Relation, bool OnByDefault, bool IsChild);

public static class Households
{
  public const int AdultAge = 18;

  /// <summary>
  /// A child's years at a family home: from the later of their birth month and the home's start (the birth month
  /// when the home has no start) to the earlier of the month they turn 18 and the home's end (the 18th-birthday
  /// month when the home has no end). A year alone counts from January of the birth year to December of the
  /// year they turn 18. Null when that is empty (born after the home ended). Without a birth value, the home's
  /// period.
  /// </summary>
  public static MonthSpan? ChildSpan(LifeDate? born, string? homeFrom, string? homeTo)
  {
    if (born is not { } birth)
    {
      return new MonthSpan(Empty(homeFrom), Empty(homeTo));
    }

    var bornMonth = birth.MonthAsStart;
    var adult = new LifeDate(birth.Year + AdultAge, birth.Month, birth.Day).MonthAsEnd;
    var from = string.IsNullOrEmpty(homeFrom) || string.CompareOrdinal(bornMonth, MonthNumber.Start(homeFrom)) > 0 ? bornMonth : homeFrom;
    var to = string.IsNullOrEmpty(homeTo) || string.CompareOrdinal(adult, MonthNumber.End(homeTo)) < 0 ? adult : homeTo;
    return string.CompareOrdinal(MonthNumber.Start(from), MonthNumber.End(to)) > 0 ? null : new MonthSpan(from, to);
  }

  /// <summary>
  /// Who may have lived at a person's home: partners and children first (ticked; children as child members), then
  /// parents and siblings (not ticked). Stored links count; derived in-laws do not.
  /// </summary>
  public static IReadOnlyList<HouseholdCandidate> Candidates(RelationshipGraph graph, int owner, Func<int, bool>? isLive = null)
  {
    var family = graph.FamilyOf(owner);
    var seen = new HashSet<int> { owner };
    var result = new List<HouseholdCandidate>();
    void Add(IEnumerable<int> people, RelationshipKind relation, bool on, bool child)
    {
      foreach (var person in people)
      {
        if ((isLive?.Invoke(person) ?? true) && seen.Add(person))
        {
          result.Add(new HouseholdCandidate(person, relation, on, child));
        }
      }
    }

    Add(family.Partners, RelationshipKind.Partner, true, false);
    Add(family.Children, RelationshipKind.Child, true, true);
    Add(family.Parents, RelationshipKind.Parent, false, false);
    Add(family.Siblings, RelationshipKind.Sibling, false, false);
    return result;
  }

  /// <summary>
  /// For each home record of kind Home: each partner of an adult resident, for each disjoint adult stay's period;
  /// and the children of every adult resident, for their child years within each stay. Skips spans already covered
  /// by an overlapping stay for that person at the same home, deduplicates overlapping offers for the same pair,
  /// skips children born after the stay ended, and skips any pair dismissed via <c>homes.rejectMember</c>
  /// (pair-scoped per <c>(home, person)</c>, so dismissing a person at a home suppresses all stays at that home).
  /// Someone who died is never suggested past the month they died, and a stay beginning after death is omitted.
  /// </summary>
  public static IReadOnlyList<HomeSuggestion> Suggest(
          IEnumerable<HomeRecord> homes,
          RelationshipGraph graph,
          Func<int, LifeDate?> bornOf,
          IEnumerable<(int HomeId, int Person)> rejections,
          Func<int, bool>? isLive = null,
          Func<int, LifeDate?>? diedOf = null)
  {
    var no = rejections.ToHashSet();
    var result = new List<HomeSuggestion>();
    var offered = new Dictionary<(int HomeId, int Person), List<MonthSpan>>();
    bool Live(int person) => isLive?.Invoke(person) ?? true;
    foreach (var home in homes)
    {
      if (home.Kind != HomeKind.Home || home.Stays.Count == 0)
      {
        continue;
      }

      var residents = home.Stays.Select(stay => stay.Person).ToHashSet();
      var liveStays = home.Stays.Where(stay => Live(stay.Person)).ToArray();
      if (liveStays.Length == 0)
      {
        continue;
      }

      bool IsAdultStay(HomeStay stay)
      {
        if (bornOf(stay.Person) is { } birth)
        {
          var adultStart = new LifeDate(birth.Year + AdultAge, birth.Month, birth.Day).MonthAsStart;
          return string.IsNullOrEmpty(stay.ToMonth) || string.CompareOrdinal(MonthNumber.End(stay.ToMonth)!, adultStart) >= 0;
        }

        // Without a birth date, treat someone as a child resident only if one of their parents also lives at this home.
        return !graph.FamilyOf(stay.Person).Parents.Any(parent => residents.Contains(parent));
      }

      void Push(int person, bool child, string? stayFrom, string? stayTo, int via, RelationshipKind viaKind)
      {
        if (no.Contains((home.Id, person)) || !Live(person))
        {
          return;
        }

        MonthSpan? span = child ? ChildSpan(bornOf(person), stayFrom, stayTo) : new MonthSpan(Empty(stayFrom), Empty(stayTo));
        if (span is not { } value)
        {
          return;
        }

        if (bornOf(person) is { } birth)
        {
          var bornStart = new LifeDate(birth.Year, 1, 0).MonthAsStart;
          if (!string.IsNullOrEmpty(value.To) && string.CompareOrdinal(MonthNumber.End(value.To)!, bornStart) < 0)
          {
            return;
          }

          if (!string.IsNullOrEmpty(value.From) && string.CompareOrdinal(MonthNumber.Start(value.From)!, bornStart) < 0)
          {
            value = new MonthSpan(birth.MonthAsStart, value.To);
          }
        }

        if (diedOf?.Invoke(person) is { } death)
        {
          var last = death.MonthAsEnd;
          if (!string.IsNullOrEmpty(value.From) && string.CompareOrdinal(MonthNumber.Start(value.From)!, last) > 0)
          {
            return;
          }

          if (string.IsNullOrEmpty(value.To) || string.CompareOrdinal(MonthNumber.End(value.To)!, last) > 0)
          {
            value = new MonthSpan(value.From, last);
          }
        }

        if (!string.IsNullOrEmpty(value.From) && !string.IsNullOrEmpty(value.To)
            && string.CompareOrdinal(MonthNumber.Start(value.From)!, MonthNumber.End(value.To)!) > 0)
        {
          return;
        }

        if (home.Stays.Any(existing => existing.Person == person && SpansOverlap(existing.FromMonth, existing.ToMonth, value.From, value.To)))
        {
          return;
        }

        if (offered.TryGetValue((home.Id, person), out var existingOffers)
            && existingOffers.Any(other => SpansOverlap(other.From, other.To, value.From, value.To)))
        {
          return;
        }

        if (existingOffers is null)
        {
          existingOffers = new List<MonthSpan>();
          offered[(home.Id, person)] = existingOffers;
        }

        existingOffers.Add(value);
        result.Add(new HomeSuggestion(home.Id, person, child, value, via, viaKind));
      }

      var adultStays = liveStays.Where(IsAdultStay).ToArray();
      foreach (var stay in adultStays)
      {
        foreach (var partner in graph.FamilyOf(stay.Person).Partners)
        {
          Push(partner, false, stay.FromMonth, stay.ToMonth, stay.Person, RelationshipKind.Partner);
        }
      }

      foreach (var stay in adultStays)
      {
        foreach (var child in graph.FamilyOf(stay.Person).Children)
        {
          Push(child, true, stay.FromMonth, stay.ToMonth, stay.Person, RelationshipKind.Child);
        }
      }
    }

    return result;
  }

  private static bool SpansOverlap(string? aFrom, string? aTo, string? bFrom, string? bTo)
  {
    var aStart = string.IsNullOrEmpty(aFrom) ? null : MonthNumber.Start(aFrom);
    var aEnd = string.IsNullOrEmpty(aTo) ? null : MonthNumber.End(aTo);
    var bStart = string.IsNullOrEmpty(bFrom) ? null : MonthNumber.Start(bFrom);
    var bEnd = string.IsNullOrEmpty(bTo) ? null : MonthNumber.End(bTo);
    var aBeforeB = aEnd is not null && bStart is not null && string.CompareOrdinal(aEnd, bStart) < 0;
    var bBeforeA = bEnd is not null && aStart is not null && string.CompareOrdinal(bEnd, aStart) < 0;
    return !aBeforeB && !bBeforeA;
  }

  private static string? Empty(string? month) => string.IsNullOrEmpty(month) ? null : month;
}
