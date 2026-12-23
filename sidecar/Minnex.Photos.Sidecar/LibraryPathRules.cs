using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The version of how a library stores the paths of the files in its folder. A library made before it stored them
/// relative to its folder (<see cref="LibraryFiles"/>) asks at startup for the sweep that stores them so
/// (<see cref="StoreLibraryPathsStageExecutor"/>), which records the version once a pass over every preview found no
/// path left to store. A library without a preview stored by a full path records the version at once. A start that
/// stopped before the sweep ended asks again at the next start.
/// </summary>
internal static class LibraryPathRules
{
  /// <summary>1: the previews in the library folder are stored relative to it.</summary>
  public const int Version = 1;

  /// <summary>A stored file path that is a full path, of this computer or another: it starts with a separator or a drive.</summary>
  public const string FullPathSql = "(file_path GLOB '[/\\]*' OR file_path GLOB '[A-Za-z]:*')";

  private const string Schema = """
      CREATE TABLE IF NOT EXISTS library_path_rules (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          version INTEGER NOT NULL
      );
      """;

  /// <summary>
  /// Asks for the sweep that stores the paths of the library's previews when the library was made by older rules, as work
  /// over the whole library: the sweep reads every preview whatever it is seeded with.
  /// </summary>
  public static void RequestStale(string databasePath, EngineDerivationRequests derivations)
  {
    ArgumentNullException.ThrowIfNull(derivations);
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = Schema + "SELECT COALESCE((SELECT version FROM library_path_rules WHERE id = 1), 0);";
      if ((long)command.ExecuteScalar()! >= Version)
      {
        return;
      }
    }

    bool fullPaths;
    string? seed;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"""
          SELECT EXISTS (SELECT 1 FROM thumbnail_artifacts WHERE {FullPathSql}),
                 (SELECT id FROM minnex_items WHERE state = 'active' ORDER BY ordinal LIMIT 1);
          """;
      using var reader = command.ExecuteReader();
      reader.Read();
      fullPaths = reader.GetInt64(0) == 1;
      seed = reader.IsDBNull(1) ? null : reader.GetString(1);
    }

    if (fullPaths)
    {
      // A library without an active photo shows no preview; it asks again at a later start.
      if (seed is not null)
      {
        Action requested;
        using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
        using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
        using (var transaction = connection.BeginTransaction(deferred: false))
        using (var command = connection.CreateCommand())
        {
          command.Transaction = transaction;
          requested = derivations.SaveForLibrary(
              command,
              EngineDerivationRequests.LibraryPaths,
              EngineReason.ForRules(EngineDerivationRequests.LibraryPaths, "library_paths", Version));
          transaction.Commit();
        }

        requested();
      }

      return;
    }

    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var command = connection.CreateCommand())
    {
      Record(command);
    }
  }

  /// <summary>Records that the library stores its paths by the current rules, with the caller's command.</summary>
  public static void Record(SqliteCommand command)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = Schema + "INSERT INTO library_path_rules (id, version) VALUES (1, $version) ON CONFLICT (id) DO UPDATE SET version = excluded.version;";
    command.Parameters.AddWithValue("$version", Version);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }
}
