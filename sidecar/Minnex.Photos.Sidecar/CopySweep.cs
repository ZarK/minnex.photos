using System.Text.Json;
using Microsoft.Data.Sqlite;
using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>A file copy as a copy sweep reads it: its minnex item, active revision, complete content hash, dHash, large tier, facts and relative path.</summary>
internal sealed record SweepFile(
    string FileCopyId,
    string MinnexItemId,
    bool MinnexItemActive,
    string? RevisionId,
    bool Damaged,
    string? ContentHash,
    long? Dhash,
    string? LargeTierPath,
    CopyFileFacts? Facts,
    string? RelativePath = null)
{
  /// <summary>A file copy a sweep can compare: an active revision that is not damaged, in a minnex item that is not deleted.</summary>
  public bool Comparable => RevisionId is not null && !Damaged && MinnexItemActive;
}

/// <summary>Two file copies of one photo that their recorded capture data or explicit metadata pairs.</summary>
internal enum CapturePairKind
{
  /// <summary>A Live Photo: a still and its clip with the same content identifier.</summary>
  LivePhoto,

  /// <summary>A RAW and the processed still the camera wrote at the same recorded moment.</summary>
  Raw,

  /// <summary>An original and the edited version that explicit metadata names for it.</summary>
  EditedVersion,
}

/// <summary>
/// A still and the file copy its capture pairs it with: the clip of a Live Photo, or the RAW of a RAW+JPEG pair. For
/// <see cref="CapturePairKind.EditedVersion"/>, <see cref="Still"/> is the original and <see cref="Partner"/> its edited version.
/// </summary>
internal readonly record struct CapturePair(string Still, string Partner, CapturePairKind Kind);

/// <summary>What one copy sweep found and decided, before anything is written.</summary>
/// <param name="Components">The file copies that are one minnex item after the sweep, for every group that spans two or more minnex items.</param>
/// <param name="Swept">The file copies the sweep compared, with the revision it read them at.</param>
internal sealed record CopySweepResult(
    IReadOnlyDictionary<string, SweepFile> Files,
    IReadOnlyList<CopyPairDecision> Decisions,
    IReadOnlyList<CapturePair> Pairs,
    IReadOnlyList<VersionStatement> Statements,
    IReadOnlyList<IReadOnlyList<string>> Components,
    IReadOnlyList<CopyFileFacts> NewFacts,
    IReadOnlyList<(string FileCopyId, string RevisionId)> Swept,
    IReadOnlyList<SubtaskCount> Counts)
{
  public static readonly CopySweepResult Empty = new(
      new Dictionary<string, SweepFile>(StringComparer.Ordinal),
      Array.Empty<CopyPairDecision>(),
      Array.Empty<CapturePair>(),
      Array.Empty<VersionStatement>(),
      Array.Empty<IReadOnlyList<string>>(),
      Array.Empty<CopyFileFacts>(),
      Array.Empty<(string, string)>(),
      Array.Empty<SubtaskCount>());
}

/// <summary>The file copies a copy sweep pairs the files it sweeps with.</summary>
internal enum CopyPartners
{
  /// <summary>
  /// Every rule: the same bytes, the same capture second, content identifier or recorded moment, look-alikes by image
  /// embedding and the dHash index; Live Photos and RAW pairs join by their recorded capture data.
  /// </summary>
  All,

  /// <summary>The dHash index alone: the same picture made smaller, saved again or turned. No capture pair joins.</summary>
  Pictures,
}

/// <summary>
/// One pass of copy detection over the new or changed file copies of a job, against the whole
/// library. It finds the file copies each can pair with (the same bytes, the same capture second,
/// look-alikes, dHashes within 4 bits in the library, the same content identifier, a RAW's
/// processed still), loads them with every file copy of their minnex items, and decides with the
/// copy library: the media-content face veto first, the aligned pixel test on the large tiers for
/// the pairs no veto refused, then complete-link joining that never splits a minnex item and never
/// crosses a user's "not the same photo". Live Photos pair by their recorded content identifier;
/// RAW+JPEG pairs join on capture evidence or matching stem within 1 second verified by visual
/// similarity against the RAW preview; an original and its edited version join by the statement of
/// explicit metadata that names them (<see cref="VersionStatements"/>), which only the user's "not
/// the same photo" keeps apart. A file copy swept at its revision before is not swept again. With
/// <see cref="CopyPartners.Pictures"/> it pairs the files only with the dHash index, by the same
/// face veto, pixel test and joining.
/// </summary>
internal static class CopySweep
{
  /// <summary>Pictures a sweep keeps decoded: pairs come sorted by their first file copy, so pictures are reused close together.</summary>
  public const int PictureCacheCapacity = 512;

  public const string CandidatesCounter = "candidate_pairs";
  public const string DecisionsCounter = "decisions";
  public const string PixelTestsCounter = "pixel_tests";
  public const string PairsCounter = "capture_pairs";
  public const string SweptCounter = "swept_file_copies";

  private const int VersionStatementsChunkSize = 500;

