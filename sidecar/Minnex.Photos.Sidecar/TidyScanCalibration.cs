// On-device empirical age-class self-calibration and chronological face-embedding k-NN for Tidy Scans.
// Zero external ML models: learns bias corrections from the library's own dated non-scan/non-print faces
// (invalidated on TidyStamp) and computes SIMD cosine similarity over stored int8 face_embeddings.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Minnex.Photos.Sidecar.People;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Shared SQL fragments that materialize the small kept-out veil set once per query (zero correlated
/// multi-EXISTS <see cref="ShownItems.Clear"/> subqueries per row) and push dated, non-print/screen,
/// non-scan eligibility predicates before SQL <c>LIMIT</c>.
/// </summary>
internal static class ClearItemSql
{
  public static string KeptOutWithClause(bool sensitive) =>
      sensitive
          ? $"WITH kept_out(id) AS MATERIALIZED (\n{ShownItems.CheckedKeptOutSet}\n)\n"
          : string.Empty;

  public static string ClearJoins(bool sensitive) =>
      sensitive
          ? """
            LEFT JOIN item_sensitivity AS sv ON sv.minnex_item_id = m.id
            LEFT JOIN sensitive_content_overrides AS so ON so.minnex_item_id = m.id
            """
          : string.Empty;

  public static string ClearWhere(bool sensitive) =>
      sensitive
          ? $"""
            m.id NOT IN (SELECT id FROM kept_out)
            AND ((sv.assessed = 1 AND sv.out_of_sight = 0 AND sv.state NOT IN ('blurred', 'needs_review'))
                 OR ((sv.minnex_item_id IS NULL OR sv.assessed = 0)
                     AND ((({ShownItems.FlaggedShown}) AND COALESCE(so.override_state, '') <> 'sensitive')
                          OR so.override_state = 'not_sensitive')))
            """
          : "1";

  public static string EligibleDatedPhotoWhere(
      bool hasTimeIntent,
      bool hasReadings,
      bool hasProfiles,
      bool hasScanIntent,
      bool hasScanRejections)
  {
    var scanExpr = (hasProfiles, hasScanIntent) switch
    {
      (true, true) => "((COALESCE(cp.origin_kind, '') = 'scan' OR COALESCE(cp.source_kind, '') = 'scan' OR si.minnex_item_id IS NOT NULL)" + (hasScanRejections ? " AND sr.minnex_item_id IS NULL)" : ")"),
      (true, false) => "((COALESCE(cp.origin_kind, '') = 'scan' OR COALESCE(cp.source_kind, '') = 'scan')" + (hasScanRejections ? " AND sr.minnex_item_id IS NULL)" : ")"),
      (false, true) => "(si.minnex_item_id IS NOT NULL" + (hasScanRejections ? " AND sr.minnex_item_id IS NULL)" : ")"),
      (false, false) => "0",
    };

    var datedExpr = hasTimeIntent
        ? "(t.kind IN ('datetime', 'date') OR (t.kind = 'rough' AND t.precision IN ('year', 'month') AND t.year IS NOT NULL) OR (t.kind IS NULL AND m.captured_at IS NOT NULL AND m.captured_at_precision IN ('datetime', 'date')))"
        : "(m.captured_at IS NOT NULL AND m.captured_at_precision IN ('datetime', 'date'))";

    var nonScanExpr = hasTimeIntent
        ? $"(NOT ({scanExpr}) OR t.kind IN ('datetime', 'date'))"
        : $"(NOT ({scanExpr}))";

    var provenanceExpr = (hasProfiles, hasTimeIntent) switch
    {
      (true, true) => "(t.kind IN ('datetime', 'date') OR (t.kind = 'rough' AND t.precision IN ('year', 'month') AND t.year IS NOT NULL) OR COALESCE(cp.origin_kind, '') = 'camera')",
      (true, false) => "(COALESCE(cp.origin_kind, '') = 'camera')",
      _ => "1",
    };

    var surfaceExpr = hasReadings
        ? "(ir.surface_kind IS NULL OR ir.surface_kind NOT IN ('print', 'screen')) AND (ir.content_type IS NULL OR ir.content_type = 'photo')"
        : "1";

    return $"{datedExpr} AND {nonScanExpr} AND {provenanceExpr} AND {surfaceExpr}";
  }

  /// <summary>
  /// Pushes a conservative month-granularity lifespan filter (<c>[born - 4 months, died + 4 months]</c>)
  /// before SQL <c>LIMIT</c> so large bursts of pre-birth or post-mortem print captures never evict
  /// valid in-lifespan reference rows; C# <see cref="EmpiricalAgeCalibration.IsWithinLifespan"/>
  /// enforces the exact fractional <c>±0.25</c>-year bound afterwards.
  /// </summary>
  public static string LifespanBoundsWhere(string personAlias, bool hasTimeIntent)
  {
    var capMonthExpr = hasTimeIntent
        ? "(CASE WHEN t.kind = 'datetime' AND length(t.local_datetime) >= 7 THEN (CAST(substr(t.local_datetime, 1, 4) AS INTEGER) * 12) + CAST(substr(t.local_datetime, 6, 2) AS INTEGER) WHEN t.kind = 'date' AND length(t.date) >= 7 THEN (CAST(substr(t.date, 1, 4) AS INTEGER) * 12) + CAST(substr(t.date, 6, 2) AS INTEGER) WHEN t.kind = 'rough' AND t.precision = 'month' AND t.year IS NOT NULL AND t.month BETWEEN 1 AND 12 THEN (t.year * 12) + t.month WHEN t.kind = 'rough' AND t.precision = 'year' AND t.year IS NOT NULL THEN (t.year * 12) + 6 WHEN t.kind IS NULL AND m.captured_at IS NOT NULL AND length(m.captured_at) >= 7 THEN (CAST(substr(m.captured_at, 1, 4) AS INTEGER) * 12) + CAST(substr(m.captured_at, 6, 2) AS INTEGER) ELSE NULL END)"
        : "(CASE WHEN m.captured_at IS NOT NULL AND length(m.captured_at) >= 7 THEN (CAST(substr(m.captured_at, 1, 4) AS INTEGER) * 12) + CAST(substr(m.captured_at, 6, 2) AS INTEGER) ELSE NULL END)";

    var bornMinMonthExpr = $"(CASE WHEN length({personAlias}.born) >= 7 THEN (CAST(substr({personAlias}.born, 1, 4) AS INTEGER) * 12) + CAST(substr({personAlias}.born, 6, 2) AS INTEGER) ELSE (CAST(substr({personAlias}.born, 1, 4) AS INTEGER) * 12) + 1 END)";
    var diedMaxMonthExpr = $"(CASE WHEN length({personAlias}.died) >= 7 THEN (CAST(substr({personAlias}.died, 1, 4) AS INTEGER) * 12) + CAST(substr({personAlias}.died, 6, 2) AS INTEGER) ELSE (CAST(substr({personAlias}.died, 1, 4) AS INTEGER) * 12) + 12 END)";

    return $"({capMonthExpr} IS NULL OR (({personAlias}.born IS NULL OR length({personAlias}.born) < 4 OR {capMonthExpr} >= {bornMinMonthExpr} - 4) AND ({personAlias}.died IS NULL OR length({personAlias}.died) < 4 OR {capMonthExpr} <= {diedMaxMonthExpr} + 4)))";
  }
}

