using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// What the caption of one day read beyond its own photos when summarize_days last made it (<c>day_caption_inputs</c>):
/// the places its photos count their special days by (country and subdivision), the people in its photos (hidden ones
/// too), the workouts its photos were taken during, the title of its trip, and a hash of what the library gave for them
/// then (<see cref="DayCaptionLibrary.DayHash"/>).
/// </summary>
internal sealed record DayInputs(IReadOnlyList<string> Places, IReadOnlyList<string> People, IReadOnlyList<string> Workouts, string? TripTitle, string Hash)
{
  /// <summary>The key of a place in <see cref="Places"/>: the country and the subdivision, each empty when not known.</summary>
  public static string PlaceKey(string? country, string? subdivision) => $"{country}|{(country is null ? null : subdivision)}";

  public bool SameAs(DayInputs other) =>
      Places.SequenceEqual(other.Places, StringComparer.Ordinal)
      && People.SequenceEqual(other.People, StringComparer.Ordinal)
      && Workouts.SequenceEqual(other.Workouts, StringComparer.Ordinal)
      && TripTitle == other.TripTitle
      && Hash == other.Hash;

  /// <summary>The inputs of every day made since the inputs were kept, by date.</summary>
  public static Dictionary<DateOnly, DayInputs> ReadAll(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT date, places, people, workouts, trip_title, library_hash FROM day_caption_inputs;";
    var inputs = new Dictionary<DateOnly, DayInputs>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      inputs[StoryTimes.ParseDay(reader.GetString(0))] = new DayInputs(
          JsonSerializer.Deserialize<string[]>(reader.GetString(1))!,
          JsonSerializer.Deserialize<string[]>(reader.GetString(2))!,
          JsonSerializer.Deserialize<string[]>(reader.GetString(3))!,
          reader.IsDBNull(4) ? null : reader.GetString(4),
          reader.GetString(5));
    }

