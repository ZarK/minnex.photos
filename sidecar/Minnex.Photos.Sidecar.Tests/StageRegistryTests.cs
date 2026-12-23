using Minnex.Photos.Pipeline;

internal static class StageRegistryTests
{
  public static void Run()
  {
    RegistersAndQueriesStageById();
    RejectsDuplicateStageIds();
    AcceptsValidMultiStageRegistry();
    AllowsExplicitRootInputFields();
    RejectsMissingRequiredProducers();
    RejectsDuplicateFieldProducers();
    RejectsDuplicateFieldsAtRegistryValidationTime();
    RejectsInvalidFieldNamesAtRegistryValidationTime();
    RejectsInvalidScopePolicyAtRegistryValidationTime();
    RejectsNonIdempotentStagesAtRegistryValidationTime();
    ListsStagesDeterministically();
    FiltersStagesByCategoryAndExecutionClass();
    KeepsRegistryInstancesIsolated();
    ProductionRegistryHoldsExactlyTheProductionStages();
  }

  private static void RegistersAndQueriesStageById()
  {
    IStageRegistry registry = new InMemoryStageRegistry();
    var stage = TestStage("library_intake", produces: new[] { "library_item" });

    registry.Register(stage);

    Require(registry.GetStage(new StageId("library_intake")) == stage, "Registry should return a registered stage by ID.");
    Require(registry.FindStage(new StageId("library_intake")) == stage, "Registry should find a registered stage by ID.");
    Require(registry.FindStage(new StageId("missing_stage")) is null, "Registry should return null for missing stage lookups.");
  }

  private static void RejectsDuplicateStageIds()
  {
    var registry = new InMemoryStageRegistry(new[] { TestStage("library_intake", produces: new[] { "library_item" }) });

    var exception = RequireThrows<StageRegistryException>(
        () => registry.Register(TestStage("library_intake", displayName: "Library Intake Duplicate", produces: new[] { "duplicate_library_item" })),
        "Duplicate stage IDs should fail with a registry exception.");
    Require(exception.Code == PipelineErrorCode.Conflict, "Duplicate stage IDs should report a conflict error code.");
    Require(exception.Rule == "duplicate_stage_id", "Duplicate stage IDs should report a deterministic rule.");
    Require(exception.StageId?.Value == "library_intake", "Duplicate stage ID errors should identify the stage ID.");
    Require(exception.Message.Contains("library_intake", StringComparison.Ordinal), "Duplicate stage ID errors should include the conflicting stage ID.");
  }

  private static void AcceptsValidMultiStageRegistry()
  {
    var registry = new InMemoryStageRegistry(new[]
    {
            TestStage("discovery", produces: new[] { "discovered_file_path" }),
            TestStage("metadata_extraction", requires: new[] { "discovered_file_path" }, produces: new[] { "raw_metadata_record" }),
            TestStage("metadata_resolution", requires: new[] { "raw_metadata_record" }, optional: new[] { "camera_model" }, optionalGates: new[] { "gps_coordinates" }, produces: new[] { "canonical_metadata" }),
            TestStage("camera_lookup", produces: new[] { "camera_model" }),
            TestStage("gps_lookup", produces: new[] { "gps_coordinates" }),
        });

    registry.Validate();
    RequireStageOrder(registry.ListStages(), "camera_lookup", "discovery", "gps_lookup", "metadata_extraction", "metadata_resolution");
  }

  private static void RejectsMissingRequiredProducers()
  {
    var registry = new InMemoryStageRegistry();
    registry.Register(TestStage("metadata_extraction", requires: new[] { "discovered_file_path" }, produces: new[] { "raw_metadata_record" }));

    var exception = RequireThrows<StageRegistryException>(registry.Validate, "Missing required producers should fail registry validation.");
    Require(exception.Code == PipelineErrorCode.ValidationError, "Missing producers should report validation errors.");
    Require(exception.Rule == "missing_required_producer", "Missing required producers should report a deterministic rule.");
    Require(exception.StageId?.Value == "metadata_extraction", "Missing producer errors should identify the consuming stage.");
    Require(exception.FieldName?.Value == "discovered_file_path", "Missing producer errors should identify the missing field.");
    Require(exception.Message.Contains("metadata_extraction", StringComparison.Ordinal) && exception.Message.Contains("discovered_file_path", StringComparison.Ordinal), "Missing producer messages should name the stage and field.");
  }

  private static void AllowsExplicitRootInputFields()
  {
    var registry = new InMemoryStageRegistry(new[] { new FieldName("source_folder_path") });
    registry.Register(TestStage("discovery", requires: new[] { "source_folder_path" }, produces: new[] { "discovered_file_path" }));

    registry.Validate();
    Require(registry.GetStage(new StageId("discovery")).StageId.Value == "discovery", "Root input fields should allow entry stages to validate without producers.");
  }

