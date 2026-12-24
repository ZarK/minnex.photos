using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>The orders of the folders and files of an export preview.</summary>
internal enum ExportPreviewSort
{
  /// <summary>By name, letter case ignored.</summary>
  Name,

  /// <summary>By bytes, largest first, then by name.</summary>
  Size,
}

/// <summary>The numbers of a folder of an export, or of a group of files found in it.</summary>
internal readonly record struct ExportPreviewCount(long Photos, long Files, long Bytes);

/// <summary>A photo an export leaves out, with the problem of the file it shows.</summary>
internal sealed record ExportPreviewLeftOut(string MinnexItemId, string FileCopyId, string Name, long Bytes, string Folder)
{
  /// <summary>The problem of the newest revision of its file: empty, partial, trailing_zeros, undecodable, or null.</summary>
  public string? Problem { get; set; }
}

/// <summary>One file of an export preview as the index holds it.</summary>
/// <param name="Suffixed">Whether the name has a short suffix because a file planned before it has the same name in its folder.</param>
/// <param name="Sidecar">
/// Whether it is the sidecar of the file of this <paramref name="Seq"/>, which the export writes directly after it: its
/// size is known only once it is made, so it counts no bytes.
/// </param>
internal readonly record struct ExportPreviewFile(
    string Folder,
    string Name,
    long Bytes,
    int Ordinal,
    int Seq,
    string Kind,
    string? PairKind,
    string? PartnerName,
    bool Suffixed,
    bool Sidecar,
    string Role = ExportPlanner.VisualRole,
    bool FallbackName = false,
    bool Shortened = false);

/// <summary>
/// The folders and files of an export preview, built in the one walk of the plan: what the preview's folder reads,
/// counts, sorts, finds and groups read. A file is one entry of arrays of the same length (no object per file), its name
/// a part of one shared buffer; the index holds no id of a photo that writes a file, so a page of rows plans the photos
/// of its rows again from their ordinals.
/// </summary>
internal sealed class ExportPreviewIndex
{
  /// <summary>The kinds of files, in the order the preview gives them; XMP is the kind of the sidecars.</summary>
  public static readonly IReadOnlyList<string> KindNames = new[] { "JPEG", "HEIC", "RAW", "Video", "Other", "XMP" };

  /// <summary>The kind of a sidecar in <see cref="KindNames"/>.</summary>
  private const byte SidecarKind = 5;

  private const byte NoPair = 0;
  private const byte Live = 1;
  private const byte RawJpeg = 2;

  private const byte VisualRoleByte = 0;
  private const byte PairRoleByte = 1;
  private const byte EditedRoleByte = 2;

  private static readonly MediaFormatCatalog Formats = MediaFormatCatalog.CreateDefault();

  private readonly object gate = new();

  // One entry per file, in export order.
  private readonly List<int> fileFolder = new();
  private readonly List<int> nameStart = new();
  private readonly List<int> nameLength = new();
  private readonly List<long> fileBytes = new();
  private readonly List<int> fileOrdinal = new();
  private readonly List<int> fileSeq = new();
  private readonly List<byte> fileKind = new();
  private readonly List<byte> filePair = new();
  private readonly List<int> filePartner = new();
  private readonly List<byte> fileRole = new();
  private char[] names = new char[1 << 16];
  private int namesUsed;

  // The files whose name has a suffix, by the ordinal of their photo and their number in it: only those take memory.
  private readonly Dictionary<(int Ordinal, int Seq), int> suffixed = new();

  // Photos whose export names were auto-adjusted (shared name, empty template fallback, or shortened for length limits).
  private readonly HashSet<int> duplicateNameOrdinals = new();
  private readonly HashSet<int> fallbackNameOrdinals = new();
  private readonly HashSet<int> fallbackFolderOrdinals = new();
  private readonly HashSet<int> shortenedOrdinals = new();

