using System.Globalization;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// An exactly dated or date-only minnex item of a day, as chapter keys read it; items are in time order.
/// <see cref="WhosePlaceTarget"/> is the home or workplace record behind the <see cref="WhosePlace"/> label.
/// </summary>
public sealed record ChapterItem(IReadOnlyList<string>? EventIds = null, string? WhosePlace = null, bool WhosePlaceBaseline = false, string? WhosePlaceTarget = null);

/// <summary>One calendar day with minnex items: its exact and date-only items, and how many rough-dated items sit on it.</summary>
public sealed record ChapterDayInput(DateOnly Date, IReadOnlyList<ChapterItem> Items, int RoughCount = 0);

/// <summary>The chapter key of one day, and the chapter it falls in.</summary>
public sealed record ChapterDay(DateOnly Date, ChapterKind Kind, string Key, string ChapterId);

/// <summary>
/// The key one day has on its own, before short stays fold into their month, with its title, what it
/// names, and how many exact and date-only items the day has.
/// </summary>
public sealed record ChapterDayKey(DateOnly Date, ChapterKind Kind, string Key, string? Title, string? TripId, string? EventId, string? StayLabel, int ItemCount);

/// <summary>
/// One chapter: a trip, a short event, a stay, or the everyday of one month. <see cref="Id"/> is its key plus its
/// earliest day, so it holds still while that day and key do not change. <see cref="Title"/> is null for
/// everyday chapters, whose title depends on the days in view (<see cref="Chapters.EverydayTitle"/>).
/// </summary>
public sealed record Chapter(
    string Id,
    ChapterKind Kind,
    string Key,
    DateOnly FirstDay,
    DateOnly LastDay,
    string? Title,
    IReadOnlyList<DateOnly> Days,
    string? TripId = null,
    string? EventId = null,
    string? StayLabel = null);

public sealed record ChapterPlan(IReadOnlyList<ChapterDay> Days, IReadOnlyList<Chapter> Chapters);

/// <summary>
/// Chapters from day summaries: a day belongs to a trip's chapter when a trip covers it; else to a short curated
/// event (14 days or less) when 30% or more of its items are in it; else to a stay when 50% or more of its placed
/// items were at somebody else's place; else to the month. A stay needs 2 days or 25 items. Keys are computed on
/// the whole library, so the engine keeps them with the day summaries. The key of a stay holds the record of the place
/// and no name: a label names people, some of whom may be hidden, so it is read when a page is read.
/// </summary>
public static class Chapters
{
  public const int ShortEventDays = 14;
  public const double EventShare = 0.3;
  public const double StayShare = 0.5;
  public const int StayMinimumDays = 2;
  public const int StayMinimumItems = 25;
  public const int EverydayMonthTitleDays = 20;
  public const double MostlyShare = 0.3;

  private static readonly string[] MonthNames = CultureInfo.InvariantCulture.DateTimeFormat.MonthNames;
  private static readonly string[] ShortMonthNames = CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedMonthNames;
  private static readonly string[] ShortDayNames = CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedDayNames;

  public static ChapterPlan Plan(IReadOnlyList<ChapterDayInput> days, IReadOnlyList<StoryTrip> trips, IReadOnlyDictionary<string, StoryEvent> events)
  {
    ArgumentNullException.ThrowIfNull(days);
    ArgumentNullException.ThrowIfNull(trips);
    ArgumentNullException.ThrowIfNull(events);
    return Plan(days.Select(day => KeyOfDay(day, trips, events)).ToArray());
  }

