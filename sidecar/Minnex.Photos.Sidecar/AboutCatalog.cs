using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Runtime;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Photos.Sidecar;

/// <summary>One component row displayed in Settings -&gt; About and <c>minnex-photos about</c>.</summary>
public sealed record AboutComponent(
    string Id,
    string Name,
    string Category,
    string Version,
    string Purpose,
    string License,
    string Source,
    string Delivery,
    string Status,
    string? Attribution = null);

/// <summary>Stage 1 user-configurable update preferences and signed plan state (null on Stage 0 evaluation builds).</summary>
public sealed record AboutUpdatesView(
    int Stage,
    bool Enabled,
    string Channel,
    IReadOnlyList<string> Channels,
    string? LastCheckedAt = null,
    string? LastCheckMessage = null,
    string? FeedUrl = null,
    string? CurrentVersion = null,
    string? Category = null,
    string? AvailableVersion = null,
    string? Summary = null,
    bool RequiresMigrationSnapshot = false,
    string? MigrationDescription = null,
    int? EstimatedDurationSeconds = null,
    string? ManualReason = null,
    string? ManualCommand = null,
    string? AdvisoryId = null,
    IReadOnlyList<string>? PausedSurfaces = null,
    bool CanRestorePrevious = false,
    string? PreviousVersion = null,
    IReadOnlyDictionary<string, object>? RolledBackVersions = null,
    MigrationRecoverySummary? MigrationRecovery = null,
    bool DeferredForHost = false,
    string? HostAheadPrompt = null);

/// <summary>Result returned by <c>POST /api/app/about/updates/check</c>.</summary>
public sealed record AboutUpdateCheckResult(
    string Status,
    string CurrentVersion,
    string? LatestVersion,
    string Channel,
    bool UpdateAvailable,
    string CheckedAt,
    string Message);

/// <summary>Full payload returned by <c>GET /api/app/about</c> and <c>minnex-photos about --json</c>.</summary>
public sealed record AboutSnapshot(
    string Name,
    string AppId,
    string Version,
    string EngineVersion,
    string NodeVersion,
    string UserVersion,
    string License,
    string EvaluationNotice,
    string? DataFolder,
    bool UpdateFeedEnabled,
    AboutUpdatesView? Updates,
    IReadOnlyList<AboutComponent> Components,
    object Attributions,
    bool NoticesAvailable);

/// <summary>
/// Builds the unified About, license, and third-party notices catalog served by <c>/api/app/about</c>,
/// <c>/api/app/about/notices</c>, and <c>minnex-photos about</c> across desktop, remote, and browser sessions.
/// </summary>
public sealed class AboutCatalog
{
  public const string StageZeroEvaluationNotice =
      "Stage 0 preview build for evaluation. Third-party software, models, fonts, and datasets remain governed by their respective licenses listed below.";

  public const string UpdateSettingsSchema = "minnex.updates/2";
  public const string LegacyUpdateSettingsSchema = "minnex.updates/1";
  public const string UpdateSettingsFileName = "updates.json";
  public const string DefaultUpdateFeedUrl = "https://minnex.app/updates/photos";

  private readonly ModelRegistry? modelRegistry;
  private readonly Func<string?> dataFolderProvider;
  private readonly Func<string?> appsDirProvider;
  private readonly Func<string?> stateDirProvider;
  private readonly Func<string?> nodeVersionProvider;
  private readonly Func<bool> stageOneUpdatesProvider;
  private readonly Func<string?> updateFeedUrlProvider;
  private readonly Func<bool> networkDisabledProvider;
  private readonly Func<MigrationRecoverySummary?> migrationRecoveryProvider;
  private readonly object updatesGate = new();

  public AboutCatalog(
      ModelRegistry? modelRegistry = null,
      Func<string?>? dataFolderProvider = null,
      Func<string?>? appsDirProvider = null,
      Func<string?>? nodeVersionProvider = null,
      Func<string?>? stateDirProvider = null,
      Func<bool>? stageOneUpdatesProvider = null,
      Func<string?>? updateFeedUrlProvider = null,
      Func<bool>? networkDisabledProvider = null,
      Func<MigrationRecoverySummary?>? migrationRecoveryProvider = null)
  {
    this.modelRegistry = modelRegistry;
    this.dataFolderProvider = dataFolderProvider ?? (() => LibraryLocation.Resolve().Folders?.Data);
    this.appsDirProvider = appsDirProvider ?? (() => LibraryLocation.Resolve().Folders?.Paths.Apps);
    this.stateDirProvider = stateDirProvider ?? (() => LibraryLocation.Resolve().Folders?.Paths.State);
    this.nodeVersionProvider = nodeVersionProvider ?? (() => null);
    this.stageOneUpdatesProvider = stageOneUpdatesProvider ?? DefaultStageOneUpdatesEnabled;
    this.updateFeedUrlProvider = updateFeedUrlProvider ?? (() => Environment.GetEnvironmentVariable("MINNEX_UPDATE_FEED_URL")?.Trim());
    this.networkDisabledProvider = networkDisabledProvider ?? (() => string.Equals(Environment.GetEnvironmentVariable("MINNEX_DISABLE_NETWORK")?.Trim(), "1", StringComparison.Ordinal));
    this.migrationRecoveryProvider = migrationRecoveryProvider ?? (() => null);
  }

