using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

internal static class VisualCopyScoreTests
{
  public static void Run()
  {
    TheScoreIsTheWeightedSumDividedByTheSumOfTheWeights();
    PixelCountIsTheAreaOverTheLargestArea();
    TheTechnicalFactorIsTheMeanOfItsParts();
    TechnicalEvidenceReadsNumericAndStringExiftoolAndVideoProfiles();
    CompressionIsComparedWithinOneFormat();
    ARawWithoutAPairRoleHasTheSourceFactor();
    TheFilenameSignal();
    TheFolderSignal();
    MoreMetadataFieldsScoreNoHigher();
    AnEditedVersionGetsNoBonus();
    EqualScoresGoToTheCopySeenFirst();
    ARawOfAPairAndAClipAreNotScored();
    SetAsideAndMissingCopies();
    TheWeightsAreReadFromTheLibrarySettings();
    AWeightIsANumberOf0OrMore();
    SixWeightsOf0GoToTheTieOrder();
    Console.WriteLine("Visual copy score tests passed.");
  }

  private static void TheScoreIsTheWeightedSumDividedByTheSumOfTheWeights()
  {
    var copies = new[]
    {
      Copy("a", 4000, 3000, size: 6_000_000, format: "jpeg", path: "Photos/2019/IMG_1.jpg", evidence: new VisualCopyEvidence(8, false, true, 0.5, false, true)),
      Copy("b", 2000, 1500, size: 1_500_000, format: "jpeg", path: "Backup/IMG_1 (1).jpg", evidence: new VisualCopyEvidence(8, false, false, 0.25, false, true)),
      Copy("c", 6000, 4000, size: 24_000_000, format: "dng", path: "Photos/IMG_1.dng", isRaw: true, evidence: new VisualCopyEvidence(14, true, true, 1.0, false, true)),
    };

    var scorings = VisualCopyScore.Of(copies, VisualCopyWeights.Default);
    Require(scorings.Count == 3, "All three showable non-pair copies are scored.");
    foreach (var (id, scoring) in scorings)
    {
      var json = JsonNode.Parse(VisualCopyScore.Breakdown(scoring))!.AsObject();
      double weightedSum = 0;
      double weightSum = 0;
      foreach (var key in new[] { "format", "pixel", "size", "source", "filename", "folder" })
      {
        var entry = json[key]!.AsObject();
        var weight = entry["weight"]!.GetValue<double>();
        var value = entry["value"]!.GetValue<double>();
        Require(value is >= 0d and <= 1d, $"{id}.{key} value {value} is in [0, 1].");
        weightedSum += weight * value;
        weightSum += weight;
      }

      Require(Near(weightSum, 0.80), "The default weights sum to 0.80.");
      Require(Near(scoring.Score, weightedSum / 0.80), $"{id}: score equals weighted sum divided by 0.80.");
      Require(scoring.Score is >= 0d and <= 1d, $"{id}: score is in [0, 1].");
      var parts = json["format"]!["parts"]!.AsObject();
      Require(parts.Count == 7, $"{id}: format has seven parts.");
      foreach (var (_, partNode) in parts)
      {
        var part = partNode!.GetValue<double>();
        Require(part is >= 0d and <= 1d, $"{id}: every format part is in [0, 1].");
      }
    }

    var scaled = new VisualCopyWeights(0.90, 0.60, 0.45, 0.15, 0.15, 0.15);
    var scaledScorings = VisualCopyScore.Of(copies, scaled);
    foreach (var id in scorings.Keys)
    {
      Require(Near(scorings[id].Score, scaledScorings[id].Score), $"{id}: scaling all weights by 3 leaves the score unchanged.");
    }

    var zeroWeights = new VisualCopyWeights(0, 0, 0, 0, 0, 0);
    var zeroScorings = VisualCopyScore.Of(copies, zeroWeights);
    foreach (var id in scorings.Keys)
    {
      Require(zeroScorings[id].Score == 0d && double.IsFinite(zeroScorings[id].Score), $"{id}: zero total weight yields finite score 0.");
    }
  }

