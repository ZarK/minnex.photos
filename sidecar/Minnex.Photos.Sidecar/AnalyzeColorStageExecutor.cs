using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Analyses the colour of each minnex item from the small tier of the revision it shows, never from
/// the original: palette, dominant colour and names, tone measures and tile colour, and the palette
/// colours a colour match looks for. A profile that already describes the same tier with the same
/// algorithm version is kept. An item without a small tier is blocked and loses a profile it had.
/// </summary>
public sealed class AnalyzeColorStageExecutor : ItemStageExecutor
{
  public const string MissingThumbnailReason = "Missing thumbnail";
  public const string MissingMinnexItemReason = "Missing minnex item";

  public static readonly StageId AnalyzeColorStageId = CaptureStageContracts.AnalyzeColorStageId;
  public static readonly FieldName ColorProfileField = CaptureStageContracts.ColorProfileField;

  /// <summary>The filter dimensions whose values a colour profile decides.</summary>
  public static readonly IReadOnlyList<string> Dimensions = new[] { "color", "hue", "tone" };

  private readonly string databasePath;
  private readonly Func<DateTimeOffset> clock;
  private readonly ILibraryChangeSink? changeSink;

  /// <param name="changeSink">Receives the minnex item whose colour changed, after the commit that stored it.</param>
  internal AnalyzeColorStageExecutor(string databasePath, ILibraryChangeSink? changeSink = null, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.changeSink = changeSink;
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  public override StageId StageId => AnalyzeColorStageId;

  protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(item);
    cancellationToken.ThrowIfCancellationRequested();
    if (string.IsNullOrWhiteSpace(item.MinnexItemId))
    {
      return new ItemOutcome(Blocked(MissingMinnexItemReason));
    }

    SmallTier? tier;
    string? minnexItemId;
    StoredVersion? stored;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      minnexItemId = MinnexItems.ResolveId(connection, item.MinnexItemId);
      if (minnexItemId is null)
      {
        return new ItemOutcome(Blocked(MissingMinnexItemReason));
      }

      (tier, stored) = ReadTierAndProfile(connection, minnexItemId);
    }

    if (tier is null)
    {
      // The profile always describes the current small tier; without one the item has none.
      return stored is null
          ? new ItemOutcome(Blocked(MissingThumbnailReason))
          : new ItemOutcome(Blocked(MissingThumbnailReason), command => ColorProfileStore.Delete(command, minnexItemId), () => Publish(minnexItemId));
    }

    if (stored is { } current && current.AlgorithmVersion == ColorAnalysis.AlgorithmVersion && current.RevisionId == tier.RevisionId && current.Sha256 == tier.ContentSha256)
    {
      return new ItemOutcome(Completed(minnexItemId, tier));
    }

    var pixels = ColorThumbnailPixels.Read(tier.FilePath);
    var profile = ColorAnalysis.Analyze(pixels.Rgb, pixels.Width, pixels.Height, ColorAnalysis.SeedOf(minnexItemId)) with
    {
      SourceArtifactId = tier.ArtifactId,
      SourceSha256 = tier.ContentSha256,
    };
    var analyzedAt = SourceFolders.FormatTimestamp(clock());
    return new ItemOutcome(
        Completed(minnexItemId, tier),
        command =>
        {
          // A merge that retired the minnex item since the lane read it took its profile along;
          // the surviving minnex item keeps its own.
          if (MinnexItemExists(command, minnexItemId))
          {
            ColorProfileStore.Upsert(command, minnexItemId, tier.RevisionId, tier.ArtifactId, tier.ContentSha256, profile, analyzedAt);
          }
        },
        () => Publish(minnexItemId));
  }

  private static bool MinnexItemExists(Microsoft.Data.Sqlite.SqliteCommand command, string minnexItemId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM minnex_items WHERE id = $id);";
    command.Parameters.AddWithValue("$id", minnexItemId);
    var exists = Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
    command.Parameters.Clear();
    return exists;
  }

  private void Publish(string minnexItemId) =>
      changeSink?.Publish(new LibraryChange(new[] { minnexItemId }, LibraryChangeCause.Import, Dimensions));

  /// <summary>The small tier of the revision a minnex item shows, and the versions of its stored profile.</summary>
  private static (SmallTier? Tier, StoredVersion? Stored) ReadTierAndProfile(Microsoft.Data.Sqlite.SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT t.id, t.revision_id, t.file_path, t.content_sha256, p.algorithm_version, p.source_revision_id, p.source_sha256
        FROM minnex_items AS m
        LEFT JOIN thumbnail_artifacts AS t ON t.revision_id = m.shown_revision_id AND t.size_tier = $small
        LEFT JOIN color_profiles AS p ON p.minnex_item_id = m.id
        WHERE m.id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    command.Parameters.AddWithValue("$small", ThumbnailTiers.Small);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return (null, null);
    }

    var tier = reader.IsDBNull(0)
        ? null
        : new SmallTier(reader.GetString(0), reader.GetString(1), LibraryFiles.FullPath(LibraryFiles.Folder(connection), reader.GetString(2)), reader.IsDBNull(3) ? null : reader.GetString(3));
    var stored = reader.IsDBNull(4)
        ? (StoredVersion?)null
        : new StoredVersion(reader.GetInt32(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6));
    return (tier, stored);
  }

  private static StageExecutionResult Completed(string minnexItemId, SmallTier tier) => new(
      Success: true,
      OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [ColorProfileField.Value] = tier.ArtifactId,
      },
      MinnexItemId: minnexItemId);

  private static StageExecutionResult Blocked(string reason) => new(Success: false, BlockedReason: reason);

  private sealed record SmallTier(string ArtifactId, string RevisionId, string FilePath, string? ContentSha256);

  private readonly record struct StoredVersion(int AlgorithmVersion, string RevisionId, string? Sha256);
}
