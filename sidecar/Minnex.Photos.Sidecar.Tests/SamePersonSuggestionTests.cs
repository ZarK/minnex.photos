using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;

/// <summary>
/// "Same person?" and "Is this…?": which records may be one person, in words, and which are never offered (family,
/// people in photos together, answers already given, names that only share a word and faces that differ); the
/// People page's reads of both; and the batch of suggested faces agreeing with each person's own review.
/// </summary>
internal static class SamePersonSuggestionTests
{
  public static void Run()
  {
    NamesAreComparedAsPlainWords();
    EveryKindOfNameIsOffered();
    FacesDecideWhatNamesLeaveOpen();
    FacesNamedOtherwiseInTheFilesAreEvidence();
    FamilyPhotosTogetherAndAnswersAreNeverOffered();
    PhotosTogetherAreReadOnlyForPairsTheNamesLeaveOpen();
    TheUsersRecordAndTheFullerNameAreKept();
    ThePagesReadOfPairsFollowsAnswers();
    PairsOlderThanTheAnswersSayTheyArePending();
    SuggestedFacesForManyPeopleMatchEachPersonsReview();
    Console.WriteLine("Same-person suggestion tests passed.");
  }

  private static void NamesAreComparedAsPlainWords()
  {
    Require(SamePersonSuggestions.Words("Ben-Erik Strand").SequenceEqual(new[] { "ben", "erik", "strand" }), "A hyphen is a space.");
    Require(SamePersonSuggestions.Words("Bjørn Åsmund Bækken").SequenceEqual(new[] { "bjorn", "asmund", "baekken" }), "ø, å and æ are o, a and ae.");
    Require(SamePersonSuggestions.Words("Ben André").SequenceEqual(new[] { "ben", "andre" }), "Accents are taken off.");
    Require(SamePersonSuggestions.LettersApart("lindberg", "lundberg", 2) == 1 && SamePersonSuggestions.LettersApart("hansen", "jensen", 1) == 2, "Letters apart are counted, up to the most asked plus one.");
    Require(Kind("Eirik Dal", "Eirik Dale") == SameNameKind.FirstName, "Short words a letter apart are different names.");
    Require(Kind("Ole Hansen", "Ole Jensen") == SameNameKind.FirstName, "Two letters apart in a word of six letters is another surname.");
    Require(Kind("Anne Fjeld", "Arne Fjeld") == SameNameKind.None, "Two first names a letter or two apart are not one name.");
    Require(Kind("Lars Johan Moen", "Anna Moen") == SameNameKind.None, "A shared surname alone relates no names.");
  }

  private static void EveryKindOfNameIsOffered()
  {
    var found = Find(
        new[]
        {
          User(0, "Anna Berg", 10), File(1, "anna berg", 4),
          User(2, "Ben Erik Strand", 8), File(3, "Ben-Erik Strand", 80),
          User(4, "SiriSolberg", 31), File(5, "Siri Solberg", 2),
          User(6, "Mona Lien", 46), File(7, "Mona Lien Dahl", 37),
          User(8, "Geir Lindberg", 56), File(9, "Geir Lundberg", 6),
          User(10, "Nikola Liv Smith", 3), File(11, "Nicola Liv Smith Vik", 3),
          User(12, "Tone Aasen", 2), File(13, "Tone Moberg", 7),
          File(14, "Even Hoff Moe", 1), File(15, "Even Moe", 1),
        },
        faces: new Dictionary<(int, int), float>
        {
          [(0, 1)] = 0.8f, [(2, 3)] = 0.768f, [(4, 5)] = 0.665f, [(6, 7)] = 0.834f, [(8, 9)] = 0.585f, [(10, 11)] = 0.643f, [(12, 13)] = 0.906f,
        });
    Require(Words(Pair(found, 0, 1)).Contains("Same name") && Words(Pair(found, 0, 1)).Contains("Faces look very alike"), "The same name with faces very alike is offered.");
    Require(Words(Pair(found, 2, 3)).Contains("Same name except hyphens, spaces or accents"), "A hyphen makes no other name.");
    Require(Words(Pair(found, 4, 5)).Contains("Same name except hyphens, spaces or accents") && Words(Pair(found, 4, 5)).Contains("Faces look alike"), "A missing space makes no other name.");
    Require(Words(Pair(found, 6, 7)).Contains("One name is a fuller form of the other"), "A name with every word of the other and more is a fuller form.");
    Require(Words(Pair(found, 8, 9)).Contains("Names one letter apart"), "A surname one letter apart is a spelling.");
    Require(Words(Pair(found, 10, 11)).Contains("One name is a fuller form of the other, one letter apart"), "A fuller form with a word spelt otherwise is found.");
    Require(Words(Pair(found, 12, 13)).Contains("Same first name, different surname"), "The same first name with faces far alike says the surname differs.");
    var even = Pair(found, 14, 15);
    Require(even.Disagree.Any(reason => reason.Words == "No faces to compare"), "A pair without faces says so.");
    Require(found[0].Score >= found[^1].Score && Pair(found, 0, 1).Score > Pair(found, 12, 13).Score, "The strongest pairs come first; a changed surname comes after a name variant.");
    Require(Pair(found, 2, 3).Agree.Any(reason => reason.Words == "Never in the same photo"), "Never being in one photo agrees.");
  }

