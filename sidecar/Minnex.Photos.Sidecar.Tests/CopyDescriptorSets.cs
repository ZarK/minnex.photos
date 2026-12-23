using System.Text.Json;

/// <summary>
/// The Copydays and Holidays pictures of the measurement. The reference set is the 157 Copydays originals and every
/// Holidays photo, in that order, at the start of <see cref="Pictures"/>; the variants follow. A variant's true pair
/// is its own original; every other picture of the reference set makes a false pair with it.
/// </summary>
internal sealed class CopydaysSet
{
  public static readonly string[] CropLevels = { "10", "15", "20", "30", "40", "50", "60", "70", "80" };
  public static readonly string[] JpegQualities = { "3", "5", "8", "10", "15", "20", "30", "50", "75" };

  private CopydaysSet(List<CopyDescriptorPicture> pictures, int references, int originals, List<CopydaysVariant> variants, string[] holidays)
  {
    Pictures = pictures;
    ReferenceCount = references;
    OriginalCount = originals;
    Variants = variants;
    HolidaysFiles = holidays;
  }

  public IReadOnlyList<CopyDescriptorPicture> Pictures { get; }

  /// <summary>Pictures 0 to ReferenceCount - 1 are the reference set.</summary>
  public int ReferenceCount { get; }

  /// <summary>Pictures 0 to OriginalCount - 1 are the Copydays originals; the Holidays photos follow them.</summary>
  public int OriginalCount { get; }

  public IReadOnlyList<CopydaysVariant> Variants { get; }

  /// <summary>The Holidays photos by ordinal file name; picture OriginalCount + i is HolidaysFiles[i].</summary>
  public IReadOnlyList<string> HolidaysFiles { get; }

  public static CopydaysSet Load(string repoRoot)
  {
    var photos = Path.Combine(repoRoot, "testdata", "corpora", "retrieval", "photos", "inria_holidays");
    var holidaysFolder = Path.Combine(photos, "holidays");
    var holidays = Directory.Exists(holidaysFolder) ? Sorted(holidaysFolder) : Array.Empty<string>();
    Require(holidays.Length > 1000, $"The Holidays photos must be materialized under {holidaysFolder}.");
    var originalsFolder = Path.Combine(photos, "copydays", "original");
    var originals = Directory.Exists(originalsFolder) ? Sorted(originalsFolder) : Array.Empty<string>();
    Require(originals.Length == 157, $"The Copydays photos must be materialized under {originalsFolder}.");

    var pictures = originals.Concat(holidays).Select(path => new CopyDescriptorPicture(path)).ToList();
    var originalIndex = originals.Select((path, index) => (Name: Path.GetFileName(path), index)).ToDictionary(item => item.Name, item => item.index, StringComparer.Ordinal);
    var variants = new List<CopydaysVariant>();
    void AddFiles(string kind, string folder, string level)
    {
      var files = Directory.Exists(folder) ? Sorted(folder) : Array.Empty<string>();
      Require(files.Length == 157, $"The Copydays photos must be materialized under {folder}.");
      foreach (var file in files)
      {
        Require(originalIndex.TryGetValue(Path.GetFileName(file), out var original), $"{file} has no Copydays original of the same name.");
        variants.Add(new CopydaysVariant(pictures.Count, original, kind, level));
        pictures.Add(new CopyDescriptorPicture(file));
      }
    }

    foreach (var level in CropLevels)
    {
      AddFiles("crop", Path.Combine(photos, "copydays", "crop", "crops", level), level);
    }

    foreach (var quality in JpegQualities)
    {
      AddFiles("recompression", Path.Combine(photos, "copydays", "jpeg", "jpegqual", quality), quality);
    }

    void AddMade(string kind, string change)
    {
      for (var original = 0; original < originals.Length; original++)
      {
        variants.Add(new CopydaysVariant(pictures.Count, original, kind, null));
        pictures.Add(new CopyDescriptorPicture(originals[original], change));
      }
    }

    AddMade("turn", CopyDescriptorPicture.Rot90);
    AddMade("turn", CopyDescriptorPicture.Rot180);
    AddMade("turn", CopyDescriptorPicture.Rot270);
    AddMade("colour_change", "tone");
    AddMade("black_and_white", "bw");
    AddMade("thumbnail", "thumb128");

    foreach (var (strong, original) in StrongOriginals(repoRoot, photos))
    {
      Require(originalIndex.TryGetValue(Path.GetFileName(original), out var index), $"{original} is not a Copydays original.");
      variants.Add(new CopydaysVariant(pictures.Count, index, CopyDescriptorResult.Strong, null));
      pictures.Add(new CopyDescriptorPicture(strong));
    }

    return new CopydaysSet(pictures, originals.Length + holidays.Length, originals.Length, variants, holidays);
  }

