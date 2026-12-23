using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The resolved whose-place label at a specific capture month (or overall when no month is given).</summary>
internal readonly record struct WhosePlaceResolved(string Label, bool Mine, bool Baseline, string? Period);

/// <summary>A home record or a workplace place with what its whose-place label and its filter row need.</summary>
/// <param name="Baseline">The user's own home, workplace or school: the everyday places a day caption names only when nothing else stands out.</param>
internal sealed record WhosePlaceEntry(
    string TargetKind,
    string TargetId,
    string GroupId,
    string Label,
    string GroupLabel,
    string RowLabel,
    string? Period,
    bool Mine,
    long Order,
    bool Baseline,
    Func<int?, WhosePlaceResolved>? Resolver = null)
{
  /// <summary>Resolves the label and ownership for a specific capture month (or overall summary when null).</summary>
  public WhosePlaceResolved Resolve(int? month) =>
      Resolver is null ? new WhosePlaceResolved(Label, Mine, Baseline, Period) : Resolver(month);
}

/// <summary>
/// The whose-place labels ("At home", "At Anna’s place", "At work · Company") and the rows of the
/// Whose place filter, from the home records, per-person stays, workplaces and people. A person is
/// named by the first word of their name, unless another person shares that first word; the user's
/// own places use "home", "the cabin", "work". Resolution at a capture month filters active stays to
/// that month, prefers the user ("At home"), and otherwise prefers adult residents (age 18+ from
/// birth date, falling back to parent/child links when birth date is unset). A person the user hid
/// is never named: a place is labelled as if they did not live there, and "someone's" when nobody
/// else did.
/// </summary>
internal static class WhosePlaceLabels
{
  private sealed record StayRow(string PersonId, string? From, string? To, int? FromNum, int? ToNum);

  public static string? LabelAt(IReadOnlyDictionary<string, WhosePlaceEntry> labels, string targetId, int? month) =>
      labels.TryGetValue(targetId, out var entry) ? entry.Resolve(month).Label : null;

