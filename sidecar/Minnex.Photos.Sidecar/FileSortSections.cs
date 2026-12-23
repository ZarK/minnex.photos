// Calibrated chapter sections for all 11 flat file/item attribute sorts.
// Because lead tile ordinals are monotonically ordered with missing values in one contiguous tail,
// exponential galloping plus binary search finds K sections across 1.75M tiles in O(K log(N / K)).

using System.Globalization;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>Minimal tile layout view needed to partition ordered tiles into sections in O(K log(N / K)).</summary>
internal readonly record struct LibraryTiles(int[] Members, int[] Starts, int Count);

/// <summary>Builds human-readable chapter sections for any <see cref="FileSort"/> over folded tiles.</summary>
internal static class FileSortSections
{
  private const long Days60Ticks = 60L * TimeSpan.TicksPerDay;

  private static readonly string[] MonthNames =
  {
    "January", "February", "March", "April", "May", "June",
    "July", "August", "September", "October", "November", "December",
  };

  private static readonly (string Key, string Label)[] FileSizeTiers =
  {
    ("size:0", "Under 50 KB"),
    ("size:50k", "50 – 100 KB"),
    ("size:100k", "100 – 250 KB"),
    ("size:250k", "250 – 500 KB"),
    ("size:500k", "500 KB – 1 MB"),
    ("size:1m", "1 – 2 MB"),
    ("size:2m", "2 – 5 MB"),
    ("size:5m", "5 – 10 MB"),
    ("size:10m", "10 – 25 MB"),
    ("size:25m", "25 – 100 MB"),
    ("size:100m", "100 – 500 MB"),
    ("size:500m", "500 MB – 1 GB"),
    ("size:1g", "1 GB and up"),
  };

  private static readonly (string Key, string Label)[] PixelSizeTiers =
  {
    ("mp:0", "Under 0.3 MP"),
    ("mp:0.3", "0.3 – 1 MP"),
    ("mp:1", "1 – 2 MP"),
    ("mp:2", "2 – 4 MP"),
    ("mp:4", "4 – 8 MP"),
    ("mp:8", "8 – 16 MP"),
    ("mp:16", "16 – 30 MP"),
    ("mp:30", "30 – 60 MP"),
    ("mp:60", "60 MP and up"),
  };

  private static readonly (string Key, string Label)[] VideoLengthTiers =
  {
    ("dur:0", "Under 3 s"),
    ("dur:3s", "3 – 15 s"),
    ("dur:15s", "15 – 60 s"),
    ("dur:1m", "1 – 5 min"),
    ("dur:5m", "5 – 20 min"),
    ("dur:20m", "20 min and up"),
  };

  private static readonly (string Key, string Label)[] AspectRatioTiers =
  {
    ("ar:scroll", "Long scroll"),
    ("ar:tall", "Tall"),
    ("ar:portrait", "Portrait"),
    ("ar:square", "Square"),
    ("ar:landscape", "Landscape"),
    ("ar:wide", "Widescreen"),
    ("ar:pano", "Panorama"),
  };

  private static readonly (string Key, string Label)[] FileCopiesTiers =
  {
    ("copies:1", "1 copy"),
    ("copies:2", "2 copies"),
    ("copies:3", "3 copies"),
    ("copies:4", "4 copies"),
    ("copies:5", "5 – 9 copies"),
    ("copies:10", "10+ copies"),
  };

  private static readonly string[] DigitLabels = { "0", "1", "2", "3", "4", "5", "6", "7", "8", "9" };
  private static readonly string[] Years1900 = Enumerable.Range(1900, 100).Select(y => y.ToString(CultureInfo.InvariantCulture)).ToArray();
  private static readonly string[] Years2000 = Enumerable.Range(2000, 100).Select(y => y.ToString(CultureInfo.InvariantCulture)).ToArray();
  private static readonly string[] LowerLetters = Enumerable.Range(0, 26).Select(i => ((char)('a' + i)).ToString()).ToArray();
  private static readonly string[] UpperLetters = Enumerable.Range(0, 26).Select(i => ((char)('A' + i)).ToString()).ToArray();

