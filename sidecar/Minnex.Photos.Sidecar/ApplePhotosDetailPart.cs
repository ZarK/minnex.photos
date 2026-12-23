using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The <c>apple</c> part of the minnex item detail read: what Apple Photos says about the photo, from the osxphotos record of
/// its shown file (else of another of its files): Apple's id and the original file name, favourite, rating, the kinds of
/// media, the app it came from, when it was added to Apple Photos (never its capture time), its time zone, Apple's quality
/// scores, Apple's caption and labels (each with the row of the label in the AI keywords filter), and the title, description
/// and keywords the person set in Apple Photos. Every value names who made it (<c>source</c>: "Apple Photos" for what Apple
/// Photos worked out, "You" for what the person set there). Captions and labels are written as Apple Photos wrote them. A
/// photo without a record writes the state <c>none</c>.
/// </summary>
internal sealed class ApplePhotosDetailPart : IMinnexItemDetailPart
{
  public const string You = "You";

  private readonly ImageReadingVocabularies vocabularies;

  public ApplePhotosDetailPart(ImageReadingVocabularies vocabularies)
  {
    this.vocabularies = vocabularies ?? throw new ArgumentNullException(nameof(vocabularies));
  }

  public string Include => "apple";

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(writer);
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT a.record, a.file_copy_id
        FROM item_apple_records AS a
        JOIN minnex_items AS m ON m.id = a.minnex_item_id
        WHERE a.minnex_item_id = $id
        ORDER BY a.revision_id = m.shown_revision_id DESC, a.file_copy_id = m.canonical_file_copy_id DESC, a.file_copy_id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    var records = new List<(string Record, string FileCopyId)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        records.Add((reader.GetString(0), reader.GetString(1)));
      }
    }

    writer.WriteStartObject();
    if (records.Count == 0)
    {
      writer.WriteString("state", "none");
      writer.WriteEndObject();
      return;
    }

    using var document = JsonDocument.Parse(records[0].Record);
    var record = document.RootElement;
    writer.WriteString("state", "read");
    writer.WriteString("source", ApplePhotosRecords.Source);
    writer.WriteString("fileCopyId", records[0].FileCopyId);
    writer.WriteNumber("files", records.Count);
    writer.WriteString("appleId", OsxPhotosJson.Text(record, "uuid"));
    writer.WriteString("originalFilename", OsxPhotosJson.Text(record, "original_filename") ?? OsxPhotosJson.Text(record, "filename"));
    writer.WriteBoolean("favorite", OsxPhotosJson.Flag(record, "favorite"));
    var facts = ApplePhotosDetails.Of(record);
    if (facts.Rating is { } rating)
    {
      writer.WriteNumber("rating", rating);
    }
    else
    {
      writer.WriteNull("rating");
    }

    writer.WriteStartArray("kinds");
    foreach (var kind in facts.Kinds)
    {
      writer.WriteStartObject();
      writer.WriteString("key", kind);
      writer.WriteString("label", ApplePhotosRecords.Kinds.First(entry => entry.Key == kind).Label);
      writer.WriteString("nodeId", ApplePhotosFacetSource.KindNode(kind));
      writer.WriteEndObject();
    }

    writer.WriteEndArray();
    if (facts.SourceApp is { } app)
    {
      writer.WriteStartObject("app");
      writer.WriteString("bundleId", app);
      writer.WriteString("name", facts.SourceAppName);
      writer.WriteString("label", ApplePhotosDetails.AppLabel(app, facts.SourceAppName));
      writer.WriteString("nodeId", ApplePhotosFacetSource.AppNode(app));
      writer.WriteEndObject();
    }
    else
    {
      writer.WriteNull("app");
    }

    // When the photo was added to Apple Photos: kept as that date, never as when it was taken.
    writer.WriteString("dateAdded", OsxPhotosJson.Text(record, "date_added"));
    WriteTimeZone(writer, record);
    WriteScores(writer, record);
    WriteText(writer, "caption", facts.Caption, ApplePhotosRecords.Source);
    WriteText(writer, "title", OsxPhotosJson.Text(record, "title"), You);
    WriteText(writer, "description", OsxPhotosJson.Text(record, "description"), You);
    writer.WriteStartArray("keywords");
    if (record.TryGetProperty("keywords", out var keywords) && keywords.ValueKind == JsonValueKind.Array)
    {
      foreach (var keyword in keywords.EnumerateArray())
      {
        if (keyword.ValueKind == JsonValueKind.String && keyword.GetString() is { } text && !string.IsNullOrWhiteSpace(text))
        {
          writer.WriteStartObject();
          writer.WriteString("text", text.Trim());
          writer.WriteString("source", You);
          writer.WriteString("nodeId", ApplePhotosFacetSource.KeywordNode(text));
          writer.WriteEndObject();
        }
      }
    }

    writer.WriteEndArray();
    writer.WriteStartArray("labels");
    foreach (var (group, label) in facts.Labels)
    {
      writer.WriteStartObject();
      writer.WriteString("label", label);
      writer.WriteString("group", group);
      writer.WriteString("groupLabel", ApplePhotosDetails.LabelGroups.First(entry => entry.Key == group).Label);
      writer.WriteString("nodeId", AiFacetSource.LabelNode(vocabularies, label));
      writer.WriteString("source", ApplePhotosRecords.Source);
      writer.WriteEndObject();
    }

    writer.WriteEndArray();
    writer.WriteEndObject();
  }

  private static void WriteText(Utf8JsonWriter writer, string name, string? text, string source)
  {
    if (text is null)
    {
      writer.WriteNull(name);
      return;
    }

    writer.WriteStartObject(name);
    writer.WriteString("text", text);
    writer.WriteString("source", source);
    writer.WriteEndObject();
  }

  /// <summary>The time zone name with its offset, as Apple Photos holds them for the photo.</summary>
  private static void WriteTimeZone(Utf8JsonWriter writer, JsonElement record)
  {
    var name = OsxPhotosJson.Text(record, "tzname");
    var offset = OsxPhotosJson.Number(record, "tzoffset");
    if (name is null && offset is null)
    {
      writer.WriteNull("timeZone");
      return;
    }

    writer.WriteStartObject("timeZone");
    writer.WriteString("name", name);
    if (offset is { } seconds)
    {
      writer.WriteNumber("offsetSeconds", (int)seconds);
      writer.WriteString("offset", ApplePhotosDetails.OffsetText((int)seconds));
    }

    writer.WriteEndObject();
  }

  /// <summary>Apple's quality scores as written (overall first), each a number; a score without a value is left out.</summary>
  private static void WriteScores(Utf8JsonWriter writer, JsonElement record)
  {
    if (!record.TryGetProperty("score", out var scores) || scores.ValueKind != JsonValueKind.Object)
    {
      writer.WriteNull("scores");
      return;
    }

    writer.WriteStartObject("scores");
    if (OsxPhotosJson.Number(scores, "overall") is { } overall)
    {
      writer.WriteNumber("overall", overall);
    }

    foreach (var score in scores.EnumerateObject())
    {
      if (score.Name != "overall" && score.Value.ValueKind == JsonValueKind.Number && score.Value.TryGetDouble(out var value) && double.IsFinite(value))
      {
        writer.WriteNumber(score.Name, value);
      }
    }

    writer.WriteEndObject();
  }
}
