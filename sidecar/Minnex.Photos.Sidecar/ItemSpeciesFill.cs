using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The species of the photos read before readings named them (<c>item_species</c>), from the tags their readings
/// stored: a sweep over <c>image_readings</c> in the order of their row ids, a write turn per small batch, that decodes
/// each reading's tags and writes the species they name. No image is read, no reading is made again, and nothing a
/// reading feeds (its sensitivity, its scores, the filters) changes: only the photos a pet's page offers. The last row
/// filled is kept, so a stop goes on from there at the next start, and filling a reading again writes the same rows. A
/// reading made since writes its own species in its transaction (<see cref="ImageReadingStore.ReplaceSpecies"/>), and a
/// batch reads its rows inside its write turn, so it never writes over a newer reading's. Another tag vocabulary than
/// the one the library was filled with fills every reading again.
/// </summary>
internal static class ItemSpeciesFill
{
  /// <summary>Readings filled in one write turn.</summary>
  public const int ReadingsPerTurn = 400;

  /// <summary>Every how many batches the log says how far the fill is.</summary>
  private const int LogEvery = 25;

  /// <summary>How far the fill is: whether every reading is filled, and how many readings were.</summary>
  public sealed record Progress(bool Done, long Readings);

  /// <summary>How far the fill is; null before it started, or for a library it cannot fill (no tag vocabulary is installed).</summary>
  public static Progress? Read(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT done, readings FROM item_species_fill WHERE id = 1;";
    using var reader = command.ExecuteReader();
    return reader.Read() ? new Progress(reader.GetInt64(0) == 1, reader.GetInt64(1)) : null;
  }

  /// <summary>Fills the species of the readings not filled yet; returns how many readings this run filled.</summary>
  /// <param name="readingsPerTurn">Readings filled in one write turn.</param>
  public static long Run(string databasePath, ImageReadingVocabularies vocabularies, Action<string> log, CancellationToken stopping, int readingsPerTurn = ReadingsPerTurn)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(vocabularies);
    ArgumentNullException.ThrowIfNull(log);
    ArgumentOutOfRangeException.ThrowIfLessThan(readingsPerTurn, 1);
    if (vocabularies.Tags is not { } tags)
    {
      // Without a tag vocabulary no tag names anything; the fill waits for a start that has one.
      return 0;
    }

    if (!Begin(databasePath, tags.Id))
    {
      return 0;
    }

    log("Pets: finding the animals that the stored tags of photos read before name, so their pets' pages can offer them. No photo is read again.");
    var filled = 0L;
    var batches = 0;
    while (!stopping.IsCancellationRequested)
    {
      var (count, total, done) = FillBatch(databasePath, tags.Id, vocabularies, readingsPerTurn);
      filled += count;
      if (done)
      {
        log(string.Create(CultureInfo.InvariantCulture, $"Pets: the animals the tags of {total:N0} photos read before name are found."));
        break;
      }

      if (++batches % LogEvery == 0)
      {
        log(string.Create(CultureInfo.InvariantCulture, $"Pets: the stored tags of {total:N0} photos read before are looked through for animals so far."));
      }
    }

    return filled;
  }

  /// <summary>Starts the fill, or starts it again for another tag vocabulary; false when every reading is filled already.</summary>
  private static bool Begin(string databasePath, string tagVocabularyId)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT INTO item_species_fill (id, tag_vocabulary_id, after_reading_id, readings, done) VALUES (1, $tags, 0, 0, 0)
        ON CONFLICT (id) DO UPDATE SET tag_vocabulary_id = excluded.tag_vocabulary_id, after_reading_id = 0, readings = 0, done = 0
        WHERE item_species_fill.tag_vocabulary_id IS NOT excluded.tag_vocabulary_id;
        SELECT done FROM item_species_fill WHERE id = 1;
        """;
    command.Parameters.AddWithValue("$tags", tagVocabularyId);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0;
  }

  /// <summary>Fills the next batch of readings in one write turn: how many it filled, how many are filled now, and whether all are.</summary>
  private static (int Count, long Total, bool Done) FillBatch(string databasePath, string tagVocabularyId, ImageReadingVocabularies vocabularies, int readingsPerTurn)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT after_reading_id, readings FROM item_species_fill WHERE id = 1 AND tag_vocabulary_id = $tags;";
    command.Parameters.AddWithValue("$tags", tagVocabularyId);
    long after;
    long total;
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        // Another start of the fill took it over for another vocabulary.
        return (0, 0, true);
      }

      after = reader.GetInt64(0);
      total = reader.GetInt64(1);
    }

    var rows = new List<(long Id, string MinnexItemId, IReadOnlyList<string> Species)>();
    command.Parameters.Clear();
    command.CommandText = "SELECT id, minnex_item_id, tag_vocabulary_id, tags FROM image_readings WHERE id > $after ORDER BY id LIMIT $limit;";
    command.Parameters.AddWithValue("$after", after);
    command.Parameters.AddWithValue("$limit", readingsPerTurn);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var tags = reader.IsDBNull(3) ? null : ImageReadingCodec.DecodeTags((byte[])reader.GetValue(3));
        rows.Add((reader.GetInt64(0), reader.GetString(1), PetSpecies.OfTags(reader.IsDBNull(2) ? null : reader.GetString(2), tags, vocabularies)));
      }
    }

    foreach (var (_, minnexItemId, species) in rows)
    {
      ImageReadingStore.ReplaceSpecies(command, minnexItemId, species);
    }

    var done = rows.Count < readingsPerTurn;
    command.Parameters.Clear();
    command.CommandText = "UPDATE item_species_fill SET after_reading_id = $after, readings = readings + $count, done = $done WHERE id = 1;";
    command.Parameters.AddWithValue("$after", rows.Count > 0 ? rows[^1].Id : after);
    command.Parameters.AddWithValue("$count", rows.Count);
    command.Parameters.AddWithValue("$done", done ? 1 : 0);
    command.ExecuteNonQuery();
    transaction.Commit();
    return (rows.Count, total + rows.Count, done);
  }

  /// <summary>The fill as the pets' pages tell it: <c>{ done, readings }</c>, or null before it started.</summary>
  public static JsonObject? Json(SqliteConnection connection) =>
      Read(connection) is { } progress ? new JsonObject { ["done"] = progress.Done, ["readings"] = progress.Readings } : null;
}
