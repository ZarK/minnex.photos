using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

internal static class PipelineReferenceStageTests
{
  public static void Run()
  {
    RegistersEchoTestStages();
    ResolvesEchoDependentDag();
    CompletesReferenceMetadataResolution();
    ValidatesDefaultSeedParameters();
    RejectsInvalidSeedParameters();
  }

  private static void RegistersEchoTestStages()
  {
    var registry = PipelineReferenceStages.CreateRegistry();
    var stages = registry.ListStages();

    Require(stages.Count == 16, "Reference registry should contain Discovery, Extract Metadata, Resolve Metadata, Fingerprint, Join Exact Copies, Generate Thumbnails, Join Near-Duplicates, the two place stages, the copy detection and merge sweeps, and five downstream stages.");
    var discovery = registry.GetStage(PipelineReferenceStages.DiscoveryStageId);
    Require(discovery.Requires.Count == 0, "discovery should not require upstream fields.");
    Require(discovery.ExecutionClass == PipelineExecutionClass.StreamingItemWorker, "discovery should register as a streaming item worker.");
    Require(discovery.Produces.Select(field => field.Value).SequenceEqual(new[] { "discovered_file_path", "file_size", "file_modified_date", "file_format", "source_folder_id", "relative_path", "file_copy_id", "revision_id", "minnex_item_id" }, StringComparer.Ordinal), "discovery should expose the file, its file copy, revision and minnex item.");
    var metadataExtraction = registry.GetStage(PipelineReferenceStages.MetadataExtractionStageId);
    Require(metadataExtraction.DisplayName == "Extract Metadata", "metadata_extraction should expose the product display name.");
    Require(metadataExtraction.Category == StageCategory.Core, "metadata_extraction should register as a core stage.");
    Require(metadataExtraction.Requires.SequenceEqual(new[] { PipelineReferenceStages.DiscoveredFilePathField, PipelineReferenceStages.RevisionIdField }), "metadata_extraction should require discovered_file_path and revision_id.");
    Require(metadataExtraction.Produces.Single() == PipelineReferenceStages.RawMetadataRecordField, "metadata_extraction should produce raw_metadata_record.");
    Require(metadataExtraction.ExecutionClass == PipelineExecutionClass.StreamingItemWorker, "metadata_extraction should register as a streaming item worker.");
    Require(metadataExtraction.Retryable, "metadata_extraction should be retryable.");
    Require(metadataExtraction.Idempotent, "metadata_extraction should be idempotent.");
    var metadataResolution = registry.GetStage(PipelineReferenceStages.ResolveMetadataStageId);
    Require(metadataResolution.DisplayName == "Resolve Metadata", "resolve_metadata should expose the product display name.");
    Require(metadataResolution.Category == StageCategory.Core, "resolve_metadata should register as a core stage.");
    Require(metadataResolution.Requires.Single() == PipelineReferenceStages.RawMetadataRecordField, "resolve_metadata should require raw_metadata_record.");
    Require(metadataResolution.Produces.Select(field => field.Value).SequenceEqual(new[] { "file_copy_resolution", "minnex_item_values", "resolution_provenance", "captured_at", "latitude", "longitude", "camera_make", "camera_model", "dimensions", "display_name" }, StringComparer.Ordinal), "resolve_metadata should expose resolved library fields.");
    Require(metadataResolution.ExecutionClass == PipelineExecutionClass.StreamingItemWorker, "resolve_metadata should register as a streaming item worker.");
    Require(metadataResolution.ScopePolicy is null, "resolve_metadata should have a null scope policy.");
    Require(metadataResolution.Retryable, "resolve_metadata should be retryable.");
    Require(metadataResolution.Idempotent, "resolve_metadata should be idempotent.");
    var fingerprint = registry.GetStage(PipelineReferenceStages.FingerprintStageId);
    Require(fingerprint.DisplayName == "Fingerprint", "fingerprint should expose the product display name.");
    Require(fingerprint.Category == StageCategory.Core, "fingerprint should register as a core stage.");
    Require(fingerprint.Requires.SequenceEqual(new[] { PipelineReferenceStages.DiscoveredFilePathField, PipelineReferenceStages.RevisionIdField }), "fingerprint should require discovered_file_path and revision_id.");
    Require(fingerprint.Produces.Select(field => field.Value).SequenceEqual(new[] { "content_hash", "fast_hash", "hash_status" }, StringComparer.Ordinal), "fingerprint should produce the content hash field contract.");
    Require(fingerprint.EstimatedCostPerItem == 20, "fingerprint should declare the content-hash estimated cost.");
    Require(fingerprint.ExecutionClass == PipelineExecutionClass.StreamingItemWorker, "fingerprint should register as a streaming item worker.");
    Require(fingerprint.ScopePolicy is null, "fingerprint should have a null scope policy.");
    Require(fingerprint.Retryable, "fingerprint should be retryable.");
    Require(fingerprint.Idempotent, "fingerprint should be idempotent.");
    var generateThumbnails = registry.GetStage(PipelineReferenceStages.GenerateThumbnailsStageId);
    Require(generateThumbnails.DisplayName == "Generate Thumbnails", "generate_thumbnails should expose the product display name.");
    Require(generateThumbnails.Category == StageCategory.Core, "generate_thumbnails should register as a core stage.");
    Require(generateThumbnails.Requires.Single() == PipelineReferenceStages.FileCopyResolutionField, "generate_thumbnails should require the file copy resolution.");
    Require(generateThumbnails.Produces.Select(field => field.Value).SequenceEqual(new[] { "thumbnail_path", "aspect_ratio", "decode_path_used", "perceptual_hash" }, StringComparer.Ordinal), "generate_thumbnails should produce thumbnail path, aspect ratio, decode path and perceptual hash.");
    Require(generateThumbnails.ExecutionClass == PipelineExecutionClass.StreamingItemWorker, "generate_thumbnails should register as a streaming item worker.");
    Require(generateThumbnails.ScopePolicy is null, "generate_thumbnails should have a null scope policy.");
    Require(generateThumbnails.Retryable, "generate_thumbnails should be retryable.");
    Require(generateThumbnails.Idempotent, "generate_thumbnails should be idempotent.");
    var join = registry.GetStage(CopyStageContracts.JoinExactCopiesStageId);
    Require(
        join.ExecutionClass == PipelineExecutionClass.StreamingItemWorker && join.ScopePolicy is null
            && join.Requires.SequenceEqual(new[] { PipelineReferenceStages.ContentHashField })
            && join.Produces.SequenceEqual(new[] { CopyStageContracts.CopyDecisionField })
            && join.Description == "Groups identical files under one item before pixel decoding.",
        "join_exact_copies should stream each file after its content hash, produce its copy decision, and expose a clear description.");
    Require(
        generateThumbnails.OptionalGates.SequenceEqual(new[] { CopyStageContracts.CopyDecisionField })
            && registry.GetStage(PipelineReferenceStages.NamePlacesStageId).OptionalGates.SequenceEqual(new[] { CopyStageContracts.CopyDecisionField }),
        "generate_thumbnails and name_places should wait for the copy decision when the job makes one.");
    var near = registry.GetStage(CopyStageContracts.JoinNearDuplicatesStageId);
    Require(
        near.ExecutionClass == PipelineExecutionClass.StreamingItemWorker && near.ScopePolicy is null
            && near.Requires.SequenceEqual(new[] { PipelineReferenceStages.ThumbnailPathField })
            && near.Produces.SequenceEqual(new[] { CopyStageContracts.NearDuplicateDecisionField })
            && near.Description == "Groups resized, re-saved, or rotated duplicate files before AI analysis.",
        "join_near_duplicates should stream each file after its previews, produce its near-duplicate decision, and expose a clear description.");
    var copies = registry.GetStage(CopyStageContracts.DetectDuplicatesStageId);
    Require(
        copies.ExecutionClass == PipelineExecutionClass.ConvergenceSweep && copies.ScopePolicy == ScopePolicy.LibraryWide
            && copies.Requires.SequenceEqual(new[] { PipelineReferenceStages.ContentHashField, PipelineReferenceStages.PerceptualHashField })
            && copies.Produces.SequenceEqual(new[] { CopyStageContracts.FileCopyMembershipField })
            && copies.OptionalGates.SequenceEqual(new[] { CopyStageContracts.NearDuplicateDecisionField })
            && copies.Description == "Groups Live Photo clips, RAW pairs, edited versions, and visual copies into one item. Items appear in Library as each batch finishes.",
        "detect_duplicates should be a library-wide sweep after the hashes, and after the near-duplicate decision when the job makes one, that produces the file copy membership and describes Library visibility.");
    var fuse = registry.GetStage(CopyStageContracts.FuseMetadataStageId);
    Require(
        fuse.ExecutionClass == PipelineExecutionClass.ConvergenceSweep && fuse.Requires.SequenceEqual(new[] { CopyStageContracts.FileCopyMembershipField })
            && fuse.Produces.Select(field => field.Value).SequenceEqual(new[] { "canonical_file_copy_id", "merged_values", "effective_capture_time", "effective_location" }, StringComparer.Ordinal)
            && fuse.Description == "Selects the primary display file and combines dates, GPS, and metadata across grouped files.",
        "fuse_metadata should follow copy detection, produce the canonical copy, merged and effective values, and expose a clear description.");
    var production = PipelineReferenceStages.CreateProductionRegistry();
    var chooseVisualCopy = production.GetStage(CopyStageContracts.ChooseVisualCopyStageId);
    Require(
        chooseVisualCopy.Description == "Updates the display file when you pick a preferred copy.",
        "choose_visual_copy should expose a clear description.");
    var similar = production.GetStage(CopyStageContracts.FindSimilarStageId);
    Require(
        similar.ExecutionClass == PipelineExecutionClass.ConvergenceSweep && similar.Requires.SequenceEqual(new[] { AiStages.ImageEmbeddingField })
            && similar.Produces.SequenceEqual(new[] { CopyStageContracts.SimilarItemsField, CopyStageContracts.NearDuplicateGroupField }),
        "find_similar should follow the image embedding and produce the look-alikes and near-duplicate groups.");
    var stacks = production.GetStage(CopyStageContracts.DetectStacksStageId);
    Require(
        stacks.ExecutionClass == PipelineExecutionClass.ConvergenceSweep && stacks.ScopePolicy == ScopePolicy.ImportScope
            && stacks.Requires.SequenceEqual(new[] { CopyStageContracts.EffectiveCaptureTimeField }) && stacks.Produces.SequenceEqual(new[] { CopyStageContracts.StackIdField }),
        "detect_stacks should follow the effective capture time alone, not the look-alikes, and produce the stack.");
    Require(registry.FindStage(CopyStageContracts.DetectStacksStageId) is null, "The reference registry has no copy stages, so it has no burst stage.");
    Require(generateThumbnails.EstimatedCostPerItem == 60, "generate_thumbnails should declare the product estimated cost.");
    Require(registry.GetStage(PipelineReferenceStages.LibraryIntakeStageId).Produces.Single() == PipelineReferenceStages.LibraryItemField, "library_intake should produce library_item.");
    var dependent = registry.GetStage(PipelineReferenceStages.MetadataProjectionStageId);
    Require(dependent.Requires.Single() == PipelineReferenceStages.LibraryItemField, "metadata_projection should require library_item.");
    Require(dependent.Produces.Single() == PipelineReferenceStages.MetadataProjectionField, "metadata_projection should produce its own output field.");
    var convergence = registry.GetStage(PipelineReferenceStages.SimilaritySweepStageId);
    Require(convergence.ExecutionClass == PipelineExecutionClass.ConvergenceSweep, "similarity_sweep should be a convergence-sweep stage.");
    Require(convergence.Requires.Single() == PipelineReferenceStages.MetadataProjectionField, "similarity_sweep should require dependent output.");
    var postProcess = registry.GetStage(PipelineReferenceStages.LibraryPostProcessStageId);
    Require(postProcess.Requires.Single() == PipelineReferenceStages.SimilaritySummaryField, "library_post_process should require convergence output.");
    var archive = registry.GetStage(PipelineReferenceStages.ArchiveIndexStageId);
    Require(archive.Requires.Single() == PipelineReferenceStages.PostProcessSummaryField, "archive_index should require post-process output.");
  }

