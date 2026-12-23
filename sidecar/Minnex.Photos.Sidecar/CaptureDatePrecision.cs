using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The precision of a capture-date candidate: a file-name or folder source has the precision of its
/// pattern (<c>datetime</c>, <c>date</c>, <c>month</c> or <c>year</c>); any other source gives
/// <c>date</c> for a day without a time, such as IPTC:DateCreated or a date-only
/// XMP-photoshop:DateCreated, and <c>datetime</c> otherwise. A stand-in time (see
/// <see cref="StandInTimes"/>) gives <c>date</c> whatever its source. A file time is always a moment.
/// </summary>
public static class CaptureDatePrecision
{
  private const string FileTimeCategory = "filesystem";
  private static readonly Regex DateOnlyText = new(@"^\d{4}[:\-]\d{2}[:\-]\d{2}$", RegexOptions.CultureInvariant);

  public static string Of(RawMetadataFieldRow? candidate)
  {
    if (candidate is null)
    {
      return NameDatePrecision.Datetime;
    }

    if (string.Equals(candidate.SourceCategory, FileTimeCategory, StringComparison.OrdinalIgnoreCase))
    {
      return NameDatePrecision.Datetime;
    }

    var precision = NameDatePrecision.ForSource(candidate.Source)
            ?? (DateOnlyText.IsMatch(candidate.RawValue.Trim()) ? NameDatePrecision.Date : NameDatePrecision.Datetime);
    return precision == NameDatePrecision.Datetime && StandInTimes.IsStandIn(candidate.NormalizedValue, candidate.RawValue)
        ? NameDatePrecision.Date
        : precision;
  }

  /// <summary>True when the candidate's time of day is a stand-in time; a file time never is.</summary>
  public static bool IsStandIn(RawMetadataFieldRow? candidate) =>
          candidate is not null
          && !string.Equals(candidate.SourceCategory, FileTimeCategory, StringComparison.OrdinalIgnoreCase)
          && (NameDatePrecision.ForSource(candidate.Source) ?? NameDatePrecision.Datetime) == NameDatePrecision.Datetime
          && !DateOnlyText.IsMatch(candidate.RawValue.Trim())
          && StandInTimes.IsStandIn(candidate.NormalizedValue, candidate.RawValue);
}