  /// <summary>
  /// Each Copydays strong file with its original: the expected_canonical of the duplicate group of
  /// testdata/manifests/retrieval.groups.json that lists the file, mapped to paths through the corpus manifest.
  /// </summary>
  private static IEnumerable<(string Strong, string Original)> StrongOriginals(string repoRoot, string photos)
  {
    var manifests = Path.Combine(repoRoot, "testdata", "manifests");
    using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(manifests, "retrieval.manifest.json")));
    var paths = manifest.RootElement.GetProperty("items").EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetString()!, item => item.GetProperty("relative_path").GetString()!, StringComparer.Ordinal);
    using var groups = JsonDocument.Parse(File.ReadAllText(Path.Combine(manifests, "retrieval.groups.json")));
    var corpus = Path.Combine(repoRoot, "testdata", "corpora", "retrieval");
    var pairs = new List<(string, string)>();
    foreach (var group in groups.RootElement.GetProperty("duplicate_groups").EnumerateArray())
    {
      var canonical = Path.Combine(corpus, paths[group.GetProperty("expected_canonical").GetString()!]);
      foreach (var member in group.GetProperty("members").EnumerateArray().Select(member => paths[member.GetString()!]))
      {
        if (member.StartsWith("photos/inria_holidays/copydays/strong/", StringComparison.Ordinal))
        {
          pairs.Add((Path.Combine(corpus, member), canonical));
        }
      }
    }

    var strongFolder = Path.Combine(photos, "copydays", "strong");
    Require(pairs.Count == CopyDescriptorResult.StrongTruePairs && pairs.All(pair => File.Exists(pair.Item1)), $"The Copydays photos must be materialized under {strongFolder}.");
    return pairs.OrderBy(pair => pair.Item1, StringComparer.Ordinal);
  }

  private static string[] Sorted(string folder) => Directory.GetFiles(folder, "*.jpg").OrderBy(path => path, StringComparer.Ordinal).ToArray();

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}

internal sealed record CopydaysVariant(int Picture, int Original, string Kind, string? Level);

/// <summary>
/// DISC21 from a folder outside the repository: the queries are the rows of ground_truth.csv, the references every
/// reference_id of it and the first 100,000 files of references/ by ordinal file name. Nothing about a DISC21 file
/// leaves this class but counts: its messages name no file, id or path.
/// </summary>
internal sealed class Disc21Set
{
  public const int ReferenceLimit = 100_000;
  public const string IdMessage = "Every id of the DISC21 ground_truth.csv must be a plain file name.";
  private const string Header = "query_id,reference_id";

  private Disc21Set(string[] queries, string[] references, int[] truth)
  {
    QueryPaths = queries;
    ReferencePaths = references;
    Truth = truth;
  }

  public IReadOnlyList<string> QueryPaths { get; }
  public IReadOnlyList<string> ReferencePaths { get; }

  /// <summary>The index of each query's reference in <see cref="ReferencePaths"/>, or -1 when its row names none.</summary>
  public IReadOnlyList<int> Truth { get; }

  /// <summary>Reads ground_truth.csv, with or without its header line.</summary>
  public static Disc21Set Load(string root)
  {
    var lines = File.ReadAllLines(Path.Combine(root, "ground_truth.csv")).Where(line => line.Trim().Length > 0).ToList();
    if (lines.Count > 0 && lines[0].Trim().Equals(Header, StringComparison.OrdinalIgnoreCase))
    {
      lines.RemoveAt(0);
    }

    var rows = lines.Select(line => line.Split(',')).ToArray();
    Require(rows.Length > 0 && rows.All(row => row.Length == 2 && row[0].Trim().Length > 0), "Every line of the DISC21 ground_truth.csv must be query_id,reference_id.");
    Require(rows.All(row => PlainName(row[0].Trim()) && (row[1].Trim().Length == 0 || PlainName(row[1].Trim()))), IdMessage);
    var first = Directory.EnumerateFiles(Path.Combine(root, "references"), "*.jpg")
            .Select(Path.GetFileNameWithoutExtension)
            .OrderBy(id => id, StringComparer.Ordinal)
            .Take(ReferenceLimit);
    var ids = first.Concat(rows.Select(row => row[1].Trim()).Where(id => id.Length > 0)).Distinct(StringComparer.Ordinal).ToArray();
    var index = ids.Select((id, position) => (id, position)).ToDictionary(item => item.id!, item => item.position, StringComparer.Ordinal);
    var references = ids.Select(id => Path.Combine(root, "references", id + ".jpg")).ToArray();
    Require(references.All(File.Exists), "A reference of the DISC21 ground_truth.csv is missing from its references folder.");
    var queries = rows.Select(row => Path.Combine(root, "queries", row[0].Trim() + ".jpg")).ToArray();
    Require(queries.All(File.Exists), "A query of the DISC21 ground_truth.csv is missing from its queries folder.");
    var truth = rows.Select(row => row[1].Trim().Length == 0 ? -1 : index[row[1].Trim()]).ToArray();
    return new Disc21Set(queries, references, truth);
  }

  /// <summary>An id names a file in its own folder: no folder part, no root, no parent step, no invalid character.</summary>
  private static bool PlainName(string id) =>
          id is not ("." or "..")
          && id.IndexOfAny(new[] { '/', '\\' }) < 0
          && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
          && !Path.IsPathRooted(id)
          && Path.GetFileName(id) == id;

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
