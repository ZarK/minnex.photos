using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>An album as the album layout of an export writes it.</summary>
/// <param name="Name">The stored name of the album (<c>albums.name</c>).</param>
/// <param name="FolderNames">The stored names of its album folders, outermost first.</param>
/// <param name="Path">Its folder in the export, relative to the target folder, with <c>/</c> between the folder names.</param>
internal sealed record ExportAlbum(string Id, string Name, IReadOnlyList<string> FolderNames, string Path);

/// <summary>
/// The albums of an export with the album layout (FR-32-015): every active album in the order of the album list, each
/// with its folder in the export, and for each photo of the export the albums that hold it. The folders of a photo are
/// the folders of every album that holds it, whatever the scope of the export: every album is an album like any other.
/// </summary>
/// <param name="AlbumsOf">
/// For each ordinal of the export that an album holds, the positions in <see cref="Albums"/> of those albums, in that
/// order. An ordinal that no album holds has no entry.
/// </param>
internal sealed record ExportAlbums(IReadOnlyList<ExportAlbum> Albums, IReadOnlyDictionary<int, int[]> AlbumsOf)
{
  /// <summary>The names Windows keeps for devices, alone or before a dot.</summary>
  private static readonly HashSet<string> DeviceNames = new(
      new[] { "CON", "PRN", "AUX", "NUL" }.Concat(Enumerable.Range(1, 9).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })),
      StringComparer.OrdinalIgnoreCase);

  /// <summary>
  /// Reads the albums and the members of each, once per album, as the export's scope reads an album: a smart album's
  /// members are what it finds now, without the gallery's Sensitive default.
  /// </summary>
  public static async Task<ExportAlbums> ReadAsync(LibraryQueries queries, string databasePath, IReadOnlyList<int> ordinals, CancellationToken cancellationToken)
  {
    IReadOnlyList<ExportAlbum> albums;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      albums = Tree(connection);
    }

    var exported = new HashSet<int>(ordinals);
    var albumsOf = new Dictionary<int, List<int>>();
    for (var position = 0; position < albums.Count; position++)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var query = JsonSerializer.SerializeToElement(new { scope = new { albumId = albums[position].Id } });
      foreach (var ordinal in await queries.ResultOrdinalsAsync(query, ExportScope.SensitiveLifted, cancellationToken).ConfigureAwait(false))
      {
        if (!exported.Contains(ordinal))
        {
          continue;
        }

        if (!albumsOf.TryGetValue(ordinal, out var positions))
        {
          albumsOf[ordinal] = positions = new List<int>(1);
        }

        // A smart album lists a photo once; a position is added once all the same.
        if (positions.Count == 0 || positions[^1] != position)
        {
          positions.Add(position);
        }
      }
    }

    return new ExportAlbums(albums, albumsOf.ToDictionary(entry => entry.Key, entry => entry.Value.ToArray()));
  }

  /// <summary>
  /// The active albums in the order of the album list (<c>position, created_at, id</c>), each with the names of its album
  /// folders and its folder in the export, read on one connection. A <c>folder_id</c> or <c>parent_id</c> that names no
  /// active folder is the top level, as in the album list. Each album folder and each album is one folder of the export:
  /// its name made a folder name (<see cref="FolderName"/>), and the siblings of one parent, folders first and each in
  /// the order of the album list, named apart by the short suffix of <see cref="ExportNames.WithSuffix"/>.
  /// </summary>
  public static IReadOnlyList<ExportAlbum> Tree(SqliteConnection connection)
  {
    var folders = new List<Node>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT id, name, CASE WHEN parent_id IN (SELECT id FROM album_folders WHERE state = 'active') THEN parent_id END FROM album_folders WHERE state = 'active' ORDER BY position, created_at, id;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        folders.Add(new Node(reader.GetString(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
      }
    }

    var albums = new List<Node>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT id, name, CASE WHEN folder_id IN (SELECT id FROM album_folders WHERE state = 'active') THEN folder_id END FROM albums WHERE state = 'active' ORDER BY position, created_at, id;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        albums.Add(new Node(reader.GetString(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
      }
    }

    // The folder name of each node among its siblings: folders first, then albums, each in the order read.
    var taken = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    foreach (var node in folders.Concat(albums))
    {
      var parent = node.Parent ?? string.Empty;
      if (!taken.TryGetValue(parent, out var siblings))
      {
        taken[parent] = siblings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      }

      var name = FolderName(node.Name);
      var unique = name;
      for (var n = 1; siblings.Contains(unique); n++)
      {
        unique = ExportNames.WithSuffix(name, n);
      }

      siblings.Add(unique);
      node.FolderName = unique;
    }

    var byId = folders.ToDictionary(folder => folder.Id, StringComparer.Ordinal);
    return albums.Select(album =>
    {
      var chain = new List<Node>();
      var seen = new HashSet<string>(StringComparer.Ordinal);
      for (var folderId = album.Parent; folderId is not null; folderId = byId[folderId].Parent)
      {
        if (!seen.Add(folderId))
        {
          throw new InvalidOperationException($"The album folders above album '{album.Id}' are inside each other.");
        }

        chain.Add(byId[folderId]);
      }

      chain.Reverse();
      var path = string.Join('/', chain.Select(folder => folder.FolderName).Append(album.FolderName));
      return new ExportAlbum(album.Id, album.Name, chain.Select(folder => folder.Name).ToArray(), path);
    }).ToArray();
  }

  /// <summary>
  /// A stored album or album folder name as one folder name on Windows and macOS: each of <c>\ / : * ? " &lt; &gt; |</c>
  /// and each control character becomes <c>_</c>, spaces and dots at the end are removed, a name that is then empty is
  /// <c>_</c>, and a device name of Windows, alone or before a dot, gets <c>_</c> in front.
  /// </summary>
  public static string FolderName(string? name)
  {
    var chars = (name ?? string.Empty).Select(c => c < ' ' || c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c).ToArray();
    var folder = new string(chars).TrimEnd(' ', '.');
    if (folder.Length == 0)
    {
      return "_";
    }

    var dot = folder.IndexOf('.');
    return DeviceNames.Contains(dot < 0 ? folder : folder[..dot]) ? "_" + folder : folder;
  }

  private sealed class Node(string id, string name, string? parent)
  {
    public string Id { get; } = id;

    public string Name { get; } = name;

    public string? Parent { get; } = parent;

    public string FolderName { get; set; } = string.Empty;
  }
}
