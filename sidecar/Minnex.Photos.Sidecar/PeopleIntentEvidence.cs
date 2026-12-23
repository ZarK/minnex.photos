namespace Minnex.Photos.Sidecar;

/// <summary>
/// The face evidence that commands check: who a face is now (a portrait must be the person's own
/// face) and whether a person is in any minnex item (a person in photos cannot be removed). The
/// answer written in the same transaction counts first; a name from the file or an automatic name
/// comes from what learning found.
/// </summary>
internal sealed class PeopleIntentEvidence : IIntentEvidence
{
  public string? FaceOwner(IntentSqlContext ctx, string faceId)
  {
    var answer = ctx.Command("SELECT answer, person_id FROM face_answers WHERE face_id = $id;");
    answer.Parameters.AddWithValue("$id", faceId);
    using (var reader = answer.ExecuteReader())
    {
      if (reader.Read() && !reader.IsDBNull(0))
      {
        return reader.GetString(0) == "person" && !reader.IsDBNull(1) ? Resolve(ctx, reader.GetString(1)) : null;
      }
    }

    var learned = ctx.Command("SELECT owner_person_id FROM face_people WHERE face_id = $id;");
    learned.Parameters.AddWithValue("$id", faceId);
    return learned.ExecuteScalar() is string personId ? Resolve(ctx, personId) : null;
  }

  public bool PersonHasPhotos(IntentSqlContext ctx, string personId)
  {
    var command = ctx.Command("""
        SELECT EXISTS (SELECT 1 FROM item_people WHERE person_id = $id)
            OR EXISTS (SELECT 1 FROM face_answers WHERE person_id = $id AND answer = 'person');
        """);
    command.Parameters.AddWithValue("$id", personId);
    return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
  }

  public IntentInferredPlace? InferredPlace(IntentSqlContext ctx, string minnexItemId) => null;

  public IntentCopyTime? CopyTime(IntentSqlContext ctx, string minnexItemId) => null;

  public IntentCaptureTime? CaptureTime(IntentSqlContext ctx, string minnexItemId) => null;

  public string? ClassifierState(IntentSqlContext ctx, string minnexItemId) => null;

  public IntentAiLabel? AiLabel(IntentSqlContext ctx, string minnexItemId, string label) => null;

  public string? StackOf(IntentSqlContext ctx, string minnexItemId) => null;

  public string? StackOf(IntentSqlContext ctx, string minnexItemId, StackLevel level) => null;

  public IReadOnlyList<string> StackMembers(IntentSqlContext ctx, string stackId) => Array.Empty<string>();

  public string? PlaceName(IntentSqlContext ctx, string placeId) => null;

  /// <summary>A person id through the merges since it was stored.</summary>
  private static string Resolve(IntentSqlContext ctx, string personId)
  {
    var current = personId;
    for (var step = 0; step < PeopleInputs.MaxMergeSteps; step++)
    {
      var command = ctx.Command("SELECT merged_into_person_id FROM persons WHERE id = $id;");
      command.Parameters.AddWithValue("$id", current);
      if (command.ExecuteScalar() is not string next)
      {
        return current;
      }

      current = next;
    }

    return current;
  }
}

/// <summary>
/// The evidence of several features as one: each member answers with the first feature that has a
/// value, so every feature implements only the members its stage computes.
/// </summary>
internal sealed class CombinedIntentEvidence : IIntentEvidence
{
  private readonly IReadOnlyList<IIntentEvidence> parts;

  public CombinedIntentEvidence(IReadOnlyList<IIntentEvidence> parts)
  {
    this.parts = parts;
  }

  public IntentInferredPlace? InferredPlace(IntentSqlContext ctx, string minnexItemId) => First(part => part.InferredPlace(ctx, minnexItemId));

  public IntentCopyTime? CopyTime(IntentSqlContext ctx, string minnexItemId) => First(part => part.CopyTime(ctx, minnexItemId));

  public IntentCaptureTime? CaptureTime(IntentSqlContext ctx, string minnexItemId) => First(part => part.CaptureTime(ctx, minnexItemId));

  public string? ClassifierState(IntentSqlContext ctx, string minnexItemId) => First(part => part.ClassifierState(ctx, minnexItemId));

  public IntentAiLabel? AiLabel(IntentSqlContext ctx, string minnexItemId, string label) => First(part => part.AiLabel(ctx, minnexItemId, label));

  public string? StackOf(IntentSqlContext ctx, string minnexItemId) => First(part => part.StackOf(ctx, minnexItemId));

  public string? StackOf(IntentSqlContext ctx, string minnexItemId, StackLevel level) => First(part => part.StackOf(ctx, minnexItemId, level));

  public IReadOnlyList<string> StackMembers(IntentSqlContext ctx, string stackId) =>
      parts.Select(part => part.StackMembers(ctx, stackId)).FirstOrDefault(members => members.Count > 0) ?? Array.Empty<string>();

  public string? FaceOwner(IntentSqlContext ctx, string faceId) => First(part => part.FaceOwner(ctx, faceId));

  public bool PersonHasPhotos(IntentSqlContext ctx, string personId) => parts.Any(part => part.PersonHasPhotos(ctx, personId));

  public string? PlaceName(IntentSqlContext ctx, string placeId) => First(part => part.PlaceName(ctx, placeId));

  private T? First<T>(Func<IIntentEvidence, T?> read)
      where T : class
  {
    foreach (var part in parts)
    {
      if (read(part) is { } value)
      {
        return value;
      }
    }

    return null;
  }
}
