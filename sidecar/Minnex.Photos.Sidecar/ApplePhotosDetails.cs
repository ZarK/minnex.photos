using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What the views and filters read of an osxphotos record (<see cref="ApplePhotosRecords"/>) for every photo at once, kept per
/// revision when the record is stored, so no query reads the records themselves: the kinds of media, the app the photo came
/// from, the rating, Apple's overall quality score and caption (<c>apple_photos_facts</c>), and Apple's own labels with the
/// group of each (<c>apple_photos_labels</c>). Labels and captions are kept exactly as Apple Photos wrote them. A record
/// stored again replaces what its revision had, as the record itself is replaced.
/// </summary>
internal static class ApplePhotosDetails
{
  public const string FactsTable = "apple_photos_facts";
  public const string LabelsTable = "apple_photos_labels";

  /// <summary>The group of Apple's own labels (<c>labels</c> and <c>search_info.labels</c>).</summary>
  public const string LabelGroup = "labels";

  public static LibrarySchemaPart SchemaPart { get; } = new("apple-photos-details", new[]
  {
    """
    -- What the filters read of the osxphotos record of one revision: its kinds of media (the record's keys, space separated),
    -- the app it came from (a bundle id) and that app's name, the rating (1 to 5), Apple's overall quality score, and Apple's
    -- caption as written.
    CREATE TABLE IF NOT EXISTS apple_photos_facts (
            revision_id TEXT PRIMARY KEY REFERENCES file_copy_revisions(id),
            kinds TEXT NOT NULL,
            source_app TEXT,
            source_app_name TEXT,
            rating INTEGER CHECK (rating IS NULL OR rating BETWEEN 1 AND 5),
            score REAL,
            caption TEXT
    ) WITHOUT ROWID;
    """,
    """
    -- Apple's own labels of one revision, each in its group (labels, activities, holidays, ...), as written.
    CREATE TABLE IF NOT EXISTS apple_photos_labels (
            revision_id TEXT NOT NULL REFERENCES file_copy_revisions(id),
            label_group TEXT NOT NULL,
            label TEXT NOT NULL,
            PRIMARY KEY (revision_id, label_group, label)
    ) WITHOUT ROWID;
    """,
  }, RevisionTables: new[] { FactsTable, LabelsTable });

  /// <summary>The groups of Apple's labels: the record's key under <c>search_info</c> and its name in the views, in that order.</summary>
  internal static readonly (string Key, string Label)[] LabelGroups =
  {
    (LabelGroup, "Labels"),
    ("activities", "Activities"),
    ("holidays", "Holidays"),
    ("venue_types", "Kinds of place"),
    ("pets", "Pets"),
    ("human_actions", "What people do"),
    ("sounds", "Sounds"),
    ("document_types", "Documents"),
    ("trip", "Trip"),
    ("photographic_style", "Photographic style"),
  };

  /// <summary>Names of apps by bundle id, for records that give only the id.</summary>
  private static readonly IReadOnlyDictionary<string, string> AppNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
  {
    ["com.apple.Photos"] = "Photos",
    ["com.apple.mobileslideshow"] = "Photos",
    ["com.apple.camera"] = "Camera",
    ["com.apple.mobilesafari"] = "Safari",
    ["com.apple.Safari"] = "Safari",
    ["com.apple.MobileSMS"] = "Messages",
    ["com.apple.iChat"] = "Messages",
    ["com.apple.mobilemail"] = "Mail",
    ["com.apple.mail"] = "Mail",
    ["com.apple.Preview"] = "Preview",
    ["com.apple.Image_Capture"] = "Image Capture",
    ["com.apple.finder"] = "Finder",
    ["com.apple.sharingd"] = "AirDrop",
    ["com.apple.ScreenshotServicesService"] = "Screenshots",
    ["net.whatsapp.WhatsApp"] = "WhatsApp",
    ["net.whatsapp.WhatsAppSMB"] = "WhatsApp Business",
    ["com.burbn.instagram"] = "Instagram",
    ["com.facebook.Facebook"] = "Facebook",
    ["com.facebook.Messenger"] = "Messenger",
    ["ph.telegra.Telegraph"] = "Telegram",
    ["org.whispersystems.signal"] = "Signal",
    ["com.toyopagroup.picaboo"] = "Snapchat",
    ["com.google.chrome.ios"] = "Chrome",
    ["com.google.Chrome"] = "Chrome",
    ["com.google.photos"] = "Google Photos",
    ["com.google.photosscanner"] = "Google PhotoScan",
    ["com.microsoft.officelens"] = "Microsoft Lens",
    ["com.grizzlylabs.geniusscan"] = "Genius Scan",
    ["com.atebits.Tweetie2"] = "X",
    ["com.zhiliaoapp.musically"] = "TikTok",
    ["com.adobe.lrmobile"] = "Lightroom",
  };

  /// <summary>What a record gives the filters, and Apple's labels.</summary>
  internal sealed record Facts(
      IReadOnlyList<string> Kinds,
      string? SourceApp,
      string? SourceAppName,
      int? Rating,
      double? Score,
      string? Caption,
      IReadOnlyList<(string Group, string Label)> Labels);

  /// <summary>The facts of a kept record (<see cref="ApplePhotosRecords.Row.Record"/>).</summary>
  internal static Facts Of(string record)
  {
    using var document = JsonDocument.Parse(record);
    return Of(document.RootElement);
  }

