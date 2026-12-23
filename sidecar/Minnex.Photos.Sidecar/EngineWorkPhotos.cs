using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What a background work is for: whether a job of it is about the whole library, and the photos of its other jobs.</summary>
/// <param name="Photos">
/// The photos of the work's jobs that are not about the whole library, as ordinals, never to be changed by the caller;
/// null when it has no such job. A job about the whole library has no photos of its own: its photos are all of them.
/// </param>
internal sealed record EngineWorkScope(bool WholeLibrary, OrdinalBitmap? Photos);

/// <summary>
/// The photos of the background works (<see cref="EngineWork"/>) as ordinals: the scope of a library query that opens a
/// work's photos (<see cref="LibraryScopeRequest.WorkId"/>) and how many photos a work's details tell. A job's photos
/// are the seeds of its first stage, which never change once it is made, and the library never takes a job out, so a
/// work's photos change only when a job joins it: a read finds the jobs made since the last one in their index, takes
/// in their photos, and reads no other photo again. A job still being made (<c>creating</c>: its seeds are written a
/// few thousand at a time) is read again at every read until it is made, so the photos it gets after a read are
/// never missed. A photo merged into another is the one it joined, as the library had it when its job was taken in.
/// The works read last are kept.
/// </summary>
internal sealed class EngineWorkPhotos
{
  private const int KeptWorks = 8;

  private readonly string databasePath;
  private readonly object gate = new();
  private readonly LinkedList<Kept> kept = new();

  public EngineWorkPhotos(string databasePath)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
  }

  /// <summary>What the work is for; null when no job has the work.</summary>
  public EngineWorkScope? Of(string workId)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(workId);
    Kept? known;
    lock (gate)
    {
      known = kept.FirstOrDefault(entry => entry.WorkId == workId);
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    var seen = known?.Seen ?? 0;
    var wholeLibrary = known?.Scope.WholeLibrary == true;
    var own = new List<long>();
    var creating = new List<long>();
    using (var command = connection.CreateCommand())
    {
      // The state is read before the seeds: a job read as made has all of its seeds.
      command.CommandText = """
          SELECT rowid, COALESCE(json_extract(job_params, '$.work.wholeLibrary'), 0), state = 'creating', COALESCE(json_extract(job_params, '$.work.marker'), 0) FROM jobs
          WHERE json_extract(job_params, '$.work.workId') = $work AND rowid > $seen
          UNION ALL
          SELECT rowid, 0, state = 'creating', 0 FROM jobs WHERE rowid IN (SELECT value FROM json_each($creating)) AND rowid <= $seen;
          """;
      command.Parameters.AddWithValue("$work", workId);
      command.Parameters.AddWithValue("$seen", seen);
      command.Parameters.AddWithValue("$creating", JsonSerializer.Serialize(known?.Creating ?? Array.Empty<long>()));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        seen = Math.Max(seen, reader.GetInt64(0));
        if (reader.GetInt64(1) != 0)
        {
          wholeLibrary = true;
          continue;
        }

        // A job seeded with one minnex item that stands for the library (the trips where the homes changed) has no photos of its own.
        if (reader.GetInt64(3) != 0)
        {
          continue;
        }

        own.Add(reader.GetInt64(0));
        if (reader.GetInt64(2) != 0)
        {
          creating.Add(reader.GetInt64(0));
        }
      }
    }

    if (seen == 0)
    {
      return null;
    }

    if (known is not null && seen == known.Seen && own.Count == 0)
    {
      return known.Scope;
    }

    var photos = own.Count == 0 ? known?.Scope.Photos : Union(known?.Scope.Photos, Photos(connection, own));
    var work = new Kept(workId, seen, creating, new EngineWorkScope(wholeLibrary, photos));
    lock (gate)
    {
      if (kept.FirstOrDefault(entry => entry.WorkId == workId) is { } previous)
      {
        kept.Remove(previous);
      }

      kept.AddFirst(work);
      while (kept.Count > KeptWorks)
      {
        kept.RemoveLast();
      }
    }

    return work.Scope;
  }

  /// <summary>The photos of the jobs: the seeds of each job's first stage.</summary>
  private static OrdinalBitmap Photos(SqliteConnection connection, IReadOnlyList<long> jobs)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT m.ordinal
        FROM jobs AS j
        JOIN job_subtask_items AS i ON i.subtask_id = (SELECT s.id FROM job_subtasks AS s WHERE s.job_id = j.id ORDER BY s.rowid LIMIT 1)
        JOIN minnex_items AS m ON m.id = COALESCE((SELECT alias.minnex_item_id FROM minnex_item_aliases AS alias WHERE alias.alias_id = i.minnex_item_id), i.minnex_item_id)
        WHERE j.rowid IN (SELECT value FROM json_each($jobs)) AND i.minnex_item_id IS NOT NULL;
        """;
    command.Parameters.AddWithValue("$jobs", JsonSerializer.Serialize(jobs));
    var ordinals = new List<int>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ordinals.Add(reader.GetInt32(0));
    }

    return OrdinalBitmap.FromUnsorted(ordinals);
  }

  private static OrdinalBitmap Union(OrdinalBitmap? known, OrdinalBitmap fresh) => known is null ? fresh : OrdinalBitmap.Or(known, fresh);

  /// <summary>What a work is for, with the last of its jobs it was read from and those of them still being made.</summary>
  private sealed record Kept(string WorkId, long Seen, IReadOnlyList<long> Creating, EngineWorkScope Scope);
}
