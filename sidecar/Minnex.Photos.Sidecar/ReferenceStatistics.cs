using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The library-wide yardstick the image readings are measured against, for one model, vocabulary
/// and tag vocabulary: per curated concept and per tag label the mean and spread of its cosine over
/// the library's image embeddings, and the distributions of raw appeal and raw sharpness. Per-item
/// readings read the current snapshot and never wait for the library; percentiles are computed from
/// it when read and never stored per item.
/// </summary>
public sealed record ReferenceStatisticsSnapshot(
        string Id,
        string ModelId,
        string VocabularyId,
        string? TagVocabularyId,
        long ItemCount,
        DateTimeOffset CreatedAt,
        float[] ConceptMean,
        float[] ConceptSpread,
        float[]? LabelMean,
        float[]? LabelSpread,
        PercentileTable Appeal,
        PercentileTable Sharpness)
{
  /// <summary>The percentile of a raw appeal value, 0 to 100; none when the snapshot holds no appeal.</summary>
  public int? AppealPercentile(double appealRaw) => Appeal.Percentile(appealRaw);

  /// <summary>The percentile of a raw sharpness value, 0 to 100; none without a value or a distribution.</summary>
  public int? SharpnessPercentile(double? sharpnessRaw) => sharpnessRaw is { } value ? Sharpness.Percentile(value) : null;

  /// <summary>Whether this snapshot measures readings of the given model and vocabularies.</summary>
  public bool Matches(string modelId, string vocabularyId, string? tagVocabularyId) =>
          ModelId == modelId && VocabularyId == vocabularyId && TagVocabularyId == tagVocabularyId;
}

/// <summary>
/// A sorted sample of a raw measure. A percentile is <c>round(values below ÷ values × 100)</c>. The
/// table keeps every value up to <see cref="MaximumPoints"/> values and evenly spaced order
/// statistics beyond that, which places a value to within 0.01 percentile point.
/// </summary>
public sealed class PercentileTable
{
  public const int MaximumPoints = 10_001;

  public PercentileTable(float[] sortedValues)
  {
    ArgumentNullException.ThrowIfNull(sortedValues);
    for (var index = 1; index < sortedValues.Length; index++)
    {
      if (!(sortedValues[index - 1] <= sortedValues[index]))
      {
        throw new ArgumentException("Percentile table values must be finite and sorted.", nameof(sortedValues));
      }
    }

    if (sortedValues.Any(value => !float.IsFinite(value)))
    {
      throw new ArgumentException("Percentile table values must be finite.", nameof(sortedValues));
    }

    Values = sortedValues;
  }

  public float[] Values { get; }

  public static PercentileTable FromValues(IEnumerable<double> values)
  {
    var sorted = values.Where(double.IsFinite).Select(value => (float)value).ToArray();
    Array.Sort(sorted);
    if (sorted.Length <= MaximumPoints)
    {
      return new PercentileTable(sorted);
    }

    var points = new float[MaximumPoints];
    for (var index = 0; index < MaximumPoints; index++)
    {
      points[index] = sorted[(int)Math.Round(index * (double)(sorted.Length - 1) / (MaximumPoints - 1))];
    }

    return new PercentileTable(points);
  }

  public int? Percentile(double raw)
  {
    if (Values.Length == 0 || !double.IsFinite(raw))
    {
      return null;
    }

    var value = (float)raw;
    int low = 0, high = Values.Length;
    while (low < high)
    {
      var middle = (low + high) >>> 1;
      if (Values[middle] < value)
      {
        low = middle + 1;
      }
      else
      {
        high = middle;
      }
    }

    return (int)Math.Round(low / (double)Values.Length * 100, MidpointRounding.ToEven);
  }
}

/// <summary>One item's input to the reference statistics.</summary>
public sealed record ReferenceSample(sbyte[] Embedding, double? SharpnessRaw);

/// <summary>
/// Sums the reference statistics over the library's image embeddings in batches. Batches can be added
/// from several threads at once; each keeps its own sums and merges them under one lock.
/// </summary>
public sealed class ReferenceStatisticsAccumulator
{
  private readonly ImageReadingVectors vectors;
  private readonly TagLabelVectors? tags;
  private readonly object gate = new();
  private readonly double[] conceptSum;
  private readonly double[] conceptSquares;
  private readonly double[]? labelSum;
  private readonly double[]? labelSquares;
  private readonly List<double> appeal = [];
  private readonly List<double> sharpness = [];
  private long count;

