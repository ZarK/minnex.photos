namespace Minnex.Photos.Sidecar.Stories;

/// <summary>One calendar day of the library: its exact and date-only items in time order, and its rough-dated items' count.</summary>
public sealed record DayItems(DateOnly Date, IReadOnlyList<CaptionItem> Items, int RoughCount = 0);

/// <summary>
/// What the library knows about one local date (<c>day_summaries</c>): its chapter key and chapter, the trip and
/// "day N" of it, the counts, and the caption of the whole day as the Days layout shows it.
/// </summary>
public sealed record DaySummary(
    DateOnly Date,
    ChapterKind ChapterKind,
    string ChapterKey,
    string ChapterId,
    string? TripId,
    int? TripDay,
    int ExactCount,
    int RoughCount,
    IReadOnlyList<CaptionBit> Caption);

/// <summary>
/// The <c>summarize_days</c> sweep over the whole library: chapter keys need the days around each day (a stay's
/// run), captions only the day itself. About 15,000 to 20,000 days for a million items.
/// </summary>
public static class DaySummaries
{
  public static (IReadOnlyList<DaySummary> Days, IReadOnlyList<Chapter> Chapters) Build(IReadOnlyList<DayItems> days, CaptionContext context)
  {
    ArgumentNullException.ThrowIfNull(days);
    ArgumentNullException.ThrowIfNull(context);
    var inputs = days.Select(day => new ChapterDayInput(
            day.Date,
            day.Items.Select(item => new ChapterItem(item.EventIds, item.WhosePlace, item.WhosePlaceBaseline, item.WhosePlaceTarget)).ToArray(),
            day.RoughCount))
        .ToArray();
    var plan = Chapters.Plan(inputs, context.Trips, context.Events);
    var keys = plan.Days.ToDictionary(day => day.Date);
    var summaries = new List<DaySummary>(days.Count);
    foreach (var day in days.OrderBy(day => day.Date))
    {
      var key = keys[day.Date];
      var trip = DayCaptions.TripOn(context.Trips, day.Date);
      summaries.Add(new DaySummary(
          day.Date,
          key.Kind,
          key.Key,
          key.ChapterId,
          trip?.Id,
          trip is null ? null : day.Date.DayNumber - trip.FirstDay.DayNumber + 1,
          day.Items.Count,
          day.RoughCount,
          DayCaptions.Bits(day.Items, context)));
    }

    return (summaries, plan.Chapters);
  }
}
