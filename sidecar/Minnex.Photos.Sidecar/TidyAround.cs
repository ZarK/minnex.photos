// What else the library knows that says where a moment's photos were taken, beyond the photos of the
// days around it: the homes of the people in them at the time, where those people were photographed
// around then, where the same special day was spent in other years, the visits of the location
// history that day, and place names written in the file names. What this reads of the whole library
// (the trips, the people, the homes, the named places) is read once per change of the library and
// shared by every moment and every request.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>One reason for one place: its place key, the kind of reason, its weight, its words, and the photos it comes from.</summary>
/// <param name="Position">Where the place lies when no photo of the evidence says so (a home, a visit, a named place).</param>
/// <param name="Label">What the place is called when it is not a place of photos: "Home", a visit's name.</param>
internal sealed record TidyHint(
    string Key,
    string Kind,
    double Weight,
    string Text,
    IReadOnlyList<TidyItem> Evidence,
    (double Latitude, double Longitude)? Position = null,
    string? Label = null);

internal sealed class TidyAround
{
  /// <summary>A person in a large part of all photos says nothing about where a photo was taken.</summary>
  private const double CommonShare = 0.15;
  private const int PersonDaysAround = 180;

  private static readonly Regex NotLetters = new(@"[^\p{L} ]+", RegexOptions.CultureInvariant);

  private readonly SqliteConnection connection;
  private readonly Facts facts;
  private readonly Func<IReadOnlyCollection<string>, IReadOnlyList<TidyItem>> onDays;
  private readonly Func<IReadOnlyCollection<string>, IReadOnlyList<TidyItem>> of;
  private readonly Dictionary<string, bool> tables = new(StringComparer.Ordinal);
  private readonly Dictionary<string, TidyItem[]> withPerson = new(StringComparer.Ordinal);
  private readonly Dictionary<string, TidyItem[]> onSpecialDay = new(StringComparer.Ordinal);

  internal sealed record HomeStay(string PersonId, string? From, string? To);

  internal sealed record Home(string Id, string Kind, double Latitude, double Longitude, List<HomeStay> Stays);

  /// <param name="facts">What the library holds as a whole, read for the library as <paramref name="connection"/> reads it.</param>
  public TidyAround(
      SqliteConnection connection,
      Facts facts,
      Func<IReadOnlyCollection<string>, IReadOnlyList<TidyItem>> onDays,
      Func<IReadOnlyCollection<string>, IReadOnlyList<TidyItem>> of)
  {
    this.connection = connection;
    this.facts = facts;
    this.onDays = onDays;
    this.of = of;
  }

  /// <summary>
  /// What the hints read of the whole library, read once for one change of it: the trips, the named people with how
  /// many photos each is in and who the user is, the homes, the named places and how many photos the library holds;
  /// and the place key at each position asked for, found once.
  /// </summary>
  internal sealed class Facts
  {
    private readonly ConcurrentDictionary<(double Latitude, double Longitude), string?> placeKeys = new();
    private int placeKeyReads;

    private Facts(
        IReadOnlyList<(string First, string Last)> trips,
        IReadOnlyDictionary<string, (string Name, int Photos, bool Hidden)> persons,
        string? me,
        IReadOnlyList<Home> homes,
        IReadOnlyDictionary<string, (string Id, string Label, double Latitude, double Longitude)> placeNames,
        int librarySize,
        bool hasPlaces)
    {
      Trips = trips;
      Persons = persons;
      Me = me;
      Homes = homes;
      PlaceNames = placeNames;
      LibrarySize = librarySize;
      HasPlaces = hasPlaces;
    }

    public IReadOnlyList<(string First, string Last)> Trips { get; }

    /// <summary>The named people who are neither merged nor gone, with how many active photos each is in, and whether the user hid them.</summary>
    public IReadOnlyDictionary<string, (string Name, int Photos, bool Hidden)> Persons { get; }

    /// <summary>The person the user is, or null.</summary>
    public string? Me { get; }

    public IReadOnlyList<Home> Homes { get; }