  public ReferenceStatisticsAccumulator(ImageReadingVectors vectors, TagLabelVectors? tags)
  {
    ArgumentNullException.ThrowIfNull(vectors);
    if (tags is not null && tags.Model.Id != vectors.Model.Id)
    {
      throw new ArgumentException("Tag label vectors must come from the model of the reading vectors.", nameof(tags));
    }

    this.vectors = vectors;
    this.tags = tags;
    conceptSum = new double[vectors.Concepts.Rows];
    conceptSquares = new double[vectors.Concepts.Rows];
    if (tags is not null)
    {
      labelSum = new double[tags.Labels.Rows];
      labelSquares = new double[tags.Labels.Rows];
    }
  }

  public long Count
  {
    get
    {
      lock (gate)
      {
        return count;
      }
    }
  }

  public void AddBatch(IReadOnlyList<ReferenceSample> batch)
  {
    ArgumentNullException.ThrowIfNull(batch);
    if (batch.Count == 0)
    {
      return;
    }

    var images = batch.Select(sample => ImageEmbeddingMath.Dequantize(sample.Embedding)).ToArray();
    if (images.Any(image => image.Length != vectors.Model.Dimension))
    {
      throw new ArgumentException($"Every embedding must have {vectors.Model.Dimension} dimensions.", nameof(batch));
    }

    var localConceptSum = new double[conceptSum.Length];
    var localConceptSquares = new double[conceptSum.Length];
    Accumulate(images, vectors.Concepts, localConceptSum, localConceptSquares);
    double[]? localLabelSum = null;
    double[]? localLabelSquares = null;
    if (tags is not null)
    {
      localLabelSum = new double[tags.Labels.Rows];
      localLabelSquares = new double[tags.Labels.Rows];
      Accumulate(images, tags.Labels, localLabelSum, localLabelSquares);
    }

    var localAppeal = images.Select(image => ImageReader.AppealOf(image, vectors)).ToArray();
    var localSharpness = batch.Select(sample => ImageReader.StoredSharpness(sample.SharpnessRaw)).OfType<double>().ToArray();
    lock (gate)
    {
      Add(conceptSum, localConceptSum);
      Add(conceptSquares, localConceptSquares);
      if (localLabelSum is not null)
      {
        Add(labelSum!, localLabelSum);
        Add(labelSquares!, localLabelSquares!);
      }

      appeal.AddRange(localAppeal);
      sharpness.AddRange(localSharpness);
      count += batch.Count;
    }
  }

  /// <summary>Adds every sample in batches of 256 on up to <paramref name="parallelism"/> threads.</summary>
  public void AddAll(IReadOnlyList<ReferenceSample> samples, int parallelism)
  {
    ArgumentNullException.ThrowIfNull(samples);
    const int BatchSize = 256;
    var batches = Enumerable.Range(0, (samples.Count + BatchSize - 1) / BatchSize)
            .Select(batch => samples.Skip(batch * BatchSize).Take(BatchSize).ToArray())
            .ToArray();
    Parallel.ForEach(batches, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallelism) }, AddBatch);
  }

  /// <param name="id">The snapshot's id; when none, the model id, the time and the item count.</param>
  public ReferenceStatisticsSnapshot ToSnapshot(DateTimeOffset createdAt, string? id = null)
  {
    lock (gate)
    {
      if (count == 0)
      {
        throw new InvalidOperationException("Reference statistics need at least one image embedding.");
      }

      var (conceptMean, conceptSpread) = MeanAndSpread(conceptSum, conceptSquares, count, minimumVariance: 0d);
      float[]? labelMean = null;
      float[]? labelSpread = null;
      if (labelSum is not null)
      {
        (labelMean, labelSpread) = MeanAndSpread(labelSum, labelSquares!, count, minimumVariance: 1e-12);
      }

      var utc = createdAt.ToUniversalTime();
      return new ReferenceStatisticsSnapshot(
              id ?? $"{vectors.Model.Id}@{utc:yyyyMMdd'T'HHmmssfff'Z'}-{count}",
              vectors.Model.Id,
              vectors.Vocabulary.Id,
              tags?.Vocabulary.Id,
              count,
              utc,
              conceptMean,
              conceptSpread,
              labelMean,
              labelSpread,
              PercentileTable.FromValues(appeal),
              PercentileTable.FromValues(sharpness));
    }
  }

  private static void Accumulate(float[][] images, VectorMatrix matrix, double[] sum, double[] squares)
  {
    var cosines = new float[images.Length * matrix.Rows];
    ImageEmbeddingMath.Cosines(images, matrix, cosines);
    for (var image = 0; image < images.Length; image++)
    {
      var offset = image * matrix.Rows;
      for (var row = 0; row < matrix.Rows; row++)
      {
        double cosine = cosines[offset + row];
        sum[row] += cosine;
        squares[row] += cosine * cosine;
      }
    }
  }

  private static void Add(double[] target, double[] values)
  {
    for (var index = 0; index < target.Length; index++)
    {
      target[index] += values[index];
    }
  }

  private static (float[] Mean, float[] Spread) MeanAndSpread(double[] sum, double[] squares, long count, double minimumVariance)
  {
    var mean = new float[sum.Length];
    var spread = new float[sum.Length];
    for (var index = 0; index < sum.Length; index++)
    {
      var average = sum[index] / count;
      mean[index] = (float)average;
      spread[index] = (float)Math.Sqrt(Math.Max((squares[index] / count) - (average * average), minimumVariance));
    }

    return (mean, spread);
  }
}

