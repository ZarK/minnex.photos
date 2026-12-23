using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>The test corpora's SHA-256 and byte sizes, and the hash of a written file, for the export tests.</summary>
internal static class ExportTestSupport
{
  /// <summary>The manifest of a corpus by relative path: each file's SHA-256 and byte size.</summary>
  public static IReadOnlyDictionary<string, (string Sha256, long Bytes)> Manifest(string repoRoot, string corpus)
  {
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "manifests", $"{corpus}.manifest.json")));
    var items = document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement : document.RootElement.GetProperty("items");
    return items.EnumerateArray().ToDictionary(
        item => item.GetProperty("relative_path").GetString()!,
        item => (item.GetProperty("sha256").GetString()!, item.GetProperty("byte_size").GetInt64()),
        StringComparer.Ordinal);
  }

  public static string CorpusFile(string repoRoot, string corpus, string relativePath) =>
      Path.Combine(repoRoot, "testdata", "corpora", corpus, relativePath.Replace('/', Path.DirectorySeparatorChar));

  public static string Sha256(string path)
  {
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
  }

  /// <summary>
  /// The hash exiftool gives the picture or sound data of a file, without its metadata: the same for an exported file
  /// whose tags the export wrote and the file of the library.
  /// </summary>
  public static string ImageDataHash(string path)
  {
    var hash = Exiftool("-s3", "-ImageDataHash", path).Trim();
    return hash.Length > 0 ? hash : throw new InvalidOperationException($"exiftool gives no image data hash of {path}.");
  }

  /// <summary>
  /// Runs exiftool on the PATH with the arguments, as UTF-8 lines of an argument file so a name outside the system code
  /// page reaches it whole; returns its output. The group is skipped when exiftool is not installed.
  /// </summary>
  public static string Exiftool(params string[] arguments)
  {
    var argumentFile = Path.Combine(Path.GetTempPath(), $"minnex-export-test-{Guid.NewGuid():N}.args");
    File.WriteAllLines(argumentFile, new[] { "-charset", "filename=utf8" }.Concat(arguments), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    var start = new ProcessStartInfo("exiftool")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true,
      StandardOutputEncoding = Encoding.UTF8,
      StandardErrorEncoding = Encoding.UTF8,
      ArgumentList = { "-@", argumentFile },
    };
    try
    {
      using var tool = Process.Start(start)!;
      var error = tool.StandardError.ReadToEndAsync();
      var output = tool.StandardOutput.ReadToEnd();
      tool.WaitForExit();
      if (tool.ExitCode != 0)
      {
        throw new InvalidOperationException($"exiftool {string.Join(' ', arguments)} ends with {tool.ExitCode}: {error.Result}");
      }

      return output;
    }
    catch (System.ComponentModel.Win32Exception)
    {
      throw new GroupSkippedException("exiftool on the PATH");
    }
    finally
    {
      File.Delete(argumentFile);
    }
  }

  /// <summary>Stores an export of the photos as a start does, with the planner's rows; returns its id.</summary>
  public static string StoreExport(string databasePath, string targetFolder, IReadOnlyList<int> ordinals, bool editedVersions = false)
  {
    var exportId = $"export_{Guid.NewGuid():N}";
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    List<ExportPlannedItem> items;
    using (var read = PipelineSqlite.OpenRead(databasePath))
    {
      items = ExportPlanner.Plan(read, ordinals, 0, ExportSourceFolders.Instance, CancellationToken.None, new ExportPlanOptions(EditedVersions: editedVersions)).ToList();
    }

    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "INSERT INTO exports (id, target_folder, settings, created_at) VALUES ($id, $folder, '{}', '2026-01-01T00:00:00.000Z');";
    command.Parameters.AddWithValue("$id", exportId);
    command.Parameters.AddWithValue("$folder", targetFolder);
    command.ExecuteNonQuery();
    foreach (var file in items.SelectMany(item => item.Files))
    {
      command.Parameters.Clear();
      command.CommandText = """
          INSERT INTO export_files (export_id, item_index, seq, minnex_item_id, role, file_copy_id, derivative_id, relative_folder, file_name, bytes)
          VALUES ($id, $index, $seq, $item, $role, $copy, $derivative, $folder, $name, $bytes);
          """;
      command.Parameters.AddWithValue("$id", exportId);
      command.Parameters.AddWithValue("$index", file.ItemIndex);
      command.Parameters.AddWithValue("$seq", file.Seq);
      command.Parameters.AddWithValue("$item", file.MinnexItemId);
      command.Parameters.AddWithValue("$role", file.Role);
      command.Parameters.AddWithValue("$copy", (object?)file.FileCopyId ?? DBNull.Value);
      command.Parameters.AddWithValue("$derivative", (object?)file.DerivativeId ?? DBNull.Value);
      command.Parameters.AddWithValue("$folder", file.RelativeFolder);
      command.Parameters.AddWithValue("$name", file.FileName);
      command.Parameters.AddWithValue("$bytes", file.Bytes);
      command.ExecuteNonQuery();
    }

    transaction.Commit();
    return exportId;
  }

  /// <summary>
  /// The files an export wrote in a folder, without their sidecars; fails when a written file has not its sidecar
  /// <c>&lt;file name&gt;.xmp</c> beside it, or a sidecar has no file.
  /// </summary>
  public static IEnumerable<string> MediaFiles(string folder, string pattern = "*", SearchOption option = SearchOption.TopDirectoryOnly)
  {
    var all = Directory.EnumerateFiles(folder, pattern, option).ToArray();
    var media = all.Where(file => !file.EndsWith(ExportFileRow.SidecarExtension, StringComparison.Ordinal)).ToArray();
    var known = all.ToHashSet(StringComparer.Ordinal);
    if (all.Length != 2 * media.Length || !media.All(file => known.Contains(file + ExportFileRow.SidecarExtension)))
    {
      throw new InvalidOperationException($"Every file the export wrote in {folder} has its sidecar beside it: {string.Join(", ", all.Select(file => Path.GetRelativePath(folder, file)))}.");
    }

    return media;
  }

  /// <summary>The rows of a preview without the rows of the sidecars: the rows of the files the job stores.</summary>
  public static IEnumerable<System.Text.Json.Nodes.JsonNode?> MediaRows(System.Text.Json.Nodes.JsonNode rows) =>
      rows.AsArray().Where(row => row!["role"]!.GetValue<string>() != ExportPreviews.SidecarRole);

  /// <summary>Whether each file row of a preview is directly followed by the row of its sidecar: in its folder, its name with .xmp, no bytes.</summary>
  public static bool SidecarsFollow(System.Text.Json.Nodes.JsonNode rows)
  {
    var list = rows.AsArray();
    return list.Count % 2 == 0 && Enumerable.Range(0, list.Count / 2).All(at =>
        list[2 * at]!["role"]!.GetValue<string>() != ExportPreviews.SidecarRole
        && list[(2 * at) + 1]!["role"]!.GetValue<string>() == ExportPreviews.SidecarRole
        && list[(2 * at) + 1]!["name"]!.GetValue<string>() == list[2 * at]!["name"]!.GetValue<string>() + ExportFileRow.SidecarExtension
        && list[(2 * at) + 1]!["folder"]!.GetValue<string>() == list[2 * at]!["folder"]!.GetValue<string>()
        && list[(2 * at) + 1]!["minnexItemId"]!.GetValue<string>() == list[2 * at]!["minnexItemId"]!.GetValue<string>()
        && list[(2 * at) + 1]!["bytes"] is null);
  }

  public static JsonElement JobParams(string exportId, string targetFolder, bool embedMetadataInFiles = false, bool aiValues = true, bool allRegions = false) =>
      embedMetadataInFiles || !aiValues || allRegions
          ? JsonSerializer.SerializeToElement(new { export = new { exportId, targetFolder, embedMetadataInFiles, aiValues, allRegions } })
          : JsonSerializer.SerializeToElement(new { export = new { exportId, targetFolder } });
}
