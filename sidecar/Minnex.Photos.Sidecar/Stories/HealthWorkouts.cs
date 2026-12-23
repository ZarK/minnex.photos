using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Client;
using Minnex.Photos.Pipeline;
using Minnex.User.Client;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The workouts of Minnex Health over its API (<c>health.workouts.list</c>, <c>health.workouts.get</c>,
/// <c>health.routes.get</c>, <c>health.profiles.get</c>): loopback HTTP on the URL of its app record, with the token
/// of its token file. A client follows Health when it restarts on another port.
/// </summary>
public sealed class HealthApi : HubApi
{
  public const string App = "health";

  /// <summary>The most points a route answer holds (Health's own limit).</summary>
  public const int MostRoutePoints = 50_000;

  public HealthApi(NodeEndpoint endpoint, HubApiOptions? options = null) : base(App, endpoint, options)
  {
  }

  /// <summary>One page of the workouts in Health's order; <c>next</c> of the answer goes on as the cursor.</summary>
  public Task<JsonObject> WorkoutsAsync(string? cursor, int limit, CancellationToken cancellationToken)
  {
    var input = new JsonObject { ["limit"] = limit };
    if (cursor is not null)
    {
      input["cursor"] = cursor;
    }

    return CallAsync("workouts.list", input, cancellationToken);
  }

  /// <summary>One workout with its laps; null when Health has no such workout.</summary>
  public Task<JsonObject?> WorkoutAsync(string workoutId, CancellationToken cancellationToken) =>
      FindAsync("workouts.get", new JsonObject { ["workoutId"] = workoutId }, cancellationToken);

  /// <summary>The whole route of one workout; null when Health has no such workout.</summary>
  public Task<JsonObject?> RouteAsync(string workoutId, CancellationToken cancellationToken) =>
      FindAsync("routes.get", new JsonObject { ["workoutId"] = workoutId, ["maxPoints"] = MostRoutePoints }, cancellationToken);

  /// <summary>The profile of Health's data: its dataset, date range and the counts of its records.</summary>
  public Task<JsonObject> ProfileAsync(CancellationToken cancellationToken) => CallAsync("profiles.get", new JsonObject(), cancellationToken);

  private async Task<JsonObject> CallAsync(string capability, JsonObject input, CancellationToken cancellationToken) =>
      await SendAsync(HttpMethod.Post, $"/api/v1/health.{capability}", input, cancellationToken).ConfigureAwait(false) as JsonObject
      ?? throw new HubApiException(200, "rejected", $"Minnex Health answered health.{capability} with no object.");

  private async Task<JsonObject?> FindAsync(string capability, JsonObject input, CancellationToken cancellationToken)
  {
    try
    {
      return await CallAsync(capability, input, cancellationToken).ConfigureAwait(false);
    }
    catch (HubApiException ex) when (ex.Status == 404 && ex.Code == "not_found")
    {
      return null;
    }
  }
}

/// <summary>Minnex Health cannot be reached now: it is not installed, does not run, or does not answer. What was read stays.</summary>
public sealed class HealthAbsentException(string message) : Exception(message);

/// <summary>
/// The way to Minnex Health. Health is an app the user starts, not a service Photos starts: it is used when its app
/// record says it runs and it answers. A client is kept while Health answers, and found again from the app record
/// when it does not.
/// </summary>
public sealed class HealthLink : IDisposable
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

  private readonly string apps;
  private readonly object gate = new();
  private HealthApi? api;
  private bool disposed;

  /// <param name="apps">The apps folder; by default the one of this user.</param>
  public HealthLink(string? apps = null)
  {
    this.apps = apps ?? Minnex.Node.Client.MinnexFolders.For(HealthApi.App).Apps;
  }

  public void Dispose()
  {
    lock (gate)
    {
      disposed = true;
      api?.Dispose();
      api = null;
    }
  }

  /// <summary>Runs a call on Health. A call that cannot reach it ends as <see cref="HealthAbsentException"/> with the reason.</summary>
  public async Task<T> CallAsync<T>(Func<HealthApi, Task<T>> call, CancellationToken cancellationToken)
  {
    var client = await OpenAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      return await call(client).ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is HttpRequestException or HubApiException { Status: 503 } || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
    {
      Forget(client);
      throw new HealthAbsentException(ex is HubApiException ? ex.Message : $"Minnex Health does not answer ({ex.Message}).");
    }
  }

  /// <summary>The same call for a stage item, which waits for the answer.</summary>
  public T Call<T>(Func<HealthApi, Task<T>> call, CancellationToken cancellationToken) =>
      CallAsync(call, cancellationToken).GetAwaiter().GetResult();

  private async Task<HealthApi> OpenAsync(CancellationToken cancellationToken)
  {
    lock (gate)
    {
      if (disposed)
      {
        throw new HealthAbsentException("Minnex Health is no longer used by this engine.");
      }

      if (api is not null)
      {
        return api;
      }
    }

    var found = await ServiceLauncher.ProbeAsync(apps, HealthApi.App, cancellationToken: cancellationToken).ConfigureAwait(false);
    if (found.State != "running")
    {
      throw new HealthAbsentException($"Minnex Health does not run ({found.Reason ?? found.State}).");
    }

    var opened = new HealthApi(found.Endpoint!, new HubApiOptions { Timeout = CallTimeout, Reconnect = ReconnectAsync });
    lock (gate)
    {
      if (disposed || api is not null)
      {
        opened.Dispose();
        return api ?? throw new HealthAbsentException("Minnex Health is no longer used by this engine.");
      }

      return api = opened;
    }
  }

  private async Task<NodeEndpoint> ReconnectAsync(CancellationToken cancellationToken)
  {
    var found = await ServiceLauncher.ProbeAsync(apps, HealthApi.App, cancellationToken: cancellationToken).ConfigureAwait(false);
    return found.State == "running"
        ? found.Endpoint!
        : throw new HubApiException(503, "unavailable", $"Minnex Health does not run ({found.Reason ?? found.State}).");
  }

  private void Forget(HealthApi failed)
  {
    lock (gate)
    {
      if (ReferenceEquals(api, failed))
      {
        api = null;
        failed.Dispose();
      }
    }
  }
}