/// <summary>
/// Per-library empirical likelihood curves for both coarse <c>v1</c> age classes
/// (<c>P(true_age | age_class, age_p_bucket, black_and_white)</c>) and continuous 13-band <c>v2</c>
/// readings (<c>P(true_age | age_probs, age_est, age_sd, black_and_white)</c>), blended with smooth
/// analytical priors via Bayesian shrinkage so sparse libraries fall back cleanly while B&amp;W and
/// per-band bias self-correct as dated faces accumulate.
/// </summary>
internal sealed class EmpiricalAgeCalibration
{
  public const int MaxAge = 95;
  public const int AgeBins = MaxAge + 1;

  private const double UniformFloor = 0.002;
  private const double FinePriorStrength = 12.0;
  private const double MidPriorStrength = 10.0;
  private const double CoarsePriorStrength = 8.0;
  private const double BandPriorStrength = 10.0;
  private const double BandFallbackPriorStrength = 16.0;
  private const double MaxColorCalibrationResidual = 20.0;
  private const double MaxAdultBandBiasYears = 8.0;
  private const int MaxCalibrationSamples = 20_000;

  public static bool IsTier2AgeModel(string? model) =>
      !string.IsNullOrEmpty(model) && model.Contains("minnex-face-age-", StringComparison.Ordinal);

  /// <summary>
  /// Checks that a dated reference capture year falls inside the person's recorded lifespan with a
  /// <c>±0.25</c>-year tolerance, rejecting pre-birth and post-mortem print photos. Month- or day-precision
  /// dates compare against the month midpoint (<c>Year + (Month - 0.5) / 12</c>); year-only dates span the
  /// full calendar year (<c>[Year - 0.25, Year + 1.25]</c>, matching <see cref="LifeDate.FirstMoment"/>
  /// through <see cref="LifeDate.LastMoment"/>).
  /// </summary>
  internal static bool IsWithinLifespan(double captureYearFrac, LifeDate? born, LifeDate? died)
  {
    if (born is { } b)
    {
      var minValid = b.IsYearOnly ? b.Year : b.Year + ((b.Month - 0.5) / 12.0);
      if (captureYearFrac < minValid - 0.25)
      {
        return false;
      }
    }

    if (died is { } d)
    {
      var maxValid = d.IsYearOnly ? d.Year + 1.0 : d.Year + ((d.Month - 0.5) / 12.0);
      if (captureYearFrac > maxValid + 0.25)
      {
        return false;
      }
    }

    return true;
  }

  internal static string BuildSql(
      bool hasColor,
      bool hasReadings,
      bool hasProfiles,
      bool hasScanIntent,
      bool hasScanRejections,
      bool hasTimeIntent,
      bool sensitive = true)
  {
    var eligibleWhere = ClearItemSql.EligibleDatedPhotoWhere(hasTimeIntent, hasReadings, hasProfiles, hasScanIntent, hasScanRejections);
    return $"""
        {ClearItemSql.KeptOutWithClause(sensitive)}SELECT a.age, a.age_p, a.age_est, a.age_sd, a.age_probs, p.born,
               m.captured_at, m.captured_at_precision,
               {(hasTimeIntent ? "t.kind, t.local_datetime, t.date, t.precision, t.year, t.month" : "NULL, NULL, NULL, NULL, NULL, NULL")},
               {(hasColor ? "COALESCE(col.black_and_white, 0)" : "0")},
               a.model,
               p.died
        FROM persons AS p
        CROSS JOIN face_people AS fp ON fp.owner_person_id = p.id
        CROSS JOIN faces AS f ON f.id = fp.face_id AND f.state = 'current' AND f.kind = 'person'
        CROSS JOIN face_attributes AS a ON a.face_id = f.id
        CROSS JOIN minnex_items AS m ON m.id = f.minnex_item_id AND m.state = 'active'
        {(hasTimeIntent ? "LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = m.id" : string.Empty)}
        {(hasColor ? "LEFT JOIN color_profiles AS col ON col.minnex_item_id = m.id" : string.Empty)}
        {(hasReadings ? "LEFT JOIN image_readings AS ir ON ir.minnex_item_id = m.id" : string.Empty)}
        {(hasProfiles ? "LEFT JOIN capture_profiles AS cp ON cp.revision_id = m.shown_revision_id" : string.Empty)}
        {(hasScanIntent ? "LEFT JOIN item_scan_intent AS si ON si.minnex_item_id = m.id" : string.Empty)}
        {(hasScanRejections ? "LEFT JOIN item_scan_rejections AS sr ON sr.minnex_item_id = m.id" : string.Empty)}
        {ClearItemSql.ClearJoins(sensitive)}
        WHERE p.state = 'active' AND p.merged_into_person_id IS NULL AND COALESCE(p.hidden, 0) = 0
          AND p.born IS NOT NULL AND COALESCE(p.kind, 'person') <> 'pet'
          AND {eligibleWhere}
          AND {ClearItemSql.LifespanBoundsWhere("p", hasTimeIntent)}
          {(sensitive ? $"AND {ClearItemSql.ClearWhere(true)}" : string.Empty)}
        LIMIT {MaxCalibrationSamples};
        """;
  }

  internal static readonly Dictionary<string, (double Mean, double Sigma, int From, int To, string Words)> ClassPriors = new(StringComparer.Ordinal)
  {
    ["baby"] = (0.65, 0.75, 0, 1, "a baby"),
    ["toddler"] = (2.25, 1.05, 1, 3, "a toddler"),
    ["child"] = (7.5, 2.8, 4, 12, "a child"),
    ["teen"] = (16.0, 2.6, 13, 19, "a teenager"),
    ["adult"] = (27.5, 6.5, 20, 35, "a young adult"),
    ["middle"] = (47.5, 9.0, 36, 60, "middle-aged"),
    ["senior"] = (72.0, 10.0, 61, 85, "old"),
  };