/// <summary>
/// When a library's own reference statistics are made and renewed. Until the library has a snapshot
/// of its own, readings are made against the prior the product carries for the image model
/// (<see cref="ReferenceStatisticsPriors"/>), so no item waits for the library. The prior stays until
/// the library has 1,000 read items, because the statistics of a few photos are no yardstick; from
/// then on the library's first snapshot replaces it when the fast path has read every item of an
/// import or 10,000 items, whichever comes first. A model without a prior gets the library's first
/// snapshot by that rule from the first item on. After that a new snapshot is made when the library
/// has grown by 10% or by 10,000 items since the last one. Each new snapshot writes again only the
/// readings whose decisions it changes.
/// </summary>
public static class ReferenceStatisticsSchedule
{
  public const long FirstSnapshotItems = 10_000;

  /// <summary>The read items the library needs before its own snapshot replaces the prior.</summary>
  public const long PriorReplacementItems = 1_000;
  public const long RenewalItems = 10_000;
  public const double RenewalGrowth = 0.10;

  public static bool IsFirstSnapshotDue(long itemsRead, bool firstImportFullyRead) =>
          itemsRead >= FirstSnapshotItems || (firstImportFullyRead && itemsRead > 0);

  /// <summary>Whether the library's first snapshot replaces the prior: never below <see cref="PriorReplacementItems"/> read items.</summary>
  public static bool IsPriorReplacementDue(long itemsRead, bool importFullyRead) =>
          itemsRead >= PriorReplacementItems && IsFirstSnapshotDue(itemsRead, importFullyRead);

  public static bool IsRenewalDue(long snapshotItemCount, long itemsRead)
  {
    if (snapshotItemCount <= 0)
    {
      return itemsRead > 0;
    }

    var growth = itemsRead - snapshotItemCount;
    return growth >= RenewalItems || growth >= RenewalGrowth * snapshotItemCount;
  }
}

/// <summary>What a renewed snapshot changed in one item's stored readings.</summary>
[Flags]
public enum ReadingChanges
{
  None = 0,

  /// <summary>The kept curated keywords or their order changed: the keyword rows are written again.</summary>
  Keywords = 1,

  /// <summary>The stored tags changed (a z-score crossed 2.5): the tags are written again.</summary>
  Tags = 2,

  /// <summary>The person or context keyword signal changed: the sensitivity assessment is derived again.</summary>
  SensitivitySignals = 4,
}

/// <summary>
/// Decides which stored decisions of an item a new reference snapshot re-derives, by comparing the
/// item's stored reading with its reading under the new snapshot. Content type, surface, appeal,
/// sharpness and sensitive scores do not depend on the snapshot; percentiles are read from the
/// snapshot and never stored, so they need no rewrite, but pick scores and quality bands of every item
/// are refreshed after a renewal.
/// </summary>
public static class ReferenceStatisticsRederivation
{
  public static ReadingChanges Compare(ImageReading stored, ImageReading renewed, SensitivePolicy policy)
  {
    ArgumentNullException.ThrowIfNull(stored);
    ArgumentNullException.ThrowIfNull(renewed);
    ArgumentNullException.ThrowIfNull(policy);
    var changes = ReadingChanges.None;
    var storedIds = stored.Keywords?.Select(keyword => keyword.ConceptId).ToArray();
    var renewedIds = renewed.Keywords?.Select(keyword => keyword.ConceptId).ToArray();
    if (storedIds is null != renewedIds is null || (storedIds is not null && !storedIds.SequenceEqual(renewedIds!, StringComparer.Ordinal)))
    {
      changes |= ReadingChanges.Keywords;
    }

    if (stored.Tags is null != renewed.Tags is null || (stored.Tags is not null && !stored.Tags.SequenceEqual(renewed.Tags!)))
    {
      changes |= ReadingChanges.Tags;
    }

    if (SensitivitySignals.PersonKeyword(stored.Keywords, policy) != SensitivitySignals.PersonKeyword(renewed.Keywords, policy)
            || SensitivitySignals.Context(stored.Keywords, policy) != SensitivitySignals.Context(renewed.Keywords, policy))
    {
      changes |= ReadingChanges.SensitivitySignals;
    }

    return changes;
  }
}

