namespace Minnex.Photos.Sidecar.People;

public enum CircleOfferType : byte
{
  /// <summary>A workplace where some members have a stint.</summary>
  Workplace,

  /// <summary>A relationship to the user that is not family (friend, colleague, neighbour, classmate).</summary>
  Relationship,

  /// <summary>A circle of the user's that some members are in.</summary>
  Circle,
}

/// <summary>
/// A fact some members of a found circle share, offered to the others: Value is the workplace id, the relationship
/// kind's key or the circle name. Have are the members with the fact, Rest the members it is offered for.
/// </summary>
public sealed record CircleOffer(CircleOfferType Type, string Value, IReadOnlyList<int> Have, IReadOnlyList<int> Rest);

public static class CircleOffers
{
  public const int MinimumNamedMembers = 3;
  public const int MinimumHaving = 2;
  public const double MinimumShare = 0.2;
  public const int MaximumOffers = 2;

  /// <summary>
  /// The offers for one found circle with at least 3 named members other than the user. Facts: a workplace where
  /// members have a stint; a relationship to the user that is not family (needs the user set); a circle they are in.
  /// A circle fact is skipped when a relationship fact of the circle already brings it (colleague brings Work, friend
  /// brings Friends). A fact is offered when at least 2 members and 20% of the named members have it and another
  /// member lacks it; for a relationship, members who already have any relationship to the user (derived in-laws
  /// included) are not asked, nor is anyone the user said no to for this offer. At most 2 offers, the most shared first.
  /// </summary>
  public static IReadOnlyList<CircleOffer> For(
          IReadOnlyList<string> circle,
          int me,
          RelationshipGraph relationships,
          IReadOnlyDictionary<int, IReadOnlySet<int>> workplaceMembers,
          Func<int, IReadOnlyCollection<string>> circlesOf,
          Func<int, CircleOfferType, string, bool>? rejected = null)
  {
    var people = circle
            .Where(key => key.Length > 1 && key[0] == 'p')
            .Select(key => int.Parse(key.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture))
            .Where(person => person != me)
            .ToArray();
    if (people.Length < MinimumNamedMembers)
    {
      return [];
    }

    var facts = new Dictionary<(CircleOfferType, string), List<int>>();
    var order = new List<(CircleOfferType, string)>();
    void Add(CircleOfferType type, string value, int person)
    {
      if (!facts.TryGetValue((type, value), out var have))
      {
        have = [];
        facts[(type, value)] = have;
        order.Add((type, value));
      }

      have.Add(person);
    }

    foreach (var person in people)
    {
      foreach (var (workplace, members) in workplaceMembers.OrderBy(entry => entry.Key))
      {
        if (members.Contains(person))
        {
          Add(CircleOfferType.Workplace, workplace.ToString(System.Globalization.CultureInfo.InvariantCulture), person);
        }
      }

      if (me >= 0 && relationships.RelationTo(person, me) is { } kind && !RelationshipKinds.IsFamily(kind))
      {
        Add(CircleOfferType.Relationship, RelationshipKinds.KeyOf(kind), person);
      }

      foreach (var name in circlesOf(person))
      {
        Add(CircleOfferType.Circle, name, person);
      }
    }

    var carried = order
            .Where(fact => fact.Item1 == CircleOfferType.Relationship)
            .Select(fact => CircleOfRelationship(fact.Item2))
            .Where(name => name is not null)
            .ToHashSet();
    var offers = new List<CircleOffer>();
    foreach (var (type, value) in order)
    {
      if (type == CircleOfferType.Circle && carried.Contains(value))
      {
        continue;
      }

      var have = facts[(type, value)];
      var rest = people
              .Where(person => !have.Contains(person) && !(type == CircleOfferType.Relationship && relationships.RelationTo(person, me) is not null)
                      && rejected?.Invoke(person, type, value) != true)
              .ToArray();
      if (have.Count < MinimumHaving || have.Count < people.Length * MinimumShare || rest.Length == 0)
      {
        continue;
      }

      offers.Add(new CircleOffer(type, value, [.. have], rest));
    }

    return [.. offers.OrderByDescending(offer => offer.Have.Count).Take(MaximumOffers)];
  }

  // A relationship to the user brings the matching circle: colleague brings Work, friend brings Friends.
  private static string? CircleOfRelationship(string key) => key switch
  {
    "colleague" => "Work",
    "friend" => "Friends",
    _ => null,
  };
}
