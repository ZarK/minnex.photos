using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar.People;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The stored family links as a command writes them, read inside its transaction: what contradicts what, so a link that
/// does not fit the family is not stored and an undo does not bring back links that do not fit; and the links accepted
/// from a family suggestion that followed from a link, which go with it.
/// </summary>
internal static class FamilyLinkChecks
{
  /// <summary>One stored link: "A is B's kind", the pairs of the links it followed from, and when it was set.</summary>
  internal sealed record Stored(string A, string B, string Kind, IReadOnlyList<(string Low, string High)> Because, long SetAt);

  /// <summary>The stored links, in the caller's transaction.</summary>
  public static List<Stored> Read(IntentSqlContext ctx)
  {
    var command = ctx.Command("""
        SELECT l.person_a_id, l.person_b_id, l.kind, l.reason, COALESCE(c.rowid, 0)
        FROM person_links AS l LEFT JOIN intent_changes AS c ON c.id = l.change_id;
        """);
    var links = new List<Stored>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      links.Add(new Stored(reader.GetString(0), reader.GetString(1), reader.GetString(2), Because(reader.IsDBNull(3) ? null : reader.GetString(3)), reader.GetInt64(4)));
    }

    return links;
  }

  /// <summary>The contradictions among the stored links, with each link as stored.</summary>
  public static List<(string Key, List<Stored> Links)> Conflicts(IntentSqlContext ctx)
  {
    var stored = Read(ctx);
    var number = new Dictionary<string, int>(StringComparer.Ordinal);
    int Number(string id) => number.TryGetValue(id, out var n) ? n : number[id] = number.Count;
    var byLink = new Dictionary<PersonLink, Stored>();
    foreach (var link in stored)
    {
      if (RelationshipKinds.TryParse(link.Kind, out var kind))
      {
        byLink.TryAdd(new PersonLink(Number(link.A), Number(link.B), kind), link);
      }
    }

    return FamilyConflicts.Find(byLink.Keys, link => byLink[link].SetAt)
        .Select(conflict => (conflict.Key, conflict.Links.Select(link => byLink[link]).ToList()))
        .ToList();
  }

  /// <summary>
  /// Refuses the command when its writes made the family contradict itself where it did not before: the transaction
  /// then keeps nothing. <paramref name="before"/> are the keys of the contradictions before the writes.
  /// </summary>
  public static void RequireNoNewConflict(IntentCommandContext c, IReadOnlySet<string> before, Func<IReadOnlyList<string>, string> message)
  {
    var made = Conflicts(c.Write).Where(conflict => !before.Contains(conflict.Key)).ToList();
    if (made.Count > 0)
    {
      var links = made.SelectMany(conflict => conflict.Links).Distinct().Select(link => Words(c.Write, link)).ToList();
      throw new IntentValidationException("targets", message(links));
    }
  }

  /// <summary>The keys of the contradictions there are now.</summary>
  public static HashSet<string> Keys(IntentSqlContext ctx) => Conflicts(ctx).Select(conflict => conflict.Key).ToHashSet(StringComparer.Ordinal);

  /// <summary>
  /// The links accepted from a family suggestion that followed from the pair, and those that followed from them in
  /// turn: they go when the pair's link goes or changes kind.
  /// </summary>
  public static IReadOnlyList<Stored> FollowedFrom(IntentSqlContext ctx, string a, string b)
  {
    var stored = Read(ctx);
    var gone = new HashSet<(string, string)> { Pair(a, b) };
    var result = new List<Stored>();
    for (var changed = true; changed;)
    {
      changed = false;
      foreach (var link in stored)
      {
        if (!gone.Contains(Pair(link.A, link.B)) && link.Because.Any(gone.Contains))
        {
          gone.Add(Pair(link.A, link.B));
          result.Add(link);
          changed = true;
        }
      }
    }

    return result;
  }

  /// <summary>"Ada is Bo’s parent", with the names the persons have now.</summary>
  public static string Words(IntentSqlContext ctx, Stored link) =>
      $"{IntentPeopleCommands.PersonName(ctx, link.A) ?? "Someone"} is {IntentPeopleCommands.PersonName(ctx, link.B) ?? "someone"}’s {IntentPeopleCommands.KindWord(link.Kind)}";

  /// <summary>Words of a list: "a", "a and b", "a, b and c".</summary>
  public static string List(IReadOnlyList<string> items) => items.Count <= 1
      ? string.Concat(items)
      : $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}";

  /// <summary>The pairs a suggestion's reason names: <c>{ "because": [{ "a", "b", "kind" }…] }</c>.</summary>
  public static IReadOnlyList<(string Low, string High)> Because(string? reason)
  {
    if (reason is null || JsonNode.Parse(reason) is not JsonObject root || root["because"] is not JsonArray because)
    {
      return [];
    }

    return because
        .Select(entry => (entry?["a"]?.GetValue<string>(), entry?["b"]?.GetValue<string>()))
        .Where(pair => pair.Item1 is not null && pair.Item2 is not null)
        .Select(pair => Pair(pair.Item1!, pair.Item2!))
        .ToList();
  }

  public static (string Low, string High) Pair(string a, string b) => string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
}
