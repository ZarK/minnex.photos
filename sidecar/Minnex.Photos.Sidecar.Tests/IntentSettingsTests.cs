using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>Library settings with history and undo, and viewer preferences per host without either.</summary>
internal static class IntentSettingsTests
{
  public static void Run()
  {
    NewLibrariesUseTheDefaults();
    LibrarySettingsAreLoggedAndUndone();
    SettingValuesAreChecked();
    ViewerPreferencesArePerHostWithoutHistory();
    TheFilterOrderIsAListOfKeysEachOnce();
    ThePhotoDetailsStayOpenOnThisHost();
    FiltersAndDetailSectionsAreOrderedAndHiddenPerHost();
    DetailSectionsStartClosedAndVideosPlay();
    ThemePreferenceIsPerHostWithoutHistoryAndRejectsUnknownValues();
    PeopleWithPreferencesArePerHostWithoutHistoryAndRejectUnknownValues();
    DefaultStackLevelIsPerHostWithoutHistoryAndRejectsUnknownLevels();
    SurfacePermissionsArePerHostNormalizeOrderAndRejectUnknownGroups();
    AnImportWithWeatherTurnsWeatherLookupsOn();
    ContactsAreNoSetting();
    CopyThresholdSettingsDefaultsValidationAndHistory();
    Console.WriteLine("Intent settings tests passed.");
  }