  /// <summary>
  /// Partitions <paramref name="tiles"/> into contiguous <see cref="LibrarySectionLevel.Group"/> sections
  /// for <paramref name="sort"/> and <paramref name="direction"/>.
  /// </summary>
  public static IReadOnlyList<LibrarySection> Build(FileSort sort, SortDirection? direction, FileSortColumn column, LibraryTiles tiles)
  {
    _ = direction;
    if (tiles.Count == 0)
    {
      return Array.Empty<LibrarySection>();
    }

    return sort switch
    {
      FileSort.FileSize => BuildNumericTiers(column, tiles, FileSizeBucket, FileSizeTiers, "Unknown size"),
      FileSort.PixelSize => BuildNumericTiers(column, tiles, PixelSizeBucket, PixelSizeTiers, "Unknown resolution"),
      FileSort.VideoLength => BuildNumericTiers(column, tiles, VideoLengthBucket, VideoLengthTiers, "Photos"),
      FileSort.AspectRatio => BuildNumericTiers(column, tiles, AspectRatioBucket, AspectRatioTiers, "Unknown ratio"),
      FileSort.FileCopies => BuildNumericTiers(column, tiles, FileCopiesBucket, FileCopiesTiers, "Unknown copies"),
      FileSort.FileDate => BuildUtcDateSections(column, tiles, useMonths: true, "Unknown file date"),
      FileSort.DateAdded => BuildDateAddedSections(column, tiles),
      FileSort.FileType => BuildFileTypeSections(column, tiles),
      FileSort.Camera => BuildCameraSections(column, tiles),
      FileSort.FolderPath => BuildFolderPathSections(column, tiles),
      FileSort.FileName => BuildFileNameSections(column, tiles),
      _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Unknown file sort."),
    };
  }

  /// <summary>Formats a camera make and model into a clean display label without repeating a leading make.</summary>
  internal static string FormatCameraLabel(string? make, string? model)
  {
    var mk = make?.Trim();
    var md = model?.Trim();
    if (string.IsNullOrEmpty(mk) && string.IsNullOrEmpty(md))
    {
      return "Unknown camera";
    }

    if (string.IsNullOrEmpty(mk))
    {
      return md!;
    }

    if (string.IsNullOrEmpty(md))
    {
      return mk;
    }

    if (md.StartsWith(mk, StringComparison.OrdinalIgnoreCase)
        && (md.Length == mk.Length || !char.IsLetterOrDigit(md[mk.Length])))
    {
      return md;
    }

    return $"{mk} {md}";
  }

  private static IReadOnlyList<LibrarySection> BuildNumericTiers(
      FileSortColumn column,
      LibraryTiles tiles,
      Func<long, int> bucketOf,
      (string Key, string Label)[] tiers,
      string missingLabel)
  {
    var sections = new List<LibrarySection>(tiers.Length + 1);
    var usedKeys = new HashSet<string>(StringComparer.Ordinal);
    var popEnd = FindPopulatedEndNumeric(column, tiles);
    var hasMissingTail = popEnd < tiles.Count;
    var t = 0;
    while (t < popEnd)
    {
      var bucket = bucketOf(column.NumberAt(LeadOrdinal(tiles, t)));
      var end = FindRunEnd(t, popEnd, candidate => bucketOf(column.NumberAt(LeadOrdinal(tiles, candidate))) == bucket);
      var (key, label) = bucket < 0
          ? (hasMissingTail && end < popEnd ? $"none@{t}" : "none", missingLabel)
          : tiers[bucket];
      AddOrCoalesce(sections, usedKeys, key, label, t, end, tiles);
      t = end;
    }

    if (popEnd < tiles.Count)
    {
      AddOrCoalesce(sections, usedKeys, "none", missingLabel, popEnd, tiles.Count, tiles);
    }

    return sections;
  }

