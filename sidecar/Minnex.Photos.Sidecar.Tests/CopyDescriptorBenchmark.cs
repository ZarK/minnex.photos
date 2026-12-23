using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Minnex.Node.Runtime;
using NetVips;

/// <summary>
/// The measurement of the two candidate copy-detection descriptor models, CopyNCE (copynce-vits-224) and SSCD
/// (sscd-disc-mixup), run as part "descriptor" of <see cref="CopiesBenchmark"/>. Every picture is opened upright and
/// read through the thumbnail stage's medium and large tiers. Accuracy, on the CPU session, is the distance and
/// recall at precision 0.99 and 0.999 per kind of change on Copydays (against its originals and every Holidays
/// photo), the distances of Holidays photos of one scene, and DISC21 when MINNEX_DISC21_ROOT names it. Performance is
/// photos per second on the CPU and the graphics device, the model and descriptor sizes, and the time of one exact
/// scan over 1,000,000 descriptors. The run checks its scans against a plain loop and int8 cosines against float32,
/// writes one result file per model, chooses the model, and compares the result with the pinned files.
/// </summary>
internal static class CopyDescriptorBenchmark
{
  private const string ModelsVariable = "MINNEX_COPY_DESCRIPTOR_MODELS";
  private const string Disc21Variable = "MINNEX_DISC21_ROOT";
  private const string PinVariable = "MINNEX_COPY_DESCRIPTOR_PIN";
  private const int RatePhotos = 1000;
  private const double CropRecallTolerance = 0.005;

  public static void Run(string repoRoot)
  {
    var modelsFolder = Environment.GetEnvironmentVariable(ModelsVariable);
    Require(!string.IsNullOrWhiteSpace(modelsFolder), "Set MINNEX_COPY_DESCRIPTOR_MODELS to the folder with copynce-vits-224.onnx and sscd-disc-mixup.onnx.");
    var disc21Root = Environment.GetEnvironmentVariable(Disc21Variable);
    disc21Root = string.IsNullOrWhiteSpace(disc21Root) ? null : disc21Root;
    Require(disc21Root is null || !LiesUnder(disc21Root, repoRoot), "MINNEX_DISC21_ROOT must lie outside the repository.");
    var pin = Environment.GetEnvironmentVariable(PinVariable) == "1";
    Require(!pin || disc21Root is not null, "Set MINNEX_DISC21_ROOT to pin a result.");

    var copydays = CopydaysSet.Load(repoRoot);
    var disc21 = disc21Root is null ? null : Disc21Set.Load(disc21Root);
    if (disc21 is null)
    {
      Console.WriteLine("DISC21 was not measured.");
    }

    var specs = CopyDescriptorModelSpec.All;
    var paths = specs.Select(spec => Path.Combine(modelsFolder!, spec.Id + ".onnx")).ToArray();
    Require(paths.All(File.Exists), "Set MINNEX_COPY_DESCRIPTOR_MODELS to the folder with copynce-vits-224.onnx and sscd-disc-mixup.onnx.");
    var sessions = specs.Select((spec, index) => new CopyDescriptorSession(spec, paths[index], ModelDevice.Cpu)).ToArray();
    try
    {
      var documents = specs.Select((spec, index) => NewDocument(spec, paths[index], sessions[index].Dimension)).ToArray();
      MeasureRates(sessions, paths, copydays, documents);
      var mediumDescriptors = MeasureAccuracy(sessions, copydays, disc21, documents);
      for (var model = 0; model < sessions.Length; model++)
      {
        CopyDescriptorQueries.Measure(documents[model], mediumDescriptors[model], copydays, sessions[model].Dimension);
      }

      CopyDescriptorResult.Choose(documents);
      Report(documents);
      foreach (var document in documents)
      {
        CopyDescriptorResult.Write(CopyDescriptorResult.LastRunPath(repoRoot, document.Model.Id), document);
        if (pin)
        {
          CopyDescriptorResult.Write(CopyDescriptorResult.PinnedPath(repoRoot, document.Model.Id), document);
        }
      }

      if (!pin)
      {
        CompareWithPinned(repoRoot, documents);
      }
    }
    finally
    {
      foreach (var session in sessions)
      {
        session.Dispose();
      }
    }
  }

