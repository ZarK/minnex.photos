using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The thresholds that decide copy candidates and pixel joins: the measured defaults from
/// <see cref="CopyCandidates"/> and <see cref="SameShotScore"/>, overridden by any values stored
/// in <c>library_settings</c>.
/// </summary>
public sealed record CopyThresholds(
    int PerceptualHamming,
    int ImportDhash,
    int ImportDhashWithFractions,
    float SmallerCopyCosine,
    float LookAlikeCosine,
    float AnyDayLookAlikeCosine,
    double SameShot)
{
  public const string HighHammingThresholdWarning = "hamming_threshold_high";

  public static readonly CopyThresholds Defaults = new(
      CopyCandidates.IndexDhashDistance,
      CopyCandidates.ImportDhashDistance,
      CopyCandidates.ImportDhashDistanceWithFractions,
      CopyCandidates.SmallerCopyCosine,
      CopyCandidates.LookAlikeCosine,
      CopyCandidates.AnyDayLookAlikeCosine,
      SameShotScore.Threshold);

  public static string HighHammingThresholdMessage(int threshold) =>
      $"Hamming threshold {threshold} likely produces false positives";

  /// <summary>Reads the library's configured thresholds from <c>library_settings</c>, falling back to <see cref="Defaults"/> for unset keys.</summary>
  public static CopyThresholds Read(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var values = Defaults;
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT key, value FROM library_settings WHERE key LIKE 'duplicates.%';";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var key = reader.GetString(0);
      var raw = reader.GetString(1);
      values = key switch
      {
        IntentSettings.PerceptualHammingThreshold => values with { PerceptualHamming = ParseInt(key, raw, 0, 63) },
        IntentSettings.ImportDhashDistance => values with { ImportDhash = ParseInt(key, raw, 0, 64) },
        IntentSettings.ImportDhashDistanceWithFractions => values with { ImportDhashWithFractions = ParseInt(key, raw, 0, 64) },
        IntentSettings.SmallerCopyCosine => values with { SmallerCopyCosine = (float)ParseDouble(key, raw, -1, 1) },
        IntentSettings.LookAlikeCosine => values with { LookAlikeCosine = (float)ParseDouble(key, raw, -1, 1) },
        IntentSettings.AnyDayLookAlikeCosine => values with { AnyDayLookAlikeCosine = (float)ParseDouble(key, raw, -1, 1) },
        IntentSettings.SameShotThreshold => values with { SameShot = ParseDouble(key, raw, -1, 1) },
        _ => values,
      };
    }

    return values;
  }

  private static int ParseInt(string key, string raw, int min, int max)
  {
    using var doc = ParseJson(key, raw);
    var root = doc.RootElement;
    if (root.ValueKind != JsonValueKind.Number || !root.TryGetInt32(out var value) || value < min || value > max)
    {
      throw new InvalidOperationException($"Library setting '{key}' has invalid value '{raw}'; expected a whole number from {min} to {max}.");
    }

    return value;
  }

  private static double ParseDouble(string key, string raw, double min, double max)
  {
    using var doc = ParseJson(key, raw);
    var root = doc.RootElement;
    if (root.ValueKind != JsonValueKind.Number || !root.TryGetDouble(out var value) || !double.IsFinite(value) || value < min || value > max)
    {
      throw new InvalidOperationException($"Library setting '{key}' has invalid value '{raw}'; expected a number from {min} to {max}.");
    }

    return value;
  }

  private static JsonDocument ParseJson(string key, string raw)
  {
    try
    {
      return JsonDocument.Parse(raw);
    }
    catch (JsonException ex)
    {
      throw new InvalidOperationException($"Library setting '{key}' contains malformed JSON '{raw}'.", ex);
    }
  }
}