  private static bool DefaultStageOneUpdatesEnabled() =>
      string.Equals(Environment.GetEnvironmentVariable("MINNEX_RELEASE_STAGE")?.Trim(), "1", StringComparison.Ordinal)
      || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINNEX_UPDATE_FEED_URL"));

  public bool IsStageOneUpdatesEnabled => stageOneUpdatesProvider();

  public (bool Ok, string? ErrorCode, string? ErrorMessage) UpdateAutoUpdatePreferences(bool? enabled, string? channel)
  {
    if (!IsStageOneUpdatesEnabled)
    {
      return (false, "updates_disabled_stage0", "Automatic updates are disabled in Stage 0 evaluation builds.");
    }

    if (channel is not null && channel is not ("latest" or "beta"))
    {
      return (false, "invalid_update_channel", "Choose either the latest or beta update channel.");
    }

    lock (updatesGate)
    {
      var doc = ReadUpdateDocLocked();
      if (enabled.HasValue)
      {
        doc["enabled"] = enabled.Value;
      }

      if (channel is not null)
      {
        doc["channel"] = channel;
      }

      SaveUpdateDocLocked(doc);
      return (true, null, null);
    }
  }

  /// <summary>Records a rolled-back version in <c>updates.json</c> (<c>minnex.updates/2</c>) so the same broken release is not automatically re-installed.</summary>
  public static void RecordRolledBackVersion(
      string? stateDir,
      string? version,
      string? reason,
      string? rollbackLogPath,
      string? fromVersion = null)
  {
    if (string.IsNullOrWhiteSpace(stateDir) || string.IsNullOrWhiteSpace(version))
    {
      return;
    }

    try
    {
      var doc = ReadUpdateDocFromDir(stateDir);
      if (doc["rolledBackVersions"] is not JsonObject rolledBack)
      {
        rolledBack = new JsonObject();
        doc["rolledBackVersions"] = rolledBack;
      }

      rolledBack[version.Trim()] = new JsonObject
      {
        ["fromVersion"] = string.IsNullOrWhiteSpace(fromVersion) ? EngineLaunch.Version : fromVersion.Trim(),
        ["rolledBackAt"] = DateTimeOffset.UtcNow.ToString("O"),
        ["reason"] = string.IsNullOrWhiteSpace(reason) ? "migration_failed" : reason.Trim(),
        ["rollbackLogPath"] = string.IsNullOrWhiteSpace(rollbackLogPath) ? null : rollbackLogPath,
      };
      SaveUpdateDocToDir(stateDir, doc);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
    {
      Console.Error.WriteLine($"Could not record rolled-back version in {UpdateSettingsFileName}: {ex.Message}");
    }
  }

  public async Task<(bool Ok, string? ErrorCode, string? ErrorMessage, AboutUpdateCheckResult? Result)> CheckForUpdatesAsync(CancellationToken ct = default)
  {
    if (!IsStageOneUpdatesEnabled)
    {
      return (false, "updates_disabled_stage0", "Automatic updates are disabled in Stage 0 evaluation builds.", null);
    }

    string channel;
    lock (updatesGate)
    {
      var current = ReadUpdateDocLocked();
      if (TryGetBool(current["enabled"]) == false)
      {
        return (false, "updates_turned_off", "Turn on automatic updates before checking for releases.", null);
      }

      channel = TryGetString(current["channel"]) == "beta" ? "beta" : "latest";
    }

    var checkedAt = DateTimeOffset.UtcNow.ToString("O");
    var offline = networkDisabledProvider();
    var feedUrl = updateFeedUrlProvider()?.Trim();
    string status;
    string? latestVersion = null;
    var updateAvailable = false;
    string message;

    if (offline)
    {
      status = "offline";
      message = "Offline mode is active; update check skipped.";
    }
    else if (string.IsNullOrWhiteSpace(feedUrl))
    {
      status = "unconfigured";
      message = "No release feed is configured for this build.";
    }
    else if (!Uri.TryCreate(feedUrl, UriKind.Absolute, out var baseUri)
        || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
    {
      status = "error";
      message = "The configured release feed URL is invalid.";
    }
    else
    {
      var manifestFile = channel == "beta" ? "beta.yml" : "latest.yml";
      var manifestUri = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/" + manifestFile);
      try
      {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var response = await http.GetAsync(manifestUri, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
          status = "error";
          message = $"Update feed returned HTTP {(int)response.StatusCode}.";
        }
        else
        {
          var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
          latestVersion = ParseFeedVersion(body);
          if (string.IsNullOrWhiteSpace(latestVersion))
          {
            status = "error";
            message = "Update feed response did not contain a valid version.";
          }
          else if (IsNewerSemVer(latestVersion, EngineLaunch.Version))
          {
            status = "update_available";
            updateAvailable = true;
            message = $"Update available: Minnex Photos {latestVersion} ({channel} channel).";
          }
          else
          {
            status = "up_to_date";
            message = $"Up to date on Minnex Photos {EngineLaunch.Version} ({channel} channel).";
          }
        }
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
      {
        Console.Error.WriteLine($"Update feed check failed: {ex.Message}");
        status = "error";
        message = "Update feed could not be reached.";
      }
    }

    lock (updatesGate)
    {
      var current = ReadUpdateDocLocked();
      current["lastCheckedAt"] = checkedAt;
      current["lastCheckMessage"] = message;
      SaveUpdateDocLocked(current);
    }

    return (true, null, null, new AboutUpdateCheckResult(status, EngineLaunch.Version, latestVersion, channel, updateAvailable, checkedAt, message));
  }

  internal static string? ParseFeedVersion(string content)
  {
    if (string.IsNullOrWhiteSpace(content))
    {
      return null;
    }

    var trimmed = content.Trim();
    if (trimmed.StartsWith('{'))
    {
      try
      {
        using var doc = JsonDocument.Parse(trimmed);
        if (doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
        {
          return v.GetString()?.Trim();
        }
      }
      catch (JsonException)
      {
        return null;
      }
    }

    foreach (var rawLine in trimmed.Split('\n'))
    {
      var line = rawLine.Trim();
      if (line.StartsWith("version:", StringComparison.OrdinalIgnoreCase))
      {
        var value = line["version:".Length..].Trim().Trim('"', '\'');
        return string.IsNullOrWhiteSpace(value) ? null : value;
      }
    }

    return null;
  }

  internal static bool IsNewerSemVer(string candidate, string current)
  {
    static (int Major, int Minor, int Patch, string Pre)? Parse(string raw)
    {
      var cleaned = raw.Trim().TrimStart('v', 'V');
      var dash = cleaned.IndexOf('-', StringComparison.Ordinal);
      var core = dash >= 0 ? cleaned[..dash] : cleaned;
      var pre = dash >= 0 ? cleaned[(dash + 1)..] : string.Empty;
      var parts = core.Split('.');
      if (parts.Length < 2 || parts.Length > 3)
      {
        return null;
      }

      if (!int.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var maj)
          || !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var min))
      {
        return null;
      }

      var pat = 0;
      if (parts.Length == 3 && !int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out pat))
      {
        return null;
      }

      return (maj, min, pat, pre);
    }

    var a = Parse(candidate);
    var b = Parse(current);
    if (a is null || b is null)
    {
      return false;
    }

    if (a.Value.Major != b.Value.Major) return a.Value.Major > b.Value.Major;
    if (a.Value.Minor != b.Value.Minor) return a.Value.Minor > b.Value.Minor;
    if (a.Value.Patch != b.Value.Patch) return a.Value.Patch > b.Value.Patch;
    if (string.IsNullOrEmpty(a.Value.Pre) != string.IsNullOrEmpty(b.Value.Pre))
    {
      return string.IsNullOrEmpty(a.Value.Pre);
    }

    var aIds = a.Value.Pre.Split('.', StringSplitOptions.RemoveEmptyEntries);
    var bIds = b.Value.Pre.Split('.', StringSplitOptions.RemoveEmptyEntries);
    var len = Math.Min(aIds.Length, bIds.Length);
    for (var i = 0; i < len; i++)
    {
      var aNum = int.TryParse(aIds[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var av);
      var bNum = int.TryParse(bIds[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bv);
      if (aNum && bNum)
      {
        if (av != bv) return av > bv;
      }
      else if (aNum != bNum)
      {
        return !aNum;
      }
      else
      {
        var cmp = string.Compare(aIds[i], bIds[i], StringComparison.Ordinal);
        if (cmp != 0) return cmp > 0;
      }
    }

    return aIds.Length > bIds.Length;
  }

  private AboutUpdatesView? ReadUpdatesView()
  {
    if (!IsStageOneUpdatesEnabled)
    {
      return null;
    }

    lock (updatesGate)
    {
      var doc = ReadUpdateDocLocked();
      var enabled = TryGetBool(doc["enabled"]) ?? true;
      var channel = TryGetString(doc["channel"]) == "beta" ? "beta" : "latest";
      var pausedSurfaces = ReadStringList(doc["pausedSurfaces"]);
      var rolledBack = ReadRolledBackMap(doc["rolledBackVersions"] as JsonObject);
      var configuredFeed = updateFeedUrlProvider()?.Trim();
      return new AboutUpdatesView(
          Stage: 1,
          Enabled: enabled,
          Channel: channel,
          Channels: new[] { "latest", "beta" },
          LastCheckedAt: TryGetString(doc["lastCheckedAt"]),
          LastCheckMessage: TryGetString(doc["lastCheckMessage"]),
          FeedUrl: string.IsNullOrWhiteSpace(configuredFeed) ? DefaultUpdateFeedUrl : configuredFeed,
          CurrentVersion: EngineLaunch.Version,
          Category: TryGetString(doc["category"]),
          AvailableVersion: TryGetString(doc["availableVersion"]),
          Summary: TryGetString(doc["summary"]),
          RequiresMigrationSnapshot: TryGetBool(doc["requiresMigrationSnapshot"]) ?? false,
          MigrationDescription: TryGetString(doc["migrationDescription"]),
          EstimatedDurationSeconds: TryGetInt(doc["estimatedDurationSeconds"]),
          ManualReason: TryGetString(doc["manualReason"]),
          ManualCommand: TryGetString(doc["manualCommand"]),
          AdvisoryId: TryGetString(doc["advisoryId"]),
          PausedSurfaces: pausedSurfaces,
          CanRestorePrevious: TryGetBool(doc["canRestorePrevious"]) ?? false,
          PreviousVersion: TryGetString(doc["previousVersion"]),
          RolledBackVersions: rolledBack,
          MigrationRecovery: migrationRecoveryProvider(),
          DeferredForHost: TryGetBool(doc["deferredForHost"]) ?? false,
          HostAheadPrompt: TryGetString(doc["hostAheadPrompt"]));
    }
  }

  private JsonObject ReadUpdateDocLocked() => ReadUpdateDocFromDir(stateDirProvider());

  private void SaveUpdateDocLocked(JsonObject doc) => SaveUpdateDocToDir(stateDirProvider(), doc);

  private static JsonObject DefaultUpdateDoc() => new()
  {
    ["schema"] = UpdateSettingsSchema,
    ["enabled"] = true,
    ["channel"] = "latest",
    ["lastFeedSequence"] = 0,
    ["lastRevocationSequence"] = 0,
    ["initialCheckSent"] = false,
    ["rolledBackVersions"] = new JsonObject(),
    ["pausedSurfaces"] = new JsonArray(),
  };

  private static JsonObject ReadUpdateDocFromDir(string? stateDir)
  {
    if (string.IsNullOrWhiteSpace(stateDir))
    {
      return DefaultUpdateDoc();
    }

    var file = Path.Combine(stateDir, UpdateSettingsFileName);
    if (!File.Exists(file))
    {
      return DefaultUpdateDoc();
    }

    try
    {
      var node = JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8)) as JsonObject;
      if (node is null)
      {
        return DefaultUpdateDoc();
      }

      var schema = TryGetString(node["schema"]);
      if (!string.Equals(schema, UpdateSettingsSchema, StringComparison.Ordinal)
          && !string.Equals(schema, LegacyUpdateSettingsSchema, StringComparison.Ordinal))
      {
        return DefaultUpdateDoc();
      }

      node["schema"] = UpdateSettingsSchema;
      node["enabled"] ??= true;
      node["channel"] ??= "latest";
      node["lastFeedSequence"] ??= 0;
      node["lastRevocationSequence"] ??= 0;
      node["initialCheckSent"] ??= false;
      node["rolledBackVersions"] ??= new JsonObject();
      node["pausedSurfaces"] ??= new JsonArray();
      return node;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
    {
      Console.Error.WriteLine($"Could not read {UpdateSettingsFileName}: {ex.Message}");
      return DefaultUpdateDoc();
    }
  }

  private static void SaveUpdateDocToDir(string? stateDir, JsonObject doc)
  {
    if (string.IsNullOrWhiteSpace(stateDir))
    {
      return;
    }

    doc["schema"] = UpdateSettingsSchema;
    Directory.CreateDirectory(stateDir);
    var file = Path.Combine(stateDir, UpdateSettingsFileName);
    var temp = $"{file}.{Guid.NewGuid():N}.tmp";
    var json = doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    File.WriteAllText(temp, json + "\n", new UTF8Encoding(false));
    File.Move(temp, file, overwrite: true);
  }

  private static string? TryGetString(JsonNode? node) =>
      node is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is { Length: > 0 } s ? s : null;

  private static bool? TryGetBool(JsonNode? node) =>
      node is JsonValue v
          ? v.GetValueKind() switch
          {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
          }
          : null;

  private static int? TryGetInt(JsonNode? node) =>
      node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var n) ? n : null;

  private static IReadOnlyList<string>? ReadStringList(JsonNode? node)
  {
    if (node is not JsonArray arr || arr.Count == 0)
    {
      return null;
    }

    var list = new List<string>(arr.Count);
    foreach (var item in arr)
    {
      if (TryGetString(item) is { } s)
      {
        list.Add(s);
      }
    }

    return list.Count > 0 ? list : null;
  }

  private static IReadOnlyDictionary<string, object>? ReadRolledBackMap(JsonObject? obj)
  {
    if (obj is null || obj.Count == 0)
    {
      return null;
    }

    var map = new Dictionary<string, object>(StringComparer.Ordinal);
    foreach (var (key, val) in obj)
    {
      if (val is JsonObject entry)
      {
        map[key] = new
        {
          rolledBackAt = TryGetString(entry["rolledBackAt"]),
          reason = TryGetString(entry["reason"]),
          rollbackLogPath = TryGetString(entry["rollbackLogPath"]),
        };
      }
    }

    return map.Count > 0 ? map : null;
  }

  public AboutSnapshot BuildSnapshot()
  {
    var appsDir = appsDirProvider();
    var nodeVersion = ReadServiceVersion(appsDir, "node") ?? nodeVersionProvider() ?? "Not running";
    var userVersion = ReadServiceVersion(appsDir, "user") ?? "Not running";
    var updates = ReadUpdatesView();
    var updateFeedEnabled = updates is not null;
    var components = BuildComponents();

    return new AboutSnapshot(
        Name: EngineLaunch.AppName,
        AppId: LibraryLocation.AppId,
        Version: EngineLaunch.Version,
        EngineVersion: EngineLaunch.Version,
        NodeVersion: nodeVersion,
        UserVersion: userVersion,
        License: "Stage 0 evaluation",
        EvaluationNotice: StageZeroEvaluationNotice,
        DataFolder: dataFolderProvider(),
        UpdateFeedEnabled: updateFeedEnabled,
        Updates: updates,
        Components: components,
        Attributions: new
        {
          map = new[]
          {
            "© OpenStreetMap contributors · Protomaps",
            "Mapterhorn",
            "© Kartverket",
          },
          weather = "Open-Meteo.com (CC BY 4.0)",
          calendar = "OpenHolidays (ODbL-1.0)",
        },
        NoticesAvailable: true);
  }

  /// <summary>Returns the packaged THIRD-PARTY-NOTICES.md when present, or a deterministic catalog notice document.</summary>
  public string ReadNoticesMarkdown()
  {
    foreach (var candidate in CandidateNoticeFiles("THIRD-PARTY-NOTICES.md"))
    {
      if (File.Exists(candidate))
      {
        try
        {
          return File.ReadAllText(candidate, Encoding.UTF8);
        }
        catch (IOException)
        {
          // Fall through to deterministic generated document.
        }
      }
    }

    var snap = BuildSnapshot();
    var sb = new StringBuilder(8192);
    sb.AppendLine("# Minnex Photos: Third-Party Licenses and Notices");
    sb.AppendLine();
    sb.AppendLine($"Version: {snap.Version}");
    sb.AppendLine(snap.EvaluationNotice);
    sb.AppendLine();
    sb.AppendLine("## Components");
    sb.AppendLine();
    sb.AppendLine("| Component | Category | Version | License | Purpose | Source |");
    sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
    foreach (var c in snap.Components)
    {
      sb.AppendLine($"| {c.Name} | {c.Category} | {c.Version} | {c.License} | {c.Purpose} | {c.Source} |");
    }

    sb.AppendLine();
    sb.AppendLine("## Required Data Attributions");
    sb.AppendLine();
    sb.AppendLine("- Maps: © OpenStreetMap contributors · Protomaps; Mapterhorn; © Kartverket (Norwegian packs and trails).");
    sb.AppendLine("- Weather: Open-Meteo.com (CC BY 4.0).");
    sb.AppendLine("- School holidays: OpenHolidays (ODbL-1.0): contains information from OpenHolidays API Data.");
    sb.AppendLine();
    sb.AppendLine("## LGPL Source Code Offer");
    sb.AppendLine();
    sb.AppendLine("NetVips.Native (libvips, LGPL-3.0-or-later), FFmpeg/ffprobe shared libav* libraries (LGPL-2.1-or-later), and LibRaw (dcraw_emu + shared libraw, LGPL-2.1-only OR CDDL-1.0) are shipped as separate, user-replaceable libraries with matching source archives attached to each release.");
    return sb.ToString();
  }

  private IReadOnlyList<AboutComponent> BuildComponents()
  {
    var list = new List<AboutComponent>
    {
      new(
          "minnex-photos",
          "Minnex Photos",
          "app",
          EngineLaunch.Version,
          "Local photo library, desktop window, and engine.",
          "Stage 0 evaluation",
          "Minnex Photos",
          "bundled",
          "installed"),
    };

    // Runtime & UI libraries (always listed deterministically, supplemented by packaged notices.json when present).
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "minnex-photos" };
    var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Minnex Photos" };
    void Add(AboutComponent component)
    {
      if (seen.Add(component.Id))
      {
        seenNames.Add(component.Name);
        list.Add(component);
      }
    }

    // Bundled media tools
    Add(new("exiftool", "ExifTool", "tool", "13.x", "Reads photo, RAW, and video metadata (EXIF, XMP, IPTC, QuickTime).", "Artistic-1.0-Perl", "https://exiftool.org/", "bundled", "bundled", "ExifTool by Phil Harvey (Perl Artistic License 1.0)."));
    Add(new("ffmpeg", "FFmpeg and ffprobe", "tool", "7.1", "Video probing, thumbnail frame extraction, and transcoding (LGPL-only shared libav*).", "LGPL-2.1-or-later", "https://ffmpeg.org/", "bundled", "bundled", "FFmpeg (LGPL-2.1-or-later)."));
    Add(new("imagemagick", "ImageMagick 7", "tool", "7.1", "Fallback RAW and still-image decoding without GPL Ghostscript or X11 delegates.", "ImageMagick", "https://imagemagick.org/", "bundled", "bundled", "ImageMagick 7 (ImageMagick License)."));
    Add(new("libraw", "LibRaw (dcraw_emu)", "tool", "0.22.3", "Cross-OS camera RAW decoding shipped as a separate executable with a replaceable shared libraw library.", "LGPL-2.1-only OR CDDL-1.0", "https://www.libraw.org/", "bundled", "bundled", "LibRaw 0.22.3 by LibRaw LLC (LGPL-2.1-only OR CDDL-1.0)."));

    // Core runtime & vendored libraries
    Add(new("dotnet-runtime", ".NET Runtime and ASP.NET Core", "library", Environment.Version.ToString(), "Sidecar application runtime and local HTTP server.", "MIT", "https://dotnet.microsoft.com/", "bundled", "installed"));
    Add(new("electron", "Electron", "library", "45.6.1", "Sandboxed cross-platform desktop application shell.", "MIT", "https://www.electronjs.org/", "bundled", "installed"));
    Add(new("libvips", "NetVips and libvips", "library", "8.18.3", "Fast streaming image decoding, resizing, and non-destructive edits (separate replaceable library).", "LGPL-3.0-or-later", "https://www.libvips.org/", "bundled", "installed"));
    Add(new("sqlite", "Microsoft.Data.Sqlite and SQLitePCLRaw", "library", "10.0.7", "Local library catalog database and full-text search storage.", "MIT AND Apache-2.0", "https://www.sqlite.org/", "bundled", "installed"));
    Add(new("onnxruntime", "ONNX Runtime", "library", "1.30.0", "Local CPU and GPU inference for optional AI model packs.", "MIT", "https://onnxruntime.ai/", "bundled", "installed"));
    Add(new("maplibre-gl", "MapLibre GL JS", "library", "6.10.0", "Offline vector map rendering in the browser.", "BSD-3-Clause", "https://maplibre.org/", "bundled", "installed"));
    Add(new("pmtiles", "PMTiles", "library", "4.5.0", "Single-file offline map tile archive reader.", "BSD-3-Clause", "https://protomaps.com/docs/pmtiles", "bundled", "installed"));
    Add(new("protomaps-basemaps", "Protomaps Basemaps", "library", "5.7.2", "Offline map styling and label layers.", "BSD-3-Clause", "https://protomaps.com/", "bundled", "installed"));
    Add(new("scalar-api-reference", "@scalar/api-reference", "library", "1.86.2", "Offline interactive OpenAPI reference UI for local capabilities.", "MIT", "https://github.com/scalar/scalar", "bundled", "installed"));

    // Fonts
    Add(new("font-inter", "Inter", "font", "4.x", "Interface body typography.", "OFL-1.1", "https://rsms.me/inter/", "bundled", "installed"));
    Add(new("font-literata", "Literata", "font", "3.x", "Editorial headings and title typography.", "OFL-1.1", "https://github.com/googlefonts/literata", "bundled", "installed"));

    // AI models (merge live ModelRegistry status with catalog metadata)
    var installedModelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    if (modelRegistry is not null)
    {
      foreach (var m in modelRegistry.List())
      {
        if (m.State == ModelInstallState.Ready)
        {
          installedModelIds.Add(m.Id);
        }
      }
    }

    string ModelState(params string[] catalogIds) =>
        catalogIds.Any(id => installedModelIds.Contains(id)) ? "installed" : "available";

    Add(new("siglip2", "SigLIP 2", "model", "base-patch16-224", "Local visual search embeddings and automatic scene tags.", "Apache-2.0", "https://huggingface.co/google/siglip2-base-patch16-224", "download", ModelState(ModelCatalog.DefaultImageModelId)));
    Add(new("vit-sensitivity", "ViT Sensitivity Detector", "model", "1.0", "Local sensitive-photo screening so flagged photos can be hidden or blurred.", "Apache-2.0", "https://huggingface.co/google/vit-base-patch16-224", "download", ModelState(ModelCatalog.SensitivityDetectorId)));
    Add(new("yunet", "YuNet Face Detector", "model", "2023mar", "Local face detection for People grouping.", "MIT", "https://github.com/opencv/opencv_zoo", "download", ModelState(ModelCatalog.YunetFaceDetectorId)));
    Add(new("auraface", "AuraFace", "model", "v1", "Local face recognition embeddings for matching people across photos.", "Apache-2.0", "https://huggingface.co/fal/AuraFace-v1", "download", ModelState(ModelCatalog.AuraFaceId)));
    Add(new("mediapipe-face-landmarker", "MediaPipe Face Landmarker", "model", "1.0", "Local facial landmarks for expression and portrait framing quality.", "Apache-2.0", "https://ai.google.dev/edge/mediapipe/solutions/vision/face_landmarker", "download", ModelState(ModelCatalog.FaceLandmarkerId)));
    var faceAgeHeadSpdx = ModelCatalog.Embedded(ModelCatalog.FaceAgeHeadId).License.Spdx;
    var faceAgeVisionSpdx = ModelCatalog.Embedded(ModelCatalog.FaceAgeVisionId).License.Spdx;
    Add(new(ModelCatalog.FaceAgeHeadId, "Minnex Face Age Head v2", "model", "2.0.0-minnex.1", "Local continuous face age and uncertainty head over frozen face embeddings.", faceAgeHeadSpdx, "https://github.com/ZarK/minnex.node", "download", ModelState(ModelCatalog.FaceAgeHeadId)));
    Add(new(ModelCatalog.FaceAgeVisionId, "Minnex Face Age Vision v2", "model", "2.0.0-minnex.1", "Optional high-precision ConvNeXt-Base face age and uncertainty model.", faceAgeVisionSpdx, "https://github.com/ZarK/minnex.node", "download", ModelState(ModelCatalog.FaceAgeVisionId)));
    Add(new("yolox", "YOLOX Animal Detector", "model", "s-2022nov", "Local pet and animal detection.", "Apache-2.0", "https://github.com/Megvii-BaseDetection/YOLOX", "download", ModelState(ModelCatalog.YoloxAnimalDetectorId)));
    Add(new("dinov2", "DINOv2", "model", "small", "Local pet visual similarity embeddings.", "Apache-2.0", "https://github.com/facebookresearch/dinov2", "download", ModelState(ModelCatalog.Dinov2SmallId)));
    Add(new("copynce", "CopyNCE", "model", "vits-224", "Local near-duplicate and resized copy detection for Tidy.", "Apache-2.0", "https://github.com/eddielyc/CopyNCE", "download", ModelState(ModelCatalog.CopyNceId)));
    Add(new("pp-ocrv6", "PP-OCRv6", "model", "v6", "Local optical character recognition for text inside photos and screenshots.", "Apache-2.0", "https://github.com/PaddlePaddle/PaddleOCR", "download", ModelState(ModelCatalog.TextDetectorId, ModelCatalog.TextRecognizerId)));
    Add(new("caloriek", "CalorieK", "model", "1.0", "Optional food photo recognition.", "Apache-2.0", "https://huggingface.co/", "download", ModelState(ModelCatalog.CalorieKId)));

    // Datasets & external data services
    Add(new("openholidays", "OpenHolidays API Data", "data", "a42b397470b2 (2026-04-13)", "Embedded school holiday calendar database.", "ODbL-1.0", "https://github.com/openpotato/openholidaysapi.data", "bundled", "installed", "OpenHolidays (ODbL-1.0): contains information from OpenHolidays API Data."));
    Add(new("school-holidays-no", "Norwegian municipal school calendars", "data", "2026", "Embedded Norwegian municipal school holiday schedule table.", "CC0-1.0", "https://www.udir.no/", "bundled", "installed"));
    Add(new("openstreetmap-protomaps", "OpenStreetMap and Protomaps", "data", "2026", "Offline world base and regional street vector map tiles and place names.", "ODbL-1.0", "https://protomaps.com/", "download", "available", "© OpenStreetMap contributors · Protomaps"));
    Add(new("mapterhorn", "Mapterhorn", "data", "2026", "Optional offline terrain elevation shading for maps.", "CC-BY-4.0", "https://mapterhorn.com/attribution", "download", "available", "Mapterhorn"));
    Add(new("kartverket-ssr", "Kartverket SSR and Friluftsliv", "data", "2026", "Norwegian place names, mountain peaks, cabins, and hiking trails.", "CC-BY-4.0", "https://www.kartverket.no/en/api-and-data/friluftsliv", "download", "available", "© Kartverket"));
    Add(new("open-meteo", "Open-Meteo", "data", "live", "Optional historical weather lookups using coarsened 0.05° × 0.05° grid cells.", "CC-BY-4.0", "https://open-meteo.com/", "service", "optional", "Open-Meteo.com (CC BY 4.0)"));

    // Supplement with any extra components recorded in generated notices.json (if present on disk).
    foreach (var noticesPath in CandidateNoticeFiles("notices.json"))
    {
      if (!File.Exists(noticesPath))
      {
        continue;
      }

      try
      {
        var parsed = JsonNode.Parse(File.ReadAllText(noticesPath, Encoding.UTF8)) as JsonObject;
        if (parsed?["components"] is JsonArray items)
        {
          foreach (var entry in items)
          {
            if (entry is not JsonObject obj)
            {
              continue;
            }

            var name = (string?)obj["name"];
            var ecosystem = (string?)obj["ecosystem"];
            if (string.IsNullOrWhiteSpace(name)
                || ecosystem is not ("nuget" or "npm" or "vendor")
                || seen.Contains(name)
                || seenNames.Contains(name))
            {
              continue;
            }

            var id = $"{ecosystem}-{name.ToLowerInvariant()}";
            var version = (string?)obj["version"] ?? string.Empty;
            var spdx = (string?)obj["license"] ?? "See notices";
            var source = (string?)obj["source"] ?? "See third-party notices";
            Add(new(id, name, "library", version, $"Packaged {ecosystem} runtime library.", spdx, source, "bundled", "installed"));
          }
        }

        break;
      }
      catch (Exception ex) when (ex is IOException or JsonException)
      {
        Console.Error.WriteLine($"Could not read packaged notices.json at {noticesPath}: {ex.Message}");
      }
    }

    return list;
  }