  private static CopyDescriptorDocument NewDocument(CopyDescriptorModelSpec spec, string path, int dimension) => new()
  {
    Model = new CopyDescriptorModelRecord
    {
      Id = spec.Id,
      SourceUrl = spec.SourceUrl,
      SourceRevision = spec.SourceRevision,
      CheckpointSha256 = spec.CheckpointSha256,
      OnnxSha256 = CopyDescriptorSession.Sha256(path),
      CodeLicense = spec.CodeLicense,
      WeightsLicense = spec.WeightsLicense,
      LicenseUrl = spec.LicenseUrl,
    },
    Machine = new CopyDescriptorMachine
    {
      OperatingSystem = RuntimeInformation.OSDescription,
      ProcessorCount = Environment.ProcessorCount,
      Runtime = RuntimeInformation.FrameworkDescription,
    },
    Performance = new CopyDescriptorPerformance
    {
      Dimension = dimension,
      ModelFileBytes = new FileInfo(path).Length,
      DescriptorBytesFloat32 = 4 * dimension,
      DescriptorBytesInt8 = dimension,
    },
  };

  /// <summary>
  /// Photos per second of each model and tier: 1,000 Holidays tier files in batches of 16, each batch decoded,
  /// resized and normalised on all cores and then run. The graphics device goes first, so it is free again early.
  /// </summary>
  private static void MeasureRates(CopyDescriptorSession[] sessions, string[] paths, CopydaysSet copydays, CopyDescriptorDocument[] documents)
  {
    var photos = copydays.HolidaysFiles.Take(RatePhotos).Select(path => new CopyDescriptorPicture(path)).ToArray();
    var tiers = CopyDescriptorTier.All.ToDictionary(tier => tier.Name, tier =>
    {
      var bytes = new byte[photos.Length][];
      Parallel.For(0, photos.Length, index => bytes[index] = photos[index].Tier(tier));
      return bytes;
    });
    foreach (var document in documents)
    {
      foreach (var tier in CopyDescriptorTier.All)
      {
        document.Performance.PhotosPerSecond[tier.Name] = new List<DeviceRate>();
      }
    }

    var choice = ModelDevices.Choose(null);
    if (choice.Device.IsGpu)
    {
      for (var model = 0; model < sessions.Length; model++)
      {
        using var graphics = new CopyDescriptorSession(sessions[model].Spec, paths[model], choice.Device);
        RequireSameDescriptors(sessions[model], graphics, tiers[CopyDescriptorResult.Medium]);
        foreach (var tier in CopyDescriptorTier.All)
        {
          documents[model].Performance.PhotosPerSecond[tier.Name].Add(Rate(graphics, tier.Name, tiers[tier.Name]));
        }
      }

      Console.WriteLine(Invariant($"The graphics device ({choice.Device.Name}) is measured; the remaining measurements run on the CPU."));
    }
    else
    {
      Console.WriteLine($"No graphics device was measured: {choice.Note}");
    }

    for (var model = 0; model < sessions.Length; model++)
    {
      foreach (var tier in CopyDescriptorTier.All)
      {
        documents[model].Performance.PhotosPerSecond[tier.Name].Insert(0, Rate(sessions[model], tier.Name, tiers[tier.Name]));
      }
    }
  }

  private static DeviceRate Rate(CopyDescriptorSession session, string tier, byte[][] tierFiles)
  {
    float[][] Prepare(int start, int count)
    {
      var inputs = new float[count][];
      Parallel.For(0, count, index =>
      {
        using var picture = CopyDescriptorDescriber.Rgb(Image.NewFromBuffer(tierFiles[start + index]));
        inputs[index] = new float[session.Spec.TensorLength];
        session.Spec.Write(picture, inputs[index]);
      });
      return inputs;
    }

    // One batch first, untimed: the session's first run sets up its kernels.
    session.Describe(Prepare(0, CopyDescriptorSession.BatchSize));
    var clock = Stopwatch.StartNew();
    for (var start = 0; start < tierFiles.Length; start += CopyDescriptorSession.BatchSize)
    {
      session.Describe(Prepare(start, Math.Min(CopyDescriptorSession.BatchSize, tierFiles.Length - start)));
    }

    var rate = new DeviceRate { Device = session.DeviceName, PhotosPerSecond = Math.Round(tierFiles.Length / clock.Elapsed.TotalSeconds, 1) };
    Console.WriteLine(Invariant($"  {session.Spec.Id}, {tier} tier, on {rate.Device}: {rate.PhotosPerSecond:F1} photos/s."));
    return rate;
  }

