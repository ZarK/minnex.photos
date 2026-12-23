using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The album list of an export with the album layout and <see cref="ExportSettings.Once"/> (FR-32-016): the file
/// <c>albums.json</c> at the root of the target folder, with one entry per file the export writes, in the order of the
/// export's file rows: the file's folder and name in the export, and every album that holds its photo, with the stored
/// names of the album and of its album folders, outermost first. It is written whole under a staged name and then gets
/// its name; it never takes the place of a file that is there.
/// </summary>
internal static class ExportAlbumList
{
  public const string FileName = "albums.json";

  private static readonly JsonWriterOptions Options = new() { Indented = true, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

  /// <summary>Refused when the target folder already holds something named <see cref="FileName"/>.</summary>
  public static void RequireFree(string targetFolder)
  {
    var target = Path.Combine(targetFolder, FileName);
    if (File.Exists(target) || Directory.Exists(target))
    {
      throw Exists(targetFolder);
    }
  }

  /// <summary>
  /// Writes the album list of a stored export plan and gives back its path.
  /// </summary>
  /// <param name="albumsOfItems">The positions in <paramref name="albums"/> of the albums of each photo, by item number.</param>
  public static string Write(string databasePath, string exportId, string targetFolder, ExportAlbums albums, IReadOnlyList<IReadOnlyList<int>> albumsOfItems, CancellationToken cancellationToken)
  {
    RequireFree(targetFolder);
    var target = Path.Combine(targetFolder, FileName);
    var staged = Path.Combine(targetFolder, $"{FileName}.{Guid.NewGuid():N}.staged");
    try
    {
      using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      using (var json = new Utf8JsonWriter(stream, Options))
      {
        json.WriteStartArray();
        using var connection = PipelineSqlite.OpenRead(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT item_index, relative_folder, file_name FROM export_files WHERE export_id = $export ORDER BY item_index, seq;";
        command.Parameters.AddWithValue("$export", exportId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          cancellationToken.ThrowIfCancellationRequested();
          json.WriteStartObject();
          json.WriteString("folder", reader.GetString(1));
          json.WriteString("name", reader.GetString(2));
          json.WriteStartArray("albums");
          foreach (var position in albumsOfItems[reader.GetInt32(0)])
          {
            var album = albums.Albums[position];
            json.WriteStartObject();
            json.WriteString("album", album.Name);
            json.WriteStartArray("album_folder");
            foreach (var folder in album.FolderNames)
            {
              json.WriteStringValue(folder);
            }

            json.WriteEndArray();
            json.WriteEndObject();
          }

          json.WriteEndArray();
          json.WriteEndObject();
        }

        json.WriteEndArray();
      }

      try
      {
        File.Move(staged, target, overwrite: false);
      }
      catch (IOException) when (File.Exists(target) || Directory.Exists(target))
      {
        throw Exists(targetFolder);
      }

      return target;
    }
    finally
    {
      if (File.Exists(staged))
      {
        File.Delete(staged);
      }
    }
  }

  private static ExportRefusedException Exists(string targetFolder) => new(
      StatusCodes.Status409Conflict,
      "export_album_list_exists",
      $"A file named {FileName} is already in {targetFolder}.");
}