/// <summary>A compact binary form of a snapshot, for a BLOB column.</summary>
public static class ReferenceStatisticsCodec
{
  private const uint Magic = 0x4D585253; // "MXRS"
  private const int FormatVersion = 1;

  public static byte[] Encode(ReferenceStatisticsSnapshot snapshot)
  {
    ArgumentNullException.ThrowIfNull(snapshot);
    using var memory = new MemoryStream();
    using (var writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
    {
      writer.Write(Magic);
      writer.Write(FormatVersion);
      writer.Write(snapshot.Id);
      writer.Write(snapshot.ModelId);
      writer.Write(snapshot.VocabularyId);
      writer.Write(snapshot.TagVocabularyId ?? string.Empty);
      writer.Write(snapshot.ItemCount);
      writer.Write(snapshot.CreatedAt.ToUnixTimeMilliseconds());
      WriteFloats(writer, snapshot.ConceptMean);
      WriteFloats(writer, snapshot.ConceptSpread);
      WriteFloats(writer, snapshot.LabelMean);
      WriteFloats(writer, snapshot.LabelSpread);
      WriteFloats(writer, snapshot.Appeal.Values);
      WriteFloats(writer, snapshot.Sharpness.Values);
    }

    return memory.ToArray();
  }

  public static ReferenceStatisticsSnapshot Decode(byte[] bytes)
  {
    ArgumentNullException.ThrowIfNull(bytes);
    try
    {
      using var reader = new BinaryReader(new MemoryStream(bytes, writable: false), Encoding.UTF8);
      if (reader.ReadUInt32() != Magic || reader.ReadInt32() != FormatVersion)
      {
        throw new InvalidDataException("The bytes are not a reference statistics snapshot of a known format.");
      }

      var id = reader.ReadString();
      var modelId = reader.ReadString();
      var vocabularyId = reader.ReadString();
      var tagVocabularyId = reader.ReadString();
      var itemCount = reader.ReadInt64();
      var createdAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.ReadInt64());
      var conceptMean = ReadFloats(reader) ?? throw new InvalidDataException("A snapshot needs concept means.");
      var conceptSpread = ReadFloats(reader) ?? throw new InvalidDataException("A snapshot needs concept spreads.");
      var labelMean = ReadFloats(reader);
      var labelSpread = ReadFloats(reader);
      var appeal = new PercentileTable(ReadFloats(reader) ?? []);
      var sharpness = new PercentileTable(ReadFloats(reader) ?? []);
      if (reader.BaseStream.Position != bytes.Length
              || conceptMean.Length != conceptSpread.Length
              || (labelMean is null) != (labelSpread is null)
              || (labelMean is not null && labelMean.Length != labelSpread!.Length))
      {
        throw new InvalidDataException("The reference statistics snapshot is inconsistent.");
      }

      return new ReferenceStatisticsSnapshot(
              id,
              modelId,
              vocabularyId,
              tagVocabularyId.Length == 0 ? null : tagVocabularyId,
              itemCount,
              createdAt,
              conceptMean,
              conceptSpread,
              labelMean,
              labelSpread,
              appeal,
              sharpness);
    }
    catch (EndOfStreamException exception)
    {
      throw new InvalidDataException("The reference statistics snapshot is truncated.", exception);
    }
  }

  private static void WriteFloats(BinaryWriter writer, float[]? values)
  {
    if (values is null)
    {
      writer.Write(-1);
      return;
    }

    writer.Write(values.Length);
    foreach (var value in values)
    {
      writer.Write(value);
    }
  }

  private static float[]? ReadFloats(BinaryReader reader)
  {
    var length = reader.ReadInt32();
    if (length < 0)
    {
      return null;
    }

    var values = new float[length];
    for (var index = 0; index < length; index++)
    {
      values[index] = reader.ReadSingle();
    }

    return values;
  }
}

/// <summary>The Quality filter bands of the percentiles and of exposure.</summary>
public static class QualityBands
{
  /// <summary><c>sharp</c> at percentile 40 or more, <c>soft</c> at 15 or more, else <c>blurry</c>.</summary>
  public static string Sharpness(int percentile) => percentile >= 40 ? "sharp" : percentile >= 15 ? "soft" : "blurry";

  /// <summary><c>excellent</c> at percentile 90 or more, <c>good</c> at 60, <c>acceptable</c> at 20, else <c>poor</c>.</summary>
  public static string Appeal(int percentile) => percentile >= 90 ? "excellent" : percentile >= 60 ? "good" : percentile >= 20 ? "acceptable" : "poor";

  /// <summary><c>under</c> below mean lightness 22, <c>over</c> above 72, else <c>ok</c>; none without colour analysis.</summary>
  public static string? Exposure(double? lightness) => lightness is not { } value || !double.IsFinite(value) ? null : value < 22 ? "under" : value > 72 ? "over" : "ok";
}