  private static readonly Dictionary<string, double[]> NormalizedPriors = BuildPriors();
  private static readonly double[][] NormalizedBandPriors = BuildBandPriors();

  private readonly Dictionary<(string AgeClass, int PBucket, bool IsBw), HistogramBucket> fine = new();
  private readonly Dictionary<(string AgeClass, bool IsBw), HistogramBucket> mid = new();
  private readonly Dictionary<string, HistogramBucket> coarse = new(StringComparer.Ordinal);
  private readonly Dictionary<int, BandCalibration> bandColor = new();
  private readonly Dictionary<int, BandCalibration> bandBw = new();

  public int SampleCount { get; private set; }

  public int ContinuousSampleCount { get; private set; }

  public static EmpiricalAgeCalibration Empty { get; } = new();

  public static int ProbabilityBucket(double ageProbability) =>
      ageProbability >= 0.8 ? 2 : ageProbability >= 0.5 ? 1 : 0;

  /// <summary>Builds empirical age-class distributions from dated, non-scan, non-print/screen named faces.</summary>
  public static EmpiricalAgeCalibration Build(SqliteConnection connection, CancellationToken cancellationToken = default)
  {
    var calibration = new EmpiricalAgeCalibration();
    if (!TableExists(connection, "faces") || !TableExists(connection, "face_people")
        || !TableExists(connection, "persons") || !TableExists(connection, "face_attributes"))
    {
      return calibration;
    }

    var hasColor = TableExists(connection, "color_profiles");
    var hasReadings = TableExists(connection, "image_readings");
    var hasProfiles = TableExists(connection, "capture_profiles");
    var hasScanIntent = TableExists(connection, "item_scan_intent");
    var hasScanRejections = TableExists(connection, "item_scan_rejections");
    var hasTimeIntent = TableExists(connection, "item_capture_time_intent");
    var sensitive = TableExists(connection, "item_sensitivity");

    using var command = connection.CreateCommand();
    command.CommandText = BuildSql(hasColor, hasReadings, hasProfiles, hasScanIntent, hasScanRejections, hasTimeIntent, sensitive);

    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      cancellationToken.ThrowIfCancellationRequested();
      var ageClass = reader.GetString(0);
      var ageP = reader.GetDouble(1);
      float? ageEst = reader.IsDBNull(2) ? null : (float)reader.GetDouble(2);
      var ageProbs = reader.IsDBNull(4) ? null : DequantizeStoredProbs((byte[])reader.GetValue(4));
      var hasContinuous = ageProbs is not null || (ageEst is { } estVal && float.IsFinite(estVal) && estVal >= 0f);
      var hasCoarse = ClassPriors.ContainsKey(ageClass) && ageP > 0.05;
      if (!hasCoarse && !hasContinuous)
      {
        continue;
      }

      var intentKind = reader.IsDBNull(8) ? null : reader.GetString(8);
      if (!LifeDate.TryParse(reader.GetString(5), out var born))
      {
        continue;
      }

      var captureYear = ResolveDatedYear(
          reader.IsDBNull(6) ? null : reader.GetString(6),
          reader.IsDBNull(7) ? null : reader.GetString(7),
          intentKind,
          reader.IsDBNull(9) ? null : reader.GetString(9),
          reader.IsDBNull(10) ? null : reader.GetString(10),
          reader.IsDBNull(11) ? null : reader.GetString(11),
          reader.IsDBNull(12) ? null : reader.GetInt32(12),
          reader.IsDBNull(13) ? null : reader.GetInt32(13));
      if (captureYear is not { } capFrac)
      {
        continue;
      }

      LifeDate? died = !reader.IsDBNull(16) && LifeDate.TryParse(reader.GetString(16), out var parsedDied)
          ? parsedDied
          : null;
      if (!IsWithinLifespan(capFrac, born, died))
      {
        continue;
      }

      var bornFrac = born.IsYearOnly ? born.Year + 0.5 : born.Year + ((born.Month - 0.5) / 12.0);
      var trueAge = capFrac - bornFrac;
      if (trueAge > MaxAge + 0.5)
      {
        continue;
      }

      var isBw = reader.GetInt64(14) != 0;
      var clampedTrueAge = Math.Clamp(trueAge, 0.0, MaxAge);
      if (hasCoarse)
      {
        calibration.AddSample(ageClass, ageP, isBw, clampedTrueAge);
      }

      if (hasContinuous)
      {
        calibration.AddContinuousSample(ageEst, ageProbs, isBw, clampedTrueAge);
      }
    }