  internal static Facts Of(JsonElement record)
  {
    var kinds = ApplePhotosRecords.Kinds.Where(kind => IsOn(record, kind.Key)).Select(kind => kind.Key).ToArray();
    var (app, appName) = SourceAppOf(record);
    var rating = OsxPhotosJson.Number(record, "rating") is { } value and >= 1 and <= 5 ? (int?)(int)value : null;
    var score = record.TryGetProperty("score", out var scores) ? OsxPhotosJson.Number(scores, "overall") : null;
    return new Facts(kinds, app, appName, rating, score, OsxPhotosJson.Text(record, "ai_caption"), LabelsOf(record));
  }

  /// <summary>
  /// Apple's labels, each once in its group: the record's <c>labels</c> and <c>search_info.labels</c>, then the other groups of
  /// <c>search_info</c>, as written (a list or one text; an empty one is no label).
  /// </summary>
  internal static IReadOnlyList<(string Group, string Label)> LabelsOf(JsonElement record)
  {
    var labels = new List<(string, string)>();
    var seen = new HashSet<(string, string)>();
    void Add(string group, JsonElement value)
    {
      if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) && seen.Add((group, text.Trim())))
      {
        labels.Add((group, text.Trim()));
      }
      else if (value.ValueKind == JsonValueKind.Array)
      {
        foreach (var entry in value.EnumerateArray())
        {
          Add(group, entry);
        }
      }
    }

    if (record.TryGetProperty("labels", out var own))
    {
      Add(LabelGroup, own);
    }

    if (record.TryGetProperty("search_info", out var search) && search.ValueKind == JsonValueKind.Object)
    {
      foreach (var (key, _) in LabelGroups)
      {
        if (search.TryGetProperty(key, out var value))
        {
          Add(key, value);
        }
      }
    }

    return labels;
  }

  /// <summary>
  /// The app a photo came from: the bundle id osxphotos lists second in <c>imported_by</c>, and the app's name as the record
  /// gives it first, else as the app is known by its id.
  /// </summary>
  internal static (string? BundleId, string? Name) SourceAppOf(JsonElement record)
  {
    if (!record.TryGetProperty("imported_by", out var importedBy) || importedBy.ValueKind != JsonValueKind.Array || importedBy.GetArrayLength() < 2)
    {
      return (null, null);
    }

    var name = importedBy[0].ValueKind == JsonValueKind.String && importedBy[0].GetString() is { } given && !string.IsNullOrWhiteSpace(given) ? given.Trim() : null;
    var bundle = importedBy[1].ValueKind == JsonValueKind.String && importedBy[1].GetString() is { } id && !string.IsNullOrWhiteSpace(id) ? id.Trim() : null;
    return bundle is null ? (null, null) : (bundle, name ?? AppNames.GetValueOrDefault(bundle));
  }

  /// <summary>The name of an app as the views show it: its name, else its bundle id.</summary>
  internal static string AppLabel(string bundleId, string? name) => name ?? AppNames.GetValueOrDefault(bundleId) ?? bundleId;

  /// <summary>A kind of media is on when its key is true or a number other than zero (osxphotos writes <c>spatial</c> as a number).</summary>
  internal static bool IsOn(JsonElement record, string key) =>
      record.ValueKind == JsonValueKind.Object
      && record.TryGetProperty(key, out var value)
      && (value.ValueKind == JsonValueKind.True || (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && number != 0));

  /// <summary>Replaces what a revision's record gives, on the caller's command and transaction; no record clears it.</summary>
  public static void Replace(SqliteCommand command, string revisionId, string? record)
  {
    FaceRecords.Execute(command, "DELETE FROM apple_photos_facts WHERE revision_id = $revision;", ("$revision", revisionId));
    FaceRecords.Execute(command, "DELETE FROM apple_photos_labels WHERE revision_id = $revision;", ("$revision", revisionId));
    if (record is null)
    {
      return;
    }

    var facts = Of(record);
    FaceRecords.Execute(
        command,
        """
        INSERT INTO apple_photos_facts (revision_id, kinds, source_app, source_app_name, rating, score, caption)
        VALUES ($revision, $kinds, $app, $appName, $rating, $score, $caption);
        """,
        ("$revision", revisionId),
        ("$kinds", string.Join(' ', facts.Kinds)),
        ("$app", facts.SourceApp),
        ("$appName", facts.SourceAppName),
        ("$rating", facts.Rating),
        ("$score", facts.Score),
        ("$caption", facts.Caption));
    foreach (var (group, label) in facts.Labels)
    {
      FaceRecords.Execute(
          command,
          "INSERT INTO apple_photos_labels (revision_id, label_group, label) VALUES ($revision, $group, $label);",
          ("$revision", revisionId),
          ("$group", group),
          ("$label", label));
    }
  }

  /// <summary>A time zone offset in seconds as "UTC+01:00".</summary>
  internal static string OffsetText(int seconds)
  {
    var offset = TimeSpan.FromSeconds(Math.Abs(seconds));
    return string.Create(CultureInfo.InvariantCulture, $"UTC{(seconds < 0 ? '-' : '+')}{(int)offset.TotalHours:00}:{offset.Minutes:00}");
  }
}