  private static void PixelCountIsTheAreaOverTheLargestArea()
  {
    var copies = new[]
    {
      Copy("full", 4000, 3000),
      Copy("half", 2000, 1500),
      Copy("quarter", 1000, 750),
    };
    var scorings = VisualCopyScore.Of(copies, VisualCopyWeights.Default);
    Require(Near(scorings["full"].Factors.Pixel, 1.0), "4000x3000 has pixel factor 1.0.");
    Require(Near(scorings["half"].Factors.Pixel, 0.25), "2000x1500 has pixel factor 0.25.");
    Require(Near(scorings["quarter"].Factors.Pixel, 0.0625), "1000x750 has pixel factor 0.0625.");

    var zeroOnly = VisualCopyScore.Of(new[] { Copy("zero", 0, 0) }, VisualCopyWeights.Default);
    Require(zeroOnly["zero"].Factors.Pixel == 0d, "A copy with zero pixel area alone gives pixel factor 0.");
  }

  private static void TheTechnicalFactorIsTheMeanOfItsParts()
  {
    var tiff = Copy("tiff", 4000, 3000, format: "tiff", evidence: new VisualCopyEvidence(16, true, true, 1.0, false, true));
    var jpeg = Copy("jpeg", 4000, 3000, format: "jpeg", evidence: new VisualCopyEvidence(8, false, false, 0.25, false, true));
    var scorings = VisualCopyScore.Of(new[] { tiff, jpeg }, VisualCopyWeights.Default);

    var tiffParts = scorings["tiff"].Factors.FormatParts;
    Require(
        Near(tiffParts["raw"], 0) && Near(tiffParts["bitDepth"], 1) && Near(tiffParts["lossless"], 1)
            && Near(tiffParts["colorProfile"], 1) && Near(tiffParts["chroma"], 1) && Near(tiffParts["alphaHdr"], 0) && Near(tiffParts["decode"], 1),
        "16-bit lossless color-profiled TIFF has parts (0, 1, 1, 1, 1, 0, 1).");
    Require(Near(scorings["tiff"].Factors.Format, 5d / 7d), "TIFF technical factor is 5/7.");

    var jpegParts = scorings["jpeg"].Factors.FormatParts;
    Require(
        Near(jpegParts["raw"], 0) && Near(jpegParts["bitDepth"], 0.5) && Near(jpegParts["lossless"], 0)
            && Near(jpegParts["colorProfile"], 0) && Near(jpegParts["chroma"], 0.25) && Near(jpegParts["alphaHdr"], 0) && Near(jpegParts["decode"], 1),
        "8-bit 4:2:0 JPEG has parts (0, 0.5, 0, 0, 0.25, 0, 1).");
    Require(Near(scorings["jpeg"].Factors.Format, 1.75d / 7d), "JPEG technical factor is 1.75/7.");

    var equalEvidence = new VisualCopyEvidence(8, false, true, 1.0, false, true);
    var pair = VisualCopyScore.Of(
        new[]
        {
          Copy("a", 2000, 1500, format: "jpeg", evidence: equalEvidence),
          Copy("b", 2000, 1500, format: "png", evidence: equalEvidence),
        },
        VisualCopyWeights.Default);
    Require(Near(pair["a"].Factors.Format, pair["b"].Factors.Format), "A JPEG and a PNG with equal evidence get equal technical factors.");
  }