  public static CopySweepResult Run(
      string databasePath,
      IReadOnlyCollection<string> fileCopyIds,
      IFileCopyCaptureSource captures,
      IStageCpuPermits? permits,
      CancellationToken cancellationToken,
      bool sweepAgain = false,
      CopyPartners partnersBy = CopyPartners.All,
      CopyThresholds? thresholds = null,
      HighThresholdDhashCache? dhashCache = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    return RunCore(
        databasePath,
        borrowedConnection: null,
        fileCopyIds,
        captures,
        permits,
        cancellationToken,
        sweepAgain,
        partnersBy,
        thresholds,
        dhashCache);
  }

  public static CopySweepResult Run(
      SqliteConnection connection,
      IReadOnlyCollection<string> fileCopyIds,
      IFileCopyCaptureSource captures,
      IStageCpuPermits? permits,
      CancellationToken cancellationToken,
      bool sweepAgain = false,
      CopyPartners partnersBy = CopyPartners.All,
      CopyThresholds? thresholds = null,
      HighThresholdDhashCache? dhashCache = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    return RunCore(
        databasePath: null,
        connection,
        fileCopyIds,
        captures,
        permits,
        cancellationToken,
        sweepAgain,
        partnersBy,
        thresholds,
        dhashCache);
  }

  private static CopySweepResult RunCore(
      string? databasePath,
      SqliteConnection? borrowedConnection,
      IReadOnlyCollection<string> fileCopyIds,
      IFileCopyCaptureSource captures,
      IStageCpuPermits? permits,
      CancellationToken cancellationToken,
      bool sweepAgain,
      CopyPartners partnersBy,
      CopyThresholds? thresholds,
      HighThresholdDhashCache? dhashCache)
  {
    T Read<T>(Func<SqliteConnection, T> action)
    {
      if (databasePath is not null)
      {
        using var owned = PipelineSqlite.OpenRead(databasePath);
        return action(owned);
      }

      return action(borrowedConnection!);
    }

    var newFacts = new List<CopyFileFacts>();
    var (limits, files) = Read(connection =>
    {
      var resolvedLimits = thresholds ?? CopyThresholds.Read(connection);
      var dirty = CopySweepStore.ReadFiles(connection, fileCopyIds);
      var swept = CopyFileFactsStore.ReadSwept(connection, dirty.Keys);
      var toSweep = dirty.Values
          .Where(file => file.Comparable && (sweepAgain || !swept.TryGetValue(file.FileCopyId, out var revision) || revision != file.RevisionId))
          .OrderBy(file => file.FileCopyId, StringComparer.Ordinal)
          .ToArray();
      var loaded = new Dictionary<string, SweepFile>(StringComparer.Ordinal);
      if (toSweep.Length > 0)
      {
        foreach (var file in WithFacts(connection, toSweep, captures, newFacts, cancellationToken))
        {
          loaded[file.FileCopyId] = file;
        }
      }

      return (resolvedLimits, loaded);
    });
    if (files.Count == 0)
    {
      return CopySweepResult.Empty;
    }

    var involving = files.Keys.ToHashSet(StringComparer.Ordinal);
    // Decode large tiers for rotated dHashes with no SQLite read connection open.
    var turned = TurnedHashes(files.Values.ToArray(), permits, cancellationToken);

    // The file copies each new file can pair with, anywhere in the library.
    var all = partnersBy == CopyPartners.All;
    var partners = new HashSet<string>(StringComparer.Ordinal);
    var canonicalOf = new Dictionary<string, string>(StringComparer.Ordinal);
    var statementMap = new Dictionary<(string FileCopyId, string Source), VersionStatement>();
    if (all)
    {
      // Evaluate explicit metadata version statements in bounded chunks with short-lived read connections.
      foreach (var chunk in involving.OrderBy(id => id, StringComparer.Ordinal).Chunk(VersionStatementsChunkSize))
      {
        cancellationToken.ThrowIfCancellationRequested();
        var chunkStatements = Read(connection => VersionStatements.Find(connection, chunk));
        foreach (var statement in chunkStatements)
        {
          statementMap.TryAdd((statement.FileCopyId, statement.Source), statement);
        }
      }

      partners.UnionWith(statementMap.Values.Select(statement => statement.FileCopyId));
      partners.UnionWith(statementMap.Values.Select(statement => statement.OriginalFileCopyId).OfType<string>());
    }

    var statements = statementMap.Values
        .OrderBy(statement => statement.FileCopyId, StringComparer.Ordinal)
        .ThenBy(statement => statement.Source, StringComparer.Ordinal)
        .ToArray();

    // Load candidate partners, neighborhood files, witnesses, look-alikes, and refusals, then release SQLite before pixel tests.
    var (dhashPairs, comparable, byId, evidence, itemOf, neighbors, refused, existing) = Read(connection =>
    {
      if (all)
      {
        partners.UnionWith(CopySweepStore.SameBytes(connection, files.Values.Select(file => file.ContentHash)));
        var dirtyFacts = files.Values.Where(file => file.Facts is not null).Select(file => file.Facts!).ToArray();
        partners.UnionWith(CopyFileFactsStore.ReadByCaptureSecond(connection, dirtyFacts.Select(fact => fact.CaptureSecond).OfType<string>()).Keys);
        partners.UnionWith(CopyFileFactsStore.ReadByContentId(connection, dirtyFacts.Select(fact => fact.ContentId).OfType<string>()).Keys);
        partners.UnionWith(CopyFileFactsStore.ReadByMomentSecond(connection, dirtyFacts.Where(fact => fact.Moment is not null).Select(fact => fact.Moment!.Second)).Keys);
        partners.UnionWith(CopyFileFactsStore.ReadRawPairPartners(connection, dirtyFacts));
        var similar = SimilarItemsStore.Read(connection, files.Values.Select(file => file.MinnexItemId));
        var neighborItems = similar.Values.SelectMany(list => list.Neighbors).Select(neighbor => neighbor.MinnexItemId).ToHashSet(StringComparer.Ordinal);
        canonicalOf = CopySweepStore.CanonicalCopies(connection, neighborItems);
        partners.UnionWith(canonicalOf.Values);
      }

      var foundDhashPairs = FindDhashPairs(connection, files.Values, turned, limits.PerceptualHamming, dhashCache, cancellationToken);
      partners.UnionWith(foundDhashPairs.Select(pair => involving.Contains(pair.First) ? pair.Second : pair.First));
      partners.ExceptWith(files.Keys);

      // The partners and every file copy of the minnex items in play: the groups the joins must keep whole.
      var partnerRows = CopySweepStore.ReadFiles(connection, partners);
      var items = files.Values.Select(file => file.MinnexItemId)
          .Concat(partnerRows.Values.Where(file => file.MinnexItemActive).Select(file => file.MinnexItemId))
          .ToHashSet(StringComparer.Ordinal);
      var members = CopySweepStore.CopiesOf(connection, items).Where(id => !files.ContainsKey(id)).ToHashSet(StringComparer.Ordinal);
      members.UnionWith(partnerRows.Keys.Where(id => partnerRows[id].MinnexItemActive));
      var context = CopySweepStore.ReadFiles(connection, members).Values.Where(file => file.RevisionId is not null && file.MinnexItemActive).ToArray();
      foreach (var file in WithFacts(connection, context, captures, newFacts, cancellationToken))
      {
        files[file.FileCopyId] = file;
      }

      var allComparable = files.Values.Where(file => file.Comparable).ToArray();
      var comparableById = allComparable.ToDictionary(file => file.FileCopyId, StringComparer.Ordinal);
      var witnesses = CopySweepStore.FaceWitnesses(connection, allComparable);
      var allEvidence = allComparable.Select(file => EvidenceOf(file, turned.GetValueOrDefault(file.FileCopyId)) with { Faces = witnesses.GetValueOrDefault(file.FileCopyId) }).ToArray();
      var comparableItemOf = allComparable.ToDictionary(file => file.FileCopyId, file => file.MinnexItemId, StringComparer.Ordinal);

      // A minnex item's look-alikes are those of its canonical copy.
      var allNeighbors = new Dictionary<string, IReadOnlyList<CopyNeighbor>>(StringComparer.Ordinal);
      if (all)
      {
        var canonicalInPlay = CopySweepStore.CanonicalCopies(connection, allComparable.Select(file => file.MinnexItemId));
        var allSimilar = SimilarItemsStore.Read(connection, canonicalInPlay.Keys);
        canonicalOf = canonicalOf.Concat(CopySweepStore.CanonicalCopies(connection, allSimilar.Values.SelectMany(list => list.Neighbors).Select(neighbor => neighbor.MinnexItemId).Where(id => !canonicalOf.ContainsKey(id))))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var (itemId, canonicalCopy) in canonicalInPlay)
        {
          if (comparableById.ContainsKey(canonicalCopy) && allSimilar.TryGetValue(itemId, out var list))
          {
            allNeighbors[canonicalCopy] = list.Neighbors
                .Where(neighbor => canonicalOf.ContainsKey(neighbor.MinnexItemId))
                .Select(neighbor => new CopyNeighbor(canonicalOf[neighbor.MinnexItemId], neighbor.Cosine))
                .ToArray();
          }
        }
      }

      var allRefused = CopySweepStore.Refusals(connection, allComparable);
      var existingGroups = allComparable.GroupBy(file => file.MinnexItemId, StringComparer.Ordinal)
          .Where(group => group.Count() > 1)
          .Select(group => (IReadOnlyCollection<string>)group.Select(file => file.FileCopyId).ToArray())
          .ToArray();
      return (foundDhashPairs, allComparable, comparableById, allEvidence, comparableItemOf, allNeighbors, allRefused, existingGroups);
    });

