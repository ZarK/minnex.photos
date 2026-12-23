using System.Diagnostics;
using System.Globalization;

/// <summary>
/// The import of a corpus with planted copies, timed by the engine itself: the sidecar built next to the tests runs with
/// the installed tools and models on a library of its own under the root, imports the root's photos/library folder
/// first and then times the import of its photos/import folder. It reports files per second, the time to the first
/// preview, the time until every photo of the import shows a preview, the time to the preview of each large file, the
/// span of each step and the time until the engine is done with the work the import asked for.
/// </summary>
internal static class ImportThroughputBenchmark
{
  /// <summary>A file this big or bigger is a large file: a long video or a big RAW.</summary>
  private const long Large = 20_000_000;

  public static async Task RunAsync(string root)
  {
    var photos = EngineImportLibrary.PhotosOf(root);
    TestFileSystem.DeleteDirectoryWithRetry(Path.Combine(root, "library"));
    await using var engine = await EngineImportLibrary.StartAsync(root);
    var clock = Stopwatch.StartNew();
    var first = await engine.ImportAsync(Path.Combine(photos, "library"));
    await engine.WatchAsync(first, TimeSpan.FromMinutes(60), TimeSpan.FromSeconds(1));
    Console.WriteLine(Invariant($"The library: {engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';")} photos, ready in {clock.Elapsed.TotalSeconds:F0} s."));

    clock.Restart();
    var job = await engine.ImportAsync(Path.Combine(photos, "import"));
    await engine.WatchAsync(job, TimeSpan.FromMinutes(90), TimeSpan.FromSeconds(1));
    var quiet = clock.Elapsed - TimeSpan.FromSeconds(3);

    var files = engine.Scalar("SELECT COUNT(*) FROM discovered_files WHERE job_id = $job;", ("$job", job));
    var bytes = engine.Scalar("SELECT COALESCE(SUM(file_size), 0) FROM discovered_files WHERE job_id = $job;", ("$job", job));
    var started = At(engine.Text("SELECT COALESCE(started_at, created_at) FROM jobs WHERE id = $job;", ("$job", job)));
    var completed = At(engine.Text("SELECT completed_at FROM jobs WHERE id = $job;", ("$job", job)));
    var firstPreview = At(engine.Text(
        "SELECT MIN(t.generated_at) FROM thumbnail_artifacts AS t JOIN discovered_files AS d ON d.revision_id = t.revision_id WHERE d.job_id = $job;",
        ("$job", job)));
    var everyPreview = At(engine.Text(
        """
        SELECT MAX(t.generated_at) FROM minnex_items AS m JOIN thumbnail_artifacts AS t ON t.revision_id = m.shown_revision_id
        WHERE m.state = 'active' AND m.id IN (SELECT c.minnex_item_id FROM discovered_files AS d JOIN file_copies AS c ON c.id = d.file_copy_id WHERE d.job_id = $job);
        """,
        ("$job", job)));
    var importPhotos = engine.Scalar(
        "SELECT COUNT(DISTINCT c.minnex_item_id) FROM discovered_files AS d JOIN file_copies AS c ON c.id = d.file_copy_id JOIN minnex_items AS m ON m.id = c.minnex_item_id WHERE d.job_id = $job AND m.state = 'active';",
        ("$job", job));
    var seconds = (completed - started).TotalSeconds;
    Console.WriteLine(Invariant(
        $"The import: {files:N0} files ({bytes / 1e9:F2} GB) of {importPhotos:N0} photos; {seconds:F1} s, {files / seconds:F1} files/s; first preview at {(firstPreview - started).TotalSeconds:F1} s, every photo shows a preview at {(everyPreview - started).TotalSeconds:F1} s; the engine was done with all its work at {quiet.TotalSeconds:F1} s."));

    var database = Path.Combine(root, "library", "minnex.sqlite");
    // The large files: from the moment the scan found each to the first preview of the photo it is or belongs to.
    var waits = Read(
        database,
        """
        SELECT d.relative_path, d.discovered_at,
               (SELECT MIN(t.generated_at) FROM file_copies AS c
                JOIN file_copies AS other ON other.minnex_item_id = c.minnex_item_id
                JOIN thumbnail_artifacts AS t ON t.revision_id = other.active_revision_id
                WHERE c.id = d.file_copy_id)
        FROM discovered_files AS d WHERE d.job_id = $job AND d.file_size >= $large ORDER BY d.relative_path;
        """,
        job,
        reader => (reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
    if (waits.Count > 0)
    {
      Console.WriteLine(Invariant($"  large files to their preview: {string.Join(", ", waits.Select(wait => $"{Path.GetFileName(wait.Item1)} {(wait.Item3 is null ? "none" : $"{(At(wait.Item3) - At(wait.Item2)).TotalSeconds:F1} s")}"))}"));
    }

    var stages = Read(
        database,
        "SELECT stage_id, started_at, completed_at, total_items, completed_items FROM job_subtasks WHERE job_id = $job ORDER BY COALESCE(started_at, '9'), stage_id;",
        job,
        reader => (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4)));
    foreach (var (stage, from, to, total, done) in stages)
    {
      Console.WriteLine(Invariant($"  {stage}: {(from is null ? "-" : $"{(At(from) - started).TotalSeconds:F1}")} to {(to is null ? "-" : $"{(At(to) - started).TotalSeconds:F1}")} s, {done}/{total} items"));
    }

    const string worked = "SELECT COUNT(*) FROM job_subtask_items AS i JOIN job_subtasks AS s ON s.id = i.subtask_id WHERE i.job_id = $job AND s.stage_id = $stage AND i.state = 'completed' AND (i.output_fields IS NULL OR json_extract(i.output_fields, '$.skipped') IS NULL);";
    Console.WriteLine(Invariant(
        $"  previews made by the import: {engine.Scalar(worked, ("$job", job), ("$stage", "generate_thumbnails"))}, embeddings read: {engine.Scalar(worked, ("$job", job), ("$stage", "embed_image"))}."));
  }

  private static List<T> Read<T>(string databasePath, string sql, string job, Func<Microsoft.Data.Sqlite.SqliteDataReader, T> row)
  {
    using var connection = Minnex.Photos.Sidecar.PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$job", job);
    command.Parameters.AddWithValue("$large", Large);
    var rows = new List<T>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(row(reader));
    }

    return rows;
  }

  private static DateTimeOffset At(string? value) => DateTimeOffset.Parse(value ?? throw new InvalidOperationException("The engine recorded no time."), CultureInfo.InvariantCulture);

  private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
