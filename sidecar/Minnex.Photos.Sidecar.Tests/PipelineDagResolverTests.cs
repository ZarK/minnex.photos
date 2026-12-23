using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

internal static class PipelineDagResolverTests
{
  public static void Run()
  {
    ResolvesSingleStageDag();
    AllowsRootInputFieldsWithoutEdges();
    ResolvesLinearDependencyChain();
    ResolvesFanOutFanInGraph();
    TogglesOptionalGateEdges();
    RejectsUnknownOptionalGates();
    OrdersTheStagesAJobAsksFor();
    TheTripsAndDaysOfAJobWaitForItsPlaceNames();
    RejectsCyclesWithPath();
    RejectsEmptyEnabledStageList();
    AppliesPeerPriorityOverrides();
    BuildsJobPlanFromPersistedDag();
  }

  private static void BuildsJobPlanFromPersistedDag()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "job-plan-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "minnex-plan.sqlite");
    try
    {
      // Discovery feeds extraction and fingerprint; resolve takes fields from both.
      // The resolve node has no tier or priority.
      const string resolvedDag = """
          {"nodes":[
            {"stageId":"discovery","executionClass":"streaming-item-worker","tier":0,"priority":5},
            {"stageId":"metadata_extraction","executionClass":"streaming-item-worker","tier":1,"priority":20},
            {"stageId":"fingerprint","executionClass":"streaming-item-worker","tier":1,"priority":10},
            {"stageId":"resolve_metadata","executionClass":"streaming-item-worker"}],
           "edges":[
            {"fromStageId":"discovery","toStageId":"metadata_extraction","fieldName":"discovered_file_path","dependencyType":"required"},
            {"fromStageId":"discovery","toStageId":"fingerprint","fieldName":"discovered_file_path","dependencyType":"required"},
            {"fromStageId":"metadata_extraction","toStageId":"resolve_metadata","fieldName":"raw_metadata_record","dependencyType":"required"},
            {"fromStageId":"metadata_extraction","toStageId":"resolve_metadata","fieldName":"media_kind","dependencyType":"required"},
            {"fromStageId":"fingerprint","toStageId":"resolve_metadata","fieldName":"content_hash","dependencyType":"required"}],
           "tiers":[]}
          """;
      using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
      {
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "CREATE TABLE schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
        command.ExecuteNonQuery();
        TestLibrarySchema.Apply(command);
        command.CommandText = """
            INSERT INTO jobs (id, type, name, state, enabled_stages, resolved_dag, profile, parallelism_config, job_params, created_at)
            VALUES
              ('job_import', 'import', 'Import', 'pending', '[]', $dag, 'full', '{"subtaskSlots":4,"stageOverrides":{"fingerprint":{"itemWorkers":7}}}', '{"sourceFolders":["C:/Photos"]}', '2026-01-01T00:00:00.000Z'),
              ('job_enrich', 'enrichment', 'Enrich', 'pending', '[]', $dag, 'full', '{"subtaskSlots":4,"stageOverrides":{}}', '{}', '2026-01-02T00:00:00.000Z');
            INSERT INTO job_subtasks (id, job_id, stage_id, display_name, execution_class, state, created_at)
            VALUES
              ('import_discovery', 'job_import', 'discovery', 'Discovery', 'streaming-item-worker', 'pending', '2026-01-01T00:00:00.000Z'),
              ('import_extract', 'job_import', 'metadata_extraction', 'Extract', 'streaming-item-worker', 'pending', '2026-01-01T00:00:00.000Z'),
              ('import_fingerprint', 'job_import', 'fingerprint', 'Fingerprint', 'streaming-item-worker', 'pending', '2026-01-01T00:00:00.000Z'),
              ('import_resolve', 'job_import', 'resolve_metadata', 'Resolve', 'streaming-item-worker', 'pending', '2026-01-01T00:00:00.000Z'),
              ('enrich_discovery', 'job_enrich', 'discovery', 'Discovery', 'streaming-item-worker', 'pending', '2026-01-02T00:00:00.000Z'),
              ('enrich_extract', 'job_enrich', 'metadata_extraction', 'Extract', 'streaming-item-worker', 'pending', '2026-01-02T00:00:00.000Z'),
              ('enrich_fingerprint', 'job_enrich', 'fingerprint', 'Fingerprint', 'streaming-item-worker', 'pending', '2026-01-02T00:00:00.000Z'),
              ('enrich_resolve', 'job_enrich', 'resolve_metadata', 'Resolve', 'streaming-item-worker', 'pending', '2026-01-02T00:00:00.000Z');
            """;
        command.Parameters.AddWithValue("$dag", resolvedDag);
        command.ExecuteNonQuery();
        transaction.Commit();
      }

      var cache = new PipelineJobPlanCache(
          stageId => stageId == "discovery",
          new PipelineParallelismProfileResolver(new FixedHardwareFacts(new PipelineHardwareFacts(8, 0, PipelineDiskKind.Ssd, false))));
      using var readConnection = PipelineSqlite.OpenRead(databasePath);
      using var readCommand = readConnection.CreateCommand();
      var plan = cache.Get(readCommand, "job_import");
      Require(ReferenceEquals(plan, cache.Get(readCommand, "job_import")), "The plan cache should return the cached plan for a job.");
      Require(plan.CreatedAt == "2026-01-01T00:00:00.000Z", "The plan should carry the job creation time.");
      Require(plan.SubtaskIds.Count == 4, "The plan should include every subtask of the job.");

      var discovery = plan.For("import_discovery");
      Require(discovery.UpstreamSubtaskIds.Count == 0 && discovery.Tier == 0 && discovery.Priority == 5, "Discovery should be a root with its node tier and priority.");
      Require(
          discovery.Downstream.Select(edge => edge.SubtaskId).SequenceEqual(new[] { "import_fingerprint", "import_extract" }),
          "Discovery should feed fingerprint and extraction.");
      Require(discovery.Downstream.All(edge => edge.FieldsFromUpstream.SequenceEqual(new[] { "discovered_file_path" }) && edge.OtherProducerSubtaskIds.Count == 0), "Discovery edges should carry its field and have no other producers.");

      var extract = plan.For("import_extract");
      var extractToResolve = extract.Downstream.Single();
      Require(extractToResolve.SubtaskId == "import_resolve" && extractToResolve.StageId == new StageId("resolve_metadata"), "Extraction should feed resolve.");
      Require(extractToResolve.FieldsFromUpstream.SequenceEqual(new[] { "media_kind", "raw_metadata_record" }), "Edges into the same stage should be grouped with their fields.");
      Require(extractToResolve.OtherProducerSubtaskIds.SequenceEqual(new[] { "import_fingerprint" }), "Fingerprint should be the other producer of resolve for extraction.");
      Require(plan.For("import_fingerprint").Downstream.Single().OtherProducerSubtaskIds.SequenceEqual(new[] { "import_extract" }), "Extraction should be the other producer of resolve for fingerprint.");

      var resolve = plan.For("import_resolve");
      Require(resolve.UpstreamSubtaskIds.SequenceEqual(new[] { "import_extract", "import_fingerprint" }), "Resolve should list both upstream subtasks.");
      Require(resolve.Tier == 0 && resolve.Priority == 0 && resolve.Downstream.Count == 0, "A node without tier or priority should default to 0.");

      Require(discovery.CompletedByRunner, "The root generator stage of an import job should be completed by its runner.");
      Require(!extract.CompletedByRunner, "An item stage should not be completed by its runner.");

      Require(plan.For("import_fingerprint").ItemWorkers == 7, "The job's itemWorkers override should set the stage's item workers.");
      Require(extract.ItemWorkers == 4, "Without an override the full profile's streaming default should apply.");

      var enrichment = cache.Get(readCommand, "job_enrich");
      Require(!enrichment.For("enrich_discovery").CompletedByRunner, "A generator stage outside an import job should not be completed by its runner.");
      Require(enrichment.For("enrich_fingerprint").ItemWorkers == 4, "Another job's plan should not take this job's override.");
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  private sealed class FixedHardwareFacts(PipelineHardwareFacts facts) : IPipelineHardwareFactsProvider
  {
    public PipelineHardwareFacts Detect() => facts;
  }

  private static void ResolvesSingleStageDag()
  {
    var dag = Resolve(new[] { TestStage("discovery", produces: new[] { "discovered_file_path" }) }, "discovery");

    Require(dag.Nodes.Count == 1, "Single-stage DAG should contain one node.");
    Require(dag.Edges.Count == 0, "Single-stage DAG should contain no edges.");
    RequireTier(dag, 0, "discovery");
  }

  private static void ResolvesLinearDependencyChain()
  {
    var dag = Resolve(new[]
    {
            TestStage("discovery", produces: new[] { "discovered_file_path" }),
            TestStage("metadata_extraction", requires: new[] { "discovered_file_path" }, produces: new[] { "raw_metadata_record" }),
            TestStage("metadata_resolution", requires: new[] { "raw_metadata_record" }, produces: new[] { "canonical_metadata" }),
        }, "metadata_resolution", "metadata_extraction", "discovery");

    RequireEdge(dag, "discovery", "metadata_extraction", "discovered_file_path", PipelineDagDependencyType.Required);
    RequireEdge(dag, "metadata_extraction", "metadata_resolution", "raw_metadata_record", PipelineDagDependencyType.Required);
    RequireTier(dag, 0, "discovery");
    RequireTier(dag, 1, "metadata_extraction");
    RequireTier(dag, 2, "metadata_resolution");
  }

  private static void AllowsRootInputFieldsWithoutEdges()
  {
    var registry = new InMemoryStageRegistry(new[] { TestStage("discovery", requires: new[] { "source_folder_path" }, produces: new[] { "discovered_file_path" }) }, new[] { new FieldName("source_folder_path") });
    var dag = new PipelineDagResolver(registry).Resolve(new PipelineDagResolutionRequest(StageIds("discovery")));

    Require(dag.Edges.Count == 0, "Root input fields should not create dependency edges.");
    RequireTier(dag, 0, "discovery");
  }

  private static void ResolvesFanOutFanInGraph()
  {
    var dag = Resolve(new[]
    {
            TestStage("discovery", produces: new[] { "discovered_file_path" }),
            TestStage("thumbnail_generation", requires: new[] { "discovered_file_path" }, produces: new[] { "thumbnail_path" }, defaultPriority: 10),
            TestStage("metadata_extraction", requires: new[] { "discovered_file_path" }, produces: new[] { "raw_metadata_record" }, defaultPriority: 20),
            TestStage("metadata_resolution", requires: new[] { "thumbnail_path", "raw_metadata_record" }, produces: new[] { "canonical_metadata" }),
        }, "metadata_resolution", "thumbnail_generation", "metadata_extraction", "discovery");

    RequireEdge(dag, "discovery", "thumbnail_generation", "discovered_file_path", PipelineDagDependencyType.Required);
    RequireEdge(dag, "discovery", "metadata_extraction", "discovered_file_path", PipelineDagDependencyType.Required);
    RequireEdge(dag, "thumbnail_generation", "metadata_resolution", "thumbnail_path", PipelineDagDependencyType.Required);
    RequireEdge(dag, "metadata_extraction", "metadata_resolution", "raw_metadata_record", PipelineDagDependencyType.Required);
    RequireTier(dag, 0, "discovery");
    RequireTier(dag, 1, "thumbnail_generation", "metadata_extraction");
    RequireTier(dag, 2, "metadata_resolution");
    var peerGroup = dag.PeerGroups.Single();
    Require(peerGroup.Tier == 1, "Peer group should be in tier 1.");
    RequireStageOrder(peerGroup.StageIds, "thumbnail_generation", "metadata_extraction");
    RequireFieldOrder(peerGroup.ReadinessFields, "discovered_file_path");
  }

  private static void TogglesOptionalGateEdges()
  {
    var stages = new[]
    {
            TestStage("discovery", produces: new[] { "discovered_file_path" }),
            TestStage("camera_lookup", produces: new[] { "camera_model" }),
            TestStage("metadata_resolution", requires: new[] { "discovered_file_path" }, optionalGates: new[] { "camera_model" }, produces: new[] { "canonical_metadata" }),
        };

    // A stage waits for an optional field whenever the job runs its producer, whether or not the gate is asked for.
    foreach (var gates in new[] { Array.Empty<string>(), new[] { "camera_model" } })
    {
      var dag = Resolve(stages, new[] { "metadata_resolution", "camera_lookup", "discovery" }, gates);
      RequireEdge(dag, "camera_lookup", "metadata_resolution", "camera_model", PipelineDagDependencyType.OptionalGate);
      RequireTier(dag, 0, "camera_lookup", "discovery");
      RequireTier(dag, 1, "metadata_resolution");
    }

    // A gate whose producer the job does not run has nothing to wait for: the job is created without that edge.
    var withoutProducer = Resolve(stages, new[] { "metadata_resolution", "discovery" }, new[] { "camera_model" });
    Require(!withoutProducer.Edges.Any(edge => edge.DependencyType == PipelineDagDependencyType.OptionalGate), "An enabled gate without an enabled producer should add no edge.");
    RequireTier(withoutProducer, 0, "discovery");
    RequireTier(withoutProducer, 1, "metadata_resolution");
  }

  private static void RejectsUnknownOptionalGates()
  {
    var stages = new[]
    {
            TestStage("discovery", produces: new[] { "discovered_file_path" }),
            TestStage("camera_lookup", produces: new[] { "camera_model" }),
            TestStage("metadata_resolution", requires: new[] { "discovered_file_path" }, optionalGates: new[] { "camera_model" }, produces: new[] { "canonical_metadata" }),
        };
    var resolver = new PipelineDagResolver(Registry(stages));

    var exception = RequireThrows<PipelineDagResolutionException>(
        () => resolver.Resolve(new PipelineDagResolutionRequest(
            StageIds("metadata_resolution", "camera_lookup", "discovery"),
            new[] { new FieldName("gps_coordinates") })),
        "Enabled optional gates should be declared by at least one enabled stage.");

    Require(exception.Code == PipelineErrorCode.ValidationError, "Unknown optional gates should report validation errors.");
    Require(exception.Rule == "unknown_optional_gate", "Unknown optional gates should expose a deterministic rule.");
    Require(exception.FieldName?.Value == "gps_coordinates", "Unknown optional gate errors should identify the gate field.");
    Require(exception.Message.Contains("gps_coordinates", StringComparison.Ordinal), "Unknown optional gate errors should name the gate field.");
  }

  /// <summary>
  /// A job orders two stages its contracts leave unordered: the later one waits for the earlier one's items as for an
  /// optional field. An order the contracts already give, or of a stage the job does not run, adds nothing, and an
  /// order against the contracts is a cycle.
  /// </summary>
  private static void OrdersTheStagesAJobAsksFor()
  {
    var stages = new[]
    {
            TestStage("discovery", produces: new[] { "discovered_file_path" }),
            TestStage("learn", requires: new[] { "discovered_file_path" }, produces: new[] { "owner", "group" }),
            TestStage("trips", requires: new[] { "discovered_file_path" }, produces: new[] { "trip" }),
            TestStage("days", requires: new[] { "trip" }, produces: new[] { "day" }),
        };
    var resolver = new PipelineDagResolver(Registry(stages));
    PipelineDag Ordered(string[] enabled, params (string Before, string After)[] order) => resolver.Resolve(new PipelineDagResolutionRequest(
        StageIds(enabled),
        StageOrder: order.Select(pair => new PipelineStageOrder(new StageId(pair.Before), new StageId(pair.After))).ToArray()));

    var unordered = Ordered(new[] { "discovery", "learn", "trips", "days" });
    RequireTier(unordered, 1, "learn", "trips");

    var dag = Ordered(new[] { "discovery", "learn", "trips", "days" }, ("learn", "trips"), ("learn", "days"), ("trips", "days"), ("learn", "faces"));
    RequireEdge(dag, "learn", "trips", "group", PipelineDagDependencyType.OptionalGate);
    RequireEdge(dag, "learn", "days", "group", PipelineDagDependencyType.OptionalGate);
    Require(dag.Edges.Count(edge => edge.FromStageId.Value == "trips" && edge.ToStageId.Value == "days") == 1, "An order the contracts already give adds no edge.");
    Require(dag.Edges.Count == unordered.Edges.Count + 2, "An order of a stage the job does not run adds nothing.");
    RequireTier(dag, 1, "learn");
    RequireTier(dag, 2, "trips");
    RequireTier(dag, 3, "days");

    var cycle = RequireThrows<PipelineDagResolutionException>(() => Ordered(new[] { "discovery", "trips", "days" }, ("days", "trips")), "An order against the contracts should fail resolution.");
    Require(cycle.Rule == "cycle_detected", "An order against the contracts is a cycle.");
  }

  /// <summary>
  /// A job of the engine's own stages that names places and makes the trips and days, as a change of place records does,
  /// finds each photo's trips after its place is named, and its day after its trips: one job is enough.
  /// </summary>
  private static void TheTripsAndDaysOfAJobWaitForItsPlaceNames()
  {
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var dag = new PipelineDagResolver(registry).Resolve(new PipelineDagResolutionRequest(
        StageIds("name_places", "find_trips", "summarize_days"),
        PresentFields: registry.ListStages().SelectMany(stage => stage.Produces).Distinct().ToArray()));
    RequireEdge(dag, "name_places", "find_trips", PipelineReferenceStages.PlaceIdField.Value, PipelineDagDependencyType.OptionalGate);
    RequireEdge(dag, "find_trips", "summarize_days", "trip_id", PipelineDagDependencyType.Required);
    RequireTier(dag, 0, "name_places");
    RequireTier(dag, 1, "find_trips");
    RequireTier(dag, 2, "summarize_days");
  }

  private static void RejectsCyclesWithPath()
  {
    var registry = Registry(new[]
    {
            TestStage("stage_a", requires: new[] { "field_b" }, produces: new[] { "field_a" }),
            TestStage("stage_b", requires: new[] { "field_a" }, produces: new[] { "field_b" }),
        });
    var resolver = new PipelineDagResolver(registry);
    var exception = RequireThrows<PipelineDagResolutionException>(
        () => resolver.Resolve(new PipelineDagResolutionRequest(StageIds("stage_a", "stage_b"))),
        "Cyclic DAGs should fail resolution.");

    Require(exception.Rule == "cycle_detected", "Cycle errors should expose a deterministic rule.");
    RequireStageOrder(exception.CyclePath, "stage_a", "stage_b", "stage_a");
    Require(exception.Message.Contains("stage_a -> stage_b -> stage_a", StringComparison.Ordinal), "Cycle errors should include a useful path.");
  }

  private static void AppliesPeerPriorityOverrides()
  {
    var stages = new[]
    {
            TestStage("discovery", produces: new[] { "discovered_file_path" }),
            TestStage("thumbnail_generation", requires: new[] { "discovered_file_path" }, produces: new[] { "thumbnail_path" }, defaultPriority: 10),
            TestStage("metadata_extraction", requires: new[] { "discovered_file_path" }, produces: new[] { "raw_metadata_record" }, defaultPriority: 20),
        };
    var registry = Registry(stages);
    var resolver = new PipelineDagResolver(registry);

    var dag = resolver.Resolve(new PipelineDagResolutionRequest(
        StageIds("thumbnail_generation", "metadata_extraction", "discovery"),
        PeerPriorityOverrides: new Dictionary<StageId, int> { [new StageId("metadata_extraction")] = 5 }));

    RequireTier(dag, 1, "metadata_extraction", "thumbnail_generation");
    var peerGroup = dag.PeerGroups.Single();
    RequireStageOrder(peerGroup.StageIds, "metadata_extraction", "thumbnail_generation");
  }

  private static void RejectsEmptyEnabledStageList()
  {
    var resolver = new PipelineDagResolver(Registry(new[] { TestStage("discovery", produces: new[] { "discovered_file_path" }) }));

    var exception = RequireThrows<PipelineDagResolutionException>(
        () => resolver.Resolve(new PipelineDagResolutionRequest(Array.Empty<StageId>())),
        "Empty enabled stage lists should fail DAG resolution.");
    Require(exception.Code == PipelineErrorCode.ValidationError, "Empty enabled stage lists should report validation errors.");
    Require(exception.Rule == "no_enabled_stages", "Empty enabled stage lists should report a deterministic rule.");
    Require(exception.Message == "At least one stage must be enabled.", "Empty enabled stage lists should report the pipeline edge-case message.");
  }

  private static PipelineDag Resolve(IReadOnlyList<StageContract> stages, params string[] enabledStageIds) =>
      Resolve(stages, enabledStageIds, Array.Empty<string>());

  private static PipelineDag Resolve(IReadOnlyList<StageContract> stages, IReadOnlyList<string> enabledStageIds, IReadOnlyList<string> enabledOptionalGates)
  {
    var resolver = new PipelineDagResolver(Registry(stages));
    return resolver.Resolve(new PipelineDagResolutionRequest(StageIds(enabledStageIds), enabledOptionalGates.Select(field => new FieldName(field)).ToArray()));
  }

  private static InMemoryStageRegistry Registry(IReadOnlyList<StageContract> stages) => new(stages);

  private static StageId[] StageIds(params string[] stageIds) => StageIds((IReadOnlyList<string>)stageIds);

  private static StageId[] StageIds(IReadOnlyList<string> stageIds) => stageIds.Select(stageId => new StageId(stageId)).ToArray();

  private static StageContract TestStage(
      string stageId,
      IReadOnlyList<string>? requires = null,
      IReadOnlyList<string>? produces = null,
      IReadOnlyList<string>? optionalGates = null,
      int defaultPriority = 0) =>
      new(
          new StageId(stageId),
          (requires ?? Array.Empty<string>()).Select(field => new FieldName(field)).ToArray(),
          (produces ?? new[] { $"{stageId}_output" }).Select(field => new FieldName(field)).ToArray(),
          Array.Empty<FieldName>(),
          (optionalGates ?? Array.Empty<string>()).Select(field => new FieldName(field)).ToArray(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          stageId.Replace('_', ' '),
          $"Test-only DAG fixture for {stageId}.",
          StageCategory.Core,
          EstimatedCostPerItem: 1,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: defaultPriority);

  private static void RequireEdge(PipelineDag dag, string from, string to, string field, PipelineDagDependencyType type)
  {
    Require(dag.Edges.Any(edge =>
        edge.FromStageId.Value == from
        && edge.ToStageId.Value == to
        && edge.FieldName.Value == field
        && edge.DependencyType == type), $"Expected {type} edge {from} -> {to} for {field}.");
  }

  private static void RequireTier(PipelineDag dag, int index, params string[] stageIds)
  {
    var tier = dag.Tiers.Single(candidate => candidate.Index == index);
    RequireStageOrder(tier.StageIds, stageIds);
  }

  private static void RequireStageOrder(IReadOnlyList<StageId> actual, params string[] expected) =>
      Require(actual.Select(stageId => stageId.Value).SequenceEqual(expected, StringComparer.Ordinal), $"Expected stage order {string.Join(", ", expected)} but got {string.Join(", ", actual.Select(stageId => stageId.Value))}.");

  private static void RequireFieldOrder(IReadOnlyList<FieldName> actual, params string[] expected) =>
      Require(actual.Select(field => field.Value).SequenceEqual(expected, StringComparer.Ordinal), $"Expected field order {string.Join(", ", expected)} but got {string.Join(", ", actual.Select(field => field.Value))}.");

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static TException RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException exception)
    {
      return exception;
    }

    throw new InvalidOperationException(message);
  }
}
