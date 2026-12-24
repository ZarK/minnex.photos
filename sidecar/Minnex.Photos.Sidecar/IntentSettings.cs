using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Settings that shape derived data (engine contract 4.3.14). Library settings are the same on
/// every host; each change is a change set with history and undo. Viewer preferences (<c>ui.*</c>)
/// belong to the person at one host: they are stored per host and have no history and no undo. Where the previews are is a choice for
/// one computer, so it is stored per host the same way.
/// </summary>
internal static class IntentSettings
{
  public const string SensitiveEnabled = "sensitive.enabled";
  public const string SensitiveLevel = "sensitive.level";
  public const string SensitiveFlagged = "sensitive.flagged";
  public const string AutoNaming = "faces.autoNaming";
  public const string Weather = "weather.enabled";

  /// <summary>Whether photos hidden in Apple Photos (and their copies) are kept out of sight (<c>hide</c>) or shown (<c>show</c>). It is its own switch, apart from the sensitivity check.</summary>
  public const string AppleHidden = "apple.hidden";

  /// <summary>Which place names come first for a photo that has both: the ones in its own metadata (<c>metadata</c>, Apple Photos' place names among them) or the app's own (<c>app</c>).</summary>
  public const string PlaceNames = "places.names";

  /// <summary>Whether camera photos with food are joined into meals and read through Minnex Node.</summary>
  public const string AnalyseFood = "food.analyse";

  /// <summary>Whether albums from Apple Photos (osxphotos), Google Takeout, and Minnex XMP sidecars are created automatically.</summary>
  public const string ImportAlbums = "albums.importFromSources";

  /// <summary>Whether favorites from exported libraries (Apple Photos osxphotos) are marked automatically.</summary>
  public const string ImportFavorites = "favorites.importFromSources";
  public const string HomeCountry = "days.homeCountry";
  public const string HomeRegion = "days.homeRegion";
  public const string Religions = "days.religions";
  public const string SchoolHolidays = "days.schoolHolidays";

  /// <summary>Whether the holidays, flag days and traditions of the home country count as special days.</summary>
  public const string National = "days.national";

  /// <summary>Whether the birthdays, memorials and other dates of the people in the library count as special days.</summary>
  public const string Family = "days.family";

  /// <summary>Whether people who have passed are remembered on their birthday.</summary>
  public const string RememberOnBirthday = "days.rememberOnBirthday";

  /// <summary>Whether people who have passed are remembered on the anniversary of their death.</summary>
  public const string RememberOnDeathDay = "days.rememberOnDeathDay";

  /// <summary>Whether the equinoxes and solstices count as special days.</summary>
  public const string Seasons = "days.seasons";
  public const string SchoolRegion = "days.schoolRegion";
  public const string SchoolCalendar = "days.schoolCalendar";
  public const string Me = "people.me";

  /// <summary>
  /// Whether this computer keeps the previews in the library folder instead of the cache folder: for photos on a NAS,
  /// where making the previews again is slow, so they are backed up with the library. The engine uses it from its next start.
  /// </summary>
  public const string PreviewsInLibrary = "previews.inLibrary";

  /// <summary>The capability permission groups enabled for local MCP assistants on this host.</summary>
  public const string McpPermissions = "surfaces.mcpPermissions";

  /// <summary>The capability permission groups enabled for the local HTTP API on this host.</summary>
  public const string ApiPermissions = "surfaces.apiPermissions";

  /// <summary>The order of the steps that can run at the same time, which every new job takes (<see cref="LibraryStepOrder"/>).</summary>
  public const string StageOrder = "pipeline.stageOrder";

  public const string PerceptualHammingThreshold = "duplicates.perceptualHammingThreshold";
  public const string ImportDhashDistance = "duplicates.importDhashDistance";
  public const string ImportDhashDistanceWithFractions = "duplicates.importDhashDistanceWithFractions";
  public const string SmallerCopyCosine = "duplicates.smallerCopyCosine";
  public const string LookAlikeCosine = "duplicates.lookAlikeCosine";
  public const string AnyDayLookAlikeCosine = "duplicates.anyDayLookAlikeCosine";
  public const string SameShotThreshold = "duplicates.sameShotThreshold";

  /// <summary>The weight of technical media evidence in the score that chooses the file that shows a photo.</summary>
  public const string FormatWeight = "duplicates.canonicalScoring.formatWeight";

  /// <summary>The weight of pixel count in the score that chooses the file that shows a photo.</summary>
  public const string PixelWeight = "duplicates.canonicalScoring.pixelWeight";