  private static void ResolvesEchoDependentDag()
  {
    var resolver = new PipelineDagResolver(PipelineReferenceStages.CreateRegistry());
    var dag = resolver.Resolve(new PipelineDagResolutionRequest(new[]
    {
                        PipelineReferenceStages.MetadataProjectionStageId,
                        PipelineReferenceStages.LibraryIntakeStageId,
                }));

    Require(dag.Edges.Count == 1, "Reference DAG should contain one dependency edge.");
    var edge = dag.Edges.Single();
    Require(edge.FromStageId == PipelineReferenceStages.LibraryIntakeStageId, "library_intake should be the upstream dependency.");
    Require(edge.ToStageId == PipelineReferenceStages.MetadataProjectionStageId, "metadata_projection should be downstream.");
    Require(edge.FieldName == PipelineReferenceStages.LibraryItemField, "Reference DAG edge should be for library_item.");
    Require(edge.DependencyType == PipelineDagDependencyType.Required, "Reference DAG edge should be required.");
    RequireStageOrder(dag.Tiers[0].StageIds, "library_intake");
    RequireStageOrder(dag.Tiers[1].StageIds, "metadata_projection");

    var fingerprintParallelDag = resolver.Resolve(new PipelineDagResolutionRequest(new[]
    {
                        PipelineReferenceStages.DiscoveryStageId,
                        PipelineReferenceStages.MetadataExtractionStageId,
                        PipelineReferenceStages.FingerprintStageId,
                }));
    Require(fingerprintParallelDag.Edges.Count == 4 && fingerprintParallelDag.Edges.All(edge => edge.FromStageId == PipelineReferenceStages.DiscoveryStageId), "Fingerprint and metadata extraction should both depend only on discovery, for the file path and the revision.");
    Require(fingerprintParallelDag.Edges.Any(edge => edge.FromStageId == PipelineReferenceStages.DiscoveryStageId && edge.ToStageId == PipelineReferenceStages.FingerprintStageId && edge.FieldName == PipelineReferenceStages.DiscoveredFilePathField), "Fingerprint should depend on discovered_file_path from discovery.");
    Require(fingerprintParallelDag.Edges.Any(edge => edge.FromStageId == PipelineReferenceStages.DiscoveryStageId && edge.ToStageId == PipelineReferenceStages.MetadataExtractionStageId && edge.FieldName == PipelineReferenceStages.DiscoveredFilePathField), "Metadata extraction should depend on discovered_file_path from discovery.");
    Require(!fingerprintParallelDag.Edges.Any(edge =>
            (edge.FromStageId == PipelineReferenceStages.MetadataExtractionStageId && edge.ToStageId == PipelineReferenceStages.FingerprintStageId)
            || (edge.FromStageId == PipelineReferenceStages.FingerprintStageId && edge.ToStageId == PipelineReferenceStages.MetadataExtractionStageId)),
            "Fingerprint must schedule independently of metadata extraction.");
    RequireStageOrder(fingerprintParallelDag.Tiers[0].StageIds, "discovery");
    Require(fingerprintParallelDag.Tiers[1].StageIds.Select(stageId => stageId.Value).OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(new[] { "fingerprint", "metadata_extraction" }, StringComparer.Ordinal), "Fingerprint and metadata extraction should share the discovery-dependent readiness tier.");

    var resolutionDag = resolver.Resolve(new PipelineDagResolutionRequest(new[]
    {
                        PipelineReferenceStages.DiscoveryStageId,
                        PipelineReferenceStages.MetadataExtractionStageId,
                        PipelineReferenceStages.ResolveMetadataStageId,
                }));
    Require(resolutionDag.Edges.Count == 3, "Resolve Metadata should depend on raw metadata after discovery.");
    Require(resolutionDag.Edges.Any(edge => edge.FromStageId == PipelineReferenceStages.MetadataExtractionStageId && edge.ToStageId == PipelineReferenceStages.ResolveMetadataStageId && edge.FieldName == PipelineReferenceStages.RawMetadataRecordField), "Resolve Metadata should depend on raw_metadata_record from metadata extraction.");
    RequireStageOrder(resolutionDag.Tiers[0].StageIds, "discovery");
    RequireStageOrder(resolutionDag.Tiers[1].StageIds, "metadata_extraction");
    RequireStageOrder(resolutionDag.Tiers[2].StageIds, "resolve_metadata");

    var thumbnailDag = resolver.Resolve(new PipelineDagResolutionRequest(new[]
    {
                        PipelineReferenceStages.DiscoveryStageId,
                        PipelineReferenceStages.MetadataExtractionStageId,
                        PipelineReferenceStages.ResolveMetadataStageId,
                        PipelineReferenceStages.FingerprintStageId,
                        PipelineReferenceStages.GenerateThumbnailsStageId,
                }));
    Require(thumbnailDag.Edges.Any(edge => edge.FromStageId == PipelineReferenceStages.ResolveMetadataStageId && edge.ToStageId == PipelineReferenceStages.GenerateThumbnailsStageId && edge.FieldName == PipelineReferenceStages.FileCopyResolutionField), "Generate Thumbnails should depend on file_copy_resolution from Resolve Metadata.");
    Require(!thumbnailDag.Edges.Any(edge =>
            (edge.FromStageId == PipelineReferenceStages.FingerprintStageId && edge.ToStageId == PipelineReferenceStages.GenerateThumbnailsStageId)
            || (edge.FromStageId == PipelineReferenceStages.GenerateThumbnailsStageId && edge.ToStageId == PipelineReferenceStages.FingerprintStageId)),
            "Generate Thumbnails must schedule independently of Fingerprint.");
    RequireStageOrder(thumbnailDag.Tiers[2].StageIds, "resolve_metadata");
    RequireStageOrder(thumbnailDag.Tiers[3].StageIds, "generate_thumbnails");

    var convergenceDag = resolver.Resolve(new PipelineDagResolutionRequest(new[]
    {
                        PipelineReferenceStages.SimilaritySweepStageId,
                        PipelineReferenceStages.MetadataProjectionStageId,
                        PipelineReferenceStages.LibraryIntakeStageId,
                }));
    Require(convergenceDag.Edges.Count == 2, "Echo convergence DAG should contain echo and convergence dependencies.");
    RequireStageOrder(convergenceDag.Tiers[0].StageIds, "library_intake");
    RequireStageOrder(convergenceDag.Tiers[1].StageIds, "metadata_projection");
    RequireStageOrder(convergenceDag.Tiers[2].StageIds, "similarity_sweep");

    var fiveStageDag = resolver.Resolve(new PipelineDagResolutionRequest(new[]
    {
                        PipelineReferenceStages.LibraryIntakeStageId,
                        PipelineReferenceStages.MetadataProjectionStageId,
                        PipelineReferenceStages.SimilaritySweepStageId,
                        PipelineReferenceStages.LibraryPostProcessStageId,
                        PipelineReferenceStages.ArchiveIndexStageId,
                }));
    Require(fiveStageDag.Edges.Count == 4, "Five-stage echo DAG should contain the full dependency chain.");
    RequireStageOrder(fiveStageDag.Tiers[3].StageIds, "library_post_process");
    RequireStageOrder(fiveStageDag.Tiers[4].StageIds, "archive_index");
  }

