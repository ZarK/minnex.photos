using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The current reference statistics of an image model: the library's own snapshot, with the sensitive
/// policy of the setup it was made for and how far the readings were checked against it
/// (<see cref="RederivedThrough"/> is the last image_readings row id checked, or none once every
/// reading was); or, while the library has no snapshot of its own, the model's
/// <see cref="Prior"/>, which depends on no policy and has no readings to check.
/// </summary>
internal sealed record CurrentStatistics(ReferenceStatisticsSnapshot Snapshot, string? PolicyId, long? RederivedThrough, bool Prior)
{
  public static CurrentStatistics OfPrior(ReferenceStatisticsSnapshot prior) => new(prior, null, null, Prior: true);
}

/// <summary>
/// Stores reference statistics snapshots, one current per image model, and keeps the current one of
/// each model decoded in memory. A new snapshot becomes current in the same transaction that stores
/// it; the previous two stay as history. A model with no stored snapshot has its prior as the current
/// statistics, when the product carries one for it.
/// </summary>
internal sealed class ReferenceStatisticsStore
{
  private const int SnapshotsKeptAsHistory = 2;

  private readonly object gate = new();
  private readonly Dictionary<string, ReferenceStatisticsSnapshot> decoded = new(StringComparer.Ordinal);
  private readonly IReadOnlyDictionary<string, ReferenceStatisticsSnapshot> priors;

  /// <param name="priors">The prior of each image model, by model id; none when not given.</param>
  public ReferenceStatisticsStore(IReadOnlyDictionary<string, ReferenceStatisticsSnapshot>? priors = null)
  {
    this.priors = priors ?? new Dictionary<string, ReferenceStatisticsSnapshot>(StringComparer.Ordinal);
    foreach (var (modelId, prior) in this.priors)
    {
      if (prior.ModelId != modelId)
      {
        throw new ArgumentException($"The prior '{prior.Id}' is of model '{prior.ModelId}', not '{modelId}'.", nameof(priors));
      }
    }
  }

  /// <summary>The prior of the model, or none.</summary>
  public ReferenceStatisticsSnapshot? PriorOf(string modelId) => priors.GetValueOrDefault(modelId);

  /// <summary>
  /// The current statistics of the model: its stored snapshot, else its prior, else none. The stored
  /// snapshot is decoded once per id.
  /// </summary>
  public CurrentStatistics? Current(SqliteConnection connection, string modelId, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    string id;
    string policyId;
    long? rederivedThrough;
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = "SELECT id, policy_id, rederived_through FROM reference_statistics WHERE model_id = $modelId AND current = 1;";
      command.Parameters.AddWithValue("$modelId", modelId);
      using var reader = command.ExecuteReader();
      if (!reader.Read())
      {
        return PriorOf(modelId) is { } prior ? CurrentStatistics.OfPrior(prior) : null;
      }

      id = reader.GetString(0);
      policyId = reader.GetString(1);
      rederivedThrough = reader.IsDBNull(2) ? null : reader.GetInt64(2);
    }

    return new CurrentStatistics(Snapshot(connection, id, transaction), policyId, rederivedThrough, Prior: false);
  }

  /// <summary>The id of the model's current statistics inside the caller's transaction: its stored snapshot, else its prior, else none.</summary>
  public string? CurrentId(SqliteCommand command, string modelId)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = "SELECT id FROM reference_statistics WHERE model_id = $modelId AND current = 1;";
    command.Parameters.AddWithValue("$modelId", modelId);
    var id = command.ExecuteScalar() as string;
    command.Parameters.Clear();
    return id ?? PriorOf(modelId)?.Id;
  }

  /// <summary>
  /// Stores a snapshot as the current one of its model, to be checked against every reading from the
  /// first on. The previous current one and one before it stay as history; older ones are removed.
  /// </summary>
  public static void Insert(SqliteCommand command, ReferenceStatisticsSnapshot snapshot, string policyId, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(snapshot);
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE reference_statistics SET current = 0 WHERE model_id = $modelId AND current = 1;
        INSERT INTO reference_statistics (id, model_id, vocabulary_id, tag_vocabulary_id, policy_id, item_count, snapshot, created_at, current, rederived_through, rederived_at)
        VALUES ($id, $modelId, $vocabularyId, $tagVocabularyId, $policyId, $itemCount, $snapshot, $now, 1, 0, NULL);
        DELETE FROM reference_statistics
        WHERE model_id = $modelId AND current = 0
          AND id NOT IN (SELECT id FROM reference_statistics WHERE model_id = $modelId AND current = 0 ORDER BY created_at DESC, id DESC LIMIT $kept);
        """;
    command.Parameters.AddWithValue("$id", snapshot.Id);
    command.Parameters.AddWithValue("$modelId", snapshot.ModelId);
    command.Parameters.AddWithValue("$vocabularyId", snapshot.VocabularyId);
    command.Parameters.AddWithValue("$tagVocabularyId", (object?)snapshot.TagVocabularyId ?? DBNull.Value);
    command.Parameters.AddWithValue("$policyId", policyId);
    command.Parameters.AddWithValue("$itemCount", snapshot.ItemCount);
    command.Parameters.Add("$snapshot", SqliteType.Blob).Value = ReferenceStatisticsCodec.Encode(snapshot);
    command.Parameters.AddWithValue("$now", now);
    command.Parameters.AddWithValue("$kept", SnapshotsKeptAsHistory);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>Records how far the readings were checked against a snapshot; none once every reading was.</summary>
  public static void SetRederivedThrough(SqliteCommand command, string snapshotId, long? rederivedThrough, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = "UPDATE reference_statistics SET rederived_through = $through, rederived_at = $now WHERE id = $id;";
    command.Parameters.AddWithValue("$id", snapshotId);
    command.Parameters.AddWithValue("$through", rederivedThrough is { } through ? through : DBNull.Value);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  public static string Format(DateTimeOffset value) =>
      value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

  private ReferenceStatisticsSnapshot Snapshot(SqliteConnection connection, string id, SqliteTransaction? transaction)
  {
    lock (gate)
    {
      if (decoded.TryGetValue(id, out var cached))
      {
        return cached;
      }
    }

    byte[] bytes;
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = "SELECT snapshot FROM reference_statistics WHERE id = $id;";
      command.Parameters.AddWithValue("$id", id);
      bytes = command.ExecuteScalar() as byte[] ?? throw new InvalidOperationException($"Reference statistics '{id}' have no stored snapshot.");
    }

    var snapshot = ReferenceStatisticsCodec.Decode(bytes);
    lock (gate)
    {
      // One decoded snapshot per model: an older one of the same model is not read again.
      foreach (var stale in decoded.Where(entry => entry.Value.ModelId == snapshot.ModelId).Select(entry => entry.Key).ToArray())
      {
        decoded.Remove(stale);
      }

      decoded[id] = snapshot;
    }

    return snapshot;
  }
}