  /// <summary>Appearance theme defaults to system, saves per host without history, and rejects unknown themes.</summary>
  private static void ThemePreferenceIsPerHostWithoutHistoryAndRejectsUnknownValues()
  {
    using var library = new IntentTestLibrary();
    var initial = library.Service.Settings()["viewer"]!["ui.theme"]!;
    Require(initial["value"]!.GetValue<string>() == "system" && initial["isDefault"]!.GetValue<bool>(), "Appearance theme defaults to system.");

    foreach (var theme in new[] { "light", "dark", "system" })
    {
      var set = library.Run("settings.set", new { key = "ui.theme", value = theme }, surface: "settings");
      Require(set.ChangeSetId is null && set.LogIds.Count == 0, "Theme preference has no undo history.");
      var current = library.Service.Settings()["viewer"]!["ui.theme"]!;
      Require(current["value"]!.GetValue<string>() == theme && !current["isDefault"]!.GetValue<bool>(), $"ui.theme reads back {theme}.");
    }

    library.Run("settings.set", new { key = "ui.theme", value = "dark" }, surface: "settings");
    var otherHost = library.CreateService(library.Services with { HostId = "host_other" });
    var otherTheme = otherHost.Settings()["viewer"]!["ui.theme"]!;
    Require(otherTheme["value"]!.GetValue<string>() == "system" && otherTheme["isDefault"]!.GetValue<bool>(), "Another host keeps its own default theme.");

    library.Fails("settings.set", new { key = "ui.theme", value = "neon" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.theme", value = 123 }, null, "payload.value", surface: "settings");
  }

  /// <summary>Names and birthdays come from Minnex Contacts when it runs: there is no contacts file to set.</summary>
  private static void ContactsAreNoSetting()
  {
    using var library = new IntentTestLibrary();
    Require(library.Service.Settings()["viewer"]!["contacts.file"] is null, "A new library has no contacts file setting.");
    library.Fails("settings.set", new { key = "contacts.file", value = Path.Combine(Path.GetTempPath(), "Contacts", "cards.vcf") }, null, "payload.key", surface: "settings");
  }

  /// <summary>
  /// The hidden filters, and the order and the hidden sections of the photo details, are lists of keys kept in the
  /// viewer's order, each once, for this host only.
  /// </summary>
  private static void FiltersAndDetailSectionsAreOrderedAndHiddenPerHost()
  {
    using var library = new IntentTestLibrary();
    var otherHost = library.CreateService(library.Services with { HostId = "host_other" });
    string[] Keys(bool here, string key) => (here ? library.Service : otherHost).Settings()["viewer"]![key]!["value"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
    foreach (var key in new[] { "ui.filterHidden", "ui.detailsOrder", "ui.detailsHidden" })
    {
      var setting = library.Service.Settings()["viewer"]![key]!;
      Require(setting["value"]!.AsArray().Count == 0 && setting["isDefault"]!.GetValue<bool>(), $"{key} starts empty: every filter and section shows, in the order of the app.");
    }

    library.Run("settings.set", new { key = "ui.filterHidden", value = new[] { "import", "tidy", "import" } }, surface: "settings");
    library.Run("settings.set", new { key = "ui.detailsOrder", value = new[] { "weather", "people", "when" } }, surface: "settings");
    library.Run("settings.set", new { key = "ui.detailsHidden", value = new[] { "history" } }, surface: "settings");
    Require(Keys(true, "ui.filterHidden").SequenceEqual(new[] { "import", "tidy" }), "Hidden filters are kept once each.");
    Require(Keys(true, "ui.detailsOrder").SequenceEqual(new[] { "weather", "people", "when" }), "The sections keep the order they were put in.");
    Require(Keys(true, "ui.detailsHidden").SequenceEqual(new[] { "history" }), "A hidden section is kept.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM library_settings;") == 0 && library.Scalar<long>("SELECT COUNT(*) FROM intent_changes;") == 0, "They are no library setting and have no history.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM host_settings WHERE host_id = 'host_test';") == 3, "They are stored for this host.");
    Require(Keys(false, "ui.filterHidden").Length == 0 && Keys(false, "ui.detailsOrder").Length == 0 && Keys(false, "ui.detailsHidden").Length == 0, "Another computer shows every filter and section, in the app's order.");

    library.Fails("settings.set", new { key = "ui.detailsOrder", value = "weather" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.detailsHidden", value = new[] { "" } }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.filterHidden", value = new object[] { "place", true } }, null, "payload.value", surface: "settings");
  }

  /// <summary>The sections of the photo details start closed and videos play when they show, until this host chooses otherwise.</summary>
  private static void DetailSectionsStartClosedAndVideosPlay()
  {
    using var library = new IntentTestLibrary();
    var viewer = library.Service.Settings()["viewer"]!;
    Require(viewer["ui.detailsStart"]!["value"]!.GetValue<string>() == "closed" && viewer["ui.detailsStart"]!["isDefault"]!.GetValue<bool>(), "Each section starts as one line.");
    Require(viewer["ui.videoAutoplay"]!["value"]!.GetValue<bool>() && viewer["ui.videoAutoplay"]!["isDefault"]!.GetValue<bool>(), "A video plays as soon as it shows.");

    library.Run("settings.set", new { key = "ui.detailsStart", value = "open" }, surface: "settings");
    library.Run("settings.set", new { key = "ui.videoAutoplay", value = false }, surface: "settings");
    viewer = library.Service.Settings()["viewer"]!;
    Require(viewer["ui.detailsStart"]!["value"]!.GetValue<string>() == "open" && !viewer["ui.videoAutoplay"]!["value"]!.GetValue<bool>(), "This host's choices are kept.");
    var otherHost = library.CreateService(library.Services with { HostId = "host_other" }).Settings()["viewer"]!;
    Require(otherHost["ui.detailsStart"]!["value"]!.GetValue<string>() == "closed" && otherHost["ui.videoAutoplay"]!["value"]!.GetValue<bool>(), "Another computer keeps the defaults.");

    library.Fails("settings.set", new { key = "ui.detailsStart", value = "half" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.detailsStart", value = (string?)null }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.videoAutoplay", value = (bool?)null }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.videoAutoplay", value = "on" }, null, "payload.value", surface: "settings");
  }

  /// <summary>Social circles view mode and camera-only filter persist per host in host_settings without history.</summary>
  private static void PeopleWithPreferencesArePerHostWithoutHistoryAndRejectUnknownValues()
  {
    using var library = new IntentTestLibrary();
    var viewer = library.Service.Settings()["viewer"]!;
    Require(viewer["ui.peopleWithMode"]!["value"]!.GetValue<string>() == "untangle" && viewer["ui.peopleWithMode"]!["isDefault"]!.GetValue<bool>(), "Social circles starts in untangle mode.");
    Require(!viewer["ui.peopleWithCameraOnly"]!["value"]!.GetValue<bool>() && viewer["ui.peopleWithCameraOnly"]!["isDefault"]!.GetValue<bool>(), "Social circles camera-only starts off.");

    foreach (var mode in new[] { "untangle", "seasons", "circles", "around" })
    {
      var set = library.Run("settings.set", new { key = "ui.peopleWithMode", value = mode }, surface: "settings");
      Require(set.ChangeSetId is null && set.LogIds.Count == 0, $"Setting ui.peopleWithMode to {mode} writes no library history.");
      Require(library.Service.Settings()["viewer"]!["ui.peopleWithMode"]!["value"]!.GetValue<string>() == mode, $"ui.peopleWithMode reads back {mode}.");
    }

    library.Run("settings.set", new { key = "ui.peopleWithCameraOnly", value = true }, surface: "settings");
    Require(library.Service.Settings()["viewer"]!["ui.peopleWithCameraOnly"]!["value"]!.GetValue<bool>(), "ui.peopleWithCameraOnly persists true.");
    var otherHost = library.CreateService(library.Services with { HostId = "host_other" }).Settings()["viewer"]!;
    Require(otherHost["ui.peopleWithMode"]!["value"]!.GetValue<string>() == "untangle" && !otherHost["ui.peopleWithCameraOnly"]!["value"]!.GetValue<bool>(), "Another host keeps defaults.");

    library.Fails("settings.set", new { key = "ui.peopleWithMode", value = "grid" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.peopleWithMode", value = (string?)null }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.peopleWithCameraOnly", value = "true" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.peopleWithCameraOnly", value = (bool?)null }, null, "payload.value", surface: "settings");
  }

  /// <summary>Default Stack Level is stored per computer in host_settings without history or undo and validates the five levels.</summary>
  private static void DefaultStackLevelIsPerHostWithoutHistoryAndRejectsUnknownLevels()
  {
    using var library = new IntentTestLibrary();
    Require(IntentSettings.Find("ui.stackLevel") is { Library: false, Label: "Default stack level" }, "Default stack level is a per-host preference.");
    var initial = library.Service.Settings();
    Require(initial["library"]!["ui.stackLevel"] is null, "Default stack level does not live in library settings.");
    var viewerDefault = initial["viewer"]!["ui.stackLevel"]!;
    Require(viewerDefault["value"]!.GetValue<string>() == "moments" && viewerDefault["isDefault"]!.GetValue<bool>(), "Default stack level starts at moments.");

    foreach (var level in new[] { "photos", "bursts", "moments", "lookAlikes", "scenes" })
    {
      var result = library.Run("settings.set", new { key = "ui.stackLevel", value = level }, surface: "settings");
      Require(result.ChangeSetId is null && result.LogIds.Count == 0, $"Setting ui.stackLevel to {level} creates no change set or history.");
      var current = library.Service.Settings()["viewer"]!["ui.stackLevel"]!;
      Require(current["value"]!.GetValue<string>() == level && !current["isDefault"]!.GetValue<bool>(), $"Host reads back ui.stackLevel = {level}.");
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM library_settings;") == 0 && library.Scalar<long>("SELECT COUNT(*) FROM intent_changes;") == 0, "Default stack level writes nothing to library_settings or intent_changes.");
    Require(library.Scalar<string>("SELECT value FROM host_settings WHERE host_id = 'host_test' AND key = 'ui.stackLevel';") == "\"scenes\"", "Default stack level persists in host_settings for this host.");

    var otherHost = library.CreateService(library.Services with { HostId = "host_other" }).Settings()["viewer"]!["ui.stackLevel"]!;
    Require(otherHost["value"]!.GetValue<string>() == "moments" && otherHost["isDefault"]!.GetValue<bool>(), "Another computer keeps the default stack level.");

    library.Fails("settings.set", new { key = "ui.stackLevel", value = "all" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.stackLevel", value = "" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.stackLevel", value = (string?)null }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.stackLevel", value = 2 }, null, "payload.value", surface: "settings");
  }

  /// <summary>Surface permission groups persist per host in canonical order, allow an explicit empty set, and reject malformed values.</summary>
  private static void SurfacePermissionsArePerHostNormalizeOrderAndRejectUnknownGroups()
  {
    using var library = new IntentTestLibrary();
    Require(IntentSettings.Find(IntentSettings.McpPermissions) is { Library: false }, "surfaces.mcpPermissions is a host-level setting.");
    Require(IntentSettings.Find(IntentSettings.ApiPermissions) is { Library: false }, "surfaces.apiPermissions is a host-level setting.");

    var viewer = library.Service.Settings()["viewer"]!;
    var mcpDefault = viewer[IntentSettings.McpPermissions]!;
    var apiDefault = viewer[IntentSettings.ApiPermissions]!;
    Require(mcpDefault["isDefault"]!.GetValue<bool>() && mcpDefault["value"]!.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(new[] { "read" }),
        $"surfaces.mcpPermissions defaults to [\"read\"]; got {mcpDefault.ToJsonString()}.");
    Require(apiDefault["isDefault"]!.GetValue<bool>() && apiDefault["value"]!.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(PhotoPermissionGroup.All),
        $"surfaces.apiPermissions defaults to all six groups; got {apiDefault.ToJsonString()}.");

    var setMcp = library.Run("settings.set", new { key = IntentSettings.McpPermissions, value = new[] { "export", "read", "people", "export" } }, surface: "settings");
    Require(setMcp.ChangeSetId is null && setMcp.LogIds.Count == 0, "Host surface permission settings create no library change set.");
    var storedMcp = library.Service.Settings()["viewer"]![IntentSettings.McpPermissions]!;
    Require(!storedMcp["isDefault"]!.GetValue<bool>() && storedMcp["value"]!.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(new[] { "read", "people", "export" }),
        $"surfaces.mcpPermissions deduplicates in canonical order; got {storedMcp.ToJsonString()}.");

    // Empty set is allowed so a host can deny all capability calls including read.
    library.Run("settings.set", new { key = IntentSettings.ApiPermissions, value = Array.Empty<string>() }, surface: "settings");
    var storedApi = library.Service.Settings()["viewer"]![IntentSettings.ApiPermissions]!;
    Require(!storedApi["isDefault"]!.GetValue<bool>() && storedApi["value"]!.AsArray().Count == 0,
        $"surfaces.apiPermissions accepts explicit empty set; got {storedApi.ToJsonString()}.");
    Require(IntentSettings.ReadHostPermissions(library.Path, "host_test", IntentSettings.ApiPermissions).Count == 0,
        "ReadHostPermissions returns empty list when empty set is stored.");
    Require(IntentSettings.ReadHostPermissions(library.Path, "host_other", IntentSettings.ApiPermissions).SequenceEqual(PhotoPermissionGroup.All),
        "Another host keeps the default six API permissions.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM library_settings;") == 0 && library.Scalar<long>("SELECT COUNT(*) FROM intent_changes;") == 0,
        "Surface permissions never write to library_settings or intent_changes.");

    foreach (var key in new[] { IntentSettings.McpPermissions, IntentSettings.ApiPermissions })
    {
      RequireFailsWithMessage(library, key, "read", "read, import, organize, people, export, admin");
      RequireFailsWithMessage(library, key, null, "read, import, organize, people, export, admin");
      RequireFailsWithMessage(library, key, new[] { "bogus" }, "read, import, organize, people, export, admin");
      RequireFailsWithMessage(library, key, new object[] { "read", 42 }, "read, import, organize, people, export, admin");
    }

    // Corrupt or non-array stored rows fail closed instead of granting default API permissions.
    using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={library.Path}"))
    {
      connection.Open();
      using var corrupt = connection.CreateCommand();
      corrupt.CommandText = "INSERT OR REPLACE INTO host_settings (host_id, key, value, updated_at) VALUES ('host_corrupt', $key, '{\"corrupt\":true}', '2026-01-01T00:00:00Z');";
      corrupt.Parameters.AddWithValue("$key", IntentSettings.ApiPermissions);
      corrupt.ExecuteNonQuery();
    }

    Require(IntentSettings.ReadHostPermissions(library.Path, "host_corrupt", IntentSettings.ApiPermissions).Count == 0,
        "Non-array stored surfaces.apiPermissions fails closed to zero groups.");
  }

  /// <summary>The photo view's details start closed, and stay open on a host that opened them.</summary>
  private static void ThePhotoDetailsStayOpenOnThisHost()
  {
    using var library = new IntentTestLibrary();
    var before = library.Service.Settings()["viewer"]!["ui.photoDetails"]!;
    Require(!before["value"]!.GetValue<bool>() && before["isDefault"]!.GetValue<bool>(), "The details start closed.");
    library.Run("settings.set", new { key = "ui.photoDetails", value = true }, surface: "settings");
    Require(library.Service.Settings()["viewer"]!["ui.photoDetails"]!["value"]!.GetValue<bool>(), "Opened, they stay open.");
    var otherHost = library.CreateService(library.Services with { HostId = "host_other" });
    Require(!otherHost.Settings()["viewer"]!["ui.photoDetails"]!["value"]!.GetValue<bool>(), "Another computer keeps its own choice.");
    library.Fails("settings.set", new { key = "ui.photoDetails", value = "open" }, null, "payload.value", surface: "settings");
  }

  /// <summary>
  /// Choosing Weather for an import turns weather lookups on once, as the user's decision on the import surface; an
  /// import without Weather, or one while weather is on already, writes nothing.
  /// </summary>
  private static void AnImportWithWeatherTurnsWeatherLookupsOn()
  {
    using var library = new IntentTestLibrary();
    string Weather() => library.Service.Settings()["library"]!["weather.enabled"]!["value"]!.ToJsonString();
    long Changes() => library.Scalar<long>("SELECT COUNT(*) FROM intent_change_sets;");
    PipelineJobCreationRequest Import(params StageId[] stages) => new(PipelineJobType.Import, "Import 1 folder", stages);

    Minnex.Photos.Sidecar.Stories.ImportStoryJobs.TurnOnWeather(Import(PipelineReferenceStages.DiscoveryStageId), library.Service);
    Require(Weather() == "false" && Changes() == 0, "An import without Weather leaves weather lookups off.");

    Minnex.Photos.Sidecar.Stories.ImportStoryJobs.TurnOnWeather(Import(PipelineReferenceStages.DiscoveryStageId, StoryStageContracts.FetchWeatherStageId), library.Service);
    Require(Weather() == "true", "An import with Weather turns weather lookups on.");
    Require(Changes() == 1 && library.Scalar<string>("SELECT surface FROM intent_change_sets;") == "import", "The setting is one change on the import surface.");

    Minnex.Photos.Sidecar.Stories.ImportStoryJobs.TurnOnWeather(Import(PipelineReferenceStages.DiscoveryStageId, StoryStageContracts.FetchWeatherStageId), library.Service);
    Require(Changes() == 1, "A second import with Weather writes nothing while weather is on.");
  }

  private static void NewLibrariesUseTheDefaults()
  {
    using var library = new IntentTestLibrary();
    var settings = library.Service.Settings();
    var expected = new Dictionary<string, string>
    {
      ["sensitive.enabled"] = "false",
      ["sensitive.level"] = "\"standard\"",
      ["sensitive.flagged"] = "\"blur\"",
      ["faces.autoNaming"] = "\"on\"",
      ["weather.enabled"] = "false",
      ["albums.importFromSources"] = "false",
      ["days.homeCountry"] = "\"NO\"",
      ["days.religions"] = "[\"christian\"]",
      ["days.schoolHolidays"] = "true",
    };
    foreach (var (key, value) in expected)
    {
      var setting = settings["library"]![key]!;
      Require(setting["value"]!.ToJsonString() == value && setting["isDefault"]!.GetValue<bool>(), $"{key} defaults to {value}; got {setting.ToJsonString()}.");
    }

    Require(settings["library"]!["people.me"]!["value"] is null, "Nobody is the user until the user says so.");
    Require(settings["library"]!["days.homeRegion"]!["value"] is null && settings["library"]!["days.homeRegion"]!["isDefault"]!.GetValue<bool>(), "No home region is chosen: the user's home, else the capital region, counts.");
    Require(settings["viewer"]!["ui.textScale"]!["value"]!.ToJsonString() == "1" && settings["viewer"]!["ui.filterStyle"]!["value"]!.GetValue<string>() == "list" && settings["viewer"]!["ui.scrubberMode"]!["value"]!.GetValue<string>() == "slim", "Viewer preferences start at their defaults.");
    Require(settings["hostId"]!.GetValue<string>() == "host_test", "Settings name the host of the viewer preferences.");
  }

  private static void LibrarySettingsAreLoggedAndUndone()
  {
    using var library = new IntentTestLibrary();
    var set = library.Run("settings.set", new { key = "sensitive.level", value = "strict" }, surface: "sensitive_filter");
    Require(set.LogIds.Count == 1 && set.Derivations.Contains("veil"), "A library setting is a logged change that queues its derivations.");
    var stored = library.Service.Settings()["library"]!["sensitive.level"]!;
    Require(stored["value"]!.GetValue<string>() == "strict" && !stored["isDefault"]!.GetValue<bool>() && stored["changeId"]!.GetValue<string>() == set.LogIds[0], "The setting holds its value and the change that set it.");
    library.Run("settings.set", new { key = "days.religions", value = new[] { "jewish", "christian", "jewish" } }, surface: "special_days_settings");
    Require(library.Scalar<string>("SELECT value FROM library_settings WHERE key = 'days.religions';") == "[\"christian\",\"jewish\"]", "Religions are kept once each, in one order.");
    var calendar = library.Run("settings.set", new { key = "days.schoolHolidays", value = false }, surface: "special_days_settings");
    Require(calendar.Derivations.SequenceEqual(new[] { "special_days", "day_summaries", "leaves:day" }), "Calendar settings queue special days and day summaries, and refresh the special-day filter at once.");
    library.Run("undo", new { changeSetId = set.ChangeSetId }, surface: "settings");
    Require(library.Service.Settings()["library"]!["sensitive.level"]!["isDefault"]!.GetValue<bool>(), "Undo puts the default back.");
    var history = library.Service.SettingsHistory(0, 10);
    Require(history.Total == 4 && history.Entries[0].Text == "Reverted: Sensitive level: strict" && history.Entries[1].Text == "School holidays: off", $"The settings history lists every change, newest first: {string.Join(" / ", history.Entries.Select(entry => entry.Text))}");
  }

  private static void SettingValuesAreChecked()
  {
    using var library = new IntentTestLibrary();
    library.Fails("settings.set", new { key = "sensitive.level", value = "loose" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "days.homeCountry", value = "Norway" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "days.religions", value = new[] { "pagan" } }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "weather.enabled", value = "yes" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "albums.importFromSources", value = "yes" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "albums.importFromSources", value = 1 }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "albums.importFromSources", value = (bool?)null }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "colour.theme", value = "dark" }, null, "payload.key", surface: "settings");
    library.Fails("settings.set", new { key = "weather.enabled" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.textScale", value = 1.3 }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "ui.photoSize", value = 400 }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "days.homeRegion", value = "NO-99" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "days.homeRegion", value = "03" }, null, "payload.value", surface: "settings");
    var region = library.Run("settings.set", new { key = "days.homeRegion", value = "NO-46" }, surface: "settings");
    Require(region.Derivations.SequenceEqual(new[] { "special_days", "day_summaries", "leaves:day" }) && library.Scalar<string>("SELECT value FROM library_settings WHERE key = 'days.homeRegion';") == "\"NO-46\"", "A region of the calendar data is stored and queues special days.");
    library.Run("settings.set", new { key = "days.homeRegion", value = (string?)null }, surface: "settings");
    Require(library.Service.Settings()["library"]!["days.homeRegion"]!["value"] is null, "Choosing no region again follows the home.");
    library.Run("settings.set", new { key = "days.homeCountry", value = "SE" }, surface: "settings");
    Require(library.Scalar<string>("SELECT value FROM library_settings WHERE key = 'days.homeCountry';") == "\"SE\"", "A country code is stored.");
  }

  private static void TheFilterOrderIsAListOfKeysEachOnce()
  {
    using var library = new IntentTestLibrary();
    Require(library.Service.Settings()["viewer"]!["ui.filterOrder"]!["value"]!.AsArray().Count == 0, "Without a choice the filters keep the engine's order.");
    library.Run("settings.set", new { key = "ui.filterOrder", value = new[] { "people", "date", "people" } }, surface: "settings");
    var order = library.Service.Settings()["viewer"]!["ui.filterOrder"]!["value"]!.AsArray().Select(key => key!.GetValue<string>());
    Require(order.SequenceEqual(new[] { "people", "date" }), "The chosen order is kept, each key once.");
    try
    {
      library.Service.Execute(IntentTestLibrary.Request("settings.set", new { key = "ui.filterOrder", value = new object[] { "people", 3 } }, surface: "settings"));
      throw new InvalidOperationException("A list with something other than keys should be refused.");
    }
    catch (Minnex.Photos.Sidecar.IntentValidationException exception)
    {
      Require(exception.Field == "payload.value", "A list with something other than keys fails on its value.");
    }
  }

  private static void ViewerPreferencesArePerHostWithoutHistory()
  {
    using var library = new IntentTestLibrary();
    library.Run("settings.set", new { key = "ui.textScale", value = 0.75 }, surface: "settings");
    Require(library.Service.Settings()["viewer"]!["ui.textScale"]!["value"]!.GetValue<double>() == 0.75, "0.75 text scale must be accepted.");
    library.Run("settings.set", new { key = "ui.textScale", value = 0.8125 }, surface: "settings");
    Require(library.Service.Settings()["viewer"]!["ui.textScale"]!["value"]!.GetValue<double>() == 0.8125, "0.8125 text scale must be accepted.");
    var invalidScaleFailed = false;
    try
    {
      library.Run("settings.set", new { key = "ui.textScale", value = 0.5 }, surface: "settings");
    }
    catch (Minnex.Photos.Sidecar.IntentValidationException)
    {
      invalidScaleFailed = true;
    }
    Require(invalidScaleFailed, "Out-of-range text scale 0.5 must be rejected.");
    var set = library.Run("settings.set", new { key = "ui.textScale", value = 1.25 }, surface: "settings");
    library.Run("settings.set", new { key = "ui.reduceMotion", value = true }, surface: "settings");
    library.Run("settings.set", new { key = "ui.reduceMotion", value = (bool?)null }, surface: "settings");
    Require(set.ChangeSetId is null && set.LogIds.Count == 0 && library.Scalar<long>("SELECT COUNT(*) FROM intent_changes;") == 0, "A viewer preference has no history and no undo.");
    var here = library.Service.Settings()["viewer"]!;
    Require(here["ui.textScale"]!["value"]!.GetValue<double>() == 1.25 && here["ui.reduceMotion"]!["value"] is null && !here["ui.reduceMotion"]!["isDefault"]!.GetValue<bool>(), "The host keeps its preferences; null follows the system.");

    var otherHost = library.CreateService(library.Services with { HostId = "host_other" });
    Require(otherHost.Settings()["viewer"]!["ui.textScale"]!["isDefault"]!.GetValue<bool>(), "Another host opening the library uses the defaults.");
    Require(library.Rows("SELECT host_id || '|' || key || '|' || value FROM host_settings ORDER BY key;").SequenceEqual(new[] { "host_test|ui.reduceMotion|null", "host_test|ui.textScale|1.25" }), "Preferences are stored per host.");

    var noHost = library.CreateService(library.Services with { HostId = null });
    try
    {
      noHost.Execute(IntentTestLibrary.Request("settings.set", new { key = "ui.textScale", value = 1 }, surface: "settings"));
      throw new InvalidOperationException("A viewer preference needs a host.");
    }
    catch (Minnex.Photos.Sidecar.IntentValidationException exception)
    {
      Require(exception.Field == "payload.key", "Without a host id a viewer preference fails validation.");
    }
  }

  /// <summary>The seven copy-detection thresholds have measured defaults, strict range checks, and undoable history.</summary>
  private static void CopyThresholdSettingsDefaultsValidationAndHistory()
  {
    using var library = new IntentTestLibrary();
    var settings = library.Service.Settings()["library"]!;
    var expectedDefaults = new Dictionary<string, string>
    {
      ["duplicates.perceptualHammingThreshold"] = "4",
      ["duplicates.importDhashDistance"] = "5",
      ["duplicates.importDhashDistanceWithFractions"] = "8",
      ["duplicates.smallerCopyCosine"] = "0.97",
      ["duplicates.lookAlikeCosine"] = "0.9",
      ["duplicates.anyDayLookAlikeCosine"] = "0.95",
      ["duplicates.sameShotThreshold"] = "0.85",
    };
    foreach (var (key, expected) in expectedDefaults)
    {
      var entry = settings[key] ?? throw new InvalidOperationException($"Missing copy threshold setting '{key}'.");
      Require(entry["value"]!.ToJsonString() == expected && entry["isDefault"]!.GetValue<bool>(), $"{key} defaults to {expected}; got {entry.ToJsonString()}.");
    }

    // Boundary values accepted.
    library.Run("settings.set", new { key = "duplicates.perceptualHammingThreshold", value = 0 }, surface: "settings");
    library.Run("settings.set", new { key = "duplicates.perceptualHammingThreshold", value = 63 }, surface: "settings");
    library.Run("settings.set", new { key = "duplicates.importDhashDistance", value = 0 }, surface: "settings");
    library.Run("settings.set", new { key = "duplicates.importDhashDistance", value = 64 }, surface: "settings");
    library.Run("settings.set", new { key = "duplicates.sameShotThreshold", value = -1 }, surface: "settings");
    library.Run("settings.set", new { key = "duplicates.sameShotThreshold", value = 1 }, surface: "settings");

    // Out-of-range and wrong-type values rejected on payload.value with clear messages.
    RequireFailsWithMessage(library, "duplicates.perceptualHammingThreshold", 64, "0 to 63");
    RequireFailsWithMessage(library, "duplicates.perceptualHammingThreshold", -1, "0 to 63");
    RequireFailsWithMessage(library, "duplicates.perceptualHammingThreshold", 4.5, "0 to 63");
    RequireFailsWithMessage(library, "duplicates.perceptualHammingThreshold", "4", "0 to 63");
    RequireFailsWithMessage(library, "duplicates.importDhashDistance", 65, "0 to 64");
    RequireFailsWithMessage(library, "duplicates.importDhashDistanceWithFractions", -1, "0 to 64");
    RequireFailsWithMessage(library, "duplicates.sameShotThreshold", 1.5, "-1 to 1");
    RequireFailsWithMessage(library, "duplicates.sameShotThreshold", -1.1, "-1 to 1");
    RequireFailsWithMessage(library, "duplicates.sameShotThreshold", "0.85", "-1 to 1");
    RequireFailsWithMessage(library, "duplicates.sameShotThreshold", null, "-1 to 1");
    RequireFailsWithMessage(library, "duplicates.smallerCopyCosine", 1.01, "-1 to 1");
    RequireFailsWithMessage(library, "duplicates.lookAlikeCosine", -1.01, "-1 to 1");
    RequireFailsWithMessage(library, "duplicates.anyDayLookAlikeCosine", 2, "-1 to 1");

    // A change writes history with zero queued derivations, and undo puts the prior value back.
    using var fresh = new IntentTestLibrary();
    var set = fresh.Run("settings.set", new { key = "duplicates.perceptualHammingThreshold", value = 6 }, surface: "settings");
    Require(set.LogIds.Count == 1 && set.Derivations.Count == 0, "Changing a copy threshold is logged and queues no derivation.");
    var stored = fresh.Service.Settings()["library"]!["duplicates.perceptualHammingThreshold"]!;
    Require(stored["value"]!.GetValue<int>() == 6 && !stored["isDefault"]!.GetValue<bool>(), "The changed threshold is stored.");

    fresh.Run("undo", new { changeSetId = set.ChangeSetId }, surface: "settings");
    var restored = fresh.Service.Settings()["library"]!["duplicates.perceptualHammingThreshold"]!;
    Require(restored["value"]!.GetValue<int>() == 4 && restored["isDefault"]!.GetValue<bool>(), "Undo restores the measured default.");

    var history = fresh.Service.SettingsHistory(0, 10);
    Require(
        history.Total == 2
            && history.Entries[0].Text == "Reverted: dHash distance of near-duplicates: 6"
            && history.Entries[1].Text == "dHash distance of near-duplicates: 6",
        $"Settings history records the change and undo: {string.Join(" / ", history.Entries.Select(entry => entry.Text))}");
  }

  private static void RequireFailsWithMessage(IntentTestLibrary library, string key, object? value, string expectedFragment)
  {
    try
    {
      library.Service.Execute(IntentTestLibrary.Request("settings.set", new { key, value }, surface: "settings"));
      throw new InvalidOperationException($"Expected settings.set({key}, {value ?? "null"}) to fail validation.");
    }
    catch (IntentValidationException exception)
    {
      Require(exception.Field == "payload.value", $"Expected field payload.value for {key}; got {exception.Field}.");
      Require(exception.Message.Contains(expectedFragment, StringComparison.Ordinal), $"Expected '{expectedFragment}' in error message for {key}; got '{exception.Message}'.");
    }
  }

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);
}