  private static string? ReadServiceVersion(string? appsDir, string appId)
  {
    if (string.IsNullOrWhiteSpace(appsDir))
    {
      return null;
    }

    try
    {
      var record = AppRecord.Read(appId, appsDir);
      if (record is null)
      {
        return null;
      }

      var version = record.Version;
      if (record.Running is not null && !string.IsNullOrWhiteSpace(version))
      {
        return version;
      }

      return !string.IsNullOrWhiteSpace(version) ? $"{version} (stopped)" : null;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SurfaceException)
    {
      return null;
    }
  }

  private static IEnumerable<string> CandidateNoticeFiles(string fileName)
  {
    var bases = new[]
    {
      Environment.GetEnvironmentVariable("MINNEX_NOTICES_DIR"),
      Path.Combine(AppContext.BaseDirectory, "notices"),
      AppContext.BaseDirectory,
      Path.Combine(Directory.GetCurrentDirectory(), "build", "notices"),
      Directory.GetCurrentDirectory(),
    };

    foreach (var dir in bases)
    {
      if (!string.IsNullOrWhiteSpace(dir))
      {
        yield return Path.Combine(dir, fileName);
      }
    }
  }
}

/// <summary>REST routes for Settings -&gt; About and third-party notices download/viewing.</summary>
public static class AboutEndpoints
{
  private sealed record UpdatePrefsBody(bool? Enabled = null, string? Channel = null);

