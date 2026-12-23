using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// One part of the minnex item detail read (<c>minnexItems.get</c> with <c>include=</c>), written by
/// the feature that owns the data, for example <c>ai</c>, <c>faces</c>, <c>weather</c> or
/// <c>similar</c>. The detail read writes each requested part as a property named
/// <see cref="Include"/>; a part with nothing to say writes its missing state, never nothing.
/// </summary>
internal interface IMinnexItemDetailPart
{
  /// <summary>The include name and the property name of the part in the detail response.</summary>
  string Include { get; }

  /// <summary>Writes the part's value (an object or array) for one minnex item.</summary>
  void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken);
}
