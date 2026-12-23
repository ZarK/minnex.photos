using System.Globalization;
using System.Text;
using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What learning found for one face, as <c>face_people</c> stores it.</summary>
internal sealed record FacePeopleRow(
    string? Owner,
    string? OwnerBy,
    string? Suggestion,
    double? SuggestionScore,
    double? Stranger,
    string? Group,
    bool? GroupWeak,
    string? Twin,
    double? FitLikeness,
    string? FitOther,
    double? FitOtherLikeness,
    string? FitBand)
{
  public bool IsEmpty => Owner is null && Suggestion is null && Stranger is null && Group is null && Twin is null && FitLikeness is null;
}

/// <summary>
/// A person's average face and face counts, as <c>person_faces</c> stores them, with the embedding model of the
/// person's learning set: a pet's average has the values of the animal model.
/// </summary>
internal sealed record PersonFacesRow(float[]? Average, int ReferenceCount, int FaceCount, string? Model = null)
{
  public bool SameAs(PersonFacesRow? other) =>
      other is not null
      && (Model ?? DetectFacesStageExecutor.EmbeddingModelId) == (other.Model ?? DetectFacesStageExecutor.EmbeddingModelId)
      && ReferenceCount == other.ReferenceCount
      && FaceCount == other.FaceCount
      && (Average is null ? other.Average is null : other.Average is not null && Average.AsSpan().SequenceEqual(other.Average));
}

/// <summary>
/// What the derived face tables hold now, as the people service last wrote them: the values each
/// write is compared with, so only what changed is written. A row whose stored value is not known
/// holds an unknown marker (<see cref="UnknownFace"/>, <see cref="UnknownItemPeople"/>,
/// <see cref="UnknownPersonFaces"/>), which no learning state equals, so the next writes write it.
/// </summary>
internal sealed class PeopleBaseline
{
  public static readonly FacePeopleRow UnknownFace = new("\0", null, null, null, null, null, null, null, null, null, null, null);

  public const string UnknownItemPeople = "\0";

  public static readonly PersonFacesRow UnknownPersonFaces = new(null, -1, -1);

  public Dictionary<string, FacePeopleRow> Faces { get; } = new(StringComparer.Ordinal);

