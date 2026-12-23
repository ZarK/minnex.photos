namespace Minnex.Photos.Pipeline;

public static class PipelineReferenceStages
{
  public static readonly StageId DiscoveryStageId = new("discovery");
  public static readonly StageId MetadataExtractionStageId = new("metadata_extraction");
  public static readonly StageId ResolveMetadataStageId = new("resolve_metadata");
  public static readonly StageId FingerprintStageId = new("fingerprint");
  public static readonly StageId GenerateThumbnailsStageId = new("generate_thumbnails");
  public static readonly StageId NamePlacesStageId = new("name_places");
  public static readonly StageId PlaceInTimeStageId = new("place_in_time");
  public static readonly StageId LibraryIntakeStageId = new("library_intake");
  public static readonly StageId MetadataProjectionStageId = new("metadata_projection");
  public static readonly StageId SimilaritySweepStageId = new("similarity_sweep");
  public static readonly StageId LibraryPostProcessStageId = new("library_post_process");
  public static readonly StageId ArchiveIndexStageId = new("archive_index");
  public static readonly FieldName DiscoveredFilePathField = new("discovered_file_path");
  public static readonly FieldName FileSizeField = new("file_size");
  public static readonly FieldName FileModifiedDateField = new("file_modified_date");
  public static readonly FieldName FileFormatField = new("file_format");
  public static readonly FieldName SourceFolderIdField = new("source_folder_id");
  public static readonly FieldName RelativePathField = new("relative_path");
  public static readonly FieldName FileCopyIdField = new("file_copy_id");
  public static readonly FieldName RevisionIdField = new("revision_id");
  public static readonly FieldName MinnexItemIdField = new("minnex_item_id");
  public static readonly FieldName RawMetadataRecordField = new("raw_metadata_record");
  public static readonly FieldName FileCopyResolutionField = new("file_copy_resolution");
  public static readonly FieldName MinnexItemValuesField = new("minnex_item_values");
  public static readonly FieldName ResolutionProvenanceField = new("resolution_provenance");
  public static readonly FieldName CapturedAtField = new("captured_at");
  public static readonly FieldName LatitudeField = new("latitude");
  public static readonly FieldName LongitudeField = new("longitude");
  public static readonly FieldName CameraMakeField = new("camera_make");
  public static readonly FieldName CameraModelField = new("camera_model");
  public static readonly FieldName DimensionsField = new("dimensions");
  public static readonly FieldName DisplayNameField = new("display_name");
  public static readonly FieldName ContentHashField = new("content_hash");
  public static readonly FieldName FastHashField = new("fast_hash");
  public static readonly FieldName PerceptualHashField = new("perceptual_hash");
  public static readonly FieldName HashStatusField = new("hash_status");
  public static readonly FieldName ThumbnailPathField = new("thumbnail_path");
  public static readonly FieldName AspectRatioField = new("aspect_ratio");
  public static readonly FieldName DecodePathUsedField = new("decode_path_used");
  public static readonly FieldName PlaceIdField = new("place_id");
  public static readonly FieldName AtPlacesField = new("at_places");
  public static readonly FieldName InferredLocationField = new("inferred_location");
  public static readonly FieldName LibraryItemField = new("library_item");
  public static readonly FieldName MetadataProjectionField = new("metadata_projection_output");
  public static readonly FieldName SimilaritySummaryField = new("similarity_sweep_output");
  public static readonly FieldName PostProcessSummaryField = new("library_post_process_output");
  public static readonly FieldName ArchiveRecordField = new("archive_index_output");
  private const int DefaultEstimatedCostPerItem = 1;
  private const int DiscoveryEstimatedCostPerItem = 5;
  private const int FingerprintEstimatedCostPerItem = 20;
  private const int GenerateThumbnailsEstimatedCostPerItem = 60;

  public static IReadOnlyList<StageContract> CreateStageContracts() => new[]
  {
                CreateDiscoveryContract(),
                CreateMetadataExtractionContract(),
                CreateResolveMetadataContract(),
                CreateFingerprintContract(),
                CopyStageContracts.CreateJoinExactCopiesContract(),
                CreateGenerateThumbnailsContract(),
                CopyStageContracts.CreateJoinNearDuplicatesContract(),
                CreateNamePlacesContract(),
                CreatePlaceInTimeContract(),
                CopyStageContracts.CreateDetectDuplicatesContract(),
                CopyStageContracts.CreateFuseMetadataContract(),
                CreateLibraryIntakeContract(),
                CreateMetadataProjectionContract(),
                CreateSimilaritySweepContract(),
                CreateLibraryPostProcessContract(),
                CreateArchiveIndexContract(),
        };

  public static InMemoryStageRegistry CreateRegistry() => new(CreateStageContracts());

