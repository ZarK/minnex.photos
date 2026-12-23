using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

internal static class DiscoveryScanPreviewServiceTests
{
  public static async Task RunAsync()
  {
    await CountsSupportedMediaAndReportsCorrelatedProgressAsync();
    await ReportsPerFolderProductErrorsAsync();
    await CancelsActiveScanByTokenAsync();
    RejectsBlankCancelToken();
  }

  private static async Task CountsSupportedMediaAndReportsCorrelatedProgressAsync()
  {
    using var root = CreateRoot();
    Write(Path.Combine(root.Path, "photo.JPG"), "media");
    Write(Path.Combine(root.Path, "clip.mp4"), "media");
    Write(Path.Combine(root.Path, "notes.txt"), "ignored");
    var service = new DiscoveryScanPreviewService();

    var result = await service.ScanAsync(new DiscoveryScanRequest(new[] { root.Path }, "scan-counts"), "trace-scan-counts", "span-scan-counts");

    Require(result.ScanToken == "scan-counts", "Scan preview should echo caller-provided tokens.");
    Require(result.State == "completed", "Readable folders should complete scan preview.");
    Require(result.Folders.Count == 1, "Scan preview should return one row per selected folder.");
    Require(result.Folders[0].State == "counted", "Readable folders should finish in counted state.");
    Require(result.Folders[0].MediaCount == 2, "Scan preview should count discoverable media using the production catalog.");
    Require(result.Folders[0].WarningCount == 0, "Unsupported files should not produce scan warnings.");
    Require(result.Events.Select(evt => evt.Payload.State).SequenceEqual(new[] { "scanning", "counted" }, StringComparer.Ordinal), "Scan preview should report scanning and counted progress states.");
    Require(result.Events.All(evt => evt.Event == DiscoveryScanPreviewService.ProgressEventName), "Scan preview events should use the stable discovery scan event name.");
    Require(result.Events.All(evt => evt.TraceId == "trace-scan-counts" && evt.SpanId == "span-scan-counts"), "Scan preview events should carry request correlation.");
  }

  private static async Task ReportsPerFolderProductErrorsAsync()
  {
    using var root = CreateRoot();
    var filePath = Write(Path.Combine(root.Path, "not-a-folder.jpg"), "media");
    var missingPath = Path.Combine(root.Path, "missing");
    var service = new DiscoveryScanPreviewService();

    var result = await service.ScanAsync(new DiscoveryScanRequest(new[] { filePath, missingPath }, "scan-errors"), "trace-scan-errors", "span-scan-errors");

    Require(result.State == "completed_with_errors", "Scan preview should complete with errors when selected paths cannot be scanned.");
    Require(result.Folders.Select(folder => folder.State).SequenceEqual(new[] { "error", "error" }, StringComparer.Ordinal), "Unscannable selected paths should return error rows.");
    Require(result.Folders[0].Error?.Code == "non_folder_path", "A selected file should use the non_folder_path product error code.");
    Require(result.Folders[1].Error?.Code == "missing_folder", "A missing selected folder should use the missing_folder product error code.");
    Require(result.Events.Count(evt => evt.Payload.State == "error") == 2, "Every unscannable folder should emit an error progress event.");
  }

  private static async Task CancelsActiveScanByTokenAsync()
  {
    using var root = CreateRoot();
    for (var index = 0; index < 2000; index++)
    {
      Write(Path.Combine(root.Path, $"photo-{index:D4}.jpg"), "media");
    }

    var service = new DiscoveryScanPreviewService();

    var scanTask = service.ScanAsync(new DiscoveryScanRequest(new[] { root.Path }, "scan-cancel"), "trace-scan-cancel", "span-scan-cancel");
    var cancel = service.Cancel("scan-cancel");
    await TestWait.UntilAsync(() =>
    {
      if (cancel.Cancelled || scanTask.IsCompleted)
      {
        return true;
      }

      cancel = service.Cancel("scan-cancel");
      return cancel.Cancelled || scanTask.IsCompleted;
    }, "Active scan cancellation should acknowledge the in-flight scan token.", pollMilliseconds: 25);

    var result = await scanTask;

    Require(cancel.Cancelled && cancel.State == "cancelling", "Active scan cancellation should acknowledge the in-flight scan token.");
    Require(result.State == "cancelled", "A cancelled active scan should finish in cancelled state.");
    Require(result.Folders.Single().State == "cancelled", "Cancelled scan folders should be renderable as cancelled rows.");
    Require(result.Events.Any(evt => evt.Payload.State == "cancelled" && evt.Payload.ErrorCode == "scan_cancelled"), "Cancelled scans should emit a stable cancellation event.");
  }

  private static void RejectsBlankCancelToken()
  {
    var service = new DiscoveryScanPreviewService();
    try
    {
      service.Cancel("   ");
    }
    catch (PipelineSchedulerException ex) when (ex.Code == PipelineErrorCode.ValidationError && ex.Rule == "invalid_scan_token")
    {
      return;
    }

    throw new InvalidOperationException("Discovery scan cancellation should reject blank scan tokens.");
  }

  private static TestRoot CreateRoot()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "discovery-scan-preview-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    return new TestRoot(root);
  }

  private static string Write(string path, string content)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException($"Missing directory for {path}."));
    File.WriteAllText(path, content);
    return path;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed record TestRoot(string Path) : IDisposable
  {
    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Path);
  }
}
