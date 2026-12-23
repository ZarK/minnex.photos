using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>Gives a test database the schema of a new library, on the caller's command and transaction.</summary>
internal static class TestLibrarySchema
{
  public static void Apply(SqliteCommand command)
  {
    foreach (var migration in LibraryMigrations.All)
    {
      LibraryMigrations.ApplyOne(command, migration);
    }
  }
}