  /// <summary>
  /// True for a stage that makes its job's items itself as it walks the job's sources: Discovery over source folders,
  /// and the reading of location files, which emits an item per commit. An import job that starts with one takes no
  /// seed items, and a rerun takes the source job's items as that stage's completed items.
  /// </summary>
  public static bool MakesItsOwnItems(StageId stageId) => stageId == DiscoveryStageId || stageId == LocationStageContracts.ReadLocationsStageId;

  /// <summary>The stages a production runtime runs: discovery, extraction, resolution, fingerprints, the joining of exact copies, thumbnails, the joining of near-duplicates, capture and colour, places, faces and people, the sweeps that join file copies, merge their values and stack bursts, the sweep that stores the paths of the library's previews, the writing of an export's files, the time and place stories, and the image readings.</summary>
  public static InMemoryStageRegistry CreateProductionRegistry() => new(new[]
  {
                CreateDiscoveryContract(),
                CreateMetadataExtractionContract(),
                CreateResolveMetadataContract(),
                CreateFingerprintContract(),
                CopyStageContracts.CreateJoinExactCopiesContract(),
                CreateGenerateThumbnailsContract(),
                CopyStageContracts.CreateJoinNearDuplicatesContract(),
                CaptureStageContracts.CreateClassifyCaptureContract(),
                CaptureStageContracts.CreateMeasureCameraFramingContract(),
                CaptureStageContracts.CreateAnalyzeColorContract(),
                CreateNamePlacesContract(),
                CreatePlaceInTimeContract(),
                FaceStageContracts.CreateDetectFacesContract(),
                FaceStageContracts.CreateReadFacesContract(),
                FaceStageContracts.CreateMatchFacesContract(),
                FaceStageContracts.CreateLearnPeopleContract(),
                PetStageContracts.CreateDetectPetsContract(),
                CopyDescriptorStageContracts.CreateStoreCopyDescriptorsContract(),
                CopyStageContracts.CreateFindSimilarContract(),
                CopyStageContracts.CreateDetectDuplicatesContract(),
                CopyStageContracts.CreateFuseMetadataContract(),
                CopyStageContracts.CreateChooseVisualCopyContract(),
                CopyStageContracts.CreateDetectStacksContract(),
                CopyStageContracts.CreateFindStackLevelsContract(),
                LibraryPathStageContracts.CreateStoreLibraryPathsContract(),
                ExportStageContracts.CreateWriteExportContract(),
        }.Concat(StoryStageContracts.All).Concat(LocationStageContracts.All).Concat(AiStages.CreateContracts()), StoryStageContracts.RootInputFields);

  public static StageContract CreateDiscoveryContract() => new(
          DiscoveryStageId,
          Array.Empty<FieldName>(),
          new[]
          {
                        DiscoveredFilePathField,
                        FileSizeField,
                        FileModifiedDateField,
                        FileFormatField,
                        SourceFolderIdField,
                        RelativePathField,
                        FileCopyIdField,
                        RevisionIdField,
                        MinnexItemIdField,
          },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Discover Files",
          "Scans selected folders and recognizes files the library already knows.",
          StageCategory.Core,
          EstimatedCostPerItem: DiscoveryEstimatedCostPerItem,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 0);

