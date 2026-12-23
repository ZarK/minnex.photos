using System.Collections.Concurrent;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar.People;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What the People page offers to answer in one read each: the persons who may be in the library twice
/// (<c>people.samePerson</c>, "Same person?") and the people with faces that may be them (<c>people.suggested</c>,
/// "Is this…?"). The same-person pairs are worked out in the background once per version of the learning state and
/// of the user's answers, from a copy of what they compare taken in a short read; a read is answered from the last
/// pairs worked out, says when they are older than the state, and never waits long for new ones.
/// </summary>
internal sealed class PeopleSuggestionQueries
{
  /// <summary>How long a read waits for pairs being worked out, before it answers from the pairs it has.</summary>
  public static readonly TimeSpan FreshWait = TimeSpan.FromMilliseconds(300);

  /// <summary>How long the first read waits, when no pairs were worked out yet.</summary>
  public static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(2);

  /// <summary>The most faces a person shows in a pair or a preview.</summary>
  public const int MostFaces = 8;

  private static readonly ConditionalWeakTable<PeopleService, PeopleSuggestionQueries> Made = new();

  private readonly string databasePath;
  private readonly PeopleService people;
  private readonly PeopleQueries queries;
  private readonly TimeSpan freshWait;
  private readonly object gate = new();
  private ScoredPairs? last;
  private Task<ScoredPairs>? working;

  /// <summary>The faces shown for each person, kept for one view of the learning state and one number of faces.</summary>
  private (WeakReference<PeopleViews> View, int Count, ConcurrentDictionary<int, IReadOnlyList<int>> Faces)? typical;

  /// <param name="freshWait">How long a read waits for new pairs; <see cref="FreshWait"/> when not given.</param>
  public PeopleSuggestionQueries(string databasePath, PeopleService people, PeopleQueries queries, TimeSpan? freshWait = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.freshWait = freshWait ?? FreshWait;
    this.people = people ?? throw new ArgumentNullException(nameof(people));
    this.queries = queries ?? throw new ArgumentNullException(nameof(queries));
  }

  /// <summary>The suggestion queries of a people service, made on the first ask.</summary>
  public static PeopleSuggestionQueries Of(string databasePath, PeopleService people, PeopleQueries queries) =>
      Made.GetValue(people, service => new PeopleSuggestionQueries(databasePath, service, queries));

  /// <summary>
  /// <c>people.suggested</c>: the people and pets with faces that may be them, the most photographed first, each with
  /// its kind, how many faces and photos and their first <paramref name="faces"/> tiles. With <paramref name="personIds"/>,
  /// those persons in that order (none left out, so a person page reads its own counts); else every person and pet you did
  /// not hide, in one list, with how many of the list are people and how many pets (<c>totals</c>).
  /// </summary>
  public JsonObject Suggested(int offset, int limit, int faces, IReadOnlyList<string>? personIds) => people.Read(generation =>
  {
    var view = queries.Views(generation);
    var index = SuggestedFaces.Of(generation, view);
    List<int> chosen;
    if (personIds is { Count: > 0 })
    {
      chosen = personIds.Select(generation.PersonOrdinal).Where(person => person >= 0).Distinct().ToList();
    }
    else
    {
      chosen = index.Persons
          .Where(person => generation.Person(person) is { Exists: true, Hidden: false } shown && (shown.Active || shown.IsPet))
          .OrderByDescending(person => person < view.PhotoCounts.Length ? view.PhotoCounts[person] : 0)
          .ThenBy(person => generation.PersonId(person), StringComparer.Ordinal)
          .ToList();
    }

    var list = new JsonArray();
    foreach (var person in chosen.Skip(offset).Take(limit))
    {
      var entry = index.For(person);
      var record = generation.Person(person)!;
      list.Add(new JsonObject
      {
        ["personId"] = record.Id,
        ["kind"] = record.IsPet ? "animal" : "person",
        ["name"] = record.Name,
        ["portrait"] = PortraitJson(generation, view, person),
        ["faceCount"] = entry.FaceCount,
        ["tileCount"] = entry.TileCount,
        ["itemCount"] = entry.ItemCount,
        ["tiles"] = new JsonArray(entry.Lead.Take(faces).Select(tile => (JsonNode)FaceJson(generation, tile[0])).ToArray()),
      });
    }

    var animals = chosen.Count(person => generation.Person(person)?.IsPet == true);
    return new JsonObject
    {
      ["version"] = generation.Version,
      ["total"] = chosen.Count,
      ["totals"] = new JsonObject { ["person"] = chosen.Count - animals, ["animal"] = animals },
      ["people"] = list,
    };
  });

