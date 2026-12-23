using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using NetVips;

/// <summary>
/// Text in photos: the reading stage's lane, the stored readings and their full-text indexes, text
/// search, and the image sharpness measure. The text reader itself is in <see cref="TextReadingTests"/>.
/// </summary>
internal static class TextInPhotoTests
{
  internal const string ParisPanorama = "wikimedia_geodata_062_file_nd_1053_panorama_de_paris_vue_sur_la_seine_et_passy_prise_en_aval_de_la_tour_eiffel_jpg.jpg";

  internal static readonly string[] NorwegianLines =
  {
    "Blåbærsyltetøy på hjørnet",
    "Grønnsaker og smørbrød",
    "Kjøp bakeriets brød her",
  };

  private static readonly JsonElement NoJobParams = JsonDocument.Parse("{}").RootElement.Clone();

  public static void Run(string repoRoot)
  {
    FormsSearchTextFromLinesAndQueries();
    ScoresWholeWordsAndMatchesInsideWords();
    AnswersTwoCharacterQueriesFromThePairIndex();
    MatchesTheReferenceRuleOnGeneratedTexts();
    MeasuresSharpnessLikeTheReference(repoRoot);
    MeasuresSharpnessOfFlatTinyAndStripedImages();
    FlattensTransparencyOnWhiteInEveryFormat();
    ReportsWhetherTheTextReadingModelsCanBeUsed();
    LaneRecordsTheReadersIdentityAndReadsAgainForAnotherReader();
    LaneBlocksEveryItemWithTheReasonTheReaderGives();
    LaneBlocksItemsWithoutTheModels();
    LaneBlocksItemsWithoutAMinnexItem();
    if (OperatingSystem.IsWindows())
    {
      DerivesParameterizedInterfaceIds();
    }

    if (TextReadingTests.LocalModels() is { } models)
    {
      LaneReadsTheLargestStoredTierAndIndexesItsText(repoRoot, models);
    }
    else
    {
      TestGroups.Skip("TextInPhotoTests: through the lane", "the text reading model packs");
    }
  }

  [System.Runtime.Versioning.SupportedOSPlatform("windows")]
  private static void DerivesParameterizedInterfaceIds()
  {
    // IIterable<String>, a documented instance of a parameterized WinRT interface.
    Require(
            WindowsTextRecognizer.ParameterizedIid("pinterface({faa585ea-6214-4217-afda-7f46de5869b3};string)") == new Guid("e2fcc7c1-3bfc-5a0b-b2b0-72e769d1cb7e"),
            "The parameterized interface id of IIterable<String> must match its documented value.");
    Require(
            WindowsTextRecognizer.OcrResultCompletedHandlerIid == new Guid("989c1371-444a-5e7e-b197-9eaaf9d2829a"),
            "The completion handler id of OCR results must be derived from its type signature.");
  }

  private static void FormsSearchTextFromLinesAndQueries()
  {
    Require(ReadTextStageExecutor.JoinLines(new[] { "Bakeriet", "  ", "", "Åpent 7–16" }) == "Bakeriet\nÅpent 7–16", "Readings keep the non-empty lines joined by line breaks.");
    Require(ReadTextStageExecutor.JoinLines(new[] { " ", "" }) is null, "A reading of only blank lines has no text.");
    Require(TextInPhotoSearchForm.Of("  Bakeriet\n\nÅPENT  7–16 \t") == "bakeriet åpent 7–16", "The search form lower-cases, keeps diacritics and turns white space runs into one space.");
    Require(TextInPhotoSearchForm.Of("𐐀𐐁 Ab") == "𐐨𐐩 ab", "Letters outside the Basic Multilingual Plane are lower-cased too.");
    Require(TextInPhotoSearch.Needle(" a ") is null, "A query shorter than two characters after trimming matches nothing.");
    Require(TextInPhotoSearch.Needle("AB") == "ab", "A two-character query is searched lower-cased.");
    Require(TextInPhotoSearchForm.PairTokens("abab") == "61x62 62x61", "Pair tokens are the distinct adjacent pairs.");
    Require(TextInPhotoSearch.HasWholeWord("kr. 50,-", "kr."), "A query ending in punctuation is a whole word before a space.");
    Require(!TextInPhotoSearch.HasWholeWord("abkr. og kr", "kr."), "A query inside a longer word is not a whole word.");
    Require(TextInPhotoSearch.HasWholeWord("x ½ y", "x"), "Numbers of any kind count as word characters, spaces do not.");
    Require(!TextInPhotoSearch.HasWholeWord("x½", "x"), "A vulgar fraction next to the query makes it part of a longer word.");
  }

