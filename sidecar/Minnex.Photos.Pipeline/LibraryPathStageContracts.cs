namespace Minnex.Photos.Pipeline;

/// <summary>
/// The paths a library stores for the files in its folder: a library made before it stored them relative to its
/// folder has them stored so, once, by a sweep the engine runs for itself.
/// </summary>
public static class LibraryPathStageContracts
{
  public static readonly StageId StoreLibraryPathsStageId = new("store_library_paths");

  /// <summary>How many stored paths the sweep made relative to the library folder.</summary>
  public static readonly FieldName LibraryPathsField = new("library_paths");

  /// <summary>
  /// A library-wide sweep that needs no field: it reads every preview of the library whatever its job is seeded with,
  /// so the engine seeds it with one minnex item.
  /// </summary>
  public static StageContract CreateStoreLibraryPathsContract() => new(
          StoreLibraryPathsStageId,
          Array.Empty<FieldName>(),
          new[] { LibraryPathsField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.ConvergenceSweep,
          ScopePolicy.LibraryWide,
          "Store Library Paths",
          "Stores the paths of the previews the library keeps in its folder relative to that folder, so the library opens from any folder.",
          StageCategory.LocalEnrichment,
          EstimatedCostPerItem: 1,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 90);
}
