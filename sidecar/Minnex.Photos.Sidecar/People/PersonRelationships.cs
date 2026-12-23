namespace Minnex.Photos.Sidecar.People;

/// <summary>A relationship kind: a link "A is B's kind".</summary>
public enum RelationshipKind : byte
{
  Partner,
  Parent,
  Child,
  Sibling,
  Grandparent,
  Grandchild,
  AuntOrUncle,
  NieceOrNephew,
  Cousin,
  ParentInLaw,
  ChildInLaw,
  SiblingInLaw,
  InLaw,
  Friend,
  Colleague,
  Neighbour,
  Classmate,
  Owner,
  Pet,
}

/// <summary>One stored relationship link between two persons: "A is B's kind". At most one per pair.</summary>
public readonly record struct PersonLink(int A, int B, RelationshipKind Kind);

public static class RelationshipKinds
{
  private static readonly (RelationshipKind Kind, string Key)[] Keys =
  [
    (RelationshipKind.Partner, "partner"), (RelationshipKind.Parent, "parent"), (RelationshipKind.Child, "child"),
    (RelationshipKind.Sibling, "sibling"), (RelationshipKind.Grandparent, "grandparent"), (RelationshipKind.Grandchild, "grandchild"),
    (RelationshipKind.AuntOrUncle, "auncle"), (RelationshipKind.NieceOrNephew, "nibling"), (RelationshipKind.Cousin, "cousin"),
    (RelationshipKind.ParentInLaw, "parentinlaw"), (RelationshipKind.ChildInLaw, "childinlaw"), (RelationshipKind.SiblingInLaw, "siblinginlaw"),
    (RelationshipKind.InLaw, "inlaw"), (RelationshipKind.Friend, "friend"), (RelationshipKind.Colleague, "colleague"),
    (RelationshipKind.Neighbour, "neighbour"), (RelationshipKind.Classmate, "classmate"),
    (RelationshipKind.Owner, "owner"), (RelationshipKind.Pet, "pet"),
  ];

  /// <summary>The stored key of a kind, as links are written ("auncle", "nibling", "parentinlaw" and the others).</summary>
  public static string KeyOf(RelationshipKind kind) => Keys[(int)kind].Key;

  public static bool TryParse(string? key, out RelationshipKind kind)
  {
    foreach (var (value, text) in Keys)
    {
      if (string.Equals(text, key, StringComparison.Ordinal))
      {
        kind = value;
        return true;
      }
    }

    kind = default;
    return false;
  }

  /// <summary>The same relation seen from the other side.</summary>
  public static RelationshipKind Inverse(RelationshipKind kind) => kind switch
  {
    RelationshipKind.Parent => RelationshipKind.Child,
    RelationshipKind.Child => RelationshipKind.Parent,
    RelationshipKind.Grandparent => RelationshipKind.Grandchild,
    RelationshipKind.Grandchild => RelationshipKind.Grandparent,
    RelationshipKind.AuntOrUncle => RelationshipKind.NieceOrNephew,
    RelationshipKind.NieceOrNephew => RelationshipKind.AuntOrUncle,
    RelationshipKind.ParentInLaw => RelationshipKind.ChildInLaw,
    RelationshipKind.ChildInLaw => RelationshipKind.ParentInLaw,
    RelationshipKind.Owner => RelationshipKind.Pet,
    RelationshipKind.Pet => RelationshipKind.Owner,
    _ => kind,
  };

  /// <summary>Family kinds; friend, colleague, neighbour, classmate, owner and pet are not family.</summary>
  public static bool IsFamily(RelationshipKind kind) => kind <= RelationshipKind.InLaw;

  /// <summary>
  /// The generation of A relative to B when A is B's kind: parent +1, grandparent +2, aunt or uncle +1,
  /// parent-in-law +1, child −1, grandchild −2, niece or nephew −1, child-in-law −1, the others 0.
  /// </summary>
  public static int GenerationOffset(RelationshipKind kind) => kind switch
  {
    RelationshipKind.Parent or RelationshipKind.AuntOrUncle or RelationshipKind.ParentInLaw => 1,
    RelationshipKind.Grandparent => 2,
    RelationshipKind.Child or RelationshipKind.NieceOrNephew or RelationshipKind.ChildInLaw => -1,
    RelationshipKind.Grandchild => -2,
    _ => 0,
  };
}

/// <summary>The partners, children, parents and siblings of one person, from the links given.</summary>
public sealed record CloseFamily(IReadOnlyList<int> Partners, IReadOnlyList<int> Children, IReadOnlyList<int> Parents, IReadOnlyList<int> Siblings);

/// <summary>A derived in-law: never stored, worked out from partners, parents, children and siblings.</summary>
public readonly record struct DerivedInLaw(int Person, RelationshipKind Kind, int Through);

/// <summary>
/// The relationship links of a library, readable from either side. In-laws are derived, never stored: A is B's
/// parent-in-law when A is a parent of B's partner; sibling-in-law when A is a sibling of B's partner or a partner of
/// B's sibling; child-in-law when A is a partner of B's child.
/// </summary>
public sealed class RelationshipGraph
{
  private readonly Dictionary<(int, int), RelationshipKind> direct = [];
  private readonly Dictionary<int, CloseFamily> family = [];