  private static IReadOnlyList<LibrarySection> BuildDateAddedSections(FileSortColumn column, LibraryTiles tiles)
  {
    var popEnd = FindPopulatedEndNumeric(column, tiles);
    var useMonths = false;
    if (popEnd > 1)
    {
      var firstTicks = column.NumberAt(LeadOrdinal(tiles, 0));
      var lastTicks = column.NumberAt(LeadOrdinal(tiles, popEnd - 1));
      if (IsValidUtcTicks(firstTicks) && IsValidUtcTicks(lastTicks))
      {
        useMonths = Math.Abs(firstTicks - lastTicks) > Days60Ticks;
      }
      else
      {
        useMonths = true;
      }
    }

    return BuildUtcDateSections(column, tiles, useMonths, "Unknown date added", popEnd);
  }

  private static IReadOnlyList<LibrarySection> BuildUtcDateSections(
      FileSortColumn column,
      LibraryTiles tiles,
      bool useMonths,
      string missingLabel,
      int? knownPopEnd = null)
  {
    var sections = new List<LibrarySection>();
    var usedKeys = new HashSet<string>(StringComparer.Ordinal);
    var popEnd = knownPopEnd ?? FindPopulatedEndNumeric(column, tiles);
    var hasMissingTail = popEnd < tiles.Count;
    var t = 0;
    while (t < popEnd)
    {
      var ticks = column.NumberAt(LeadOrdinal(tiles, t));
      var bucket = DateBucketOf(ticks, useMonths);
      var end = FindRunEnd(t, popEnd, candidate => DateBucketOf(column.NumberAt(LeadOrdinal(tiles, candidate)), useMonths) == bucket);
      if (bucket < 0)
      {
        var unknownKey = hasMissingTail && end < popEnd ? $"none@{t}" : "none";
        AddOrCoalesce(sections, usedKeys, unknownKey, missingLabel, t, end, tiles);
      }
      else if (useMonths)
      {
        var year = bucket / 12;
        var month = (bucket % 12) + 1;
        var key = $"{year:D4}-{month:D2}";
        var label = $"{MonthNames[month - 1]} {year}";
        AddOrCoalesce(sections, usedKeys, key, label, t, end, tiles);
      }
      else
      {
        var day = DateOnly.FromDayNumber(bucket);
        var key = $"day:{day.Year:D4}-{day.Month:D2}-{day.Day:D2}";
        var label = $"{day.Day} {MonthNames[day.Month - 1]} {day.Year}";
        AddOrCoalesce(sections, usedKeys, key, label, t, end, tiles);
      }

      t = end;
    }

    if (popEnd < tiles.Count)
    {
      AddOrCoalesce(sections, usedKeys, "none", missingLabel, popEnd, tiles.Count, tiles);
    }

    return sections;
  }

  private static IReadOnlyList<LibrarySection> BuildFileTypeSections(FileSortColumn column, LibraryTiles tiles)
  {
    var sections = new List<LibrarySection>();
    var usedKeys = new HashSet<string>(StringComparer.Ordinal);
    var popEnd = FindPopulatedEndText(column, tiles);
    var t = 0;
    while (t < popEnd)
    {
      var format = column.TextAt(LeadOrdinal(tiles, t))!;
      var end = FindRunEnd(t, popEnd, candidate =>
      {
        var other = column.TextAt(LeadOrdinal(tiles, candidate))!;
        return ReferenceEquals(format, other) || StringComparer.InvariantCulture.Compare(format, other) == 0;
      });
      AddOrCoalesce(sections, usedKeys, $"type:{format}", format, t, end, tiles);
      t = end;
    }

    if (popEnd < tiles.Count)
    {
      AddOrCoalesce(sections, usedKeys, "none", "Unknown format", popEnd, tiles.Count, tiles);
    }

    return sections;
  }

  private static IReadOnlyList<LibrarySection> BuildCameraSections(FileSortColumn column, LibraryTiles tiles)
  {
    var sections = new List<LibrarySection>();
    var usedKeys = new HashSet<string>(StringComparer.Ordinal);
    var popEnd = FindPopulatedEndCamera(column, tiles);
    var t = 0;
    while (t < popEnd)
    {
      var (make, model) = column.CameraAt(LeadOrdinal(tiles, t));
      var end = FindRunEnd(t, popEnd, candidate =>
      {
        var (otherMake, otherModel) = column.CameraAt(LeadOrdinal(tiles, candidate));
        return (ReferenceEquals(make, otherMake) && ReferenceEquals(model, otherModel))
            || FileSorts.CompareCamera(make, model, otherMake, otherModel) == 0;
      });
      var label = FormatCameraLabel(make, model);
      var key = label == "Unknown camera" ? "none" : $"camera:{label}";
      AddOrCoalesce(sections, usedKeys, key, label, t, end, tiles);
      t = end;
    }

    if (popEnd < tiles.Count)
    {
      AddOrCoalesce(sections, usedKeys, "none", "Unknown camera", popEnd, tiles.Count, tiles);
    }

    return sections;
  }

