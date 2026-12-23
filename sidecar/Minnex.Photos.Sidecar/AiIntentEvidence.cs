namespace Minnex.Photos.Sidecar;

/// <summary>
/// The evidence of the image readings for the intent commands: the classifier's state that
/// <c>setSensitivity</c> records with an override, and the AI keyword or tag that
/// <c>rejectAiKeyword</c> takes away. The other members belong to other features and are answered
/// by their evidence, given as <c>others</c>; without it a library has no such values.
/// </summary>
internal sealed class AiIntentEvidence : IIntentEvidence
{
  private readonly ImageReadingVocabularies vocabularies;
  private readonly IIntentEvidence? others;

  public AiIntentEvidence(ImageReadingVocabularies vocabularies, IIntentEvidence? others = null)
  {
    this.vocabularies = vocabularies ?? throw new ArgumentNullException(nameof(vocabularies));
    this.others = others;
  }

  /// <summary>The classifier's state at the library's level: not, blurred or review; none while the item is not assessed.</summary>
  public string? ClassifierState(IntentSqlContext ctx, string minnexItemId)
  {
    ArgumentNullException.ThrowIfNull(ctx);
    var settings = SensitivitySettingsStore.Read(ctx.Connection, ctx.Transaction);
    var row = ItemSensitivityRow.Find(ctx.Connection, new[] { minnexItemId }, ctx.Transaction).GetValueOrDefault(minnexItemId);
    return row is { Assessed: true } && row.At(settings.Level) is { } level
        ? SensitivityNames.ClassifierForIntent(SensitivityNames.ParseState(level.ClassifierState))
        : null;
  }

  /// <summary>
  /// The curated keyword or tag of the item whose label is <paramref name="label"/>, letter case
  /// ignored, as it is shown, with its concept id when it is a curated keyword. A tag whose label is a
  /// curated keyword's label is that keyword.
  /// </summary>
  public IntentAiLabel? AiLabel(IntentSqlContext ctx, string minnexItemId, string label)
  {
    ArgumentNullException.ThrowIfNull(ctx);
    var key = ImageReadingVocabularies.LabelKey(label);
    var reading = ImageReadingStore.FindReading(ctx.Connection, minnexItemId, vocabularies, ctx.Transaction)?.Reading;
    if (reading is null)
    {
      return null;
    }

    foreach (var keyword in reading.Keywords ?? Array.Empty<KeywordReading>())
    {
      if (vocabularies.ConceptById(keyword.ConceptId) is { } concept && ImageReadingVocabularies.LabelKey(concept.Label) == key)
      {
        return new IntentAiLabel(concept.Label, concept.Id);
      }
    }

    foreach (var tag in reading.Tags ?? Array.Empty<int>())
    {
      if (vocabularies.TagLabel(reading.TagVocabularyId, tag) is { } tagLabel && ImageReadingVocabularies.LabelKey(tagLabel) == key)
      {
        return vocabularies.ConceptByLabel(key) is { } concept ? new IntentAiLabel(concept.Label, concept.Id) : new IntentAiLabel(tagLabel, null);
      }
    }

    return null;
  }

  public IntentInferredPlace? InferredPlace(IntentSqlContext ctx, string minnexItemId) => others?.InferredPlace(ctx, minnexItemId);

  public IntentCopyTime? CopyTime(IntentSqlContext ctx, string minnexItemId) => others?.CopyTime(ctx, minnexItemId);

  public IntentCaptureTime? CaptureTime(IntentSqlContext ctx, string minnexItemId) => others?.CaptureTime(ctx, minnexItemId);

  public string? StackOf(IntentSqlContext ctx, string minnexItemId) => others?.StackOf(ctx, minnexItemId);

  public string? StackOf(IntentSqlContext ctx, string minnexItemId, StackLevel level) => others?.StackOf(ctx, minnexItemId, level);

  public IReadOnlyList<string> StackMembers(IntentSqlContext ctx, string stackId) => others?.StackMembers(ctx, stackId) ?? Array.Empty<string>();

  public string? FaceOwner(IntentSqlContext ctx, string faceId) => others?.FaceOwner(ctx, faceId);

  public bool PersonHasPhotos(IntentSqlContext ctx, string personId) => others?.PersonHasPhotos(ctx, personId) ?? false;

  public string? PlaceName(IntentSqlContext ctx, string placeId) => others?.PlaceName(ctx, placeId);
}
