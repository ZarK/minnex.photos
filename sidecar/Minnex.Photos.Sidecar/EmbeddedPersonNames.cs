using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A person or pet name written in a file or its sidecars: a face or pet region, with its box as the
/// centre x, centre y, width and height fractions of the picture as the file's orientation shows it,
/// or a name without a box. The source is <c>file</c>, <c>xmp_sidecar</c>, <c>file:pet</c>,
/// <c>xmp_sidecar:pet</c>, or an osxphotos source for a region, and the tag for a name without a box.
/// </summary>
internal sealed record EmbeddedPersonName(string? Name, string Source, FaceBox? Box);

/// <summary>The names of one minnex item as learning reads them: the face regions of one of its file copies, and the names without a box of all of them.</summary>
internal sealed record EmbeddedItemNames(List<EmbeddedPersonName> Regions, List<string> Tagged);

/// <summary>
/// The person names written in files: read from the evidence document of each revision when metadata
/// is extracted, kept per revision in <c>file_person_names</c>, and read per minnex item by face
/// learning, which resolves them to persons. A name resolves to the person whose name, other name or
/// name found in the files equals it, ignoring letter case.
/// </summary>
/// <remarks>
/// MWG regions (<c>XMP-mwg-rs:Region*</c>) count when their type is Face, Pet, or not given, their
/// unit is normalized, and they have a name and a positive width and height. Pet regions carry a pet
/// source (<see cref="FilePetSource"/> or <see cref="XmpSidecarPetSource"/>) and count as pets, like
/// Apple Photos pet regions. When the XMP sidecars have regions they are used, else the file's own.
/// Region areas are fractions of the picture as stored, so they are turned by the file's EXIF orientation
/// to match the face boxes. Microsoft People region names, IPTC "person in image" and the people of a
/// Google Takeout sidecar are names without a box; a name that a region already carries is not repeated as one.
/// </remarks>
internal static class EmbeddedPersonNames
{
  public const string FileSource = "file";
  public const string XmpSidecarSource = "xmp_sidecar";
  public const string FilePetSource = "file:pet";
  public const string XmpSidecarPetSource = "xmp_sidecar:pet";
  public const string MicrosoftPeopleTag = "XMP-MP:RegionPersonDisplayName";
  public const string PersonInImageTag = "XMP-iptcExt:PersonInImage";
  public const string TakeoutPeopleTag = "takeout:people.name";

  /// <summary>Whether <paramref name="source"/> marks a pet name region (Apple Photos or XMP).</summary>
  public static bool IsPetSource(string source) =>
      source is FilePetSource or XmpSidecarPetSource or OsxPhotosJson.PetNameSource;

  public static LibrarySchemaPart SchemaPart { get; } = new("embedded_person_names", new[]
  {
    """
    -- The person names written in one revision's file and its sidecars. A face region has a box: centre x,
    -- centre y, width and height as fractions of the picture as the file's orientation shows it. A name
    -- without a box has none. source is 'file' or 'xmp_sidecar' for a region, the tag for a name without a box.
    CREATE TABLE IF NOT EXISTS file_person_names (
            revision_id TEXT NOT NULL,
            seq INTEGER NOT NULL CHECK (seq >= 1),
            name TEXT CHECK (name IS NULL OR length(name) > 0),
            source TEXT NOT NULL,
            box_x REAL,
            box_y REAL,
            box_w REAL CHECK (box_w IS NULL OR box_w > 0),
            box_h REAL CHECK (box_h IS NULL OR box_h > 0),
            PRIMARY KEY (revision_id, seq),
            CHECK (name IS NOT NULL OR (box_w IS NOT NULL AND box_h IS NOT NULL))
    ) WITHOUT ROWID;
    """,
    $"CREATE INDEX IF NOT EXISTS idx_file_person_names_pet_source ON file_person_names(revision_id) WHERE source IN ('{FilePetSource}', '{XmpSidecarPetSource}', '{OsxPhotosJson.PetNameSource}');",
    "CREATE INDEX IF NOT EXISTS idx_file_person_names_name_key ON file_person_names(lower(trim(name)), revision_id) WHERE name IS NOT NULL;",
    """
    -- How far the names of the evidence stored before file_person_names existed have been read: the rowid of
    -- file_evidence read up to, and whether every document was read. A new library has nothing to read.
    CREATE TABLE IF NOT EXISTS file_person_name_sweep (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            after_rowid INTEGER NOT NULL,
            done INTEGER NOT NULL CHECK (done IN (0, 1))
    );
    """,
    "INSERT OR IGNORE INTO file_person_name_sweep (id, after_rowid, done) VALUES (1, 0, NOT EXISTS (SELECT 1 FROM file_evidence));",
  }, RevisionTables: new[] { "file_person_names" });

