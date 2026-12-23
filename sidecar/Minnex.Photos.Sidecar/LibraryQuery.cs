// The view query that every library surface asks (library.query): the selections per dimension,
// the scope, an optional search, the level stacks fold at, the grouping and the sort, and whether veiled
// minnex items may show. The result is the minnex items in display order, folded into tiles, with the
// section boundaries of the grouping and, on request, cascading counts per dimension.

namespace Minnex.Photos.Sidecar;

/// <summary>A node of a dimension, by dimension key and node id.</summary>
internal readonly record struct FacetNodeRef(string Dimension, string NodeId);

/// <summary>What narrows the library before any filter applies.</summary>
internal sealed record LibraryScope
{
  public static LibraryScope Library { get; } = new();

  /// <summary>
  /// Nodes every result item must be in, for example ("person", "person:&lt;id&gt;") on a person's
  /// page. A hidden node given here is that node's own page, which lifts its veil.
  /// </summary>
  public IReadOnlyList<FacetNodeRef> Nodes { get; init; } = Array.Empty<FacetNodeRef>();

  /// <summary>Sets every result item must be in: a fixed album's minnex items, chosen minnex items, a colour match.</summary>
  public IReadOnlyList<OrdinalBitmap> Sets { get; init; } = Array.Empty<OrdinalBitmap>();
}

/// <summary>How a search's scores fall into match tiers.</summary>
internal enum MatchTierKind
{
  /// <summary>Tiers at fixed score levels: the best tier at or above <see cref="MatchTierRule.Best"/>, the good tier at or above <see cref="MatchTierRule.Good"/>.</summary>
  Absolute,

  /// <summary>Tiers by distance below the best score in the result: within <see cref="MatchTierRule.Best"/>, within <see cref="MatchTierRule.Good"/>.</summary>
  BelowBest,
}

/// <summary>The rule that puts search matches into Best matches, Good matches and Also possible.</summary>
internal sealed record MatchTierRule(MatchTierKind Kind, float Best, float Good)
{
  /// <summary>Words describing the picture: calibrated probabilities.</summary>
  public static MatchTierRule PictureWords { get; } = new(MatchTierKind.Absolute, 0.1f, 0.02f);

  /// <summary>Words written in the photo: 1 for a whole word, 0.6 for part of a word.</summary>
  public static MatchTierRule TextInPhotos { get; } = new(MatchTierKind.Absolute, 0.9f, 0.5f);

  /// <summary>"More like this" from a photo.</summary>
  public static MatchTierRule LooksLike { get; } = new(MatchTierKind.BelowBest, 0.08f, 0.15f);

  /// <summary>Any search without calibrated scores.</summary>
  public static MatchTierRule Uncalibrated { get; } = new(MatchTierKind.BelowBest, 0.02f, 0.045f);

  /// <summary>The tier of a score: 0 best, 1 good, 2 also possible.</summary>
  public int TierOf(float score, float bestScore) => Kind == MatchTierKind.Absolute
      ? score >= Best ? 0 : score >= Good ? 1 : 2
      : score >= bestScore - Best ? 0 : score >= bestScore - Good ? 1 : 2;
}

/// <summary>A search result: the matching minnex items with their scores. It narrows the scope and ranks the match grouping.</summary>
internal sealed record LibrarySearch
{
  public LibrarySearch(IReadOnlyList<int> ordinals, IReadOnlyList<float> scores, MatchTierRule tiers)
  {
    if (ordinals.Count != scores.Count)
    {
      throw new ArgumentException("A search needs one score per minnex item.", nameof(scores));
    }

    Ordinals = ordinals;
    Scores = scores;
    Tiers = tiers;
  }

  public IReadOnlyList<int> Ordinals { get; }

  public IReadOnlyList<float> Scores { get; }

  public MatchTierRule Tiers { get; }
}

internal enum LibraryGrouping
{
  /// <summary>By capture date, with year, month and day sections; undated items last in "No date".</summary>
  Date,

  /// <summary>By search match tier, best score first inside each tier.</summary>
  Match,

  /// <summary>
  /// By the values minnex items hold in one dimension (<see cref="LibraryQuery.GroupDimension"/>):
  /// place, person, event, folder or source. An item shows once in each group it holds; the items
  /// without a value form the last group.
  /// </summary>
  Dimension,

  /// <summary>No dimension grouping: the result in the order of its file sort, with calibrated attribute chapters.</summary>
  None,
}

/// <summary>Flat attribute sorts that order the whole filtered result with calibrated chapter sections.</summary>
internal enum FileSort
{
  FileSize,
  PixelSize,
  FileType,
  VideoLength,
  Camera,
  FileDate,
  FileCopies,
  FolderPath,
  FileName,
  DateAdded,
  AspectRatio,
}

/// <summary>Explicit sort direction when a query overrides a sort's natural direction.</summary>
internal enum SortDirection
{
  Ascending,
  Descending,
}

internal enum LibrarySort
{
  /// <summary>Newest first; under a dimension grouping, groups by their newest minnex item.</summary>
  Newest,

  /// <summary>Oldest first; under a dimension grouping, groups by their oldest minnex item.</summary>
  Oldest,

  /// <summary>Groups with the most minnex items first. The date grouping sorts newest first.</summary>
  Count,

  /// <summary>Groups by name. The date grouping sorts newest first.</summary>
  Name,
}

/// <summary>The view query of a library surface.</summary>
internal sealed record LibraryQuery
{
  public static LibraryQuery Library { get; } = new();