  private static void FacesDecideWhatNamesLeaveOpen()
  {
    var found = Find(
        new[]
        {
          User(0, "Ben", 6), File(1, "Ben-Are Aas-Hagen", 7), File(2, "Ben Kristian Holm", 9),
          User(3, "Trond", 15), File(4, "Trond Rud", 3),
          User(5, "Arne Lia Fjeld", 2), File(6, "Arne Fjeld", 4),
          User(7, "Eirik Dal", 5), File(8, "Eirik Dale", 5),
          User(9, "Per Arne Nygård", 30), File(10, "Per Haugen", 12),
          User(11, "Lene Sæther", 3), File(12, "Lene Hovde", 41),
          User(13, "Knut Andersen", 1), File(14, "Knut Anderssen", 3),
          User(15, "Lars Johan Moen", 40), User(16, "Anna Moen", 30),
        },
        faces: new Dictionary<(int, int), float>
        {
          [(0, 1)] = 0.246f, [(0, 2)] = 0.161f, [(3, 4)] = 0.83f, [(5, 6)] = 0.206f, [(7, 8)] = 0.314f, [(9, 10)] = 0.519f, [(11, 12)] = 0.58f,
          [(13, 14)] = 0.479f, [(15, 16)] = 0.714f,
        });
    Require(!Has(found, 0, 1) && !Has(found, 0, 2), "A first name alone is never offered with faces that do not look alike.");
    Require(Has(found, 3, 4), "A first name alone is offered when the faces look alike.");
    Require(!Has(found, 5, 6), "A fuller form whose faces do not look alike is not offered.");
    Require(!Has(found, 7, 8) && !Has(found, 9, 10), "Another surname needs faces far alike.");
    Require(!Has(found, 11, 12), "Another surname with faces only somewhat alike is not offered.");
    Require(Has(found, 13, 14) && !Pair(found, 13, 14).Agree.Any(reason => reason.Dimension == "face"), "Faces between not alike and alike neither speak for nor against a spelling.");
    Require(!Has(found, 15, 16), "Faces alike without a related name are never offered: siblings look alike.");
  }