  private static void CompletesReferenceMetadataResolution()
  {
    var executor = new ReferenceResolveMetadataStageExecutor();
    var result = executor.Execute(new StageExecutionContext(
        "item_123",
        "subtask_123",
        "job_123",
        "C:\\Photos\\example.jpg",
        "media_123",
        default));

    Require(executor.StageId == PipelineReferenceStages.ResolveMetadataStageId, "Reference metadata resolution should execute the Resolve Metadata stage.");
    Require(result.Success, "Reference metadata resolution should complete successfully.");
    var outputFields = result.OutputFields ?? throw new InvalidOperationException("Reference metadata resolution should return stage outputs.");
    Require(outputFields.Keys.OrderBy(field => field, StringComparer.Ordinal).SequenceEqual(
        PipelineReferenceStages.CreateResolveMetadataContract().Produces.Select(field => field.Value).OrderBy(field => field, StringComparer.Ordinal),
        StringComparer.Ordinal), "Reference metadata resolution should return every field in the Resolve Metadata contract.");
    Require(outputFields.Values.All(value => value == "media_123"), "Reference metadata resolution should retain the library item reference for each output.");
  }

  private static void ValidatesDefaultSeedParameters()
  {
    var parameters = ReferenceStageParameters.CreateDefault();

    Require(parameters.ItemCount == 10, "Default itemCount should be 10.");
  }

  private static void RejectsInvalidSeedParameters()
  {
    RequireInvalid(new ReferenceStageParameters(ItemCount: 0), "ItemCount");
  }

  private static void RequireInvalid(ReferenceStageParameters parameters, string parameterName)
  {
    var exception = RequireThrows<ReferenceStageParameterValidationException>(parameters.Validate, $"Invalid {parameterName} should fail validation.");
    Require(exception.Code == PipelineErrorCode.ValidationError, $"Invalid {parameterName} should report validation error code.");
    Require(exception.ParameterName == parameterName, $"Invalid {parameterName} should identify the parameter.");
  }

  private static void RequireStageOrder(IReadOnlyList<StageId> actual, params string[] expected) =>
          Require(actual.Select(stageId => stageId.Value).SequenceEqual(expected, StringComparer.Ordinal), $"Expected stage order {string.Join(", ", expected)} but got {string.Join(", ", actual.Select(stageId => stageId.Value))}.");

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
