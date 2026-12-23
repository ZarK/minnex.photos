namespace Minnex.Photos.Sidecar;

/// <summary>
/// Receives the minnex items whose derived values or user intent changed. Stages, sweeps and the
/// intent service publish after their commit; the library facet feed and the library.changed event
/// follow from it. Publishing never blocks on the work it causes.
/// </summary>
internal interface ILibraryChangeSink
{
  void Publish(LibraryChange change);
}

/// <summary>
/// One change: the affected minnex items (or the whole library), what caused it, and, when known,
/// the filter dimensions whose values it touched. <see cref="Applied"/> is set on the change that
/// announces a user intent write's derivations (the <c>intent.applied</c> event). A change
/// <see cref="ChangedOnly"/> asks for its items to be refreshed and announces only those whose
/// values in the library view changed: the refresh after a job whose stages announced their own changes.
/// </summary>
internal sealed record LibraryChange(
    IReadOnlyList<string> MinnexItemIds,
    LibraryChangeCause Cause,
    IReadOnlyList<string>? Dimensions = null,
    bool WholeLibrary = false,
    IntentApplied? Applied = null,
    bool ChangedOnly = false);

/// <summary>
/// The derivations user intent change sets queued, and what runs each (<c>intent.applied</c>): with the command
/// that wrote them, the people they touched and the trace id of the write, when known.
/// </summary>
internal sealed record IntentApplied(
    IReadOnlyList<string> ChangeSetIds,
    IReadOnlyList<IntentDerivationStatus> Derivations,
    string? Command = null,
    IReadOnlyList<string>? PersonIds = null,
    string? TraceId = null);

/// <summary>
/// One derivation of an intent write: <c>queued</c> in an enrichment job, <c>published</c> as a
/// dimension change, <c>on_read</c> for a value queries compute, <c>waiting</c> for a job before it
/// that works on the same items, or <c>skipped</c> with the reason.
/// </summary>
internal sealed record IntentDerivationStatus(string Derivation, string State, IReadOnlyList<string> StageIds, string? JobId = null, string? Reason = null);

internal enum LibraryChangeCause
{
  /// <summary>A new or changed minnex item arrived through an import stage.</summary>
  Import,

  /// <summary>A background sweep re-derived values.</summary>
  Sweep,

  /// <summary>A user intent write or its derivations.</summary>
  Write,
}
