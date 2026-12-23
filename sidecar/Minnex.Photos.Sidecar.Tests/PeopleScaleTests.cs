using System.Diagnostics;
using Minnex.Photos.Sidecar.People;

/// <summary>
/// Face learning at library size: 840,000 faces (0.84 per minnex item at 1,000,000 minnex items) with planted
/// identities. Each face is its identity's random centre plus noise, stored as int8 like real embeddings, so
/// same-person similarities spread around 0.5 to 0.8 and different people sit near 0. The nearest-face lists are
/// the top 32 of each face's identity members and random other faces, as a nearest-face sweep would find them.
/// Measures every learning step, checks groups and automatic names against the planted identities, and times the
/// relearning after one answer and the name candidates of a sheet.
/// </summary>
internal static class PeopleScaleTests
{
  private const int D = FaceEmbeddingMatrix.Dimensions;
  private const int K = FaceNeighbourTable.DefaultK;

  private static void Require(bool condition, string message) => PeopleTestLibrary.Require(condition, message);

  public static void Run()
  {
    var faceCount = int.TryParse(Environment.GetEnvironmentVariable("MINNEX_PEOPLE_SCALE_FACES"), out var configured) ? configured : 840_000;
    var itemCount = (int)(faceCount / 0.84);
    var total = Stopwatch.StartNew();
    var watch = Stopwatch.StartNew();
    var library = Synthesize(faceCount, itemCount, seed: 20260929);
    Console.WriteLine($"people-scale: {faceCount:N0} faces in {itemCount:N0} minnex items, {library.IdentityCount:N0} planted identities, synthesized in {watch.Elapsed.TotalSeconds:F1} s");

    watch.Restart();
    var neighbours = NearestFaces(library);
    Console.WriteLine($"people-scale: nearest-face lists in {watch.Elapsed.TotalSeconds:F1} s");

    var intents = new FaceIntentState(faceCount);
    var refs = new List<int>();
    var refPersons = new List<int>();
    for (var face = 0; face < faceCount; face++)
    {
      var person = library.PersonOfIdentity[library.Identity[face]];
      // A quarter of each named person's faces carry the user's answer.
      if (person >= 0 && (face % 4) == 0)
      {
        intents.SetAnswer(face, FaceAnswer.Person, person);
        refs.Add(face);
        refPersons.Add(person);
      }
    }

    watch.Restart();
    var calibration = FaceCalibration.Compute(library.Faces, refs.ToArray(), refPersons.ToArray());
    Console.WriteLine($"people-scale: calibration over {refs.Count:N0} reference faces ({calibration.DifferentPersonPairs:N0} different-person pairs) in {watch.Elapsed.TotalSeconds:F1} s: link {calibration.Link:F3}, average {calibration.Average:F3}");
    Require(calibration.Link is >= 0.28f and <= 0.60f, "Calibration gives a link within 0.28..0.60.");

    watch.Restart();
    var session = new FaceLearningSession(
            library.Faces,
            neighbours,
            library.Items,
            Enumerable.Repeat(new LearningPerson(true), library.PersonCount),
            library.Names,
            intents,
            calibration);
    Console.WriteLine($"people-scale: owners, people per minnex item and average faces in {watch.Elapsed.TotalSeconds:F1} s");

    watch.Restart();
    session.SuggestAll();
    var suggested = session.SuggestionPerson.Count(person => person >= 0);
    var wrongSuggestions = Enumerable.Range(0, faceCount).Count(face => session.SuggestionPerson[face] >= 0 && session.SuggestionPerson[face] != library.PersonOfIdentity[library.Identity[face]]);
    Console.WriteLine($"people-scale: suggestions for every face in {watch.Elapsed.TotalSeconds:F2} s: {suggested:N0} suggested, {wrongSuggestions:N0} for the wrong person");

    watch.Restart();
    session.Regroup();
    var regroupSeconds = watch.Elapsed.TotalSeconds;
    var (grouped, purity, largestShare) = GroupQuality(session, library);
    Console.WriteLine($"people-scale: regrouping in {regroupSeconds:F1} s: {session.Groups.Count:N0} groups holding {grouped:N0} faces, purity {purity:P2}, recurring identities' largest group holds {largestShare:P1} of their grouped faces");
    Require(regroupSeconds < 300, "Regrouping 840,000 faces must take minutes at most.");
    Require(purity > 0.99, "Unknown groups must hold one planted identity each.");

    watch.Restart();
    var named = session.NameAutomatically();
    var wrongNames = named.Count(entry => entry.Value.Person != library.PersonOfIdentity[library.Identity[entry.Key]]);
    Console.WriteLine($"people-scale: automatic naming in {watch.Elapsed.TotalSeconds:F1} s: {named.Count:N0} faces named, {wrongNames} wrongly");
    Require(wrongNames == 0, "Automatic names must never name a face wrongly on the planted identities.");

    watch.Restart();
    var twins = FaceTwins.Find(library.Faces, neighbours, library.Items);
    Console.WriteLine($"people-scale: twin sets in {watch.Elapsed.TotalSeconds:F2} s ({twins.Distinct().Count():N0} sets)");

    // Answers: name the first 20 faces (in review order) of recurring unknown groups as a new person, one answer at
    // a time, and time the relearning each needs before the sheet can show its next state.
    var listings = UnknownGroupListing.WhoIsThisOrder(UnknownGroupListing.List(session));
    Console.WriteLine($"people-scale: {listings.Count(listing => listing.Recurring):N0} recurring and {listings.Count(listing => !listing.Recurring):N0} one-day unknown groups");
    var timeIndex = new PeopleTimeIndex(library.Items);
    var context = new NameCandidateContext(new RelationshipGraph([]), timeIndex);
    var answerTimes = new List<double>();
    var candidateTimes = new List<double>();
    foreach (var listing in listings.Where(listing => listing.Recurring).Take(40))
    {
      var sheet = listing.ReviewOrder.Take(20).ToArray();
      watch.Restart();
      _ = NameCandidates.For(session, sheet, context);
      candidateTimes.Add(watch.Elapsed.TotalMilliseconds);

      var person = session.AddPerson(new LearningPerson(true));
      watch.Restart();
      foreach (var face in sheet)
      {
        session.Intents.SetAnswer(face, FaceAnswer.Person, person);
      }

      var result = session.Relearn(sheet);
      answerTimes.Add(watch.Elapsed.TotalMilliseconds);
      Require(sheet.All(face => session.Owner[face] == person), "Answered faces take their person at once.");
      Require(result.AffectedFaces >= sheet.Length, "Relearning covers the answered faces.");
    }

    var answerP95 = Percentile(answerTimes, 0.95);
    var candidateP95 = Percentile(candidateTimes, 0.95);
    Console.WriteLine($"people-scale: relearning after one answer of 20 faces: median {Percentile(answerTimes, 0.5):F1} ms, 95th percentile {answerP95:F1} ms over {answerTimes.Count} answers");
    Console.WriteLine($"people-scale: name candidates for a 20-face sheet: median {Percentile(candidateTimes, 0.5):F1} ms, 95th percentile {candidateP95:F1} ms");
    Require(answerP95 <= 100, "After an answer, the affected faces' next state must be ready within 100 ms.");
    Require(candidateP95 <= 50, "Name candidates must answer within 50 ms.");

    watch.Restart();
    var fits = PersonFaceReview.FitOf(session, 0);
    Console.WriteLine($"people-scale: fit bands for a person with {fits.Count:N0} faces in {watch.Elapsed.TotalMilliseconds:F0} ms");

    watch.Restart();
    listings = UnknownGroupListing.WhoIsThisOrder(UnknownGroupListing.List(session));
    var counts = NamingSummary.Count(session);
    Console.WriteLine($"people-scale: unknown group listing and naming counts in {watch.Elapsed.TotalMilliseconds:F0} ms ({listings.Count(listing => listing.Recurring):N0} groups seen on two days or more, {counts.AutomaticallyNamedFaces:N0} named for you)");
    watch.Restart();
    var owners = PersonFaceReview.GroupOwners(session, listings.Select(listing => listing.Group));
    Console.WriteLine($"people-scale: group owners for {listings.Count:N0} groups in {watch.Elapsed.TotalMilliseconds:F0} ms ({owners.Count:N0} clearly a named person)");
    watch.Restart();
    var mayBe = PersonFaceReview.SuggestedFacesFor(session, 0, listings, owners);
    Console.WriteLine($"people-scale: faces that may be a person ({mayBe.Count:N0}) in {watch.Elapsed.TotalMilliseconds:F0} ms");
    watch.Restart();
    var portraits = PersonPortraits.Build(session, _ => false, _ => true);
    Console.WriteLine($"people-scale: portraits for {portraits.Count:N0} persons in {watch.Elapsed.TotalMilliseconds:F0} ms");

    // A hard case for regrouping: every face good and free, a link of 0 so that most nearest faces of every face are
    // candidate pairs (about 20 million, many between different people), and an average threshold of 0.55 so that
    // most checks fail and the failed-pair cache fills.
    var all = library.Faces;
    var stressFaces = new FaceLearningFaces(
            all.Embeddings,
            all.Item,
            Enumerable.Repeat(100, faceCount).ToArray(),
            Enumerable.Repeat(0.95f, faceCount).ToArray(),
            Enumerable.Repeat(100f, faceCount).ToArray(),
            new float[faceCount]);
    var stress = new FaceLearningSession(
            stressFaces,
            neighbours,
            library.Items,
            [],
            library.Names,
            new FaceIntentState(faceCount),
            new FaceCalibrationResult(0f, 0.55f, 0, 0));
    watch.Restart();
    stress.Regroup();
    var stressSeconds = watch.Elapsed.TotalSeconds;
    var (stressGrouped, stressPurity, _) = GroupQuality(stress, library);
    Console.WriteLine($"people-scale: hard regrouping (every face a seed, link 0, average 0.55) in {stressSeconds:F1} s: {stress.Groups.Count:N0} groups holding {stressGrouped:N0} faces, purity {stressPurity:P2}");
    Require(stressSeconds < 300, "Regrouping must take minutes at most even when every pair is a candidate.");
    MeasurePlacesAndCircles(session, library.Items);
    AnimalSetsAtLibrarySize(library, neighbours, intents, calibration);
    Console.WriteLine($"people-scale: total {total.Elapsed.TotalSeconds:F1} s");
  }