  private static void ScoresWholeWordsAndMatchesInsideWords()
  {
    using var connection = OpenIndex();
    Store(connection, "bakery", "Bakeriet\nÅpent 7-16");
    Store(connection, "sign", "Til bakeri og kafé");
    Store(connection, "receipt", "KVITTERING\nSum  kr. 129,50\nTakk for handelen");
    Store(connection, "plain", "Ingen tekst her");
    Store(connection, "empty", null);
    Store(connection, "screen", "hello, world\nhello   world");

    RequireMatches(connection, "bakeri", ("sign", 1), ("bakery", 0.6));
    RequireMatches(connection, "Bakeriet", ("bakery", 1));
    RequireMatches(connection, "  BAKERIET ", ("bakery", 1));
    RequireMatches(connection, "åpent", ("bakery", 1));
    RequireMatches(connection, "apent");
    RequireMatches(connection, "kafe");
    RequireMatches(connection, "kafé", ("sign", 1));
    RequireMatches(connection, "sum kr.", ("receipt", 1));
    RequireMatches(connection, "kr. 129", ("receipt", 1));
    RequireMatches(connection, "129,5", ("receipt", 0.6));
    RequireMatches(connection, "hello world", ("screen", 1));
    RequireMatches(connection, "o, w", ("screen", 0.6));
    RequireMatches(connection, "7-16", ("bakery", 1));
    RequireMatches(connection, "-1", ("bakery", 0.6));
    RequireMatches(connection, "OG\nKAFÉ", ("sign", 1));
    RequireMatches(connection, "et\nå", ("bakery", 0.6));
    RequireMatches(connection, "x");
    RequireMatches(connection, "zz");
    Require(TextInPhotoSearch.Count(connection, "bakeri") == 2, "The suggestion count counts whole-word and inside-word matches.");
    Require(TextInPhotoSearch.Count(connection, "b") == 0, "A one-character query counts nothing.");
    Require(TextInPhotoSearch.WholeWordScore >= TextInPhotoSearch.BestMatchesFloor && TextInPhotoSearch.InsideWordScore >= TextInPhotoSearch.GoodMatchesFloor && TextInPhotoSearch.InsideWordScore < TextInPhotoSearch.BestMatchesFloor, "Whole words group as best matches, matches inside words as good matches.");

    Store(connection, "bakery", "Kiosken");
    RequireMatches(connection, "bakeri", ("sign", 1));
    Store(connection, "sign", null);
    RequireMatches(connection, "bakeri");
    Require(TextInPhotoStore.Find(connection, "sign") is { Text: null }, "A reading without text is kept as the state 'no text'.");
    Require(TextInPhotoStore.Find(connection, "unread") is null, "An item that was not read has no reading.");
    using var command = connection.CreateCommand();
    command.CommandText = "DELETE FROM text_in_photos WHERE minnex_item_id = 'bakery';";
    command.ExecuteNonQuery();
    RequireMatches(connection, "kiosk");
    Require(TextInPhotoSearch.Count(connection, "ki") == 0, "Removing a reading removes its entries from every index.");
  }

  private static void AnswersTwoCharacterQueriesFromThePairIndex()
  {
    using var connection = OpenIndex();
    Store(connection, "word", "Ab 12");
    Store(connection, "inside", "Kabel");
    Store(connection, "end", "slab");
    Store(connection, "across", "a b");
    Store(connection, "digits", "B12");
    RequireMatches(connection, "ab", ("word", 1), ("inside", 0.6), ("end", 0.6));
    RequireMatches(connection, "12", ("word", 1), ("digits", 0.6));
    RequireMatches(connection, "a b", ("across", 1));
    RequireMatches(connection, "b ");
    Require(TextInPhotoSearch.Count(connection, "AB") == 3, "A two-character query counts every text that contains it.");
  }

  /// <summary>
  /// The index-based search must give exactly the items and scores of the reference rule: the
  /// query's whole-word regular expression over each lower-cased text, else a plain containment.
  /// </summary>
  private static void MatchesTheReferenceRuleOnGeneratedTexts()
  {
    var random = new Random(20260929);
    var words = new[]
    {
      "bakeri", "bakeriet", "kr.", "sum", "Åpent", "åpen", "apent", "øl", "Ølbar", "hjørnet", "HJØRNE", "på", "pa", "og", "OG", "to", "tog",
      "e-post", "post", "7-16", "129,50", "50", "½", "x", "ab", "abc", "kabel", "slab", "the", "then", "other", "--", "!", "(a)", "\"sitat\"", "hello", "world",
    };
    var separators = new[] { " ", " ", " ", "  ", "\n", "\t", ", ", "-", ". " };
    using var connection = OpenIndex();
    var texts = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var index = 0; index < 1500; index++)
    {
      var builder = new StringBuilder();
      var count = 1 + random.Next(9);
      for (var word = 0; word < count; word++)
      {
        if (word > 0)
        {
          builder.Append(separators[random.Next(separators.Length)]);
        }

        builder.Append(words[random.Next(words.Length)]);
      }

      var id = $"item_{index:D4}";
      texts[id] = builder.ToString();
      Store(connection, id, texts[id]);
    }

    var queries = new List<string>(words) { "a", "b ", " ab", "o g", "og  og", "t ø", "r. s", "\"", "½ x", "st", "E-P", "the other", "ølbar hjørnet" };
    var textList = texts.Values.ToList();
    while (queries.Count < 400)
    {
      var text = textList[random.Next(textList.Count)];
      var start = random.Next(text.Length);
      var length = 1 + random.Next(Math.Min(12, text.Length - start));
      queries.Add(text.Substring(start, length));
    }

