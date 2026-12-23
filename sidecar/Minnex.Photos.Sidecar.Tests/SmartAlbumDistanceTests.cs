using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Node.Runtime;
using Minnex.Photos.Sidecar;

/// <summary>
/// End-to-end tests for saving, updating, clearing, resolving aliases, and evaluating a <c>distance</c> filter on
/// smart albums, plus rejecting <c>distance</c> on fixed albums and malformed payloads.
/// </summary>
internal static class SmartAlbumDistanceTests
{
  public static async Task RunAsync()
  {
    await SmartAlbumDistanceCreateUpdateAliasAndUnavailableAsync();
    LegacyAlbumsTableMigratesDistanceColumn();
    Console.WriteLine("SmartAlbumDistanceTests passed.");
  }

  private static async Task SmartAlbumDistanceCreateUpdateAliasAndUnavailableAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var anchor = library.AddItem("anchor", "2024/anchor.jpg", "2024-06-15T12:00:00", precision: "datetime", latitude: 59.9075, longitude: 10.7531);
    var close2024 = library.AddItem("close2024", "2024/close2024.jpg", "2024-06-15T12:15:00", precision: "datetime", latitude: 59.9076, longitude: 10.7531);
    var close2023 = library.AddItem("close2023", "2023/close2023.jpg", "2023-06-15T12:15:00", precision: "datetime", latitude: 59.9076, longitude: 10.7531);
    var far2024 = library.AddItem("far2024", "2024/far2024.jpg", "2024-06-15T12:15:00", precision: "datetime", latitude: 59.9076, longitude: 10.7531);
    var noDescriptor = library.AddItem("nodesc", "2024/nodesc.jpg", "2024-06-15T12:00:00", precision: "datetime");
    var mergedInto = library.AddItem("older_target", "2024/older.jpg", "2024-06-15T11:55:00", precision: "datetime", latitude: 59.9075, longitude: 10.7531);

    library.Execute("UPDATE minnex_items SET created_at = '2026-01-01T00:00:00.000Z' WHERE id = $id;", ("$id", mergedInto.Id));
    library.Execute("UPDATE minnex_items SET created_at = '2026-01-02T00:00:00.000Z' WHERE id = $id;", ("$id", anchor.Id));

    var e0 = UnitVector(1f, 0f);
    var near = UnitVector(0.95f, (float)Math.Sqrt(1.0 - 0.9025));
    var e1 = UnitVector(0f, 1f);
    WriteDescriptor(library, anchor.Id, e0);
    WriteDescriptor(library, mergedInto.Id, e0);
    WriteDescriptor(library, close2024.Id, near);
    WriteDescriptor(library, close2023.Id, near);
    WriteDescriptor(library, far2024.Id, e1);
    library.MarkAllChecked();

    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var http = sidecar.Http;

    // 1. Smart album with both distance AND year 2024 selection holds only photos meeting both.
    var created = await PostIntentAsync(http, "albums.create", Array.Empty<string>(), new
    {
      name = "Close in 2024",
      kind = "smart",
      selections = new { date = new { selected = new[] { new { id = "date:2024", label = "2024" } }, excluded = Array.Empty<object>() } },
      distance = new { minnexItemId = anchor.Id, picture = 0.25 },
    });
    var smartId = created["created"]!["albumId"]!.GetValue<string>();

    var list1 = await GetJsonAsync(http, "/api/app/albums");
    var album1 = FindAlbum(list1, smartId);
    Require(album1["distance"]!["minnexItemId"]!.GetValue<string>() == anchor.Id, "Album list returns saved distance anchor.");
    Require(Math.Abs(album1["distance"]!["picture"]!.GetValue<double>() - 0.25) < 1e-9, "Album list returns saved picture distance.");
    var members1 = await AlbumMembersAsync(http, smartId);
    Require(
        members1.Contains(anchor.Ordinal) && members1.Contains(close2024.Ordinal) && members1.Contains(mergedInto.Ordinal)
            && !members1.Contains(close2023.Ordinal) && !members1.Contains(far2024.Ordinal) && !members1.Contains(noDescriptor.Ordinal),
        $"Smart album should intersect distance and 2024 selection; got [{string.Join(", ", members1)}].");
    Require(album1["itemCount"]!.GetValue<int>() == members1.Length, "Album list itemCount matches album query count.");

    // 2. Updating distance to null removes it: now far2024 and noDescriptor (all 2024 photos) appear.
    await PostIntentAsync(http, "albums.update", new[] { smartId }, new { distance = (object?)null });
    var list2 = await GetJsonAsync(http, "/api/app/albums");
    var album2 = FindAlbum(list2, smartId);
    Require(album2["distance"] is null, "Setting distance to null removes it from album list.");
    var members2 = await AlbumMembersAsync(http, smartId);
    Require(members2.Contains(far2024.Ordinal) && members2.Contains(noDescriptor.Ordinal), "Without distance, all 2024 photos match.");

