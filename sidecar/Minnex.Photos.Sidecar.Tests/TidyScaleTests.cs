using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The Where and When rooms of Tidy at library scale, through the real tables and evidence, over a made-up library
/// (its times say how the work grows, not how long a real library takes): 20,000 minnex items imported in any order
/// (MINNEX_TIDY_SCALE_ITEMS to change it) over three years with what the stages read of each, most of them with a
/// place at the newest of five homes (each lived in for 21 months, so about three are homes at a time, each with
/// thousands of photos around it) or at 300 places further off, a stretch of photos without a place on two days of
/// three with look-alikes among the photos with a place, some of them without camera data rather than from a camera, and photos
/// with only a date between the camera's numbered photos, some of them with a time a look-alike on another day lent
/// them. Most photos show one or two of 24 named people, six of whom have a home; every other day has two stays of
/// the location history; a few special days come back every year. It measures reading every item, working out each
/// room for photos from a camera and for everything, and the cards: the plan of a moment and the hints of a day,
/// while the list is as new as the library and when a request reads them itself. It fails when a room takes longer
/// than its bound for the photos it asks about or a card longer than its bound, when the place at a home or a stay
/// is looked for more than once, when every item or the library as a whole is read more than once for the rooms,
/// and when a card from a list is not the card a request reads itself.
/// </summary>
internal static class TidyScaleTests
{
  private const double RoomBaseSeconds = 2;
  private const double PerPhotoMilliseconds = 5;
  private const double ListedCardBoundMilliseconds = 50;
  private const double ReadCardBoundMilliseconds = 1_500;
  private const int People = 24;
  private const int PeopleWithHomes = 6;

  private static readonly (double Latitude, double Longitude)[] Homes = { (59.91, 10.75), (59.95, 10.80), (60.39, 5.32), (63.43, 10.39), (61.20, 9.30) };

  private static readonly (string MonthDay, string Name, string Kind)[] SpecialDays =
  {
    ("05-17", "Constitution Day", "public"), ("12-24", "Christmas Eve", "tradition"), ("12-31", "New Year's Eve", "tradition"), ("07-01", "Summer holiday", "school"),
  };

