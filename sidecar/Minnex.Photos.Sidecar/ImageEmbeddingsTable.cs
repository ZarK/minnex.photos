using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The image embeddings as the image model stage stores them in <c>image_embeddings</c>: one int8
/// row per minnex item for the revision it shows, with the model that read it. The similarity sweep
/// reads the embeddings of the model the library is configured with; while the table is not there
/// or holds no embedding of that model, there are no look-alikes.
/// </summary>
internal sealed class ImageEmbeddingsTable : ISimilarityEmbeddings
{
  private readonly string modelId;

  public ImageEmbeddingsTable(string modelId)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
    this.modelId = modelId;
  }

  public string? CurrentModel(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'image_embeddings');";
    return command.ExecuteScalar() is long exists && exists == 1 ? modelId : null;
  }

  public IReadOnlyDictionary<string, string> Revisions(SqliteConnection connection, string modelId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id, source_revision_id FROM image_embeddings WHERE model_id = $model AND state = 'read';";
    command.Parameters.AddWithValue("$model", modelId);
    var revisions = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      revisions[reader.GetString(0)] = reader.GetString(1);
    }

    return revisions;
  }

  public IReadOnlyList<SimilarityEmbedding> Read(SqliteConnection connection, string modelId, IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT minnex_item_id, source_revision_id, embedding FROM image_embeddings
        WHERE minnex_item_id IN (SELECT value FROM json_each($ids)) AND model_id = $model AND state = 'read';
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    command.Parameters.AddWithValue("$model", modelId);
    var embeddings = new List<SimilarityEmbedding>(minnexItemIds.Count);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var bytes = (byte[])reader.GetValue(2);
      var vector = new sbyte[bytes.Length];
      Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
      embeddings.Add(new SimilarityEmbedding(reader.GetString(0), reader.GetString(1), vector));
    }

    return embeddings;
  }
}
