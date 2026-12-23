using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using static AiTestSupport;

/// <summary>
/// AI keyword labels for export: equal the labels of the <c>ai</c> leaves of <see cref="AiFacetSource.Fill"/> for the
/// same items without the user's own keywords, exclude taken-away labels, include Apple Photos labels, and exclude
/// content types and Apple captions.
/// </summary>
internal static class AiKeywordLabelsTests
{
  public static async Task RunAsync(string repoRoot)
  {
    var fixture = ReadingsTestSupport.ReferenceFixture.Load(repoRoot);
    var vocabularies = FixtureVocabularies(fixture);
    var setup = await FixtureSetupAsync(fixture, vocabularies);
    using var library = AiFacetAndDetailTests.ReadLibrary(fixture, vocabularies, setup, count: fixture.Items.GetArrayLength());

    var database = library.Database.Path;
    var first = library.Ids[0];
    var second = library.Ids[1];
    var reading = library.Reading(first);
    var takenAway = vocabularies.ConceptById(reading.Keywords![0].ConceptId)!;

    var (intent, _) = LibraryIdentityIntent.Create(database, "host_test", () => Now, new AiIntentEvidence(vocabularies));
    var ownCurated = vocabularies.Vocabulary.Concepts.First(concept => reading.Keywords.All(keyword => keyword.ConceptId != concept.Id));
    intent.Execute(IntentTestLibrary.Request("addKeyword", new { word = ownCurated.Label.ToUpperInvariant() }, [first]));
    intent.Execute(IntentTestLibrary.Request("addKeyword", new { word = "Hytta" }, [first]));
    intent.Execute(IntentTestLibrary.Request("rejectAiKeyword", new { label = takenAway.Label }, [first]));

    // Plant Apple Photos labels + Apple caption on second item to verify labels are included and caption is not.
    var secondRev = Scalar<string>(database, "SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", second));
    Execute(database, """
        INSERT INTO apple_photos_records (revision_id, apple_uuid, hidden, burst_picked, burst_default_pick, favorite, record)
        VALUES ($rev, 'apple-uuid-2', 0, 0, 0, 0, '{}');
        INSERT INTO apple_photos_facts (revision_id, kinds, caption) VALUES ($rev, 'photo', 'Apple secret caption');
        INSERT INTO apple_photos_labels (revision_id, label_group, label) VALUES
            ($rev, 'labels', 'Glacier'),
            ($rev, 'activities', 'Hiking');
        """, ("$rev", (object)secondRev));

    // Compare AiKeywordLabels.Of against AiFacetSource.Fill for all items (excluding user-added keywords on item 0).
    var source = new AiFacetSource(vocabularies, library.Stages.Statistics, library.Signals, modelId => ModelCatalog.Models.FirstOrDefault(model => model.Id == modelId)?.DisplayName.Split(" (")[0]);
    var (index, ordinals) = AiFacetAndDetailTests.Build(source, database, library.Ids);

    Dictionary<string, IReadOnlyList<string>> exported;
    using (var connection = PipelineSqlite.OpenRead(database))
    {
      exported = AiKeywordLabels.Of(connection, vocabularies, library.Ids);
    }

    var ownKeysOnFirst = new HashSet<string>(StringComparer.Ordinal)
    {
      ImageReadingVocabularies.LabelKey(ownCurated.Label),
      ImageReadingVocabularies.LabelKey("Hytta"),
    };

    foreach (var id in library.Ids)
    {
      var facetLabels = index.LeavesOf(ordinals[id], AiDimensions.Ai)
          .Select(leaf => index.FindNode(AiDimensions.Ai, leaf)!.Label)
          .Where(label => id != first || !ownKeysOnFirst.Contains(ImageReadingVocabularies.LabelKey(label)))
          .ToHashSet(StringComparer.Ordinal);
      var actual = exported.GetValueOrDefault(id) ?? [];
      var actualKeys = actual.Select(ImageReadingVocabularies.LabelKey).ToArray();
      Require(actualKeys.Length == actualKeys.Distinct(StringComparer.Ordinal).Count(), $"{id}: AI keyword labels are unique by LabelKey: {string.Join(", ", actual)}");
      Require(actual.ToHashSet(StringComparer.Ordinal).SetEquals(facetLabels),
          $"{id}: AiKeywordLabels.Of matches AiFacetSource ai leaves without user keywords. Actual=[{string.Join(", ", actual)}] Expected=[{string.Join(", ", facetLabels)}]");
    }

    var firstLabels = exported.GetValueOrDefault(first) ?? [];
    Require(!firstLabels.Any(label => ImageReadingVocabularies.LabelKey(label) == ImageReadingVocabularies.LabelKey(takenAway.Label)),
        $"Taken-away label '{takenAway.Label}' is excluded: {string.Join(", ", firstLabels)}");
    Require(!firstLabels.Any(label => ImageReadingVocabularies.LabelKey(label) == ImageReadingVocabularies.LabelKey("Hytta")),
        $"User-added keyword 'Hytta' is not in AiKeywordLabels: {string.Join(", ", firstLabels)}");

    var secondLabels = exported.GetValueOrDefault(second) ?? [];
    Require(secondLabels.Contains("Glacier") && secondLabels.Contains("Hiking"),
        $"Apple Photos labels are included: {string.Join(", ", secondLabels)}");
    Require(!secondLabels.Contains("Apple secret caption"),
        $"Apple caption is never in AI keywords: {string.Join(", ", secondLabels)}");
    var contentTypeLabel = vocabularies.ContentType(library.Reading(second).ContentType.Id)!.Label;
    Require(!secondLabels.Contains(contentTypeLabel) || library.Reading(second).Keywords!.Any(k => vocabularies.ConceptById(k.ConceptId)?.Label == contentTypeLabel)
            || library.Reading(second).Tags!.Any(t => vocabularies.TagLabel(library.Reading(second).TagVocabularyId, t) == contentTypeLabel),
        $"Content type '{contentTypeLabel}' is not injected as an AI keyword.");

    Console.WriteLine("AI keyword label tests passed.");
  }

  private static void Require(bool condition, string message) => AiTestSupport.Require(condition, message);
}