  public static void Run()
  {
    var count = int.TryParse(Environment.GetEnvironmentVariable("MINNEX_TIDY_SCALE_ITEMS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var configured) ? configured : 20_000;
    using var database = ThumbnailTestSupport.CreateDatabase();
    var watch = Stopwatch.StartNew();
    var seeded = Seed(database.Path, Path.Combine(database.Root, "photos"), count);
    Console.WriteLine($"Tidy scale (a made-up library, not a real one): seeded {count:N0} minnex items ({seeded.Unplaced:N0} without a place, {seeded.DateOnly:N0} with only a date, {seeded.Lent:N0} of them with a time a look-alike lent, {seeded.WithPeople:N0} with people in them, {seeded.Stays:N0} stays of the location history) in {watch.Elapsed.TotalSeconds:F1} s.");
    try
    {
      var evidence = new CopiesTidyEvidence();
      MeasureItems(database.Path, evidence);
      var queries = new TidyQueries(database.Path, evidence);
      foreach (var cameraOnly in new[] { true, false })
      {
        MeasureRooms(database.Path, evidence, queries, cameraOnly, seeded);
      }
    }
    finally
    {
      SqliteConnection.ClearAllPools();
    }
  }

  /// <summary>Every item read at once, against every item read by its id, as the rooms read them before.</summary>
  private static void MeasureItems(string databasePath, ITidyEvidence evidence)
  {
    var library = new TidyLibrary(evidence);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    library.All(connection, CancellationToken.None);
    var watch = Stopwatch.StartNew();
    var every = library.All(connection, CancellationToken.None);
    var all = watch.Elapsed.TotalMilliseconds;
    var ids = every.Select(item => item.MinnexItemId).ToArray();
    watch.Restart();
    var each = library.Of(connection, ids, CancellationToken.None);
    var byIds = watch.Elapsed.TotalMilliseconds;
    Require(every.SequenceEqual(each), "Every item read at once is what each item read by its id is.");
    Console.WriteLine($"Tidy scale: every item read at once {all:F0} ms; by the list of their {ids.Length:N0} ids {byIds:F0} ms.");
  }

  private static void MeasureRooms(string databasePath, ITidyEvidence evidence, TidyQueries queries, bool cameraOnly, Seeded seeded)
  {
    var from = cameraOnly ? "from a camera" : "everything";
    var watch = Stopwatch.StartNew();
    var place = queries.Needs("place", order: "easiest", limit: 20, cameraOnly: cameraOnly);
    var placeSeconds = watch.Elapsed.TotalSeconds;
    watch.Restart();
    var time = queries.Needs("time", limit: 20, cameraOnly: cameraOnly);
    var timeSeconds = watch.Elapsed.TotalSeconds;
    Console.WriteLine($"Tidy scale ({from}): the Where room worked out in {placeSeconds:F2} s ({place["counts"]!["moments"]} moments, {place["counts"]!["photos"]} photos, {place["counts"]!["nothingToGoBy"]} with nothing to go by; place keys looked for {queries.PlaceKeyReads} times); the When room in {timeSeconds:F2} s ({time["counts"]!["days"]} days); every item read {queries.ItemReads} times, the library as a whole {queries.FactReads} times.");
    var placeBound = RoomBaseSeconds + (seeded.Unplaced * PerPhotoMilliseconds / 1000);
    var timeBound = RoomBaseSeconds + (seeded.DateOnly * PerPhotoMilliseconds / 1000);
    Require(placeSeconds <= placeBound && timeSeconds <= timeBound, $"A room is worked out within {RoomBaseSeconds} s and {PerPhotoMilliseconds} ms for each photo it asks about: {placeBound:F1} s for the Where room, {timeBound:F1} s for the When room.");
    Require(queries.PlaceKeyReads <= seeded.Positions, $"The place at each home and each stay of the location history is looked for once, however many moments ask for it: {seeded.Positions} positions.");
    Require(queries.ItemReads == 1 && queries.FactReads == 1, "Every item and the library as a whole are read once for all the rooms of one change of the library.");

    var moments = place["moments"]!.AsArray().Select(node => node!["momentKey"]!.GetValue<string>()).ToArray();
    var days = time["days"]!.AsArray().Select(node => node!["day"]!.GetValue<string>()).ToArray();
    Require(moments.Length > 0 && days.Length > 0, "The rooms have questions to time.");
    var cards = new Dictionary<string, string>(StringComparer.Ordinal);
    var listedPlans = Times(moments, key => queries.PlacePlan(key, cameraOnly: cameraOnly), cards);
    var listedHints = Times(days, day => queries.TimeHints(day, cameraOnly: cameraOnly), cards);
    var asked = new TidyQueries(databasePath, evidence);
    var read = new Dictionary<string, string>(StringComparer.Ordinal);
    var readPlans = Times(moments, key => asked.PlacePlan(key, cameraOnly: cameraOnly), read);
    var readHints = Times(days, day => asked.TimeHints(day, cameraOnly: cameraOnly), read);
    var differ = cards.Keys.Count(key => cards[key] != read[key]);
    Console.WriteLine($"Tidy scale ({from}): a card from the list: plan {Text(listedPlans)}, hints {Text(listedHints)}; a card a request reads itself: plan {Text(readPlans)}, hints {Text(readHints)}; {differ} of {cards.Count} cards differ.");
    Require(differ == 0, "A card from the list is the card a request reads itself.");
    Require(listedPlans.Max() <= ListedCardBoundMilliseconds && listedHints.Max() <= ListedCardBoundMilliseconds, $"A card from a list as new as the library takes at most {ListedCardBoundMilliseconds} ms.");
    // The first plan a request reads itself reads the library as a whole first.
    Require(readPlans.Skip(1).Max() <= ReadCardBoundMilliseconds && readHints.Max() <= ReadCardBoundMilliseconds, $"A card a request reads itself takes at most {ReadCardBoundMilliseconds} ms.");
  }

  /// <summary>How long each read took, in milliseconds, in the order read; what each read gave goes to <paramref name="answers"/>.</summary>
  private static double[] Times(IEnumerable<string> keys, Func<string, JsonObject?> read, Dictionary<string, string> answers)
  {
    var times = new List<double>();
    foreach (var key in keys)
    {
      var watch = Stopwatch.StartNew();
      var answer = read(key);
      times.Add(watch.Elapsed.TotalMilliseconds);
      answers[key] = answer?.ToJsonString() ?? string.Empty;
    }

    return times.ToArray();
  }

  private static string Text(double[] times)
  {
    var sorted = times.Order().ToArray();
    return $"first {times[0]:F1} ms, median {sorted[sorted.Length / 2]:F1} ms, most {sorted[^1]:F1} ms ({times.Length})";
  }

  /// <summary>
  /// What was seeded: how many photos have no place and how many only a date, how many of those a look-alike lent a
  /// time, how many photos show people, how many stays the location history has, and at how many positions (the
  /// homes and the stays) a place key may be looked for.
  /// </summary>
  private sealed record Seeded(int Unplaced, int DateOnly, int Lent, int WithPeople, int Stays, int Positions);

  private static Seeded Seed(string databasePath, string root, int count)
  {
    var random = new Random(7);
    var first = new DateOnly(2021, 1, 1);
    const int dayCount = 1_100;
    const int placeCount = 300;
    var perDay = Math.Max(4, count / dayCount);
    var files = Enumerable.Range(0, count)
        .Select(index => ($"t{index:000000}", first.AddDays(Math.Min(dayCount - 1, index / perDay)).ToString("yyyy'/'MM-dd", CultureInfo.InvariantCulture) + $"/IMG_{index % 9_000 + 1:0000}.jpg", 42_000L))
        .ToArray();
    // Imported in any order, as a real library is: the order the library holds its photos in is not the order they were taken in.
    new Random(11).Shuffle(files);
    LibraryTestRecords.SeedFiles(databasePath, "job_scale", root, files);

    var unplaced = 0;
    var dateOnly = 0;
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"""
        INSERT INTO persons (id, name, state, created_by, created_at, updated_at) VALUES ('person_me', 'Ada Lind', 'active', 'user', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('people.me', '"person_me"', 'change_scale', '2026-01-01T00:00:00Z');
        {string.Concat(Homes.Select((home, index) => string.Create(CultureInfo.InvariantCulture, $"""
        INSERT INTO homes (id, kind, label, latitude, longitude, state, created_at, updated_at)
        VALUES ('home_{index}', 'home', 'Home {index}', {home.Latitude}, {home.Longitude}, 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO home_stays (id, home_id, person_id, from_month, to_month, state, created_at, updated_at)
        VALUES ('home_stay_{index}', 'home_{index}', 'person_me', '{first.AddMonths(index * 7):yyyy-MM}', '{first.AddMonths((index * 7) + 20):yyyy-MM}', 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO places (id, level, kind, label, name, country, latitude, longitude, updated_at) VALUES ('place_home_{index}', 'local', 'named', 'Homestead {index}', 'Homestead {index}', 'Norway', {home.Latitude}, {home.Longitude}, '2026-01-01T00:00:00Z');
        """)))}
        """;
    command.ExecuteNonQuery();

    var places = new (string Id, double Latitude, double Longitude)[placeCount];
    command.CommandText = "INSERT INTO places (id, level, kind, label, name, country, latitude, longitude, updated_at) VALUES ($id, 'local', 'named', $label, $label, 'Norway', $lat, $lon, '2026-01-01T00:00:00Z');";
    for (var index = 0; index < placeCount; index++)
    {
      places[index] = ($"place_{index}", 58 + (random.NextDouble() * 12), 5 + (random.NextDouble() * 20));
      command.Parameters.Clear();
      command.Parameters.AddWithValue("$id", places[index].Id);
      command.Parameters.AddWithValue("$label", $"Place {index}");
      command.Parameters.AddWithValue("$lat", places[index].Latitude);
      command.Parameters.AddWithValue("$lon", places[index].Longitude);
      command.ExecuteNonQuery();
    }

    // The people in the photos, some of whom live at one of the places, and the special days of each year.
    command.CommandText = "INSERT INTO persons (id, name, state, created_by, created_at, updated_at) VALUES ($id, $name, 'active', 'user', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');";
    for (var index = 0; index < People; index++)
    {
      command.Parameters.Clear();
      command.Parameters.AddWithValue("$id", $"person_{index}");
      command.Parameters.AddWithValue("$name", $"Friend{index} Lind");
      command.ExecuteNonQuery();
    }

    command.CommandText = """
        INSERT INTO homes (id, kind, label, latitude, longitude, state, created_at, updated_at)
        VALUES ($id, 'home', 'Their home', $lat, $lon, 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO home_stays (id, home_id, person_id, from_month, to_month, state, created_at, updated_at)
        VALUES ($stayId, $id, $person, $from, NULL, 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        """;
    for (var index = 0; index < PeopleWithHomes; index++)
    {
      command.Parameters.Clear();
      command.Parameters.AddWithValue("$id", $"home_of_{index}");
      command.Parameters.AddWithValue("$stayId", $"home_stay_of_{index}");
      command.Parameters.AddWithValue("$person", $"person_{index}");
      command.Parameters.AddWithValue("$lat", places[index * 40].Latitude);
      command.Parameters.AddWithValue("$lon", places[index * 40].Longitude);
      command.Parameters.AddWithValue("$from", $"{first:yyyy-MM}");
      command.ExecuteNonQuery();
    }

    command.CommandText = "INSERT INTO calendar_days (date, name, kind) VALUES ($date, $name, $kind);";
    for (var year = first.Year; year <= first.AddDays(dayCount).Year; year++)
    {
      foreach (var (monthDay, name, kind) in SpecialDays)
      {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$date", $"{year}-{monthDay}");
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$kind", kind);
        command.ExecuteNonQuery();
      }
    }

    using var item = connection.CreateCommand();
    item.Transaction = transaction;
    item.CommandText = """
        UPDATE minnex_items SET captured_at = $at, captured_at_precision = $precision, latitude = $lat, longitude = $lon, camera_model = 'Camera', width = 4000, height = 3000 WHERE id = $id;
        INSERT INTO file_copy_provenance (revision_id, schema_version, evidence_version, resolve_job_id, resolved_at, conflict_count, null_field_count, doc)
        SELECT shown_revision_id, 1, 1, 'job_scale', '2026-01-01T00:00:00Z', 0, 0, jsonb('{"fields":{"captured_at":{"category":"exif"}}}') FROM minnex_items WHERE id = $id;
        """;
    using var placed = connection.CreateCommand();
    placed.Transaction = transaction;
    placed.CommandText = """
        INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, inputs, stage_version, derived_by, derived_at)
        VALUES ($id, $lat, $lon, 'gps', 1, 0, $place, 'seeded', 1, 'name_places', '2026-01-01T00:00:00Z');
        """;
    using var alike = connection.CreateCommand();
    alike.Transaction = transaction;
    alike.CommandText = """
        INSERT INTO similar_items (minnex_item_id, model_id, revision_id, neighbors, near_duplicate_group, found_at)
        SELECT id, 'model_scale', shown_revision_id, $neighbors, NULL, '2026-01-01T00:00:00Z' FROM minnex_items WHERE id = $id;
        """;
    using var noCamera = connection.CreateCommand();
    noCamera.Transaction = transaction;
    noCamera.CommandText = """
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        SELECT shown_revision_id, 1, 1, 'jpg', 'photo', 0, 'none', NULL, 0, 'No camera data', 'other', jsonb('[]'), jsonb('[]'), '2026-01-01T00:00:00Z' FROM minnex_items WHERE id = $id;
        """;
    using var shows = connection.CreateCommand();
    shows.Transaction = transaction;
    shows.CommandText = "INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, $person, 1);";
    using var stay = connection.CreateCommand();
    stay.Transaction = transaction;
    stay.CommandText = """
        INSERT INTO stays (id, owner_day, arrival_utc, departure_utc, latitude, longitude, accuracy_m, source_count, sources, found_from_positions, updated_at)
        VALUES ($id, $day, $arrival, $departure, $lat, $lon, 25, 1, '[]', 0, '2026-01-01T00:00:00Z');
        """;
    var ordinals = new Dictionary<string, long>(StringComparer.Ordinal);
    command.Parameters.Clear();
    command.CommandText = "SELECT id, ordinal FROM minnex_items;";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        ordinals[reader.GetString(0)] = reader.GetInt64(1);
      }
    }

    var withPeople = 0;
    var stays = 0;
    var lent = new List<(string Id, DateTime At, string From)>();
    for (var day = 0; day * perDay < count; day++)
    {
      var date = first.AddDays(Math.Min(dayCount - 1, day));
      // A new home every seven months.
      var home = Math.Min(Homes.Length - 1, (((date.Year - first.Year) * 12) + date.Month - 1) / 7);
      var (spotId, spotLatitude, spotLongitude) = random.NextDouble() < 0.7 ? ($"place_home_{home}", Homes[home].Latitude, Homes[home].Longitude) : places[random.Next(placeCount)];
      var start = 8 * 60 + random.Next(8 * 60);
      var shoot = Enumerable.Range(day * perDay, Math.Min(perDay, count - (day * perDay))).Select(index => $"minnex_item_t{index:000000}").ToArray();
      // Every day or two a stretch of photos without a place, minutes from the day's photos and looking like them;
      // now and then a photo with only a date between the camera's numbered photos, one in three of them with a time
      // a look-alike three days before lent it.
      var withoutPlace = day % 3 != 2 ? shoot.Skip(shoot.Length / 2).Take(1 + random.Next(3)).ToHashSet(StringComparer.Ordinal) : [];
      var onlyDate = day % 5 == 1 ? shoot[^2] : null;
      if (onlyDate is not null && day % 15 == 1)
      {
        lent.Add((onlyDate, date.AddDays(-3).ToDateTime(new TimeOnly(12, 0)), shoot[0]));
      }

      // One of the people is in most of the day's photos, and now and then another in half of them.
      var company = random.Next(People);
      var second = random.NextDouble() < 0.3 ? random.Next(People) : company;
      for (var position = 0; position < shoot.Length; position++)
      {
        var id = shoot[position];
        var minute = start + (position * 3);
        var located = !withoutPlace.Contains(id) && id != onlyDate;
        item.Parameters.Clear();
        item.Parameters.AddWithValue("$id", id);
        item.Parameters.AddWithValue("$at", id == onlyDate ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Create(CultureInfo.InvariantCulture, $"{date:yyyy-MM-dd}T{minute / 60:00}:{minute % 60:00}:00"));
        item.Parameters.AddWithValue("$precision", id == onlyDate ? "date" : "datetime");
        var latitude = spotLatitude + ((random.NextDouble() - 0.5) * 0.002);
        var longitude = spotLongitude + ((random.NextDouble() - 0.5) * 0.004);
        item.Parameters.AddWithValue("$lat", located ? latitude : DBNull.Value);
        item.Parameters.AddWithValue("$lon", located ? longitude : DBNull.Value);
        item.ExecuteNonQuery();
        var people = (position % 3 != 0 ? new[] { company } : []).Concat(position % 2 == 0 && second != company ? new[] { second } : []).ToArray();
        foreach (var person in people)
        {
          shows.Parameters.Clear();
          shows.Parameters.AddWithValue("$id", id);
          shows.Parameters.AddWithValue("$person", $"person_{person}");
          shows.ExecuteNonQuery();
        }

        withPeople += people.Length > 0 ? 1 : 0;
        if (located)
        {
          placed.Parameters.Clear();
          placed.Parameters.AddWithValue("$id", id);
          placed.Parameters.AddWithValue("$lat", latitude);
          placed.Parameters.AddWithValue("$lon", longitude);
          placed.Parameters.AddWithValue("$place", spotId);
          placed.ExecuteNonQuery();
          continue;
        }

        if (id == onlyDate)
        {
          dateOnly++;
          continue;
        }

        unplaced++;
        var neighbours = shoot.Where(other => !withoutPlace.Contains(other) && other != onlyDate).Take(2).Select(other => (ordinals[other], 0.9f)).ToArray();
        alike.Parameters.Clear();
        alike.Parameters.AddWithValue("$id", id);
        alike.Parameters.AddWithValue("$neighbors", SimilarItemsStore.Encode(neighbours));
        alike.ExecuteNonQuery();
        if (day % 4 == 0)
        {
          noCamera.Parameters.Clear();
          noCamera.Parameters.AddWithValue("$id", id);
          noCamera.ExecuteNonQuery();
        }
      }

      // Every other day the location history has the night at home and a stay where the photos were taken.
      if (day % 2 == 0)
      {
        foreach (var (suffix, latitude, longitude, hour, hours) in new[] { ("night", Homes[home].Latitude, Homes[home].Longitude, 0, 7), ("day", spotLatitude, spotLongitude, start / 60, 2) })
        {
          var arrival = date.ToDateTime(new TimeOnly(hour, 0));
          stay.Parameters.Clear();
          stay.Parameters.AddWithValue("$id", $"stay_{day}_{suffix}");
          stay.Parameters.AddWithValue("$day", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
          stay.Parameters.AddWithValue("$arrival", arrival.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
          stay.Parameters.AddWithValue("$departure", arrival.AddHours(hours).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
          stay.Parameters.AddWithValue("$lat", latitude + ((random.NextDouble() - 0.5) * 0.001));
          stay.Parameters.AddWithValue("$lon", longitude + ((random.NextDouble() - 0.5) * 0.002));
          stay.ExecuteNonQuery();
          stays++;
        }
      }
    }

    // What the stages read of every photo: its merged time, its image reading, its capture profile and its check for
    // sensitive content.
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO effective_values (minnex_item_id, captured_at_local, captured_at_precision, captured_at_source, captured_at_from, canonical_chosen_by, shown_file_count, provenance, signature, fused_at)
        SELECT id, captured_at, captured_at_precision, 'camera', canonical_file_copy_id, 'score', 1, jsonb('{}'), 'seeded', '2026-01-01T00:00:00Z' FROM minnex_items;
        INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, sharpness_raw, sensitive_scores, source_revision_id, stage_version, read_at)
        SELECT id, 'model_scale', 'vocabulary_scale', 'policy_scale', 'photo', 0.9, 0.5, NULL, '{}', shown_revision_id, 1, '2026-01-01T00:00:00Z' FROM minnex_items;
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        SELECT shown_revision_id, 1, 1, 'jpg', 'photo', 0, 'camera', 'Camera', 1, 'camera', 'camera', jsonb('[]'), jsonb('[]'), '2026-01-01T00:00:00Z' FROM minnex_items WHERE true
        ON CONFLICT (revision_id) DO NOTHING;
        INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
        SELECT id, 1, NULL, 'policy_scale', 'no_faces', 'read', 'not_sensitive', 0, '2026-01-01T00:00:00Z' FROM minnex_items;
        """;
    command.ExecuteNonQuery();
    command.CommandText = """
        UPDATE effective_values SET captured_at_local = $at, captured_at_precision = 'datetime', captured_at_source = 'copy', captured_at_from = $from, captured_at_sort_key = $key
        WHERE minnex_item_id = $id;
        """;
    foreach (var (id, at, lender) in lent)
    {
      command.Parameters.Clear();
      command.Parameters.AddWithValue("$id", id);
      command.Parameters.AddWithValue("$at", at.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
      command.Parameters.AddWithValue("$from", lender);
      command.Parameters.AddWithValue("$key", CaptureSortKey.From(at));
      command.ExecuteNonQuery();
    }

    transaction.Commit();
    return new Seeded(unplaced, dateOnly, lent.Count, withPeople, stays, Homes.Length + PeopleWithHomes + stays);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