  /// <summary>The weight of compression evidence in the score that chooses the file that shows a photo.</summary>
  public const string SizeWeight = "duplicates.canonicalScoring.sizeWeight";

  /// <summary>The weight of source relationship in the score that chooses the file that shows a photo.</summary>
  public const string SourceWeight = "duplicates.canonicalScoring.sourceWeight";

  /// <summary>The weight of filename signal in the score that chooses the file that shows a photo.</summary>
  public const string FilenameWeight = "duplicates.canonicalScoring.filenameWeight";

  /// <summary>The weight of source folder signal in the score that chooses the file that shows a photo.</summary>
  public const string FolderWeight = "duplicates.canonicalScoring.folderWeight";

  private static readonly JsonElement NullElement = JsonDocument.Parse("null").RootElement.Clone();
  private static readonly string[] ReligionNames = { "christian", "orthodox", "jewish", "islamic", "hindu", "chinese", "buddhist" };
  private static readonly double[] TextScales = { 0.75, 0.8125, 0.875, 1, 1.125, 1.25, 1.375, 1.5, 1.75, 2 };

  /// <summary>
  /// One setting: its key, whether it belongs to the library, its default, and how a value is
  /// checked. <see cref="Check"/> returns the value to store, or throws for the field.
  /// <see cref="DescribeValue"/> says a value as the history shows it, when the stored value is not words a person reads.
  /// </summary>
  internal sealed record Definition(string Key, bool Library, JsonNode? Default, string Label, string? WriteKind, Func<JsonElement, string, JsonNode?> Check, Func<JsonNode?, string>? DescribeValue = null);