  private readonly Dictionary<string, int> folderNumbers = new(StringComparer.Ordinal);
  private readonly List<Folder> folders = new();
  private readonly List<int> photoOrdinals = new();
  private readonly List<ExportPreviewLeftOut> leftOut = new();
  private readonly long[] kinds = new long[KindNames.Count];
  private bool[] alreadyThere = Array.Empty<bool>();
  private int[]? sortedOrdinals;

  private readonly Dictionary<ExportPreviewSort, int[]> allSorted = new();
  private Found? lastFound;
  private Groups? alreadyThereGroups;
  private List<(string Path, ExportPreviewCount Count)>? leftOutGroups;

  public ExportPreviewIndex()
  {
    FolderNumber(string.Empty);
  }

  /// <summary>The number of files the export writes.</summary>
  public int Files => fileFolder.Count;

  /// <summary>The number of photos that write a file.</summary>
  public int Photos => photoOrdinals.Count;

  /// <summary>The bytes of all files.</summary>
  public long Bytes { get; private set; }

  /// <summary>The photos that write the two halves of a Live Photo, and of a RAW+JPEG pair.</summary>
  public (long Live, long RawJpeg) Pairs { get; private set; }

  /// <summary>The photos left out, in the order of the plan.</summary>
  public IReadOnlyList<ExportPreviewLeftOut> LeftOut => leftOut;

  /// <summary>The files already in the target folder with the content the export writes, their bytes and folders.</summary>
  public (long Files, long Bytes, long Folders) AlreadyThere { get; private set; }

  /// <summary>The number of files of each kind of <see cref="KindNames"/>.</summary>
  public IReadOnlyList<long> Kinds => kinds;

  /// <summary>The subfolders of the export folder, and the folders that hold files directly.</summary>
  public (int Folders, int FoldersWithFiles) Tree => (folders[0].Subfolders.Count, folders.Count(folder => folder.Files.Count > 0));

  /// <summary>Counts of photos whose export names or folders were automatically adjusted (duplicates, empty fallbacks, or shortened names).</summary>
  public (int DuplicateNames, int FallbackNames, int FallbackFolders, int Shortened) Naming =>
      (duplicateNameOrdinals.Count, fallbackNameOrdinals.Count, fallbackFolderOrdinals.Count, shortenedOrdinals.Count);

  /// <summary>Whether this photo fell back to its original file name because the file-name template rendered empty.</summary>
  public bool IsFallbackNameOrdinal(int ordinal) => fallbackNameOrdinals.Count > 0 && fallbackNameOrdinals.Contains(ordinal);

  /// <summary>Whether this photo's template name or folder was shortened to fit file-system length limits.</summary>
  public bool IsShortenedOrdinal(int ordinal) => shortenedOrdinals.Count > 0 && shortenedOrdinals.Contains(ordinal);

