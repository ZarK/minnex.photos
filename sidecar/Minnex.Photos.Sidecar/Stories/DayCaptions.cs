using System.Globalization;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// A minnex item as a day caption reads it. Rough-dated items never take part in captions.
/// <see cref="WhosePlace"/> is the whose-place label ("At Anna's place"), <see cref="WhosePlaceBaseline"/> marks
/// home, work and school, and <see cref="WhosePlaceInferred"/> says the label came from an inferred place.
/// <see cref="OwnPlaceName"/> is the first of its places that is not a generated area, when it has a position of its
/// own; <see cref="InferredLocalName"/> the same for the place GPS photos at its inferred spot have.
/// </summary>
public sealed record CaptionItem(
    long ItemId,
    DateOnly Day,
    IReadOnlyList<SpecialDay>? SpecialDays = null,
    IReadOnlyList<string>? EventIds = null,
    string? WhosePlace = null,
    bool WhosePlaceBaseline = false,
    InferredPlaceSource? WhosePlaceInferred = null,
    bool HasOwnPosition = false,
    string? OwnPlaceId = null,
    string? OwnPlaceName = null,
    InferredPlaceSource? Inferred = null,
    bool InferredContextOnly = false,
    string? InferredLocalName = null,
    string? InferredVisitName = null,
    string? WorkoutId = null,
    double? Temperature = null,
    string? Sky = null,
    IReadOnlyList<string>? PersonIds = null,
    string? WhosePlaceTarget = null);

/// <summary>The kind of a chapter.</summary>
public enum ChapterKind
{
  Trip,
  Event,
  Stay,
  Everyday,
}

/// <summary>The chapter a caption's block sits in, so bits the chapter already says are left out.</summary>
public sealed record CaptionChapter(ChapterKind Kind, string? Title = null, string? EventId = null, string? StayLabel = null);

/// <summary>A trip as captions and chapters read it.</summary>
public sealed record StoryTrip(string Id, string Title, DateOnly FirstDay, DateOnly LastDay);

/// <summary>An event as captions and chapters read it. A short event lasts 14 days or less.</summary>
public sealed record StoryEvent(string Id, string Title, bool IsTrip = false, DateOnly? Start = null, DateOnly? End = null)
{
  public bool IsShort => !IsTrip && Start is { } start && (End ?? start).DayNumber - start.DayNumber <= Chapters.ShortEventDays;
}

/// <summary>A workout as captions read it.</summary>
public sealed record StoryWorkout(string Id, string Sport, int? DistanceMetres);

/// <summary>A person as captions read them: a full birth date gives the age of a child.</summary>
public sealed record StoryPerson(string Id, string Name, DateOnly? Born = null, bool Hidden = false)
{
  public string FirstName => Name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? Name;
}

/// <summary>What captions know about the library beyond the block's items.</summary>
public sealed record CaptionContext(
    IReadOnlyList<StoryTrip> Trips,
    IReadOnlyDictionary<string, StoryEvent> Events,
    IReadOnlyDictionary<string, StoryWorkout> Workouts,
    IReadOnlyDictionary<string, StoryPerson> People,
    string? MePersonId);

public enum CaptionBitKind
{
  SpecialDay,
  TripDay,
  Event,
  Where,
  Workout,
  Weather,
  People,
}

public enum CaptionTargetKind
{
  Trip,
  Workout,
  Place,
}

public sealed record CaptionTarget(CaptionTargetKind Kind, string Id);

/// <summary>A person of the people bit, with a child's age on the day: <c>newborn</c>, <c>8 mo</c> or <c>7</c>.</summary>
public sealed record CaptionPerson(string PersonId, string FirstName, string? Age);

/// <summary>
/// One bit of a day caption. <see cref="Text"/> holds the words, except for the weather and people bits, which
/// the renderer formats from <see cref="Condition"/>, <see cref="Temperature"/> and <see cref="People"/>.
/// </summary>
public sealed record CaptionBit(
    CaptionBitKind Kind,
    string? Text,
    CaptionTarget? Target = null,
    InferredPlaceSource? InferredSource = null,
    string? Condition = null,
    int? Temperature = null,
    IReadOnlyList<CaptionPerson>? People = null,
    string? Whose = null);

/// <summary>
/// The caption over a day (or a thin month) in the Days and Chapters layouts: the special day (a birthday only when
/// the person is in the day's photos), the trip day, the event, where, the workouts, the weather and the people, in
/// that order; a bit with nothing to say is left out.
/// Captions weigh by photos, never by hours: every item counts once.
/// </summary>
public static class DayCaptions
{
  /// <summary>Another place is named before home, work or school once it holds this share of the items that give a word.</summary>
  public const double PlaceShare = 0.25;

  public const int MaximumWorkouts = 2;
  public const int MaximumPeople = 3;
  public const int MinimumWorkoutDistanceMetres = 200;

