using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetVips;
using static ThumbnailTestSupport;

/// <summary>
/// The edited versions of photos (crop, rotate, exposure in libvips, kept as derivatives with a recipe): the recipe, the
/// pixels it makes, the commands that keep and remove versions with their undo and history, the files in the library
/// folder, and that a version is seen wherever its photo is shown and nowhere else.
/// </summary>
internal static class DerivativeTests
{
  public static void Run()
  {
    TheRecipeIsReadStrictlyAndKeptCanonically();
    CropKeepsTheAreaAndTurnsKeepEveryPixel();
    StraighteningCutsToTheLargestRectangleOfTheSameShape();
    ExposureDoublesTheLinearLightAndKeepsAlphaAndDepth();
    ASavedVersionIsAFileInTheLibraryFolderAndTheOriginalNeverChanges();
    AVersionIsUprightCarriesTheProfileAndResetsTheOrientation();
    APictureIsKeptAsAPngWhenTheOriginalIsOne();
    ThePreviewIsAJpegOfAtMostSixteenHundredPixelsAndStopsWithTheRequest();
    APhotoThatCannotBeDecodedOrReadSaysSo();
    TheCommandsKeepReplaceAndRemoveVersionsWithTheirHistoryAndUndo();
    AFailedCommandTakesItsFileBack();
    AMergeKeepsTheVersionsOfBothPhotos();
    AVersionIsShownWhereItsPhotoIsShownAndNowhereElse();
    FilesNoRowNeedsGoAndAMissingFileIsMadeAgain();
    AnUndoneImportTakesItsVersionsOut();
    SixteenBitPicturesKeepTheirLight();
    AVersionKeepsItsFrameAfterThePhotoIsTurned();
    AVersionDropsWhatDescribedTheOriginalsFrameAndKeepsTheRest();
    VideosAndPicturesOfSeveralFramesAreNotEdited();
    VideoDerivativeArgsAndFfmpegRenderParity();
    AnEditIsMadeOnlyOfAShownPhoto();
    TheSweepTouchesOnlyTheEnginesOwnFilesOfItsOwnLibrary();
    AFolderThatCannotBeWrittenSaysSoWithoutItsPath();
    TheEditorSharesTheRenderSlotsAndWaitsWithoutAThread();
    TheRoutesAnswerHeadWithoutMakingAFileAndSayWhatCannotBeEdited().GetAwaiter().GetResult();
    Console.WriteLine("Derivative tests passed.");
  }

  private static void Require(bool condition, string message) => ThumbnailTestSupport.Require(condition, message);

  // ---------- the recipe ----------
  private static void TheRecipeIsReadStrictlyAndKeptCanonically()
  {
    var recipe = EditRecipe.Parse(Json("""{ "ops": [ { "op": "rotate", "quarterTurns": -1, "degrees": 2.5 }, { "op": "crop", "x": 0.1, "y": 0.05, "w": 0.5, "h": 0.9 }, { "op": "exposure", "ev": 0.3 } ] }"""), "recipe");
    Require(recipe.Ops.Count == 3 && recipe.Ops[0] is RotateOp { QuarterTurns: 3, Degrees: 2.5, Inscribed: true } && recipe.Ops[2] is ExposureOp { Ev: 0.3 }, "A recipe keeps its steps in order; a turn left is three quarter turns.");
    Require(recipe.ToJson().ToJsonString() == EditRecipe.Parse(Json(recipe.ToJson().ToJsonString()), "recipe").ToJson().ToJsonString(), "A recipe read again is the same recipe.");

    foreach (var (text, field) in new[]
    {
      ("""{ "ops": [] }""", "recipe.ops"),
      ("""{ "ops": [ { "op": "exposure", "ev": 0 } ] }""", "recipe.ops"),
      ("""{ "ops": [ { "op": "exposure", "ev": 3.5 } ] }""", "recipe.ops[0].ev"),
      ("""{ "ops": [ { "op": "rotate", "degrees": 50 } ] }""", "recipe.ops[0].degrees"),
      ("""{ "ops": [ { "op": "crop", "x": 0.6, "y": 0, "w": 0.6, "h": 1 } ] }""", "recipe.ops[0]"),
      ("""{ "ops": [ { "op": "crop", "x": 0, "y": 0, "w": 0, "h": 1 } ] }""", "recipe.ops[0].w"),
      ("""{ "ops": [ { "op": "sharpen", "amount": 1 } ] }""", "recipe.ops[0].op"),
      ("""{ "ops": [ { "op": "exposure", "ev": 1, "gamma": 2 } ] }""", "recipe.ops[0].gamma"),
      ("""{ "ops": [ { "op": "exposure", "ev": "1" } ] }""", "recipe.ops[0].ev"),
      ("""{ "ops": [ { "op": "exposure", "ev": 1 } ], "pixels": "x" }""", "recipe.pixels"),
    })
    {
      var failure = Throws<IntentValidationException>(() => EditRecipe.Parse(Json(text), "recipe"), text);
      Require(failure.Field == field, $"{text} should fail on {field} but failed on {failure.Field}.");
    }

    Require(Enumerable.Range(0, EditRecipe.MaxOps + 1).Aggregate(new JsonArray(), (list, _) => { list.Add(new JsonObject { ["op"] = "exposure", ["ev"] = 0.1 }); return list; }) is { } tooMany
        && Throws<IntentValidationException>(() => EditRecipe.Parse(Json(new JsonObject { ["ops"] = tooMany }.ToJsonString()), "recipe"), "too many").Field == "recipe.ops", "A recipe has a few steps at most.");
  }

  // ---------- the pixels ----------
  private static void CropKeepsTheAreaAndTurnsKeepEveryPixel()
  {
    using var source = Quadrants(40, 30);
    using var cropped = Edit(source, """{ "ops": [ { "op": "crop", "x": 0.5, "y": 0, "w": 0.5, "h": 0.5 } ] }""");
    Require(cropped.Width == 20 && cropped.Height == 15, $"A crop of a quarter is a quarter of the picture, not {cropped.Width}x{cropped.Height}.");
    Require(Is(cropped, 0, 0, Green) && Is(cropped, 19, 14, Green), "The crop holds the top right area only.");

    using var right = Edit(source, """{ "ops": [ { "op": "rotate", "quarterTurns": 1 } ] }""");
    Require(right.Width == 30 && right.Height == 40, "A quarter turn swaps the sides.");
    Require(Is(right, 0, 0, Blue) && Is(right, 29, 0, Red) && Is(right, 0, 39, White) && Is(right, 29, 39, Green), "A quarter turn clockwise puts the bottom left corner at the top left.");
    using var half = Edit(source, """{ "ops": [ { "op": "rotate", "quarterTurns": 2 } ] }""");
    Require(half.Width == 40 && Is(half, 0, 0, White) && Is(half, 39, 29, Red), "A half turn puts the corners opposite.");
    using var left = Edit(source, """{ "ops": [ { "op": "rotate", "quarterTurns": -1 } ] }""");
    Require(Is(left, 0, 0, Green) && Is(left, 29, 39, Blue), "A quarter turn left puts the top right corner at the top left.");

    using var turnedThenCropped = Edit(source, """{ "ops": [ { "op": "rotate", "quarterTurns": 1 }, { "op": "crop", "x": 0, "y": 0, "w": 1, "h": 0.5 } ] }""");
    Require(turnedThenCropped.Width == 30 && turnedThenCropped.Height == 20 && Is(turnedThenCropped, 0, 0, Blue) && Is(turnedThenCropped, 29, 19, Red), "A step works on the picture the steps before it made.");
  }