    var wholeWordMatches = 0;
    var insideWordMatches = 0;
    foreach (var query in queries)
    {
      var expected = ReferenceMatches(texts, query);
      wholeWordMatches += expected.Count(pair => pair.Value == TextInPhotoSearch.WholeWordScore);
      insideWordMatches += expected.Count(pair => pair.Value == TextInPhotoSearch.InsideWordScore);
      var actual = TextInPhotoSearch.Search(connection, query).ToDictionary(match => match.MinnexItemId, match => match.Score, StringComparer.Ordinal);
      Require(
              expected.Count == actual.Count && expected.All(pair => actual.TryGetValue(pair.Key, out var score) && score == pair.Value),
              $"Search for '{query}' must match the reference rule: expected {expected.Count} items, found {actual.Count}.");
      Require(TextInPhotoSearch.Count(connection, query) == expected.Count, $"The count for '{query}' must equal the number of matching items.");
    }

    Require(wholeWordMatches > 10_000 && insideWordMatches > 10_000, $"The generated queries must exercise both kinds of match; got {wholeWordMatches} whole-word and {insideWordMatches} inside-word matches.");
  }

  private static Dictionary<string, double> ReferenceMatches(Dictionary<string, string> texts, string query)
  {
    var needle = query.Trim().ToLowerInvariant();
    var result = new Dictionary<string, double>(StringComparer.Ordinal);
    if (needle.Length < 2)
    {
      return result;
    }

    var escaped = string.Join("\\s+", Regex.Split(needle, "\\s+").Select(Regex.Escape));
    var whole = new Regex($"(?:\\A|[^\\p{{L}}\\p{{N}}]){escaped}(?:\\z|[^\\p{{L}}\\p{{N}}])", RegexOptions.CultureInvariant);
    var part = new Regex(escaped, RegexOptions.CultureInvariant);
    foreach (var (id, text) in texts)
    {
      var lower = text.ToLowerInvariant();
      if (whole.IsMatch(lower))
      {
        result[id] = TextInPhotoSearch.WholeWordScore;
      }
      else if (part.IsMatch(lower))
      {
        result[id] = TextInPhotoSearch.InsideWordScore;
      }
    }

    return result;
  }

  /// <summary>Reference values: the same rule computed with Pillow and NumPy on the same public corpus files.</summary>
  private static void MeasuresSharpnessLikeTheReference(string repoRoot)
  {
    var corpora = Path.Combine(repoRoot, "testdata", "corpora");
    var references = new (string Path, double Sharpness)[]
    {
      (Path.Combine(corpora, "standard", "photos", "coco_2017", "val2017", "000000540502.jpg"), 643.5138),
      (Path.Combine(corpora, "standard", "photos", "coco_2017", "val2017", "000000350148.jpg"), 2682.3637),
      (Path.Combine(corpora, "import-10k", "photos", "wikimedia_commons", "geodata", ParisPanorama), 6858.3881),
      (Path.Combine(corpora, "retrieval", "photos", "inria_holidays", "holidays", "100000.jpg"), 1005.9676),
    };
    if (!Directory.Exists(Path.Combine(corpora, "import-10k")) || !Directory.Exists(Path.Combine(corpora, "retrieval")))
    {
      TestGroups.Skip("TextInPhotoTests: sharpness reference corpus", "the test media testdata/corpora/import-10k and testdata/corpora/retrieval (see scripts/testdata/setup-testdata.py)");
      return;
    }

    foreach (var (path, expected) in references)
    {
      Require(File.Exists(path), $"Expected the public corpus file '{path}'.");
      var measured = ImageSharpness.Measure(path, CancellationToken.None);
      Require(Math.Abs(measured - expected) / expected < 0.01, $"Sharpness of '{Path.GetFileName(path)}' should be within 1% of the reference {expected}; got {measured}.");
    }
  }

  private static void MeasuresSharpnessOfFlatTinyAndStripedImages()
  {
    using var flat = Image.Black(640, 480, bands: 3) + 128;
    Require(ImageSharpness.Measure(flat, CancellationToken.None) == 0, "A flat image has sharpness 0.");
    using var tiny = Image.Black(200, 1, bands: 3) + 60;
    Require(ImageSharpness.Measure(tiny, CancellationToken.None) == 0, "An image too small to measure has sharpness 0.");
    Require(ImageSharpness.TargetSize(1000, 3) == (256, 1), "The short side is scaled in proportion.");

    // Vertical stripes one pixel wide, black and white: the Laplacian alternates between +510 and -510.
    var stripes = new byte[256 * 64 * 3];
    for (var y = 0; y < 64; y++)
    {
      for (var x = 0; x < 256; x++)
      {
        var value = (byte)(x % 2 == 0 ? 0 : 255);
        stripes[((y * 256) + x) * 3] = value;
        stripes[((y * 256) + x) * 3 + 1] = value;
        stripes[((y * 256) + x) * 3 + 2] = value;
      }
    }

    using var striped = Image.NewFromMemory(stripes, 256, 64, 3, Enums.BandFormat.Uchar);
    var measured = ImageSharpness.Measure(striped, CancellationToken.None);
    // 254 interior columns alternate between +510 and -510, so the mean is 0 and the variance 510².
    Require(Math.Abs(measured - (510.0 * 510.0)) < 1e-6, $"One-pixel stripes at 256 px have sharpness 510²; got {measured}.");
  }

  /// <summary>
  /// Transparency is flattened on white whatever the sample format: black pixels with their left half
  /// transparent read as a white half beside a black half, in 8 and 16 bits, in colour and in gray.
  /// </summary>
  private static void FlattensTransparencyOnWhiteInEveryFormat()
  {
    using var black = Image.Black(512, 256, bands: 3);
    using var x = Image.Xyz(512, 256)[0];
    using var halfOpaque = (x >= 256).Ifthenelse(255, 0).Cast(Enums.BandFormat.Uchar);
    using var rgba = black.Bandjoin(halfOpaque).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
    using var rgba16 = (rgba.Cast(Enums.BandFormat.Ushort) * 257).Cast(Enums.BandFormat.Ushort).Copy(interpretation: Enums.Interpretation.Rgb16);
    using var grayAlpha = black[0].Bandjoin(halfOpaque).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Bw);
    using var grayAlpha16 = (grayAlpha.Cast(Enums.BandFormat.Ushort) * 257).Cast(Enums.BandFormat.Ushort).Copy(interpretation: Enums.Interpretation.Grey16);
    using var whiteHalf = (x < 256).Ifthenelse(255, 0).Cast(Enums.BandFormat.Uchar);
    using var referenceRgb = whiteHalf.Bandjoin(whiteHalf, whiteHalf).Copy(interpretation: Enums.Interpretation.Srgb);

    var expected = ImageSharpness.Measure(referenceRgb, CancellationToken.None);
    Require(expected > 0, "A white half beside a black half has an edge.");
    foreach (var (name, image) in new[] { ("8-bit colour", rgba), ("16-bit colour", rgba16), ("8-bit gray", grayAlpha), ("16-bit gray", grayAlpha16) })
    {
      var measured = ImageSharpness.Measure(image, CancellationToken.None);
      Require(Math.Abs(measured - expected) < 1e-6, $"Sharpness of {name} with transparency must flatten on white: expected {expected}, got {measured}.");
    }

    var directory = Path.Combine(Path.GetTempPath(), "minnex.photos", "text-in-photos-pixels", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
      foreach (var (name, image) in new[] { ("rgba16", rgba16), ("gray-alpha", grayAlpha), ("gray-alpha16", grayAlpha16) })
      {
        var path = Path.Combine(directory, name + ".png");
        image.Pngsave(path);
        var pixels = TierPixels.ReadBgr(path);
        Require(pixels.Width == 512 && pixels.Height == 256, $"The {name} tier keeps its size.");
        Require(pixels.Data.AsSpan(0, 3).SequenceEqual(new byte[] { 255, 255, 255 }), $"A transparent pixel of the {name} tier reads as white.");
        Require(pixels.Data.AsSpan(((256 * 512) - 1) * 3, 3).SequenceEqual(new byte[] { 0, 0, 0 }), $"An opaque black pixel of the {name} tier reads as black.");
      }
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(directory);
    }
  }

  /// <summary>
  /// The stage can read when the three text reading models are installed; without them, or with a
  /// file that does not match its pin, it says why. It reads file sizes only.
  /// </summary>
  private static void ReportsWhetherTheTextReadingModelsCanBeUsed()
  {
    var root = ModelTestSupport.CreateTempDirectory("text-reading-availability");
    try
    {
      var registry = new ModelRegistry(root);
      var missing = TextReaders.Availability(registry);
      Require(!missing.Available && missing.Reason == TextReaders.ModelsNotInstalledReason, $"Without the models the stage says they are not installed; got {missing.Reason}.");

      var detector = ModelCatalog.Find(ModelCatalog.TextDetectorId);
      foreach (var model in new[] { ModelCatalog.TextDetectorId, ModelCatalog.TextLineOrientationId, ModelCatalog.TextRecognizerId }.Select(ModelCatalog.Find))
      {
        foreach (var file in model.Files)
        {
          var path = Path.Combine(root, model.Folder, file.RelativePath);
          Directory.CreateDirectory(Path.GetDirectoryName(path)!);
          using var stream = File.Create(path);
          stream.SetLength(file == detector.File(ModelFileRole.Model) ? file.ByteSize - 1 : file.ByteSize);
        }
      }

      var damaged = TextReaders.Availability(new ModelRegistry(root));
      Require(!damaged.Available && damaged.Reason == TextReaders.ModelsDamagedReason, $"A model file of another size makes the models unusable; got {damaged.Reason}.");
      using (var stream = File.OpenWrite(Path.Combine(root, detector.Folder, detector.File(ModelFileRole.Model).RelativePath)))
      {
        stream.SetLength(detector.File(ModelFileRole.Model).ByteSize);
      }

      Require(TextReaders.Availability(new ModelRegistry(root)).Available, "With every file at its pinned size the models can be used; their checksums are checked when a lane opens its reader.");
      foreach (var model in new[] { ModelCatalog.TextLineOrientationId, ModelCatalog.TextRecognizerId }.Select(ModelCatalog.Find))
      {
        var file = model.File(ModelFileRole.Model);
        var path = Path.Combine(root, model.Folder, file.RelativePath);
        File.Delete(path);
        var withoutOne = TextReaders.Availability(new ModelRegistry(root));
        Require(!withoutOne.Available && withoutOne.Reason == TextReaders.ModelsNotInstalledReason, $"Without the {model.DisplayName} the models are not installed; got {withoutOne.Reason}.");
        using var stream = File.Create(path);
        stream.SetLength(file.ByteSize);
      }

      using var runtime = TextReadingTests.CpuRuntime(root);
      var opening = TextReaders.Open(runtime, ModelWorkPriority.Background("read_text", 45));
      Require(opening.Reader is null && opening.UnavailableReason == TextReaders.ModelsDamagedReason, $"A reader is not opened on files that do not match their checksums; got {opening.UnavailableReason}.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  /// <summary>
  /// The read_text lane with the text reader: it reads the largest stored tier of the revision a
  /// minnex item shows, blocks an item without a tier, records a tier larger than the reader reads as
  /// too large, stores the reading with its provenance, indexes it for search, reads a replaced tier
  /// again and follows merges and shown revisions.
  /// </summary>
  private static void LaneReadsTheLargestStoredTierAndIndexesItsText(string repoRoot, ModelRegistry models)
  {
    using var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment(), models);
    using var database = ThumbnailTestSupport.CreateDatabase();
    var tiers = Path.Combine(database.Root, "tiers");
    Directory.CreateDirectory(tiers);
    foreach (var id in new[] { "postcard", "note", "untiered", "banner" })
    {
      ThumbnailTestSupport.SeedLibraryItem(database.Path, id, Path.Combine(database.Root, "sources", id + ".jpg"), 1000, 700);
    }

    var postcard = Path.Combine(tiers, "postcard-large.jpg");
    File.Copy(Path.Combine(repoRoot, "testdata", "corpora", "import-10k", "photos", "wikimedia_commons", "geodata", ParisPanorama), postcard);
    var blankSmall = Path.Combine(tiers, "postcard-small.jpg");
    using (var blank = Image.Black(256, 166, bands: 3) + 255)
    {
      blank.Jpegsave(blankSmall, q: 90);
    }

    var note = Path.Combine(tiers, "note-small.jpg");
    using (var page = RenderText(string.Join("\n", NorwegianLines)))
    {
      page.Jpegsave(note, q: 95);
    }

    var banner = Path.Combine(tiers, "banner-medium.jpg");
    using (var wide = Image.Black(PpOcrTextReader.MaxDimension + 50, 16, bands: 3) + 255)
    {
      wide.Jpegsave(banner, q: 90);
    }

    InsertTier(database.Path, "postcard", ThumbnailTiers.Large, postcard);
    InsertTier(database.Path, "postcard", ThumbnailTiers.Small, blankSmall);
    InsertTier(database.Path, "note", ThumbnailTiers.Small, note);
    InsertTier(database.Path, "banner", ThumbnailTiers.Medium, banner);

    var readAt = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    var executor = new ReadTextStageExecutor(database.Path, runtime, () => readAt);
    var results = RunLane(executor, database.Path, "postcard", "note", "untiered", "banner");
    Require(results["postcard"].Success && results["postcard"].OutputFields?[ReadTextStageExecutor.OcrTextField.Value] == "text", "The postcard is read and has text.");
    Require(results["note"].Success, "An item with only a small tier is read from it.");
    Require(!results["untiered"].Success && results["untiered"].BlockedReason == ReadTextStageExecutor.MissingTierReason, "An item without a stored tier is blocked.");
    Require(results["banner"].Success && results["banner"].OutputFields?[ReadTextStageExecutor.OcrTextField.Value] == "too_large", "A tier larger than the engine reads is not a failure.");

    using var connection = PipelineSqlite.OpenRead(database.Path);
    var postcardReading = TextInPhotoStore.Find(connection, "postcard") ?? throw new InvalidOperationException("The postcard has no reading.");
    Require(postcardReading.SourceRevisionId == "postcard" && postcardReading.SourceTier == ThumbnailTiers.Large && postcardReading.SourceTierSha256 == ThumbnailTestSupport.ContentSha256(File.ReadAllBytes(postcard)), "The reading names the shown revision, its largest stored tier and the tier's content version.");
    Require(
        postcardReading.Engine == PpOcrTextReader.EngineName
        && postcardReading.EngineVersion == $"{ModelCatalog.TextDetectorId}@28fe5895c24f {ModelCatalog.TextLineOrientationId}@7fdcf3cf7061 {ModelCatalog.TextRecognizerId}@50c7eacafc52 {PpOcrTextReader.RulesVersion}"
        && postcardReading.Languages == PpOcrTextReader.Languages
        && postcardReading.StageVersion == ReadTextStageExecutor.StageVersion,
        $"The reading records the engine, its models with their revisions and its rules, the languages and the stage version; got {postcardReading.Engine} {postcardReading.EngineVersion} {postcardReading.Languages}.");
    Require(postcardReading.ReadAt == "2026-09-29T12:00:00.000Z" && postcardReading.Error is null, "The reading records when it was made.");
    var noteReading = TextInPhotoStore.Find(connection, "note") ?? throw new InvalidOperationException("The note has no reading.");
    Require(noteReading.Text is not null && noteReading.Text.Split('\n').Length == NorwegianLines.Length, $"The note's lines are joined by line breaks; got '{noteReading.Text}'.");
    Require(TextInPhotoStore.Find(connection, "banner") is { Text: null, Error: TextInPhotoStore.TooLargeError }, "A tier that is too large is recorded as too large, with no text.");
    Require(TextInPhotoStore.Find(connection, "untiered") is null, "A blocked item has no reading.");

    RequireMatches(connection, "hjørnet", ("note", 1));
    RequireMatches(connection, "hjørne", ("note", 0.6));
    RequireMatches(connection, "Tour Eiffel", ("postcard", 1));
    RequireMatches(connection, "passy", ("postcard", 1));
    Require(TextInPhotoSearch.Count(connection, "brød") == 1, "The suggestion count finds the note.");

    // A tier that was read with this engine and language is not read again.
    var later = new ReadTextStageExecutor(database.Path, runtime, () => readAt.AddHours(1));
    Require(RunLane(later, database.Path, "postcard")["postcard"].OutputFields?[ReadTextStageExecutor.OcrTextField.Value] == "text", "An item whose tier was read completes with its stored outcome.");
    Require(TextInPhotoStore.Find(connection, "postcard")!.ReadAt == "2026-09-29T12:00:00.000Z", "An item whose tier was read is not read again.");

    // A new picture in the largest tier, as the thumbnail stage writes it, is read again, and the old text leaves the index.
    using (var blank = Image.Black(960, 624, bands: 3) + 255)
    {
      File.Delete(postcard);
      blank.Jpegsave(postcard, q: 90);
    }

    ThumbnailTestSupport.Execute(database.Path, "UPDATE thumbnail_artifacts SET content_sha256 = $sha256 WHERE revision_id = 'postcard' AND size_tier = 'large';", ("$sha256", ThumbnailTestSupport.ContentSha256(File.ReadAllBytes(postcard))));
    RunLane(executor, database.Path, "postcard");
    RequireMatches(connection, "passy");
    Require(TextInPhotoStore.Find(connection, "postcard") is { Text: null, Error: null }, "A picture without text keeps a reading with no text.");

    // A minnex item that a merge retires takes its reading and index entries with it.
    Require(new MinnexItemService(database.Path).Merge("banner", "note", "test") == "banner", "The minnex item created first, then the lower id, survives the merge.");
    RequireMatches(connection, "hjørnet");
    Require(TextInPhotoStore.Find(connection, "note") is null, "The retired minnex item's reading is gone.");

    // A work item that names the retired minnex item reads the minnex item it merged into.
    Require(RunLane(executor, database.Path, "note")["note"].OutputFields?[ReadTextStageExecutor.OcrTextField.Value] == "too_large", "A merged minnex item is read as the minnex item it resolves to.");
    Require(TextInPhotoStore.Find(connection, "note") is null && TextInPhotoStore.Find(connection, "banner") is { SourceRevisionId: "banner" }, "The reading is stored under the surviving minnex item.");

    // The tiers of another revision of the file copy are read once the minnex item shows it.
    ThumbnailTestSupport.Execute(database.Path, """
                        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
                        VALUES ('postcard_v2', 'file_copy_postcard', 2, 'active', 1, 1, '2026-09-29T12:00:00.000Z');
                        UPDATE file_copy_revisions SET state = 'superseded' WHERE id = 'postcard';
                        UPDATE file_copies SET active_revision_id = 'postcard_v2' WHERE id = 'file_copy_postcard';
                        UPDATE minnex_items SET shown_revision_id = 'postcard_v2' WHERE id = 'postcard';
                        """);
    var edited = Path.Combine(tiers, "postcard-v2-small.jpg");
    File.Copy(note, edited);
    InsertTier(database.Path, "postcard_v2", ThumbnailTiers.Small, edited);
    RunLane(executor, database.Path, "postcard");
    Require(TextInPhotoStore.Find(connection, "postcard") is { SourceRevisionId: "postcard_v2", SourceTier: ThumbnailTiers.Small }, "The reading follows the revision the minnex item shows.");
    RequireMatches(connection, "hjørnet", ("postcard", 1));
  }

  /// <summary>
  /// The lane stores the identity of the reader that read (engine, version, language) and skips an
  /// item that reader read already; another engine version reads it again. This holds for any
  /// platform's reader, so it runs everywhere with a reader that reports what it was given.
  /// </summary>
  private static void LaneRecordsTheReadersIdentityAndReadsAgainForAnotherReader()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    ThumbnailTestSupport.SeedLibraryItem(database.Path, "sign", Path.Combine(database.Root, "sources", "sign.jpg"), 300, 200);
    var tiers = Path.Combine(database.Root, "tiers");
    Directory.CreateDirectory(tiers);
    var tier = Path.Combine(tiers, "sign-small.jpg");
    using (var page = Image.Black(300, 200, bands: 3) + 255)
    {
      page.Jpegsave(tier, q: 90);
    }

    InsertTier(database.Path, "sign", ThumbnailTiers.Small, tier);
    using var runtime = TextReadingTests.CpuRuntime(database.Root);
    var first = new RecordingTextReader("engine-a", "1", "nb", "Butikk", "", "Åpen");
    var results = RunLane(new ReadTextStageExecutor(database.Path, runtime, null, null, _ => new TextReaderOpening(first, null)), database.Path, "sign");
    Require(results["sign"].Success && results["sign"].OutputFields?[ReadTextStageExecutor.OcrTextField.Value] == "text", "The reader's text is stored.");
    Require(first.Reads.SequenceEqual(new[] { (300, 200) }) && first.Disposed, "The lane gives its reader the tier's pixels once and disposes it with the lane.");
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(TextInPhotoStore.Find(connection, "sign") is { Engine: "engine-a", EngineVersion: "1", Languages: "nb", Text: "Butikk\nÅpen" }, "The reading records the reader's engine, version and language, and the non-empty lines.");
    }

    var again = new RecordingTextReader("engine-a", "1", "nb", "Butikk");
    RunLane(new ReadTextStageExecutor(database.Path, runtime, null, null, _ => new TextReaderOpening(again, null)), database.Path, "sign");
    Require(again.Reads.Count == 0, "A tier the same reader read already is not read again.");
    var newer = new RecordingTextReader("engine-a", "2", "nb", "Bakeri");
    RunLane(new ReadTextStageExecutor(database.Path, runtime, null, null, _ => new TextReaderOpening(newer, null)), database.Path, "sign");
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(newer.Reads.Count == 1 && TextInPhotoStore.Find(connection, "sign") is { EngineVersion: "2", Text: "Bakeri" }, "Another version of the engine reads the tier again and replaces the reading.");
    }
  }

  private static void LaneBlocksEveryItemWithTheReasonTheReaderGives()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = TextReadingTests.CpuRuntime(database.Root);
    ThumbnailTestSupport.SeedLibraryItem(database.Path, "photo", Path.Combine(database.Root, "sources", "photo.jpg"), 100, 100);
    var results = RunLane(new ReadTextStageExecutor(database.Path, runtime, null, null, _ => TextReaderOpening.Unavailable(TextReaders.ModelsDamagedReason)), database.Path, "photo");
    Require(!results["photo"].Success && results["photo"].BlockedReason == TextReaders.ModelsDamagedReason, "Without a reader every item is blocked with the reader's reason, never failed.");
  }

  /// <summary>Where the models root has no text reading models, every item is blocked as waiting for them, on every platform.</summary>
  private static void LaneBlocksItemsWithoutTheModels()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = TextReadingTests.CpuRuntime(database.Root);
    ThumbnailTestSupport.SeedLibraryItem(database.Path, "photo", Path.Combine(database.Root, "sources", "photo.jpg"), 100, 100);
    var results = RunLane(new ReadTextStageExecutor(database.Path, runtime), database.Path, "photo");
    Require(!results["photo"].Success && results["photo"].BlockedReason == TextReaders.ModelsNotInstalledReason, "Without the models every item is blocked as not installed, never failed.");
  }

  private static void LaneBlocksItemsWithoutAMinnexItem()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = TextReadingTests.CpuRuntime(database.Root);
    var results = RunLane(new ReadTextStageExecutor(database.Path, runtime, null, null, _ => new TextReaderOpening(new RecordingTextReader("engine-a", "1", "nb", "Butikk"), null)), database.Path, "unknown");
    Require(!results["unknown"].Success && results["unknown"].BlockedReason == ReadTextStageExecutor.MissingMinnexItemReason, "A work item whose minnex item is unknown is blocked.");
  }

  private static Dictionary<string, StageExecutionResult> RunLane(ReadTextStageExecutor executor, string databasePath, params string[] minnexItemIds)
  {
    var items = minnexItemIds.Select((id, index) => new PipelineWorkItem($"item_{id}", index, FilePath: null, DiscoveredFileId: null, id)).ToList();
    var results = PipelineEngineTestSupport.RunLaneBatch(
            executor,
            databasePath,
            "job_thumbnails",
            "subtask_read_text",
            ReadTextStageExecutor.ReadTextStageId,
            items,
            NoJobParams);
    return results.ToDictionary(result => result.ItemId["item_".Length..], result => result.Result, StringComparer.Ordinal);
  }

  /// <summary>A text reader that returns fixed lines and records the size of each picture it was given.</summary>
  private sealed class RecordingTextReader : ITextReader
  {
    private readonly object gate = new();
    private readonly string[] lines;

    public RecordingTextReader(string engine, string version, string language, params string[] lines)
    {
      Engine = engine;
      EngineVersion = version;
      LanguageTag = language;
      this.lines = lines;
    }

    public string Engine { get; }

    public string EngineVersion { get; }

    public string LanguageTag { get; }

    public int MaxImageDimension => 4096;

    public List<(int Width, int Height)> Reads { get; } = new();

    public bool Disposed { get; private set; }

    public TextRecognition Recognize(BgrPixels picture, CancellationToken cancellationToken)
    {
      Require(picture.Data.Length == picture.Width * picture.Height * 3, "The reader is given 8-bit pixels in blue, green, red order.");
      lock (gate)
      {
        Reads.Add((picture.Width, picture.Height));
      }

      return new TextRecognition(lines, 0);
    }

    public void Dispose() => Disposed = true;
  }

  private static void InsertTier(string databasePath, string revisionId, string tier, string path)
  {
    using var header = Image.NewFromFile(path);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
                        INSERT INTO thumbnail_artifacts (
                                id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at,
                                artifact_class, decode_path, encode_path, quality, settings, source_lineage, content_sha256)
                        VALUES ($id, $revisionId, $tier, $path, $width, $height, $bytes, 'jpeg', '2026-09-29T11:00:00.000Z',
                                'derived_thumbnail', 'libvips-still', 'libvips-jpeg', 90, '{}', '{}', $sha256);
                        """;
    command.Parameters.AddWithValue("$id", $"thumb_{revisionId}_{tier}");
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$tier", tier);
    command.Parameters.AddWithValue("$path", path);
    command.Parameters.AddWithValue("$width", header.Width);
    command.Parameters.AddWithValue("$height", header.Height);
    command.Parameters.AddWithValue("$bytes", new FileInfo(path).Length);
    command.Parameters.AddWithValue("$sha256", ThumbnailTestSupport.ContentSha256(File.ReadAllBytes(path)));
    command.ExecuteNonQuery();
  }

  /// <summary>Black text on a white page, rendered by libvips.</summary>
  internal static Image RenderText(string text)
  {
    using var mask = Image.Text(text, font: "sans 40", dpi: 150);
    using var ink = (mask * -1 + 255).Cast(Enums.BandFormat.Uchar);
    using var page = ink.Embed(40, 40, mask.Width + 80, mask.Height + 80, extend: Enums.Extend.White);
    return page.Colourspace(Enums.Interpretation.Srgb);
  }

  private static SqliteConnection OpenIndex()
  {
    var connection = new SqliteConnection("Data Source=:memory:");
    connection.Open();
    using var command = connection.CreateCommand();
    LibrarySchema.Apply(command);
    return connection;
  }

  /// <summary>Adds a minnex item with the columns a minnex item must have, when it does not exist yet.</summary>
  internal static void InsertMinnexItem(SqliteCommand command, string minnexItemId)
  {
    command.Parameters.Clear();
    command.CommandText = """
                        INSERT OR IGNORE INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
                        VALUES ($id, $id, $id, '2026-09-29T12:00:00.000Z', '2026-09-29T12:00:00.000Z');
                        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  private static void Store(SqliteConnection connection, string minnexItemId, string? text)
  {
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    InsertMinnexItem(command, minnexItemId);
    TextInPhotoStore.Upsert(command, new TextInPhotoReading(
            minnexItemId,
            text,
            text is null ? null : 0,
            null,
            PpOcrTextReader.EngineName,
            "test",
            PpOcrTextReader.Languages,
            ReadTextStageExecutor.StageVersion,
            $"{FileCopyRevisions.IdPrefix}{minnexItemId}",
            ThumbnailTiers.Large,
            null,
            "2026-09-29T12:00:00.000Z"));
    transaction.Commit();
  }

  private static void RequireMatches(SqliteConnection connection, string query, params (string Id, double Score)[] expected)
  {
    var actual = TextInPhotoSearch.Search(connection, query);
    var described = string.Join(", ", actual.Select(match => $"{match.MinnexItemId}={match.Score.ToString(CultureInfo.InvariantCulture)}"));
    Require(actual.Count == expected.Length, $"Search for '{query}' should find {expected.Length} items; found [{described}].");
    foreach (var (id, score) in expected)
    {
      Require(actual.Any(match => match.MinnexItemId == id && match.Score == score), $"Search for '{query}' should score '{id}' {score}; found [{described}].");
    }

    for (var index = 1; index < actual.Count; index++)
    {
      Require(actual[index - 1].Score >= actual[index].Score, $"Search for '{query}' lists whole-word matches first.");
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
