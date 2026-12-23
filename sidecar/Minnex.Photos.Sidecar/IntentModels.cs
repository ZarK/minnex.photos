using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>The kinds of things a decision is about. Each has a permanent id.</summary>
internal static class IntentTargetKind
{
  public const string MinnexItem = "minnex_item";
  public const string FileCopy = "file_copy";
  public const string FileCopyPair = "file_copy_pair";
  public const string Person = "person";
  public const string PersonPair = "person_pair";
  public const string Face = "face";
  public const string FacePair = "face_pair";
  public const string PersonDate = "person_date";
  public const string Home = "home";
  public const string HomeStay = "home_stay";
  public const string Workplace = "workplace";
  public const string WorkplaceSite = "workplace_site";
  public const string WorkplaceStint = "workplace_stint";
  public const string UserPlace = "user_place";
  public const string RecurringPlaceDismissal = "recurring_place_dismissal";
  public const string Album = "album";
  public const string AlbumFolder = "album_folder";
  public const string Derivative = "derivative";
  public const string LibrarySetting = "library_setting";
}

/// <summary>Who made a change: the user, the engine carrying intent through an identity event, or an import of earlier decisions.</summary>
internal static class IntentActor
{
  public const string User = "user";
  public const string Engine = "engine";
  public const string Migration = "migration";

  public static bool IsKnown(string? actor) => actor is User or Engine or Migration;
}

/// <summary>The surfaces a decision can be made on (<c>intent_change_sets.surface</c>).</summary>
internal static class IntentSurface
{
  public const string Engine = "engine";

  /// <summary>The import wizard: the steps chosen for an import.</summary>
  public const string Import = "import";

  public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
  {
    "photo_view", "compare_files", "library_selection_bar", "tidy_where", "tidy_sorter", "tidy_when",
    "tidy_time_window", "tidy_scans", "tidy_leave_out", "people_page", "face_review", "photo_faces",
    "person_page", "what_is_this_place", "workout_page", "sensitive_filter", "special_days_settings",
    "albums", "distance_filter", "settings", "migration", Import, Engine,
  };
}

/// <summary>
/// One key of user intent: one field of one target. A pair target keeps its smaller id in
/// <see cref="TargetId"/>. List fields are one key per element, for example <c>keyword:beach</c>.
/// </summary>
internal sealed record IntentKey(string TargetKind, string TargetId, string? TargetId2, string Field)
{
  public static IntentKey Of(string targetKind, string targetId, string field) => new(targetKind, targetId, null, field);

  public static IntentKey Pair(string targetKind, string firstId, string secondId, string field) =>
      string.CompareOrdinal(firstId, secondId) <= 0
          ? new IntentKey(targetKind, firstId, secondId, field)
          : new IntentKey(targetKind, secondId, firstId, field);

  /// <summary>The part of the field after its first colon, for list fields such as <c>keyword:beach</c>.</summary>
  public string FieldElement => Field[(Field.IndexOf(':', StringComparison.Ordinal) + 1)..];

  /// <summary>The field without its element, for example <c>keyword</c>.</summary>
  public string FieldName => Field.IndexOf(':', StringComparison.Ordinal) is var colon and >= 0 ? Field[..colon] : Field;
}

/// <summary>A command as it arrives: <c>POST /api/app/intent/&lt;command&gt;</c> (JSON-RPC <c>intent.&lt;command&gt;</c>).</summary>
/// <param name="Group">Ties several commands to one Undo. Without it the command's change set is its own group.</param>
/// <param name="Session">The renderer session, for the per-session Undo of the last groups.</param>
/// <param name="Label">The sentence the undo notice and the history show; the engine writes one when absent.</param>
/// <param name="Origin">Who made the decision. Requests over REST are always <c>user</c>.</param>
internal sealed record IntentCommandRequest(
    string Command,
    IReadOnlyList<string> Targets,
    JsonElement Payload,
    string Surface,
    string? Group = null,
    string? Session = null,
    string? Label = null,
    string? TraceId = null,
    string? SpanId = null,
    string Origin = IntentActor.User,
    bool DryRun = false);

/// <summary>What a command returns at once: its log entries, what it touched and the derivations it queued.</summary>
internal sealed record IntentCommandResult(
    string Command,
    string? ChangeSetId,
    string? Group,
    IReadOnlyList<string> LogIds,
    IReadOnlyList<string> AffectedMinnexItemIds,
    IReadOnlyList<string> AffectedPersonIds,
    IReadOnlyList<string> Derivations,
    IReadOnlyDictionary<string, JsonNode?> Created,
    IntentRevertSummary? Revert = null,
    string? Label = null,
    bool DryRun = false);

/// <summary>What an undo or Put back did: how many changes it reverted and how many it left because they were changed since.</summary>
/// <param name="RevertedChangeSetIds">The change sets whose changes were reverted.</param>
/// <param name="ChangedSince">Changes left as they are because a later change set the same key.</param>
/// <param name="ChangedSinceMinnexItems">The minnex items with such a change, for "3 of these photos were changed since".</param>
internal sealed record IntentRevertSummary(
    IReadOnlyList<string> RevertedChangeSetIds,
    int Reverted,
    int ChangedSince,
    int ChangedSinceMinnexItems,
    int AlreadyReverted);

/// <summary>An invalid command. It changes nothing and is answered with VALIDATION_ERROR and the field.</summary>
internal sealed class IntentValidationException : Exception
{
  public IntentValidationException(string field, string message)
      : base(message)
  {
    Field = field;
  }

  public string Field { get; }
}