    calibration.FreezeBands();
    return calibration;
  }

  /// <summary>Adds one observed dated face sample directly (also used in unit tests).</summary>
  internal void AddSample(string ageClass, double ageProbability, bool isBw, double trueAge)
  {
    if (!ClassPriors.ContainsKey(ageClass))
    {
      return;
    }

    var sigma = ageClass is "baby" or "toddler" ? 1.4 : ageClass is "child" or "teen" ? 2.4 : 4.0;
    var bucket = ProbabilityBucket(ageProbability);
    GetOrCreate(fine, (ageClass, bucket, isBw)).AddKernel(trueAge, sigma);
    GetOrCreate(mid, (ageClass, isBw)).AddKernel(trueAge, sigma);
    GetOrCreate(coarse, ageClass).AddKernel(trueAge, sigma);
    SampleCount++;
  }

  /// <summary>Adds one continuous <c>v2</c> dated face sample to per-(band, B&amp;W) residual calibration.</summary>
  internal void AddContinuousSample(float? ageEst, float[]? ageProbs, bool isBw, double trueAge)
  {
    var bandIndex = DominantBandIndex(ageProbs, ageEst);
    if (bandIndex < 0)
    {
      return;
    }

    var est = ageEst is { } e && float.IsFinite(e) && e >= 0f
        ? (double)e
        : ageProbs is not null
            ? ExpectedAgeFromProbs(ageProbs)
            : FaceAttributeLabels.AgeBands[bandIndex].MidpointYears;
    var residual = Math.Clamp(trueAge - est, -45.0, 45.0);
    if (!isBw && Math.Abs(residual) > MaxColorCalibrationResidual)
    {
      return;
    }

    var sigma = bandIndex <= 1 ? 1.2 : bandIndex <= 5 ? 1.8 : 3.0;
    var map = isBw ? bandBw : bandColor;
    if (!map.TryGetValue(bandIndex, out var entry))
    {
      entry = new BandCalibration();
      map[bandIndex] = entry;
    }

    entry.Add(trueAge, residual, sigma);
    ContinuousSampleCount++;
  }

  /// <summary>Restores a normalized 13-band probability vector from a stored <c>face_attributes.age_probs</c> blob.</summary>
  internal static float[]? DequantizeStoredProbs(byte[]? raw)
  {
    if (raw is null || raw.Length != FaceAttributeLabels.AgeBands.Count)
    {
      return null;
    }

    return FaceAttributeReader.DequantizeAgeProbs(raw);
  }

  /// <summary>Index into <see cref="FaceAttributeLabels.AgeBands"/> for the winning band or estimated age.</summary>
  internal static int DominantBandIndex(float[]? ageProbs, float? ageEst)
  {
    var bands = FaceAttributeLabels.AgeBands;
    if (ageProbs is not null && ageProbs.Length == bands.Count)
    {
      var best = -1;
      var bestVal = -1f;
      for (var i = 0; i < bands.Count; i++)
      {
        var p = ageProbs[i];
        if (float.IsFinite(p) && p > bestVal)
        {
          bestVal = p;
          best = i;
        }
      }

      if (best >= 0 && bestVal > 0f)
      {
        return best;
      }
    }

    if (ageEst is { } est && float.IsFinite(est))
    {
      if (est <= bands[0].MinYears)
      {
        return 0;
      }

      for (var i = 0; i < bands.Count; i++)
      {
        if (est < bands[i].MaxYears)
        {
          return i;
        }
      }

      return bands.Count - 1;
    }

    return -1;
  }

  /// <summary>Continuous expected age in years from a 13-band probability distribution.</summary>
  internal static double ExpectedAgeFromProbs(ReadOnlySpan<float> ageProbs)
  {
    var bands = FaceAttributeLabels.AgeBands;
    var weighted = 0.0;
    var sum = 0.0;
    var count = Math.Min(ageProbs.Length, bands.Count);
    for (var i = 0; i < count; i++)
    {
      var p = ageProbs[i];
      if (float.IsFinite(p) && p > 0f)
      {
        weighted += p * bands[i].MidpointYears;
        sum += p;
      }
    }

    return sum > 0.0 ? weighted / sum : 25.0;
  }

  /// <summary>Canonical coarse age class corresponding to an estimated age in years.</summary>
  internal static string CoarseClassForAge(double ageYears)
  {
    var bands = FaceAttributeLabels.AgeBands;
    for (var i = 0; i < bands.Count; i++)
    {
      if (ageYears < bands[i].MaxYears)
      {
        return bands[i].CoarseLabel;
      }
    }

    return bands[^1].CoarseLabel;
  }

  /// <summary>
  /// Builds the full calibrated likelihood curve over integer ages <c>0..MaxAge</c> for a continuous
  /// <c>v2</c> or Tier 2 <c>v3</c> reading. For Tier 2 models (<see cref="IsTier2AgeModel"/>), evaluates the
  /// pure Gaussian <c>N(ageEst, sigma^2)</c> directly with zero library-demographic histogram mixing and
  /// zero per-band bias shift, using a 0.25-year sigma floor for infants under 2 years old.
  /// </summary>
  public double[] ContinuousLikelihoodCurve(
      float? ageEst,
      float? ageSd,
      float[]? ageProbs,
      string? coarseAge,
      double ageProbability,
      bool isBw,
      string? ageModel = null)
  {
    var bands = FaceAttributeLabels.AgeBands;
    var isTier2 = IsTier2AgeModel(ageModel);
    var normalizedProbs = isTier2 ? null : NormalizeAgeProbs(ageProbs);
    var hasEst = ageEst is { } est && float.IsFinite(est) && est >= 0f;
    if (normalizedProbs is null && !hasEst)
    {
      var fallback = new double[AgeBins];
      for (var age = 0; age < AgeBins; age++)
      {
        fallback[age] = coarseAge is not null ? Likelihood(coarseAge, ageProbability, isBw, age) : UniformFloor;
      }

      return fallback;
    }

    double bias;
    HistogramBucket? histBucket;
    double histAlpha;
    if (isTier2)
    {
      // Trust pretrained Tier 2 (age_est, age_sd) directly: never warp with library demographic histograms or per-band bias.
      bias = 0.0;
      histBucket = null;
      histAlpha = 0.0;
    }
    else
    {
      var bandIndex = DominantBandIndex(normalizedProbs, ageEst);
      if (hasEst && ageEst!.Value < 2.0f)
      {
        bias = 0.0;
        histBucket = null;
        histAlpha = 0.0;
      }
      else
      {
        (bias, histBucket, histAlpha) = ResolveBandCalibration(bandIndex, isBw);
      }
    }

    var raw = new double[AgeBins];
    var rawSum = 0.0;
    if (normalizedProbs is not null)
    {
      for (var age = 0; age < AgeBins; age++)
      {
        var shifted = age - bias;
        if (shifted < 0.0 || shifted > MaxAge)
        {
          continue;
        }

        var lo = (int)Math.Floor(shifted);
        var hi = Math.Min(MaxAge, lo + 1);
        var frac = shifted - lo;
        var density = 0.0;
        for (var i = 0; i < bands.Count; i++)
        {
          if (normalizedProbs[i] > 0.0)
          {
            var prior = ((1.0 - frac) * NormalizedBandPriors[i][lo]) + (frac * NormalizedBandPriors[i][hi]);
            density += normalizedProbs[i] * prior;
          }
        }

        raw[age] = density;
        rawSum += density;
      }

      if (!(rawSum > 0.0))
      {
        for (var age = 0; age < AgeBins; age++)
        {
          var density = 0.0;
          for (var i = 0; i < bands.Count; i++)
          {
            if (normalizedProbs[i] > 0.0)
            {
              density += normalizedProbs[i] * NormalizedBandPriors[i][age];
            }
          }

          raw[age] = density;
          rawSum += density;
        }
      }
    }
    else
    {
      var mean = Math.Clamp(ageEst!.Value + bias, 0.0, MaxAge);
      var minSigma = ageEst.Value < 2.0f ? 0.25 : 1.0;
      var sigma = Math.Clamp(ageSd is { } sd && float.IsFinite(sd) && sd > 0f ? (double)sd : (isTier2 ? 3.5 : 4.0), minSigma, 20.0);
      for (var age = 0; age < AgeBins; age++)
      {
        var z = (age - mean) / sigma;
        var val = Math.Exp(-0.5 * z * z);
        raw[age] = val;
        rawSum += val;
      }
    }

    if (rawSum > 0.0)
    {
      for (var age = 0; age < AgeBins; age++)
      {
        raw[age] /= rawSum;
      }
    }

    var curve = new double[AgeBins];
    for (var age = 0; age < AgeBins; age++)
    {
      var p = raw[age];
      // Never mix library-demographic histograms into Tier 2 readings.
      if (!isTier2 && histBucket is not null && histAlpha > 0.0)
      {
        p = ((1.0 - histAlpha) * p) + (histAlpha * histBucket.ProbabilityAt(age));
      }

      curve[age] = p + UniformFloor;
    }

    return curve;
  }

  /// <summary>
  /// Evaluates a direct pure Tier 2 Gaussian density at exact fractional <paramref name="age"/> (in years),
  /// preserving sub-year precision for infants and toddlers (<c>minSigma = 0.25</c> years below age 2)
  /// with zero library-demographic bias or histogram mixing.
  /// </summary>
  public double EvaluateTier2Gaussian(double age, float ageEst, float? ageSd)
  {
    var mean = Math.Clamp((double)ageEst, 0.0, MaxAge);
    var minSigma = ageEst < 2.0f ? 0.25 : 1.0;
    var sigma = Math.Clamp(ageSd is { } sd && float.IsFinite(sd) && sd > 0f ? (double)sd : 3.5, minSigma, 20.0);
    var z = (age - mean) / sigma;
    var density = Math.Exp(-0.5 * z * z) / (sigma * Math.Sqrt(2.0 * Math.PI));
    return density + UniformFloor;
  }

  private (double Bias, HistogramBucket? HistBucket, double HistAlpha) ResolveBandCalibration(int bandIndex, bool isBw)
  {
    if (bandIndex <= 0)
    {
      return (0.0, null, 0.0);
    }

    var bias = 0.0;
    HistogramBucket? histBucket = null;
    var histAlpha = 0.0;

    if (isBw)
    {
      if (bandColor.TryGetValue(bandIndex, out var colorBase) && colorBase.Count > 0)
      {
        var baseAlpha = colorBase.Count / (colorBase.Count + BandFallbackPriorStrength);
        bias = baseAlpha * colorBase.MedianResidual;
      }

      if (bandBw.TryGetValue(bandIndex, out var bwCal) && bwCal.Count > 0)
      {
        var bwAlpha = bwCal.Count / (bwCal.Count + BandPriorStrength);
        bias = ((1.0 - bwAlpha) * bias) + (bwAlpha * bwCal.MedianResidual);
        histBucket = bwCal.Histogram;
        histAlpha = bwAlpha;
      }
    }
    else if (bandColor.TryGetValue(bandIndex, out var colorCal) && colorCal.Count > 0)
    {
      var colorAlpha = colorCal.Count / (colorCal.Count + BandPriorStrength);
      bias = colorAlpha * colorCal.MedianResidual;
      histBucket = colorCal.Histogram;
      histAlpha = colorAlpha;
    }

    bias = Math.Clamp(bias, -MaxAdultBandBiasYears, MaxAdultBandBiasYears);
    return (bias, histBucket, histAlpha);
  }

  /// <summary>Evaluates the calibrated continuous likelihood at a single candidate <paramref name="age"/>.</summary>
  public double ContinuousLikelihood(
      float? ageEst,
      float? ageSd,
      float[]? ageProbs,
      string? coarseAge,
      double ageProbability,
      bool isBw,
      double age,
      string? ageModel = null)
  {
    if (IsTier2AgeModel(ageModel) && ageEst is { } est && float.IsFinite(est) && est >= 0f)
    {
      return EvaluateTier2Gaussian(age, est, ageSd);
    }

    var curve = ContinuousLikelihoodCurve(ageEst, ageSd, ageProbs, coarseAge, ageProbability, isBw, ageModel);
    var bin = Math.Clamp((int)Math.Round(age, MidpointRounding.AwayFromZero), 0, MaxAge);
    return curve[bin];
  }

  /// <summary>Expected mean age under the calibrated continuous curve (or coarse fallback for <c>v1</c> rows).</summary>
  public double ExpectedContinuousAge(
      float? ageEst,
      float? ageSd,
      float[]? ageProbs,
      string? coarseAge,
      double ageProbability,
      bool isBw,
      string? ageModel = null)
  {
    if (IsTier2AgeModel(ageModel) && ageEst is { } estTier2 && float.IsFinite(estTier2) && estTier2 >= 0f)
    {
      return Math.Clamp((double)estTier2, 0.0, MaxAge);
    }

    var curve = ContinuousLikelihoodCurve(ageEst, ageSd, ageProbs, coarseAge, ageProbability, isBw, ageModel);
    var weighted = 0.0;
    var sum = 0.0;
    for (var age = 0; age < AgeBins; age++)
    {
      var p = Math.Max(0.0, curve[age] - UniformFloor);
      weighted += age * p;
      sum += p;
    }

    if (sum > 0.0)
    {
      return weighted / sum;
    }

    if (ageEst is { } est && float.IsFinite(est))
    {
      return est;
    }

    return coarseAge is not null ? ExpectedAge(coarseAge, ageProbability, isBw) : 25.0;
  }

  /// <summary>
  /// Returns the normalized likelihood <c>P(age | ageClass, ageProbability, isBw)</c> with hierarchical
  /// empirical shrinkage toward the smooth prior and a small uniform floor to prevent zero-collapse.
  /// </summary>
  public double Likelihood(string ageClass, double ageProbability, bool isBw, double age)
  {
    if (!NormalizedPriors.TryGetValue(ageClass, out var prior))
    {
      return UniformFloor;
    }

    var bin = Math.Clamp((int)Math.Round(age, MidpointRounding.AwayFromZero), 0, MaxAge);
    var p = prior[bin];

    if (coarse.TryGetValue(ageClass, out var coarseBucket) && coarseBucket.Count > 0)
    {
      var alphaCoarse = coarseBucket.Count / (coarseBucket.Count + CoarsePriorStrength);
      p = ((1.0 - alphaCoarse) * p) + (alphaCoarse * coarseBucket.ProbabilityAt(bin));
    }

    if (mid.TryGetValue((ageClass, isBw), out var midBucket) && midBucket.Count > 0)
    {
      var alphaMid = midBucket.Count / (midBucket.Count + MidPriorStrength);
      p = ((1.0 - alphaMid) * p) + (alphaMid * midBucket.ProbabilityAt(bin));
    }

    var pBucket = ProbabilityBucket(ageProbability);
    if (fine.TryGetValue((ageClass, pBucket, isBw), out var fineBucket) && fineBucket.Count > 0)
    {
      var alphaFine = fineBucket.Count / (fineBucket.Count + FinePriorStrength);
      p = ((1.0 - alphaFine) * p) + (alphaFine * fineBucket.ProbabilityAt(bin));
    }

    return p + UniformFloor;
  }

  /// <summary>Expected mean age under the calibrated curve for a class/bucket/B&amp;W combination.</summary>
  public double ExpectedAge(string ageClass, double ageProbability, bool isBw)
  {
    var weighted = 0.0;
    var sum = 0.0;
    for (var age = 0; age <= MaxAge; age++)
    {
      var p = Math.Max(0.0, Likelihood(ageClass, ageProbability, isBw, age) - UniformFloor);
      weighted += age * p;
      sum += p;
    }

    return sum > 0 ? weighted / sum : ClassPriors.TryGetValue(ageClass, out var prior) ? prior.Mean : 25.0;
  }

  internal static double? ResolveDatedYear(
      string? capturedAt,
      string? capturedPrecision,
      string? intentKind,
      string? intentLocal,
      string? intentDate,
      string? intentPrecision,
      int? intentYear,
      int? intentMonth)
  {
    switch (intentKind)
    {
      case "datetime" when intentLocal is { Length: >= 7 }:
        return ParseYearMonthFraction(intentLocal);
      case "date" when intentDate is { Length: >= 7 }:
        return ParseYearMonthFraction(intentDate);
      case "rough" when intentPrecision is "month" && intentYear is { } my && intentMonth is >= 1 and <= 12:
        return my + ((intentMonth.Value - 0.5) / 12.0);
      case "rough" when intentPrecision is "year" && intentYear is { } y:
        return y + 0.5;
      case "rough":
        return null;
      default:
        return capturedPrecision is "datetime" or "date" && capturedAt is { Length: >= 7 }
            ? ParseYearMonthFraction(capturedAt)
            : null;
    }
  }

  private static double? ParseYearMonthFraction(string iso)
  {
    if (!int.TryParse(iso.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
        || !int.TryParse(iso.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month)
        || month is < 1 or > 12)
    {
      return null;
    }

    return year + ((month - 0.5) / 12.0);
  }

  private static Dictionary<string, double[]> BuildPriors()
  {
    var map = new Dictionary<string, double[]>(StringComparer.Ordinal);
    foreach (var (name, (mean, sigma, _, _, _)) in ClassPriors)
    {
      var bins = new double[AgeBins];
      var sum = 0.0;
      for (var age = 0; age < AgeBins; age++)
      {
        var z = (age - mean) / sigma;
        var val = Math.Exp(-0.5 * z * z);
        bins[age] = val;
        sum += val;
      }

      for (var age = 0; age < AgeBins; age++)
      {
        bins[age] /= sum;
      }

      map[name] = bins;
    }

    return map;
  }

  private static double[][] BuildBandPriors()
  {
    var bands = FaceAttributeLabels.AgeBands;
    var priors = new double[bands.Count][];
    for (var i = 0; i < bands.Count; i++)
    {
      var band = bands[i];
      var sigma = Math.Max(0.75, band.SpanYears / 2.2);
      var bins = new double[AgeBins];
      var sum = 0.0;
      for (var age = 0; age < AgeBins; age++)
      {
        var z = (age - band.MidpointYears) / sigma;
        var val = Math.Exp(-0.5 * z * z);
        bins[age] = val;
        sum += val;
      }

      for (var age = 0; age < AgeBins; age++)
      {
        bins[age] /= sum;
      }

      priors[i] = bins;
    }

    return priors;
  }

  private static float[]? NormalizeAgeProbs(float[]? ageProbs)
  {
    var expected = FaceAttributeLabels.AgeBands.Count;
    if (ageProbs is null || ageProbs.Length != expected)
    {
      return null;
    }

    var sum = 0.0;
    for (var i = 0; i < expected; i++)
    {
      var v = ageProbs[i];
      if (float.IsFinite(v) && v > 0f)
      {
        sum += v;
      }
    }

    if (!(sum > 0.0))
    {
      return null;
    }

    var normalized = new float[expected];
    var inv = 1.0 / sum;
    for (var i = 0; i < expected; i++)
    {
      var v = ageProbs[i];
      normalized[i] = float.IsFinite(v) && v > 0f ? (float)(v * inv) : 0f;
    }

    return normalized;
  }

  private void FreezeBands()
  {
    foreach (var band in bandColor.Values)
    {
      band.Freeze();
    }

    foreach (var band in bandBw.Values)
    {
      band.Freeze();
    }
  }

  private sealed class BandCalibration
  {
    private readonly object sortLock = new();
    private readonly List<double> residuals = new();
    private double cachedMedian;
    private volatile bool medianCurrent;

    public HistogramBucket Histogram { get; } = new();

    public int Count => residuals.Count;

    public double MedianResidual
    {
      get
      {
        if (medianCurrent)
        {
          return cachedMedian;
        }

        lock (sortLock)
        {
          if (!medianCurrent)
          {
            if (residuals.Count == 0)
            {
              cachedMedian = 0.0;
            }
            else
            {
              residuals.Sort();
              var mid = residuals.Count / 2;
              cachedMedian = (residuals.Count & 1) == 1
                  ? residuals[mid]
                  : 0.5 * (residuals[mid - 1] + residuals[mid]);
            }

            medianCurrent = true;
          }

          return cachedMedian;
        }
      }
    }

    public void Add(double trueAge, double residual, double sigma)
    {
      Histogram.AddKernel(trueAge, sigma);
      residuals.Add(residual);
      medianCurrent = false;
    }

    public void Freeze() => _ = MedianResidual;
  }

  private static HistogramBucket GetOrCreate<TKey>(Dictionary<TKey, HistogramBucket> map, TKey key)
      where TKey : notnull
  {
    if (!map.TryGetValue(key, out var bucket))
    {
      bucket = new HistogramBucket();
      map[key] = bucket;
    }

    return bucket;
  }

  private static bool TableExists(SqliteConnection connection, string table)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
    command.Parameters.AddWithValue("$name", table);
    return command.ExecuteScalar() is long found && found == 1;
  }

  private sealed class HistogramBucket
  {
    private readonly double[] density = new double[AgeBins];
    private double totalMass;

    public int Count { get; private set; }

    public void AddKernel(double center, double sigma)
    {
      var lo = Math.Max(0, (int)Math.Floor(center - (3.5 * sigma)));
      var hi = Math.Min(MaxAge, (int)Math.Ceiling(center + (3.5 * sigma)));
      var localSum = 0.0;
      for (var age = lo; age <= hi; age++)
      {
        var z = (age - center) / sigma;
        localSum += Math.Exp(-0.5 * z * z);
      }

      if (localSum <= 0)
      {
        return;
      }

      for (var age = lo; age <= hi; age++)
      {
        var z = (age - center) / sigma;
        var weight = Math.Exp(-0.5 * z * z) / localSum;
        density[age] += weight;
        totalMass += weight;
      }

      Count++;
    }

    public double ProbabilityAt(int ageBin) => totalMass > 0 ? density[ageBin] / totalMass : 0.0;
  }
}