  private static IReadOnlyList<LibrarySection> BuildFolderPathSections(FileSortColumn column, LibraryTiles tiles)
  {
    var sections = new List<LibrarySection>();
    var usedKeys = new HashSet<string>(StringComparer.Ordinal);
    var popEnd = FindPopulatedEndText(column, tiles);
    var t = 0;
    while (t < popEnd)
    {
      var folder = column.TextAt(LeadOrdinal(tiles, t))!;
      var end = FindRunEnd(t, popEnd, candidate =>
      {
        var other = column.TextAt(LeadOrdinal(tiles, candidate))!;
        return ReferenceEquals(folder, other) || FileSorts.CompareFolderPath(folder, other) == 0;
      });
      var key = folder.Length == 0 ? "folder:/" : $"folder:{folder}";
      var label = folder.Length == 0 ? "Top folder" : folder;
      AddOrCoalesce(sections, usedKeys, key, label, t, end, tiles);
      t = end;
    }

    if (popEnd < tiles.Count)
    {
      AddOrCoalesce(sections, usedKeys, "none", "No folder", popEnd, tiles.Count, tiles);
    }

    return sections;
  }

  private static IReadOnlyList<LibrarySection> BuildFileNameSections(FileSortColumn column, LibraryTiles tiles)
  {
    var sections = new List<LibrarySection>();
    var usedKeys = new HashSet<string>(StringComparer.Ordinal);
    var popEnd = FindPopulatedEndText(column, tiles);
    var t = 0;
    while (t < popEnd)
    {
      var firstName = column.TextAt(LeadOrdinal(tiles, t))!;
      var (runKey, label) = ClassifyFileName(firstName);
      var end = FindRunEnd(t, popEnd, candidate => ClassifyFileName(column.TextAt(LeadOrdinal(tiles, candidate))!).RunKey == runKey);
      AddOrCoalesce(sections, usedKeys, $"fn:{label}", label, t, end, tiles);
      t = end;
    }

    if (popEnd < tiles.Count)
    {
      AddOrCoalesce(sections, usedKeys, "none", "Unnamed", popEnd, tiles.Count, tiles);
    }

    return sections;
  }