  /// <summary>
  /// <c>people.samePerson</c>: pairs of persons who may be one person, the strongest first, each with both records,
  /// their faces, the record and name a merge keeps, and the reasons for and against in words. <c>pending</c> is true
  /// while the pairs are being worked out: the first ones, or new ones after the state or the answers changed, while
  /// the last pairs are answered; asking again a little later gets the new ones.
  /// </summary>
  public JsonObject SamePerson(int offset, int limit, int faces)
  {
    var (generation, version, cursor) = people.Read(state => (state, state.Version, state.IntentCursor));
    ScoredPairs? held;
    Task<ScoredPairs>? running = null;
    lock (gate)
    {
      held = last;
      if (held is null || !held.IsFor(generation, version, cursor))
      {
        if (working is null || working.IsCompleted)
        {
          working = Task.Run(() =>
          {
            using var _ = PipelineSqlite.BeginBackgroundScope();
            return Score();
          });
        }

        running = working;
      }
    }

    if (running is not null)
    {
      try
      {
        if (running.Wait(held is null ? FirstWait : freshWait))
        {
          held = running.Result;
        }
      }
      catch (AggregateException error)
      {
        Console.Error.WriteLine($"Same-person suggestions could not be worked out: {error.InnerException?.Message}");
      }
    }

    if (held is null)
    {
      return new JsonObject { ["version"] = version, ["pending"] = true, ["total"] = 0, ["pairs"] = new JsonArray() };
    }

    var pairs = held;
    var pending = !pairs.IsFor(generation, version, cursor);
    return people.Read(state =>
    {
      var view = queries.Views(state);
      bool Live(string personId) => state.PersonOrdinal(personId) is var person and >= 0
          && state.PersonId(person) == personId && state.Person(person) is { Active: true, Hidden: false };
      var live = pairs.Pairs.Where(pair => Live(pair.Keep) && Live(pair.Other)).ToList();
      var page = live.Skip(offset).Take(limit).ToList();
      var typical = TypicalFacesOf(state, view, page.SelectMany(pair => new[] { state.PersonOrdinal(pair.Keep), state.PersonOrdinal(pair.Other) }).ToHashSet(), faces);
      var list = new JsonArray();
      foreach (var pair in page)
      {
        var keep = state.PersonOrdinal(pair.Keep);
        var other = state.PersonOrdinal(pair.Other);
        list.Add(new JsonObject
        {
          ["key"] = string.CompareOrdinal(pair.Keep, pair.Other) < 0 ? $"{pair.Keep}|{pair.Other}" : $"{pair.Other}|{pair.Keep}",
          ["score"] = pair.Score,
          ["a"] = SideJson(state, view, keep, typical[keep]),
          ["b"] = SideJson(state, view, other, typical[other]),
          ["keep"] = new JsonObject { ["personId"] = pair.Keep, ["name"] = pair.KeepName },
          ["agree"] = ReasonsJson(state, view, pair.Agree),
          ["disagree"] = ReasonsJson(state, view, pair.Disagree),
        });
      }

      var answer = new JsonObject
      {
        ["version"] = state.Version,
        ["total"] = live.Count,
        ["pairs"] = list,
      };
      if (pending)
      {
        answer["pending"] = true;
      }

      return answer;
    });
  }

  /// <summary>
  /// Works out the pairs from the registry and the learning state as they are now, and keeps them. Only a copy of
  /// what the pairs are compared by is taken under the people read lock; the comparing runs outside it, so no read
  /// or answer elsewhere waits for it.
  /// </summary>
  private ScoredPairs Score()
  {
    long cursor;
    PeopleRegistry registry;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      // The answers' cursor before the registry: an answer written between the two reads is worked out again.
      cursor = PeopleInputs.ReadIntentCursor(connection);
      registry = PeopleRegistry.Read(connection);
    }

