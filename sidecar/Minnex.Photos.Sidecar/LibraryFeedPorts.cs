// What the library feed and the library queries read from the features that own the data. Each
// feature implements the interface for its own tables and registers it once; a library without the
// feature has no such values, which the queries answer as missing (no colour yet, not assessed, no
// stack, no picture search).

using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Feeds one feature's part of the library list row: the per-item values that the grid index, the
/// tile window and the maps read for every minnex item of a result. The feed calls every registered
/// source for the items it refreshes, after its own values, so a source's values take precedence.
/// </summary>
internal interface ILibraryRowSource
{
  /// <summary>
  /// Sets this source's values of <paramref name="items"/> in the batch, reading its own tables
  /// through <paramref name="connection"/>. An item the source has no value for is cleared, so a
  /// value that went away leaves the row too.
  /// </summary>
  void Fill(LibraryRowBatch rows, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken);
}

/// <summary>The stored image embeddings a picture search scans (search.photos, search.like).</summary>
internal interface IImageEmbeddingSource
{
  /// <summary>
  /// Reads the int8 embeddings of <paramref name="modelId"/>: of every minnex item when
  /// <paramref name="items"/> is null, else of those items. Each embedding goes to
  /// <paramref name="sink"/> with the minnex item's ordinal.
  /// </summary>
  void Read(SqliteConnection connection, string modelId, IReadOnlyList<FacetItem>? items, Action<int, ReadOnlySpan<sbyte>> sink, CancellationToken cancellationToken);
}

/// <summary>Encodes a picture search's words with the text model that belongs to the image embeddings.</summary>
internal interface ISearchTextEncoder
{
  /// <summary>The image model the query vectors match; embeddings of any other model are not searched.</summary>
  string ModelId { get; }

  double LogitScale { get; }

  double LogitBias { get; }

  /// <summary>Why the text model cannot run in this process, or null when it can.</summary>
  string? Unavailable => null;

  /// <summary>The unit vector of a search query, embedded at interactive priority.</summary>
  Task<float[]> EmbedQueryAsync(string query, CancellationToken cancellationToken);
}

/// <summary>A colour close to a minnex item's palette, for a colour match (search.color).</summary>
/// <param name="Distance">The CIEDE2000 difference of the closest matching palette colour.</param>
internal readonly record struct ColorMatch(int Ordinal, float Distance);

/// <summary>Finds the minnex items whose palette holds a colour close to a Lab colour.</summary>
internal interface IColorMatcher
{
  IReadOnlyList<ColorMatch> Match(SqliteConnection connection, double lightness, double a, double b, CancellationToken cancellationToken);
}

/// <summary>What the representatives query reads about one candidate. A missing value is null.</summary>
internal struct RepresentativeInput
{
  public double? PickScore;
  public long? NearDuplicateGroup;
  public bool? Assessed;
}

/// <summary>
/// Fills the pick score, the near-duplicate group or the assessment of candidates for
/// library.representatives. Several sources can fill different values of the same candidates.
/// </summary>
internal interface IRepresentativeSource
{
  void Fill(SqliteConnection connection, IReadOnlyList<FacetItem> items, Span<RepresentativeInput> inputs, CancellationToken cancellationToken);
}

/// <summary>
/// One feature's part of each tile in the tile window (library.tiles), for example the people or the
/// place name of a tile. The window writes each part as a property named <see cref="Name"/>.
/// </summary>
internal interface ILibraryTilePart
{
  string Name { get; }

  /// <summary>The part's value for each minnex item, in the order given; null when it has none.</summary>
  IReadOnlyList<JsonNode?> Read(SqliteConnection connection, IReadOnlyList<string> minnexItemIds, CancellationToken cancellationToken);
}
