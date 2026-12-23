using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Asks for animals to be found in the photos whose tags name a cat or a dog and that have no current detection: none
/// yet, one made while their tags named no animal (state <c>none</c>), one of another revision, one made by other
/// models, or one with animals made before the photo's faces were detected, whose faces on the animals' heads are then
/// taken out again (<see cref="AnimalHeads"/>). Photos read before the tag statistics were ready get their tags, and so their species, only later, and a
/// detection made before that would otherwise stay. It runs at every start and after species were written for photos
/// (<see cref="Changed"/>), once writing has been quiet for <see cref="QuietPeriod"/> and at least every
/// <see cref="MostWait"/> while it never stops. Every photo that needs it is asked for, <see cref="MostPerRequest"/> at a
/// time; items still pending are not asked for again (<see cref="EngineDerivationRequests.Request"/>). Nothing is asked
/// for while the animal models are not installed; whether they are is checked again at each run, so models installed
/// later are used by the next start or the next species written.
/// </summary>
internal static class PetDetectionRules
{
  public const string Derivation = "pet_detections";

  /// <summary>The most photos one request names; more are asked for in several requests.</summary>
  public const int MostPerRequest = 5_000;

  /// <summary>How long species must stop being written before the photos that need detection are asked for.</summary>
  public static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(3);

  /// <summary>The longest species can be written before the photos that need detection are asked for, however long writing goes on.</summary>
  public static readonly TimeSpan MostWait = TimeSpan.FromSeconds(30);

  /// <summary>The watches of the libraries, by the full path of their database.</summary>
  private static readonly ConcurrentDictionary<string, QuietRunner> Watches = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>
  /// Single-item SQL predicate for whether active <c>minnex_items</c> alias <paramref name="itemAlias"/> is known to
  /// show an animal (either by <c>item_species</c> cat/dog tags, a user <c>pet_photos</c> association for an active
  /// pet, or an embedded <c>file_person_names</c> pet region or name matching an active pet or pet alias). Matches the
  /// exact same sources as <see cref="RequestMissingSql"/> so scheduling and execution never disagree.
  /// </summary>
  internal static string ShowsAnimalSql(string itemAlias = "m")
  {
    var petNameMatch = $"""
        (fpn.source IN ('{EmbeddedPersonNames.FilePetSource}', '{EmbeddedPersonNames.XmpSidecarPetSource}', '{OsxPhotosJson.PetNameSource}')
         OR (fpn.name IS NOT NULL AND (
           EXISTS (
             SELECT 1 FROM persons AS pet
             WHERE pet.kind = 'pet' AND pet.state = 'active' AND pet.merged_into_person_id IS NULL
               AND lower(trim(pet.name)) = lower(trim(fpn.name))
           )
           OR EXISTS (
             SELECT 1 FROM person_aliases AS pa
             JOIN persons AS pet ON pet.id = pa.person_id
             WHERE pa.alias_key = lower(trim(fpn.name))
               AND pet.kind = 'pet' AND pet.state = 'active' AND pet.merged_into_person_id IS NULL
           )
         )))
        """;
    return $"""
        (EXISTS (SELECT 1 FROM item_species AS s WHERE s.minnex_item_id = {itemAlias}.id AND s.species IN ('cat', 'dog'))
         OR EXISTS (
           SELECT 1 FROM pet_photos AS pp
           JOIN persons AS pet ON pet.id = pp.pet_id
           WHERE pp.minnex_item_id = {itemAlias}.id
             AND pet.kind = 'pet' AND pet.state = 'active' AND pet.merged_into_person_id IS NULL
         )
         OR EXISTS (
           SELECT 1 FROM minnex_item_aliases AS a
           JOIN pet_photos AS pp ON pp.minnex_item_id = a.alias_id
           JOIN persons AS pet ON pet.id = pp.pet_id
           WHERE a.minnex_item_id = {itemAlias}.id
             AND pet.kind = 'pet' AND pet.state = 'active' AND pet.merged_into_person_id IS NULL
         )
         OR EXISTS (
           SELECT 1 FROM file_person_names AS fpn
           WHERE fpn.revision_id = {itemAlias}.shown_revision_id
             AND {petNameMatch}
         )
         OR EXISTS (
           SELECT 1 FROM file_copies AS fc
           JOIN file_person_names AS fpn ON fpn.revision_id = fc.active_revision_id
           WHERE fc.minnex_item_id = {itemAlias}.id
             AND fc.active_revision_id IS NOT NULL
             AND fc.active_revision_id IS NOT {itemAlias}.shown_revision_id
             AND {petNameMatch}
         ))
        """;
  }