  private static double Percentile(List<double> values, double share)
  {
    if (values.Count == 0)
    {
      return 0;
    }

    var sorted = values.Order().ToArray();
    return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(share * sorted.Length) - 1)];
  }

  private static (int Grouped, double Purity, double LargestShare) GroupQuality(FaceLearningSession session, SyntheticLibrary library)
  {
    var grouped = 0;
    var pure = 0;
    var largest = new Dictionary<int, int>();
    var totals = new Dictionary<int, int>();
    foreach (var group in session.Groups)
    {
      var counts = group.Faces.GroupBy(face => library.Identity[face]).Select(g => (Identity: g.Key, Count: g.Count())).ToArray();
      var top = counts.MaxBy(entry => entry.Count);
      grouped += group.Faces.Length;
      pure += top.Count;
      foreach (var (identity, count) in counts)
      {
        largest[identity] = Math.Max(largest.GetValueOrDefault(identity), count);
        totals[identity] = totals.GetValueOrDefault(identity) + count;
      }
    }

    var recurring = totals.Keys.Where(identity => library.IdentitySize[identity] >= 10).ToArray();
    var share = recurring.Length == 0 ? 1 : recurring.Sum(identity => (double)largest[identity]) / recurring.Sum(identity => totals[identity]);
    return (grouped, grouped == 0 ? 1 : (double)pure / grouped, share);
  }

  private sealed record SyntheticLibrary
  {
    public required FaceLearningFaces Faces { get; init; }

    /// <summary>The int8 embeddings, 512 values a face.</summary>
    public required sbyte[] Values { get; init; }

    public required int[] Px { get; init; }

    public required float[] Score { get; init; }

    public required float[] Sharpness { get; init; }

    public required float[] Yaw { get; init; }

    public required float[] Boxes { get; init; }

    public required int[] Identity { get; init; }

    public required int[] IdentitySize { get; init; }

    public required int[][] Members { get; init; }

    public required int[] PersonOfIdentity { get; init; }

    public required FaceLearningItem[] Items { get; init; }

    public required FaceItemNames[] Names { get; init; }

    public int IdentityCount => IdentitySize.Length;

    public int PersonCount { get; init; }
  }

  // Identity sizes: 100 named people with 300 to 4,000 faces, 6,000 unnamed people seen again (3 to 60 faces),
  // and passers-by with 1 to 4 faces for the rest.
  private static SyntheticLibrary Synthesize(int faceCount, int itemCount, int seed)
  {
    var random = new Random(seed);
    var sizes = new List<int>();
    var persons = new List<int>();
    var remaining = faceCount;
    var scale = faceCount / 840_000.0;
    for (var p = 0; p < 100 && remaining > 0; p++)
    {
      var size = Math.Min(remaining, Math.Max(20, (int)((300 + random.Next(3700)) * scale)));
      sizes.Add(size);
      persons.Add(p);
      remaining -= size;
    }

    for (var u = 0; u < (int)(6000 * scale) && remaining > 0; u++)
    {
      var size = Math.Min(remaining, 3 + random.Next(58));
      sizes.Add(size);
      persons.Add(-1);
      remaining -= size;
    }

    while (remaining > 0)
    {
      var size = Math.Min(remaining, 1 + random.Next(4));
      sizes.Add(size);
      persons.Add(-1);
      remaining -= size;
    }

    var identity = new int[faceCount];
    var members = new int[sizes.Count][];
    var face = 0;
    for (var i = 0; i < sizes.Count; i++)
    {
      members[i] = new int[sizes[i]];
      for (var j = 0; j < sizes[i]; j++)
      {
        members[i][j] = face;
        identity[face++] = i;
      }
    }

    var values = new sbyte[faceCount * D];
    var item = new int[faceCount];
    var px = new int[faceCount];
    var score = new float[faceCount];
    var sharpness = new float[faceCount];
    var yaw = new float[faceCount];
    var boxes = new float[faceCount * 4];
    var centres = new float[sizes.Count * D];
    Parallel.For(0, sizes.Count, i =>
    {
      var r = new Random(seed ^ (i * 7919));
      var centre = centres.AsSpan(i * D, D);
      for (var d = 0; d < D; d++)
      {
        centre[d] = Gaussian(r);
      }

      FaceEmbeddingMatrix.Normalize(centre);
    });
    Parallel.For(0, faceCount, () => new float[D], (f, _, v) =>
    {
      var r = new Random(seed + (f * 31));
      var centre = centres.AsSpan(identity[f] * D, D);
      // Noise from 0.5 to 1.0 of the centre's length: same-person similarities from about 0.5 to 0.8.
      var sigma = (0.5 + (r.NextDouble() * 0.5)) / Math.Sqrt(D);
      for (var d = 0; d < D; d++)
      {
        v[d] = centre[d] + (float)(Gaussian(r) * sigma);
      }

      FaceEmbeddingMatrix.Normalize(v);
      FaceEmbeddingMatrix.Quantize(v, values.AsSpan(f * D, D));
      item[f] = r.Next(itemCount);
      px[f] = 24 + (int)(-Math.Log(1 - r.NextDouble()) * 60);
      score[f] = 0.75f + (float)(r.NextDouble() * 0.25);
      sharpness[f] = (float)Math.Exp(4 + (r.NextDouble() * 3));
      yaw[f] = (float)(r.NextDouble() * 0.6);
      var width = 0.03f + (float)(r.NextDouble() * 0.5);
      boxes[f * 4] = 0.2f + (float)(r.NextDouble() * 0.6);
      boxes[(f * 4) + 1] = 0.2f + (float)(r.NextDouble() * 0.6);
      boxes[(f * 4) + 2] = width;
      boxes[(f * 4) + 3] = width * 1.2f;
      return v;
    }, _ => { });

    var items = new FaceLearningItem[itemCount];
    var start = new DateTime(2005, 1, 1);
    for (var i = 0; i < itemCount; i++)
    {
      var time = start.AddSeconds(random.NextDouble() * 20 * 365.25 * 86400);
      items[i] = new FaceLearningItem(time, CaptureSecond: time.Ticks / TimeSpan.TicksPerSecond);
    }

    var names = new FaceItemNames[itemCount];
    return new SyntheticLibrary
    {
      Faces = new FaceLearningFaces(new FaceEmbeddingMatrix(values), item, px, score, sharpness, yaw, boxes),
      Values = values,
      Px = px,
      Score = score,
      Sharpness = sharpness,
      Yaw = yaw,
      Boxes = boxes,
      Identity = identity,
      IdentitySize = [.. sizes],
      Members = members,
      PersonOfIdentity = [.. persons],
      Items = items,
      Names = names,
      PersonCount = persons.Count(p => p >= 0),
    };
  }

  // The top 32 of each face's identity members (up to 48 of them, sampled) and 24 random other faces.
  private static FaceNeighbourTable NearestFaces(SyntheticLibrary library, Func<int, int>? setOf = null)
  {
    var n = library.Faces.Count;
    var ids = new int[n * K];
    var sims = new float[n * K];
    Parallel.For(0, n, () => (Ids: new int[80], Sims: new float[80]), (face, _, buffer) =>
    {
      var r = new Random(face * 131);
      var members = library.Members[library.Identity[face]];
      var count = 0;
      if (members.Length <= 49)
      {
        foreach (var other in members)
        {
          if (other != face)
          {
            buffer.Ids[count++] = other;
          }
        }
      }
      else
      {
        while (count < 48)
        {
          var other = members[r.Next(members.Length)];
          if (other != face && Array.IndexOf(buffer.Ids, other, 0, count) < 0)
          {
            buffer.Ids[count++] = other;
          }
        }
      }

      for (var extra = 0; extra < 24 || count < K; extra++)
      {
        var other = r.Next(n);
        if (setOf is not null && setOf(other) != setOf(face))
        {
          extra--;
          continue;
        }

        if (other != face && Array.IndexOf(buffer.Ids, other, 0, count) < 0)
        {
          buffer.Ids[count++] = other;
        }
      }

      for (var i = 0; i < count; i++)
      {
        buffer.Sims[i] = library.Faces.Embeddings.Cosine(face, buffer.Ids[i]);
      }

      Array.Sort(buffer.Sims, buffer.Ids, 0, count);
      var row = face * K;
      for (var j = 0; j < K; j++)
      {
        // Stored as int8 × 127, as the nearest-face sweep keeps them.
        ids[row + j] = buffer.Ids[count - 1 - j];
        sims[row + j] = MathF.Round(buffer.Sims[count - 1 - j] * 127f) / 127f;
      }

      return buffer;
    }, _ => { });

    return new FaceNeighbourTable(n, K, ids, sims);
  }

  /// <summary>
  /// The person set and two animal sets at library size (issue #74): the 840,000 faces of people of the person case and
  /// 100,000 animal faces in the same 1,000,000 minnex items, half cats and half dogs, each an identity's centre plus
  /// noise in the 384 values of the animal model (the values past them zero), with nearest faces found within each set.
  /// One session learns every set with the limits of the person case; no group, owner or suggestion crosses a set; the
  /// statistics a person read and a pet read work out over the minnex items are timed.
  /// </summary>
  private static void AnimalSetsAtLibrarySize(SyntheticLibrary people, FaceNeighbourTable peopleNeighbours, FaceIntentState peopleIntents, FaceCalibrationResult calibration)
  {
    var total = Stopwatch.StartNew();
    var watch = Stopwatch.StartNew();
    var animals = Synthesize(100_000, people.Items.Length, seed: 20261123);
    for (var face = 0; face < animals.Faces.Count; face++)
    {
      animals.Values.AsSpan((face * D) + FaceLearningSet.AnimalDimensions, D - FaceLearningSet.AnimalDimensions).Clear();
    }

    // Cats are the even identities, dogs the odd ones.
    byte SpeciesOf(int animal) => (byte)(animals.Identity[animal] % 2 == 0 ? FaceSetKind.Cat : FaceSetKind.Dog);
    var animalLibrary = animals with { Faces = new FaceLearningFaces(new FaceEmbeddingMatrix(animals.Values), animals.Faces.Item, animals.Px, animals.Score, animals.Sharpness, animals.Yaw, animals.Boxes) };
    var animalNeighbours = NearestFaces(animalLibrary, animal => SpeciesOf(animal));
    var p = people.Faces.Count;
    var n = p + animals.Faces.Count;
    var set = new byte[n];
    for (var animal = 0; animal < animals.Faces.Count; animal++)
    {
      set[p + animal] = SpeciesOf(animal);
    }

    var ids = new int[n * K];
    var sims = new float[n * K];
    Array.Fill(ids, -1);
    for (var face = 0; face < p; face++)
    {
      peopleNeighbours.Faces(face).CopyTo(ids.AsSpan(face * K, K));
      peopleNeighbours.Similarities(face).CopyTo(sims.AsSpan(face * K, K));
    }

    for (var animal = 0; animal < animals.Faces.Count; animal++)
    {
      var list = animalNeighbours.Faces(animal);
      for (var j = 0; j < list.Length; j++)
      {
        ids[((p + animal) * K) + j] = p + list[j];
      }

      animalNeighbours.Similarities(animal).CopyTo(sims.AsSpan((p + animal) * K, K));
    }

    var faces = new FaceLearningFaces(
        new FaceEmbeddingMatrix([.. people.Values, .. animals.Values]),
        [.. people.Faces.Item, .. animals.Faces.Item],
        [.. people.Px, .. animals.Px],
        [.. people.Score, .. animals.Score],
        [.. people.Sharpness, .. animals.Sharpness],
        [.. people.Yaw, .. animals.Yaw],
        [.. people.Boxes, .. animals.Boxes],
        set);
    var neighbours = new FaceNeighbourTable(n, K, ids, sims);

    // The pets are the named identities of the animals, of the species of their faces; a quarter of their faces carry the
    // user's answer, as for people.
    var persons = Enumerable.Repeat(new LearningPerson(true), people.PersonCount).ToList();
    var petOfIdentity = new int[animals.IdentityCount];
    Array.Fill(petOfIdentity, -1);
    for (var identity = 0; identity < animals.IdentityCount; identity++)
    {
      if (animals.PersonOfIdentity[identity] >= 0)
      {
        petOfIdentity[identity] = persons.Count;
        persons.Add(new LearningPerson(true, Pet: true, Species: identity % 2 == 0 ? FaceSetKind.Cat : FaceSetKind.Dog));
      }
    }

    var intents = new FaceIntentState(n);
    for (var face = 0; face < p; face++)
    {
      if (peopleIntents.Answer[face] == FaceAnswer.Person)
      {
        intents.SetAnswer(face, FaceAnswer.Person, peopleIntents.AnswerPerson[face]);
      }
    }

    for (var animal = 0; animal < animals.Faces.Count; animal++)
    {
      if (petOfIdentity[animals.Identity[animal]] is var pet and >= 0 && (animal % 4) == 0)
      {
        intents.SetAnswer(p + animal, FaceAnswer.Person, pet);
      }
    }

    Console.WriteLine($"people-scale with animals: {n:N0} faces ({animals.Faces.Count:N0} of animals) in {people.Items.Length:N0} minnex items, {persons.Count - people.PersonCount} pets, made in {watch.Elapsed.TotalSeconds:F1} s");
    watch.Restart();
    var session = new FaceLearningSession(faces, neighbours, people.Items, persons, people.Names, intents, calibration);
    Console.WriteLine($"people-scale with animals: owners, people per minnex item and average faces in {watch.Elapsed.TotalSeconds:F1} s");
    watch.Restart();
    session.SuggestAll();
    var suggestSeconds = watch.Elapsed.TotalSeconds;
    watch.Restart();
    session.Regroup();
    var regroupSeconds = watch.Elapsed.TotalSeconds;
    watch.Restart();
    var named = session.NameAutomatically();
    var namingSeconds = watch.Elapsed.TotalSeconds;
    Console.WriteLine($"people-scale with animals: suggestions in {suggestSeconds:F1} s, regrouping in {regroupSeconds:F1} s ({session.Groups.Count:N0} groups), automatic naming in {namingSeconds:F1} s ({named.Count:N0} named)");
    Require(regroupSeconds < 300, "Regrouping every set must take minutes at most.");
    Require(session.Groups.All(group => group.Faces.Select(face => set[face]).Distinct().Count() == 1), "No group holds faces of two sets.");
    bool Fits(int person, int face) => person < 0 || persons[person].Fits((FaceSetKind)set[face]);
    Require(Enumerable.Range(0, n).All(face => Fits(session.Owner[face], face) && Fits(session.SuggestionPerson[face], face)), "No face is owned by or suggested as someone of another kind.");
    var wrongAnimals = named.Count(entry => entry.Key >= p && entry.Value.Person != petOfIdentity[animals.Identity[entry.Key - p]]);
    var animalNames = named.Count(entry => entry.Key >= p);
    Console.WriteLine($"people-scale with animals: {animalNames:N0} animal faces named for you, {wrongAnimals} wrongly");
    var animalGroups = session.Groups.Where(group => set[group.Faces[0]] != (byte)FaceSetKind.Person).ToList();
    var pure = animalGroups.Sum(group => group.Faces.GroupBy(face => animals.Identity[face - p]).Max(g => g.Count()));
    var grouped = animalGroups.Sum(group => group.Faces.Length);
    Console.WriteLine($"people-scale with animals: {animalGroups.Count:N0} groups of animals holding {grouped:N0} faces, purity {(grouped == 0 ? 1 : (double)pure / grouped):P2}");
    Require(grouped == 0 || (double)pure / grouped > 0.99, "Groups of animals hold one planted animal each.");

    // An answer on 20 animal faces of a recurring group relearns within the limit of the person case.
    var answerTimes = new List<double>();
    foreach (var listing in UnknownGroupListing.WhoIsThisOrder(UnknownGroupListing.List(session)).Where(listing => listing.Recurring && set[listing.Group.Key] != (byte)FaceSetKind.Person).Take(20))
    {
      var sheet = listing.ReviewOrder.Take(20).ToArray();
      var pet = session.AddPerson(new LearningPerson(true, Pet: true, Species: (FaceSetKind)set[sheet[0]]));
      watch.Restart();
      foreach (var face in sheet)
      {
        session.Intents.SetAnswer(face, FaceAnswer.Person, pet);
      }

      session.Relearn(sheet);
      answerTimes.Add(watch.Elapsed.TotalMilliseconds);
      Require(sheet.All(face => session.Owner[face] == pet), "Answered animal faces take their pet at once.");
    }

    var answerP95 = Percentile(answerTimes, 0.95);
    Console.WriteLine($"people-scale with animals: relearning after one answer of 20 animal faces: 95th percentile {answerP95:F1} ms over {answerTimes.Count} answers");
    Require(answerP95 <= 100, "After an answer on animal faces, the next state must be ready within 100 ms.");

    // What a person read and a pet read work out over the minnex items: one look through them each.
    var aPet = petOfIdentity.First(pet => pet >= 0);
    watch.Restart();
    var personStatistics = PersonStatistics.For(session, 0, _ => false);
    var personMs = watch.Elapsed.TotalMilliseconds;
    watch.Restart();
    var petStatistics = PersonStatistics.For(session, aPet, _ => false);
    var petMs = watch.Elapsed.TotalMilliseconds;
    Console.WriteLine($"people-scale with animals: the statistics of a person ({personStatistics.PhotoCount:N0} photos) in {personMs:F0} ms and of a pet ({petStatistics.PhotoCount:N0} photos) in {petMs:F0} ms");
    Require(personMs < 2_000 && petMs < 2_000, "A person read and a pet read look through the minnex items in seconds at most.");
    watch.Restart();
    var petFits = PersonFaceReview.FitOf(session, aPet);
    Console.WriteLine($"people-scale with animals: fit bands for a pet with {petFits.Count:N0} faces in {watch.Elapsed.TotalMilliseconds:F0} ms; total {total.Elapsed.TotalSeconds:F1} s");
  }

  private static float Gaussian(Random random)
  {
    var u1 = 1.0 - random.NextDouble();
    var u2 = random.NextDouble();
    return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
  }

  // Whose place, recurring places and circles over every minnex item: 60% with a position, most of those around 300
  // places people return to, the rest spread over a country; people from the learned faces.
  private static void MeasurePlacesAndCircles(FaceLearningSession session, FaceLearningItem[] items)
  {
    var random = new Random(4242);
    var spots = Enumerable.Range(0, 300).Select(_ => (Lat: 58 + (random.NextDouble() * 12), Lon: 5 + (random.NextDouble() * 20))).ToArray();
    var placed = new PlacedItem?[items.Length];
    var recurring = new List<RecurringPlaceItem>();
    for (var item = 0; item < items.Length; item++)
    {
      if (random.NextDouble() >= 0.6)
      {
        continue;
      }

      double lat;
      double lon;
      if (random.NextDouble() < 0.7)
      {
        var spot = spots[random.Next(spots.Length)];
        lat = spot.Lat + ((random.NextDouble() - 0.5) * 0.001);
        lon = spot.Lon + ((random.NextDouble() - 0.5) * 0.002);
      }
      else
      {
        lat = 58 + (random.NextDouble() * 12);
        lon = 5 + (random.NextDouble() * 20);
      }

      var time = items[item].CaptureTime!.Value;
      placed[item] = new PlacedItem(lat, lon, false, MonthNumber.Of(time));
      recurring.Add(new RecurringPlaceItem(item, lat, lon, time, [.. session.ItemPeople[item].Select(p => p.Person)]));
    }

    var watch = Stopwatch.StartNew();
    var grid = new PlacedItemGrid(placed);
    var targets = spots.Take(50)
            .Select((spot, i) => new WhosePlaceTarget(i, false, spot.Lat, spot.Lon, 80, MonthNumber.Of(2005 + (i % 10), 1), MonthNumber.Of(2015 + (i % 10), 12)))
            .Concat(spots.Skip(50).Take(20).Select((spot, i) => new WhosePlaceTarget(100 + i, true, spot.Lat, spot.Lon, 150, Stints: [(MonthNumber.Of(2010, 1), null)])))
            .ToArray();
    var matches = WhosePlace.Match(grid, targets);
    Console.WriteLine($"people-scale: whose place for {recurring.Count:N0} located minnex items and {targets.Length} places in {watch.Elapsed.TotalMilliseconds:F0} ms ({matches.Count:N0} at a place)");
    watch.Restart();
    var one = WhosePlace.ItemsAt(grid, targets[0]);
    Console.WriteLine($"people-scale: minnex items at one changed home ({one.Count:N0}) in {watch.Elapsed.TotalMilliseconds:F1} ms");
    watch.Restart();
    var places = RecurringPlaces.Find(recurring, [], [.. targets.Select(t => new PlaceCircle(t.Latitude, t.Longitude, t.RadiusM))], [], []);
    Console.WriteLine($"people-scale: recurring places over {recurring.Count:N0} located minnex items in {watch.Elapsed.TotalSeconds:F1} s ({places.Count:N0} places, {places.Count(p => !p.Covered):N0} not covered)");
    Require(places.Count >= 250, "The places photos keep coming back to are found.");

    // Circles: 100 named persons in 15 planted circles of friends, family or colleagues, and 300 recurring unknown
    // groups that each go with one circle. A third of the minnex items show 1 to 4 members of one circle, sometimes
    // with someone from outside it; one in ten minnex items is a burst frame of the previous one.
    watch.Restart();
    var circleOf = Enumerable.Range(0, 100).Select(person => person % 15).ToArray();
    var circleMembers = Enumerable.Range(0, 15).Select(c => Enumerable.Range(0, 100).Where(person => circleOf[person] == c).ToArray()).ToArray();
    var circleItems = new List<CircleItem>(items.Length / 3);
    long moment = 0;
    for (var item = 0; item < items.Length; item++)
    {
      if (random.NextDouble() >= 0.1)
      {
        moment++;
      }

      if (random.NextDouble() >= 1.0 / 3)
      {
        continue;
      }

      var c = random.Next(15);
      var persons = new HashSet<int>();
      var count = 1 + random.Next(4);
      while (persons.Count < Math.Min(count, circleMembers[c].Length))
      {
        persons.Add(circleMembers[c][random.Next(circleMembers[c].Length)]);
      }

      if (random.NextDouble() < 0.2)
      {
        persons.Add(random.Next(100));
      }

      int[] groups = random.NextDouble() < 0.1 ? [1_000_000 + (c * 20) + random.Next(20)] : [];
      circleItems.Add(new CircleItem(moment, items[item].CaptureTime, null, [.. persons], groups));
    }

    var graph = SocialCircles.Graph(circleItems, me: 0);
    var circles = SocialCircles.FindCircles(graph);
    var named = circles.SelectMany(circle => circle.Where(key => key[0] == 'p').Select(key => (Circle: circle, Person: int.Parse(key.AsSpan(1)))))
            .GroupBy(entry => entry.Circle)
            .Select(group => group.GroupBy(entry => circleOf[entry.Person]).Max(g => g.Count()) / (double)group.Count())
            .ToArray();
    Console.WriteLine($"people-scale: co-appearance graph and circles over {circleItems.Count:N0} minnex items with people in {watch.Elapsed.TotalSeconds:F1} s ({graph.Nodes.Count:N0} nodes, {graph.Edges.Count:N0} links, {circles.Count} circles, named members in their planted circle {named.Average():P1})");
    Require(circles.Count >= 10 && named.Average() > 0.9, "Louvain finds the planted circles.");
  }
}