  /// <summary>Adds the files of one ready photo of the plan, or the photo as one left out.</summary>
  public void Add(ExportPlannedItem item)
  {
    if (item.LeftOut is { } left)
    {
      leftOut.Add(new ExportPreviewLeftOut(item.MinnexItemId, left.FileCopyId, left.Name, left.Bytes, left.Folder));
      return;
    }

    if (item.Files.Count == 0)
    {
      return;
    }

    if (item.DuplicateName)
    {
      duplicateNameOrdinals.Add(item.Ordinal);
    }

    if (item.FallbackName)
    {
      fallbackNameOrdinals.Add(item.Ordinal);
    }

    if (item.FallbackFolder)
    {
      fallbackFolderOrdinals.Add(item.Ordinal);
    }

    if (item.Shortened)
    {
      shortenedOrdinals.Add(item.Ordinal);
    }

    var pair = item.Pair switch
    {
      ExportPlanner.LivePair => Live,
      ExportPlanner.RawJpegPair => RawJpeg,
      _ => NoPair,
    };
    Pairs = pair switch
    {
      Live => (Pairs.Live + 1, Pairs.RawJpeg),
      RawJpeg => (Pairs.Live, Pairs.RawJpeg + 1),
      _ => Pairs,
    };

    // The files of one folder of a photo are next to each other: the visual copy, then the other half of its pair. Each
    // file is directly followed by its sidecar, so the file at place `at` of the photo is entry first + 2 * at.
    var first = Files;
    var single = -1;
    HashSet<int>? several = null;
    for (var at = 0; at < item.Files.Count; at++)
    {
      var file = item.Files[at];
      var folder = FolderNumber(file.RelativeFolder);
      var rowPair = file.Role == ExportPlanner.EditedRole ? NoPair : pair;
      AddFile(folder, file, item.Ordinal, rowPair, rowPair == NoPair ? -1 : PartnerOf(item.Files, at) is { } partner ? first + (2 * partner) : -1);
      AddSidecar(folder, file, item.Ordinal);
      if (single < 0)
      {
        single = folder;
      }
      else if (folder != single)
      {
        (several ??= new HashSet<int> { single }).Add(folder);
      }
    }

    // A photo counts once in each folder with everything below it, also when it writes files in several of its folders.
    if (several is null)
    {
      for (var number = single; number >= 0; number = folders[number].Parent)
      {
        folders[number].PhotosBelow++;
      }
    }
    else
    {
      var counted = new HashSet<int>();
      foreach (var folder in several)
      {
        for (var number = folder; number >= 0 && counted.Add(number); number = folders[number].Parent)
        {
          folders[number].PhotosBelow++;
        }
      }
    }

    photoOrdinals.Add(item.Ordinal);
  }

  /// <summary>The place in the photo's files of the other half of the pair of the file at this place, in its folder.</summary>
  private static int? PartnerOf(IReadOnlyList<ExportFileRow> files, int at)
  {
    if (files[at].Role is not (ExportPlanner.VisualRole or ExportPlanner.PairRole))
    {
      return null;
    }

    bool IsPartner(int other) =>
        other >= 0
        && other < files.Count
        && files[other].Role is (ExportPlanner.VisualRole or ExportPlanner.PairRole)
        && files[other].Role != files[at].Role
        && files[other].RelativeFolder == files[at].RelativeFolder;
    return IsPartner(at - 1) ? at - 1 : IsPartner(at + 1) ? at + 1 : null;
  }

  /// <summary>Counts every folder with everything below it; called once, after the last <see cref="Add"/>.</summary>
  public void Finish()
  {
    foreach (var folder in folders)
    {
      folder.All = new ExportPreviewCount(folder.PhotosBelow, folder.Files.Count, folder.BytesHere);
    }

    // A folder is made after its parent, so the deepest come last. The photos were counted with everything below.
    for (var number = folders.Count - 1; number > 0; number--)
    {
      var folder = folders[number];
      var parent = folders[folder.Parent];
      parent.All = parent.All with { Files = parent.All.Files + folder.All.Files, Bytes = parent.All.Bytes + folder.All.Bytes };
    }

    sortedOrdinals = photoOrdinals.ToArray();
    Array.Sort(sortedOrdinals);
    alreadyThere = new bool[Files];
  }

  /// <summary>Whether a photo of this ordinal writes a file in this preview.</summary>
  public bool HasPhoto(int ordinal) => Array.BinarySearch(sortedOrdinals!, ordinal) >= 0;

  /// <summary>The number of the folder of this relative path; null when the export has no such folder.</summary>
  public int? FolderOf(string path) => folderNumbers.TryGetValue(path, out var number) ? number : null;

  public string PathOf(int folder) => folders[folder].Path;

  public string NameOf(int folder) => folders[folder].Name;

  /// <summary>The numbers of a folder with everything below it.</summary>
  public ExportPreviewCount CountOf(int folder) => folders[folder].All;

  /// <summary>The number of files directly in a folder.</summary>
  public int FilesHere(int folder) => folders[folder].Files.Count;