  private static void RejectsDuplicateFieldProducers()
  {
    var registry = new InMemoryStageRegistry();
    registry.Register(TestStage("camera_lookup", produces: new[] { "camera_model" }));
    registry.Register(TestStage("metadata_extraction", produces: new[] { "camera_model" }));

    var exception = RequireThrows<StageRegistryException>(registry.Validate, "Duplicate producers should fail registry validation.");
    Require(exception.Code == PipelineErrorCode.Conflict, "Duplicate producers should report conflict errors.");
    Require(exception.Rule == "duplicate_producer", "Duplicate producers should report a deterministic rule.");
    Require(exception.FieldName?.Value == "camera_model", "Duplicate producer errors should identify the produced field.");
    Require(exception.RelatedStageIds.Select(stageId => stageId.Value).SequenceEqual(new[] { "camera_lookup", "metadata_extraction" }, StringComparer.Ordinal), "Duplicate producer errors should identify all producer stages deterministically.");
  }

  private static void RejectsDuplicateFieldsAtRegistryValidationTime()
  {
    var registry = new InMemoryStageRegistry();
    var exception = RequireThrows<StageRegistryException>(
        () => registry.Register(TestStage("duplicate_fields", produces: new[] { "library_item", "library_item" })),
        "Duplicate fields should fail registry validation.");

    Require(exception.Rule == "invalid_stage_contract", "Duplicate fields should be wrapped as invalid stage contracts.");
    Require(exception.StageId?.Value == "duplicate_fields", "Duplicate field errors should identify the stage.");
    Require(exception.Message.Contains("library_item", StringComparison.Ordinal), "Duplicate field errors should identify the duplicate field.");
  }

