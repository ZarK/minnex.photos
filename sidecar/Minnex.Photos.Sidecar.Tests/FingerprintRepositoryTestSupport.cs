using System.Globalization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

internal static class FingerprintRepositoryTestSupport
{
  // Checked Standard corpus fixture: coco_val_0001. Perceptual values below are storage bit-pattern fixtures.
  public const string StandardContentHashHex = "7ef4ffab3b5669c369836d31d5e6443b59ce41a3506fbc2de448ca573d95775c";
  public const string StandardFastHashHex = "db2e56c8f87540c4";
  public const long StandardFastHashSigned = -2653087709312761660L;
  public const string StandardDhashHex = "33331e2c0733362f";
  public const string StandardPhashHex = "c144d7d595e83cd8";
  public const long StandardBytesHashed = 185_772;

  // Checked Negative corpus fixture: negative_truncated_jpeg (readable, not decodable)
  public const string NegativeContentHashHex = "e1ed29f0dc939114471188156392e0bd75ec0e884d06ca5b472d578083be9179";
  public const string NegativeFastHashHex = "11e7f58ec984e56e";
  public const long NegativeBytesHashed = 13;

  // High-bit 64-bit fixture: coco_2017_000000000285 (fast_hash high bit set)
  public const string HighBitFastHashHex = "a3c2a2b583ffc340";
  public const long HighBitFastHashSigned = -6646571199558073536L;
  public const string HighBitContentHashHex = "f3a2974ce3686332609124c70e3e6a2e3aca43fccf1cd1bd7c5c03820977f57d";
  public const string HighBitDhashHex = "0f0f1d1198ccd8e0";
  public const string HighBitPhashHex = "adc0793ab234790f";

  // Non-identical counterexample: burkardt png
  public const string DistinctContentHashHex = "f7c73c25114d7899b64ae739f4cbc2d38a9d29cfc6e1db2e4fa3eae9b7fe7fa3";

  public static FingerprintWrite CreateCompleteWrite(string contentHashHex, string fastHashHex, long bytesHashed) =>
          new(
                  FingerprintHashCodec.ContentHashFromHex(contentHashHex),
                  contentHashHex,
                  FingerprintHashCodec.UInt64HexToSignedInteger(fastHashHex),
                  FingerprintHashStatus.Complete,
                  bytesHashed);

  public static FingerprintWrite CreatePartialWrite(string contentHashHex, string fastHashHex, long bytesHashed) =>
          new(
                  FingerprintHashCodec.ContentHashFromHex(contentHashHex),
                  contentHashHex,
                  FingerprintHashCodec.UInt64HexToSignedInteger(fastHashHex),
                  FingerprintHashStatus.Partial,
                  bytesHashed);

  /// <summary>
  /// Seeds a file that a job's scan found new: its file copy, active revision and minnex item are
  /// named after <paramref name="key"/> (<c>file_copy_revision_{key}</c> and so on).
  /// </summary>
  public static DiscoveredFileRow SeedDiscoveredFile(string databasePath, string jobId, string key, string filePath)
  {
    InsertJobIfMissing(databasePath, jobId);
    return LibraryTestRecords.AddFile(
            databasePath,
            jobId,
            Path.GetDirectoryName(filePath)!,
            Path.GetFileName(filePath),
            key: key,
            size: 42_000,
            modified: DateTimeOffset.Parse("2026-01-02T03:04:05.000Z", CultureInfo.InvariantCulture),
            fileFormat: "jpg");
  }

  public static FingerprintRepository CreateRepository(string databasePath) =>
          new(
                  databasePath,
                  () => DateTimeOffset.Parse("2026-01-03T00:00:00.000Z", CultureInfo.InvariantCulture));