  /// <summary>The key a name is compared by: trimmed, in lower case.</summary>
  public static string Key(string name) => IntentPeopleCommands.ListKey(name);

  /// <summary>The names of an evidence document as text; a document without any name tag is not parsed.</summary>
  public static IReadOnlyList<EmbeddedPersonName> Of(string documentJson)
  {
    if (!documentJson.Contains("Region", StringComparison.Ordinal)
        && !documentJson.Contains(OsxPhotosJson.SchemaPrefix, StringComparison.Ordinal)
        && !documentJson.Contains("PersonInImage", StringComparison.Ordinal)
        && !documentJson.Contains("\"people\"", StringComparison.Ordinal))
    {
      return Array.Empty<EmbeddedPersonName>();
    }

    using var document = JsonDocument.Parse(documentJson);
    return Of(document.RootElement);
  }

  /// <summary>The names of one evidence document: the face regions it uses, then the names without a box, each once.</summary>
  public static IReadOnlyList<EmbeddedPersonName> Of(JsonElement evidence)
  {
    var osxRegions = new List<EmbeddedPersonName>();
    var fileRegions = new List<EmbeddedPersonName>();
    var sidecarRegions = new List<EmbeddedPersonName>();
    var tags = new List<EmbeddedPersonName>();
    var orientation = 1;
    if (evidence.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Object
        && media.TryGetProperty(MetadataEvidenceBuilder.ExiftoolTool, out var exiftool) && FirstObject(exiftool) is { } output)
    {
      var primary = ExiftoolKeys.Primary(output);
      orientation = (int)(Number(primary, "IFD0:Orientation") ?? Number(primary, "XMP-tiff:Orientation") ?? 1);
      AddRegions(primary, FileSource, fileRegions);
      AddTags(primary, tags);
    }

    if (evidence.TryGetProperty("sidecars", out var sidecars) && sidecars.ValueKind == JsonValueKind.Array)
    {
      foreach (var sidecar in sidecars.EnumerateArray())
      {
        if (sidecar.ValueKind != JsonValueKind.Object || !sidecar.TryGetProperty("output", out var sidecarOutput) || FirstObject(sidecarOutput) is not { } value)
        {
          continue;
        }

        if (sidecar.TryGetProperty("type", out var type) && type.ValueEquals("xmp"))
        {
          var primary = ExiftoolKeys.Primary(value);
          AddRegions(primary, XmpSidecarSource, sidecarRegions);
          AddTags(primary, tags);
        }
        else if (value.TryGetProperty("people", out var people) && people.ValueKind == JsonValueKind.Array)
        {
          foreach (var person in people.EnumerateArray())
          {
            if (person.ValueKind == JsonValueKind.Object && person.TryGetProperty("name", out var name) && Text(name) is { } text)
            {
              tags.Add(new EmbeddedPersonName(text, TakeoutPeopleTag, null));
            }
          }
        }
      }
    }

    // What Apple Photos says about the faces comes first; its boxes are of the picture as it shows, so they are not turned.
    foreach (var name in OsxPhotosJson.NamesOf(evidence))
    {
      if (name.Box is null)
      {
        tags.Insert(0, name);
      }
      else
      {
        osxRegions.Add(name);
      }
    }

    var names = new List<EmbeddedPersonName>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    if (osxRegions.Count > 0)
    {
      foreach (var region in osxRegions)
      {
        names.Add(region);
        if (region.Name is not null)
        {
          seen.Add(Key(region.Name));
        }
      }
    }
    else
    {
      foreach (var region in sidecarRegions.Count > 0 ? sidecarRegions : fileRegions)
      {
        names.Add(region with { Box = Upright(region.Box!.Value, orientation) });
        if (region.Name is not null)
        {
          seen.Add(Key(region.Name));
        }
      }
    }

    foreach (var tag in tags)
    {
      if (tag.Name is not null && seen.Add(Key(tag.Name)))
      {
        names.Add(tag);
      }
    }

    return names;
  }