  private static void TechnicalEvidenceReadsNumericAndStringExiftoolAndVideoProfiles()
  {
    static TechnicalMediaProfileEvidenceWrite Row(string prop, string val, string source) =>
        new(prop, val, "string", val, source, "file", "exiftool", "a", 0.8, "primary_file");

    var pngNumeric = VisualCopyEvidence.FromProfile(
        new[]
        {
          Row("compression_method", "0", "PNG:Compression"),
          Row("has_alpha", "true", "PNG:ColorType"),
          Row("icc_profile_present", "true", "computed:icc_profile_group"),
        },
        decodedFromFile: true);
    Require(pngNumeric is { BitsPerSample: null, Lossless: true, ColorProfile: true, ChromaShare: 1d, AlphaOrHdr: true, DecodedFromFile: true },
        "Numeric PNG:Compression=0 is lossless and PNG alpha + ICC are read.");

    var tiffNumeric = VisualCopyEvidence.FromProfile(
        new[]
        {
          Row("bits_per_sample", "16", "File:BitsPerSample"),
          Row("compression_method", "5", "IFD0:Compression"),
          Row("color_space", "1", "ExifIFD:ColorSpace"),
        },
        decodedFromFile: false);
    Require(tiffNumeric is { BitsPerSample: 16, Lossless: true, ColorProfile: true, ChromaShare: 1d, AlphaOrHdr: false, DecodedFromFile: false },
        "Numeric IFD0:Compression=5 (LZW) is lossless and raw-preview/undecoded sets DecodedFromFile false.");

    var jpegSubsampled = VisualCopyEvidence.FromProfile(
        new[]
        {
          Row("bits_per_sample", "8", "File:BitsPerSample"),
          Row("chroma_subsampling", "2 2", "File:YCbCrSubSampling"),
          Row("compression_method", "6", "IFD0:Compression"),
        },
        decodedFromFile: true);
    Require(jpegSubsampled is { BitsPerSample: 8, Lossless: false, ChromaShare: 0.25d },
        "Numeric exiftool -n YCbCrSubSampling '2 2' gives chroma share 0.25 and JPEG compression 6 is not lossless.");

    var jpegVerbose = VisualCopyEvidence.FromProfile(
        new[]
        {
          Row("chroma_subsampling", "YCbCr4:2:2 (2 1)", "File:YCbCrSubSampling"),
          Row("compression_method", "Deflate/Inflate", "PNG:Compression"),
          Row("hdr_indicator", "1", "Apple:HDR"),
        },
        decodedFromFile: true);
    Require(jpegVerbose is { Lossless: true, ChromaShare: 0.5d, AlphaOrHdr: true },
        "Text compression names, parenthesized subsampling, and HDR indicator are read.");

    var video10 = VisualCopyEvidence.FromProfile(
        new[] { Row("pixel_format", "yuv420p10le", "ffprobe:streams.video.pix_fmt") },
        decodedFromFile: true);
    Require(video10 is { BitsPerSample: 10, ChromaShare: 0.25d }, "Video pixel_format gives 10-bit depth and 420 chroma share.");

    var videoProfile = VisualCopyEvidence.FromProfile(
        new[] { Row("video_codec_profile", "High 4:2:2 12", "ffprobe:streams.video.profile") },
        decodedFromFile: true);
    Require(videoProfile is { BitsPerSample: 12, ChromaShare: 0.5d }, "Video codec profile fallback gives 12-bit depth and 4:2:2 chroma share.");
  }

  private static void CompressionIsComparedWithinOneFormat()
  {
    var copies = new[]
    {
      Copy("big", 4000, 3000, size: 6_000_000, format: "jpeg"),
      Copy("small", 4000, 3000, size: 3_000_000, format: "jpeg"),
      Copy("png", 4000, 3000, size: 1_000_000, format: "png"),
      Copy("empty", 4000, 3000, size: 0, format: "jpeg"),
    };
    var scorings = VisualCopyScore.Of(copies, VisualCopyWeights.Default);
    Require(Near(scorings["big"].Factors.Size, 1.0), "Larger JPEG of the same pixels has compression factor 1.0.");
    Require(Near(scorings["small"].Factors.Size, 0.5), "Half-size JPEG of the same pixels has compression factor 0.5.");
    Require(Near(scorings["png"].Factors.Size, 1.0), "A PNG alone of its format has compression factor 1.0.");
    Require(scorings["empty"].Factors.Size == 0d, "A copy with file size 0 has compression factor 0.");
  }

  private static void ARawWithoutAPairRoleHasTheSourceFactor()
  {
    var copies = new[]
    {
      Copy("raw", 6000, 4000, format: "cr2", isRaw: true, role: FileCopyRole.Still),
      Copy("jpg", 6000, 4000, format: "jpeg", isRaw: false, role: FileCopyRole.Still),
    };
    var scorings = VisualCopyScore.Of(copies, VisualCopyWeights.Default);
    Require(Near(scorings["raw"].Factors.Source, 1.0) && Near(scorings["raw"].Factors.FormatParts["raw"], 1.0), "A Still RAW gets source 1 and format part raw 1.");
    Require(scorings["jpg"].Factors.Source == 0d && scorings["jpg"].Factors.FormatParts["raw"] == 0d, "A JPEG gets source 0 and format part raw 0.");
  }