  public static IReadOnlyDictionary<string, WhosePlaceEntry> Load(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT json_extract(value, '$') FROM library_settings WHERE key = 'people.me';";
    var me = command.ExecuteScalar() as string;

    var names = new Dictionary<string, string>(StringComparer.Ordinal);
    var born = new Dictionary<string, LifeDate>(StringComparer.Ordinal);
    var hidden = new HashSet<string>(StringComparer.Ordinal);
    command.CommandText = "SELECT id, name, born, COALESCE(hidden, 0) FROM persons WHERE state = 'active' AND merged_into_person_id IS NULL;";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var personId = reader.GetString(0);
        if (reader.GetInt64(3) == 1)
        {
          hidden.Add(personId);
        }
        else if (!reader.IsDBNull(1) && reader.GetString(1).Trim().Length > 0)
        {
          names[personId] = reader.GetString(1).Trim();
        }

        if (!reader.IsDBNull(2) && LifeDate.Parse(reader.GetString(2)) is { } lifeDate)
        {
          born[personId] = lifeDate;
        }
      }
    }

    var childOf = new HashSet<(string ChildId, string ParentId)>();
    command.CommandText = "SELECT person_a_id, person_b_id, kind FROM person_links WHERE kind IN ('parent', 'child');";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var a = reader.GetString(0);
        var b = reader.GetString(1);
        var linkKind = reader.GetString(2);
        if (linkKind == "child")
        {
          childOf.Add((a, b));
        }
        else if (linkKind == "parent")
        {
          childOf.Add((b, a));
        }
      }
    }

    var firstWords = names.Values.GroupBy(FirstWord, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
    string Short(string personId)
    {
      if (!names.TryGetValue(personId, out var full))
      {
        return "someone";
      }

      var first = FirstWord(full);
      return firstWords.GetValueOrDefault(first) > 1 ? full : first;
    }

    var staysByHome = new Dictionary<string, List<StayRow>>(StringComparer.Ordinal);
    command.CommandText = "SELECT home_id, person_id, from_month, to_month FROM home_stays WHERE state = 'active' AND home_id IS NOT NULL AND person_id IS NOT NULL ORDER BY created_at, id;";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var homeId = reader.GetString(0);
        var from = reader.IsDBNull(2) ? null : reader.GetString(2);
        var to = reader.IsDBNull(3) ? null : reader.GetString(3);
        if (!staysByHome.TryGetValue(homeId, out var list))
        {
          list = [];
          staysByHome[homeId] = list;
        }

        list.Add(new StayRow(
            reader.GetString(1),
            from,
            to,
            MonthNumber.Parse(MonthNumber.Start(from)),
            MonthNumber.Parse(MonthNumber.End(to))));
      }
    }

    var result = new Dictionary<string, WhosePlaceEntry>(StringComparer.Ordinal);
    var groups = new Dictionary<string, string>(StringComparer.Ordinal);
    long order = 0;
    command.CommandText = """
        SELECT id, kind, label
        FROM homes
        WHERE state = 'active' AND latitude IS NOT NULL AND longitude IS NOT NULL
        ORDER BY created_at, id;
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var id = reader.GetString(0);
        var kind = reader.IsDBNull(1) ? "home" : reader.GetString(1);
        var label = reader.IsDBNull(2) || reader.GetString(2).Trim().Length == 0 ? null : reader.GetString(2).Trim();
        var homeStays = staysByHome.GetValueOrDefault(id) ?? [];

        WhosePlaceResolved Resolve(int? month)
        {
          var active = month is { } targetMonth
              ? homeStays.Where(stay => MonthNumber.Within(targetMonth, stay.FromNum, stay.ToNum)).ToList()
              : homeStays;
          if (month is not null && active.Count == 0)
          {
            var gapText = label is not null
                ? $"At {label}"
                : kind switch
                {
                  "cabin" => "At a cabin",
                  "work" => "At a workplace",
                  "school" => "At a school",
                  _ => "At a saved place",
                };
            return new WhosePlaceResolved(gapText, Mine: false, Baseline: false, Period: null);
          }

          var visible = active.Where(stay => !hidden.Contains(stay.PersonId)).ToList();
          var visiblePeople = visible.Select(stay => stay.PersonId).Distinct(StringComparer.Ordinal).ToList();
          var mine = me is not null && visiblePeople.Contains(me, StringComparer.Ordinal);
          if (mine)
          {
            var myText = kind switch
            {
              "home" => "At home",
              "cabin" => "At the cabin",
              "work" => "At work",
              "school" => "At school",
              _ => label is null ? "At your place" : $"At {label}",
            };
            var myPeriod = SpanPeriod(visible.Where(stay => stay.PersonId == me));
            return new WhosePlaceResolved(myText, Mine: true, Baseline: kind is "home" or "work" or "school", Period: myPeriod);
          }

          var named = visiblePeople.Where(names.ContainsKey).ToList();
          bool IsAdult(string personId)
          {
            if (born.TryGetValue(personId, out var birth))
            {
              var adultMonth = MonthNumber.Of(birth.Year + Households.AdultAge, birth.Month > 0 ? birth.Month : 1);
              if (month is { } m)
              {
                return m >= adultMonth;
              }

              return active.Where(stay => stay.PersonId == personId).Any(stay => stay.ToNum is null || stay.ToNum >= adultMonth);
            }

            return !named.Any(other => other != personId && childOf.Contains((personId, other)));
          }

          var adults = named.Where(IsAdult).ToList();
          if (adults.Count == 0 && named.Count > 0)
          {
            adults = named;
          }

          var earliestByPerson = active
              .GroupBy(stay => stay.PersonId, StringComparer.Ordinal)
              .ToDictionary(
                  group => group.Key,
                  group => group.Min(stay => stay.FromNum ?? int.MinValue),
                  StringComparer.Ordinal);
          adults.Sort((a, b) =>
          {
            var fromCmp = earliestByPerson.GetValueOrDefault(a, int.MaxValue).CompareTo(earliestByPerson.GetValueOrDefault(b, int.MaxValue));
            if (fromCmp != 0)
            {
              return fromCmp;
            }

            var nameCmp = StringComparer.OrdinalIgnoreCase.Compare(Short(a), Short(b));
            return nameCmp != 0 ? nameCmp : StringComparer.Ordinal.Compare(a, b);
          });

          var who = adults.Count switch
          {
            0 => "someone",
            1 => Short(adults[0]),
            2 => $"{Short(adults[0])} and {Short(adults[1])}",
            _ => $"{Short(adults[0])} and family",
          };
          var text = kind switch
          {
            "home" => $"At {Possessive(who)} place",
            "cabin" => $"At {Possessive(who)} cabin",
            "work" => $"At {Possessive(who)} workplace",
            "school" => $"At {Possessive(who)} school",
            _ => $"At {Possessive(who)} {label ?? "place"}",
          };
          return new WhosePlaceResolved(text, Mine: false, Baseline: false, Period: SpanPeriod(active));
        }

        var summary = Resolve(null);

        // A group is named by its first record, not by its residents' display names: hiding someone changes its label and nothing else.
        var groupKey = summary.Mine
            ? $"me:{kind}"
            : $"{string.Join(",", homeStays.Select(stay => stay.PersonId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}:{kind}";
        groups.TryAdd(groupKey, id);
        var group = $"home:group:{groups[groupKey]}";
        result[id] = new WhosePlaceEntry(
            PlaceRecords.HomeTarget,
            id,
            group,
            summary.Label,
            summary.Label,
            label ?? "Address",
            summary.Period,
            summary.Mine,
            order++,
            summary.Baseline,
            Resolve);
      }
    }

    var myWorkplaces = new HashSet<string>(StringComparer.Ordinal);
    if (me is not null)
    {
      command.CommandText = "SELECT workplace_id FROM workplace_stints WHERE state = 'active' AND person_id = $me AND workplace_id IS NOT NULL;";
      command.Parameters.AddWithValue("$me", me);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        myWorkplaces.Add(reader.GetString(0));
      }

      command.Parameters.Clear();
    }

    command.CommandText = """
        SELECT site.id, site.workplace_id, workplace.name, site.kind, site.label
        FROM workplace_sites AS site
        INNER JOIN workplaces AS workplace ON workplace.id = site.workplace_id AND workplace.state = 'active'
        WHERE site.state = 'active' AND site.latitude IS NOT NULL AND site.longitude IS NOT NULL
        ORDER BY workplace.created_at, workplace.id, site.created_at, site.id;
        """;
    using (var reader = command.ExecuteReader())
    {
      var firstOffice = new Dictionary<string, string>(StringComparer.Ordinal);
      var entries = new List<(string Id, string Workplace, string Name, string Kind, string? Label)>();
      while (reader.Read())
      {
        var workplace = reader.GetString(1);
        var kind = reader.IsDBNull(3) ? "office" : reader.GetString(3);
        entries.Add((reader.GetString(0), workplace, reader.IsDBNull(2) ? "Workplace" : reader.GetString(2), kind, reader.IsDBNull(4) || reader.GetString(4).Trim().Length == 0 ? null : reader.GetString(4).Trim()));
      }

      foreach (var (id, workplace, name, kind, label) in entries)
      {
        var text = kind switch
        {
          "cabin" => $"At {Possessive(name)} cabin",
          "other" => label is null ? $"At {Possessive(name)} place" : $"At {label} · {name}",
          _ => myWorkplaces.Contains(workplace) ? $"At work · {name}" : $"At {name}",
        };
        if (kind == "office")
        {
          firstOffice.TryAdd(workplace, text);
        }

        result[id] = new WhosePlaceEntry(
            PlaceRecords.WorkplaceSiteTarget,
            id,
            $"home:workplace:{workplace}",
            text,
            text,
            label ?? kind switch { "cabin" => "Cabin", "other" => "Other place", _ => "Office" },
            null,
            myWorkplaces.Contains(workplace),
            order++,
            kind == "office" && myWorkplaces.Contains(workplace));
      }

      // A workplace's group is labelled by its office, else by its first place.
      foreach (var (id, workplace, _, _, _) in entries)
      {
        if (firstOffice.TryGetValue(workplace, out var office))
        {
          result[id] = result[id] with { GroupLabel = office };
        }
      }
    }

    return result;
  }

  /// <summary>"Anna’s", and "Jonas’" for a name that ends in s.</summary>
  public static string Possessive(string name) =>
      name.EndsWith('s') || name.EndsWith('S') ? $"{name}’" : $"{name}’s";

  private static string FirstWord(string name)
  {
    var space = name.IndexOf(' ', StringComparison.Ordinal);
    return space < 0 ? name : name[..space];
  }

  private static string? SpanPeriod(IEnumerable<StayRow> stays)
  {
    var list = stays as IReadOnlyList<StayRow> ?? stays.ToList();
    if (list.Count == 0)
    {
      return null;
    }

    var from = list.Any(stay => stay.From is null) ? null : list.Select(stay => stay.From!).Min(StringComparer.Ordinal);
    var to = list.Any(stay => stay.To is null) ? null : list.Select(stay => stay.To!).Max(StringComparer.Ordinal);
    return Period(from, to);
  }

  /// <summary>"2010–2015", "2017" within one year, "2010–now", "?–2005", or null when neither end is known.</summary>
  internal static string? Period(string? from, string? to)
  {
    if (from is null && to is null)
    {
      return null;
    }

    if (from is not null && to is not null && from[..4] == to[..4])
    {
      return from[..4];
    }

    return $"{(from is null ? "?" : from[..4])}–{(to is null ? "now" : to[..4])}";
  }
}