  /// <summary>The graphics session must give the CPU's descriptors (cosine at least 0.99 for each of 64 photos).</summary>
  private static void RequireSameDescriptors(CopyDescriptorSession cpu, CopyDescriptorSession graphics, byte[][] tierFiles)
  {
    var inputs = tierFiles.Take(64).Select(bytes =>
    {
      using var picture = CopyDescriptorDescriber.Rgb(Image.NewFromBuffer(bytes));
      var input = new float[cpu.Spec.TensorLength];
      cpu.Spec.Write(picture, input);
      return input;
    }).ToArray();
    var expected = cpu.Describe(inputs);
    var actual = graphics.Describe(inputs);
    var lowest = expected.Zip(actual, (left, right) => System.Numerics.Tensors.TensorPrimitives.CosineSimilarity(left, right)).Min();
    Require(lowest >= 0.99, Invariant($"{cpu.Spec.Id} on {graphics.DeviceName} gives other descriptors than on the CPU (lowest cosine {lowest:F4})."));
  }

  /// <summary>Accuracy of every model, tier and number type; returns the medium-tier Copydays and Holidays descriptors of each model.</summary>
  private static float[][][] MeasureAccuracy(CopyDescriptorSession[] sessions, CopydaysSet copydays, Disc21Set? disc21, CopyDescriptorDocument[] documents)
  {
    var medium = new float[sessions.Length][][];
    if (disc21 is not null)
    {
      foreach (var document in documents)
      {
        document.Disc21 = new CopyDescriptorDisc21 { Queries = disc21.QueryPaths.Count, References = disc21.ReferencePaths.Count };
      }
    }

    foreach (var tier in CopyDescriptorTier.All)
    {
      var clock = Stopwatch.StartNew();
      var pictures = CopyDescriptorDescriber.Describe(sessions, copydays.Pictures.Count, index => copydays.Pictures[index].Tier(tier), $"Copydays and Holidays, {tier.Name}", hideFailures: false);
      float[][][]? queries = null, references = null;
      if (disc21 is not null)
      {
        queries = CopyDescriptorDescriber.Describe(sessions, disc21.QueryPaths.Count, index => new CopyDescriptorPicture(disc21.QueryPaths[index]).Tier(tier), $"DISC21 queries, {tier.Name}", hideFailures: true);
        references = CopyDescriptorDescriber.Describe(sessions, disc21.ReferencePaths.Count, index => new CopyDescriptorPicture(disc21.ReferencePaths[index]).Tier(tier), $"DISC21 references, {tier.Name}", hideFailures: true);
      }

      Console.WriteLine(Invariant($"The {tier.Name} tier is described in {clock.Elapsed.TotalMinutes:F1} min."));
      for (var model = 0; model < sessions.Length; model++)
      {
        var document = documents[model];
        document.Copydays.Tiers[tier.Name] = new Dictionary<string, CopyDescriptorKinds>(StringComparer.Ordinal);
        document.Holidays.Tiers[tier.Name] = new Dictionary<string, HolidaysScenes>(StringComparer.Ordinal);
        foreach (var type in CopyDescriptorResult.NumberTypes)
        {
          var rows = DescriptorRows.From(pictures[model], sessions[model].Dimension, type);
          var kinds = CopydaysAccuracy(rows, copydays);
          document.Copydays.Tiers[tier.Name][type] = kinds;
          document.Holidays.Tiers[tier.Name][type] = SameScenes(rows, copydays, kinds.Kinds[CopyDescriptorResult.All].DistanceAtPrecision099);
          if (disc21 is not null)
          {
            document.Disc21!.Tiers.TryAdd(tier.Name, new Dictionary<string, PairAccuracy>(StringComparer.Ordinal));
            document.Disc21.Tiers[tier.Name][type] = Disc21Accuracy(
                    DescriptorRows.From(queries![model], sessions[model].Dimension, type),
                    DescriptorRows.From(references![model], sessions[model].Dimension, type),
                    disc21.Truth);
          }
        }
      }

      if (tier.Name == CopyDescriptorResult.Medium)
      {
        for (var model = 0; model < sessions.Length; model++)
        {
          medium[model] = pictures[model];
        }
      }
    }

    return medium;
  }