  private static void TheFilenameSignal()
  {
    double Signal(string path) => VisualCopyScore.Of(new[] { Copy("a", 1000, 1000, path: path) }, VisualCopyWeights.Default)["a"].Factors.Filename;

    Require(Signal("IMG_1.jpg") == 1d, "IMG_1.jpg has filename signal 1.");
    Require(Signal("Copyright.jpg") == 1d, "Copyright.jpg has filename signal 1.");
    Require(Signal("IMG_1 (2).jpg") == 0d, "IMG_1 (2).jpg has filename signal 0.");
    Require(Signal("Copy of IMG_1.jpg") == 0d, "Copy of IMG_1.jpg has filename signal 0.");
    Require(Signal("IMG_1 copy.jpg") == 0d, "IMG_1 copy.jpg has filename signal 0.");
    Require(Signal("IMG_1 - Copy.jpg") == 0d, "IMG_1 - Copy.jpg has filename signal 0.");
    Require(Signal("IMG_1-EDITED.JPG") == 0d, "IMG_1-EDITED.JPG has filename signal 0.");
    Require(Signal(@"C:\Photos\IMG_1-EDITED.JPG") == 0d, "Windows paths read the last segment for the filename signal.");
  }

  private static void TheFolderSignal()
  {
    double Signal(string path) => VisualCopyScore.Of(new[] { Copy("a", 1000, 1000, path: path) }, VisualCopyWeights.Default)["a"].Factors.Folder;

    Require(Signal("Photos/2019/IMG_1.jpg") == 1d, "Photos/2019/IMG_1.jpg has folder signal 1.");
    Require(Signal("Backups/IMG_1.jpg") == 1d, "Backups/IMG_1.jpg has folder signal 1.");
    Require(Signal("Backup/2019/IMG_1.jpg") == 0d, "Backup/2019/IMG_1.jpg has folder signal 0.");
    Require(Signal("TEMP/IMG_1.jpg") == 0d, "TEMP/IMG_1.jpg has folder signal 0.");
    Require(Signal(PathKeys.EvidencePath(Array.Empty<string>(), "trash", "IMG_1.jpg")) == 0d, "A source folder named trash has folder signal 0.");
    Require(Signal(PathKeys.EvidencePath(new[] { "backup" }, "Photos", "2019/IMG_1.jpg")) == 0d, "A parent folder above the source folder named backup gives folder signal 0.");
  }

  private static void MoreMetadataFieldsScoreNoHigher()
  {
    var evidence = new VisualCopyEvidence(8, false, true, 0.25, false, true);
    var rich = Copy("rich", 4000, 3000, size: 3_000_000, format: "jpeg", path: "Photos/IMG_1.jpg", evidence: evidence) with
    {
      Origin = CopyOrigin.Camera,
      Time = new CopyTime(new DateTime(2020, 6, 3, 14, 3, 22), "34", CopyTimeSource.Camera, false),
      Position = new CopyPosition(59.91234, 10.75012),
      Make = "Canon",
      Model = "Canon EOS 5D Mark IV",
      Lens = "EF 24-70mm f/2.8L II USM",
    };
    var bare = Copy("bare", 4000, 3000, size: 3_000_000, format: "jpeg", path: "Photos/IMG_1.jpg", evidence: evidence) with
    {
      Origin = CopyOrigin.None,
    };

    var scorings = VisualCopyScore.Of(new[] { rich, bare }, VisualCopyWeights.Default);
    Require(Near(scorings["rich"].Score, scorings["bare"].Score), "More metadata fields score no higher.");
    Require(
        VisualCopyScore.Breakdown(scorings["rich"]) == VisualCopyScore.Breakdown(scorings["bare"]),
        "More metadata fields produce an identical score breakdown.");
  }

