using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// score_items as a derivation: the pick score of minnex items from their stored readings (appeal and
/// sharpness as percentiles of the current reference snapshot, the content type), their effective
/// sensitive state, and what other features give (colour lightness, named people), and whether the
/// canonical copy is a video. It runs inside a write transaction on the caller's command and writes
/// only the scores that changed.
/// </summary>
internal sealed class PickScoreDerivation
{
  /// <summary>
  /// Version of the pick-score formula persisted in <c>library_settings</c>. Bumping this triggers a one-time
  /// startup rescore of existing <c>pick_scores</c> rows so upgraded formulas (brightness, named people, favorites,
  /// and face-expression penalties) propagate to covers without requiring an unrelated edit.
  /// </summary>
  public const int FormulaVersion = 2;
  internal const string FormulaVersionSettingKey = "pick_score.formula_version";

  /// <summary>
  /// Indexed keyset-paginated SQL reading active scored item IDs via <c>pick_scores</c> unique index and active item index.
  /// </summary>
  internal const string ActiveScoredItemsSql = """
      SELECT p.minnex_item_id
      FROM pick_scores AS p INDEXED BY sqlite_autoindex_pick_scores_1
      CROSS JOIN minnex_items AS m ON m.id = p.minnex_item_id AND m.state = 'active'
      WHERE p.minnex_item_id > $after
      ORDER BY p.minnex_item_id
      LIMIT $limit;
      """;

  private static readonly MediaFormatCatalog Formats = MediaFormatCatalog.CreateDefault();

  private readonly ReferenceStatisticsStore statistics;
  private readonly IAiItemSignals signals;
  private readonly Func<DateTimeOffset> utcNow;

