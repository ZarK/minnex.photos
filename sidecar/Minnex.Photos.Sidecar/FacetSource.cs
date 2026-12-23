using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Feeds one feature's filter dimensions into the facet index. The library facet feed calls every
/// registered source: for all minnex items when the index is built, and for the changed items after a
/// stage, a sweep or a user intent write changed their values.
/// </summary>
internal interface IFacetSource
{
  /// <summary>The dimensions this source owns, defined when the index is built.</summary>
  IReadOnlyList<FacetDimensionDefinition> Dimensions { get; }

  /// <summary>
  /// Adds this source's nodes and the leaves of <paramref name="items"/> to the batch. The source
  /// reads its own tables through <paramref name="connection"/> and calls
  /// <see cref="FacetIndexBatch.SetLeaves"/> for every item and every dimension it owns, with an
  /// empty set when an item has no value, so a value that went away leaves the index too.
  /// </summary>
  void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken);
}

/// <summary>A minnex item to refresh in the facet index, with its dense ordinal.</summary>
internal readonly record struct FacetItem(string MinnexItemId, int Ordinal);