  private static void FacesNamedOtherwiseInTheFilesAreEvidence()
  {
    var found = Find(
        new[] { User(0, "Hilde Marie Lunde", 339), File(1, "Hilde Lindhe", 15), User(2, "Karin", 54), File(3, "Geir Lindberg", 56), User(4, "Mamma", 40), File(5, "Ella Lund", 30) },
        faces: new Dictionary<(int, int), float> { [(0, 1)] = 0.694f, [(2, 3)] = 0.695f, [(4, 5)] = 0.4f },
        sameFaces: new Dictionary<(int, int), IReadOnlyList<int>> { [(0, 1)] = Enumerable.Range(100, 8).ToList(), [(3, 2)] = new[] { 200, 201, 202 }, [(4, 5)] = new[] { 300 } },
        together: new Dictionary<(int, int), IReadOnlyList<int>> { [(2, 3)] = new[] { 7, 9 } });
    var hilde = Pair(found, 0, 1);
    var evidence = hilde.Agree.Single(reason => reason.Dimension == "sameFace");
    Require(evidence.Words == "8 faces you named Hilde Marie Lunde are named Hilde Lindhe in the files" && evidence.Faces!.Count == 8, "Faces the files name otherwise are counted, named and shown.");
    var karin = Pair(found, 2, 3);
    var together = karin.Disagree.Single(reason => reason.Dimension == "together");
    Require(together.Words == "In 2 photos together, perhaps a face named wrongly" && together.Items!.SequenceEqual(new[] { 7, 9 }), "One or two photos together disagree, with the photos.");
    Require(!Has(found, 4, 5), "Names with nothing in common need more than one face named otherwise and faces alike.");
  }

  private static void FamilyPhotosTogetherAndAnswersAreNeverOffered()
  {
    var persons = new[]
    {
      User(0, "Ben Lund Jr.", 196), User(1, "Ben Lund", 105),
      User(2, "Ida Ness", 9), File(3, "Ida Johanne Bø Ness", 6),
      User(4, "Jan Holt", 7), File(5, "Jan Erik Holt", 40),
      User(6, "Siv Aune", 16), File(7, "Siv Aune Berge", 15),
    };
    var faces = new Dictionary<(int, int), float> { [(0, 1)] = 0.9f, [(2, 3)] = 0.85f, [(4, 5)] = 0.84f, [(6, 7)] = 0.67f };
    var open = Find(persons, faces);
    Require(new[] { (0, 1), (2, 3), (4, 5), (6, 7) }.All(pair => Has(open, pair.Item1, pair.Item2)), "Without other evidence every pair is offered.");
    var found = Find(
        persons,
        faces,
        together: new Dictionary<(int, int), IReadOnlyList<int>> { [(2, 3)] = new[] { 1, 2, 3 }, [(4, 5)] = new[] { 5 } },
        linked: new HashSet<(int, int)> { (0, 1) },
        rejected: new HashSet<(int, int)> { (6, 7) });
    Require(!Has(found, 0, 1), "Two persons a relationship links are two people.");
    Require(!Has(found, 2, 3), "Three photos together prove two people.");
    Require(!Has(found, 4, 5), "One photo together is one in seven of the smaller one's photos: two people.");
    Require(!Has(found, 6, 7), "A pair the user said is not one person is not offered again.");
  }

  private static void PhotosTogetherAreReadOnlyForPairsTheNamesLeaveOpen()
  {
    // Every one of them shares the last letters "sen", so all six pairs are compared; only one pair has related names.
    var asked = new List<(int, int)>();
    var found = SamePersonSuggestions.Find(
        new[] { User(0, "Anna Hansen", 10), File(1, "Per Hansen", 10), User(2, "Kari Olsen", 10), File(3, "Kari Olsen", 12) },
        new SamePersonEvidence
        {
          FaceLikeness = (_, _) => 0.8f,
          Together = (a, b) =>
          {
            asked.Add(a < b ? (a, b) : (b, a));
            return Array.Empty<int>();
          },
        });
    Require(Has(found, 2, 3) && found.Count == 1, "Only the pair with related names is offered.");
    Require(asked.SequenceEqual(new[] { (2, 3) }), $"The photos two persons share are read only for pairs their names leave open, read for: {string.Join(", ", asked)}.");
  }