  public static readonly IReadOnlyList<Definition> All = new Definition[]
  {
    new(SensitiveEnabled, true, false, "Detect sensitive photos", IntentWriteKind.SensitivitySetting, Flag),
    new(SensitiveLevel, true, "standard", "Sensitive level", IntentWriteKind.SensitivitySetting, Choice("standard", "strict", "strictest")),
    new(SensitiveFlagged, true, "blur", "Flagged photos", IntentWriteKind.SensitivitySetting, Choice("hide", "blur", "show")),
    new(AutoNaming, true, "on", "Automatic naming", IntentWriteKind.AutoNamingSetting, Choice("on", "off")),
    new(Weather, true, false, "Weather lookups", IntentWriteKind.WeatherSetting, Flag),
    new(AppleHidden, true, "hide", "Photos hidden in Apple Photos", IntentWriteKind.AppleHiddenSetting, Choice("hide", "show")),
    new(PlaceNames, true, "metadata", "Place names first from", IntentWriteKind.PlaceNamesSetting, Choice("metadata", "app")),
    new(AnalyseFood, true, false, "Analyse food", IntentWriteKind.FoodSetting, Flag),
    new(ImportAlbums, true, false, "Import albums from exported libraries", IntentWriteKind.Album, Flag),
    new(ImportFavorites, true, false, "Import favorites from exported libraries", IntentWriteKind.Favorite, Flag),
    new(HomeCountry, true, "NO", "Home country", IntentWriteKind.CalendarSetting, CountryCode),
    new(HomeRegion, true, null, "Home region", IntentWriteKind.CalendarSetting, CalendarRegion),
    new(Religions, true, new JsonArray("christian"), "Religious calendars", IntentWriteKind.CalendarSetting, ReligionList),
    new(SchoolHolidays, true, true, "School holidays", IntentWriteKind.CalendarSetting, Flag),
    new(National, true, true, "National calendar", IntentWriteKind.CalendarSetting, Flag),
    new(Family, true, true, "Family calendar", IntentWriteKind.CalendarSetting, Flag),
    new(RememberOnBirthday, true, true, "Remember on their birthday", IntentWriteKind.CalendarSetting, Flag),
    new(RememberOnDeathDay, true, false, "Remember on the anniversary of their death", IntentWriteKind.CalendarSetting, Flag),
    new(Seasons, true, true, "Seasons", IntentWriteKind.CalendarSetting, Flag),
    new(SchoolRegion, true, null, "School region", IntentWriteKind.CalendarSetting, IntentSchoolCalendar.RegionValue),
    new(SchoolCalendar, true, null, "Own school calendar", IntentWriteKind.CalendarSetting, IntentSchoolCalendar.CalendarValue),
    new(Me, true, null, "You", IntentWriteKind.MeSetting, PersonId),
    new(StageOrder, true, new JsonArray(), "Step order", null, LibraryStepOrder.Check, LibraryStepOrder.Describe),
    new(PerceptualHammingThreshold, true, CopyCandidates.IndexDhashDistance, "dHash distance of near-duplicates", null, Integer(0, 63)),
    new(ImportDhashDistance, true, CopyCandidates.ImportDhashDistance, "dHash distance of files taken in the same second", null, Integer(0, 64)),
    new(ImportDhashDistanceWithFractions, true, CopyCandidates.ImportDhashDistanceWithFractions, "dHash distance of files taken in the same fraction of a second", null, Integer(0, 64)),
    new(SmallerCopyCosine, true, 0.97, "Likeness of a smaller copy", null, Number(-1, 1)),
    new(LookAlikeCosine, true, 0.90, "Likeness of a look-alike taken the same day", null, Number(-1, 1)),
    new(AnyDayLookAlikeCosine, true, 0.95, "Likeness of a look-alike on any day", null, Number(-1, 1)),
    new(SameShotThreshold, true, SameShotScore.Threshold, "Same-shot score of the pixel test", null, Number(-1, 1)),
    new(FormatWeight, true, 0.30, "Weight of technical media evidence", null, Weight),
    new(PixelWeight, true, 0.20, "Weight of pixel count", null, Weight),
    new(SizeWeight, true, 0.15, "Weight of compression evidence", null, Weight),
    new(SourceWeight, true, 0.05, "Weight of source relationship", null, Weight),
    new(FilenameWeight, true, 0.05, "Weight of filename signal", null, Weight),
    new(FolderWeight, true, 0.05, "Weight of source folder signal", null, Weight),
    new(PreviewsInLibrary, false, false, "Previews in the library folder", null, Flag),
    new(McpPermissions, false, new JsonArray(PhotoPermissionGroup.DefaultMcp.Select(group => (JsonNode?)group).ToArray()), "MCP assistant permissions", null, PermissionGroupList),
    new(ApiPermissions, false, new JsonArray(PhotoPermissionGroup.DefaultApi.Select(group => (JsonNode?)group).ToArray()), "Local HTTP API permissions", null, PermissionGroupList),
    new("ui.textScale", false, 1, "Text size", null, TextScale),
    new("ui.theme", false, "system", "Appearance", null, Choice("system", "light", "dark")),
    new("ui.filterStyle", false, "list", "Filter style", null, Choice("list", "circles", "visual")),
    new("ui.scrubberMode", false, "slim", "Scrubber width", null, Choice("slim", "wide")),
    new("ui.photoSize", false, 176, "Photo size", null, Integer(72, 380)),
    new("ui.photoLayout", false, "days", "Photo layout", null, Choice("days", "chapters", "grid")),
    new("ui.gridSort", false, "new", "Sort", null, Choice("new", "old", "count", "name")),
    new("ui.stackLevel", false, "moments", "Default stack level", null, Choice("photos", "bursts", "moments", "lookAlikes", "scenes")),
    new("ui.reduceMotion", false, null, "Reduced motion", null, FlagOrNull),
    new("ui.filterOrder", false, new JsonArray(), "Filter order", null, KeyList),
    new("ui.filterHidden", false, new JsonArray(), "Hidden filters", null, KeyList),
    new("ui.photoDetails", false, false, "Photo details open", null, Flag),
    new("ui.sensitiveActions", false, false, "Sensitive choices for chosen photos", null, Flag),
    new("ui.detailsOrder", false, new JsonArray(), "Photo details order", null, KeyList),
    new("ui.detailsHidden", false, new JsonArray(), "Hidden photo details", null, KeyList),
    new("ui.detailsStart", false, "closed", "Photo details start", null, Choice("open", "closed")),
    new("ui.videoAutoplay", false, true, "Videos play when opened", null, Flag),
    new("ui.peopleWithMode", false, "untangle", "Social circles view", null, Choice("untangle", "seasons", "circles", "around")),
    new("ui.peopleWithCameraOnly", false, false, "Social circles camera photos only", null, Flag),
  };

  private static readonly Dictionary<string, Definition> ByKey = All.ToDictionary(definition => definition.Key, StringComparer.Ordinal);

  public static Definition? Find(string key) => ByKey.GetValueOrDefault(key);