  /// <summary>The folders that hold files directly, as numbers.</summary>
  public IEnumerable<int> FoldersWithFiles() => Enumerable.Range(0, folders.Count).Where(number => folders[number].Files.Count > 0);

  /// <summary>The files directly in a folder, as numbers.</summary>
  public IReadOnlyList<int> FilesOf(int folder) => folders[folder].Files;

  /// <summary>One file of the index.</summary>
  public ExportPreviewFile File(int file)
  {
    var pair = filePair[file];
    var partner = filePartner[file];
    var sidecar = IsSidecar(file);
    var ordinal = fileOrdinal[file];
    return new ExportPreviewFile(
        folders[fileFolder[file]].Path,
        Name(file),
        fileBytes[file],
        ordinal,
        fileSeq[file],
        KindNames[fileKind[file]],
        pair == Live ? ExportPlanner.LivePair : pair == RawJpeg ? ExportPlanner.RawJpegPair : null,
        partner < 0 ? null : Name(partner),
        IsSuffixed(file),
        sidecar,
        RoleName(fileRole[file]),
        FallbackName: !sidecar && IsFallbackNameOrdinal(ordinal),
        Shortened: !sidecar && IsShortenedOrdinal(ordinal));
  }

  /// <summary>Whether the name of this file has a short suffix (<see cref="ExportNames"/>); a sidecar has the suffix of its file.</summary>
  public bool IsSuffixed(int file) => suffixed.Count > 0 && suffixed.ContainsKey((fileOrdinal[file], fileSeq[file]));

  /// <summary>Whether this entry is the sidecar of the file of its number.</summary>
  public bool IsSidecar(int file) => fileKind[file] == SidecarKind;

  /// <summary>
  /// A file of a photo planned again, with the name of this preview when that name has a suffix: the suffix depends on
  /// the photos planned before it, which a plan of a few photos does not hold.
  /// </summary>
  public ExportFileRow Named(int ordinal, ExportFileRow row) =>
      suffixed.TryGetValue((ordinal, row.Seq), out var file) ? row with { FileName = Name(file), Suffixed = true } : row;

  public int OrdinalOf(int file) => fileOrdinal[file];

  public int SeqOf(int file) => fileSeq[file];

  public int FolderOfFile(int file) => fileFolder[file];

  public string NameOfFile(int file) => Name(file);

  /// <summary>Marks a file as already in the target folder with the same content; called before the preview is kept.</summary>
  public void MarkAlreadyThere(IReadOnlyCollection<int> files)
  {
    long bytes = 0;
    var inFolders = new HashSet<int>();
    foreach (var file in files)
    {
      alreadyThere[file] = true;
      bytes += fileBytes[file];
      inFolders.Add(fileFolder[file]);
    }

    AlreadyThere = (files.Count, bytes, inFolders.Count);
  }

  public bool IsAlreadyThere(int file) => alreadyThere[file];

  /// <summary>The subfolders of a folder in this order; the order is made once and kept.</summary>
  public IReadOnlyList<int> Subfolders(int folder, ExportPreviewSort sort)
  {
    lock (gate)
    {
      var entry = folders[folder];
      if (!entry.SortedSubfolders.TryGetValue(sort, out var sorted))
      {
        sorted = entry.Subfolders.ToArray();
        Array.Sort(sorted, (a, b) => CompareFolders(a, b, sort));
        entry.SortedSubfolders[sort] = sorted;
      }

      return sorted;
    }
  }

  /// <summary>The files directly in a folder in this order, or in export order without one; the order is kept.</summary>
  public IReadOnlyList<int> FilesIn(int folder, ExportPreviewSort? sort)
  {
    var entry = folders[folder];
    if (sort is not { } order)
    {
      return entry.Files;
    }

    lock (gate)
    {
      if (!entry.SortedFiles.TryGetValue(order, out var sorted))
      {
        sorted = entry.Files.ToArray();
        Array.Sort(sorted, (a, b) => CompareFiles(a, b, order));
        entry.SortedFiles[order] = sorted;
      }

      return sorted;
    }
  }