  /// <summary>Each kind of change (and each level of crop and recompression), all six kinds together, and strong.</summary>
  private static CopyDescriptorKinds CopydaysAccuracy(DescriptorRows rows, CopydaysSet copydays)
  {
    var variants = copydays.Variants;
    var distances = new float[variants.Count][];
    Parallel.For(0, variants.Count, index =>
    {
      var line = new float[copydays.ReferenceCount];
      for (var reference = 0; reference < line.Length; reference++)
      {
        line[reference] = rows.Distance(variants[index].Picture, rows, reference);
      }

      distances[index] = line;
    });

    var kinds = new Dictionary<string, PairDistances>(StringComparer.Ordinal);
    var levels = new Dictionary<(string Kind, string Level), PairDistances>();
    var all = new PairDistances();
    var counted = CopyDescriptorResult.ChangeKinds.Select(kind => kind.Kind).ToHashSet(StringComparer.Ordinal);
    for (var index = 0; index < variants.Count; index++)
    {
      var variant = variants[index];
      var targets = new List<PairDistances> { Get(kinds, variant.Kind) };
      if (variant.Level is not null)
      {
        targets.Add(Get(levels, (variant.Kind, variant.Level)));
      }

      if (counted.Contains(variant.Kind))
      {
        targets.Add(all);
      }

      foreach (var target in targets)
      {
        for (var reference = 0; reference < copydays.ReferenceCount; reference++)
        {
          if (reference == variant.Original)
          {
            target.AddTrue(distances[index][reference]);
          }
          else
          {
            target.AddFalse(distances[index][reference]);
          }
        }
      }
    }

    var result = new CopyDescriptorKinds();
    foreach (var (kind, pairs) in kinds)
    {
      var accuracy = pairs.Summarise();
      var kindLevels = levels.Where(entry => entry.Key.Kind == kind).ToArray();
      if (kindLevels.Length > 0)
      {
        accuracy.Levels = kindLevels.ToDictionary(entry => entry.Key.Level, entry => entry.Value.Summarise(), StringComparer.Ordinal);
      }

      result.Kinds[kind] = accuracy;
    }

    result.Kinds[CopyDescriptorResult.All] = all.Summarise();
    return result;
  }

  /// <summary>Every pair of two Holidays photos of one group (the first four characters of the file name).</summary>
  private static HolidaysScenes SameScenes(DescriptorRows rows, CopydaysSet copydays, double defaultDistance)
  {
    var distances = new List<float>();
    var groups = copydays.HolidaysFiles.Select((path, index) => (Group: Path.GetFileName(path)[..4], Picture: copydays.OriginalCount + index)).GroupBy(item => item.Group, StringComparer.Ordinal);
    foreach (var group in groups)
    {
      var members = group.Select(item => item.Picture).ToArray();
      for (var left = 0; left < members.Length; left++)
      {
        for (var right = left + 1; right < members.Length; right++)
        {
          distances.Add(rows.Distance(members[left], rows, members[right]));
        }
      }
    }

    distances.Sort();
    return new HolidaysScenes
    {
      SameScenePairs = distances.Count,
      Distances = PairDistances.Distribution(distances),
      ShareWithinDefaultDistance = distances.Count == 0 ? 0 : PairDistances.Round(distances.Count(distance => distance <= defaultDistance) / (double)distances.Count),
    };
  }

  /// <summary>Every query against every reference: its own reference is the true pair, every other one a false pair.</summary>
  private static PairAccuracy Disc21Accuracy(DescriptorRows queries, DescriptorRows references, IReadOnlyList<int> truth)
  {
    var locals = new ConcurrentBag<PairDistances>();
    Parallel.ForEach(
            Partitioner.Create(0, queries.Count, 32),
            () => new PairDistances(),
            (range, _, local) =>
            {
              for (var query = range.Item1; query < range.Item2; query++)
              {
                for (var reference = 0; reference < references.Count; reference++)
                {
                  var distance = queries.Distance(query, references, reference);
                  if (reference == truth[query])
                  {
                    local.AddTrue(distance);
                  }
                  else
                  {
                    local.AddFalse(distance);
                  }
                }
              }

              return local;
            },
            locals.Add);
    var merged = new PairDistances();
    foreach (var local in locals)
    {
      merged.Add(local);
    }

    return merged.Summarise();
  }