/// <summary>
/// Chronological face-embedding k-NN over dated reference faces of the same person: works even when
/// <c>persons.born</c> is unknown, using SIMD int8 dot products (<see cref="FaceEmbeddingMatrix.Dot"/>).
/// </summary>
internal static class FaceChronologicalKnn
{
  private const int MaxReferencesPerPerson = 240;
  private const int TopK = 15;
  private const double MinCosine = 0.35;
  private const double Temperature = 0.08;
  private const double YearKernelSigma = 2.5;

  internal sealed record DatedReferenceFace(string PersonId, string MinnexItemId, double CaptureYear, sbyte[] Vector, double InverseNorm);

  internal sealed record KnnEstimate(
      Dictionary<int, double> YearDensity,
      double MaxCosine,
      int BestYear,
      int ReferenceCount,
      double Weight,
      int ObservedMinYear,
      int ObservedMaxYear,
      double NeutralDensity)
  {
    /// <summary>
    /// Returns the observed kernel density within <c>[ObservedMinYear, ObservedMaxYear]</c> and a
    /// neutral uniform density outside the observed reference span so unobserved decades are never penalized.
    /// </summary>
    public double DensityForYear(int year) =>
        year >= ObservedMinYear && year <= ObservedMaxYear
            ? YearDensity.GetValueOrDefault(year)
            : NeutralDensity;
  }