  private static void RejectsInvalidFieldNamesAtRegistryValidationTime()
  {
    var registry = new InMemoryStageRegistry();
    var invalidStage = new StageContract(
        new StageId("invalid_field"),
        new[] { default(FieldName) },
        new[] { new FieldName("valid_output") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.StreamingItemWorker,
        null,
        "Invalid Field",
        "Test-only invalid field fixture.",
        StageCategory.Core,
        EstimatedCostPerItem: 1,
        Retryable: true,
        Idempotent: true);

    var exception = RequireThrows<StageRegistryException>(() => registry.Register(invalidStage), "Invalid field names should fail registry validation.");
    Require(exception.Rule == "invalid_stage_contract", "Invalid field names should be wrapped as invalid stage contracts.");
    Require(exception.StageId?.Value == "invalid_field", "Invalid field errors should identify the stage.");
  }

  private static void RejectsInvalidScopePolicyAtRegistryValidationTime()
  {
    var registry = new InMemoryStageRegistry();
    var exception = RequireThrows<StageRegistryException>(
        () => registry.Register(TestStage("bad_scope", scopePolicy: ScopePolicy.ImportScope, produces: new[] { "bad_scope_output" })),
        "Invalid scope policies should fail registry validation.");

    Require(exception.Rule == "invalid_stage_contract", "Invalid scope policies should be wrapped as invalid stage contracts.");
    Require(exception.StageId?.Value == "bad_scope", "Invalid scope policy errors should identify the stage.");
  }

  private static void RejectsNonIdempotentStagesAtRegistryValidationTime()
  {
    var registry = new InMemoryStageRegistry();
    var exception = RequireThrows<StageRegistryException>(
        () => registry.Register(TestStage("not_idempotent", produces: new[] { "unstable_output" }, idempotent: false)),
        "Non-idempotent stages should fail registry validation.");

    Require(exception.Rule == "invalid_stage_contract", "Non-idempotent stages should be wrapped as invalid stage contracts.");
    Require(exception.StageId?.Value == "not_idempotent", "Non-idempotent stage errors should identify the stage.");
  }

  private static void ListsStagesDeterministically()
  {
    var registry = new InMemoryStageRegistry();
    registry.Register(TestStage("metadata_resolution", category: StageCategory.LocalEnrichment, produces: new[] { "metadata_resolved" }));
    registry.Register(TestStage("discovery", produces: new[] { "discovered_file_path" }));
    registry.Register(TestStage("library_intake", produces: new[] { "library_item" }));

    RequireStageOrder(registry.ListStages(), "discovery", "library_intake", "metadata_resolution");
  }

  private static void FiltersStagesByCategoryAndExecutionClass()
  {
    var registry = new InMemoryStageRegistry();
    registry.Register(TestStage("discovery", category: StageCategory.Core, produces: new[] { "discovered_file_path" }));
    registry.Register(TestStage("duplicate_detection", category: StageCategory.LocalEnrichment, executionClass: PipelineExecutionClass.ConvergenceSweep, scopePolicy: ScopePolicy.LibraryWide, produces: new[] { "duplicate_group_id" }));
    registry.Register(TestStage("metadata_resolution", category: StageCategory.LocalEnrichment, produces: new[] { "metadata_resolved" }));

    RequireStageOrder(registry.ListStagesByCategory(StageCategory.LocalEnrichment), "duplicate_detection", "metadata_resolution");
    RequireStageOrder(registry.ListStagesByExecutionClass(PipelineExecutionClass.ConvergenceSweep), "duplicate_detection");
  }

  private static void KeepsRegistryInstancesIsolated()
  {
    var first = new InMemoryStageRegistry(new[] { TestStage("library_intake", produces: new[] { "library_item" }) });
    var second = new InMemoryStageRegistry();

    Require(first.ListStages().Count == 1, "First registry instance should contain its registered stage.");
    Require(second.ListStages().Count == 0, "Fresh registry instances should not inherit registrations.");
    RequireThrows<StageRegistryException>(() => second.GetStage(new StageId("library_intake")), "Fresh registry instances should not leak stages from other tests.");
  }

  private static void ProductionRegistryHoldsExactlyTheProductionStages()
  {
    var stageIds = PipelineReferenceStages.CreateProductionRegistry().ListStages().Select(stage => stage.StageId).ToHashSet();

    Require(
        stageIds.SetEquals(new[]
        {
          PipelineReferenceStages.DiscoveryStageId,
          PipelineReferenceStages.MetadataExtractionStageId,
          PipelineReferenceStages.ResolveMetadataStageId,
          PipelineReferenceStages.FingerprintStageId,
          CopyStageContracts.JoinExactCopiesStageId,
          PipelineReferenceStages.GenerateThumbnailsStageId,
          CopyStageContracts.JoinNearDuplicatesStageId,
          CaptureStageContracts.ClassifyCaptureStageId,
          CaptureStageContracts.MeasureCameraFramingStageId,
          CaptureStageContracts.AnalyzeColorStageId,
          StoryStageContracts.ReadTracksStageId,
          StoryStageContracts.MergeWorkoutsStageId,
          StoryStageContracts.LinkWorkoutsStageId,
          StoryStageContracts.FindTripsStageId,
          StoryStageContracts.SummarizeDaysStageId,
          StoryStageContracts.FetchWeatherStageId,
          StoryStageContracts.WeatherFromCacheStageId,
          LocationStageContracts.ReadLocationsStageId,
          LocationStageContracts.MergeTimelineStageId,
          PipelineReferenceStages.NamePlacesStageId,
          PipelineReferenceStages.PlaceInTimeStageId,
          FaceStageContracts.DetectFacesStageId,
          FaceStageContracts.ReadFacesStageId,
          FaceStageContracts.MatchFacesStageId,
          FaceStageContracts.LearnPeopleStageId,
          PetStageContracts.DetectPetsStageId,
          CopyDescriptorStageContracts.StoreCopyDescriptorsStageId,
          CopyStageContracts.FindSimilarStageId,
          CopyStageContracts.DetectDuplicatesStageId,
          CopyStageContracts.FuseMetadataStageId,
          CopyStageContracts.ChooseVisualCopyStageId,
          CopyStageContracts.DetectStacksStageId,
          CopyStageContracts.FindStackLevelsStageId,
          LibraryPathStageContracts.StoreLibraryPathsStageId,
          ExportStageContracts.WriteExportStageId,
        }.Concat(AiStages.CreateContracts().Select(contract => contract.StageId))),
        $"The production registry should hold exactly the production stages; got {string.Join(", ", stageIds.Select(stageId => stageId.Value))}.");
  }

  private static StageContract TestStage(
      string stageId,
      string? displayName = null,
      StageCategory category = StageCategory.Core,
      PipelineExecutionClass executionClass = PipelineExecutionClass.StreamingItemWorker,
      ScopePolicy? scopePolicy = null,
      IReadOnlyList<string>? requires = null,
      IReadOnlyList<string>? produces = null,
      IReadOnlyList<string>? optional = null,
      IReadOnlyList<string>? optionalGates = null,
      bool idempotent = true) =>
      new(
          new StageId(stageId),
          (requires ?? Array.Empty<string>()).Select(field => new FieldName(field)).ToArray(),
          (produces ?? new[] { $"{stageId}_output" }).Select(field => new FieldName(field)).ToArray(),
          (optional ?? Array.Empty<string>()).Select(field => new FieldName(field)).ToArray(),
          (optionalGates ?? Array.Empty<string>()).Select(field => new FieldName(field)).ToArray(),
          executionClass,
          scopePolicy,
          displayName ?? stageId.Replace('_', ' '),
          $"Test-only registry fixture for {stageId}.",
          category,
          EstimatedCostPerItem: 1,
          Retryable: true,
          Idempotent: idempotent);

  private static void RequireStageOrder(IReadOnlyList<StageContract> stages, params string[] stageIds)
  {
    var actual = stages.Select(stage => stage.StageId.Value).ToArray();
    Require(actual.SequenceEqual(stageIds, StringComparer.Ordinal), $"Expected stage order {string.Join(", ", stageIds)} but got {string.Join(", ", actual)}.");
  }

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