    /// <summary>Named places with at least three photos, by their own name in lower case when it has four letters or more.</summary>
    public IReadOnlyDictionary<string, (string Id, string Label, double Latitude, double Longitude)> PlaceNames { get; }

    /// <summary>How many active minnex items the library holds.</summary>
    public int LibrarySize { get; }

    private bool HasPlaces { get; }

    /// <summary>How many times a place key was looked for in the library rather than found again.</summary>
    public int PlaceKeyReads => Volatile.Read(ref placeKeyReads);

    public static Facts Read(SqliteConnection connection)
    {
      ArgumentNullException.ThrowIfNull(connection);
      var tables = new HashSet<string>(StringComparer.Ordinal);
      using (var command = connection.CreateCommand())
      {
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ('trips', 'persons', 'item_people', 'library_settings', 'homes', 'home_stays', 'places', 'item_places');";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          tables.Add(reader.GetString(0));
        }
      }

      var (persons, me) = tables.Contains("persons") && tables.Contains("item_people")
          ? ReadPersons(connection, tables.Contains("library_settings"))
          : (new Dictionary<string, (string, int, bool)>(StringComparer.Ordinal), null);
      var hasPlaces = tables.Contains("places") && tables.Contains("item_places");
      using var size = connection.CreateCommand();
      size.CommandText = "SELECT COUNT(*) FROM minnex_items WHERE state = 'active';";
      return new Facts(
          tables.Contains("trips") ? ReadTrips(connection) : [],
          persons,
          me,
          tables.Contains("homes") && tables.Contains("home_stays") ? ReadHomes(connection) : [],
          hasPlaces ? ReadPlaceNames(connection) : new Dictionary<string, (string, string, double, double)>(StringComparer.Ordinal),
          Convert.ToInt32(size.ExecuteScalar(), CultureInfo.InvariantCulture),
          hasPlaces);
    }

