using System.Text;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The sports of workouts: one list for every export, the family each sport belongs to (sources of different
/// families are never one session), and how specific it is (trail running says more than running). A structured
/// value of a file (a Minnex Health sport, a FIT sport and sub-sport, an activity type an app wrote) maps through
/// <see cref="FromName"/> or <see cref="FromFit"/>; free text (a workout's name, a file name) through the patterns of
/// <see cref="FromText"/>.
/// </summary>
public static class WorkoutSports
{
  public const string Other = "other";

  private static readonly Dictionary<string, (string Family, int Specificity)> Kinds = new(StringComparer.Ordinal)
  {
    ["running"] = ("foot", 1),
    ["trail running"] = ("foot", 2),
    ["treadmill"] = ("foot", 2),
    ["walking"] = ("foot", 1),
    ["hiking"] = ("foot", 2),
    ["cycling"] = ("cycle", 1),
    ["mountain biking"] = ("cycle", 2),
    ["indoor cycling"] = ("cycle", 2),
    ["e-biking"] = ("cycle", 2),
    ["skiing"] = ("snow", 1),
    ["cross-country skiing"] = ("snow", 2),
    ["ski touring"] = ("snow", 2),
    ["downhill skiing"] = ("snow", 2),
    ["snowboarding"] = ("snow", 2),
    ["snowshoeing"] = ("snow", 2),
    ["swimming"] = ("swim", 1),
    ["open water swimming"] = ("swim", 2),
    ["rowing"] = ("row", 1),
    ["indoor rowing"] = ("row", 2),
    ["paddling"] = ("water", 1),
    ["sailing"] = ("water", 1),
    ["surfing"] = ("water", 1),
    ["strength"] = ("gym", 1),
    ["interval training"] = ("gym", 1),
    ["cross training"] = ("gym", 1),
    ["elliptical"] = ("gym", 1),
    ["stair climbing"] = ("gym", 1),
    ["yoga"] = ("gym", 1),
    ["pilates"] = ("gym", 1),
    ["dance"] = ("gym", 1),
    ["martial arts"] = ("gym", 1),
    ["climbing"] = ("climb", 1),
    ["skating"] = ("skate", 1),
    ["golf"] = ("games", 1),
    ["racket sports"] = ("games", 1),
    ["team sports"] = ("games", 1),
    ["multisport"] = ("multi", 1),
    [Other] = (string.Empty, 0),
  };

  // Activity type names of the exports, in lower case with everything but letters removed: HealthKit
  // (HKWorkoutActivityTypeCrossCountrySkiing, cross_country_skiing, "Cross Country Skiing"), FIT, Strava, Garmin,
  // Polar, tapiriik and SportsTrackLive. "Other", "Workout" and the like are no sport and are left out.
  private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
  {
    ["running"] = "running", ["run"] = "running", ["streetrunning"] = "running", ["trackrunning"] = "running", ["trackandfield"] = "running",
    ["trailrunning"] = "trail running", ["trailrun"] = "trail running", ["trail"] = "trail running",
    ["treadmill"] = "treadmill", ["treadmillrunning"] = "treadmill", ["indoorrunning"] = "treadmill", ["virtualrun"] = "treadmill",
    ["walking"] = "walking", ["walk"] = "walking", ["casualwalking"] = "walking", ["speedwalking"] = "walking", ["indoorwalking"] = "walking",
    ["nordicwalking"] = "walking",
    ["hiking"] = "hiking", ["hike"] = "hiking", ["mountaineering"] = "hiking",
    ["cycling"] = "cycling", ["biking"] = "cycling", ["ride"] = "cycling", ["roadbiking"] = "cycling", ["roadcycling"] = "cycling",
    ["gravelride"] = "cycling", ["gravelcycling"] = "cycling", ["cyclocross"] = "cycling", ["velomobile"] = "cycling", ["handcycle"] = "cycling",
    ["handcycling"] = "cycling", ["bmx"] = "cycling", ["trackcycling"] = "cycling",
    ["mountainbiking"] = "mountain biking", ["mountainbikeride"] = "mountain biking", ["mtb"] = "mountain biking",
    ["indoorcycling"] = "indoor cycling", ["virtualride"] = "indoor cycling", ["spinning"] = "indoor cycling", ["spin"] = "indoor cycling",
    ["indoorbiking"] = "indoor cycling",
    ["ebiking"] = "e-biking", ["ebikeride"] = "e-biking", ["emountainbikeride"] = "e-biking", ["ebikefitness"] = "e-biking",
    ["ebikemountain"] = "e-biking",
    ["snowsports"] = "skiing", ["skiing"] = "skiing", ["indoorskiing"] = "skiing",
    ["crosscountryskiing"] = "cross-country skiing", ["xcskiing"] = "cross-country skiing", ["nordicski"] = "cross-country skiing",
    ["nordicskiing"] = "cross-country skiing", ["crosscountry"] = "cross-country skiing", ["crosscountryskiingws"] = "cross-country skiing",
    ["skateskiing"] = "cross-country skiing", ["skateskiingws"] = "cross-country skiing", ["rollerski"] = "cross-country skiing",
    ["rollerskiing"] = "cross-country skiing",
    ["backcountryski"] = "ski touring", ["backcountryskiing"] = "ski touring", ["backcountryskiingsnowboardingws"] = "ski touring",
    ["skitouring"] = "ski touring",
    ["downhillskiing"] = "downhill skiing", ["alpineski"] = "downhill skiing", ["alpineskiing"] = "downhill skiing",
    ["resortskiing"] = "downhill skiing", ["resortskiingsnowboarding"] = "downhill skiing", ["resortskiingsnowboardingws"] = "downhill skiing",
    ["snowboarding"] = "snowboarding", ["snowboard"] = "snowboarding", ["resortsnowboarding"] = "snowboarding",
    ["snowshoeing"] = "snowshoeing", ["snowshoe"] = "snowshoeing",
    ["swimming"] = "swimming", ["swim"] = "swimming", ["poolswim"] = "swimming", ["poolswimming"] = "swimming", ["lapswimming"] = "swimming",
    ["openwaterswimming"] = "open water swimming", ["openwaterswim"] = "open water swimming",
    ["rowing"] = "rowing",
    ["indoorrowing"] = "indoor rowing", ["virtualrow"] = "indoor rowing",
    ["paddlesports"] = "paddling", ["paddling"] = "paddling", ["kayaking"] = "paddling", ["canoeing"] = "paddling", ["canoe"] = "paddling",
    ["standuppaddling"] = "paddling", ["standuppaddleboarding"] = "paddling", ["rafting"] = "paddling",
    ["sailing"] = "sailing", ["sail"] = "sailing",
    ["surfingsports"] = "surfing", ["surfing"] = "surfing", ["windsurf"] = "surfing", ["windsurfing"] = "surfing", ["kitesurf"] = "surfing",
    ["kitesurfing"] = "surfing",
    ["traditionalstrengthtraining"] = "strength", ["functionalstrengthtraining"] = "strength", ["strengthtraining"] = "strength",
    ["weighttraining"] = "strength", ["coretraining"] = "strength", ["gym"] = "strength", ["strength"] = "strength",
    ["highintensityintervaltraining"] = "interval training", ["hiit"] = "interval training",
    ["crosstraining"] = "cross training", ["mixedcardio"] = "cross training", ["mixedmetaboliccardiotraining"] = "cross training",
    ["crossfit"] = "cross training", ["cardiotraining"] = "cross training", ["cardio"] = "cross training", ["indoorcardio"] = "cross training",
    ["jumprope"] = "cross training", ["steptraining"] = "cross training",
    ["elliptical"] = "elliptical",
    ["stairclimbing"] = "stair climbing", ["stairs"] = "stair climbing", ["stairstepper"] = "stair climbing", ["floorclimbing"] = "stair climbing",
    ["yoga"] = "yoga", ["mindandbody"] = "yoga", ["flexibility"] = "yoga", ["taichi"] = "yoga",
    ["pilates"] = "pilates", ["barre"] = "pilates",
    ["dance"] = "dance", ["danceinspiredtraining"] = "dance", ["cardiodance"] = "dance", ["socialdance"] = "dance",
    ["martialarts"] = "martial arts", ["boxing"] = "martial arts", ["kickboxing"] = "martial arts", ["wrestling"] = "martial arts",
    ["mixedmartialarts"] = "martial arts",
    ["climbing"] = "climbing", ["rockclimbing"] = "climbing", ["rockclimb"] = "climbing", ["bouldering"] = "climbing",
    ["indoorclimbing"] = "climbing",
    ["skatingsports"] = "skating", ["skating"] = "skating", ["iceskate"] = "skating", ["iceskating"] = "skating", ["inlineskate"] = "skating",
    ["inlineskating"] = "skating", ["skateboard"] = "skating",
    ["golf"] = "golf", ["discgolf"] = "golf",
    ["tennis"] = "racket sports", ["badminton"] = "racket sports", ["squash"] = "racket sports", ["racquetball"] = "racket sports",
    ["tabletennis"] = "racket sports", ["pickleball"] = "racket sports", ["padel"] = "racket sports", ["racket"] = "racket sports",
    ["soccer"] = "team sports", ["football"] = "team sports", ["americanfootball"] = "team sports", ["australianfootball"] = "team sports",
    ["basketball"] = "team sports", ["baseball"] = "team sports", ["softball"] = "team sports", ["hockey"] = "team sports",
    ["handball"] = "team sports", ["volleyball"] = "team sports", ["rugby"] = "team sports", ["cricket"] = "team sports",
    ["lacrosse"] = "team sports", ["waterpolo"] = "team sports", ["floorball"] = "team sports",
    ["multisport"] = "multisport", ["triathlon"] = "multisport", ["swimbikerun"] = "multisport",
  };

  // FIT sports; a sub-sport refines some of them (FitSubSports).
  private static readonly Dictionary<long, string> FitSports = new()
  {
    [1] = "running", [2] = "cycling", [3] = "multisport", [4] = "cross training", [5] = "swimming", [6] = "team sports", [7] = "team sports",
    [8] = "racket sports", [9] = "team sports", [10] = "strength", [11] = "walking", [12] = "cross-country skiing", [13] = "downhill skiing",
    [14] = "snowboarding", [15] = "rowing", [16] = "hiking", [17] = "hiking", [18] = "multisport", [19] = "paddling", [21] = "e-biking",
    [25] = "golf", [30] = "skating", [31] = "climbing", [32] = "sailing", [33] = "skating", [35] = "snowshoeing", [37] = "paddling",
    [38] = "surfing", [41] = "paddling", [42] = "paddling", [43] = "surfing", [44] = "surfing", [47] = "martial arts",
    [48] = "stair climbing", [49] = "team sports", [62] = "interval training", [64] = "racket sports", [69] = "golf", [71] = "team sports",
    [72] = "team sports", [73] = "team sports", [74] = "team sports", [75] = "team sports", [80] = "martial arts", [83] = "dance",
    [84] = "cross training",
  };

  private static readonly Dictionary<long, string> FitSubSports = new()
  {
    [1] = "treadmill", [3] = "trail running", [5] = "indoor cycling", [6] = "indoor cycling", [8] = "mountain biking", [9] = "mountain biking",
    [14] = "indoor rowing", [15] = "elliptical", [16] = "stair climbing", [18] = "open water swimming", [19] = "yoga", [20] = "strength",
    [26] = "cross training", [28] = "e-biking", [37] = "ski touring", [38] = "downhill skiing", [43] = "yoga", [44] = "pilates",
    [45] = "treadmill", [47] = "e-biking", [68] = "climbing", [69] = "climbing", [70] = "interval training", [73] = "interval training",
    [74] = "interval training", [75] = "interval training",
  };

  // Free text: tried in order against the texts joined with spaces in lower case; the first that matches wins.
  private static readonly (Regex Pattern, string Sport)[] Patterns =
  [
      (Pattern("treadmill|indoor.?run"), "treadmill"),
      (Pattern("trail.?run"), "trail running"),
      (Pattern(@"\brun|run\b|running|jog"), "running"),
      (Pattern("mountain.?bik|mtb"), "mountain biking"),
      (Pattern(@"e.?bike\b|\bebik"), "e-biking"),
      (Pattern("indoor.?cycl|spinning|virtual.?ride|indoor.?bik"), "indoor cycling"),
      (Pattern(@"cycl|bik|\bride|ride\b"), "cycling"),
      (Pattern("cross.?country|xc.?ski|nordic"), "cross-country skiing"),
      (Pattern("backcountry|ski.?tour|randon"), "ski touring"),
      (Pattern("snowboard"), "snowboarding"),
      (Pattern("alpine|downhill|slalom"), "downhill skiing"),
      (Pattern("snowshoe"), "snowshoeing"),
      (Pattern("ski"), "skiing"),
      (Pattern("hik|mountaineer|trek"), "hiking"),
      (Pattern("walk"), "walking"),
      (Pattern("open.?water"), "open water swimming"),
      (Pattern("swim"), "swimming"),
      (Pattern(@"indoor.?row|row.?machine|ergometer|\berg\b"), "indoor rowing"),
      (Pattern(@"\brow"), "rowing"),
      (Pattern(@"kayak|paddl|canoe|\bsup\b|stand.?up"), "paddling"),
      (Pattern("surf|kite"), "surfing"),
      (Pattern("sail"), "sailing"),
      (Pattern("elliptic|cross.?trainer"), "elliptical"),
      (Pattern("stair|step.?mill"), "stair climbing"),
      (Pattern("interval|hiit|tabata"), "interval training"),
      (Pattern("strength|weight|gym|crossfit|training|lift"), "strength"),
      (Pattern("yoga|stretch"), "yoga"),
      (Pattern("pilates|barre"), "pilates"),
      (Pattern("danc|zumba"), "dance"),
      (Pattern("climb|boulder"), "climbing"),
      (Pattern("golf"), "golf"),
      (Pattern("skat"), "skating"),
      (Pattern("tennis|squash|badminton|padel|pickleball|racquet"), "racket sports"),
      (Pattern("football|soccer|basketball|hockey|handball|volleyball|rugby|floorball|bandy"), "team sports"),
      (Pattern("boxing|martial|karate|judo|taekwondo|kickbox"), "martial arts"),
      (Pattern("triathlon|duathlon|multisport"), "multisport"),
  ];

  /// <summary>Every sport, <see cref="Other"/> included.</summary>
  public static IReadOnlyCollection<string> All => Kinds.Keys;

  /// <summary>The family of a sport; empty for <see cref="Other"/> and any unknown sport, which fit every family.</summary>
  public static string FamilyOf(string sport) => Kinds.TryGetValue(sport, out var kind) ? kind.Family : string.Empty;

  /// <summary>How much a sport says: 0 for <see cref="Other"/>, 1 for a sport, 2 for a kind of a sport.</summary>
  public static int SpecificityOf(string sport) => Kinds.TryGetValue(sport, out var kind) ? kind.Specificity : 0;

  /// <summary>Whether two sources of these sports can be one session: the same family, or either sport unknown.</summary>
  public static bool Compatible(string first, string second)
  {
    var a = FamilyOf(first);
    var b = FamilyOf(second);
    return a.Length == 0 || b.Length == 0 || a == b;
  }

  /// <summary>
  /// The sport of an activity type name as the exports write it, in any letter case, with or without spaces,
  /// underscores and a HealthKit prefix; null for a name that is no sport (Other, Workout) or unknown.
  /// </summary>
  public static string? FromName(string? name)
  {
    if (string.IsNullOrWhiteSpace(name))
    {
      return null;
    }

    var key = Letters(name);
    const string HealthKitPrefix = "hkworkoutactivitytype";
    if (key.StartsWith(HealthKitPrefix, StringComparison.Ordinal))
    {
      key = key[HealthKitPrefix.Length..];
    }

    return Names.GetValueOrDefault(key);
  }

  /// <summary>The sport of a FIT sport and sub-sport: the sub-sport when it says more, else the sport.</summary>
  public static string? FromFit(long? sport, long? subSport)
  {
    var main = sport is { } value ? FitSports.GetValueOrDefault(value) : null;
    var sub = subSport is { } refined ? FitSubSports.GetValueOrDefault(refined) : null;
    // A snowboarder's sub-sport (resort, backcountry) says where they rode, not that they skied.
    if (sub is null || main == "snowboarding")
    {
      return main;
    }

    // A sub-sport of another family than its sport (a treadmill under walking) only refines within the family.
    return main is null || Compatible(main, sub) || sport is 4 or 10 or 0 ? sub : main;
  }

  /// <summary>
  /// A sport that says whether it was done indoors: running indoors is the treadmill, cycling indoors indoor
  /// cycling, rowing indoors indoor rowing, and swimming in open water open water swimming.
  /// </summary>
  public static string WithPlace(string sport, bool? indoor, bool openWater = false) => sport switch
  {
    "running" when indoor == true => "treadmill",
    "cycling" when indoor == true => "indoor cycling",
    "rowing" when indoor == true => "indoor rowing",
    "swimming" when openWater => "open water swimming",
    _ => sport,
  };

  /// <summary>
  /// The sport of free texts (a workout's own name, a file name) joined with spaces in lower case: the first pattern
  /// that matches anywhere wins, in the listed order; no match is <see cref="Other"/>.
  /// </summary>
  public static string FromText(params string?[] texts)
  {
    var joined = string.Join(' ', texts.Where(text => !string.IsNullOrEmpty(text))).ToLowerInvariant();
    foreach (var (pattern, sport) in Patterns)
    {
      if (pattern.IsMatch(joined))
      {
        return sport;
      }
    }

    return Other;
  }

  /// <summary>
  /// The activity type an app wrote into a file name, where the file itself states none: tapiriik's
  /// <c>&lt;date&gt;_&lt;time&gt;_&lt;name&gt;_&lt;Type&gt;</c>, SportsTrackLive's
  /// <c>track&lt;date&gt;-&lt;Sport&gt;[-&lt;name&gt;]-&lt;number&gt;</c> and HealthFit's
  /// <c>&lt;date&gt;-&lt;time&gt;-&lt;Activity&gt;-&lt;device&gt;</c>. Null when the name follows none of them or
  /// names no sport.
  /// </summary>
  public static string? FromFileName(string fileStem)
  {
    ArgumentNullException.ThrowIfNull(fileStem);
    var tapiriik = TapiriikName.Match(fileStem);
    if (tapiriik.Success)
    {
      return FromName(tapiriik.Groups[1].Value);
    }

    var trackLive = TrackLiveName.Match(fileStem);
    if (trackLive.Success)
    {
      return FromName(trackLive.Groups[1].Value);
    }

    var healthFit = HealthFitName.Match(fileStem);
    return healthFit.Success ? FromName(healthFit.Groups[1].Value) ?? FromFileWords(healthFit.Groups[1].Value) : null;
  }

  private static readonly Regex TapiriikName = new(@"^\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}_.*_([A-Za-z]+)$", RegexOptions.CultureInvariant);
  private static readonly Regex TrackLiveName = new(@"^track\d{4}-\d{2}-\d{2}-([A-Za-z]+)(?:-.*)?-\d+$", RegexOptions.CultureInvariant);
  private static readonly Regex HealthFitName = new(@"^\d{4}-\d{2}-\d{2}-\d{6}-([^-]+)-", RegexOptions.CultureInvariant);

  // HealthFit's activity words are HealthKit's, with a few of its own ("Indoor Running", "Open Water Swim").
  private static string? FromFileWords(string words) => FromText(words) is var sport && sport != Other ? sport : null;

  private static string Letters(string text)
  {
    var letters = new StringBuilder(text.Length);
    foreach (var character in text)
    {
      if (char.IsAsciiLetter(character))
      {
        letters.Append(char.ToLowerInvariant(character));
      }
    }

    return letters.ToString();
  }

  private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant);
}