    var candidates = CopyCandidates.Find(evidence, neighbors, involving, itemOf, dhashPairs, limits)
        .Concat(all ? ContentIdentifierCandidates(comparable, involving, itemOf) : Array.Empty<CopyCandidate>())
        .Where(candidate => (byId[candidate.First].Facts?.IsVideo ?? false) == (byId[candidate.Second].Facts?.IsVideo ?? false))
        .GroupBy(candidate => (candidate.First, candidate.Second))
        .Select(group => group.OrderBy(candidate => candidate.Source).First())
        .OrderBy(candidate => candidate.First, StringComparer.Ordinal)
        .ThenBy(candidate => candidate.Second, StringComparer.Ordinal)
        .ToArray();
    // Image decode and pixel similarity run after all SQLite read connections are disposed.
    var pictures = new SameShotPictureCache(id => byId[id].LargeTierPath is { } path ? SameShotPicture.TryLoad(path) : null, PictureCacheCapacity);
    var pixelTests = 0;
    var detection = CopyDetection.Run(
        evidence,
        candidates,
        pairs =>
        {
          var scores = new double?[pairs.Count];
          SweepParallel.For(permits, pairs.Count, index => scores[index] = pictures.Score(pairs[index].First, pairs[index].Second), cancellationToken);
          pixelTests = pairs.Count;
          return scores;
        },
        existing,
        refused,
        limits.SameShot);