    var input = people.Read(generation => ScoreInput.Take(generation, queries.Views(generation), registry));
    var found = SamePersonSuggestions.Find(input.Persons, input.Evidence());
    var pairs = people.Read(_ => found
        .Select(pair => new ScoredPair(
            input.PersonIds[pair.Keep],
            input.PersonIds[pair.Other],
            pair.KeepName,
            pair.Score,
            pair.Agree.Select(reason => Reason(input.Generation, reason)).ToList(),
            pair.Disagree.Select(reason => Reason(input.Generation, reason)).ToList()))
        .ToList());
    var scored = new ScoredPairs(new WeakReference<PeopleGeneration>(input.Generation), input.Version, Math.Min(cursor, input.Cursor), pairs);
    lock (gate)
    {
      last = scored;
    }

    return scored;
  }

  private static ScoredReason Reason(PeopleGeneration generation, SamePersonReason reason) => new(
      reason.Dimension,
      reason.Words,
      reason.Faces?.Select(face => generation.FaceIds[face]).ToList(),
      reason.Items?.Select(generation.ItemId).ToList());

  /// <summary>The minnex items in both lists, both in item order.</summary>
  private static IReadOnlyList<int> Shared(List<int>? a, List<int>? b)
  {
    if (a is null || b is null)
    {
      return Array.Empty<int>();
    }

    var shared = new List<int>();
    for (int i = 0, j = 0; i < a.Count && j < b.Count;)
    {
      if (a[i] == b[j])
      {
        shared.Add(a[i]);
        i++;
        j++;
      }
      else if (a[i] < b[j])
      {
        i++;
      }
      else
      {
        j++;
      }
    }

    return shared;
  }

  /// <summary>One record of a pair: who it is, how many photos and years, its portrait and faces large enough to judge.</summary>
  private static JsonObject SideJson(PeopleGeneration generation, PeopleViews view, int person, IReadOnlyList<int> faces)
  {
    var record = generation.Person(person)!;
    return new JsonObject
    {
      ["personId"] = record.Id,
      ["name"] = record.Name,
      ["createdBy"] = record.CreatedBy,
      ["photoCount"] = person < view.PhotoCounts.Length ? view.PhotoCounts[person] : 0,
      ["firstYear"] = person < view.FirstYear.Length ? view.FirstYear[person] : null,
      ["lastYear"] = person < view.LastYear.Length ? view.LastYear[person] : null,
      ["portrait"] = PortraitJson(generation, view, person),
      ["faces"] = new JsonArray(faces.Select(face => (JsonNode)generation.FaceIds[face]).ToArray()),
    };
  }

  /// <summary>
  /// The faces shown for each of <paramref name="persons"/>, kept for the view: a read of pairs already shown works
  /// out nothing again, and a read of the next page only the persons not seen before.
  /// </summary>
  private Dictionary<int, IReadOnlyList<int>> TypicalFacesOf(PeopleGeneration generation, PeopleViews view, IReadOnlySet<int> persons, int count)
  {
    ConcurrentDictionary<int, IReadOnlyList<int>> held;
    lock (gate)
    {
      if (typical is not { } entry || entry.Count != count || !entry.View.TryGetTarget(out var seen) || !ReferenceEquals(seen, view))
      {
        entry = (new WeakReference<PeopleViews>(view), count, new ConcurrentDictionary<int, IReadOnlyList<int>>());
        typical = entry;
      }

      held = entry.Faces;
    }

    var missing = persons.Where(person => !held.ContainsKey(person)).ToHashSet();
    if (missing.Count > 0)
    {
      generation.Session.Averages.Settle();
      foreach (var (person, faces) in TypicalFaces(generation, view, missing, count))
      {
        held[person] = faces;
      }
    }

    return persons.ToDictionary(person => person, person => held[person]);
  }

  /// <summary>
  /// The faces of each of <paramref name="persons"/> that look most like them, in one pass over the faces: faces the
  /// user or a file named, large and sharp, closest to their average face; one per photo, none veiled for them.
  /// </summary>
  private static Dictionary<int, IReadOnlyList<int>> TypicalFaces(PeopleGeneration generation, PeopleViews view, IReadOnlySet<int> persons, int count)
  {
    var session = generation.Session;
    var candidates = persons.ToDictionary(person => person, _ => new List<(int Face, bool Good, float Likeness)>());
    var averages = persons.ToDictionary(person => person, person => session.Averages.HasAverage(person) ? session.Averages.Average(person).ToArray() : null);
    for (var face = 0; face < session.Owner.Length && count > 0; face++)
    {
      var owner = session.Owner[face];
      if (owner < 0 || !candidates.TryGetValue(owner, out var list) || view.IsVeiledFor(generation, session.Faces.Item[face], owner) || !view.HasPicture(session.Faces.Item[face]))
      {
        continue;
      }

      var good = session.IsReference(face) && Minnex.Photos.Sidecar.People.FaceQuality.IsGood(session.Faces, face, session.SharpnessFloor);
      list.Add((face, good, averages[owner] is { } average ? session.Faces.Embeddings.CosineWith(face, average) : 0f));
    }

    var result = new Dictionary<int, IReadOnlyList<int>>();
    foreach (var (person, list) in candidates)
    {
      var items = new HashSet<int>();
      result[person] = list
          .OrderByDescending(entry => entry.Good)
          .ThenByDescending(entry => entry.Likeness)
          .ThenBy(entry => entry.Face)
          .Where(entry => items.Add(session.Faces.Item[entry.Face]))
          .Take(count)
          .Select(entry => entry.Face)
          .ToList();
    }

    return result;
  }

  private static JsonArray ReasonsJson(PeopleGeneration generation, PeopleViews view, IReadOnlyList<ScoredReason> reasons)
  {
    var list = new JsonArray();
    foreach (var reason in reasons)
    {
      var json = new JsonObject { ["dimension"] = reason.Dimension, ["words"] = reason.Words };
      // Faces and photos are shown only where they can be: never one veiled now.
      if (reason.FaceIds is { } faceIds)
      {
        json["faceIds"] = new JsonArray(faceIds
            .Where(faceId => generation.RowOfFace.TryGetValue(faceId, out var row) && !view.Veiled[generation.Session.Faces.Item[row]])
            .Take(MostFaces)
            .Select(faceId => (JsonNode)faceId)
            .ToArray());
      }

      if (reason.MinnexItemIds is { } itemIds)
      {
        json["minnexItemIds"] = new JsonArray(itemIds
            .Where(itemId => generation.ItemOrdinal(itemId) is var item and > 0 && item < view.Veiled.Length && !view.Veiled[item])
            .Select(itemId => (JsonNode)itemId)
            .ToArray());
      }

      list.Add(json);
    }

    return list;
  }

  private static JsonObject FaceJson(PeopleGeneration generation, int face) => new()
  {
    ["faceId"] = generation.FaceIds[face],
    ["minnexItemId"] = generation.ItemId(generation.Session.Faces.Item[face]),
  };

  /// <summary>A person's portrait as the people list gives it: a face crop, or a whole photo.</summary>
  private static JsonObject? PortraitJson(PeopleGeneration generation, PeopleViews view, int person)
  {
    if (!view.Portraits.TryGetValue(person, out var portrait))
    {
      return null;
    }

    return portrait.IsPhoto
        ? new JsonObject { ["minnexItemId"] = generation.ItemId(portrait.Item) }
        : new JsonObject
        {
          ["faceId"] = portrait.Face >= 0 ? generation.FaceIds[portrait.Face] : null,
          ["minnexItemId"] = generation.ItemId(portrait.Item),
          ["box"] = new JsonArray(Round(portrait.CentreX), Round(portrait.CentreY), Round(portrait.Width), Round(portrait.Height)),
        };
  }

  private static double Round(double value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

  private static (int, int) Ordered(int a, int b) => a < b ? (a, b) : (b, a);

  private sealed record ScoredReason(string Dimension, string Words, IReadOnlyList<string>? FaceIds, IReadOnlyList<string>? MinnexItemIds);

  private sealed record ScoredPair(string Keep, string Other, string KeepName, double Score, IReadOnlyList<ScoredReason> Agree, IReadOnlyList<ScoredReason> Disagree);

  /// <summary>
  /// A copy of what the same-person pairs are compared by: each named person's names, who made the record and their
  /// photos; the photos each is faced in; faces named otherwise in the files; links and answers; and the average
  /// faces. Taken in one short read; the comparing reads only the copy.
  /// </summary>
  private sealed record ScoreInput(
      PeopleGeneration Generation,
      long Version,
      long Cursor,
      List<SamePersonRecord> Persons,
      Dictionary<int, string> PersonIds,
      Dictionary<int, List<int>> Faced,
      Dictionary<(int Named, int Filed), IReadOnlyList<int>> SameFaces,
      HashSet<(int, int)> Linked,
      HashSet<(int, int)> Rejected,
      Dictionary<int, int> AverageSlots,
      float[] Averages)
  {
    private const int D = FaceEmbeddingMatrix.Dimensions;

    public static ScoreInput Take(PeopleGeneration generation, PeopleViews view, PeopleRegistry registry)
    {
      var session = generation.Session;
      var persons = new List<SamePersonRecord>();
      var ids = new Dictionary<int, string>();
      for (var person = 0; person < generation.Persons.Count; person++)
      {
        if (generation.Person(person) is { Active: true, Hidden: false, Name: { Length: > 0 } name } record)
        {
          persons.Add(new SamePersonRecord(
              person,
              name,
              registry.Aliases.GetValueOrDefault(record.Id) ?? new List<string>(),
              record.CreatedBy == "user",
              person < view.PhotoCounts.Length ? view.PhotoCounts[person] : 0));
          ids[person] = record.Id;
        }
      }

      // The minnex items each person is faced in, in item order, so two persons' shared photos are one merge of lists.
      var faced = new Dictionary<int, List<int>>();
      for (var item = 1; item < session.Items.Count; item++)
      {
        foreach (var presence in session.ItemPeople[item])
        {
          if (presence.Faced)
          {
            (faced.TryGetValue(presence.Person, out var items) ? items : faced[presence.Person] = new List<int>()).Add(item);
          }
        }
      }

      var sameFaces = new Dictionary<(int Named, int Filed), List<int>>();
      for (var face = 0; face < session.Owner.Length; face++)
      {
        var owner = session.Owner[face];
        if (owner >= 0 && session.OwnerSource[face] == FaceOwnerSource.User && session.MetadataPersonOf(face) is var filed and >= 0 && filed != owner)
        {
          (sameFaces.TryGetValue((owner, filed), out var list) ? list : sameFaces[(owner, filed)] = new List<int>()).Add(face);
        }
      }

      var linked = registry.PersonLinks(generation).Select(link => Ordered(link.A, link.B)).ToHashSet();
      var rejected = registry.SameRejections
          .Select(pair => (A: generation.PersonOrdinal(pair.Low), B: generation.PersonOrdinal(pair.High)))
          .Where(pair => pair.A >= 0 && pair.B >= 0)
          .Select(pair => Ordered(pair.A, pair.B))
          .ToHashSet();

      session.Averages.Settle();
      var slots = new Dictionary<int, int>();
      foreach (var record in persons)
      {
        if (session.Averages.HasAverage(record.Person))
        {
          slots[record.Person] = slots.Count;
        }
      }

      var averages = new float[slots.Count * D];
      foreach (var (person, slot) in slots)
      {
        session.Averages.Average(person).CopyTo(averages.AsSpan(slot * D, D));
      }

      return new ScoreInput(
          generation,
          generation.Version,
          generation.IntentCursor,
          persons,
          ids,
          faced,
          sameFaces.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<int>)entry.Value),
          linked,
          rejected,
          slots,
          averages);
    }

    public SamePersonEvidence Evidence() => new()
    {
      FaceLikeness = (a, b) => AverageSlots.TryGetValue(a, out var first) && AverageSlots.TryGetValue(b, out var second)
          ? TensorPrimitives.Dot(Averages.AsSpan(first * D, D), Averages.AsSpan(second * D, D))
          : null,
      Together = (a, b) => Shared(Faced.GetValueOrDefault(a), Faced.GetValueOrDefault(b)),
      Linked = (a, b) => Linked.Contains(Ordered(a, b)),
      Rejected = (a, b) => Rejected.Contains(Ordered(a, b)),
      SameFaces = SameFaces,
    };
  }

  /// <summary>The pairs worked out from one version of the learning state and of the user's answers.</summary>
  private sealed record ScoredPairs(WeakReference<PeopleGeneration> Generation, long Version, long Cursor, IReadOnlyList<ScoredPair> Pairs)
  {
    public bool IsFor(PeopleGeneration generation, long version, long cursor) =>
        Generation.TryGetTarget(out var held) && ReferenceEquals(held, generation) && Version == version && Cursor == cursor;
  }
}