  public static IReadOnlyList<CaptionBit> Bits(IReadOnlyList<CaptionItem> items, CaptionContext context, CaptionChapter? chapter = null)
  {
    ArgumentNullException.ThrowIfNull(items);
    ArgumentNullException.ThrowIfNull(context);
    var bits = new List<CaptionBit>();
    if (items.Count == 0)
    {
      return bits;
    }

    var day = items[0].Day;
    var oneDay = items.All(item => item.Day == day);
    // A birthday heads the day only when the person is in its photos.
    var dayPeople = items.SelectMany(item => item.PersonIds ?? []).ToHashSet(StringComparer.Ordinal);
    if (oneDay && SpecialDays.Headline(items.Select(item => (item.SpecialDays ?? []).Where(special => SpecialDays.BelongsWith(special, dayPeople)).ToArray())) is { } special)
    {
      bits.Add(new CaptionBit(CaptionBitKind.SpecialDay, special.Text));
    }

    if (oneDay && chapter?.Kind != ChapterKind.Trip && TripOn(context.Trips, day) is { } trip)
    {
      bits.Add(new CaptionBit(CaptionBitKind.TripDay, TripDayText(day, trip.FirstDay, trip.Title), new CaptionTarget(CaptionTargetKind.Trip, trip.Id)));
    }

    var topEvent = Top(items.SelectMany(item => (item.EventIds ?? []).Distinct()));
    if (topEvent is { } eventId
        && context.Events.TryGetValue(eventId, out var storyEvent)
        && !(chapter?.Kind == ChapterKind.Event && chapter.EventId == eventId)
        && !(chapter?.Kind == ChapterKind.Trip && chapter.Title == storyEvent.Title))
    {
      bits.Add(new CaptionBit(CaptionBitKind.Event, storyEvent.Title));
    }

    if (Where(items) is { } where && !(chapter?.Kind == ChapterKind.Stay && chapter.StayLabel == where.Text))
    {
      bits.Add(where);
    }

    foreach (var workoutId in items.Select(item => item.WorkoutId).Where(id => id is not null).Distinct().Take(MaximumWorkouts))
    {
      if (!context.Workouts.TryGetValue(workoutId!, out var workout))
      {
        continue;
      }

      var sport = workout.Sport.Length == 0 ? workout.Sport : char.ToUpperInvariant(workout.Sport[0]) + workout.Sport[1..];
      var text = workout.DistanceMetres is > MinimumWorkoutDistanceMetres and { } metres
          ? $"{sport} {(metres / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)} km"
          : sport;
      bits.Add(new CaptionBit(CaptionBitKind.Workout, text, new CaptionTarget(CaptionTargetKind.Workout, workout.Id)));
    }

    if (Weather(items) is { } weather)
    {
      bits.Add(weather);
    }

    var people = TopPeople(items, context, MaximumPeople)
        .Select(person => new CaptionPerson(person.Id, person.FirstName, oneDay ? AgeOn(person.Born, day) : null))
        .ToArray();
    if (people.Length > 0)
    {
      bits.Add(new CaptionBit(CaptionBitKind.People, null, People: people));
    }

    return bits;
  }

  /// <summary>"Day 3 of Rome, Italy".</summary>
  public static string TripDayText(DateOnly day, DateOnly firstDay, string title) => $"Day {day.DayNumber - firstDay.DayNumber + 1} of {title}";

  /// <summary>The trip that covers a day; when two trips share it, the one with the later first day.</summary>
  public static StoryTrip? TripOn(IReadOnlyList<StoryTrip> trips, DateOnly day)
  {
    ArgumentNullException.ThrowIfNull(trips);
    StoryTrip? found = null;
    foreach (var trip in trips)
    {
      if (day >= trip.FirstDay && day <= trip.LastDay && (found is null || trip.FirstDay > found.FirstDay))
      {
        found = trip;
      }
    }

    return found;
  }

  /// <summary>
  /// A child's age on a day, from a full birth date on or before it: <c>newborn</c> under a month, whole months
  /// under 2 years (<c>8 mo</c>), whole years from 2; none from 18.
  /// </summary>
  public static string? AgeOn(DateOnly? born, DateOnly day)
  {
    if (born is not { } birth || day < birth)
    {
      return null;
    }

    var before = day.Month < birth.Month || (day.Month == birth.Month && day.Day < birth.Day);
    var years = day.Year - birth.Year - (before ? 1 : 0);
    if (years >= 18)
    {
      return null;
    }

    if (years < 2)
    {
      var months = ((day.Year - birth.Year) * 12) + (day.Month - birth.Month) - (day.Day < birth.Day ? 1 : 0);
      return months < 1 ? "newborn" : $"{months} mo";
    }

    return years.ToString(CultureInfo.InvariantCulture);
  }