  /// <summary>A library setting's value: the stored one, else its default.</summary>
  public static JsonNode? LibraryValue(IntentSqlContext ctx, string key)
  {
    var command = ctx.Command("SELECT value FROM library_settings WHERE key = $key;");
    command.Parameters.AddWithValue("$key", key);
    return command.ExecuteScalar() is string value ? JsonNode.Parse(value) : ByKey[key].Default?.DeepClone();
  }

  /// <summary><c>settings.set</c> {key, value}: a library setting as a logged change, a viewer preference for this host.</summary>
  public static void Set(IntentCommandContext c)
  {
    c.Payload.AllowOnly("key", "value");
    c.RequireTargetCount(0, string.Empty);
    var key = c.Payload.RequiredString("key");
    var definition = Find(key) ?? throw new IntentValidationException(c.Payload.Field("key"), $"'{key}' is not a setting.");
    if (!c.Payload.Has("value"))
    {
      throw new IntentValidationException(c.Payload.Field("value"), "value is required.");
    }

    var value = definition.Check(c.Payload.OptionalElement("value") ?? NullElement, c.Payload.Field("value"));
    if (!definition.Library)
    {
      SetViewerPreference(c, key, value);
      return;
    }

    string? personId = null;
    if (key == Me)
    {
      personId = IntentPetCommands.NotAPet(c, c.Person(value!.GetValue<string>(), c.Payload.Field("value")), c.Payload.Field("value"));
      value = JsonValue.Create(personId);
    }

    c.Write.Set(IntentKey.Of(IntentTargetKind.LibrarySetting, key, "value"), value, personId: personId);
    c.Action = "setting.set";
    c.Label = Line(key, value);
    if (definition.WriteKind is not null)
    {
      c.Write.Queue(definition.WriteKind);
    }
  }

