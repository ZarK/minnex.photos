using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Apple Aperture library reading: non-destructive SQLite reader, preview-folder exclusion, catalogue registration,
/// inside and referenced original matching, evidence storage without local paths, candidate mapping, and resolution rules.
/// </summary>
internal static class CatalogueTests
{
  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");

    // Self-contained tests run on any checkout with the standard corpus.
    AnUnknownLayoutIsNotRead();
    CatalogueStampsOfAMissingRecordFile();
    CatalogueRecordCacheIsolatesCancellationAndEvictsFaults();
    IndexedLookupAndSqlCatchUpPreFilter();
    await AnUnreadableLibraryGivesANoteAsync(repoRoot);

    // Corpus-backed tests require the Aperture test libraries materialized under extended-formats.
    TestResources.RequireCorpus(repoRoot, "extended-formats");
    TestResources.RequireCorpus(repoRoot, Path.Combine("extended-formats", "photos", "aperture", "aperture_ar", "test_library.aplibrary"));
    TestResources.RequireCorpus(repoRoot, Path.Combine("extended-formats", "photos", "aperture", "openlens", "Mini.aplibrary"));
    TestResources.RequireCorpus(repoRoot, Path.Combine("extended-formats", "photos", "aperture", "referenced", "Referenced.aplibrary"));