  /// <summary>
  /// Maps a non-empty filename to a strictly contiguous <see cref="StringComparer.InvariantCulture"/> run key
  /// and display label so exponential gallop + binary search never bridges across 4-digit year bands (1900–2099)
  /// or splits accented Latin letters away from their base A–Z section.
  /// </summary>
  internal static (string RunKey, string Label) ClassifyFileName(string name)
  {
    if (name.Length == 0)
    {
      return ("#<", "#");
    }

    var cmp = StringComparer.InvariantCulture;
    if (cmp.Compare(name, "0") < 0)
    {
      return ("#<", "#");
    }

    // Digits 0..9, splitting 1 around 1900..1999 and 2 around 2000..2099 via exact InvariantCulture bounds.
    if (cmp.Compare(name, "a") < 0)
    {
      if (cmp.Compare(name, "1") < 0)
      {
        return ("0", DigitLabels[0]);
      }

      if (cmp.Compare(name, "2") < 0)
      {
        if (cmp.Compare(name, "1900") < 0)
        {
          return ("1<", DigitLabels[1]);
        }

        if (cmp.Compare(name, "19a") >= 0)
        {
          return ("1>", DigitLabels[1]);
        }

        var year19 = FindBand(name, Years1900, cmp);
        return (year19, year19);
      }

      if (cmp.Compare(name, "3") < 0)
      {
        if (cmp.Compare(name, "2000") < 0)
        {
          return ("2<", DigitLabels[2]);
        }

        if (cmp.Compare(name, "20a") >= 0)
        {
          return ("2>", DigitLabels[2]);
        }

        var year20 = FindBand(name, Years2000, cmp);
        return (year20, year20);
      }

      for (var d = 3; d <= 8; d++)
      {
        if (cmp.Compare(name, DigitLabels[d + 1]) < 0)
        {
          return (DigitLabels[d], DigitLabels[d]);
        }
      }

      return (DigitLabels[9], DigitLabels[9]);
    }

    // Latin A..Y via exact InvariantCulture interval bounds (keeps Å, Æ, Ø, É inside their sorted letter run).
    if (cmp.Compare(name, "z") < 0)
    {
      var lo = 0;
      var hi = 24;
      while (lo < hi)
      {
        var mid = (lo + hi + 1) >> 1;
        if (cmp.Compare(name, LowerLetters[mid]) >= 0)
        {
          lo = mid;
        }
        else
        {
          hi = mid - 1;
        }
      }

      return (UpperLetters[lo], UpperLetters[lo]);
    }

    // Z (including accented Z variants like Ž/Ź/Ż) vs non-Latin Unicode letters (Greek, Cyrillic, CJK, etc.).
    var first = name[0];
    if (first is 'z' or 'Z')
    {
      return ("Z", "Z");
    }

    if (char.IsLetter(first))
    {
      var decomposed = first.ToString().Normalize(NormalizationForm.FormD);
      if (decomposed.Length > 0 && (decomposed[0] is 'z' or 'Z'))
      {
        return ("Z", "Z");
      }

      var upper = char.ToUpperInvariant(first).ToString();
      return (upper, upper);
    }

    return ("#>", "#");
  }

  private static string FindBand(string name, string[] bounds, StringComparer cmp)
  {
    var lo = 0;
    var hi = bounds.Length - 1;
    while (lo < hi)
    {
      var mid = (lo + hi + 1) >> 1;
      if (cmp.Compare(name, bounds[mid]) >= 0)
      {
        lo = mid;
      }
      else
      {
        hi = mid - 1;
      }
    }

    return bounds[lo];
  }

  private static int FileSizeBucket(long bytes) => bytes switch
  {
    <= 0 => -1,
    < 50_000L => 0,
    < 100_000L => 1,
    < 250_000L => 2,
    < 500_000L => 3,
    < 1_000_000L => 4,
    < 2_000_000L => 5,
    < 5_000_000L => 6,
    < 10_000_000L => 7,
    < 25_000_000L => 8,
    < 100_000_000L => 9,
    < 500_000_000L => 10,
    < 1_000_000_000L => 11,
    _ => 12,
  };

  private static int PixelSizeBucket(long pixels) => pixels switch
  {
    <= 0 => -1,
    < 300_000L => 0,
    < 1_000_000L => 1,
    < 2_000_000L => 2,
    < 4_000_000L => 3,
    < 8_000_000L => 4,
    < 16_000_000L => 5,
    < 30_000_000L => 6,
    < 60_000_000L => 7,
    _ => 8,
  };

  private static int VideoLengthBucket(long ms) => ms switch
  {
    < 3_000L => 0,
    < 15_000L => 1,
    < 60_000L => 2,
    < 300_000L => 3,
    < 1_200_000L => 4,
    _ => 5,
  };

  private static int AspectRatioBucket(long ratio) => ratio switch
  {
    < 420_000L => 0,
    < 620_000L => 1,
    < 880_000L => 2,
    < 1_150_000L => 3,
    < 1_600_000L => 4,
    < 2_200_000L => 5,
    _ => 6,
  };

  private static int FileCopiesBucket(long copies) => copies switch
  {
    <= 0 => -1,
    1 => 0,
    2 => 1,
    3 => 2,
    4 => 3,
    <= 9 => 4,
    _ => 5,
  };

  private static bool IsValidUtcTicks(long ticks) => ticks >= 0 && ticks <= DateTime.MaxValue.Ticks;

  private static int DateBucketOf(long ticks, bool useMonths)
  {
    if (!IsValidUtcTicks(ticks))
    {
      return -1;
    }

    if (!useMonths)
    {
      return (int)(ticks / TimeSpan.TicksPerDay);
    }

    var dt = new DateTime(ticks, DateTimeKind.Utc);
    return dt.Year * 12 + (dt.Month - 1);
  }

