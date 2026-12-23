using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The tables and indexes of one feature. Every statement is idempotent (<c>CREATE ... IF NOT
/// EXISTS</c>), so a part can be applied again. <see cref="Seed"/> runs after the statements
/// for data the part keeps current, such as default rules. <see cref="RevisionTables"/> names the
/// part's tables whose rows belong to one revision through a <c>revision_id</c> column; they are
/// removed with a revision that is discarded before it was used.
/// </summary>
public sealed record LibrarySchemaPart(string Name, IReadOnlyList<string> Statements, Action<SqliteCommand>? Seed = null, IReadOnlyList<string>? RevisionTables = null)
{
  public IReadOnlyList<string> RevisionTables { get; init; } = RevisionTables ?? Array.Empty<string>();
}

/// <summary>
/// The schema of a library database: a list of parts applied in order. A feature adds its tables
/// in a part of its own file and one line in <see cref="Parts"/>.
/// </summary>
/// <remarks>
/// This is migration 0001 of <see cref="LibraryMigrations"/>. A part may replace one of its tables by a new one when
/// its <see cref="LibrarySchemaPart.Seed"/> moves the old table's rows into the new one and drops the old table, once,
/// in the migration's transaction.
/// </remarks>
public static class LibrarySchema
{
  /// <summary>The parts, in the order they are applied. Parts that reference others come later.</summary>
  public static IReadOnlyList<LibrarySchemaPart> Parts { get; } = new[]
  {
    EngineSchema.Part,
    IdentitySchema.Part,
    MetadataEvidenceStore.SchemaPart,
    EmbeddedPersonNames.SchemaPart,
    DerivationFacts.SchemaPart,
    ApplePhotosRecords.SchemaPart,
    GoogleTakeoutAlbums.SchemaPart,
    FilePlaceNames.SchemaPart,
    CompanionStamps.SchemaPart,
    Catalogues.SchemaPart,
    ApplePhotosDetails.SchemaPart,
    FileCopyResolutionStore.SchemaPart,
    FingerprintRepository.SchemaPart,
    PerceptualHashRepository.SchemaPart,
    DhashSegmentStore.SchemaPart,
    UndecidedNearDuplicates.SchemaPart,
    ThumbnailRepository.SchemaPart,
    TextInPhotoStore.SchemaPart,
    AiSchema.Part,
    CopyDescriptorStore.SchemaPart,
    MealStore.SchemaPart,
    IntentSchema.Part,
    ExportSchema.Part,
    DerivativeStore.SchemaPart,
    Studio.StudioJobStore.SchemaPart,
    CaptureProfileStore.SchemaPart,
    FileNameTimeStore.SchemaPart,
    PathTimeStore.SchemaPart,
    ColorProfileStore.SchemaPart,
    IntentDerivationSchema.Part,
    EngineDerivationRequests.SchemaPart,
    EngineWork.SchemaPart,
    ImportArrivals.SchemaPart,
    ImportPhotoItems.SchemaPart,
    ImportProblems.SchemaPart,
    Stories.StorySchema.Part,
    Stories.LocationSchema.Part,
    PlacesSchema.Part,
    FaceSchema.Part,
    FaceSchema.FaceIntentPart,
    PetSchema.Part,
    CopiesSchema.Part,
    FolderRules.SchemaPart,
    ApplePhotosRecords.SightPart,
    AiSchema.UncheckedSightPart,
    FolderWatching.SchemaPart,
    UserFacts.SchemaPart,
    UserMirror.SchemaPart,
    Stories.HealthWorkoutImports.SchemaPart,
    Stories.RetiredTrackFormats.SchemaPart,
  };

  /// <summary>Applies every part in order on the caller's command and transaction.</summary>
  public static void Apply(SqliteCommand command)
  {
    ArgumentNullException.ThrowIfNull(command);
    foreach (var part in Parts)
    {
      foreach (var statement in part.Statements)
      {
        command.Parameters.Clear();
        command.CommandText = statement;
        command.ExecuteNonQuery();
      }

      command.Parameters.Clear();
      part.Seed?.Invoke(command);
    }
  }

  /// <summary>
  /// Upgrades an existing index in place when its stored SQL lacks <paramref name="expectedFragment"/>,
  /// leaving fresh and already-upgraded databases untouched.
  /// </summary>
  internal static void EnsureIndex(SqliteCommand command, string name, string expectedFragment, string createSql)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT sql FROM sqlite_schema WHERE type = 'index' AND name = $name;";
    command.Parameters.AddWithValue("$name", name);
    var existing = command.ExecuteScalar() as string;
    command.Parameters.Clear();
    if (existing is not null && !existing.Contains(expectedFragment, StringComparison.Ordinal))
    {
      command.CommandText = $"DROP INDEX {name};";
      command.ExecuteNonQuery();
      command.CommandText = createSql;
      command.ExecuteNonQuery();
    }
  }

  /// <summary>
  /// Upgrades an existing view in place when its stored SQL still contains <paramref name="obsoleteFragment"/>,
  /// leaving fresh and already-upgraded databases untouched.
  /// </summary>
  internal static void EnsureView(SqliteCommand command, string name, string obsoleteFragment, string createSql)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT sql FROM sqlite_schema WHERE type = 'view' AND name = $name;";
    command.Parameters.AddWithValue("$name", name);
    var existing = command.ExecuteScalar() as string;
    command.Parameters.Clear();
    if (existing is not null && existing.Contains(obsoleteFragment, StringComparison.Ordinal))
    {
      command.CommandText = $"DROP VIEW {name};";
      command.ExecuteNonQuery();
      command.CommandText = createSql;
      command.ExecuteNonQuery();
    }
  }

  /// <summary>
  /// Rebuilds an existing table in place when its stored DDL lacks <paramref name="requiredFragment"/>
  /// (for example, to widen a CHECK constraint), copying all shared columns before recreating its indexes.
  /// Leaves fresh and already-upgraded databases untouched.
  /// </summary>
  internal static void EnsureTableCheck(SqliteCommand command, string tableName, string requiredFragment, IReadOnlyList<string> partStatements)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = $name;";
    command.Parameters.AddWithValue("$name", tableName);
    var sql = command.ExecuteScalar() as string;
    command.Parameters.Clear();
    if (sql is null || sql.Contains(requiredFragment, StringComparison.Ordinal))
    {
      return;
    }

    var backupName = $"{tableName}_before_check";
    var statements = partStatements.Where(statement => statement.Contains(tableName, StringComparison.Ordinal)).ToArray();
    command.CommandText = $"ALTER TABLE {tableName} RENAME TO {backupName};";
    command.ExecuteNonQuery();
    foreach (var statement in statements.Where(statement => statement.Contains("CREATE TABLE", StringComparison.Ordinal)))
    {
      command.CommandText = statement;
      command.ExecuteNonQuery();
    }

    var targetColumns = TableColumnNames(command, tableName);
    var sourceColumns = TableColumnNames(command, backupName);
    var sharedColumns = targetColumns.Where(column => sourceColumns.Contains(column, StringComparer.Ordinal)).ToArray();
    var columnList = string.Join(", ", sharedColumns);
    command.CommandText = $"INSERT INTO {tableName} ({columnList}) SELECT {columnList} FROM {backupName}; DROP TABLE {backupName};";
    command.ExecuteNonQuery();
    foreach (var statement in statements.Where(statement => statement.Contains("CREATE INDEX", StringComparison.Ordinal)))
    {
      command.CommandText = statement;
      command.ExecuteNonQuery();
    }
  }

  private static List<string> TableColumnNames(SqliteCommand command, string tableName)
  {
    command.Parameters.Clear();
    command.CommandText = $"SELECT name FROM pragma_table_info('{tableName}') ORDER BY cid;";
    var names = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        names.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
    return names;
  }
}