  private static void AnEditedVersionGetsNoBonus()
  {
    using var library = new CopyStageTestLibrary();
    var first = library.AddFile("a", "Photos/IMG_0001.JPG", CopyStageTestLibrary.Capture(width: 4000, height: 3000));
    library.AddFile("b", "Photos/IMG_0002.JPG", CopyStageTestLibrary.Capture(width: 4000, height: 3000));
    library.MinnexItems.Merge("minnex_item_a", "minnex_item_b", "test");
    library.Execute("UPDATE file_copies SET size = 3000000 WHERE id IN ('file_copy_a', 'file_copy_b');");
    library.Command("markFileCopyEdit", new { edit = true }, "file_copy_b");
    library.Execute(
        """
        INSERT INTO file_copy_version_statements (file_copy_id, source, revision_id, statement, original_file_copy_id, recorded_at)
        VALUES ('file_copy_b', 'xmp', 'file_copy_revision_b', 'edited_version', 'file_copy_a', $now);
        """,
        ("$now", LibraryTestRecords.SeededAt));

    library.Run(library.FuseStage(), first);

    var scoreA = library.Scalar<double>("SELECT duplicate_quality_score FROM file_copies WHERE id = 'file_copy_a';");
    var scoreB = library.Scalar<double>("SELECT duplicate_quality_score FROM file_copies WHERE id = 'file_copy_b';");
    var breakdownA = library.Scalar<string>("SELECT duplicate_score_breakdown FROM file_copies WHERE id = 'file_copy_a';");
    var breakdownB = library.Scalar<string>("SELECT duplicate_score_breakdown FROM file_copies WHERE id = 'file_copy_b';");
    Require(Near(scoreA, scoreB), $"An edited version with an edit mark and statement scores no higher: {scoreA} vs {scoreB}.");
    Require(breakdownA == breakdownB, "The edited version has the same score breakdown as its equal counterpart.");
    Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_a", "On equal scores the copy seen first stays the visual copy.");
  }

  private static void EqualScoresGoToTheCopySeenFirst()
  {
    var later = Copy("a", 4000, 3000, size: 3_000_000, format: "jpeg", path: "Photos/IMG_1.jpg", found: 2);
    var earlier = Copy("z", 4000, 3000, size: 3_000_000, format: "jpeg", path: "Photos/IMG_1.jpg", found: 1);
    var copies = new[] { later, earlier };
    var scores = ScoresOf(copies);
    Require(CanonicalCopies.Choose(copies, scores).CanonicalFileCopyId == "z", "On equal scores the copy seen first (lower FoundOrder) wins.");

    var sameOrder = new[]
    {
      later with { FileCopyId = "copy_b", FoundOrder = 1 },
      earlier with { FileCopyId = "copy_a", FoundOrder = 1 },
    };
    Require(CanonicalCopies.Choose(sameOrder, ScoresOf(sameOrder)).CanonicalFileCopyId == "copy_a", "With equal score and FoundOrder, the lower FileCopyId wins.");
  }

  private static void ARawOfAPairAndAClipAreNotScored()
  {
    var still = Copy("still", 3000, 2000, size: 2_000_000, format: "jpeg", role: FileCopyRole.ProcessedStill);
    var raw = Copy("raw", 6000, 4000, size: 20_000_000, format: "arw", isRaw: true, role: FileCopyRole.RawSource);
    var clip = Copy("clip", 1920, 1080, size: 4_000_000, format: "mov", role: FileCopyRole.MotionClip);
    var copies = new[] { still, raw, clip };

    var scorings = VisualCopyScore.Of(copies, VisualCopyWeights.Default);
    Require(!scorings.ContainsKey("raw"), "The RAW of a pair has no score.");
    Require(!scorings.ContainsKey("clip"), "A Live Photo clip has no score.");
    Require(scorings.ContainsKey("still") && Near(scorings["still"].Factors.Pixel, 1.0), "The processed still is scored with pixel factor 1.0.");

    var scores = scorings.ToDictionary(pair => pair.Key, pair => pair.Value.Score, StringComparer.Ordinal);
    Require(CanonicalCopies.Choose(copies, scores) is { CanonicalFileCopyId: "still", ChosenBy: CanonicalCopyChooser.ShowScore }, "The processed still is chosen automatically.");
    Require(CanonicalCopies.Choose(copies, scores, userChoice: "raw") is { CanonicalFileCopyId: "raw", ChosenBy: CanonicalCopyChooser.User }, "The user's choice of the RAW still wins.");
    Require(CanonicalCopies.Choose(copies, scores, userChoice: "clip") is { CanonicalFileCopyId: "still", ChosenBy: CanonicalCopyChooser.ShowScore }, "A Live Photo clip is never chosen even as user choice.");
  }