    // 3. Updating distance back with a merged-away photo resolves through its alias on read and query.
    await PostIntentAsync(http, "albums.update", new[] { smartId }, new { distance = new { minnexItemId = anchor.Id, picture = 0.25 } });
    var join = await PostIntentAsync(http, "minnexItems.addCopies", new[] { anchor.Id }, new { minnexItemIds = new[] { mergedInto.Id } }, "distance_filter");
    Require(join["created"]!["minnexItemId"]!.GetValue<string>() == mergedInto.Id, "Older mergedInto survives.");

    // Wait briefly or query immediately: alias resolution works on both /albums and /query.
    var list3 = await GetJsonAsync(http, "/api/app/albums");
    var album3 = FindAlbum(list3, smartId);
    Require(album3["distance"]!["minnexItemId"]!.GetValue<string>() == mergedInto.Id, "Album list resolves merged-away anchor id through alias.");
    var members3 = await AlbumMembersAsync(http, smartId);
    Require(members3.Contains(mergedInto.Ordinal) && members3.Contains(close2024.Ordinal) && !members3.Contains(far2024.Ordinal),
        $"Merged-away anchor still evaluates smart album through alias; got [{string.Join(", ", members3)}].");

    // 4. Smart album whose distance is unavailable (anchor has no descriptor) holds 0 photos instead of failing.
    var unavailableCreated = await PostIntentAsync(http, "albums.create", Array.Empty<string>(), new
    {
      name = "Unavailable distance",
      kind = "smart",
      distance = new { minnexItemId = noDescriptor.Id, picture = 0.598908 },
    });
    var unavailableId = unavailableCreated["created"]!["albumId"]!.GetValue<string>();
    var list4 = await GetJsonAsync(http, "/api/app/albums");
    var unavailableAlbum = FindAlbum(list4, unavailableId);
    Require(unavailableAlbum["itemCount"]!.GetValue<int>() == 0, "Unavailable distance leaves smart album empty in album list.");
    var members4 = await AlbumMembersAsync(http, unavailableId);
    Require(members4.Length == 0, "Unavailable distance returns 0 members in album query.");

    // 5. Fixed album refuses distance on create and update.
    await ExpectValidationErrorAsync(http, "albums.create", Array.Empty<string>(), new
    {
      name = "Fixed bad",
      kind = "fixed",
      minnexItemIds = new[] { close2024.Id },
      distance = new { minnexItemId = close2024.Id, picture = 0.5 },
    }, "payload.distance", "A fixed album keeps minnex items, not filters.");

    var fixedCreated = await PostIntentAsync(http, "albums.create", Array.Empty<string>(), new
    {
      name = "Fixed ok",
      kind = "fixed",
      minnexItemIds = new[] { close2024.Id },
    });
    var fixedId = fixedCreated["created"]!["albumId"]!.GetValue<string>();
    await ExpectValidationErrorAsync(http, "albums.update", new[] { fixedId }, new
    {
      distance = new { minnexItemId = close2024.Id, picture = 0.5 },
    }, "payload.distance", "Only a smart album keeps filters; save a filtered fixed album as a new album.");