    ApertureLibraryReaderReadsTheTestLibraries(repoRoot);
    await APathWithSemicolonReadsCleanlyAsync(repoRoot);
    await ACorruptNumericColumnRecordsUnreadableWithoutFailingUnrelatedFilesAsync(repoRoot);
    await TheScanLeavesOutThePreviewsOfALibraryAsync(repoRoot);
    await ExtractionCatalogueValuesAsync(repoRoot);
    await AReferencedOriginalListedFirstGetsItsRecordAsync(repoRoot);
    await ReferencedOriginalsWithSameFileNameInDifferentSubfoldersStayDistinctAsync(repoRoot);
    await AReferencedOriginalRecoversAfterExternalLibraryBecomesReadableAgainAsync(repoRoot);
    await AnUnchangedLibraryIsNotReadAgainAsync(repoRoot);
    await AChangedLibraryIsReadAgainAsync(repoRoot);
    await AReferencedOriginalIsReadAgainWhenItsLibraryChangesAsync(repoRoot);
    await ALibraryWithOnlyANewTimeIsReadAgainAsync(repoRoot);
    await AnUnreadableLibraryIsReadAgainWhenItChangesAsync(repoRoot);
  }

  private static void ApertureLibraryReaderReadsTheTestLibraries(string repoRoot)
  {
    var reader = new ApertureLibraryReader();
    var libraries = new[]
    {
      (Name: "aperture_ar", Path: Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "aperture_ar", "test_library.aplibrary"), MinRecords: 9, ExpectOutside: false),
      (Name: "openlens", Path: Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "openlens", "Mini.aplibrary"), MinRecords: 2, ExpectOutside: false),
      (Name: "referenced", Path: Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "referenced", "Referenced.aplibrary"), MinRecords: 3, ExpectOutside: true),
    };

    foreach (var (name, libraryPath, minRecords, expectOutside) in libraries)
    {
      Require(Directory.Exists(libraryPath), $"The Aperture test library {name} should exist at {libraryPath}.");
      var before = SnapshotFolder(libraryPath);
      var read = reader.Read(libraryPath, CancellationToken.None);
      var after = SnapshotFolder(libraryPath);

      Require(read.Problem is null, $"Reading {name} should succeed without a problem, got: {read.Problem}");
      Require(read.Records.Count >= minRecords, $"Expected at least {minRecords} records from {name}, got {read.Records.Count}.");
      Require(before.SequenceEqual(after), $"Reading {name} must not write, change, or remove any file in the library folder.");
      Require(read.Records.Any(record => record.InsidePath is not null), $"{name} should have at least one inside-library record.");
      if (expectOutside)
      {
        Require(read.Records.Any(record => record.OutsidePath is not null), $"{name} should have at least one referenced outside record.");
      }

      foreach (var record in read.Records)
      {
        Require(!string.IsNullOrWhiteSpace(record.RecordId), $"{name} records should carry a non-empty record id.");
        Require(record.Values.ValueKind == JsonValueKind.Object, $"{name} record values should be a JSON object.");
        Require(!record.Values.TryGetProperty("imagePath", out _), $"{name} record values must not carry raw imagePath.");
      }
    }

    // Verify URI escaping works on paths containing spaces and produces no WAL/SHM files.
    var tempRoot = CreateTempDirectory("aperture-spaces");
    try
    {
      var spacedPath = Path.Combine(tempRoot, "Aperture Library With Spaces.aplibrary");
      CopyDirectory(libraries[1].Path, spacedPath);
      var before = SnapshotFolder(spacedPath);
      var read = reader.Read(spacedPath, CancellationToken.None);
      var after = SnapshotFolder(spacedPath);
      Require(read.Problem is null && read.Records.Count == 2, $"Reading a library path with spaces should succeed, got problem={read.Problem}, count={read.Records.Count}.");
      Require(before.SequenceEqual(after), "Reading a library path with spaces must leave the directory unchanged.");

      // Verify path traversal inputs in OutsidePath are rejected.
      Require(!CatalogueReaders.MatchesOutsidePath("Lib.aplibrary", "../escape.jpg", "escape.jpg", ignoresCase: true), "Parent traversal in OutsidePath must be rejected.");
      Require(!CatalogueReaders.MatchesOutsidePath("Lib.aplibrary", "C:/Users/a/photo.jpg", "photo.jpg", ignoresCase: true), "Drive-letter paths in OutsidePath must be rejected.");
      Require(!CatalogueReaders.MatchesOutsidePath("Lib.aplibrary", "Users/a/photo.jpg", "Lib.aplibrary/Masters/photo.jpg", ignoresCase: true), "Files inside the catalogue must not match OutsidePath.");
    }
    finally
    {
      TryDeleteDirectory(tempRoot);
    }

    Console.WriteLine("  ApertureLibraryReader reads all public Aperture test libraries immutably, including paths with spaces.");
  }

  private static void AnUnknownLayoutIsNotRead()
  {
    var reader = new ApertureLibraryReader();
    var tempRoot = CreateTempDirectory("aperture-unknown");
    try
    {
      // 1. Empty database file
      var emptyLib = Path.Combine(tempRoot, "Empty.aplibrary");
      Directory.CreateDirectory(Path.Combine(emptyLib, "Database", "apdb"));
      File.WriteAllBytes(Path.Combine(emptyLib, "Database", "apdb", "Library.apdb"), Array.Empty<byte>());
      var emptyRead = reader.Read(emptyLib, CancellationToken.None);
      Require(emptyRead.Problem is not null && emptyRead.Problem.StartsWith("This Aperture library could not be read:", StringComparison.Ordinal),
          $"An empty database should give the standard problem prefix, got: {emptyRead.Problem}");
      Require(emptyRead.Records.Count == 0, "An empty database should return zero records.");

      // 2. Valid SQLite file with unrelated schema (unknown layout)
      var unknownLib = Path.Combine(tempRoot, "Unknown.aplibrary");
      Directory.CreateDirectory(Path.Combine(unknownLib, "Database", "apdb"));
      var unknownDb = Path.Combine(unknownLib, "Database", "apdb", "Library.apdb");
      using (var con = new SqliteConnection($"Data Source={unknownDb}"))
      {
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "CREATE TABLE other_table (id INTEGER PRIMARY KEY);";
        cmd.ExecuteNonQuery();
      }

      var unknownRead = reader.Read(unknownLib, CancellationToken.None);
      Require(unknownRead.Problem is not null && unknownRead.Problem.StartsWith("This Aperture library could not be read:", StringComparison.Ordinal),
          $"An unknown schema should give the standard problem prefix, got: {unknownRead.Problem}");
      Require(unknownRead.Records.Count == 0, "An unknown schema should return zero records.");
      Require(!unknownRead.Problem!.Contains(tempRoot, StringComparison.OrdinalIgnoreCase),
          $"Problem text must not leak local paths: {unknownRead.Problem}");

      // 3. Cancellation propagates immediately
      using var cts = new CancellationTokenSource();
      cts.Cancel();
      var cancelled = false;
      try
      {
        reader.Read(emptyLib, cts.Token);
      }
      catch (OperationCanceledException)
      {
        cancelled = true;
      }

      Require(cancelled, "Read must propagate CancellationToken cancellation.");

      // 4. Outside matching requires at least two path segments (or exact full relative-path match below parent folder)
      Require(!CatalogueReaders.MatchesOutsidePath("Lib.aplibrary", "IMG_0001.JPG", "IMG_0001.JPG", ignoresCase: true, sameSourceFolder: false),
          "Cross-source-folder matching must reject single-segment bare filenames.");
      Require(CatalogueReaders.MatchesOutsidePath("Lib.aplibrary", "Trips/2020/IMG_0001.JPG", "2020/IMG_0001.JPG", ignoresCase: true, sameSourceFolder: false),
          "Cross-source-folder matching should accept multi-segment suffix matches.");
      Require(CatalogueReaders.MatchesOutsidePath("Lib.aplibrary", "referenced_camera.jpg", "referenced_camera.jpg", ignoresCase: true, sameSourceFolder: true),
          "Same-source-folder matching should match an exact 1-segment outside path beside the library.");
      Require(CatalogueReaders.MatchesOutsidePath("album/Lib.aplibrary", "referenced_camera.jpg", "album/referenced_camera.jpg", ignoresCase: true, sameSourceFolder: true),
          "Same-source-folder matching should match an exact 1-segment outside path below the library's parent folder.");
      Require(!CatalogueReaders.MatchesOutsidePath("Lib.aplibrary", "Users/photographer/TripA/IMG_0001.JPG", "IMG_0001.JPG", ignoresCase: true, sameSourceFolder: true),
          "Same-source-folder matching must reject a 1-segment file matching a multi-segment outside path.");
      Require(!CatalogueReaders.MatchesOutsidePath("archives/Lib.aplibrary", "Users/photographer/TripA/IMG_0001.JPG", "archives/IMG_0001.JPG", ignoresCase: true, sameSourceFolder: true),
          "Same-source-folder matching must reject a 1-segment file below the library's parent folder against a multi-segment outside path.");
      Require(CatalogueReaders.MatchesOutsidePath("archives/Lib.aplibrary", "Users/photographer/TripA/IMG_0001.JPG", "TripA/IMG_0001.JPG", ignoresCase: true, sameSourceFolder: true),
          "Same-source-folder matching should accept a 2-segment suffix match.");
      Require(!CatalogueReaders.MatchesOutsidePath("archives/Lib.aplibrary", "Users/photographer/TripA/IMG_0001.JPG", "TripB/IMG_0001.JPG", ignoresCase: true, sameSourceFolder: true),
          "Same-source-folder matching must reject a file in a different subfolder.");

      // 5. Shared folder-name helper handles root and nested catalogue paths consistently
      Require(CatalogueReaders.FolderName(Path.Combine(tempRoot, "Root.aplibrary") + Path.DirectorySeparatorChar, string.Empty) == "Root.aplibrary",
          "FolderName should strip trailing separators when the source root itself is the catalogue.");
      Require(CatalogueReaders.FolderName(tempRoot, "nested/Family.aplibrary") == "Family.aplibrary",
          "FolderName should return the bare catalogue folder name for nested paths.");

      // 6. Intermediate directory symlink escaping the catalogue root is refused when symlinks are supported
      var outsideDbDir = Path.Combine(tempRoot, "outside-db");
      Directory.CreateDirectory(Path.Combine(outsideDbDir, "apdb"));
      var outsideDbFile = Path.Combine(outsideDbDir, "apdb", "Library.apdb");
      using (var con = new SqliteConnection($"Data Source={outsideDbFile}"))
      {
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "CREATE TABLE RKAdminData (propertyArea TEXT, propertyName TEXT, propertyValue TEXT); INSERT INTO RKAdminData VALUES ('database', 'DatabaseVersion', '110');";
        cmd.ExecuteNonQuery();
      }

      var linkedLib = Path.Combine(tempRoot, "Linked.aplibrary");
      Directory.CreateDirectory(linkedLib);
      try
      {
        Directory.CreateSymbolicLink(Path.Combine(linkedLib, "Database"), outsideDbDir);
        var linkedRead = reader.Read(linkedLib, CancellationToken.None);
        Require(linkedRead.Problem is not null && linkedRead.Records.Count == 0,
            "An Aperture library whose Database folder symlinks outside the library must be rejected.");
      }
      catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
      {
        // Directory symbolic links require Developer Mode or elevation on some Windows hosts.
      }
    }
    finally
    {
      TryDeleteDirectory(tempRoot);
    }

    Console.WriteLine("  An unknown or empty Aperture library returns the problem message and zero records, and honours cancellation.");
  }

  private static async Task TheScanLeavesOutThePreviewsOfALibraryAsync(string repoRoot)
  {
    var referencedDir = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "referenced");
    var apertureArDir = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "aperture_ar");
    var catalog = MediaFormatCatalog.CreateDefault();
    var walker = new DiscoveryFileWalker(catalog);

    foreach (var includeHidden in new[] { false, true })
    {
      var options = new DiscoveryWalkOptions(IncludeHidden: includeHidden, FollowSymlinks: false);
      var walkedRef = walker.Walk(referencedDir, options).Where(e => e.File is not null).Select(e => e.File!.RelativePath).ToArray();
      Require(walkedRef.Length == 3, $"Folder look on referenced library (includeHidden={includeHidden}) should count 3 originals, got {walkedRef.Length}: {string.Join(", ", walkedRef)}");
      Require(!walkedRef.Any(p => p.Contains("/Previews/", StringComparison.OrdinalIgnoreCase) || p.Contains("/Thumbnails/", StringComparison.OrdinalIgnoreCase)),
          $"Folder look must exclude Previews and Thumbnails (includeHidden={includeHidden}): {string.Join(", ", walkedRef)}");

      var walkedAr = walker.Walk(apertureArDir, options).Where(e => e.File is not null).Select(e => e.File!.RelativePath).ToArray();
      Require(walkedAr.Length == 3, $"Folder look on aperture_ar (includeHidden={includeHidden}) should count 3 originals, got {walkedAr.Length}: {string.Join(", ", walkedAr)}");
      Require(!walkedAr.Any(p => p.Contains("/Previews/", StringComparison.OrdinalIgnoreCase) || p.Contains("/Thumbnails/", StringComparison.OrdinalIgnoreCase)),
          $"Folder look on aperture_ar must exclude Previews and Thumbnails (includeHidden={includeHidden}): {string.Join(", ", walkedAr)}");
    }

    await GoalFolder.UseAsync("catalogue-scan", async root =>
    {
      var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "ApertureScan");
      CopyDirectory(referencedDir, folder);

      // 1. Full engine import (includeHidden = false)
      var runRoot = Path.Combine(root, "hidden-off");
      Directory.CreateDirectory(runRoot);
      await using (var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(runRoot))
      {
        await ImportAsync(engine, folder);

        var paths = ReadStrings(engine, "SELECT relative_path FROM file_copies WHERE state = 'present' ORDER BY relative_path;");
        Require(paths.Count == 3, $"Scan (includeHidden=false) should import 3 originals, got {paths.Count}: {string.Join(", ", paths)}");
        Require(!paths.Any(p => p.Contains("/Previews/", StringComparison.OrdinalIgnoreCase) || p.Contains("/Thumbnails/", StringComparison.OrdinalIgnoreCase)),
            "Scan (includeHidden=false) must create no file copies under Previews or Thumbnails.");
        Require(engine.Scalar("SELECT COUNT(*) FROM catalogues WHERE kind = 'aperture';") == 1,
            "Scan (includeHidden=false) should record one Aperture row in catalogues.");
      }

      // 2. Direct LibraryScan with includeHidden = true on a fresh migrated database
      var hiddenDbPath = Path.Combine(root, "hidden-on", "library.db");
      Directory.CreateDirectory(Path.GetDirectoryName(hiddenDbPath)!);
      using (var initCon = new SqliteConnection($"Data Source={hiddenDbPath}"))
      {
        initCon.Open();
        LibraryMigrations.Apply(initCon, LibraryMigrations.All);
      }

      var sf = new SourceFolderRow("source_folder_hidden", "ApertureScan", "ApertureScan", OperatingSystem.IsWindows(), Array.Empty<string>(), null, null, "2026-01-01T00:00:00.000Z");
      var loc = new SourceFolderLocationRow(sf.Id, LibraryHost.Id, folder, null, "ntfs", "unusable", null, null);
      var decisions = new List<ScanDecision>();
      var folders = new Dictionary<string, SourceFolderRow>(StringComparer.Ordinal) { [sf.Id] = sf };
      var locations = new Dictionary<string, SourceFolderLocationRow>(StringComparer.Ordinal) { [sf.Id] = loc };
      var scan = new LibraryScan(
          () => PipelineSqlite.OpenRead(hiddenDbPath),
          new ScanScope(sf, loc, string.Empty),
          catalog,
          new DiscoveryWalkOptions(IncludeHidden: true, FollowSymlinks: false),
          folders,
          locations,
          decisions.Add,
          (_, _) => { },
          _ => null,
          new AlwaysMediaContentCheck(),
          () => false);
      scan.Run();

      var newFiles = decisions.Where(d => d.Outcome == ScanOutcome.New && d.Observation is not null).Select(d => d.Observation!.RelativePath).ToArray();
      Require(newFiles.Length == 3, $"LibraryScan (includeHidden=true) should find 3 originals, got {newFiles.Length}: {string.Join(", ", newFiles)}");
      Require(!newFiles.Any(p => p.Contains("/Previews/", StringComparison.OrdinalIgnoreCase) || p.Contains("/Thumbnails/", StringComparison.OrdinalIgnoreCase)),
          "LibraryScan (includeHidden=true) must exclude Previews and Thumbnails.");
      Require(decisions.Count(d => d.Outcome == ScanOutcome.CatalogueFound && d.CatalogueKind == "aperture") == 1,
          "LibraryScan (includeHidden=true) should emit one CatalogueFound decision for the Aperture library.");

      return true;
    });

    Console.WriteLine("  Folder look and scan leave out Previews and Thumbnails (includeHidden off and on) and record the library in catalogues.");
  }

  private static async Task ExtractionCatalogueValuesAsync(string repoRoot)
  {
    await GoalFolder.UseAsync("catalogue-values", async root =>
    {
      var referencedSource = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "referenced");
      var withLibraryFolder = Path.Combine(EngineImportLibrary.PhotosOf(root), "WithLibrary");
      CopyDirectory(referencedSource, withLibraryFolder);
      var picturesDir = Path.Combine(withLibraryFolder, "Pictures");
      Directory.CreateDirectory(picturesDir);
      File.Move(Path.Combine(withLibraryFolder, "referenced_camera.jpg"), Path.Combine(picturesDir, "referenced_camera.jpg"));
      File.Copy(CompanionCorpus.JpegA(repoRoot), Path.Combine(withLibraryFolder, "000000540502.jpg"));

      // Baseline folder: the exact same original image files without the Aperture library.
      var baselineFolder = Path.Combine(EngineImportLibrary.PhotosOf(root), "Baseline");
      Directory.CreateDirectory(baselineFolder);
      File.Copy(Path.Combine(withLibraryFolder, "Referenced.aplibrary", "Masters", "2020", "01", "01", "imp", "inside_camera.jpg"), Path.Combine(baselineFolder, "inside_camera.jpg"));
      File.Copy(Path.Combine(picturesDir, "referenced_camera.jpg"), Path.Combine(baselineFolder, "referenced_camera.jpg"));

      // Baseline import without the Aperture library.
      var baselineRoot = Path.Combine(root, "baseline-engine");
      Directory.CreateDirectory(baselineRoot);
      string baselineInsideCapturedAt;
      string baselineRefCapturedAt;
      await using (var baselineEngine = await ImportWithoutModelsTests.StartWithoutModelsAsync(baselineRoot))
      {
        await ImportAsync(baselineEngine, baselineFolder);
        baselineInsideCapturedAt = baselineEngine.Text("SELECT m.captured_at FROM minnex_items AS m JOIN file_copies AS c ON c.minnex_item_id = m.id WHERE c.relative_path = 'inside_camera.jpg';")!;
        baselineRefCapturedAt = baselineEngine.Text("SELECT m.captured_at FROM minnex_items AS m JOIN file_copies AS c ON c.minnex_item_id = m.id WHERE c.relative_path = 'referenced_camera.jpg';")!;
      }

      var beforeListing = SnapshotFolder(withLibraryFolder);
      var mainRoot = Path.Combine(root, "main-engine");
      Directory.CreateDirectory(mainRoot);
      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(mainRoot);
      await ImportAsync(engine, withLibraryFolder);
      var afterListing = SnapshotFolder(withLibraryFolder);
      Require(beforeListing.SequenceEqual(afterListing), "Import must not write, change, or remove any file in the source folder.");

      var insideCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%inside_camera.jpg';")!;
      var refCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = 'Pictures/referenced_camera.jpg';")!;
      var pic1CopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%pic1.png';")!;
      var jpegCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = '000000540502.jpg';")!;

      // 1 & 2. Inside-library original + referenced outside original both list aperture_library candidates beside embedded values,
      // and conflicting captured_at keeps the baseline resolved value (never outranks embedded EXIF).
      foreach (var (label, copyId, expectedBaselineTime, expectedTitle, expectedKeyword) in new[]
      {
        ("inside", insideCopyId, baselineInsideCapturedAt, "Inside Camera Shot", "Fjord"),
        ("referenced", refCopyId, baselineRefCapturedAt, "Referenced Camera Shot", "Harbor"),
      })
      {
        var record = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(copyId)}/metadata-record");
        var timestampField = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(copyId)}/metadata-record/fields/timestamp");
        var timestampValues = timestampField["values"]!.AsArray();
        var libDateCandidate = timestampValues.FirstOrDefault(c => c!["sourceCategory"]?.GetValue<string>() == "aperture_library");
        Require(libDateCandidate is not null, $"{label} photo should list an aperture_library timestamp candidate: {timestampField.ToJsonString()}");
        Require(libDateCandidate!["sourceFile"]?.GetValue<string>() == "Referenced.aplibrary", $"{label} sourceFile must be the library folder name only.");
        Require(timestampValues.Any(c => c!["sourceCategory"]?.GetValue<string>() == "exif"), $"{label} photo should keep its embedded exif timestamp candidate beside the library candidate.");

        var resolution = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(copyId)}/resolution");
        var resolvedValues = resolution["resolution"]!["values"]!;
        var resolvedTime = resolvedValues["capturedAt"]?.GetValue<string>();
        Require(resolvedTime == expectedBaselineTime, $"{label} conflicting library date must not outrank embedded EXIF: expected {expectedBaselineTime}, got {resolvedTime}.");

        // 3. Library-only fields (title, keywords, description, latitude) resolve to the library value with rule aperture_library *.
        Require(resolvedValues["title"]?.GetValue<string>() == expectedTitle, $"{label} library-only title should resolve to '{expectedTitle}', got: {resolvedValues.ToJsonString()}");
        var titleProvenance = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(copyId)}/resolution/provenance/title");
        var prov = titleProvenance["provenance"]!;
        Require(prov["selectedValue"]?.GetValue<string>() == expectedTitle, $"{label} provenance selectedValue should be '{expectedTitle}': {titleProvenance.ToJsonString()}");
        Require(prov["sourceCategory"]?.GetValue<string>() == "aperture_library", $"{label} provenance sourceCategory should be 'aperture_library': {titleProvenance.ToJsonString()}");
        Require(prov["sourceFile"]?.GetValue<string>() == "Referenced.aplibrary", $"{label} provenance sourceFile should be 'Referenced.aplibrary': {titleProvenance.ToJsonString()}");
        var selectedBy = prov["selectedBy"]?.GetValue<string>() ?? string.Empty;
        Require(selectedBy.Contains("aperture_library", StringComparison.Ordinal) && selectedBy.Contains("*", StringComparison.Ordinal),
            $"{label} title provenance should name rule aperture_library *, got '{selectedBy}' in {titleProvenance.ToJsonString()}");

        Require(resolvedValues["keywords"]!.ToJsonString().Contains(expectedKeyword, StringComparison.Ordinal), $"{label} keywords should include '{expectedKeyword}': {resolvedValues.ToJsonString()}");
        Require(resolvedValues["description"]?.GetValue<string>()?.Contains("Caption", StringComparison.Ordinal) == true, $"{label} description from Properties.apdb should resolve: {resolvedValues.ToJsonString()}");
        Require(resolvedValues["latitude"] is not null, $"{label} library-only latitude should resolve: {resolvedValues.ToJsonString()}");

        Require(record.ToJsonString().Contains("aperture_library", StringComparison.Ordinal), $"{label} full metadata record should include aperture_library candidates.");
      }

      // pic1.png inside the library also gets its Aperture candidates.
      var pic1Record = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(pic1CopyId)}/metadata-record");
      Require(pic1Record.ToJsonString().Contains("aperture_library", StringComparison.Ordinal), "Inside pic1.png should include aperture_library candidates.");

      // 4. Corpus JPEG described by no library has zero aperture_library candidates.
      var jpegRecord = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(jpegCopyId)}/metadata-record");
      Require(!jpegRecord.ToJsonString().Contains("aperture_library", StringComparison.Ordinal), $"Corpus JPEG must have zero aperture_library candidates: {jpegRecord.ToJsonString()}");

      // 5. Stored file_evidence JSON of every library photo contains no local path.
      var evidenceDocs = ReadStrings(engine, "SELECT json(doc) FROM file_evidence;");
      Require(evidenceDocs.Count == 4, $"Expected 4 evidence documents, got {evidenceDocs.Count}.");
      var normalizedRoot = withLibraryFolder.Replace('\\', '/');
      foreach (var doc in evidenceDocs)
      {
        Require(!doc.Contains(withLibraryFolder, StringComparison.OrdinalIgnoreCase)
                && !doc.Contains(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                && !doc.Contains(root, StringComparison.OrdinalIgnoreCase),
            $"Stored evidence must never contain a local path: {doc[..Math.Min(doc.Length, 400)]}");
      }

      Console.WriteLine("  extraction_catalogue_values passed: inside and referenced originals get aperture_library candidates, conflicts preserve embedded values, library-only fields resolve, unrelated JPEG stays clean, and evidence holds no local paths.");
      return true;
    });
  }

  private static async Task AReferencedOriginalListedFirstGetsItsRecordAsync(string repoRoot)
  {
    await GoalFolder.UseAsync("catalogue-order", async root =>
    {
      var referencedSource = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "referenced");
      var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "ListedFirst");
      Directory.CreateDirectory(folder);

      // Put the referenced original at depth 1 (listed and emitted before depth 2) and the Aperture library at depth 2
      // (listed in a later depth level after the referenced original has already been emitted to Extract Metadata).
      var picturesDir = Path.Combine(folder, "Pictures");
      Directory.CreateDirectory(picturesDir);
      File.Copy(Path.Combine(referencedSource, "referenced_camera.jpg"), Path.Combine(picturesDir, "referenced_camera.jpg"));
      CopyDirectory(
          Path.Combine(referencedSource, "Referenced.aplibrary"),
          Path.Combine(folder, "archives", "libraries", "Referenced.aplibrary"));

      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
      await ImportAsync(engine, folder);

      var refCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = 'Pictures/referenced_camera.jpg';")!;
      var refRevId = engine.Text("SELECT active_revision_id FROM file_copies WHERE id = $id;", ("$id", refCopyId))!;
      var evidenceJson = engine.Text("SELECT json(doc) FROM file_evidence WHERE revision_id = $rev;", ("$rev", refRevId))!;
      var doc = MetadataEvidenceBuilder.Parse(evidenceJson);
      Require(doc.Catalogues.Any(c => c.Kind == "aperture" && c.Status == "read" && c.Name == "Referenced.aplibrary"),
          $"Referenced original listed before the library must end the job with the catalogue record in evidence: {evidenceJson}");

      var resolution = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(refCopyId)}/resolution");
      Require(resolution["resolution"]!["values"]!["title"]?.GetValue<string>() == "Referenced Camera Shot",
          $"Referenced original listed first should resolve library title after catch-up: {resolution.ToJsonString()}");

      Console.WriteLine("  AReferencedOriginalListedFirstGetsItsRecord passed: catch-up attaches catalogue evidence and resolves library values.");
      return true;
    });
  }

  private static async Task AnUnreadableLibraryGivesANoteAsync(string repoRoot)
  {
    await GoalFolder.UseAsync("catalogue-unreadable", async root =>
    {
      var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "Unreadable");
      var brokenLib = Path.Combine(folder, "Broken.aplibrary");
      Directory.CreateDirectory(Path.Combine(brokenLib, "Database", "apdb"));
      File.WriteAllBytes(Path.Combine(brokenLib, "Database", "apdb", "Library.apdb"), Array.Empty<byte>());
      Directory.CreateDirectory(Path.Combine(brokenLib, "Masters"));
      File.Copy(CompanionCorpus.JpegA(repoRoot), Path.Combine(brokenLib, "Masters", "000000540502.jpg"));

      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
      await ImportAsync(engine, folder);

      var copyId = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%000000540502.jpg';");
      Require(!string.IsNullOrEmpty(copyId), "The JPEG inside an unreadable Aperture library should still be imported.");
      var revId = engine.Text("SELECT active_revision_id FROM file_copies WHERE id = $id;", ("$id", copyId!))!;
      var evidenceJson = engine.Text("SELECT json(doc) FROM file_evidence WHERE revision_id = $rev;", ("$rev", revId))!;
      var doc = MetadataEvidenceBuilder.Parse(evidenceJson);

      Require(doc.Catalogues.Any(c => c.Kind == "aperture" && c.Status == "warning" && c.Name == "Broken.aplibrary" && c.RecordId is null && c.Values is null),
          $"Evidence should include a warning catalogue record with null record id and values: {evidenceJson}");
      Require(doc.Notes.Any(n => n.Type == "catalogue_unreadable" && n.Severity == "warning" && n.File == "Broken.aplibrary"),
          $"Evidence should include a catalogue_unreadable warning note: {evidenceJson}");
      Require(!evidenceJson.Contains(folder, StringComparison.OrdinalIgnoreCase) && !evidenceJson.Contains(folder.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase),
          $"Unreadable library evidence must not leak local paths: {evidenceJson}");

      var metadataRecord = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(copyId!)}/metadata-record");
      var fields = metadataRecord["metadataRecord"]!["fields"]!.AsArray();
      Require(!fields.Any(f => f!["sourceCategory"]?.GetValue<string>() == "aperture_library"),
          $"An unreadable library must produce zero aperture_library candidates: {fields.ToJsonString()}");
      var warnings = metadataRecord["metadataRecord"]!["warnings"]!.AsArray();
      Require(warnings.Any(w => w!["warningType"]?.GetValue<string>() == "catalogue_unreadable"),
          $"An unreadable library should expose the catalogue_unreadable warning in metadataRecord.warnings: {warnings.ToJsonString()}");

      Console.WriteLine("  AnUnreadableLibraryGivesANote passed: photo imports normally with catalogue_unreadable note and zero library candidates.");
      return true;
    });
  }

  private static void CatalogueStampsOfAMissingRecordFile()
  {
    var reader = new ApertureLibraryReader();
    var tempRoot = CreateTempDirectory("aperture-stamps");
    try
    {
      var libPath = Path.Combine(tempRoot, "Partial.aplibrary");
      var dbPath = Path.Combine(libPath, "Database", "apdb", "Library.apdb");
      Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
      File.WriteAllBytes(dbPath, [1, 2, 3, 4, 5]);
      var dbInfo = new FileInfo(dbPath);
      var expectedPresent = $"{reader.RecordFiles[0]}={dbInfo.Length}:{FileTimes.ToTicks(dbInfo.LastWriteTimeUtc)}";
      var expected = string.Join(';', new[] { expectedPresent }.Concat(reader.RecordFiles.Skip(1).Select(file => $"{file}=missing")));

      var actual = CatalogueStamps.Of(reader, libPath);
      Require(actual == expected, $"Expected stamp '{expected}', got '{actual}'.");

      // Record-file path matching: positive cases (nested, case-insensitive, root-as-catalogue) and negative boundary cases.
      Require(CatalogueReaders.IsRecordFile("Family.aplibrary/Database/apdb/Library.apdb"), "Nested Aperture Library.apdb should match IsRecordFile.");
      Require(CatalogueReaders.IsRecordFile("2024/Family.aplibrary/database/properties.apdb"), "Deep case-folded Aperture Properties.apdb should match IsRecordFile.");
      Require(CatalogueReaders.IsRecordFile("Database/apdb/Library.apdb", rootFolderName: "Family.aplibrary"), "Root-as-catalogue record file should match IsRecordFile.");
      Require(!CatalogueReaders.IsRecordFile("Database/apdb/Library.apdb"), "Record path outside any catalogue folder must not match IsRecordFile.");
      Require(!CatalogueReaders.IsRecordFile("Family.aplibrary/Database/apdb/Library.apdb-wal"), "WAL file is not a catalogue record file.");
      Require(!CatalogueReaders.IsRecordFile("Family.aplibrary/Previews/x.jpg"), "Preview file is not a catalogue record file.");
      Require(!CatalogueReaders.IsRecordFile("../Family.aplibrary/Database/apdb/Library.apdb"), "Parent traversal must be rejected by IsRecordFile.");
      Require(!CatalogueReaders.IsRecordFile("/Family.aplibrary/Database/apdb/Library.apdb"), "Leading slash rooted path must be rejected by IsRecordFile.");
      Require(!CatalogueReaders.IsRecordFile("C:/Family.aplibrary/Database/apdb/Library.apdb"), "Drive-letter path must be rejected by IsRecordFile.");

      // Symlink escape negative check: a symlinked Database directory outside the library must stamp as missing.
      var outsideDb = Path.Combine(tempRoot, "outside-db");
      Directory.CreateDirectory(Path.Combine(outsideDb, "apdb"));
      File.WriteAllBytes(Path.Combine(outsideDb, "apdb", "Library.apdb"), [9, 8, 7]);
      var linkedLib = Path.Combine(tempRoot, "Escaped.aplibrary");
      Directory.CreateDirectory(linkedLib);
      try
      {
        Directory.CreateSymbolicLink(Path.Combine(linkedLib, "Database"), outsideDb);
        var linkedStamp = CatalogueStamps.Of(reader, linkedLib);
        var allMissing = string.Join(';', reader.RecordFiles.Select(file => $"{file}=missing"));
        Require(linkedStamp == allMissing, $"Symlink escaping the catalogue root must stamp every record file as missing; got '{linkedStamp}'.");
      }
      catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
      {
        // Directory symbolic links require Developer Mode or elevation on some Windows hosts.
      }
    }
    finally
    {
      TryDeleteDirectory(tempRoot);
    }

    Console.WriteLine("  CatalogueStampsOfAMissingRecordFile passed: missing files stamp as missing and IsRecordFile enforces path boundaries.");
  }

  private static async Task AnUnchangedLibraryIsNotReadAgainAsync(string repoRoot)
  {
    await GoalFolder.UseAsync("catalogue-unchanged", async root =>
    {
      var miniSource = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "openlens", "Mini.aplibrary");
      var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "Unchanged");
      CopyDirectory(miniSource, Path.Combine(folder, "Mini.aplibrary"));
      File.Copy(CompanionCorpus.JpegA(repoRoot), Path.Combine(folder, "000000540502.jpg"));

      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
      await ImportMetadataAsync(engine, folder);

      var evidenceAfterFirst = ReadEvidenceRows(engine);
      Require(evidenceAfterFirst.Count == 3, $"Expected 3 evidence rows after first import, got {evidenceAfterFirst.Count}.");

      var secondJobId = await ImportMetadataAsync(engine, folder);
      var unfinishedCount = engine.Scalar("SELECT COUNT(*) FROM discovered_files WHERE job_id = $job AND outcome = 'unfinished';", ("$job", secondJobId));
      var discoveredCount = engine.Scalar("SELECT COUNT(*) FROM discovered_files WHERE job_id = $job;", ("$job", secondJobId));
      Require(unfinishedCount == 0 && discoveredCount == 0, $"An unchanged library scan must read no photo again; got unfinished={unfinishedCount}, total={discoveredCount}.");

      var evidenceAfterSecond = ReadEvidenceRows(engine);
      Require(evidenceAfterSecond.SequenceEqual(evidenceAfterFirst, StringComparer.Ordinal), "An unchanged scan must keep every file_evidence row identical.");

      Console.WriteLine("  AnUnchangedLibraryIsNotReadAgain passed: second unchanged import emits zero unfinished files and preserves all file_evidence rows.");
      return true;
    });
  }

  private static async Task AChangedLibraryIsReadAgainAsync(string repoRoot)
  {
    await GoalFolder.UseAsync("catalogue-changed", async root =>
    {
      var miniSource = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "openlens", "Mini.aplibrary");
      var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "Changed");
      var copiedLib = Path.Combine(folder, "Mini.aplibrary");
      CopyDirectory(miniSource, copiedLib);
      File.Copy(CompanionCorpus.JpegA(repoRoot), Path.Combine(folder, "000000540502.jpg"));

      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
      await ImportMetadataAsync(engine, folder);

      var pic1CopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%pic1.png';")!;
      var pic2CopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%pic2.png';")!;
      var jpegCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = '000000540502.jpg';")!;

      var dbPath = Path.Combine(copiedLib, "Database", "apdb", "Library.apdb");
      UpdateLibraryDatabase(dbPath, "UPDATE RKVersion SET name = 'Updated Pic One' WHERE modelId = 100;");
      AdvanceWriteTime(dbPath, TimeSpan.FromMinutes(1));

      var secondJobId = await ImportMetadataAsync(engine, folder);
      var outcomes = ReadDiscoveredOutcomes(engine, secondJobId);
      Require(outcomes.GetValueOrDefault(pic1CopyId) == "unfinished", $"Changed library should mark pic1.png unfinished; got {outcomes.GetValueOrDefault(pic1CopyId)}.");
      Require(outcomes.GetValueOrDefault(pic2CopyId) == "unfinished", $"Changed library should mark pic2.png unfinished; got {outcomes.GetValueOrDefault(pic2CopyId)}.");
      Require(!outcomes.ContainsKey(jpegCopyId), $"Outside JPEG must not be read again when a library changes; got {outcomes.GetValueOrDefault(jpegCopyId)}.");

      var pic1Record = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(pic1CopyId)}/metadata-record");
      var fields = pic1Record["metadataRecord"]!["fields"]!.AsArray();
      var updatedTitle = fields.FirstOrDefault(field =>
          field!["normalizedName"]?.GetValue<string>() == "title"
          && field["sourceCategory"]?.GetValue<string>() == "aperture_library"
          && field["normalizedValue"]?.GetValue<string>() == "Updated Pic One");
      Require(updatedTitle is not null, $"Changed photo metadata record should list 'Updated Pic One' with sourceCategory 'aperture_library': {fields.ToJsonString()}");

      Console.WriteLine("  AChangedLibraryIsReadAgain passed: every inside-library photo re-runs, outside JPEG is untouched, and updated aperture_library value appears.");
      return true;
    });
  }

  private static async Task AReferencedOriginalIsReadAgainWhenItsLibraryChangesAsync(string repoRoot)
  {
    await GoalFolder.UseAsync("catalogue-referenced-changed", async root =>
    {
      var referencedSource = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "referenced");
      var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "ReferencedChanged");
      CopyDirectory(referencedSource, folder);
      var picturesDir = Path.Combine(folder, "Pictures");
      Directory.CreateDirectory(picturesDir);
      File.Move(Path.Combine(folder, "referenced_camera.jpg"), Path.Combine(picturesDir, "referenced_camera.jpg"));
      File.Copy(CompanionCorpus.JpegA(repoRoot), Path.Combine(folder, "000000540502.jpg"));

      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
      await ImportMetadataAsync(engine, folder);

      var insideCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%inside_camera.jpg';")!;
      var pic1CopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%pic1.png';")!;
      var refCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = 'Pictures/referenced_camera.jpg';")!;
      var jpegCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = '000000540502.jpg';")!;

      var dbPath = Path.Combine(folder, "Referenced.aplibrary", "Database", "apdb", "Library.apdb");
      UpdateLibraryDatabase(dbPath, "UPDATE RKVersion SET name = 'Updated Harbor View' WHERE modelId = 102;");
      AdvanceWriteTime(dbPath, TimeSpan.FromMinutes(1));

      var secondJobId = await ImportMetadataAsync(engine, folder);
      var outcomes = ReadDiscoveredOutcomes(engine, secondJobId);
      Require(outcomes.GetValueOrDefault(insideCopyId) == "unfinished", $"Inside photo should be unfinished after library update; got {outcomes.GetValueOrDefault(insideCopyId)}.");
      Require(outcomes.GetValueOrDefault(pic1CopyId) == "unfinished", $"Inside pic1.png should be unfinished after library update; got {outcomes.GetValueOrDefault(pic1CopyId)}.");
      Require(outcomes.GetValueOrDefault(refCopyId) == "unfinished", $"Referenced outside photo should be unfinished after library update; got {outcomes.GetValueOrDefault(refCopyId)}.");
      Require(!outcomes.ContainsKey(jpegCopyId), $"Unrelated outside JPEG must not be read again; got {outcomes.GetValueOrDefault(jpegCopyId)}.");

      var refRecord = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(refCopyId)}/metadata-record");
      var fields = refRecord["metadataRecord"]!["fields"]!.AsArray();
      Require(fields.Any(field =>
          field!["normalizedName"]?.GetValue<string>() == "title"
          && field["sourceCategory"]?.GetValue<string>() == "aperture_library"
          && field["normalizedValue"]?.GetValue<string>() == "Updated Harbor View"),
          $"Referenced photo metadata record should list updated title under 'aperture_library': {fields.ToJsonString()}");

      var refResolution = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(refCopyId)}/resolution");
      Require(refResolution["resolution"]!["values"]!["title"]?.GetValue<string>() == "Updated Harbor View",
          $"Referenced photo resolution should update to 'Updated Harbor View': {refResolution.ToJsonString()}");

      var thirdJobId = await ImportMetadataAsync(engine, folder);
      var thirdDiscovered = engine.Scalar("SELECT COUNT(*) FROM discovered_files WHERE job_id = $job;", ("$job", thirdJobId));
      Require(thirdDiscovered == 0, $"Third unchanged scan must read zero files again; got {thirdDiscovered}.");

      Console.WriteLine("  AReferencedOriginalIsReadAgainWhenItsLibraryChanges passed: referenced outside original re-extracts on library change while unrelated JPEG stays untouched.");
      return true;
    });
  }

  private static async Task ALibraryWithOnlyANewTimeIsReadAgainAsync(string repoRoot)
  {
    await GoalFolder.UseAsync("catalogue-mtime-only", async root =>
    {
      var miniSource = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "openlens", "Mini.aplibrary");
      var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "MtimeOnly");
      var copiedLib = Path.Combine(folder, "Mini.aplibrary");
      CopyDirectory(miniSource, copiedLib);
      File.Copy(CompanionCorpus.JpegA(repoRoot), Path.Combine(folder, "000000540502.jpg"));

      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
      await ImportMetadataAsync(engine, folder);

      var pic1CopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%pic1.png';")!;
      var pic2CopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%pic2.png';")!;
      var jpegCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = '000000540502.jpg';")!;
      var pic1Before = await ApertureCandidatesSnapshotAsync(engine, pic1CopyId);
      var pic2Before = await ApertureCandidatesSnapshotAsync(engine, pic2CopyId);
      Require(pic1Before.Count > 0 && pic2Before.Count > 0, "Inside-library photos should have aperture_library candidates after first import.");

      var dbPath = Path.Combine(copiedLib, "Database", "apdb", "Library.apdb");
      AdvanceWriteTime(dbPath, TimeSpan.FromMinutes(1));

      var secondJobId = await ImportMetadataAsync(engine, folder);
      var outcomes = ReadDiscoveredOutcomes(engine, secondJobId);
      Require(outcomes.GetValueOrDefault(pic1CopyId) == "unfinished", $"pic1.png should run again when record-file write time advances; got {outcomes.GetValueOrDefault(pic1CopyId)}.");
      Require(outcomes.GetValueOrDefault(pic2CopyId) == "unfinished", $"pic2.png should run again when record-file write time advances; got {outcomes.GetValueOrDefault(pic2CopyId)}.");
      Require(!outcomes.ContainsKey(jpegCopyId), $"Outside JPEG must not run again; got {outcomes.GetValueOrDefault(jpegCopyId)}.");

      var pic1After = await ApertureCandidatesSnapshotAsync(engine, pic1CopyId);
      var pic2After = await ApertureCandidatesSnapshotAsync(engine, pic2CopyId);
      Require(pic1After.SequenceEqual(pic1Before, StringComparer.Ordinal), "pic1.png aperture_library candidates should stay identical after mtime-only change.");
      Require(pic2After.SequenceEqual(pic2Before, StringComparer.Ordinal), "pic2.png aperture_library candidates should stay identical after mtime-only change.");

      Console.WriteLine("  ALibraryWithOnlyANewTimeIsReadAgain passed: mtime-only change re-runs inside-library photos with identical aperture_library candidates.");
      return true;
    });
  }

  private static async Task AnUnreadableLibraryIsReadAgainWhenItChangesAsync(string repoRoot)
  {
    await GoalFolder.UseAsync("catalogue-unreadable-recovery", async root =>
    {
      var miniDbSource = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "openlens", "Mini.aplibrary", "Database", "apdb", "Library.apdb");
      var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "UnreadableRecovery");
      var brokenLib = Path.Combine(folder, "Broken.aplibrary");
      var dbPath = Path.Combine(brokenLib, "Database", "apdb", "Library.apdb");
      Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
      File.WriteAllBytes(dbPath, Array.Empty<byte>());
      Directory.CreateDirectory(Path.Combine(brokenLib, "Masters"));
      File.Copy(CompanionCorpus.JpegA(repoRoot), Path.Combine(brokenLib, "Masters", "000000540502.jpg"));

      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
      await ImportMetadataAsync(engine, folder);

      var copyId = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%000000540502.jpg';")!;
      var firstRecord = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(copyId)}/metadata-record");
      Require(firstRecord["metadataRecord"]!["warnings"]!.AsArray().Any(w => w!["warningType"]?.GetValue<string>() == "catalogue_unreadable"),
          "First import of an empty database must record catalogue_unreadable.");

      // Second import with unchanged unreadable library must not read the JPEG again.
      var secondJobId = await ImportMetadataAsync(engine, folder);
      var secondDiscovered = engine.Scalar("SELECT COUNT(*) FROM discovered_files WHERE job_id = $job;", ("$job", secondJobId));
      Require(secondDiscovered == 0, $"Unchanged unreadable library must not re-read the photo; got {secondDiscovered} discovered files.");

      // Replace the empty database with a valid Aperture database and advance write time.
      File.Copy(miniDbSource, dbPath, overwrite: true);
      AdvanceWriteTime(dbPath, TimeSpan.FromMinutes(1));

      var thirdJobId = await ImportMetadataAsync(engine, folder);
      var thirdOutcomes = ReadDiscoveredOutcomes(engine, thirdJobId);
      Require(thirdOutcomes.GetValueOrDefault(copyId) == "unfinished", $"Photo inside repaired library must be read again (unfinished); got {thirdOutcomes.GetValueOrDefault(copyId)}.");

      var thirdRecord = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(copyId)}/metadata-record");
      Require(!thirdRecord["metadataRecord"]!["warnings"]!.AsArray().Any(w => w!["warningType"]?.GetValue<string>() == "catalogue_unreadable"),
          $"Repaired library should clear catalogue_unreadable warning: {thirdRecord.ToJsonString()}");

      Console.WriteLine("  AnUnreadableLibraryIsReadAgainWhenItChanges passed: unchanged broken library skips re-read and repaired database triggers re-read.");
      return true;
    });
  }

  private static void CatalogueRecordCacheIsolatesCancellationAndEvictsFaults()
  {
    var tempRoot = CreateTempDirectory("catalogue-cache");
    try
    {
      var libPath = Path.Combine(tempRoot, "Concurrent.aplibrary");
      Directory.CreateDirectory(libPath);

      using var entered = new ManualResetEventSlim(false);
      using var release = new ManualResetEventSlim(false);
      var readCalls = 0;
      var stampChecks = 0;
      using var sampleValuesDoc = JsonDocument.Parse("""{"name":"Shared Shot"}""");
      var sampleValues = sampleValuesDoc.RootElement.Clone();

      var blockingReader = new StubCatalogueReader(
          onRecordFiles: () => Interlocked.Increment(ref stampChecks),
          onRead: (_, _) =>
          {
            Interlocked.Increment(ref readCalls);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return new CatalogueRead(null, new[]
            {
              new CatalogueRecord("v-1", "Masters/2020/shot.jpg", null, sampleValues),
            });
          });

      var cache = new CatalogueRecordCache();
      using var callerACts = new CancellationTokenSource();
      var taskA = Task.Run(() => cache.Read(blockingReader, libPath, callerACts.Token));
      Require(entered.Wait(TimeSpan.FromSeconds(5)), "Caller A should enter the shared catalogue read.");

      var taskB = Task.Run(() => cache.Read(blockingReader, libPath, CancellationToken.None));
      Thread.Sleep(50);

      callerACts.Cancel();
      var callerACancelled = false;
      try
      {
        taskA.GetAwaiter().GetResult();
      }
      catch (OperationCanceledException)
      {
        callerACancelled = true;
      }

      Require(callerACancelled, "Cancelling Caller A must throw OperationCanceledException to Caller A.");

      release.Set();
      var resultB = taskB.GetAwaiter().GetResult();
      Require(resultB.Problem is null && resultB.Records.Count == 1, "Caller B must complete cleanly with the shared indexed read after Caller A cancels.");
      Require(Volatile.Read(ref readCalls) == 1, $"Shared read must invoke the reader exactly once across concurrent callers; got {readCalls}.");

      // Batch cache avoids repeated CatalogueStamps.Of calls within one batch.
      var stampsBeforeBatch = Volatile.Read(ref stampChecks);
      var batchCache = new Dictionary<string, IndexedCatalogueRead>(HostPaths.Comparer);
      for (var i = 0; i < 8; i++)
      {
        var hit = cache.Read(blockingReader, libPath, CancellationToken.None, batchCache);
        Require(hit.Records.Count == 1, "Batch-cached catalogue read should return the indexed read.");
      }

      var stampsInBatch = Volatile.Read(ref stampChecks) - stampsBeforeBatch;
      Require(stampsInBatch == 1, $"Batch cache should check the filesystem stamp at most once per batch; got {stampsInBatch}.");

      // A fresh batch re-checks the stamp once.
      var freshBatch = new Dictionary<string, IndexedCatalogueRead>(HostPaths.Comparer);
      _ = cache.Read(blockingReader, libPath, CancellationToken.None, freshBatch);
      Require(Volatile.Read(ref stampChecks) - stampsBeforeBatch == 2, "A fresh batch should re-check the catalogue stamp once.");

      // A lone waiter cancelling propagates cancellation to the shared read and evicts the entry.
      using var soloEntered = new ManualResetEventSlim(false);
      using var soloCancelled = new ManualResetEventSlim(false);
      var soloAttempts = 0;
      var soloReader = new StubCatalogueReader(
          onRecordFiles: () => { },
          onRead: (_, token) =>
          {
            if (Interlocked.Increment(ref soloAttempts) == 1)
            {
              soloEntered.Set();
              try
              {
                Task.Delay(TimeSpan.FromSeconds(10), token).GetAwaiter().GetResult();
              }
              catch (OperationCanceledException)
              {
                soloCancelled.Set();
                throw;
              }
            }

            return new CatalogueRead(null, new[] { new CatalogueRecord("v-solo", "Masters/solo.jpg", null, sampleValues) });
          });

      var soloPath = Path.Combine(tempRoot, "Solo.aplibrary");
      Directory.CreateDirectory(soloPath);
      using var soloCts = new CancellationTokenSource();
      var soloTask = Task.Run(() => cache.Read(soloReader, soloPath, soloCts.Token));
      Require(soloEntered.Wait(TimeSpan.FromSeconds(5)), "Solo waiter should enter the shared read.");
      soloCts.Cancel();
      var soloThrew = false;
      try
      {
        soloTask.GetAwaiter().GetResult();
      }
      catch (OperationCanceledException)
      {
        soloThrew = true;
      }

      Require(soloThrew, "Cancelling the lone waiter must throw OperationCanceledException.");
      Require(soloCancelled.Wait(TimeSpan.FromSeconds(5)), "Cancelling the last active waiter must cancel the underlying shared read.");
      var soloRecovered = cache.Read(soloReader, soloPath, CancellationToken.None);
      Require(soloRecovered.Problem is null && soloRecovered.Records.Count == 1 && soloAttempts == 2,
          $"Cancelled solo read must be evicted so a later caller succeeds; attempts={soloAttempts}.");

      // A faulted reader evicts its failed task so a later call recovers cleanly.
      var faultAttempts = 0;
      var flakyReader = new StubCatalogueReader(
          onRecordFiles: () => { },
          onRead: (_, _) =>
          {
            if (Interlocked.Increment(ref faultAttempts) == 1)
            {
              throw new InvalidOperationException("Simulated transient reader crash");
            }

            return new CatalogueRead(null, new[] { new CatalogueRecord("v-2", "Masters/ok.jpg", null, sampleValues) });
          });

      var flakyPath = Path.Combine(tempRoot, "Flaky.aplibrary");
      Directory.CreateDirectory(flakyPath);
      var firstFailed = false;
      try
      {
        cache.Read(flakyReader, flakyPath, CancellationToken.None);
      }
      catch (InvalidOperationException)
      {
        firstFailed = true;
      }

      Require(firstFailed, "First read against a faulting reader should surface the fault.");
      var recovered = cache.Read(flakyReader, flakyPath, CancellationToken.None);
      Require(recovered.Problem is null && recovered.Records.Count == 1 && faultAttempts == 2,
          $"Faulted task must be evicted so a subsequent read retries and succeeds; attempts={faultAttempts}.");
    }
    finally
    {
      TryDeleteDirectory(tempRoot);
    }

    Console.WriteLine("  CatalogueRecordCacheIsolatesCancellationAndEvictsFaults passed: per-caller cancellation never fails concurrent waiters, batch cache stamps once, and faults evict.");
  }

  private static void IndexedLookupAndSqlCatchUpPreFilter()
  {
    using var docA = JsonDocument.Parse("""{"name":"Alpha"}""");
    using var docB = JsonDocument.Parse("""{"name":"Beta"}""");
    using var docRef = JsonDocument.Parse("""{"name":"Ref"}""");
    var indexed = new IndexedCatalogueRead(new CatalogueRead(null, new[]
    {
      new CatalogueRecord("v1", "Masters/2020/Photo.JPG", null, docA.RootElement.Clone()),
      new CatalogueRecord("v2", "Masters/2020/Photo.JPG", null, docB.RootElement.Clone()),
      new CatalogueRecord("v3", null, "Users/photographer/TripA/IMG_0001.JPG", docRef.RootElement.Clone()),
    }));

    Require(indexed.FindInside("masters/2020/photo.jpg", ignoresCase: true).Count == 2, "Case-insensitive FindInside should return all versions in O(1).");
    Require(indexed.FindInside("masters/2020/photo.jpg", ignoresCase: false).Count == 0, "Case-sensitive FindInside must respect letter case.");
    Require(indexed.FindInside("Masters/2020/Photo.JPG", ignoresCase: false).Count == 2, "Case-sensitive FindInside should return exact-case matches.");
    Require(indexed.FindOutsideCandidates("TripA/img_0001.jpg").Count == 1, "FindOutsideCandidates should return trailing filename bucket.");
    Require(indexed.FindOutsideCandidates("TripA/OTHER.JPG").Count == 0, "FindOutsideCandidates should return empty for non-matching filenames.");

    var tempRoot = CreateTempDirectory("catalogue-sql-prefilter");
    try
    {
      var dbPath = Path.Combine(tempRoot, "library.db");
      using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
      connection.Open();
      LibraryMigrations.Apply(connection, LibraryMigrations.All);

      // Verify EXPLAIN QUERY PLAN for all three SQL catch-up shapes uses indexes and never loads json(e.doc).
      var sqlNameOnly = LibraryScanWriter.BuildCatalogueCatchUpSql(hasCandidateNames: true, includeExistingCatalogues: false);
      var sqlCataloguesOnly = LibraryScanWriter.BuildCatalogueCatchUpSql(hasCandidateNames: false, includeExistingCatalogues: true);
      var sqlBoth = LibraryScanWriter.BuildCatalogueCatchUpSql(hasCandidateNames: true, includeExistingCatalogues: true);
      foreach (var sql in new[] { sqlNameOnly, sqlCataloguesOnly, sqlBoth })
      {
        Require(!sql.Contains("json(e.doc)", StringComparison.OrdinalIgnoreCase), $"Catch-up SQL must not serialize full json(e.doc): {sql}");
      }

      var planNameOnly = ExplainQueryPlan(connection, sqlNameOnly, ("$hostId", LibraryHost.Id), ("$jobId", "job_1"), ("$candidateNames", "[\"TARGET.JPG\"]"), ("$upperNames", "[\"TARGET.JPG\"]"), ("$exactNames", "[\"target.jpg\"]"));
      Require(planNameOnly.Any(step => step.Contains("idx_file_copies_present_name", StringComparison.Ordinal)),
          $"Name-only catch-up SQL should use idx_file_copies_present_name; got: {string.Join("; ", planNameOnly)}");
      Require(!planNameOnly.Any(step => step.Contains("SCAN c", StringComparison.Ordinal) || step.Contains("SCAN file_copies", StringComparison.Ordinal)),
          $"Name-only catch-up SQL must not full-scan file_copies; got: {string.Join("; ", planNameOnly)}");

      var planCataloguesOnly = ExplainQueryPlan(connection, sqlCataloguesOnly, ("$hostId", LibraryHost.Id), ("$jobId", "job_1"));
      Require(planCataloguesOnly.Any(step => step.Contains("idx_file_evidence_catalogues", StringComparison.Ordinal)),
          $"Catalogue-only catch-up SQL should use idx_file_evidence_catalogues; got: {string.Join("; ", planCataloguesOnly)}");

      var planBoth = ExplainQueryPlan(connection, sqlBoth, ("$hostId", LibraryHost.Id), ("$jobId", "job_1"), ("$candidateNames", "[\"TARGET.JPG\"]"), ("$upperNames", "[\"TARGET.JPG\"]"), ("$exactNames", "[\"target.jpg\"]"));
      Require(planBoth.Any(step => step.Contains("idx_file_copies_present_name", StringComparison.Ordinal))
              && planBoth.Any(step => step.Contains("idx_file_evidence_catalogues", StringComparison.Ordinal)),
          $"Combined catch-up SQL should use both idx_file_copies_present_name and idx_file_evidence_catalogues; got: {string.Join("; ", planBoth)}");

      // Seed 100 unrelated file copies plus 1 matching referenced original and confirm EmitCatalogueCatchUp returns only the match.
      using var tx = connection.BeginTransaction();
      using var cmd = connection.CreateCommand();
      cmd.Transaction = tx;
      const string now = "2026-01-01T00:00:00.000Z";
      cmd.CommandText = """
          INSERT INTO source_folders (id, name, root_name, ignores_case, parent_folder_names, created_at)
          VALUES ('sf_1', 'Photos', 'Photos', 1, '[]', $now);
          INSERT INTO source_folder_locations (source_folder_id, host_id, root_path, file_system, id_reliability)
          VALUES ('sf_1', $hostId, $rootPath, 'ntfs', 'unusable');
          INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config, job_params, created_at)
          VALUES ('job_1', 'import', 'Test', 'running', '["discovery"]', '[]', '{}', 'standard', '{}', '{}', $now);
          INSERT INTO job_source_folders (id, job_id, position, source_folder_id, relative_root, selected_path, scan_state, created_at)
          VALUES ('jsf_1', 'job_1', 0, 'sf_1', '', $rootPath, 'pending', $now);
          """;
      cmd.Parameters.AddWithValue("$now", now);
      cmd.Parameters.AddWithValue("$hostId", LibraryHost.Id);
      cmd.Parameters.AddWithValue("$rootPath", tempRoot);
      cmd.ExecuteNonQuery();
      cmd.Parameters.Clear();

      for (var i = 0; i < 101; i++)
      {
        var isTarget = i == 42;
        var relPath = isTarget ? "TripA/IMG_0001.JPG" : $"Unrelated/photo_{i:D3}.jpg";
        var (folderKey, nameKey) = PathKeys.Keys(relPath, ignoresCase: true);
        var itemId = $"minnex_item_{i:D4}";
        var copyId = $"file_copy_{i:D4}";
        var revId = $"rev_{i:D4}";
        cmd.CommandText = """
            INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
            VALUES ($item, $copy, $name, $now, $now);
            INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
            VALUES ($copy, 'sf_1', $rel, $fk, $nk, 'jpg', $item, 'present', 1234, 638712864000000000, $rev, $now, $now);
            INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
            VALUES ($rev, $copy, 1, 'active', 1234, 638712864000000000, $now);
            INSERT INTO file_evidence (revision_id, schema_version, evidence_version, extraction_job_id, extracted_at, doc)
            VALUES ($rev, 3, 1, 'job_0', $now, jsonb('{"mapping":4,"tools":{},"media":{},"sidecars":[],"catalogues":[],"filesystem":{},"notes":[]}'));
            """;
        cmd.Parameters.AddWithValue("$item", itemId);
        cmd.Parameters.AddWithValue("$copy", copyId);
        cmd.Parameters.AddWithValue("$rev", revId);
        cmd.Parameters.AddWithValue("$rel", relPath);
        cmd.Parameters.AddWithValue("$fk", folderKey);
        cmd.Parameters.AddWithValue("$nk", nameKey);
        cmd.Parameters.AddWithValue("$name", Path.GetFileName(relPath));
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
        cmd.Parameters.Clear();
      }

      var context = new ScanWriteContext("job_1", "jsf_1", "sub_1", tempRoot, now);
      var targets = new[]
      {
        new LibraryScanWriter.CatalogueOutsideTarget("sf_1", "Lib.aplibrary", "Lib.aplibrary", "aperture", new[] { "Users/photographer/TripA/IMG_0001.JPG" }),
      };
      var emitted = LibraryScanWriter.EmitCatalogueCatchUp(cmd, context, targets);
      Require(emitted.Count == 1
              && emitted[0].OutputFields is not null
              && emitted[0].OutputFields![PipelineReferenceStages.RelativePathField.Value] == "TripA/IMG_0001.JPG",
          $"Catch-up should emit only the matching referenced original; got {emitted.Count}.");
      tx.Commit();
    }
    finally
    {
      TryDeleteDirectory(tempRoot);
    }

    Console.WriteLine("  IndexedLookupAndSqlCatchUpPreFilter passed: O(1) indexed lookups and indexed SQL pre-filter verified with EXPLAIN QUERY PLAN.");
  }

  private static async Task APathWithSemicolonReadsCleanlyAsync(string repoRoot)
  {
    var miniSource = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "openlens", "Mini.aplibrary");
    var reader = new ApertureLibraryReader();
    await GoalFolder.UseAsync("catalogue-semicolon", async root =>
    {
      var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "Batch;2024");
      var libPath = Path.Combine(folder, "Mini;Copy.aplibrary");
      CopyDirectory(miniSource, libPath);

      var before = SnapshotFolder(libPath);
      var read = reader.Read(libPath, CancellationToken.None);
      var after = SnapshotFolder(libPath);
      Require(read.Problem is null && read.Records.Count == 2,
          $"Reading an Aperture library with ';' in its path should succeed, got problem={read.Problem}, count={read.Records.Count}.");
      Require(before.SequenceEqual(after), "Reading a library with ';' in its path must remain strictly immutable.");

      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
      await ImportMetadataAsync(engine, folder);

      var pic1CopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%pic1.png';")!;
      var candidates = await ApertureCandidatesSnapshotAsync(engine, pic1CopyId);
      Require(candidates.Count > 0, $"Full import of a library path containing ';' should extract aperture_library candidates; got {candidates.Count}.");

      var record = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(pic1CopyId)}/metadata-record");
      Require(!record["metadataRecord"]!["warnings"]!.AsArray().Any(w => w!["warningType"]?.GetValue<string>() == "catalogue_unreadable"),
          $"A valid library path containing ';' must not record catalogue_unreadable: {record.ToJsonString()}");

      Console.WriteLine("  APathWithSemicolonReadsCleanly passed: ';' in library path opens immutably and extracts candidates cleanly.");
      return true;
    });
  }

  private static async Task ACorruptNumericColumnRecordsUnreadableWithoutFailingUnrelatedFilesAsync(string repoRoot)
  {
    var miniSource = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "openlens", "Mini.aplibrary");
    var reader = new ApertureLibraryReader();
    await GoalFolder.UseAsync("catalogue-corrupt-numeric", async root =>
    {
      // 1. Direct reader check on corrupt BLOB in double column (exifLatitude).
      var blobLib = Path.Combine(root, "CorruptDouble.aplibrary");
      CopyDirectory(miniSource, blobLib);
      UpdateLibraryDatabase(Path.Combine(blobLib, "Database", "apdb", "Library.apdb"),
          "UPDATE RKVersion SET exifLatitude = X'DEADBEEF' WHERE modelId = 100;");
      var blobRead = reader.Read(blobLib, CancellationToken.None);
      Require(blobRead.Problem is not null && blobRead.Problem.StartsWith("This Aperture library could not be read:", StringComparison.Ordinal),
          $"Corrupt blob in double column should return standard failure, got: {blobRead.Problem}");
      Require(blobRead.Records.Count == 0, "Corrupt double column must return zero records.");
      Require(!blobRead.Problem!.Contains(root, StringComparison.OrdinalIgnoreCase),
          $"Corrupt double problem must not leak local paths: {blobRead.Problem}");

      // 2. End-to-end import with corrupt text in integer column (mainRating) alongside an unrelated JPEG.
      var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "CorruptInt");
      var brokenLib = Path.Combine(folder, "CorruptRating.aplibrary");
      CopyDirectory(miniSource, brokenLib);
      UpdateLibraryDatabase(Path.Combine(brokenLib, "Database", "apdb", "Library.apdb"),
          "UPDATE RKVersion SET mainRating = 'not-a-number' WHERE modelId = 100;");
      File.Copy(CompanionCorpus.JpegA(repoRoot), Path.Combine(folder, "000000540502.jpg"));

      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
      var jobId = await ImportMetadataAsync(engine, folder);

      var failedItems = engine.Scalar("SELECT COUNT(*) FROM job_subtask_items WHERE job_id = $job AND state = 'failed';", ("$job", jobId));
      Require(failedItems == 0, $"Corrupt numeric columns must never fail any media file item; got {failedItems} failed items.");

      var insideCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path LIKE '%pic1.png';")!;
      var outsideCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = '000000540502.jpg';")!;
      foreach (var (label, copyId) in new[] { ("inside", insideCopyId), ("unrelated outside", outsideCopyId) })
      {
        var record = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(copyId)}/metadata-record");
        var warnings = record["metadataRecord"]!["warnings"]!.AsArray();
        Require(warnings.Any(w => w!["warningType"]?.GetValue<string>() == "catalogue_unreadable"),
            $"{label} photo should record catalogue_unreadable warning: {record.ToJsonString()}");
        var fields = record["metadataRecord"]!["fields"]!.AsArray();
        Require(!fields.Any(f => f!["sourceCategory"]?.GetValue<string>() == "aperture_library"),
            $"{label} photo must produce zero aperture_library candidates: {fields.ToJsonString()}");
      }

      var evidenceDocs = ReadStrings(engine, "SELECT json(doc) FROM file_evidence;");
      foreach (var doc in evidenceDocs)
      {
        Require(!doc.Contains(folder, StringComparison.OrdinalIgnoreCase)
                && !doc.Contains(folder.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase),
            $"Evidence must not leak local paths on corrupt numeric columns: {doc[..Math.Min(doc.Length, 400)]}");
      }

      Console.WriteLine("  ACorruptNumericColumnRecordsUnreadableWithoutFailingUnrelatedFiles passed: corrupt numeric columns record catalogue_unreadable and never fail unrelated media.");
      return true;
    });
  }

  private static async Task ReferencedOriginalsWithSameFileNameInDifferentSubfoldersStayDistinctAsync(string repoRoot)
  {
    var referencedSource = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "referenced");
    await GoalFolder.UseAsync("catalogue-disambiguate", async root =>
    {
      var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "Disambiguate");
      var libPath = Path.Combine(folder, "Referenced.aplibrary");
      CopyDirectory(Path.Combine(referencedSource, "Referenced.aplibrary"), libPath);

      // Configure two referenced masters named IMG_0001.JPG in different subfolders (TripA vs TripB).
      var dbPath = Path.Combine(libPath, "Database", "apdb", "Library.apdb");
      UpdateLibraryDatabase(dbPath, """
          UPDATE RKMaster
          SET name = 'TripA Shot', fileName = 'IMG_0001.JPG', imagePath = 'Users/photographer/TripA/IMG_0001.JPG', fileIsReference = 1
          WHERE uuid = 'MAST0003';
          UPDATE RKVersion
          SET name = 'Trip A Sunrise'
          WHERE modelId = 102;
          INSERT INTO RKMaster (modelId, uuid, name, fileName, imagePath, fileIsReference, fileVolumeUuid)
          VALUES (203, 'MAST0004', 'TripB Shot', 'IMG_0001.JPG', 'Users/photographer/TripB/IMG_0001.JPG', 1, 'VOL0001');
          INSERT INTO RKVersion (modelId, uuid, masterUuid, name, versionNumber, mainRating, isOriginal, showInLibrary)
          VALUES (103, 'VERS0004', 'MAST0004', 'Trip B Sunset', 1, 5, 1, 1);
          """);

      Directory.CreateDirectory(Path.Combine(folder, "TripA"));
      Directory.CreateDirectory(Path.Combine(folder, "TripB"));
      var jpegSource = Path.Combine(referencedSource, "referenced_camera.jpg");
      File.Copy(jpegSource, Path.Combine(folder, "TripA", "IMG_0001.JPG"));
      File.Copy(jpegSource, Path.Combine(folder, "TripB", "IMG_0001.JPG"));
      // Negative counterexample: a root-level IMG_0001.JPG (1 segment) must match neither multi-segment record.
      File.Copy(jpegSource, Path.Combine(folder, "IMG_0001.JPG"));

      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
      await ImportMetadataAsync(engine, folder);

      var tripACopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = 'TripA/IMG_0001.JPG';")!;
      var tripBCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = 'TripB/IMG_0001.JPG';")!;
      var rootCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = 'IMG_0001.JPG';")!;

      var tripARecord = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(tripACopyId)}/metadata-record");
      var tripATitles = tripARecord["metadataRecord"]!["fields"]!.AsArray()
          .Where(f => f!["sourceCategory"]?.GetValue<string>() == "aperture_library" && f["normalizedName"]?.GetValue<string>() == "title")
          .Select(f => f!["normalizedValue"]?.GetValue<string>())
          .ToArray();
      Require(tripATitles.SequenceEqual(new[] { "Trip A Sunrise" }),
          $"TripA/IMG_0001.JPG must receive only 'Trip A Sunrise'; got: {string.Join(", ", tripATitles)}");

      var tripBRecord = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(tripBCopyId)}/metadata-record");
      var tripBTitles = tripBRecord["metadataRecord"]!["fields"]!.AsArray()
          .Where(f => f!["sourceCategory"]?.GetValue<string>() == "aperture_library" && f["normalizedName"]?.GetValue<string>() == "title")
          .Select(f => f!["normalizedValue"]?.GetValue<string>())
          .ToArray();
      Require(tripBTitles.SequenceEqual(new[] { "Trip B Sunset" }),
          $"TripB/IMG_0001.JPG must receive only 'Trip B Sunset'; got: {string.Join(", ", tripBTitles)}");

      var rootRecord = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(rootCopyId)}/metadata-record");
      Require(!rootRecord["metadataRecord"]!["fields"]!.AsArray().Any(f => f!["sourceCategory"]?.GetValue<string>() == "aperture_library"),
          $"Root-level IMG_0001.JPG must receive zero aperture_library candidates: {rootRecord.ToJsonString()}");

      Console.WriteLine("  ReferencedOriginalsWithSameFileNameInDifferentSubfoldersStayDistinct passed: TripA and TripB stay isolated and root-level 1-segment copy matches neither.");
      return true;
    });
  }

  private static async Task AReferencedOriginalRecoversAfterExternalLibraryBecomesReadableAgainAsync(string repoRoot)
  {
    var referencedSource = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "aperture", "referenced");
    await GoalFolder.UseAsync("catalogue-offline-recovery", async root =>
    {
      var photosFolder = Path.Combine(EngineImportLibrary.PhotosOf(root), "Photos");
      var externalLibFolder = Path.Combine(EngineImportLibrary.PhotosOf(root), "ExternalLibrary");
      var picturesDir = Path.Combine(photosFolder, "Pictures");
      Directory.CreateDirectory(picturesDir);
      var refPhotoPath = Path.Combine(picturesDir, "referenced_camera.jpg");
      File.Copy(Path.Combine(referencedSource, "referenced_camera.jpg"), refPhotoPath);
      File.Copy(CompanionCorpus.JpegA(repoRoot), Path.Combine(photosFolder, "000000540502.jpg"));
      CopyDirectory(Path.Combine(referencedSource, "Referenced.aplibrary"), Path.Combine(externalLibFolder, "Referenced.aplibrary"));

      var dbPath = Path.Combine(externalLibFolder, "Referenced.aplibrary", "Database", "apdb", "Library.apdb");
      var originalDbBytes = File.ReadAllBytes(dbPath);
      var originalDbMtime = File.GetLastWriteTimeUtc(dbPath);

      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);

      // 1. Initial import of both folders: referenced original gets its Aperture record.
      await ImportMetadataAsync(engine, externalLibFolder, photosFolder);
      var refCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = 'Pictures/referenced_camera.jpg';")!;
      var initialRes = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(refCopyId)}/resolution");
      Require(initialRes["resolution"]!["values"]!["title"]?.GetValue<string>() == "Referenced Camera Shot",
          $"Initial import should resolve Aperture title; got: {initialRes.ToJsonString()}");

      // 2. Make the outside Aperture library temporarily unreadable, then trigger re-extraction of the referenced original
      //    by adding a minimal companion XMP sidecar while scanning only Photos.
      File.WriteAllBytes(dbPath, Array.Empty<byte>());
      File.WriteAllText(
          Path.Combine(picturesDir, "referenced_camera.xmp"),
          """
          <?xpacket begin="" id="W5M0MpCehiHzreSzNTczkc9d"?>
          <x:xmpmeta xmlns:x="adobe:ns:meta/">
            <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description xmlns:dc="http://purl.org/dc/elements/1.1/"/>
            </rdf:RDF>
          </x:xmpmeta>
          <?xpacket end="w"?>
          """);
      await ImportMetadataAsync(engine, photosFolder);

      var degradedRecord = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(refCopyId)}/metadata-record");
      Require(degradedRecord["metadataRecord"]!["warnings"]!.AsArray().Any(w => w!["warningType"]?.GetValue<string>() == "catalogue_unreadable"),
          $"Re-extraction while outside library is unreadable must record catalogue_unreadable: {degradedRecord.ToJsonString()}");
      Require(!degradedRecord["metadataRecord"]!["fields"]!.AsArray().Any(f => f!["sourceCategory"]?.GetValue<string>() == "aperture_library"),
          $"Re-extraction while outside library is unreadable must have zero aperture_library candidates: {degradedRecord.ToJsonString()}");

      // 3. Scanning again while the outside library is STILL unreadable must not re-extract anything.
      var stillBrokenJobId = await ImportMetadataAsync(engine, photosFolder);
      var stillBrokenDiscovered = engine.Scalar("SELECT COUNT(*) FROM discovered_files WHERE job_id = $job;", ("$job", stillBrokenJobId));
      Require(stillBrokenDiscovered == 0, $"Scanning while outside library remains unreadable must emit 0 files; got {stillBrokenDiscovered}.");

      // 4. Restore the exact original Library.apdb bytes and mtime so the catalogue's stamp is unchanged from scan 1.
      File.WriteAllBytes(dbPath, originalDbBytes);
      File.SetLastWriteTimeUtc(dbPath, originalDbMtime);

      // 5. Next scan recovers the referenced original's Aperture record and clears catalogue_unreadable.
      var recoveryJobId = await ImportMetadataAsync(engine, externalLibFolder);
      var recoveryOutcomes = ReadDiscoveredOutcomes(engine, recoveryJobId);
      Require(recoveryOutcomes.GetValueOrDefault(refCopyId) == "unfinished",
          $"Recovery scan should catch up the referenced original even with an unchanged catalogue stamp; got {recoveryOutcomes.GetValueOrDefault(refCopyId)}.");

      var recoveredRecord = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(refCopyId)}/metadata-record");
      Require(!recoveredRecord["metadataRecord"]!["warnings"]!.AsArray().Any(w => w!["warningType"]?.GetValue<string>() == "catalogue_unreadable"),
          $"Recovered referenced original must clear catalogue_unreadable: {recoveredRecord.ToJsonString()}");
      var recoveredRes = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(refCopyId)}/resolution");
      Require(recoveredRes["resolution"]!["values"]!["title"]?.GetValue<string>() == "Referenced Camera Shot",
          $"Recovered referenced original must regain its Aperture title; got: {recoveredRes.ToJsonString()}");

      // 6. Follow-up unchanged scan does zero work.
      var settledJobId = await ImportMetadataAsync(engine, externalLibFolder, photosFolder);
      var settledDiscovered = engine.Scalar("SELECT COUNT(*) FROM discovered_files WHERE job_id = $job;", ("$job", settledJobId));
      Require(settledDiscovered == 0, $"Settled scan after recovery must emit 0 files; got {settledDiscovered}.");

      Console.WriteLine("  AReferencedOriginalRecoversAfterExternalLibraryBecomesReadableAgain passed: degraded warning recorded, idle while broken, recovered with unchanged stamp, settled afterward.");
      return true;
    });
  }

  /// <summary>
  /// Runs a full sidecar import job across discovery, metadata extraction, and resolution (leaving out model-gated
  /// AI stages so unchanged files do not re-run due to missing models).
  /// </summary>
  private static Task<string> ImportMetadataAsync(EngineImportLibrary engine, string folderPath) =>
      ImportMetadataAsync(engine, new[] { folderPath });

  private static async Task<string> ImportMetadataAsync(EngineImportLibrary engine, params string[] folderPaths)
  {
    using var response = await engine.Http.PostAsJsonAsync("/api/app/jobs", new
    {
      type = "import",
      name = "Catalogue metadata import",
      stages = new[]
      {
        PipelineReferenceStages.DiscoveryStageId.Value,
        PipelineReferenceStages.MetadataExtractionStageId.Value,
        PipelineReferenceStages.ResolveMetadataStageId.Value,
      },
      gates = Array.Empty<string>(),
      profile = "standard",
      jobParams = new
      {
        sourceFolders = folderPaths,
        fileFilters = new Dictionary<string, object>(),
        scanOptions = new { followSymlinks = true, includeHidden = false },
      },
    });
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"POST /api/app/jobs failed: {(int)response.StatusCode} {body}");
    var jobId = JsonNode.Parse(body)!["jobId"]!.GetValue<string>();
    await engine.WatchAsync(jobId, TimeSpan.FromMinutes(2), TimeSpan.FromMilliseconds(200));
    return jobId;
  }

  private static List<string> ExplainQueryPlan(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
  {
    var plan = new List<string>();
    using var command = connection.CreateCommand();
    command.CommandText = "EXPLAIN QUERY PLAN " + sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      plan.Add(reader.GetString(3));
    }

    return plan;
  }

  private sealed class StubCatalogueReader : ICatalogueReader
  {
    private readonly Action onRecordFiles;
    private readonly Func<string, CancellationToken, CatalogueRead> onRead;
    private readonly IReadOnlyList<string> recordFiles = new[] { "Database/apdb/Library.apdb" };

    public StubCatalogueReader(Action onRecordFiles, Func<string, CancellationToken, CatalogueRead> onRead)
    {
      this.onRecordFiles = onRecordFiles;
      this.onRead = onRead;
    }

    public string Kind => "aperture";

    public IReadOnlyList<string> PreviewFolderNames { get; } = Array.Empty<string>();

    public IReadOnlyList<string> RecordFiles
    {
      get
      {
        onRecordFiles();
        return recordFiles;
      }
    }

    public bool IsCatalogue(string name, bool isFolder) => isFolder && name.EndsWith(".aplibrary", StringComparison.OrdinalIgnoreCase);

    public CatalogueRead Read(string catalogueAbsolutePath, CancellationToken cancellationToken) => onRead(catalogueAbsolutePath, cancellationToken);
  }

  private static List<string> ReadEvidenceRows(EngineImportLibrary engine) =>
      ReadStrings(engine, "SELECT revision_id || '|' || evidence_version || '|' || extraction_job_id || '|' || extracted_at || '|' || json(doc) FROM file_evidence ORDER BY revision_id;");

  private static Dictionary<string, string> ReadDiscoveredOutcomes(EngineImportLibrary engine, string jobId)
  {
    var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
    using var con = PipelineSqlite.OpenRead(engine.DatabasePath);
    using var cmd = con.CreateCommand();
    cmd.CommandText = "SELECT file_copy_id, outcome FROM discovered_files WHERE job_id = $job;";
    cmd.Parameters.AddWithValue("$job", jobId);
    using var reader = cmd.ExecuteReader();
    while (reader.Read())
    {
      outcomes[reader.GetString(0)] = reader.GetString(1);
    }

    return outcomes;
  }

  private static async Task<List<string>> ApertureCandidatesSnapshotAsync(EngineImportLibrary engine, string copyId)
  {
    var record = await GetAsync(engine, $"/api/app/file-copies/{Uri.EscapeDataString(copyId)}/metadata-record");
    return record["metadataRecord"]!["fields"]!.AsArray()
        .Where(field => field!["sourceCategory"]?.GetValue<string>() == "aperture_library")
        .Select(field => $"{field!["normalizedName"]?.GetValue<string>()}|{field["source"]?.GetValue<string>()}|{field["rawValue"]?.GetValue<string>()}|{field["normalizedValue"]?.GetValue<string>()}")
        .OrderBy(entry => entry, StringComparer.Ordinal)
        .ToList();
  }

  private static void UpdateLibraryDatabase(string dbPath, string sql)
  {
    var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
    using var connection = new SqliteConnection(connectionString);
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var updated = command.ExecuteNonQuery();
    Require(updated > 0, $"Expected database update to affect at least one row: {sql}");
  }

  private static void AdvanceWriteTime(string filePath, TimeSpan delta)
  {
    var nextUtc = File.GetLastWriteTimeUtc(filePath) + delta;
    File.SetLastWriteTimeUtc(filePath, nextUtc);
  }

  private static async Task ImportAsync(EngineImportLibrary engine, string folderPath)
  {
    var jobId = await engine.ImportAsync(folderPath);
    await engine.WatchAsync(jobId, TimeSpan.FromMinutes(2), TimeSpan.FromMilliseconds(200));
  }

  private sealed class AlwaysMediaContentCheck : IMediaContentCheck
  {
    public MediaContentVerdict Check(string filePath, string declaredFormat) => new(MediaContentMatch.Agrees, declaredFormat);
  }

  private static async Task<JsonNode> GetAsync(EngineImportLibrary engine, string path)
  {
    using var response = await engine.Http.GetAsync(path);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"GET {path} failed: {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text)!;
  }

  private static List<string> ReadStrings(EngineImportLibrary engine, string sql)
  {
    var list = new List<string>();
    using var con = PipelineSqlite.OpenRead(engine.DatabasePath);
    using var cmd = con.CreateCommand();
    cmd.CommandText = sql;
    using var reader = cmd.ExecuteReader();
    while (reader.Read())
    {
      if (!reader.IsDBNull(0))
      {
        list.Add(reader.GetString(0));
      }
    }

    return list;
  }

  private static (string RelativePath, long Size, long MtimeTicks)[] SnapshotFolder(string root)
  {
    var fullRoot = Path.GetFullPath(root);
    return Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories)
        .Select(file =>
        {
          var info = new FileInfo(file);
          return (Path.GetRelativePath(fullRoot, file).Replace('\\', '/'), info.Length, info.LastWriteTimeUtc.Ticks);
        })
        .OrderBy(entry => entry.Item1, StringComparer.Ordinal)
        .ToArray();
  }

  private static void CopyDirectory(string source, string destination)
  {
    Directory.CreateDirectory(destination);
    foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
    {
      Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
    }

    foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
    {
      var target = Path.Combine(destination, Path.GetRelativePath(source, file));
      File.Copy(file, target, overwrite: true);
    }
  }

  private static string CreateTempDirectory(string label)
  {
    var path = Path.Combine(Path.GetTempPath(), "minnex.photos", "catalogue-tests", $"{label}-{Guid.NewGuid():N}");
    Directory.CreateDirectory(path);
    return path;
  }

  private static void TryDeleteDirectory(string path)
  {
    try
    {
      if (Directory.Exists(path))
      {
        Directory.Delete(path, recursive: true);
      }
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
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
