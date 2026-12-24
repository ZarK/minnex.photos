using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Checks the photos the sensitivity check left, without a user action: at engine start and when a job ends, the photos
/// with no assessment (no reading of the classifier yet, or it failed) and, once the detector is installed, the photos
/// checked without it are asked for as <see cref="EngineDerivationRequests.SensitivityCheck"/> (in requests of at most
/// <see cref="Step"/> photos each), unless a job that has not ended includes the check. The job that runs it is seeded
/// with these photos alone. A photo is asked for once per engine start, so a photo whose check fails again never makes
/// job after job. A photo whose check cannot work is not asked for: one without a medium tier, which has nothing to
/// read, and one whose read of its tier failed for good (<see cref="TierProblems.Final"/>); it is asked for once its
/// tier changed. A failure that passes, such as a tier whose file could not be reached, is asked for again at the next
/// engine start.
/// </summary>
internal sealed class UncheckedPhotos
{
  public const int Step = 500;

  /// <summary>How many times the end of a job is looked for in the library before the photos are asked for.</summary>
  private const int EndWaits = 40;

  private readonly string databasePath;
  private readonly EngineDerivationRequests requests;
  private readonly Func<bool> detectorReady;
  private readonly TimeSpan endWait;
  private readonly object gate = new();

  // The ordinals of the photos asked for since the engine started.
  private readonly HashSet<int> asked = new();

  /// <param name="detectorReady">Whether the sensitivity detector is installed: only then are the photos checked without it asked for.</param>
  /// <param name="endWait">How long to wait between two looks for the end of a job (<see cref="AskAfterAsync"/>).</param>
  public UncheckedPhotos(string databasePath, EngineDerivationRequests requests, Func<bool> detectorReady, TimeSpan? endWait = null)
  {
    this.endWait = endWait ?? TimeSpan.FromMilliseconds(250);
    this.databasePath = databasePath;
    this.requests = requests ?? throw new ArgumentNullException(nameof(requests));
    this.detectorReady = detectorReady ?? throw new ArgumentNullException(nameof(detectorReady));
  }

  /// <summary>Clears the per-start cache so newly enabled sensitivity or a newly installed detector checks the library.</summary>
  public void ResetAsked()
  {
    lock (gate)
    {
      asked.Clear();
    }
  }

  /// <summary>Asks for the check of the photos left, when sensitivity detection is enabled and no job that has not ended includes the check.</summary>
  /// <returns>How many photos were asked for.</returns>
  public int Ask()
  {
    lock (gate)
    {
      var ids = new List<string>();
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        if (!Has(connection, "item_sensitivity") || !SensitivitySettingsStore.Read(connection).Checking || Checking(connection))
        {
          return 0;
        }

        using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH left_photos(id) AS (
              SELECT s.minnex_item_id FROM item_sensitivity AS s WHERE s.assessed = 0
              UNION
              SELECT i.id FROM minnex_items AS i WHERE i.state = 'active' AND NOT EXISTS (SELECT 1 FROM item_sensitivity AS s WHERE s.minnex_item_id = i.id)
              {(detectorReady() ? "UNION SELECT s.minnex_item_id FROM item_sensitivity AS s WHERE s.detector = 'not_installed'" : string.Empty)})
            SELECT i.id, i.ordinal
            FROM left_photos AS l
            JOIN minnex_items AS i ON i.id = l.id AND i.state = 'active'
            -- A photo without a tier has nothing to read: it is asked for once it has one.
            JOIN thumbnail_artifacts AS tier ON tier.revision_id = i.shown_revision_id AND tier.size_tier = $tier
            -- A photo whose read of this tier failed for good is asked for again once its tier changed.
            WHERE NOT EXISTS (SELECT 1 FROM sensitivity_detector_readings AS r
                              WHERE r.minnex_item_id = i.id AND r.state = 'failed' AND r.problem IN (SELECT value FROM json_each($final))
                                AND r.source_revision_id = i.shown_revision_id AND r.source_tier = tier.size_tier
                                AND r.source_tier_sha256 IS tier.content_sha256 AND r.stage_version = $detectVersion)
              AND NOT EXISTS (SELECT 1 FROM image_embeddings AS e
                              WHERE e.minnex_item_id = i.id AND e.state = 'failed' AND e.problem IN (SELECT value FROM json_each($final))
                                AND e.source_revision_id = i.shown_revision_id AND e.source_tier = tier.size_tier
                                AND e.source_tier_sha256 IS tier.content_sha256 AND e.stage_version = $embedVersion)
            ORDER BY 1;
            """;
        command.Parameters.AddWithValue("$tier", ThumbnailTiers.Medium);
        command.Parameters.AddWithValue("$final", JsonSerializer.Serialize(TierProblems.Final));
        command.Parameters.AddWithValue("$detectVersion", DetectSensitivityStageExecutor.StageVersion);
        command.Parameters.AddWithValue("$embedVersion", EmbedImageStageExecutor.StageVersion);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          if (asked.Add(reader.GetInt32(1)))
          {
            ids.Add(reader.GetString(0));
          }
        }
      }

      var reason = EngineReason.ForLibrary(EngineDerivationRequests.SensitivityCheck);
      foreach (var step in ids.Chunk(Step))
      {
        requests.Request(EngineDerivationRequests.SensitivityCheck, step, reason);
      }

      return ids.Count;
    }
  }

  /// <summary>
  /// A job reached a final state: once the library says so, the photos left are asked for (<see cref="Ask"/>). The
  /// wait is bounded; a job whose end the library does not show in that time is left to the next job's end.
  /// </summary>
  /// <returns>How many photos were asked for.</returns>
  public async Task<int> AskAfterAsync(string jobId, CancellationToken cancellationToken)
  {
    for (var wait = 0; wait < EndWaits; wait++)
    {
      if (Ended(jobId))
      {
        return Ask();
      }

      await Task.Delay(endWait, cancellationToken).ConfigureAwait(false);
    }

    return 0;
  }

  /// <summary>
  /// Whether a job checks photos now or will when it goes on: one whose steps include the sensitivity check and that
  /// has not ended (it runs, waits for its turn or is paused). A job of other work (a sweep, a derivation without the
  /// check) does not count.
  /// </summary>
  internal static bool Checking(SqliteConnection connection)
  {
    if (!Has(connection, "jobs"))
    {
      return false;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT EXISTS (SELECT 1 FROM jobs
                       WHERE state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled')
                         AND EXISTS (SELECT 1 FROM json_each(enabled_stages) WHERE value = $stage));
        """;
    command.Parameters.AddWithValue("$stage", AiStages.AssessSensitivityStageId.Value);
    return command.ExecuteScalar() is long found && found == 1;
  }

  private bool Ended(string jobId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT state FROM jobs WHERE id = $id;";
    command.Parameters.AddWithValue("$id", jobId);
    // A job that is gone (deleted with its rows) has ended too.
    return command.ExecuteScalar() is not string state || PipelineJobStateValues.IsTerminal(state);
  }

  private static bool Has(SqliteConnection connection, string table)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
    command.Parameters.AddWithValue("$name", table);
    return command.ExecuteScalar() is long found && found == 1;
  }
}
