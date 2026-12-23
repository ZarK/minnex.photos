using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A minnex item as a pixel stage sees it: the id it has now (a merged id resolves to the minnex item
/// it joined), the revision it shows and one stored tier of that revision.
/// </summary>
internal sealed record ShownTier(
    string MinnexItemId,
    bool Deleted,
    string? RevisionId,
    string SizeTier,
    string? TierPath,
    string? TierSha256);

internal static class ShownTiers
{
  /// <summary>The minnex item and its tier, or none when the id names no minnex item.</summary>
  public static ShownTier? Find(SqliteConnection connection, string minnexItemId, string sizeTier)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var id = MinnexItems.ResolveId(connection, minnexItemId);
    if (id is null)
    {
      return null;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT item.state, item.shown_revision_id, tier.file_path, tier.content_sha256
        FROM minnex_items AS item
        LEFT JOIN thumbnail_artifacts AS tier ON tier.revision_id = item.shown_revision_id AND tier.size_tier = $tier
        WHERE item.id = $id;
        """;
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$tier", sizeTier);
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? new ShownTier(
            id,
            reader.GetString(0) == "deleted",
            reader.IsDBNull(1) ? null : reader.GetString(1),
            sizeTier,
            reader.IsDBNull(2) ? null : LibraryFiles.FullPath(LibraryFiles.Folder(connection), reader.GetString(2)),
            reader.IsDBNull(3) ? null : reader.GetString(3))
        : null;
  }
}

/// <summary>
/// What other features of the library tell the readings about one minnex item: whether faces were
/// found in the revision it shows (the person gate), how many named people are in it and its
/// colour lightness (the pick score and the exposure rows), and whether it is in a near-duplicate
/// group (the look-alike rows). A value a feature has not computed yet is none.
/// </summary>
/// <param name="Faces">The face detection state for the revision the minnex item shows.</param>
/// <param name="Lightness">Mean lightness (L, 0 to 100) from the colour analysis, or none.</param>
/// <param name="InNearDuplicateGroup">Whether the minnex item is in a near-duplicate group; none until similar items were computed for it.</param>
/// <param name="IsFavorite">Whether the user marked the minnex item as a favourite.</param>
/// <param name="FaceExpressionAdjustment">Score adjustment from main face expressions (negative for blinking or unfitted main faces).</param>
internal sealed record AiItemSignal(
    FaceDetectionState Faces,
    int NamedPeople,
    double? Lightness,
    bool? InNearDuplicateGroup,
    bool IsFavorite = false,
    double FaceExpressionAdjustment = 0)
{
  public static AiItemSignal Unknown { get; } = new(FaceDetectionState.NotEnabled, 0, null, null);
}

/// <summary>
/// Reads <see cref="AiItemSignal"/>s. The features that compute faces, people, colour and similar
/// items implement it over their tables; a library without them reads <see cref="AiItemSignals.None"/>.
/// </summary>
internal interface IAiItemSignals
{
  IReadOnlyDictionary<string, AiItemSignal> Read(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyCollection<string> minnexItemIds);
}

internal sealed class AiItemSignals : IAiItemSignals
{
  /// <summary>No other feature: face detection is not enabled, nobody is named, no colour and no similar items.</summary>
  public static AiItemSignals None { get; } = new();

  private AiItemSignals()
  {
  }

  public IReadOnlyDictionary<string, AiItemSignal> Read(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyCollection<string> minnexItemIds) =>
      minnexItemIds.Distinct(StringComparer.Ordinal).ToDictionary(id => id, _ => AiItemSignal.Unknown, StringComparer.Ordinal);
}