  private const int SqlRefLimitPerPerson = 240;
  private const int MaxPeoplePerSession = 16;

  internal static string ReadDatedReferencesSql(
      int personCount,
      bool hasTimeIntent,
      bool hasReadings,
      bool hasProfiles,
      bool hasScanIntent,
      bool hasScanRejections,
      bool sensitive = true)
  {
    var count = Math.Clamp(personCount, 1, MaxPeoplePerSession);
    var eligibleWhere = ClearItemSql.EligibleDatedPhotoWhere(hasTimeIntent, hasReadings, hasProfiles, hasScanIntent, hasScanRejections);
    var clearJoins = ClearItemSql.ClearJoins(sensitive);
    var clearWhere = sensitive ? $"AND {ClearItemSql.ClearWhere(true)}" : string.Empty;

    var branches = Enumerable.Range(0, count).Select(i => $"""
        SELECT person_id, minnex_item_id, vector, captured_at, captured_at_precision,
               intent_kind, intent_local, intent_date, intent_precision, intent_year, intent_month,
               person_born, person_died
        FROM (
            SELECT fp.owner_person_id AS person_id, f.minnex_item_id, fe.vector,
                   m.captured_at, m.captured_at_precision,
                   {(hasTimeIntent ? "t.kind AS intent_kind, t.local_datetime AS intent_local, t.date AS intent_date, t.precision AS intent_precision, t.year AS intent_year, t.month AS intent_month" : "NULL AS intent_kind, NULL AS intent_local, NULL AS intent_date, NULL AS intent_precision, NULL AS intent_year, NULL AS intent_month")},
                   p.born AS person_born, p.died AS person_died
            FROM face_people AS fp INDEXED BY idx_face_people_owner
            CROSS JOIN faces AS f ON f.id = fp.face_id AND f.state = 'current' AND f.kind = 'person'
            CROSS JOIN face_embeddings AS fe ON fe.face_ordinal = f.ordinal AND length(fe.vector) = {FaceEmbeddingMatrix.Dimensions}
            CROSS JOIN minnex_items AS m ON m.id = f.minnex_item_id AND m.state = 'active'
            LEFT JOIN persons AS p ON p.id = fp.owner_person_id
            {(hasTimeIntent ? "LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = m.id" : string.Empty)}
            {(hasReadings ? "LEFT JOIN image_readings AS ir ON ir.minnex_item_id = m.id" : string.Empty)}
            {(hasProfiles ? "LEFT JOIN capture_profiles AS cp ON cp.revision_id = m.shown_revision_id" : string.Empty)}
            {(hasScanIntent ? "LEFT JOIN item_scan_intent AS si ON si.minnex_item_id = m.id" : string.Empty)}
            {(hasScanRejections ? "LEFT JOIN item_scan_rejections AS sr ON sr.minnex_item_id = m.id" : string.Empty)}
            {clearJoins}
            WHERE fp.owner_person_id = $p{i}
              AND {eligibleWhere}
              AND {ClearItemSql.LifespanBoundsWhere("p", hasTimeIntent)}
              {clearWhere}
            LIMIT {SqlRefLimitPerPerson}
        )
        """);

    return $"{ClearItemSql.KeptOutWithClause(sensitive)}{string.Join("\nUNION ALL\n", branches)};";
  }