  public static void ApplyProductionJournal(string databasePath)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA journal_mode = WAL;";
    var mode = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    Require(
            string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase),
            $"Fingerprint storage measurements must use WAL. PRAGMA journal_mode returned '{mode}'.");
    command.CommandText = "PRAGMA synchronous = NORMAL;";
    command.ExecuteNonQuery();
  }

  public static long CheckpointAndMeasureDatabaseBytes(string databasePath)
  {
    Execute(databasePath, "PRAGMA wal_checkpoint(TRUNCATE);");
    return new FileInfo(databasePath).Length;
  }

  public static IReadOnlyDictionary<string, long>? TryQueryDbstatBytes(string databasePath)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    try
    {
      command.CommandText = "CREATE VIRTUAL TABLE IF NOT EXISTS temp.minnex_dbstat USING dbstat;";
      command.ExecuteNonQuery();
      command.CommandText = "SELECT name, SUM(pgsize) FROM temp.minnex_dbstat GROUP BY name;";
      using var reader = command.ExecuteReader();
      var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
      while (reader.Read())
      {
        var name = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
        sizes[name] = reader.GetInt64(1);
      }

      return sizes.Count == 0 ? null : sizes;
    }
    catch (SqliteException)
    {
      return null;
    }
  }

  public static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "fingerprint-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "minnex-fingerprints.sqlite");
    var connectionString = new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWriteCreate,
    }.ToString();

    using var connection = new SqliteConnection(connectionString);
    connection.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
                        CREATE TABLE IF NOT EXISTS schema_migrations (
                                migration_id TEXT PRIMARY KEY,
                                applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                                description TEXT NOT NULL
                        );
                        """;
    command.ExecuteNonQuery();
    TestLibrarySchema.Apply(command);
    transaction.Commit();
    return new TestDatabase(root, databasePath);
  }

  public static void InsertJobIfMissing(string databasePath, string jobId)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
                        INSERT OR IGNORE INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
                        VALUES ($jobId, 'import', 'Fingerprint test', 'pending', '["discovery","fingerprint"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00.000Z');
                        """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.ExecuteNonQuery();
  }

  public static Func<string> Ids(params string[] values)
  {
    var index = 0;
    return () =>
    {
      if (index >= values.Length)
      {
        throw new InvalidOperationException("Test id factory exhausted.");
      }

      return values[index++];
    };
  }

  public static SqliteConnection OpenConnection(string databasePath)
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWrite,
    }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA foreign_keys = ON;";
    command.ExecuteNonQuery();
    return connection;
  }

  public static void Execute(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  public static T Scalar<T>(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var value = command.ExecuteScalar();
    if (value is null || value is DBNull)
    {
      if (typeof(T) == typeof(object) || Nullable.GetUnderlyingType(typeof(T)) is not null)
      {
        return default!;
      }

      throw new InvalidOperationException($"Expected scalar result for: {sql}");
    }

    if (typeof(T) == typeof(object))
    {
      return (T)value;
    }

    return (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
  }

  public static string ScalarType(string databasePath, string table, string column)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT typeof({column}) FROM {table} LIMIT 1;";
    return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
  }

  public static string QueryPlanDetails(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    var details = new List<string>();
    while (reader.Read())
    {
      details.Add(reader.GetString(reader.FieldCount - 1));
    }

    return string.Join(" | ", details);
  }

  public static string FindRepoRoot(string startDirectory)
  {
    var directory = new DirectoryInfo(startDirectory);
    while (directory is not null)
    {
      if (File.Exists(Path.Combine(directory.FullName, "package.json")) && Directory.Exists(Path.Combine(directory.FullName, "sidecar")))
      {
        return directory.FullName;
      }

      directory = directory.Parent;
    }

    throw new InvalidOperationException("Unable to locate repository root from test base directory.");
  }

  public static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  public static TException RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException exception)
    {
      return exception;
    }

    throw new InvalidOperationException(message);
  }

  public sealed class TestDatabase : IDisposable
  {
    private readonly string root;

    public TestDatabase(string root, string path)
    {
      this.root = root;
      Path = path;
    }

    public string Path { get; }

    public string Root => root;

    public void Dispose()
    {
      try
      {
        if (Directory.Exists(root))
        {
          Directory.Delete(root, recursive: true);
        }
      }
      catch
      {
        // Best-effort cleanup for temp test databases.
      }
    }
  }
}
