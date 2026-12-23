using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The derivation dispatcher of the application and its route:
/// <c>GET /api/app/intent/changes/{changeSetId}/derivations</c> tells what a change set queued and
/// whether its derivation job has ended.
/// </summary>
internal static class IntentDerivationEndpoints
{
  /// <summary>
  /// Builds the dispatcher over the application's intent service, stage registry, scheduler and
  /// library change sink, subscribes it to committed change sets and to the engine's derivation
  /// requests, and maps its route. The caller
  /// starts it with the scheduler and stops it before the scheduler.
  /// </summary>
  /// <param name="days">The day summaries, which tell the photos of the days a change about the library reaches.</param>
  public static IntentDerivationDispatcher MapIntentDerivations(this WebApplication app, string databasePath, IntentService intent, IStageAvailabilityProvider availability, EngineDerivationRequests? engineRequests = null, Stories.SummarizeDaysStageExecutor? days = null)
  {
    var registry = app.Services.GetRequiredService<IStageRegistry>();
    var scheduler = app.Services.GetRequiredService<PipelineSchedulerService>();
    var jobs = new PipelineJobCreationService(
        databasePath,
        registry,
        parallelismProfileResolver: app.Services.GetRequiredService<PipelineParallelismProfileResolver>(),
        stageAvailabilityProvider: availability)
    {
      // Derivations follow the user's write: their job goes before waiting pipeline writes.
      WriteTurn = WriteTurnPriority.Interactive,
    };
    var sink = app.Services.GetService<ILibraryChangeSink>();
    var dispatcher = new IntentDerivationDispatcher(
        databasePath,
        intent,
        jobs,
        registry,
        scheduler.Wake,
        sink,
        availability,
        engineRequests: engineRequests,
        photosOfChangedDays: days is null ? null : () => days.PhotosOfChangedDays(databasePath),
        isAllPaused: () => scheduler.IsAllPaused);
    dispatcher.PassFailed += ex => Console.Error.WriteLine($"Intent derivation pass failed: {ex}");
    intent.ChangeSetCommitted += dispatcher.Notify;
    scheduler.AllPausedChanged += dispatcher.Notify;
    if (sink is not null)
    {
      intent.FavoritesChanged += items =>
          sink.Publish(new LibraryChange(items, LibraryChangeCause.Write, new[] { FavoriteFacetSource.DimensionKey }));
    }

    app.MapMethods("/api/app/intent/changes/{changeSetId}/derivations", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context, string changeSetId) =>
    {
      var run = Read(databasePath, changeSetId);
      return run is null
          ? SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", $"No derivations were queued for change set '{changeSetId}' yet.")
          : Results.Json(run);
    });
    return dispatcher;
  }

  /// <summary>The derivation report of one change set with its job's state, or null before the dispatcher took it.</summary>
  public static JsonObject? Read(string databasePath, string changeSetId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT r.state, r.job_id, j.state, r.report, r.queued_at, r.done_at
        FROM intent_derivation_runs AS r
        LEFT JOIN jobs AS j ON j.id = r.job_id
        WHERE r.change_set_id = $id;
        """;
    command.Parameters.AddWithValue("$id", changeSetId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    var report = JsonNode.Parse(reader.GetString(3))!.AsObject();
    return new JsonObject
    {
      ["changeSetId"] = changeSetId,
      ["state"] = reader.GetString(0),
      ["jobId"] = reader.IsDBNull(1) ? null : reader.GetString(1),
      ["jobState"] = reader.IsDBNull(2) ? null : reader.GetString(2),
      ["queuedAt"] = reader.GetString(4),
      ["doneAt"] = reader.IsDBNull(5) ? null : reader.GetString(5),
      ["derivations"] = report["derivations"]?.DeepClone(),
      ["dimensions"] = report["dimensions"]?.DeepClone(),
      ["wholeLibrary"] = report["wholeLibrary"]?.DeepClone(),
    };
  }
}