  private static void TheUsersRecordAndTheFullerNameAreKept()
  {
    var (keep, _, name) = SamePersonSuggestions.Survivor(File(1, "Ben-Erik Strand", 80), User(0, "Ben Erik Strand", 8));
    Require(keep.Person == 0 && name == "Ben Erik Strand", "The user's record and spelling are kept over a name from the files.");
    (keep, _, name) = SamePersonSuggestions.Survivor(User(0, "Mona Lien", 46), File(1, "Mona Lien Dahl", 37));
    Require(keep.Person == 0 && name == "Mona Lien Dahl", "The user's record keeps the fuller name.");
    (keep, _, name) = SamePersonSuggestions.Survivor(User(0, "SiriSolberg", 31), File(1, "Siri Solberg", 2));
    Require(keep.Person == 0 && name == "Siri Solberg", "The name with its words apart is kept.");
    (keep, _, name) = SamePersonSuggestions.Survivor(File(0, "Jan Magnus", 2), File(1, "Jan Magnus Brekke", 41));
    Require(keep.Person == 1 && name == "Jan Magnus Brekke", "Between two names from the files the record with more photos stays.");
    (keep, _, name) = SamePersonSuggestions.Survivor(File(0, "Geir Lundberg", 6), File(1, "Geir Lindberg", 56));
    Require(keep.Person == 1 && name == "Geir Lindberg", "A spelling keeps the name with more photos.");
  }

  private static void ThePagesReadOfPairsFollowsAnswers()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(31);
    var erik = library.Person("Ben Erik Strand");
    var filed = library.Person("Ben-Erik Strand");
    library.Execute("UPDATE persons SET created_by = 'embedded_name' WHERE id = $id;", ("$id", filed));
    var anna = library.Person("Anna Berg");
    var items = new List<string>();
    var erikFaces = new List<string>();
    var filedFaces = new List<string>();
    var annaFaces = new List<string>();
    for (var index = 0; index < 4; index++)
    {
      var mine = library.AddItem($"k{index}", $"2019-0{index + 1}-10T12:00:00");
      var theirs = library.AddItem($"f{index}", $"2020-0{index + 1}-10T12:00:00");
      var hers = library.AddItem($"a{index}", $"2021-0{index + 1}-10T12:00:00");
      items.AddRange(new[] { mine, theirs, hers });
      erikFaces.Add(library.AddFace(mine, faces.Face("erik")));
      filedFaces.Add(library.AddFace(theirs, faces.Face("erik")));
      annaFaces.Add(library.AddFace(hers, faces.Face("anna")));
    }

    library.Run("faces.assign", new { personId = erik }, erikFaces.ToArray());
    library.Run("faces.assign", new { personId = filed }, filedFaces.ToArray());
    library.Run("faces.assign", new { personId = anna }, annaFaces.ToArray());
    library.Sweep(items.ToArray());
    var reads = PeopleSuggestionQueries.Of(library.Path, library.People, library.Queries);
    var answer = reads.SamePerson(0, 10, 4);
    var pair = answer["pairs"]!.AsArray().Single()!;
    Require(answer["total"]!.GetValue<int>() == 1, "One pair may be one person.");
    Require(pair["a"]!["personId"]!.GetValue<string>() == erik && pair["keep"]!["personId"]!.GetValue<string>() == erik && pair["keep"]!["name"]!.GetValue<string>() == "Ben Erik Strand", "The user's record comes first and is kept, with its name.");
    Require(pair["a"]!["faces"]!.AsArray().Count == 4 && pair["b"]!["faces"]!.AsArray().All(face => filedFaces.Contains(face!.GetValue<string>())), "Each record shows four of its own faces.");
    Require(pair["b"]!["photoCount"]!.GetValue<int>() == 4 && pair["b"]!["createdBy"]!.GetValue<string>() == "embedded_name" && pair["b"]!["firstYear"]!.GetValue<int>() == 2020, "Each record says its photos, years and who made it.");
    var words = pair["agree"]!.AsArray().Select(reason => reason!["words"]!.GetValue<string>()).ToList();
    Require(words.Contains("Same name except hyphens, spaces or accents") && words.Contains("Faces look very alike"), $"The reasons are in words: {string.Join(", ", words)}.");

    var rejection = library.Run("people.rejectSame", targets: new[] { filed, erik }, surface: "people_page");
    Require(library.Rows("SELECT person_low_id || '|' || person_high_id FROM person_same_rejections;").Single() == string.Join("|", new[] { erik, filed }.Order(StringComparer.Ordinal)), "Not the same is kept once per pair, smaller id first.");
    Require(reads.SamePerson(0, 10, 4)["total"]!.GetValue<int>() == 0, "A pair answered not the same leaves at once.");
    library.Run("undo", new { changeSetId = rejection.ChangeSetId });
    Require(reads.SamePerson(0, 10, 4)["total"]!.GetValue<int>() == 1, "Undo offers the pair again.");