  private static void StraighteningCutsToTheLargestRectangleOfTheSameShape()
  {
    using var source = Quadrants(400, 300);
    var share = EditRecipe.InscribedShare(400, 300, 10);
    Require(share is > 0.8 and < 0.85, $"A picture turned ten degrees keeps about four fifths of its size, not {share}.");
    using var straight = Edit(source, """{ "ops": [ { "op": "rotate", "degrees": 10 } ] }""");
    Require(straight.Width == (int)Math.Floor(400 * share) && straight.Height == (int)Math.Floor(300 * share), $"Straightening cuts to {Math.Floor(400 * share)}x{Math.Floor(300 * share)}, not {straight.Width}x{straight.Height}.");
    Require(Math.Abs(straight.Width / (double)straight.Height - 400 / 300d) < 0.02, "The cut keeps the shape of the picture.");
    Require(Mostly(straight, 0, 0, Red) && Mostly(straight, straight.Width - 1, 0, Green) && Mostly(straight, 0, straight.Height - 1, Blue), "No corner of the cut shows the empty edge of the turned frame.");
    using var back = Edit(source, """{ "ops": [ { "op": "rotate", "degrees": -10 } ] }""");
    Require(back.Width == straight.Width && back.Height == straight.Height, "The angle's sign turns the other way, not another size.");
    Require(Mostly(straight, 0, straight.Height - 1, Blue) && Mostly(back, 0, 0, Red), "A positive angle is clockwise.");

    using var expanded = Edit(source, """{ "ops": [ { "op": "rotate", "degrees": 10, "inscribed": false } ] }""");
    Require(expanded.Width > 400 && expanded.Height > 300, "Without the cut the whole turned frame stays.");
    Require(Is(expanded, 0, 0, White), "The corners of the frame are white.");
    using var glass = Solid(10, 200, 30, alpha: 255, width: 40, height: 30);
    using var clearCorners = Edit(glass, """{ "ops": [ { "op": "rotate", "degrees": 10, "inscribed": false } ] }""");
    Require(clearCorners.Getpoint(0, 0)[3] == 0, "The corners of a picture with alpha are clear.");
    using var ink = (Image.Black(40, 30, bands: 4) + new[] { 20d, 40d, 60d, 10d }).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Cmyk);
    using var paper = Edit(ink, """{ "ops": [ { "op": "rotate", "degrees": 10, "inscribed": false } ] }""");
    Require(paper.Getpoint(0, 0).All(value => value == 0), $"The corners of a CMYK picture are paper with no ink: {string.Join(',', paper.Getpoint(0, 0))}.");
    Require(Math.Abs(EditRecipe.InscribedShare(400, 300, 0) - 1) < 1e-9 && EditRecipe.InscribedShare(300, 300, 45) is > 0.70 and < 0.72, "No angle keeps all; a square at 45 degrees keeps half its area.");
  }

  private static void ExposureDoublesTheLinearLightAndKeepsAlphaAndDepth()
  {
    using var grey = Solid(100, 100, 100);
    foreach (var (ev, factor) in new[] { (1d, 2d), (-1d, 0.5), (0.5, Math.Sqrt(2)) })
    {
      using var lit = Edit(grey, $$"""{ "ops": [ { "op": "exposure", "ev": {{ev.ToString(System.Globalization.CultureInfo.InvariantCulture)}} } ] }""");
      var expected = ToSrgb8(Math.Min(1, ToLinear(100) * factor));
      var got = lit.Getpoint(3, 3);
      Require(lit.Bands == 3 && lit.Format == Enums.BandFormat.Uchar && got.All(value => Math.Abs(value - expected) <= 1.5), $"{ev:+0.0;-0.0} EV scales the linear light by {factor:0.###}: {expected:0.#} expected, {string.Join(',', got)} made.");
    }

    using var bright = Solid(200, 200, 200);
    using var clipped = Edit(bright, """{ "ops": [ { "op": "exposure", "ev": 3 } ] }""");
    Require(clipped.Getpoint(0, 0).All(value => value == 255), "Light beyond white is white.");

    using var translucent = Solid(100, 100, 100, alpha: 128);
    using var litTranslucent = Edit(translucent, """{ "ops": [ { "op": "exposure", "ev": 1 } ] }""");
    var rgba = litTranslucent.Getpoint(2, 2);
    Require(litTranslucent.Bands == 4 && Math.Abs(rgba[3] - 128) <= 1 && Math.Abs(rgba[0] - ToSrgb8(ToLinear(100) * 2)) <= 1.5, $"Exposure leaves alpha as it is: {string.Join(',', rgba)}.");

    using var deep = (Image.Black(8, 8, bands: 3) + new[] { 25700d, 25700d, 25700d }).Cast(Enums.BandFormat.Ushort).Copy(interpretation: Enums.Interpretation.Rgb16);
    using var litDeep = Edit(deep, """{ "ops": [ { "op": "exposure", "ev": 1 } ] }""");
    Require(litDeep.Format == Enums.BandFormat.Ushort && Math.Abs(litDeep.Getpoint(1, 1)[0] - ToSrgb8(ToLinear(100) * 2) * 257) <= 300, $"A 16-bit picture stays 16-bit: {litDeep.Getpoint(1, 1)[0]}.");

    using var oneStep = Edit(grey, """{ "ops": [ { "op": "exposure", "ev": 1 } ] }""");
    using var twoSteps = Edit(grey, """{ "ops": [ { "op": "exposure", "ev": 0.5 }, { "op": "exposure", "ev": 0.5 } ] }""");
    Require(Math.Abs(oneStep.Getpoint(0, 0)[0] - twoSteps.Getpoint(0, 0)[0]) <= 2, "Two half stops are a stop.");
  }

  // ---------- files, commands, privacy ----------
  private static void ASavedVersionIsAFileInTheLibraryFolderAndTheOriginalNeverChanges()
  {
    using var database = CreateDatabase();
    using var original = Quadrants(40, 30);
    var photo = AddPhoto(database, "media_png", "quarters.png", original);
    var before = Sha(photo.Path);
    var store = Store(database);
    var intent = IntentOf(database, store);
    var items = Count(database, "minnex_items");
    var copies = Count(database, "file_copies");

    var recipe = new { ops = new object[] { new { op = "crop", x = 0.25, y = 0.0, w = 0.5, h = 1.0 }, new { op = "exposure", ev = 1.0 } } };
    var first = Run(intent, "derivatives.create", photo.Id, new { recipe });
    var second = Run(intent, "derivatives.create", photo.Id, new { recipe });
    var a = first.Created["derivativeId"]!.GetValue<string>();
    var b = second.Created["derivativeId"]!.GetValue<string>();
    var rows = store.ListOf(photo.Id);
    Require(rows.Count == 2 && rows.Select(row => row.Id).Order().SequenceEqual(new[] { a, b }.Order()), "Both versions are kept.");
    Require(rows[0].Sha256 == rows[1].Sha256 && rows[0].Bytes == rows[1].Bytes, "The same recipe on the same original gives the same file.");
    Require(rows.All(row => row is { Kind: "edit", Generated: false, Width: 20, Height: 30, Format: "png" } && row.File == $"{photo.Id}/{row.Id}.png"), "A version of a PNG is a PNG of the cropped size, in a folder of its photo.");
    var derivatives = store.Folder;
    Require(derivatives == Path.Combine(database.Root, "library.derivatives") && File.Exists(Path.Combine(derivatives, photo.Id, $"{a}.png")) && File.Exists(Path.Combine(derivatives, photo.Id, $"{a}.thumb.jpg")), "The picture and its preview are in the derivatives folder of the library.");
    Require(Directory.EnumerateFiles(Path.GetDirectoryName(photo.Path)!).Count() == 1, "Nothing is written beside the original.");
    Require(Sha(photo.Path) == before, "The original is byte for byte what it was.");
    Require(Count(database, "minnex_items") == items && Count(database, "file_copies") == copies, "A version is no photo of the library.");

    using var made = Image.NewFromFile(Path.Combine(derivatives, photo.Id, $"{a}.png"));
    Require(made.Width == 20 && Mostly(made, 0, 0, Lit(Red)) && Mostly(made, 19, 29, Lit(White)), $"The picture is the crop with its exposure: {made.Width} {string.Join(',', made.Getpoint(0, 0))} {string.Join(',', made.Getpoint(19, 29))}.");
    var thumbnail = store.ThumbnailFileAsync(rows[0], CancellationToken.None).GetAwaiter().GetResult()!;
    using var small = Image.NewFromFile(thumbnail);
    Require(small.Width == 20 && small.Height == 30, "A preview never goes beyond the picture.");
    Require(Scalar<string>(database.Path, $"SELECT json_extract(recipe, '$.ops[0].op') || json_extract(recipe, '$.ops[1].ev') || kind || generated || state FROM photo_derivatives WHERE id = '{a}';") == "crop1edit0active", "The row keeps its recipe.");
  }

  private static void AVersionIsUprightCarriesTheProfileAndResetsTheOrientation()
  {
    using var database = CreateDatabase();
    using var quarters = Quadrants(40, 30);
    using var tagged = quarters.IccTransform("p3", inputProfile: "srgb");
    var profile = (byte[])tagged.Get("icc-profile-data");
    using var sideways = tagged.Mutate(image => image.Set(GValue.GIntType, "orientation", 6));
    var path = Path.Combine(database.Root, "photos", "sideways.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    sideways.Jpegsave(path, q: 95, keep: Enums.ForeignKeep.All);
    using (var written = Image.NewFromFile(path))
    {
      Require(written.Get("orientation") is 6, "The original says it must be turned.");
    }

    var photo = AddPhoto(database, "media_jpg", "sideways.jpg", null, orientation: 6, path: path);
    var store = Store(database);
    var intent = IntentOf(database, store);
    var created = Run(intent, "derivatives.create", photo.Id, new { recipe = new { ops = new object[] { new { op = "crop", x = 0, y = 0, w = 0.5, h = 1 } } } });
    var row = store.Find(created.Created["derivativeId"]!.GetValue<string>())!;
    Require(row.Format == "jpeg" && row.Width == 15 && row.Height == 40, $"The photo is turned upright before the crop: 15x40 expected, {row.Width}x{row.Height} made.");
    using var made = Image.NewFromFile(PictureOf(store, row));
    Require(made.Width == 15 && made.Height == 40 && (!made.Contains("orientation") || Convert.ToInt32(made.Get("orientation")) == 1), "The file is upright and says no turn is left.");
    Require(made.Contains("exif-data"), "The EXIF goes with the version.");
    Require(made.Contains("icc-profile-data") && ((byte[])made.Get("icc-profile-data")).SequenceEqual(profile), "The profile goes with the version.");
    Require(Mostly(made, 0, 0, Blue) && Mostly(made, 0, 39, White), "Turned the way the viewer shows it.");

    var editor = new DerivativeEditor(database.Path, Decoder());
    var brighter = editor.Render(editor.FindSource(photo.Id)!, EditRecipe.Parse(Json("""{ "ops": [ { "op": "exposure", "ev": 1 } ] }"""), "recipe"), CancellationToken.None);
    using var lit = Image.NewFromBuffer(brighter.Bytes);
    Require(lit.Width == 30 && lit.Height == 40 && (!lit.Contains("icc-profile-data") || !((byte[])lit.Get("icc-profile-data")).SequenceEqual(profile)), "With exposure the picture is sRGB, not in the wide profile of the original.");
  }

  private static void APictureIsKeptAsAPngWhenTheOriginalIsOne()
  {
    using var database = CreateDatabase();
    using var translucent = Solid(10, 200, 30, alpha: 90, width: 40, height: 30);
    var photo = AddPhoto(database, "media_alpha", "glass.png", translucent);
    var store = Store(database);
    var intent = IntentOf(database, store);
    var created = Run(intent, "derivatives.create", photo.Id, new { recipe = new { ops = new object[] { new { op = "rotate", quarterTurns = 1 } } } });
    var row = store.Find(created.Created["derivativeId"]!.GetValue<string>())!;
    using var made = Image.NewFromFile(PictureOf(store, row));
    Require(row.Format == "png" && made.Bands == 4 && made.Width == 30 && made.Height == 40 && made.Getpoint(5, 5)[3] == 90, "A PNG with alpha stays a PNG with its alpha.");
    using var thumbnail = Image.NewFromFile(store.ThumbnailFileAsync(row, CancellationToken.None).GetAwaiter().GetResult()!);
    Require(thumbnail.Bands == 3, "Its preview is a plain JPEG.");
  }

  private static void ThePreviewIsAJpegOfAtMostSixteenHundredPixelsAndStopsWithTheRequest()
  {
    using var database = CreateDatabase();
    using var wide = Solid(60, 120, 180, width: 3000, height: 2000);
    var photo = AddPhoto(database, "media_wide", "wide.png", wide);
    var store = Store(database);
    var preview = Preview(store, photo.Id, EditRecipe.Parse(Json("""{ "ops": [ { "op": "exposure", "ev": 1 } ] }"""), "recipe"), CancellationToken.None)!;
    using var seen = Image.NewFromBuffer(preview.Bytes);
    Require(preview.ContentType == "image/jpeg" && seen.Width == 1600 && seen.Height == 1067, $"The preview is a JPEG of 1600 pixels at most, not {seen.Width}x{seen.Height}.");
    Require(Math.Abs(seen.Getpoint(10, 10)[0] - ToSrgb8(ToLinear(60) * 2)) <= 3, "The preview shows the exposure.");
    Require(Throws<DerivativeException>(() => Preview(store, "media_missing", EditRecipe.Parse(Json("""{ "ops": [ { "op": "exposure", "ev": 1 } ] }"""), "recipe"), CancellationToken.None), "A photo that is not in the library").Code == "minnex_item_not_found", "A photo that is not in the library has no preview.");
    using var stopped = new CancellationTokenSource();
    stopped.Cancel();
    Throws<OperationCanceledException>(() => Preview(store, photo.Id, EditRecipe.Parse(Json("""{ "ops": [ { "op": "exposure", "ev": 1 } ] }"""), "recipe"), stopped.Token), "A preview whose request left");
    var untouched = Preview(store, photo.Id, EditRecipe.Parse(Json("""{ "ops": [] }"""), "recipe", allowEmpty: true), CancellationToken.None)!;
    Require(untouched.Width == 1600 && untouched.Height == 1067 && !EditRecipe.Parse(Json("""{ "ops": [] }"""), "recipe", allowEmpty: true).Changes, "The original is previewed for a recipe that changes nothing.");
    var cropped = Preview(store, photo.Id, EditRecipe.Parse(Json("""{ "ops": [ { "op": "rotate", "quarterTurns": 1 }, { "op": "crop", "x": 0, "y": 0, "w": 1, "h": 0.5 } ] }"""), "recipe"), CancellationToken.None)!;
    Require(cropped.Width == 1067 && cropped.Height == 800, $"A preview applies every step to the picture at preview size, not {cropped.Width}x{cropped.Height}.");
  }

  private static void APhotoThatCannotBeDecodedOrReadSaysSo()
  {
    using var database = CreateDatabase();
    using var quarters = Quadrants(40, 30);
    var photo = AddPhoto(database, "media_gone", "gone.png", quarters);
    var broken = AddPhoto(database, "media_broken", "broken.png", quarters);
    var recipe = EditRecipe.Parse(Json("""{ "ops": [ { "op": "exposure", "ev": 1 } ] }"""), "recipe");
    var failing = new DerivativeStore(database.Path, new DerivativeEditor(database.Path, new MediaDecodeFixtureAdapter(request => request.SourcePath == broken.Path
        ? MediaDecodeResult.Failed($"No decoder reads {request.SourcePath}.", "decode_failure")
        : Decoder().Decode(request, CancellationToken.None))));
    var intent = IntentOf(database, failing);

    var failure = Throws<DerivativeException>(() => failing.Render(broken.Id, recipe), "A file no decoder reads");
    Require(failure.Code == "decode_failure" && failure.Message == DerivativeEditor.DecodeFailure && !failure.Message.Contains("broken.png", StringComparison.Ordinal), "A file that cannot be decoded says so as the previews do, without its path.");
    var refused = Throws<IntentValidationException>(() => Run(intent, "derivatives.create", broken.Id, new { recipe = JsonSerializer.SerializeToElement(new { ops = new object[] { new { op = "exposure", ev = 1 } } }) }), "The command of a file no decoder reads");
    Require(refused.Field == "targets[0]" && refused.Message == DerivativeEditor.DecodeFailure && Count(database, "photo_derivatives") == 0, "The command fails on its target and keeps nothing.");

    File.Delete(photo.Path);
    Require(Throws<DerivativeException>(() => failing.Render(photo.Id, recipe), "A missing original").Code == "original_missing", "An original that is gone cannot be edited.");
    Require(Throws<DerivativeException>(() => failing.Render("media_unknown", recipe), "An unknown photo").Code == "minnex_item_not_found", "A photo that is not in the library cannot be edited.");
    Require(!Directory.Exists(failing.Folder) || !Directory.EnumerateFiles(failing.Folder, "*", SearchOption.AllDirectories).Any(), "A render that failed leaves no file.");
  }

  private static void TheCommandsKeepReplaceAndRemoveVersionsWithTheirHistoryAndUndo()
  {
    using var library = new IntentTestLibrary();
    var renderer = new FakeRenderer();
    var intent = library.CreateService(library.Services with { Renderer = renderer });
    var photo = library.AddItem("IMG_1.JPG");
    var other = library.AddItem("IMG_2.JPG");
    var recipe = new { ops = new object[] { new { op = "crop", x = 0.1, y = 0.1, w = 0.8, h = 0.8 } } };

    Require(Throws<IntentValidationException>(() => intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe, file = "x.jpg" }, new[] { photo })), "A file named by the request").Field == "payload.file", "A request cannot name the file or its facts.");
    Require(Throws<IntentValidationException>(() => intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe = new { ops = Array.Empty<object>() } }, new[] { photo })), "An empty recipe").Field == "payload.recipe.ops", "A recipe that changes nothing is refused.");
    Require(Throws<IntentValidationException>(() => intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe }, new[] { photo, other })), "Two targets").Field == "targets", "A version is made of one photo.");
    Require(renderer.Rendered.Count == 0, "Nothing is rendered for a request that is refused.");

    var saved = intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe }, new[] { photo }));
    var first = saved.Created["derivativeId"]!.GetValue<string>();
    Require(library.Scalar<string>("SELECT state || '|' || minnex_item_id || '|' || kind || '|' || file_path || '|' || width || 'x' || height || '|' || generated FROM photo_derivatives WHERE id = $id;", ("$id", first)) == $"active|{photo}|edit|{photo}/{first}.jpg|20x10|0", "A version is a row of its photo.");
    Require(library.Scalar<string>("SELECT json_extract(recipe, '$.ops[0].w') FROM photo_derivatives WHERE id = $id;", ("$id", first)) == "0.8" && saved.AffectedMinnexItemIds.SequenceEqual(new[] { photo }), "It keeps the recipe, and the photo is the one that changed.");
    Require(intent.MinnexItemHistory(photo, 0, 20).Entries.Any(entry => entry.Text == "Edited version saved"), "The photo's history says a version was saved.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM intent_changes WHERE minnex_item_id = $id AND field <> 'state';", ("$id", photo)) == 0, "The history holds one line for a version, not one for each of its facts.");

    var replaced = intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe, replaces = first }, new[] { photo }));
    var second = replaced.Created["derivativeId"]!.GetValue<string>();
    Require(library.Rows("SELECT id || ':' || state FROM photo_derivatives ORDER BY id;").SequenceEqual(new[] { $"{first}:deleted", $"{second}:active" }.Order()), "A version replaces another in one change: the old one is removed.");
    Require(intent.MinnexItemHistory(photo, 0, 20).Entries.Any(entry => entry.Text == "Edited version removed"), "The history says one was removed.");
    var undoReplace = intent.Execute(IntentTestLibrary.Request("undo", new { changeSetId = replaced.ChangeSetId }));
    Require(undoReplace.Revert!.Reverted > 0 && library.Rows("SELECT id || ':' || COALESCE(state, 'none') FROM photo_derivatives ORDER BY id;").SequenceEqual(new[] { $"{first}:active", $"{second}:none" }.Order()), "One undo gives the old version back and takes the new one away.");

    Require(Throws<IntentValidationException>(() => intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe, replaces = "derivative_nobody" }, new[] { photo })), "A version that is not there").Field == "payload.replaces", "A version that does not exist cannot be replaced.");
    var otherPhoto = intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe }, new[] { other })).Created["derivativeId"]!.GetValue<string>();
    Require(Throws<IntentValidationException>(() => intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe, replaces = otherPhoto }, new[] { photo })), "A version of another photo").Field == "payload.replaces", "A version of another photo cannot be replaced.");

    var removed = intent.Execute(IntentTestLibrary.Request("derivatives.delete", null, new[] { first }));
    Require(library.Scalar<string>("SELECT state FROM photo_derivatives WHERE id = $id;", ("$id", first)) == "deleted" && removed.AffectedMinnexItemIds.SequenceEqual(new[] { photo }), "A removed version is a state, and its photo is the one that changed.");
    Require(Throws<IntentValidationException>(() => intent.Execute(IntentTestLibrary.Request("derivatives.delete", null, new[] { first })), "Removed twice").Field == "targets[0]", "A version removed is not removed again.");
    Require(Throws<IntentValidationException>(() => intent.Execute(IntentTestLibrary.Request("derivatives.delete", null, new[] { "derivative_nobody" })), "No version").Field == "targets[0]", "A version that does not exist cannot be removed.");
    var undoRemove = intent.Execute(IntentTestLibrary.Request("undo", new { changeSetId = removed.ChangeSetId }));
    Require(undoRemove.Revert!.Reverted > 0 && library.Scalar<string>("SELECT state FROM photo_derivatives WHERE id = $id;", ("$id", first)) == "active", "Undo gives a removed version back.");
    var undoSave = intent.Execute(IntentTestLibrary.Request("undo", new { changeSetId = saved.ChangeSetId }));
    Require(library.Scalar<string>("SELECT COALESCE(state, 'none') FROM photo_derivatives WHERE id = $id;", ("$id", first)) == "none" && undoSave.Revert!.Reverted > 0, "Undo takes a saved version away.");
    Require(renderer.Discarded.Count == 2 && renderer.Discarded.All(file => library.Scalar<long>("SELECT COUNT(*) FROM photo_derivatives WHERE file_path = $file;", ("$file", file.File)) == 0), "Only the renders of the two creates that failed were taken back; a recorded one is not.");
  }

  private static void AFailedCommandTakesItsFileBack()
  {
    using var library = new IntentTestLibrary();
    var renderer = new FakeRenderer();
    var intent = library.CreateService(library.Services with { Renderer = renderer });
    var photo = library.AddItem("IMG_1.JPG");
    var recipe = new { ops = new object[] { new { op = "exposure", ev = 1 } } };
    Throws<IntentValidationException>(() => intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe, replaces = "derivative_nobody" }, new[] { photo })), "A version that cannot be replaced");
    Require(renderer.Rendered.Count == 1 && renderer.Discarded.SequenceEqual(renderer.Rendered) && library.Scalar<long>("SELECT COUNT(*) FROM photo_derivatives;") == 0, "A command that fails after its render takes the file back and keeps no row.");
  }

  private static void AMergeKeepsTheVersionsOfBothPhotos()
  {
    using var library = new IntentTestLibrary();
    var renderer = new FakeRenderer();
    var intent = library.CreateService(library.Services with { Renderer = renderer });
    var survivor = library.AddItem("A.JPG");
    var retired = library.AddItem("B.JPG");
    var retiredCopy = library.Targets.CopyOf(retired);
    var recipe = new { ops = new object[] { new { op = "exposure", ev = -1 } } };
    var own = intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe }, new[] { survivor })).Created["derivativeId"]!.GetValue<string>();
    var carried = intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe }, new[] { retired })).Created["derivativeId"]!.GetValue<string>();
    var removed = intent.Execute(IntentTestLibrary.Request("derivatives.create", new { recipe }, new[] { retired })).Created["derivativeId"]!.GetValue<string>();
    intent.Execute(IntentTestLibrary.Request("derivatives.delete", null, new[] { removed }));

    intent.Execute(IntentTestLibrary.Request("joinFileCopy", null, new[] { survivor, retiredCopy }, "compare_files"));
    Require(library.Rows("SELECT id || ':' || minnex_item_id FROM photo_derivatives WHERE state IS NOT NULL ORDER BY id;").SequenceEqual(new[] { $"{own}:{survivor}", $"{carried}:{survivor}", $"{removed}:{survivor}" }.Order()), "The versions of a photo merged into another go with it.");
    Require(intent.MinnexItemHistory(survivor, 0, 50).Entries.Count(entry => entry.Text.StartsWith("Edited version", StringComparison.Ordinal)) >= 3, "The merged photo's history holds the versions' lines.");
  }

  private static void AVersionIsShownWhereItsPhotoIsShownAndNowhereElse()
  {
    using var database = CreateDatabase();
    using var quarters = Quadrants(40, 30);
    var photo = AddPhoto(database, "media_veil", "veil.png", quarters);
    var store = Store(database);
    var intent = IntentOf(database, store);
    var id = Run(intent, "derivatives.create", photo.Id, new { recipe = new { ops = new object[] { new { op = "exposure", ev = 1 } } } }).Created["derivativeId"]!.GetValue<string>();
    Require(store.ListOf(photo.Id).Count == 1 && store.Find(id) is not null && store.IsShown(photo.Id), "A shown photo shows its version.");

    void Veiled(string how, Action veil, Action lift)
    {
      veil();
      Require(store.ListOf(photo.Id).Count == 0 && store.Find(id) is null && !store.IsShown(photo.Id), $"A photo that is {how} has no version to see.");
      lift();
      Require(store.ListOf(photo.Id).Count == 1 && store.Find(id) is not null, $"The version is back when the photo is no longer {how}.");
    }

    Veiled("hidden by its sensitivity", () => Execute(database.Path, "UPDATE item_sensitivity SET state = 'blurred', out_of_sight = 1 WHERE minnex_item_id = 'media_veil';"), () => Execute(database.Path, "UPDATE item_sensitivity SET state = 'not_sensitive', out_of_sight = 0 WHERE minnex_item_id = 'media_veil';"));
    Execute(database.Path, "UPDATE item_sensitivity SET assessed = 0, state = NULL, not_assessed_reason = 'waiting_for_fast_path' WHERE minnex_item_id = 'media_veil';");
    Require(store.ListOf(photo.Id).Count == 1 && store.Find(id) is not null && store.IsShown(photo.Id), "Under the default settings the version of a photo whose check has not run shows, as the Library shows the photo.");
    Execute(database.Path, "UPDATE item_sensitivity SET assessed = 1, state = 'not_sensitive', not_assessed_reason = NULL WHERE minnex_item_id = 'media_veil';");
    Veiled("left out", () => Execute(database.Path, "INSERT INTO left_out_photos (minnex_item_id, reason, left_at) VALUES ('media_veil', 'photo', '2026-10-31');"), () => Execute(database.Path, "DELETE FROM left_out_photos;"));
    Execute(database.Path, "INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES ('person_hidden', 'Hidden', 1, 'active', 'user', '2026-10-31', '2026-10-31');");
    Veiled("with a hidden person", () => Execute(database.Path, "INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('media_veil', 'person_hidden', 1);"), () => Execute(database.Path, "DELETE FROM item_people;"));
    Execute(database.Path, "INSERT INTO persons (id, name, hidden, state, kind, species, created_by, created_at, updated_at) VALUES ('pet_hidden', 'Rex', 1, 'active', 'pet', 'dog', 'user', '2026-10-31', '2026-10-31');");
    Veiled("with a hidden pet", () => Execute(database.Path, "INSERT INTO pet_photos (pet_id, minnex_item_id, added_at, change_id) VALUES ('pet_hidden', 'media_veil', '2026-10-31', 'c');"), () => Execute(database.Path, "DELETE FROM pet_photos;"));
    Veiled("removed", () => Execute(database.Path, "UPDATE minnex_items SET state = 'deleted' WHERE id = 'media_veil';"), () => Execute(database.Path, "UPDATE minnex_items SET state = 'active' WHERE id = 'media_veil';"));

    Execute(database.Path, "UPDATE item_sensitivity SET state = 'blurred' WHERE minnex_item_id = 'media_veil';");
    Require(store.ListOf(photo.Id).Count == 1, "A blurred photo is drawn blurred wherever it shows, its version too: the app draws the blur of the photo.");
    Require(store.ListOf("media_unknown").Count == 0 && store.Find("derivative_nobody") is null, "Nothing is found for a photo or version that does not exist.");
  }

  private static void FilesNoRowNeedsGoAndAMissingFileIsMadeAgain()
  {
    using var database = CreateDatabase();
    using var quarters = Quadrants(40, 30);
    var photo = AddPhoto(database, "media_sweep", "sweep.png", quarters);
    var now = DateTimeOffset.UtcNow.AddHours(-12);
    var store = new DerivativeStore(database.Path, new DerivativeEditor(database.Path, Decoder()), () => now);
    var intent = IntentOf(database, store, () => now);
    var recipe = new { ops = new object[] { new { op = "exposure", ev = 1 } } };
    var kept = Run(intent, "derivatives.create", photo.Id, new { recipe }).Created["derivativeId"]!.GetValue<string>();
    var gone = Run(intent, "derivatives.create", photo.Id, new { recipe }).Created["derivativeId"]!.GetValue<string>();
    var undone = Run(intent, "derivatives.create", photo.Id, new { recipe });
    var folder = Path.Combine(store.Folder, photo.Id);
    string FileOf(string id) => Path.Combine(folder, $"{id}.png");
    var undoneId = undone.Created["derivativeId"]!.GetValue<string>();

    Run(intent, "derivatives.delete", gone, null);
    Run(intent, "undo", null, null, new { changeSetId = undone.ChangeSetId });
    var stray = Path.Combine(folder, $"derivative_{Guid.NewGuid():N}.png");
    File.WriteAllBytes(stray, new byte[] { 1 });
    var recentStray = Path.Combine(folder, $"derivative_{Guid.NewGuid():N}.png");
    File.WriteAllBytes(recentStray, new byte[] { 1 });
    File.SetLastWriteTimeUtc(stray, now.UtcDateTime.AddHours(-1));
    File.SetLastWriteTimeUtc(recentStray, now.UtcDateTime.AddMinutes(-1));

    Require(store.Sweep() == 1 && !File.Exists(stray) && File.Exists(recentStray), "A file no row names goes once the time to record one has passed.");
    Require(File.Exists(FileOf(kept)) && File.Exists(FileOf(gone)) && File.Exists(FileOf(undoneId)), "The files of a removed version and of an undone save stay for a day, so an undo finds them.");

    now = now.AddHours(25);
    File.SetLastWriteTimeUtc(recentStray, now.UtcDateTime.AddHours(-1));
    var swept = store.Sweep();
    Require(swept == 5 && File.Exists(FileOf(kept)) && !File.Exists(FileOf(gone)) && !File.Exists(FileOf(undoneId)) && !File.Exists(Path.Combine(folder, $"{gone}.thumb.jpg")), $"A day later the files of the removed version and the undone save go, with their previews ({swept} files).");

    var goneRow = Run(intent, "undo", null, null, new { changeSetId = Scalar<string>(database.Path, $"SELECT change_set_id FROM intent_changes WHERE target_id = '{gone}' AND field = 'state' AND after = '\"deleted\"';") });
    var restored = store.Find(gone);
    Require(goneRow.Revert!.Reverted > 0 && restored is not null && !File.Exists(FileOf(gone)), "The removal is undone after its file went: the version is back without its file.");
    var before = Sha(FileOf(kept));
    Require(PictureOf(store, restored!) == FileOf(gone) && Sha(FileOf(gone)) == before && store.Find(gone)!.Sha256 == before, "The file is made again from the recipe and the original, the same as before.");
    File.Delete(FileOf(kept));
    File.Delete(Path.Combine(folder, $"{kept}.thumb.jpg"));
    var again = store.ThumbnailFileAsync(store.Find(kept)!, CancellationToken.None).GetAwaiter().GetResult();
    Require(again is not null && File.Exists(again) && Sha(FileOf(kept)) == before, "A preview that is gone is made again with its picture.");
    Require(store.FullPath("../escape.png") is null && store.FullPath(Path.Combine(database.Root, "escape.png")) is null && store.FullPath($"{photo.Id}/x.png") is not null, "A path leaves the derivatives folder for no one.");
  }

  private static void AnUndoneImportTakesItsVersionsOut()
  {
    using var database = CreateDatabase();
    var root = Path.Combine(database.Root, "photos");
    LibraryTestRecords.SeedFiles(database.Path, "job_undone_import", root, new[] { ("a", "a/IMG_0001.jpg", 40_000L) });
    var item = $"{MinnexItems.IdPrefix}a";
    var id = $"derivative_{Guid.NewGuid():N}";
    Execute(database.Path, "INSERT INTO photo_derivatives (id, minnex_item_id, kind, recipe, generated, file_path, width, height, format, bytes, sha256, state, created_at, updated_at) VALUES ($id, $item, 'edit', '{\"ops\":[]}', 0, $file, 1, 1, 'png', 1, $sha, 'active', '2026-10-31', '2026-10-31');", ("$id", id), ("$item", item), ("$file", $"{item}/{id}.png"), ("$sha", new string('a', 64)));
    var store = new DerivativeStore(database.Path, new DerivativeEditor(database.Path, Decoder()));
    var file = Path.Combine(store.Folder, item, $"{id}.png");
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    File.WriteAllBytes(file, new byte[] { 1 });
    File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));

    ImportUndo.Undo(database.Path, "job_undone_import", () => DateTimeOffset.UtcNow, new EngineDerivationRequests(database.Path));
    Require(Count(database, "photo_derivatives") == 0, "The versions of the photos an undone import took out go with them.");
    Require(store.Sweep() == 1 && !File.Exists(file), "And their files go at the next sweep.");
  }

  // ---------- depth, frames, metadata ----------
  private static void SixteenBitPicturesKeepTheirLight()
  {
    using var database = CreateDatabase();
    foreach (var (name, bands) in new[] { ("ramp16.tif", 3), ("grey16.tif", 1) })
    {
      // A ramp across the picture from black to near white, in 16 bits.
      using var x = Image.Xyz(256, 48).ExtractBand(0);
      using var level = (x * 256d).Cast(Enums.BandFormat.Ushort);
      using var joined = bands == 3 ? level.Bandjoin(level, level) : level.Copy();
      using var ramp = joined.Copy(interpretation: bands == 3 ? Enums.Interpretation.Rgb16 : Enums.Interpretation.Grey16);
      var path = Path.Combine(database.Root, "photos", name);
      Directory.CreateDirectory(Path.GetDirectoryName(path)!);
      ramp.Tiffsave(path);
      var photo = AddPhoto(database, $"media_{Path.GetFileNameWithoutExtension(name)}", name, null, path: path);
      var store = Store(database);
      var intent = IntentOf(database, store);

      // The left half: levels 0 to 127 of 255, a mean of about 64.
      var crop = new { op = "crop", x = 0.0, y = 0.0, w = 0.5, h = 1.0 };
      var cropped = store.Find(Run(intent, "derivatives.create", photo.Id, new { recipe = new { ops = new object[] { crop } } }).Created["derivativeId"]!.GetValue<string>())!;
      using (var made = Image.NewFromFile(PictureOf(store, cropped)))
      {
        var expected = Enumerable.Range(0, 128).Average(column => column * 256 / 257d);
        Require(cropped.Format == "jpeg" && made.Format == Enums.BandFormat.Uchar && Math.Abs(made.Avg() - expected) <= 2, $"A crop of a 16-bit {name} keeps its light in 8 bits: a mean of {expected:0.#} expected, {made.Avg():0.#} made.");
      }

      var lit = new { recipe = new { ops = new object[] { crop, new { op = "exposure", ev = 1.0 } } } };
      var brighter = store.Find(Run(intent, "derivatives.create", photo.Id, lit).Created["derivativeId"]!.GetValue<string>())!;
      using var litMade = Image.NewFromFile(PictureOf(store, brighter));
      var litExpected = Enumerable.Range(0, 128).Average(column => ToSrgb8(Math.Min(1, ToLinear(column * 256 / 257d) * 2)));
      Require(Math.Abs(litMade.Avg() - litExpected) <= 3, $"A stop more on a 16-bit {name} is a stop more, not white: a mean of {litExpected:0.#} expected, {litMade.Avg():0.#} made.");

      var preview = Preview(store, photo.Id, EditRecipe.Parse(Json("""{ "ops": [ { "op": "crop", "x": 0, "y": 0, "w": 0.5, "h": 1 }, { "op": "exposure", "ev": 1 } ] }"""), "recipe"), CancellationToken.None);
      using var seen = Image.NewFromBuffer(preview.Bytes);
      Require(Math.Abs(seen.Avg() - litMade.Avg()) <= 3, $"The preview and the saved version of a 16-bit {name} agree: {seen.Avg():0.#} and {litMade.Avg():0.#}.");
      using var thumbnail = Image.NewFromFile(store.ThumbnailFileAsync(brighter, CancellationToken.None).GetAwaiter().GetResult()!);
      Require(Math.Abs(thumbnail.Avg() - litMade.Avg()) <= 3, $"Its preview in the strip agrees too: {thumbnail.Avg():0.#}.");
    }

    using var deepAlpha = (Image.Black(16, 16, bands: 4) + new[] { 25700d, 25700d, 25700d, 65535d }).Cast(Enums.BandFormat.Ushort).Copy(interpretation: Enums.Interpretation.Rgb16);
    using var eight = DerivativeEditor.EightBit(deepAlpha);
    Require(eight.Format == Enums.BandFormat.Uchar && Math.Abs(eight.Getpoint(1, 1)[0] - 100) <= 1 && Math.Abs(eight.Getpoint(1, 1)[3] - 255) <= 1, $"Sixteen bits become eight by scale, alpha too: {string.Join(',', eight.Getpoint(1, 1))}.");
  }

  private static void AVersionKeepsItsFrameAfterThePhotoIsTurned()
  {
    using var database = CreateDatabase();
    using var quarters = Quadrants(40, 30);
    var photo = AddPhoto(database, "media_frame", "frame.png", quarters);
    var store = Store(database);
    var intent = IntentOf(database, store);
    var recipe = new { ops = new object[] { new { op = "crop", x = 0.0, y = 0.0, w = 0.5, h = 1.0 }, new { op = "exposure", ev = 0.5 } } };
    var parsed = EditRecipe.Parse(JsonSerializer.SerializeToElement(recipe), "recipe");
    var before = Preview(store, photo.Id, parsed, CancellationToken.None);
    var first = store.Find(Run(intent, "derivatives.create", photo.Id, new { recipe }).Created["derivativeId"]!.GetValue<string>())!;
    Require(first.Width == 20 && first.Height == 30 && first.Source?["quarterTurns"]?.GetValue<int>() == 0 && first.Source?["revisionId"]?.GetValue<string>() == photo.Id, $"A version keeps the frame it was made on: {first.Source?.ToJsonString()}.");

    Run(intent, "turn", photo.Id, new { quarterTurns = 1 });
    Require(new LibraryIdentityQueries(database.Path).QuarterTurnsOf(photo.Id) == 1, "The photo is turned after the version was saved.");
    var again = store.Find(Run(intent, "derivatives.create", photo.Id, new { recipe, from = first.Id }).Created["derivativeId"]!.GetValue<string>())!;
    Require(again.Sha256 == first.Sha256 && again.Width == 20 && again.Height == 30 && again.Source?["quarterTurns"]?.GetValue<int>() == 0, "Edited again, the same recipe on the version's frame is the same picture.");
    var replaced = store.Find(Run(intent, "derivatives.create", photo.Id, new { recipe, replaces = first.Id }).Created["derivativeId"]!.GetValue<string>())!;
    Require(replaced.Sha256 == first.Sha256, "Replacing it starts from its frame too.");
    var fresh = store.Find(Run(intent, "derivatives.create", photo.Id, new { recipe }).Created["derivativeId"]!.GetValue<string>())!;
    Require(fresh.Width == 15 && fresh.Height == 40 && fresh.Source?["quarterTurns"]?.GetValue<int>() == 1, $"A new edit starts from the photo as it shows now: {fresh.Width}x{fresh.Height}.");
    Require(Preview(store, photo.Id, parsed, CancellationToken.None, from: again.Id).Bytes.SequenceEqual(before.Bytes), "The preview of a version edited again is drawn on its frame.");
    Require(Throws<IntentValidationException>(() => Run(intent, "derivatives.create", photo.Id, new { recipe, from = "derivative_nobody" }), "A version that is not there").Field == "payload.from", "An edit of a version that is not there is refused on its field.");

    var file = Path.GetFullPath(Path.Combine(store.Folder, again.File));
    File.Delete(file);
    Require(Path.GetFullPath(PictureOf(store, again)) == file && Sha(file) == again.Sha256, "A file that is gone is made again on its frame, the same bytes as before the photo was turned.");
  }

  private static void AVersionDropsWhatDescribedTheOriginalsFrameAndKeepsTheRest()
  {
    using var database = CreateDatabase();
    using var quarters = Quadrants(40, 30);
    using var preview = Solid(10, 20, 30, width: 8, height: 6);
    var xmp = """<x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"><rdf:Description xmlns:tiff="http://ns.adobe.com/tiff/1.0/" xmlns:exif="http://ns.adobe.com/exif/1.0/" xmlns:dc="http://purl.org/dc/elements/1.1/" tiff:Orientation="6" exif:PixelXDimension="40" exif:PixelYDimension="30"><tiff:ImageWidth>40</tiff:ImageWidth><dc:title>Kept title</dc:title></rdf:Description></rdf:RDF></x:xmpmeta>""";
    using var tagged = quarters.Mutate(image =>
    {
      image.Set(GValue.GIntType, "orientation", 6);
      image.Set(GValue.GStrType, "exif-ifd0-Make", "TestCam");
      image.Set(GValue.GStrType, "exif-ifd3-GPSLatitudeRef", "N");
      image.Set(GValue.BlobType, "xmp-data", Encoding.UTF8.GetBytes(xmp));
      image.Set(GValue.BlobType, "jpeg-thumbnail-data", preview.JpegsaveBuffer());
    });
    var path = Path.Combine(database.Root, "photos", "described.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    tagged.Jpegsave(path, q: 95, keep: Enums.ForeignKeep.All);
    using (var written = Image.NewFromFile(path))
    {
      Require(written.Contains("jpeg-thumbnail-data") && written.Contains("xmp-data") && ((string)written.Get("exif-ifd0-Make")).StartsWith("TestCam", StringComparison.Ordinal), "The original has an EXIF preview, XMP and a camera.");
    }

    var photo = AddPhoto(database, "media_described", "described.jpg", null, orientation: 6, path: path);
    var store = Store(database);
    var row = store.Find(Run(IntentOf(database, store), "derivatives.create", photo.Id, new { recipe = new { ops = new object[] { new { op = "crop", x = 0.0, y = 0.0, w = 0.5, h = 1.0 } } } }).Created["derivativeId"]!.GetValue<string>())!;
    using var made = Image.NewFromFile(PictureOf(store, row));
    var madeXmp = Encoding.UTF8.GetString((byte[])made.Get("xmp-data"));
    Require(!made.Contains("jpeg-thumbnail-data"), "The EXIF preview of the original's pixels does not go with the version.");
    Require(madeXmp.Contains("tiff:Orientation=\"1\"", StringComparison.Ordinal) && madeXmp.Contains("exif:PixelXDimension=\"15\"", StringComparison.Ordinal) && madeXmp.Contains("exif:PixelYDimension=\"40\"", StringComparison.Ordinal) && madeXmp.Contains("<tiff:ImageWidth>15</tiff:ImageWidth>", StringComparison.Ordinal), $"The XMP says the version is upright and of its own size: {madeXmp}");
    Require(madeXmp.Contains("<dc:title>Kept title</dc:title>", StringComparison.Ordinal), "The rest of the XMP stays.");
    Require(((string)made.Get("exif-ifd0-Orientation")).StartsWith('1') && ((string)made.Get("exif-ifd0-Make")).StartsWith("TestCam", StringComparison.Ordinal) && ((string)made.Get("exif-ifd3-GPSLatitudeRef")).StartsWith('N'), "The EXIF says upright and keeps the camera and the place.");
    Require(made.Contains("exif-ifd2-PixelXDimension") && ((string)made.Get("exif-ifd2-PixelXDimension")).StartsWith("15", StringComparison.Ordinal), $"An EXIF size is the version's: {(made.Contains("exif-ifd2-PixelXDimension") ? made.Get("exif-ifd2-PixelXDimension") : "none")}.");
  }

  private static void VideoDerivativeArgsAndFfmpegRenderParity()
  {
    var rotateOnly = EditRecipe.Parse(Json("""{ "ops": [ { "op": "rotate", "quarterTurns": 1, "degrees": 0 } ] }"""), "recipe");
    Require(VideoDerivativeRenderer.IsQuarterTurnOnly(rotateOnly), "Quarter-turn-only recipe uses stream copy.");
    var streamCopyArgs = VideoDerivativeRenderer.BuildArgs("in.mp4", "out.mp4", "mp4", rotateOnly, sourceQuarterTurns: 0, 1920, 1080);
    Require(streamCopyArgs.Contains("-c") && streamCopyArgs.Contains("copy"), "Stream-copy args copy streams without re-encoding.");
    Require(streamCopyArgs.Contains("-display_rotation:v:0") && streamCopyArgs.Contains("-90"), "90 deg CW maps to -90 CCW display_rotation.");
    Require(streamCopyArgs.Contains("+faststart"), "MP4 stream copy enables faststart.");
    Require(!streamCopyArgs.Contains("-vf"), "Stream copy omits video filters.");

    Require(VideoDerivativeRenderer.DisplayRotationDegrees(0) == 0, "0 turns => 0 deg.");
    Require(VideoDerivativeRenderer.DisplayRotationDegrees(1) == -90, "1 turn CW => -90 deg CCW.");
    Require(VideoDerivativeRenderer.DisplayRotationDegrees(2) == 180, "2 turns => 180 deg.");
    Require(VideoDerivativeRenderer.DisplayRotationDegrees(3) == 90, "3 turns CW => 90 deg CCW.");

    var complex = EditRecipe.Parse(Json("""{ "ops": [ { "op": "rotate", "quarterTurns": 1, "degrees": 2.5 }, { "op": "crop", "x": 0.1, "y": 0.1, "w": 0.8, "h": 0.8 }, { "op": "exposure", "ev": 0.5 } ] }"""), "recipe");
    Require(!VideoDerivativeRenderer.IsQuarterTurnOnly(complex), "Crop/straighten/exposure requires transcoding.");
    var transcodeArgs = VideoDerivativeRenderer.BuildArgs("in.mp4", "out.mp4", "mp4", complex, sourceQuarterTurns: 0, 640, 360);
    Require(transcodeArgs.Contains("-vf"), "Transcode args include -vf filter graph.");
    var vfIndex = transcodeArgs.ToList().IndexOf("-vf");
    var vf = transcodeArgs[vfIndex + 1];
    Require(vf.Contains("transpose=1", StringComparison.Ordinal), $"Filter chain transposes 90 deg CW: {vf}");
    Require(vf.Contains("rotate=", StringComparison.Ordinal), $"Filter chain straightens: {vf}");
    Require(vf.Contains("crop=", StringComparison.Ordinal), $"Filter chain crops: {vf}");
    Require(vf.Contains("exposure=exposure=0.5", StringComparison.Ordinal), $"Filter chain adjusts exposure: {vf}");
    Require(transcodeArgs.Contains("mpeg4"), "MP4 transcode uses LGPL-safe mpeg4 encoder.");

    var webmArgs = VideoDerivativeRenderer.BuildArgs("in.webm", "out.webm", "webm", complex, sourceQuarterTurns: 0, 640, 360);
    Require(webmArgs.Contains("libvpx-vp9"), "WebM transcode uses libvpx-vp9 encoder.");

    var ffmpegPath = VideoDerivativeRenderer.ResolveFfmpeg();
    if (ffmpegPath is null)
    {
      return;
    }

    var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-video-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
      var input = Path.Combine(tempDir, "sample.mp4");
      var rotatedOut = Path.Combine(tempDir, "rotated.mp4");
      var editedOut = Path.Combine(tempDir, "edited.mp4");
      var genInfo = new System.Diagnostics.ProcessStartInfo(ffmpegPath)
      {
        UseShellExecute = false,
        RedirectStandardError = true,
        CreateNoWindow = true,
      };
      foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=duration=0.4:size=160x120:rate=10", "-c:v", "mpeg4", "-pix_fmt", "yuv420p", input })
      {
        genInfo.ArgumentList.Add(arg);
      }

      using (var gen = System.Diagnostics.Process.Start(genInfo)!)
      {
        gen.WaitForExit();
        Require(gen.ExitCode == 0 && File.Exists(input), "Synthetic test video generated.");
      }

      var originalHash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(input)));

      VideoDerivativeRenderer.RenderToFile(ffmpegPath, input, rotatedOut, "mp4", rotateOnly, 0, 160, 120, CancellationToken.None);
      Require(File.Exists(rotatedOut) && new FileInfo(rotatedOut).Length > 0, "Stream-copy rotated video was written.");
      Require(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(input))) == originalHash, "Original video file is untouched after rotation.");

      var cropAndExpose = EditRecipe.Parse(Json("""{ "ops": [ { "op": "crop", "x": 0.25, "y": 0.25, "w": 0.5, "h": 0.5 }, { "op": "exposure", "ev": 0.5 } ] }"""), "recipe");
      VideoDerivativeRenderer.RenderToFile(ffmpegPath, input, editedOut, "mp4", cropAndExpose, 0, 160, 120, CancellationToken.None);
      Require(File.Exists(editedOut) && new FileInfo(editedOut).Length > 0, "Transcoded edited video was written.");
      Require(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(input))) == originalHash, "Original video file is untouched after transcode edit.");
    }
    finally
    {
      try
      {
        Directory.Delete(tempDir, recursive: true);
      }
      catch (IOException)
      {
      }
    }
  }

  private static void VideosAndPicturesOfSeveralFramesAreNotEdited()
  {
    using var database = CreateDatabase();
    var store = Store(database);
    var intent = IntentOf(database, store);
    var recipe = EditRecipe.Parse(Json("""{ "ops": [ { "op": "exposure", "ev": 1 } ] }"""), "recipe");

    SeedLibraryItem(database.Path, "media_clip", Path.Combine(database.Root, "photos", "clip.mov"), 1920, 1080);
    MarkShown(database, "media_clip");
    // Videos are now editable non-destructively; a dummy/un-decodable clip fails with decode_failure rather than not_editable.
    Require(store.NotEditableReason("media_clip") is null, "A video is editable non-destructively.");
    var invalidVideo = Throws<DerivativeException>(() => store.Render("media_clip", recipe), "An un-decodable video");
    Require(invalidVideo.Code == "decode_failure", $"An un-decodable video reports decode_failure, not {invalidVideo.Code}.");

    Image Frames(int count)
    {
      var frames = Enumerable.Range(0, count).Select(index => Solid(40 * index, 100, 200, width: 20, height: 10)).ToArray();
      try
      {
        using var strip = Image.Arrayjoin(frames, across: 1);
        return strip.Mutate(image => image.Set(GValue.GIntType, "page-height", 10));
      }
      finally
      {
        foreach (var frame in frames)
        {
          frame.Dispose();
        }
      }
    }

    using var two = Frames(2);
    using var one = Frames(1);
    var gif = Path.Combine(database.Root, "photos", "moving.gif");
    two.Gifsave(gif);
    AddPhoto(database, "media_gif", "moving.gif", null, path: gif);
    var still = Path.Combine(database.Root, "photos", "still.gif");
    one.Gifsave(still);
    AddPhoto(database, "media_still_gif", "still.gif", null, path: still);
    var tiff = Path.Combine(database.Root, "photos", "pages.tif");
    two.Tiffsave(tiff);
    AddPhoto(database, "media_pages", "pages.tif", null, path: tiff);
    var apng = Path.Combine(database.Root, "photos", "moving.png");
    using (var flat = Solid(0, 0, 0, width: 20, height: 10))
    {
      File.WriteAllBytes(apng, WithAnimationChunk(flat.PngsaveBuffer()));
    }

    AddPhoto(database, "media_apng", "moving.png", null, path: apng);
    Require(store.NotEditableReason("media_gif") == DerivativeEditor.AnimatedNotEditable && store.NotEditableReason("media_apng") == DerivativeEditor.AnimatedNotEditable, "An animated GIF or PNG is not edited: an edit would keep one frame.");
    Require(store.NotEditableReason("media_pages") == DerivativeEditor.PagesNotEditable, "Nor is a TIFF of several pages.");
    Require(store.NotEditableReason("media_still_gif") is null && store.Render("media_still_gif", recipe).Format == "png", "A GIF of one frame is edited, as a PNG.");
    Require(Throws<DerivativeException>(() => Preview(store, "media_apng", recipe, CancellationToken.None), "A preview of an animated PNG").Message == DerivativeEditor.AnimatedNotEditable, "The editor is told why.");
  }

  private static void AnEditIsMadeOnlyOfAShownPhoto()
  {
    using var database = CreateDatabase();
    using var quarters = Quadrants(40, 30);
    var photo = AddPhoto(database, "media_hidden", "hidden.png", quarters);
    var store = Store(database);
    var intent = IntentOf(database, store);
    Execute(database.Path, "UPDATE item_sensitivity SET state = 'blurred', out_of_sight = 1 WHERE minnex_item_id = 'media_hidden';");
    var refused = Throws<IntentValidationException>(() => Run(intent, "derivatives.create", photo.Id, new { recipe = new { ops = new object[] { new { op = "exposure", ev = 1 } } } }), "An edit of a hidden photo");
    Require(refused.Field == "targets[0]" && refused.Message == $"No minnex item '{photo.Id}' exists." && Count(database, "photo_derivatives") == 0, $"A photo that is not shown is not edited, and the answer is that of a photo that is not there: {refused.Message}");
    Require(!Directory.Exists(store.Folder) || !Directory.EnumerateFiles(store.Folder, "*", SearchOption.AllDirectories).Any(), "Nothing is rendered of it.");
    Require(Throws<DerivativeException>(() => Preview(store, photo.Id, EditRecipe.Parse(Json("""{ "ops": [] }"""), "recipe", allowEmpty: true), CancellationToken.None), "A preview of a hidden photo").Code == "minnex_item_not_found", "Nor previewed.");
  }

  // ---------- the folder ----------
  private static void TheSweepTouchesOnlyTheEnginesOwnFilesOfItsOwnLibrary()
  {
    using var database = CreateDatabase();
    using var quarters = Quadrants(40, 30);
    var photo = AddPhoto(database, "media_own", "own.png", quarters);
    var now = DateTimeOffset.UtcNow.AddHours(-12);
    var store = new DerivativeStore(database.Path, new DerivativeEditor(database.Path, Decoder()), () => now);
    var intent = IntentOf(database, store, () => now);
    var kept = store.Find(Run(intent, "derivatives.create", photo.Id, new { recipe = new { ops = new object[] { new { op = "exposure", ev = 1 } } } }).Created["derivativeId"]!.GetValue<string>())!;
    var folder = Path.Combine(store.Folder, photo.Id);
    var old = now.UtcDateTime.AddDays(-3);

    var foreign = new[] { Path.Combine(folder, "notes.txt"), Path.Combine(folder, "derivative_mine.png"), Path.Combine(store.Folder, "readme.txt"), Path.Combine(store.Folder, "other folder", $"derivative_{Guid.NewGuid():N}.png") };
    foreach (var file in foreign)
    {
      Directory.CreateDirectory(Path.GetDirectoryName(file)!);
      File.WriteAllBytes(file, new byte[] { 1 });
      File.SetLastWriteTimeUtc(file, old);
    }

    var staged = Path.Combine(store.Folder, kept.File) + $".{Guid.NewGuid():N}.staged";
    File.WriteAllBytes(staged, new byte[] { 1 });
    File.SetLastWriteTimeUtc(staged, old);
    var emptyOld = Path.Combine(store.Folder, "media_gone_photo");
    Directory.CreateDirectory(emptyOld);
    Directory.SetLastWriteTimeUtc(emptyOld, old);
    var emptyNew = Path.Combine(store.Folder, "media_new_photo");
    Directory.CreateDirectory(emptyNew);
    Directory.SetLastWriteTimeUtc(emptyNew, now.UtcDateTime.AddMinutes(-1));

    Require(store.Sweep() == 1 && !File.Exists(staged), "A staged write left behind goes.");
    Require(foreign.All(File.Exists), "A file the engine did not make stays, wherever it is in the folder.");
    Require(File.Exists(Path.Combine(store.Folder, kept.File)) && File.Exists(Path.Combine(folder, $"{kept.Id}.thumb.jpg")), "The files of a version stay.");
    Require(!Directory.Exists(emptyOld) && Directory.Exists(emptyNew), "An old empty folder of a photo goes; one a render has just made stays for it.");

    using var other = new TestDatabase(Path.Combine(database.Root, "unused"), Path.Combine(database.Root, "other.sqlite"));
    var otherFolder = new DerivativeStore(other.Path, new DerivativeEditor(other.Path, Decoder())).Folder;
    Require(otherFolder != store.Folder && otherFolder == Path.Combine(database.Root, "other.derivatives") && LibraryFiles.Derivatives(Path.Combine(database.Root, LibraryLocation.DatabaseFileName)) == Path.Combine(database.Root, "derivatives"), "Each library database has a derivatives folder of its own: the library's own database the plain one.");

    var strays = Enumerable.Range(0, DerivativeStore.MostSweptFiles + 7).Select(_ => Path.Combine(folder, $"derivative_{Guid.NewGuid():N}.jpg")).ToArray();
    foreach (var stray in strays)
    {
      File.WriteAllBytes(stray, Array.Empty<byte>());
      File.SetLastWriteTimeUtc(stray, old);
    }

    Require(store.Sweep() == DerivativeStore.MostSweptFiles && store.Sweep() == 7 && !strays.Any(File.Exists), "One sweep takes a bounded number of files; the next goes on.");

    // A replaced version's file and an undone save's stay a day for their undo, then go.
    var replaced = store.Find(Run(intent, "derivatives.create", photo.Id, new { recipe = new { ops = new object[] { new { op = "exposure", ev = -1 } } }, replaces = kept.Id }).Created["derivativeId"]!.GetValue<string>())!;
    var undone = Run(intent, "derivatives.create", photo.Id, new { recipe = new { ops = new object[] { new { op = "exposure", ev = 2 } } } });
    var undoneFile = Path.Combine(folder, $"{undone.Created["derivativeId"]!.GetValue<string>()}.png");
    Run(intent, "undo", null, null, new { changeSetId = undone.ChangeSetId });
    now = now.AddHours(1);
    Require(store.Sweep() == 0 && File.Exists(Path.Combine(store.Folder, kept.File)) && File.Exists(undoneFile), "Within the day they stay.");
    now = now.AddHours(24);
    Require(store.Sweep() == 4 && !File.Exists(Path.Combine(store.Folder, kept.File)) && !File.Exists(undoneFile) && File.Exists(Path.Combine(store.Folder, replaced.File)) && foreign.All(File.Exists), "After it, they go with their previews; the version that replaced one and the files of others stay.");
  }

  private static void AFolderThatCannotBeWrittenSaysSoWithoutItsPath()
  {
    using var database = CreateDatabase();
    using var quarters = Quadrants(40, 30);
    var photo = AddPhoto(database, "media_blocked", "blocked.png", quarters);
    var store = Store(database);
    Directory.CreateDirectory(store.Folder);
    File.WriteAllBytes(Path.Combine(store.Folder, photo.Id), new byte[] { 1 });
    var failure = Throws<DerivativeException>(() => store.Render(photo.Id, EditRecipe.Parse(Json("""{ "ops": [ { "op": "exposure", "ev": 1 } ] }"""), "recipe")), "A folder that cannot be made");
    Require(failure.Code == "unwritable_derivatives" && failure.Message == DerivativeStore.UnwritableMessage && !failure.Message.Contains(database.Root, StringComparison.OrdinalIgnoreCase), $"A write that fails says so without a path: {failure.Message}");
  }

  private static void TheEditorSharesTheRenderSlotsAndWaitsWithoutAThread()
  {
    var gate = new InteractiveRenderGate(2);
    var first = gate.Acquire(() => true, CancellationToken.None);
    var second = gate.Acquire(() => true, CancellationToken.None);
    var waiting = gate.AcquireAsync(() => true, CancellationToken.None);
    using var leaving = new CancellationTokenSource();
    var leaves = gate.AcquireAsync(() => true, leaving.Token);
    Require(!waiting.IsCompleted && !leaves.IsCompleted, "With every slot taken, a render waits.");
    leaving.Cancel();
    Throws<OperationCanceledException>(() => leaves.GetAwaiter().GetResult(), "A wait whose request left");
    first.Dispose();
    Require(waiting.Wait(TimeSpan.FromSeconds(5)), "A slot that comes free goes to the render that waits.");
    waiting.Result.Dispose();
    second.Dispose();
    using var third = gate.AcquireAsync(() => true, CancellationToken.None).GetAwaiter().GetResult();
  }

  private static async Task TheRoutesAnswerHeadWithoutMakingAFileAndSayWhatCannotBeEdited()
  {
    using var database = CreateDatabase();
    using var quarters = Quadrants(40, 30);
    var photo = AddPhoto(database, "media_route", "route.png", quarters);
    var other = AddPhoto(database, "media_route_other", "other.png", quarters);
    SeedLibraryItem(database.Path, "media_route_clip", Path.Combine(database.Root, "photos", "clip.mov"), 1920, 1080);
    MarkShown(database, "media_route_clip");
    var store = Store(database);
    var intent = IntentOf(database, store);
    var row = store.Find(Run(intent, "derivatives.create", photo.Id, new { recipe = new { ops = new object[] { new { op = "exposure", ev = 1 } } } }).Created["derivativeId"]!.GetValue<string>())!;
    var otherVersion = Run(intent, "derivatives.create", other.Id, new { recipe = new { ops = new object[] { new { op = "exposure", ev = 1 } } } }).Created["derivativeId"]!.GetValue<string>();

    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    builder.Services.AddSingleton(store);
    await using var app = builder.Build();
    app.MapDerivativeEndpoints();
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

    var file = Path.Combine(store.Folder, row.File);
    File.Delete(file);
    using (var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/api/app/derivatives/{row.Id}/file")))
    {
      Require(head.StatusCode == HttpStatusCode.OK && head.Content.Headers.ContentType?.MediaType == "image/png" && !File.Exists(file), $"A HEAD says what a GET would answer and makes no file: {head.StatusCode}.");
    }

    using (var get = await client.GetAsync($"/api/app/derivatives/{row.Id}/file"))
    {
      Require(get.StatusCode == HttpStatusCode.OK && File.Exists(file) && Convert.ToHexStringLower(SHA256.HashData(await get.Content.ReadAsByteArrayAsync())) == row.Sha256, "A GET makes the file again, the same bytes.");
    }

    using (var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/api/app/derivatives/{row.Id}/file")))
    {
      Require(head.StatusCode == HttpStatusCode.OK, "A HEAD of a file that is there answers as before.");
    }

    async Task<JsonElement> Read(string path) => JsonDocument.Parse(await client.GetStringAsync(path)).RootElement.Clone();
    var listed = await Read($"/api/app/photos/{photo.Id}/derivatives");
    Require(listed.GetProperty("editable").GetBoolean() && listed.GetProperty("derivatives").GetArrayLength() == 1 && listed.GetProperty("derivatives")[0].GetProperty("source").GetProperty("quarterTurns").GetInt32() == 0, "A photo says it can be edited, with its versions and their frames.");
    var clip = await Read("/api/app/photos/media_route_clip/derivatives");
    Require(clip.GetProperty("editable").GetBoolean(), "A video says it can be edited non-destructively.");

    async Task<(HttpStatusCode Status, string Body)> PreviewOf(string item, object body)
    {
      using var response = await client.PostAsync($"/api/app/photos/{item}/edit-preview", new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
      return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    var empty = new { ops = Array.Empty<object>() };
    var (videoStatus, videoBody) = await PreviewOf("media_route_clip", new { recipe = empty });
    Require(videoStatus == HttpStatusCode.UnprocessableEntity && videoBody.Contains("decode_failure", StringComparison.Ordinal), $"An un-decodable video preview reports decode_failure: {videoStatus} {videoBody}.");
    var (wrongStatus, wrongBody) = await PreviewOf(photo.Id, new { recipe = empty, from = otherVersion });
    Require(wrongStatus == HttpStatusCode.NotFound && wrongBody.Contains(DerivativeStore.VersionNotFound, StringComparison.Ordinal), "A preview on the frame of another photo's version is refused.");
    var (fromStatus, _) = await PreviewOf(photo.Id, new { recipe = empty, from = row.Id });
    Require(fromStatus == HttpStatusCode.OK, "A preview on the frame of the photo's own version is made.");
    await app.StopAsync();
  }

  /// <summary>A PNG with an animation control chunk after its header: what an animated PNG starts with.</summary>
  private static byte[] WithAnimationChunk(byte[] png)
  {
    var chunk = new byte[20];
    BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(0), 8);
    Encoding.ASCII.GetBytes("acTL").CopyTo(chunk, 4);
    BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8), 2);
    BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(12), 0);
    BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(16), Crc32(chunk.AsSpan(4, 12)));
    const int afterHeader = 8 + 25;
    return png[..afterHeader].Concat(chunk).Concat(png[afterHeader..]).ToArray();
  }

  private static uint Crc32(ReadOnlySpan<byte> bytes)
  {
    var crc = 0xFFFFFFFFu;
    foreach (var value in bytes)
    {
      crc ^= value;
      for (var bit = 0; bit < 8; bit++)
      {
        crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
      }
    }

    return ~crc;
  }

  private static void MarkShown(TestDatabase database, string id) => Execute(
      database.Path,
      """
      INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
      VALUES ($id, 1, NULL, 'policy', 'no_faces', 'read', 'not_sensitive', 0, '2026-10-31T10:00:00.000Z');
      """,
      ("$id", id));

  // ---------- support ----------
  private static readonly double[] Red = { 255, 0, 0 };
  private static readonly double[] Green = { 0, 255, 0 };
  private static readonly double[] Blue = { 0, 0, 255 };
  private static readonly double[] White = { 255, 255, 255 };

  private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

  private static T Throws<T>(Action action, string what) where T : Exception
  {
    try
    {
      action();
    }
    catch (T exception)
    {
      return exception;
    }

    throw new InvalidOperationException($"{what} should have failed with {typeof(T).Name}.");
  }

  private static Image Edit(Image source, string recipe) => DerivativeEditor.Apply(source, EditRecipe.Parse(Json(recipe), "recipe"));

  /// <summary>Four colours, a corner each: red on top left, green top right, blue bottom left, white bottom right.</summary>
  private static Image Quadrants(int width, int height)
  {
    Image Block(double[] colour) => (Image.Black(width / 2, height / 2, bands: 3) + colour).Cast(Enums.BandFormat.Uchar);
    using var red = Block(Red);
    using var green = Block(Green);
    using var blue = Block(Blue);
    using var white = Block(White);
    using var joined = Image.Arrayjoin(new[] { red, green, blue, white }, across: 2);
    return joined.Copy(interpretation: Enums.Interpretation.Srgb);
  }

  private static Image Solid(double red, double green, double blue, double? alpha = null, int width = 16, int height = 16)
  {
    var bands = alpha is null ? new[] { red, green, blue } : new[] { red, green, blue, alpha.Value };
    using var colour = (Image.Black(width, height, bands: bands.Length) + bands).Cast(Enums.BandFormat.Uchar);
    return colour.Copy(interpretation: Enums.Interpretation.Srgb);
  }

  private static bool Is(Image image, int x, int y, double[] colour) =>
      image.Getpoint(x, y).Take(3).Zip(colour, (got, want) => Math.Abs(got - want) <= 2).All(close => close);

  /// <summary>Whether the pixel is nearly the colour, for pictures turned by an angle, whose edges are blended.</summary>
  private static bool Mostly(Image image, int x, int y, double[] colour) =>
      image.Getpoint(x, y).Take(3).Zip(colour, (got, want) => Math.Abs(got - want) <= 40).All(close => close);

  private static double[] Lit(double[] colour) => colour.Select(value => ToSrgb8(ToLinear(value) * 2)).ToArray();

  private static double ToLinear(double value) => value / 255 <= 0.04045 ? value / 255 / 12.92 : Math.Pow((value / 255 + 0.055) / 1.055, 2.4);

  private static double ToSrgb8(double linear) => Math.Min(255, 255 * (linear <= 0.0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055));

  private static string Sha(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

  private static long Count(TestDatabase database, string table) => Scalar<long>(database.Path, $"SELECT COUNT(*) FROM {table};");

  private static IMediaDecodeAdapter Decoder() => new MediaDecodeFixtureAdapter(request => MediaDecodeResult.Succeeded(
      FingerprintDecodePath.LibvipsStill,
      PerceptualInputArtifactClass.SourceDecode,
      request.SourcePath,
      readDimensions: () =>
      {
        using var header = Image.NewFromFile(request.SourcePath, access: Enums.Access.Sequential);
        return (header.Width, header.Height);
      }));

  private static string PictureOf(DerivativeStore store, DerivativeRow row) => store.PictureFileAsync(row, CancellationToken.None).GetAwaiter().GetResult()!;

  private static EditedPicture Preview(DerivativeStore store, string minnexItemId, EditRecipe recipe, CancellationToken cancellationToken, string? from = null) =>
      store.PreviewAsync(minnexItemId, recipe, from, cancellationToken).GetAwaiter().GetResult();

  private static DerivativeStore Store(TestDatabase database) => new(database.Path, new DerivativeEditor(database.Path, Decoder()));

  private static IntentService IntentOf(TestDatabase database, DerivativeStore store, Func<DateTimeOffset>? clock = null) => LibraryIdentityIntent.Create(database.Path, "host_test", clock, renderer: store).Intent;

  private static IntentCommandResult Run(IntentService intent, string command, string? target, object? payload, object? undo = null) =>
      intent.Execute(IntentTestLibrary.Request(command, undo ?? payload, target is null ? null : new[] { target }));

  private sealed record Photo(string Id, string Path);

  /// <summary>A photo in the library with a file of its own, sensitivity checked and not hidden: it is shown.</summary>
  private static Photo AddPhoto(TestDatabase database, string id, string fileName, Image? image, int orientation = 1, string? path = null)
  {
    path ??= System.IO.Path.Combine(database.Root, "photos", fileName);
    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
    if (image is not null)
    {
      if (fileName.EndsWith(".png", StringComparison.Ordinal))
      {
        image.Pngsave(path);
      }
      else
      {
        image.Jpegsave(path, q: 95);
      }
    }

    using var header = Image.NewFromFile(path, access: Enums.Access.Sequential);
    var sideways = orientation is 5 or 6 or 7 or 8;
    SeedLibraryItem(database.Path, id, path, sideways ? header.Height : header.Width, sideways ? header.Width : header.Height, orientation);
    MarkShown(database, id);
    return new Photo(id, path);
  }

  /// <summary>Renders nothing: the facts of a file that would have been made, for the commands' own rules.</summary>
  private sealed class FakeRenderer : IDerivativeRenderer
  {
    private int made;

    public List<RenderedDerivative> Rendered { get; } = new();

    public List<RenderedDerivative> Discarded { get; } = new();

    public RenderedDerivative Render(string minnexItemId, EditRecipe recipe, string? from = null, CancellationToken cancellationToken = default)
    {
      var id = $"derivative_fake{++made}";
      var rendered = new RenderedDerivative(id, minnexItemId, $"{minnexItemId}/{id}.jpg", 20, 10, "jpeg", 1_000 + made, new string((char)('a' + made % 20), 64), new EditFrame($"revision_{minnexItemId}", 1, 0));
      Rendered.Add(rendered);
      return rendered;
    }

    public void Discard(RenderedDerivative rendered) => Discarded.Add(rendered);
  }
}
