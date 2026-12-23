using System.Globalization;
using System.Numerics;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What the picture checks decided about a new version of a file.</summary>
public enum SamePhotoVerdict
{
  SamePhoto,
  DifferentPhoto,

  /// <summary>The new version does not decode while the earlier one did.</summary>
  Undecodable,
}

/// <summary>The facts the same-photo test compares for one revision.</summary>
/// <param name="Phash">The revision's pHash, in its own orientation; null without one.</param>
/// <param name="EmbeddedCaptureTime">A capture time written into the file itself; null for a time from a name, a folder, a sidecar or the file times.</param>
/// <param name="Camera">Make and model; null when either is unknown.</param>
public sealed record RevisionPictureFacts(long? Phash, DateTimeOffset? EmbeddedCaptureTime, string? Camera);

/// <summary>
/// The same-photo test. Two revisions are the same photo when the perceptual
/// distance, the smallest over the four quarter turns of the new image, is 10 or less; or else when
/// both carry an embedded capture time and they agree within 2 seconds or differ by a whole number
/// of quarter hours up to 14 hours (a time-zone fix). Without a perceptual hash for either, they are
/// a different photo only if both capture times disagree beyond such a shift, or both cameras are
/// known and differ.
/// </summary>
public static class SamePhotoTest
{
  public const int MaxPerceptualDistance = 10;

  private static readonly HashSet<string> EmbeddedCategories = new(StringComparer.Ordinal)
  {
    "composite", "exif", "makernotes", "xmp", "quicktime", "riff", "matroska", "asf", "flashpix", "iptc",
  };

  private static readonly HashSet<string> NotCaptureSources = new(StringComparer.Ordinal)
  {
    "Composite:GPSDateTime", "IFD0:ModifyDate", "XMP-xmp:ModifyDate",
  };

  /// <summary>
  /// The pHash of each quarter turn of a still, from its 32 by 32 hash grid. Turning the grid
  /// equals turning the picture before it is shrunk to the grid, because the grid scales each axis
  /// to the same size.
  /// </summary>
  public static long[] QuarterTurnPhashes(byte[] phashPixels)
  {
    ArgumentNullException.ThrowIfNull(phashPixels);
    const int size = PerceptualHash.PhashSize;
    var turns = new long[4];
    var current = phashPixels;
    for (var turn = 0; turn < 4; turn++)
    {
      turns[turn] = PerceptualHash.ComputePhash(current);
      var next = new byte[current.Length];
      for (var y = 0; y < size; y++)
      {
        for (var x = 0; x < size; x++)
        {
          // A quarter turn clockwise: the pixel at (x, y) moves to (size - 1 - y, x).
          next[(x * size) + (size - 1 - y)] = current[(y * size) + x];
        }
      }

      current = next;
    }

    return turns;
  }

  public static SamePhotoVerdict Decide(IReadOnlyList<long>? newTurnPhashes, RevisionPictureFacts newFacts, RevisionPictureFacts earlierFacts)
  {
    ArgumentNullException.ThrowIfNull(newFacts);
    ArgumentNullException.ThrowIfNull(earlierFacts);
    var turns = newTurnPhashes is { Count: > 0 } ? newTurnPhashes : newFacts.Phash is { } phash ? new[] { phash } : null;
    if (turns is not null && earlierFacts.Phash is { } earlier)
    {
      var distance = turns.Min(turn => BitOperations.PopCount(unchecked((ulong)(turn ^ earlier))));
      if (distance <= MaxPerceptualDistance)
      {
        return SamePhotoVerdict.SamePhoto;
      }

      return newFacts.EmbeddedCaptureTime is { } newTime && earlierFacts.EmbeddedCaptureTime is { } earlierTime && TimesAgree(newTime, earlierTime)
          ? SamePhotoVerdict.SamePhoto
          : SamePhotoVerdict.DifferentPhoto;
    }

    if (newFacts.EmbeddedCaptureTime is { } left && earlierFacts.EmbeddedCaptureTime is { } right && !TimesAgree(left, right))
    {
      return SamePhotoVerdict.DifferentPhoto;
    }

    return newFacts.Camera is not null && earlierFacts.Camera is not null && !string.Equals(newFacts.Camera, earlierFacts.Camera, StringComparison.OrdinalIgnoreCase)
        ? SamePhotoVerdict.DifferentPhoto
        : SamePhotoVerdict.SamePhoto;
  }

  /// <summary>Within 2 seconds, or a whole number of quarter hours apart (within 2 seconds) up to 14 hours.</summary>
  public static bool TimesAgree(DateTimeOffset left, DateTimeOffset right)
  {
    var seconds = Math.Abs((left - right).TotalSeconds);
    if (seconds <= 2)
    {
      return true;
    }

    if (seconds > (14 * 3600) + 2)
    {
      return false;
    }

    var quarterHours = Math.Round(seconds / 900);
    return quarterHours >= 1 && Math.Abs(seconds - (quarterHours * 900)) <= 2;
  }

  /// <summary>The stored facts of a revision: its pHash and what its resolution says about capture time and camera.</summary>
  public static RevisionPictureFacts ReadFacts(SqliteConnection connection, string revisionId, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT hash.phash, resolution.captured_at, resolution.camera_make, resolution.camera_model,
               json_extract(provenance.doc, '$.fields.captured_at.category'),
               json_extract(provenance.doc, '$.fields.captured_at.source')
        FROM file_copy_revisions AS revision
        LEFT JOIN perceptual_hashes AS hash ON hash.revision_id = revision.id
        LEFT JOIN file_copy_resolutions AS resolution ON resolution.revision_id = revision.id
        LEFT JOIN file_copy_provenance AS provenance ON provenance.revision_id = revision.id
        WHERE revision.id = $revisionId;
        """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return new RevisionPictureFacts(null, null, null);
    }

    var category = reader.IsDBNull(4) ? null : reader.GetString(4);
    var source = reader.IsDBNull(5) ? null : reader.GetString(5);
    DateTimeOffset? captured = null;
    if (!reader.IsDBNull(1) && category is not null && EmbeddedCategories.Contains(category) && (source is null || !NotCaptureSources.Contains(source))
        && DateTimeOffset.TryParse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
    {
      captured = parsed;
    }

    var camera = reader.IsDBNull(2) || reader.IsDBNull(3) ? null : $"{reader.GetString(2)}\n{reader.GetString(3)}";
    return new RevisionPictureFacts(reader.IsDBNull(0) ? null : reader.GetInt64(0), captured, camera);
  }
}