    var pairs = all
        ? CapturePairs.Find(comparable, involving, pictures.Score, limits.SameShot)
            .Concat(statements
                .Where(statement => statement.OriginalFileCopyId is { } original && byId.ContainsKey(original) && byId.ContainsKey(statement.FileCopyId))
                .Select(statement => new CapturePair(statement.OriginalFileCopyId!, statement.FileCopyId, CapturePairKind.EditedVersion)))
            .ToArray()
        : Array.Empty<CapturePair>();
    var components = Components(comparable, detection, pairs, refused);
    var counts = new List<SubtaskCount> { new(SweptCounter, string.Empty, involving.Count), new(PixelTestsCounter, string.Empty, pixelTests) };
    counts.AddRange(candidates.GroupBy(candidate => candidate.Source).Select(group => new SubtaskCount(CandidatesCounter, SourceName(group.Key), group.Count())));
    counts.AddRange(detection.Decisions.GroupBy(decision => decision.Signal).Select(group => new SubtaskCount(DecisionsCounter, SignalName(group.Key), group.Count())));
    counts.AddRange(pairs.GroupBy(pair => pair.Kind).Select(group => new SubtaskCount(PairsCounter, PairSignal(group.Key), group.Count())));
    return new CopySweepResult(
        files,
        detection.Decisions,
        pairs,
        statements,
        components,
        newFacts,
        involving.Select(id => (id, files[id].RevisionId!)).ToArray(),
        counts);
  }

  /// <summary>
  /// Finds dHash candidate pairs for the swept files: uses the stored five-segment index for thresholds up to 4, and
  /// reuses or builds an in-memory <see cref="HighThresholdDhashIndex"/> with <c>t + 1</c> segments and no bucket limit
  /// for thresholds 5 to 63.
  /// </summary>
  private static IReadOnlyList<(string First, string Second)> FindDhashPairs(
      SqliteConnection connection,
      IEnumerable<SweepFile> sweptFiles,
      IReadOnlyDictionary<string, IReadOnlyList<long>> turned,
      int maxDistance,
      HighThresholdDhashCache? dhashCache,
      CancellationToken cancellationToken)
  {
    var withHash = sweptFiles
        .Where(file => file.Dhash is not null)
        .OrderBy(file => file.FileCopyId, StringComparer.Ordinal)
        .ToArray();
    if (withHash.Length == 0)
    {
      return Array.Empty<(string, string)>();
    }

    if (maxDistance <= CopyCandidates.IndexDhashDistance)
    {
      return CopySweepStore.NearestPairs(DhashSegmentStore.Near(
          connection,
          withHash.Select(file => new DhashQuery(file.FileCopyId, file.RevisionId!, file.Dhash!.Value, turned.GetValueOrDefault(file.FileCopyId))).ToArray(),
          DhashSegmentStore.BucketLimit(DhashSegmentStore.Population(connection)),
          maxDistance));
    }

    var index = dhashCache is not null
        ? dhashCache.Get(connection, maxDistance, withHash)
        : HighThresholdDhashIndex.Build(connection, maxDistance);
    return index.FindPairs(withHash, turned, cancellationToken);
  }

  /// <summary>The files with their facts: the stored ones of their revision, else read from their evidence now.</summary>
  private static IEnumerable<SweepFile> WithFacts(SqliteConnection connection, IReadOnlyList<SweepFile> files, IFileCopyCaptureSource captures, List<CopyFileFacts> newFacts, CancellationToken cancellationToken)
  {
    var stored = CopyFileFactsStore.Read(connection, files.Select(file => file.FileCopyId));
    var missing = files.Where(file => file.RevisionId is not null && (!stored.TryGetValue(file.FileCopyId, out var fact) || fact.RevisionId != file.RevisionId)).ToArray();
    if (missing.Length > 0)
    {
      var read = captures.Read(connection, missing.Select(file => file.RevisionId!).ToArray(), cancellationToken);
      foreach (var file in missing)
      {
        if (read.TryGetValue(file.RevisionId!, out var capture))
        {
          var fact = CopyFileFacts.From(file.FileCopyId, file.RevisionId!, capture);
          stored[file.FileCopyId] = fact;
          newFacts.Add(fact);
        }
      }
    }

    return files.Select(file => stored.TryGetValue(file.FileCopyId, out var fact) && fact.RevisionId == file.RevisionId ? file with { Facts = fact } : file);
  }

  /// <summary>What copy detection compares of a file copy; a missing value says nothing.</summary>
  public static CopyEvidence EvidenceOf(SweepFile file, IReadOnlyList<long>? turnedDhashes)
  {
    var facts = file.Facts;
    return new CopyEvidence
    {
      FileCopyId = file.FileCopyId,
      ContentHash = file.ContentHash,
      Dhash = file.Dhash,
      TurnedDhashes = turnedDhashes,
      Time = facts?.CopyMoment,
      Counters = facts is null
          ? CopyCounters.None
          : new CopyCounters(facts.CounterModel, facts.Counters.ImageNumber, facts.Counters.FileNumber, facts.Counters.ShutterCount, facts.ContentId),
      Exposure = facts?.Exposure is { } exposure
          ? new ExposureValues(exposure.FNumber, CopyFileFactsStore.ShutterText(exposure.ExposureSeconds), exposure.Iso)
          : ExposureValues.None,
      PixelArea = facts?.PixelArea ?? 0,
    };
  }

  /// <summary>
  /// The dHashes of each new file's large tier turned a quarter, a half and three quarters, so the
  /// dHash candidates find a copy that was turned. Pixel stages read the stored tier; no original is
  /// decoded again.
  /// </summary>
  private static Dictionary<string, IReadOnlyList<long>> TurnedHashes(IReadOnlyList<SweepFile> files, IStageCpuPermits? permits, CancellationToken cancellationToken)
  {
    var stills = files.Where(file => file.LargeTierPath is not null && file.Dhash is not null && file.Facts?.IsVideo != true).ToArray();
    var hashes = new IReadOnlyList<long>?[stills.Length];
    if (stills.Length > 0)
    {
      LibvipsRuntime.EnsureConfigured();
    }

    SweepParallel.For(
        permits,
        stills.Length,
        index =>
        {
          try
          {
            using var tier = LibvipsRuntime.Open(stills[index].LargeTierPath!, Enums.Access.Random);
            hashes[index] = TurnedDhashes.From(tier, cancellationToken);
          }
          catch (Exception exception) when (exception is VipsException or IOException or UnauthorizedAccessException)
          {
            // A tier that cannot be read gives no turned dHashes; its own dHash still counts.
          }
        },
        cancellationToken);
    var turned = new Dictionary<string, IReadOnlyList<long>>(StringComparer.Ordinal);
    for (var index = 0; index < stills.Length; index++)
    {
      if (hashes[index] is { } value)
      {
        turned[stills[index].FileCopyId] = value;
      }
    }

    return turned;
  }

  /// <summary>Two stills with the same content identifier, one of them new, in different minnex items.</summary>
  private static IEnumerable<CopyCandidate> ContentIdentifierCandidates(IReadOnlyList<SweepFile> files, IReadOnlySet<string> involving, IReadOnlyDictionary<string, string> itemOf)
  {
    foreach (var group in files.Where(file => file.Facts is { ContentId: not null, IsVideo: false }).GroupBy(file => file.Facts!.ContentId!, StringComparer.Ordinal))
    {
      var members = group.OrderBy(file => file.FileCopyId, StringComparer.Ordinal).ToArray();
      for (var left = 0; left < members.Length; left++)
      {
        for (var right = left + 1; right < members.Length; right++)
        {
          var (a, b) = (members[left].FileCopyId, members[right].FileCopyId);
          if ((involving.Contains(a) || involving.Contains(b)) && itemOf[a] != itemOf[b])
          {
            yield return CopyCandidate.Create(a, b, CopyCandidateSource.ContentIdentifier);
          }
        }
      }
    }
  }

  /// <summary>
  /// The groups of file copies that are one photo after the sweep: the joins of copy detection and
  /// the capture pairs, each spanning two or more minnex items. A capture pair joins two groups
  /// unless the user said a file of one is not the same photo as a file of the other, or, for a Live
  /// Photo or a RAW pair, a compared pair across them other than the pair itself was refused. An
  /// original and its edited version are kept apart by the user's "not the same photo" only: the
  /// pixel test refuses an edit against its original and the original's copies.
  /// </summary>
  private static IReadOnlyList<IReadOnlyList<string>> Components(
      IReadOnlyList<SweepFile> files,
      CopyDetectionResult detection,
      IReadOnlyList<CapturePair> pairs,
      IReadOnlyList<RefusedCopyPair> refused)
  {
    var parent = files.ToDictionary(file => file.FileCopyId, file => file.FileCopyId, StringComparer.Ordinal);
    string Find(string id)
    {
      while (parent[id] != id)
      {
        parent[id] = parent[parent[id]];
        id = parent[id];
      }

      return id;
    }

    void Union(string a, string b)
    {
      var (x, y) = (Find(a), Find(b));
      if (x != y)
      {
        parent[string.CompareOrdinal(x, y) < 0 ? y : x] = string.CompareOrdinal(x, y) < 0 ? x : y;
      }
    }

    foreach (var group in files.GroupBy(file => file.MinnexItemId, StringComparer.Ordinal))
    {
      var first = group.First().FileCopyId;
      foreach (var file in group.Skip(1))
      {
        Union(first, file.FileCopyId);
      }
    }

    foreach (var group in detection.Groups)
    {
      foreach (var file in group.Skip(1))
      {
        Union(group[0], file);
      }
    }

    var blocking = refused
        .Select(refusal => (refusal.First, refusal.Second, refusal.Signal))
        .Concat(detection.Decisions.Where(decision => decision.Outcome == CopyPairOutcome.Refused && decision.Compared && decision.Signal != CopyPairSignal.VetoedByGroup).Select(decision => (decision.First, decision.Second, decision.Signal)))
        .Concat(detection.Decisions.Where(decision => decision.Signal == CopyPairSignal.UserSplit).Select(decision => (decision.First, decision.Second, decision.Signal)))
        .ToArray();
    foreach (var pair in pairs.OrderBy(pair => pair.Still, StringComparer.Ordinal).ThenBy(pair => pair.Partner, StringComparer.Ordinal))
    {
      var (x, y) = (Find(pair.Still), Find(pair.Partner));
      if (x == y)
      {
        continue;
      }

      bool Across((string First, string Second, CopyPairSignal Signal) refusal)
      {
        var (a, b) = (Find(refusal.First), Find(refusal.Second));
        var isPair = (refusal.First == pair.Still && refusal.Second == pair.Partner) || (refusal.First == pair.Partner && refusal.Second == pair.Still);
        return ((a == x && b == y) || (a == y && b == x))
            && (refusal.Signal == CopyPairSignal.UserSplit || (pair.Kind != CapturePairKind.EditedVersion && !isPair));
      }

      if (blocking.Any(Across))
      {
        continue;
      }

      Union(pair.Still, pair.Partner);
    }

    var itemOf = files.ToDictionary(file => file.FileCopyId, file => file.MinnexItemId, StringComparer.Ordinal);
    return files
        .GroupBy(file => Find(file.FileCopyId), StringComparer.Ordinal)
        .Select(group => (IReadOnlyList<string>)group.Select(file => file.FileCopyId).OrderBy(id => id, StringComparer.Ordinal).ToArray())
        .Where(group => group.Select(id => itemOf[id]).Distinct(StringComparer.Ordinal).Count() > 1)
        .OrderBy(group => group[0], StringComparer.Ordinal)
        .ToArray();
  }

  public static string SourceName(CopyCandidateSource source) => source switch
  {
    CopyCandidateSource.ImportMoment => "import_moment",
    CopyCandidateSource.SmallerCopy => "smaller_copy",
    CopyCandidateSource.LookAlike => "look_alike",
    CopyCandidateSource.DhashIndex => "dhash_index",
    _ => "content_id",
  };

  public static string SignalName(CopyPairSignal signal) => signal switch
  {
    CopyPairSignal.SameBytes => "same_bytes",
    CopyPairSignal.Pixels => "pixels",
    CopyPairSignal.VetoedByPixels => "vetoed_by_pixels",
    CopyPairSignal.VetoedByTime => "vetoed_by_time",
    CopyPairSignal.VetoedByCounter => "vetoed_by_counter",
    CopyPairSignal.VetoedByContentId => "vetoed_by_content_id",
    CopyPairSignal.VetoedByExposure => "vetoed_by_exposure",
    CopyPairSignal.VetoedByFaces => "vetoed_by_faces",
    CopyPairSignal.VetoedByGroup => "vetoed_by_group",
    _ => "user_split",
  };

  public static CopyPairSignal? ParseSignal(string signal) => signal switch
  {
    "same_bytes" => CopyPairSignal.SameBytes,
    "pixels" => CopyPairSignal.Pixels,
    "vetoed_by_pixels" => CopyPairSignal.VetoedByPixels,
    "vetoed_by_time" => CopyPairSignal.VetoedByTime,
    "vetoed_by_counter" => CopyPairSignal.VetoedByCounter,
    "vetoed_by_content_id" => CopyPairSignal.VetoedByContentId,
    "vetoed_by_exposure" => CopyPairSignal.VetoedByExposure,
    "vetoed_by_faces" => CopyPairSignal.VetoedByFaces,
    "vetoed_by_group" => CopyPairSignal.VetoedByGroup,
    "user_split" => CopyPairSignal.UserSplit,
    _ => null,
  };

  public static string PairSignal(CapturePairKind kind) => kind switch
  {
    CapturePairKind.LivePhoto => "live_photo",
    CapturePairKind.Raw => "raw_pair",
    _ => "edited_version",
  };
}