  private static void CompareWithPinned(string repoRoot, CopyDescriptorDocument[] documents)
  {
    if (!documents.All(document => File.Exists(CopyDescriptorResult.PinnedPath(repoRoot, document.Model.Id))))
    {
      Console.WriteLine("No pinned result to compare with.");
      return;
    }

    var chosen = documents.Single(document => document.Chosen);
    var choice = chosen.Choice!;
    var pinned = CopyDescriptorResult.Read(CopyDescriptorResult.PinnedPath(repoRoot, chosen.Model.Id));
    var now = CopyDescriptorResult.Accuracy(chosen, choice.Tier, choice.NumberType, "crop").RecallAtPrecision099;
    var then = CopyDescriptorResult.Accuracy(pinned, choice.Tier, choice.NumberType, "crop").RecallAtPrecision099;
    Require(now >= then - CropRecallTolerance, Invariant($"The crop recall at precision 0.99 of {chosen.Model.Id} ({choice.Tier}, {choice.NumberType}) is {now:F4}, more than {CropRecallTolerance} under the pinned {then:F4}."));
    Console.WriteLine(Invariant($"The crop recall at precision 0.99 of {chosen.Model.Id} ({choice.Tier}, {choice.NumberType}) is {now:F4}; the pinned result has {then:F4}."));
  }

  private static void Report(CopyDescriptorDocument[] documents)
  {
    foreach (var document in documents)
    {
      foreach (var tier in CopyDescriptorResult.Tiers)
      {
        foreach (var type in CopyDescriptorResult.NumberTypes)
        {
          var kinds = document.Copydays.Tiers[tier][type].Kinds;
          var line = string.Join(", ", CopyDescriptorResult.ChangeKinds.Select(kind => Invariant($"{kind.Kind} {kinds[kind.Kind].RecallAtPrecision099:F3}")));
          var disc21 = document.Disc21?.Tiers[tier][type];
          Console.WriteLine(Invariant(
                  $"{document.Model.Id} {tier} {type}: recall at precision 0.99: {line}; all {kinds[CopyDescriptorResult.All].RecallAtPrecision099:F3} at distance {kinds[CopyDescriptorResult.All].DistanceAtPrecision099:F4} (0.999: {kinds[CopyDescriptorResult.All].RecallAtPrecision0999:F3}); strong {kinds[CopyDescriptorResult.Strong].RecallAtPrecision099:F3}{(disc21 is null ? string.Empty : Invariant($"; DISC21 {disc21.RecallAtPrecision099:F3} (0.999: {disc21.RecallAtPrecision0999:F3})"))}; Holidays same-scene pairs within the distance {document.Holidays.Tiers[tier][type].ShareWithinDefaultDistance:P1}."));
        }
      }
    }

    var chosen = documents.Single(document => document.Chosen);
    var choice = chosen.Choice!;
    Console.WriteLine(Invariant(
            $"Chosen: {chosen.Model.Id}, tier {choice.Tier}, {choice.NumberType}, {choice.Dimension} dimensions, default distance {choice.DefaultDistance:F6}; one scan over 1,000,000 descriptors {choice.QueryP50MsAt1000000:F1} ms ({(choice.Within200Ms ? "within" : "over")} 200 ms)."));
  }

  private static bool LiesUnder(string path, string folder)
  {
    var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    return full.Equals(root, comparison) || full.StartsWith(root + Path.DirectorySeparatorChar, comparison);
  }

  private static PairDistances Get<TKey>(Dictionary<TKey, PairDistances> map, TKey key)
          where TKey : notnull
  {
    if (!map.TryGetValue(key, out var pairs))
    {
      pairs = new PairDistances();
      map[key] = pairs;
    }

    return pairs;
  }

  private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
