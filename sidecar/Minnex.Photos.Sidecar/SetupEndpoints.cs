using System.Text.Json;
using Minnex.Node.Runtime;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What the engine cannot do until a pack is installed (docs/setup-resources.md lists the packs), for the offline map,
/// for place search and for the sensitivity check. An answer is kept a few seconds and shared by every page that asks
/// meanwhile, so pages that ask often never make the engine read the library again and again. Reading it never starts
/// Minnex Node; <see cref="CheckAsync"/> (Check again) does, by the launcher's rules, and reads anew. Either loads the
/// geodata from the packs as they are now; neither needs a restart.
/// </summary>
internal sealed class SetupStatus
{
  /// <summary>How long an answer is kept.</summary>
  public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

  /// <summary>How long Check again waits for Minnex Node to start.</summary>
  public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);

  private readonly Func<CancellationToken, Task<NodePacks>> list;
  private readonly Func<CancellationToken, Task> start;
  private readonly GeodataService geodata;
  private readonly ModelRegistry models;
  private readonly string databasePath;
  private readonly Func<int?> library;
  private readonly TimeSpan fresh;
  private readonly object gate = new();
  private (object Answer, long At, bool SensitivityEnabled)? kept;
  private Task<object>? reading;
  private Task<object>? checking;

  /// <param name="list">The packs Node lists now, without starting it.</param>
  /// <param name="start">Starts Node when it does not run.</param>
  /// <param name="library">How many photos the Library holds; null to count the active photos in the database.</param>
  public SetupStatus(Func<CancellationToken, Task<NodePacks>> list, Func<CancellationToken, Task> start, GeodataService geodata, ModelRegistry models, string databasePath, Func<int?>? library = null, TimeSpan? fresh = null)
  {
    this.list = list;
    this.start = start;
    this.geodata = geodata;
    this.models = models;
    this.databasePath = databasePath;
    this.library = library ?? (() => null);
    this.fresh = fresh ?? Fresh;
  }

  /// <summary>The answer: kept from a moment ago, the one being made now, or a new one.</summary>
  public Task<object> ReadAsync()
  {
    lock (gate)
    {
      if (kept is { } answer
          && Environment.TickCount64 - answer.At < fresh.TotalMilliseconds
          && answer.SensitivityEnabled == ReadSensitivityEnabled())
      {
        return Task.FromResult(answer.Answer);
      }

      return reading ??= Keep(Task.Run(async () =>
      {
        using var _ = PipelineSqlite.BeginBackgroundScope();
        return await MakeAsync().ConfigureAwait(false);
      }));
    }
  }

  /// <summary>Check again: Minnex Node is looked for at once (and started when none runs), then a new answer is made. One at a time.</summary>
  public Task<object> CheckAsync()
  {
    lock (gate)
    {
      return checking ??= Task.Run(async () =>
      {
        using var _ = PipelineSqlite.BeginBackgroundScope();
        try
        {
          using var timeout = new CancellationTokenSource(StartTimeout);
          await start(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
          Console.WriteLine($"Minnex Node could not be started: {ex.Message}");
        }

        var (answer, sensitivityEnabled) = await MakeAsync().ConfigureAwait(false);
        lock (gate)
        {
          kept = (answer, Environment.TickCount64, sensitivityEnabled);
          checking = null;
        }

        return answer;
      });
    }
  }

  /// <summary>Forgets the answer kept, for a change the next reader must see.</summary>
  public void Forget()
  {
    lock (gate)
    {
      kept = null;
    }
  }

  private Task<object> Keep(Task<(object Answer, bool SensitivityEnabled)> made) => made.ContinueWith(done =>
  {
    lock (gate)
    {
      reading = null;
      if (done.IsCompletedSuccessfully)
      {
        kept = (done.Result.Answer, Environment.TickCount64, done.Result.SensitivityEnabled);
      }
    }

    return done.GetAwaiter().GetResult().Answer;
  }, TaskScheduler.Default);

  private bool ReadSensitivityEnabled()
  {
    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      return SensitivitySettingsStore.Read(connection).Checking;
    }
    catch (SqliteException)
    {
      return false;
    }
  }

  private async Task<(object Answer, bool SensitivityEnabled)> MakeAsync()
  {
    var listing = await list(CancellationToken.None).ConfigureAwait(false);
    // A pack installed or removed since the geodata was loaded: it is loaded from the packs as they are now.
    geodata.Refresh(listing.Packs is null ? null : GeodataFolders.OfPacks(listing.Packs.Where(pack => pack.Folder is not null).ToDictionary(pack => pack.Id, pack => pack.Folder!, StringComparer.Ordinal)));
    var sensitivityEnabled = ReadSensitivityEnabled();
    var sensitivity = sensitivityEnabled
        ? SetupNeeds.ForSensitivity(listing, id => SetupNeeds.ModelFiles(models, id))
        : SetupNeeds.ReadyNeed(SetupNeeds.Sensitivity);
    var answer = (object)new
    {
      node = new { reachable = listing.Packs is not null, state = listing.Node, problem = listing.Problem },
      map = SetupNeeds.ForMap(listing, GeodataService.PackProblem),
      places = SetupNeeds.ForPlaces(listing, GeodataService.PackProblem),
      sensitivity = new
      {
        need = sensitivity,
        // How many photos the Library holds. Nothing here says how far the check has come: only Activity's job does.
        progress = new { photos = library() ?? LibraryPhotos.Count(databasePath) },
      },
      docs = "docs/setup-resources.md",
    };
    return (answer, sensitivityEnabled);
  }
}

