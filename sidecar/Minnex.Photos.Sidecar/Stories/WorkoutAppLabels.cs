using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The "Recorded by" label of a workout source: the file's own creator field where the format has one, else the
/// name of the folder that holds the file, with the known spellings of an app's name in export folders mapped to one
/// label.
/// </summary>
public static class WorkoutAppLabels
{
  private static readonly Regex HealthKit = new(@"\(healthkit\)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
  private static readonly Regex Possessive = new(@"^.*['’]s\s+", RegexOptions.CultureInvariant);
  private static readonly string[] AppleDevices = ["Apple Watch", "iPhone", "iPad"];
  private static readonly Regex GyroscopeFolder = new(@"^gyroscope \(gyroscope\)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

  public static string For(string? creator, string? folderName)
  {
    if (!string.IsNullOrWhiteSpace(creator))
    {
      return creator.Trim();
    }

    var folder = folderName?.Trim() ?? string.Empty;
    if (folder.Contains("tapiriik", StringComparison.OrdinalIgnoreCase))
    {
      return "tapiriik";
    }

    if (folder.Contains("healthfit", StringComparison.OrdinalIgnoreCase))
    {
      return "HealthFit";
    }

    if (folder.Contains("garmin", StringComparison.OrdinalIgnoreCase))
    {
      return "Garmin Connect";
    }

    if (folder.Contains("cardiotrainer", StringComparison.OrdinalIgnoreCase))
    {
      return "CardioTrainer";
    }

    if (folder.Contains("rungap", StringComparison.OrdinalIgnoreCase))
    {
      return "RunGap";
    }

    return GyroscopeFolder.IsMatch(folder) ? "Gyroscope" : HealthKit.Replace(folder, "(Apple Health)");
  }

  /// <summary>
  /// The label of a workout record's recorder: the device or app the export names (Apple Health's source name),
  /// without a person's name. A name that holds an Apple device's name is that device alone, in whatever
  /// language the name around it is written ("Karis Apple Watch", "iPhone de Marie"); in any other name
  /// everything up to and including a "&lt;someone&gt;'s " prefix is removed. <paramref name="exporter"/> when the
  /// record names none.
  /// </summary>
  public static string Recorder(string? sourceName, string exporter)
  {
    var name = sourceName?.Replace(' ', ' ').Trim();
    if (string.IsNullOrEmpty(name))
    {
      return exporter;
    }

    foreach (var appleDevice in AppleDevices)
    {
      if (name.Contains(appleDevice, StringComparison.OrdinalIgnoreCase))
      {
        return appleDevice;
      }
    }

    var device = Possessive.Replace(name, string.Empty).Trim();
    return device.Length == 0 ? exporter : device;
  }
}