  /// <summary>Every file in this order, or in export order without one; the order is kept.</summary>
  public IReadOnlyList<int> AllFiles(ExportPreviewSort? sort)
  {
    if (sort is not { } order)
    {
      return new FileRange(Files);
    }

    lock (gate)
    {
      if (!allSorted.TryGetValue(order, out var sorted))
      {
        sorted = Enumerable.Range(0, Files).ToArray();
        Array.Sort(sorted, (a, b) => CompareFiles(a, b, order));
        allSorted[order] = sorted;
      }

      return sorted;
    }
  }

  /// <summary>
  /// The files whose path in the export (<c>folder/name</c>, or the name in the export folder) holds the text, letter
  /// case ignored, with their groups by folder. The result of the last text is kept.
  /// </summary>
  public Found Find(string text)
  {
    lock (gate)
    {
      if (lastFound is { } kept && kept.Text == text)
      {
        return kept;
      }

      var matched = new bool[Files];
      var groups = new Dictionary<int, ExportPreviewCount>();
      long count = 0;
      long photos = 0;
      var buffer = new char[256];
      for (var number = 0; number < folders.Count; number++)
      {
        var folder = folders[number];
        if (folder.Files.Count == 0)
        {
          continue;
        }

        var prefix = folder.Path.Length == 0 ? 0 : folder.Path.Length + 1;
        var wholeFolder = folder.Path.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (prefix > 0)
        {
          EnsureLength(ref buffer, prefix);
          folder.Path.CopyTo(buffer);
          buffer[prefix - 1] = '/';
        }

        long groupFiles = 0;
        long groupPhotos = 0;
        long groupBytes = 0;
        var lastOrdinal = -1;
        var anyPhoto = false;
        foreach (var file in folder.Files)
        {
          var length = nameLength[file];
          EnsureLength(ref buffer, prefix + length);
          names.AsSpan(nameStart[file], length).CopyTo(buffer.AsSpan(prefix));
          if (!wholeFolder && buffer.AsSpan(0, prefix + length).IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0)
          {
            continue;
          }

          matched[file] = true;
          groupFiles++;
          groupBytes += fileBytes[file];
          if (!anyPhoto || fileOrdinal[file] != lastOrdinal)
          {
            groupPhotos++;
            lastOrdinal = fileOrdinal[file];
            anyPhoto = true;
          }
        }

        if (groupFiles > 0)
        {
          groups[number] = new ExportPreviewCount(groupPhotos, groupFiles, groupBytes);
          count += groupFiles;
          photos += groupPhotos;
        }
      }

      lastFound = new Found(text, matched, new Groups(groups, count, photos));
      return lastFound;
    }
  }

  /// <summary>The folders of the files already in the target folder, with their numbers.</summary>
  public Groups AlreadyThereGroups()
  {
    lock (gate)
    {
      if (alreadyThereGroups is null)
      {
        var groups = new Dictionary<int, ExportPreviewCount>();
        long photos = 0;
        for (var number = 0; number < folders.Count; number++)
        {
          long files = 0;
          long groupPhotos = 0;
          long bytes = 0;
          var lastOrdinal = -1;
          foreach (var file in folders[number].Files)
          {
            if (!alreadyThere[file])
            {
              continue;
            }

            files++;
            bytes += fileBytes[file];
            if (files == 1 || fileOrdinal[file] != lastOrdinal)
            {
              groupPhotos++;
              lastOrdinal = fileOrdinal[file];
            }
          }

          if (files > 0)
          {
            groups[number] = new ExportPreviewCount(groupPhotos, files, bytes);
            photos += groupPhotos;
          }
        }

        alreadyThereGroups = new Groups(groups, AlreadyThere.Files, photos);
      }

      return alreadyThereGroups;
    }
  }

