using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Makes the previews of the library again when their files are gone: the OS or a clean-up tool emptied the cache
/// folder, or the library came back from a backup, which leaves the cache folder out. At the start, the photos whose
/// shown previews have no file are asked for (<see cref="EngineDerivationRequests.Previews"/>), and while the engine
/// runs, a photo whose preview file is missing when the app asks for it is asked for too. The previews step then sees
/// the files are gone (<see cref="ThumbnailRepository.HasCurrentTiers"/>) and makes them again from the photo's file.
/// </summary>
internal sealed class MissingPreviews
{
  /// <summary>How long a photo asked for is not asked for again, so a page of missing previews asks once.</summary>
  private static readonly TimeSpan AskAgainAfter = TimeSpan.FromMinutes(10);

  private readonly string databasePath;
  private readonly EngineDerivationRequests derivations;
  private readonly object gate = new();
  private readonly Dictionary<string, DateTimeOffset> asked = new(StringComparer.Ordinal);
  private readonly HashSet<string> waiting = new(StringComparer.Ordinal);
  private bool flushing;

  public MissingPreviews(string databasePath, EngineDerivationRequests derivations)
  {
    this.databasePath = databasePath;
    this.derivations = derivations;
  }

  /// <summary>Clears the per-item request cooldown so missing previews are requested immediately.</summary>
  public void ResetAsked()
  {
    lock (gate)
    {
      asked.Clear();
      waiting.Clear();
    }
  }

  /// <summary>
  /// Asks for the previews of every active photo whose shown previews have a row but no file. The files folder is
  /// listed once; a preview stored outside it is checked by itself. Returns how many photos it asked for.
  /// </summary>
  public int RequestMissing()
  {
    var missing = FindMissing(databasePath);
    if (missing.Count > 0)
    {
      derivations.Request(EngineDerivationRequests.Previews, missing, EngineReason.ForLibrary(EngineDerivationRequests.Previews));
    }

    return missing.Count;
  }

  /// <summary>The active photos whose shown previews have a row but no file.</summary>
  public static IReadOnlyList<string> FindMissing(string databasePath)
  {
    var folder = LibraryFiles.Folder(databasePath);
    var previews = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(folder, ThumbnailCacheRoot.FolderName)));
    var prefix = previews + Path.DirectorySeparatorChar;
    var present = new HashSet<string>(HostPaths.Comparer);
    if (Directory.Exists(previews))
    {
      foreach (var file in Directory.EnumerateFiles(previews, "*", SearchOption.AllDirectories))
      {
        present.Add(Path.GetFullPath(file));
      }
    }

    var missing = new List<string>();
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT m.id, tier.file_path
        FROM minnex_items AS m
        JOIN thumbnail_artifacts AS tier ON tier.revision_id = m.shown_revision_id AND tier.size_tier IN ('small', 'medium', 'large')
        WHERE m.state = 'active'
        ORDER BY m.id;
        """;
    using var reader = command.ExecuteReader();
    string? last = null;
    while (reader.Read())
    {
      var id = reader.GetString(0);
      if (id == last)
      {
        continue;
      }

      var full = Path.GetFullPath(LibraryFiles.FullPath(folder, reader.GetString(1)));
      var there = full.StartsWith(prefix, HostPaths.Comparison) ? present.Contains(full) : File.Exists(full);
      if (!there)
      {
        missing.Add(id);
        last = id;
      }
    }

    return missing;
  }

  /// <summary>
  /// A photo whose preview file was missing when the app asked for it: asked for in the background, with the others of
  /// the same moment, and not again for a while.
  /// </summary>
  public void RequestItem(string minnexItemId)
  {
    var now = DateTimeOffset.UtcNow;
    lock (gate)
    {
      if (asked.TryGetValue(minnexItemId, out var at) && now - at < AskAgainAfter)
      {
        return;
      }

      asked[minnexItemId] = now;
      waiting.Add(minnexItemId);
      if (flushing)
      {
        return;
      }

      flushing = true;
    }

    _ = Task.Run(async () =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      await Task.Delay(TimeSpan.FromMilliseconds(500));
      string[] ids;
      lock (gate)
      {
        ids = waiting.ToArray();
        waiting.Clear();
        flushing = false;
      }

      try
      {
        derivations.Request(EngineDerivationRequests.Previews, ids, EngineReason.ForLibrary(EngineDerivationRequests.Previews));
      }
      catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
      {
        lock (gate)
        {
          foreach (var id in ids)
          {
            asked.Remove(id);
          }
        }

        Console.Error.WriteLine($"The previews that are gone could not be asked for again: {ex.Message}");
      }
    });
  }
}