  public RelationshipGraph(IEnumerable<PersonLink> links, Func<int, bool>? isLive = null)
  {
    var partners = new Dictionary<int, List<int>>();
    var children = new Dictionary<int, List<int>>();
    var parents = new Dictionary<int, List<int>>();
    var siblings = new Dictionary<int, List<int>>();
    var list = new List<PersonLink>();
    foreach (var link in links)
    {
      if (link.A == link.B || (isLive is not null && (!isLive(link.A) || !isLive(link.B))))
      {
        continue;
      }

      list.Add(link);
      direct.TryAdd((link.A, link.B), link.Kind);
      direct.TryAdd((link.B, link.A), RelationshipKinds.Inverse(link.Kind));
      foreach (var (self, other, kind) in new[] { (link.A, link.B, RelationshipKinds.Inverse(link.Kind)), (link.B, link.A, link.Kind) })
      {
        // What the other is to this person.
        var target = kind switch
        {
          RelationshipKind.Partner => partners,
          RelationshipKind.Child => children,
          RelationshipKind.Parent => parents,
          RelationshipKind.Sibling => siblings,
          _ => null,
        };
        if (target is not null)
        {
          Add(target, self, other);
        }
      }
    }

    Links = list;
    foreach (var person in partners.Keys.Concat(children.Keys).Concat(parents.Keys).Concat(siblings.Keys).Distinct())
    {
      family[person] = new CloseFamily(
              partners.GetValueOrDefault(person) ?? [],
              children.GetValueOrDefault(person) ?? [],
              parents.GetValueOrDefault(person) ?? [],
              siblings.GetValueOrDefault(person) ?? []);
    }
  }

  public IReadOnlyList<PersonLink> Links { get; }

  private static readonly CloseFamily Nobody = new([], [], [], []);

  public CloseFamily FamilyOf(int person) => family.GetValueOrDefault(person) ?? Nobody;

  /// <summary>The stored link read from A's side (what A is to B), or null.</summary>
  public RelationshipKind? DirectLink(int a, int b) => direct.TryGetValue((a, b), out var kind) ? kind : null;

  public bool AreLinked(int a, int b) => direct.ContainsKey((a, b));

  /// <summary>
  /// What A is to B: the direct link when there is one and it is not the unspecific in-law; otherwise, and when the
  /// link only says in-law, the precise in-law kind the family gives; else the direct link.
  /// </summary>
  public RelationshipKind? RelationTo(int a, int b)
  {
    var link = DirectLink(a, b);
    if (link is { } kind && kind != RelationshipKind.InLaw)
    {
      return kind;
    }

    return InLawOf(a, b) ?? link;
  }

  public RelationshipKind? InLawOf(int a, int b)
  {
    var fb = FamilyOf(b);
    foreach (var partner in fb.Partners)
    {
      var fq = FamilyOf(partner);
      if (fq.Parents.Contains(a))
      {
        return RelationshipKind.ParentInLaw;
      }

      if (fq.Siblings.Contains(a))
      {
        return RelationshipKind.SiblingInLaw;
      }
    }

    foreach (var child in fb.Children)
    {
      if (FamilyOf(child).Partners.Contains(a))
      {
        return RelationshipKind.ChildInLaw;
      }
    }

    foreach (var sibling in fb.Siblings)
    {
      if (FamilyOf(sibling).Partners.Contains(a))
      {
        return RelationshipKind.SiblingInLaw;
      }
    }

    return null;
  }

  /// <summary>Everyone who is B's in-law, with the person they are in-law through.</summary>
  public IReadOnlyList<DerivedInLaw> InLawsOf(int b)
  {
    var result = new List<DerivedInLaw>();
    void Add(int a, RelationshipKind kind, int via)
    {
      if (a != b && !result.Exists(entry => entry.Person == a))
      {
        result.Add(new DerivedInLaw(a, kind, via));
      }
    }

    var fb = FamilyOf(b);
    foreach (var partner in fb.Partners)
    {
      var fq = FamilyOf(partner);
      foreach (var a in fq.Parents)
      {
        Add(a, RelationshipKind.ParentInLaw, partner);
      }

      foreach (var a in fq.Siblings)
      {
        Add(a, RelationshipKind.SiblingInLaw, partner);
      }
    }

    foreach (var child in fb.Children)
    {
      foreach (var a in FamilyOf(child).Partners)
      {
        Add(a, RelationshipKind.ChildInLaw, child);
      }
    }

    foreach (var sibling in fb.Siblings)
    {
      foreach (var a in FamilyOf(sibling).Partners)
      {
        Add(a, RelationshipKind.SiblingInLaw, sibling);
      }
    }

    return result;
  }

  private static void Add(Dictionary<int, List<int>> map, int key, int value)
  {
    if (!map.TryGetValue(key, out var list))
    {
      list = [];
      map[key] = list;
    }

    if (!list.Contains(value))
    {
      list.Add(value);
    }
  }
}