  /// <summary>Loads bounded dated, clear, non-scan, non-print/screen reference embeddings for the requested persons in one query.</summary>
  public static Dictionary<string, List<DatedReferenceFace>> ReadDatedReferences(
      SqliteConnection connection,
      IReadOnlyCollection<string> personIds,
      CancellationToken cancellationToken = default)
  {
    var byPerson = new Dictionary<string, List<DatedReferenceFace>>(StringComparer.Ordinal);
    if (personIds.Count == 0
        || !TableExists(connection, "faces")
        || !TableExists(connection, "face_people")
        || !TableExists(connection, "face_embeddings")
        || !TableExists(connection, "persons"))
    {
      return byPerson;
    }

    var cappedPeople = personIds.Take(MaxPeoplePerSession).ToArray();
    var hasReadings = TableExists(connection, "image_readings");
    var hasProfiles = TableExists(connection, "capture_profiles");
    var hasScanIntent = TableExists(connection, "item_scan_intent");
    var hasScanRejections = TableExists(connection, "item_scan_rejections");
    var hasTimeIntent = TableExists(connection, "item_capture_time_intent");
    var sensitive = TableExists(connection, "item_sensitivity");

    using var command = connection.CreateCommand();
    command.CommandText = ReadDatedReferencesSql(cappedPeople.Length, hasTimeIntent, hasReadings, hasProfiles, hasScanIntent, hasScanRejections, sensitive);
    for (var i = 0; i < cappedPeople.Length; i++)
    {
      command.Parameters.AddWithValue($"$p{i}", cappedPeople[i]);
    }

    var rawByPerson = new Dictionary<string, List<DatedReferenceFace>>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        var personId = reader.GetString(0);
        var intentKind = reader.IsDBNull(5) ? null : reader.GetString(5);
        var captureYear = EmpiricalAgeCalibration.ResolveDatedYear(
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            intentKind,
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9),
            reader.IsDBNull(10) ? null : reader.GetInt32(10));
        if (captureYear is not { } year)
        {
          continue;
        }