  /// <summary>
  /// Chapters from the keys of the days that have items: a stay shorter than 2 days with fewer than 25
  /// items folds into its month, then runs of days with one key become chapters. The keys can be
  /// worked out day by day (<see cref="KeyOfDay"/>) and kept, so a change to one day needs only that
  /// day's key again.
  /// </summary>
  public static ChapterPlan Plan(IReadOnlyList<ChapterDayKey> dayKeys)
  {
    ArgumentNullException.ThrowIfNull(dayKeys);
    var keys = dayKeys.OrderBy(day => day.Date).ToArray();

    // A stay needs more than one day or a good number of items; a short visit is a caption in the everyday.
    for (var index = 0; index < keys.Length; index++)
    {
      if (keys[index].Kind != ChapterKind.Stay || (index > 0 && keys[index - 1].Key == keys[index].Key))
      {
        continue;
      }

      var length = 1;
      while (index + length < keys.Length && keys[index + length].Key == keys[index].Key)
      {
        length++;
      }

      var itemCount = keys.Skip(index).Take(length).Sum(day => day.ItemCount);
      if (length < StayMinimumDays && itemCount < StayMinimumItems)
      {
        for (var fold = index; fold < index + length; fold++)
        {
          keys[fold] = Month(keys[fold].Date, keys[fold].ItemCount);
        }
      }
    }

    var chapterDays = new List<ChapterDay>(keys.Length);
    var chapters = new List<Chapter>();
    var start = 0;
    for (var index = 1; index <= keys.Length; index++)
    {
      if (index < keys.Length && keys[index].Key == keys[start].Key)
      {
        continue;
      }

      var key = keys[start];
      var first = key.Date;
      var id = $"{key.Key}/{first:yyyy-MM-dd}";
      var members = keys[start..index].Select(day => day.Date).ToArray();
      chapters.Add(new Chapter(id, key.Kind, key.Key, first, members[^1], key.Title, members, key.TripId, key.EventId, key.StayLabel));
      chapterDays.AddRange(members.Select(date => new ChapterDay(date, key.Kind, key.Key, id)));
      start = index;
    }

    return new ChapterPlan(chapterDays, chapters);
  }

  /// <summary>
  /// The title of an everyday chapter: the month and year when it covers the whole month or has more than 20 photo
  /// days, else the span of its days.
  /// </summary>
  public static string EverydayTitle(DateOnly firstDay, DateOnly lastDay, int dayCount)
  {
    var whole = firstDay.Day == 1 && lastDay.Year == firstDay.Year && lastDay.Month == firstDay.Month
        && lastDay.Day == DateTime.DaysInMonth(firstDay.Year, firstDay.Month);
    return whole || dayCount > EverydayMonthTitleDays
        ? $"{MonthNames[firstDay.Month - 1]} {firstDay.Year}"
        : SpanText(firstDay, lastDay);
  }

  /// <summary>"Sat 3 Aug 2024"; "2–9 August 2024"; "28 Jul – 4 Aug 2024"; "28 Dec 2023 – 2 Jan 2024".</summary>
  public static string SpanText(DateOnly first, DateOnly last)
  {
    if (last < first)
    {
      (first, last) = (last, first);
    }

    string DayMonth(DateOnly day) => $"{day.Day} {ShortMonthNames[day.Month - 1]}";
    if (first == last)
    {
      return $"{ShortDayNames[(int)first.DayOfWeek]} {DayMonth(first)} {first.Year}";
    }

    if (first.Year != last.Year)
    {
      return $"{DayMonth(first)} {first.Year} – {DayMonth(last)} {last.Year}";
    }

    return first.Month == last.Month
        ? $"{first.Day}–{last.Day} {MonthNames[first.Month - 1]} {first.Year}"
        : $"{DayMonth(first)} – {DayMonth(last)} {first.Year}";
  }

  /// <summary>"Sat 3 Aug"; in a trip chapter "Day 5 · Sat 3 Aug", counting calendar days from the trip's first day.</summary>
  public static string DayLabel(DateOnly day, DateOnly? tripFirstDay = null)
  {
    var label = $"{ShortDayNames[(int)day.DayOfWeek]} {day.Day} {ShortMonthNames[day.Month - 1]}";
    return tripFirstDay is { } first ? $"Day {day.DayNumber - first.DayNumber + 1} · {label}" : label;
  }