/// <summary>
/// The reference to a workout of Minnex Health that stands where a track import has a file path: <c>health:</c> and
/// Health's id of the workout.
/// </summary>
internal static class HealthWorkoutRef
{
  public const string Prefix = "health:";

  public static string PathOf(string workoutId) => Prefix + workoutId;

  /// <summary>Health's id of the workout a reference names; null for a path that is no reference.</summary>
  public static string? IdOf(string? path) =>
      path is not null && path.StartsWith(Prefix, StringComparison.Ordinal) && path.Length > Prefix.Length ? path[Prefix.Length..] : null;
}

/// <summary>
/// Turns what Minnex Health says of one workout into a workout source: its times, UTC offset, sport, numbers and
/// route. Health holds the device's own numbers, so its totals count as the recorder's; the route is the one Health
/// keeps for the workout. A value Health does not have is null, and stays null in the route's points.
/// </summary>
internal static class HealthWorkoutReader
{
  /// <summary>What a workout of Health says, without the part that changes by itself (<c>awayKm</c>, how far from home).</summary>
  public static string Signature(JsonObject workout) =>
      Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(workout, skip: "awayKm"))).AsSpan(0, 16));

  /// <summary>The key of the content of a workout: what it says and the points of its route.</summary>
  public static string ContentKey(JsonObject workout, JsonArray? route)
  {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    hash.AppendData(Encoding.UTF8.GetBytes(Canonical(workout, skip: "awayKm")));
    hash.AppendData([0]);
    if (route is not null)
    {
      hash.AppendData(Encoding.UTF8.GetBytes(Canonical(route)));
    }

    return "track_file_" + Convert.ToHexStringLower(hash.GetHashAndReset());
  }

  /// <summary>The source of a workout; null when it has no start and end.</summary>
  /// <param name="zones">Works out the offset of a workout that records none; null takes offset 0.</param>
  public static WorkoutSource? Source(JsonObject workout, JsonArray? route, string fileKey, TrackTimeZones? zones = null)
  {
    if (Text(workout["entityId"]) is not { } id || Time(workout["startUtc"]) is not { } start || Time(workout["endUtc"]) is not { } end || end < start)
    {
      return null;
    }

    int? offset = Number(workout["utcOffsetMin"]) is { } minutes && Math.Abs(minutes) <= 18 * 60 ? (int)Math.Round(minutes) : null;
    var sport = WorkoutSports.FromName(Text(workout["sport"]));
    var indoor = workout["indoor"] is JsonValue flag && flag.TryGetValue<bool>(out var inside) ? inside : (bool?)null;
    var name = Text(workout["name"]);
    var parsed = new ParsedTrack(
        TrackFormat.Health,
        name,
        Text(workout["sport"]),
        Points(route, start),
        StatedStartUtc: start,
        StatedEndUtc: end,
        Session: new TrackSessionTotals(
            start,
            Number(workout["distanceM"]),
            (end - start).TotalSeconds,
            Number(workout["ascentM"]),
            Whole(workout["meanHeartRateBpm"]),
            Whole(workout["maxHeartRateBpm"])))
    {
      Sport = sport is null ? null : WorkoutSports.WithPlace(sport, indoor),
      Indoor = indoor,
      Identity = new TrackIdentity([ExternalIdOf(id)], RecordedOffsetMinutes: offset),
    };
    var recorder = workout["sourceApps"] is JsonArray apps ? Text(apps.FirstOrDefault()) : null;
    return TrackFiles.Source(
        parsed,
        new TrackFileContext(fileKey, HealthWorkoutRef.PathOf(id), zones is null ? (_, _) => 0 : zones.OffsetAt, zones is null ? null : zones.OnLand),
        fileKey,
        name ?? id,
        NameKind.Generated,
        WorkoutAppLabels.Recorder(recorder, "Minnex Health"),
        id,
        energyKcal: Number(workout["activeEnergyKcal"]) is > 0 and { } kcal ? (int)Math.Round(kcal) : null);
  }

  /// <summary>The id other exports of the same session can carry for a workout of Health.</summary>
  public static string ExternalIdOf(string workoutId) => "health:" + workoutId;

  private static List<TrackPoint> Points(JsonArray? route, DateTime start)
  {
    var points = new List<TrackPoint>(route?.Count ?? 0);
    foreach (var point in route ?? [])
    {
      if (point is JsonObject fields && Number(fields["seconds"]) is { } seconds)
      {
        points.Add(new TrackPoint(
            start.AddSeconds(seconds),
            Number(fields["latitude"]),
            Number(fields["longitude"]),
            Number(fields["elevation"]),
            Whole(fields["heartRate"]),
            Number(fields["metresAlong"])));
      }
    }

    return points;
  }

  /// <summary>The JSON of a node with its properties in name order, so the same content always has the same text.</summary>
  private static string Canonical(JsonNode? node, string? skip = null)
  {
    var text = new StringBuilder();
    Write(text, node, skip);
    return text.ToString();
  }

  private static void Write(StringBuilder text, JsonNode? node, string? skip)
  {
    switch (node)
    {
      case JsonObject fields:
        text.Append('{');
        foreach (var field in fields.Where(field => field.Key != skip).OrderBy(field => field.Key, StringComparer.Ordinal))
        {
          text.Append(JsonSerializer.Serialize(field.Key)).Append(':');
          Write(text, field.Value, null);
          text.Append(',');
        }

        text.Append('}');
        break;
      case JsonArray items:
        text.Append('[');
        foreach (var item in items)
        {
          Write(text, item, null);
          text.Append(',');
        }

        text.Append(']');
        break;
      default:
        text.Append(node?.ToJsonString() ?? "null");
        break;
    }
  }

  private static string? Text(JsonNode? node) =>
      node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

  private static double? Number(JsonNode? node) =>
      node is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) ? number : null;

  private static int? Whole(JsonNode? node) => Number(node) is > 0 and { } number ? (int)Math.Round(number) : null;

  private static DateTime? Time(JsonNode? node) =>
      Text(node) is { } text && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc)
          ? DateTime.SpecifyKind(utc, DateTimeKind.Utc)
          : null;
}