  /// <summary>The folders in the library of the photos left out, with their photos and bytes (their files are 0).</summary>
  public IReadOnlyList<(string Path, ExportPreviewCount Count)> LeftOutGroups()
  {
    lock (gate)
    {
      return leftOutGroups ??= leftOut
          .GroupBy(photo => photo.Folder, StringComparer.Ordinal)
          .Select(group => (group.Key, new ExportPreviewCount(group.Count(), 0, group.Sum(photo => photo.Bytes))))
          .ToList();
    }
  }

  /// <summary>Folder groups in an order: by path, or by bytes, largest first, then by path.</summary>
  public static List<(string Path, ExportPreviewCount Count)> Order(IEnumerable<(string Path, ExportPreviewCount Count)> groups, ExportPreviewSort sort)
  {
    var list = groups.ToList();
    list.Sort((a, b) =>
    {
      if (sort == ExportPreviewSort.Size && a.Count.Bytes != b.Count.Bytes)
      {
        return b.Count.Bytes.CompareTo(a.Count.Bytes);
      }

      return StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path) is var byPath && byPath != 0 ? byPath : string.CompareOrdinal(a.Path, b.Path);
    });
    return list;
  }

  private void AddFile(int folder, ExportFileRow file, int ordinal, byte pair, int partner)
  {
    AddEntry(folder, file.FileName, file.Bytes, file.Seq, KindOf(file.FileName), ordinal, pair, partner, RoleByte(file.Role));
    if (file.Suffixed)
    {
      suffixed[(ordinal, file.Seq)] = Files - 1;
    }
  }

  /// <summary>The sidecar of a file, with the file's number: its name is the file's name with <c>.xmp</c>, and it has no bytes yet.</summary>
  private void AddSidecar(int folder, ExportFileRow file, int ordinal) =>
      AddEntry(folder, file.SidecarName, 0, file.Seq, SidecarKind, ordinal, NoPair, -1, RoleByte(file.Role));

  private void AddEntry(int folder, string name, long bytes, int seq, byte kind, int ordinal, byte pair, int partner, byte role)
  {
    var number = Files;
    if (namesUsed + name.Length > names.Length)
    {
      Array.Resize(ref names, Math.Max(names.Length * 2, namesUsed + name.Length));
    }

    name.CopyTo(names.AsSpan(namesUsed));
    fileFolder.Add(folder);
    nameStart.Add(namesUsed);
    nameLength.Add(name.Length);
    namesUsed += name.Length;
    fileBytes.Add(bytes);
    fileOrdinal.Add(ordinal);
    fileSeq.Add(seq);
    fileKind.Add(kind);
    kinds[kind]++;
    filePair.Add(pair);
    filePartner.Add(partner);
    fileRole.Add(role);
    Bytes += bytes;
    folders[folder].Files.Add(number);
    folders[folder].BytesHere += bytes;
  }

  private static byte RoleByte(string role) => role switch
  {
    ExportPlanner.PairRole => PairRoleByte,
    ExportPlanner.EditedRole => EditedRoleByte,
    _ => VisualRoleByte,
  };

  private static string RoleName(byte role) => role switch
  {
    PairRoleByte => ExportPlanner.PairRole,
    EditedRoleByte => ExportPlanner.EditedRole,
    _ => ExportPlanner.VisualRole,
  };

  /// <summary>The kind of a file from its name, as the preview names it: JPEG, HEIC, RAW, Video, or Other.</summary>
  public static string KindName(string name) => KindNames[KindOf(name)];

  /// <summary>The kind of a file from its name, by the media format catalog: JPEG, HEIC, RAW, Video, or Other.</summary>
  private static byte KindOf(string name)
  {
    var extension = Path.GetExtension(name).ToLowerInvariant();
    if (extension is ".jpg" or ".jpeg" or ".jpe")
    {
      return 0;
    }

    if (extension is ".heic" or ".heif")
    {
      return 1;
    }

    return Formats.Classify(extension) switch
    {
      { Entry.Family: "images_raw" } => 2,
      { Entry.Kind: MediaFormatKind.Video } => 3,
      _ => 4,
    };
  }

  /// <summary>The number of a folder of this path, made with every folder above it when it is new.</summary>
  private int FolderNumber(string path)
  {
    if (folderNumbers.TryGetValue(path, out var number))
    {
      return number;
    }

    var slash = path.LastIndexOf('/');
    var parent = path.Length == 0 ? -1 : FolderNumber(slash < 0 ? string.Empty : path[..slash]);
    number = folders.Count;
    folders.Add(new Folder(path, path[(slash + 1)..], parent));
    folderNumbers[path] = number;
    if (parent >= 0)
    {
      folders[parent].Subfolders.Add(number);
    }

    return number;
  }

  private string Name(int file) => new(names, nameStart[file], nameLength[file]);

  private ReadOnlySpan<char> NameSpan(int file) => names.AsSpan(nameStart[file], nameLength[file]);

  private int CompareFolders(int a, int b, ExportPreviewSort sort)
  {
    if (sort == ExportPreviewSort.Size && folders[a].All.Bytes != folders[b].All.Bytes)
    {
      return folders[b].All.Bytes.CompareTo(folders[a].All.Bytes);
    }

    var byName = StringComparer.OrdinalIgnoreCase.Compare(folders[a].Name, folders[b].Name);
    return byName != 0 ? byName : string.CompareOrdinal(folders[a].Name, folders[b].Name);
  }

  private int CompareFiles(int a, int b, ExportPreviewSort sort)
  {
    if (sort == ExportPreviewSort.Size && fileBytes[a] != fileBytes[b])
    {
      return fileBytes[b].CompareTo(fileBytes[a]);
    }

    var byName = NameSpan(a).CompareTo(NameSpan(b), StringComparison.OrdinalIgnoreCase);
    if (byName != 0)
    {
      return byName;
    }

    return fileOrdinal[a] != fileOrdinal[b] ? fileOrdinal[a].CompareTo(fileOrdinal[b]) : a.CompareTo(b);
  }

  private static void EnsureLength(ref char[] buffer, int length)
  {
    if (buffer.Length < length)
    {
      Array.Resize(ref buffer, Math.Max(buffer.Length * 2, length));
    }
  }

  /// <summary>The result of a find: the files found (by number) and their groups.</summary>
  internal sealed record Found(string Text, bool[] Matched, Groups Groups);

  /// <summary>Files of a set grouped by folder number, with the totals of the set.</summary>
  internal sealed record Groups(IReadOnlyDictionary<int, ExportPreviewCount> ByFolder, long Files, long Photos);

  private sealed class Folder(string path, string name, int parent)
  {
    public string Path { get; } = path;

    public string Name { get; } = name;

    public int Parent { get; } = parent;

    public List<int> Subfolders { get; } = new();

    public List<int> Files { get; } = new();

    /// <summary>The photos with a file in this folder or below it, each once.</summary>
    public long PhotosBelow { get; set; }

    public long BytesHere { get; set; }

    public ExportPreviewCount All { get; set; }

    public Dictionary<ExportPreviewSort, int[]> SortedSubfolders { get; } = new();

    public Dictionary<ExportPreviewSort, int[]> SortedFiles { get; } = new();
  }

  /// <summary>The numbers 0 to count - 1 as a list, without an array.</summary>
  private sealed class FileRange(int count) : IReadOnlyList<int>
  {
    public int this[int index] => (uint)index < (uint)count ? index : throw new ArgumentOutOfRangeException(nameof(index));

    public int Count => count;

    public IEnumerator<int> GetEnumerator() => Enumerable.Range(0, count).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
  }
}