    return inputs;
  }

  public void Write(SqliteCommand command, DateOnly date)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO day_caption_inputs (date, places, people, workouts, trip_title, library_hash) VALUES ($date, $places, $people, $workouts, $trip, $hash)
        ON CONFLICT (date) DO UPDATE SET places = excluded.places, people = excluded.people, workouts = excluded.workouts,
            trip_title = excluded.trip_title, library_hash = excluded.library_hash;
        """;
    command.Parameters.AddWithValue("$date", StoryTimes.Day(date));
    command.Parameters.AddWithValue("$places", JsonSerializer.Serialize(Places));
    command.Parameters.AddWithValue("$people", JsonSerializer.Serialize(People));
    command.Parameters.AddWithValue("$workouts", JsonSerializer.Serialize(Workouts));
    command.Parameters.AddWithValue("$trip", (object?)TripTitle ?? DBNull.Value);
    command.Parameters.AddWithValue("$hash", Hash);
    command.ExecuteNonQuery();
  }

  public static void Delete(SqliteCommand command, DateOnly date)
  {
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM day_caption_inputs WHERE date = $date;";
    command.Parameters.AddWithValue("$date", StoryTimes.Day(date));
    command.ExecuteNonQuery();
  }
}

/// <summary>
/// What the library gives the day captions beyond their photos: the special days of each place on each date (the
/// calendar settings, the calendars, the user's homes and the people's dates), the names, birth dates and hiding of the
/// people and which of them is the user, and the sport and distance of the workouts. <see cref="Hash"/> covers all of it,
/// so a pass that finds it as the last pass left it (<c>day_sweep_state</c>) reads no day's inputs again; one that does
/// not makes again only the days whose own inputs give another <see cref="DayHash"/> now.
/// </summary>
internal sealed class DayCaptionLibrary
{
  private static readonly string[] SettingKeys =
  {
    IntentSettings.HomeCountry, IntentSettings.HomeRegion, IntentSettings.Religions, IntentSettings.SchoolHolidays, IntentSettings.National,
    IntentSettings.Family, IntentSettings.RememberOnBirthday, IntentSettings.RememberOnDeathDay, IntentSettings.Seasons,
    IntentSettings.SchoolRegion, IntentSettings.SchoolCalendar, IntentSettings.Me,
  };

  private readonly Dictionary<string, string> persons;
  private readonly Dictionary<string, string> workouts;
  private readonly string? me;

  private DayCaptionLibrary(SpecialDays specialDays, Dictionary<string, string> persons, Dictionary<string, string> workouts, string? me, string hash)
  {
    SpecialDays = specialDays;
    this.persons = persons;
    this.workouts = workouts;
    this.me = me;
    Hash = hash;
  }

  public SpecialDays SpecialDays { get; }

  /// <summary>A hash of every input of the library the day captions read.</summary>
  public string Hash { get; }

  /// <summary>Reads the inputs of the library with the special days of a pass's context.</summary>
  public static DayCaptionLibrary Load(SqliteConnection connection, StoryLibraryContext context, SpecialDays specialDays)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(context);
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    void Add(string text) => hash.AppendData(Encoding.UTF8.GetBytes(text + "\n"));

    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT key, value FROM library_settings WHERE key IN (SELECT value FROM json_each($keys)) ORDER BY key;";
      command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(SettingKeys));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        Add($"setting|{reader.GetString(0)}|{(reader.IsDBNull(1) ? null : reader.GetString(1))}");
      }
    }

    foreach (var home in context.Homes)
    {
      Add(string.Create(CultureInfo.InvariantCulture, $"home|{home.Position.Latitude:R}|{home.Position.Longitude:R}|{home.FromMonth:yyyy-MM}|{home.ToMonth:yyyy-MM}"));
    }

    var persons = new Dictionary<string, string>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      // The people the captions read (StoryContext): pets are not among them.
      command.CommandText = "SELECT id, name, born, died, hidden, state, merged_into_person_id FROM persons WHERE kind IS NULL ORDER BY id;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var id = reader.GetString(0);
        var person = $"{Text(reader, 1)}|{Text(reader, 2)}|{Text(reader, 4)}|{Text(reader, 5)}|{Text(reader, 6)}";
        persons[id] = person;
        Add($"person|{id}|{person}|{Text(reader, 3)}");
      }
    }

    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT id, person_id, with_person_id, date, kind, label FROM person_dates ORDER BY id;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        Add($"date|{reader.GetString(0)}|{reader.GetString(1)}|{Text(reader, 2)}|{reader.GetString(3)}|{reader.GetString(4)}|{Text(reader, 5)}");
      }
    }

    foreach (var row in context.CalendarRows)
    {
      Add(string.Create(CultureInfo.InvariantCulture, $"calendar|{row.Date:yyyy-MM-dd}|{row.Name}|{row.Kind}|{row.Country}|{row.Religion}"));
    }

    var workouts = new Dictionary<string, string>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT id, sport, distance_m FROM activities ORDER BY id;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var id = reader.GetString(0);
        var workout = $"{reader.GetString(1)}|{Text(reader, 2)}";
        workouts[id] = workout;
        Add($"workout|{id}|{workout}");
      }
    }

    return new DayCaptionLibrary(specialDays, persons, workouts, context.MePersonId, Convert.ToHexString(hash.GetHashAndReset(), 0, 16));
  }

  /// <summary>
  /// A hash of what the library gives a day's caption for its inputs: the special days of each of its places on its
  /// date, each of its people as the registry has them (and whether they are the user), and each of its workouts.
  /// </summary>
  public string DayHash(DateOnly date, IReadOnlyList<string> places, IReadOnlyList<string> people, IReadOnlyList<string> workoutIds)
  {
    var text = new StringBuilder();
    text.Append(StoryTimes.Day(date)).Append('\n');
    foreach (var place in places)
    {
      var bar = place.IndexOf('|', StringComparison.Ordinal);
      var country = bar <= 0 ? null : place[..bar];
      var subdivision = bar < 0 || bar == place.Length - 1 ? null : place[(bar + 1)..];
      text.Append("p|").Append(place);
      foreach (var day in SpecialDays.For(date, country, subdivision))
      {
        text.Append('|').Append(day.Id).Append('\u001f').Append((int)day.Group).Append('\u001f').Append(day.Label).Append('\u001f').Append(day.Text);
      }

      text.Append('\n');
    }

    foreach (var person in people)
    {
      text.Append("h|").Append(person).Append('|').Append(persons.GetValueOrDefault(person, "-")).Append(person == me ? "|me" : string.Empty).Append('\n');
    }

    foreach (var workout in workoutIds)
    {
      text.Append("w|").Append(workout).Append('|').Append(workouts.GetValueOrDefault(workout, "-")).Append('\n');
    }

    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 16);
  }

  /// <summary>The hash of the library's inputs the last pass made the days with; null before a pass kept one.</summary>
  public static string? ReadStored(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT library_hash FROM day_sweep_state WHERE id = 1;";
    return command.ExecuteScalar() as string;
  }

  public static void WriteStored(SqliteCommand command, string hash)
  {
    command.Parameters.Clear();
    command.CommandText = "INSERT INTO day_sweep_state (id, library_hash) VALUES (1, $hash) ON CONFLICT (id) DO UPDATE SET library_hash = excluded.library_hash;";
    command.Parameters.AddWithValue("$hash", hash);
    command.ExecuteNonQuery();
  }

  private static string? Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
}
