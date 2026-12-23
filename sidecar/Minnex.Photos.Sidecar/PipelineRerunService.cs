using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

public sealed record PipelineRerunCreationRequest(
    string SourceJobId,
    RerunScope Scope,
    string? Name = null,
    StageId? Stage = null);

public sealed class PipelineRerunService
{
  private readonly string databasePath;
  private readonly PipelineJobCreationService jobCreationService;

  public PipelineRerunService(
      string databasePath,
      IStageRegistry stageRegistry,
      Func<DateTimeOffset>? utcNow = null,
      Func<string>? jobIdFactory = null,
      Func<string, StageId, string>? subtaskIdFactory = null,
      Func<string, string, int, string>? itemIdFactory = null,
      PipelineParallelismProfileResolver? parallelismProfileResolver = null,
      IStageAvailabilityProvider? stageAvailabilityProvider = null)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
    jobCreationService = new PipelineJobCreationService(
        databasePath,
        stageRegistry,
        utcNow,
        jobIdFactory,
        subtaskIdFactory,
        itemIdFactory,
        parallelismProfileResolver: parallelismProfileResolver,
        stageAvailabilityProvider: stageAvailabilityProvider);
  }

  public CreatedPipelineJob CreateRerun(PipelineRerunCreationRequest request)
  {
    ArgumentNullException.ThrowIfNull(request);
    if (string.IsNullOrWhiteSpace(request.SourceJobId))
    {
      throw new PipelineJobCreationException(PipelineErrorCode.ValidationError, "missing_rerun_source", "Rerun jobs require a source job ID.");
    }

    if (!Enum.IsDefined(request.Scope))
    {
      throw new PipelineJobCreationException(PipelineErrorCode.ValidationError, "invalid_rerun_scope", "Rerun scope must be all, failed, or pending.");
    }

    var source = ReadSourceJob(request.SourceJobId);
    // Reading location histories takes its files from the job's parameters, not from items: a rerun of items has
    // none to give it, and the location history stays as its first run read it. Its settings go with it.
    var stages = source.EnabledStageIds.Where(stage => stage != LocationStageContracts.ReadLocationsStageId).ToArray();
    var kept = stages.ToHashSet();
    var parallelism = source.ParallelismConfig with
    {
      StageOverrides = source.ParallelismConfig.StageOverrides?.Where(entry => kept.Contains(entry.Key)).ToDictionary(entry => entry.Key, entry => entry.Value),
    };

    // The rerun keeps the order the source job ran by for every step it runs again: its own steps, and the checking
    // stages it adds again for pending revisions, so no step falls back to its standard priority beside the others.
    var checkStages = RevisionCheckStages.Of(source.JobParams);
    if (request.Stage is { } rerunStage)
    {
      if (request.Scope == RerunScope.All)
      {
        throw new PipelineJobCreationException(
            PipelineErrorCode.ValidationError,
            "invalid_rerun_stage",
            "A rerun stage may only be specified with failed or pending scope.",
            rerunStage);
      }

      if (!kept.Contains(rerunStage) && !checkStages.Contains(rerunStage.Value))
      {
        throw new PipelineJobCreationException(
            PipelineErrorCode.ValidationError,
            "invalid_rerun_stage",
            $"Stage '{rerunStage.Value}' is not enabled on source job '{request.SourceJobId}'.",
            rerunStage);
      }
    }

    var order = source.PeerPriorityOverrides?
        .Where(entry => kept.Contains(entry.Key) || checkStages.Contains(entry.Key.Value))
        .ToDictionary(entry => entry.Key, entry => entry.Value);

    var defaultName = request.Stage is { } namedStage
        ? $"{source.Name} — rerun {SerializeScope(request.Scope)} {namedStage.Value}"
        : $"{source.Name} — rerun {SerializeScope(request.Scope)}";

    // Reruns preserve the source job row and its resolved DAG snapshot, but intentionally
    // recompute the new job DAG from the source job's persisted creation inputs against the
    // current registry. This keeps reruns on the same stage/gate/profile shape while allowing
    // current registry metadata and validation rules to apply to the new execution.
    return jobCreationService.Create(new PipelineJobCreationRequest(
        PipelineJobType.Rerun,
        string.IsNullOrWhiteSpace(request.Name) ? defaultName : request.Name,
        stages,
        source.EnabledGates.Where(gate => gate != LocationStageContracts.TimelineInputField).ToArray(),
        source.Profile,
        parallelism,
        source.JobParams,
        SourceJobId: request.SourceJobId,
        RerunScope: request.Scope,
        PeerPriorityOverrides: order,
        RerunStage: request.Stage));
  }

  private RerunSourceJob ReadSourceJob(string sourceJobId)
  {
    using var connection = OpenConnection();
    using var command = connection.CreateCommand();
    command.CommandText = """
            SELECT name, state, enabled_stages, enabled_gates, profile, parallelism_config, peer_priority_overrides, job_params
            FROM jobs
            WHERE id = $sourceJobId;
            """;
    command.Parameters.AddWithValue("$sourceJobId", sourceJobId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      throw new PipelineJobCreationException(PipelineErrorCode.NotFound, "rerun_source_not_found", $"Rerun source job '{sourceJobId}' does not exist.");
    }

    var sourceState = reader.GetString(1);
    if (!PipelineJobStateValues.IsTerminal(sourceState))
    {
      throw new PipelineJobCreationException(PipelineErrorCode.Conflict, "non_terminal_rerun_source", $"Rerun source job '{sourceJobId}' must be terminal before rerun creation.");
    }

    return new RerunSourceJob(
        reader.GetString(0),
        ParseStageIds(reader.GetString(2)),
        ParseFieldNames(reader.GetString(3)),
        reader.GetString(4),
        ParseParallelismConfig(reader.GetString(5)),
        reader.IsDBNull(6) ? null : ParsePeerPriorityOverrides(reader.GetString(6)),
        ParseJobParams(reader.GetString(7)));
  }

  internal SqliteConnection OpenConnection() =>
      PipelineSqlite.Open(databasePath, LibraryConnectionMode.Read, "PRAGMA foreign_keys = ON;");

  private static StageId[] ParseStageIds(string json)
  {
    using var document = JsonDocument.Parse(json);
    return document.RootElement.EnumerateArray().Select(element => new StageId(element.GetString() ?? string.Empty)).ToArray();
  }

  private static FieldName[] ParseFieldNames(string json)
  {
    using var document = JsonDocument.Parse(json);
    return document.RootElement.EnumerateArray().Select(element => new FieldName(element.GetString() ?? string.Empty)).ToArray();
  }

  private static PipelineParallelismConfig ParseParallelismConfig(string json)
  {
    using var document = JsonDocument.Parse(json);
    var root = document.RootElement;
    int? subtaskSlots = root.TryGetProperty("subtaskSlots", out var subtaskSlotsElement) && subtaskSlotsElement.ValueKind != JsonValueKind.Null
        ? subtaskSlotsElement.GetInt32()
        : null;
    var convergenceBudget = root.TryGetProperty("convergenceBudget", out var convergenceBudgetElement)
        && convergenceBudgetElement.ValueKind != JsonValueKind.Null
        ? convergenceBudgetElement.GetInt32()
        : (int?)null;
    var stageOverrides = new Dictionary<StageId, PipelineStageParallelismOverride>();
    if (root.TryGetProperty("stageOverrides", out var overridesElement) && overridesElement.ValueKind == JsonValueKind.Object)
    {
      foreach (var property in overridesElement.EnumerateObject())
      {
        int? itemWorkers = null;
        if (property.Value.TryGetProperty("itemWorkers", out var itemWorkersElement) && itemWorkersElement.ValueKind != JsonValueKind.Null)
        {
          itemWorkers = itemWorkersElement.GetInt32();
        }

        stageOverrides[new StageId(property.Name)] = new PipelineStageParallelismOverride(itemWorkers);
      }
    }

    return new PipelineParallelismConfig(subtaskSlots, stageOverrides, convergenceBudget);
  }

  private static JsonElement ParseJobParams(string json)
  {
    using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
    return document.RootElement.Clone();
  }

  private static IReadOnlyDictionary<StageId, int>? ParsePeerPriorityOverrides(string json)
  {
    using var document = JsonDocument.Parse(json);
    if (document.RootElement.ValueKind != JsonValueKind.Object)
    {
      return null;
    }

    var overrides = new Dictionary<StageId, int>();
    foreach (var property in document.RootElement.EnumerateObject())
    {
      overrides[new StageId(property.Name)] = property.Value.GetInt32();
    }

    return overrides.Count == 0 ? null : overrides;
  }

  private static string SerializeScope(RerunScope scope) => scope switch
  {
    RerunScope.All => "all",
    RerunScope.Failed => "failed",
    RerunScope.Pending => "pending",
    _ => throw new PipelineJobCreationException(PipelineErrorCode.ValidationError, "invalid_rerun_scope", "Rerun scope must be all, failed, or pending."),
  };

  private sealed record RerunSourceJob(
      string Name,
      IReadOnlyList<StageId> EnabledStageIds,
      IReadOnlyList<FieldName> EnabledGates,
      string Profile,
      PipelineParallelismConfig ParallelismConfig,
      IReadOnlyDictionary<StageId, int>? PeerPriorityOverrides,
      JsonElement JobParams);
}