  /// <summary>
  /// A box on the picture as stored, turned to the picture as the EXIF orientation shows it:
  /// 2 and 4 mirror, 3 turns half round, 5 and 7 transpose, 6 turns a quarter clockwise and 8 a quarter anticlockwise.
  /// </summary>
  public static FaceBox Upright(FaceBox box, int orientation) => orientation switch
  {
    2 => box with { CenterX = 1 - box.CenterX },
    3 => box with { CenterX = 1 - box.CenterX, CenterY = 1 - box.CenterY },
    4 => box with { CenterY = 1 - box.CenterY },
    5 => new FaceBox(box.CenterY, box.CenterX, box.Height, box.Width),
    6 => new FaceBox(1 - box.CenterY, box.CenterX, box.Height, box.Width),
    7 => new FaceBox(1 - box.CenterY, 1 - box.CenterX, box.Height, box.Width),
    8 => new FaceBox(box.CenterY, 1 - box.CenterX, box.Height, box.Width),
    _ => box,
  };

  /// <summary>
  /// A box on the upright picture, turned back to the picture as stored: the inverse of <see cref="Upright"/>.
  /// Orientations 2, 3, 4, 5 and 7 are their own inverse; 6 uses the formula of 8 and 8 uses the formula of 6.
  /// </summary>
  public static FaceBox Stored(FaceBox box, int orientation) => orientation switch
  {
    6 => Upright(box, 8),
    8 => Upright(box, 6),
    _ => Upright(box, orientation),
  };

  /// <summary>Replaces the names of a revision on the caller's command and transaction.</summary>
  public static void Replace(SqliteCommand command, string revisionId, IReadOnlyList<EmbeddedPersonName> names)
  {
    FaceRecords.Execute(command, "DELETE FROM file_person_names WHERE revision_id = $revision;", ("$revision", revisionId));
    for (var index = 0; index < names.Count; index++)
    {
      var name = names[index];
      FaceRecords.Execute(
          command,
          """
          INSERT INTO file_person_names (revision_id, seq, name, source, box_x, box_y, box_w, box_h)
          VALUES ($revision, $seq, $name, $source, $x, $y, $w, $h);
          """,
          ("$revision", revisionId),
          ("$seq", index + 1),
          ("$name", (object?)name.Name ?? DBNull.Value),
          ("$source", name.Source),
          ("$x", name.Box?.CenterX),
          ("$y", name.Box?.CenterY),
          ("$w", name.Box?.Width),
          ("$h", name.Box?.Height));
    }
  }

