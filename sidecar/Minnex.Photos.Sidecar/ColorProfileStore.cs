using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A stored colour profile with the revision and small tier it describes.</summary>
public sealed record StoredColorProfile(string MinnexItemId, string SourceRevisionId, string? SourceSha256, ColorProfile Profile);

/// <summary>
/// The colour of minnex items (<c>analyze_color</c>): one profile per minnex item from the small
/// tier of the revision it shows, and the palette colours a colour match looks for. A profile goes
/// with its minnex item, also when a merge retires it.
/// </summary>
public static class ColorProfileStore
{
  /// <summary>The colour match's pre-check box around the chosen colour.</summary>
  public const double BoxL = 25;
  public const double BoxAb = 30;

  public const double MatchShare = 8;
  public const double MatchDistance = 10;

  public static LibrarySchemaPart SchemaPart { get; } = new("color", new[]
  {
    """
    -- The colour of one minnex item from the small tier of the revision it shows (analyze_color). profile holds the whole profile as SQLite JSONB.
    CREATE TABLE IF NOT EXISTS color_profiles (
            minnex_item_id TEXT PRIMARY KEY REFERENCES minnex_items(id) ON DELETE CASCADE,
            algorithm_version INTEGER NOT NULL CHECK (algorithm_version >= 1),
            source_revision_id TEXT NOT NULL,             -- The revision whose small tier was read; not a reference
            source_artifact_id TEXT NOT NULL,
            source_sha256 TEXT CHECK (source_sha256 IS NULL OR length(source_sha256) = 64),
            dominant TEXT NOT NULL,
            dominant_l REAL NOT NULL,
            dominant_a REAL NOT NULL,
            dominant_b REAL NOT NULL,
            family TEXT NOT NULL,
            category TEXT NOT NULL,
            shade TEXT NOT NULL,
            hue_segment TEXT NOT NULL,
            temperature TEXT NOT NULL,
            kelvin INTEGER,
            saturation INTEGER NOT NULL,
            brightness INTEGER NOT NULL,
            contrast INTEGER NOT NULL,
            dynamic_range REAL NOT NULL,
            colorfulness INTEGER NOT NULL,
            variety TEXT NOT NULL,
            black_and_white INTEGER NOT NULL CHECK (black_and_white IN (0, 1)),
            tone_key TEXT,
            tile_color TEXT NOT NULL,
            profile BLOB NOT NULL CHECK (json_valid(profile, 4)),
            analyzed_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    // Cover the dominant Lab so the swatch means of the Colors and Hue values read the index only.
    "CREATE INDEX IF NOT EXISTS idx_color_profiles_shade ON color_profiles(shade, dominant_l, dominant_a, dominant_b);",
    "CREATE INDEX IF NOT EXISTS idx_color_profiles_hue ON color_profiles(hue_segment, dominant_l, dominant_a, dominant_b);",
    """
    -- The palette colours a colour match can find: share of 8% or more and not background. The colour match index loads them.
    CREATE TABLE IF NOT EXISTS color_swatches (
            minnex_item_id TEXT NOT NULL REFERENCES minnex_items(id) ON DELETE CASCADE,
            position INTEGER NOT NULL CHECK (position >= 0),
            ordinal INTEGER NOT NULL,                     -- The minnex item's dense ordinal
            l REAL NOT NULL,
            a REAL NOT NULL,
            b REAL NOT NULL,
            share REAL NOT NULL,
            PRIMARY KEY (minnex_item_id, position)
    ) WITHOUT ROWID;
    """,
  });

  /// <summary>The palette colours a colour match looks at: a share of 8% or more and not background.</summary>
  public static IEnumerable<(int Position, ColorSwatch Swatch)> MatchableSwatches(ColorProfile profile)
  {
    ArgumentNullException.ThrowIfNull(profile);
    for (var position = 0; position < profile.Palette.Count; position++)
    {
      var swatch = profile.Palette[position];
      if (swatch.Share >= MatchShare && !swatch.IsBackground)
      {
        yield return (position, swatch);
      }
    }
  }

  /// <summary>The Lab of a profile's dominant colour: the palette entry with its hex, else the first entry.</summary>
  public static ColorSwatch DominantSwatch(ColorProfile profile)
  {
    ArgumentNullException.ThrowIfNull(profile);
    return profile.Palette.FirstOrDefault(swatch => swatch.Hex == profile.Dominant) ?? profile.Palette[0];
  }

  /// <summary>
  /// Writes the profile of one minnex item and its match swatches inside the caller's write
  /// transaction, replacing earlier ones.
  /// </summary>
  public static void Upsert(SqliteCommand command, string minnexItemId, string sourceRevisionId, string sourceArtifactId, string? sourceSha256, ColorProfile profile, string analyzedAt)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(minnexItemId);
    ArgumentNullException.ThrowIfNull(profile);
    var dominant = DominantSwatch(profile);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO color_profiles (
            minnex_item_id, algorithm_version, source_revision_id, source_artifact_id, source_sha256, dominant, dominant_l, dominant_a, dominant_b,
            family, category, shade, hue_segment, temperature, kelvin, saturation, brightness, contrast, dynamic_range, colorfulness,
            variety, black_and_white, tone_key, tile_color, profile, analyzed_at)
        VALUES (
            $id, $version, $revisionId, $artifactId, $sha, $dominant, $l, $a, $b,
            $family, $category, $shade, $hue, $temperature, $kelvin, $saturation, $brightness, $contrast, $range, $colorfulness,
            $variety, $bw, $key, $tile, jsonb($profile), $analyzedAt)
        ON CONFLICT (minnex_item_id) DO UPDATE SET
            algorithm_version = excluded.algorithm_version, source_revision_id = excluded.source_revision_id,
            source_artifact_id = excluded.source_artifact_id, source_sha256 = excluded.source_sha256, dominant = excluded.dominant,
            dominant_l = excluded.dominant_l, dominant_a = excluded.dominant_a, dominant_b = excluded.dominant_b,
            family = excluded.family, category = excluded.category, shade = excluded.shade, hue_segment = excluded.hue_segment,
            temperature = excluded.temperature, kelvin = excluded.kelvin, saturation = excluded.saturation,
            brightness = excluded.brightness, contrast = excluded.contrast, dynamic_range = excluded.dynamic_range,
            colorfulness = excluded.colorfulness, variety = excluded.variety, black_and_white = excluded.black_and_white,
            tone_key = excluded.tone_key, tile_color = excluded.tile_color, profile = excluded.profile, analyzed_at = excluded.analyzed_at;
        DELETE FROM color_swatches WHERE minnex_item_id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    command.Parameters.AddWithValue("$version", profile.AlgorithmVersion);
    command.Parameters.AddWithValue("$revisionId", sourceRevisionId);
    command.Parameters.AddWithValue("$artifactId", sourceArtifactId);
    command.Parameters.AddWithValue("$sha", (object?)sourceSha256 ?? DBNull.Value);
    command.Parameters.AddWithValue("$dominant", profile.Dominant);
    command.Parameters.AddWithValue("$l", dominant.L);
    command.Parameters.AddWithValue("$a", dominant.A);
    command.Parameters.AddWithValue("$b", dominant.B);
    command.Parameters.AddWithValue("$family", profile.Family);
    command.Parameters.AddWithValue("$category", profile.Category);
    command.Parameters.AddWithValue("$shade", profile.Shade);
    command.Parameters.AddWithValue("$hue", profile.HueSegment);
    command.Parameters.AddWithValue("$temperature", profile.Temperature);
    command.Parameters.AddWithValue("$kelvin", profile.Kelvin is { } kelvin ? kelvin : DBNull.Value);
    command.Parameters.AddWithValue("$saturation", profile.Saturation);
    command.Parameters.AddWithValue("$brightness", profile.Brightness);
    command.Parameters.AddWithValue("$contrast", profile.Contrast);
    command.Parameters.AddWithValue("$range", profile.DynamicRange);
    command.Parameters.AddWithValue("$colorfulness", profile.Colorfulness);
    command.Parameters.AddWithValue("$variety", profile.Variety);
    command.Parameters.AddWithValue("$bw", profile.BlackAndWhite ? 1 : 0);
    command.Parameters.AddWithValue("$key", (object?)profile.Key ?? DBNull.Value);
    command.Parameters.AddWithValue("$tile", profile.TileColor);
    command.Parameters.AddWithValue("$profile", ColorAnalysis.Serialize(profile));
    command.Parameters.AddWithValue("$analyzedAt", analyzedAt);
    command.ExecuteNonQuery();

    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO color_swatches (minnex_item_id, position, ordinal, l, a, b, share)
        SELECT $id, $position, ordinal, $l, $a, $b, $share FROM minnex_items WHERE id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    var position = command.Parameters.Add("$position", SqliteType.Integer);
    var l = command.Parameters.Add("$l", SqliteType.Real);
    var a = command.Parameters.Add("$a", SqliteType.Real);
    var b = command.Parameters.Add("$b", SqliteType.Real);
    var share = command.Parameters.Add("$share", SqliteType.Real);
    foreach (var (index, swatch) in MatchableSwatches(profile))
    {
      position.Value = index;
      l.Value = swatch.L;
      a.Value = swatch.A;
      b.Value = swatch.B;
      share.Value = swatch.Share;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  /// <summary>Removes the profile of a minnex item whose small tier is gone; returns true when there was one.</summary>
  public static bool Delete(SqliteCommand command, string minnexItemId)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = """
        DELETE FROM color_swatches WHERE minnex_item_id = $id;
        DELETE FROM color_profiles WHERE minnex_item_id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    var removed = command.ExecuteNonQuery() > 0;
    command.Parameters.Clear();
    return removed;
  }

  /// <summary>
  /// The stored profile of a minnex item when it still describes the small tier of the revision the
  /// minnex item shows; null when there is none or it is out of date.
  /// </summary>
  public static StoredColorProfile? ReadCurrent(SqliteConnection connection, string minnexItemId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT p.minnex_item_id, p.source_revision_id, p.source_sha256, json(p.profile)
        FROM color_profiles AS p
        JOIN minnex_items AS m ON m.id = p.minnex_item_id
        WHERE p.minnex_item_id = $id AND {CurrentCondition};
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? new StoredColorProfile(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), ColorAnalysis.Deserialize(reader.GetString(3)))
        : null;
  }

  /// <summary>
  /// The SQL condition, over a profile <c>p</c> and its minnex item <c>m</c>, that the profile
  /// describes the current small tier of the revision the minnex item shows.
  /// </summary>
  internal static readonly string CurrentCondition = $"""
      p.algorithm_version = {ColorAnalysis.AlgorithmVersion} AND p.source_revision_id = m.shown_revision_id
      AND EXISTS (SELECT 1 FROM thumbnail_artifacts AS t
                  WHERE t.revision_id = m.shown_revision_id AND t.size_tier = 'small' AND t.content_sha256 IS p.source_sha256)
      """;
}