    library.Run("people.merge", new { intoPersonId = erik, name = "Ben-Erik Strand" }, new[] { filed }, surface: "people_page");
    Require(reads.SamePerson(0, 10, 4)["total"]!.GetValue<int>() == 0, "A merged pair is not offered.");
    var merged = library.Queries.Get(erik)!;
    Require(merged["name"]!.GetValue<string>() == "Ben-Erik Strand" && merged["alsoCalled"]!.AsArray().Select(alias => alias!.GetValue<string>()).SequenceEqual(new[] { "Ben Erik Strand" }), "The survivor takes the chosen name and keeps the other as another name.");
  }

  private static void PairsOlderThanTheAnswersSayTheyArePending()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(33);
    var erik = library.Person("Ben Erik Strand");
    var filed = library.Person("Ben-Erik Strand");
    library.Execute("UPDATE persons SET created_by = 'embedded_name' WHERE id = $id;", ("$id", filed));
    var items = new List<string>();
    var named = new Dictionary<string, List<string>> { [erik] = new(), [filed] = new() };
    for (var index = 0; index < 3; index++)
    {
      foreach (var person in new[] { erik, filed })
      {
        var item = library.AddItem($"{person}{index}", $"201{index}-0{index + 1}-10T12:00:00");
        items.Add(item);
        named[person].Add(library.AddFace(item, faces.Face("erik")));
      }
    }

    library.Run("faces.assign", new { personId = erik }, named[erik].ToArray());
    library.Run("faces.assign", new { personId = filed }, named[filed].ToArray());
    library.Sweep(items.ToArray());
    // Reads that never wait for new pairs: whatever they answer before the new pairs are worked out is older.
    var reads = new PeopleSuggestionQueries(library.Path, library.People, library.Queries, TimeSpan.Zero);
    var first = reads.SamePerson(0, 10, 4);
    Require(first["total"]!.GetValue<int>() == 1 && first["pending"] is null, "The first pairs are waited for, and are current.");
    library.Run("people.rejectSame", targets: new[] { erik, filed }, surface: "people_page");
    TestWait.Until(() =>
    {
      var answer = reads.SamePerson(0, 10, 4);
      var pending = answer["pending"]?.GetValue<bool>() == true;
      Require(answer["total"]!.GetValue<int>() == 0 || pending, "Pairs worked out before an answer are answered as pending.");
      return answer["total"]!.GetValue<int>() == 0 && !pending;
    }, "Asking again gets the pairs worked out after the answer.", pollMilliseconds: 50);
  }

  private static void SuggestedFacesForManyPeopleMatchEachPersonsReview()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(32);
    var anna = library.Person("Anna");
    var ben = library.Person("Ben");
    var items = new List<string>();
    var named = new Dictionary<string, List<string>> { [anna] = new(), [ben] = new() };
    for (var index = 0; index < 8; index++)
    {
      foreach (var (person, identity) in new[] { (anna, "anna"), (ben, "ben") })
      {
        var item = library.AddItem($"{identity}{index}", $"2020-0{(index % 9) + 1}-1{index % 9}T10:00:00");
        items.Add(item);
        var face = library.AddFace(item, faces.Face(identity));
        if (index < 3)
        {
          named[person].Add(face);
        }
      }
    }

    library.Run("settings.set", new { key = "faces.autoNaming", value = "off" }, surface: "settings");
    library.Run("faces.assign", new { personId = anna }, named[anna].ToArray());
    library.Run("faces.assign", new { personId = ben }, named[ben].ToArray());
    library.Sweep(items.ToArray());
    // One photo with a face suggested as Anna is out of sight: neither the review nor the batch shows it.
    library.Execute(
        "INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at) VALUES ($item, 1, NULL, 'policy', 'faces', 'read', 'blurred', 1, $now);",
        ("$item", items[14]),
        ("$now", "2026-09-29T10:00:00.000Z"));
    var reads = PeopleSuggestionQueries.Of(library.Path, library.People, library.Queries);
    var batch = reads.Suggested(0, 10, 4, null);
    Require(batch["total"]!.GetValue<int>() == 2, "Both people have faces that may be them.");
    foreach (var person in new[] { anna, ben })
    {
      var review = library.Queries.Suggestions(person)!;
      var entry = batch["people"]!.AsArray().Single(row => row!["personId"]!.GetValue<string>() == person)!;
      Require(entry["faceCount"]!.GetValue<int>() == review["faceCount"]!.GetValue<int>() && entry["tileCount"]!.GetValue<int>() == review["tileCount"]!.GetValue<int>(), $"The batch counts what the person's review shows ({entry["tileCount"]} and {review["tileCount"]}).");
      var first = review["tiles"]!.AsArray().Take(4).Select(tile => tile!["faceId"]!.GetValue<string>()).ToList();
      Require(entry["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>()).SequenceEqual(first), "The batch's first faces are the review's first faces.");
    }

    var one = reads.Suggested(0, 10, 5, new[] { ben });
    Require(one["people"]!.AsArray().Single()!["personId"]!.GetValue<string>() == ben && one["people"]![0]!["tiles"]!.AsArray().Count <= 5, "A person page reads its own preview.");
    library.Run("setPersonHidden", new { hidden = true }, new[] { ben });
    Require(reads.Suggested(0, 10, 4, null)["people"]!.AsArray().All(row => row!["personId"]!.GetValue<string>() != ben), "A hidden person is not asked about.");
  }

  private static SamePersonRecord User(int person, string name, int photos) => new(person, name, Array.Empty<string>(), true, photos);

  private static SamePersonRecord File(int person, string name, int photos) => new(person, name, Array.Empty<string>(), false, photos);

  private static SameNameKind Kind(string a, string b) => SamePersonSuggestions.Compare(SamePersonSuggestions.Words(a), SamePersonSuggestions.Words(b)).Kind;

  private static IReadOnlyList<SamePersonPair> Find(
      IReadOnlyList<SamePersonRecord> persons,
      IReadOnlyDictionary<(int, int), float> faces,
      IReadOnlyDictionary<(int, int), IReadOnlyList<int>>? sameFaces = null,
      IReadOnlyDictionary<(int, int), IReadOnlyList<int>>? together = null,
      ISet<(int, int)>? linked = null,
      ISet<(int, int)>? rejected = null)
  {
    static (int, int) Key(int a, int b) => a < b ? (a, b) : (b, a);
    return SamePersonSuggestions.Find(persons, new SamePersonEvidence
    {
      FaceLikeness = (a, b) => faces.TryGetValue(Key(a, b), out var likeness) ? likeness : null,
      Together = (a, b) => together?.GetValueOrDefault(Key(a, b)) ?? Array.Empty<int>(),
      Linked = (a, b) => linked?.Contains(Key(a, b)) == true,
      Rejected = (a, b) => rejected?.Contains(Key(a, b)) == true,
      SameFaces = sameFaces ?? new Dictionary<(int, int), IReadOnlyList<int>>(),
    });
  }

  private static bool Has(IReadOnlyList<SamePersonPair> pairs, int a, int b) =>
      pairs.Any(pair => (pair.Keep == a && pair.Other == b) || (pair.Keep == b && pair.Other == a));

  private static SamePersonPair Pair(IReadOnlyList<SamePersonPair> pairs, int a, int b) =>
      pairs.SingleOrDefault(pair => (pair.Keep == a && pair.Other == b) || (pair.Keep == b && pair.Other == a))
      ?? throw new InvalidOperationException($"The pair {a} and {b} should be offered; offered: {string.Join("; ", pairs.Select(pair => $"{pair.Keep}-{pair.Other}"))}.");

  private static List<string> Words(SamePersonPair pair) => pair.Agree.Concat(pair.Disagree).Select(reason => reason.Words).ToList();

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