/// <summary>
/// REST routes of what the engine cannot do until a pack is installed: GET /api/app/setup/status (<see cref="SetupStatus"/>)
/// and POST /api/app/setup/check (Check again).
/// </summary>
public static class SetupEndpoints
{
  internal static WebApplication MapSetupEndpoints(this WebApplication app, SetupStatus status)
  {
    app.MapMethods("/api/app/setup/status", [HttpMethods.Get, HttpMethods.Head], async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-cache";
      return Results.Json(await status.ReadAsync());
    });

    app.MapPost("/api/app/setup/check", async () => Results.Json(await status.CheckAsync()));
    return app;
  }

  internal static WebApplication MapFirstRunSetupEndpoints(this WebApplication app, FirstRunSetupService firstRun)
  {
    app.MapMethods("/api/app/setup/onboarding", [HttpMethods.Get, HttpMethods.Head], async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      return Results.Json(await firstRun.GetOnboardingAsync(context.RequestAborted));
    });

    app.MapMethods("/api/app/setup/downloads", [HttpMethods.Get, HttpMethods.Head], async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      return Results.Json(await firstRun.GetDownloadSummaryAsync(context.RequestAborted));
    });

    app.MapPost("/api/app/setup/check-location", (HttpContext context, CheckLocationRequest? request) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var key = string.Equals(request?.Key, "packs", StringComparison.Ordinal) ? "packs" : "data";
      if (!LocationCheckService.TryValidateCandidatePath(request?.Path, out var normalized, out var error))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_path", error);
      }

      return Results.Json(LocationCheckService.Evaluate(key, normalized));
    });

    app.MapPost("/api/app/setup/locations", async (HttpContext context, UpdateLocationRequest? request) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var key = string.Equals(request?.Key, "packs", StringComparison.Ordinal) ? "packs" : "data";
      try
      {
        return Results.Json(await firstRun.UpdateLocationAsync(key, request?.Path, context.RequestAborted));
      }
      catch (ArgumentException ex)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_path", ex.Message);
      }
      catch (InvalidOperationException ex)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status503ServiceUnavailable, "location_move_failed", ex.Message);
      }
    });

    app.MapPost("/api/app/setup/complete", async (HttpContext context, CompleteSetupRequest? request) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var result = await firstRun.CompleteSetupAsync(request ?? new CompleteSetupRequest(null, null, null, null), context.RequestAborted);
      return Results.Json(result);
    });

    app.MapPost("/api/app/setup/features/{featureId}/install", async (HttpContext context, string featureId, FeatureActionRequest? request) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var (statusCode, body) = await firstRun.InstallFeatureAsync(featureId, request?.Regions, context.RequestAborted, request?.OptionalPacks);
      return Results.Json(body, statusCode: statusCode);
    });

    app.MapPost("/api/app/setup/features/{featureId}/cancel", async (HttpContext context, string featureId, FeatureActionRequest? request) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var (statusCode, body) = await firstRun.CancelFeatureAsync(featureId, request?.Regions, context.RequestAborted, request?.OptionalPacks);
      return Results.Json(body, statusCode: statusCode);
    });

    app.MapDelete("/api/app/setup/features/{featureId}", async (HttpContext context, string featureId) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var regionParam = context.Request.Query["region"].Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r!).ToArray();
      var optParam = context.Request.Query["optionalPack"].Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!).ToArray();
      var (statusCode, body) = await firstRun.RemoveFeatureAsync(
          featureId,
          regionParam.Length > 0 ? regionParam : null,
          context.RequestAborted,
          optParam.Length > 0 ? optParam : null);
      return Results.Json(body, statusCode: statusCode);
    });

    return app;
  }

  internal static WebApplication MapInferenceEngineEndpoints(this WebApplication app, IInferenceEngineManager engines)
  {
    var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

    app.MapMethods("/api/app/setup/backends", [HttpMethods.Get, HttpMethods.Head], async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      try
      {
        return Results.Json(await engines.GetSnapshotAsync(context.RequestAborted));
      }
      catch (InvalidDataException ex)
      {
        return Results.Json(
            new { error = new { code = "invalid_node_response", message = ex.Message } },
            statusCode: StatusCodes.Status502BadGateway);
      }
    });

    app.MapPost("/api/app/setup/backends/discover", async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var (statusCode, body) = await engines.DiscoverAsync(context.RequestAborted);
      return Results.Json(body, statusCode: statusCode);
    });

    app.MapPost("/api/app/setup/backends", async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      AddInferenceBackendInput? input;
      try
      {
        input = await JsonSerializer.DeserializeAsync<AddInferenceBackendInput>(
            context.Request.Body,
            jsonOptions,
            context.RequestAborted);
      }
      catch (JsonException)
      {
        return Results.Json(
            new { error = new { code = "invalid_json", message = "Send a valid JSON object with the inference server URL.", field = "url" } },
            statusCode: StatusCodes.Status400BadRequest);
      }

      if (input is null)
      {
        return Results.Json(
            new { error = new { code = "invalid_json", message = "Send a JSON object with the inference server URL.", field = "url" } },
            statusCode: StatusCodes.Status400BadRequest);
      }

      var (statusCode, body) = await engines.AddBackendAsync(input, context.RequestAborted);
      return Results.Json(body, statusCode: statusCode);
    });

    app.MapDelete("/api/app/setup/backends/{backendId}", async (HttpContext context, string backendId) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var (statusCode, body) = await engines.RemoveBackendAsync(backendId, context.RequestAborted);
      return Results.Json(body, statusCode: statusCode);
    });

    app.MapMethods("/api/app/setup/functions", [HttpMethods.Get, HttpMethods.Head], async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      try
      {
        var snapshot = await engines.GetSnapshotAsync(context.RequestAborted);
        return Results.Json(new
        {
          reachable = snapshot.Reachable,
          nodeState = snapshot.NodeState,
          problem = snapshot.Problem,
          items = snapshot.Functions,
        });
      }
      catch (InvalidDataException ex)
      {
        return Results.Json(
            new { error = new { code = "invalid_node_response", message = ex.Message } },
            statusCode: StatusCodes.Status502BadGateway);
      }
    });

    app.MapMethods("/api/app/setup/routes", [HttpMethods.Get, HttpMethods.Head], async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      try
      {
        var snapshot = await engines.GetSnapshotAsync(context.RequestAborted);
        return Results.Json(new
        {
          reachable = snapshot.Reachable,
          nodeState = snapshot.NodeState,
          problem = snapshot.Problem,
          @default = snapshot.Routes.Default,
          functions = snapshot.Routes.Functions,
        });
      }
      catch (InvalidDataException ex)
      {
        return Results.Json(
            new { error = new { code = "invalid_node_response", message = ex.Message } },
            statusCode: StatusCodes.Status502BadGateway);
      }
    });

    app.MapPut("/api/app/setup/routes", async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      UpdateInferenceRoutesInput? input;
      try
      {
        input = await JsonSerializer.DeserializeAsync<UpdateInferenceRoutesInput>(
            context.Request.Body,
            jsonOptions,
            context.RequestAborted);
      }
      catch (JsonException)
      {
        return Results.Json(
            new { error = new { code = "invalid_json", message = "Send a valid JSON routing payload." } },
            statusCode: StatusCodes.Status400BadRequest);
      }

      if (input is null)
      {
        return Results.Json(
            new { error = new { code = "invalid_json", message = "Send a JSON routing payload." } },
            statusCode: StatusCodes.Status400BadRequest);
      }

      var (statusCode, body) = await engines.UpdateRoutesAsync(input, context.RequestAborted);
      return Results.Json(body, statusCode: statusCode);
    });

    return app;
  }
}

/// <summary>How many photos the library holds, for the setup status.</summary>
internal static class LibraryPhotos
{
  /// <summary>The photos the Library view holds: what the Library counts, so a photo still on its way in is not counted.</summary>
  public static int InView(LibraryView view)
  {
    using (view.Index.EnterRead())
    {
      return view.Index.Items.Cardinality;
    }
  }

  /// <summary>The active photos in the database, for an engine without a Library view.</summary>
  public static int Count(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM minnex_items WHERE state = 'active';";
    return Convert.ToInt32(command.ExecuteScalar() ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
  }
}