  /// <summary><c>settings.get</c>: every setting with its value and whether it is the default.</summary>
  public static JsonObject Get(IntentSqlContext ctx, string? hostId)
  {
    var library = new JsonObject();
    var viewer = new JsonObject();
    var stored = new Dictionary<string, (string Value, string? ChangeId, string UpdatedAt)>(StringComparer.Ordinal);
    var command = ctx.Command("SELECT key, value, change_id, updated_at FROM library_settings;");
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        stored[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3));
      }
    }

    var preferences = new Dictionary<string, (string Value, string UpdatedAt)>(StringComparer.Ordinal);
    if (hostId is not null)
    {
      var hostCommand = ctx.Command("SELECT key, value, updated_at FROM host_settings WHERE host_id = $host;");
      hostCommand.Parameters.AddWithValue("$host", hostId);
      using var reader = hostCommand.ExecuteReader();
      while (reader.Read())
      {
        preferences[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2));
      }
    }

    foreach (var definition in All)
    {
      if (definition.Library)
      {
        library[definition.Key] = stored.TryGetValue(definition.Key, out var row)
            ? new JsonObject { ["value"] = JsonNode.Parse(row.Value), ["isDefault"] = false, ["changeId"] = row.ChangeId, ["updatedAt"] = row.UpdatedAt }
            : new JsonObject { ["value"] = definition.Default?.DeepClone(), ["isDefault"] = true };
      }
      else
      {
        viewer[definition.Key] = preferences.TryGetValue(definition.Key, out var row)
            ? new JsonObject { ["value"] = JsonNode.Parse(row.Value), ["isDefault"] = false, ["updatedAt"] = row.UpdatedAt }
            : new JsonObject { ["value"] = definition.Default?.DeepClone(), ["isDefault"] = true };
      }
    }

    return new JsonObject { ["hostId"] = hostId, ["library"] = library, ["viewer"] = viewer };
  }

  /// <summary>A setting of this host: the stored value, else its default.</summary>
  public static JsonNode? HostValue(Microsoft.Data.Sqlite.SqliteConnection connection, string hostId, string key)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT value FROM host_settings WHERE host_id = $host AND key = $key;";
    command.Parameters.AddWithValue("$host", hostId);
    command.Parameters.AddWithValue("$key", key);
    return command.ExecuteScalar() is string value ? JsonNode.Parse(value) : ByKey[key].Default?.DeepClone();
  }

  /// <summary>Reads a host permission group list from SQLite, falling back to the setting's default when absent or before database bootstrap, and failing closed when a stored row is corrupt or unreadable.</summary>
  public static IReadOnlyList<string> ReadHostPermissions(string? databasePath, string hostId, string key)
  {
    var fallback = key == McpPermissions ? PhotoPermissionGroup.DefaultMcp : PhotoPermissionGroup.DefaultApi;
    if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
    {
      return fallback;
    }

    try
    {
      using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
      {
        DataSource = databasePath,
        Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
        Pooling = false,
        DefaultTimeout = 5,
      }.ToString());
      connection.Open();

      using (var tableCheck = connection.CreateCommand())
      {
        tableCheck.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'host_settings';";
        if (tableCheck.ExecuteScalar() is null)
        {
          return fallback;
        }
      }

      using var command = connection.CreateCommand();
      command.CommandText = "SELECT value FROM host_settings WHERE host_id = $host AND key = $key;";
      command.Parameters.AddWithValue("$host", hostId);
      command.Parameters.AddWithValue("$key", key);
      var raw = command.ExecuteScalar();
      if (raw is null or DBNull)
      {
        return fallback;
      }

      if (raw is string text && JsonNode.Parse(text) is JsonArray array)
      {
        return PhotoPermissionGroup.Normalize(array.Select(node => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : string.Empty));
      }

      return Array.Empty<string>();
    }
    catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or JsonException or IOException)
    {
      return Array.Empty<string>();
    }
  }

  /// <summary>A setting's change as the history names it: its label and its value, such as "Sensitive level: strict".</summary>
  public static string Line(string key, JsonNode? value) => Find(key) is { } definition
      ? $"{definition.Label}: {(definition.DescribeValue is { } describe ? describe(value) : Describe(value))}"
      : $"{key}: {Describe(value)}";

  private static string Describe(JsonNode? value) => value switch
  {
    null => "none",
    JsonValue scalar when scalar.TryGetValue<bool>(out var flag) => flag ? "on" : "off",
    JsonValue scalar when scalar.TryGetValue<string>(out var text) => text,
    JsonArray array => array.Count == 0 ? "none" : string.Join(", ", array.Select(item => item?.ToString())),
    JsonObject calendar when calendar["breaks"] is JsonArray breaks => IntentSchoolCalendar.Describe(breaks.Count),
    _ => IntentJson.Text(value),
  };

  private static void SetViewerPreference(IntentCommandContext c, string key, JsonNode? value)
  {
    var hostId = c.Services.HostId ?? throw new IntentValidationException(c.Payload.Field("key"), "This engine has no host id for viewer preferences.");
    var command = c.Write.Command("""
        INSERT INTO host_settings (host_id, key, value, updated_at) VALUES ($host, $key, $value, $now)
        ON CONFLICT (host_id, key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
        """);
    command.Parameters.AddWithValue("$host", hostId);
    command.Parameters.AddWithValue("$key", key);
    command.Parameters.AddWithValue("$value", value is null ? "null" : IntentJson.Text(value));
    command.Parameters.AddWithValue("$now", c.Write.Now);
    command.ExecuteNonQuery();
    c.Action = "setting.set";
  }

  private static Func<JsonElement, string, JsonNode?> Choice(params string[] choices) => (value, field) =>
      value.ValueKind == JsonValueKind.String && choices.Contains(value.GetString(), StringComparer.Ordinal)
          ? JsonValue.Create(value.GetString())!
          : throw new IntentValidationException(field, $"value must be one of {string.Join(", ", choices)}.");

  private static JsonNode Flag(JsonElement value, string field) => value.ValueKind switch
  {
    JsonValueKind.True => JsonValue.Create(true),
    JsonValueKind.False => JsonValue.Create(false),
    _ => throw new IntentValidationException(field, "value must be true or false."),
  };

  private static JsonNode? FlagOrNull(JsonElement value, string field) =>
      value.ValueKind == JsonValueKind.Null ? null : Flag(value, field);

  private static Func<JsonElement, string, JsonNode?> Integer(int min, int max) => (value, field) =>
      value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= min && number <= max
          ? JsonValue.Create(number)
          : throw new IntentValidationException(field, $"value must be a whole number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}.");

  private static Func<JsonElement, string, JsonNode?> Number(double min, double max) => (value, field) =>
      value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) && number >= min && number <= max
          ? JsonValue.Create(number)
          : throw new IntentValidationException(field, $"value must be a number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}.");

  private static JsonNode Weight(JsonElement value, string field) =>
      value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0
          ? JsonValue.Create(number)
          : throw new IntentValidationException(field, "value must be a number of 0 or more.");

  private static JsonNode TextScale(JsonElement value, string field) =>
      value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var scale) && TextScales.Contains(scale)
          ? JsonValue.Create(scale)
          : throw new IntentValidationException(field, $"value must be one of {string.Join(", ", TextScales.Select(step => step.ToString(CultureInfo.InvariantCulture)))}.");

  /// <summary>An ISO 3166-1 alpha-2 country code, such as NO.</summary>
  private static JsonNode CountryCode(JsonElement value, string field) =>
      value.ValueKind == JsonValueKind.String && value.GetString() is { Length: 2 } code && code.All(char.IsAsciiLetterUpper)
          ? JsonValue.Create(code)
          : throw new IntentValidationException(field, "value must be a two-letter country code, such as NO.");

  /// <summary>
  /// A subdivision of the calendar data as "&lt;country&gt;-&lt;code&gt;", such as NO-03 or DE-BY; null follows the
  /// user's own home and else the region of the capital. It counts only while its country is the home country.
  /// </summary>
  private static JsonNode? CalendarRegion(JsonElement value, string field)
  {
    if (value.ValueKind == JsonValueKind.Null)
    {
      return null;
    }

    var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    if (text is { Length: > 3 } && text[2] == '-' && text[..2].All(char.IsAsciiLetterUpper)
        && Stories.CalendarPack.Shipped.HasSubdivision(text[..2], text[3..]))
    {
      return JsonValue.Create(text);
    }

    throw new IntentValidationException(field, "value must be a region of the calendar data as <country>-<code>, such as NO-03, or null.");
  }

  /// <summary>The most keys a key list holds, and the longest key.</summary>
  private const int MostKeys = 200;
  private const int LongestKey = 80;

  /// <summary>
  /// A list of keys in the order the viewer chose, each once: the filters by dimension, or the sections of the photo
  /// details; in that order, or the ones hidden.
  /// </summary>
  private static JsonNode KeyList(JsonElement value, string field)
  {
    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MostKeys)
    {
      throw new IntentValidationException(field, $"value must be a list of at most {MostKeys} keys.");
    }

    var keys = new List<string>();
    foreach (var item in value.EnumerateArray())
    {
      var key = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
      if (string.IsNullOrWhiteSpace(key) || key.Length > LongestKey)
      {
        throw new IntentValidationException(field, $"value must be a list of keys of at most {LongestKey} characters.");
      }

      if (!keys.Contains(key, StringComparer.Ordinal))
      {
        keys.Add(key);
      }
    }

    return new JsonArray(keys.Select(key => (JsonNode?)JsonValue.Create(key)).ToArray());
  }

  private static JsonNode ReligionList(JsonElement value, string field)
  {
    if (value.ValueKind != JsonValueKind.Array)
    {
      throw new IntentValidationException(field, $"value must be a list of religions: {string.Join(", ", ReligionNames)}.");
    }

    var chosen = new List<string>();
    foreach (var item in value.EnumerateArray())
    {
      var name = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
      if (name is null || !ReligionNames.Contains(name, StringComparer.Ordinal))
      {
        throw new IntentValidationException(field, $"value must be a list of religions: {string.Join(", ", ReligionNames)}.");
      }

      if (!chosen.Contains(name, StringComparer.Ordinal))
      {
        chosen.Add(name);
      }
    }

    // One order for every list, so the same choice is always the same value.
    return new JsonArray(ReligionNames.Where(chosen.Contains).Select(name => (JsonNode?)name).ToArray());
  }

  private const int MostPermissionGroups = 32;

  private static JsonNode PermissionGroupList(JsonElement value, string field)
  {
    var valid = string.Join(", ", PhotoPermissionGroup.All);
    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MostPermissionGroups)
    {
      throw new IntentValidationException(field, $"value must be a list of permission groups: {valid}.");
    }

    var chosen = new List<string>();
    foreach (var item in value.EnumerateArray())
    {
      var name = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
      if (name is null || !PhotoPermissionGroup.IsValid(name))
      {
        throw new IntentValidationException(field, $"value must be a list of permission groups: {valid}.");
      }

      if (!chosen.Contains(name, StringComparer.Ordinal))
      {
        chosen.Add(name);
      }
    }

    return new JsonArray(PhotoPermissionGroup.All.Where(chosen.Contains).Select(name => (JsonNode?)name).ToArray());
  }

  /// <summary>
  /// The person who is the user. The value names a person; whether "me" can be taken away again,
  /// leaving nobody as the user, is not decided, so a null value is not accepted.
  /// </summary>
  private static JsonNode PersonId(JsonElement value, string field) =>
      value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
          ? JsonValue.Create(value.GetString()!.Trim())!
          : throw new IntentValidationException(field, "value must be the id of the person who is you.");
}