  public PickScoreDerivation(ReferenceStatisticsStore statistics, IAiItemSignals signals, Func<DateTimeOffset>? utcNow = null)
  {
    this.statistics = statistics ?? throw new ArgumentNullException(nameof(statistics));
    this.signals = signals ?? throw new ArgumentNullException(nameof(signals));
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  /// <summary>Scores the minnex items; returns those whose score changed. Unknown and deleted minnex items are skipped.</summary>
  public IReadOnlyList<string> Refresh(SqliteCommand command, IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    if (minnexItemIds.Count == 0)
    {
      return Array.Empty<string>();
    }

    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var transaction = command.Transaction;
    var rows = new List<Inputs>();
    ImageReadingStore.ReadByIds(connection, transaction, """
        SELECT item.id, copy.file_format, reading.model_id, reading.appeal_raw, reading.sharpness_raw, reading.content_type,
               sensitivity.state, score.pick_score, score.sensitive_penalty, score.statistics_id
        FROM minnex_items AS item
        LEFT JOIN file_copies AS copy ON copy.id = item.canonical_file_copy_id
        LEFT JOIN image_readings AS reading ON reading.minnex_item_id = item.id
        LEFT JOIN item_sensitivity AS sensitivity ON sensitivity.minnex_item_id = item.id
        LEFT JOIN pick_scores AS score ON score.minnex_item_id = item.id
        WHERE item.id IN (SELECT value FROM json_each($ids)) AND item.state = 'active';
        """, minnexItemIds, reader => rows.Add(new Inputs(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetDouble(3),
            reader.IsDBNull(4) ? null : reader.GetDouble(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetDouble(7),
            reader.IsDBNull(8) ? null : reader.GetInt64(8) == 1,
            reader.IsDBNull(9) ? null : reader.GetString(9))));
    if (rows.Count == 0)
    {
      return Array.Empty<string>();
    }

    var snapshots = rows.Select(row => row.ModelId).OfType<string>().Distinct(StringComparer.Ordinal)
        .ToDictionary(modelId => modelId, modelId => statistics.Current(connection, modelId, transaction)?.Snapshot, StringComparer.Ordinal);
    var itemSignals = signals.Read(connection, transaction, rows.Select(row => row.MinnexItemId).ToArray());
    var now = ReferenceStatisticsStore.Format(utcNow());
    var changed = new List<string>();
    foreach (var row in rows)
    {
      var snapshot = row.ModelId is { } modelId ? snapshots[modelId] : null;
      var signal = itemSignals.GetValueOrDefault(row.MinnexItemId) ?? AiItemSignal.Unknown;
      var state = row.State is { } stored ? SensitivityNames.ParseState(stored) : (SensitiveState?)null;
      var score = PickScores.Of(new PickScoreInputs(
          row.AppealRaw is { } appeal ? snapshot?.AppealPercentile(appeal) : null,
          snapshot?.SharpnessPercentile(row.SharpnessRaw),
          row.ContentType,
          state,
          signal.Lightness,
          signal.NamedPeople,
          row.FileFormat is { } format && Formats.Classify(format)?.Entry.Kind == MediaFormatKind.Video,
          signal.IsFavorite,
          signal.FaceExpressionAdjustment));
      var penalized = SensitivityNames.Penalized(row.State);
      if (row.StoredScore == score && row.StoredPenalty == penalized && row.StoredStatisticsId == snapshot?.Id)
      {
        continue;
      }

      command.Parameters.Clear();
      command.CommandText = """
          INSERT INTO pick_scores (minnex_item_id, pick_score, sensitive_penalty, statistics_id, scored_at)
          VALUES ($minnexItemId, $score, $penalty, $statisticsId, $now)
          ON CONFLICT (minnex_item_id) DO UPDATE SET
              pick_score = excluded.pick_score, sensitive_penalty = excluded.sensitive_penalty,
              statistics_id = excluded.statistics_id, scored_at = excluded.scored_at;
          """;
      command.Parameters.AddWithValue("$minnexItemId", row.MinnexItemId);
      command.Parameters.AddWithValue("$score", score);
      command.Parameters.AddWithValue("$penalty", penalized ? 1 : 0);
      command.Parameters.AddWithValue("$statisticsId", (object?)snapshot?.Id ?? DBNull.Value);
      command.Parameters.AddWithValue("$now", now);
      command.ExecuteNonQuery();
      command.Parameters.Clear();
      if (row.StoredScore != score)
      {
        changed.Add(row.MinnexItemId);
      }
    }

    return changed;
  }

  /// <summary>Maximum item IDs persisted per <c>engine_requests</c> row when requesting a startup resweep.</summary>
  internal const int StaleRequestBatchSize = 5_000;

  /// <summary>
  /// Requests a one-time <c>pick_scores</c> resweep for all active scored items when the library's persisted
  /// <see cref="FormulaVersionSettingKey"/> is older than <see cref="FormulaVersion"/>. Unchanged startups return
  /// from a fast read-only check without acquiring a write lock; upgrades page active IDs by keyset in bounded
  /// batches, disposing each reader before saving the batch request, and commit all requests plus the version marker
  /// atomically in one write transaction.
  /// </summary>
  public static void RequestStale(string databasePath, EngineDerivationRequests derivations, int batchSize = StaleRequestBatchSize)
  {
    ArgumentNullException.ThrowIfNull(derivations);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
    using (var read = PipelineSqlite.OpenRead(databasePath))
    {
      if (IsFormulaCurrent(read))
      {
        return;
      }
    }

    var requested = new List<Action>();
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      if (IsFormulaCurrent(connection, transaction))
      {
        return;
      }

      var reason = EngineReason.ForRules(EngineDerivationRequests.PickScoresRefresh, "pick_scores", FormulaVersion);
      var batch = new List<string>(Math.Min(batchSize, StaleRequestBatchSize));
      var after = string.Empty;
      while (true)
      {
        batch.Clear();
        command.Parameters.Clear();
        command.CommandText = ActiveScoredItemsSql;
        command.Parameters.AddWithValue("$after", after);
        command.Parameters.AddWithValue("$limit", batchSize);
        using (var reader = command.ExecuteReader())
        {
          while (reader.Read())
          {
            batch.Add(reader.GetString(0));
          }
        }

        if (batch.Count == 0)
        {
          break;
        }

        after = batch[^1];
        requested.Add(derivations.Save(command, EngineDerivationRequests.PickScoresRefresh, batch, reason));
        if (batch.Count < batchSize)
        {
          break;
        }
      }

      command.Parameters.Clear();
      command.CommandText = """
          INSERT INTO library_settings (key, value, change_id, updated_at)
          VALUES ($key, $value, 'engine', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
          ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
          """;
      command.Parameters.AddWithValue("$key", FormulaVersionSettingKey);
      command.Parameters.AddWithValue("$value", FormulaVersion.ToString(CultureInfo.InvariantCulture));
      command.ExecuteNonQuery();
      transaction.Commit();
      PipelineSqlite.NoteCommit(connection, databasePath);
    }

    foreach (var publish in requested)
    {
      publish();
    }
  }

  private static bool IsFormulaCurrent(SqliteConnection connection, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT value FROM library_settings WHERE key = $key;";
    command.Parameters.AddWithValue("$key", FormulaVersionSettingKey);
    return command.ExecuteScalar() is string raw
        && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var current)
        && current >= FormulaVersion;
  }

  /// <summary>
  /// Moves the stored pick scores by the sensitive penalty where the stored state no longer matches
  /// the penalty a score holds, after the states moved to new settings. Returns the rescored items.
  /// </summary>
  public static IReadOnlyList<string> ApplySensitivePenalty(SqliteCommand command)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE pick_scores
        SET pick_score = pick_score + $penalty * (pick_scores.sensitive_penalty - sensitivity.penalized),
            sensitive_penalty = sensitivity.penalized
        FROM (SELECT minnex_item_id, CASE WHEN state IN ('blurred', 'needs_review') THEN 1 ELSE 0 END AS penalized FROM item_sensitivity) AS sensitivity
        WHERE sensitivity.minnex_item_id = pick_scores.minnex_item_id AND sensitivity.penalized <> pick_scores.sensitive_penalty
        RETURNING pick_scores.minnex_item_id;
        """;
    command.Parameters.AddWithValue("$penalty", PickScores.SensitivePenalty);
    var changed = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        changed.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
    return changed;
  }

  private sealed record Inputs(
      string MinnexItemId,
      string? FileFormat,
      string? ModelId,
      double? AppealRaw,
      double? SharpnessRaw,
      string? ContentType,
      string? State,
      double? StoredScore,
      bool? StoredPenalty,
      string? StoredStatisticsId);
}