  /// <summary>
  /// Indexed candidate-driven SQL for <see cref="RequestMissing"/>: collects candidate item IDs strictly from the
  /// indexed animal-evidence sets (<c>item_species</c>, <c>pet_photos</c>, and pet-matched <c>file_person_names</c>)
  /// rather than scanning all active <c>minnex_items</c>. Covers the exact same evidence as <see cref="ShowsAnimalSql"/>.
  /// </summary>
  internal static string RequestMissingSql() => $"""
      WITH pet_keys(name_key) AS (
        SELECT lower(trim(pet.name))
        FROM persons AS pet
        WHERE pet.kind = 'pet' AND pet.state = 'active' AND pet.merged_into_person_id IS NULL
          AND pet.name IS NOT NULL
        UNION
        SELECT pa.alias_key
        FROM persons AS pet
        JOIN person_aliases AS pa ON pa.person_id = pet.id
        WHERE pet.kind = 'pet' AND pet.state = 'active' AND pet.merged_into_person_id IS NULL
      ),
      animal_items(id) AS (
        SELECT s.minnex_item_id
        FROM item_species AS s
        WHERE s.species IN ('cat', 'dog')
        UNION
        SELECT pp.minnex_item_id
        FROM persons AS pet
        JOIN pet_photos AS pp ON pp.pet_id = pet.id
        WHERE pet.kind = 'pet' AND pet.state = 'active' AND pet.merged_into_person_id IS NULL
        UNION
        SELECT a.minnex_item_id
        FROM persons AS pet
        JOIN pet_photos AS pp ON pp.pet_id = pet.id
        JOIN minnex_item_aliases AS a ON a.alias_id = pp.minnex_item_id
        WHERE pet.kind = 'pet' AND pet.state = 'active' AND pet.merged_into_person_id IS NULL
        UNION
        SELECT m.id
        FROM file_person_names AS fpn
        JOIN minnex_items AS m ON m.shown_revision_id = fpn.revision_id AND m.state = 'active' AND m.shown_revision_id IS NOT NULL
        WHERE fpn.source IN ('{EmbeddedPersonNames.FilePetSource}', '{EmbeddedPersonNames.XmpSidecarPetSource}', '{OsxPhotosJson.PetNameSource}')
        UNION
        SELECT fc.minnex_item_id
        FROM file_person_names AS fpn
        JOIN file_copies AS fc ON fc.active_revision_id = fpn.revision_id
        WHERE fpn.source IN ('{EmbeddedPersonNames.FilePetSource}', '{EmbeddedPersonNames.XmpSidecarPetSource}', '{OsxPhotosJson.PetNameSource}')
          AND fc.active_revision_id IS NOT NULL
        UNION
        SELECT m.id
        FROM pet_keys AS pk
        JOIN file_person_names AS fpn ON lower(trim(fpn.name)) = pk.name_key AND fpn.name IS NOT NULL
        JOIN minnex_items AS m ON m.shown_revision_id = fpn.revision_id AND m.state = 'active' AND m.shown_revision_id IS NOT NULL
        UNION
        SELECT fc.minnex_item_id
        FROM pet_keys AS pk
        JOIN file_person_names AS fpn ON lower(trim(fpn.name)) = pk.name_key AND fpn.name IS NOT NULL
        JOIN file_copies AS fc ON fc.active_revision_id = fpn.revision_id
        WHERE fc.active_revision_id IS NOT NULL
      )
      SELECT m.ordinal, m.id
      FROM animal_items AS ai
      JOIN minnex_items AS m ON m.id = ai.id
      LEFT JOIN pet_detections AS d ON d.minnex_item_id = m.id
      WHERE m.state = 'active' AND m.ordinal > $after
        AND (d.minnex_item_id IS NULL
             OR d.revision_id IS NOT m.shown_revision_id
             OR d.state = 'none'
             OR (d.state IN ('detected', 'no_animals') AND (d.detector_model IS NOT $detector OR d.embedding_model IS NOT $embedding))
             OR (d.state = 'detected' AND EXISTS (SELECT 1 FROM face_detections AS f WHERE f.minnex_item_id = m.id AND f.detected_at > d.detected_at)))
      ORDER BY m.ordinal LIMIT $limit;
      """;

  /// <summary>Asks for the photos that need their animals found; returns how many were asked for.</summary>
  public static int RequestMissing(string databasePath, EngineDerivationRequests derivations, bool modelsInstalled = true, int perRequest = MostPerRequest)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(derivations);
    ArgumentOutOfRangeException.ThrowIfLessThan(perRequest, 1);
    if (!modelsInstalled)
    {
      return 0;
    }