  public static StageContract CreateMetadataExtractionContract() => new(
          MetadataExtractionStageId,
          new[] { DiscoveredFilePathField, RevisionIdField },
          new[] { RawMetadataRecordField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Extract Metadata",
          "Persists raw metadata records and source provenance for discovered media files.",
          StageCategory.Core,
          EstimatedCostPerItem: DefaultEstimatedCostPerItem,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 10);

  public static StageContract CreateFingerprintContract() => new(
          FingerprintStageId,
          new[] { DiscoveredFilePathField, RevisionIdField },
          new[]
          {
                        ContentHashField,
                        FastHashField,
                        HashStatusField,
          },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Fingerprint",
          "Computes exact content hashes for each file.",
          StageCategory.Core,
          EstimatedCostPerItem: FingerprintEstimatedCostPerItem,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 15);

  /// <summary>
  /// Decodes each photo once for its previews. It waits for the copy decision when its job makes one, so a file that
  /// joined a photo with the same bytes is never decoded, nor read by any pixel step after it.
  /// </summary>
  public static StageContract CreateGenerateThumbnailsContract() => new(
          GenerateThumbnailsStageId,
          new[] { FileCopyResolutionField },
          new[]
          {
                        ThumbnailPathField,
                        AspectRatioField,
                        DecodePathUsedField,
                        PerceptualHashField,
          },
          Array.Empty<FieldName>(),
          new[] { CopyStageContracts.CopyDecisionField },
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Generate Thumbnails",
          "Decodes each item once to create its preview images and perceptual hashes.",
          StageCategory.Core,
          EstimatedCostPerItem: GenerateThumbnailsEstimatedCostPerItem,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 25);

  public static StageContract CreateResolveMetadataContract() => new(
          ResolveMetadataStageId,
          new[] { RawMetadataRecordField },
          new[]
          {
                        FileCopyResolutionField,
                        MinnexItemValuesField,
                        ResolutionProvenanceField,
                        CapturedAtField,
                        LatitudeField,
                        LongitudeField,
                        CameraMakeField,
                        CameraModelField,
                        DimensionsField,
                        DisplayNameField,
          },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Resolve Metadata",
          "Selects metadata values per file copy using priority rules.",
          StageCategory.Core,
          EstimatedCostPerItem: 10,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 20);

  /// <summary>
  /// Names the effective location of each minnex item from the offline geodata and finds the homes
  /// and workplace places it was taken at. It runs right after resolution; an item without a
  /// location completes with no place and still gives <see cref="AtPlacesField"/>, so place
  /// inference can follow it. It runs once per photo: it waits for the copy decision when its job
  /// makes one.
  /// </summary>
  public static StageContract CreateNamePlacesContract() => new(
          NamePlacesStageId,
          new[] { MinnexItemValuesField },
          new[] { PlaceIdField, AtPlacesField },
          Array.Empty<FieldName>(),
          new[] { CopyStageContracts.CopyDecisionField },
          PipelineExecutionClass.ProviderBound,
          null,
          "Name Places",
          "Names where each photo was taken from the offline maps and registers, and whose place it was.",
          StageCategory.LocalEnrichment,
          EstimatedCostPerItem: 2,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 30);

  /// <summary>
  /// Finds a place for minnex items without a position of their own from the moment they were taken:
  /// a workout route, a copy with GPS, the visit timeline or a photo with GPS minutes apart. A sweep
  /// over each claimed set and the items around it in time.
  /// </summary>
  public static StageContract CreatePlaceInTimeContract() => new(
          PlaceInTimeStageId,
          new[] { AtPlacesField },
          new[] { InferredLocationField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.ConvergenceSweep,
          ScopePolicy.SelectedPlusNeighbors,
          "Place in Time",
          "Places photos without GPS from the photos, copies, workouts and visits of their moment.",
          StageCategory.LocalEnrichment,
          EstimatedCostPerItem: 1,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 40);

  public static StageContract CreateLibraryIntakeContract() => new(
          LibraryIntakeStageId,
          Array.Empty<FieldName>(),
          new[] { LibraryItemField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Library Intake",
          "Creates initial library item records for selected source media.",
          StageCategory.Core,
          EstimatedCostPerItem: DefaultEstimatedCostPerItem,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 30);

  public static StageContract CreateMetadataProjectionContract() => new(
          MetadataProjectionStageId,
          new[] { LibraryItemField },
          new[] { MetadataProjectionField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Metadata Projection",
          "Projects source metadata into searchable library fields.",
          StageCategory.Core,
          EstimatedCostPerItem: DefaultEstimatedCostPerItem,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 40);

  public static StageContract CreateSimilaritySweepContract() => new(
          SimilaritySweepStageId,
          new[] { MetadataProjectionField },
          new[] { SimilaritySummaryField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.ConvergenceSweep,
          ScopePolicy.ImportScope,
          "Similarity Sweep",
          "Sweeps imported items for similarity relationships.",
          StageCategory.Core,
          EstimatedCostPerItem: DefaultEstimatedCostPerItem,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 50);

  public static StageContract CreateLibraryPostProcessContract() => new(
          LibraryPostProcessStageId,
          new[] { SimilaritySummaryField },
          new[] { PostProcessSummaryField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Library Post Process",
          "Finalizes derived library summaries after relationship analysis.",
          StageCategory.Core,
          EstimatedCostPerItem: DefaultEstimatedCostPerItem,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 60);

  public static StageContract CreateArchiveIndexContract() => new(
          ArchiveIndexStageId,
          new[] { PostProcessSummaryField },
          new[] { ArchiveRecordField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Archive Index",
          "Indexes finalized records for library browsing and retrieval.",
          StageCategory.Core,
          EstimatedCostPerItem: DefaultEstimatedCostPerItem,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 70);
}

public sealed record ReferenceStageParameters(
        int ItemCount = ReferenceStageParameters.DefaultItemCount)
{
  public const int DefaultItemCount = 10;

  public void Validate()
  {
    RequirePositive(ItemCount, nameof(ItemCount));
  }

  public static ReferenceStageParameters CreateDefault()
  {
    var parameters = new ReferenceStageParameters();
    parameters.Validate();
    return parameters;
  }

  private static void RequirePositive(int value, string parameterName)
  {
    if (value <= 0)
    {
      throw ValidationError(parameterName, $"{parameterName} must be greater than zero.");
    }
  }

  private static ReferenceStageParameterValidationException ValidationError(string parameterName, string message) => new(parameterName, message);
}

public sealed class ReferenceStageParameterValidationException : Exception
{
  public ReferenceStageParameterValidationException(string parameterName, string message)
          : base(message)
  {
    ParameterName = parameterName;
    Code = PipelineErrorCode.ValidationError;
  }

  public string ParameterName { get; }

  public PipelineErrorCode Code { get; }
}