/// <summary>What a copy sweep reads of the library.</summary>
internal static class CopySweepStore
{
  /// <summary>
  /// The read faces of the file copies whose active revision was the one their minnex item's faces were detected and
  /// read on, with the aspect ratio of that picture: what the face veto compares. A file copy without read faces has
  /// none, and the veto says nothing about it.
  /// </summary>
  public static Dictionary<string, FaceWitness> FaceWitnesses(SqliteConnection connection, IReadOnlyCollection<SweepFile> files)
  {
    var witnesses = new Dictionary<string, FaceWitness>(StringComparer.Ordinal);
    var revisions = files.Where(file => file.RevisionId is not null).ToDictionary(file => file.FileCopyId, file => file.RevisionId!, StringComparer.Ordinal);
    if (revisions.Count == 0)
    {
      return witnesses;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT f.file_copy_id, f.revision_id, f.box_x, f.box_y, f.picture_width, f.picture_height,
               e.blink_left, e.blink_right, e.smile, e.sideways, e.up, e.turn, e.tilt
        FROM faces AS f
        JOIN face_expressions AS e ON e.face_id = f.id AND e.state = $read
        JOIN face_detections AS d ON d.minnex_item_id = f.minnex_item_id AND d.revision_id IS f.revision_id
        JOIN face_readings AS r ON r.minnex_item_id = f.minnex_item_id AND r.detected_at IS d.detected_at AND r.expression_state = $itemRead
        WHERE f.file_copy_id IN (SELECT value FROM json_each($ids)) AND f.state = 'current' AND f.detection_source = 'auto'
          AND f.picture_width IS NOT NULL AND f.picture_height IS NOT NULL
        ORDER BY f.file_copy_id, f.ordinal;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(revisions.Keys));
    command.Parameters.AddWithValue("$read", ReadFacesStageExecutor.FaceRead);
    command.Parameters.AddWithValue("$itemRead", ReadFacesStageExecutor.ExpressionRead);
    var faces = new Dictionary<string, (double AspectRatio, List<WitnessFace> Faces)>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var fileCopyId = reader.GetString(0);
      if (revisions[fileCopyId] != reader.GetString(1))
      {
        continue;
      }

      if (!faces.TryGetValue(fileCopyId, out var witness))
      {
        faces[fileCopyId] = witness = (reader.GetInt32(4) / (double)reader.GetInt32(5), new List<WitnessFace>());
      }

      witness.Faces.Add(new WitnessFace(
          reader.GetDouble(2),
          reader.GetDouble(3),
          new ExpressionReading(reader.GetInt32(6), reader.GetInt32(7), reader.GetInt32(8), reader.GetInt32(9), reader.GetInt32(10), reader.GetInt32(11), reader.GetInt32(12))));
    }

