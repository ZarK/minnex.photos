using System.Globalization;

namespace Minnex.Photos.Sidecar;

/// <summary>The text form of a stack id, <c>stack_&lt;id&gt;</c>, that routes and commands use.</summary>
internal static class StackIds
{
  public const string Prefix = "stack_";

  public static string Text(long stackId) => string.Create(CultureInfo.InvariantCulture, $"{Prefix}{stackId}");

  public static long? Parse(string? text) =>
      text is not null && text.StartsWith(Prefix, StringComparison.Ordinal)
          && long.TryParse(text.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
          ? id
          : null;
}

/// <summary>
/// The evidence of the copy, merge and burst stages that user commands check and record: the time
/// a minnex item took from a look-alike ("Not this time" rejects it), its effective capture time
/// (moving a time by some minutes), and the stack it is in with the stack's members (choosing the
/// photo that shows a stack). The members of other stages come from the evidence it wraps.
/// </summary>
internal sealed class CopiesIntentEvidence : IIntentEvidence
{
  private readonly IIntentEvidence? other;

  public CopiesIntentEvidence(IIntentEvidence? other = null)
  {
    this.other = other;
  }

  public IntentCopyTime? CopyTime(IntentSqlContext ctx, string minnexItemId)
  {
    var command = ctx.Command("""
        SELECT captured_at_from, captured_at_local FROM effective_values
        WHERE minnex_item_id = $id AND captured_at_source = 'copy' AND captured_at_from IS NOT NULL AND length(captured_at_local) >= 19;
        """);
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    return reader.Read() ? new IntentCopyTime(reader.GetString(0), reader.GetString(1)[..19]) : null;
  }

  public IntentCaptureTime? CaptureTime(IntentSqlContext ctx, string minnexItemId)
  {
    var command = ctx.Command("""
        SELECT captured_at_local, captured_at_precision FROM effective_values
        WHERE minnex_item_id = $id AND captured_at_local IS NOT NULL;
        """);
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return other?.CaptureTime(ctx, minnexItemId);
    }

    var local = reader.GetString(0);
    var precision = reader.GetString(1);
    return precision == CapturePrecision.Datetime && local.Length >= 19
        ? new IntentCaptureTime(local[..19], true)
        : new IntentCaptureTime(local.Length >= 10 ? $"{local[..10]}T00:00:00" : local, false);
  }

  public string? StackOf(IntentSqlContext ctx, string minnexItemId)
  {
    var command = ctx.Command("SELECT stack_id FROM stack_members WHERE minnex_item_id = $id;");
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() is long stackId ? StackIds.Text(stackId) : null;
  }

  public string? StackOf(IntentSqlContext ctx, string minnexItemId, StackLevel level)
  {
    if (level == StackLevel.Bursts)
    {
      return StackOf(ctx, minnexItemId);
    }

    if (level == StackLevel.Photos)
    {
      return null;
    }

    var command = ctx.Command($"SELECT {StackLevelStore.Column(level)} FROM stack_levels WHERE minnex_item_id = $id AND {StackLevelStore.Column(level)} <> 0;");
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() is long stackId ? StackLevels.Text(level, stackId) : StackOf(ctx, minnexItemId);
  }

  /// <summary>The members of one stack (<c>$stackId</c>) of a level above bursts. The test against 0 lets the query use the index, which holds only stacked items.</summary>
  internal static string LevelMembersSql(StackLevel level) =>
      $"SELECT minnex_item_id FROM stack_levels WHERE {StackLevelStore.Column(level)} = $stackId AND {StackLevelStore.Column(level)} <> 0 ORDER BY minnex_item_id;";

  public IReadOnlyList<string> StackMembers(IntentSqlContext ctx, string stackId)
  {
    if (StackLevels.ParseText(stackId) is not var (level, id))
    {
      return Array.Empty<string>();
    }

    var command = level == StackLevel.Bursts
        ? ctx.Command("SELECT minnex_item_id FROM stack_members WHERE stack_id = $stackId ORDER BY position;")
        : ctx.Command(LevelMembersSql(level));
    command.Parameters.AddWithValue("$stackId", id);
    var members = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      members.Add(reader.GetString(0));
    }

    return members;
  }

  public IntentInferredPlace? InferredPlace(IntentSqlContext ctx, string minnexItemId) => other?.InferredPlace(ctx, minnexItemId);

  public string? ClassifierState(IntentSqlContext ctx, string minnexItemId) => other?.ClassifierState(ctx, minnexItemId);

  public IntentAiLabel? AiLabel(IntentSqlContext ctx, string minnexItemId, string label) => other?.AiLabel(ctx, minnexItemId, label);

  public string? FaceOwner(IntentSqlContext ctx, string faceId) => other?.FaceOwner(ctx, faceId);

  public bool PersonHasPhotos(IntentSqlContext ctx, string personId) => other?.PersonHasPhotos(ctx, personId) ?? false;

  public string? PlaceName(IntentSqlContext ctx, string placeId) => other?.PlaceName(ctx, placeId);
}