  public IReadOnlyDictionary<string, FacetSelection> Selections { get; init; } = new Dictionary<string, FacetSelection>(StringComparer.Ordinal);

  public LibraryScope Scope { get; init; } = LibraryScope.Library;

  public LibrarySearch? Search { get; init; }

  /// <summary>The level whose stacks fold into one tile at the place of their first member: every photo on its own, bursts, or a level above them.</summary>
  public StackLevel Stacks { get; init; } = StackLevel.Bursts;

  public LibraryGrouping GroupBy { get; init; } = LibraryGrouping.Date;

  /// <summary>The dimension of <see cref="LibraryGrouping.Dimension"/>, for example "place" or "person".</summary>
  public string? GroupDimension { get; init; }

  public LibrarySort Sort { get; init; } = LibrarySort.Newest;

  /// <summary>The flat attribute sort when <see cref="GroupBy"/> is <see cref="LibraryGrouping.None"/>; null otherwise.</summary>
  public FileSort? FileSort { get; init; }

  /// <summary>Explicit sort direction; null uses the chosen sort's natural direction.</summary>
  public SortDirection? SortDirection { get; init; }

  /// <summary>Whether veiled minnex items (hidden, flagged while flagged items are hidden, showing a hidden person) may show.</summary>
  public bool IncludeVeiled { get; init; }

  /// <summary>The dimensions whose default exclusions do not apply. An export lifts the Sensitive default and applies its own options.</summary>
  public IReadOnlySet<string> LiftedDefaults { get; init; } = new HashSet<string>(StringComparer.Ordinal);

  public LibraryQuery WithSelection(string dimension, FacetSelection selection)
  {
    var selections = new Dictionary<string, FacetSelection>(Selections, StringComparer.Ordinal) { [dimension] = selection };
    return this with { Selections = selections };
  }
}

/// <summary>Which counts of a dimension to compute.</summary>
/// <param name="Levels">Nodes whose children are counted, with the node itself; the top level when empty.</param>
/// <param name="Nodes">More nodes to count, for example the chosen values and their paths.</param>
internal sealed record FacetCountRequest(string Dimension, IReadOnlyList<string>? Levels = null, IReadOnlyList<string>? Nodes = null);

/// <summary>Cascading counts of one dimension: every count is of minnex items that pass every other dimension.</summary>
/// <param name="Total">The minnex items that pass every other dimension: the count of the top level.</param>
internal sealed record FacetDimensionCounts(string Dimension, int Total, IReadOnlyDictionary<string, int> Nodes);

internal enum LibrarySectionLevel
{
  Year,
  Month,
  Day,
  Tier,
  Group,
}

/// <summary>A run of tiles that belong together: a year, a month, a day, a match tier or a group.</summary>
/// <param name="Key">
/// "2024", "2024-05", "2024-05-17" or "none" for undated items; "best", "good" or "possible" for
/// tiers; the value id of a group, an attribute chapter key, or "none" for the items without a value.
/// </param>
/// <param name="Label">Optional display label carried directly by attribute sort sections.</param>
internal sealed record LibrarySection(LibrarySectionLevel Level, string Key, int FirstTile, int TileCount, int ItemCount, string? Label = null);

/// <summary>A value suggested for typed text, with its cascading count.</summary>
internal sealed record FacetSuggestion(string Dimension, string NodeId, string Label, int Count, bool Prefix);

/// <summary>The minnex items of a library query in display order, folded into tiles.</summary>
internal sealed class LibraryQueryResult
{
  public LibraryQueryResult(
      long version,
      int itemCount,
      int[] members,
      int[] tileStarts,
      int[] tileCovers,
      float[]? scores,
      IReadOnlyList<LibrarySection> sections,
      DateOnly? firstDate,
      DateOnly? lastDate,
      IReadOnlyDictionary<string, FacetDimensionCounts> counts)
  {
    Version = version;
    ItemCount = itemCount;
    Members = members;
    TileStarts = tileStarts;
    TileCovers = tileCovers;
    Scores = scores;
    Sections = sections;
    FirstDate = firstDate;
    LastDate = lastDate;
    Counts = counts;
  }

  /// <summary>The index version the result was computed from.</summary>
  public long Version { get; }

  /// <summary>Ordinals in display order; the members of one tile are next to each other. A minnex item shows once per group it is in.</summary>
  public int[] Members { get; }

  /// <summary>Where each tile's members start in <see cref="Members"/>, with one more entry for the end.</summary>
  public int[] TileStarts { get; }

  /// <summary>The position of each tile's cover among its members.</summary>
  public int[] TileCovers { get; }

  /// <summary>The search score of each member, when a search is active.</summary>
  public float[]? Scores { get; }

  /// <summary>Sections by level; within a level, in display order.</summary>
  public IReadOnlyList<LibrarySection> Sections { get; }

  /// <summary>The earliest capture date among the dated members, for the counts line.</summary>
  public DateOnly? FirstDate { get; }

  /// <summary>The latest capture date among the dated members.</summary>
  public DateOnly? LastDate { get; }

  public IReadOnlyDictionary<string, FacetDimensionCounts> Counts { get; }

  /// <summary>The number of distinct minnex items in the result, for the counts line.</summary>
  public int ItemCount { get; }

  public int TileCount => TileCovers.Length;

  /// <summary>The ordinal of a tile's cover.</summary>
  public int CoverOf(int tile) => Members[TileStarts[tile] + TileCovers[tile]];

  public int TileSize(int tile) => TileStarts[tile + 1] - TileStarts[tile];
}
