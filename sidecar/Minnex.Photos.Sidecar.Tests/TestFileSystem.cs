using Microsoft.Data.Sqlite;

internal static class TestFileSystem
{
  public static void DeleteDirectoryWithRetry(string path)
  {
    if (!Directory.Exists(path))
    {
      return;
    }

    Exception? lastError = null;
    for (var attempt = 0; attempt < 12; attempt += 1)
    {
      try
      {
        SqliteConnection.ClearAllPools();
        Directory.Delete(path, recursive: true);
        return;
      }
      catch (Exception error) when (error is IOException or UnauthorizedAccessException)
      {
        if (!Directory.Exists(path))
        {
          return;
        }
        lastError = error;
        SqliteConnection.ClearAllPools();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Thread.Sleep(50 * (attempt + 1));
      }
    }

    throw new IOException($"Could not delete test directory '{path}'.", lastError);
  }
}
