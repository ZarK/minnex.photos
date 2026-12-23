// Probabilistic per-photo scan dating and 1D era sub-clustering for Tidy Scans.
// Combines hard lifespan brackets (born + died across faces, untagged item_people, and named pets),
// quality-weighted continuous age likelihoods, on-device empirical calibration, chronological face-embedding
// k-NN, seasonal/holiday/birthday keywords, OCR film date imprints, social priors, and 1D sequence era
// segmentation using color profiles, aspect ratios, and consecutive image embeddings.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Minnex.Photos.Sidecar.People;

namespace Minnex.Photos.Sidecar;

internal static class TidyScanDating
{
  private const int FirstValidYear = 1850;
  private const double MinAgeProbability = 0.05;
  private const double KnnUniformFloor = 0.01;
  private const double LegacyAgeGatedKnnMinCosine = 0.65;
  private const double LegacyAgeGatedKnnMaxWeightFraction = 0.35;
  private const double OcrSigma = 0.85;
  private const double OcrWeight = 1.6;
  private const double SocialCoAppearanceWeight = 0.25;

  private static readonly Lazy<ImageReadingVocabularies> DefaultVocabularies = new(
      () => new ImageReadingVocabularies(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => null),
      LazyThreadSafetyMode.ExecutionAndPublication);

  private static readonly string[] MonthNames =
  {
    "January", "February", "March", "April", "May", "June",
    "July", "August", "September", "October", "November", "December",
  };

  private static readonly string[] ShortMonthNames =
  {
    "Jan", "Feb", "Mar", "Apr", "May", "Jun",
    "Jul", "Aug", "Sep", "Oct", "Nov", "Dec",
  };

  private static readonly Dictionary<string, string> SeasonLabels = new(StringComparer.Ordinal)
  {
    ["winter"] = "Winter",
    ["spring"] = "Spring",
    ["summer"] = "Summer",
    ["autumn"] = "Autumn",
  };

  private static readonly Regex FullIsoDateRegex = new(@"\b(18[5-9]\d|19\d\d|20[0-2]\d)[-/.](\d{1,2})[-/.](\d{1,2})\b", RegexOptions.CultureInvariant);
  private static readonly Regex DayMonthYearRegex = new(@"\b(\d{1,2})[-/.](\d{1,2})[-/.](18[5-9]\d|19\d\d|20[0-2]\d)\b", RegexOptions.CultureInvariant);
  private static readonly Regex QuartzImprintRegex = new(@"'(\d{2})\s+(\d{1,2})\s+(\d{1,2})\b", RegexOptions.CultureInvariant);
  private static readonly Regex StandaloneYearRegex = new(@"(?<!\d)(18[5-9]\d|19\d\d|20[0-2]\d)(?!\d)", RegexOptions.CultureInvariant);

  internal sealed record PhotoFaceReading(
      string MinnexItemId,
      string FaceId,
      string PersonId,
      string Name,
      LifeDate? Born,
      LifeDate? Died,
      string? AgeClass,
      double AgeProbability,
      int Px,
      int Sharpness,
      double? Yaw,
      string? Eyewear,
      double EyewearProbability,
      string? ExpressionState,
      sbyte[]? Embedding,
      float? AgeEst = null,
      float? AgeSd = null,
      float[]? AgeProbs = null,
      string? AgeModel = null)
  {
    public bool HasContinuousAge =>
        (AgeProbs is { Length: > 0 } && AgeProbs.Length == FaceAttributeLabels.AgeBands.Count)
        || (AgeEst is { } est && float.IsFinite(est) && est >= 0f);
  }

  internal sealed record PhotoLifespanPerson(string MinnexItemId, string PersonId, string Name, LifeDate? Born, LifeDate? Died, bool IsPet);

  internal sealed record SeasonCue(int? Month, string? Season, string Label, double Strength);

  internal sealed record OcrDateCue(int Year, int? Month, string RawText);

  internal sealed record PhotoVisualSignals(bool IsBlackAndWhite, string? ToneKey, double? AspectRatio, sbyte[]? ImageEmbedding, string? OcrText, IReadOnlyList<KeywordReading> Keywords);

  internal sealed record SupportingReading(
      string PersonId,
      string Name,
      string Looks,
      int BornYear,
      double Weight,
      float? AgeEst = null,
      float? AgeSd = null);

  internal sealed record DefaultAgePick(string PersonId, string Unit, int Value);

  internal sealed record PhotoOverlayFace(
      string FaceId,
      string[] Copies,
      double BoxX,
      double BoxY,
      double BoxW,
      double BoxH,
      string? PersonId,
      string? Name,
      string? Born,
      double? AgeEst,
      double? AgeSd,
      string? AgeClass,
      bool AgeTier2);

  internal sealed record PhotoDateInference(
      string MinnexItemId,
      int? NotBeforeYear,
      int? NotAfterYear,
      int? SuggestedYear,
      int? SuggestedMonth,
      string? SuggestedSeason,
      string? SuggestedPrecision,
      string? SuggestedLabel,
      int? CredibleFrom,
      int? CredibleTo,
      double Confidence,
      string? ClueSummary,
      DefaultAgePick? DefaultAge,
      IReadOnlyList<SupportingReading> SupportingReadings,
      Dictionary<int, double>? Posterior,
      string? EraKey = null,
      IReadOnlyList<PhotoOverlayFace>? Faces = null);

  internal sealed record EraGroup(
      string Key,
      string Label,
      int FromYear,
      int ToYear,
      int Year,
      string Precision,
      string Summary,
      string[] MinnexItemIds);

  internal sealed record SessionDatingResult(
      int? EarliestPossibleYear,
      int? LatestPossibleYear,
      bool MultiEra,
      IReadOnlyList<EraGroup> EraGroups,
      IReadOnlyDictionary<string, PhotoDateInference> PhotoClues,
      int? OverallFaceAgeYear,
      IReadOnlyList<SupportingReading> OverallReadings,
      string[] FaceAgeItemIds);

  /// <summary>Computes per-photo posteriors, lifespan brackets, clues, and 1D era groups for one scan session.</summary>
  public static SessionDatingResult AnalyzeSession(
      SqliteConnection connection,
      IReadOnlyList<TidyScans.Scan> photos,
      int? scanYear,
      EmpiricalAgeCalibration calibration,
      CancellationToken cancellationToken = default,
      Func<SqliteConnection, IReadOnlyCollection<string>, CancellationToken, Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>>? readDatedRefs = null)
  {
    var itemIds = photos.Select(photo => photo.MinnexItemId).ToArray();
    if (itemIds.Length == 0)
    {
      return new SessionDatingResult(null, null, false, Array.Empty<EraGroup>(), new Dictionary<string, PhotoDateInference>(StringComparer.Ordinal), null, Array.Empty<SupportingReading>(), Array.Empty<string>());
    }

    var currentYear = DateTime.UtcNow.Year;
    var hardUpperCap = scanYear is { } sy ? Math.Min(sy, currentYear) : currentYear;

    var (faces, overlayFaces) = ReadSessionFacesAndOverlays(connection, itemIds, cancellationToken);
    var lifespanPeople = ReadSessionLifespanPeople(connection, itemIds, faces, cancellationToken);
    var visuals = ReadSessionVisualSignals(connection, itemIds, cancellationToken);

    var allPersonIds = lifespanPeople.Values
        .SelectMany(list => list)
        .Where(person => !person.IsPet)
        .Select(person => person.PersonId)
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    var needsKnnRefs = faces.Values.Any(itemFaces =>
        itemFaces.Any(face => face.Embedding is not null)
        && !itemFaces.Any(face => face.Born is not null
            && EmpiricalAgeCalibration.IsTier2AgeModel(face.AgeModel)
            && face.AgeEst is { } est && float.IsFinite(est) && est >= 0f));
    var datedFaceRefs = needsKnnRefs
        ? (readDatedRefs ?? FaceChronologicalKnn.ReadDatedReferences)(connection, allPersonIds, cancellationToken)
        : new Dictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>>(StringComparer.Ordinal);
    var socialPriors = ReadSocialPriors(connection, allPersonIds, cancellationToken);

    var perPhoto = new Dictionary<string, PhotoDateInference>(itemIds.Length, StringComparer.Ordinal);
    var photoNotBefores = new List<int>();
    var photoNotAfters = new List<int>();

    foreach (var photo in photos)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var itemFaces = faces.GetValueOrDefault(photo.MinnexItemId) ?? (IReadOnlyList<PhotoFaceReading>)Array.Empty<PhotoFaceReading>();
      var itemPeople = lifespanPeople.GetValueOrDefault(photo.MinnexItemId) ?? (IReadOnlyList<PhotoLifespanPerson>)Array.Empty<PhotoLifespanPerson>();
      var visual = visuals.GetValueOrDefault(photo.MinnexItemId) ?? new PhotoVisualSignals(false, null, photo.AspectRatio, null, null, Array.Empty<KeywordReading>());

      var inference = InferPhoto(
          photo.MinnexItemId,
          itemFaces,
          itemPeople,
          visual,
          hardUpperCap,
          calibration,
          datedFaceRefs,
          socialPriors);

      var itemOverlays = overlayFaces.GetValueOrDefault(photo.MinnexItemId) ?? (IReadOnlyList<PhotoOverlayFace>)Array.Empty<PhotoOverlayFace>();
      perPhoto[photo.MinnexItemId] = inference with { Faces = itemOverlays };
      if (inference.NotBeforeYear is { } nb)
      {
        photoNotBefores.Add(nb);
      }

      if (inference.NotAfterYear is { } na)
      {
        photoNotAfters.Add(na);
      }
    }

    int? earliestPossible = photoNotBefores.Count > 0 ? photoNotBefores.Min() : null;
    int? latestPossible = photoNotAfters.Count == photos.Count && photoNotAfters.Count > 0 ? photoNotAfters.Max() : null;