  internal static WebApplication MapAboutEndpoints(this WebApplication app, AboutCatalog catalog)
  {
    app.MapMethods("/api/app/about", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      return Results.Json(catalog.BuildSnapshot(), new JsonSerializerOptions
      {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
      });
    });

    app.MapPost("/api/app/about/updates", async (HttpContext context) =>
    {
      UpdatePrefsBody? body;
      try
      {
        body = await JsonSerializer.DeserializeAsync<UpdatePrefsBody>(
            context.Request.Body,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
            context.RequestAborted).ConfigureAwait(false);
      }
      catch (JsonException)
      {
        return Results.Json(new { error = new { code = "invalid_json", message = "Send a valid JSON body." } }, statusCode: StatusCodes.Status400BadRequest);
      }

      if (body is null)
      {
        return Results.Json(new { error = new { code = "invalid_json", message = "Send enabled or channel." } }, statusCode: StatusCodes.Status400BadRequest);
      }

      var (ok, errorCode, errorMessage) = catalog.UpdateAutoUpdatePreferences(body.Enabled, body.Channel);
      if (!ok)
      {
        var status = errorCode == "updates_disabled_stage0" ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest;
        return Results.Json(new { error = new { code = errorCode ?? "invalid_update", message = errorMessage ?? "Could not update preferences." } }, statusCode: status);
      }

      return Results.Json(catalog.BuildSnapshot(), new JsonSerializerOptions
      {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
      });
    });

    app.MapPost("/api/app/about/updates/check", async (HttpContext context) =>
    {
      var (ok, errorCode, errorMessage, result) = await catalog.CheckForUpdatesAsync(context.RequestAborted).ConfigureAwait(false);
      if (!ok || result is null)
      {
        return Results.Json(
            new { error = new { code = errorCode ?? "updates_unavailable", message = errorMessage ?? "Update check is unavailable." } },
            statusCode: StatusCodes.Status409Conflict);
      }

      return Results.Json(new
      {
        check = result,
        about = catalog.BuildSnapshot(),
      }, new JsonSerializerOptions
      {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
      });
    });

    app.MapMethods("/api/app/about/notices", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context) =>
    {
      var text = catalog.ReadNoticesMarkdown();
      context.Response.Headers.CacheControl = "no-store";
      if (context.Request.Query["download"].ToString() == "1")
      {
        context.Response.Headers["Content-Disposition"] = "attachment; filename=\"THIRD-PARTY-NOTICES.md\"";
      }

      return Results.Content(text, "text/markdown; charset=utf-8");
    });

    return app;
  }
}