        LifeDate? born = !reader.IsDBNull(11) && LifeDate.TryParse(reader.GetString(11), out var parsedBorn) ? parsedBorn : null;
        LifeDate? died = !reader.IsDBNull(12) && LifeDate.TryParse(reader.GetString(12), out var parsedDied) ? parsedDied : null;
        if (!EmpiricalAgeCalibration.IsWithinLifespan(year, born, died))
        {
          continue;
        }

        var bytes = (byte[])reader.GetValue(2);
        if (bytes.Length != FaceEmbeddingMatrix.Dimensions)
        {
          continue;
        }

        var vec = ToSBytes(bytes);
        var invNorm = InverseNormOf(vec);
        if (invNorm <= 0)
        {
          continue;
        }

        if (!rawByPerson.TryGetValue(personId, out var list))
        {
          rawByPerson[personId] = list = new List<DatedReferenceFace>();
        }

        list.Add(new DatedReferenceFace(personId, reader.GetString(1), year, vec, invNorm));
      }
    }

    foreach (var (personId, list) in rawByPerson)
    {
      if (list.Count == 0)
      {
        continue;
      }

      if (list.Count <= MaxReferencesPerPerson)
      {
        byPerson[personId] = list;
      }
      else
      {
        list.Sort((a, b) => a.CaptureYear.CompareTo(b.CaptureYear));
        var sampled = new List<DatedReferenceFace>(MaxReferencesPerPerson);
        for (var i = 0; i < MaxReferencesPerPerson; i++)
        {
          sampled.Add(list[(int)((long)i * list.Count / MaxReferencesPerPerson)]);
        }

        byPerson[personId] = sampled;
      }
    }

    return byPerson;
  }

  /// <summary>Computes a similarity-weighted Gaussian kernel year density for one scan face.</summary>
  public static KnnEstimate? Estimate(
      sbyte[] scanVector,
      string scanItemId,
      IReadOnlyList<DatedReferenceFace> references,
      int minYear,
      int maxYear)
  {
    if (references.Count == 0 || minYear > maxYear)
    {
      return null;
    }

    var scanInvNorm = InverseNormOf(scanVector);
    if (scanInvNorm <= 0)
    {
      return null;
    }

    var scored = new List<(double Cosine, double Year)>(references.Count);
    var refMinYear = int.MaxValue;
    var refMaxYear = int.MinValue;
    foreach (var reference in references)
    {
      if (reference.MinnexItemId == scanItemId)
      {
        continue;
      }

      var refYearInt = (int)Math.Floor(reference.CaptureYear);
      if (refYearInt < minYear || refYearInt > maxYear)
      {
        continue;
      }

      if (refYearInt < refMinYear)
      {
        refMinYear = refYearInt;
      }

      if (refYearInt > refMaxYear)
      {
        refMaxYear = refYearInt;
      }

      var cosine = FaceEmbeddingMatrix.Dot(scanVector, reference.Vector) * scanInvNorm * reference.InverseNorm;
      if (cosine >= MinCosine)
      {
        scored.Add((cosine, reference.CaptureYear));
      }
    }

    if (scored.Count == 0 || refMinYear > refMaxYear)
    {
      return null;
    }

    scored.Sort((a, b) => b.Cosine.CompareTo(a.Cosine));
    var take = Math.Min(TopK, scored.Count);
    var maxCos = scored[0].Cosine;

    var obsMin = Math.Max(minYear, refMinYear - 3);
    var obsMax = Math.Min(maxYear, refMaxYear + 3);
    var density = new Dictionary<int, double>(obsMax - obsMin + 1);
    var totalMass = 0.0;
    for (var year = obsMin; year <= obsMax; year++)
    {
      var yCenter = year + 0.5;
      var value = 0.0;
      for (var i = 0; i < take; i++)
      {
        var (cos, refYear) = scored[i];
        var simWeight = Math.Exp((cos - maxCos) / Temperature) * Math.Max(0.01, cos - 0.30);
        var dz = (yCenter - refYear) / YearKernelSigma;
        value += simWeight * Math.Exp(-0.5 * dz * dz);
      }

      density[year] = value;
      totalMass += value;
    }

    if (totalMass <= 0)
    {
      return null;
    }

    var weightedYear = 0.0;
    foreach (var year in density.Keys.ToArray())
    {
      var norm = density[year] / totalMass;
      density[year] = norm;
      weightedYear += year * norm;
    }

    var bestYear = Math.Clamp((int)Math.Round(weightedYear, MidpointRounding.AwayFromZero), obsMin, obsMax);
    var neutralDensity = 1.0 / (obsMax - obsMin + 1);
    var countFactor = Math.Min(1.0, scored.Count / 4.0);
    var simFactor = Math.Clamp((maxCos - 0.35) / 0.40, 0.2, 1.0);
    var weight = 0.4 + (0.85 * countFactor * simFactor);
    return new KnnEstimate(density, maxCos, bestYear, scored.Count, weight, obsMin, obsMax, neutralDensity);
  }

  public static sbyte[] ToSBytes(byte[] bytes)
  {
    var result = new sbyte[bytes.Length];
    Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
    return result;
  }

  public static double InverseNormOf(ReadOnlySpan<sbyte> vector)
  {
    var lengthSq = FaceEmbeddingMatrix.Dot(vector, vector);
    return lengthSq > 0 ? 1.0 / Math.Sqrt(lengthSq) : 0.0;
  }

  private static bool TableExists(SqliteConnection connection, string table)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
    command.Parameters.AddWithValue("$name", table);
    return command.ExecuteScalar() is long found && found == 1;
  }
}