    var eraGroups = SegmentEras(photos, perPhoto, visuals);
    var eraByItem = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var group in eraGroups)
    {
      foreach (var id in group.MinnexItemIds)
      {
        eraByItem[id] = group.Key;
      }
    }

    foreach (var id in itemIds)
    {
      if (eraByItem.TryGetValue(id, out var eraKey))
      {
        perPhoto[id] = perPhoto[id] with { EraKey = eraKey };
      }
    }

    var multiEra = eraGroups.Count >= 2 && (eraGroups.Max(group => group.ToYear) - eraGroups.Min(group => group.FromYear) >= 3);

    // Aggregate session-level face-age estimate when scans are consistent or single-era.
    var (overallYear, overallReadings, faceAgeIds) = SummarizeSessionFaceAges(photos, perPhoto, earliestPossible);

    return new SessionDatingResult(
        earliestPossible,
        latestPossible,
        multiEra,
        eraGroups,
        perPhoto,
        overallYear,
        overallReadings,
        faceAgeIds);
  }

  /// <summary>Computes a quality-weighted multiplicative log-posterior for a single scan.</summary>
  internal static PhotoDateInference InferPhoto(
      string minnexItemId,
      IReadOnlyList<PhotoFaceReading> faces,
      IReadOnlyList<PhotoLifespanPerson> people,
      PhotoVisualSignals visual,
      int upperYearCap,
      EmpiricalAgeCalibration calibration,
      IReadOnlyDictionary<string, List<FaceChronologicalKnn.DatedReferenceFace>> datedReferences,
      SocialPriors socialPriors)
  {
    int? notBefore = null;
    int? notAfter = null;
    foreach (var person in people)
    {
      if (person.Born is { } born)
      {
        notBefore = notBefore is { } prev ? Math.Max(prev, born.Year) : born.Year;
      }

      if (person.Died is { } died)
      {
        var cap = Math.Min(died.Year, upperYearCap);
        notAfter = notAfter is { } prev ? Math.Min(prev, cap) : cap;
      }
    }

    var effectiveNotBefore = notBefore;
    var effectiveNotAfter = notAfter;
    if (effectiveNotBefore is { } nbCheck && effectiveNotAfter is { } naCheck && nbCheck > naCheck)
    {
      // Data inconsistency (e.g. misnamed face): keep lower bound if valid and relax upper bound to scan year.
      effectiveNotAfter = upperYearCap;
      if (nbCheck > upperYearCap)
      {
        effectiveNotBefore = null;
      }
    }

    var minYear = Math.Clamp(effectiveNotBefore ?? FirstValidYear, FirstValidYear, upperYearCap);
    var maxYear = Math.Clamp(effectiveNotAfter ?? upperYearCap, minYear, upperYearCap);

    var logP = new double[maxYear - minYear + 1];
    var totalEvidenceWeight = 0.0;
    var activeFaces = new List<(PhotoFaceReading Face, double Weight, double ImpliedYear, double EffectiveSd)>();
    var hasTier2FaceAge = false;

    // 1. Quality-weighted multiplicative face-age log-likelihoods (pure Tier 2 Gaussian, continuous 13-band v2, or coarse v1 fallback).
    foreach (var face in faces)
    {
      if (face.Born is not { } born)
      {
        continue;
      }

      var hasContinuous = face.HasContinuousAge;
      if (!hasContinuous
          && (face.AgeClass is null || face.AgeProbability <= MinAgeProbability
              || !EmpiricalAgeCalibration.ClassPriors.ContainsKey(face.AgeClass)))
      {
        continue;
      }

      var quality = FaceQualityWeight(face);
      if (quality <= 0)
      {
        continue;
      }

      var bornFrac = born.IsYearOnly ? born.Year + 0.5 : born.Year + ((born.Month - 0.5) / 12.0);
      var isTier2 = EmpiricalAgeCalibration.IsTier2AgeModel(face.AgeModel)
          && face.AgeEst is { } tier2Est && float.IsFinite(tier2Est) && tier2Est >= 0f;
      double expectedAge;
      double effectiveSd;
      if (isTier2)
      {
        hasTier2FaceAge = true;
        var estVal = face.AgeEst!.Value;
        expectedAge = Math.Clamp((double)estVal, 0.0, EmpiricalAgeCalibration.MaxAge);
        effectiveSd = face.AgeSd is { } sdVal && float.IsFinite(sdVal) && sdVal > 0f ? sdVal : 3.5;
        if (estVal < 2.0f)
        {
          // Evaluate sub-year Tier 2 Gaussian across all 12 months of each candidate year so 3m vs 6m vs 18m stay sharp.
          for (var y = minYear; y <= maxYear; y++)
          {
            var yearLikelihood = 0.0;
            for (var m = 1; m <= 12; m++)
            {
              var age = (y + ((m - 0.5) / 12.0)) - bornFrac;
              yearLikelihood += age < -0.15
                  ? 0.0005
                  : calibration.EvaluateTier2Gaussian(Math.Max(0.0, age), estVal, face.AgeSd);
            }

            logP[y - minYear] += quality * Math.Log(yearLikelihood / 12.0);
          }
        }
        else
        {
          // Pure direct Tier 2 Gaussian at exact fractional mid-year age (zero histogram or demographic warping).
          for (var y = minYear; y <= maxYear; y++)
          {
            var age = (y + 0.5) - bornFrac;
            var likelihood = age < -0.5
                ? 0.0005
                : calibration.EvaluateTier2Gaussian(Math.Max(0.0, age), estVal, face.AgeSd);
            logP[y - minYear] += quality * Math.Log(likelihood);
          }
        }
      }
      else if (hasContinuous)
      {
        var curve = calibration.ContinuousLikelihoodCurve(
            face.AgeEst,
            face.AgeSd,
            face.AgeProbs,
            face.AgeClass,
            face.AgeProbability,
            visual.IsBlackAndWhite,
            face.AgeModel);
        for (var y = minYear; y <= maxYear; y++)
        {
          var age = (y + 0.5) - bornFrac;
          var likelihood = age < -0.5
              ? 0.0005
              : curve[Math.Clamp((int)Math.Round(Math.Max(0.0, age), MidpointRounding.AwayFromZero), 0, EmpiricalAgeCalibration.MaxAge)];
          logP[y - minYear] += quality * Math.Log(likelihood);
        }

        expectedAge = calibration.ExpectedContinuousAge(
            face.AgeEst,
            face.AgeSd,
            face.AgeProbs,
            face.AgeClass,
            face.AgeProbability,
            visual.IsBlackAndWhite,
            face.AgeModel);
        effectiveSd = face.AgeSd is { } sdVal && float.IsFinite(sdVal) && sdVal > 0f
            ? sdVal
            : face.AgeClass is not null && EmpiricalAgeCalibration.ClassPriors.TryGetValue(face.AgeClass, out var prior)
                ? prior.Sigma
                : 6.0;
      }
      else
      {
        for (var y = minYear; y <= maxYear; y++)
        {
          var age = (y + 0.5) - bornFrac;
          var likelihood = age < -0.5 ? 0.0005 : calibration.Likelihood(face.AgeClass!, face.AgeProbability, visual.IsBlackAndWhite, Math.Max(0.0, age));
          logP[y - minYear] += quality * Math.Log(likelihood);
        }

        expectedAge = calibration.ExpectedAge(face.AgeClass!, face.AgeProbability, visual.IsBlackAndWhite);
        effectiveSd = EmpiricalAgeCalibration.ClassPriors[face.AgeClass!].Sigma;
      }

      totalEvidenceWeight += quality;
      activeFaces.Add((face, quality, bornFrac + expectedAge, effectiveSd));
    }

    // 2. Per-person chronological face-embedding k-NN fallback (skipped completely when Tier 2 face-age + born evidence exists).
    var knnClues = new List<(string Name, int BestYear, double MaxCosine)>();
    if (!hasTier2FaceAge)
    {
      var activeWeightSum = activeFaces.Sum(entry => entry.Weight);
      var photoImpliedYear = activeWeightSum > 0.0
          ? activeFaces.Sum(entry => entry.Weight * entry.ImpliedYear) / activeWeightSum
          : 0.0;
      var photoMaxSd = activeFaces.Count > 0 ? activeFaces.Max(entry => entry.EffectiveSd) : 6.0;
      var photoAvgQuality = activeFaces.Count > 0 ? activeWeightSum / activeFaces.Count : 1.0;

      foreach (var face in faces)
      {
        if (face.Embedding is null || !datedReferences.TryGetValue(face.PersonId, out var refs) || refs.Count == 0)
        {
          continue;
        }

        var knn = FaceChronologicalKnn.Estimate(face.Embedding, minnexItemId, refs, minYear, maxYear);
        if (knn is null)
        {
          continue;
        }

        var effectiveWeight = knn.Weight;
        if (activeFaces.Count > 0)
        {
          if (knn.MaxCosine < LegacyAgeGatedKnnMinCosine)
          {
            continue;
          }

          var ownActive = activeFaces.FirstOrDefault(entry => entry.Face.FaceId == face.FaceId);
          var refImpliedYear = ownActive.Face is not null ? ownActive.ImpliedYear : photoImpliedYear;
          var refSd = ownActive.Face is not null ? ownActive.EffectiveSd : photoMaxSd;
          var refQuality = ownActive.Face is not null ? ownActive.Weight : photoAvgQuality;
          var maxAllowedDelta = Math.Max(8.0, 2.0 * refSd);
          if (Math.Abs(knn.BestYear - refImpliedYear) > maxAllowedDelta)
          {
            continue;
          }

          effectiveWeight = Math.Min(knn.Weight, LegacyAgeGatedKnnMaxWeightFraction * refQuality);
        }

        for (var y = minYear; y <= maxYear; y++)
        {
          var p = knn.DensityForYear(y) + KnnUniformFloor;
          logP[y - minYear] += effectiveWeight * Math.Log(p);
        }

        totalEvidenceWeight += effectiveWeight;
        knnClues.Add((face.Name, knn.BestYear, knn.MaxCosine));
      }
    }

    // 3. Valid OCR film date imprints / printed album dates.
    var ocrCue = ExtractOcrDate(visual.OcrText, minYear, maxYear);
    if (ocrCue is not null)
    {
      for (var y = minYear; y <= maxYear; y++)
      {
        var dz = (y - ocrCue.Year) / OcrSigma;
        var p = Math.Exp(-0.5 * dz * dz) + 0.01;
        logP[y - minYear] += OcrWeight * Math.Log(p);
      }

      totalEvidenceWeight += OcrWeight;
    }

    // 4. Soft social priors (explicit person_dates met/anniversary; digital co-appearances skipped whenever face-age evidence exists).
    var hasWeddingKeyword = visual.Keywords.Any(k => k.ConceptId == "wedding" && (k.P >= 0.35 || k.Z >= 2.0));
    var anniversaryMonth = ApplySocialPriors(
        people,
        socialPriors,
        hasWeddingKeyword,
        allowCoAppearances: activeFaces.Count == 0,
        minYear,
        maxYear,
        logP,
        ref totalEvidenceWeight);

    // 5. Seasonal / holiday / birthday keyword cues (for month/season refinement).
    var seasonCue = ExtractSeasonCue(visual.Keywords, people);

    if (totalEvidenceWeight <= 0)
    {
      // No dating signals beyond hard brackets.
      var bracketSummary = BuildBracketSummary(effectiveNotBefore, effectiveNotAfter, seasonCue, people);
      return new PhotoDateInference(
          minnexItemId,
          effectiveNotBefore,
          effectiveNotAfter,
          null,
          seasonCue?.Month,
          seasonCue?.Season,
          null,
          null,
          effectiveNotBefore,
          effectiveNotAfter,
          0.0,
          bracketSummary,
          null,
          Array.Empty<SupportingReading>(),
          null);
    }

    // Normalize log-posterior to probabilities.
    var maxLog = logP.Max();
    var posterior = new Dictionary<int, double>(logP.Length);
    var sumProb = 0.0;
    for (var i = 0; i < logP.Length; i++)
    {
      var p = Math.Exp(logP[i] - maxLog);
      posterior[minYear + i] = p;
      sumProb += p;
    }

    for (var y = minYear; y <= maxYear; y++)
    {
      posterior[y] /= sumProb;
    }

    // Posterior peak & weighted centroid (never earliest-year strict-'>' tie bias!).
    var (bestYear, credibleFrom, credibleTo, confidence) = SummarizePosterior(posterior, minYear, maxYear);

    // Choose refined month/season if strong OCR month, anniversary+wedding, keyword cue, or sub-year infant age with known birth month applies.
    int? suggestedMonth = ocrCue?.Month ?? anniversaryMonth ?? seasonCue?.Month;
    if (suggestedMonth is null)
    {
      var subYearFace = activeFaces
          .Where(entry => entry.Face.Born is { IsYearOnly: false }
              && EmpiricalAgeCalibration.IsTier2AgeModel(entry.Face.AgeModel)
              && entry.Face.AgeEst is { } est && float.IsFinite(est) && est >= 0f && est < 2.0f)
          .OrderBy(entry => entry.Face.AgeSd ?? 2.0f)
          .ThenByDescending(entry => entry.Weight)
          .Select(entry => entry.Face)
          .FirstOrDefault();
      if (subYearFace is { Born: { } babyBorn, AgeEst: { } babyEst })
      {
        var estMonths = Math.Clamp((int)Math.Round(babyEst * 12.0, MidpointRounding.AwayFromZero), 0, 23);
        var totalMonths = (babyBorn.Year * 12) + (babyBorn.Month - 1) + estMonths;
        var targetYear = totalMonths / 12;
        var targetMonth = (totalMonths % 12) + 1;
        if (targetYear >= minYear && targetYear <= maxYear && Math.Abs(targetYear - bestYear) <= 1)
        {
          bestYear = targetYear;
          suggestedMonth = targetMonth;
        }
      }
    }

    string? suggestedSeason = suggestedMonth is null ? seasonCue?.Season : null;
    string suggestedPrecision;
    string suggestedLabel;
    if (suggestedMonth is >= 1 and <= 12)
    {
      suggestedPrecision = "month";
      suggestedLabel = $"{MonthNames[suggestedMonth.Value - 1]} {bestYear}";
    }
    else if (suggestedSeason is not null && SeasonLabels.TryGetValue(suggestedSeason, out var sLabel))
    {
      suggestedPrecision = "season";
      suggestedLabel = $"{sLabel} {bestYear}";
    }
    else if (ocrCue is not null && ocrCue.Year == bestYear)
    {
      suggestedPrecision = "year";
      suggestedLabel = bestYear.ToString(CultureInfo.InvariantCulture);
    }
    else
    {
      suggestedPrecision = "about";
      suggestedLabel = $"Roughly {bestYear}";
    }

    // Only keep face readings that actually SUPPORT the winning year!
    var supporting = new List<SupportingReading>();
    foreach (var (face, weight, _, _) in activeFaces.OrderByDescending(entry => entry.Weight))
    {
      var born = face.Born!.Value;
      var impliedAge = bestYear - born.Year;
      var isTier2 = EmpiricalAgeCalibration.IsTier2AgeModel(face.AgeModel);
      double calibratedMean;
      string coarseKey;
      double tolerance;
      if (face.HasContinuousAge)
      {
        calibratedMean = calibration.ExpectedContinuousAge(
            face.AgeEst,
            face.AgeSd,
            face.AgeProbs,
            face.AgeClass,
            face.AgeProbability,
            visual.IsBlackAndWhite,
            face.AgeModel);
        coarseKey = face.AgeClass is not null && EmpiricalAgeCalibration.ClassPriors.ContainsKey(face.AgeClass)
            ? face.AgeClass
            : EmpiricalAgeCalibration.CoarseClassForAge(calibratedMean);
        var spanInfo = EmpiricalAgeCalibration.ClassPriors[coarseKey];
        tolerance = face.AgeSd is { } sd && float.IsFinite(sd) && sd > 0f
            ? Math.Max(4.0, sd * 1.6)
            : Math.Max(4.0, (isTier2 ? 3.5 : spanInfo.Sigma) * 1.6);
      }
      else
      {
        coarseKey = face.AgeClass!;
        calibratedMean = calibration.ExpectedAge(coarseKey, face.AgeProbability, visual.IsBlackAndWhite);
        tolerance = Math.Max(4.0, EmpiricalAgeCalibration.ClassPriors[coarseKey].Sigma * 1.6);
      }

      var span = EmpiricalAgeCalibration.ClassPriors[coarseKey];
      var agreesWithClass = impliedAge >= span.From - 3 && impliedAge <= span.To + 3;
      var agreesWithCalibrated = Math.Abs(impliedAge - calibratedMean) <= tolerance;
      var agrees = isTier2 ? agreesWithCalibrated : (agreesWithClass || agreesWithCalibrated);
      if (agrees)
      {
        if (supporting.All(existing => existing.PersonId != face.PersonId))
        {
          supporting.Add(new SupportingReading(
              face.PersonId,
              face.Name,
              span.Words,
              born.Year,
              weight,
              isTier2 ? face.AgeEst : null,
              isTier2 ? face.AgeSd : null));
        }
      }
    }

    var defaultAge = PickDefaultAge(people, supporting, bestYear, suggestedMonth);
    var clueSummary = BuildClueSummary(bestYear, suggestedMonth, suggestedLabel, supporting, knnClues, ocrCue, seasonCue, people);

    return new PhotoDateInference(
        minnexItemId,
        effectiveNotBefore,
        effectiveNotAfter,
        bestYear,
        suggestedMonth,
        suggestedSeason,
        suggestedPrecision,
        suggestedLabel,
        credibleFrom,
        credibleTo,
        Math.Round(confidence, 3),
        clueSummary,
        defaultAge,
        supporting,
        posterior);
  }

  /// <summary>Continuous face quality multiplier combining age_p / age_sd, resolution, sharpness, yaw, eyewear, and expression fit.</summary>
  internal static double FaceQualityWeight(PhotoFaceReading face)
  {
    double pWeight;
    if (face.HasContinuousAge)
    {
      var sdConfidence = face.AgeSd is { } sd && float.IsFinite(sd)
          ? Math.Clamp(1.0 - ((sd - 2.0) / 22.0), 0.25, 1.0)
          : 0.85;
      pWeight = Math.Clamp(Math.Max(face.AgeProbability, sdConfidence * 0.85), 0.15, 1.0);
    }
    else
    {
      if (face.AgeProbability <= MinAgeProbability)
      {
        return 0.0;
      }

      pWeight = Math.Clamp(face.AgeProbability, 0.05, 1.0);
    }

    var pxWeight = face.Px <= 0 ? 1.0 : Math.Clamp((face.Px - 20.0) / 76.0, 0.25, 1.0);
    var sharpWeight = face.Sharpness <= 0 ? 1.0 : Math.Clamp(face.Sharpness / 100.0, 0.35, 1.0);
    var absYaw = Math.Abs(face.Yaw ?? 0.0);
    var yawWeight = absYaw <= People.FaceQuality.GoodMaximumYaw
        ? 1.0
        : Math.Clamp(1.0 - (((absYaw - People.FaceQuality.GoodMaximumYaw) / 0.55) * 0.75), 0.25, 1.0);
    var eyewearWeight = string.Equals(face.Eyewear, "sunglasses", StringComparison.OrdinalIgnoreCase) && face.EyewearProbability >= 0.4
        ? 0.35
        : 1.0;
    var exprWeight = string.Equals(face.ExpressionState, "not_fitted", StringComparison.Ordinal)
        ? 0.45
        : 1.0;

    return pWeight * pxWeight * sharpWeight * yawWeight * eyewearWeight * exprWeight;
  }

  /// <summary>Extracts a valid film date imprint or printed album year within [minYear, maxYear].</summary>
  internal static OcrDateCue? ExtractOcrDate(string? ocrText, int minYear, int maxYear)
  {
    if (string.IsNullOrWhiteSpace(ocrText))
    {
      return null;
    }

    foreach (Match m in FullIsoDateRegex.Matches(ocrText))
    {
      var y = int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
      var mo = int.Parse(m.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
      var d = int.Parse(m.Groups[3].ValueSpan, CultureInfo.InvariantCulture);
      if (y >= minYear && y <= maxYear && mo is >= 1 and <= 12 && d is >= 1 and <= 31)
      {
        return new OcrDateCue(y, mo, m.Value);
      }
    }

    foreach (Match m in DayMonthYearRegex.Matches(ocrText))
    {
      var d = int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
      var mo = int.Parse(m.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
      var y = int.Parse(m.Groups[3].ValueSpan, CultureInfo.InvariantCulture);
      if (y >= minYear && y <= maxYear && mo is >= 1 and <= 12 && d is >= 1 and <= 31)
      {
        return new OcrDateCue(y, mo, m.Value);
      }
    }

    foreach (Match m in QuartzImprintRegex.Matches(ocrText))
    {
      var yy = int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
      var mo = int.Parse(m.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
      var d = int.Parse(m.Groups[3].ValueSpan, CultureInfo.InvariantCulture);
      var y = yy >= 50 ? 1900 + yy : 2000 + yy;
      if (y >= minYear && y <= maxYear && mo is >= 1 and <= 12 && d is >= 1 and <= 31)
      {
        return new OcrDateCue(y, mo, m.Value);
      }
    }

    foreach (Match m in StandaloneYearRegex.Matches(ocrText))
    {
      var y = int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
      if (y >= minYear && y <= maxYear)
      {
        return new OcrDateCue(y, null, m.Value);
      }
    }

    return null;
  }

  /// <summary>Extracts month or season cues from curated image_readings keywords and birthday cross-matching.</summary>
  internal static SeasonCue? ExtractSeasonCue(IReadOnlyList<KeywordReading> keywords, IReadOnlyList<PhotoLifespanPerson> people)
  {
    if (keywords.Count == 0)
    {
      return null;
    }

    var active = keywords
        .Where(k => k.P >= 0.35 || k.Z >= 2.0)
        .ToDictionary(k => k.ConceptId, k => k.P, StringComparer.Ordinal);
    if (active.Count == 0)
    {
      return null;
    }

    if (active.TryGetValue("christmas", out var xmasP) || active.TryGetValue("christmas_tree", out xmasP))
    {
      return new SeasonCue(12, "winter", "Christmas", xmasP);
    }

    if (active.TryGetValue("national_day", out var ndP) || active.TryGetValue("bunad", out ndP))
    {
      return new SeasonCue(5, "spring", "17 May", ndP);
    }

    if (active.TryGetValue("halloween", out var halP))
    {
      return new SeasonCue(10, "autumn", "Halloween", halP);
    }

    var hasBirthday = active.TryGetValue("birthday", out var bdayP);
    var hasCakeAndFestive = active.TryGetValue("cake", out var cakeP)
        && (active.ContainsKey("candles") || active.ContainsKey("balloons") || active.ContainsKey("presents"));
    if (hasBirthday || hasCakeAndFestive)
    {
      // Cross-match with exact birth month of the youngest person in the photo (typically the birthday child!).
      var birthdayPerson = people
          .Where(person => !person.IsPet && person.Born is { IsYearOnly: false })
          .OrderByDescending(person => person.Born!.Value.Year)
          .FirstOrDefault();
      if (birthdayPerson is not null)
      {
        var month = birthdayPerson.Born!.Value.Month;
        return new SeasonCue(month, SeasonOfMonth(month), $"{FirstWord(birthdayPerson.Name)}'s birthday", hasBirthday ? bdayP : cakeP);
      }
    }

    if (active.TryGetValue("easter", out var easterP))
    {
      return new SeasonCue(null, "spring", "Easter", easterP);
    }

    string[] winterIds = { "snow", "snow_landscape", "snowy_mountains", "skiing", "xc_skiing", "ski_slope", "ski_gear", "sledding", "snow_play", "snowman", "ice" };
    var winterScore = winterIds.Where(active.ContainsKey).Select(id => active[id]).DefaultIfEmpty(0.0).Max();
    string[] summerIds = { "beach", "swimming", "camping", "sandcastle", "pool", "sailing", "tent" };
    var summerScore = summerIds.Where(active.ContainsKey).Select(id => active[id]).DefaultIfEmpty(0.0).Max();

    if (winterScore > 0 && winterScore >= summerScore)
    {
      return new SeasonCue(null, "winter", "Winter scene", winterScore);
    }

    if (summerScore > 0)
    {
      return new SeasonCue(null, "summer", "Summer scene", summerScore);
    }

    return null;
  }

  /// <summary>1D era segmentation along scan order using posteriors, color mode, aspect ratio, and visual continuity.</summary>
  internal static IReadOnlyList<EraGroup> SegmentEras(
      IReadOnlyList<TidyScans.Scan> photos,
      IReadOnlyDictionary<string, PhotoDateInference> inferences,
      IReadOnlyDictionary<string, PhotoVisualSignals> visuals)
  {
    var datedIndices = new List<int>();
    for (var i = 0; i < photos.Count; i++)
    {
      if (inferences[photos[i].MinnexItemId].SuggestedYear is not null)
      {
        datedIndices.Add(i);
      }
    }

    if (datedIndices.Count == 0)
    {
      return Array.Empty<EraGroup>();
    }

    // Build contiguous segments along scan order, splitting on strong year/color/aspect/visual boundaries.
    var segments = new List<List<int>> { new() { 0 } };
    for (var i = 1; i < photos.Count; i++)
    {
      var prev = photos[i - 1].MinnexItemId;
      var curr = photos[i].MinnexItemId;
      var prevInf = inferences[prev];
      var currInf = inferences[curr];
      var prevVis = visuals.GetValueOrDefault(prev);
      var currVis = visuals.GetValueOrDefault(curr);

      var boundaryScore = 0.0;
      var prevRefYear = prevInf.SuggestedYear ?? NearestEstimatedYear(photos, inferences, i - 1, -1);
      var currRefYear = currInf.SuggestedYear;
      if (prevRefYear is { } py && currRefYear is { } cy)
      {
        var gap = Math.Abs(cy - py);
        if (gap >= 5)
        {
          boundaryScore += 1.6;
        }
        else if (gap >= 3)
        {
          boundaryScore += 1.05;
        }
      }

      if (prevInf.Posterior is not null && currInf.Posterior is not null)
      {
        var jsd = JensenShannonDivergence(prevInf.Posterior, currInf.Posterior);
        if (jsd >= 0.45)
        {
          boundaryScore += 0.65;
        }
      }

      if (prevVis is not null && currVis is not null)
      {
        if (prevVis.IsBlackAndWhite != currVis.IsBlackAndWhite)
        {
          boundaryScore += 0.6;
        }

        if (prevVis.AspectRatio is { } a1 && currVis.AspectRatio is { } a2 && Math.Abs(a1 - a2) >= 0.18)
        {
          boundaryScore += 0.45;
        }

        if (prevVis.ImageEmbedding is { } e1 && currVis.ImageEmbedding is { } e2)
        {
          var cos = ImageCosine(e1, e2);
          if (cos < 0.40)
          {
            boundaryScore += 0.3;
          }
          else if (cos > 0.72)
          {
            boundaryScore -= 0.45;
          }
        }
      }

      if (boundaryScore >= 1.0)
      {
        segments.Add(new List<int> { i });
      }
      else
      {
        segments[^1].Add(i);
      }
    }

    // Group segments into compact era clusters (merging segments whose representative years are within <= 2 years).
    var clusters = new List<(List<int> Indices, List<int> Years)>();
    foreach (var seg in segments)
    {
      var segYears = seg
          .Select(idx => inferences[photos[idx].MinnexItemId].SuggestedYear)
          .Where(y => y.HasValue)
          .Select(y => y!.Value)
          .Order()
          .ToList();

      if (segYears.Count == 0)
      {
        // Attach undated segment to previous cluster only if visually similar; otherwise leave unassigned to an era.
        continue;
      }

      var segMedian = segYears[segYears.Count / 2];
      var match = clusters.FindIndex(c =>
      {
        var cMed = c.Years[c.Years.Count / 2];
        return Math.Abs(cMed - segMedian) <= 2;
      });
      if (match >= 0)
      {
        clusters[match].Indices.AddRange(seg);
        clusters[match].Years.AddRange(segYears);
        clusters[match].Years.Sort();
      }
      else
      {
        clusters.Add((new List<int>(seg), segYears));
      }
    }

    if (clusters.Count == 0)
    {
      return Array.Empty<EraGroup>();
    }

    // Order eras chronologically.
    clusters.Sort((a, b) => a.Years[a.Years.Count / 2].CompareTo(b.Years[b.Years.Count / 2]));

    var groups = new List<EraGroup>(clusters.Count);
    foreach (var (indices, years) in clusters)
    {
      var fromYear = years[0];
      var toYear = years[^1];
      var medianYear = years[years.Count / 2];
      var spanLabel = FormatEraLabel(fromYear, toYear);
      var precision = toYear - fromYear >= 2 ? "range" : "about";
      var ids = indices.Distinct().Order().Select(idx => photos[idx].MinnexItemId).ToArray();
      var summary = BuildEraSummary(ids, inferences);
      var key = $"era_{fromYear}_{toYear}";
      if (groups.Any(existing => existing.Key == key))
      {
        key = $"{key}_{groups.Count + 1}";
      }

      groups.Add(new EraGroup(key, spanLabel, fromYear, toYear, medianYear, precision, summary, ids));
    }

    return groups;
  }

  private static (int BestYear, int CredibleFrom, int CredibleTo, double Confidence) SummarizePosterior(
      Dictionary<int, double> posterior,
      int minYear,
      int maxYear)
  {
    // Compute posterior weighted mean for neutral tie-breaking (never biased toward earliest year).
    var mean = 0.0;
    foreach (var (year, p) in posterior)
    {
      mean += year * p;
    }

    // Find 3-year window with maximum posterior mass.
    var bestCenter = minYear;
    var bestWindowMass = -1.0;
    var bestDistToMean = double.MaxValue;
    for (var y = minYear; y <= maxYear; y++)
    {
      var mass = posterior.GetValueOrDefault(y - 1) + posterior.GetValueOrDefault(y) + posterior.GetValueOrDefault(y + 1);
      var dist = Math.Abs(y - mean);
      if (mass > bestWindowMass + 1e-9 || (Math.Abs(mass - bestWindowMass) <= 1e-9 && dist < bestDistToMean))
      {
        bestCenter = y;
        bestWindowMass = mass;
        bestDistToMean = dist;
      }
    }

    // Compute local weighted centroid around the winning 3-year mode.
    var localNum = 0.0;
    var localDen = 0.0;
    for (var y = Math.Max(minYear, bestCenter - 2); y <= Math.Min(maxYear, bestCenter + 2); y++)
    {
      var p = posterior.GetValueOrDefault(y);
      localNum += y * p;
      localDen += p;
    }

    var bestYear = localDen > 0
        ? Math.Clamp((int)Math.Round(localNum / localDen, MidpointRounding.AwayFromZero), minYear, maxYear)
        : bestCenter;

    // Credible interval (15th..85th percentile).
    var cumulative = 0.0;
    var fromYear = minYear;
    var toYear = maxYear;
    var foundFrom = false;
    for (var y = minYear; y <= maxYear; y++)
    {
      cumulative += posterior.GetValueOrDefault(y);
      if (!foundFrom && cumulative >= 0.15)
      {
        fromYear = y;
        foundFrom = true;
      }

      if (cumulative >= 0.85)
      {
        toYear = y;
        break;
      }
    }

    var confidence = Math.Clamp(bestWindowMass, 0.0, 1.0);
    return (bestYear, fromYear, Math.Max(fromYear, toYear), confidence);
  }

  private static (int? OverallYear, IReadOnlyList<SupportingReading> Readings, string[] ItemIds) SummarizeSessionFaceAges(
      IReadOnlyList<TidyScans.Scan> photos,
      IReadOnlyDictionary<string, PhotoDateInference> inferences,
      int? earliestPossible)
  {
    var weightedPosteriors = new Dictionary<int, double>();
    var allReadings = new Dictionary<(string PersonId, string Looks), (string Name, int Born, double Weight)>();
    var itemIds = new List<string>();

    foreach (var photo in photos)
    {
      var inf = inferences[photo.MinnexItemId];
      if (inf.SuggestedYear is null || inf.Posterior is null)
      {
        continue;
      }

      itemIds.Add(photo.MinnexItemId);
      var photoWeight = Math.Max(0.25, inf.Confidence);
      foreach (var (y, p) in inf.Posterior)
      {
        weightedPosteriors[y] = weightedPosteriors.GetValueOrDefault(y) + (photoWeight * p);
      }

      foreach (var reading in inf.SupportingReadings)
      {
        var key = (reading.PersonId, reading.Looks);
        allReadings[key] = allReadings.TryGetValue(key, out var prev)
            ? (prev.Name, prev.Born, prev.Weight + reading.Weight)
            : (reading.Name, reading.BornYear, reading.Weight);
      }
    }

    if (weightedPosteriors.Count == 0)
    {
      return (null, Array.Empty<SupportingReading>(), Array.Empty<string>());
    }

    var minY = weightedPosteriors.Keys.Min();
    var maxY = weightedPosteriors.Keys.Max();
    var total = weightedPosteriors.Values.Sum();
    foreach (var y in weightedPosteriors.Keys.ToArray())
    {
      weightedPosteriors[y] /= total;
    }

    var (bestYear, _, _, _) = SummarizePosterior(weightedPosteriors, minY, maxY);
    var chosenYear = earliestPossible is { } ep ? Math.Max(bestYear, ep) : bestYear;

    // Keep only session readings consistent with chosenYear so explanations never contradict the headline.
    var consistent = allReadings
        .Where(entry =>
        {
          var age = chosenYear - entry.Value.Born;
          var match = EmpiricalAgeCalibration.ClassPriors.Values.FirstOrDefault(v => v.Words == entry.Key.Looks);
          return match.Words is null || (age >= match.From - 3 && age <= match.To + 3);
        })
        .OrderByDescending(entry => entry.Value.Weight)
        .Take(3)
        .Select(entry => new SupportingReading(entry.Key.PersonId, entry.Value.Name, entry.Key.Looks, entry.Value.Born, entry.Value.Weight))
        .ToArray();

    return (chosenYear, consistent, itemIds.ToArray());
  }

  private static DefaultAgePick? PickDefaultAge(
      IReadOnlyList<PhotoLifespanPerson> people,
      IReadOnlyList<SupportingReading> supporting,
      int bestYear,
      int? suggestedMonth)
  {
    var youngest = people
        .Where(person => !person.IsPet && person.Born is not null && bestYear >= person.Born.Value.Year)
        .OrderByDescending(person => supporting.Any(s => s.PersonId == person.PersonId) ? 1 : 0)
        .ThenByDescending(person => person.Born!.Value.Year)
        .FirstOrDefault();
    if (youngest?.Born is not { } born)
    {
      return null;
    }

    var reading = supporting.FirstOrDefault(s => s.PersonId == youngest.PersonId);
    if (reading?.AgeEst is { } est && float.IsFinite(est) && est >= 0f && est < 2.0f)
    {
      var estMonths = Math.Clamp((int)Math.Round(est * 12.0, MidpointRounding.AwayFromZero), 0, 23);
      return new DefaultAgePick(youngest.PersonId, "months", estMonths);
    }

    var years = bestYear - born.Year;
    if (years <= 1 && !born.IsYearOnly)
    {
      var targetMonth = suggestedMonth ?? (bestYear == born.Year ? Math.Clamp(born.Month + 3, born.Month, 12) : 7);
      var months = Math.Clamp(((bestYear - born.Year) * 12) + (targetMonth - born.Month), 0, 23);
      return new DefaultAgePick(youngest.PersonId, "months", months);
    }

    return new DefaultAgePick(youngest.PersonId, "years", Math.Clamp(Math.Max(2, years), 2, 100));
  }

  private static string? BuildClueSummary(
      int bestYear,
      int? suggestedMonth,
      string suggestedLabel,
      IReadOnlyList<SupportingReading> supporting,
      IReadOnlyList<(string Name, int BestYear, double MaxCosine)> knnClues,
      OcrDateCue? ocrCue,
      SeasonCue? seasonCue,
      IReadOnlyList<PhotoLifespanPerson> people)
  {
    var parts = new List<string>();
    if (ocrCue is not null && Math.Abs(ocrCue.Year - bestYear) <= 1)
    {
      parts.Add($"Printed date {ocrCue.RawText}");
    }

    foreach (var reading in supporting.Take(2))
    {
      if (reading.AgeEst is { } est && float.IsFinite(est) && est >= 0f)
      {
        parts.Add(FormatContinuousAgeClue(reading.Name, est, reading.AgeSd));
      }
      else
      {
        var age = Math.Max(0, bestYear - reading.BornYear);
        parts.Add(age <= 1 ? $"{FirstWord(reading.Name)} looks {reading.Looks}" : $"{FirstWord(reading.Name)} ~{age}");
      }
    }

    if (parts.Count == 0 && knnClues.Count > 0)
    {
      var bestKnn = knnClues.OrderByDescending(c => c.MaxCosine).First();
      if (Math.Abs(bestKnn.BestYear - bestYear) <= 3)
      {
        parts.Add($"Matches {FirstWord(bestKnn.Name)}'s ~{bestKnn.BestYear} photos");
      }
    }

    if (seasonCue is not null)
    {
      parts.Add(seasonCue.Label);
    }

    if (parts.Count == 0 && people.Count > 0)
    {
      var firstBorn = people.FirstOrDefault(p => p.Born is not null);
      if (firstBorn?.Born is { } born)
      {
        parts.Add($"{FirstWord(firstBorn.Name)} ~{Math.Max(0, bestYear - born.Year)}");
      }
    }

    var targetLabel = suggestedMonth is >= 1 and <= 12
        ? $"{ShortMonthNames[suggestedMonth.Value - 1]} {bestYear}"
        : suggestedLabel;
    return parts.Count > 0 ? $"{string.Join(", ", parts)} → {targetLabel}" : targetLabel;
  }

  internal static string FormatContinuousAgeClue(string name, float ageEst, float? ageSd)
  {
    var first = FirstWord(name);
    if (ageEst < 2.0f)
    {
      var months = Math.Clamp((int)Math.Round(ageEst * 12.0, MidpointRounding.AwayFromZero), 0, 23);
      if (ageSd is { } sd && float.IsFinite(sd) && sd > 0f)
      {
        var sdMonths = Math.Max(1, (int)Math.Round(sd * 12.0, MidpointRounding.AwayFromZero));
        return $"{first} looks ~{months} mo (±{sdMonths} mo)";
      }

      return $"{first} looks ~{months} mo";
    }

    var years = Math.Max(2, (int)Math.Round(ageEst, MidpointRounding.AwayFromZero));
    if (ageSd is { } sdY && float.IsFinite(sdY) && sdY > 0f)
    {
      var sdYears = Math.Max(1, (int)Math.Round(sdY, MidpointRounding.AwayFromZero));
      var unit = sdYears == 1 ? "yr" : "yrs";
      return $"{first} looks ~{years} yrs (±{sdYears} {unit})";
    }

    return $"{first} looks ~{years} yrs";
  }

  private static string? BuildBracketSummary(int? notBefore, int? notAfter, SeasonCue? seasonCue, IReadOnlyList<PhotoLifespanPerson> people)
  {
    var parts = new List<string>();
    if (notBefore is not null && notAfter is not null)
    {
      parts.Add($"Possible span {notBefore}–{notAfter}");
    }
    else if (notBefore is not null)
    {
      parts.Add($"Not before {notBefore}");
    }
    else if (notAfter is not null)
    {
      parts.Add($"Not after {notAfter}");
    }

    if (seasonCue is not null)
    {
      parts.Add(seasonCue.Label);
    }

    if (parts.Count == 0 && people.Count == 0)
    {
      return null;
    }

    return parts.Count > 0 ? string.Join(", ", parts) : null;
  }

  private static string BuildEraSummary(string[] itemIds, IReadOnlyDictionary<string, PhotoDateInference> inferences)
  {
    var top = itemIds
        .SelectMany(id => inferences[id].SupportingReadings)
        .GroupBy(r => (r.PersonId, r.Looks))
        .OrderByDescending(g => g.Sum(r => r.Weight))
        .Take(2)
        .Select(g =>
        {
          var sample = g.First();
          return $"{FirstWord(sample.Name)} looks {sample.Looks}";
        })
        .ToArray();
    if (top.Length > 0)
    {
      return string.Join(", ", top);
    }

    return itemIds.Select(id => inferences[id].ClueSummary).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? string.Empty;
  }

  private static string FormatEraLabel(int fromYear, int toYear)
  {
    if (fromYear == toYear)
    {
      return $"~{fromYear}";
    }

    return (fromYear / 100) == (toYear / 100)
        ? $"~{fromYear}–{toYear % 100:D2}"
        : $"~{fromYear}–{toYear}";
  }

  private static int? NearestEstimatedYear(IReadOnlyList<TidyScans.Scan> photos, IReadOnlyDictionary<string, PhotoDateInference> inferences, int fromIndex, int step)
  {
    for (var i = fromIndex; i >= 0 && i < photos.Count; i += step)
    {
      if (inferences[photos[i].MinnexItemId].SuggestedYear is { } year)
      {
        return year;
      }
    }

    return null;
  }

  private static double JensenShannonDivergence(Dictionary<int, double> a, Dictionary<int, double> b)
  {
    var keys = a.Keys.Union(b.Keys);
    var jsd = 0.0;
    foreach (var y in keys)
    {
      var pa = a.GetValueOrDefault(y);
      var pb = b.GetValueOrDefault(y);
      var m = 0.5 * (pa + pb);
      if (m <= 1e-12)
      {
        continue;
      }

      if (pa > 1e-12)
      {
        jsd += 0.5 * pa * Math.Log(pa / m, 2.0);
      }

      if (pb > 1e-12)
      {
        jsd += 0.5 * pb * Math.Log(pb / m, 2.0);
      }
    }

    return jsd;
  }

  private static double ImageCosine(sbyte[] a, sbyte[] b)
  {
    if (a.Length != b.Length || a.Length == 0)
    {
      return 0.5;
    }

    var na = FaceChronologicalKnn.InverseNormOf(a);
    var nb = FaceChronologicalKnn.InverseNormOf(b);
    return na > 0 && nb > 0 ? FaceEmbeddingMatrix.Dot(a, b) * na * nb : 0.5;
  }

  private static string SeasonOfMonth(int month) =>
      month is 12 or 1 or 2 ? "winter" : month <= 5 ? "spring" : month <= 8 ? "summer" : "autumn";

  private static string FirstWord(string name)
  {
    var trimmed = (name ?? string.Empty).Trim();
    var space = trimmed.IndexOf(' ');
    return space > 0 ? trimmed[..space] : trimmed;
  }

  internal sealed record SocialPriors(
      Dictionary<(string A, string B), List<(string Kind, int Year, int Month)>> PairDates,
      Dictionary<(string A, string B), (int MinYear, int MaxYear, int Count)> CoAppearances);

  private static int? ApplySocialPriors(
      IReadOnlyList<PhotoLifespanPerson> people,
      SocialPriors priors,
      bool hasWeddingKeyword,
      bool allowCoAppearances,
      int minYear,
      int maxYear,
      double[] logP,
      ref double totalEvidenceWeight)
  {
    int? anniversaryMonth = null;
    var humanIds = people.Where(p => !p.IsPet).Select(p => p.PersonId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    for (var i = 0; i < humanIds.Length; i++)
    {
      for (var j = i + 1; j < humanIds.Length; j++)
      {
        var pair = (humanIds[i], humanIds[j]);
        if (priors.PairDates.TryGetValue(pair, out var dates))
        {
          foreach (var (kind, year, month) in dates)
          {
            if (kind == "met")
            {
              // Soft lower bound: steeply downweight years before they met.
              for (var y = minYear; y <= maxYear; y++)
              {
                var p = y >= year ? 1.0 : y == year - 1 ? 0.35 : 0.08;
                logP[y - minYear] += 0.6 * Math.Log(p);
              }

              totalEvidenceWeight += 0.2;
            }
            else if (kind == "anniversary" && hasWeddingKeyword && year >= minYear && year <= maxYear)
            {
              for (var y = minYear; y <= maxYear; y++)
              {
                var dz = (y - year) / 1.0;
                logP[y - minYear] += 1.4 * Math.Log(Math.Exp(-0.5 * dz * dz) + 0.02);
              }

              totalEvidenceWeight += 1.4;
              anniversaryMonth ??= month;
            }
          }
        }

        if (allowCoAppearances && priors.CoAppearances.TryGetValue(pair, out var span) && span.Count >= 2)
        {
          var center = 0.5 * (span.MinYear + span.MaxYear);
          var sigma = Math.Max(4.0, (span.MaxYear - span.MinYear) * 0.6);
          // Never penalize years earlier than the pair's earliest dated coverage; only apply a gentle boost within observed coverage.
          for (var y = Math.Max(minYear, span.MinYear); y <= maxYear; y++)
          {
            var dz = (y - center) / sigma;
            logP[y - minYear] += SocialCoAppearanceWeight * Math.Log(1.0 + Math.Exp(-0.5 * dz * dz));
          }

          totalEvidenceWeight += 0.1;
        }
      }
    }

    return anniversaryMonth;
  }

  internal static string ReadSessionFacesSql(bool hasAttr, bool hasExpr, bool hasEmb, bool hasAnswers = true) => $"""
      SELECT f.minnex_item_id, f.id,
             f.box_x, f.box_y, f.box_w, f.box_h,
             COALESCE(f.px, 0), COALESCE(f.sharpness, 0), f.yaw,
             fp.owner_person_id,
             {(hasAnswers ? "fa.answer, fa.person_id" : "NULL, NULL")},
             person.id, person.name, person.born, person.died, COALESCE(person.hidden, 0),
             {(hasAttr ? "a.age, a.age_p, a.eyewear, a.eyewear_p, a.age_est, a.age_sd, a.age_probs, a.model" : "NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL")},
             {(hasExpr ? "e.state" : "NULL")},
             {(hasEmb ? "fe.vector" : "NULL")}
      FROM json_each($ids) AS wanted
      CROSS JOIN faces AS f INDEXED BY idx_faces_item ON f.minnex_item_id = wanted.value AND f.state = 'current' AND f.kind = 'person'
      LEFT JOIN face_people AS fp ON fp.face_id = f.id
      {(hasAnswers ? "LEFT JOIN face_answers AS fa ON fa.face_id = f.id" : string.Empty)}
      LEFT JOIN persons AS person ON person.id = {(hasAnswers ? "COALESCE(fp.owner_person_id, CASE WHEN fa.answer = 'person' THEN fa.person_id END)" : "fp.owner_person_id")}
           AND person.state = 'active' AND person.merged_into_person_id IS NULL
      {(hasAttr ? "LEFT JOIN face_attributes AS a ON a.face_id = f.id" : string.Empty)}
      {(hasExpr ? "LEFT JOIN face_expressions AS e ON e.face_id = f.id" : string.Empty)}
      {(hasEmb ? "LEFT JOIN face_embeddings AS fe ON fe.face_ordinal = f.ordinal" : string.Empty)}
      ORDER BY f.minnex_item_id, f.ordinal;
      """;

  private const double OverlayFaceOverlapThreshold = 0.5;
  private const int MinUnnamedOverlayPx = 32;

  private sealed record RawOverlayFace(
      string FaceId,
      double BoxX,
      double BoxY,
      double BoxW,
      double BoxH,
      int Px,
      string? PersonId,
      string? Name,
      string? Born,
      double? AgeEst,
      double? AgeSd,
      string? AgeClass,
      bool AgeTier2);

  /// <summary>
  /// Reads both dating face readings (owned visible faces) and modal overlay faces (named + unnamed
  /// deduplicated boxes with continuous ages) in a single indexed SQL pass over <c>faces</c>.
  /// </summary>
  private static (Dictionary<string, List<PhotoFaceReading>> Faces, Dictionary<string, IReadOnlyList<PhotoOverlayFace>> OverlayFaces) ReadSessionFacesAndOverlays(
      SqliteConnection connection,
      IReadOnlyCollection<string> itemIds,
      CancellationToken cancellationToken)
  {
    var facesResult = new Dictionary<string, List<PhotoFaceReading>>(StringComparer.Ordinal);
    var rawByItem = new Dictionary<string, List<RawOverlayFace>>(StringComparer.Ordinal);
    if (itemIds.Count == 0 || !TableExists(connection, "faces") || !TableExists(connection, "face_people") || !TableExists(connection, "persons"))
    {
      return (facesResult, new Dictionary<string, IReadOnlyList<PhotoOverlayFace>>(StringComparer.Ordinal));
    }

    var hasAttr = TableExists(connection, "face_attributes");
    var hasExpr = TableExists(connection, "face_expressions");
    var hasEmb = TableExists(connection, "face_embeddings");
    var hasAnswers = TableExists(connection, "face_answers");

    using (var command = connection.CreateCommand())
    {
      command.CommandText = ReadSessionFacesSql(hasAttr, hasExpr, hasEmb, hasAnswers);
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemIds));

      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        var itemId = reader.GetString(0);
        var faceId = reader.GetString(1);
        var px = reader.GetInt32(6);
        var fpOwnerId = reader.IsDBNull(9) ? null : reader.GetString(9);
        var answer = reader.IsDBNull(10) ? null : reader.GetString(10);
        var personId = reader.IsDBNull(12) ? null : reader.GetString(12);
        var personName = personId is null || reader.IsDBNull(13) ? null : reader.GetString(13);
        var personBorn = personId is null || reader.IsDBNull(14) ? null : reader.GetString(14);
        var personDied = personId is null || reader.IsDBNull(15) ? null : reader.GetString(15);
        var isHiddenOwner = !reader.IsDBNull(16) && reader.GetInt64(16) != 0;

        var ageClassRaw = reader.IsDBNull(17) ? null : reader.GetString(17);
        var ageP = reader.IsDBNull(18) ? 0.0 : reader.GetDouble(18);
        float? ageEstFloat = reader.IsDBNull(21) ? null : (float)reader.GetDouble(21);
        float? ageSdFloat = reader.IsDBNull(22) ? null : (float)reader.GetDouble(22);
        var ageModel = reader.IsDBNull(24) ? null : reader.GetString(24);

        if (fpOwnerId is not null && personId is not null && !isHiddenOwner)
        {
          if (!facesResult.TryGetValue(itemId, out var faceList))
          {
            facesResult[itemId] = faceList = new List<PhotoFaceReading>();
          }

          sbyte[]? embedding = null;
          if (!reader.IsDBNull(26))
          {
            var raw = (byte[])reader.GetValue(26);
            if (raw.Length == FaceEmbeddingMatrix.Dimensions)
            {
              embedding = FaceChronologicalKnn.ToSBytes(raw);
            }
          }

          float[]? ageProbs = reader.IsDBNull(23) ? null : EmpiricalAgeCalibration.DequantizeStoredProbs((byte[])reader.GetValue(23));

          faceList.Add(new PhotoFaceReading(
              itemId,
              faceId,
              personId,
              personName ?? string.Empty,
              personBorn is null ? null : LifeDate.Parse(personBorn),
              personDied is null ? null : LifeDate.Parse(personDied),
              ageClassRaw,
              ageP,
              px,
              reader.GetInt32(7),
              reader.IsDBNull(8) ? null : reader.GetDouble(8),
              reader.IsDBNull(19) ? null : reader.GetString(19),
              reader.IsDBNull(20) ? 0.0 : reader.GetDouble(20),
              reader.IsDBNull(25) ? null : reader.GetString(25),
              embedding,
              ageEstFloat,
              ageSdFloat,
              ageProbs,
              ageModel));
        }

        if (isHiddenOwner || answer is "not_a_face" or "set_aside" or "none")
        {
          continue;
        }

        if (reader.IsDBNull(2) || reader.IsDBNull(3) || reader.IsDBNull(4) || reader.IsDBNull(5))
        {
          continue;
        }

        var boxX = reader.GetDouble(2);
        var boxY = reader.GetDouble(3);
        var boxW = reader.GetDouble(4);
        var boxH = reader.GetDouble(5);
        if (!double.IsFinite(boxX) || !double.IsFinite(boxY) || !double.IsFinite(boxW) || !double.IsFinite(boxH) || boxW <= 0 || boxH <= 0)
        {
          continue;
        }

        if (personId is null && px < MinUnnamedOverlayPx)
        {
          continue;
        }

        var overlayAgeClass = ageClassRaw is not null && ageP > MinAgeProbability ? ageClassRaw : null;
        double? overlayAgeEst = ageEstFloat is { } estVal && float.IsFinite(estVal) && estVal >= 0 ? estVal : null;
        double? overlayAgeSd = ageSdFloat is { } sdVal && float.IsFinite(sdVal) && sdVal > 0 ? sdVal : null;
        var ageTier2 = EmpiricalAgeCalibration.IsTier2AgeModel(ageModel);

        if (!rawByItem.TryGetValue(itemId, out var overlayList))
        {
          rawByItem[itemId] = overlayList = new List<RawOverlayFace>();
        }

        overlayList.Add(new RawOverlayFace(faceId, boxX, boxY, boxW, boxH, px, personId, personName, personBorn, overlayAgeEst, overlayAgeSd, overlayAgeClass, ageTier2));
      }
    }

    var overlaysResult = new Dictionary<string, IReadOnlyList<PhotoOverlayFace>>(rawByItem.Count, StringComparer.Ordinal);
    foreach (var (itemId, rawList) in rawByItem)
    {
      var groups = new List<List<RawOverlayFace>>();
      foreach (var face in rawList)
      {
        List<RawOverlayFace>? mergedGroup = null;
        for (var g = groups.Count - 1; g >= 0; g--)
        {
          if (!groups[g].Any(member => OverlayOverlap(member, face) >= OverlayFaceOverlapThreshold))
          {
            continue;
          }

          if (mergedGroup is null)
          {
            mergedGroup = groups[g];
          }
          else
          {
            mergedGroup.AddRange(groups[g]);
            groups.RemoveAt(g);
          }
        }

        if (mergedGroup is not null)
        {
          mergedGroup.Add(face);
        }
        else
        {
          groups.Add(new List<RawOverlayFace> { face });
        }
      }

      var merged = new List<PhotoOverlayFace>(groups.Count);
      foreach (var group in groups)
      {
        var primary = group
            .OrderByDescending(f => f.PersonId is not null ? 1 : 0)
            .ThenByDescending(f => f.AgeTier2 && f.AgeEst is not null ? 2 : f.AgeEst is not null ? 1 : 0)
            .ThenByDescending(f => f.Px)
            .ThenBy(f => f.FaceId, StringComparer.Ordinal)
            .First();
        var named = group.FirstOrDefault(f => f.PersonId is not null);
        var bestAge = group
            .OrderByDescending(f => f.AgeTier2 && f.AgeEst is not null ? 3 : f.AgeEst is not null ? 2 : f.AgeClass is not null ? 1 : 0)
            .ThenByDescending(f => f.Px)
            .First();
        var copies = new List<string>(group.Count) { primary.FaceId };
        foreach (var copy in group)
        {
          if (copy.FaceId != primary.FaceId)
          {
            copies.Add(copy.FaceId);
          }
        }

        merged.Add(new PhotoOverlayFace(
            primary.FaceId,
            copies.ToArray(),
            primary.BoxX,
            primary.BoxY,
            primary.BoxW,
            primary.BoxH,
            named?.PersonId,
            named?.Name,
            named?.Born,
            bestAge.AgeEst,
            bestAge.AgeSd,
            bestAge.AgeClass,
            bestAge.AgeTier2));
      }

      merged.Sort((a, b) =>
      {
        var cmp = a.BoxX.CompareTo(b.BoxX);
        return cmp != 0 ? cmp : string.CompareOrdinal(a.FaceId, b.FaceId);
      });
      overlaysResult[itemId] = merged;
    }

    return (facesResult, overlaysResult);
  }

  private static double OverlayOverlap(RawOverlayFace a, RawOverlayFace b)
  {
    var width = Math.Min(a.BoxX + (a.BoxW / 2.0), b.BoxX + (b.BoxW / 2.0)) - Math.Max(a.BoxX - (a.BoxW / 2.0), b.BoxX - (b.BoxW / 2.0));
    var height = Math.Min(a.BoxY + (a.BoxH / 2.0), b.BoxY + (b.BoxH / 2.0)) - Math.Max(a.BoxY - (a.BoxH / 2.0), b.BoxY - (b.BoxH / 2.0));
    if (width <= 0 || height <= 0)
    {
      return 0.0;
    }

    var shared = width * height;
    var union = (a.BoxW * a.BoxH) + (b.BoxW * b.BoxH) - shared;
    return union > 0 ? shared / union : 0.0;
  }

  internal const string ReadItemPeopleLifespansSql = """
      SELECT ip.minnex_item_id, p.id, p.name, p.born, p.died, COALESCE(p.kind, 'person')
      FROM json_each($ids) AS wanted
      CROSS JOIN item_people AS ip ON ip.minnex_item_id = wanted.value
      CROSS JOIN persons AS p ON p.id = ip.person_id AND p.state = 'active'
           AND p.merged_into_person_id IS NULL AND COALESCE(p.hidden, 0) = 0;
      """;

  internal const string ReadPetPhotosLifespansSql = """
      SELECT pp.minnex_item_id, p.id, p.name, p.born, p.died
      FROM json_each($ids) AS wanted
      CROSS JOIN pet_photos AS pp ON pp.minnex_item_id = wanted.value
      CROSS JOIN persons AS p ON p.id = pp.pet_id AND p.state = 'active'
           AND p.merged_into_person_id IS NULL AND COALESCE(p.hidden, 0) = 0
           AND p.kind = 'pet';
      """;

  private static Dictionary<string, List<PhotoLifespanPerson>> ReadSessionLifespanPeople(
      SqliteConnection connection,
      IReadOnlyCollection<string> itemIds,
      IReadOnlyDictionary<string, List<PhotoFaceReading>> faces,
      CancellationToken cancellationToken)
  {
    var result = new Dictionary<string, List<PhotoLifespanPerson>>(StringComparer.Ordinal);
    void Add(string itemId, PhotoLifespanPerson person)
    {
      if (!result.TryGetValue(itemId, out var list))
      {
        result[itemId] = list = new List<PhotoLifespanPerson>();
      }

      if (list.All(existing => existing.PersonId != person.PersonId))
      {
        list.Add(person);
      }
    }

    foreach (var (itemId, list) in faces)
    {
      foreach (var face in list)
      {
        Add(itemId, new PhotoLifespanPerson(itemId, face.PersonId, face.Name, face.Born, face.Died, IsPet: false));
      }
    }

    if (!TableExists(connection, "persons"))
    {
      return result;
    }

    // Untagged-box item_people (people and pets).
    if (TableExists(connection, "item_people"))
    {
      using var command = connection.CreateCommand();
      command.CommandText = ReadItemPeopleLifespansSql;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemIds));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        Add(reader.GetString(0), new PhotoLifespanPerson(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
            reader.IsDBNull(3) ? null : LifeDate.Parse(reader.GetString(3)),
            reader.IsDBNull(4) ? null : LifeDate.Parse(reader.GetString(4)),
            string.Equals(reader.GetString(5), "pet", StringComparison.Ordinal)));
      }
    }

    // Named pets put with photos (pet_photos).
    if (TableExists(connection, "pet_photos"))
    {
      using var command = connection.CreateCommand();
      command.CommandText = ReadPetPhotosLifespansSql;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemIds));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        Add(reader.GetString(0), new PhotoLifespanPerson(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
            reader.IsDBNull(3) ? null : LifeDate.Parse(reader.GetString(3)),
            reader.IsDBNull(4) ? null : LifeDate.Parse(reader.GetString(4)),
            IsPet: true));
      }
    }

    return result;
  }

  internal static string ReadSessionVisualSignalsSql(bool hasColor, bool hasReadings, bool hasEmbeddings, bool hasText) => $"""
      SELECT m.id, m.aspect_ratio,
             {(hasColor ? "COALESCE(col.black_and_white, 0), col.tone_key" : "0, NULL")},
             {(hasEmbeddings ? "ie.embedding" : "NULL")},
             {(hasText ? "tp.ocr_text" : "NULL")},
             {(hasReadings ? "ir.keywords, ir.vocabulary_id" : "NULL, NULL")}
      FROM json_each($ids) AS wanted
      CROSS JOIN minnex_items AS m ON m.id = wanted.value
      {(hasColor ? "LEFT JOIN color_profiles AS col ON col.minnex_item_id = m.id" : string.Empty)}
      {(hasEmbeddings ? "LEFT JOIN image_embeddings AS ie ON ie.minnex_item_id = m.id AND ie.state = 'read'" : string.Empty)}
      {(hasText ? "LEFT JOIN text_in_photos AS tp ON tp.minnex_item_id = m.id" : string.Empty)}
      {(hasReadings ? "LEFT JOIN image_readings AS ir ON ir.minnex_item_id = m.id" : string.Empty)};
      """;

  private static Dictionary<string, PhotoVisualSignals> ReadSessionVisualSignals(
      SqliteConnection connection,
      IReadOnlyCollection<string> itemIds,
      CancellationToken cancellationToken)
  {
    var result = new Dictionary<string, PhotoVisualSignals>(itemIds.Count, StringComparer.Ordinal);
    var hasColor = TableExists(connection, "color_profiles");
    var hasReadings = TableExists(connection, "image_readings");
    var hasEmbeddings = TableExists(connection, "image_embeddings");
    var hasText = TableExists(connection, "text_in_photos");

    using var command = connection.CreateCommand();
    command.CommandText = ReadSessionVisualSignalsSql(hasColor, hasReadings, hasEmbeddings, hasText);
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemIds));

    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      cancellationToken.ThrowIfCancellationRequested();
      sbyte[]? embedding = null;
      if (!reader.IsDBNull(4))
      {
        var raw = (byte[])reader.GetValue(4);
        if (raw.Length > 0)
        {
          embedding = FaceChronologicalKnn.ToSBytes(raw);
        }
      }

      IReadOnlyList<KeywordReading> keywords = Array.Empty<KeywordReading>();
      if (!reader.IsDBNull(6) && !reader.IsDBNull(7))
      {
        var vocab = DefaultVocabularies.Value;
        if (string.Equals(reader.GetString(7), vocab.Vocabulary.Id, StringComparison.Ordinal))
        {
          try
          {
            keywords = ImageReadingCodec.DecodeKeywords((byte[])reader.GetValue(6), vocab);
          }
          catch (InvalidDataException)
          {
            keywords = Array.Empty<KeywordReading>();
          }
        }
      }

      result[reader.GetString(0)] = new PhotoVisualSignals(
          reader.GetInt64(2) != 0,
          reader.IsDBNull(3) ? null : reader.GetString(3),
          reader.IsDBNull(1) ? null : reader.GetDouble(1),
          embedding,
          reader.IsDBNull(5) ? null : reader.GetString(5),
          keywords);
    }

    return result;
  }

  private const int MaxCoAppearancePeople = 20;
  private const int MaxCoAppearancesPerPerson = 250;

  internal static string ReadCoAppearancesSql(
      int personCount,
      bool hasTimeIntent,
      bool hasReadings,
      bool hasProfiles,
      bool hasScanIntent,
      bool hasScanRejections,
      bool sensitive = true)
  {
    var count = Math.Clamp(personCount, 1, MaxCoAppearancePeople);
    var eligibleWhere = ClearItemSql.EligibleDatedPhotoWhere(hasTimeIntent, hasReadings, hasProfiles, hasScanIntent, hasScanRejections);
    var clearJoins = ClearItemSql.ClearJoins(sensitive);
    var clearWhere = sensitive ? $"AND {ClearItemSql.ClearWhere(true)}" : string.Empty;

    var branches = Enumerable.Range(0, count).Select(i => $"""
        SELECT person_id, minnex_item_id, captured_at, captured_at_precision,
               intent_kind, intent_local, intent_date, intent_precision, intent_year, intent_month,
               person_born, person_died
        FROM (
            SELECT ip.person_id, ip.minnex_item_id, m.captured_at, m.captured_at_precision,
                   {(hasTimeIntent ? "t.kind AS intent_kind, t.local_datetime AS intent_local, t.date AS intent_date, t.precision AS intent_precision, t.year AS intent_year, t.month AS intent_month" : "NULL AS intent_kind, NULL AS intent_local, NULL AS intent_date, NULL AS intent_precision, NULL AS intent_year, NULL AS intent_month")},
                   p.born AS person_born, p.died AS person_died
            FROM item_people AS ip INDEXED BY idx_item_people_person
            CROSS JOIN minnex_items AS m ON m.id = ip.minnex_item_id AND m.state = 'active'
            LEFT JOIN persons AS p ON p.id = ip.person_id
            {(hasTimeIntent ? "LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = m.id" : string.Empty)}
            {(hasReadings ? "LEFT JOIN image_readings AS ir ON ir.minnex_item_id = m.id" : string.Empty)}
            {(hasProfiles ? "LEFT JOIN capture_profiles AS cp ON cp.revision_id = m.shown_revision_id" : string.Empty)}
            {(hasScanIntent ? "LEFT JOIN item_scan_intent AS si ON si.minnex_item_id = m.id" : string.Empty)}
            {(hasScanRejections ? "LEFT JOIN item_scan_rejections AS sr ON sr.minnex_item_id = m.id" : string.Empty)}
            {clearJoins}
            WHERE ip.person_id = $p{i}
              AND {eligibleWhere}
              AND {ClearItemSql.LifespanBoundsWhere("p", hasTimeIntent)}
              {clearWhere}
            LIMIT {MaxCoAppearancesPerPerson}
        )
        """);

    return $"{ClearItemSql.KeptOutWithClause(sensitive)}{string.Join("\nUNION ALL\n", branches)};";
  }

  internal static SocialPriors ReadSocialPriors(SqliteConnection connection, IReadOnlyCollection<string> personIds, CancellationToken cancellationToken)
  {
    var pairDates = new Dictionary<(string A, string B), List<(string Kind, int Year, int Month)>>();
    var coAppearances = new Dictionary<(string A, string B), (int MinYear, int MaxYear, int Count)>();
    if (personIds.Count < 2)
    {
      return new SocialPriors(pairDates, coAppearances);
    }

    var personSet = personIds.ToHashSet(StringComparer.Ordinal);
    if (TableExists(connection, "person_dates"))
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT pd.person_id, pd.with_person_id, pd.kind, pd.date
          FROM json_each($ids) AS wanted
          CROSS JOIN person_dates AS pd ON pd.person_id = wanted.value
          WHERE pd.with_person_id IS NOT NULL AND pd.kind IN ('met', 'anniversary');
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(personIds));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        var a = reader.GetString(0);
        var b = reader.GetString(1);
        if (!personSet.Contains(b))
        {
          continue;
        }

        var dateStr = reader.GetString(3);
        if (!LifeDate.TryParse(dateStr, out var date))
        {
          continue;
        }

        var key = string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
        if (!pairDates.TryGetValue(key, out var list))
        {
          pairDates[key] = list = new List<(string, int, int)>();
        }

        var entry = (reader.GetString(2), date.Year, date.IsYearOnly ? 7 : date.Month);
        if (!list.Contains(entry))
        {
          list.Add(entry);
        }
      }
    }

    if (TableExists(connection, "item_people") && TableExists(connection, "persons"))
    {
      var hasReadings = TableExists(connection, "image_readings");
      var hasProfiles = TableExists(connection, "capture_profiles");
      var hasScanIntent = TableExists(connection, "item_scan_intent");
      var hasScanRejections = TableExists(connection, "item_scan_rejections");
      var hasTimeIntent = TableExists(connection, "item_capture_time_intent");
      var sensitive = TableExists(connection, "item_sensitivity");

      // Single batched indexed query with hard per-person LIMIT (zero temp B-tree sort, excludes veiled items).
      var cappedPeople = personIds.Take(MaxCoAppearancePeople).ToArray();
      var itemsByPerson = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
      using (var command = connection.CreateCommand())
      {
        command.CommandText = ReadCoAppearancesSql(cappedPeople.Length, hasTimeIntent, hasReadings, hasProfiles, hasScanIntent, hasScanRejections, sensitive);
        for (var i = 0; i < cappedPeople.Length; i++)
        {
          command.Parameters.AddWithValue($"$p{i}", cappedPeople[i]);
        }
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          cancellationToken.ThrowIfCancellationRequested();
          var intentKind = reader.IsDBNull(4) ? null : reader.GetString(4);
          var yearFrac = EmpiricalAgeCalibration.ResolveDatedYear(
              reader.IsDBNull(2) ? null : reader.GetString(2),
              reader.IsDBNull(3) ? null : reader.GetString(3),
              intentKind,
              reader.IsDBNull(5) ? null : reader.GetString(5),
              reader.IsDBNull(6) ? null : reader.GetString(6),
              reader.IsDBNull(7) ? null : reader.GetString(7),
              reader.IsDBNull(8) ? null : reader.GetInt32(8),
              reader.IsDBNull(9) ? null : reader.GetInt32(9));
          if (yearFrac is { } yf)
          {
            LifeDate? born = !reader.IsDBNull(10) && LifeDate.TryParse(reader.GetString(10), out var parsedBorn) ? parsedBorn : null;
            LifeDate? died = !reader.IsDBNull(11) && LifeDate.TryParse(reader.GetString(11), out var parsedDied) ? parsedDied : null;
            if (!EmpiricalAgeCalibration.IsWithinLifespan(yf, born, died))
            {
              continue;
            }

            var pid = reader.GetString(0);
            if (!itemsByPerson.TryGetValue(pid, out var map))
            {
              itemsByPerson[pid] = map = new Dictionary<string, int>(StringComparer.Ordinal);
            }

            map[reader.GetString(1)] = (int)Math.Floor(yf);
          }
        }
      }

      var keys = itemsByPerson.Keys.Order(StringComparer.Ordinal).ToArray();
      for (var i = 0; i < keys.Length; i++)
      {
        for (var j = i + 1; j < keys.Length; j++)
        {
          var mapA = itemsByPerson[keys[i]];
          var mapB = itemsByPerson[keys[j]];
          var (smaller, larger) = mapA.Count <= mapB.Count ? (mapA, mapB) : (mapB, mapA);
          var minY = int.MaxValue;
          var maxY = int.MinValue;
          var count = 0;
          foreach (var (itemId, year) in smaller)
          {
            if (larger.ContainsKey(itemId))
            {
              minY = Math.Min(minY, year);
              maxY = Math.Max(maxY, year);
              count++;
            }
          }

          if (count >= 2)
          {
            coAppearances[(keys[i], keys[j])] = (minY, maxY, count);
          }
        }
      }
    }

    return new SocialPriors(pairDates, coAppearances);
  }

  /// <summary>Serializes a <see cref="PhotoDateInference"/> for the <c>scan-hints</c> payload.</summary>
  public static JsonObject ToJson(PhotoDateInference inference, bool hasLookAlikeConflict)
  {
    var obj = new JsonObject
    {
      ["minnexItemId"] = inference.MinnexItemId,
      ["notBeforeYear"] = inference.NotBeforeYear,
      ["notAfterYear"] = inference.NotAfterYear,
      ["suggestedYear"] = inference.SuggestedYear,
      ["suggestedMonth"] = inference.SuggestedMonth,
      ["suggestedSeason"] = inference.SuggestedSeason,
      ["suggestedPrecision"] = inference.SuggestedPrecision,
      ["suggestedLabel"] = inference.SuggestedLabel,
      ["eraKey"] = inference.EraKey,
      ["clueSummary"] = inference.ClueSummary,
      ["confidence"] = inference.Confidence,
      ["hasLookAlikeConflict"] = hasLookAlikeConflict,
    };
    if (inference.DefaultAge is { } age)
    {
      obj["defaultAge"] = new JsonObject
      {
        ["personId"] = age.PersonId,
        ["unit"] = age.Unit,
        ["value"] = age.Value,
      };
    }

    if (inference.SupportingReadings.Count > 0)
    {
      obj["supportingReadings"] = new JsonArray(inference.SupportingReadings.Select(reading =>
      {
        var r = new JsonObject
        {
          ["personId"] = reading.PersonId,
          ["name"] = reading.Name,
          ["looks"] = reading.Looks,
          ["bornYear"] = reading.BornYear,
        };
        if (reading.AgeEst is { } rEst && float.IsFinite(rEst))
        {
          r["ageEst"] = Math.Round(rEst, 2);
        }

        if (reading.AgeSd is { } rSd && float.IsFinite(rSd) && rSd > 0)
        {
          r["ageSd"] = Math.Round(rSd, 2);
        }

        return (JsonNode?)r;
      }).ToArray());
    }

    obj["faces"] = new JsonArray((inference.Faces ?? Array.Empty<PhotoOverlayFace>()).Select(face =>
    {
      var node = new JsonObject
      {
        ["faceId"] = face.FaceId,
        ["copies"] = new JsonArray(face.Copies.Select(id => (JsonNode?)id).ToArray()),
        ["box"] = new JsonArray(
            Math.Round(face.BoxX, 4),
            Math.Round(face.BoxY, 4),
            Math.Round(face.BoxW, 4),
            Math.Round(face.BoxH, 4)),
        ["personId"] = face.PersonId,
        ["name"] = face.Name,
        ["born"] = face.Born,
      };
      if (face.AgeEst is { } fEst)
      {
        node["ageEst"] = Math.Round(fEst, 2);
      }

      if (face.AgeSd is { } fSd)
      {
        node["ageSd"] = Math.Round(fSd, 2);
      }

      if (face.AgeClass is not null)
      {
        node["ageClass"] = face.AgeClass;
      }

      if (face.AgeTier2)
      {
        node["ageTier2"] = true;
      }

      return (JsonNode?)node;
    }).ToArray());

    return obj;
  }

  /// <summary>Serializes an <see cref="EraGroup"/> for the <c>scan-hints</c> payload.</summary>
  public static JsonObject ToJson(EraGroup group) => new()
  {
    ["key"] = group.Key,
    ["label"] = group.Label,
    ["fromYear"] = group.FromYear,
    ["toYear"] = group.ToYear,
    ["year"] = group.Year,
    ["precision"] = group.Precision,
    ["summary"] = group.Summary,
    ["minnexItemIds"] = new JsonArray(group.MinnexItemIds.Select(id => (JsonNode?)id).ToArray()),
  };

  private static bool TableExists(SqliteConnection connection, string table)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
    command.Parameters.AddWithValue("$name", table);
    return command.ExecuteScalar() is long found && found == 1;
  }
}