    // 6. Malformed distance payloads fail validation under payload.distance.*
    await ExpectValidationErrorAsync(http, "albums.create", Array.Empty<string>(), new
    {
      name = "Bad picture",
      kind = "smart",
      distance = new { minnexItemId = close2024.Id, picture = 3.0 },
    }, "payload.distance.picture");
    await ExpectValidationErrorAsync(http, "albums.create", Array.Empty<string>(), new
    {
      name = "Bad time",
      kind = "smart",
      distance = new { minnexItemId = close2024.Id, picture = 0.5, timeSeconds = -10 },
    }, "payload.distance.timeSeconds");
    await ExpectValidationErrorAsync(http, "albums.create", Array.Empty<string>(), new
    {
      name = "Bad pos",
      kind = "smart",
      distance = new { minnexItemId = close2024.Id, picture = 0.5, positionMetres = -1.0 },
    }, "payload.distance.positionMetres");
    await ExpectValidationErrorAsync(http, "albums.create", Array.Empty<string>(), new
    {
      name = "Bad shape",
      kind = "smart",
      distance = "not-an-object",
    }, "payload.distance");
  }

  private static async Task<int[]> AlbumMembersAsync(HttpClient http, string albumId)
  {
    var body = System.Text.Json.JsonSerializer.Serialize(new { scope = new { albumId } });
    using var response = await http.PostAsync("/api/app/query", new StringContent(body, Encoding.UTF8, "application/json"));
    var text = await response.Content.ReadAsStringAsync();
    Require(response.StatusCode == HttpStatusCode.OK, $"query expected 200, got {(int)response.StatusCode}: {text}");
    var node = JsonNode.Parse(text)!;
    return node["columns"]!["members"]!.AsArray().Select(n => n!.GetValue<int>()).ToArray();
  }

  private static JsonNode FindAlbum(JsonNode list, string albumId) =>
      list["albums"]!.AsArray().First(a => a!["id"]!.GetValue<string>() == albumId)!;

  private static async Task<JsonNode> PostIntentAsync(HttpClient http, string command, IReadOnlyList<string> targets, object payload, string surface = "albums")
  {
    var body = System.Text.Json.JsonSerializer.Serialize(new { targets, payload, surface });
    using var response = await http.PostAsync($"/api/app/intent/{command}", new StringContent(body, Encoding.UTF8, "application/json"));
    var text = await response.Content.ReadAsStringAsync();
    Require(response.StatusCode == HttpStatusCode.OK, $"{command} expected 200, got {(int)response.StatusCode}: {text}");
    return JsonNode.Parse(text)!;
  }

  private static async Task ExpectValidationErrorAsync(HttpClient http, string command, IReadOnlyList<string> targets, object payload, string expectedField, string? expectedMessage = null)
  {
    var body = System.Text.Json.JsonSerializer.Serialize(new { targets, payload, surface = "albums" });
    using var response = await http.PostAsync($"/api/app/intent/{command}", new StringContent(body, Encoding.UTF8, "application/json"));
    var text = await response.Content.ReadAsStringAsync();
    Require(response.StatusCode == HttpStatusCode.BadRequest, $"{command} expected 400 for {expectedField}, got {(int)response.StatusCode}: {text}");
    var error = JsonNode.Parse(text)!["error"]!;
    var field = error["details"]?["field"]?.GetValue<string>();
    var message = error["message"]?.GetValue<string>();
    Require(field == expectedField, $"Expected validation field '{expectedField}', got '{field}' ({text}).");
    if (expectedMessage is not null)
    {
      Require(message == expectedMessage, $"Expected validation message '{expectedMessage}', got '{message}'.");
    }
  }

  private static async Task<JsonNode> GetJsonAsync(HttpClient http, string path)
  {
    using var response = await http.GetAsync(path);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.StatusCode == HttpStatusCode.OK, $"GET {path} expected 200, got {(int)response.StatusCode}: {text}");
    return JsonNode.Parse(text)!;
  }

  private static float[] UnitVector(float c0, float c1)
  {
    var vector = new float[CopyDescriptorEncoder.Dimensions];
    vector[0] = c0;
    vector[1] = c1;
    ImageEmbeddingMath.NormalizeInPlace(vector);
    return vector;
  }

  private static void WriteDescriptor(LibraryViewTestLibrary library, string minnexItemId, float[] vector)
  {
    var quantized = ImageEmbeddingMath.Quantize(vector);
    var bytes = quantized.Select(value => unchecked((byte)value)).ToArray();
    library.Execute(
        """
        INSERT INTO copy_descriptors (minnex_item_id, state, model_id, dimension, descriptor, source_revision_id, source_tier, stage_version, read_at)
        VALUES ($id, 'read', $model, $dim, $blob, $rev, 'medium', 1, '2026-01-01T00:00:00.000Z');
        """,
        ("$id", minnexItemId),
        ("$model", ModelCatalog.CopyNceId),
        ("$dim", bytes.Length),
        ("$blob", bytes),
        ("$rev", library.RevisionOf(minnexItemId)));
  }

  private static void LegacyAlbumsTableMigratesDistanceColumn()
  {
    using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        CREATE TABLE albums (
            id TEXT PRIMARY KEY,
            name TEXT,
            folder_id TEXT,
            position INTEGER,
            kind TEXT CHECK (kind IS NULL OR kind IN ('smart', 'fixed')),
            query TEXT CHECK (query IS NULL OR json_valid(query)),
            group_by TEXT,
            layout TEXT,
            sort TEXT,
            state TEXT CHECK (state IS NULL OR state IN ('active', 'deleted')),
            source TEXT CHECK (source IS NULL OR source IN ('apple_photos')),
            apple_uuid TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        INSERT INTO albums (id, name, kind, state, created_at, updated_at)
        VALUES ('album_legacy', 'Legacy', 'smart', 'active', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        """;
    command.ExecuteNonQuery();

    LibrarySchema.Apply(command);

    command.CommandText = "UPDATE albums SET distance = '{\"minnexItemId\":\"minnex_item_1\",\"picture\":0.5}' WHERE id = 'album_legacy'; SELECT distance FROM albums WHERE id = 'album_legacy';";
    var stored = command.ExecuteScalar() as string;
    Require(stored == "{\"minnexItemId\":\"minnex_item_1\",\"picture\":0.5}", $"Migrated albums table accepts distance JSON; got '{stored}'.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
