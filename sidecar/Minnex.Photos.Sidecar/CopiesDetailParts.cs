using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The <c>fileCopies</c> part of the minnex item detail read: the minnex item's file copies in the
/// order the photo view lists them, each with its capture role, its own values, the values the
/// minnex item uses from it, and the decisions about it and each other file copy. The copies split
/// off and the counts are in the compare view (<c>minnexItems.fileCopies</c>). A photo in more files than
/// <see cref="Listed"/> lists the first ones, its capture-role files, the files its values were read from and the one shown;
/// the values part counts them all.
/// </summary>
internal sealed class FileCopiesDetailPart : IMinnexItemDetailPart
{
  /// <summary>The most file copies the detail lists before the compare view takes over.</summary>
  public const int Listed = 12;

  private readonly IItemReadings? readings;

  public FileCopiesDetailPart(IItemReadings? readings = null)
  {
    this.readings = readings;
  }

  public string Include => "fileCopies";

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(writer);
    CopiesQueries.CompareView(connection, minnexItemId, readings, Listed)["fileCopies"]!.WriteTo(writer);
  }
}

/// <summary>
/// The <c>similar</c> part of the minnex item detail read: its look-alikes nearest first, its
/// near-duplicate group, the evidence Tidy reads and its file name words. Before its image was read
/// the state is <c>waiting</c>.
/// </summary>
internal sealed class SimilarDetailPart : IMinnexItemDetailPart
{
  private readonly IItemReadings? readings;

  public SimilarDetailPart(IItemReadings? readings = null)
  {
    this.readings = readings;
  }

  public string Include => "similar";

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(writer);
    CopiesQueries.SimilarView(connection, minnexItemId, readings).WriteTo(writer);
  }
}

/// <summary>
/// The <c>values</c> part of the minnex item detail read: the minnex item's values under their usual
/// names, with the effective capture time and location the engine reads, where each merged value
/// came from, and the counts of its file copies.
/// </summary>
internal sealed class ValuesDetailPart : IMinnexItemDetailPart
{
  public string Include => "values";

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(writer);
    CopiesQueries.ValuesView(connection, minnexItemId).WriteTo(writer);
  }
}

/// <summary>
/// The <c>stack</c> part of the minnex item detail read: the camera burst it is in with its members
/// in capture order, their face tallies and the cover; the state <c>none</c> outside a stack.
/// </summary>
internal sealed class StackDetailPart : IMinnexItemDetailPart
{
  public string Include => "stack";

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(writer);
    CopiesQueries.StackView(connection, minnexItemId).WriteTo(writer);
  }
}