  /// <summary>
  /// The names of every active minnex item that has any, from the current revision of each of its file
  /// copies. The face regions come from one copy: the one whose revision the minnex item shows (its faces
  /// were detected there), else the first other copy with regions. Names without a box come from every
  /// copy, each once.
  /// </summary>
  public static Dictionary<string, EmbeddedItemNames> ReadItems(SqliteConnection connection)
  {
    var items = new Dictionary<string, EmbeddedItemNames>(StringComparer.Ordinal);
    // Per minnex item, the copy whose regions it uses so far, and whether that copy's revision is the one it shows.
    var regionCopy = new Dictionary<string, (string CopyId, bool Shown)>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.minnex_item_id, c.id, n.revision_id = m.shown_revision_id, n.name, n.source, n.box_x, n.box_y, n.box_w, n.box_h
        FROM file_person_names AS n
        JOIN file_copy_revisions AS r ON r.id = n.revision_id
        JOIN file_copies AS c ON c.id = r.file_copy_id AND c.active_revision_id = n.revision_id
        JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active'
        WHERE n.name IS NOT NULL
        ORDER BY n.revision_id, n.seq;
        """;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var itemId = reader.GetString(0);
      if (!items.TryGetValue(itemId, out var names))
      {
        names = new EmbeddedItemNames(new List<EmbeddedPersonName>(), new List<string>());
        items[itemId] = names;
      }

      var name = reader.GetString(3);
      if (reader.IsDBNull(5))
      {
        if (!names.Tagged.Exists(tag => Key(tag) == Key(name)))
        {
          names.Tagged.Add(name);
        }

        continue;
      }

      var copy = (CopyId: reader.GetString(1), Shown: !reader.IsDBNull(2) && reader.GetInt64(2) == 1);
      if (regionCopy.TryGetValue(itemId, out var chosen) && chosen.CopyId != copy.CopyId)
      {
        // Another copy's regions: they replace the chosen ones when this copy is shown, or neither is and it comes first.
        if (chosen.Shown || (!copy.Shown && string.CompareOrdinal(copy.CopyId, chosen.CopyId) > 0))
        {
          continue;
        }

        names.Regions.Clear();
      }

      regionCopy[itemId] = copy;
      names.Regions.Add(new EmbeddedPersonName(name, reader.GetString(4), new FaceBox(reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(7), reader.GetDouble(8))));
    }

    return items;
  }

  /// <summary>
  /// The person each name key stands for: an active person's name, then another name of a person, then
  /// the name a person was created from in the files, then the name of a person merged into another or
  /// of a person made from the files that is no longer active (so a creation the user undid stays undone).
  /// A creation an undone import took back (<see cref="ImportUndo.TakeBackOrphanedPersons(SqliteConnection, SqliteTransaction, DateTimeOffset)"/>)
  /// stands for nothing: a later file with the name makes the person again. Earlier persons win among
  /// equals. A merged person is resolved to the person it went into by the reader. A pet's names come
  /// last, after every name of a person, so a person named as a pet is never taken for it: a name only a
  /// pet has stands for the pet, whose regions name animal faces, and a file that names it does not make a
  /// person of that name.
  /// </summary>
  public static Dictionary<string, string> PersonsByName(SqliteConnection connection, IReadOnlyDictionary<string, PersonRecord> persons)
  {
    var byName = new Dictionary<string, string>(StringComparer.Ordinal);
    bool IsPet(string personId) => persons.TryGetValue(personId, out var person) && person.IsPet;
    foreach (var person in persons.Values)
    {
      if (person.Active && person.Name is { } name)
      {
        byName.TryAdd(Key(name), person.Id);
      }
    }

    var petAliases = new List<(string Key, string PetId)>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT person_id, alias_key FROM person_aliases ORDER BY person_id, alias_key;
          """;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        if (IsPet(reader.GetString(0)))
        {
          petAliases.Add((reader.GetString(1), reader.GetString(0)));
        }
        else
        {
          byName.TryAdd(reader.GetString(1), reader.GetString(0));
        }
      }
    }

    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT c.person_id, json_extract(c.after, '$')
          FROM intent_changes AS c
          JOIN intent_change_sets AS s ON s.id = c.change_set_id
          WHERE c.target_kind = 'person' AND c.field = 'name' AND s.command IN ('people.create', 'pets.create') AND s.origin = 'engine'
            AND NOT EXISTS (SELECT 1 FROM intent_change_sets AS back WHERE back.reverts_change_set_id = s.id AND back.command = $takeBack)
          ORDER BY c.rowid;
          """;
      command.Parameters.AddWithValue("$takeBack", ImportUndo.TakeBackCommand);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
        {
          // The name a pet was made from in the files stays its own through renaming, after every name of a person.
          if (IsPet(reader.GetString(0)))
          {
            petAliases.Add((Key(reader.GetString(1)), reader.GetString(0)));
          }
          else
          {
            byName.TryAdd(Key(reader.GetString(1)), reader.GetString(0));
          }
        }
      }
    }

    foreach (var person in persons.Values)
    {
      if (person.Name is { } name && !person.IsPet && (person.MergedInto is not null || person.CreatedBy == "embedded_name"))
      {
        byName.TryAdd(Key(name), person.Id);
      }
    }

    foreach (var person in persons.Values)
    {
      if (person.IsPet && person.Exists && person.Name is { } name)
      {
        byName.TryAdd(Key(name), person.Id);
      }
    }

    foreach (var (key, petId) in petAliases)
    {
      byName.TryAdd(key, petId);
    }

    return byName;
  }

  /// <summary>
  /// The names no person stands for, each once (letter case ignored, first spelling kept), that a person can be named.
  /// A name that only pet regions (Apple Photos or XMP) carry is a pet's (<see cref="UnknownPets"/>), not a person's.
  /// </summary>
  public static List<string> Unknown(IEnumerable<EmbeddedItemNames> items, IReadOnlyDictionary<string, string> byName) =>
      Unnamed(items, byName, pets: false);

  /// <summary>The names no person or pet stands for that only pet regions (Apple Photos or XMP) carry, each once.</summary>
  public static List<string> UnknownPets(IEnumerable<EmbeddedItemNames> items, IReadOnlyDictionary<string, string> byName) =>
      Unnamed(items, byName, pets: true);

  private static List<string> Unnamed(IEnumerable<EmbeddedItemNames> items, IReadOnlyDictionary<string, string> byName, bool pets)
  {
    var all = items.ToList();
    var petRegionKeys = new HashSet<string>(StringComparer.Ordinal);
    var notPets = new HashSet<string>(StringComparer.Ordinal);
    foreach (var item in all)
    {
      foreach (var region in item.Regions)
      {
        if (region.Name is not { } regionName)
        {
          continue;
        }

        if (IsPetSource(region.Source))
        {
          petRegionKeys.Add(Key(regionName));
        }
        else
        {
          notPets.Add(Key(regionName));
        }
      }
    }

    foreach (var item in all)
    {
      foreach (var name in item.Tagged)
      {
        var key = Key(name);
        if (!petRegionKeys.Contains(key))
        {
          notPets.Add(key);
        }
      }
    }

    var unknown = new List<string>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var item in all)
    {
      foreach (var name in item.Regions.Select(region => region.Name).OfType<string>().Concat(item.Tagged))
      {
        var key = Key(name);
        if (key.Length > 0 && name.Length <= IntentPeopleCommands.MaxNameLength && !byName.ContainsKey(key) && notPets.Contains(key) != pets && seen.Add(key))
        {
          unknown.Add(name.Trim());
        }
      }
    }

    return unknown;
  }

  /// <summary>
  /// The minnex items whose names include a pet region (Apple Photos or XMP) or a name without a box that stands
  /// for a pet, by the pet the name stands for: the photos that are with the pet because the file or Apple Photos
  /// metadata says so.
  /// </summary>
  public static Dictionary<string, List<string>> PetItems(IReadOnlyDictionary<string, EmbeddedItemNames> items, IReadOnlyDictionary<string, string> byName, Func<string, bool> isPet)
  {
    var photos = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    void Add(string petId, string itemId)
    {
      if (!photos.TryGetValue(petId, out var list))
      {
        list = new List<string>();
        photos[petId] = list;
      }

      if (!list.Contains(itemId))
      {
        list.Add(itemId);
      }
    }

    foreach (var (itemId, names) in items)
    {
      foreach (var region in names.Regions)
      {
        if (region.Name is { } regionName && IsPetSource(region.Source) && byName.TryGetValue(Key(regionName), out var petId) && isPet(petId))
        {
          Add(petId, itemId);
        }
      }

      foreach (var name in names.Tagged)
      {
        if (byName.TryGetValue(Key(name), out var petId) && isPet(petId))
        {
          Add(petId, itemId);
        }
      }
    }

    return photos;
  }

  private static void AddRegions(JsonElement output, string source, List<EmbeddedPersonName> regions)
  {
    var xs = Values(output, "XMP-mwg-rs:RegionAreaX");
    var ys = Values(output, "XMP-mwg-rs:RegionAreaY");
    var ws = Values(output, "XMP-mwg-rs:RegionAreaW");
    var hs = Values(output, "XMP-mwg-rs:RegionAreaH");
    var names = Values(output, "XMP-mwg-rs:RegionName");
    var types = Values(output, "XMP-mwg-rs:RegionType");
    var units = Values(output, "XMP-mwg-rs:RegionAreaUnit");
    for (var index = 0; index < xs.Count; index++)
    {
      var type = index < types.Count ? Text(types[index]) : null;
      var unit = index < units.Count ? Text(units[index]) : null;
      var name = index < names.Count ? Text(names[index]) : null;
      var w = index < ws.Count ? Number(ws[index]) : null;
      var h = index < hs.Count ? Number(hs[index]) : null;
      var isPet = type is not null && type.Equals("Pet", StringComparison.OrdinalIgnoreCase);
      if ((!isPet && type is not null && !type.Equals("Face", StringComparison.OrdinalIgnoreCase))
          || (unit is not null && !unit.Equals("normalized", StringComparison.OrdinalIgnoreCase))
          || w is not > 0 || h is not > 0
          || Number(xs[index]) is not { } x || index >= ys.Count || Number(ys[index]) is not { } y)
      {
        continue;
      }

      var regionSource = !isPet ? source : source == FileSource ? FilePetSource : XmpSidecarPetSource;
      regions.Add(new EmbeddedPersonName(name, regionSource, new FaceBox(x, y, w.Value, h.Value)));
    }
  }

  private static void AddTags(JsonElement output, List<EmbeddedPersonName> tags)
  {
    foreach (var tag in new[] { MicrosoftPeopleTag, PersonInImageTag })
    {
      foreach (var value in Values(output, tag))
      {
        if (Text(value) is { } name)
        {
          tags.Add(new EmbeddedPersonName(name, tag, null));
        }
      }
    }
  }

  /// <summary>The object of an exiftool output kept in an evidence document: the object itself, or the first of a list.</summary>
  internal static JsonElement? FirstObject(JsonElement value) => value.ValueKind switch
  {
    JsonValueKind.Object => value,
    JsonValueKind.Array => value.EnumerateArray().FirstOrDefault(entry => entry.ValueKind == JsonValueKind.Object) is { ValueKind: JsonValueKind.Object } first ? first : null,
    _ => null,
  };

  /// <summary>The values of a tag: a list's entries, or the one value.</summary>
  private static List<JsonElement> Values(JsonElement output, string key) =>
      !output.TryGetProperty(key, out var value) ? new List<JsonElement>()
      : value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList()
      : new List<JsonElement> { value };

  private static string? Text(JsonElement value) =>
      value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text ? text : null;

  /// <summary>A number, or a number exiftool wrote as text to keep its digits.</summary>
  private static double? Number(JsonElement value) => value.ValueKind switch
  {
    JsonValueKind.Number => value.GetDouble(),
    JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
    _ => null,
  };

  private static double? Number(JsonElement output, string key) =>
      output.TryGetProperty(key, out var value) ? Number(value) : null;
}

/// <summary>
/// Reads the names of the evidence stored before <c>file_person_names</c> existed, a batch of documents
/// at a time, in the background; the extraction stage writes the names of every document it stores.
/// </summary>
internal static class EmbeddedNameSweep
{
  /// <summary>How many evidence documents one pass reads and one write transaction holds.</summary>
  public const int DocumentsPerPass = 500;

  /// <summary>
  /// Reads the next batch of documents and stores their names, unless a document changed since it was
  /// read (the extraction stage wrote its names then). Returns whether every document has been read,
  /// and how many this pass read.
  /// </summary>
  public static (bool Done, int Read) FillNext(string databasePath)
  {
    long after;
    var read = new List<(long Rowid, string RevisionId, long Version, IReadOnlyList<EmbeddedPersonName> Names)>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT after_rowid, done FROM file_person_name_sweep WHERE id = 1;";
      using (var reader = command.ExecuteReader())
      {
        if (!reader.Read() || reader.GetInt64(1) == 1)
        {
          return (true, 0);
        }

        after = reader.GetInt64(0);
      }

      command.CommandText = """
          SELECT rowid, revision_id, evidence_version, json(doc) FROM file_evidence
          WHERE rowid > $after ORDER BY rowid LIMIT $limit;
          """;
      command.Parameters.AddWithValue("$after", after);
      command.Parameters.AddWithValue("$limit", DocumentsPerPass);
      using var documents = command.ExecuteReader();
      while (documents.Read())
      {
        read.Add((documents.GetInt64(0), documents.GetString(1), documents.GetInt64(2), EmbeddedPersonNames.Of(documents.GetString(3))));
      }
    }

    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Pipeline))
    using (var connection = PipelineSqlite.OpenInteractiveWriter(databasePath))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      foreach (var (_, revisionId, version, names) in read)
      {
        var now = FaceRecords.Scalar(command, "SELECT evidence_version FROM file_evidence WHERE revision_id = $revision;", ("$revision", revisionId));
        if (now is long current && current == version)
        {
          EmbeddedPersonNames.Replace(command, revisionId, names);
        }
      }

      FaceRecords.Execute(
          command,
          "UPDATE file_person_name_sweep SET after_rowid = $after, done = $done WHERE id = 1;",
          ("$after", read.Count > 0 ? read[^1].Rowid : after),
          ("$done", read.Count < DocumentsPerPass ? 1L : 0L));
      transaction.Commit();
      PipelineSqlite.NoteCommit(connection, databasePath);
    }

    PipelineSqlite.CheckpointInBackgroundIfDue(databasePath);
    return (read.Count < DocumentsPerPass, read.Count);
  }
}