    foreach (var (fileCopyId, (aspectRatio, list)) in faces)
    {
      witnesses[fileCopyId] = new FaceWitness(aspectRatio, list);
    }

    return witnesses;
  }

  /// <summary>The file copies with their minnex item, active revision, hashes, large tier and stored facts, keyed by id.</summary>
  public static Dictionary<string, SweepFile> ReadFiles(SqliteConnection connection, IEnumerable<string> fileCopyIds) =>
      ReadFiles(connection, fileCopyIds, filesPerRead: 2_000);

  /// <summary><see cref="ReadFiles(SqliteConnection, IEnumerable{string})"/> with another number of file copies per statement.</summary>
  internal static Dictionary<string, SweepFile> ReadFiles(SqliteConnection connection, IEnumerable<string> fileCopyIds, int filesPerRead)
  {
    var ids = fileCopyIds.Distinct(StringComparer.Ordinal).ToArray();
    var files = new Dictionary<string, SweepFile>(StringComparer.Ordinal);
    if (ids.Length == 0)
    {
      return files;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.id, c.minnex_item_id, m.state = 'active', c.active_revision_id,
               COALESCE((SELECT r.state = 'damaged' FROM file_copy_revisions AS r WHERE r.file_copy_id = c.id ORDER BY r.seq DESC LIMIT 1), 0),
               CASE WHEN f.hash_status = 'complete' THEN f.content_hash_hex END,
               p.dhash,
               t.file_path,
               c.relative_path
        FROM file_copies AS c
        JOIN minnex_items AS m ON m.id = c.minnex_item_id
        LEFT JOIN fingerprints AS f ON f.revision_id = c.active_revision_id
        LEFT JOIN perceptual_hashes AS p ON p.revision_id = c.active_revision_id
        LEFT JOIN thumbnail_artifacts AS t ON t.revision_id = c.active_revision_id AND t.size_tier = 'large'
        WHERE c.id IN (SELECT value FROM json_each($ids));
        """;
    var libraryFolder = LibraryFiles.Folder(connection);
    var some = command.Parameters.Add("$ids", SqliteType.Text);
    // Each file copy is one row by its id, so the parts give the rows of one statement over all ids. One statement over
    // the file copies of a large sweep is a read of seconds, which keeps the write-ahead file from starting over.
    foreach (var part in ids.Chunk(filesPerRead))
    {
      some.Value = JsonSerializer.Serialize(part);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var id = reader.GetString(0);
        files[id] = new SweepFile(
            id,
            reader.GetString(1),
            reader.GetInt64(2) == 1,
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetInt64(4) == 1,
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetInt64(6),
            reader.IsDBNull(7) ? null : LibraryFiles.FullPath(libraryFolder, reader.GetString(7)),
            null,
            reader.IsDBNull(8) ? null : reader.GetString(8));
      }
    }

    return files;
  }

  /// <summary>The file copies whose active revision has one of the given complete content hashes.</summary>
  public static IReadOnlyList<string> SameBytes(SqliteConnection connection, IEnumerable<string?> contentHashes)
  {
    var ids = new List<string>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.id
        FROM fingerprints AS f
        JOIN file_copy_revisions AS r ON r.id = f.revision_id
        JOIN file_copies AS c ON c.id = r.file_copy_id AND c.active_revision_id = f.revision_id
        WHERE f.content_hash = $hash AND f.hash_status = 'complete';
        """;
    var hash = command.Parameters.Add("$hash", SqliteType.Blob);
    foreach (var hex in contentHashes.OfType<string>().Distinct(StringComparer.Ordinal))
    {
      hash.Value = Convert.FromHexString(hex);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }
    }

    return ids;
  }

  /// <summary>Every file copy of the given minnex items.</summary>
  public static IReadOnlyList<string> CopiesOf(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id FROM file_copies WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>The canonical copy of each given minnex item that exists and is not deleted.</summary>
  public static Dictionary<string, string> CanonicalCopies(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, canonical_file_copy_id FROM minnex_items WHERE state = 'active' AND id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    var copies = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      copies[reader.GetString(0)] = reader.GetString(1);
    }

    return copies;
  }

  /// <summary>
  /// The pairs refused earlier among the given file copies that still hold: media-content compared
  /// refusals (<see cref="CopyPairSignal.VetoedByPixels"/> and <see cref="CopyPairSignal.VetoedByFaces"/>)
  /// at the revisions both files have now, with the same-shot scores the current version of the pixel test
  /// gave them, and every "not the same photo" of the user. A refusal by the pixels holds only when
  /// the same version of the pixel test scored it. Legacy metadata-veto refusals (recorded time,
  /// camera counters, content identifiers, or exposure) are left out: metadata disagreements keep no
  /// files apart.
  /// </summary>
  public static IReadOnlyList<RefusedCopyPair> Refusals(SqliteConnection connection, IReadOnlyList<SweepFile> files)
  {
    var revisionOf = files.ToDictionary(file => file.FileCopyId, file => file.RevisionId, StringComparer.Ordinal);
    var ids = JsonSerializer.Serialize(revisionOf.Keys);
    var refusals = new List<RefusedCopyPair>();
    using var command = connection.CreateCommand();
    command.Parameters.AddWithValue("$ids", ids);
    command.CommandText = """
        SELECT file_copy_a_id, file_copy_b_id, revision_a_id, revision_b_id, signal, score, score_version
        FROM copy_pair_decisions
        WHERE file_copy_a_id IN (SELECT value FROM json_each($ids)) AND compared = 1 AND outcome = 'refused';
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        // The pairs of each file are found by its key; the other file must be one of the given too.
        var (a, b) = (reader.GetString(0), reader.GetString(1));
        if (revisionOf.TryGetValue(b, out var revisionB) && revisionOf[a] == reader.GetString(2) && revisionB == reader.GetString(3)
            && CopySweep.ParseSignal(reader.GetString(4)) is { } signal
            && signal is CopyPairSignal.VetoedByPixels or CopyPairSignal.VetoedByFaces
            && (signal != CopyPairSignal.VetoedByPixels || (!reader.IsDBNull(6) && reader.GetInt64(6) == SameShotScore.Version)))
        {
          var current = !reader.IsDBNull(5) && !reader.IsDBNull(6) && reader.GetInt64(6) == SameShotScore.Version;
          refusals.Add(new RefusedCopyPair(a, b, signal, current ? reader.GetDouble(5) : null));
        }
      }
    }

    command.CommandText = """
        SELECT file_copy_a_id, file_copy_b_id
        FROM file_copy_pair_decisions
        WHERE file_copy_a_id IN (SELECT value FROM json_each($ids)) AND decision = 'not_same_photo';
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        if (revisionOf.ContainsKey(reader.GetString(1)))
        {
          refusals.Add(new RefusedCopyPair(reader.GetString(0), reader.GetString(1), CopyPairSignal.UserSplit));
        }
      }
    }

    return refusals;
  }

  /// <summary>
  /// The pairs of each file copy with the file copies the dHash index found near it (<see cref="DhashSegmentStore.Near"/>):
  /// at most the 12 nearest per file, nearest first then by id, files in id order, as the dHash rule of
  /// <see cref="CopyCandidates"/> pairs the files it indexes.
  /// </summary>
  public static IReadOnlyList<(string First, string Second)> NearestPairs(IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> near) =>
      near.OrderBy(entry => entry.Key, StringComparer.Ordinal)
          .SelectMany(entry => entry.Value
              .OrderBy(neighbour => neighbour.Value)
              .ThenBy(neighbour => neighbour.Key, StringComparer.Ordinal)
              .Take(CopyCandidates.IndexNeighbors)
              .Select(neighbour => (entry.Key, neighbour.Key)))
          .ToArray();
}