    var asked = 0;
    var after = long.MinValue;
    var sql = RequestMissingSql();
    while (true)
    {
      var items = new List<string>();
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      using (var command = connection.CreateCommand())
      {
        command.CommandText = sql;
        command.Parameters.AddWithValue("$after", after);
        command.Parameters.AddWithValue("$detector", DetectPetsStageExecutor.DetectorModelId);
        command.Parameters.AddWithValue("$embedding", DetectPetsStageExecutor.EmbeddingModelId);
        command.Parameters.AddWithValue("$limit", perRequest);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          after = reader.GetInt64(0);
          items.Add(reader.GetString(1));
        }
      }

      if (items.Count > 0)
      {
        derivations.Request(Derivation, items, EngineReason.ForLibrary(Derivation));
        asked += items.Count;
      }

      if (items.Count < perRequest)
      {
        return asked;
      }
    }
  }

  /// <summary>
  /// Makes <see cref="Changed"/> for the library ask for the photos that need detection by running
  /// <paramref name="request"/>. Disposing the watch stops it, with any run it was waiting to make.
  /// </summary>
  public static IDisposable Watch(string databasePath, Action request, TimeSpan? quiet = null, TimeSpan? mostWait = null, TimeProvider? time = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(request);
    var key = Key(databasePath);
    var watch = new QuietRunner(Guarded(request), quiet ?? QuietPeriod, mostWait ?? MostWait, time);
    Watches.AddOrUpdate(key, watch, (_, old) =>
    {
      old.Dispose();
      return watch;
    });
    return new Unwatch(key, watch);
  }

  /// <summary>Species were written for a photo of the library behind <paramref name="command"/>.</summary>
  public static void Changed(SqliteCommand command)
  {
    if (command.Connection?.DataSource is { Length: > 0 } source)
    {
      Changed(source);
    }
  }

  /// <summary>Species were written for a photo of the library: the photos that need detection are asked for soon.</summary>
  public static void Changed(string databasePath)
  {
    if (Watches.TryGetValue(Key(databasePath), out var watch))
    {
      watch.Poke();
    }
  }

  private static string Key(string databasePath) => Path.GetFullPath(databasePath);

  private static Action Guarded(Action request) => () =>
  {
    try
    {
      request();
    }
    catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
    {
      Console.Error.WriteLine($"Pets: the photos that need their animals found could not be asked for yet: {ex.Message}");
    }
  };

  private sealed class Unwatch : IDisposable
  {
    private readonly string key;
    private readonly QuietRunner watch;

    public Unwatch(string key, QuietRunner watch)
    {
      this.key = key;
      this.watch = watch;
    }

    public void Dispose()
    {
      Watches.TryRemove(new KeyValuePair<string, QuietRunner>(key, watch));
      watch.Dispose();
    }
  }
}

/// <summary>
/// Runs an action once pokes have been quiet for a while, and at least every so often while they never stop: a run
/// waits for <c>quiet</c> after the last poke, but never longer than <c>mostWait</c> after the first poke it serves.
/// One run at a time; a poke during a run makes another run after it. Disposing it stops what it waits to run.
/// </summary>
internal sealed class QuietRunner : IDisposable
{
  private readonly object gate = new();
  private readonly object running = new();
  private readonly Action run;
  private readonly TimeSpan quiet;
  private readonly TimeSpan mostWait;
  private readonly TimeProvider time;
  private readonly ITimer timer;
  private DateTimeOffset? firstPoke;
  private bool disposed;

  public QuietRunner(Action run, TimeSpan quiet, TimeSpan mostWait, TimeProvider? time = null)
  {
    ArgumentNullException.ThrowIfNull(run);
    this.run = run;
    this.quiet = quiet;
    this.mostWait = mostWait < quiet ? quiet : mostWait;
    this.time = time ?? TimeProvider.System;
    timer = this.time.CreateTimer(_ => Fire(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
  }

  /// <summary>Something changed: the action runs after a quiet period, or once the longest wait is reached.</summary>
  public void Poke()
  {
    lock (gate)
    {
      if (disposed)
      {
        return;
      }

      var at = time.GetUtcNow();
      firstPoke ??= at;
      var due = Min(quiet, firstPoke.Value + mostWait - at);
      timer.Change(due < TimeSpan.Zero ? TimeSpan.Zero : due, Timeout.InfiniteTimeSpan);
    }
  }

  private void Fire()
  {
    lock (gate)
    {
      if (disposed || firstPoke is null)
      {
        return;
      }

      firstPoke = null;
    }

    // A poke while this runs fires again once it is done, never beside it.
    lock (running)
    {
      run();
    }
  }

  public void Dispose()
  {
    lock (gate)
    {
      disposed = true;
      timer.Dispose();
    }
  }

  private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
