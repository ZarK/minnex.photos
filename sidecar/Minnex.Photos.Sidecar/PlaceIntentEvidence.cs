namespace Minnex.Photos.Sidecar;

/// <summary>
/// The place members of <see cref="IIntentEvidence"/>: the inferred place that "Not here" rejects,
/// and the name of a place for history lines. Every other member is answered by the evidence of
/// the features it wraps; without one, the library has no such values.
/// </summary>
internal sealed class PlaceIntentEvidence : IIntentEvidence
{
  private readonly IIntentEvidence? others;

  public PlaceIntentEvidence(IIntentEvidence? others = null) => this.others = others;

  /// <summary>The inferred place of a minnex item, or null when it has none.</summary>
  public IntentInferredPlace? InferredPlace(IntentSqlContext ctx, string minnexItemId)
  {
    var command = ctx.Command("SELECT how, latitude, longitude FROM item_inferred_places WHERE minnex_item_id = $id;");
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    return reader.Read() ? new IntentInferredPlace(reader.GetString(0), reader.GetDouble(1), reader.GetDouble(2)) : null;
  }

  /// <summary>The name the library shows for a place or a user place, or null for an unknown id.</summary>
  public string? PlaceName(IntentSqlContext ctx, string placeId)
  {
    var command = ctx.Command("""
        SELECT name FROM places WHERE id = $id
        UNION ALL
        SELECT name FROM user_places WHERE id = $id AND name IS NOT NULL
        LIMIT 1;
        """);
    command.Parameters.AddWithValue("$id", placeId);
    return command.ExecuteScalar() as string;
  }

  public IntentCopyTime? CopyTime(IntentSqlContext ctx, string minnexItemId) => others?.CopyTime(ctx, minnexItemId);

  public IntentCaptureTime? CaptureTime(IntentSqlContext ctx, string minnexItemId) => others?.CaptureTime(ctx, minnexItemId);

  public string? ClassifierState(IntentSqlContext ctx, string minnexItemId) => others?.ClassifierState(ctx, minnexItemId);

  public IntentAiLabel? AiLabel(IntentSqlContext ctx, string minnexItemId, string label) => others?.AiLabel(ctx, minnexItemId, label);

  public string? StackOf(IntentSqlContext ctx, string minnexItemId) => others?.StackOf(ctx, minnexItemId);

  public string? StackOf(IntentSqlContext ctx, string minnexItemId, StackLevel level) => others?.StackOf(ctx, minnexItemId, level);

  public IReadOnlyList<string> StackMembers(IntentSqlContext ctx, string stackId) => others?.StackMembers(ctx, stackId) ?? [];

  public string? FaceOwner(IntentSqlContext ctx, string faceId) => others?.FaceOwner(ctx, faceId);

  public bool PersonHasPhotos(IntentSqlContext ctx, string personId) => others?.PersonHasPhotos(ctx, personId) ?? false;
}