    /// <summary>
    /// The place key of the photo taken nearest a position, within a few hundred metres: its named local
    /// place, else its grid cell. So a home or a visit joins the place the photos taken there have.
    /// </summary>
    public string? PlaceKeyAt(SqliteConnection connection, double latitude, double longitude)
    {
      if (!HasPlaces)
      {
        return null;
      }

      if (placeKeys.TryGetValue((latitude, longitude), out var known))
      {
        return known;
      }

      Interlocked.Increment(ref placeKeyReads);
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT CASE WHEN p.level = 'local' THEN i.place_id END, i.latitude, i.longitude
          FROM item_places AS i
          LEFT JOIN places AS p ON p.id = i.place_id
          WHERE i.own_position = 1
            AND i.latitude BETWEEN $south AND $north AND i.longitude BETWEEN $west AND $east
          ORDER BY ABS(i.latitude - $lat) + ABS(i.longitude - $lon)
          LIMIT 1;
          """;
      command.Parameters.AddWithValue("$south", latitude - 0.004);
      command.Parameters.AddWithValue("$north", latitude + 0.004);
      command.Parameters.AddWithValue("$west", longitude - 0.008);
      command.Parameters.AddWithValue("$east", longitude + 0.008);
      command.Parameters.AddWithValue("$lat", latitude);
      command.Parameters.AddWithValue("$lon", longitude);
      using var reader = command.ExecuteReader();
      var key = !reader.Read() ? null : reader.IsDBNull(0) ? TidyGeo.CellKey(reader.GetDouble(1), reader.GetDouble(2)) : reader.GetString(0);
      placeKeys.TryAdd((latitude, longitude), key);
      return key;
    }

    private static List<(string First, string Last)> ReadTrips(SqliteConnection connection)
    {
      var trips = new List<(string, string)>();
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT first_day, last_day FROM trips;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        trips.Add((reader.GetString(0), reader.GetString(1)));
      }

      return trips;
    }

    private static (Dictionary<string, (string Name, int Photos, bool Hidden)> Persons, string? Me) ReadPersons(SqliteConnection connection, bool settings)
    {
      var persons = new Dictionary<string, (string, int, bool)>(StringComparer.Ordinal);
      using (var command = connection.CreateCommand())
      {
        // The people around a photo are people: a pet is in photos by the user's hand, never by a face.
        command.CommandText = """
            SELECT p.id, p.name, COALESCE(p.hidden, 0),
                   (SELECT COUNT(*) FROM item_people AS ip JOIN minnex_items AS m ON m.id = ip.minnex_item_id AND m.state = 'active' WHERE ip.person_id = p.id)
            FROM persons AS p
            WHERE p.name IS NOT NULL AND p.merged_into_person_id IS NULL AND COALESCE(p.state, 'active') = 'active' AND p.kind IS NULL;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          persons[reader.GetString(0)] = (reader.GetString(1), reader.GetInt32(3), reader.GetInt64(2) == 1);
        }
      }

      string? me = null;
      if (settings)
      {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM library_settings WHERE key = 'people.me';";
        if (command.ExecuteScalar() is string value)
        {
          me = JsonSerializer.Deserialize<string>(value);
        }
      }

      return (persons, me);
    }

    private static List<Home> ReadHomes(SqliteConnection connection)
    {
      var homes = new List<Home>();
      using (var command = connection.CreateCommand())
      {
        command.CommandText = """
            SELECT id, COALESCE(kind, 'home'), latitude, longitude
            FROM homes
            WHERE COALESCE(state, 'active') = 'active' AND latitude IS NOT NULL AND longitude IS NOT NULL
              AND COALESCE(kind, 'home') IN ('home', 'cabin', 'other');
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          homes.Add(new Home(
              reader.GetString(0),
              reader.GetString(1),
              reader.GetDouble(2),
              reader.GetDouble(3),
              new List<HomeStay>()));
        }
      }

      if (homes.Count > 0)
      {
        var byId = homes.ToDictionary(home => home.Id, StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT home_id, person_id, from_month, to_month FROM home_stays WHERE COALESCE(state, 'active') = 'active' AND home_id IS NOT NULL AND person_id IS NOT NULL;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          if (byId.TryGetValue(reader.GetString(0), out var home))
          {
            home.Stays.Add(new HomeStay(
                reader.GetString(1),
                People.MonthNumber.Start(reader.IsDBNull(2) ? null : reader.GetString(2)),
                People.MonthNumber.End(reader.IsDBNull(3) ? null : reader.GetString(3))));
          }
        }
      }

      return homes.Where(home => home.Stays.Count > 0).ToList();
    }

    private static Dictionary<string, (string Id, string Label, double Latitude, double Longitude)> ReadPlaceNames(SqliteConnection connection)
    {
      var placeNames = new Dictionary<string, (string, string, double, double)>(StringComparer.Ordinal);
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT p.id, p.label, p.latitude, p.longitude, COUNT(*) AS photos
          FROM item_places AS i
          INNER JOIN places AS p ON p.id = i.place_id
          WHERE i.own_position = 1 AND p.kind <> 'unnamed_area' AND p.latitude IS NOT NULL AND p.longitude IS NOT NULL
          GROUP BY p.id
          HAVING COUNT(*) >= 3
          ORDER BY photos DESC;
          """;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var label = reader.GetString(1);
        var own = label.Trim().ToLowerInvariant();
        // The place with the most photos keeps a name two places share.
        if (own.Length >= 4)
        {
          placeNames.TryAdd(own, (reader.GetString(0), label, reader.GetDouble(2), reader.GetDouble(3)));
        }
      }

      return placeNames;
    }
  }

  public IReadOnlyList<TidyHint> For(TidyQueries.Moment moment)
  {
    ArgumentNullException.ThrowIfNull(moment);
    var hints = new List<TidyHint>();
    var day = moment.Day;
    var date = DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    var away = facts.Trips.Any(trip => string.CompareOrdinal(day, trip.First) >= 0 && string.CompareOrdinal(day, trip.Last) <= 0);
    var inPhotos = PeopleOf(moment.Items.Select(item => item.MinnexItemId).ToArray());
    var people = facts.Persons;
    var me = facts.Me;

    // Away on a trip, homes, the people's usual places and where a special day is usually spent say nothing.
    if (!away)
    {
      var month = day[..7];
      foreach (var home in facts.Homes)
      {
        var residents = home.Stays
            .Where(stay => (stay.From is null || string.CompareOrdinal(month, stay.From) >= 0)
                && (stay.To is null || string.CompareOrdinal(month, stay.To) <= 0))
            .Select(stay => stay.PersonId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (residents.Length == 0)
        {
          continue;
        }

        var mine = me is not null && residents.Contains(me, StringComparer.Ordinal);
        var theirs = residents.Where(member => member != me && inPhotos.ContainsKey(member)).ToArray();
        if (!mine && theirs.Length == 0)
        {
          continue;
        }

        var names = theirs.Select(FirstName).Where(name => name.Length > 0).ToArray();
        var what = home.Kind == "cabin" ? "cabin" : "home";
        var label = mine ? (home.Kind == "cabin" ? "Cabin" : "Home") : names.Length > 0 ? $"{names[0]}'s {what}" : $"A {what} then";
        var text = names.Length > 0
            ? $"{string.Join(" and ", names)} {(names.Length == 1 ? "is" : "are")} in these photos, and lived here then"
            : "Where you lived then";
        hints.Add(new TidyHint(facts.PlaceKeyAt(connection, home.Latitude, home.Longitude) ?? $"home:{home.Id}", "home", theirs.Length > 0 ? 0.3 : 0.15, text, [], (home.Latitude, home.Longitude), label));
      }

      var common = facts.LibrarySize * CommonShare;
      foreach (var person in inPhotos
                   .Where(pair => pair.Key != me && people.TryGetValue(pair.Key, out var known) && !known.Hidden && known.Photos < common)
                   .OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
                   .Take(3))
      {
        var around = PlacedWith(person.Key).Where(item => Math.Abs(DayNumber(item.Day!) - date.DayNumber) <= PersonDaysAround && item.Day != day).ToArray();
        if (around.Length < 5)
        {
          continue;
        }

        foreach (var group in around.GroupBy(item => item.PlaceKey!, StringComparer.Ordinal))
        {
          var share = (double)group.Count() / around.Length;
          if (share >= 0.4)
          {
            hints.Add(new TidyHint(group.Key, "person", 0.45 * share, $"With {FirstName(person.Key)} · {Math.Round(share * 100)}% of the photos with them around then were taken here", group.Take(40).ToArray()));
          }
        }
      }

      foreach (var name in SpecialDays(day))
      {
        var others = PlacedOn(name).Where(item => item.Day![..4] != day[..4]).ToArray();
        if (others.Length < 3)
        {
          continue;
        }

        foreach (var group in others.GroupBy(item => item.PlaceKey!, StringComparer.Ordinal))
        {
          var share = (double)group.Count() / others.Length;
          var years = group.Select(item => item.Day![..4]).Distinct(StringComparer.Ordinal).Count();
          if (share >= 0.3 && years >= 2)
          {
            hints.Add(new TidyHint(group.Key, "sday", 0.5 * share, $"{name} · {years} other years here", group.Take(40).ToArray()));
          }
        }
      }
    }

    var stays = Stays(day);
    var total = stays.Sum(stay => stay.Minutes);
    foreach (var stay in stays.Where(stay => stay.Minutes >= 20 && total > 0))
    {
      var hours = stay.Minutes / 60.0;
      var length = hours >= 1 ? $"{Math.Round(hours)} h" : $"{Math.Round(stay.Minutes)} min";
      hints.Add(new TidyHint(facts.PlaceKeyAt(connection, stay.Latitude, stay.Longitude) ?? $"stay:{stay.Id}", "visit", 0.55 * stay.Minutes / total, $"Your location history · {length} there that day", [], (stay.Latitude, stay.Longitude), stay.Name));
    }

    var byName = facts.PlaceNames;
    if (byName.Count > 0)
    {
      var found = new HashSet<string>(StringComparer.Ordinal);
      foreach (var item in moment.Items)
      {
        foreach (var token in Tokens(item.FileName))
        {
          if (byName.TryGetValue(token, out var place) && found.Add(place.Id))
          {
            hints.Add(new TidyHint(facts.PlaceKeyAt(connection, place.Latitude, place.Longitude) ?? place.Id, "name", 0.7, $"The file name says {place.Label}: “{item.FileName}”", [], (place.Latitude, place.Longitude), place.Label));
          }
        }
      }
    }

    return hints;
  }

  /// <summary>The words of a file name, their pairs, and each run of letters whole, in lower case.</summary>
  internal static IEnumerable<string> Tokens(string fileName)
  {
    foreach (var run in NotLetters.Split(fileName.Replace('+', ' ')))
    {
      var words = run.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
      for (var index = 0; index < words.Length; index++)
      {
        yield return words[index];
        if (index + 1 < words.Length)
        {
          yield return $"{words[index]} {words[index + 1]}";
        }
      }

      if (words.Length > 2)
      {
        yield return string.Join(' ', words);
      }
    }
  }

  private static int DayNumber(string day) => DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber;

  private string FirstName(string personId) => facts.Persons.TryGetValue(personId, out var person) ? person.Name.Split(' ')[0] : string.Empty;

  private bool Has(string table)
  {
    if (!tables.TryGetValue(table, out var exists))
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
      command.Parameters.AddWithValue("$name", table);
      exists = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
      tables[table] = exists;
    }

    return exists;
  }

  /// <summary>The people in the given items, with in how many of them each is; a person the user hid is never among them.</summary>
  private Dictionary<string, int> PeopleOf(IReadOnlyCollection<string> minnexItemIds)
  {
    var counts = new Dictionary<string, int>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0 || !Has("item_people"))
    {
      return counts;
    }

    var people = facts.Persons;

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT person_id, COUNT(*) FROM item_people WHERE minnex_item_id IN (SELECT value FROM json_each($ids)) GROUP BY person_id;";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (!people.TryGetValue(reader.GetString(0), out var person) || !person.Hidden)
      {
        counts[reader.GetString(0)] = reader.GetInt32(1);
      }
    }

    return counts;
  }

  /// <summary>The photos with a person that have a place and a day.</summary>
  private TidyItem[] PlacedWith(string personId)
  {
    if (withPerson.TryGetValue(personId, out var known))
    {
      return known;
    }

    var ids = new List<string>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT minnex_item_id FROM item_people WHERE person_id = $person;";
      command.Parameters.AddWithValue("$person", personId);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }
    }

    var placed = of(ids).Where(item => item.HasSpot && !item.Veiled && item.Day is not null).ToArray();
    withPerson[personId] = placed;
    return placed;
  }

  /// <summary>The special days of a date, school holidays and seasons aside.</summary>
  private List<string> SpecialDays(string day)
  {
    var names = new List<string>();
    if (!Has("calendar_days"))
    {
      return names;
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT DISTINCT name FROM calendar_days WHERE date = $day AND kind NOT IN ('school', 'season');";
    command.Parameters.AddWithValue("$day", day);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      names.Add(reader.GetString(0));
    }

    return names;
  }

  /// <summary>The photos with a place taken on a special day, in any year.</summary>
  private TidyItem[] PlacedOn(string specialDay)
  {
    if (onSpecialDay.TryGetValue(specialDay, out var known))
    {
      return known;
    }

    var dates = new List<string>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT DISTINCT date FROM calendar_days WHERE name = $name AND kind NOT IN ('school', 'season');";
      command.Parameters.AddWithValue("$name", specialDay);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        dates.Add(reader.GetString(0));
      }
    }

    var placed = dates.Count == 0 ? [] : onDays(dates).Where(item => item.HasSpot && !item.Veiled).ToArray();
    onSpecialDay[specialDay] = placed;
    return placed;
  }

  private List<(string Id, double Minutes, double Latitude, double Longitude, string? Name)> Stays(string day)
  {
    var stays = new List<(string, double, double, double, string?)>();
    if (!Has("stays"))
    {
      return stays;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, (julianday(departure_utc) - julianday(arrival_utc)) * 1440, latitude, longitude, name
        FROM stays
        WHERE owner_day = $day AND COALESCE(accuracy_m, 0) <= 250;
        """;
    command.Parameters.AddWithValue("$day", day);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      stays.Add((reader.GetString(0), reader.IsDBNull(1) ? 0 : reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
    }

    return stays;
  }
}