  private static void SetAsideAndMissingCopies()
  {
    var high = Copy("high", 4000, 3000, size: 5_000_000, format: "jpeg", path: "Photos/IMG_1.jpg", found: 0);
    var mid = Copy("mid", 2000, 1500, size: 1_500_000, format: "jpeg", path: "Photos/IMG_1.jpg", found: 1);
    var low = Copy("low", 1000, 750, size: 500_000, format: "jpeg", path: "Backup/IMG_1 copy.jpg", found: 2);
    var copies = new[] { high, mid, low };
    var scores = ScoresOf(copies);

    var highAside = new[] { high with { SetAside = true }, mid, low };
    Require(CanonicalCopies.Choose(highAside, scores).CanonicalFileCopyId == "mid", "Setting the highest-scoring copy aside moves the visual copy to the next score.");

    var allAside = copies.Select(copy => copy with { SetAside = true }).ToArray();
    Require(CanonicalCopies.Choose(allAside, scores).CanonicalFileCopyId == "high", "With every copy set aside, the highest-scoring copy is the visual copy again.");

    var highMissing = new[] { high with { Present = false }, mid, low };
    Require(CanonicalCopies.Choose(highMissing, scores) is { CanonicalFileCopyId: "high", ShownFileCopyId: "mid" }, "A missing visual copy stays canonical while the next present copy is shown.");
  }