  /// <summary>By minnex item: its persons as "person id:faced:unmatched" joined by "|", in person id order.</summary>
  public Dictionary<string, string> ItemPeople { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, PersonFacesRow> PersonFaces { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, AutomaticNameRow> Names { get; } = new(StringComparer.Ordinal);

  public FaceCalibrationResult? Calibration { get; set; }

  public int CalibrationReferences { get; set; }

  public static PeopleBaseline Load(SqliteConnection connection, string embeddingModel)
  {
    var baseline = new PeopleBaseline();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT face_id, owner_person_id, owner_by, suggestion_person_id, suggestion_score, stranger_score, group_face_id, group_weak,
                 twin_face_id, fit_likeness, fit_other_person_id, fit_other_likeness, fit_band
          FROM face_people;
          """;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        baseline.Faces[reader.GetString(0)] = new FacePeopleRow(
            Text(reader, 1),
            Text(reader, 2),
            Text(reader, 3),
            Real(reader, 4),
            Real(reader, 5),
            Text(reader, 6),
            reader.IsDBNull(7) ? null : reader.GetInt64(7) == 1,
            Text(reader, 8),
            Real(reader, 9),
            Text(reader, 10),
            Real(reader, 11),
            Text(reader, 12));
      }
    }

    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT minnex_item_id, person_id, faced, unmatched_region FROM item_people ORDER BY minnex_item_id, person_id;";
      using var reader = command.ExecuteReader();
      var rows = new Dictionary<string, List<(string Person, bool Faced, bool UnmatchedRegion)>>(StringComparer.Ordinal);
      while (reader.Read())
      {
        if (!rows.TryGetValue(reader.GetString(0), out var list))
        {
          list = new List<(string, bool, bool)>();
          rows[reader.GetString(0)] = list;
        }

        list.Add((reader.GetString(1), reader.GetInt64(2) == 1, reader.GetInt64(3) == 1));
      }

      foreach (var (item, list) in rows)
      {
        baseline.ItemPeople[item] = Encode(list);
      }
    }

    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT person_id, average, reference_count, face_count, model FROM person_faces WHERE model IN ($model, $animals);";
      command.Parameters.AddWithValue("$model", embeddingModel);
      command.Parameters.AddWithValue("$animals", DetectPetsStageExecutor.EmbeddingModelId);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        baseline.PersonFaces[reader.GetString(0)] = new PersonFacesRow(
            reader.IsDBNull(1) ? null : Floats((byte[])reader.GetValue(1)),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetString(4));
      }
    }

    foreach (var name in PeopleInputs.ReadAutomaticNames(connection))
    {
      baseline.Names[name.FaceId] = name;
    }

    if (PeopleInputs.ReadCalibration(connection, embeddingModel) is { } calibration)
    {
      baseline.Calibration = calibration.Result;
      baseline.CalibrationReferences = calibration.ReferenceFaces;
    }

    return baseline;
  }

  public static string Encode(IEnumerable<(string Person, bool Faced, bool UnmatchedRegion)> people) =>
      string.Join('|', people.OrderBy(entry => entry.Person, StringComparer.Ordinal).Select(entry => $"{entry.Person}:{(entry.Faced ? '1' : '0')}:{(entry.UnmatchedRegion ? '1' : '0')}"));

  public static float[] Floats(byte[] blob)
  {
    var values = new float[blob.Length / sizeof(float)];
    Buffer.BlockCopy(blob, 0, values, 0, blob.Length);
    return values;
  }

  public static byte[] Blob(ReadOnlySpan<float> values)
  {
    var blob = new byte[values.Length * sizeof(float)];
    for (var index = 0; index < values.Length; index++)
    {
      BitConverter.TryWriteBytes(blob.AsSpan(index * sizeof(float)), values[index]);
    }

    return blob;
  }

  private static string? Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

  private static double? Real(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
}

/// <summary>
/// The writes that bring the derived face tables to a learning state: only the rows that differ
/// from the baseline. Each write records the baseline value it was computed from; once committed,
/// the baseline takes the new value only where it still holds that value, so a later write of the
/// same row that committed first is never taken back.
/// </summary>
internal sealed class PeopleWrites
{
  private readonly List<Write> writes = new();
  private readonly HashSet<string> changedItems = new(StringComparer.Ordinal);
  private readonly HashSet<string> changedPersons = new(StringComparer.Ordinal);

  private PeopleWrites()
  {
  }

  public int Count => writes.Count;

  /// <summary>The minnex items whose people changed.</summary>
  public IReadOnlyCollection<string> ChangedItems => changedItems;

  /// <summary>The persons whose faces, averages or counts changed.</summary>
  public IReadOnlyCollection<string> ChangedPersons => changedPersons;

  public int AutomaticNamesAdded { get; private set; }

  /// <summary>The version of the learning state the writes were computed from (<see cref="PeopleService.Version"/>).</summary>
  public long StateVersion { get; init; }

  /// <summary>The writes that take the tables from the baseline to the learning state.</summary>
  public static PeopleWrites Between(PeopleGeneration generation, PeopleBaseline baseline, FaceCalibrationResult? calibration, int calibrationReferences, string now, long stateVersion = 0)
  {
    var result = new PeopleWrites { StateVersion = stateVersion };
    var session = generation.Session;
    var groups = new (int Key, bool Weak)?[generation.FaceIds.Length];
    foreach (var group in session.Groups)
    {
      for (var index = 0; index < group.Faces.Length; index++)
      {
        groups[group.Faces[index]] = (group.Key, group.Weak[index]);
      }
    }

    var present = new HashSet<string>(StringComparer.Ordinal);
    var faceCounts = new int[generation.Persons.Count];
    for (var row = 0; row < generation.FaceIds.Length; row++)
    {
      var faceId = generation.FaceIds[row];
      if (faceId.Length == 0)
      {
        continue;
      }

      present.Add(faceId);
      var owner = session.Owner[row];
      if (owner >= 0 && owner < faceCounts.Length)
      {
        faceCounts[owner]++;
      }

      var fit = generation.Fits[row];
      var twin = generation.TwinSet.Length > row && generation.TwinSize[generation.TwinSet[row]] > 1 ? generation.FaceIds[generation.TwinSet[row]] : null;
      var suggestion = session.SuggestionPerson[row];
      var group = groups[row];
      var now1 = new FacePeopleRow(
          owner >= 0 ? generation.PersonId(owner) : null,
          owner >= 0 ? OwnerBy(session.OwnerSource[row]) : null,
          suggestion >= 0 ? generation.PersonId(suggestion) : null,
          suggestion >= 0 ? session.SuggestionScore[row] : null,
          session.IsLookAlikeSetAside(row) ? session.LookAlikeScore[row] : null,
          group is { } g ? generation.FaceIds[g.Key] : null,
          group?.Weak,
          twin,
          fit?.Likeness,
          fit is { OtherPerson: >= 0 } withOther ? generation.PersonId(withOther.OtherPerson) : null,
          fit is { OtherPerson: >= 0 } other ? other.OtherLikeness : null,
          fit is { } f ? BandKey(f.Band) : null);
      var before = baseline.Faces.GetValueOrDefault(faceId);
      if ((before is null && now1.IsEmpty) || now1 == before)
      {
        continue;
      }

      result.writes.Add(new FaceWrite(faceId, now1.IsEmpty ? null : now1, before));
    }

    foreach (var faceId in baseline.Faces.Keys)
    {
      if (!present.Contains(faceId))
      {
        // The face went; detection removed its row.
        result.writes.Add(new ForgetFace(faceId, baseline.Faces[faceId]));
      }
    }

    for (var item = 1; item < session.Items.Count; item++)
    {
      var people = session.ItemPeople[item];
      var itemId = generation.ItemId(item);
      var encoded = PeopleBaseline.Encode(people.Select(presence => (generation.PersonId(presence.Person)!, presence.Faced, presence.UnmatchedRegion)));
      var before = baseline.ItemPeople.GetValueOrDefault(itemId);
      if ((before ?? string.Empty) == encoded)
      {
        continue;
      }

      result.writes.Add(new ItemWrite(itemId, encoded.Length == 0 ? null : encoded, before));
      result.changedItems.Add(itemId);
    }

    for (var person = 0; person < generation.Persons.Count && person < session.Persons.Count; person++)
    {
      var personId = generation.PersonId(person)!;
      var references = session.Averages.ReferenceCount(person);
      var faces = faceCounts[person];
      var before = baseline.PersonFaces.GetValueOrDefault(personId);
      if (references == 0 && faces == 0 && before is null)
      {
        continue;
      }

      // A pet's average has the values of the animal model; the values past them are zero.
      var animal = generation.Person(person)?.Learning.Pet == true;
      var average = references > 0 ? session.Averages.Average(person) : [];
      var row = new PersonFacesRow(
          references > 0 ? (animal ? average[..FaceLearningSet.AnimalDimensions] : average).ToArray() : null,
          references,
          faces,
          animal ? DetectPetsStageExecutor.EmbeddingModelId : DetectFacesStageExecutor.EmbeddingModelId);
      if (row.SameAs(before))
      {
        continue;
      }

      result.writes.Add(new PersonWrite(personId, references == 0 && faces == 0 ? null : row, before));
      result.changedPersons.Add(personId);
    }

    var named = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (row, name) in session.AutomaticNames)
    {
      var faceId = generation.FaceIds[row];
      if (faceId.Length == 0 || generation.PersonId(name.Person) is not { } personId)
      {
        continue;
      }

      named.Add(faceId);
      var value = new AutomaticNameRow(faceId, personId, name.Rule == AutomaticNamingRule.ByNeighbours ? "a" : "b", name.Likeness, name.Margin, name.Pass);
      var before = baseline.Names.GetValueOrDefault(faceId);
      if (before is not null && before.PersonId == value.PersonId && before.Rule == value.Rule)
      {
        continue;
      }

      result.writes.Add(new NameWrite(value, before, generation.EmbeddingModel));
      result.AutomaticNamesAdded += before is null ? 1 : 0;
    }

    foreach (var (faceId, before) in baseline.Names)
    {
      // A stored name of a face that went, or that the learning state no longer holds.
      if (!named.Contains(faceId))
      {
        result.writes.Add(new NameWrite(null, before, generation.EmbeddingModel, faceId));
      }
    }

    if (calibration is not null && (baseline.Calibration != calibration || baseline.CalibrationReferences != calibrationReferences))
    {
      result.writes.Add(new CalibrationWrite(generation.EmbeddingModel, calibration, calibrationReferences, baseline.Calibration));
    }

    result.Now = now;
    return result;
  }

  private string Now { get; set; } = string.Empty;

  /// <summary>Applies writes <paramref name="start"/> .. <paramref name="start"/> + <paramref name="count"/> − 1 on the caller's command and transaction.</summary>
  public void Apply(SqliteCommand command, int start, int count)
  {
    for (var index = start; index < start + count && index < writes.Count; index++)
    {
      writes[index].Apply(command, Now);
    }
  }

  public void Apply(SqliteCommand command) => Apply(command, 0, writes.Count);

  /// <summary>
  /// Takes committed writes into the baseline, where it still holds the value each was computed
  /// from. Where another write of the same row was taken in first, the two committed in an order
  /// this cannot know, so the row is marked unknown; returns false then, and the caller writes again.
  /// </summary>
  public bool Committed(PeopleBaseline baseline, int start, int count)
  {
    var clean = true;
    lock (baseline)
    {
      for (var index = start; index < start + count && index < writes.Count; index++)
      {
        clean &= writes[index].Commit(baseline);
      }
    }

    return clean;
  }

  public bool Committed(PeopleBaseline baseline) => Committed(baseline, 0, writes.Count);

  private static string OwnerBy(FaceOwnerSource source) => source switch
  {
    FaceOwnerSource.User => "user",
    FaceOwnerSource.Metadata => "metadata",
    _ => "auto",
  };

  public static string BandKey(FaceFitBand band) => band switch
  {
    FaceFitBand.LookAgain => "look",
    FaceFitBand.Probably => "maybe",
    FaceFitBand.NamedForYou => "auto",
    _ => "sure",
  };

  private abstract record Write
  {
    public abstract void Apply(SqliteCommand command, string now);

    /// <summary>Takes the write into the baseline; false when the baseline no longer held the value it was computed from.</summary>
    public abstract bool Commit(PeopleBaseline baseline);
  }

  private sealed record FaceWrite(string FaceId, FacePeopleRow? Row, FacePeopleRow? Before) : Write
  {
    public override void Apply(SqliteCommand command, string now)
    {
      if (Row is null)
      {
        FaceRecords.Execute(command, "DELETE FROM face_people WHERE face_id = $id;", ("$id", FaceId));
        return;
      }

      // Only a face that is still detected keeps a row, and group/twin references name only current faces.
      FaceRecords.Execute(
          command,
          """
          INSERT INTO face_people (face_id, owner_person_id, owner_by, suggestion_person_id, suggestion_score, stranger_score, group_face_id,
                                   group_weak, twin_face_id, fit_likeness, fit_other_person_id, fit_other_likeness, fit_band, updated_at)
          SELECT $id, $owner, $by, $suggestion, $score, $stranger,
                 CASE WHEN $group IS NOT NULL AND EXISTS (SELECT 1 FROM faces WHERE id = $group AND state = 'current') THEN $group END,
                 CASE WHEN $group IS NOT NULL AND EXISTS (SELECT 1 FROM faces WHERE id = $group AND state = 'current') THEN $weak END,
                 CASE WHEN $twin IS NOT NULL AND EXISTS (SELECT 1 FROM faces WHERE id = $twin AND state = 'current') THEN $twin END,
                 $fit, $other, $otherFit, $band, $now
          WHERE EXISTS (SELECT 1 FROM faces WHERE id = $id AND state = 'current')
          ON CONFLICT (face_id) DO UPDATE SET
              owner_person_id = excluded.owner_person_id, owner_by = excluded.owner_by, suggestion_person_id = excluded.suggestion_person_id,
              suggestion_score = excluded.suggestion_score, stranger_score = excluded.stranger_score, group_face_id = excluded.group_face_id,
              group_weak = excluded.group_weak, twin_face_id = excluded.twin_face_id, fit_likeness = excluded.fit_likeness,
              fit_other_person_id = excluded.fit_other_person_id, fit_other_likeness = excluded.fit_other_likeness,
              fit_band = excluded.fit_band, updated_at = excluded.updated_at;
          """,
          ("$id", FaceId),
          ("$owner", Row.Owner),
          ("$by", Row.OwnerBy),
          ("$suggestion", Row.Suggestion),
          ("$score", Row.SuggestionScore),
          ("$stranger", Row.Stranger),
          ("$group", Row.Group),
          ("$weak", Row.GroupWeak is null ? null : Row.GroupWeak.Value ? 1L : 0L),
          ("$twin", Row.Twin),
          ("$fit", Row.FitLikeness),
          ("$other", Row.FitOther),
          ("$otherFit", Row.FitOtherLikeness),
          ("$band", Row.FitBand),
          ("$now", now));
    }

    public override bool Commit(PeopleBaseline baseline)
    {
      if (baseline.Faces.GetValueOrDefault(FaceId) != Before)
      {
        baseline.Faces[FaceId] = PeopleBaseline.UnknownFace;
        return false;
      }

      if (Row is null)
      {
        baseline.Faces.Remove(FaceId);
      }
      else
      {
        baseline.Faces[FaceId] = Row;
      }

      return true;
    }
  }

  private sealed record ForgetFace(string FaceId, FacePeopleRow Before) : Write
  {
    public override void Apply(SqliteCommand command, string now)
    {
    }

    public override bool Commit(PeopleBaseline baseline)
    {
      // Nothing was written: detection removed the row with the face.
      if (baseline.Faces.GetValueOrDefault(FaceId) == Before)
      {
        baseline.Faces.Remove(FaceId);
      }

      return true;
    }
  }

  private sealed record ItemWrite(string MinnexItemId, string? Encoded, string? Before) : Write
  {
    /// <summary>
    /// Writes the persons of a minnex item that is still in the library: one merged away or taken out since the
    /// learning state read it gets no rows back. The people service writes outside the engine writer too.
    /// </summary>
    public override void Apply(SqliteCommand command, string now)
    {
      FaceRecords.Execute(command, "DELETE FROM item_people WHERE minnex_item_id = $item;", ("$item", MinnexItemId));
      if (Encoded is null)
      {
        return;
      }

      foreach (var entry in Encoded.Split('|'))
      {
        var secondColon = entry.LastIndexOf(':');
        var firstColon = entry.LastIndexOf(':', secondColon - 1);
        FaceRecords.Execute(
            command,
            """
            INSERT INTO item_people (minnex_item_id, person_id, faced, unmatched_region)
            SELECT $item, $person, $faced, $unmatched WHERE EXISTS (SELECT 1 FROM minnex_items WHERE id = $item);
            """,
            ("$item", MinnexItemId),
            ("$person", entry[..firstColon]),
            ("$faced", entry[(firstColon + 1)..secondColon] == "1" ? 1L : 0L),
            ("$unmatched", entry[(secondColon + 1)..] == "1" ? 1L : 0L));
      }
    }

    public override bool Commit(PeopleBaseline baseline)
    {
      if (baseline.ItemPeople.GetValueOrDefault(MinnexItemId) != Before)
      {
        baseline.ItemPeople[MinnexItemId] = PeopleBaseline.UnknownItemPeople;
        return false;
      }

      if (Encoded is null)
      {
        baseline.ItemPeople.Remove(MinnexItemId);
      }
      else
      {
        baseline.ItemPeople[MinnexItemId] = Encoded;
      }

      return true;
    }
  }

  private sealed record PersonWrite(string PersonId, PersonFacesRow? Row, PersonFacesRow? Before) : Write
  {
    public override void Apply(SqliteCommand command, string now)
    {
      if (Row is null)
      {
        FaceRecords.Execute(command, "DELETE FROM person_faces WHERE person_id = $id;", ("$id", PersonId));
        return;
      }

      FaceRecords.Execute(
          command,
          """
          INSERT INTO person_faces (person_id, model, average, reference_count, face_count, updated_at)
          VALUES ($id, $model, $average, $references, $faces, $now)
          ON CONFLICT (person_id) DO UPDATE SET model = excluded.model, average = excluded.average,
              reference_count = excluded.reference_count, face_count = excluded.face_count, updated_at = excluded.updated_at;
          """,
          ("$id", PersonId),
          ("$model", Row.Model ?? DetectFacesStageExecutor.EmbeddingModelId),
          ("$average", Row.Average is null ? null : PeopleBaseline.Blob(Row.Average)),
          ("$references", Row.ReferenceCount),
          ("$faces", Row.FaceCount),
          ("$now", now));
    }

    public override bool Commit(PeopleBaseline baseline)
    {
      var held = baseline.PersonFaces.GetValueOrDefault(PersonId);
      if (!ReferenceEquals(held, Before))
      {
        baseline.PersonFaces[PersonId] = PeopleBaseline.UnknownPersonFaces;
        return false;
      }

      if (Row is null)
      {
        baseline.PersonFaces.Remove(PersonId);
      }
      else
      {
        baseline.PersonFaces[PersonId] = Row;
      }

      return true;
    }
  }

  private sealed record NameWrite(AutomaticNameRow? Name, AutomaticNameRow? Before, string Model, string? ForgottenFaceId = null) : Write
  {
    public override void Apply(SqliteCommand command, string now)
    {
      if (Name is null)
      {
        FaceRecords.Execute(command, "DELETE FROM face_automatic_names WHERE face_id = $id;", ("$id", ForgottenFaceId ?? Before!.FaceId));
        return;
      }

      FaceRecords.Execute(
          command,
          """
          INSERT INTO face_automatic_names (face_id, person_id, rule, likeness, margin, model, pass, created_at)
          SELECT $id, $person, $rule, $likeness, $margin, $model, $pass, $now
          WHERE EXISTS (SELECT 1 FROM faces WHERE id = $id AND state = 'current')
          ON CONFLICT (face_id) DO UPDATE SET person_id = excluded.person_id, rule = excluded.rule, likeness = excluded.likeness,
              margin = excluded.margin, model = excluded.model, pass = excluded.pass, created_at = excluded.created_at;
          """,
          ("$id", Name.FaceId),
          ("$person", Name.PersonId),
          ("$rule", Name.Rule),
          ("$likeness", (double)Name.Likeness),
          ("$margin", (double)Name.Margin),
          ("$model", Model),
          ("$pass", Name.Pass),
          ("$now", now));
    }

    public override bool Commit(PeopleBaseline baseline)
    {
      // A name is written once per face and kept; a name another write took in first stays.
      var faceId = Name?.FaceId ?? ForgottenFaceId ?? Before!.FaceId;
      if (baseline.Names.GetValueOrDefault(faceId) != Before)
      {
        return true;
      }

      if (Name is null)
      {
        baseline.Names.Remove(faceId);
      }
      else
      {
        baseline.Names[faceId] = Name;
      }

      return true;
    }
  }

  private sealed record CalibrationWrite(string Model, FaceCalibrationResult Calibration, int ReferenceFaces, FaceCalibrationResult? Before) : Write
  {
    public override void Apply(SqliteCommand command, string now) =>
        FaceRecords.Execute(
            command,
            """
            INSERT INTO face_calibration (model, link, average, same_person_pairs, different_person_pairs, reference_faces, computed_at)
            VALUES ($model, $link, $average, $same, $different, $references, $now)
            ON CONFLICT (model) DO UPDATE SET link = excluded.link, average = excluded.average, same_person_pairs = excluded.same_person_pairs,
                different_person_pairs = excluded.different_person_pairs, reference_faces = excluded.reference_faces, computed_at = excluded.computed_at;
            """,
            ("$model", Model),
            ("$link", (double)Calibration.Link),
            ("$average", (double)Calibration.Average),
            ("$same", Calibration.SamePersonPairs),
            ("$different", Calibration.DifferentPersonPairs),
            ("$references", ReferenceFaces),
            ("$now", now));

    public override bool Commit(PeopleBaseline baseline)
    {
      if (baseline.Calibration == Before)
      {
        baseline.Calibration = Calibration;
        baseline.CalibrationReferences = ReferenceFaces;
      }

      return true;
    }
  }

  public override string ToString()
  {
    var text = new StringBuilder();
    text.Append(CultureInfo.InvariantCulture, $"{writes.Count} writes, {changedItems.Count} minnex items, {changedPersons.Count} persons");
    return text.ToString();
  }
}