  /// <summary>People named in the items, most often first, leaving out the user's own person and hidden people.</summary>
  public static IReadOnlyList<StoryPerson> TopPeople(IEnumerable<CaptionItem> items, CaptionContext context, int count)
  {
    ArgumentNullException.ThrowIfNull(items);
    ArgumentNullException.ThrowIfNull(context);
    return Ranked(items.SelectMany(item => (item.PersonIds ?? []).Distinct())
            .Where(id => id != context.MePersonId && context.People.TryGetValue(id, out var person) && !person.Hidden))
        .Take(count)
        .Select(id => context.People[id])
        .ToArray();
  }

  /// <summary>
  /// The place word: each item gives at most one (its whose-place label; else, with a position of its own, the
  /// name of its first place that is not a generated area; else an inferred place's local name, then the visit's
  /// name). The first word that is not a baseline label and holds 25% of the items that give a word wins; else the
  /// most frequent word.
  /// </summary>
  private static CaptionBit? Where(IReadOnlyList<CaptionItem> items)
  {
    var words = new Dictionary<string, Word>(StringComparer.Ordinal);
    var order = 0;
    var total = 0;
    foreach (var item in items)
    {
      if (WordOf(item) is not { } given)
      {
        continue;
      }

      total++;
      if (!words.TryGetValue(given.Text, out var word))
      {
        word = new Word(given.Text, order++, given.Baseline, given.Inferred, given.PlaceId) { Whose = given.Whose };
        words[given.Text] = word;
      }

      word.Count++;
      if (given.Inferred is null)
      {
        // One item that gives the word from a position of its own makes the word plain.
        word.Plain = true;
        word.PlaceId ??= given.PlaceId;
      }
    }

    if (total == 0)
    {
      return null;
    }

    var ranked = words.Values.OrderByDescending(word => word.Count).ThenBy(word => word.Order).ToArray();
    var pick = ranked.FirstOrDefault(word => !word.Baseline && word.Count >= total * PlaceShare) ?? ranked[0];
    var inferred = pick.Plain ? null : pick.FirstInferred;
    var target = inferred is null && pick.PlaceId is { } placeId ? new CaptionTarget(CaptionTargetKind.Place, placeId) : null;
    return new CaptionBit(CaptionBitKind.Where, pick.Text, target, inferred, Whose: pick.Whose);
  }

  private static (string Text, bool Baseline, InferredPlaceSource? Inferred, string? PlaceId, string? Whose)? WordOf(CaptionItem item)
  {
    if (!string.IsNullOrWhiteSpace(item.WhosePlace))
    {
      return (item.WhosePlace, item.WhosePlaceBaseline, item.WhosePlaceInferred, null, item.WhosePlaceTarget);
    }

    if (item.HasOwnPosition)
    {
      return item.OwnPlaceName is { } name ? (FirstPart(name), false, null, item.OwnPlaceId, null) : null;
    }

    if (item.Inferred is { } how && !item.InferredContextOnly)
    {
      var name = item.InferredLocalName is { } local ? FirstPart(local) : item.InferredVisitName;
      return string.IsNullOrWhiteSpace(name) ? null : (name, false, how, null, null);
    }

    return null;
  }

  /// <summary>The median temperature of the items that have one (the upper middle for an even count) and the most common sky.</summary>
  private static CaptionBit? Weather(IReadOnlyList<CaptionItem> items)
  {
    var temperatures = items.Where(item => item.Temperature is not null).Select(item => item.Temperature!.Value).Order().ToArray();
    if (temperatures.Length == 0)
    {
      return null;
    }

    var sky = Top(items.Select(item => item.Sky));
    return new CaptionBit(CaptionBitKind.Weather, null, Condition: sky, Temperature: (int)GeoMath.RoundHalfUp(temperatures[temperatures.Length >> 1]));
  }

  private static string FirstPart(string name)
  {
    var comma = name.IndexOf(',', StringComparison.Ordinal);
    return (comma < 0 ? name : name[..comma]).Trim();
  }

  /// <summary>The most frequent key; on equal counts, the key met first.</summary>
  internal static string? Top(IEnumerable<string?> keys) => Ranked(keys).FirstOrDefault();

  internal static IEnumerable<string> Ranked(IEnumerable<string?> keys)
  {
    var counts = new Dictionary<string, (int Count, int First)>(StringComparer.Ordinal);
    var order = 0;
    foreach (var key in keys)
    {
      if (key is null)
      {
        continue;
      }

      counts[key] = counts.TryGetValue(key, out var seen) ? (seen.Count + 1, seen.First) : (1, order++);
    }

    return counts.OrderByDescending(entry => entry.Value.Count).ThenBy(entry => entry.Value.First).Select(entry => entry.Key);
  }

  private sealed class Word(string text, int order, bool baseline, InferredPlaceSource? firstInferred, string? placeId)
  {
    public string Text { get; } = text;

    public int Order { get; } = order;

    public bool Baseline { get; } = baseline;

    public InferredPlaceSource? FirstInferred { get; } = firstInferred;

    public string? PlaceId { get; set; } = placeId;

    public string? Whose { get; init; }

    public int Count { get; set; }

    public bool Plain { get; set; }
  }
}