  private static void TheWeightsAreReadFromTheLibrarySettings()
  {
    using var library = new IntentTestLibrary();
    var settings = library.Service.Settings()["library"]!;
    var expectedDefaults = new Dictionary<string, double>
    {
      [IntentSettings.FormatWeight] = 0.30,
      [IntentSettings.PixelWeight] = 0.20,
      [IntentSettings.SizeWeight] = 0.15,
      [IntentSettings.SourceWeight] = 0.05,
      [IntentSettings.FilenameWeight] = 0.05,
      [IntentSettings.FolderWeight] = 0.05,
    };
    foreach (var (key, expected) in expectedDefaults)
    {
      var entry = settings[key] ?? throw new InvalidOperationException($"Missing setting '{key}'.");
      Require(
          Near(entry["value"]!.GetValue<double>(), expected) && entry["isDefault"]!.GetValue<bool>(),
          $"{key} defaults to {expected}; got {entry.ToJsonString()}.");
    }

    VisualCopyWeights ReadWeights()
    {
      using var connection = library.Open();
      return VisualCopyWeights.Read(connection);
    }

    Require(ReadWeights() == VisualCopyWeights.Default, "VisualCopyWeights.Read returns defaults when library_settings has no weight rows.");

    var set = library.Run("settings.set", new { key = IntentSettings.PixelWeight, value = 0.5 }, surface: "settings");
    Require(set.LogIds.Count == 1 && set.Derivations.Count == 0, "Setting a weight logs a change set and queues no derivations.");
    Require(
        ReadWeights() == VisualCopyWeights.Default with { Pixel = 0.5 },
        "VisualCopyWeights.Read returns 0.5 for Pixel and defaults for the other five.");

    var historyAfterSet = library.Service.SettingsHistory(0, 10);
    Require(
        historyAfterSet.Total == 1 && historyAfterSet.Entries[0].Text == "Weight of pixel count: 0.5",
        $"Settings history lists the weight change; got '{historyAfterSet.Entries.FirstOrDefault()?.Text}'.");

    library.Run("undo", new { changeSetId = set.ChangeSetId }, surface: "settings");
    Require(ReadWeights() == VisualCopyWeights.Default, "Undoing the weight change restores 0.20 for Pixel.");
    var historyAfterUndo = library.Service.SettingsHistory(0, 10);
    Require(
        historyAfterUndo.Total == 2 && historyAfterUndo.Entries[0].Text == "Reverted: Weight of pixel count: 0.5",
        $"Settings history records the undo; got '{historyAfterUndo.Entries.FirstOrDefault()?.Text}'.");

    // Negative or non-numeric JSON values written outside validation are refused rather than silently coerced.
    foreach (var badValue in new[] { "-0.5", "\"0.5\"", "true", "null" })
    {
      using var conn = library.Open();
      using (var cmd = conn.CreateCommand())
      {
        cmd.CommandText = """
            INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ($key, $val, 'test_change', '2026-09-29T10:00:00Z')
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$key", IntentSettings.PixelWeight);
        cmd.Parameters.AddWithValue("$val", badValue);
        cmd.ExecuteNonQuery();
      }

      var threw = false;
      try
      {
        VisualCopyWeights.Read(conn);
      }
      catch (InvalidOperationException)
      {
        threw = true;
      }

      Require(threw, $"VisualCopyWeights.Read refuses invalid stored value '{badValue}'.");
    }
  }

  private static void AWeightIsANumberOf0OrMore()
  {
    using var library = new IntentTestLibrary();
    foreach (var invalid in new object?[] { "a lot", true, null, -0.1 })
    {
      var error = library.Fails("settings.set", new { key = IntentSettings.PixelWeight, value = invalid }, null, "payload.value", surface: "settings");
      Require(
          error.Message == "value must be a number of 0 or more.",
          $"Refused weight '{invalid ?? "null"}' has exact message; got '{error.Message}'.");
      Require(
          library.Scalar<long>("SELECT COUNT(*) FROM library_settings WHERE key = $key;", ("$key", IntentSettings.PixelWeight)) == 0,
          $"Refused weight '{invalid ?? "null"}' writes no row to library_settings.");
    }

    library.Run("settings.set", new { key = IntentSettings.PixelWeight, value = 0 }, surface: "settings");
    using (var connection = library.Open())
    {
      Require(VisualCopyWeights.Read(connection).Pixel == 0d, "Weight 0 is stored and read back as 0.");
    }

    library.Run("settings.set", new { key = IntentSettings.PixelWeight, value = 1000 }, surface: "settings");
    using (var connection = library.Open())
    {
      Require(VisualCopyWeights.Read(connection).Pixel == 1000d, "Weight 1000 is stored and read back as 1000.");
    }
  }

  private static void SixWeightsOf0GoToTheTieOrder()
  {
    var smaller = Copy("smaller", 2000, 1500, size: 1_200_000, format: "jpeg", path: "Photos/IMG_1.JPG", found: 1);
    var larger = Copy("larger", 4000, 3000, size: 4_800_000, format: "jpeg", path: "Photos/IMG_1.JPG", found: 2);
    var copies = new[] { larger, smaller };
    var zero = new VisualCopyWeights(0, 0, 0, 0, 0, 0);

    var scorings = VisualCopyScore.Of(copies, zero);
    Require(scorings["smaller"].Score == 0d && scorings["larger"].Score == 0d, "With all six weights 0, every scored copy has score 0.");
    var scores = scorings.ToDictionary(pair => pair.Key, pair => pair.Value.Score, StringComparer.Ordinal);
    Require(
        CanonicalCopies.Choose(copies, scores) is { CanonicalFileCopyId: "smaller", ChosenBy: CanonicalCopyChooser.ShowScore },
        "With all six weights 0, the tie order (earliest FoundOrder) chooses the smaller copy.");

    foreach (var id in new[] { "smaller", "larger" })
    {
      var breakdown = JsonNode.Parse(VisualCopyScore.Breakdown(scorings[id]))!.AsObject();
      foreach (var factor in new[] { "format", "pixel", "size", "source", "filename", "folder" })
      {
        var entry = breakdown[factor]!.AsObject();
        Require(entry["weight"]!.GetValue<double>() == 0d, $"{id}.{factor} breakdown holds weight 0.");
        Require(entry["value"]!.GetValue<double>() is >= 0d and <= 1d, $"{id}.{factor} breakdown still holds its factor value.");
      }
    }
  }

  private static IReadOnlyDictionary<string, double> ScoresOf(IReadOnlyList<FileCopyValues> copies) =>
      VisualCopyScore.Of(copies, VisualCopyWeights.Default).ToDictionary(pair => pair.Key, pair => pair.Value.Score, StringComparer.Ordinal);

  private static FileCopyValues Copy(
      string id,
      int width,
      int height,
      long size = 1_000_000,
      string format = "jpeg",
      string path = "Photos/IMG_1.jpg",
      bool isRaw = false,
      FileCopyRole role = FileCopyRole.Still,
      VisualCopyEvidence? evidence = null,
      long found = 0) => new()
      {
        FileCopyId = id,
        Width = width,
        Height = height,
        Size = size,
        Format = format,
        EvidencePath = path,
        IsRaw = isRaw,
        Role = role,
        Evidence = evidence,
        FoundOrder = found,
      };

  private static bool Near(double value, double expected) => Math.Abs(value - expected) < 1e-9;

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