  private static int LeadOrdinal(in LibraryTiles tiles, int tile) => tiles.Members[tiles.Starts[tile]];

  private static int FindPopulatedEndNumeric(FileSortColumn column, in LibraryTiles tiles)
  {
    var count = tiles.Count;
    if (count == 0 || column.NumberAt(LeadOrdinal(tiles, 0)) == FileSorts.MissingNumber)
    {
      return 0;
    }

    if (column.NumberAt(LeadOrdinal(tiles, count - 1)) != FileSorts.MissingNumber)
    {
      return count;
    }

    var lo = 0;
    var hi = count;
    while (lo + 1 < hi)
    {
      var mid = lo + ((hi - lo) >> 1);
      if (column.NumberAt(LeadOrdinal(tiles, mid)) != FileSorts.MissingNumber)
      {
        lo = mid;
      }
      else
      {
        hi = mid;
      }
    }

    return hi;
  }

  private static int FindPopulatedEndText(FileSortColumn column, in LibraryTiles tiles)
  {
    var count = tiles.Count;
    if (count == 0 || column.TextAt(LeadOrdinal(tiles, 0)) is null)
    {
      return 0;
    }

    if (column.TextAt(LeadOrdinal(tiles, count - 1)) is not null)
    {
      return count;
    }

    var lo = 0;
    var hi = count;
    while (lo + 1 < hi)
    {
      var mid = lo + ((hi - lo) >> 1);
      if (column.TextAt(LeadOrdinal(tiles, mid)) is not null)
      {
        lo = mid;
      }
      else
      {
        hi = mid;
      }
    }

    return hi;
  }

  private static int FindPopulatedEndCamera(FileSortColumn column, in LibraryTiles tiles)
  {
    static bool HasCamera(FileSortColumn col, int ord)
    {
      var (mk, md) = col.CameraAt(ord);
      return mk is not null || md is not null;
    }

    var count = tiles.Count;
    if (count == 0 || !HasCamera(column, LeadOrdinal(tiles, 0)))
    {
      return 0;
    }

    if (HasCamera(column, LeadOrdinal(tiles, count - 1)))
    {
      return count;
    }

    var lo = 0;
    var hi = count;
    while (lo + 1 < hi)
    {
      var mid = lo + ((hi - lo) >> 1);
      if (HasCamera(column, LeadOrdinal(tiles, mid)))
      {
        lo = mid;
      }
      else
      {
        hi = mid;
      }
    }

    return hi;
  }

  private static int FindRunEnd(int start, int limit, Func<int, bool> sameBucket)
  {
    var lo = start;
    var step = 1;
    while (step < limit - lo && sameBucket(lo + step))
    {
      lo += step;
      step = step <= (int.MaxValue >> 1) ? step << 1 : limit - lo;
    }

    var hi = step < limit - lo ? lo + step : limit;
    while (lo + 1 < hi)
    {
      var mid = lo + ((hi - lo) >> 1);
      if (sameBucket(mid))
      {
        lo = mid;
      }
      else
      {
        hi = mid;
      }
    }

    return hi;
  }

  private static void AddOrCoalesce(
      List<LibrarySection> sections,
      HashSet<string> usedKeys,
      string key,
      string label,
      int firstTile,
      int endTile,
      in LibraryTiles tiles)
  {
    var tileCount = endTile - firstTile;
    var itemCount = tiles.Starts[endTile] - tiles.Starts[firstTile];
    if (sections.Count > 0 && string.Equals(sections[^1].Label, label, StringComparison.Ordinal))
    {
      var prev = sections[^1];
      sections[^1] = prev with { TileCount = prev.TileCount + tileCount, ItemCount = prev.ItemCount + itemCount };
      return;
    }

    var uniqueKey = usedKeys.Add(key) ? key : $"{key}@{firstTile}";
    usedKeys.Add(uniqueKey);
    sections.Add(new LibrarySection(LibrarySectionLevel.Group, uniqueKey, firstTile, tileCount, itemCount, label));
  }
}