  /// <summary>
  /// How many stacks a folded everyday chapter shows: max(4, round(2 × perRow)) with perRow = max(3, width ÷
  /// (target × 1.25)). A chapter with more items in view than that is foldable and starts folded.
  /// </summary>
  public static int FoldedCount(double gridWidth, double targetSize)
  {
    var perRow = Math.Max(3, gridWidth / (targetSize * 1.25));
    return Math.Max(4, (int)GeoMath.RoundHalfUp(perRow * 2));
  }

  public static bool IsFoldable(ChapterKind kind, int itemsInView, int foldedCount) =>
      kind == ChapterKind.Everyday && itemsInView > foldedCount;

  /// <summary>
  /// "mostly at home" for an everyday chapter: the most frequent whose-place label among its items in view,
  /// baseline labels included, when it holds 30% of all its items in view; its first letter is lower-cased.
  /// </summary>
  public static string? Mostly(IReadOnlyList<string?> whosePlaceOfItemsInView)
  {
    ArgumentNullException.ThrowIfNull(whosePlaceOfItemsInView);
    var top = DayCaptions.Ranked(whosePlaceOfItemsInView).FirstOrDefault();
    if (top is null || whosePlaceOfItemsInView.Count(label => label == top) < whosePlaceOfItemsInView.Count * MostlyShare)
    {
      return null;
    }

    return $"mostly {char.ToLowerInvariant(top[0])}{top[1..]}";
  }

  /// <summary>
  /// The chapter key of one day on its own: the trip that covers it; else a short event holding 30% of
  /// its items; else a stay when 50% of its placed items were at somebody else's place; else its month.
  /// </summary>
  public static ChapterDayKey KeyOfDay(ChapterDayInput day, IReadOnlyList<StoryTrip> trips, IReadOnlyDictionary<string, StoryEvent> events)
  {
    ArgumentNullException.ThrowIfNull(day);
    ArgumentNullException.ThrowIfNull(trips);
    ArgumentNullException.ThrowIfNull(events);
    var count = day.Items.Count;
    if (DayCaptions.TripOn(trips, day.Date) is { } trip)
    {
      return new ChapterDayKey(day.Date, ChapterKind.Trip, $"trip:{trip.Id}", trip.Title, trip.Id, null, null, count);
    }

    var items = day.Items;
    if (items.Count == 0)
    {
      return Month(day.Date, count);
    }

    var shortEvents = items.SelectMany(item => (item.EventIds ?? []).Distinct().Where(id => events.TryGetValue(id, out var candidate) && candidate.IsShort));
    var topEvent = DayCaptions.Ranked(shortEvents).FirstOrDefault();
    if (topEvent is not null && items.Count(item => item.EventIds?.Contains(topEvent) == true) >= items.Count * EventShare)
    {
      return new ChapterDayKey(day.Date, ChapterKind.Event, $"ev:{topEvent}", events[topEvent].Title, null, topEvent, null, count);
    }

    var placed = items.Count(item => item.WhosePlace is not null);
    var topLabel = DayCaptions.Ranked(items.Where(item => item.WhosePlace is not null && !item.WhosePlaceBaseline).Select(item => item.WhosePlace)).FirstOrDefault();
    if (topLabel is not null && items.Count(item => item.WhosePlace == topLabel && !item.WhosePlaceBaseline) >= placed * StayShare)
    {
      return new ChapterDayKey(day.Date, ChapterKind.Stay, $"stay:{items.First(item => item.WhosePlace == topLabel).WhosePlaceTarget}", topLabel, null, null, topLabel, count);
    }

    return Month(day.Date, count);
  }

  /// <summary>The everyday key of a day's month.</summary>
  public static ChapterDayKey Month(DateOnly date, int itemCount) => new(date, ChapterKind.Everyday, $"month:{date:yyyy-MM}", null, null, null, null, itemCount);
}