/// <summary>
/// The <c>read_tracks</c> item that names a workout of Minnex Health. Health is asked for the workout; one that has
/// not changed since it was read (what it says is the same) is not read again, and its route is not asked for. One
/// that Health no longer has goes with its sources, the way a track file that changed to other content lets the old
/// go. When Health cannot be reached the item says why and what was read stays.
/// </summary>
internal static class HealthWorkoutReads
{
  public static ItemOutcome Read(HealthLink? health, string workoutId, StageLaneContext context, string seenAt, Func<TrackTimeZones> zones, CancellationToken cancellationToken)
  {
    if (health is null)
    {
      return Absent("Minnex Health is not part of this engine.");
    }

    var path = HealthWorkoutRef.PathOf(workoutId);
    var pathKey = ReadTracksStageExecutor.PathKey(path);
    JsonObject? answer;
    try
    {
      answer = health.Call(api => api.WorkoutAsync(workoutId, cancellationToken), cancellationToken);
    }
    catch (HealthAbsentException ex)
    {
      return Absent(ex.Message);
    }
    catch (HubApiException ex)
    {
      return new ItemOutcome(new StageExecutionResult(false, ErrorMessage: $"Minnex Health could not give the workout: {ex.Message}"));
    }

    if (answer is null)
    {
      return new ItemOutcome(ReadTracksStageExecutor.Result("gone", 0), command => ReadTracksStageExecutor.RemovePath(command, pathKey));
    }

    if (answer["workout"] is not JsonObject workout)
    {
      return new ItemOutcome(new StageExecutionResult(false, ErrorMessage: "Minnex Health gave no workout."));
    }

    var signature = HealthWorkoutReader.Signature(workout);
    if (ReadTracksStageExecutor.Seen(context.DatabasePath, pathKey, 0, 0, signature) is { } unchanged)
    {
      return new ItemOutcome(ReadTracksStageExecutor.Result(unchanged.State, unchanged.Sources));
    }

    JsonArray? route = null;
    if (workout["hasRoute"] is JsonValue hasRoute && hasRoute.TryGetValue<bool>(out var recorded) && recorded)
    {
      try
      {
        route = health.Call(api => api.RouteAsync(workoutId, cancellationToken), cancellationToken)?["points"] as JsonArray;
      }
      catch (HealthAbsentException ex)
      {
        return Absent(ex.Message);
      }
      catch (HubApiException ex)
      {
        return new ItemOutcome(new StageExecutionResult(false, ErrorMessage: $"Minnex Health could not give the route: {ex.Message}"));
      }
    }

    var fileKey = HealthWorkoutReader.ContentKey(workout, route);
    var pathRow = new ReadTracksStageExecutor.PathRow(pathKey, path, fileKey, 0, 0, signature, seenAt);
    if (ReadTracksStageExecutor.Content(context.DatabasePath, fileKey) is { } known)
    {
      return new ItemOutcome(ReadTracksStageExecutor.Result(known.State, known.Sources), command => ReadTracksStageExecutor.StorePath(command, pathRow));
    }

    var source = HealthWorkoutReader.Source(workout, route, fileKey, zones());
    var state = source is null ? "no_workout" : "read";
    IReadOnlyList<WorkoutSource> sources = source is null ? [] : [source];
    var size = Encoding.UTF8.GetByteCount(workout.ToJsonString()) + (route is null ? 0 : Encoding.UTF8.GetByteCount(route.ToJsonString()));
    return new ItemOutcome(
        ReadTracksStageExecutor.Result(state, sources.Count),
        command =>
        {
          ReadTracksStageExecutor.StoreContent(command, fileKey, TrackFiles.NameOf(TrackFormat.Health), size, state, source is null ? "The workout has no start and end." : null, seenAt, context.JobId, sources, []);
          ReadTracksStageExecutor.StorePath(command, pathRow);
        });
  }

  private static ItemOutcome Absent(string reason) => new(new StageExecutionResult(false, BlockedReason: reason, ErrorMessage: reason));
}
